using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record MemoryConsolidationReport(
    int MergedDuplicates,
    int LinksCreated,
    int DecayedEpisodicArchived,
    int OpenLoopsDetected,
    DateTime ExecutedAtUtc,
    int TtlExpiredArchived = 0,
    int ScenesUpdated = 0);

/// <summary>
/// AutoDream / Letta Sleep-Time Compute background consolidation service (V7):
/// 1. Expires TTL-bounded memories (TtlDays / ExpiresAtUtc)
/// 2. Deduplicates near-identical active memories safely (handling encrypted L2 via ContentHash)
/// 3. Decays stale low-importance episodic noise (>30 days, access_count=0)
/// 4. Backfills Zettelkasten entity links (using scrubbed SearchSummary for encrypted L2)
/// 5. Synthesizes EverMemOS thematic MemScene profile clusters in memory_scenes
/// 6. Optionally backfills missing memory_vectors asynchronously.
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

    public async Task<MemoryConsolidationReport> ConsolidateAsync(
        DateTime? nowUtcOverride = null,
        CancellationToken ct = default)
    {
        var report = ConsolidateNow(nowUtcOverride);
        await _memory.ReindexVectorsAsync(ct).ConfigureAwait(false);
        return report;
    }

    public MemoryConsolidationReport ConsolidateNow(DateTime? nowUtcOverride = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        _lastRunUtc = now;

        var active = _db.ListMemoryItems("active", null);
        var mergedDuplicates = 0;
        var linksCreated = 0;
        var decayedArchived = 0;
        var ttlExpired = 0;

        // 0. Expire TTL-bounded / ExpiresAtUtc memories first (pinned items are immune!)
        var retiredIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in active)
        {
            if (item.IsPinned)
                continue;
            var isExpired = (item.ExpiresAtUtc.HasValue && item.ExpiresAtUtc.Value <= now) ||
                            (item.TtlDays.HasValue && item.TtlDays.Value > 0 && (now - item.CreatedAtUtc).TotalDays > item.TtlDays.Value);
            if (isExpired)
            {
                item.Status = "archived";
                item.ValidUntilUtc = now;
                _db.UpsertMemoryItem(item);
                retiredIds.Add(item.Id);
                ttlExpired++;
            }
        }

        // 1. Deduplicate near-identical active memories with V9 strict compatibility guards:
        //    NEVER merge across mismatched sensitivity_tier, scope_tags, category, memory_type, polarity, or double-pinned rows!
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
                if (!string.Equals(keeper.MemoryType, candidate.MemoryType, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(keeper.SensitivityTier, candidate.SensitivityTier, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!HaveIdenticalCanonicalScopes(keeper.ScopeTagsJson, candidate.ScopeTagsJson))
                    continue;
                if (keeper.Polarity != candidate.Polarity)
                    continue;

                bool isDup;
                if (keeper.IsEncrypted || candidate.IsEncrypted)
                {
                    isDup = !string.IsNullOrEmpty(keeper.ContentHash) &&
                            string.Equals(keeper.ContentHash, candidate.ContentHash, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    isDup = CanonicalMemoryManager.ComputeTokenJaccard(keeper.Content, candidate.Content) >= 0.86;
                }

                if (!isDup)
                    continue;

                // V8.1 Double-Pin Protection: NEVER archive either duplicate when both are explicitly pinned!
                if (keeper.IsPinned && candidate.IsPinned)
                    continue;

                if (candidate.IsPinned && !keeper.IsPinned)
                {
                    (keeper, candidate) = (candidate, keeper);
                }
                else if (!keeper.IsEncrypted && !candidate.IsEncrypted &&
                         !keeper.IsPinned &&
                         candidate.Content.Length > keeper.Content.Length &&
                         candidate.Importance >= keeper.Importance)
                {
                    (keeper, candidate) = (candidate, keeper);
                }

                keeper.Importance = Math.Min(1.0, Math.Max(keeper.Importance, candidate.Importance) + 0.04);
                keeper.AccessCount += candidate.AccessCount;
                keeper.CitedUsedCount += candidate.CitedUsedCount;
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

        // 2. Synaptic decay: archive stale, low-importance, never-used episodic items (> max(30, stability_days)); pinned items are immune!
        var surviving = active.Where(m => !retiredIds.Contains(m.Id)).ToList();
        var decayedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in surviving)
        {
            if (item.IsPinned)
                continue;
            if (!string.Equals(item.MemoryType, "episodic", StringComparison.OrdinalIgnoreCase))
                continue;
            var lastTouch = item.LastAccessedUtc ?? item.UpdatedAtUtc;
            var ageDays = (now - lastTouch).TotalDays;
            var decayThresholdDays = Math.Max(30.0, item.StabilityDays > 0 ? item.StabilityDays : 14.0);
            if (ageDays > decayThresholdDays && item.Importance <= 0.45 && item.AccessCount == 0 && item.CitedUsedCount == 0)
            {
                item.Status = "archived";
                item.ValidUntilUtc = now;
                _db.UpsertMemoryItem(item);
                decayedIds.Add(item.Id);
                decayedArchived++;
            }
        }

        // 3. Backfill entities & Zettelkasten links for surviving active items (use SearchSummary for encrypted L2)
        var activeSurviving = surviving.Where(m => !decayedIds.Contains(m.Id)).ToList();
        var entityLookup = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in activeSurviving)
        {
            var sourceText = item.IsEncrypted ? item.SearchSummary : item.Content;
            var entities = CanonicalMemoryManager.ExtractEntities(sourceText);
            var serialized = JsonSerializer.Serialize(entities);
            if (item.EntitiesJson != serialized && entities.Count > 0)
            {
                item.EntitiesJson = serialized;
                _db.UpsertMemoryItem(item);
            }

            // V9 Package 2: Hardened 1-hop graph never traverses L2/L3 nodes; only link L0/L1 items
            if (item.IsEncrypted || MemorySensitivityHelper.Parse(item.SensitivityTier) >= MemorySensitivityTier.L2_SensitivePrivate)
                continue;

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

        // 4. V9 Package 3: Unified transactional revocable MemScene sync (fixed-clock idempotent -> 0 mutations when unchanged!)
        var scenesUpdated = _db.SyncMemoryScenesTransactional(now);

        // 5. Prune old audit log entries so local SQLite stays bounded over long runs
        _db.PruneAuditLog(keepLatest: 10000);

        // 6. Count current Open Loops (overdue/due reminders + waiting approvals)
        var openLoops = _reminders.GetDueReminders(now).Count + _db.CountPendingTasks();

        var report = new MemoryConsolidationReport(
            MergedDuplicates: mergedDuplicates,
            LinksCreated: linksCreated,
            DecayedEpisodicArchived: decayedArchived,
            OpenLoopsDetected: openLoops,
            ExecutedAtUtc: now,
            TtlExpiredArchived: ttlExpired,
            ScenesUpdated: scenesUpdated);
        LastReport = report;

        if (mergedDuplicates > 0 || decayedArchived > 0 || ttlExpired > 0 || scenesUpdated > 0)
        {
            _db.AppendAudit(
                "memory_consolidation",
                "autodream_pass",
                "completed",
                $"merged={mergedDuplicates}, links={linksCreated}, decayed={decayedArchived}, ttl={ttlExpired}, scenes={scenesUpdated}, open_loops={openLoops}");
        }

        return report;
    }

    private static bool HaveIdenticalCanonicalScopes(string? scopesJsonA, string? scopesJsonB)
    {
        var setA = new HashSet<string>(PrivacySensitivityClassifier.ParseScopeTags(scopesJsonA), StringComparer.OrdinalIgnoreCase);
        var setB = new HashSet<string>(PrivacySensitivityClassifier.ParseScopeTags(scopesJsonB), StringComparer.OrdinalIgnoreCase);
        return setA.SetEquals(setB);
    }

    /// <summary>
    /// Builds a compact Working Brief (Cline Memory Bank / Letta Working Memory style)
    /// summarizing active Open Loops + top pinned L0/L1 semantic/procedural memories.
    /// V8.1.1 B5: Drops L3 Vault titles always and scrubs/omits L2 sensitive reminder &amp; approval
    /// titles when building outbound cloud or Work Mode briefs.
    /// </summary>
    public string BuildWorkingBrief(
        int maxMemories = 6,
        bool includePinnedMemories = true,
        bool isWorkMode = false,
        bool scrubForCloud = false)
    {
        var sb = new StringBuilder();
        var due = _reminders.GetDueReminders(DateTime.UtcNow);
        var pendingTasks = _db.ListTasks(AssistantTaskState.WaitingApproval).Take(5).ToList();

        var openLoopLines = new List<string>();
        foreach (var r in due.Take(4))
        {
            var safeTitle = SanitizeWorkingBriefTitle(r.Title, isWorkMode, scrubForCloud);
            if (!string.IsNullOrWhiteSpace(safeTitle))
                openLoopLines.Add($"- [Due Reminder] {safeTitle} ({r.DueDisplayLocal})");
        }
        foreach (var t in pendingTasks.Take(4))
        {
            var safeTitle = SanitizeWorkingBriefTitle(t.Title, isWorkMode, scrubForCloud);
            if (!string.IsNullOrWhiteSpace(safeTitle))
                openLoopLines.Add($"- [Pending Approval] {safeTitle} ({t.CapabilityId})");
        }

        if (openLoopLines.Count > 0)
        {
            sb.AppendLine("## Active Open Loops");
            foreach (var line in openLoopLines)
                sb.AppendLine(line);
        }

        if (includePinnedMemories && maxMemories > 0)
        {
            var pinned = _memory.FormatForPrompt(maxItems: maxMemories, isWorkMode: isWorkMode);
            if (!string.IsNullOrWhiteSpace(pinned))
            {
                if (sb.Length > 0)
                    sb.AppendLine();
                sb.AppendLine(pinned);
            }
        }

        return sb.ToString().Trim();
    }

    private static string? SanitizeWorkingBriefTitle(string? rawTitle, bool isWorkMode, bool scrubForCloud)
    {
        var trimmed = (rawTitle ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        var rawTier = PrivacySensitivityClassifier.Classify(trimmed, null, null).Tier;
        if (rawTier == MemorySensitivityTier.L3_VaultSecret)
            return null;

        if (!scrubForCloud && !isWorkMode)
        {
            var (redacted, _) = ContextCaptureService.RedactSensitiveText(trimmed);
            return ContextWindowManager.SanitizeUntrustedDelimiters(redacted);
        }

        var scrubbed = ContextWindowManager.ScrubTextForCloudHistory(trimmed, isWorkMode: isWorkMode);
        var scrubbedTier = PrivacySensitivityClassifier.Classify(scrubbed, null, null).Tier;
        if (rawTier >= MemorySensitivityTier.L2_SensitivePrivate || scrubbedTier >= MemorySensitivityTier.L2_SensitivePrivate)
            return isWorkMode ? null : "[Sensitive personal item omitted]";

        return ContextWindowManager.SanitizeUntrustedDelimiters(scrubbed);
    }
}
