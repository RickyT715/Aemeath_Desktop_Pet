using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Bridge between C# frontend and Python memory backend.
/// Assembles MemoryContext for AI calls, submits data for extraction and distillation.
/// Falls back to local-only mode when Python backend is unavailable.
/// </summary>
public class MemoryBridgeService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly CoreMemoryService _coreMemory;
    private readonly ProceduralMemoryService _proceduralMemory;
    private readonly ObservationBufferService _observationBuffer;
    private readonly Func<BackendProcessManager?> _getBackend;
    private readonly CanonicalMemoryManager? _canonicalMemory;
    private readonly PreferenceExtractionService? _preferenceExtractor;
    private readonly Func<bool>? _isWorkModeProvider;
    private readonly Func<MemoryEgressDestination>? _destinationProvider;
    private readonly HttpMessageHandler? _httpHandler;
    private readonly HttpClient _http;
    private bool _disposed;

    // Cached episodic memories from last Python retrieval
    private List<string> _cachedEpisodicMemories = new();

    public MemoryBridgeService(
        CoreMemoryService coreMemory,
        ProceduralMemoryService proceduralMemory,
        ObservationBufferService observationBuffer,
        BackendProcessManager? backend,
        HttpMessageHandler? httpHandler = null)
        : this(coreMemory, proceduralMemory, observationBuffer, () => backend, httpHandler, null, null, null, null)
    {
    }

    public static MemoryBridgeService CreateDynamic(
        CoreMemoryService coreMemory,
        ProceduralMemoryService proceduralMemory,
        ObservationBufferService observationBuffer,
        Func<BackendProcessManager?> getBackend,
        HttpMessageHandler? httpHandler = null,
        CanonicalMemoryManager? canonicalMemory = null,
        PreferenceExtractionService? preferenceExtractor = null,
        Func<bool>? isWorkModeProvider = null,
        Func<MemoryEgressDestination>? destinationProvider = null)
        => new(coreMemory, proceduralMemory, observationBuffer, getBackend, httpHandler, canonicalMemory, preferenceExtractor, isWorkModeProvider, destinationProvider);

    private MemoryBridgeService(
        CoreMemoryService coreMemory,
        ProceduralMemoryService proceduralMemory,
        ObservationBufferService observationBuffer,
        Func<BackendProcessManager?> getBackend,
        HttpMessageHandler? httpHandler = null,
        CanonicalMemoryManager? canonicalMemory = null,
        PreferenceExtractionService? preferenceExtractor = null,
        Func<bool>? isWorkModeProvider = null,
        Func<MemoryEgressDestination>? destinationProvider = null)
    {
        _coreMemory = coreMemory;
        _proceduralMemory = proceduralMemory;
        _observationBuffer = observationBuffer;
        _getBackend = getBackend;
        _httpHandler = httpHandler;
        _canonicalMemory = canonicalMemory;
        _preferenceExtractor = preferenceExtractor;
        _isWorkModeProvider = isWorkModeProvider;
        _destinationProvider = destinationProvider;
        _http = CreateHttpClient(TimeSpan.FromMilliseconds(500));
    }

    private HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = _httpHandler != null
            ? new HttpClient(_httpHandler, disposeHandler: false)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true);
        client.Timeout = timeout;
        return client;
    }

    private static void AttachAuth(HttpRequestMessage req, BackendProcessManager backend)
    {
        if (!string.IsNullOrEmpty(backend.AuthToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", backend.AuthToken);
        }
    }

    /// <summary>
    /// Assembles a complete MemoryContext for injection into the system prompt.
    /// Local reads are instant; Python episodic retrieval has a 500ms timeout.
    /// Target: &lt;200ms total.
    /// </summary>
    public Task<MemoryContext> GetMemoryContextAsync(string userMessage)
        => GetMemoryContextAsync(userMessage, destinationOverride: null, isWorkModeOverride: null);

    public async Task<MemoryContext> GetMemoryContextAsync(
        string userMessage,
        MemoryEgressDestination? destinationOverride,
        bool? isWorkModeOverride)
    {
        var context = new MemoryContext();

        // Single-track V7/V8.1 mode: read directly from canonical SQLite assistant.db
        // passing REAL runtime WorkMode & destination (NEVER hardcoding isWorkMode: false!)
        if (_canonicalMemory != null)
        {
            var effectiveWorkMode = isWorkModeOverride ?? (_isWorkModeProvider?.Invoke() == true);
            var effectiveDestination = destinationOverride ?? (_destinationProvider?.Invoke() ?? MemoryEgressDestination.CloudLlm);
            var prepared = await _canonicalMemory.PreparePromptBlockAsync(
                userMessage,
                effectiveDestination,
                isWorkMode: effectiveWorkMode,
                maxItems: 10).ConfigureAwait(false);

            var queryScopes = PrivacySensitivityClassifier.InferQueryScopes(userMessage);
            var canonicalFacts = new List<string>();
            var prefs = new List<string>();
            var topics = new List<string>();
            var events = new List<string>();

            foreach (var item in prepared.IncludedMemories)
            {
                var text = ContextualIntegrityGate.ResolveSafeOutgoingText(
                    item,
                    effectiveDestination,
                    prepared.PseudonymMap,
                    _canonicalMemory.Crypto,
                    queryScopes,
                    effectiveWorkMode);
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                if (item.Category is "preference" or "belief" || item.MemoryType == "belief")
                    prefs.Add(text);
                else if (item.Category == "event")
                    events.Add(text);
                else if (item.Category == "episode" || item.MemoryType == "episodic")
                    topics.Add(text);
                else
                    canonicalFacts.Add(text);
            }

            context.UserFacts = canonicalFacts;
            context.Preferences = prefs;
            context.UpcomingEvents = events;
            context.RecentTopics = topics;
            return context;
        }

        // Legacy fallback mode (only when no CanonicalMemoryManager is injected in isolated unit tests)
        var core = _coreMemory.Current;
        context.UserName = core.UserProfile.Name;
        context.CommunicationStyle = core.Personality.CommunicationStyle;
        context.RelationshipStage = core.Relationship.Stage;
        context.DaysTogether = core.Relationship.DaysTogether;

        // Collect user facts from profile
        var facts = new List<string>();
        if (!string.IsNullOrEmpty(core.UserProfile.Occupation))
            facts.Add($"Occupation: {core.UserProfile.Occupation}");
        if (!string.IsNullOrEmpty(core.UserProfile.AgeRange))
            facts.Add($"Age range: {core.UserProfile.AgeRange}");
        if (core.UserProfile.Languages.Count > 0)
            facts.Add($"Languages: {string.Join(", ", core.UserProfile.Languages)}");
        facts.AddRange(core.UserProfile.KeyFacts);
        context.UserFacts = facts;

        // Collect preferences from personality
        context.Preferences = core.Personality.Interests.ToList();

        // 2. Always: check procedural memory for upcoming events (local, instant)
        var upcoming = _proceduralMemory.GetUpcomingEvents();
        context.UpcomingEvents = upcoming
            .Select(FormatEvent)
            .ToList();

        // 3. Get recent observations from buffer (local, instant)
        var pendingObs = _observationBuffer.GetPending();
        if (pendingObs.Count > 0)
        {
            context.Observations = pendingObs
                .OrderByDescending(o => o.Timestamp)
                .Take(5)
                .Select(o => $"[{o.Source}] {o.Content}")
                .ToList();
        }

        // 4. If Python available: semantic retrieval of relevant episodic memories (dynamic Bearer auth)
        var backend = _getBackend();
        if (backend is { IsReady: true } && !string.IsNullOrWhiteSpace(userMessage))
        {
            try
            {
                var url = $"http://127.0.0.1:{backend.Port}/memory/retrieve?q={Uri.EscapeDataString(userMessage)}&top_k=3";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                AttachAuth(req, backend);
                using var response = await _http.SendAsync(req).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("memories", out var memories))
                    {
                        var retrieved = new List<string>();
                        foreach (var mem in memories.EnumerateArray())
                        {
                            var content = mem.GetProperty("content").GetString() ?? "";
                            if (!string.IsNullOrEmpty(content))
                                retrieved.Add(content);
                        }
                        _cachedEpisodicMemories = retrieved;
                    }
                }
            }
            catch
            {
                // Timeout or error — use cached episodic memories
            }
        }

        context.RecentTopics = _cachedEpisodicMemories.Take(5).ToList();

        return context;
    }

    /// <summary>
    /// Fire-and-forget: submits a conversation turn to Python for memory extraction.
    /// Does not block the chat response.
    /// </summary>
    public async Task SubmitForExtraction(
        string userMessage,
        string assistantResponse,
        bool turnHadUntrustedData = false)
    {
        // Single-track V7 mode: route Pet Chat extraction through Option A PreferenceExtractionService -> assistant.db
        if (_preferenceExtractor != null)
        {
            try
            {
                await _preferenceExtractor.IngestTurnAsync(
                    userMessage,
                    assistantResponse,
                    turnHadUntrustedData: turnHadUntrustedData).ConfigureAwait(false);
            }
            catch
            {
                // Non-critical
            }
            return;
        }

        var backend = _getBackend();
        if (backend is not { IsReady: true })
            return;

        try
        {
            var payload = new
            {
                user_message = userMessage,
                assistant_response = assistantResponse,
                tainted = turnHadUntrustedData
            };
            using var content = new StringContent(
                JsonSerializer.Serialize(payload, JsonOpts),
                Encoding.UTF8,
                "application/json");
            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{backend.Port}/memory/extract")
            {
                Content = content
            };
            AttachAuth(req, backend);

            using var extractHttp = CreateHttpClient(TimeSpan.FromSeconds(10));
            using var _ = await extractHttp.SendAsync(req).ConfigureAwait(false);
        }
        catch
        {
            // Non-critical — extraction failure is silent
        }
    }

    /// <summary>
    /// Submits pending observations to Python for distillation into episodic memories.
    /// Called periodically (every 30 minutes) by a timer.
    /// </summary>
    public async Task SubmitObservationsAsync()
    {
        var backend = _getBackend();
        if (backend is not { IsReady: true })
            return;

        var pending = _observationBuffer.GetPending();
        if (pending.Count == 0)
            return;

        try
        {
            var payload = new
            {
                observations = pending.Select(o => new
                {
                    id = o.Id,
                    timestamp = o.Timestamp,
                    source = o.Source,
                    content = o.Content,
                    activity_context = o.ActivityContext
                }).ToList()
            };

            using var content = new StringContent(
                JsonSerializer.Serialize(payload, JsonOpts),
                Encoding.UTF8,
                "application/json");
            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{backend.Port}/memory/distill")
            {
                Content = content
            };
            AttachAuth(req, backend);

            using var distillHttp = CreateHttpClient(TimeSpan.FromSeconds(15));
            using var response = await distillHttp.SendAsync(req).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var processedIds = pending.Select(o => o.Id).ToList();
                _observationBuffer.ClearProcessed(processedIds);
            }
        }
        catch
        {
            // Non-critical — will retry next cycle
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _http.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Reloads core and procedural memory from disk.
    /// Call after Python backend updates local files.
    /// </summary>
    public void ReloadLocalMemory()
    {
        _coreMemory.Load();
        _proceduralMemory.Load();
    }

    private static string FormatEvent(ScheduledEvent ev)
    {
        if (DateTime.TryParse(ev.Date, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var eventDate))
        {
            var diff = (eventDate.Date - DateTime.UtcNow.Date).Days;
            var daysUntil = diff switch
            {
                0 => "(today)",
                1 => "(tomorrow)",
                _ => $"(in {diff} days)"
            };
            return $"{ev.Event}: {ev.Date} {daysUntil}";
        }
        return $"{ev.Event}: {ev.Date}";
    }
}
