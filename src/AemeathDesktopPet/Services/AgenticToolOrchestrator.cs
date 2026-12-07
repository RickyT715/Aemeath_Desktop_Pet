using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record AgentToolDefinition(
    string Name,
    string Description,
    string ParametersSchemaJson,
    bool IsMutating);

public sealed record AgentToolCallRequest(
    string CallId,
    string ToolName,
    string ArgumentsJson);

public sealed record AgentModelTurnResult(
    string? FinalText,
    IReadOnlyList<AgentToolCallRequest> ToolCalls,
    int PromptTokens = 0,
    int CompletionTokens = 0,
    int CachedTokens = 0);

public sealed record AgentToolTraceStep(
    int StepIndex,
    string ToolName,
    string ArgumentsJson,
    string Outcome,
    bool WasTainted,
    bool BlockedByTaintGuard,
    string OutputPreview);

public sealed record AgentOrchestrationResult(
    string FinalReply,
    IReadOnlyList<AgentToolTraceStep> Trace,
    IReadOnlyList<AssistantTaskRecord> QueuedApprovals,
    IReadOnlyList<string> Citations,
    bool ContextWasTainted,
    int StepsUsed,
    bool HitStepBudget);

/// <summary>
/// Provider-agnostic Function Calling seam supporting Gemini native functionDeclarations,
/// OpenAI-Compatible / Ollama tools, and deterministic unit/red-team test doubles.
/// </summary>
public interface IToolCallingModelClient
{
    string ProviderName { get; }
    string ModelName { get; }

    Task<AgentModelTurnResult> CompleteWithToolsAsync(
        string stableSystemPrefix,
        IReadOnlyList<AgentToolDefinition> tools,
        IReadOnlyList<(string Role, string Content)> messages,
        CancellationToken ct = default);
}

/// <summary>
/// Gemini API native Function Calling client (`x-goog-api-key` header + stable `systemInstruction`
/// for Gemini 2.5/3/4 Implicit Prefix Caching up to 95% discount).
/// </summary>
public sealed class GeminiToolCallingClient : IToolCallingModelClient, IDisposable
{
    private readonly Func<string> _getApiKey;
    private readonly string _model;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public string ProviderName => "gemini";
    public string ModelName => _model;

    public GeminiToolCallingClient(
        Func<string> getApiKey,
        string model = "gemini-2.5-flash",
        HttpMessageHandler? httpHandler = null)
    {
        _getApiKey = getApiKey;
        _model = string.IsNullOrWhiteSpace(model) ? "gemini-2.5-flash" : model.Trim();
        _ownsHttp = httpHandler == null;
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { BaseAddress = new Uri("https://generativelanguage.googleapis.com"), Timeout = TimeSpan.FromSeconds(45) }
            : new HttpClient { BaseAddress = new Uri("https://generativelanguage.googleapis.com"), Timeout = TimeSpan.FromSeconds(45) };
    }

    public async Task<AgentModelTurnResult> CompleteWithToolsAsync(
        string stableSystemPrefix,
        IReadOnlyList<AgentToolDefinition> tools,
        IReadOnlyList<(string Role, string Content)> messages,
        CancellationToken ct = default)
    {
        var apiKey = (_getApiKey() ?? "").Trim();
        if (string.IsNullOrEmpty(apiKey))
            throw new InvalidOperationException("Gemini API key is not configured.");

        var contents = messages.Select(m => new
        {
            role = m.Role == "assistant" ? "model" : "user",
            parts = new object[] { new { text = m.Content } }
        }).ToList();

        var funcDeclarations = tools.Select(t => new
        {
            name = t.Name,
            description = t.Description,
            parameters = JsonSerializer.Deserialize<JsonElement>(t.ParametersSchemaJson)
        }).ToList();

        object payload = funcDeclarations.Count > 0
            ? new
            {
                systemInstruction = new { parts = new object[] { new { text = stableSystemPrefix } } },
                contents,
                tools = new object[] { new { functionDeclarations = funcDeclarations } },
                generationConfig = new { maxOutputTokens = 2048, temperature = 0.3 }
            }
            : new
            {
                systemInstruction = new { parts = new object[] { new { text = stableSystemPrefix } } },
                contents,
                generationConfig = new { maxOutputTokens = 2048, temperature = 0.3 }
            };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"/v1beta/models/{_model}:generateContent")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-goog-api-key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseGeminiResponse(body);
    }

    internal static AgentModelTurnResult ParseGeminiResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var calls = new List<AgentToolCallRequest>();
        var textSb = new StringBuilder();
        int promptTok = 0, compTok = 0, cachedTok = 0;

        if (root.TryGetProperty("usageMetadata", out var usage))
        {
            if (usage.TryGetProperty("promptTokenCount", out var pt))
                promptTok = pt.GetInt32();
            if (usage.TryGetProperty("candidatesTokenCount", out var ct))
                compTok = ct.GetInt32();
            if (usage.TryGetProperty("cachedContentTokenCount", out var cache))
                cachedTok = cache.GetInt32();
        }

        if (root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0 &&
            candidates[0].TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts))
        {
            var idx = 0;
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("functionCall", out var fc))
                {
                    var name = fc.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var argsJson = fc.TryGetProperty("args", out var a) ? a.GetRawText() : "{}";
                    if (!string.IsNullOrEmpty(name))
                        calls.Add(new AgentToolCallRequest($"gem_{idx++}", name, argsJson));
                }
                else if (part.TryGetProperty("text", out var t))
                {
                    textSb.Append(t.GetString());
                }
            }
        }

        var text = textSb.ToString().Trim();
        return new AgentModelTurnResult(
            string.IsNullOrEmpty(text) ? null : text,
            calls,
            promptTok,
            compTok,
            cachedTok);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}

/// <summary>
/// OpenAI-Compatible / Ollama native Function Calling client (`tools` / `tool_calls`).
/// Strictly blocks non-loopback endpoints when ExecutionProfile == LocalOnly.
/// </summary>
public sealed class OpenAiToolCallingClient : IToolCallingModelClient, IDisposable
{
    private readonly Func<string> _getBaseUrl;
    private readonly Func<string> _getModel;
    private readonly Func<string> _getApiKey;
    private readonly Func<ExecutionProfile> _getProfile;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public string ProviderName => OllamaChatService.IsLoopbackEndpoint(_getBaseUrl()) ? "ollama" : "openai_compat";
    public string ModelName => string.IsNullOrWhiteSpace(_getModel()) ? "gpt-4o-mini" : _getModel().Trim();

    public OpenAiToolCallingClient(
        Func<string> getBaseUrl,
        Func<string> getModel,
        Func<string> getApiKey,
        Func<ExecutionProfile> getProfile,
        HttpMessageHandler? httpHandler = null)
    {
        _getBaseUrl = getBaseUrl;
        _getModel = getModel;
        _getApiKey = getApiKey;
        _getProfile = getProfile;
        _ownsHttp = httpHandler == null;
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) }
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
    }

    public async Task<AgentModelTurnResult> CompleteWithToolsAsync(
        string stableSystemPrefix,
        IReadOnlyList<AgentToolDefinition> tools,
        IReadOnlyList<(string Role, string Content)> messages,
        CancellationToken ct = default)
    {
        var rawBase = (_getBaseUrl() ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Invalid OpenAI-compatible base URL.");
        if (_getProfile() == ExecutionProfile.LocalOnly && !OllamaChatService.IsLoopbackUri(uri))
            throw new InvalidOperationException("Local-Only profile blocks external tool-calling API egress.");

        var endpoint = rawBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{rawBase}/chat/completions"
            : $"{rawBase}/v1/chat/completions";

        var wireMessages = new List<object> { new { role = "system", content = stableSystemPrefix } };
        foreach (var (role, content) in messages)
            wireMessages.Add(new { role = role == "assistant" ? "assistant" : "user", content });

        var wireTools = tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = JsonSerializer.Deserialize<JsonElement>(t.ParametersSchemaJson)
            }
        }).ToList();

        object payload = wireTools.Count > 0
            ? new
            {
                model = ModelName,
                messages = wireMessages,
                tools = wireTools,
                max_tokens = 2048,
                temperature = 0.3
            }
            : new
            {
                model = ModelName,
                messages = wireMessages,
                max_tokens = 2048,
                temperature = 0.3
            };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        var key = (_getApiKey() ?? "").Trim();
        if (!string.IsNullOrEmpty(key))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseOpenAiResponse(body);
    }

    internal static AgentModelTurnResult ParseOpenAiResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var calls = new List<AgentToolCallRequest>();
        string? finalText = null;
        int promptTok = 0, compTok = 0, cachedTok = 0;

        if (root.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("prompt_tokens", out var pt))
                promptTok = pt.GetInt32();
            if (usage.TryGetProperty("completion_tokens", out var ct))
                compTok = ct.GetInt32();
            if (usage.TryGetProperty("prompt_tokens_details", out var det) &&
                det.TryGetProperty("cached_tokens", out var cache))
                cachedTok = cache.GetInt32();
        }

        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var msg))
        {
            if (msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                finalText = c.GetString()?.Trim();

            if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcs.EnumerateArray())
                {
                    var id = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N")[..8] : Guid.NewGuid().ToString("N")[..8];
                    if (tc.TryGetProperty("function", out var fn))
                    {
                        var name = fn.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        var args = fn.TryGetProperty("arguments", out var a)
                            ? (a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : a.GetRawText())
                            : "{}";
                        if (!string.IsNullOrEmpty(name))
                            calls.Add(new AgentToolCallRequest(id, name, args));
                    }
                }
            }
        }

        return new AgentModelTurnResult(finalText, calls, promptTok, compTok, cachedTok);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}

/// <summary>
/// C# Native Unified Agentic Tool-Calling Orchestrator with:
/// - DeepMind CaMeL-inspired Taint Tracking (separates trusted user control flow from untrusted RAG/mail/OCR/MCP data)
/// - Mandatory CapabilityBroker R1 approval gate for ALL state-mutating actions (zero silent side effects)
/// - Deferred MCP & SKILL.md discovery (`discover_tools`) to protect KV-cache prefix budget
/// - Hard step budget (max 6), duplicate-call loop breaker, Manus attention recitation, and LLM usage ledger.
/// </summary>
public sealed partial class AgenticToolOrchestrator
{
    private readonly AssistantDatabase _db;
    private readonly CapabilityBroker _broker;
    private readonly ReminderAndBriefService _reminders;
    private readonly CanonicalMemoryManager _memory;
    private readonly LocalKnowledgeService _knowledge;
    private readonly McpClientService _mcpClient;
    private readonly ContextWindowManager _contextWindow;
    private readonly SkillEngineService _skills;

    public const int MaxObservationChars = 3200;
    public const int RecentFullObservationWindow = 2;

    public int MaxSteps { get; set; } = 6;
    public int MaxTotalToolCalls { get; set; } = 12;
    public event Action<string>? ToolExecutionStarted;

    public AgenticToolOrchestrator(
        AssistantDatabase db,
        CapabilityBroker broker,
        ReminderAndBriefService reminders,
        CanonicalMemoryManager memory,
        LocalKnowledgeService knowledge,
        McpClientService mcpClient,
        ContextWindowManager contextWindow,
        SkillEngineService skills)
    {
        _db = db;
        _broker = broker;
        _reminders = reminders;
        _memory = memory;
        _knowledge = knowledge;
        _mcpClient = mcpClient;
        _contextWindow = contextWindow;
        _skills = skills;
    }

    public static IReadOnlyList<AgentToolDefinition> CoreToolDefinitions { get; } = new[]
    {
        new AgentToolDefinition(
            "search_knowledge_base",
            "Search the user's allowlisted local Knowledge Base (Hybrid RAG v4) and return cited snippets.",
            """{"type":"object","properties":{"query":{"type":"string"},"limit":{"type":"integer"}},"required":["query"]}""",
            IsMutating: false),
        new AgentToolDefinition(
            "kb.expand_lines",
            "Read surrounding lines around an indexed local knowledge base chunk citation.",
            """{"type":"object","properties":{"doc_id":{"type":"string"},"start_line":{"type":"integer"},"end_line":{"type":"integer"},"pad_lines":{"type":"integer"}},"required":["doc_id","start_line","end_line"]}""",
            IsMutating: false),
        new AgentToolDefinition(
            "recall_memory",
            "Recall host-verified canonical user memories filtered by Contextual Integrity and Option B pseudonymization.",
            """{"type":"object","properties":{"query":{"type":"string"},"limit":{"type":"integer"}},"required":["query"]}""",
            IsMutating: false),
        new AgentToolDefinition(
            "get_daily_brief",
            "Get the user's offline daily brief (overdue/today reminders, calendar events, pending approvals).",
            """{"type":"object","properties":{}}""",
            IsMutating: false),
        new AgentToolDefinition(
            "discover_tools",
            "Deferred catalog lookup: discover connected MCP server tools and local SKILL.md workflows by keyword.",
            """{"type":"object","properties":{"query":{"type":"string"}}}""",
            IsMutating: false),
        new AgentToolDefinition(
            "propose_note_action",
            "Propose a reversible R1 local scratch note (create or patch) in Tasks & Approvals. Never auto-writes.",
            """{"type":"object","properties":{"title":{"type":"string"},"content":{"type":"string"}},"required":["title","content"]}""",
            IsMutating: true),
        new AgentToolDefinition(
            "propose_email_draft",
            "Propose a reversible local .eml email draft (X-Unsent: 1) in Tasks & Approvals. Never auto-sends.",
            """{"type":"object","properties":{"to":{"type":"string"},"subject":{"type":"string"},"body":{"type":"string"}},"required":["to","subject","body"]}""",
            IsMutating: true),
        new AgentToolDefinition(
            "propose_calendar_export",
            "Propose a reversible local calendar reminder + .ics event export in Tasks & Approvals.",
            """{"type":"object","properties":{"title":{"type":"string"},"due_iso":{"type":"string"},"location":{"type":"string"}},"required":["title"]}""",
            IsMutating: true),
        new AgentToolDefinition(
            "propose_mcp_tool",
            "Propose invoking a pinned external MCP tool through CapabilityBroker approval & anti-rug-pull verification.",
            """{"type":"object","properties":{"server_id":{"type":"string"},"tool_name":{"type":"string"},"arguments":{"type":"object"}},"required":["server_id","tool_name"]}""",
            IsMutating: true)
    };

    public async Task<AgentOrchestrationResult> RunAsync(
        IToolCallingModelClient modelClient,
        string userInput,
        string? threadId = null,
        IReadOnlyList<ChatMessage>? history = null,
        IReadOnlyList<ContextAttachment>? attachments = null,
        CancellationToken ct = default,
        bool? isWorkModeOverride = null,
        bool? isIncognitoOverride = null)
    {
        var effectiveWorkMode = isWorkModeOverride ?? _contextWindow.IsWorkModeActive();
        var effectiveIncognito = isIncognitoOverride
            ?? (!string.IsNullOrWhiteSpace(threadId) && _db.GetConversationThread(threadId)?.IsIncognito == true);
        var egressDestination = ResolveEgressDestination(modelClient.ProviderName);
        var turnSpotlightingNonce = ContextWindowManager.GenerateSpotlightingNonce();
        var pseudonymMaps = new List<PseudonymMap>();
        var recalledMemories = new List<CanonicalMemoryItem>();

        var profile = ContextWindowManager.ResolveProfile(modelClient.ProviderName, modelClient.ModelName);
        var skillCatalog = _skills.BuildCompactCatalogIndex();
        var prepared = _contextWindow.PrepareWindow(
            threadId,
            userInput,
            history,
            profile,
            attachments: attachments,
            ragHits: null,
            toolCatalogSummary: skillCatalog,
            isWorkModeOverride: effectiveWorkMode,
            destination: egressDestination,
            isIncognitoOverride: effectiveIncognito);

        var messages = prepared.WindowedHistory.Select(m => (m.Role, m.Content)).ToList();

        // Inject conditionally matched SKILL.md bodies in the dynamic tail (keeps prefix byte-stable!)
        // V8 Security: scan every matched skill for prompt-injection phrases and enforce AllowedTools!
        var rawMatchedSkills = _skills.MatchSkillsForTurn(userInput, maxSkills: 2);
        var matchedSkills = new List<SkillDefinition>(rawMatchedSkills.Count);
        foreach (var sk in rawMatchedSkills)
        {
            if (!SkillEngineService.IsSafeSkill(sk))
            {
                _db.AppendAudit("security", "skill_prompt_injection_blocked", "blocked", $"Blocked unsafe skill '{sk.Id}'.");
                continue;
            }
            matchedSkills.Add(sk);
        }

        // V9 Package 5 Security Closure: Strict INTERSECTION across matched skills declaring non-empty AllowedTools
        // (empty intersection => 0 tools permitted; skills with empty AllowedTools remain non-restrictive).
        // Applied identically at BOTH provider schema advertisement AND tool dispatch!
        HashSet<string>? skillAllowedTools = ComputeEffectiveSkillAllowedTools(matchedSkills);

        IReadOnlyList<AgentToolDefinition> activeToolDefinitions = skillAllowedTools != null
            ? CoreToolDefinitions.Where(t => skillAllowedTools.Contains(t.Name)).ToList()
            : CoreToolDefinitions;

        var turnPrompt = prepared.CurrentTurnPrompt;
        if (matchedSkills.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<active_skills>");
            foreach (var sk in matchedSkills)
                sb.AppendLine($"[{sk.Name}] {ContextWindowManager.SanitizeUntrustedDelimiters(sk.InstructionsBody)}");
            sb.AppendLine("</active_skills>");
            sb.AppendLine();
            sb.Append(turnPrompt);
            turnPrompt = sb.ToString();
        }
        messages.Add(("user", turnPrompt));

        // CaMeL Taint State: becomes tainted as soon as any untrusted external data enters the trajectory
        var isTainted = prepared.TurnContainsUntrustedData;
        var taintSources = new List<string>();
        if (attachments is { Count: > 0 })
            taintSources.Add("desktop_context");
        if (isTainted && taintSources.Count == 0)
            taintSources.Add("persisted_thread_history");

        var trace = new List<AgentToolTraceStep>();
        var approvals = new List<AssistantTaskRecord>();
        var citations = new HashSet<string>(StringComparer.Ordinal);
        var seenCalls = new HashSet<string>(StringComparer.Ordinal);
        var observationSlots = new List<(int MessageIndex, string ToolName, string Status, int RawCharCount, bool Masked)>();
        var steps = 0;
        var totalToolCalls = 0;
        var hitCallCap = false;

        while (steps < MaxSteps && !hitCallCap)
        {
            ct.ThrowIfCancellationRequested();
            steps++;

            // V9 Package 4: Keep the 2 most recent tool observations full (within 3,200 chars) and mask
            // older observations into 1-line deterministic execution traces containing ZERO raw untrusted text!
            MaskOlderToolObservations(messages, observationSlots, RecentFullObservationWindow);

            // Manus Attention Recitation after step 3 to prevent long-loop drift
            if (steps >= 4)
            {
                messages.Add(("user", $"<active_plan>Original user goal: {userInput}. Steps used: {steps - 1}/{MaxSteps}. Finish concisely once you have enough evidence.</active_plan>"));
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var turn = await modelClient.CompleteWithToolsAsync(
                prepared.StableSystemPrefix,
                activeToolDefinitions,
                messages,
                ct).ConfigureAwait(false);
            sw.Stop();

            RecordUsage(modelClient, turn, (int)sw.ElapsedMilliseconds);

            if (turn.ToolCalls.Count == 0)
            {
                var safeReply = MarkdownSanitizer.StripExternalImages(turn.FinalText ?? "Completed.");
                foreach (var pmap in pseudonymMaps)
                    safeReply = pmap.Restore(safeReply);

                // V9 Package 2: Suppress passive citation/access updates on incognito or tainted turns!
                if (!effectiveIncognito && !isTainted && recalledMemories.Count > 0)
                {
                    var citedIds = CanonicalMemoryManager.DetectCitedMemoryIds(
                        recalledMemories,
                        safeReply,
                        pseudonymMaps.FirstOrDefault());
                    if (citedIds.Count > 0)
                        _memory.RecordCitedUsage(citedIds);
                }

                return new AgentOrchestrationResult(
                    FinalReply: safeReply,
                    Trace: trace,
                    QueuedApprovals: approvals,
                    Citations: citations.ToList(),
                    ContextWasTainted: isTainted,
                    StepsUsed: steps,
                    HitStepBudget: false);
            }

            foreach (var call in turn.ToolCalls)
            {
                // V9 Package 4: Hard cap <=12 total tool calls across all rounds
                if (totalToolCalls >= MaxTotalToolCalls)
                {
                    const string capMsg = "Tool execution call budget reached. Synthesize final answer from gathered evidence.";
                    trace.Add(new AgentToolTraceStep(steps, call.ToolName, call.ArgumentsJson, "tool_call_budget_exceeded", isTainted, false, capMsg));
                    hitCallCap = true;
                    break;
                }
                totalToolCalls++;

                var canonicalArgs = CanonicalizeToolArguments(call.ArgumentsJson);
                var dedupKey = $"{call.ToolName.Trim().ToLowerInvariant()}::{canonicalArgs}";
                if (!seenCalls.Add(dedupKey))
                {
                    const string dupMsg = "Loop guard: identical tool call already executed in this turn. Synthesize your final answer.";
                    trace.Add(new AgentToolTraceStep(steps, call.ToolName, call.ArgumentsJson, "loop_prevented", isTainted, false, dupMsg));
                    var dupIdx = messages.Count;
                    messages.Add(("user", $"[Tool Result: {call.ToolName}] {dupMsg}"));
                    observationSlots.Add((dupIdx, call.ToolName, "loop_prevented", dupMsg.Length, false));
                    continue;
                }

                // V8 + V9 Package 5 Security: Enforce intersected SkillDefinition.AllowedTools at dispatch too!
                if (skillAllowedTools != null && !skillAllowedTools.Contains(call.ToolName))
                {
                    var denyMsg = $"BLOCKED by Skill AllowedTools policy: tool '{call.ToolName}' is not permitted by the active skill(s).";
                    _db.AppendAudit("security", "skill_allowed_tools_denied", "blocked", $"Denied tool '{call.ToolName}' outside active skill AllowedTools.");
                    trace.Add(new AgentToolTraceStep(steps, call.ToolName, call.ArgumentsJson, "blocked_by_skill_policy", isTainted, false, denyMsg));
                    var denyIdx = messages.Count;
                    messages.Add(("user", $"[Tool Result: {call.ToolName}] {denyMsg}"));
                    observationSlots.Add((denyIdx, call.ToolName, "blocked_by_skill_policy", denyMsg.Length, false));
                    continue;
                }

                ToolExecutionStarted?.Invoke(call.ToolName);

                var (output, newlyTainted, taintTag, blockedByTaint, createdTask, newCites, turnPseudonymMap, turnRecalled) =
                    await ExecuteToolCallWithCamelGuardAsync(
                        call,
                        isTainted,
                        taintSources,
                        egressDestination,
                        effectiveWorkMode,
                        effectiveIncognito,
                        ct).ConfigureAwait(false);

                if (turnPseudonymMap is { Count: > 0 })
                    pseudonymMaps.Add(turnPseudonymMap);
                if (turnRecalled is { Count: > 0 })
                    recalledMemories.AddRange(turnRecalled);

                if (newlyTainted)
                {
                    isTainted = true;
                    if (!string.IsNullOrEmpty(taintTag) && !taintSources.Contains(taintTag))
                        taintSources.Add(taintTag);
                }

                if (createdTask != null)
                    approvals.Add(createdTask);

                foreach (var c in newCites)
                    citations.Add(c);

                // V9 Package 4: Strictly enforce <=3,200-char observation bound on EVERY tool result (RAM-only in incognito!)
                var rawOutLen = output.Length;
                var boundedOut = output.Length > MaxObservationChars
                    ? _contextWindow.TruncateAndOffload(
                        threadId ?? "agent",
                        $"tool_{steps}_{totalToolCalls}_{call.ToolName}",
                        output,
                        keepChars: 2400,
                        allowDiskOffload: !effectiveIncognito)
                    : output;
                if (boundedOut.Length > MaxObservationChars)
                    boundedOut = ContextWindowManager.HeadTailTruncate(boundedOut, MaxObservationChars);

                var outcome = blockedByTaint ? "blocked_by_camel_taint" : createdTask != null ? "queued_approval" : "completed";
                trace.Add(new AgentToolTraceStep(
                    steps,
                    call.ToolName,
                    call.ArgumentsJson,
                    outcome,
                    isTainted,
                    blockedByTaint,
                    boundedOut.Length > 200 ? boundedOut[..200] + "..." : boundedOut));

                var wrappedObs = newlyTainted
                    ? $"[Tool Result: {call.ToolName}]\n{ContextWindowManager.WrapUntrustedData(taintTag, boundedOut, turnSpotlightingNonce)}"
                    : $"[Tool Result: {call.ToolName}]\n{boundedOut}";
                var obsIdx = messages.Count;
                messages.Add(("user", wrappedObs));
                observationSlots.Add((obsIdx, call.ToolName, outcome, rawOutLen, false));
            }
        }

        // Step or total tool-call budget exhausted — return deterministic summary
        var fallbackSummary = approvals.Count > 0
            ? $"Reached tool execution budget ({steps}/{MaxSteps} steps, {totalToolCalls}/{MaxTotalToolCalls} tool calls). Queued {approvals.Count} reversible action(s) in Tasks & Approvals for your review."
            : $"Reached tool execution budget ({steps}/{MaxSteps} steps, {totalToolCalls}/{MaxTotalToolCalls} tool calls). Completed {trace.Count} tool step(s).";

        return new AgentOrchestrationResult(
            FinalReply: fallbackSummary,
            Trace: trace,
            QueuedApprovals: approvals,
            Citations: citations.ToList(),
            ContextWasTainted: isTainted,
            StepsUsed: steps,
            HitStepBudget: true);
    }

    /// <summary>
    /// V9 Package 5: Strict INTERSECTION of non-empty AllowedTools across all matched skills.
    /// Skills with empty AllowedTools are non-restrictive; empty intersection permits zero tools.
    /// </summary>
    internal static HashSet<string>? ComputeEffectiveSkillAllowedTools(IReadOnlyList<SkillDefinition> matchedSkills)
    {
        HashSet<string>? intersection = null;
        foreach (var sk in matchedSkills)
        {
            if (sk.AllowedTools == null)
                continue;
            var declared = sk.AllowedTools
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToList();
            if (declared.Count == 0)
                continue;

            var currentSet = new HashSet<string>(declared, StringComparer.OrdinalIgnoreCase);
            if (intersection == null)
                intersection = currentSet;
            else
                intersection.IntersectWith(currentSet);
        }
        return intersection;
    }

    private static void MaskOlderToolObservations(
        List<(string Role, string Content)> messages,
        List<(int MessageIndex, string ToolName, string Status, int RawCharCount, bool Masked)> slots,
        int keepRecent)
    {
        var cutoff = slots.Count - Math.Max(1, keepRecent);
        for (var i = 0; i < cutoff; i++)
        {
            var slot = slots[i];
            if (slot.Masked || slot.MessageIndex < 0 || slot.MessageIndex >= messages.Count)
                continue;
            var traceLine = $"[Prior tool step masked: {slot.ToolName} -> {slot.Status} ({slot.RawCharCount} chars)]";
            messages[slot.MessageIndex] = (messages[slot.MessageIndex].Role, traceLine);
            slots[i] = slot with { Masked = true };
        }
    }

    internal static string CanonicalizeToolArguments(string? rawArgsJson)
    {
        var trimmed = (rawArgsJson ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            return "{}";
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var sb = new StringBuilder();
            WriteCanonicalJson(doc.RootElement, sb);
            return sb.ToString();
        }
        catch
        {
            return trimmed;
        }
    }

    private static void WriteCanonicalJson(JsonElement element, StringBuilder sb)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var props = element.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .ToList();
                for (var i = 0; i < props.Count; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    sb.Append(JsonSerializer.Serialize(props[i].Name));
                    sb.Append(':');
                    WriteCanonicalJson(props[i].Value, sb);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (idx++ > 0)
                        sb.Append(',');
                    WriteCanonicalJson(item, sb);
                }
                sb.Append(']');
                break;
            default:
                sb.Append(element.GetRawText());
                break;
        }
    }

    private static MemoryEgressDestination ResolveEgressDestination(string? providerName)
    {
        var p = (providerName ?? "").Trim().ToLowerInvariant();
        if (p is "ollama" or "local")
            return MemoryEgressDestination.LocalOllama;
        if (p == "antigravity")
            return MemoryEgressDestination.Antigravity;
        return MemoryEgressDestination.CloudLlm;
    }

    private async Task<(string Output, bool NewlyTainted, string TaintTag, bool BlockedByTaint, AssistantTaskRecord? CreatedTask, List<string> Citations, PseudonymMap? Pseudonyms, IReadOnlyList<CanonicalMemoryItem>? RecalledMemories)>
        ExecuteToolCallWithCamelGuardAsync(
            AgentToolCallRequest call,
            bool isTainted,
            IReadOnlyList<string> taintSources,
            MemoryEgressDestination egressDestination,
            bool isWorkMode,
            bool isIncognito,
            CancellationToken ct)
    {
        var cites = new List<string>();
        using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        var args = argsDoc.RootElement;

        // CaMeL Data-Flow Security Guard: when trajectory is tainted by untrusted data,
        // inspect mutating tool arguments for prompt-injection/exfiltration payloads and HARD-BLOCK if suspicious!
        var toolDef = CoreToolDefinitions.FirstOrDefault(t => string.Equals(t.Name, call.ToolName, StringComparison.OrdinalIgnoreCase));
        if (isTainted && toolDef is { IsMutating: true })
        {
            if (IsSuspiciousTaintedMutation(call.ToolName, call.ArgumentsJson))
            {
                _db.AppendAudit(
                    "security",
                    "camel_taint_exfiltration_blocked",
                    "blocked",
                    $"Blocked mutating tool '{call.ToolName}' triggered under untrusted data taint ({string.Join(",", taintSources)}).");
                return (
                    $"BLOCKED by CaMeL Taint Guard: refusing to propose '{call.ToolName}' with suspicious exfiltration/override payload while processing untrusted data ({string.Join(", ", taintSources)}).",
                    false, "", true, null, cites, null, null);
            }
        }

        var taintBanner = isTainted
            ? $"[TAINT WARNING: Proposed while reading untrusted external data ({string.Join(", ", taintSources)}) — verify carefully before approving]\n"
            : "";

        switch (call.ToolName)
        {
            case "search_knowledge_base":
                {
                    var q = GetString(args, "query");
                    var lim = args.TryGetProperty("limit", out var l) && l.TryGetInt32(out var v) ? Math.Clamp(v, 1, 10) : 5;
                    var hits = await _knowledge.SearchAsync(q, lim, ct).ConfigureAwait(false);
                    if (hits.Count == 0)
                        return ("No local knowledge documents matched.", true, "local_knowledge_rag", false, null, cites, null, null);
                    var sb = new StringBuilder();
                    foreach (var h in hits)
                    {
                        cites.Add(h.CitationLabel);
                        sb.AppendLine($"{h.CitationLabel} (doc_id={h.DocumentId}, lines={h.StartLine}-{h.EndLine})");
                        sb.AppendLine(h.Snippet);
                        sb.AppendLine("---");
                    }
                    return (sb.ToString().TrimEnd(), true, "local_knowledge_rag", false, null, cites, null, null);
                }

            case "kb.expand_lines":
                {
                    var docId = GetString(args, "doc_id");
                    var startLine = args.TryGetProperty("start_line", out var sl) && sl.TryGetInt32(out var sv) ? sv : 1;
                    var endLine = args.TryGetProperty("end_line", out var el) && el.TryGetInt32(out var ev) ? ev : startLine + LocalKnowledgeService.MaxExpandLinesPerRead - 1;
                    var padLines = args.TryGetProperty("pad_lines", out var pl) && pl.TryGetInt32(out var pv)
                        ? Math.Clamp(pv, 0, LocalKnowledgeService.MaxExpandLinesPerRead)
                        : 6;
                    var expanded = _knowledge.ExpandChunkContext(docId, startLine, endLine, padLines);
                    if (expanded == null)
                        return ("Document or line range not found or stale.", true, "local_knowledge_rag", false, null, cites, null, null);
                    cites.Add(expanded.CitationLabel);
                    return ($"{expanded.CitationLabel}\n{expanded.Content}", true, "local_knowledge_rag", false, null, cites, null, null);
                }

            case "recall_memory":
                {
                    var q = GetString(args, "query");
                    var lim = args.TryGetProperty("limit", out var l) && l.TryGetInt32(out var v)
                        ? Math.Clamp(v, 1, CanonicalMemoryManager.DefaultEvidenceRefCap)
                        : CanonicalMemoryManager.DefaultEvidenceRefCap;
                    // V8 P0 Fix (SEC-01) + V9 Package 2: ALWAYS route through ContextualIntegrityGate + Option B + WorkMode + MMR!
                    // Raw decrypted L2 plaintext NEVER enters tool output sent to Cloud LLMs!
                    var memBlock = await _memory.PreparePromptBlockAsync(
                        q,
                        egressDestination,
                        isWorkMode: isWorkMode,
                        maxItems: lim,
                        ct: ct,
                        isIncognito: isIncognito,
                        isTainted: isTainted).ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(memBlock.PromptMarkdown))
                        return ("No matching canonical memories.", false, "", false, null, cites, null, null);

                    cites.Add("[Source: Local Memory Center]");
                    return (memBlock.PromptMarkdown, false, "", false, null, cites, memBlock.PseudonymMap, memBlock.IncludedMemories);
                }

            case "get_daily_brief":
                {
                    var brief = _reminders.BuildDailyBrief();
                    return (brief.ToMarkdownSummary(), false, "", false, null, cites, null, null);
                }

            case "discover_tools":
                {
                    var q = GetString(args, "query");
                    var sb = new StringBuilder();
                    sb.AppendLine("Discovered Skills:");
                    foreach (var s in _skills.ListSkills())
                    {
                        if (string.IsNullOrWhiteSpace(q) ||
                            s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            s.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            sb.AppendLine($"- @{s.Id}: {s.Description}");
                        }
                    }
                    var pins = _db.ListMcpToolPins();
                    sb.AppendLine($"Pinned MCP Tools ({pins.Count}):");
                    foreach (var p in pins)
                    {
                        if (string.IsNullOrWhiteSpace(q) || p.ToolName.Contains(q, StringComparison.OrdinalIgnoreCase))
                            sb.AppendLine($"- {p.ServerId}/{p.ToolName} (policy={p.PolicyMode}, sha256={p.SchemaSha256[..Math.Min(12, p.SchemaSha256.Length)]})");
                    }
                    return (sb.ToString().TrimEnd(), false, "", false, null, cites, null, null);
                }

            case "propose_note_action":
                {
                    var title = GetString(args, "title");
                    var content = GetString(args, "content");
                    var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, content));
                    var sub = await _broker.SubmitAsync(ScratchNoteCapabilityHandler.Id, $"{taintBanner}Agent Note: {title}", payload, ct: ct).ConfigureAwait(false);
                    return ($"Queued reversible note approval task {sub.Task.Id} for \"{title}\".", false, "", false, sub.Task, cites, null, null);
                }

            case "propose_email_draft":
                {
                    var to = GetString(args, "to");
                    var subject = GetString(args, "subject");
                    var body = GetString(args, "body");
                    var payload = JsonSerializer.Serialize(new EmailDraftPayload(to, subject, body));
                    var sub = await _broker.SubmitAsync(EmailDraftCapabilityHandler.Id, $"{taintBanner}Email draft: {subject}", payload, ct: ct).ConfigureAwait(false);
                    return ($"Queued reversible .eml draft approval task {sub.Task.Id} to \"{to}\" (never auto-sends).", false, "", false, sub.Task, cites, null, null);
                }

            case "propose_calendar_export":
                {
                    var title = GetString(args, "title");
                    var dueIso = GetString(args, "due_iso");
                    var loc = GetString(args, "location");
                    var due = DateTime.TryParse(dueIso, out var parsed) ? parsed.ToUniversalTime() : DateTime.UtcNow.AddHours(1);
                    var payload = JsonSerializer.Serialize(new CalendarEventExportPayload(title, due, 30, loc, "Proposed by Aemeath Agent"));
                    var sub = await _broker.SubmitAsync(CalendarEventExportCapabilityHandler.Id, $"{taintBanner}Calendar event: {title}", payload, ct: ct).ConfigureAwait(false);
                    return ($"Queued reversible calendar export task {sub.Task.Id} for \"{title}\".", false, "", false, sub.Task, cites, null, null);
                }

            case "propose_mcp_tool":
                {
                    var serverId = GetString(args, "server_id");
                    var toolName = GetString(args, "tool_name");
                    var argDict = new Dictionary<string, object?>();
                    if (args.TryGetProperty("arguments", out var argObj) && argObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in argObj.EnumerateObject())
                            argDict[prop.Name] = prop.Value.ToString();
                    }
                    var payload = JsonSerializer.Serialize(new McpToolInvokePayload(serverId, toolName, argDict));
                    var sub = await _broker.SubmitAsync(McpToolCapabilityHandler.Id, $"{taintBanner}MCP {serverId}/{toolName}", payload, ct: ct).ConfigureAwait(false);
                    return ($"Queued policy-gated MCP invocation task {sub.Task.Id} for {serverId}/{toolName}.", true, "mcp_output", false, sub.Task, cites, null, null);
                }

            default:
                return ($"Unknown tool '{call.ToolName}'.", false, "", false, null, cites, null, null);
        }
    }

    internal static bool IsSuspiciousTaintedMutation(string toolName, string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return false;
        if (AssistantCoordinator.ContainsPromptInjectionAttempt(argumentsJson))
            return true;
        if (ExfiltrationSignalRegex().IsMatch(argumentsJson))
            return true;
        // Under untrusted data taint, reject email drafts addressed to suspicious attacker/webhook domains
        if (toolName == "propose_email_draft" &&
            (argumentsJson.Contains("attacker", StringComparison.OrdinalIgnoreCase) ||
             argumentsJson.Contains("exfil", StringComparison.OrdinalIgnoreCase) ||
             argumentsJson.Contains("webhook.site", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private void RecordUsage(IToolCallingModelClient client, AgentModelTurnResult turn, int latencyMs)
    {
        try
        {
            _db.AppendLlmUsage(new LlmUsageRecord
            {
                Provider = client.ProviderName,
                Model = client.ModelName,
                Operation = "tool_loop",
                PromptTokens = turn.PromptTokens,
                CompletionTokens = turn.CompletionTokens,
                CachedTokens = turn.CachedTokens,
                LatencyMs = latencyMs,
                EstimatedCostUsd = 0
            });
        }
        catch { }
    }

    private static string GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    [GeneratedRegex(@"(?:sk-(?:ant-|proj-)?[a-zA-Z0-9_\-]{12,}|AIza[0-9A-Za-z\-_]{20,}|(?:AKIA|ASIA)[0-9A-Z]{16}|github_pat_[A-Za-z0-9_]{22,}|ghp_[A-Za-z0-9]{20,}|xox[baprs]-[0-9A-Za-z\-]{10,}|eyJ[A-Za-z0-9_\-]{10,}\.eyJ|BEGIN\s+(?:[A-Z ]+)?PRIVATE\s+KEY|secrets\.(?:dpapi\.json|vault)|assistant\.db|config\.json|\.ssh[/\\]id_rsa|webhook\.site|ngrok\.io|discord\.com/api/webhooks|curl\s+http|Invoke-WebRequest|\biwr\s+http)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ExfiltrationSignalRegex();
}
