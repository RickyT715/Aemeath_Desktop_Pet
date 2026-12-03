using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record DailyScheduleBlock(
    string Id,
    DateTime StartLocal,
    DateTime EndLocal,
    string Title,
    string Priority,
    string Source,
    string Location = "",
    bool HasConflict = false)
{
    public string TimeRangeDisplay => $"{StartLocal:HH:mm} - {EndLocal:HH:mm}";
}

public sealed record DailyFreeSlot(
    DateTime StartLocal,
    DateTime EndLocal,
    int DurationMinutes)
{
    public string TimeRangeDisplay => $"{StartLocal:HH:mm} - {EndLocal:HH:mm} ({DurationMinutes}m)";
}

public sealed record DailySchedulePlan(
    DateTime DateLocal,
    IReadOnlyList<DailyScheduleBlock> Blocks,
    IReadOnlyList<DailyFreeSlot> FreeSlots,
    IReadOnlyList<ReminderItem> OverdueReminders,
    string ActivityNote,
    string MarkdownSummary);

/// <summary>
/// Deterministic + optional AI-enhanced Daily Schedule Planner.
/// Unifies local reminders, local .ics calendars, Feishu Calendar v4 events,
/// canonical memory preferences, and optional recent activity summaries into an ordered
/// daily timeline with conflict detection, free focus-slot discovery, and approval-gated export.
/// Works 100% offline in Work PC Mode even with the desktop pet completely turned off.
/// </summary>
public sealed class DailyPlannerService
{
    private readonly ReminderAndBriefService _reminders;
    private readonly LocalConnectorService _connectors;
    private readonly CanonicalMemoryManager _memory;
    private readonly CapabilityBroker _broker;
    private readonly BuiltInActivityTrackerService? _activityTracker;
    private readonly PolicyEngine? _policy;
    private readonly Func<AppConfig>? _getConfig;

    public DailyPlannerService(
        ReminderAndBriefService reminders,
        LocalConnectorService connectors,
        CanonicalMemoryManager memory,
        CapabilityBroker broker,
        BuiltInActivityTrackerService? activityTracker = null,
        PolicyEngine? policy = null,
        Func<AppConfig>? getConfig = null)
    {
        _reminders = reminders;
        _connectors = connectors;
        _memory = memory;
        _broker = broker;
        _activityTracker = activityTracker;
        _policy = policy;
        _getConfig = getConfig;
    }

    /// <summary>
    /// Builds a structured daily schedule for the specified local date (default: today).
    /// Completely deterministic and zero-network.
    /// </summary>
    public DailySchedulePlan BuildDailyPlan(DateTime? targetDateLocal = null)
    {
        var dayLocal = (targetDateLocal ?? DateTime.Now).Date;
        var dayStartLocal = dayLocal;
        var dayEndLocal = dayLocal.AddDays(1);
        var nowLocal = DateTime.Now;

        var rawBlocks = new List<DailyScheduleBlock>();
        var overdue = new List<ReminderItem>();

        // 1. Local reminders (overdue + due today)
        foreach (var rem in _reminders.ListActiveReminders())
        {
            var localDue = rem.DueAtUtc.ToLocalTime();
            if (localDue < dayStartLocal)
            {
                overdue.Add(rem);
                continue;
            }
            if (localDue >= dayStartLocal && localDue < dayEndLocal)
            {
                var priority = localDue <= nowLocal.AddHours(2) ? "P0" : "P1";
                rawBlocks.Add(new DailyScheduleBlock(
                    Id: $"rem:{rem.Id}",
                    StartLocal: localDue,
                    EndLocal: localDue.AddMinutes(30),
                    Title: rem.Title,
                    Priority: priority,
                    Source: "Reminder"));
            }
        }

        // 2. Calendar events (local .ics AND synced Feishu Calendar v4 events)
        var calEvents = _connectors.ListCalendarEvents(limit: 80);
        foreach (var ev in calEvents)
        {
            var localStart = ev.TimestampUtc.ToLocalTime();
            if (localStart < dayStartLocal || localStart >= dayEndLocal)
                continue;

            var sourceLabel = string.Equals(ev.Sender, "Feishu Calendar", StringComparison.OrdinalIgnoreCase)
                ? "Feishu Calendar"
                : "Calendar";
            rawBlocks.Add(new DailyScheduleBlock(
                Id: $"cal:{ev.Id}",
                StartLocal: localStart,
                EndLocal: localStart.AddMinutes(45),
                Title: ev.Title,
                Priority: "P0",
                Source: sourceLabel,
                Location: ev.Location ?? ""));
        }

        // 3. Sort chronologically and mark overlapping conflicts
        var sorted = rawBlocks
            .OrderBy(b => b.StartLocal)
            .ThenBy(b => b.Priority, StringComparer.Ordinal)
            .ToList();

        var resolvedBlocks = new List<DailyScheduleBlock>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var current = sorted[i];
            var conflict = false;
            for (var j = 0; j < sorted.Count; j++)
            {
                if (i == j)
                    continue;
                var other = sorted[j];
                if (current.StartLocal < other.EndLocal && other.StartLocal < current.EndLocal)
                {
                    conflict = true;
                    break;
                }
            }
            resolvedBlocks.Add(current with { HasConflict = conflict });
        }

        // 4. Discover open focus windows between 09:00 and 21:00 (>= 30 minutes)
        var freeSlots = ComputeFreeSlots(dayLocal, resolvedBlocks, workStartHour: 9, workEndHour: 21, minSlotMinutes: 30);

        // 5. Optional local activity context (only when activity tracker plugin is enabled on this device)
        var activityNote = _activityTracker?.GetRecentActivitySummary(TimeSpan.FromHours(4)) ?? "";

        // 6. Optional memory preferences (V8.1 P0-01: strictly destination & WorkMode gated — NEVER raw L2!)
        var isWorkMode = IsWorkModeActive();
        var prefHints = LoadSafePreferenceHints(MemoryEgressDestination.CloudLlm, isWorkMode, new PseudonymMap());

        var markdown = FormatPlanMarkdown(dayLocal, resolvedBlocks, freeSlots, overdue, activityNote, prefHints);
        return new DailySchedulePlan(dayLocal, resolvedBlocks, freeSlots, overdue, activityNote, markdown);
    }

    private bool IsWorkModeActive()
    {
        var cfg = _getConfig?.Invoke();
        return cfg != null && !cfg.EnableDesktopPet && !cfg.EnableProactiveChatter;
    }

    private List<string> LoadSafePreferenceHints(
        MemoryEgressDestination destination,
        bool isWorkMode,
        PseudonymMap pseudonymMap)
    {
        var scheduleScopes = new[] { "schedule", "work", "general" };
        var recalled = _memory.RecallForContext(
            query: null,
            maxItems: 24,
            includeAssociativeHops: false,
            recordAccess: false);

        var hints = new List<string>(3);
        foreach (var item in recalled)
        {
            var tier = MemorySensitivityHelper.Parse(item.SensitivityTier);
            // Daily planner preference hints NEVER inject L2 private memories directly into plans
            if (tier >= MemorySensitivityTier.L2_SensitivePrivate && destination == MemoryEgressDestination.WorkFeishu)
                continue;

            var safeText = ContextualIntegrityGate.ResolveSafeOutgoingText(
                item,
                destination,
                pseudonymMap,
                _memory.Crypto,
                scheduleScopes,
                isWorkMode);
            if (string.IsNullOrWhiteSpace(safeText))
                continue;

            var isSchedulePref = string.Equals(item.Category, "preference", StringComparison.OrdinalIgnoreCase)
                                 || safeText.Contains("morning", StringComparison.OrdinalIgnoreCase)
                                 || safeText.Contains("focus", StringComparison.OrdinalIgnoreCase)
                                 || safeText.Contains("日程", StringComparison.OrdinalIgnoreCase)
                                 || safeText.Contains("work", StringComparison.OrdinalIgnoreCase);
            if (!isSchedulePref)
                continue;

            hints.Add(safeText);
            if (hints.Count >= 3)
                break;
        }

        return hints;
    }

    /// <summary>
    /// V8 1-click overdue reminder rollover (`planner.rollover_overdue`):
    /// moves all active reminders overdue from prior day(s) cleanly onto `targetDateLocal` (default: today)
    /// in place (preserving their ID and local time-of-day without creating duplicate rows).
    /// Idempotent when called repeatedly for the same date.
    /// </summary>
    public List<ReminderItem> RolloverOverdueReminders(DateTime? targetDateLocal = null)
    {
        var dayLocal = (targetDateLocal ?? DateTime.Now).Date;
        var rolled = new List<ReminderItem>();

        foreach (var rem in _reminders.ListActiveReminders())
        {
            var localDue = rem.DueAtUtc.ToLocalTime();
            if (localDue >= dayLocal)
                continue;

            var timeOfDay = localDue.TimeOfDay == TimeSpan.Zero
                ? TimeSpan.FromHours(9)
                : localDue.TimeOfDay;
            var newLocalDue = DateTime.SpecifyKind(dayLocal.Add(timeOfDay), DateTimeKind.Local);
            var newUtcDue = newLocalDue.ToUniversalTime();

            if (_reminders.RescheduleReminder(rem.Id, newUtcDue))
            {
                rem.DueAtUtc = newUtcDue;
                rem.Status = "pending";
                rem.SnoozedUntilUtc = null;
                rolled.Add(rem);
            }
        }

        return rolled;
    }

    /// <summary>
    /// Generates an AI-refined daily schedule recommendation when an LLM is available and permitted,
    /// falling back gracefully to the deterministic schedule plan offline.
    /// </summary>
    public async Task<(DailySchedulePlan Plan, string Narrative)> BuildAiEnhancedPlanAsync(
        IChatService? chatService,
        DateTime? targetDateLocal = null,
        CancellationToken ct = default)
    {
        var plan = BuildDailyPlan(targetDateLocal);

        var cfg = _getConfig?.Invoke();
        var profile = cfg?.ResolveExecutionProfile() ?? ExecutionProfile.LocalOnly;
        var isLocalLlm = chatService is OllamaChatService { IsAvailable: true }
                      || (chatService is OpenAiCompatibleChatService { IsAvailable: true }
                          && OllamaChatService.IsLoopbackEndpoint(cfg?.OpenAiCompatBaseUrl));
        var canUseLlm = chatService != null && chatService.IsAvailable &&
                        (isLocalLlm || _policy?.IsCloudEgressAllowed(profile) == true);

        if (!canUseLlm)
            return (plan, plan.MarkdownSummary);

        var destination = isLocalLlm ? MemoryEgressDestination.LocalOllama : MemoryEgressDestination.CloudLlm;
        var isWorkMode = IsWorkModeActive();
        var pseudonymMap = new PseudonymMap();
        var safeHints = LoadSafePreferenceHints(destination, isWorkMode, pseudonymMap);
        var promptMarkdown = FormatPlanMarkdown(
            plan.DateLocal,
            plan.Blocks,
            plan.FreeSlots,
            plan.OverdueReminders,
            plan.ActivityNote,
            safeHints);

        try
        {
            var prompt = new StringBuilder();
            prompt.AppendLine("Please review today's structured schedule below and suggest a concise, actionable day plan (priorities P0/P1/P2, conflict resolution if any, and how to use the best focus windows). Match the user's language (Chinese/English).");
            prompt.AppendLine();
            prompt.AppendLine(promptMarkdown);

            var reply = await chatService!.SendMessageAsync(prompt.ToString(), Array.Empty<ChatMessage>()).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(reply))
            {
                var safeReply = MarkdownSanitizer.StripExternalImages(reply.Trim());
                var restoredReply = pseudonymMap.Count > 0 ? pseudonymMap.Restore(safeReply) : safeReply;
                return (plan, $"{plan.MarkdownSummary}\n\n---\n### Aemeath 建议\n{restoredReply}");
            }
        }
        catch
        {
            // Fall back cleanly to deterministic schedule
        }

        return (plan, plan.MarkdownSummary);
    }

    /// <summary>
    /// Queues a reversible R1 scratch note containing today's schedule in Tasks &amp; Approvals.
    /// </summary>
    public Task<BrokerSubmitResult> ProposePlanScratchNoteAsync(
        DailySchedulePlan plan,
        CancellationToken ct = default)
    {
        var title = $"Daily Plan {plan.DateLocal:yyyy-MM-dd}";
        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, plan.MarkdownSummary));
        return _broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"Save daily schedule: {title}",
            payload,
            ct: ct);
    }

    /// <summary>
    /// Queues an R3 approval-gated Feishu briefing card with today's schedule.
    /// V8.1 P0-01: ALWAYS re-filters preference hints under `MemoryEgressDestination.WorkFeishu`
    /// so ZERO personal L1/L2 memories ever enter Feishu approval payloads!
    /// </summary>
    public Task<BrokerSubmitResult> ProposeFeishuDailyBriefAsync(
        DailySchedulePlan plan,
        CancellationToken ct = default)
    {
        var title = $"Aemeath 今日日程规划 ({plan.DateLocal:yyyy-MM-dd})";
        var feishuSafeHints = LoadSafePreferenceHints(
            MemoryEgressDestination.WorkFeishu,
            isWorkMode: true,
            new PseudonymMap());
        var feishuMarkdown = FormatPlanMarkdown(
            plan.DateLocal,
            plan.Blocks,
            plan.FreeSlots,
            plan.OverdueReminders,
            activityNote: "",
            feishuSafeHints);
        var payload = JsonSerializer.Serialize(new FeishuSendMessagePayload(title, feishuMarkdown, AsInteractiveCard: true));
        return _broker.SubmitAsync(
            FeishuSendMessageCapabilityHandler.Id,
            $"Send Feishu daily plan: {plan.DateLocal:yyyy-MM-dd}",
            payload,
            ct: ct);
    }

    internal static List<DailyFreeSlot> ComputeFreeSlots(
        DateTime dayLocal,
        IReadOnlyList<DailyScheduleBlock> sortedBlocks,
        int workStartHour,
        int workEndHour,
        int minSlotMinutes)
    {
        var cursor = dayLocal.AddHours(workStartHour);
        var endOfDay = dayLocal.AddHours(workEndHour);
        var slots = new List<DailyFreeSlot>();

        foreach (var block in sortedBlocks)
        {
            if (block.EndLocal <= cursor)
                continue;
            if (block.StartLocal >= endOfDay)
                break;

            if (block.StartLocal > cursor)
            {
                var mins = (int)(block.StartLocal - cursor).TotalMinutes;
                if (mins >= minSlotMinutes)
                    slots.Add(new DailyFreeSlot(cursor, block.StartLocal, mins));
            }

            if (block.EndLocal > cursor)
                cursor = block.EndLocal;
        }

        if (cursor < endOfDay)
        {
            var remaining = (int)(endOfDay - cursor).TotalMinutes;
            if (remaining >= minSlotMinutes)
                slots.Add(new DailyFreeSlot(cursor, endOfDay, remaining));
        }

        return slots;
    }

    private static string FormatPlanMarkdown(
        DateTime dayLocal,
        IReadOnlyList<DailyScheduleBlock> blocks,
        IReadOnlyList<DailyFreeSlot> freeSlots,
        IReadOnlyList<ReminderItem> overdue,
        string activityNote,
        IReadOnlyList<string> prefHints)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Daily Schedule ({dayLocal:yyyy-MM-dd ddd})");

        if (overdue.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"### Overdue ({overdue.Count}) — Handle First (Rollover to Today Available)");
            foreach (var item in overdue.Take(5))
                sb.AppendLine($"- [P0] {item.Title} (was due {item.DueDisplayLocal})");
        }

        sb.AppendLine();
        sb.AppendLine($"### Timeline ({blocks.Count} scheduled)");
        if (blocks.Count == 0)
        {
            sb.AppendLine("- No fixed meetings or reminders scheduled yet. Use the focus blocks below!");
        }
        else
        {
            foreach (var b in blocks)
            {
                var loc = string.IsNullOrWhiteSpace(b.Location) ? "" : $" @ {b.Location}";
                var conflictTag = b.HasConflict ? " [CONFLICT]" : "";
                sb.AppendLine($"- [{b.Priority}] {b.TimeRangeDisplay} · {b.Title} ({b.Source}{loc}){conflictTag}");
            }
        }

        if (freeSlots.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Best Deep-Work Focus Slots");
            foreach (var slot in freeSlots.OrderByDescending(s => s.DurationMinutes).Take(4))
                sb.AppendLine($"- {slot.TimeRangeDisplay}");
        }

        if (!string.IsNullOrWhiteSpace(activityNote))
        {
            sb.AppendLine();
            sb.AppendLine($"### Context\n- {activityNote}");
        }

        if (prefHints.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Remembered Preferences");
            foreach (var hint in prefHints)
                sb.AppendLine($"- {hint}");
        }

        return sb.ToString().TrimEnd();
    }
}
