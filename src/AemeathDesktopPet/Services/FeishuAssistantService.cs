using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record FeishuOperationResult(
    bool Succeeded,
    int ItemsSynced,
    string Message);

/// <summary>
/// Plug-and-play Feishu (飞书 / Lark) Assistant integration service:
/// 1. Custom Bot Webhook sender with official HMAC-SHA256 timestamp signature and secret redaction.
/// 2. OpenAPI internal tenant_access_token cache + Calendar v4 read-only sync into SQLite connector_items.
/// 3. Strictly respects ExecutionProfile (blocked in LocalOnly) and IntegrationPluginService per-device toggle.
/// </summary>
public sealed class FeishuAssistantService : IDisposable
{
    private readonly Func<AppConfig> _getConfig;
    private readonly AssistantDatabase _db;
    private readonly PolicyEngine _policy;
    private readonly IntegrationPluginService? _plugins;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly object _tokenLock = new();

    private string? _cachedTenantToken;
    private DateTime _cachedTokenExpiresUtc = DateTime.MinValue;
    private string _cachedTokenAppId = "";

    public event Action<string>? NotificationReceived;

    public void NotifyInboundMessage(string summary)
    {
        if (!string.IsNullOrWhiteSpace(summary))
            NotificationReceived?.Invoke(summary);
    }

    public FeishuAssistantService(
        Func<AppConfig> getConfig,
        AssistantDatabase db,
        PolicyEngine policy,
        IntegrationPluginService? plugins = null,
        HttpMessageHandler? httpHandler = null)
    {
        _getConfig = getConfig;
        _db = db;
        _policy = policy;
        _plugins = plugins;
        if (httpHandler != null)
        {
            _http = new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttp = true;
        }
    }

    public bool IsEnabledOnThisDevice
    {
        get
        {
            var cfg = _getConfig();
            if (_plugins != null && !_plugins.IsPluginEnabled(IntegrationPluginService.FeishuAssistantId))
                return false;
            return cfg.Feishu.Enabled || _plugins?.IsPluginEnabled(IntegrationPluginService.FeishuAssistantId) == true;
        }
    }

    public bool IsWebhookConfigured => !string.IsNullOrWhiteSpace(_getConfig().Feishu.WebhookUrl);

    public bool IsCalendarApiConfigured
    {
        get
        {
            var f = _getConfig().Feishu;
            return !string.IsNullOrWhiteSpace(f.AppId) && !string.IsNullOrWhiteSpace(f.AppSecret);
        }
    }

    /// <summary>
    /// Official Feishu Custom Bot Webhook v2 signature:
    /// stringToSign = $"{timestampSeconds}\n{secret}", key = UTF8(stringToSign), HMACSHA256(key, empty) -> Base64.
    /// </summary>
    public static string ComputeWebhookSign(long timestampSeconds, string secret)
    {
        var stringToSign = $"{timestampSeconds}\n{secret}";
        var keyBytes = Encoding.UTF8.GetBytes(stringToSign);
        using var hmac = new HMACSHA256(keyBytes);
        var hash = hmac.ComputeHash(Array.Empty<byte>());
        return Convert.ToBase64String(hash);
    }

    /// <summary>
    /// Sends a formatted card or text message to the configured Feishu Custom Bot Webhook.
    /// Always redacts detected secrets and enforces LocalOnly blocking.
    /// </summary>
    public async Task<FeishuOperationResult> SendWebhookMessageAsync(
        string title,
        string content,
        bool asInteractiveCard = true,
        CancellationToken ct = default)
    {
        var cfg = _getConfig();
        var profile = cfg.ResolveExecutionProfile();
        if (!_policy.IsCloudEgressAllowed(profile))
        {
            _db.AppendAudit("feishu", "send_webhook", "blocked", "ExecutionProfile=LocalOnly");
            return new FeishuOperationResult(false, 0, "Feishu webhook sending is blocked in LocalOnly profile.");
        }

        if (_plugins != null && !_plugins.IsPluginEnabled(IntegrationPluginService.FeishuAssistantId))
        {
            return new FeishuOperationResult(false, 0, "Feishu Assistant plugin is disabled on this device.");
        }

        var webhookUrl = (cfg.Feishu.WebhookUrl ?? "").Trim();
        if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !OllamaChatService.IsLoopbackUri(uri)))
        {
            return new FeishuOperationResult(false, 0, "Feishu Webhook URL is missing or must be HTTPS.");
        }

        var (cleanTitle, redTitle) = ContextCaptureService.RedactSensitiveText(title ?? "Aemeath Brief");
        var (cleanContent, redBody) = ContextCaptureService.RedactSensitiveText(content ?? "");
        var totalRedacted = redTitle + redBody;

        var payload = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(cfg.Feishu.WebhookSignSecret))
        {
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            payload["timestamp"] = ts.ToString();
            payload["sign"] = ComputeWebhookSign(ts, cfg.Feishu.WebhookSignSecret);
        }

        if (asInteractiveCard)
        {
            payload["msg_type"] = "interactive";
            payload["card"] = new
            {
                header = new
                {
                    title = new { tag = "plain_text", content = cleanTitle },
                    template = "indigo"
                },
                elements = new object[]
                {
                    new
                    {
                        tag = "markdown",
                        content = cleanContent
                    }
                }
            };
        }
        else
        {
            payload["msg_type"] = "text";
            payload["content"] = new
            {
                text = string.IsNullOrWhiteSpace(cleanTitle)
                    ? cleanContent
                    : $"{cleanTitle}\n{cleanContent}"
            };
        }

        try
        {
            var json = JsonSerializer.Serialize(payload);
            using var req = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                _db.AppendAudit("feishu", "send_webhook", "failed", $"HTTP {(int)resp.StatusCode}");
                return new FeishuOperationResult(false, 0, $"Feishu webhook failed with HTTP {(int)resp.StatusCode}.");
            }

            if (TryParseFeishuErrorCode(body, out var errCode, out var errMsg) && errCode != 0)
            {
                _db.AppendAudit("feishu", "send_webhook", "failed", $"code={errCode}: {errMsg}");
                return new FeishuOperationResult(false, 0, $"Feishu API returned error {errCode}: {errMsg}");
            }

            var redNote = totalRedacted > 0 ? $" ({totalRedacted} secret(s) redacted)" : "";
            _db.AppendAudit("feishu", "send_webhook", "completed", $"Sent '{cleanTitle}'{redNote}");
            return new FeishuOperationResult(true, 1, $"Sent Feishu message \"{cleanTitle}\"{redNote}.");
        }
        catch (Exception ex)
        {
            _db.AppendAudit("feishu", "send_webhook", "failed", ex.GetType().Name);
            return new FeishuOperationResult(false, 0, $"Feishu webhook error: {ex.Message}");
        }
    }

    /// <summary>
    /// Synchronizes upcoming Feishu Calendar v4 events (strictly read-only) into SQLite connector_items
    /// so Feishu meetings appear seamlessly in Today Schedule &amp; Daily Planner.
    /// </summary>
    public async Task<FeishuOperationResult> SyncCalendarReadOnlyAsync(
        DateTime? windowStartUtc = null,
        int? lookaheadDays = null,
        CancellationToken ct = default)
    {
        var cfg = _getConfig();
        var profile = cfg.ResolveExecutionProfile();
        if (!_policy.IsCloudEgressAllowed(profile))
        {
            _db.AppendAudit("feishu", "sync_calendar", "blocked", "ExecutionProfile=LocalOnly");
            return new FeishuOperationResult(false, 0, "Feishu calendar sync is blocked in LocalOnly profile.");
        }

        if (_plugins != null && !_plugins.IsPluginEnabled(IntegrationPluginService.FeishuAssistantId))
            return new FeishuOperationResult(false, 0, "Feishu Assistant plugin is disabled on this device.");

        if (!IsCalendarApiConfigured)
            return new FeishuOperationResult(false, 0, "Configure Feishu App ID and App Secret in Settings first.");

        var baseUrl = string.IsNullOrWhiteSpace(cfg.Feishu.BaseUrl)
            ? "https://open.feishu.cn"
            : cfg.Feishu.BaseUrl.Trim().TrimEnd('/');

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != "https" && !OllamaChatService.IsLoopbackUri(baseUri)))
        {
            return new FeishuOperationResult(false, 0, "Feishu BaseUrl must be HTTPS (or loopback for testing).");
        }

        var token = await GetTenantAccessTokenAsync(baseUrl, cfg.Feishu.AppId, cfg.Feishu.AppSecret, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new FeishuOperationResult(false, 0, "Failed to obtain Feishu tenant_access_token.");
        }

        var startUtc = windowStartUtc ?? DateTime.UtcNow.Date;
        var days = Math.Clamp(lookaheadDays ?? cfg.Feishu.SyncLookaheadDays, 1, 30);
        var endUtc = startUtc.AddDays(days);
        var startUnix = new DateTimeOffset(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var endUnix = new DateTimeOffset(DateTime.SpecifyKind(endUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var calendarId = string.IsNullOrWhiteSpace(cfg.Feishu.CalendarId) ? "primary" : cfg.Feishu.CalendarId.Trim();

        var url = $"{baseUrl}/open-apis/calendar/v4/calendars/{Uri.EscapeDataString(calendarId)}/events?start_time={startUnix}&end_time={endUnix}&page_size=50";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                _db.AppendAudit("feishu", "sync_calendar", "failed", $"HTTP {(int)resp.StatusCode}");
                return new FeishuOperationResult(false, 0, $"Feishu Calendar API returned HTTP {(int)resp.StatusCode}.");
            }

            if (TryParseFeishuErrorCode(body, out var errCode, out var errMsg) && errCode != 0)
            {
                _db.AppendAudit("feishu", "sync_calendar", "failed", $"code={errCode}: {errMsg}");
                return new FeishuOperationResult(false, 0, $"Feishu Calendar API error {errCode}: {errMsg}");
            }

            var sourcePath = $"feishu://calendar/{calendarId}";
            var existingSource = _db.ListConnectorSources()
                .FirstOrDefault(s => string.Equals(s.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
            var source = existingSource ?? new ConnectorSourceRecord
            {
                Kind = "feishu_calendar",
                SourcePath = sourcePath,
                DisplayName = $"Feishu Calendar ({calendarId})",
                Enabled = true
            };
            _db.UpsertConnectorSource(source);

            var events = ParseCalendarEventsJson(body, source.Id);
            if (events.Count > 0)
                _db.UpsertConnectorItemsBatch(events);

            var retainedUids = events.Select(e => e.ExternalUid).ToHashSet(StringComparer.Ordinal);
            _db.PruneStaleConnectorItems(source.Id, retainedUids);

            source.ItemCount = events.Count;
            source.LastSyncedUtc = DateTime.UtcNow;
            _db.UpsertConnectorSource(source);

            _db.AppendAudit("feishu", "sync_calendar", "completed", $"Synced {events.Count} Feishu calendar event(s).");
            if (events.Count > 0)
                NotificationReceived?.Invoke($"Synced {events.Count} Feishu calendar event(s).");
            return new FeishuOperationResult(true, events.Count, $"Synced {events.Count} Feishu calendar event(s).");
        }
        catch (Exception ex)
        {
            _db.AppendAudit("feishu", "sync_calendar", "failed", ex.GetType().Name);
            return new FeishuOperationResult(false, 0, $"Feishu calendar sync error: {ex.Message}");
        }
    }

    internal async Task<string?> GetTenantAccessTokenAsync(
        string baseUrl,
        string appId,
        string appSecret,
        CancellationToken ct = default)
    {
        lock (_tokenLock)
        {
            if (!string.IsNullOrEmpty(_cachedTenantToken) &&
                string.Equals(_cachedTokenAppId, appId, StringComparison.Ordinal) &&
                DateTime.UtcNow < _cachedTokenExpiresUtc)
            {
                return _cachedTenantToken;
            }
        }

        try
        {
            var url = $"{baseUrl}/open-apis/auth/v3/tenant_access_token/internal";
            var json = JsonSerializer.Serialize(new { app_id = appId, app_secret = appSecret });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("code", out var codeProp) && codeProp.GetInt32() != 0)
                return null;

            if (!root.TryGetProperty("tenant_access_token", out var tokProp))
                return null;
            var token = tokProp.GetString();
            if (string.IsNullOrWhiteSpace(token))
                return null;

            var expireSec = root.TryGetProperty("expire", out var expProp) ? expProp.GetInt32() : 7200;
            lock (_tokenLock)
            {
                _cachedTenantToken = token;
                _cachedTokenAppId = appId;
                _cachedTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expireSec - 300));
            }
            return token;
        }
        catch
        {
            return null;
        }
    }

    internal static List<ConnectorItemRecord> ParseCalendarEventsJson(string json, string sourceId)
    {
        var results = new List<ConnectorItemRecord>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (var item in items.EnumerateArray())
            {
                var status = item.TryGetProperty("status", out var st) ? st.GetString() : "";
                if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
                    continue;

                var eventId = item.TryGetProperty("event_id", out var eid) ? eid.GetString() ?? "" : "";
                var summary = item.TryGetProperty("summary", out var sum) ? sum.GetString() ?? "(Untitled Meeting)" : "(Untitled Meeting)";
                var description = item.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "";

                var location = "";
                if (item.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Object)
                {
                    if (loc.TryGetProperty("name", out var locName))
                        location = locName.GetString() ?? "";
                }

                var startUtc = ParseFeishuTimeInfo(item, "start_time");
                if (!startUtc.HasValue)
                    continue;

                var (cleanTitle, redTitle) = ContextCaptureService.RedactSensitiveText(summary);
                var (cleanDesc, redDesc) = ContextCaptureService.RedactSensitiveText(description);
                if (cleanDesc.Length > 400)
                    cleanDesc = cleanDesc[..400] + "...";

                results.Add(new ConnectorItemRecord
                {
                    SourceId = sourceId,
                    ExternalUid = string.IsNullOrWhiteSpace(eventId) ? $"feishu:{startUtc.Value:O}:{cleanTitle}" : eventId,
                    Kind = "calendar_event",
                    Title = cleanTitle,
                    Sender = "Feishu Calendar",
                    Location = location,
                    TimestampUtc = startUtc.Value,
                    PreviewText = cleanDesc,
                    RedactedCount = redTitle + redDesc,
                    UpdatedAtUtc = DateTime.UtcNow
                });
            }
        }
        catch
        {
            // Ignore malformed JSON payloads
        }

        return results;
    }

    private static DateTime? ParseFeishuTimeInfo(JsonElement item, string propName)
    {
        if (!item.TryGetProperty(propName, out var timeObj) || timeObj.ValueKind != JsonValueKind.Object)
            return null;

        if (timeObj.TryGetProperty("timestamp", out var tsProp))
        {
            var raw = tsProp.ValueKind == JsonValueKind.String ? tsProp.GetString() : tsProp.ToString();
            if (long.TryParse(raw, out var unixSec))
                return DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;
        }

        if (timeObj.TryGetProperty("date", out var dateProp) &&
            DateTime.TryParse(dateProp.GetString(), out var dt))
        {
            return DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime();
        }

        return null;
    }

    private static bool TryParseFeishuErrorCode(string json, out int code, out string msg)
    {
        code = 0;
        msg = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("code", out var c) && c.TryGetInt32(out code))
            {
                msg = doc.RootElement.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                return true;
            }
            if (doc.RootElement.TryGetProperty("StatusCode", out var sc) && sc.TryGetInt32(out code))
            {
                msg = doc.RootElement.TryGetProperty("StatusMessage", out var sm) ? sm.GetString() ?? "" : "";
                return true;
            }
        }
        catch
        {
            // Non-JSON response
        }
        return false;
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
