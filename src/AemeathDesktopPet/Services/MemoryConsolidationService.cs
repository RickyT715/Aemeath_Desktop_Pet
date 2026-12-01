using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record MemoryConsolidationReport(
    int MergedDuplicates,
    int LinksCreated,
    int DecayedEpisodicArchived,
    int OpenLoopsDetected,
    DateTime ExecutedAtUtc);

/// <summary>
/// Letta Sleep-Time Compute inspired offline background consolidation service.
/// Runs safely during idle ticks to deduplicate near-identical active memories,
/// build Zettelkasten entity links, decay stale low-importance episodic noise,
/// and synthesize Open Loops — strictly honoring prevent_relearn tombstones.
/// </summary>
public sealed class MemoryConsolidationService
{
    private readonly AssistantDatabase _db;
    private readonly CanonicalMemoryManager _memory;
    private readonly ReminderAndBriefService _reminders;
    private DateTime _lastRunUtc = DateTime.MinValue;
    private readonly TimeSpan _minInterval;

    public MemoryConsolidationReport? LastReport { get; private set; }

    public MemoryConsolidationService(
        AssistantDatabase db,
        CanonicalMemoryManager memory,
        ReminderAndBriefService reminders,
        TimeSpan? minInterval = null)
    {
        _db = db;
        _memory = memory;
        _reminders = reminders;
        _minInterval = minInterval ?? TimeSpan.FromMinutes(10);
    }

    public MemoryConsolidationReport? RunIfDue(DateTime nowUtc)
    {
        if ((nowUtc - _lastRunUtc) < _minInterval)
            return null;
        return ConsolidateNow(nowUtc);
    }

    public MemoryConsolidationReport ConsolidateNow(DateTime? nowUtcOverride = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        _lastRunUtc = now;

        var active = _db.ListMemoryItems("active", null);
        var mergedDuplicates = 0;
        var linksCreated = 0;
        var decayedArchived = 0;

        // 1. Deduplicate near-identical active memories (Jaccard >= 0.86)
        var retiredIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < active.Count; i++)
        {
            var keeper = active[i];
            if (retiredIds.Contains(keeper.Id))
                continue;

            for (var j = i + 1; j < active.Count; j++)
            {
                var candidate = active[j];
                if (retiredIds.Contains(candidate.Id))
                    continue;
                if (!string.Equals(keeper.Category, candidate.Category, StringComparison.OrdinalIgnoreCase))
                    continue;

                var sim = CanonicalMemoryManager.ComputeTokenJaccard(keeper.Content, candidate.Content);
                if (sim < 0.86)
                    continue;

                // Keep the richer / higher-importance item and archive the redundant duplicate
                if (candidate.Content.Length > keeper.Content.Length && candidate.Importance >= keeper.Importance)
                    (keeper, candidate) = (candidate, keeper);

                keeper.Importance = Math.Min(1.0, Math.Max(keeper.Importance, candidate.Importance) + 0.04);
                keeper.AccessCount += candidate.AccessCount;
                _db.UpsertMemoryItem(keeper);

                candidate.Status = "archived";
                candidate.ValidUntilUtc = now;
                candidate.SupersededById = keeper.Id;
                _db.UpsertMemoryItem(candidate);
                _db.UpsertMemoryLink(new MemoryLinkRecord
                {
                    SourceMemoryId = keeper.Id,
                    TargetMemoryId = candidate.Id,
                    RelationType = "merged_duplicate",
                    Weight = 0.95
                });
                retiredIds.Add(candidate.Id);
                mergedDuplicates++;
            }
        }

        // 2. Synaptic decay: archive stale, low-importance, never-accessed episodic items (> 30 days)
        // Run BEFORE entity backfilling so UpsertMemoryItem never refreshes UpdatedAtUtc on stale episodes
        // and we avoid linking memories that are being retired.
        var surviving = active.Where(m => !retiredIds.Contains(m.Id)).ToList();
        var decayedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in surviving)
        {
            if (!string.Equals(item.MemoryType, "episodic", StringComparison.OrdinalIgnoreCase))
                continue;
            var lastTouch = item.LastAccessedUtc ?? item.UpdatedAtUtc;
            var ageDays = (now - lastTouch).TotalDays;
            if (ageDays > 30 && item.Importance <= 0.45 && item.AccessCount == 0)
            {
                item.Status = "archived";
                item.ValidUntilUtc = now;
                _db.UpsertMemoryItem(item);
                decayedIds.Add(item.Id);
                decayedArchived++;
            }
        }

        // 3. Backfill entities & Zettelkasten links for surviving active items
        var activeSurviving = surviving.Where(m => !decayedIds.Contains(m.Id)).ToList();
        var entityLookup = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in activeSurviving)
        {
            var entities = CanonicalMemoryManager.ExtractEntities(item.Content);
            var serialized = JsonSerializer.Serialize(entities);
            if (item.EntitiesJson != serialized && entities.Count > 0)
            {
                item.EntitiesJson = serialized;
                _db.UpsertMemoryItem(item);
            }

            foreach (var entity in entities)
            {
                if (!entityLookup.TryGetValue(entity, out var list))
                {
                    list = new List<string>();
                    entityLookup[entity] = list;
                }
                if (list.Count < 16)
                    list.Add(item.Id);
            }
        }

        var pendingLinks = new List<MemoryLinkRecord>();
        foreach (var group in entityLookup.Values)
        {
            if (group.Count < 2)
                continue;
            for (var i = 0; i < group.Count; i++)
            {
                for (var j = i + 1; j < Math.Min(group.Count, i + 4); j++)
                {
                    pendingLinks.Add(new MemoryLinkRecord
                    {
                        SourceMemoryId = group[i],
                        TargetMemoryId = group[j],
                        RelationType = "related_entity",
                        Weight = 0.55
                    });
                }
            }
        }
        if (pendingLinks.Count > 0)
        {
            _db.UpsertMemoryLinksBatch(pendingLinks);
            linksCreated += pendingLinks.Count;
        }

        // 4. Prune old audit log entries so local SQLite stays bounded over long runs
        _db.PruneAuditLog(keepLatest: 10000);

        // 5. Count current Open Loops (overdue/due reminders + waiting approvals)
        var openLoops = _reminders.GetDueReminders(now).Count + _db.CountPendingTasks();

        var report = new MemoryConsolidationReport(
            MergedDuplicates: mergedDuplicates,
            LinksCreated: linksCreated,
            DecayedEpisodicArchived: decayedArchived,
            OpenLoopsDetected: openLoops,
            ExecutedAtUtc: now);
        LastReport = report;

        if (mergedDuplicates > 0 || decayedArchived > 0)
        {
            _db.AppendAudit(
                "memory_consolidation",
                "sleep_time_pass",
                "completed",
                $"merged={mergedDuplicates}, links={linksCreated}, decayed={decayedArchived}, open_loops={openLoops}");
        }

        return report;
    }

    /// <summary>
    /// Builds a compact Working Brief (Cline Memory Bank / Letta Working Memory style)
    /// summarizing active Open Loops + top pinned semantic/procedural memories.
    /// </summary>
    public string BuildWorkingBrief(int maxMemories = 6, bool includePinnedMemories = true)
    {
        var sb = new StringBuilder();
        var due = _reminders.GetDueReminders(DateTime.UtcNow);
        var pendingTasks = _db.ListTasks(AssistantTaskState.WaitingApproval).Take(5).ToList();

        if (due.Count > 0 || pendingTasks.Count > 0)
        {
            sb.AppendLine("## Active Open Loops");
            foreach (var r in due.Take(4))
                sb.AppendLine($"- [Due Reminder] {r.Title} ({r.DueDisplayLocal})");
            foreach (var t in pendingTasks.Take(4))
                sb.AppendLine($"- [Pending Approval] {t.Title} ({t.CapabilityId})");
        }

        if (includePinnedMemories && maxMemories > 0)
        {
            var pinned = _memory.FormatForPrompt(maxItems: maxMemories);
            if (!string.IsNullOrWhiteSpace(pinned))
            {
                if (sb.Length > 0)
                    sb.AppendLine();
                sb.AppendLine(pinned);
            }
        }

        return sb.ToString().Trim();
    }
}
