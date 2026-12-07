using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// V7 Unified Single-Track Cognitive &amp; Privacy-Aware Memory Center backed by SQLite assistant.db.
/// Combines:
/// - MIRIX-2.0 multi-type taxonomy (semantic / episodic / procedural / belief) + L3 Knowledge Vault
/// - Embedded Vector DB (Qwen3-Embedding-0.6B MRL-512 SQ8 + offline semantic hash fallback) + FTS5 + 1-hop Graph + Stanford Tripartite RRF
/// - 4-Tier Contextual Integrity sensitivity (L0/L1/L2/L3) + AES-256-GCM L2 encryption at rest
/// - Option B Reversible On-Device Pseudonymization for Cloud LLM / Antigravity
/// - Option A Pending Confirmation Queue for automatically extracted L2 sensitive items
/// - Zep/Graphiti bi-temporal superseding &amp; SHA-256 content-hash prevent_relearn tombstones.
/// </summary>
public sealed partial class CanonicalMemoryManager
{
    private readonly AssistantDatabase _db;
    private readonly Func<BackendProcessManager?> _getBackend;
    private readonly HttpMessageHandler? _httpHandler;
    private readonly MemoryCryptoService? _crypto;
    private readonly MemoryVectorIndexService? _vectorIndex;
    private readonly ILocalRerankerProvider? _reranker;

    public event Action? MemoriesChanged;

    public long CurrentRevision => _db.GetLatestMemoryRevision();
    public MemoryCryptoService? Crypto => _crypto;
    public MemoryVectorIndexService? VectorIndex => _vectorIndex;

    public CanonicalMemoryManager(
        AssistantDatabase db,
        BackendProcessManager? backend = null,
        HttpMessageHandler? httpHandler = null,
        MemoryCryptoService? crypto = null,
        MemoryVectorIndexService? vectorIndex = null,
        ILocalRerankerProvider? reranker = null)
        : this(db, () => backend, httpHandler, crypto, vectorIndex, reranker)
    {
    }

    public CanonicalMemoryManager(
        AssistantDatabase db,
        Func<BackendProcessManager?> getBackend,
        HttpMessageHandler? httpHandler = null,
        MemoryCryptoService? crypto = null,
        MemoryVectorIndexService? vectorIndex = null,
        ILocalRerankerProvider? reranker = null)
    {
        _db = db;
        _getBackend = getBackend;
        _httpHandler = httpHandler;
        _crypto = crypto;
        _vectorIndex = vectorIndex;
        _reranker = reranker;
    }

    public List<CanonicalMemoryItem> Search(string? query = null, string? statusFilter = "active")
    {
        var now = DateTime.UtcNow;
        var allFiltered = _db.ListMemoryItems(statusFilter, null)
            .Where(m => !m.ExpiresAtUtc.HasValue || m.ExpiresAtUtc.Value > now)
            .Where(m => !string.Equals(m.SensitivityTier, "L3", StringComparison.OrdinalIgnoreCase))
            .ToList();

        DecryptAllInPlace(allFiltered);

        if (string.IsNullOrWhiteSpace(query))
            return RankMemories(allFiltered, null, now).Select(r => r.Item).ToList();

        var qLower = query.Trim().ToLowerInvariant();
        var directMatches = allFiltered
            .Where(m =>
                (m.Content ?? "").Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                (m.SearchSummary ?? "").Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                (m.Category ?? "").Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                (m.MemoryKey ?? "").Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                (m.EntitiesJson ?? "").Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                (m.ScopeTagsJson ?? "").Contains(qLower, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (directMatches.Count > 0)
            return RankMemories(directMatches, query, now).Select(r => r.Item).ToList();

        // Fallback to FTS5 + cognitive token/entity scoring
        var ftsIds = new HashSet<string>(_db.SearchMemoryFts(query, limit: 20).Select(x => x.MemoryId), StringComparer.Ordinal);
        return RankMemories(allFiltered, query, now)
            .Where(r => r.Relevance > 0.08 || ftsIds.Contains(r.Item.Id))
            .Select(r => r.Item)
            .ToList();
    }

    /// <summary>
    /// V8.1 P0-10 Safe Forget Matcher: disables graph expansion, category/scope wildcards, and
    /// low-threshold fuzzy fallback so destructive forget commands never wipe unrelated siblings.
    /// Exact memory ID always returns that single candidate; otherwise requires direct match on
    /// content, memory key, or safe summary.
    /// </summary>
    public List<CanonicalMemoryItem> FindForgetCandidates(string target)
    {
        var trimmed = (target ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new List<CanonicalMemoryItem>();

        var now = DateTime.UtcNow;
        var exact = _db.GetMemoryItem(trimmed);
        if (exact != null
            && string.Equals(exact.Status, "active", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(exact.SensitivityTier, "L3", StringComparison.OrdinalIgnoreCase))
        {
            if (_crypto != null)
                _crypto.DecryptInPlace(exact);
            return new List<CanonicalMemoryItem> { exact };
        }

        var active = LoadActiveRecallableMemories(now, decryptAll: true);
        var matches = active
            .Where(m =>
                (m.Content ?? "").Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(m.MemoryKey) &&
                 string.Equals(m.MemoryKey.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(m.SearchSummary) &&
                 m.SearchSummary.Contains(trimmed, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        return RankMemories(matches, trimmed, now).Select(r => r.Item).ToList();
    }

    /// <summary>
    /// V8.1.1 P0-10: Returns true ONLY when <paramref name="target"/> is an exact memory ID match
    /// or an exact normalized content match — NEVER a substring-only hit.
    /// </summary>
    public static bool IsExactForgetTargetMatch(CanonicalMemoryItem item, string target)
    {
        var trimmed = (target ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || item == null)
            return false;

        if (string.Equals(item.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            return true;

        var targetHash = MemoryCryptoService.ComputeNormalizedContentHash(trimmed);
        if (!string.IsNullOrEmpty(targetHash)
            && !string.IsNullOrEmpty(item.ContentHash)
            && string.Equals(item.ContentHash, targetHash, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(item.Content))
        {
            var itemHash = MemoryCryptoService.ComputeNormalizedContentHash(item.Content);
            if (!string.IsNullOrEmpty(targetHash)
                && string.Equals(itemHash, targetHash, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public const int MmrCandidatePoolLimit = 16;
    public const int DefaultEvidenceRefCap = 6;
    public const double MemoryMmrLambda = 0.72;

    private static readonly HashSet<string> StandaloneTrivialGreetings = new(StringComparer.OrdinalIgnoreCase)
    {
        "hi", "hello", "hey", "yo", "thanks", "thank you", "thx", "ty",
        "ok", "okay", "k", "cool", "got it", "sure", "yes", "no", "yep", "nope",
        "nice", "great", "bye", "goodbye", "gn", "good night", "good morning", "gm",
        "你好", "您好", "嗨", "哈喽", "谢谢", "感谢", "多谢",
        "好的", "好", "行", "嗯", "嗯嗯", "哦", "收到",
        "晚安", "早安", "早上好", "晚上好", "拜拜", "再见"
    };

    private static readonly char[] TrivialTrailingPunctuation =
        { '!', '.', '~', ',', '！', '。', '～', '，', '、', ' ', '\t' };

    /// <summary>
    /// V9 Package 2: Deterministic standalone greeting/acknowledgment detector (&lt;=16 chars,
    /// zero slash commands, zero explicit recall cues) so pure social turns skip SQL/FTS5/vector/KB work.
    /// </summary>
    public static bool IsTrivialGreetingOrAck(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 16 || trimmed.StartsWith('/'))
            return false;
        if (trimmed.Contains('?') || trimmed.Contains('？'))
            return false;

        var normalized = trimmed.TrimEnd(TrivialTrailingPunctuation);
        if (string.IsNullOrEmpty(normalized))
            return false;
        return StandaloneTrivialGreetings.Contains(normalized);
    }

    internal static bool IsExplicitRecapIntent(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return false;
        var lower = query.Trim().ToLowerInvariant();
        return lower.Contains("summarize what you know", StringComparison.Ordinal)
            || lower.Contains("recap my profile", StringComparison.Ordinal)
            || lower.Contains("what do you remember about me", StringComparison.Ordinal)
            || lower.Contains("my profile summary", StringComparison.Ordinal)
            || lower.Contains("总结一下你记住的", StringComparison.Ordinal)
            || lower.Contains("回顾我的信息", StringComparison.Ordinal)
            || lower.Contains("我的个人画像", StringComparison.Ordinal)
            || lower.Contains("你记得关于我的", StringComparison.Ordinal);
    }

    /// <summary>
    /// Ranked cognitive retrieval using Stanford/FSRS scoring + FTS5 + CRAG Abstention Gate
    /// + privacy-safe lexical MMR (lambda=0.72) + hardened 1-hop associative graph expansion with JIT Top-K L2 decryption.
    /// </summary>
    public List<CanonicalMemoryItem> RecallForContext(
        string? query,
        int maxItems = 10,
        bool includeAssociativeHops = true,
        bool recordAccess = true)
    {
        if (IsTrivialGreetingOrAck(query))
            return new List<CanonicalMemoryItem>();

        var now = DateTime.UtcNow;
        var active = LoadActiveRecallableMemories(now, decryptAll: false);
        if (active.Count == 0)
            return new List<CanonicalMemoryItem>();

        var ranked = RankMemories(active, query, now);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var ftsIds = new HashSet<string>(_db.SearchMemoryFts(query, limit: 20).Select(x => x.MemoryId), StringComparer.Ordinal);

            // V8.1 CRAG Abstention Gate: require content-grounded signal (FTS5 or lexical relevance >= 0.10),
            // NEVER pass solely on shared broad scope!
            ranked = ranked
                .Where(r => ftsIds.Contains(r.Item.Id) || r.Relevance >= 0.10)
                .ToList();

            if (ranked.Count == 0)
                return new List<CanonicalMemoryItem>();
        }

        var primaryCount = includeAssociativeHops ? Math.Max(1, maxItems - 2) : maxItems;
        var pool = ranked
            .Take(MmrCandidatePoolLimit)
            .Select(r => (r.Item, r.Score))
            .ToList();
        var selected = string.IsNullOrWhiteSpace(query)
            ? pool.Take(primaryCount).Select(p => p.Item).ToList()
            : SelectWithLexicalMmr(pool, maxSelect: primaryCount, lambda: MemoryMmrLambda);

        if (includeAssociativeHops && selected.Count > 0 && selected.Count < maxItems)
            ExpandAssociativeHops(selected, active, maxItems, now);

        // V8 JIT Top-K Decryption: decrypt ONLY the final returned Top-K items!
        DecryptAllInPlace(selected);

        if (recordAccess && selected.Count > 0)
            _db.RecordMemoryAccess(selected.Select(m => m.Id));

        return selected;
    }

    /// <summary>
    /// V9 4-Way Hybrid RRF Memory Recall with Trivial-Turn Bypass, CRAG Abstention Gate,
    /// Privacy-Safe Lexical MMR (lambda=0.72 over &lt;=16 grounded candidates), Hardened 1-Hop Graph &amp; JIT Top-K Decryption.
    /// NEVER recalls L3 Vault secrets; abstains cleanly (returns 0) when query has zero grounded signals!
    /// </summary>
    public async Task<(List<CanonicalMemoryItem> Items, MemoryRecallTelemetry Telemetry)> RecallForContextAsync(
        string? query,
        int maxItems = 10,
        bool includeAssociativeHops = true,
        bool recordAccess = true,
        CancellationToken ct = default,
        bool decryptSelected = true)
    {
        var (scored, telemetry) = await RecallScoredCandidatesAsync(
            query,
            maxItems: maxItems,
            includeAssociativeHops: includeAssociativeHops,
            applyMmr: true,
            recordAccess: recordAccess,
            ct: ct,
            decryptSelected: decryptSelected).ConfigureAwait(false);
        return (scored.Select(x => x.Item).ToList(), telemetry);
    }

    private async Task<(List<(CanonicalMemoryItem Item, double Score)> Items, MemoryRecallTelemetry Telemetry)> RecallScoredCandidatesAsync(
        string? query,
        int maxItems,
        bool includeAssociativeHops,
        bool applyMmr,
        bool recordAccess,
        CancellationToken ct,
        bool decryptSelected)
    {
        var sw = Stopwatch.StartNew();

        // V9 Package 2: Standalone greeting/acknowledgment retrieval bypass (0 SQL / FTS5 / vector calls!)
        if (IsTrivialGreetingOrAck(query))
        {
            sw.Stop();
            return (new List<(CanonicalMemoryItem Item, double Score)>(), new MemoryRecallTelemetry(
                TotalMs: (int)sw.ElapsedMilliseconds,
                EmbeddingModelUsed: "none",
                UsedDenseVectors: false,
                UsedFts5: false,
                UsedGraphHops: false,
                UsedReranker: false,
                InferredScopes: Array.Empty<string>(),
                CandidateCount: 0,
                ReturnedCount: 0,
                PseudonymizedCount: 0,
                BlockedCount: 0));
        }

        var now = DateTime.UtcNow;
        var inferredScopes = PrivacySensitivityClassifier.InferQueryScopes(query);
        var active = LoadActiveRecallableMemories(now, decryptAll: false);

        if (active.Count == 0)
        {
            sw.Stop();
            return (new List<(CanonicalMemoryItem Item, double Score)>(), new MemoryRecallTelemetry(
                TotalMs: (int)sw.ElapsedMilliseconds,
                EmbeddingModelUsed: _vectorIndex?.ActiveModelId ?? "none",
                UsedDenseVectors: false,
                UsedFts5: false,
                UsedGraphHops: false,
                UsedReranker: false,
                InferredScopes: inferredScopes,
                CandidateCount: 0,
                ReturnedCount: 0,
                PseudonymizedCount: 0,
                BlockedCount: 0));
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            var topScored = RankMemories(active, null, now)
                .Take(maxItems)
                .Select(r => (r.Item, r.Score))
                .ToList();
            var topItems = topScored.Select(x => x.Item).ToList();
            if (decryptSelected)
                DecryptAllInPlace(topItems);
            if (recordAccess && topItems.Count > 0)
                _db.RecordMemoryAccess(topItems.Select(m => m.Id));
            sw.Stop();
            return (topScored, new MemoryRecallTelemetry(
                TotalMs: (int)sw.ElapsedMilliseconds,
                EmbeddingModelUsed: "none",
                UsedDenseVectors: false,
                UsedFts5: false,
                UsedGraphHops: false,
                UsedReranker: false,
                InferredScopes: inferredScopes,
                CandidateCount: active.Count,
                ReturnedCount: topItems.Count,
                PseudonymizedCount: 0,
                BlockedCount: 0));
        }

        var byId = active.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var rrfScores = new Dictionary<string, double>(StringComparer.Ordinal);
        var groundedIds = new HashSet<string>(StringComparer.Ordinal);
        const double rrfK = 60.0;

        void AddRrfRankings(IEnumerable<string> orderedIds, double weight)
        {
            var rank = 1;
            foreach (var id in orderedIds)
            {
                if (!byId.ContainsKey(id))
                    continue;
                rrfScores[id] = rrfScores.GetValueOrDefault(id) + (weight / (rrfK + rank));
                rank++;
            }
        }

        // Channel 1: Embedded Dense Vector DB (Coverage-Gated Neural Union)
        var usedVectors = false;
        var modelUsed = "none";
        var vecHitIds = new List<string>();
        if (_vectorIndex != null)
        {
            var (vecHits, usedModel) = await _vectorIndex.SearchVectorsAsync(query, topK: 20, ct).ConfigureAwait(false);
            modelUsed = usedModel;
            if (vecHits.Count > 0)
            {
                usedVectors = true;
                foreach (var (memId, _) in vecHits)
                {
                    if (byId.ContainsKey(memId))
                    {
                        vecHitIds.Add(memId);
                        groundedIds.Add(memId);
                    }
                }
                AddRrfRankings(vecHitIds, weight: 0.42);
            }
        }

        // Channel 2: SQLite FTS5 BM25
        var ftsHits = _db.SearchMemoryFts(query, limit: 20);
        var usedFts = ftsHits.Count > 0;
        if (usedFts)
        {
            foreach (var (memId, _) in ftsHits)
            {
                if (byId.ContainsKey(memId))
                    groundedIds.Add(memId);
            }
            AddRrfRankings(ftsHits.Select(h => h.MemoryId), weight: 0.28);
        }

        // Channel 3: Stanford / FSRS Cognitive Ranking (scored over SearchSummary for encrypted L2 — zero bulk decrypt!)
        var tripartite = RankMemories(active, query, now);
        foreach (var r in tripartite)
        {
            if (r.Relevance >= 0.10)
                groundedIds.Add(r.Item.Id);
        }

        // Channel 4: SimpleMem Scope Alignment bonus (boosts ONLY content-grounded hits;
        // NEVER bypasses CRAG Abstention Gate on scope overlap alone!)
        foreach (var item in active)
        {
            if (!groundedIds.Contains(item.Id))
                continue;
            var itemScopes = PrivacySensitivityClassifier.ParseScopeTags(item.ScopeTagsJson);
            var scopeOverlap = itemScopes.Any(s => s != "general" && inferredScopes.Contains(s, StringComparer.OrdinalIgnoreCase));
            if (scopeOverlap)
            {
                rrfScores[item.Id] = rrfScores.GetValueOrDefault(item.Id) + (0.08 / (rrfK + 5.0));
            }
        }

        // V8 Memory Recall CRAG Abstention Gate: require >= 1 query-grounded signal before Cognitive/Stability promotes any row!
        if (groundedIds.Count == 0)
        {
            sw.Stop();
            return (new List<(CanonicalMemoryItem Item, double Score)>(), new MemoryRecallTelemetry(
                TotalMs: (int)sw.ElapsedMilliseconds,
                EmbeddingModelUsed: modelUsed,
                UsedDenseVectors: usedVectors,
                UsedFts5: usedFts,
                UsedGraphHops: false,
                UsedReranker: false,
                InferredScopes: inferredScopes,
                CandidateCount: active.Count,
                ReturnedCount: 0,
                PseudonymizedCount: 0,
                BlockedCount: 0));
        }

        AddRrfRankings(tripartite.Where(r => groundedIds.Contains(r.Item.Id)).Take(20).Select(r => r.Item.Id), weight: 0.22);

        // V9 Package 2: Cap directly grounded candidate pool at <=16 items (using SearchSummary for L2, zero bulk decrypt!)
        var orderedCandidates = rrfScores
            .Where(kv => groundedIds.Contains(kv.Key))
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => byId[kv.Key].Importance)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(MmrCandidatePoolLimit)
            .Select(kv => (Item: byId[kv.Key], Score: kv.Value))
            .ToList();

        // Optional Cross-Encoder Rerank (Qwen3-Reranker-0.6B when Ollama reranker is configured)
        var usedReranker = false;
        if (_reranker is { IsConfigured: true } && orderedCandidates.Count > 2)
        {
            try
            {
                var docs = orderedCandidates
                    .Select(c => GetMmrSafeText(c.Item))
                    .ToList();
                var reranked = await _reranker.RerankAsync(query, docs, Math.Min(MmrCandidatePoolLimit, Math.Max(maxItems, 8)), ct).ConfigureAwait(false);
                if (reranked is { Count: > 0 })
                {
                    usedReranker = true;
                    var reordered = new List<(CanonicalMemoryItem Item, double Score)>(reranked.Count);
                    foreach (var (idx, rScore) in reranked.OrderByDescending(x => x.Score))
                    {
                        if (idx >= 0 && idx < orderedCandidates.Count)
                            reordered.Add((orderedCandidates[idx].Item, rScore));
                    }
                    if (reordered.Count > 0)
                        orderedCandidates = reordered;
                }
            }
            catch
            {
                // Reranker failure degrades smoothly to RRF order
            }
        }

        var primaryCount = includeAssociativeHops ? Math.Max(1, maxItems - 2) : maxItems;
        var selectedItems = applyMmr
            ? SelectWithLexicalMmr(orderedCandidates, maxSelect: primaryCount, lambda: MemoryMmrLambda)
            : orderedCandidates.Take(primaryCount).Select(c => c.Item).ToList();

        var beforeHops = selectedItems.Count;
        if (includeAssociativeHops && selectedItems.Count > 0 && selectedItems.Count < maxItems)
            ExpandAssociativeHops(selectedItems, active, maxItems, now);
        var usedGraphHops = selectedItems.Count > beforeHops;

        // V8 JIT Top-K Decryption: decrypt ONLY the final returned Top-K items (or defer to destination gate)!
        if (decryptSelected)
            DecryptAllInPlace(selectedItems);

        if (recordAccess && selectedItems.Count > 0)
            _db.RecordMemoryAccess(selectedItems.Select(m => m.Id));

        var scoreById = orderedCandidates.ToDictionary(c => c.Item.Id, c => c.Score, StringComparer.Ordinal);
        var finalScored = selectedItems
            .Select(item => (item, scoreById.TryGetValue(item.Id, out var sc) ? sc : 0.01))
            .ToList();

        sw.Stop();
        var telemetry = new MemoryRecallTelemetry(
            TotalMs: (int)sw.ElapsedMilliseconds,
            EmbeddingModelUsed: modelUsed,
            UsedDenseVectors: usedVectors,
            UsedFts5: usedFts,
            UsedGraphHops: usedGraphHops,
            UsedReranker: usedReranker,
            InferredScopes: inferredScopes,
            CandidateCount: active.Count,
            ReturnedCount: finalScored.Count,
            PseudonymizedCount: 0,
            BlockedCount: 0);

        return (finalScored, telemetry);
    }

    /// <summary>
    /// V9 End-to-End Contextual Integrity + Privacy-Safe Lexical MMR + Live Revocable Scene Member
    /// Resolution + Single Post-Pseudonymization Evidence Token Budget (&lt;=600 normal / &lt;=384 tight, &lt;=6 refs).
    /// Suppresses passive access_count writes on incognito or tainted turns.
    /// </summary>
    public async Task<PreparedMemoryPromptBlock> PreparePromptBlockAsync(
        string? query,
        MemoryEgressDestination destination,
        bool isWorkMode = false,
        int maxItems = DefaultEvidenceRefCap,
        CancellationToken ct = default,
        bool isIncognito = false,
        bool isTainted = false,
        int? maxTokenBudget = null)
    {
        if (IsTrivialGreetingOrAck(query))
        {
            return new PreparedMemoryPromptBlock(
                PromptMarkdown: "",
                PseudonymMap: new PseudonymMap(),
                IncludedMemories: Array.Empty<CanonicalMemoryItem>(),
                PseudonymizedCount: 0,
                BlockedCount: 0,
                Telemetry: new MemoryRecallTelemetry(
                    TotalMs: 0,
                    EmbeddingModelUsed: "none",
                    UsedDenseVectors: false,
                    UsedFts5: false,
                    UsedGraphHops: false,
                    UsedReranker: false,
                    InferredScopes: Array.Empty<string>(),
                    CandidateCount: 0,
                    ReturnedCount: 0,
                    PseudonymizedCount: 0,
                    BlockedCount: 0));
        }

        var now = DateTime.UtcNow;
        var effectiveMaxRefs = Math.Clamp(maxItems, 1, DefaultEvidenceRefCap);
        var effectiveTokenBudget = maxTokenBudget.HasValue
            ? Math.Clamp(maxTokenBudget.Value, 128, ContextualIntegrityGate.DefaultMaxEvidenceTokens)
            : ContextualIntegrityGate.DefaultMaxEvidenceTokens;
        var queryScopes = PrivacySensitivityClassifier.InferQueryScopes(query);

        // 1. Recall <=16 directly grounded candidates BEFORE L2 decryption & BEFORE MMR
        var (groundedPool, telemetry) = await RecallScoredCandidatesAsync(
            query,
            maxItems: MmrCandidatePoolLimit,
            includeAssociativeHops: false,
            applyMmr: false,
            recordAccess: false,
            ct: ct,
            decryptSelected: false).ConfigureAwait(false);

        // 2. Apply ContextualIntegrityGate BEFORE MMR so blocked rows never steal diversity slots or decrypt L2!
        var eligibleScored = new List<(CanonicalMemoryItem Item, double Score)>(groundedPool.Count);
        var preBlockedCount = 0;
        foreach (var cand in groundedPool)
        {
            var dec = ContextualIntegrityGate.Evaluate(cand.Item, destination, queryScopes, isWorkMode);
            if (dec.Action == EgressDecisionKind.Block)
                preBlockedCount++;
            else
                eligibleScored.Add(cand);
        }

        // 3. Privacy-safe lexical MMR (lambda=0.72 over <=16 eligible grounded candidates, zero bulk L2 decrypt!)
        var mmrFull = eligibleScored.Count > 0
            ? SelectWithLexicalMmr(eligibleScored, maxSelect: effectiveMaxRefs, lambda: MemoryMmrLambda)
            : new List<CanonicalMemoryItem>();
        var primaryCap = effectiveMaxRefs > 1 && mmrFull.Count >= effectiveMaxRefs
            ? effectiveMaxRefs - 1
            : effectiveMaxRefs;
        var selected = mmrFull.Take(primaryCap).ToList();

        // 4. Hardened 1-hop associative expansion (strictly related_entity, live active/eligible, never L2!)
        var usedGraphHops = false;
        if (selected.Count > 0 && selected.Count < effectiveMaxRefs)
        {
            var beforeHops = selected.Count;
            var activeForHops = LoadActiveRecallableMemories(now, decryptAll: false);
            ExpandAssociativeHops(
                selected,
                activeForHops,
                effectiveMaxRefs,
                now,
                m => ContextualIntegrityGate.Evaluate(m, destination, queryScopes, isWorkMode).Action != EgressDecisionKind.Block);
            usedGraphHops = selected.Count > beforeHops;
        }

        // 5. V9 Package 3: Live revocable memory_scenes member resolution!
        //    Ignore stale cached summary_markdown prose; resolve source_memory_ids_json LIVE from memory_items
        //    through ContextualIntegrityGate ONLY on explicit recap or exact non-"general" matched scope (<=2 extra members).
        var isRecap = IsExplicitRecapIntent(query);
        if ((selected.Count > 0 || isRecap) && selected.Count < effectiveMaxRefs &&
            destination is not (MemoryEgressDestination.WorkFeishu or MemoryEgressDestination.ExternalMcp))
        {
            AppendLiveSceneMembers(
                selected,
                queryScopes,
                destination,
                isWorkMode,
                isRecap,
                now,
                maxExtraMembers: Math.Min(2, effectiveMaxRefs - selected.Count));
        }

        // Backfill any unused reserved slot with remaining MMR-selected items up to effectiveMaxRefs
        if (selected.Count < effectiveMaxRefs && mmrFull.Count > primaryCap)
        {
            var seenSelected = new HashSet<string>(selected.Select(m => m.Id), StringComparer.Ordinal);
            foreach (var extra in mmrFull.Skip(primaryCap))
            {
                if (selected.Count >= effectiveMaxRefs)
                    break;
                if (seenSelected.Add(extra.Id))
                    selected.Add(extra);
            }
        }

        var adjustedTelemetry = telemetry with { UsedGraphHops = usedGraphHops };

        // 6. Render strictly through ContextualIntegrityGate with ONE measured post-pseudonymization token budget
        //    (scenes: null because scene members were resolved LIVE above — zero stale cached prose!)
        var block = ContextualIntegrityGate.FormatForDestination(
            items: selected,
            destination: destination,
            crypto: _crypto,
            queryScopes: queryScopes,
            isWorkMode: isWorkMode,
            scenes: null,
            telemetry: adjustedTelemetry,
            maxTokenBudget: effectiveTokenBudget,
            maxRefs: effectiveMaxRefs,
            preBlockedCount: preBlockedCount);

        // 7. V9 Package 2: Suppress passive access_count updates on incognito or tainted turns!
        if (!isIncognito && !isTainted && block.IncludedMemories.Count > 0)
            _db.RecordMemoryAccess(block.IncludedMemories.Select(m => m.Id));

        return block;
    }

    private void AppendLiveSceneMembers(
        List<CanonicalMemoryItem> selected,
        IReadOnlyList<string> queryScopes,
        MemoryEgressDestination destination,
        bool isWorkMode,
        bool isRecap,
        DateTime nowUtc,
        int maxExtraMembers)
    {
        if (maxExtraMembers <= 0)
            return;

        var specificQueryScopes = queryScopes
            .Where(s => !string.IsNullOrWhiteSpace(s) && !string.Equals(s, "general", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Never match on unsolicited "general" wildcard unless user explicitly requested a recap!
        if (!isRecap && specificQueryScopes.Count == 0)
            return;

        var scenes = _db.ListMemoryScenes();
        if (scenes.Count == 0)
            return;

        var selectedIds = new HashSet<string>(selected.Select(m => m.Id), StringComparer.Ordinal);
        var addedExtra = 0;

        foreach (var scene in scenes)
        {
            if (addedExtra >= maxExtraMembers)
                break;

            var maxTier = MemorySensitivityHelper.Parse(scene.MaxSensitivityTier);
            if (maxTier == MemorySensitivityTier.L3_VaultSecret)
                continue;
            if (isWorkMode && maxTier >= MemorySensitivityTier.L1_PersonalPreference &&
                !string.Equals(scene.ScopeTag, "work", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool scopeMatched;
            if (specificQueryScopes.Count > 0)
            {
                scopeMatched = !string.Equals(scene.ScopeTag, "general", StringComparison.OrdinalIgnoreCase)
                    && specificQueryScopes.Contains(scene.ScopeTag, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                // Explicit recap without narrow scope: only non-L2 scenes
                scopeMatched = isRecap && maxTier < MemorySensitivityTier.L2_SensitivePrivate;
            }

            if (!scopeMatched)
                continue;

            List<string>? memberIds;
            try
            {
                memberIds = JsonSerializer.Deserialize<List<string>>(scene.SourceMemoryIdsJson);
            }
            catch
            {
                continue;
            }
            if (memberIds == null || memberIds.Count == 0)
                continue;

            foreach (var memberId in memberIds)
            {
                if (addedExtra >= maxExtraMembers)
                    break;
                if (string.IsNullOrWhiteSpace(memberId) || selectedIds.Contains(memberId))
                    continue;

                // Resolve LIVE from memory_items and enforce live validity + ContextualIntegrityGate!
                var liveRow = _db.GetMemoryItem(memberId);
                if (liveRow == null || !AssistantDatabase.IsMemoryEligibleAt(liveRow, nowUtc))
                    continue;
                if (ContextualIntegrityGate.Evaluate(liveRow, destination, queryScopes, isWorkMode).Action == EgressDecisionKind.Block)
                    continue;

                selected.Add(liveRow);
                selectedIds.Add(liveRow.Id);
                addedExtra++;
            }
        }
    }

    public void RecordCitedUsage(IEnumerable<string> memoryIds, DateTime? nowUtcOverride = null)
        => _db.RecordMemoryCitedUsage(memoryIds, nowUtcOverride);

    public bool SetPinned(string id, bool isPinned)
    {
        var ok = _db.SetMemoryPinned(id, isPinned);
        if (ok)
        {
            _db.AppendAudit("memory", isPinned ? "pin" : "unpin", "completed", $"id={id}");
            MemoriesChanged?.Invoke();
        }
        return ok;
    }

    public CanonicalMemoryItem? AddMemory(
        string content,
        string category = "fact",
        string memoryKey = "",
        string provenance = "user",
        string status = "active",
        DateTime? expiresAtUtc = null,
        string? memoryType = null,
        double? importance = null,
        string? sensitivityTier = null,
        int? ttlDays = null,
        string speakerSource = "user",
        bool isPinned = false)
    {
        var result = AddMemoryInternal(
            content, category, memoryKey, provenance, status,
            expiresAtUtc, memoryType, importance, sensitivityTier, ttlDays,
            speakerSource, isPinned,
            out var diskItem);

        if (result != null && diskItem != null && _vectorIndex != null && status == "active")
            _ = Task.Run(() => _vectorIndex.IndexMemoryAsync(diskItem));

        return result;
    }

    public async Task<CanonicalMemoryItem?> AddMemoryAsync(
        string content,
        string category = "fact",
        string memoryKey = "",
        string provenance = "user",
        string status = "active",
        DateTime? expiresAtUtc = null,
        string? memoryType = null,
        double? importance = null,
        string? sensitivityTier = null,
        int? ttlDays = null,
        CancellationToken ct = default,
        string speakerSource = "user",
        bool isPinned = false)
    {
        var result = AddMemoryInternal(
            content, category, memoryKey, provenance, status,
            expiresAtUtc, memoryType, importance, sensitivityTier, ttlDays,
            speakerSource, isPinned,
            out var diskItem);

        if (result != null && diskItem != null && _vectorIndex != null && status == "active")
            await _vectorIndex.IndexMemoryAsync(diskItem, ct).ConfigureAwait(false);

        return result;
    }

    private CanonicalMemoryItem? AddMemoryInternal(
        string content,
        string category,
        string memoryKey,
        string provenance,
        string status,
        DateTime? expiresAtUtc,
        string? memoryType,
        double? importance,
        string? sensitivityTier,
        int? ttlDays,
        string speakerSource,
        bool isPinned,
        out CanonicalMemoryItem? persistedItem,
        bool autoSupersedeSameSlot = false,
        IReadOnlyList<string>? explicitScopes = null)
    {
        persistedItem = null;
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var rawTrimmed = content.Trim();
        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(rawTrimmed);
        var classification = PrivacySensitivityClassifier.ClassifyRawAndRedacted(rawTrimmed, safeContent, category, sensitivityTier);
        var resolvedScopes = explicitScopes is { Count: > 0 }
            ? PrivacySensitivityClassifier.UnionCanonicalScopes(explicitScopes, classification.Scopes)
            : classification.Scopes;
        var tierCode = MemorySensitivityHelper.ToCode(classification.Tier);

        // L3 secrets NEVER belong in plaintext/vector memory_items: redirect safely to L3 Knowledge Vault
        if (classification.Tier == MemorySensitivityTier.L3_VaultSecret)
        {
            if (_crypto != null)
            {
                AddVaultEntry(
                    title: string.IsNullOrWhiteSpace(memoryKey) ? $"Vault ({category})" : memoryKey,
                    category: "private_note",
                    secretContent: safeContent);
            }
            _db.AppendAudit("memory", "l3_vault_redirect", "isolated", "L3 secret isolated from memory_items & vector index.");
            return null;
        }

        // V9 Package 1 Security Closure: Fail-closed for L2 when encryption service is unavailable —
        // NEVER persist raw L2 plaintext into memory_items!
        if (classification.Tier == MemorySensitivityTier.L2_SensitivePrivate && _crypto == null)
        {
            _db.AppendAudit("memory", "add_l2_no_crypto", "blocked", $"tier={tierCode} category={category}");
            return null;
        }

        var resolvedKey = SlotKeyResolver.ResolveSlotKey(safeContent, memoryKey, category);
        var resolvedType = ResolveMemoryType(category, memoryType ?? classification.SuggestedMemoryType);
        var resolvedImportance = importance ?? Math.Max(ResolveDefaultImportance(category, provenance), classification.DefaultImportance);
        var isSensitiveL2 = classification.Tier == MemorySensitivityTier.L2_SensitivePrivate && _crypto != null;
        var searchSummary = isSensitiveL2
            ? ReversiblePseudonymizer.BuildSafeSearchSummary(safeContent, resolvedScopes)
            : "";
        var entities = ExtractEntities(isSensitiveL2 ? searchSummary : safeContent);
        var contentHash = MemoryCryptoService.ComputeNormalizedContentHash(safeContent);
        var polarity = LocalSemanticHashEmbedder.DetectTextPolarity(safeContent);
        var normalizedSpeaker = string.IsNullOrWhiteSpace(speakerSource) ? "user" : speakerSource.Trim().ToLowerInvariant();
        var effectiveExpires = expiresAtUtc ?? (ttlDays.HasValue ? DateTime.UtcNow.AddDays(ttlDays.Value) : null);

        var ramItem = new CanonicalMemoryItem
        {
            Category = category,
            MemoryType = resolvedType,
            MemoryKey = resolvedKey,
            Content = safeContent,
            Importance = Math.Clamp(resolvedImportance, 0.05, 1.0),
            EntitiesJson = JsonSerializer.Serialize(entities),
            Provenance = provenance,
            Status = status,
            ExpiresAtUtc = effectiveExpires,
            ValidFromUtc = DateTime.UtcNow,
            SensitivityTier = tierCode,
            ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(resolvedScopes),
            SceneKey = classification.SceneKey,
            SearchSummary = searchSummary,
            ContentHash = contentHash,
            TtlDays = ttlDays,
            StabilityDays = 14.0,
            IsPinned = isPinned,
            Polarity = polarity,
            SpeakerSource = normalizedSpeaker
        };

        var diskItem = isSensitiveL2
            ? _crypto!.PrepareForEncryptedStorage(ramItem, searchSummary)
            : ramItem;

        var rev = _db.UpsertMemoryItem(diskItem, autoSupersedeSameSlot: autoSupersedeSameSlot);
        if (rev < 0)
        {
            _db.AppendAudit("memory", "relearn_blocked", "blocked", $"tier={tierCode} category={category}");
            return null;
        }

        ramItem.Revision = rev;
        ramItem.IsEncrypted = diskItem.IsEncrypted;
        ramItem.CiphertextBlob = diskItem.CiphertextBlob;
        ramItem.NonceB64 = diskItem.NonceB64;
        ramItem.TagB64 = diskItem.TagB64;
        ramItem.AadVersion = diskItem.AadVersion;
        persistedItem = diskItem;

        if (status == "active" && entities.Count > 0)
            LinkSharedEntities(diskItem, entities);

        // A3 Zero-Residue Audit: NEVER persist plaintext L0/L1/L2 memory content into audit_log!
        _db.AppendAudit(
            "memory",
            "upsert",
            "completed",
            $"id={diskItem.Id} rev={rev} tier={tierCode} category={category} type={resolvedType}");
        MemoriesChanged?.Invoke();
        return ramItem;
    }

    /// <summary>
    /// Mem0 + Zep admission &amp; conflict evolution (V8 Encrypted-L2-Safe):
    /// - Exact ContentHash match -> reinforces existing item
    /// - Matching canonical slot key (SlotKeyResolver) OR matching encrypted-L2 SearchSummary with
    ///   changed ContentHash -> bi-temporal SupersedeMemory (NEVER falsely deduplicated!)
    /// - Plaintext near-duplicate with matching polarity -> reinforces existing item
    /// - Otherwise -> inserts active memory (AAD-encrypted if L2) and creates Zettelkasten entity links.
    /// </summary>
    public (CanonicalMemoryItem? Item, string Outcome) AddOrEvolveMemory(
        string content,
        string category = "fact",
        string memoryKey = "",
        string provenance = "user",
        string? memoryType = null,
        double? importance = null,
        string? sensitivityTier = null,
        int? ttlDays = null,
        string speakerSource = "user")
    {
        var result = AddOrEvolveInternal(
            content, category, memoryKey, provenance, memoryType, importance, sensitivityTier, ttlDays, speakerSource,
            out var diskItem);

        if (result.Item != null && diskItem != null && _vectorIndex != null)
            _ = Task.Run(() => _vectorIndex.IndexMemoryAsync(diskItem));

        return result;
    }

    public async Task<(CanonicalMemoryItem? Item, string Outcome)> AddOrEvolveMemoryAsync(
        string content,
        string category = "fact",
        string memoryKey = "",
        string provenance = "user",
        string? memoryType = null,
        double? importance = null,
        string? sensitivityTier = null,
        int? ttlDays = null,
        CancellationToken ct = default,
        string speakerSource = "user",
        IReadOnlyList<string>? explicitScopes = null)
    {
        var result = AddOrEvolveInternal(
            content, category, memoryKey, provenance, memoryType, importance, sensitivityTier, ttlDays, speakerSource,
            out var diskItem,
            explicitScopes: explicitScopes);

        if (result.Item != null && diskItem != null && _vectorIndex != null)
            await _vectorIndex.IndexMemoryAsync(diskItem, ct).ConfigureAwait(false);

        return result;
    }

    private (CanonicalMemoryItem? Item, string Outcome) AddOrEvolveInternal(
        string content,
        string category,
        string memoryKey,
        string provenance,
        string? memoryType,
        double? importance,
        string? sensitivityTier,
        int? ttlDays,
        string speakerSource,
        out CanonicalMemoryItem? persistedItem,
        IReadOnlyList<string>? explicitScopes = null)
    {
        persistedItem = null;
        if (string.IsNullOrWhiteSpace(content))
            return (null, "ignored");

        var rawTrimmed = content.Trim();
        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(rawTrimmed);
        var incomingHash = MemoryCryptoService.ComputeNormalizedContentHash(safeContent);
        var resolvedKey = SlotKeyResolver.ResolveSlotKey(safeContent, memoryKey, category);
        var incomingPolarity = LocalSemanticHashEmbedder.DetectTextPolarity(safeContent);
        var classification = PrivacySensitivityClassifier.ClassifyRawAndRedacted(rawTrimmed, safeContent, category, sensitivityTier);
        var resolvedScopes = explicitScopes is { Count: > 0 }
            ? PrivacySensitivityClassifier.UnionCanonicalScopes(explicitScopes, classification.Scopes)
            : classification.Scopes;
        var isIncomingL2 = classification.Tier == MemorySensitivityTier.L2_SensitivePrivate;
        var incomingSummary = isIncomingL2
            ? ReversiblePseudonymizer.BuildSafeSearchSummary(safeContent, resolvedScopes)
            : "";
        var active = _db.ListMemoryItems("active", null);

        // 1. Exact SHA-256 content_hash match (works for both plaintext L0/L1 and encrypted L2 without bulk decrypt!)
        foreach (var existing in active)
        {
            if (!string.IsNullOrEmpty(incomingHash)
                && string.Equals(existing.ContentHash, incomingHash, StringComparison.OrdinalIgnoreCase))
            {
                var nextImp = Math.Min(1.0, Math.Max(existing.Importance, importance ?? existing.Importance) + 0.05);
                // V8.1.1 Round 5 P0-03: Use targeted metadata-only SQL UPDATE so duplicate reinforcement
                // can NEVER overwrite a concurrent L0->L2 tier escalation, encryption fields, or forget!
                if (!_db.TouchMemoryReinforce(existing.Id, nextImp))
                    return (null, "blocked");

                var refreshed = _db.GetMemoryItem(existing.Id) ?? existing;
                _db.AppendAudit("memory", "reinforce_duplicate", "completed", refreshed.Id);
                MemoriesChanged?.Invoke();

                var existingPlain = _crypto != null ? _crypto.ResolvePlaintextContent(refreshed) : refreshed.Content;
                persistedItem = refreshed;
                return (CloneForRam(refreshed, existingPlain), "reinforced");
            }
        }

        // 2. Canonical MemoryKey / SlotKey conflict with changed content_hash -> bi-temporal SUPERSEDE!
        if (!string.IsNullOrWhiteSpace(resolvedKey))
        {
            var sameKey = active.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.MemoryKey) &&
                string.Equals(m.MemoryKey.Trim(), resolvedKey, StringComparison.OrdinalIgnoreCase));
            if (sameKey != null)
            {
                var evolved = SupersedeMemoryInternal(sameKey.Id, rawTrimmed, category, sensitivityTier, speakerSource, out persistedItem, explicitScopes: explicitScopes);
                return evolved != null ? (evolved, "superseded") : (null, "blocked");
            }
        }

        // 3. Encrypted-L2 summary collision or unparsed generic allergy conflict:
        //    NEVER blindly supersede across distinct explicit keys or ambiguous allergies —
        //    queue a `conflict_review` proposal referencing conflicting_memory_id instead!
        //    (Bypass re-queuing when committing an already-approved user proposal.)
        var isApprovedProposal = string.Equals(provenance, "user_confirmed_proposal", StringComparison.OrdinalIgnoreCase);
        if (!isApprovedProposal && isIncomingL2 && !string.IsNullOrWhiteSpace(incomingSummary))
        {
            var sameSummaryL2 = active.FirstOrDefault(m =>
                m.IsEncrypted &&
                !string.IsNullOrWhiteSpace(m.SearchSummary) &&
                string.Equals(m.SearchSummary.Trim(), incomingSummary.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(m.ContentHash, incomingHash, StringComparison.OrdinalIgnoreCase));
            if (sameSummaryL2 != null)
            {
                var sameKey = !string.IsNullOrWhiteSpace(resolvedKey)
                              && string.Equals(sameSummaryL2.MemoryKey.Trim(), resolvedKey, StringComparison.OrdinalIgnoreCase);
                if (sameKey)
                {
                    var evolved = SupersedeMemoryInternal(sameSummaryL2.Id, rawTrimmed, category, sensitivityTier, speakerSource, out persistedItem, explicitScopes: explicitScopes);
                    return evolved != null ? (evolved, "superseded") : (null, "blocked");
                }

                QueuePendingProposal(
                    proposedContent: rawTrimmed,
                    category: category,
                    memoryType: memoryType ?? classification.SuggestedMemoryType,
                    memoryKey: resolvedKey,
                    sensitivityTier: MemorySensitivityHelper.ToCode(classification.Tier),
                    scopes: classification.Scopes,
                    sceneKey: classification.SceneKey,
                    confidence: 0.78,
                    proposalKind: "conflict_review",
                    conflictingMemoryId: sameSummaryL2.Id);
                return (null, "conflict_review");
            }
        }

        // Unparsed generic allergy statement (no specific allergen slug extracted) when an allergy already exists
        if (!isApprovedProposal && string.IsNullOrWhiteSpace(resolvedKey) && SlotKeyResolver.IsAllergyStatement(safeContent))
        {
            var existingAllergy = active.FirstOrDefault(m =>
                m.MemoryKey.StartsWith("diet.allergy", StringComparison.OrdinalIgnoreCase));
            if (existingAllergy != null)
            {
                QueuePendingProposal(
                    proposedContent: rawTrimmed,
                    category: category,
                    memoryType: memoryType ?? classification.SuggestedMemoryType,
                    memoryKey: "",
                    sensitivityTier: MemorySensitivityHelper.ToCode(classification.Tier),
                    scopes: classification.Scopes,
                    sceneKey: classification.SceneKey,
                    confidence: 0.75,
                    proposalKind: "conflict_review",
                    conflictingMemoryId: existingAllergy.Id);
                return (null, "conflict_review");
            }
        }

        // 4. Plaintext near-duplicate reinforcement (strictly requires same polarity & never collapses encrypted L2)
        var normalizedNew = NormalizeForMatch(safeContent);
        foreach (var existing in active)
        {
            if (existing.IsEncrypted || isIncomingL2)
                continue;
            if (existing.Polarity != incomingPolarity)
                continue;

            var existingPlain = existing.Content;
            if (NormalizeForMatch(existingPlain) == normalizedNew
                || ComputeTokenJaccard(existingPlain, safeContent) >= 0.88)
            {
                var nextImp = Math.Min(1.0, Math.Max(existing.Importance, importance ?? existing.Importance) + 0.05);
                if (!_db.TouchMemoryReinforce(existing.Id, nextImp))
                    return (null, "blocked");

                var refreshed = _db.GetMemoryItem(existing.Id) ?? existing;
                _db.AppendAudit("memory", "reinforce_duplicate", "completed", refreshed.Id);
                MemoriesChanged?.Invoke();

                persistedItem = refreshed;
                return (CloneForRam(refreshed, existingPlain), "reinforced");
            }
        }

        var added = AddMemoryInternal(
            rawTrimmed, category, resolvedKey, provenance, "active", null,
            memoryType, importance, sensitivityTier, ttlDays, speakerSource, isPinned: false, out persistedItem,
            autoSupersedeSameSlot: true,
            explicitScopes: explicitScopes);
        return added != null ? (added, "added") : (null, "blocked");
    }

    public bool UpdateMemory(
        string id,
        string newContent,
        string? newCategory = null,
        string? newSensitivityTier = null,
        bool allowExplicitDowngrade = false)
    {
        if (string.IsNullOrWhiteSpace(newContent))
            return false;

        // V8.1.1 Round 4 P0-03: Retry once if a concurrent edit escalated the row's live sensitivity tier
        // between read and write tx (in-tx monotonic tier floor aborts any silent downgrade).
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = _db.GetMemoryItem(id);
            if (existing == null || string.Equals(existing.Status, "forgotten", StringComparison.OrdinalIgnoreCase))
                return false;

            var rawTrimmed = newContent.Trim();
            var (safeContent, _) = ContextCaptureService.RedactSensitiveText(rawTrimmed);
            var effectiveCategory = string.IsNullOrWhiteSpace(newCategory) ? existing.Category : newCategory;

            // V8.1 P0-03 & V8.1.1 Round 11: Classify BOTH raw & redacted content FIRST with explicitTier: null
            // so phone/secret redaction cannot downgrade L2/L3 tier or erase finance/contact scopes!
            var mergedAutoClass = PrivacySensitivityClassifier.ClassifyRawAndRedacted(rawTrimmed, safeContent, effectiveCategory, explicitTier: null);
            var autoTier = mergedAutoClass.Tier;
            if (autoTier == MemorySensitivityTier.L3_VaultSecret)
            {
                _db.AppendAudit("memory", "edit_l3_blocked", "blocked", $"id={id}");
                return false;
            }

            var existingTier = MemorySensitivityHelper.Parse(existing.SensitivityTier);
            if (existingTier == MemorySensitivityTier.L3_VaultSecret && !allowExplicitDowngrade)
            {
                _db.AppendAudit("memory", "edit_l3_blocked", "blocked", $"id={id}");
                return false;
            }

            MemorySensitivityTier effectiveTier;
            if (!string.IsNullOrWhiteSpace(newSensitivityTier)
                && !string.Equals(newSensitivityTier, "auto", StringComparison.OrdinalIgnoreCase))
            {
                var requestedTier = MemorySensitivityHelper.Parse(newSensitivityTier);
                if (requestedTier == MemorySensitivityTier.L3_VaultSecret)
                {
                    _db.AppendAudit("memory", "edit_l3_blocked", "blocked", $"id={id}");
                    return false;
                }
                effectiveTier = allowExplicitDowngrade
                    ? (MemorySensitivityTier)Math.Max((int)autoTier, (int)requestedTier)
                    : (MemorySensitivityTier)Math.Max((int)autoTier, Math.Max((int)existingTier, (int)requestedTier));
            }
            else
            {
                effectiveTier = (MemorySensitivityTier)Math.Max((int)autoTier, (int)existingTier);
            }

            var tierCode = MemorySensitivityHelper.ToCode(effectiveTier);
            var classification = mergedAutoClass;

            // Fail-closed if an L2 edit cannot be encrypted at rest
            if (effectiveTier == MemorySensitivityTier.L2_SensitivePrivate && _crypto == null)
            {
                _db.AppendAudit("memory", "edit_l2_no_crypto", "blocked", $"id={id}");
                return false;
            }

            existing.Category = effectiveCategory;
            existing.MemoryType = ResolveMemoryType(effectiveCategory, existing.MemoryType);
            existing.SensitivityTier = tierCode;
            existing.ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(classification.Scopes);
            existing.SceneKey = classification.SceneKey;
            existing.ContentHash = MemoryCryptoService.ComputeNormalizedContentHash(safeContent);
            existing.Polarity = LocalSemanticHashEmbedder.DetectTextPolarity(safeContent);
            existing.Importance = Math.Min(1.0, existing.Importance + 0.05);
            existing.Status = "active";

            CanonicalMemoryItem diskItem;
            if (effectiveTier == MemorySensitivityTier.L2_SensitivePrivate && _crypto != null)
            {
                var summary = ReversiblePseudonymizer.BuildSafeSearchSummary(safeContent, classification.Scopes);
                existing.Content = safeContent;
                existing.EntitiesJson = JsonSerializer.Serialize(ExtractEntities(summary));
                diskItem = _crypto.PrepareForEncryptedStorage(existing, summary);
            }
            else
            {
                existing.Content = safeContent;
                existing.IsEncrypted = false;
                existing.CiphertextBlob = null;
                existing.NonceB64 = "";
                existing.TagB64 = "";
                existing.AadVersion = 0;
                existing.SearchSummary = "";
                existing.EntitiesJson = JsonSerializer.Serialize(ExtractEntities(safeContent));
                diskItem = existing;
            }

            // V8.1.1 P0-03 & Round 4: old vectors are deleted atomically INSIDE the same transaction
            // AND monotonic sensitivity tier floor is enforced INSIDE the write transaction!
            var rev = _db.UpsertMemoryItem(
                diskItem,
                invalidateVectors: true,
                enforceMonotonicTier: !allowExplicitDowngrade);
            if (rev < 0)
            {
                if (!allowExplicitDowngrade && attempt == 0)
                {
                    var latest = _db.GetMemoryItem(id);
                    if (latest != null
                        && !string.Equals(latest.Status, "forgotten", StringComparison.OrdinalIgnoreCase)
                        && MemorySensitivityHelper.Parse(latest.SensitivityTier) > effectiveTier)
                    {
                        continue;
                    }
                }
                _db.AppendAudit("memory", "edit_blocked", "blocked", $"id={id} tier={tierCode}");
                return false;
            }

            diskItem.Revision = rev;
            if (_vectorIndex != null)
                _ = Task.Run(() => _vectorIndex.IndexMemoryAsync(diskItem));

            _db.AppendAudit("memory", "edit", "completed", $"id={id} rev={rev} tier={tierCode}");
            MemoriesChanged?.Invoke();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Temporal memory evolution (Zep/Graphiti-lite): atomically archives an outdated active fact
    /// with valid_until_utc + invalidated_at_utc + superseded_by_id and records the new active fact
    /// in ONE SQLite transaction.
    /// </summary>
    public CanonicalMemoryItem? SupersedeMemory(string oldId, string newContent, string? newCategory = null, string? sensitivityTier = null)
    {
        var replacement = SupersedeMemoryInternal(oldId, newContent, newCategory, sensitivityTier, "user", out var diskItem);
        if (replacement != null && diskItem != null && _vectorIndex != null)
            _ = Task.Run(() => _vectorIndex.IndexMemoryAsync(diskItem));
        return replacement;
    }

    private CanonicalMemoryItem? SupersedeMemoryInternal(
        string oldId,
        string newContent,
        string? newCategory,
        string? sensitivityTier,
        string speakerSource,
        out CanonicalMemoryItem? persistedItem,
        IReadOnlyList<string>? explicitScopes = null)
    {
        persistedItem = null;
        var existing = _db.GetMemoryItem(oldId);
        if (existing == null || !string.Equals(existing.Status, "active", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(newContent))
            return null;

        var rawTrimmed = newContent.Trim();
        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(rawTrimmed);
        var effectiveCategory = string.IsNullOrWhiteSpace(newCategory) ? existing.Category : newCategory;

        // V8.1 P0-03 & V8.1.1 Round 11/13: Classify BOTH raw & redacted content FIRST with explicitTier: null;
        // reject L3; preserve merged raw+safe+explicit scopes; take max(autoTier, existingTier, requestedTier).
        var mergedAuto = PrivacySensitivityClassifier.ClassifyRawAndRedacted(rawTrimmed, safeContent, effectiveCategory, explicitTier: null);
        var resolvedScopes = explicitScopes is { Count: > 0 }
            ? PrivacySensitivityClassifier.UnionCanonicalScopes(explicitScopes, mergedAuto.Scopes)
            : mergedAuto.Scopes;
        var autoTier = mergedAuto.Tier;
        if (autoTier == MemorySensitivityTier.L3_VaultSecret)
        {
            _db.AppendAudit("memory", "supersede_l3_blocked", "blocked", $"oldId={oldId}");
            return null;
        }

        var existingTier = MemorySensitivityHelper.Parse(existing.SensitivityTier);
        var requestedTier = !string.IsNullOrWhiteSpace(sensitivityTier)
                            && !string.Equals(sensitivityTier, "auto", StringComparison.OrdinalIgnoreCase)
            ? MemorySensitivityHelper.Parse(sensitivityTier)
            : MemorySensitivityTier.L0_General;
        if (requestedTier == MemorySensitivityTier.L3_VaultSecret)
        {
            _db.AppendAudit("memory", "supersede_l3_blocked", "blocked", $"oldId={oldId}");
            return null;
        }

        var effectiveTier = (MemorySensitivityTier)Math.Max((int)autoTier, Math.Max((int)existingTier, (int)requestedTier));
        if (effectiveTier == MemorySensitivityTier.L2_SensitivePrivate && _crypto == null)
        {
            _db.AppendAudit("memory", "supersede_l2_no_crypto", "blocked", $"oldId={oldId}");
            return null;
        }

        var tierCode = MemorySensitivityHelper.ToCode(effectiveTier);
        var isSensitiveL2 = effectiveTier == MemorySensitivityTier.L2_SensitivePrivate && _crypto != null;
        var searchSummary = isSensitiveL2
            ? ReversiblePseudonymizer.BuildSafeSearchSummary(safeContent, resolvedScopes)
            : "";
        var entities = ExtractEntities(isSensitiveL2 ? searchSummary : safeContent);
        var contentHash = MemoryCryptoService.ComputeNormalizedContentHash(safeContent);
        var polarity = LocalSemanticHashEmbedder.DetectTextPolarity(safeContent);
        var normalizedSpeaker = string.IsNullOrWhiteSpace(speakerSource) ? "user" : speakerSource.Trim().ToLowerInvariant();
        var effectiveExpires = existing.TtlDays.HasValue ? DateTime.UtcNow.AddDays(existing.TtlDays.Value) : (DateTime?)null;

        var ramItem = new CanonicalMemoryItem
        {
            Category = effectiveCategory,
            MemoryType = ResolveMemoryType(effectiveCategory, existing.MemoryType),
            MemoryKey = existing.MemoryKey,
            Content = safeContent,
            Importance = Math.Clamp(Math.Max(existing.Importance, 0.75), 0.05, 1.0),
            EntitiesJson = JsonSerializer.Serialize(entities),
            Provenance = "temporal_supersede",
            Status = "active",
            ExpiresAtUtc = effectiveExpires,
            ValidFromUtc = DateTime.UtcNow,
            SensitivityTier = tierCode,
            ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(resolvedScopes),
            SceneKey = mergedAuto.SceneKey,
            SearchSummary = searchSummary,
            ContentHash = contentHash,
            TtlDays = existing.TtlDays,
            StabilityDays = existing.StabilityDays > 0 ? existing.StabilityDays : 14.0,
            IsPinned = existing.IsPinned,
            Polarity = polarity,
            SpeakerSource = normalizedSpeaker
        };

        var diskItem = isSensitiveL2
            ? _crypto!.PrepareForEncryptedStorage(ramItem, searchSummary)
            : ramItem;

        var entityLinks = entities.Count > 0 ? BuildSharedEntityLinks(diskItem, entities) : null;
        var rev = _db.AtomicSupersedeMemoryItem(
            oldId,
            diskItem,
            extraLinks: entityLinks,
            enqueueVector: _vectorIndex != null);
        if (rev < 0)
            return null;

        ramItem.Revision = rev;
        ramItem.IsEncrypted = diskItem.IsEncrypted;
        ramItem.CiphertextBlob = diskItem.CiphertextBlob;
        ramItem.NonceB64 = diskItem.NonceB64;
        ramItem.TagB64 = diskItem.TagB64;
        ramItem.AadVersion = diskItem.AadVersion;
        persistedItem = diskItem;

        _db.AppendAudit("memory", "supersede", "completed", $"{oldId} -> {ramItem.Id} rev={rev} tier={tierCode}");
        MemoriesChanged?.Invoke();
        return ramItem;
    }

    /// <summary>
    /// Returns the chronological evolution chain (superseded predecessors + current active item).
    /// </summary>
    public List<CanonicalMemoryItem> GetEvolutionHistory(string memoryId)
    {
        var all = _db.ListMemoryItems(statusFilter: null, query: null);
        DecryptAllInPlace(all);
        var byId = all.ToDictionary(m => m.Id, StringComparer.Ordinal);
        if (!byId.TryGetValue(memoryId, out var current))
            return new List<CanonicalMemoryItem>();

        var chain = new List<CanonicalMemoryItem> { current };
        var visited = new HashSet<string>(StringComparer.Ordinal) { current.Id };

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
        if (_vectorIndex != null)
            _ = Task.Run(() => _vectorIndex.IndexMemoryAsync(existing));
        _db.AppendAudit("memory", "confirm_proposal", "completed", $"id={existing.Id} rev={rev} tier={existing.SensitivityTier}");
        MemoriesChanged?.Invoke();
        return true;
    }

    // --- Option A: Pending L2 Sensitive Memory Proposals ---

    public PendingMemoryProposal? QueuePendingProposal(
        string proposedContent,
        string category = "preference",
        string memoryType = "belief",
        string memoryKey = "",
        string sensitivityTier = "L2",
        IReadOnlyList<string>? scopes = null,
        string sceneKey = "",
        double confidence = 0.74,
        string evidenceQuote = "",
        string proposalKind = "sensitive_l2",
        string conflictingMemoryId = "")
    {
        if (string.IsNullOrWhiteSpace(proposedContent))
            return null;

        var rawTrimmed = proposedContent.Trim();
        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(rawTrimmed);
        var classification = PrivacySensitivityClassifier.ClassifyRawAndRedacted(rawTrimmed, safeContent, category, sensitivityTier);
        if (classification.Tier == MemorySensitivityTier.L3_VaultSecret)
            return null;

        // V9 Package 1 Security Closure: Fail-closed for L2 proposals when encryption service is unavailable —
        // NEVER persist raw L2 plaintext into pending_memory_proposals!
        if (classification.Tier == MemorySensitivityTier.L2_SensitivePrivate && _crypto == null)
        {
            _db.AppendAudit("memory", "proposal_l2_no_crypto", "blocked", $"kind={proposalKind} tier=L2");
            return null;
        }

        var contentHash = MemoryCryptoService.ComputeNormalizedContentHash(safeContent);

        // Respect prevent_relearn tombstones before proposing again!
        var forgotten = _db.ListMemoryItems("forgotten", null);
        if (forgotten.Any(f =>
                f.PreventRelearn &&
                ((!string.IsNullOrEmpty(contentHash) && string.Equals(f.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase)) ||
                 (!f.IsEncrypted && string.Equals(f.Content.Trim(), safeContent, StringComparison.OrdinalIgnoreCase)))))
        {
            _db.AppendAudit("memory", "proposal_blocked_tombstone", "blocked", "[Tombstone matched]");
            return null;
        }

        // Skip if already stored in active memories or already queued in pending proposals
        var active = _db.ListMemoryItems("active", null);
        if (active.Any(a =>
                !string.IsNullOrEmpty(contentHash) &&
                string.Equals(a.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var pending = ListPendingProposals("pending");
        if (pending.Any(p =>
                string.Equals(
                    MemoryCryptoService.ComputeNormalizedContentHash(p.ProposedContent),
                    contentHash,
                    StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        // V8.1.1 B6 & Round 3/12: Restrict proposal scopes AND category strictly to canonical allowlists
        // and union caller scopes with inferred scopes (dropping "general" when specific scopes exist)
        // so caller ["general"] can never erase inferred ["finance"]/["health"]!
        var sanitizedScopes = PrivacySensitivityClassifier.FilterCanonicalScopes(scopes);
        var resolvedScopes = PrivacySensitivityClassifier.UnionCanonicalScopes(sanitizedScopes, classification.Scopes);
        var canonicalCategory = PrivacySensitivityClassifier.NormalizeCanonicalCategory(category);
        var resolvedKind = string.IsNullOrWhiteSpace(proposalKind) ? "sensitive_l2" : proposalKind.Trim();
        var proposal = new PendingMemoryProposal
        {
            ProposedContent = safeContent,
            Category = canonicalCategory,
            MemoryType = string.IsNullOrWhiteSpace(memoryType) ? classification.SuggestedMemoryType : memoryType,
            MemoryKey = memoryKey,
            SensitivityTier = MemorySensitivityHelper.ToCode(classification.Tier),
            ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(resolvedScopes),
            SceneKey = string.IsNullOrWhiteSpace(sceneKey) ? classification.SceneKey : sceneKey,
            Confidence = Math.Clamp(confidence, 0.1, 1.0),
            EvidenceQuote = "",
            ProposalKind = resolvedKind,
            ConflictingMemoryId = conflictingMemoryId ?? "",
            Status = "pending"
        };

        var diskProposal = new PendingMemoryProposal
        {
            Id = proposal.Id,
            ProposedContent = proposal.ProposedContent,
            Category = proposal.Category,
            MemoryType = proposal.MemoryType,
            MemoryKey = proposal.MemoryKey,
            SensitivityTier = proposal.SensitivityTier,
            ScopeTagsJson = proposal.ScopeTagsJson,
            SceneKey = proposal.SceneKey,
            Confidence = proposal.Confidence,
            EvidenceQuote = "",
            ProposalKind = resolvedKind,
            ConflictingMemoryId = conflictingMemoryId ?? "",
            Status = "pending",
            CreatedAtUtc = proposal.CreatedAtUtc
        };

        if (_crypto != null)
        {
            var preview = ReversiblePseudonymizer.BuildSafeSearchSummary(safeContent, resolvedScopes);
            _crypto.EncryptProposalInPlace(diskProposal, string.IsNullOrWhiteSpace(preview) ? MemoryCryptoService.EncryptedDiskPlaceholder : preview);
            proposal.IsEncrypted = true;
            proposal.CiphertextBlob = diskProposal.CiphertextBlob;
            proposal.NonceB64 = diskProposal.NonceB64;
            proposal.TagB64 = diskProposal.TagB64;
            proposal.AadVersion = diskProposal.AadVersion;
        }

        _db.UpsertPendingProposal(diskProposal);
        _db.AppendAudit("memory", "proposal_queued", "pending", $"id={proposal.Id} kind={resolvedKind} tier={proposal.SensitivityTier}");
        MemoriesChanged?.Invoke();
        return proposal;
    }

    public List<PendingMemoryProposal> ListPendingProposals(string? statusFilter = "pending")
    {
        var list = _db.ListPendingProposals(statusFilter);
        if (_crypto != null)
        {
            foreach (var p in list)
            {
                if (p.IsEncrypted)
                    p.ProposedContent = _crypto.ResolveProposalPlaintext(p);
            }
        }
        return list;
    }

    public async Task<CanonicalMemoryItem?> ApprovePendingProposalAsync(
        string proposalId,
        string? overrideTier = null,
        CancellationToken ct = default)
    {
        var proposal = _db.GetPendingProposal(proposalId);
        if (proposal == null || proposal.Status != "pending")
            return null;

        // Require authenticated plaintext when encrypted; NEVER commit a fallback masked preview on auth failure!
        var plaintext = _crypto != null
            ? _crypto.TryDecryptProposalPlaintext(proposal)
            : (proposal.IsEncrypted ? null : proposal.ProposedContent);
        if (string.IsNullOrWhiteSpace(plaintext) || plaintext == MemoryCryptoService.EncryptedDiskPlaceholder)
            return null;

        var targetTier = string.IsNullOrWhiteSpace(overrideTier) ? proposal.SensitivityTier : overrideTier;
        var proposalScopes = PrivacySensitivityClassifier.ParseScopeTags(proposal.ScopeTagsJson);
        var (saved, _) = await AddOrEvolveMemoryAsync(
            content: plaintext,
            category: proposal.Category,
            memoryKey: proposal.MemoryKey,
            provenance: "user_confirmed_proposal",
            memoryType: proposal.MemoryType,
            importance: Math.Max(0.80, proposal.Confidence),
            sensitivityTier: targetTier,
            ct: ct,
            explicitScopes: proposalScopes).ConfigureAwait(false);

        _db.UpdatePendingProposalStatus(proposalId, "approved");
        _db.AppendAudit("memory", "proposal_approved", "completed", $"proposal={proposalId} tier={targetTier}");
        MemoriesChanged?.Invoke();
        return saved;
    }

    public bool RejectPendingProposal(string proposalId, bool preventRelearn = true)
    {
        var proposal = _db.GetPendingProposal(proposalId);
        if (proposal == null || proposal.Status != "pending")
            return false;

        if (preventRelearn)
        {
            var plaintext = _crypto != null ? _crypto.ResolveProposalPlaintext(proposal) : proposal.ProposedContent;
            var hash = MemoryCryptoService.ComputeNormalizedContentHash(plaintext);
            if (!string.IsNullOrEmpty(hash))
                _db.RecordContentHashTombstone(hash, proposal.Category, proposal.SensitivityTier);
        }

        _db.UpdatePendingProposalStatus(proposalId, "rejected");
        _db.AppendAudit("memory", "proposal_rejected", "completed", $"proposal={proposalId} preventRelearn={preventRelearn}");
        MemoriesChanged?.Invoke();
        return true;
    }

    // --- MIRIX-2.0 L3 Knowledge Vault (Zero Vectors, Zero FTS5, Zero Auto-Recall) ---

    public KnowledgeVaultEntry? AddVaultEntry(string title, string category, string secretContent)
    {
        if (_crypto == null || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(secretContent))
            return null;

        var entry = _crypto.CreateEncryptedVaultEntry(title, category, secretContent.Trim());
        _db.UpsertVaultEntry(entry);
        _db.AppendAudit("vault", "add", "completed", $"id={entry.Id} category={entry.Category}");
        MemoriesChanged?.Invoke();
        return entry;
    }

    public List<KnowledgeVaultEntry> ListVaultEntries() => _db.ListVaultEntries();

    public string? UnlockVaultEntry(string id)
    {
        if (_crypto == null)
            return null;
        var entry = _db.GetVaultEntry(id);
        if (entry == null)
            return null;
        var plain = _crypto.UnlockVaultEntry(entry);
        _db.AppendAudit("vault", "unlock", plain != null ? "completed" : "failed", $"id={id}");
        return plain;
    }

    public bool DeleteVaultEntry(string id)
    {
        var ok = _db.DeleteVaultEntry(id);
        if (ok)
        {
            _db.AppendAudit("vault", "delete", "completed", $"id={id}");
            MemoriesChanged?.Invoke();
        }
        return ok;
    }

    public async Task<int> ReindexVectorsAsync(CancellationToken ct = default)
    {
        if (_vectorIndex == null)
            return 0;
        var count = await _vectorIndex.ReindexAllActiveMemoriesAsync(ct).ConfigureAwait(false);
        _db.AppendAudit("memory", "reindex_vectors", "completed", $"indexed={count}, model={_vectorIndex.ActiveModelId}");
        return count;
    }

    /// <summary>
    /// Exports a human-readable MEMORY.md snapshot grouped by sensitivity/category.
    /// L2 Private memories remain masked unless includeDecryptedL2 is explicitly requested.
    /// L3 Knowledge Vault secrets are NEVER included.
    /// </summary>
    public string ExportReadableMarkdown(bool includeDecryptedL2 = false)
    {
        var active = _db.ListMemoryItems("active", null)
            .Where(m => !string.Equals(m.SensitivityTier, "L3", StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.SensitivityTier, StringComparer.Ordinal)
            .ThenBy(m => m.SceneKey, StringComparer.Ordinal)
            .ThenByDescending(m => m.Importance)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("# Aemeath Personal Memory Export (MEMORY.md)");
        sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | Active Items: {active.Count} | L3 Vault: Excluded");
        sb.AppendLine();

        foreach (var group in active.GroupBy(m => string.IsNullOrWhiteSpace(m.SceneKey) ? "general_knowledge" : m.SceneKey))
        {
            sb.AppendLine($"## {group.Key}");
            foreach (var item in group)
            {
                string text;
                if (item.IsEncrypted)
                {
                    text = includeDecryptedL2 && _crypto != null
                        ? _crypto.ResolvePlaintextContent(item)
                        : $"[L2 Encrypted] {item.SearchSummary}";
                }
                else
                {
                    text = item.Content;
                }
                sb.AppendLine($"- `[{item.SensitivityTier}/{item.MemoryType}/{item.Category}]` {text}");
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    public async Task<bool> ForgetMemoryAsync(string id, bool preventRelearn = true, CancellationToken ct = default)
    {
        // V8.1.1 A3 Zero-Residue & Round 4 P1-03: ForgetMemoryItemWithDetails atomically tombstones the row,
        // purges FTS/vectors/proposals, enqueues (memory_id, committed_hash) into `pending_sidecar_deletes`
        // INSIDE the same SQLite transaction BEFORE any network call, and returns the exact committed hash!
        var (_, committedHash, committedTier, found) = _db.ForgetMemoryItemWithDetails(id, preventRelearn);
        if (!found)
            return false;

        _db.AppendAudit("memory", "forget", "completed", $"memory_id={id} tier={committedTier}");

        // Delete the queue row ONLY after a verified 2xx response from Sidecar /memory/forget,
        // matching the exact committed content_hash so concurrent edits can never cause a stale-hash ack!
        // V8.1.1 P0-10: NEVER send plaintext content/query — send memory_id (and content_hash) ONLY!
        var propagated = await TrySendSidecarDeleteAsync(id, committedHash, ct).ConfigureAwait(false);
        if (propagated)
            _db.CompletePendingSidecarDelete(id, committedHash);
        else
            _db.FailPendingSidecarDelete(id, "sidecar_offline_or_failed");

        MemoriesChanged?.Invoke();
        return true;
    }

    public async Task<int> DrainPendingSidecarDeletesAsync(CancellationToken ct = default)
    {
        var backend = _getBackend();
        if (backend is not { IsReady: true })
            return 0;

        var pending = _db.ListPendingSidecarDeletes(limit: 50);
        if (pending.Count == 0)
            return 0;

        var drained = 0;
        foreach (var item in pending)
        {
            ct.ThrowIfCancellationRequested();
            var ok = await TrySendSidecarDeleteAsync(item.MemoryId, item.ContentHash, ct).ConfigureAwait(false);
            if (ok)
            {
                _db.CompletePendingSidecarDelete(item.MemoryId, item.ContentHash);
                drained++;
            }
            else
            {
                _db.FailPendingSidecarDelete(item.MemoryId, "retry_failed");
            }
        }
        return drained;
    }

    private async Task<bool> TrySendSidecarDeleteAsync(
        string memoryId,
        string contentHash,
        CancellationToken ct)
    {
        var backend = _getBackend();
        if (backend is not { IsReady: true })
            return false;

        try
        {
            // V8.1.1 B6: Disable auto-redirects on WPF -> Sidecar loopback HTTP client
            using var http = _httpHandler != null
                ? new HttpClient(_httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) }
                : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(5) };

            // V8.1.1 P0-10: Host -> Sidecar delete NEVER sends plaintext content/query — memory_id (+ optional content_hash) only!
            object body = string.IsNullOrWhiteSpace(contentHash)
                ? new { memory_id = memoryId }
                : new { memory_id = memoryId, content_hash = contentHash };
            using var req = new HttpRequestMessage(
                HttpMethod.Delete,
                $"http://127.0.0.1:{backend.Port}/memory/forget")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(body),
                    Encoding.UTF8,
                    "application/json")
            };
            if (!string.IsNullOrEmpty(backend.AuthToken))
            {
                req.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", backend.AuthToken);
            }

            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Formats a byte-stable memory block ordered deterministically (by ID/type).
    /// When `pinnedOnly` is true (V8.1 default for turn-level pinned context), ONLY explicitly
    /// `IsPinned == true` items are included so ordinary memories are never unconditionally dumped!
    /// Excludes L2 Sensitive Private and L3 Vault items by default; Work Mode strictly blocks personal L1/L2.
    /// </summary>
    public string FormatForPrompt(
        int maxItems = 12,
        string? query = null,
        bool includeL2Unsafe = false,
        bool isWorkMode = false,
        bool pinnedOnly = false)
    {
        bool IsAllowedForPrefix(CanonicalMemoryItem m)
        {
            if (pinnedOnly && !m.IsPinned)
                return false;
            var tier = MemorySensitivityHelper.Parse(m.SensitivityTier);
            if (!includeL2Unsafe && tier >= MemorySensitivityTier.L2_SensitivePrivate)
                return false;
            if (isWorkMode)
            {
                var decision = ContextualIntegrityGate.Evaluate(m, MemoryEgressDestination.CloudLlm, queryScopes: null, isWorkMode: true);
                if (decision.Action == EgressDecisionKind.Block)
                    return false;
            }
            return true;
        }

        var items = string.IsNullOrWhiteSpace(query)
            ? LoadActiveRecallableMemories(DateTime.UtcNow, decryptAll: false)
                .Where(IsAllowedForPrefix)
                .OrderByDescending(m => m.IsPinned)
                .ThenByDescending(m => m.Importance)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .Take(maxItems)
                .ToList()
            : RecallForContext(query, maxItems, includeAssociativeHops: true, recordAccess: true)
                .Where(IsAllowedForPrefix)
                .ToList();

        if (includeL2Unsafe)
            DecryptAllInPlace(items);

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

    private List<CanonicalMemoryItem> LoadActiveRecallableMemories(DateTime nowUtc, bool decryptAll = false)
    {
        var active = _db.ListMemoryItems("active", null)
            .Where(m => AssistantDatabase.IsMemoryEligibleAt(m, nowUtc))
            .ToList();
        if (decryptAll)
            DecryptAllInPlace(active);
        return active;
    }

    /// <summary>
    /// Returns the privacy-safe lexical representation of a memory item for MMR/reranking:
    /// strictly SearchSummary for encrypted/L2 rows (ZERO bulk L2 decryption!), Content for plaintext L0/L1.
    /// </summary>
    internal static string GetMmrSafeText(CanonicalMemoryItem item)
    {
        var tier = MemorySensitivityHelper.Parse(item.SensitivityTier);
        if (item.IsEncrypted || tier >= MemorySensitivityTier.L2_SensitivePrivate ||
            string.Equals(item.Content, MemoryCryptoService.EncryptedDiskPlaceholder, StringComparison.Ordinal))
        {
            return item.SearchSummary ?? "";
        }
        return item.Content ?? "";
    }

    /// <summary>
    /// V9 Package 2 Privacy-Safe Lexical MMR Diversity Selector:
    /// Operates over &lt;=16 directly grounded candidates using scrubbed SearchSummary for L2 (zero bulk decryption)
    /// with lambda=0.72, protecting opposite-polarity and distinct date/number constraints from redundant suppression.
    /// </summary>
    internal static List<CanonicalMemoryItem> SelectWithLexicalMmr(
        IReadOnlyList<(CanonicalMemoryItem Item, double Score)> candidates,
        int maxSelect = DefaultEvidenceRefCap,
        double lambda = MemoryMmrLambda)
    {
        if (candidates == null || candidates.Count == 0)
            return new List<CanonicalMemoryItem>();

        var poolCount = Math.Min(candidates.Count, MmrCandidatePoolLimit);
        var k = Math.Clamp(maxSelect, 1, poolCount);
        if (poolCount <= 1)
            return new List<CanonicalMemoryItem> { candidates[0].Item };

        var maxScore = 0.0;
        for (var i = 0; i < poolCount; i++)
        {
            var sc = candidates[i].Score;
            if (sc > maxScore)
                maxScore = sc;
        }

        var features = new (HashSet<string> Tokens, HashSet<string> DatesNums, int Polarity, double NormRel)[poolCount];
        for (var i = 0; i < poolCount; i++)
        {
            var (item, rawScore) = candidates[i];
            var safeText = GetMmrSafeText(item);
            var tokens = TokenizeForSimilarity(safeText);
            var datesNums = ExtractDatesAndNumbers(safeText);
            var polarity = item.Polarity < 0 || LocalSemanticHashEmbedder.DetectTextPolarity(safeText) < 0 ? -1 : 1;
            var normRel = maxScore > 1e-9
                ? Math.Clamp(rawScore / maxScore, 0.0, 1.0)
                : 1.0 / (1.0 + (0.04 * i));
            features[i] = (tokens, datesNums, polarity, normRel);
        }

        var selectedIndices = new List<int>(k);
        var chosen = new bool[poolCount];

        for (var pick = 0; pick < k; pick++)
        {
            var bestIdx = -1;
            var bestMmr = double.NegativeInfinity;

            for (var i = 0; i < poolCount; i++)
            {
                if (chosen[i])
                    continue;

                double mmr;
                if (selectedIndices.Count == 0)
                {
                    mmr = features[i].NormRel;
                }
                else
                {
                    var maxSim = 0.0;
                    foreach (var s in selectedIndices)
                    {
                        var sim = ComputeMmrRedundancy(features[i], features[s]);
                        if (sim > maxSim)
                            maxSim = sim;
                    }
                    mmr = (lambda * features[i].NormRel) - ((1.0 - lambda) * maxSim);
                }

                if (bestIdx < 0 || mmr > bestMmr + 1e-9)
                {
                    bestMmr = mmr;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0)
                break;

            chosen[bestIdx] = true;
            selectedIndices.Add(bestIdx);
        }

        return selectedIndices.Select(idx => candidates[idx].Item).ToList();
    }

    private static double ComputeMmrRedundancy(
        (HashSet<string> Tokens, HashSet<string> DatesNums, int Polarity, double NormRel) cand,
        (HashSet<string> Tokens, HashSet<string> DatesNums, int Polarity, double NormRel) sel)
    {
        if (cand.Tokens.Count == 0 || sel.Tokens.Count == 0)
            return 0.0;

        var inter = 0;
        foreach (var t in cand.Tokens)
        {
            if (sel.Tokens.Contains(t))
                inter++;
        }
        var union = cand.Tokens.Count + sel.Tokens.Count - inter;
        var sim = union == 0 ? 0.0 : (double)inter / union;

        // Protect opposite-polarity constraints (e.g. likes X vs avoids/allergic to X)
        if (cand.Polarity != sel.Polarity)
            sim *= 0.15;

        // Protect distinct dates/numbers/quantities across similar templates
        if (cand.DatesNums.Count > 0 && cand.DatesNums.Any(n => !sel.DatesNums.Contains(n)))
            sim *= 0.45;

        return sim;
    }

    private static HashSet<string> ExtractDatesAndNumbers(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return set;
        foreach (Match m in DateOrNumberTokenRegex().Matches(text))
        {
            if (!string.IsNullOrWhiteSpace(m.Value))
                set.Add(m.Value.Trim());
        }
        return set;
    }

    private void DecryptAllInPlace(List<CanonicalMemoryItem> items)
    {
        if (_crypto == null)
            return;
        foreach (var item in items)
            _crypto.DecryptInPlace(item);
    }

    private static CanonicalMemoryItem CloneForRam(CanonicalMemoryItem disk, string plaintext) => new()
    {
        Id = disk.Id,
        Category = disk.Category,
        MemoryType = disk.MemoryType,
        MemoryKey = disk.MemoryKey,
        Content = plaintext,
        Confidence = disk.Confidence,
        Importance = disk.Importance,
        AccessCount = disk.AccessCount,
        LastAccessedUtc = disk.LastAccessedUtc,
        EntitiesJson = disk.EntitiesJson,
        Provenance = disk.Provenance,
        Revision = disk.Revision,
        Status = disk.Status,
        PreventRelearn = disk.PreventRelearn,
        ExpiresAtUtc = disk.ExpiresAtUtc,
        ValidFromUtc = disk.ValidFromUtc,
        ValidUntilUtc = disk.ValidUntilUtc,
        SupersededById = disk.SupersededById,
        SensitivityTier = disk.SensitivityTier,
        ScopeTagsJson = disk.ScopeTagsJson,
        SceneKey = disk.SceneKey,
        IsEncrypted = disk.IsEncrypted,
        CiphertextBlob = disk.CiphertextBlob,
        NonceB64 = disk.NonceB64,
        TagB64 = disk.TagB64,
        SearchSummary = disk.SearchSummary,
        EvidenceQuote = disk.EvidenceQuote,
        ContentHash = disk.ContentHash,
        TtlDays = disk.TtlDays,
        AadVersion = disk.AadVersion,
        StabilityDays = disk.StabilityDays,
        CitedUsedCount = disk.CitedUsedCount,
        LastCitedUtc = disk.LastCitedUtc,
        IsPinned = disk.IsPinned,
        Polarity = disk.Polarity,
        SpeakerSource = disk.SpeakerSource,
        InvalidatedAtUtc = disk.InvalidatedAtUtc,
        CreatedAtUtc = disk.CreatedAtUtc,
        UpdatedAtUtc = disk.UpdatedAtUtc
    };

    private void ExpandAssociativeHops(
        List<CanonicalMemoryItem> selected,
        List<CanonicalMemoryItem> active,
        int maxItems,
        DateTime nowUtc,
        Func<CanonicalMemoryItem, bool>? eligibilityPredicate = null)
    {
        var byId = active.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var selectedIds = new HashSet<string>(selected.Select(m => m.Id), StringComparer.Ordinal);
        var candidates = new Dictionary<string, double>(StringComparer.Ordinal);

        static bool IsL2OrHigher(CanonicalMemoryItem m)
            => m.IsEncrypted || MemorySensitivityHelper.Parse(m.SensitivityTier) >= MemorySensitivityTier.L2_SensitivePrivate;

        foreach (var seed in selected.Take(4))
        {
            // V9 Package 2: NEVER traverse associative hops from L2/L3 nodes!
            if (IsL2OrHigher(seed))
                continue;

            var seedLinks = _db.ListMemoryLinksFor(seed.Id);
            var seedDegreeNorm = Math.Sqrt(Math.Max(1, seedLinks.Count));

            foreach (var link in seedLinks.Take(16))
            {
                // V9 Hardened 1-Hop Graph: allowlist strictly `related_entity` relation only!
                if (!string.Equals(link.RelationType, "related_entity", StringComparison.OrdinalIgnoreCase))
                    continue;

                var neighborId = link.SourceMemoryId == seed.Id ? link.TargetMemoryId : link.SourceMemoryId;
                if (selectedIds.Contains(neighborId) || !byId.TryGetValue(neighborId, out var neighbor))
                    continue;

                // Verify live active/eligible endpoint AND never traverse into L2/L3 nodes!
                if (IsL2OrHigher(neighbor) || !AssistantDatabase.IsMemoryEligibleAt(neighbor, nowUtc))
                    continue;
                if (eligibilityPredicate != null && !eligibilityPredicate(neighbor))
                    continue;

                // Inverse-degree PPR hub damping so high-degree hub nodes don't flood recall
                var neighborDegree = Math.Max(1, _db.ListMemoryLinksFor(neighborId).Count);
                var dampedScore = link.Weight / (seedDegreeNorm * Math.Sqrt(neighborDegree));
                candidates[neighborId] = Math.Max(candidates.GetValueOrDefault(neighborId), dampedScore);
            }
        }

        foreach (var pair in candidates.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (selected.Count >= maxItems)
                break;
            selected.Add(byId[pair.Key]);
            selectedIds.Add(pair.Key);
        }
    }

    public static double ComputeCognitiveScore(CanonicalMemoryItem item, string? query, DateTime nowUtc, out double relevance)
    {
        var anchorTime = item.LastCitedUtc ?? item.LastAccessedUtc ?? item.UpdatedAtUtc;
        var ageDays = Math.Max(0.0, (nowUtc - anchorTime).TotalDays);
        var defaultHalfLife = item.MemoryType switch
        {
            "procedural" => 180.0,
            "episodic" => 14.0,
            "belief" => 120.0,
            _ => 90.0
        };
        var stability = item.StabilityDays > 0 ? Math.Max(1.0, item.StabilityDays) : defaultHalfLife;
        var effectiveStability = Math.Max(stability, defaultHalfLife * 0.5);
        // FSRS-inspired retrievability curve R(t, S) = (1 + t / (9*S))^-1; pinned items never decay
        var recency = item.IsPinned ? 1.0 : 1.0 / (1.0 + (ageDays / (9.0 * effectiveStability)));
        var importance = Math.Clamp(item.Importance, 0.05, 1.0);
        // Drive reinforcement strictly from explicit cited_used_count (not passive access_count!)
        var citeBoost = Math.Min(0.15, Math.Log(1.0 + Math.Max(0, item.CitedUsedCount)) * 0.06);
        // Anti-echo damping: assistant self-echoed statements rank below user-originated facts
        var speakerFactor = string.Equals(item.SpeakerSource, "assistant", StringComparison.OrdinalIgnoreCase) ? 0.70 : 1.0;

        if (string.IsNullOrWhiteSpace(query))
        {
            relevance = 0.5;
            return ((0.45 * recency) + (0.40 * importance) + citeBoost) * speakerFactor;
        }

        relevance = ComputeQueryRelevance(item, query);
        return ((0.20 * recency) + (0.25 * importance) + (0.55 * relevance) + citeBoost) * speakerFactor;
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

    /// <summary>
    /// Detects which recalled memories were actually used/referenced in the generated reply so
    /// FSRS `cited_used_count` and `last_cited_utc` reinforce ONLY grounded citations (not passive recall).
    /// </summary>
    public static List<string> DetectCitedMemoryIds(
        IReadOnlyList<CanonicalMemoryItem> includedMemories,
        string? replyText,
        PseudonymMap? pseudonymMap = null)
    {
        var cited = new List<string>();
        if (includedMemories == null || includedMemories.Count == 0 || string.IsNullOrWhiteSpace(replyText))
            return cited;

        var reply = replyText.Trim();
        foreach (var item in includedMemories)
        {
            var sourceText = !string.IsNullOrWhiteSpace(item.Content) && item.Content != MemoryCryptoService.EncryptedDiskPlaceholder
                ? item.Content
                : item.SearchSummary;
            if (string.IsNullOrWhiteSpace(sourceText))
                continue;

            // 1. Check lexical token overlap (ASCII words >= 3 chars or CJK bigrams)
            var matched = false;
            var asciiTokens = EntityIdentifierRegex().Matches(sourceText)
                .Select(m => m.Value.Trim())
                .Where(t => t.Length >= 3 && !StopWords.Contains(t))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var tok in asciiTokens)
            {
                if (reply.Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                var cjkRun = new StringBuilder();
                var bigrams = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ch in sourceText)
                {
                    if (ch >= 0x4E00 && ch <= 0x9FFF)
                    {
                        cjkRun.Append(ch);
                    }
                    else
                    {
                        AddCjkBigrams(cjkRun, bigrams);
                        cjkRun.Clear();
                    }
                }
                AddCjkBigrams(cjkRun, bigrams);
                if (bigrams.Any(bg => reply.Contains(bg, StringComparison.Ordinal)))
                    matched = true;
            }

            // 2. Also treat restored Option B pseudonym hits as cited
            if (!matched && pseudonymMap is { Count: > 0 })
            {
                var tempMap = new PseudonymMap();
                var pseudoText = ReversiblePseudonymizer.Pseudonymize(sourceText, tempMap);
                if (!string.Equals(pseudoText, sourceText, StringComparison.Ordinal) &&
                    reply.Contains('[', StringComparison.Ordinal) &&
                    (reply.Contains("[PERSON_", StringComparison.Ordinal) ||
                     reply.Contains("[AMOUNT_", StringComparison.Ordinal) ||
                     reply.Contains("[ADDRESS_", StringComparison.Ordinal)))
                {
                    matched = true;
                }
            }

            if (matched)
                cited.Add(item.Id);
        }

        return cited;
    }

    private static void AddCjkBigrams(StringBuilder run, HashSet<string> target)
    {
        if (run.Length < 2)
            return;
        var s = run.ToString();
        for (var i = 0; i < s.Length - 1; i++)
            target.Add(s.Substring(i, 2));
    }

    private void LinkSharedEntities(CanonicalMemoryItem item, List<string> entities)
    {
        var links = BuildSharedEntityLinks(item, entities);
        if (links.Count > 0)
            _db.UpsertMemoryLinksBatch(links);
    }

    private List<MemoryLinkRecord> BuildSharedEntityLinks(CanonicalMemoryItem item, List<string> entities)
    {
        var links = new List<MemoryLinkRecord>(4);
        if (entities.Count == 0)
            return links;

        var entitySet = new HashSet<string>(entities, StringComparer.OrdinalIgnoreCase);
        var recentCandidates = _db.ListRecentMemoryEntitiesForLinking(limit: 32);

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

        return links;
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
        // JIT Top-K Decryption safety: never match against EncryptedDiskPlaceholder; use SearchSummary for encrypted L2
        var bodyText = item.IsEncrypted && item.Content == MemoryCryptoService.EncryptedDiskPlaceholder
            ? item.SearchSummary
            : $"{item.Content} {item.SearchSummary}";
        var haystack = $"{item.Category} {item.MemoryKey} {bodyText} {item.EntitiesJson} {item.ScopeTagsJson}".ToLowerInvariant();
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
            "preference" or "belief" => "belief",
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

    [GeneratedRegex(
        @"\d{4}[-/年]\d{1,2}(?:[-/月]\d{1,2}日?)?|\d{1,2}月\d{1,2}[日号]|\d{1,2}:\d{2}|(?<![A-Za-z])\d{1,12}(?:\.\d{1,4})?(?:%|元|万|千|k|m|mg|ml|kg|km|天|周|月|年|小时|分钟)?(?![A-Za-z])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DateOrNumberTokenRegex();
}
