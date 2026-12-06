using System.Text.Json;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services.McpServer;

/// <summary>
/// MCP server tools exposing both Aemeath's personal assistant capabilities
/// (read-only brief, KB search, canonical memory search, reversible note proposals)
/// and pet companion interactions via standard MCP JSON-RPC 2.0.
/// </summary>
public static class AemeathPetTools
{
    private static StatsService? _stats;
    private static BehaviorEngine? _behavior;
    private static Action<string>? _sendChat;
    private static AssistantHost? _host;

    public static void Initialize(StatsService stats, BehaviorEngine behavior, Action<string>? sendChat = null)
    {
        _stats = stats;
        _behavior = behavior;
        _sendChat = sendChat;
    }

    public static void InitializeAssistant(AssistantHost? host)
    {
        _host = host;
    }

    public static void ClearAssistantIfSame(AssistantHost host)
    {
        if (ReferenceEquals(_host, host))
            _host = null;
    }

    public static List<object> GetToolDefinitions() => new()
    {
        new
        {
            name = "get_pet_status",
            description = "Get the pet's current mood, energy, and affection levels",
            inputSchema = new { type = "object", properties = new { } }
        },
        new
        {
            name = "feed_pet",
            description = "Boost the pet's mood by the specified amount (1-100)",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    amount = new { type = "integer", description = "Amount to boost mood (1-100)", @default = 10 }
                }
            }
        },
        new
        {
            name = "play_animation",
            description = "Make the pet perform any of the 41 PetState animations (or aliases like wave, laugh, sing, fly, sleep, happy, dance, code, type, drink, tea, coffee, hack, bye, blush, shy, read, yawn, stretch, celebrate)",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    animation = new { type = "string", description = "PetState name (41 states) or friendly alias" }
                },
                required = new[] { "animation" }
            }
        },
        new
        {
            name = "send_message",
            description = "Send a message to the pet's chat",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    message = new { type = "string", description = "Message to send" }
                },
                required = new[] { "message" }
            }
        },
        new
        {
            name = "get_daily_brief",
            description = "Read-only: Get Aemeath's offline daily brief (overdue & today's reminders, calendar feed, counts)",
            inputSchema = new { type = "object", properties = new { } }
        },
        new
        {
            name = "search_knowledge_base",
            description = "Read-only: Search indexed allowlisted local knowledge documents with line-range citations",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Search query" },
                    limit = new { type = "integer", description = "Maximum hits (1-10)", @default = 5 }
                },
                required = new[] { "query" }
            }
        },
        new
        {
            name = "search_memories",
            description = "Read-only: Search Aemeath's canonical SQLite personal memory center",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Search keywords (empty for latest active memories)" }
                }
            }
        },
        new
        {
            name = "propose_scratch_note",
            description = "Propose a reversible local scratch note into Tasks & Approvals (never writes without explicit human approval)",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    title = new { type = "string", description = "Note title" },
                    content = new { type = "string", description = "Markdown body" }
                },
                required = new[] { "title", "content" }
            }
        }
    };

    public static string ExecuteTool(string toolName, JsonElement? arguments, AssistantHost? hostOverride = null)
    {
        var activeHost = hostOverride ?? _host;
        return toolName switch
        {
            "get_pet_status" => GetPetStatus(),
            "feed_pet" => FeedPet(arguments),
            "play_animation" => PlayAnimation(arguments),
            "send_message" => SendMessage(arguments),
            "get_daily_brief" => GetDailyBrief(activeHost),
            "search_knowledge_base" => SearchKnowledgeBase(arguments, activeHost),
            "search_memories" => SearchMemories(arguments, activeHost),
            "propose_scratch_note" => ProposeScratchNote(arguments, activeHost),
            _ => JsonSerializer.Serialize(new { error = $"Unknown tool: {toolName}" })
        };
    }

    /// <summary>
    /// Handles a single MCP JSON-RPC 2.0 request line (initialize, tools/list, tools/call).
    /// Returns null for notifications that do not require a response.
    /// </summary>
    public static string? HandleJsonRpcLine(string jsonLine, AssistantHost? hostOverride = null)
    {
        if (string.IsNullOrWhiteSpace(jsonLine))
            return null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonLine);
        }
        catch (JsonException ex)
        {
            return JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = (object?)null,
                error = new { code = -32700, message = $"Parse error: {ex.Message}" }
            });
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
            if (!root.TryGetProperty("id", out var idElem))
                return null; // Notification

            object idVal = idElem.ValueKind == JsonValueKind.Number && idElem.TryGetInt64(out var l)
                ? l
                : idElem.ToString();

            return DispatchJsonRpcMethod(root, method, idVal, hostOverride);
        }
    }

    private static string? DispatchJsonRpcMethod(JsonElement root, string method, object idVal, AssistantHost? hostOverride)
    {
        switch (method)
        {
            case "initialize":
                return JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = idVal,
                    result = new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "AemeathPersonalAssistant", version = "2.0.0" }
                    }
                });

            case "tools/list":
                return JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = idVal,
                    result = new { tools = GetToolDefinitions() }
                });

            case "tools/call":
                {
                    var @params = root.TryGetProperty("params", out var p) ? p : default;
                    var toolName = @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("name", out var n)
                        ? n.GetString() ?? ""
                        : "";
                    JsonElement? args = @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("arguments", out var a)
                        ? a.Clone()
                        : null;
                    var output = ExecuteTool(toolName, args, hostOverride);
                    return JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = idVal,
                        result = new
                        {
                            content = new[] { new { type = "text", text = output } }
                        }
                    });
                }

            default:
                return JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = idVal,
                    error = new { code = -32601, message = $"Method not found: {method}" }
                });
        }
    }

    private static string GetDailyBrief(AssistantHost? host)
    {
        if (host == null || host.IsDisposed)
            return JsonSerializer.Serialize(new { error = "AssistantHost not initialized" });

        var brief = host.Reminders.BuildDailyBrief();
        return JsonSerializer.Serialize(new
        {
            status = "ok",
            greeting = brief.Greeting,
            summary = brief.ToMarkdownSummary(),
            overdue_count = brief.OverdueReminders.Count,
            today_count = brief.TodayReminders.Count,
            pending_approvals = brief.PendingApprovalsCount
        });
    }

    private static string SearchKnowledgeBase(JsonElement? arguments, AssistantHost? host)
    {
        if (host == null || host.IsDisposed)
            return JsonSerializer.Serialize(new { error = "AssistantHost not initialized" });

        var query = arguments?.TryGetProperty("query", out var q) == true ? q.GetString() ?? "" : "";
        var limit = arguments?.TryGetProperty("limit", out var l) == true && l.TryGetInt32(out var lim)
            ? Math.Clamp(lim, 1, 10)
            : 5;

        var hits = host.Knowledge.Search(query, limit);
        return JsonSerializer.Serialize(new
        {
            status = "ok",
            query,
            hits = hits.Select(h => new
            {
                doc_id = h.DocumentId,
                citation = h.CitationLabel,
                relative_path = h.RelativePath,
                start_line = h.StartLine,
                end_line = h.EndLine,
                section_breadcrumb = h.SectionBreadcrumb,
                snippet = h.Snippet,
                score = h.Score
            })
        });
    }

    private static string SearchMemories(JsonElement? arguments, AssistantHost? host)
    {
        if (host == null || host.IsDisposed)
            return JsonSerializer.Serialize(new { error = "AssistantHost not initialized" });

        var query = arguments?.TryGetProperty("query", out var q) == true ? q.GetString() ?? "" : "";
        var isWorkMode = host.ContextWindow.IsWorkModeActive();
        // V8.1 P0-01: ALWAYS route external MCP memory search through ContextualIntegrityGate (ExternalMcp + WorkMode).
        // Raw decrypted L1/L2/L3 personal memories MUST NEVER leave the host via MCP!
        var prepared = Task.Run(async () => await host.CanonicalMemory.PreparePromptBlockAsync(
            query,
            MemoryEgressDestination.ExternalMcp,
            isWorkMode: isWorkMode,
            maxItems: 15).ConfigureAwait(false)).GetAwaiter().GetResult();

        var queryScopes = PrivacySensitivityClassifier.InferQueryScopes(query);
        var safeMemories = new List<object>();
        foreach (var m in prepared.IncludedMemories)
        {
            var safeText = ContextualIntegrityGate.ResolveSafeOutgoingText(
                m,
                MemoryEgressDestination.ExternalMcp,
                prepared.PseudonymMap,
                host.CanonicalMemory.Crypto,
                queryScopes,
                isWorkMode);
            if (string.IsNullOrWhiteSpace(safeText))
                continue;

            safeMemories.Add(new
            {
                id = m.Id,
                category = m.Category,
                sensitivity_tier = m.SensitivityTier,
                content = safeText,
                revision = m.Revision
            });
        }

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            memories = safeMemories
        });
    }

    private static string ProposeScratchNote(JsonElement? arguments, AssistantHost? host)
    {
        if (host == null || host.IsDisposed)
            return JsonSerializer.Serialize(new { error = "AssistantHost not initialized" });

        var title = arguments?.TryGetProperty("title", out var t) == true ? t.GetString() ?? "" : "";
        var content = arguments?.TryGetProperty("content", out var c) == true ? c.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(title))
            return JsonSerializer.Serialize(new { error = "Note title is required" });

        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title.Trim(), content));
        var submitted = Task.Run(async () => await host.Broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"MCP Proposed Note: {title.Trim()}",
            payload).ConfigureAwait(false)).GetAwaiter().GetResult();

        return JsonSerializer.Serialize(new
        {
            status = "pending_approval",
            task_id = submitted.Task.Id,
            state = submitted.Task.State.ToString(),
            message = "Queued in Aemeath Tasks & Approvals. User must approve before any file is written."
        });
    }

    private static string GetPetStatus()
    {
        if (_stats == null)
            return JsonSerializer.Serialize(new { error = "Not initialized" });

        var s = _stats.Stats;
        return JsonSerializer.Serialize(new
        {
            mood = s.Mood,
            energy = s.Energy,
            affection = s.Affection,
            days_together = s.DaysTogether,
            total_chats = s.TotalChats,
            total_pets = s.TotalPets,
            total_songs = s.TotalSongs
        });
    }

    private static string FeedPet(JsonElement? arguments)
    {
        if (_stats == null)
            return JsonSerializer.Serialize(new { error = "Not initialized" });

        int amount = 10;
        if (arguments?.TryGetProperty("amount", out var amountProp) == true &&
            amountProp.ValueKind == JsonValueKind.Number &&
            amountProp.TryGetInt32(out var parsedAmount))
        {
            amount = parsedAmount;
        }

        amount = Math.Clamp(amount, 1, 100);
        _stats.Stats.Adjust(StatType.Mood, amount);
        _stats.Stats.Adjust(StatType.Affection, amount / 3.0);

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            mood = _stats.Stats.Mood,
            affection = _stats.Stats.Affection,
            boosted_by = amount
        });
    }

    public static bool TryResolveAnimationState(string? animation, out PetState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(animation))
            return false;

        var trimmed = animation.Trim();
        if (!int.TryParse(trimmed, out _)
            && Enum.TryParse<PetState>(trimmed, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            state = parsed;
            return true;
        }

        var normalized = trimmed.ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");
        if (!int.TryParse(normalized, out _)
            && Enum.TryParse<PetState>(normalized, ignoreCase: true, out var normalizedParsed)
            && Enum.IsDefined(normalizedParsed))
        {
            state = normalizedParsed;
            return true;
        }

        PetState? alias = normalized switch
        {
            "fly" or "flyright" => PetState.FlyRight,
            "flyleft" => PetState.FlyLeft,
            "happy" => PetState.PetHappy,
            "dance" => PetState.IdolDance,
            "code" or "type" => PetState.TypeOnLaptop,
            "drink" or "tea" or "coffee" => PetState.SipDrink,
            "hack" => PetState.HologramHack,
            "bye" or "goodbye" => PetState.WaveGoodbye,
            "blush" or "shy" => PetState.ShyBlush,
            "read" or "book" => PetState.ReadBook,
            "yawn" or "stretch" => PetState.StretchYawn,
            "focus" => PetState.PomodoroFocus,
            "break" => PetState.PomodoroBreak,
            "weather" or "rain" or "snow" => PetState.WeatherReact,
            "nod" or "sleepy" => PetState.SleepyNod,
            "sit" or "perch" => PetState.SitWindowBar,
            "notify" or "alert" => PetState.ReactNotification,
            "game" => PetState.PlayGame,
            "peek" => PetState.HideTaskbar,
            _ => null
        };

        if (alias.HasValue)
        {
            state = alias.Value;
            return true;
        }

        return false;
    }

    private static string PlayAnimation(JsonElement? arguments)
    {
        if (_behavior == null)
            return JsonSerializer.Serialize(new { error = "Not initialized" });

        var animation = arguments?.TryGetProperty("animation", out var animProp) == true && animProp.ValueKind == JsonValueKind.String
            ? animProp.GetString() ?? ""
            : "";

        if (!TryResolveAnimationState(animation, out var state))
            return JsonSerializer.Serialize(new { error = $"Unknown animation: {animation}" });

        var allowOverride = _behavior.CurrentState != PetState.WaveGoodbye;
        _behavior.ForceState(state, 3.0, forceOverride: allowOverride);
        return JsonSerializer.Serialize(new { status = "ok", animation, state = state.ToString() });
    }

    private static string SendMessage(JsonElement? arguments)
    {
        if (_sendChat == null)
            return JsonSerializer.Serialize(new { error = "Chat not available" });

        var message = arguments?.TryGetProperty("message", out var msgProp) == true && msgProp.ValueKind == JsonValueKind.String
            ? msgProp.GetString() ?? ""
            : "";
        _sendChat(message);
        return JsonSerializer.Serialize(new { status = "ok", message_sent = message });
    }
}
