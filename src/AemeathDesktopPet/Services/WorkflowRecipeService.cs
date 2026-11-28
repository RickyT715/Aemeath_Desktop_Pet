using System.Globalization;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record WorkflowRecipeDefinition(
    string Id,
    string Name,
    string Description,
    string RiskBadge);

public sealed record WorkflowRecipeRunResult(
    bool Succeeded,
    string RecipeId,
    string Summary,
    AssistantTaskRecord? QueuedApprovalTask = null);

/// <summary>
/// Reusable local-first multi-step Workflow Recipes (macros) inspired by modern personal AI assistants.
/// Every write-producing recipe aggregates verified local state (reminders, calendar, mail, KB, memories)
/// and proposes ONE reversible R1 scratch note via CapabilityBroker (preview + approval + Undo).
/// </summary>
public sealed class WorkflowRecipeService
{
    private readonly ReminderAndBriefService _reminders;
    private readonly LocalConnectorService _connectors;
    private readonly LocalKnowledgeService _knowledge;
    private readonly CanonicalMemoryManager _memory;
    private readonly CapabilityBroker _broker;
    private readonly AssistantDatabase _db;

    public static readonly IReadOnlyList<WorkflowRecipeDefinition> BuiltInRecipes = new[]
    {
        new WorkflowRecipeDefinition(
            "morning-standup",
            "Morning Standup Brief",
            "Aggregates overdue/today reminders, synced calendar events, and mail into a reversible standup draft.",
            "R1 Preview & Approval"),
        new WorkflowRecipeDefinition(
            "inbox-triage",
            "Inbox Triage Report",
            "Summarizes synced read-only mail into prioritized action items without ever auto-sending mail.",
            "R1 Preview & Approval"),
        new WorkflowRecipeDefinition(
            "evening-retro",
            "Evening Retrospective",
            "Reviews today's receipts, remaining reminders, and canonical memories into a daily journal draft.",
            "R1 Preview & Approval")
    };

    public WorkflowRecipeService(
        ReminderAndBriefService reminders,
        LocalConnectorService connectors,
        LocalKnowledgeService knowledge,
        CanonicalMemoryManager memory,
        CapabilityBroker broker,
        AssistantDatabase db)
    {
        _reminders = reminders;
        _connectors = connectors;
        _knowledge = knowledge;
        _memory = memory;
        _broker = broker;
        _db = db;
    }

    public async Task<WorkflowRecipeRunResult> RunRecipeAsync(string recipeId, CancellationToken ct = default)
    {
        var normalized = (recipeId ?? "").Trim().ToLowerInvariant();
        var todayTag = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return normalized switch
        {
            "morning-standup" or "standup" or "早会简报" =>
                await RunMorningStandupAsync(todayTag, ct).ConfigureAwait(false),
            "inbox-triage" or "triage" or "邮件梳理" =>
                await RunInboxTriageAsync(todayTag, ct).ConfigureAwait(false),
            "evening-retro" or "retro" or "每日复盘" =>
                await RunEveningRetroAsync(todayTag, ct).ConfigureAwait(false),
            _ => new WorkflowRecipeRunResult(
                false,
                normalized,
                $"Unknown recipe '{recipeId}'. Available: morning-standup, inbox-triage, evening-retro.")
        };
    }

    private async Task<WorkflowRecipeRunResult> RunMorningStandupAsync(string todayTag, CancellationToken ct)
    {
        var brief = _reminders.BuildDailyBrief();
        var mails = _connectors.ListMailMessages(limit: 5);
        var kbCount = _knowledge.GetTotalDocumentCount();

        var sb = new StringBuilder();
        sb.AppendLine($"# Morning Standup Brief ({todayTag})");
        sb.AppendLine();
        sb.AppendLine("## Priority & Schedule");
        sb.AppendLine(brief.ToMarkdownSummary());
        sb.AppendLine();
        if (mails.Count > 0)
        {
            sb.AppendLine("## Recent Mail Highlights (Read-Only)");
            foreach (var m in mails)
                sb.AppendLine($"- **{m.Title}** ({m.Sender}, {m.TimestampDisplayLocal})");
            sb.AppendLine();
        }
        sb.AppendLine($"_Indexed local knowledge docs available: {kbCount}_");

        var title = $"Standup Brief {todayTag}";
        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, sb.ToString().TrimEnd()));
        var sub = await _broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"Recipe [Morning Standup]: {title}",
            payload,
            ct: ct).ConfigureAwait(false);

        _db.AppendAudit("recipe", "morning-standup", "queued", $"task={sub.Task.Id}");
        return new WorkflowRecipeRunResult(
            true,
            "morning-standup",
            $"Morning Standup Brief drafted and queued for your approval ({sub.Task.Id}).",
            sub.Task);
    }

    private async Task<WorkflowRecipeRunResult> RunInboxTriageAsync(string todayTag, CancellationToken ct)
    {
        var mails = _connectors.ListMailMessages(limit: 15);
        var sb = new StringBuilder();
        sb.AppendLine($"# Inbox Triage Report ({todayTag})");
        sb.AppendLine();
        if (mails.Count == 0)
        {
            sb.AppendLine("No local mail messages synced yet. Connect a local .eml folder or .mbox archive first.");
        }
        else
        {
            sb.AppendLine($"Reviewed {mails.Count} synced read-only message(s):");
            sb.AppendLine();
            foreach (var m in mails)
            {
                var flag = AssistantCoordinator.ContainsPromptInjectionAttempt(m.PreviewText)
                    ? " [QUARANTINED: suspicious prompt text]"
                    : "";
                sb.AppendLine($"### {m.Title}{flag}");
                sb.AppendLine($"- From: {m.Sender}");
                sb.AppendLine($"- Received: {m.TimestampDisplayLocal}");
                if (!string.IsNullOrWhiteSpace(m.PreviewText))
                    sb.AppendLine($"- Summary: {m.PreviewText}");
                sb.AppendLine();
            }
        }

        var title = $"Inbox Triage {todayTag}";
        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, sb.ToString().TrimEnd()));
        var sub = await _broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"Recipe [Inbox Triage]: {title}",
            payload,
            ct: ct).ConfigureAwait(false);

        _db.AppendAudit("recipe", "inbox-triage", "queued", $"task={sub.Task.Id} mails={mails.Count}");
        return new WorkflowRecipeRunResult(
            true,
            "inbox-triage",
            $"Inbox Triage Report ({mails.Count} mail item(s)) queued for approval ({sub.Task.Id}).",
            sub.Task);
    }

    private async Task<WorkflowRecipeRunResult> RunEveningRetroAsync(string todayTag, CancellationToken ct)
    {
        var receipts = _db.ListReceipts(15);
        var pending = _reminders.ListActiveReminders();
        var memories = _memory.Search(statusFilter: "active").Take(6).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"# Evening Retrospective ({todayTag})");
        sb.AppendLine();
        sb.AppendLine($"## Recent Executed Actions ({receipts.Count})");
        if (receipts.Count == 0)
            sb.AppendLine("- No executed action receipts recorded yet.");
        else
            foreach (var r in receipts.Take(8))
                sb.AppendLine($"- {r.Summary}");

        sb.AppendLine();
        sb.AppendLine($"## Remaining Active Reminders ({pending.Count})");
        if (pending.Count == 0)
            sb.AppendLine("- All clear!");
        else
            foreach (var rem in pending.Take(8))
                sb.AppendLine($"- [ ] {rem.Title} (due {rem.DueDisplayLocal})");

        sb.AppendLine();
        sb.AppendLine($"## Active Canonical Context ({memories.Count})");
        foreach (var mem in memories)
            sb.AppendLine($"- [{mem.Category}] {mem.Content}");

        var title = $"Evening Retro {todayTag}";
        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, sb.ToString().TrimEnd()));
        var sub = await _broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"Recipe [Evening Retro]: {title}",
            payload,
            ct: ct).ConfigureAwait(false);

        _db.AppendAudit("recipe", "evening-retro", "queued", $"task={sub.Task.Id}");
        return new WorkflowRecipeRunResult(
            true,
            "evening-retro",
            $"Evening Retrospective drafted and queued for approval ({sub.Task.Id}).",
            sub.Task);
    }
}
