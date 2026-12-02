using System.Text;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Zero-dependency deterministic bilingual (ZH/EN) semantic hash embedder (256-dim L2-normalized).
/// Combines CJK unigram/bigram hashing, English word hashing, and 28 bilingual personal-assistant
/// concept anchors so semantic vector recall works 100% offline even when Ollama is unavailable,
/// and upgrades seamlessly to Qwen3-Embedding-0.6B (MRL-512 SQ8) whenever Ollama is online.
/// </summary>
public static class LocalSemanticHashEmbedder
{
    public const string FallbackModelId = "local-semantic-hash-v1";
    public const int Dimensions = 256;
    private const int ConceptBucketCount = 32;
    private const int HashBucketOffset = ConceptBucketCount;
    private const int HashBucketCount = Dimensions - ConceptBucketCount;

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

        // 2. Character bigram & word feature hashing (signed FNV-1a random projection)
        var tokenBuf = new StringBuilder();
        for (var i = 0; i < lower.Length; i++)
        {
            var ch = lower[i];
            if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                FlushAsciiToken(tokenBuf, vec);
                AddFeature(vec, ch.ToString(), 0.35f);
                if (i + 1 < lower.Length && lower[i + 1] >= 0x4E00 && lower[i + 1] <= 0x9FFF)
                    AddFeature(vec, lower.Substring(i, 2), 0.90f);
            }
            else if (char.IsLetterOrDigit(ch))
            {
                tokenBuf.Append(ch);
            }
            else
            {
                FlushAsciiToken(tokenBuf, vec);
            }
        }
        FlushAsciiToken(tokenBuf, vec);

        return VectorMathSq8.TruncateMrlAndNormalize(vec, Dimensions);
    }

    private static void FlushAsciiToken(StringBuilder sb, float[] vec)
    {
        if (sb.Length == 0)
            return;
        if (sb.Length >= 2)
        {
            var tok = sb.ToString();
            AddFeature(vec, tok, 0.85f);
            if (tok.Length >= 4)
            {
                for (var i = 0; i <= tok.Length - 3; i++)
                    AddFeature(vec, tok.Substring(i, 3), 0.25f);
            }
        }
        sb.Clear();
    }

    private static void AddFeature(float[] vec, string feature, float weight)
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
    }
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
        }

        _db.UpsertMemoryVectorsBatch(records);
        return true;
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

        var records = new List<MemoryVectorRecord>(active.Count * 2);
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
            records.Add(new MemoryVectorRecord(
                item.Id,
                LocalSemanticHashEmbedder.FallbackModelId,
                fbVec.Length,
                "sq8",
                fbScale,
                fbBlob));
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
                    records.Add(new MemoryVectorRecord(
                        validItems[i + j].Id,
                        _embeddingProvider.ModelId,
                        truncated.Length,
                        "sq8",
                        scale,
                        blob));
                }
            }
        }

        _db.UpsertMemoryVectorsBatch(records);
        return validItems.Count;
    }

    /// <summary>
    /// Searches embedded vectors in SQLite using SIMD SQ8 cosine similarity.
    /// Prefers neural Qwen3-Embedding-0.6B vectors when online &amp; indexed, falling back smoothly
    /// to local-semantic-hash-v1 vectors when offline.
    /// </summary>
    public async Task<(List<(string MemoryId, double Score)> Hits, string ModelUsed)> SearchVectorsAsync(
        string query,
        int topK = 15,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (new List<(string, double)>(), "none");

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
                    var hits = RankVectors(qNorm, neuralVectors, topK, minScore: 0.12);
                    return (hits, _embeddingProvider.ModelId);
                }
            }
        }

        // 2. Offline / fallback deterministic semantic hash vector search
        var fallbackVectors = _db.ListMemoryVectors(LocalSemanticHashEmbedder.FallbackModelId);
        if (fallbackVectors.Count == 0)
        {
            // Lazy-index existing active memories into local hash vectors once so vector search is immediately live
            await ReindexFallbackOnlyAsync().ConfigureAwait(false);
            fallbackVectors = _db.ListMemoryVectors(LocalSemanticHashEmbedder.FallbackModelId);
        }

        if (fallbackVectors.Count == 0)
            return (new List<(string, double)>(), LocalSemanticHashEmbedder.FallbackModelId);

        var qFallback = LocalSemanticHashEmbedder.Embed(query);
        var fallbackHits = RankVectors(qFallback, fallbackVectors, topK, minScore: 0.08);
        return (fallbackHits, LocalSemanticHashEmbedder.FallbackModelId);
    }

    private Task ReindexFallbackOnlyAsync()
    {
        var active = _db.ListMemoryItems(statusFilter: "active")
            .Where(m => MemorySensitivityHelper.Parse(m.SensitivityTier) != MemorySensitivityTier.L3_VaultSecret)
            .ToList();

        var records = new List<MemoryVectorRecord>(active.Count);
        foreach (var item in active)
        {
            var text = BuildEmbeddableText(item);
            if (string.IsNullOrWhiteSpace(text))
                continue;
            var vec = LocalSemanticHashEmbedder.Embed(text);
            var (blob, scale) = VectorMathSq8.QuantizeSq8(vec);
            records.Add(new MemoryVectorRecord(
                item.Id,
                LocalSemanticHashEmbedder.FallbackModelId,
                vec.Length,
                "sq8",
                scale,
                blob));
        }

        _db.UpsertMemoryVectorsBatch(records);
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
