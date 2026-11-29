using System.IO;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record AutomationRunReport(
    string RuleId,
    string RuleName,
    bool Succeeded,
    string Summary,
    AssistantTaskRecord? ProposedTask = null);

/// <summary>
/// Proactive local automation engine supporting interval/daily-time Cron schedules and
/// allowlisted folder-watch new-file triggers. All side effects are routed through
/// CapabilityBroker (WaitingApproval) so automations never silently mutate user files.
/// </summary>
public sealed class ProactiveAutomationService : IDisposable
{
    private readonly AssistantDatabase _db;
    private readonly WorkflowRecipeService _recipes;
    private readonly ReminderAndBriefService _reminders;
    private readonly CapabilityBroker _broker;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly object _watchLock = new();
    private bool _disposed;

    public event Action<AutomationRunReport>? RuleTriggered;
    public event Action? RulesChanged;

    public ProactiveAutomationService(
        AssistantDatabase db,
        WorkflowRecipeService recipes,
        ReminderAndBriefService reminders,
        CapabilityBroker broker)
    {
        _db = db;
        _recipes = recipes;
        _reminders = reminders;
        _broker = broker;
    }

    public List<AutomationRuleRecord> ListRules() => _db.ListAutomationRules();

    public AutomationRuleRecord SaveRule(AutomationRuleRecord rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Name))
            throw new ArgumentException("Automation rule name is required.");
        _db.UpsertAutomationRule(rule);
        _db.AppendAudit("automation", "save_rule", "completed", $"{rule.Name} ({rule.TriggerKind}:{rule.ScheduleExpr})");
        RefreshFolderWatchers();
        RulesChanged?.Invoke();
        return rule;
    }

    public bool DeleteRule(string id)
    {
        var ok = _db.DeleteAutomationRule(id);
        if (ok)
        {
            _db.AppendAudit("automation", "delete_rule", "completed", id);
            RefreshFolderWatchers();
            RulesChanged?.Invoke();
        }
        return ok;
    }

    public async Task<List<AutomationRunReport>> EvaluateDueRulesAsync(DateTime? nowUtcOverride = null, CancellationToken ct = default)
    {
        var nowUtc = nowUtcOverride ?? DateTime.UtcNow;
        var reports = new List<AutomationRunReport>();
        var rules = _db.ListAutomationRules(enabledOnly: true);

        foreach (var rule in rules)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsRuleDue(rule, nowUtc))
                continue;

            var report = await ExecuteRuleAsync(rule, triggerContext: "", nowUtc, ct).ConfigureAwait(false);
            reports.Add(report);
        }

        return reports;
    }

    public async Task<AutomationRunReport> ExecuteRuleAsync(
        AutomationRuleRecord rule,
        string triggerContext = "",
        DateTime? nowUtcOverride = null,
        CancellationToken ct = default)
    {
        var nowUtc = nowUtcOverride ?? DateTime.UtcNow;
        AutomationRunReport report;

        try
        {
            switch (rule.ActionKind.ToLowerInvariant())
            {
                case "recipe":
                    {
                        var recipeKey = string.IsNullOrWhiteSpace(rule.ActionPayload) ? "morning-standup" : rule.ActionPayload;
                        var run = await _recipes.RunRecipeAsync(recipeKey, ct).ConfigureAwait(false);
                        report = new AutomationRunReport(rule.Id, rule.Name, run.Succeeded, run.Summary, run.QueuedApprovalTask);
                        break;
                    }
                case "daily_brief":
                    {
                        var brief = _reminders.BuildDailyBrief(nowUtc);
                        report = new AutomationRunReport(rule.Id, rule.Name, true, brief.ToMarkdownSummary());
                        break;
                    }
                case "propose_note":
                default:
                    {
                        var title = string.IsNullOrWhiteSpace(rule.ActionPayload) ? rule.Name : rule.ActionPayload;
                        var body = string.IsNullOrWhiteSpace(triggerContext)
                            ? $"Automated note triggered by rule '{rule.Name}' at {nowUtc.ToLocalTime():yyyy-MM-dd HH:mm}."
                            : $"Triggered by '{rule.Name}' ({nowUtc.ToLocalTime():yyyy-MM-dd HH:mm}):\n\n{triggerContext}";
                        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, body));
                        var submitted = await _broker.SubmitAsync(
                            ScratchNoteCapabilityHandler.Id,
                            $"Automation: {title}",
                            payload,
                            ct: ct).ConfigureAwait(false);
                        report = new AutomationRunReport(
                            rule.Id,
                            rule.Name,
                            true,
                            $"Proposed reversible action '{title}' for approval.",
                            submitted.Task);
                        break;
                    }
            }

            rule.LastRunUtc = nowUtc;
            _db.UpsertAutomationRule(rule);
            _db.AppendAudit("automation", "trigger", report.Succeeded ? "completed" : "failed", $"{rule.Name}: {report.Summary}");
        }
        catch (Exception ex)
        {
            report = new AutomationRunReport(rule.Id, rule.Name, false, $"Automation failed: {ex.Message}");
            _db.AppendAudit("automation", "trigger", "error", $"{rule.Name}: {ex.Message}");
        }

        RuleTriggered?.Invoke(report);
        return report;
    }

    public void RefreshFolderWatchers()
    {
        lock (_watchLock)
        {
            DisposeWatchersLocked();
            if (_disposed)
                return;

            var allowedRoots = _db.ListKnowledgeRoots()
                .Select(r => Path.GetFullPath(r.FolderPath))
                .ToList();

            foreach (var rule in _db.ListAutomationRules(enabledOnly: true))
            {
                if (!string.Equals(rule.TriggerKind, "folder_watch", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrWhiteSpace(rule.TargetPath) || !Directory.Exists(rule.TargetPath))
                    continue;

                var fullTarget = Path.GetFullPath(rule.TargetPath);
                var allowed = allowedRoots.Any(root =>
                {
                    var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
                    return string.Equals(fullTarget, root, StringComparison.OrdinalIgnoreCase)
                           || fullTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                });
                if (!allowed)
                    continue;

                var filter = string.IsNullOrWhiteSpace(rule.ScheduleExpr) ? "*.*" : rule.ScheduleExpr.Trim();
                var watcher = new FileSystemWatcher(fullTarget, filter)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true
                };
                var capturedRule = rule;
                watcher.Created += (_, e) =>
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await ExecuteRuleAsync(capturedRule, $"New file detected: {e.Name} ({e.FullPath})").ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort background trigger
                        }
                    });
                };
                _watchers.Add(watcher);
            }
        }
    }

    public static bool IsRuleDue(AutomationRuleRecord rule, DateTime nowUtc)
    {
        if (!rule.Enabled)
            return false;

        switch (rule.TriggerKind.ToLowerInvariant())
        {
            case "interval":
                {
                    var interval = ParseInterval(rule.ScheduleExpr);
                    if (interval <= TimeSpan.Zero)
                        return false;
                    return !rule.LastRunUtc.HasValue || (nowUtc - rule.LastRunUtc.Value) >= interval;
                }
            case "daily_time":
                {
                    if (!TimeSpan.TryParse(rule.ScheduleExpr, out var targetLocalTime))
                        return false;
                    var nowLocal = nowUtc.ToLocalTime();
                    var todayTriggerLocal = nowLocal.Date.Add(targetLocalTime);
                    if (nowLocal < todayTriggerLocal)
                        return false;
                    if (!rule.LastRunUtc.HasValue)
                        return true;
                    return rule.LastRunUtc.Value.ToLocalTime().Date < nowLocal.Date;
                }
            default:
                return false;
        }
    }

    private static TimeSpan ParseInterval(string expr)
    {
        var s = (expr ?? "").Trim().ToLowerInvariant();
        if (s.EndsWith('m') && int.TryParse(s[..^1], out var mins) && mins > 0)
            return TimeSpan.FromMinutes(Math.Clamp(mins, 1, 10080));
        if (s.EndsWith('h') && int.TryParse(s[..^1], out var hrs) && hrs > 0)
            return TimeSpan.FromHours(Math.Clamp(hrs, 1, 168));
        if (s.EndsWith('s') && int.TryParse(s[..^1], out var secs) && secs > 0)
            return TimeSpan.FromSeconds(Math.Clamp(secs, 5, 86400));
        return TimeSpan.Zero;
    }

    private void DisposeWatchersLocked()
    {
        foreach (var w in _watchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch { }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_watchLock)
        {
            DisposeWatchersLocked();
        }
        GC.SuppressFinalize(this);
    }
}
