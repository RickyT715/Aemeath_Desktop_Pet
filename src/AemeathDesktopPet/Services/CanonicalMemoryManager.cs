using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Loop 3 & Schema v4 host-authoritative Cognitive Memory Center backed by SQLite assistant.db.
/// Combines CoALA taxonomy (semantic/episodic/procedural), Stanford Generative Agents tripartite
/// retrieval scoring (Recency x Importance x Relevance + access reinforcement), Zep/Graphiti
/// bi-temporal superseding, Zettelkasten 1-hop entity linking, and prevent-relearn tombstones.
/// </summary>
public sealed partial class CanonicalMemoryManager
{
    private readonly AssistantDatabase _db;
    private readonly Func<BackendProcessManager?> _getBackend;
    private readonly HttpMessageHandler? _httpHandler;

    public event Action? MemoriesChanged;

    public long CurrentRevision => _db.GetLatestMemoryRevision();

    public CanonicalMemoryManager(
        AssistantDatabase db,
        BackendProcessManager? backend = null,
        HttpMessageHandler? httpHandler = null)
        : this(db, () => backend, httpHandler)
    {
    }

    public CanonicalMemoryManager(
        AssistantDatabase db,
        Func<BackendProcessManager?> getBackend,
        HttpMessageHandler? httpHandler = null)
    {
        _db = db;
        _getBackend = getBackend;
        _httpHandler = httpHandler;
    }

    public List<CanonicalMemoryItem> Search(string? query = null, string? statusFilter = "active")
    {
        var now = DateTime.UtcNow;
        var raw = _db.ListMemoryItems(statusFilter, query)
            .Where(m => !m.ExpiresAtUtc.HasValue || m.ExpiresAtUtc.Value > now)
            .ToList();

        if (!string.IsNullOrWhiteSpace(query) && raw.Count == 0 && statusFilter == "active")
        {
            // Fallback to cognitive token/entity scoring across active items when substring LIKE misses
            var allActive = _db.ListMemoryItems("active", null)
                .Where(m => !m.ExpiresAtUtc.HasValue || m.ExpiresAtUtc.Value > now)
                .ToList();
            return RankMemories(allActive, query, now)
                .Where(r => r.Relevance > 0.08)
                .Select(r => r.Item)
                .ToList();
        }

        return RankMemories(raw, query, now).Select(r => r.Item).ToList();
    }

    /// <summary>
    /// Ranked cognitive retrieval using Stanford tripartite scoring (Recency x Importance x Relevance)
    /// + synaptic access reinforcement + optional 1-hop Zettelkasten associative graph expansion.
    /// </summary>
    public List<CanonicalMemoryItem> RecallForContext(
        string? query,
        int maxItems = 10,
        bool includeAssociativeHops = true,
        bool recordAccess = true)
    {
        var now = DateTime.UtcNow;
        var active = _db.ListMemoryItems("active", null)
            .Where(m => !m.ExpiresAtUtc.HasValue || m.ExpiresAtUtc.Value > now)
            .ToList();
        if (active.Count == 0)
            return new List<CanonicalMemoryItem>();

        var ranked = RankMemories(active, query, now);
        var primaryCount = includeAssociativeHops ? Math.Max(1, maxItems - 2) : maxItems;
        var selected = ranked.Take(primaryCount).Select(r => r.Item).ToList();

        if (includeAssociativeHops && selected.Count < maxItems)
        {
            var byId = active.ToDictionary(m => m.Id, StringComparer.Ordinal);
            var selectedIds = new HashSet<string>(selected.Select(m => m.Id), StringComparer.Ordinal);
            var candidates = new Dictionary<string, double>(StringComparer.Ordinal);

            foreach (var seed in selected.Take(4))
            {
                foreach (var link in _db.ListMemoryLinksFor(seed.Id))
                {
                    var neighborId = link.SourceMemoryId == seed.Id ? link.TargetMemoryId : link.SourceMemoryId;
                    if (selectedIds.Contains(neighborId) || !byId.ContainsKey(neighborId))
                        continue;
                    candidates[neighborId] = Math.Max(candidates.GetValueOrDefault(neighborId), link.Weight);
                }
            }

            foreach (var pair in candidates.OrderByDescending(kv => kv.Value))
            {
                if (selected.Count >= maxItems)
                    break;
                selected.Add(byId[pair.Key]);
                selectedIds.Add(pair.Key);
            }
        }

        if (recordAccess && selected.Count > 0)
        {
            _db.RecordMemoryAccess(selected.Select(m => m.Id));
        }

        return selected;
    }

    public CanonicalMemoryItem? AddMemory(
        string content,
        string category = "fact",
        string memoryKey = "",
        string provenance = "user",
        string status = "active",
        DateTime? expiresAtUtc = null,
        string? memoryType = null,
        double? importance = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(content.Trim());
        var resolvedType = ResolveMemoryType(category, memoryType);
        var resolvedImportance = importance ?? ResolveDefaultImportance(category, provenance);
        var entities = ExtractEntities(safeContent);

        var item = new CanonicalMemoryItem
        {
            Category = category,
            MemoryType = resolvedType,
            MemoryKey = memoryKey,
            Content = safeContent,
            Importance = Math.Clamp(resolvedImportance, 0.05, 1.0),
            EntitiesJson = JsonSerializer.Serialize(entities),
            Provenance = provenance,
            Status = status,
            ExpiresAtUtc = expiresAtUtc,
            ValidFromUtc = DateTime.UtcNow
        };

        var rev = _db.UpsertMemoryItem(item);
        if (rev < 0)
        {
            _db.AppendAudit("memory", "relearn_blocked", "blocked", safeContent);
            return null;
        }

        if (status == "active" && entities.Count > 0)
            LinkSharedEntities(item, entities);

        _db.AppendAudit("memory", "upsert", "completed", $"rev={rev} [{category}/{resolvedType}] {safeContent}");
        MemoriesChanged?.Invoke();
        return item;
    }

    /// <summary>
    /// Mem0 + Zep admission & conflict evolution:
    /// - Identical/near-duplicate memory -> reinforces existing item (NOOP/reinforce)
    /// - Same non-empty MemoryKey with changed content -> bi-temporal SupersedeMemory
    /// - Otherwise -> inserts active memory and creates Zettelkasten entity links.
    /// </summary>
    public (CanonicalMemoryItem? Item, string Outcome) AddOrEvolveMemory(
        string content,
        string category = "fact",
        string memoryKey = "",
        string provenance = "user",
        string? memoryType = null,
        double? importance = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            return (null, "ignored");

        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(content.Trim());
        var active = _db.ListMemoryItems("active", null);

        // 1. Check exact or near-duplicate active memory
        var normalizedNew = NormalizeForMatch(safeContent);
        foreach (var existing in active)
        {
            if (NormalizeForMatch(existing.Content) == normalizedNew ||
                ComputeTokenJaccard(existing.Content, safeContent) >= 0.88)
            {
                existing.Importance = Math.Min(1.0, Math.Max(existing.Importance, importance ?? existing.Importance) + 0.05);
                existing.AccessCount++;
                existing.LastAccessedUtc = DateTime.UtcNow;
                _db.UpsertMemoryItem(existing);
                _db.AppendAudit("memory", "reinforce_duplicate", "completed", existing.Id);
                MemoriesChanged?.Invoke();
                return (existing, "reinforced");
            }
        }

        // 2. Check same MemoryKey conflict -> bi-temporal supersede
        if (!string.IsNullOrWhiteSpace(memoryKey))
        {
            var sameKey = active.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.MemoryKey) &&
                string.Equals(m.MemoryKey.Trim(), memoryKey.Trim(), StringComparison.OrdinalIgnoreCase));
            if (sameKey != null)
            {
                var evolved = SupersedeMemory(sameKey.Id, safeContent, category);
                return evolved != null ? (evolved, "superseded") : (null, "blocked");
            }
        }

        var added = AddMemory(safeContent, category, memoryKey, provenance, "active", null, memoryType, importance);
        return added != null ? (added, "added") : (null, "blocked");
    }

    public bool UpdateMemory(string id, string newContent, string? newCategory = null)
    {
        var existing = _db.GetMemoryItem(id);
        if (existing == null || string.IsNullOrWhiteSpace(newContent))
            return false;

        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(newContent.Trim());
        existing.Content = safeContent;
        if (!string.IsNullOrWhiteSpace(newCategory))
        {
            existing.Category = newCategory;
            existing.MemoryType = ResolveMemoryType(newCategory, null);
        }
        existing.EntitiesJson = JsonSerializer.Serialize(ExtractEntities(safeContent));
        existing.Importance = Math.Min(1.0, existing.Importance + 0.05);
        existing.Status = "active";

        var rev = _db.UpsertMemoryItem(existing);
        if (rev < 0)
        {
            _db.AppendAudit("memory", "edit_blocked", "blocked", safeContent);
            return false;
        }
        _db.AppendAudit("memory", "edit", "completed", $"id={id} rev={rev}");
        MemoriesChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Temporal memory evolution (Zep/Graphiti-lite): archives an outdated active fact with
    /// valid_until_utc + superseded_by_id and records the new active fact cleanly.
    /// </summary>
    public CanonicalMemoryItem? SupersedeMemory(string oldId, string newContent, string? newCategory = null)
    {
        var existing = _db.GetMemoryItem(oldId);
        if (existing == null || string.IsNullOrWhiteSpace(newContent))
            return null;

        var replacement = AddMemory(
            newContent,
            category: string.IsNullOrWhiteSpace(newCategory) ? existing.Category : newCategory,
            memoryKey: existing.MemoryKey,
            provenance: "temporal_supersede",
            memoryType: existing.MemoryType,
            importance: Math.Max(existing.Importance, 0.75));
        if (replacement == null)
            return null;

        _db.SupersedeMemoryItem(oldId, replacement.Id);
        _db.UpsertMemoryLink(new MemoryLinkRecord
        {
            SourceMemoryId = replacement.Id,
            TargetMemoryId = oldId,
            RelationType = "supersedes",
            Weight = 1.0
        });
        _db.AppendAudit("memory", "supersede", "completed", $"{oldId} -> {replacement.Id}");
        MemoriesChanged?.Invoke();
        return replacement;
    }

    /// <summary>
    /// Returns the chronological evolution chain (superseded predecessors + current active item).
    /// </summary>
    public List<CanonicalMemoryItem> GetEvolutionHistory(string memoryId)
    {
        var all = _db.ListMemoryItems(statusFilter: null, query: null);
        var byId = all.ToDictionary(m => m.Id, StringComparer.Ordinal);
        if (!byId.TryGetValue(memoryId, out var current))
            return new List<CanonicalMemoryItem>();

        var chain = new List<CanonicalMemoryItem> { current };
        var visited = new HashSet<string>(StringComparer.Ordinal) { current.Id };

        // Walk backward to predecessors superseded by the current item
        var cursorId = current.Id;
        while (true)
        {
            var prev = all.FirstOrDefault(m =>
                string.Equals(m.SupersededById, cursorId, StringComparison.Ordinal) &&
                visited.Add(m.Id));
            if (prev == null)
                break;
            chain.Insert(0, prev);
            cursorId = prev.Id;
        }

        // Walk forward if caller passed an already-superseded item
        cursorId = current.SupersededById;
        while (!string.IsNullOrWhiteSpace(cursorId) &&
               visited.Add(cursorId) &&
               byId.TryGetValue(cursorId, out var next))
        {
            chain.Add(next);
            cursorId = next.SupersededById;
        }

        return chain;
    }

    public bool ConfirmProposal(string id)
    {
        var existing = _db.GetMemoryItem(id);
        if (existing == null || existing.Status != "pending_review")
            return false;

        existing.Status = "active";
        var rev = _db.UpsertMemoryItem(existing);
        if (rev < 0)
            return false;
        _db.AppendAudit("memory", "confirm_proposal", "completed", existing.Content);
        MemoriesChanged?.Invoke();
        return true;
    }

    public async Task<bool> ForgetMemoryAsync(string id, bool preventRelearn = true, CancellationToken ct = default)
    {
        var existing = _db.GetMemoryItem(id);
        if (existing == null)
            return false;

        var rev = _db.ForgetMemoryItem(id, preventRelearn);
        _db.AppendAudit("memory", "forget", "completed", $"id={id}, preventRelearn={preventRelearn}, rev={rev}");

        // Propagate deletion to derived Python ChromaDB cache if sidecar is live
        var backend = _getBackend();
        if (backend is { IsReady: true })
        {
            try
            {
                using var http = _httpHandler != null
                    ? new HttpClient(_httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) }
                    : new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

                using var req = new HttpRequestMessage(
                    HttpMethod.Delete,
                    $"http://127.0.0.1:{backend.Port}/memory/forget")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { query = existing.Content }),
                        Encoding.UTF8,
                        "application/json")
                };
                if (!string.IsNullOrEmpty(backend.AuthToken))
                {
                    req.Headers.Authorization =
                        new AuthenticationHeaderValue("Bearer", backend.AuthToken);
                }

                using var _ = await http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch
            {
                // Sidecar cache invalidation is best-effort; host SQLite remains canonical
            }
        }

        MemoriesChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Formats a byte-stable pinned memory block ordered deterministically (by ID/type)
    /// so cloud/local KV-cache prefixes remain identical between turns until memory revision changes.
    /// </summary>
    public string FormatForPrompt(int maxItems = 12, string? query = null)
    {
        var items = string.IsNullOrWhiteSpace(query)
            ? _db.ListMemoryItems("active", null)
                .Where(m => !m.ExpiresAtUtc.HasValue || m.ExpiresAtUtc.Value > DateTime.UtcNow)
                .OrderByDescending(m => m.Importance)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .Take(maxItems)
                .ToList()
            : RecallForContext(query, maxItems, includeAssociativeHops: true, recordAccess: true);

        if (items.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine("## Canonical User Memory (Host Verified)");
        foreach (var item in items)
        {
            var typeTag = string.IsNullOrWhiteSpace(item.MemoryType) ? "semantic" : item.MemoryType;
            sb.AppendLine($"- [{item.Category}/{typeTag}] {item.Content}");
        }
        return sb.ToString().TrimEnd();
    }

    public static double ComputeCognitiveScore(CanonicalMemoryItem item, string? query, DateTime nowUtc, out double relevance)
    {
        var anchorTime = item.LastAccessedUtc ?? item.UpdatedAtUtc;
        var ageDays = Math.Max(0.0, (nowUtc - anchorTime).TotalDays);
        var halfLifeDays = item.MemoryType switch
        {
            "procedural" => 180.0,
            "episodic" => 14.0,
            _ => 90.0
        };
        var recency = Math.Exp(-Math.Log(2.0) * ageDays / halfLifeDays);
        var importance = Math.Clamp(item.Importance, 0.05, 1.0);
        var accessBoost = Math.Min(0.15, Math.Log(1.0 + Math.Max(0, item.AccessCount)) * 0.05);

        if (string.IsNullOrWhiteSpace(query))
        {
            relevance = 0.5;
            return (0.45 * recency) + (0.40 * importance) + accessBoost;
        }

        relevance = ComputeQueryRelevance(item, query);
        return (0.20 * recency) + (0.25 * importance) + (0.55 * relevance) + accessBoost;
    }

    private static List<(CanonicalMemoryItem Item, double Score, double Relevance)> RankMemories(
        List<CanonicalMemoryItem> items,
        string? query,
        DateTime nowUtc)
    {
        return items
            .Select(m =>
            {
                var score = ComputeCognitiveScore(m, query, nowUtc, out var rel);
                return (Item: m, Score: score, Relevance: rel);
            })
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Item.UpdatedAtUtc)
            .ToList();
    }

    private void LinkSharedEntities(CanonicalMemoryItem item, List<string> entities)
    {
        if (entities.Count == 0)
            return;

        // Bound inline linking to the 32 most recent active memories and write in a single
        // batched WAL transaction (O(1) fsync). Full graph backfill runs in MemoryConsolidationService.
        var entitySet = new HashSet<string>(entities, StringComparer.OrdinalIgnoreCase);
        var recentCandidates = _db.ListRecentMemoryEntitiesForLinking(limit: 32);
        var links = new List<MemoryLinkRecord>(4);

        foreach (var (otherId, otherEntitiesJson) in recentCandidates)
        {
            if (otherId == item.Id)
                continue;
            var otherEntities = ParseEntities(otherEntitiesJson);
            if (otherEntities.Count == 0)
                continue;
            var overlap = otherEntities.Count(e => entitySet.Contains(e));
            if (overlap == 0)
                continue;

            var weight = Math.Clamp(0.35 + (0.20 * overlap), 0.35, 0.95);
            links.Add(new MemoryLinkRecord
            {
                SourceMemoryId = item.Id,
                TargetMemoryId = otherId,
                RelationType = "related_entity",
                Weight = weight
            });
            if (links.Count >= 4)
                break;
        }

        if (links.Count > 0)
            _db.UpsertMemoryLinksBatch(links);
    }

    public static List<string> ExtractEntities(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new List<string>();

        var entities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in EntityIdentifierRegex().Matches(text))
        {
            var token = m.Value.Trim();
            if (token.Length >= 3 && !StopWords.Contains(token))
                entities.Add(token);
        }

        foreach (Match m in CjkSpanRegex().Matches(text))
        {
            var span = m.Value.Trim();
            if (span.Length >= 2)
                entities.Add(span.Length > 8 ? span[..8] : span);
        }

        return entities.Take(12).ToList();
    }

    internal static double ComputeTokenJaccard(string a, string b)
    {
        var ta = TokenizeForSimilarity(a);
        var tb = TokenizeForSimilarity(b);
        if (ta.Count == 0 || tb.Count == 0)
            return 0;
        var intersection = ta.Count(t => tb.Contains(t));
        var union = ta.Count + tb.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static double ComputeQueryRelevance(CanonicalMemoryItem item, string query)
    {
        var q = query.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q))
            return 0.5;
        var haystack = $"{item.Category} {item.MemoryKey} {item.Content} {item.EntitiesJson}".ToLowerInvariant();
        if (haystack.Contains(q, StringComparison.Ordinal))
            return 1.0;

        var qTokens = TokenizeForSimilarity(q);
        if (qTokens.Count == 0)
            return 0;
        var hTokens = TokenizeForSimilarity(haystack);
        var hits = qTokens.Count(t => hTokens.Contains(t) || haystack.Contains(t, StringComparison.Ordinal));
        return (double)hits / qTokens.Count;
    }

    private static HashSet<string> TokenizeForSimilarity(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in SimilarityTokenRegex().Matches(text.ToLowerInvariant()))
        {
            var tok = m.Value;
            if (tok.Length >= 2 && !StopWords.Contains(tok))
                set.Add(tok);
        }
        // Add CJK bigrams for Chinese/Japanese matching
        var cjk = new StringBuilder();
        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF)
                cjk.Append(ch);
            else if (cjk.Length > 0)
            {
                AddBigrams(cjk.ToString(), set);
                cjk.Clear();
            }
        }
        if (cjk.Length > 0)
            AddBigrams(cjk.ToString(), set);
        return set;
    }

    private static void AddBigrams(string cjk, HashSet<string> set)
    {
        if (cjk.Length == 1)
        {
            set.Add(cjk);
            return;
        }
        for (var i = 0; i < cjk.Length - 1; i++)
            set.Add(cjk.Substring(i, 2));
    }

    private static List<string> ParseEntities(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new List<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static string ResolveMemoryType(string category, string? explicitType)
    {
        if (!string.IsNullOrWhiteSpace(explicitType))
            return explicitType.Trim().ToLowerInvariant();
        return (category ?? "fact").Trim().ToLowerInvariant() switch
        {
            "episode" or "event" => "episodic",
            "procedure" or "workflow" or "skill" or "rule" => "procedural",
            _ => "semantic"
        };
    }

    private static double ResolveDefaultImportance(string category, string provenance)
    {
        var baseScore = (category ?? "fact").Trim().ToLowerInvariant() switch
        {
            "profile" or "preference" => 0.85,
            "procedure" or "workflow" or "rule" => 0.80,
            "fact" => 0.70,
            "event" => 0.60,
            "episode" => 0.45,
            _ => 0.65
        };
        if (string.Equals(provenance, "user", StringComparison.OrdinalIgnoreCase))
            baseScore = Math.Min(1.0, baseScore + 0.08);
        return baseScore;
    }

    private static string NormalizeForMatch(string text)
        => WhitespaceRegex().Replace(text.Trim().ToLowerInvariant(), " ");

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "have", "will", "user", "prefers", "about", "into", "when"
    };

    [GeneratedRegex(@"[A-Z][a-zA-Z0-9_.\-]{2,}|[a-zA-Z0-9_\-]+\.(?:cs|py|md|pdf|json|xaml|ics|eml)", RegexOptions.Compiled)]
    private static partial Regex EntityIdentifierRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff]{2,12}", RegexOptions.Compiled)]
    private static partial Regex CjkSpanRegex();

    [GeneratedRegex(@"[a-zA-Z0-9_\-\.]{2,}", RegexOptions.Compiled)]
    private static partial Regex SimilarityTokenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();
}
