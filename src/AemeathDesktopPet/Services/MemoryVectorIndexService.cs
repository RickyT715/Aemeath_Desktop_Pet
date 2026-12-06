using System.Text;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Zero-dependency deterministic bilingual (ZH/EN) clause-scoped polarity-aware semantic hash embedder
/// (256-dim L2-normalized). Combines 24 bilingual personal-assistant concept anchors (buckets 0..23),
/// a 16-dim signed polarity subspace (buckets 24..39) separating positive (+1) vs avoidance/negation (-1)
/// clauses, and CJK bigram / English word hashing (buckets 40..255), upgrading seamlessly to
/// Qwen3-Embedding-0.6B (MRL-512 SQ8) whenever Ollama is online.
/// </summary>
public static partial class LocalSemanticHashEmbedder
{
    public const string FallbackModelId = "local-semantic-hash-v2";
    public const int Dimensions = 256;
    private const int ConceptBucketCount = 24;
    private const int PolarityBucketOffset = ConceptBucketCount;
    private const int PolarityGlobalBuckets = 4;
    private const int PolarityFeatureOffset = PolarityBucketOffset + PolarityGlobalBuckets;
    private const int PolarityFeatureBuckets = 12;
    private const int HashBucketOffset = PolarityFeatureOffset + PolarityFeatureBuckets; // 40
    private const int HashBucketCount = Dimensions - HashBucketOffset; // 216

    private static readonly string[] NegativePolarityCues =
    {
        "不吃", "不喜欢", "不爱", "讨厌", "厌恶", "反感", "过敏", "忌口", "避免", "不要", "绝不", "从不",
        "不能吃", "别放", "受不了", "戒糖", "戒酒", "无糖", "不喝", "讨厌吃", "不碰",
        "hate", "dislike", "avoid", "never", "don't eat", "do not eat", "don't like", "do not like",
        "allergic", "allergy", "can't stand", "cannot stand", "stay away from"
    };

    private static readonly string[] PositivePolarityCues =
    {
        "爱吃", "喜欢", "最爱", "偏好", "热爱", "钟爱", "常吃", "爱喝", "超爱", "特别爱", "很爱",
        "love", "like", "prefer", "favorite", "favourite", "enjoy", "adore"
    };

    private static readonly (int Bucket, string[] Keywords)[] ConceptAnchors =
    {
        (0, new[] { "吃", "菜", "餐", "饭", "点菜", "聚餐", "外卖", "火锅", "烧烤", "日料", "餐厅", "美食", "饮食", "早餐", "午餐", "晚餐", "food", "eat", "dinner", "lunch", "breakfast", "restaurant", "meal", "menu", "diet" }),
        (1, new[] { "辣", "清淡", "甜", "酸", "咸", "素食", "忌口", "口味", "爱吃", "不吃", "微辣", "重辣", "spicy", "sweet", "mild", "vegetarian", "vegan", "taste", "flavor" }),
        (2, new[] { "过敏", "花生", "海鲜", "乳糖", "麸质", "坚果", "禁忌", "allergy", "allergic", "peanut", "seafood", "lactose", "gluten", "nut" }),
        (3, new[] { "咖啡", "奶茶", "茶", "拿铁", "美式", "无糖", "少糖", "饮品", "喝", "coffee", "tea", "latte", "espresso", "drink", "sugar", "boba" }),
        (4, new[] { "健康", "医疗", "医院", "医生", "病", "药", "体检", "血压", "胃", "头痛", "感冒", "health", "medical", "doctor", "hospital", "medicine", "symptom" }),
        (5, new[] { "睡眠", "失眠", "早睡", "早起", "熬夜", "作息", "午休", "起床", "夜猫子", "sleep", "insomnia", "morning", "night", "wake", "rest" }),
        (6, new[] { "焦虑", "压力", "心情", "情绪", "难过", "开心", "放松", "心理", "累", "疲惫", "stress", "anxiety", "mood", "emotion", "relax", "tired" }),
        (7, new[] { "运动", "健身", "跑步", "游泳", "瑜伽", "散步", "锻炼", "体重", "减脂", "workout", "gym", "run", "exercise", "fitness", "yoga" }),
        (8, new[] { "钱", "预算", "工资", "月薪", "年薪", "存款", "花钱", "省钱", "房贷", "理财", "买", "贵", "便宜", "性价比", "budget", "salary", "money", "finance", "cost", "price", "savings", "buy" }),
        (9, new[] { "日程", "计划", "规划", "安排", "时间表", "待办", "提醒", "会议", "今天", "明天", "周末", "schedule", "plan", "planner", "agenda", "todo", "reminder", "meeting", "calendar" }),
        (10, new[] { "工作", "上班", "职场", "公司", "同事", "老板", "周报", "飞书", "项目", "需求", "上线", "work", "office", "company", "colleague", "feishu", "project", "sprint", "deadline" }),
        (11, new[] { "代码", "编程", "开发", "架构", "调试", "测试", "部署", "git", "ci", "c#", "wpf", "python", "typescript", "sql", "code", "coding", "dev", "programming", "software", "debug", "test" }),
        (12, new[] { "游戏", "打游戏", "鸣潮", "原神", "steam", "主机", "通关", "二次元", "game", "gaming", "play", "rpg", "steam" }),
        (13, new[] { "音乐", "歌", "听歌", "歌手", "专辑", "演唱会", "歌单", "music", "song", "album", "concert", "playlist", "listen" }),
        (14, new[] { "电影", "动漫", "番剧", "剧集", "看书", "小说", "阅读", "movie", "film", "anime", "series", "book", "novel", "read" }),
        (15, new[] { "家", "住址", "住在", "小区", "街道", "城市", "通勤", "地址", "搬家", "home", "address", "live", "city", "commute", "apartment" }),
        (16, new[] { "家人", "父母", "爸爸", "妈妈", "妻子", "丈夫", "老婆", "老公", "伴侣", "朋友", "女儿", "儿子", "family", "parents", "wife", "husband", "partner", "friend", "kids" }),
        (17, new[] { "旅行", "旅游", "出差", "机票", "酒店", "景点", "假期", "出行", "travel", "trip", "flight", "hotel", "vacation", "tour" }),
        (18, new[] { "宠物", "猫", "狗", "养猫", "养狗", "pet", "cat", "dog", "puppy", "kitten" }),
        (19, new[] { "学习", "读书", "论文", "课程", "考试", "英语", "日语", "研究", "笔记", "study", "learn", "paper", "course", "exam", "research", "notes" }),
        (20, new[] { "习惯", "偏好", "喜欢", "讨厌", "风格", "简洁", "详细", "habit", "prefer", "preference", "favorite", "style", "concise" }),
        (21, new[] { "礼物", "生日", "纪念日", "惊喜", "庆祝", "gift", "birthday", "anniversary", "celebrate" }),
        (22, new[] { "天气", "下雨", "冷", "热", "穿衣", "防晒", "weather", "rain", "cold", "hot", "umbrella" }),
        (23, new[] { "ai", "大模型", "模型", "向量", "记忆", "语音", "tts", "ollama", "gemini", "claude", "llm", "agent", "memory", "vector", "embedding" })
    };

    /// <summary>
    /// Detects clause-level sentiment/preference polarity:
    /// -1 for negation/avoidance/allergy, +1 for explicit positive affinity, 0 for neutral/interrogative.
    /// </summary>
    public static int DetectClausePolarity(string? clause)
    {
        if (string.IsNullOrWhiteSpace(clause))
            return 0;

        var lower = clause.Trim().ToLowerInvariant();
        foreach (var neg in NegativePolarityCues)
        {
            if (lower.Contains(neg, StringComparison.Ordinal))
                return -1;
        }
        foreach (var pos in PositivePolarityCues)
        {
            if (lower.Contains(pos, StringComparison.Ordinal))
                return 1;
        }
        return 0;
    }

    /// <summary>
    /// Detects dominant storage polarity for a memory item (+1 default, -1 when negation/avoidance dominates).
    /// </summary>
    public static int DetectTextPolarity(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 1;

        var clauses = SplitClauses(text);
        var negCount = 0;
        var posCount = 0;
        foreach (var c in clauses)
        {
            var p = DetectClausePolarity(c);
            if (p < 0)
                negCount++;
            else if (p > 0)
                posCount++;
        }

        return negCount > posCount ? -1 : 1;
    }

    public static bool HasConceptAnchorSignal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var lower = text.Trim().ToLowerInvariant();
        foreach (var (_, keywords) in ConceptAnchors)
        {
            foreach (var kw in keywords)
            {
                if (lower.Contains(kw, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public static float[] Embed(string text)
    {
        var vec = new float[Dimensions];
        if (string.IsNullOrWhiteSpace(text))
            return vec;

        var lower = text.Trim().ToLowerInvariant();

        // 1. Semantic concept-anchor projection (gives genuine cross-phrase recall offline)
        foreach (var (bucket, keywords) in ConceptAnchors)
        {
            var hits = 0;
            foreach (var kw in keywords)
            {
                if (lower.Contains(kw, StringComparison.Ordinal))
                    hits++;
            }
            if (hits > 0)
                vec[bucket] += 1.6f + MathF.Min(hits, 4) * 0.45f;
        }

        // Cross-domain food <-> allergy bridge so dining queries retrieve food-allergy memories strongly
        if (vec[0] > 0)
        {
            vec[1] += 0.55f;
            vec[2] += 0.65f;
        }
        if (vec[2] > 0)
        {
            vec[0] += 0.50f;
            vec[4] += 0.45f;
        }

        // 2. Clause-scoped polarity-aware feature projection (+1 affinity vs -1 avoidance/negation)
        var clauses = SplitClauses(lower);
        foreach (var clause in clauses)
        {
            var clausePolarity = DetectClausePolarity(clause);
            if (clausePolarity != 0)
            {
                for (var pb = 0; pb < PolarityGlobalBuckets; pb++)
                    vec[PolarityBucketOffset + pb] += clausePolarity * 1.45f;
            }

            var tokenBuf = new StringBuilder();
            for (var i = 0; i < clause.Length; i++)
            {
                var ch = clause[i];
                if (ch >= 0x4E00 && ch <= 0x9FFF)
                {
                    FlushAsciiToken(tokenBuf, vec, clausePolarity);
                    AddFeature(vec, ch.ToString(), 0.35f, clausePolarity);
                    if (i + 1 < clause.Length && clause[i + 1] >= 0x4E00 && clause[i + 1] <= 0x9FFF)
                        AddFeature(vec, clause.Substring(i, 2), 0.90f, clausePolarity);
                }
                else if (char.IsLetterOrDigit(ch))
                {
                    tokenBuf.Append(ch);
                }
                else
                {
                    FlushAsciiToken(tokenBuf, vec, clausePolarity);
                }
            }
            FlushAsciiToken(tokenBuf, vec, clausePolarity);
        }

        return VectorMathSq8.TruncateMrlAndNormalize(vec, Dimensions);
    }

    private static List<string> SplitClauses(string text)
    {
        var raw = ClauseDelimiterRegex().Split(text);
        var list = new List<string>(raw.Length);
        foreach (var part in raw)
        {
            var trimmed = part.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                list.Add(trimmed);
        }
        if (list.Count == 0 && !string.IsNullOrWhiteSpace(text))
            list.Add(text.Trim());
        return list;
    }

    private static void FlushAsciiToken(StringBuilder sb, float[] vec, int clausePolarity)
    {
        if (sb.Length == 0)
            return;
        if (sb.Length >= 2)
        {
            var tok = sb.ToString();
            AddFeature(vec, tok, 0.85f, clausePolarity);
            if (tok.Length >= 4)
            {
                for (var i = 0; i <= tok.Length - 3; i++)
                    AddFeature(vec, tok.Substring(i, 3), 0.25f, 0);
            }
        }
        sb.Clear();
    }

    private static void AddFeature(float[] vec, string feature, float weight, int clausePolarity)
    {
        uint hash = 2166136261u;
        foreach (var ch in feature)
        {
            hash ^= ch;
            hash *= 16777619u;
        }
        var bucket = HashBucketOffset + (int)(hash % (uint)HashBucketCount);
        var sign = (hash & 1u) == 0 ? 1f : -1f;
        vec[bucket] += sign * weight;

        if (clausePolarity != 0 && feature.Length >= 2)
        {
            var polBucket = PolarityFeatureOffset + (int)(hash % (uint)PolarityFeatureBuckets);
            vec[polBucket] += clausePolarity * sign * (weight * 1.15f);
        }
    }

    [GeneratedRegex(@"(?:[，,。！!；;、\r\n]+|但是|不过|可是|然而|却|虽然|\bbut\b|\bhowever\b|\balthough\b|\byet\b|\bexcept\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ClauseDelimiterRegex();
}

/// <summary>
/// Embedded Vector Database engine for V7 Personal Memory (`assistant.db` -> `memory_vectors`).
/// Reuses Qwen3-Embedding-0.6B (MRL-512 + SQ8 SIMD) when Ollama is reachable, and automatically
/// maintains / queries the deterministic offline semantic hash index so semantic recall never breaks.
/// </summary>
public sealed class MemoryVectorIndexService
{
    private readonly AssistantDatabase _db;
    private readonly ILocalEmbeddingProvider? _embeddingProvider;
    private readonly LocalRagResourceGovernor? _governor;

    public MemoryVectorIndexService(
        AssistantDatabase db,
        ILocalEmbeddingProvider? embeddingProvider = null,
        LocalRagResourceGovernor? governor = null)
    {
        _db = db;
        _embeddingProvider = embeddingProvider;
        _governor = governor;
    }

    public string ActiveModelId =>
        _embeddingProvider is { IsConfigured: true }
            ? _embeddingProvider.ModelId
            : LocalSemanticHashEmbedder.FallbackModelId;

    /// <summary>
    /// Computes and persists vector embedding(s) for a single active CanonicalMemoryItem.
    /// NEVER embeds L3 Vault secrets or non-active memories.
    /// For encrypted L2 memories, embeds ONLY the PII-scrubbed SearchSummary!
    /// </summary>
    public async Task<bool> IndexMemoryAsync(CanonicalMemoryItem item, CancellationToken ct = default)
    {
        if (item == null || item.Status != "active")
            return false;

        if (MemorySensitivityHelper.Parse(item.SensitivityTier) == MemorySensitivityTier.L3_VaultSecret)
        {
            _db.DeleteMemoryVectors(item.Id);
            return false;
        }

        var textToEmbed = BuildEmbeddableText(item);
        if (string.IsNullOrWhiteSpace(textToEmbed))
            return false;

        var records = new List<MemoryVectorRecord>(2);

        // 1. Always index deterministic local semantic hash vector (sub-millisecond, guaranteed offline availability)
        var fallbackVec = LocalSemanticHashEmbedder.Embed(textToEmbed);
        var (fbBlob, fbScale) = VectorMathSq8.QuantizeSq8(fallbackVec);
        records.Add(new MemoryVectorRecord(
            MemoryId: item.Id,
            Model: LocalSemanticHashEmbedder.FallbackModelId,
            Dimensions: fallbackVec.Length,
            Quantization: "sq8",
            Scale: fbScale,
            VectorBlob: fbBlob));

        // 2. If Ollama / Qwen3-Embedding-0.6B is configured, also index MRL-512 SQ8 neural embedding
        var neuralSucceeded = true;
        if (_embeddingProvider is { IsConfigured: true })
        {
            var neural = await TryEmbedDocumentsAsync(new[] { textToEmbed }, ct).ConfigureAwait(false);
            if (neural is { Count: 1 } && neural[0].Length > 0)
            {
                var truncated = VectorMathSq8.TruncateMrlAndNormalize(neural[0], _embeddingProvider.TargetDimensions);
                var (blob, scale) = VectorMathSq8.QuantizeSq8(truncated);
                records.Add(new MemoryVectorRecord(
                    MemoryId: item.Id,
                    Model: _embeddingProvider.ModelId,
                    Dimensions: truncated.Length,
                    Quantization: "sq8",
                    Scale: scale,
                    VectorBlob: blob));
            }
            else
            {
                neuralSucceeded = false;
                _db.EnqueueVectorIndex("memory", item.Id, DateTime.UtcNow.AddMinutes(5), targetRevision: item.Revision);
            }
        }

        // V8.1 Revision-Guarded Vector Commit: atomically verify status='active' AND revision=item.Revision
        // so late async indexing NEVER resurrects vectors for a forgotten or superseded memory!
        return _db.UpsertMemoryVectorsIfRevisionMatches(
            item.Id,
            item.Revision,
            records,
            completeQueueItem: neuralSucceeded);
    }

    /// <summary>
    /// Drains due entries from `vector_index_queue` using transactional revision checks so
    /// obsolete/forgotten targets are purged cleanly and active targets retry neural embedding.
    /// </summary>
    public async Task<int> DrainDueQueueAsync(int maxItems = 10, CancellationToken ct = default)
    {
        var due = _db.ListDueVectorIndexQueue(limit: Math.Clamp(maxItems, 1, 50));
        if (due.Count == 0)
            return 0;

        var processed = 0;
        foreach (var entry in due)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(entry.TargetKind, "memory", StringComparison.OrdinalIgnoreCase))
                continue;

            // V8.1.1 P1: Reject/clean legacy target_revision <= 0 entries without ever indexing on a wildcard!
            if (entry.TargetRevision <= 0)
            {
                _db.CompleteVectorIndexQueueItem(entry.TargetKind, entry.TargetId, entry.TargetRevision);
                continue;
            }

            var current = _db.GetMemoryItem(entry.TargetId);
            if (current == null
                || !string.Equals(current.Status, "active", StringComparison.OrdinalIgnoreCase)
                || MemorySensitivityHelper.Parse(current.SensitivityTier) == MemorySensitivityTier.L3_VaultSecret)
            {
                _db.CompleteVectorIndexQueueItem(entry.TargetKind, entry.TargetId, entry.TargetRevision);
                continue;
            }

            if (current.Revision != entry.TargetRevision)
            {
                // Target moved to a newer revision; drop ONLY this stale revision so a newer queued job survives!
                _db.CompleteVectorIndexQueueItem(entry.TargetKind, entry.TargetId, entry.TargetRevision);
                continue;
            }

            var textToEmbed = BuildEmbeddableText(current);
            if (string.IsNullOrWhiteSpace(textToEmbed))
            {
                _db.CompleteVectorIndexQueueItem(entry.TargetKind, entry.TargetId, entry.TargetRevision);
                continue;
            }

            var records = new List<MemoryVectorRecord>(2);
            var fallbackVec = LocalSemanticHashEmbedder.Embed(textToEmbed);
            var (fbBlob, fbScale) = VectorMathSq8.QuantizeSq8(fallbackVec);
            records.Add(new MemoryVectorRecord(
                current.Id,
                LocalSemanticHashEmbedder.FallbackModelId,
                fallbackVec.Length,
                "sq8",
                fbScale,
                fbBlob));

            var neuralOk = true;
            if (_embeddingProvider is { IsConfigured: true })
            {
                var neural = await TryEmbedDocumentsAsync(new[] { textToEmbed }, ct).ConfigureAwait(false);
                if (neural is { Count: 1 } && neural[0].Length > 0)
                {
                    var truncated = VectorMathSq8.TruncateMrlAndNormalize(neural[0], _embeddingProvider.TargetDimensions);
                    var (blob, scale) = VectorMathSq8.QuantizeSq8(truncated);
                    records.Add(new MemoryVectorRecord(
                        current.Id,
                        _embeddingProvider.ModelId,
                        truncated.Length,
                        "sq8",
                        scale,
                        blob));
                }
                else
                {
                    neuralOk = false;
                }
            }

            var committed = _db.UpsertMemoryVectorsIfRevisionMatches(
                current.Id,
                entry.TargetRevision,
                records,
                completeQueueItem: neuralOk);

            if (!committed)
                continue;

            if (!neuralOk)
            {
                var backoffMinutes = Math.Min(60, 5 * (entry.Attempts + 1));
                _db.FailVectorIndexQueueItem(entry.TargetKind, entry.TargetId, TimeSpan.FromMinutes(backoffMinutes), entry.TargetRevision);
            }
            else
            {
                processed++;
            }
        }

        return processed;
    }

    /// <summary>
    /// Backfills vector embeddings for all active (non-L3) memories in assistant.db.
    /// </summary>
    public async Task<int> ReindexAllActiveMemoriesAsync(CancellationToken ct = default)
    {
        var active = _db.ListMemoryItems(statusFilter: "active")
            .Where(m => MemorySensitivityHelper.Parse(m.SensitivityTier) != MemorySensitivityTier.L3_VaultSecret)
            .ToList();

        if (active.Count == 0)
            return 0;

        var records = new List<(MemoryVectorRecord Vector, long ExpectedRevision)>(active.Count * 2);
        var texts = new List<string>(active.Count);
        var validItems = new List<CanonicalMemoryItem>(active.Count);

        foreach (var item in active)
        {
            var text = BuildEmbeddableText(item);
            if (string.IsNullOrWhiteSpace(text))
                continue;

            validItems.Add(item);
            texts.Add(text);

            var fbVec = LocalSemanticHashEmbedder.Embed(text);
            var (fbBlob, fbScale) = VectorMathSq8.QuantizeSq8(fbVec);
            records.Add((new MemoryVectorRecord(
                item.Id,
                LocalSemanticHashEmbedder.FallbackModelId,
                fbVec.Length,
                "sq8",
                fbScale,
                fbBlob), item.Revision));
        }

        if (_embeddingProvider is { IsConfigured: true } && texts.Count > 0)
        {
            const int batchSize = 24;
            for (var i = 0; i < texts.Count; i += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var slice = texts.Skip(i).Take(batchSize).ToList();
                var embeddings = await TryEmbedDocumentsAsync(slice, ct).ConfigureAwait(false);
                if (embeddings == null || embeddings.Count != slice.Count)
                    break;

                for (var j = 0; j < embeddings.Count; j++)
                {
                    if (embeddings[j].Length == 0)
                        continue;
                    var truncated = VectorMathSq8.TruncateMrlAndNormalize(embeddings[j], _embeddingProvider.TargetDimensions);
                    var (blob, scale) = VectorMathSq8.QuantizeSq8(truncated);
                    records.Add((new MemoryVectorRecord(
                        validItems[i + j].Id,
                        _embeddingProvider.ModelId,
                        truncated.Length,
                        "sq8",
                        scale,
                        blob), validItems[i + j].Revision));
                }
            }
        }

        // V8.1.1 P1: Guard full-rebuild writes by status='active' AND revision inside SQLite tx
        // so concurrently forgotten or edited memories never have stale vectors resurrected!
        return _db.UpsertMemoryVectorsBatchIfRevisionMatches(records);
    }

    /// <summary>
    /// Searches embedded vectors in SQLite using SIMD SQ8 cosine similarity.
    /// V8 Coverage-Gated Neural Union: uses neural vectors alone ONLY when neural coverage >= 90%
    /// of active non-L3 memories; otherwise computes score-space union (`max(neural, fallback_hash)`
    /// per memory ID) so partially indexed memories are NEVER blind!
    /// </summary>
    public async Task<(List<(string MemoryId, double Score)> Hits, string ModelUsed)> SearchVectorsAsync(
        string query,
        int topK = 15,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (new List<(string, double)>(), "none");

        var totalActive = _db.CountActiveNonL3Memories();
        List<(string MemoryId, double Score)>? neuralHits = null;
        var neuralModelId = "";
        var neuralCoverageSufficient = false;

        // 1. Try neural embedding provider first (Qwen3-Embedding-0.6B)
        if (_embeddingProvider is { IsConfigured: true })
        {
            var neuralVectors = _db.ListMemoryVectors(_embeddingProvider.ModelId);
            if (neuralVectors.Count > 0)
            {
                var qRaw = await TryEmbedQueryAsync(query, ct).ConfigureAwait(false);
                if (qRaw is { Length: > 0 })
                {
                    var qNorm = VectorMathSq8.TruncateMrlAndNormalize(qRaw, _embeddingProvider.TargetDimensions);
                    neuralHits = RankVectors(qNorm, neuralVectors, Math.Max(topK, 20), minScore: 0.12);
                    neuralModelId = _embeddingProvider.ModelId;
                    var coverage = totalActive > 0 ? (double)neuralVectors.Count / totalActive : 1.0;
                    neuralCoverageSufficient = coverage >= 0.90;
                    if (neuralCoverageSufficient && neuralHits.Count > 0)
                        return (neuralHits.Take(Math.Clamp(topK, 1, 50)).ToList(), neuralModelId);
                }
            }
        }

        // 2. Offline / fallback deterministic semantic hash vector search (also used for <90% neural coverage union!)
        var fallbackVectors = _db.ListMemoryVectors(LocalSemanticHashEmbedder.FallbackModelId);
        if (fallbackVectors.Count < totalActive)
        {
            // Lazy-backfill missing fallback hash vectors so every active non-L3 memory is searchable
            await ReindexFallbackOnlyAsync().ConfigureAwait(false);
            fallbackVectors = _db.ListMemoryVectors(LocalSemanticHashEmbedder.FallbackModelId);
        }

        var fallbackMinScore = LocalSemanticHashEmbedder.HasConceptAnchorSignal(query) ? 0.14 : 0.22;
        var fallbackHits = fallbackVectors.Count > 0
            ? RankVectors(LocalSemanticHashEmbedder.Embed(query), fallbackVectors, Math.Max(topK, 20), minScore: fallbackMinScore)
            : new List<(string MemoryId, double Score)>();

        if (neuralHits != null)
        {
            // Score-space union: max(neural, fallback_hash) per memory ID
            var merged = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (id, score) in neuralHits)
                merged[id] = score;
            foreach (var (id, score) in fallbackHits)
                merged[id] = Math.Max(merged.GetValueOrDefault(id), score);

            var unionHits = merged
                .OrderByDescending(kv => kv.Value)
                .Take(Math.Clamp(topK, 1, 50))
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
            return (unionHits, $"{neuralModelId}+{LocalSemanticHashEmbedder.FallbackModelId}");
        }

        return (fallbackHits.Take(Math.Clamp(topK, 1, 50)).ToList(), LocalSemanticHashEmbedder.FallbackModelId);
    }

    private Task ReindexFallbackOnlyAsync()
    {
        var active = _db.ListMemoryItems(statusFilter: "active")
            .Where(m => MemorySensitivityHelper.Parse(m.SensitivityTier) != MemorySensitivityTier.L3_VaultSecret)
            .ToList();

        var records = new List<(MemoryVectorRecord Vector, long ExpectedRevision)>(active.Count);
        foreach (var item in active)
        {
            var text = BuildEmbeddableText(item);
            if (string.IsNullOrWhiteSpace(text))
                continue;
            var vec = LocalSemanticHashEmbedder.Embed(text);
            var (blob, scale) = VectorMathSq8.QuantizeSq8(vec);
            records.Add((new MemoryVectorRecord(
                item.Id,
                LocalSemanticHashEmbedder.FallbackModelId,
                vec.Length,
                "sq8",
                scale,
                blob), item.Revision));
        }

        _db.UpsertMemoryVectorsBatchIfRevisionMatches(records);
        return Task.CompletedTask;
    }

    private static List<(string MemoryId, double Score)> RankVectors(
        float[] queryNormalized,
        List<MemoryVectorRecord> candidates,
        int topK,
        double minScore)
    {
        var scored = new List<(string MemoryId, double Score)>(candidates.Count);
        foreach (var vec in candidates)
        {
            var score = vec.Quantization == "sq8"
                ? VectorMathSq8.CosineSimilaritySq8(queryNormalized, vec.VectorBlob, vec.Scale)
                : 0.0;
            if (score >= minScore)
                scored.Add((vec.MemoryId, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .Take(Math.Clamp(topK, 1, 50))
            .ToList();
    }

    private static string BuildEmbeddableText(CanonicalMemoryItem item)
    {
        var scopes = string.Join(' ', PrivacySensitivityClassifier.ParseScopeTags(item.ScopeTagsJson));
        if (item.IsEncrypted)
        {
            // NEVER embed raw L2 PII or placeholder; embed ONLY the scrubbed semantic SearchSummary
            return $"{item.Category} {scopes} {item.SceneKey} {item.SearchSummary}".Trim();
        }
        return $"{item.Category} {item.MemoryKey} {scopes} {item.SceneKey} {item.Content}".Trim();
    }

    private async Task<float[]?> TryEmbedQueryAsync(string query, CancellationToken ct)
    {
        if (_embeddingProvider == null)
            return null;
        try
        {
            if (_governor != null)
            {
                return await _governor.RunWithSlotAsync(
                    () => _embeddingProvider.EmbedQueryAsync(query, ct),
                    ct).ConfigureAwait(false);
            }
            return await _embeddingProvider.EmbedQueryAsync(query, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<float[]>?> TryEmbedDocumentsAsync(IReadOnlyList<string> docs, CancellationToken ct)
    {
        if (_embeddingProvider == null)
            return null;
        try
        {
            if (_governor != null)
            {
                return await _governor.RunWithSlotAsync(
                    () => _embeddingProvider.EmbedDocumentsBatchAsync(docs, ct),
                    ct).ConfigureAwait(false);
            }
            return await _embeddingProvider.EmbedDocumentsBatchAsync(docs, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }
}
