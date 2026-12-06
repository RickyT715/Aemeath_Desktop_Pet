using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Engine;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Loopback-only, Bearer-authenticated HTTP bridge exposing WPF app state to the Python sidecar.
/// Supports ephemeral port allocation (port = 0) so static unauthenticated port 18901 is never bound.
/// </summary>
public class InternalApiServer : IDisposable
{
    private int _port;
    private readonly string _authToken;
    private StatsService? _stats;
    private MusicService? _music;
    private BehaviorEngine? _behavior;
    private PomodoroIntegrationService? _pomodoro;
    private readonly LocalKnowledgeService? _knowledge;
    private readonly CanonicalMemoryManager? _memory;
    private readonly Func<bool>? _isWorkModeProvider;

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    public int ListeningPort => _port;
    public string AuthToken => _authToken;
    public bool IsListening => _listener is { IsListening: true };

    public InternalApiServer(
        int port,
        StatsService? stats,
        MusicService? music,
        BehaviorEngine? behavior,
        PomodoroIntegrationService? pomodoro,
        string? authToken = null,
        LocalKnowledgeService? knowledge = null,
        CanonicalMemoryManager? memory = null,
        Func<bool>? isWorkModeProvider = null)
    {
        _port = port;
        _authToken = authToken ?? "";
        _stats = stats;
        _music = music;
        _behavior = behavior;
        _pomodoro = pomodoro;
        _knowledge = knowledge;
        _memory = memory;
        _isWorkModeProvider = isWorkModeProvider;
    }

    public void AttachPetRuntime(
        StatsService stats,
        MusicService music,
        BehaviorEngine behavior,
        PomodoroIntegrationService? pomodoro = null)
    {
        _stats = stats;
        _music = music;
        _behavior = behavior;
        _pomodoro = pomodoro;
    }

    public static string GenerateEphemeralToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public void StartAsync()
    {
        if (_port <= 0)
            _port = PickEphemeralLoopbackPort();

        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Start();
        _listenTask = ListenLoop(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        try
        { _listener?.Stop(); }
        catch { }
        try
        { _listener?.Close(); }
        catch { }
    }

    private static int PickEphemeralLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var freePort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return freePort;
    }

    private async Task ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var context = await _listener!.GetContextAsync().ConfigureAwait(false);
                _ = HandleRequestAsync(context);
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Unexpected error, continue listening
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;

        try
        {
            if (!IsAuthorized(request))
            {
                response.StatusCode = 401;
                var unauthBytes = Encoding.UTF8.GetBytes("{\"error\":\"unauthorized\"}");
                response.ContentType = "application/json";
                response.ContentLength64 = unauthBytes.Length;
                await response.OutputStream.WriteAsync(unauthBytes).ConfigureAwait(false);
                return;
            }

            var path = request.Url?.AbsolutePath ?? "";
            var method = request.HttpMethod;

            var (statusCode, json) = path switch
            {
                "/internal/health" when method == "GET" => (200, "{\"status\":\"ok\"}"),
                "/internal/stats" when method == "GET" => (200, HandleGetStats()),
                "/internal/screen" when method == "GET" => (200, HandleGetScreen()),
                "/internal/music/control" when method == "POST" => (200, await HandleMusicControlAsync(request).ConfigureAwait(false)),
                "/internal/pet/state" when method == "GET" => (200, HandleGetPetState()),
                "/internal/rag/search" when method == "POST" => (200, await HandleRagSearchAsync(request).ConfigureAwait(false)),
                "/internal/memory/search" when method == "POST" => (200, await HandleMemorySearchAsync(request).ConfigureAwait(false)),
                "/api/v1/memory/search" when method == "POST" => (200, await HandleMemorySearchAsync(request).ConfigureAwait(false)),
                "/internal/memory/propose" when method == "POST" => await HandleMemoryProposeAsync(request).ConfigureAwait(false),
                "/internal/mcp" when method == "POST" => (200, await HandleMcpRpcAsync(request).ConfigureAwait(false)),
                _ => throw new InvalidOperationException("Not found")
            };

            var bytes = Encoding.UTF8.GetBytes(json);
            response.ContentType = "application/json";
            response.StatusCode = statusCode;
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            response.StatusCode = 404;
            var bytes = Encoding.UTF8.GetBytes("{\"error\":\"not found\"}");
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            response.StatusCode = 500;
            var errorJson = JsonSerializer.Serialize(new { error = ex.Message });
            var bytes = Encoding.UTF8.GetBytes(errorJson);
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        finally
        {
            response.Close();
        }
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        if (string.IsNullOrEmpty(_authToken))
            return true;

        var header = request.Headers["Authorization"] ?? "";
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var provided = header[prefix.Length..].Trim();
        var expectedBytes = Encoding.UTF8.GetBytes(_authToken);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length
               && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private string HandleGetStats()
    {
        if (_stats == null)
        {
            return JsonSerializer.Serialize(new
            {
                mood = 80.0,
                energy = 80.0,
                affection = 80.0,
                current_state = _behavior?.CurrentState.ToString() ?? "Idle",
                days_together = 1,
                total_chats = 0
            }, JsonOpts);
        }

        var stats = _stats.Stats;
        var result = new
        {
            mood = stats.Mood,
            energy = stats.Energy,
            affection = stats.Affection,
            current_state = _behavior?.CurrentState.ToString() ?? "Idle",
            days_together = stats.DaysTogether,
            total_chats = stats.TotalChats
        };
        return JsonSerializer.Serialize(result, JsonOpts);
    }

    private string HandleGetScreen()
    {
        var screenshot = ScreenCaptureService.CaptureAndDownscale(1280);
        var result = new { image_base64 = Convert.ToBase64String(screenshot) };
        return JsonSerializer.Serialize(result, JsonOpts);
    }

    private async Task<string> HandleMusicControlAsync(HttpListenerRequest request)
    {
        if (_music == null)
            return JsonSerializer.Serialize(new { status = "unavailable", message = "Pet music player not attached" }, JsonOpts);

        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var action = doc.RootElement.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";

        switch (action.ToLowerInvariant())
        {
            case "play":
                _music.PlayRandom();
                break;
            case "pause":
            case "stop":
                _music.Stop();
                break;
            case "next":
            case "previous":
                _music.Stop();
                _music.PlayRandom();
                break;
            default:
                return JsonSerializer.Serialize(new { status = "error", message = $"Unknown music action: {action}" }, JsonOpts);
        }

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            action,
            is_playing = _music.IsPlaying,
            current_song = _music.CurrentSongName ?? ""
        }, JsonOpts);
    }

    private string HandleGetPetState()
    {
        return JsonSerializer.Serialize(new
        {
            state = _behavior?.CurrentState.ToString() ?? "Idle",
            is_pomodoro_work = _pomodoro?.IsWorkMode ?? false,
            is_pomodoro_break = _pomodoro?.IsBreakMode ?? false,
            is_music_playing = _music?.IsPlaying ?? false,
            current_song = _music?.CurrentSongName ?? ""
        }, JsonOpts);
    }

    private async Task<string> HandleRagSearchAsync(HttpListenerRequest request)
    {
        if (_knowledge == null)
            return JsonSerializer.Serialize(new { hits = Array.Empty<object>() }, JsonOpts);

        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var query = doc.RootElement.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
        var limit = doc.RootElement.TryGetProperty("limit", out var l) && l.TryGetInt32(out var lim)
            ? Math.Clamp(lim, 1, 20)
            : 5;

        var hits = _knowledge.Search(query, limit);
        return JsonSerializer.Serialize(new
        {
            hits = hits.Select(h => new
            {
                document_id = h.DocumentId,
                relative_path = h.RelativePath,
                citation = h.CitationLabel,
                start_line = h.StartLine,
                end_line = h.EndLine,
                snippet = h.Snippet,
                score = h.Score
            }).ToArray()
        }, JsonOpts);
    }

    private async Task<string> HandleMemorySearchAsync(HttpListenerRequest request)
    {
        if (_memory == null)
            return JsonSerializer.Serialize(new { memories = Array.Empty<object>() }, JsonOpts);

        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var query = doc.RootElement.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
        var limit = doc.RootElement.TryGetProperty("limit", out var l) && l.TryGetInt32(out var lim)
            ? Math.Clamp(lim, 1, 20)
            : 8;

        // V8.1 P0-01: enforce ContextualIntegrityGate + WorkMode filtering on internal HTTP memory search.
        // Default destination is CloudLlm (Option B pseudonymization — NEVER raw decrypted L2 plaintext!).
        var destRaw = doc.RootElement.TryGetProperty("destination", out var d) ? (d.GetString() ?? "") : "";
        var destination = ParseEgressDestination(destRaw);
        var reqWorkMode = doc.RootElement.TryGetProperty("is_work_mode", out var wm) && wm.ValueKind == JsonValueKind.True;
        var effectiveWorkMode = reqWorkMode || (_isWorkModeProvider?.Invoke() == true);

        var prepared = await _memory.PreparePromptBlockAsync(
            query,
            destination,
            isWorkMode: effectiveWorkMode,
            maxItems: limit).ConfigureAwait(false);

        var queryScopes = PrivacySensitivityClassifier.InferQueryScopes(query);
        var results = new List<object>();
        foreach (var m in prepared.IncludedMemories)
        {
            var safeText = ContextualIntegrityGate.ResolveSafeOutgoingText(
                m,
                destination,
                prepared.PseudonymMap,
                _memory.Crypto,
                queryScopes,
                effectiveWorkMode);
            if (string.IsNullOrWhiteSpace(safeText))
                continue;

            results.Add(new
            {
                id = m.Id,
                category = m.Category,
                memory_type = m.MemoryType,
                sensitivity_tier = m.SensitivityTier,
                content = safeText,
                importance = m.Importance
            });
        }

        return JsonSerializer.Serialize(new
        {
            memories = results.ToArray()
        }, JsonOpts);
    }

    private const int MaxProposalBodyBytes = 64 * 1024;

    private static async Task<(string? Body, bool TooLarge)> ReadBoundedBodyAsync(
        HttpListenerRequest request,
        int maxBytes)
    {
        if (request.ContentLength64 > maxBytes)
            return (null, true);

        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        var totalRead = 0;
        while (true)
        {
            var toRead = Math.Min(buffer.Length, (maxBytes + 1) - totalRead);
            var read = await request.InputStream.ReadAsync(buffer.AsMemory(0, toRead)).ConfigureAwait(false);
            if (read <= 0)
                break;
            totalRead += read;
            if (totalRead > maxBytes)
                return (null, true);
            ms.Write(buffer, 0, read);
        }

        return (Encoding.UTF8.GetString(ms.ToArray()), false);
    }

    /// <summary>
    /// V8.1.1 P0-05: Authenticated host endpoint for Sidecar L2 memory proposals.
    /// Fail-closed: requires host MemoryCryptoService so every queued L2 proposal is stored
    /// encrypted at rest (`is_encrypted=1`, AES-256-GCM + AAD) — NEVER plaintext SQLite fallback!
    /// </summary>
    private async Task<(int StatusCode, string Json)> HandleMemoryProposeAsync(HttpListenerRequest request)
    {
        if (_memory == null || _memory.Crypto == null)
        {
            return (503, JsonSerializer.Serialize(new
            {
                error = "host_memory_encryption_unavailable"
            }, JsonOpts));
        }

        var (body, tooLarge) = await ReadBoundedBodyAsync(request, MaxProposalBodyBytes).ConfigureAwait(false);
        if (tooLarge)
        {
            return (413, JsonSerializer.Serialize(new { error = "payload_too_large" }, JsonOpts));
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch
        {
            return (400, JsonSerializer.Serialize(new { error = "invalid_json" }, JsonOpts));
        }

        using (doc)
        {
            var rawContent = doc.RootElement.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? (c.GetString() ?? "").Trim()
                : "";
            if (string.IsNullOrWhiteSpace(rawContent))
            {
                return (400, JsonSerializer.Serialize(new { error = "content_required" }, JsonOpts));
            }

            var rawCat = doc.RootElement.TryGetProperty("category", out var catProp) && catProp.ValueKind == JsonValueKind.String
                ? (catProp.GetString() ?? "fact").Trim().ToLowerInvariant()
                : "fact";

            // V8.1.1 Round 3: Normalize persisted category against strict canonical allowlist
            // AFTER running sensitivity classification on rawCat so secret/health/finance hints still
            // escalate sensitivity while free-text PII can NEVER be stored in `category`!
            var category = PrivacySensitivityClassifier.NormalizeCanonicalCategory(rawCat);

            var rawTags = new List<string>();
            if (doc.RootElement.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in tagsProp.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        var tag = (el.GetString() ?? "").Trim();
                        if (!string.IsNullOrEmpty(tag))
                            rawTags.Add(tag);
                    }
                }
            }

            // V8.1.1 B6: Restrict incoming proposal tags strictly to canonical domain scopes
            // so free-text tags can NEVER leak PII into plaintext scope_tags or search_summary!
            var scopes = PrivacySensitivityClassifier.FilterCanonicalScopes(rawTags);

            // Re-classify on the authoritative host before queuing; L3 vault secrets are never queued
            var cls = PrivacySensitivityClassifier.Classify(rawContent, rawCat, explicitTier: null);
            if (cls.Tier == Models.MemorySensitivityTier.L3_VaultSecret)
            {
                return (200, JsonSerializer.Serialize(new
                {
                    status = "skipped",
                    reason = "l3_vault_secret"
                }, JsonOpts));
            }

            var effectiveScopes = PrivacySensitivityClassifier.UnionCanonicalScopes(scopes, cls.Scopes);
            var proposal = _memory.QueuePendingProposal(
                proposedContent: rawContent,
                category: category,
                memoryType: cls.SuggestedMemoryType,
                sensitivityTier: "L2",
                scopes: effectiveScopes,
                sceneKey: cls.SceneKey,
                confidence: 0.74,
                evidenceQuote: "",
                proposalKind: "sensitive_l2");

            if (proposal == null)
            {
                return (200, JsonSerializer.Serialize(new
                {
                    status = "skipped"
                }, JsonOpts));
            }

            if (!proposal.IsEncrypted)
            {
                return (503, JsonSerializer.Serialize(new
                {
                    error = "proposal_encryption_failed"
                }, JsonOpts));
            }

            return (200, JsonSerializer.Serialize(new
            {
                status = "queued",
                proposal_id = proposal.Id,
                sensitivity_tier = proposal.SensitivityTier,
                is_encrypted = true
            }, JsonOpts));
        }
    }

    private static Models.MemoryEgressDestination ParseEgressDestination(string raw)
        => (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "external_mcp" or "mcp" => Models.MemoryEgressDestination.ExternalMcp,
            "work_feishu" or "feishu" => Models.MemoryEgressDestination.WorkFeishu,
            "antigravity" => Models.MemoryEgressDestination.Antigravity,
            // Never permit callers to escalate HTTP search to raw LocalOllama L2 decryption;
            // default and unrecognized destinations stay safely gated at CloudLlm (Option B).
            _ => Models.MemoryEgressDestination.CloudLlm
        };

    private static async Task<string> HandleMcpRpcAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
        return McpServer.AemeathPetTools.HandleJsonRpcLine(body) ?? "{}";
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
