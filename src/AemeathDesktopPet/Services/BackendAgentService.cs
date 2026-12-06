using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Chat service that delegates to the Python FastAPI backend agent.
/// Supports both invoke (single response) and streaming (SSE) modes.
/// </summary>
public class BackendAgentService : IChatService, IDisposable
{
    private readonly BackendProcessManager _backend;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<AemeathStats> _getStats;
    private readonly string _threadId;
    private readonly Func<bool>? _isWorkModeProvider;
    private readonly Func<string>? _destinationProvider;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public BackendAgentService(
        BackendProcessManager backend,
        Func<AemeathStats> getStats,
        string threadId,
        HttpMessageHandler? httpHandler = null,
        Func<bool>? isWorkModeProvider = null,
        Func<string>? destinationProvider = null)
    {
        _backend = backend;
        _getStats = getStats;
        _threadId = threadId;
        _isWorkModeProvider = isWorkModeProvider;
        _destinationProvider = destinationProvider;
        _ownsHttp = httpHandler == null;
        // V8.1.1 B6: Disable auto-redirects on WPF -> Sidecar loopback HTTP client
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) }
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
    }

    public bool IsAvailable => _backend.IsReady && !_backend.IsDegraded;

    /// <summary>
    /// V8.1.1 NEW-1: True ONLY when the live Sidecar `/health` / `/v1/readiness` truthfully reported
    /// `provider == "ollama"` with a loopback `llm_base_url`. Otherwise treated as CloudLlm!
    /// </summary>
    public bool IsVerifiedLocalOllama => _backend.IsVerifiedLocalOllama;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttp)
            _http.Dispose();
        GC.SuppressFinalize(this);
    }

    public async Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
    {
        return await SendMessageWithOptionsAsync(userMessage, history, screenshot: null);
    }

    public async Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history, byte[]? screenshot)
    {
        return await SendMessageWithOptionsAsync(userMessage, history, screenshot);
    }

    public async Task<string> SendMessageWithOptionsAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        byte[]? screenshot = null,
        string? threadId = null,
        bool isIncognito = false,
        bool? isWorkMode = null,
        string? destination = null,
        CancellationToken ct = default,
        bool tainted = false,
        Action<bool>? onTaintedObserved = null)
    {
        if (!IsAvailable)
        {
            // V8.1.1 Round 8 NEW-2: Fail-closed when Sidecar is unavailable so offline fallback
            // replies are never treated as explicitly confirmed clean turns.
            onTaintedObserved?.Invoke(true);
            return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
        }

        try
        {
            var effectiveWorkMode = isWorkMode ?? (_isWorkModeProvider?.Invoke() == true);
            var effectiveDest = !string.IsNullOrWhiteSpace(destination)
                ? destination
                : (_destinationProvider?.Invoke() ?? "cloud_llm");
            var effectiveTainted = tainted || screenshot is { Length: > 0 };
            var payload = BuildPayload(
                userMessage,
                screenshot,
                memoryContext: null,
                history: history,
                threadIdOverride: threadId,
                isIncognito: isIncognito,
                isWorkMode: effectiveWorkMode,
                destination: effectiveDest,
                tainted: effectiveTainted);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{_backend.Port}/agent/invoke")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(payload, JsonOpts),
                    Encoding.UTF8,
                    "application/json")
            };
            AttachAuthHeader(request);

            var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            // V8.1.1 Round 7 NEW-2: Fail-closed unless /agent/invoke returns an EXPLICIT boolean `tainted == false`;
            // missing/non-boolean `tainted` (or `tainted == true`) defaults tainted=true!
            var hasExplicitCleanTaint = doc.RootElement.TryGetProperty("tainted", out var tProp)
                && tProp.ValueKind == JsonValueKind.False;
            if (!hasExplicitCleanTaint)
                onTaintedObserved?.Invoke(true);
            if (doc.RootElement.TryGetProperty("reply", out var replyProp))
                return replyProp.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("response", out var responseProp))
                return responseProp.GetString() ?? "";
            return "";
        }
        catch
        {
            // V8.1.1 Round 6 NEW-2: Fail-closed when /agent/invoke fails (non-2xx, read error, or corrupt JSON)
            // so WPF never runs unguarded extraction after a failed/unknown-taint Sidecar turn.
            onTaintedObserved?.Invoke(true);
            return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
        }
    }

    public IAsyncEnumerable<string> StreamMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
    {
        return StreamMessageWithOptionsAsync(userMessage, history, null, null);
    }

    public IAsyncEnumerable<string> StreamMessageAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        byte[]? screenshot)
    {
        return StreamMessageWithOptionsAsync(userMessage, history, screenshot, null);
    }

    public IAsyncEnumerable<string> StreamMessageAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        byte[]? screenshot,
        MemoryContext? memoryContext)
    {
        return StreamMessageWithOptionsAsync(userMessage, history, screenshot, memoryContext);
    }

    public async IAsyncEnumerable<string> StreamMessageWithOptionsAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        byte[]? screenshot = null,
        MemoryContext? memoryContext = null,
        string? threadId = null,
        bool isIncognito = false,
        bool? isWorkMode = null,
        string? destination = null,
        bool tainted = false,
        Action<bool>? onTaintedObserved = null)
    {
        if (!IsAvailable)
        {
            // V8.1.1 Round 8 NEW-2: Fail-closed when Sidecar is unavailable so offline fallback
            // replies are never treated as explicitly confirmed clean turns.
            onTaintedObserved?.Invoke(true);
            yield return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
            yield break;
        }

        var effectiveWorkMode = isWorkMode ?? (_isWorkModeProvider?.Invoke() == true);
        var effectiveDest = !string.IsNullOrWhiteSpace(destination)
            ? destination
            : (_destinationProvider?.Invoke() ?? "cloud_llm");
        var effectiveTainted = tainted || screenshot is { Length: > 0 };
        var channel = Channel.CreateUnbounded<string>();

        _ = Task.Run(async () =>
        {
            HttpResponseMessage? httpResponse = null;
            try
            {
                var payload = BuildPayload(
                    userMessage,
                    screenshot,
                    memoryContext,
                    history: history,
                    threadIdOverride: threadId,
                    isIncognito: isIncognito,
                    isWorkMode: effectiveWorkMode,
                    destination: effectiveDest,
                    tainted: effectiveTainted);
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    $"http://127.0.0.1:{_backend.Port}/agent/stream")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(payload, JsonOpts),
                        Encoding.UTF8,
                        "application/json")
                };
                AttachAuthHeader(request);

                httpResponse = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                httpResponse.EnsureSuccessStatusCode();

                using var stream = await httpResponse.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(stream);
                var confirmedCleanDone = false;

                while (!reader.EndOfStream)
                {
                    var line = await reader.ReadLineAsync();
                    if (line is null)
                        break;

                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                        continue;

                    var data = line["data:".Length..].Trim();
                    if (data.StartsWith("data:", StringComparison.Ordinal))
                        data = data["data:".Length..].Trim();

                    if (data == "[DONE]")
                        break;

                    try
                    {
                        using var doc = JsonDocument.Parse(data);
                        var root = doc.RootElement;
                        var type = root.TryGetProperty("type", out var typeProp)
                            ? typeProp.GetString()
                            : null;

                        switch (type)
                        {
                            case "token":
                                if (root.TryGetProperty("content", out var contentProp))
                                {
                                    var tokenContent = contentProp.GetString() ?? "";
                                    if (tokenContent.Length > 0)
                                        await channel.Writer.WriteAsync(tokenContent);
                                }
                                break;
                            case "tool_call":
                                var toolName = "unknown";
                                if (root.TryGetProperty("content", out var tcContent) && !string.IsNullOrEmpty(tcContent.GetString()))
                                    toolName = tcContent.GetString()!;
                                else if (root.TryGetProperty("data", out var tcData) &&
                                         tcData.TryGetProperty("name", out var tcName) &&
                                         !string.IsNullOrEmpty(tcName.GetString()))
                                    toolName = tcName.GetString()!;
                                await channel.Writer.WriteAsync($"\n[Using tool: {toolName}...]\n");
                                break;
                            case "error":
                                var errText = root.TryGetProperty("content", out var errProp)
                                    ? errProp.GetString() ?? "Sidecar agent error."
                                    : "Sidecar agent error.";
                                // V8.1.1 Round 5/6 NEW-2: Do NOT exit early on `error` before draining
                                // the trailing `done` event carrying `data.tainted=true`!
                                await channel.Writer.WriteAsync($"[Sidecar Error] {errText}");
                                break;
                            case "done":
                                // V8.1.1 Round 7 NEW-2: Treat the stream turn as clean ONLY when `done`
                                // carries an EXPLICIT boolean `data.tainted == false`; bare `done`, missing
                                // `tainted`, non-boolean `tainted`, or `data.tainted == true` fails closed!
                                if (root.TryGetProperty("data", out var doneData)
                                    && doneData.ValueKind == JsonValueKind.Object
                                    && doneData.TryGetProperty("tainted", out var doneTainted)
                                    && doneTainted.ValueKind == JsonValueKind.False)
                                {
                                    confirmedCleanDone = true;
                                }
                                goto done;
                        }
                    }
                    catch
                    {
                        // Skip malformed SSE events
                    }
                }
            done:
                // V8.1.1 Round 6/7 NEW-2: Fail-closed whenever the SSE stream ends (premature EOF, [DONE],
                // error, or `done` without explicit `data.tainted == false`)!
                if (!confirmedCleanDone)
                    onTaintedObserved?.Invoke(true);
            }
            catch
            {
                onTaintedObserved?.Invoke(true);
                await channel.Writer.WriteAsync(
                    OfflineResponses.GetContextual(_getStats(), DateTime.Now));
            }
            finally
            {
                httpResponse?.Dispose();
                channel.Writer.Complete();
            }
        });

        await foreach (var chunk in channel.Reader.ReadAllAsync())
        {
            yield return chunk;
        }
    }

    private void AttachAuthHeader(HttpRequestMessage request)
    {
        if (!string.IsNullOrEmpty(_backend.AuthToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _backend.AuthToken);
        }
    }

    private object BuildPayload(
        string message,
        byte[]? screenshot,
        MemoryContext? memoryContext,
        IReadOnlyList<ChatMessage>? history = null,
        string? threadIdOverride = null,
        bool isIncognito = false,
        bool isWorkMode = false,
        string destination = "cloud_llm",
        bool tainted = false)
    {
        var effectiveThreadId = !string.IsNullOrWhiteSpace(threadIdOverride) ? threadIdOverride.Trim() : _threadId;
        var effectiveTainted = tainted
            || screenshot is { Length: > 0 }
            || ContextWindowManager.ContainsUntrustedProvenanceTag(message)
            || (history != null && history.Any(h => ContextWindowManager.ContainsUntrustedProvenanceTag(h.Content)))
            || (memoryContext != null && (
                memoryContext.UserFacts.Any(ContextWindowManager.ContainsUntrustedProvenanceTag)
                || memoryContext.Preferences.Any(ContextWindowManager.ContainsUntrustedProvenanceTag)
                || memoryContext.UpcomingEvents.Any(ContextWindowManager.ContainsUntrustedProvenanceTag)
                || memoryContext.RecentTopics.Any(ContextWindowManager.ContainsUntrustedProvenanceTag)
                || memoryContext.Observations.Any(ContextWindowManager.ContainsUntrustedProvenanceTag)
                || ContextWindowManager.ContainsUntrustedProvenanceTag(memoryContext.SessionSummary)));
        var stats = _getStats();
        var context = new Dictionary<string, object?>
        {
            ["mood"] = stats.Mood,
            ["energy"] = stats.Energy,
            ["affection"] = stats.Affection,
            ["days_together"] = stats.DaysTogether,
            ["is_incognito"] = isIncognito,
            ["is_work_mode"] = isWorkMode,
            ["destination"] = destination,
            ["tainted"] = effectiveTainted
        };

        if (memoryContext != null && !isWorkMode)
        {
            if (!string.IsNullOrEmpty(memoryContext.UserName))
                context["user_name"] = memoryContext.UserName;
            if (memoryContext.UserFacts.Count > 0)
                context["user_facts"] = memoryContext.UserFacts;
            if (memoryContext.UpcomingEvents.Count > 0)
                context["upcoming_events"] = memoryContext.UpcomingEvents;
            if (memoryContext.RecentTopics.Count > 0)
                context["recent_topics"] = memoryContext.RecentTopics;
        }
        else if (memoryContext != null && isWorkMode && memoryContext.UserFacts.Count > 0)
        {
            context["user_facts"] = memoryContext.UserFacts;
        }

        if (screenshot is { Length: > 0 })
        {
            return new
            {
                message,
                thread_id = effectiveThreadId,
                is_incognito = isIncognito,
                is_work_mode = isWorkMode,
                destination,
                tainted = effectiveTainted,
                context,
                screenshot = Convert.ToBase64String(screenshot)
            };
        }

        return new
        {
            message,
            thread_id = effectiveThreadId,
            is_incognito = isIncognito,
            is_work_mode = isWorkMode,
            destination,
            tainted = effectiveTainted,
            context
        };
    }
}
