using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record ParsedReminder(string Title, DateTime DueAtUtc, string Recurrence);

public sealed record DailyBriefSnapshot(
    DateTime GeneratedAtLocal,
    string Greeting,
    IReadOnlyList<ReminderItem> OverdueReminders,
    IReadOnlyList<ReminderItem> TodayReminders,
    IReadOnlyList<ReminderItem> UpcomingReminders,
    int PendingApprovalsCount,
    int ActiveMemoriesCount,
    IReadOnlyList<ExecutionReceiptRecord> RecentReceipts,
    IReadOnlyList<ConnectorItemRecord>? UpcomingCalendarEvents = null,
    int ConnectedMailCount = 0,
    int IndexedKnowledgeDocsCount = 0)
{
    public string ToMarkdownSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{Greeting} ({GeneratedAtLocal:yyyy-MM-dd HH:mm})");
        sb.AppendLine();

        if (OverdueReminders.Count > 0)
        {
            sb.AppendLine($"Overdue ({OverdueReminders.Count}):");
            foreach (var r in OverdueReminders)
                sb.AppendLine($"- [!] {r.Title} (due {r.DueDisplayLocal})");
            sb.AppendLine();
        }

        if (TodayReminders.Count > 0)
        {
            sb.AppendLine($"Today ({TodayReminders.Count}):");
            foreach (var r in TodayReminders)
                sb.AppendLine($"- [ ] {r.Title} ({r.DueAtUtc.ToLocalTime():HH:mm})");
            sb.AppendLine();
        }
        else if (OverdueReminders.Count == 0)
        {
            sb.AppendLine("No reminders due today — your schedule is clear.");
            sb.AppendLine();
        }

        if (UpcomingReminders.Count > 0)
        {
            sb.AppendLine($"Upcoming ({UpcomingReminders.Count}):");
            foreach (var r in UpcomingReminders.Take(5))
                sb.AppendLine($"- {r.Title} ({r.DueDisplayLocal})");
            sb.AppendLine();
        }

        if (UpcomingCalendarEvents is { Count: > 0 })
        {
            sb.AppendLine($"Calendar Feed ({UpcomingCalendarEvents.Count}):");
            foreach (var ev in UpcomingCalendarEvents.Take(4))
            {
                var loc = string.IsNullOrWhiteSpace(ev.Location) ? "" : $" @ {ev.Location}";
                sb.AppendLine($"- [Cal] {ev.Title} ({ev.TimestampDisplayLocal}{loc})");
            }
            sb.AppendLine();
        }

        sb.AppendLine(
            $"Pending approvals: {PendingApprovalsCount} | Active memories: {ActiveMemoriesCount}" +
            (IndexedKnowledgeDocsCount > 0 ? $" | KB docs: {IndexedKnowledgeDocsCount}" : "") +
            (ConnectedMailCount > 0 ? $" | Synced mail: {ConnectedMailCount}" : ""));
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Loop 1 service: 100% offline-capable local reminders, natural-time parsing,
/// local .ics import, due-reminder evaluation, and daily brief generation.
/// </summary>
public sealed partial class ReminderAndBriefService
{
    private readonly AssistantDatabase _db;

    public event Action? RemindersChanged;
    public event Action<ReminderItem>? ReminderCompleted;

    public ReminderAndBriefService(AssistantDatabase db)
    {
        _db = db;
    }

    public ReminderItem CreateReminder(
        string title,
        DateTime dueAtUtc,
        string recurrence = "",
        string notes = "",
        string source = "manual")
    {
        var item = new ReminderItem
        {
            Title = title.Trim(),
            Notes = notes.Trim(),
            DueAtUtc = dueAtUtc.ToUniversalTime(),
            Recurrence = recurrence.Trim().ToLowerInvariant(),
            Status = "pending",
            Source = source
        };
        _db.UpsertReminder(item);

        var task = new AssistantTaskRecord
        {
            Title = $"Create reminder: {item.Title}",
            CapabilityId = "reminder.create",
            RiskClass = RiskClass.R0_ReadLocal,
            State = AssistantTaskState.Completed,
            ResultSummary = $"Scheduled '{item.Title}' for {item.DueDisplayLocal}"
        };
        _db.UpsertTask(task);
        _db.UpsertReceipt(new ExecutionReceiptRecord
        {
            TaskId = task.Id,
            CapabilityId = "reminder.create",
            Summary = $"Reminder scheduled: {item.Title} ({item.DueDisplayLocal})",
            AffectedResource = item.Id,
            CanUndo = false
        });
        _db.AppendAudit("reminder", "create", "completed", $"{item.Title} @ {item.DueDisplayLocal}");
        RemindersChanged?.Invoke();
        return item;
    }

    public bool CompleteReminder(string id)
    {
        var item = _db.GetReminder(id);
        if (item == null)
            return false;

        var nowUtc = DateTime.UtcNow;
        if (item.Recurrence == "daily")
        {
            do
            { item.DueAtUtc = item.DueAtUtc.AddDays(1); } while (item.DueAtUtc <= nowUtc);
            item.Status = "pending";
            item.SnoozedUntilUtc = null;
        }
        else if (item.Recurrence == "weekly")
        {
            do
            { item.DueAtUtc = item.DueAtUtc.AddDays(7); } while (item.DueAtUtc <= nowUtc);
            item.Status = "pending";
            item.SnoozedUntilUtc = null;
        }
        else
        {
            item.Status = "completed";
        }

        _db.UpsertReminder(item);
        _db.AppendAudit("reminder", "complete", "completed", item.Title);
        RemindersChanged?.Invoke();
        ReminderCompleted?.Invoke(item);
        return true;
    }

    public bool SnoozeReminder(string id, TimeSpan duration)
    {
        var item = _db.GetReminder(id);
        if (item == null || item.Status is "completed" or "dismissed")
            return false;

        item.Status = "snoozed";
        item.SnoozedUntilUtc = DateTime.UtcNow.Add(duration);
        _db.UpsertReminder(item);
        _db.AppendAudit("reminder", "snooze", "completed", $"{item.Title} +{duration.TotalMinutes:F0}m");
        RemindersChanged?.Invoke();
        return true;
    }

    public bool RescheduleReminder(string id, DateTime newDueAtUtc)
    {
        var item = _db.GetReminder(id);
        if (item == null || item.Status is "completed" or "dismissed")
            return false;

        item.DueAtUtc = newDueAtUtc.ToUniversalTime();
        item.Status = "pending";
        item.SnoozedUntilUtc = null;
        _db.UpsertReminder(item);
        _db.AppendAudit("reminder", "reschedule", "completed", $"{item.Title} -> {item.DueDisplayLocal}");
        RemindersChanged?.Invoke();
        return true;
    }

    public bool DeleteReminder(string id)
    {
        var deleted = _db.DeleteReminder(id);
        if (deleted)
        {
            _db.AppendAudit("reminder", "delete", "completed", id);
            RemindersChanged?.Invoke();
        }
        return deleted;
    }

    public List<ReminderItem> ListActiveReminders() => _db.ListReminders(includeCompleted: false);

    public List<ReminderItem> ListAllReminders() => _db.ListReminders(includeCompleted: true);

    public List<ReminderItem> GetDueReminders(DateTime nowUtc)
    {
        return _db.ListReminders(includeCompleted: false)
            .Where(r => r.IsDue(nowUtc))
            .ToList();
    }

    /// <summary>
    /// Imports standard VEVENT entries from a local .ics file into offline reminders.
    /// </summary>
    public int ImportIcsFile(string filePath)
    {
        if (!File.Exists(filePath))
            return 0;

        var lines = File.ReadAllLines(filePath, Encoding.UTF8);
        var imported = 0;
        var inEvent = false;
        string? summary = null;
        DateTime? startUtc = null;

        var toInsert = new List<ReminderItem>();
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                summary = null;
                startUtc = null;
            }
            else if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && !string.IsNullOrWhiteSpace(summary) && startUtc.HasValue)
                {
                    toInsert.Add(new ReminderItem
                    {
                        Title = summary.Trim(),
                        DueAtUtc = startUtc.Value.ToUniversalTime(),
                        Status = "pending",
                        Source = "ics_import"
                    });
                }
                inEvent = false;
            }
            else if (inEvent)
            {
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                var prop = line[..colon];
                var semi = prop.IndexOf(';');
                var name = (semi >= 0 ? prop[..semi] : prop).Trim();
                var val = line[(colon + 1)..].Trim();

                if (name.Equals("SUMMARY", StringComparison.OrdinalIgnoreCase))
                    summary = val;
                else if (name.Equals("DTSTART", StringComparison.OrdinalIgnoreCase))
                    startUtc = ParseIcsDateTime(val);
            }
        }

        if (toInsert.Count > 0)
        {
            _db.UpsertRemindersBatch(toInsert);
            imported = toInsert.Count;
            RemindersChanged?.Invoke();
        }

        _db.AppendAudit("reminder", "ics_import", "completed", $"Imported {imported} events");
        return imported;
    }

    public DailyBriefSnapshot BuildDailyBrief(DateTime? nowLocalOverride = null)
    {
        var nowLocal = nowLocalOverride ?? DateTime.Now;
        var nowUtc = nowLocal.ToUniversalTime();
        var todayEndLocal = nowLocal.Date.AddDays(1);
        var weekEndLocal = nowLocal.Date.AddDays(7);

        var active = _db.ListReminders(includeCompleted: false);
        var overdue = active.Where(r => r.IsDue(nowUtc)).ToList();
        var today = active
            .Where(r => !r.IsDue(nowUtc) && r.DueAtUtc.ToLocalTime() < todayEndLocal)
            .ToList();
        var upcoming = active
            .Where(r => r.DueAtUtc.ToLocalTime() >= todayEndLocal && r.DueAtUtc.ToLocalTime() < weekEndLocal)
            .ToList();

        var greeting = nowLocal.Hour switch
        {
            >= 5 and < 12 => "Good morning — here's your Daily Brief",
            >= 12 and < 18 => "Good afternoon — here's your Daily Brief",
            >= 18 and < 23 => "Good evening — here's your Daily Brief",
            _ => "Late night check-in — here's your Daily Brief"
        };

        // Use direct range & COUNT queries (fixes >20 past events hiding upcoming events and eliminates N+1 table loads)
        var upcomingCal = _db.ListUpcomingCalendarEvents(nowUtc.AddHours(-2), nowUtc.AddDays(7), limit: 20);
        var mailCount = _db.CountConnectorItems("mail_message");
        var kbCount = _db.GetTotalKnowledgeDocumentCount();

        return new DailyBriefSnapshot(
            GeneratedAtLocal: nowLocal,
            Greeting: greeting,
            OverdueReminders: overdue,
            TodayReminders: today,
            UpcomingReminders: upcoming,
            PendingApprovalsCount: _db.CountPendingTasks(),
            ActiveMemoriesCount: _db.CountActiveMemories(),
            RecentReceipts: _db.ListReceipts(10),
            UpcomingCalendarEvents: upcomingCal,
            ConnectedMailCount: mailCount,
            IndexedKnowledgeDocsCount: kbCount);
    }

    /// <summary>
    /// Deterministic local parser for natural-language reminders (English & Chinese).
    /// </summary>
    public static ParsedReminder? TryParseNaturalReminder(string input, DateTime nowLocal)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var trimmed = input.Trim();

        // English relative: "remind me in 20m to stretch" / "remind me in 2 hours to review PR"
        var relEn = EnRelativeRegex().Match(trimmed);
        if (relEn.Success && int.TryParse(relEn.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amountEn))
        {
            var unit = relEn.Groups["unit"].Value.ToLowerInvariant();
            var isHours = unit.StartsWith('h');
            amountEn = Math.Clamp(amountEn, 1, isHours ? 8760 : 525600);
            var dueLocal = isHours ? nowLocal.AddHours(amountEn) : nowLocal.AddMinutes(amountEn);
            return new ParsedReminder(relEn.Groups["title"].Value.Trim(), dueLocal.ToUniversalTime(), "");
        }

        // Chinese relative: "20分钟后提醒我喝水" / "2小时后提醒我开会"
        var relZh = ZhRelativeRegex().Match(trimmed);
        if (relZh.Success && int.TryParse(relZh.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amountZh))
        {
            var unit = relZh.Groups["unit"].Value;
            var isHours = unit.Contains("小时", StringComparison.Ordinal);
            amountZh = Math.Clamp(amountZh, 1, isHours ? 8760 : 525600);
            var dueLocal = isHours ? nowLocal.AddHours(amountZh) : nowLocal.AddMinutes(amountZh);
            return new ParsedReminder(relZh.Groups["title"].Value.Trim(), dueLocal.ToUniversalTime(), "");
        }

        // English tomorrow/today/daily at HH(:mm)(am/pm)
        var clockEn = EnClockRegex().Match(trimmed);
        if (clockEn.Success && int.TryParse(clockEn.Groups["hour"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour))
        {
            var scope = clockEn.Groups["scope"].Value.ToLowerInvariant();
            var min = clockEn.Groups["min"].Success &&
                      int.TryParse(clockEn.Groups["min"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMin)
                ? parsedMin
                : 0;
            var ampm = clockEn.Groups["ampm"].Value.ToLowerInvariant();
            if (ampm == "pm" && hour < 12)
                hour += 12;
            if (ampm == "am" && hour == 12)
                hour = 0;

            var targetDate = nowLocal.Date;
            var recurrence = "";
            if (scope.Contains("tomorrow", StringComparison.Ordinal))
                targetDate = targetDate.AddDays(1);
            else if (scope.Contains("every day", StringComparison.Ordinal) || scope.Contains("daily", StringComparison.Ordinal))
                recurrence = "daily";

            var dueLocal = targetDate.AddHours(Math.Clamp(hour, 0, 23)).AddMinutes(Math.Clamp(min, 0, 59));
            if (dueLocal <= nowLocal && !scope.Contains("tomorrow", StringComparison.Ordinal))
                dueLocal = dueLocal.AddDays(1);

            return new ParsedReminder(clockEn.Groups["title"].Value.Trim(), dueLocal.ToUniversalTime(), recurrence);
        }

        // Chinese daily/tomorrow/today clock: "每天 21:00 复盘" / "明天 9:30 提醒我发周报"
        var clockZh = ZhClockRegex().Match(trimmed);
        if (clockZh.Success && int.TryParse(clockZh.Groups["hour"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var zhHour))
        {
            var scope = clockZh.Groups["scope"].Value;
            var min = clockZh.Groups["min"].Success &&
                      int.TryParse(clockZh.Groups["min"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var zhMin)
                ? zhMin
                : 0;
            var recurrence = scope.Contains("每天", StringComparison.Ordinal) ? "daily" : "";
            var targetDate = scope.Contains("明天", StringComparison.Ordinal) ? nowLocal.Date.AddDays(1) : nowLocal.Date;
            var dueLocal = targetDate.AddHours(Math.Clamp(zhHour, 0, 23)).AddMinutes(Math.Clamp(min, 0, 59));
            if (dueLocal <= nowLocal && !scope.Contains("明天", StringComparison.Ordinal))
                dueLocal = dueLocal.AddDays(1);
            return new ParsedReminder(clockZh.Groups["title"].Value.Trim(), dueLocal.ToUniversalTime(), recurrence);
        }

        return null;
    }

    private static DateTime? ParseIcsDateTime(string raw)
    {
        var formats = new[] { "yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd" };
        foreach (var fmt in formats)
        {
            if (DateTime.TryParseExact(raw, fmt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                return dt.ToUniversalTime();
        }
        return null;
    }

    [GeneratedRegex(
        @"^remind\s+me\s+in\s+(?<num>\d+)\s*(?<unit>m|min|mins|minute|minutes|h|hr|hrs|hour|hours)\s+(?:to\s+)?(?<title>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EnRelativeRegex();

    [GeneratedRegex(
        @"^(?<num>\d+)\s*(?<unit>分钟|分|小时|个小时)后\s*(?:提醒我)?\s*(?<title>.+)$",
        RegexOptions.Compiled)]
    private static partial Regex ZhRelativeRegex();

    [GeneratedRegex(
        @"^remind\s+me\s+(?<scope>(?:tomorrow|today|every\s+day|daily)\s+)?at\s+(?<hour>\d{1,2})(?::(?<min>\d{2}))?\s*(?<ampm>am|pm)?\s+(?:to\s+)?(?<title>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EnClockRegex();

    [GeneratedRegex(
        @"^(?<scope>每天|明天|今天)\s*(?<hour>\d{1,2})(?:[:：](?<min>\d{2}))?\s*(?:点)?\s*(?:提醒我)?\s*(?<title>.+)$",
        RegexOptions.Compiled)]
    private static partial Regex ZhClockRegex();
}
