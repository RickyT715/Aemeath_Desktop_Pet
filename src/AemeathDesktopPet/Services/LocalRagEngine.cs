using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public enum RagMemoryTier
{
    LowRam,      // < 10 GB: strict mutual exclusion between embedding & reranker
    Balanced,    // 10 - 20 GB: Q4_K_M models + 3-5 min idle auto-eviction
    HighRam      // >= 20 GB: warm residency + full reranker budget
}

public sealed record RagRetrievalTelemetry(
    int TotalMs,
    string EmbeddingModelUsed,
    bool UsedDenseVectors,
    bool UsedReranker,
    bool EarlyExitSkippedRerank,
    RagMemoryTier MemoryTier,
    int CandidateCount,
    int ReturnedCount)
{
    public string SummaryLabel =>
        $"{(UsedDenseVectors ? EmbeddingModelUsed : "FTS5+Trigram")} + RRF" +
        (UsedReranker ? " + Rerank" : EarlyExitSkippedRerank ? " (early-exit)" : "") +
        $" · {TotalMs} ms · {MemoryTier}";
}

public interface ILocalEmbeddingProvider
{
    string ModelId { get; }
    int TargetDimensions { get; }
    bool IsConfigured { get; }

    Task<float[]?> EmbedQueryAsync(string query, CancellationToken ct = default);
    Task<List<float[]>?> EmbedDocumentsBatchAsync(IReadOnlyList<string> documents, CancellationToken ct = default);
    Task EvictAsync(CancellationToken ct = default);
}

public interface ILocalRerankerProvider
{
    string ModelId { get; }
    bool IsConfigured { get; }

    Task<List<(int Index, double Score)>?> RerankAsync(
        string query,
        IReadOnlyList<string> documents,
        int topN,
        CancellationToken ct = default);
}

/// <summary>
/// Pure .NET SIMD-accelerated MRL truncation, L2 normalization, and SQ8 int8 scalar quantization.
/// Reduces 1024-dim float32 (4,096 bytes/chunk) down to 512-dim SQ8 (512 bytes/chunk) — 8x RAM & disk savings.
/// </summary>
public static class VectorMathSq8
{
    public static float[] TruncateMrlAndNormalize(ReadOnlySpan<float> raw, int targetDimensions)
    {
        if (raw.Length == 0)
            return Array.Empty<float>();

        var dim = targetDimensions > 0 ? Math.Min(raw.Length, targetDimensions) : raw.Length;
        var vec = new float[dim];
        raw[..dim].CopyTo(vec);

        double sumSq = 0;
        var i = 0;
        var simdWidth = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && dim >= simdWidth)
        {
            var acc = Vector<float>.Zero;
            for (; i <= dim - simdWidth; i += simdWidth)
            {
                var v = new Vector<float>(vec, i);
                acc += v * v;
            }
            sumSq = Vector.Sum(acc);
        }
        for (; i < dim; i++)
            sumSq += vec[i] * (double)vec[i];

        var norm = (float)Math.Sqrt(sumSq);
        if (norm > 1e-8f)
        {
            var inv = 1f / norm;
            for (var k = 0; k < dim; k++)
                vec[k] *= inv;
        }
        return vec;
    }

    public static (byte[] QuantizedBlob, float Scale) QuantizeSq8(ReadOnlySpan<float> normalized)
    {
        if (normalized.Length == 0)
            return (Array.Empty<byte>(), 1f);

        float maxAbs = 0f;
        for (var i = 0; i < normalized.Length; i++)
        {
            var a = MathF.Abs(normalized[i]);
            if (a > maxAbs)
                maxAbs = a;
        }

        if (maxAbs < 1e-8f)
            return (new byte[normalized.Length], 1f);

        var scale = maxAbs / 127f;
        var invScale = 127f / maxAbs;
        var blob = new byte[normalized.Length];
        for (var i = 0; i < normalized.Length; i++)
        {
            var q = (sbyte)Math.Clamp((int)MathF.Round(normalized[i] * invScale), -127, 127);
            blob[i] = unchecked((byte)q);
        }
        return (blob, scale);
    }

    public static double CosineSimilaritySq8(ReadOnlySpan<float> queryNormalized, ReadOnlySpan<byte> docSq8Blob, float docScale)
    {
        var len = Math.Min(queryNormalized.Length, docSq8Blob.Length);
        if (len == 0 || docScale <= 0f)
            return 0;

        float dot = 0f;
        var i = 0;
        var simdWidth = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= simdWidth)
        {
            Span<float> tmp = stackalloc float[simdWidth];
            var acc = Vector<float>.Zero;
            for (; i <= len - simdWidth; i += simdWidth)
            {
                for (var j = 0; j < simdWidth; j++)
                    tmp[j] = unchecked((sbyte)docSq8Blob[i + j]);
                var qv = new Vector<float>(queryNormalized.Slice(i, simdWidth));
                var dv = new Vector<float>(tmp);
                acc += qv * dv;
            }
            dot = Vector.Sum(acc);
        }

        for (; i < len; i++)
            dot += queryNormalized[i] * unchecked((sbyte)docSq8Blob[i]);

        return dot * docScale;
    }

    public static double CosineSimilarityF32(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var len = Math.Min(a.Length, b.Length);
        if (len == 0)
            return 0;

        float dot = 0f;
        var i = 0;
        var simdWidth = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= simdWidth)
        {
            var acc = Vector<float>.Zero;
            for (; i <= len - simdWidth; i += simdWidth)
            {
                var va = new Vector<float>(a.Slice(i, simdWidth));
                var vb = new Vector<float>(b.Slice(i, simdWidth));
                acc += va * vb;
            }
            dot = Vector.Sum(acc);
        }
        for (; i < len; i++)
            dot += a[i] * b[i];
        return dot;
    }
}

/// <summary>
/// Hardware-aware memory & latency governor for local Qwen3-Embedding-0.6B + Qwen3-Reranker-0.6B.
/// Enforces:
/// 1. LowRam (<10 GB) mutual exclusion between embedding & reranker models
/// 2. Idle auto-eviction (default 4 min) so idle desktop pet memory returns to <100 MB
/// 3. Confidence early-exit skipping reranker when RRF top-1 margin is already decisive.
/// </summary>
public sealed class LocalRagResourceGovernor : IDisposable
{
    private readonly Func<LocalRagConfig> _getConfig;
    private readonly Func<long> _getTotalRamBytes;
    private readonly SemaphoreSlim _exclusiveModelSlot = new(1, 1);
    private DateTime _lastModelActivityUtc = DateTime.MinValue;
    private bool _hasWarmModel;
    private bool _disposed;

    public RagMemoryTier MemoryTier
    {
        get
        {
            var gb = _getTotalRamBytes() / (1024.0 * 1024.0 * 1024.0);
            if (gb < 10.0)
                return RagMemoryTier.LowRam;
            if (gb < 20.0)
                return RagMemoryTier.Balanced;
            return RagMemoryTier.HighRam;
        }
    }

    public bool HasWarmModel => _hasWarmModel;
    public int EvictionCount { get; private set; }

    public LocalRagResourceGovernor(
        Func<LocalRagConfig> getConfig,
        Func<long>? getTotalRamBytes = null)
    {
        _getConfig = getConfig;
        _getTotalRamBytes = getTotalRamBytes ?? (() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
    }

    public async Task<T> RunWithSlotAsync<T>(Func<Task<T>> operation, CancellationToken ct = default)
    {
        var enforceMutex = MemoryTier == RagMemoryTier.LowRam;
        if (enforceMutex)
            await _exclusiveModelSlot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _lastModelActivityUtc = DateTime.UtcNow;
            _hasWarmModel = true;
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            if (enforceMutex)
                _exclusiveModelSlot.Release();
        }
    }

    /// <summary>
    /// Confidence early-exit gate: skips heavy reranker inference when RRF top-1 hit already
    /// dominates or directly matches the exact query phrase, delivering <30ms responses.
    /// </summary>
    public static bool ShouldEarlyExitRerank(IReadOnlyList<KnowledgeSearchHit> rrfHits, string query)
    {
        if (rrfHits.Count <= 1)
            return true;

        var top1 = rrfHits[0];
        var top2 = rrfHits[1];
        if (top2.Score > 0 && top1.Score >= top2.Score * 1.45)
        {
            var q = (query ?? "").Trim();
            if (q.Length >= 3 &&
                (top1.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 top1.Snippet.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<bool> EvictIfIdleAsync(
        ILocalEmbeddingProvider? embedder,
        DateTime nowUtc,
        CancellationToken ct = default)
    {
        if (!_hasWarmModel || embedder == null)
            return false;

        var cfg = _getConfig();
        var idleMins = Math.Clamp(cfg.IdleEvictionMinutes, 1, 60);
        if (MemoryTier == RagMemoryTier.HighRam)
            idleMins = Math.Max(idleMins, 10);

        if ((nowUtc - _lastModelActivityUtc).TotalMinutes < idleMins)
            return false;

        await embedder.EvictAsync(ct).ConfigureAwait(false);
        _hasWarmModel = false;
        EvictionCount++;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _exclusiveModelSlot.Dispose();
    }
}

/// <summary>
/// Loopback-only Qwen3-Embedding-0.6B client supporting both Ollama (/api/embed) and
/// llama-server/OpenAI-compatible (/v1/embeddings) endpoints with official Qwen3 query
/// instruction formatting, MRL dimension slicing (512/256), and idle keep_alive=0 eviction.
/// </summary>
public sealed class Qwen3EmbeddingProvider : ILocalEmbeddingProvider, IDisposable
{
    public const string DefaultQueryInstruction =
        "Given a search query, retrieve relevant personal notes, documents, or memories";

    private readonly Func<LocalRagConfig> _getConfig;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private bool _disposed;

    public string ModelId => string.IsNullOrWhiteSpace(_getConfig().EmbeddingModel)
        ? "qwen3-embedding:0.6b"
        : _getConfig().EmbeddingModel.Trim();

    public int TargetDimensions => Math.Clamp(_getConfig().EmbeddingDimensions, 64, 1024);

    public bool IsConfigured
    {
        get
        {
            var cfg = _getConfig();
            return cfg.EnableDenseEmbeddings
                   && OllamaChatService.IsLoopbackEndpoint(cfg.EmbeddingBaseUrl)
                   && !string.IsNullOrWhiteSpace(cfg.EmbeddingModel);
        }
    }

    public Qwen3EmbeddingProvider(Func<LocalRagConfig> getConfig, HttpMessageHandler? httpHandler = null)
    {
        _getConfig = getConfig;
        _ownsHttp = httpHandler == null;
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) }
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };
    }

    public static string FormatQwen3Query(string query, string instruction = DefaultQueryInstruction)
        => $"Instruct: {instruction}\nQuery:{(query ?? "").Trim()}";

    public async Task<float[]?> EmbedQueryAsync(string query, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(query))
            return null;

        var formatted = ModelId.Contains("qwen3", StringComparison.OrdinalIgnoreCase)
            ? FormatQwen3Query(query)
            : query.Trim();

        var batch = await EmbedDocumentsBatchAsync(new[] { formatted }, ct).ConfigureAwait(false);
        return batch is { Count: > 0 } ? batch[0] : null;
    }

    public async Task<List<float[]>?> EmbedDocumentsBatchAsync(IReadOnlyList<string> documents, CancellationToken ct = default)
    {
        if (!IsConfigured || documents.Count == 0)
            return null;

        var cfg = _getConfig();
        var baseUrl = cfg.EmbeddingBaseUrl.Trim().TrimEnd('/');
        if (!OllamaChatService.IsLoopbackEndpoint(baseUrl))
            return null;

        var keepAlive = $"{Math.Clamp(cfg.IdleEvictionMinutes, 1, 60)}m";
        var useOpenAiPath = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase);

        try
        {
            var endpoint = useOpenAiPath ? $"{baseUrl}/embeddings" : $"{baseUrl}/api/embed";
            var payload = useOpenAiPath
                ? (object)new { model = ModelId, input = documents }
                : new { model = ModelId, input = documents, keep_alive = keepAlive };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

            // Fallback from Ollama /api/embed to llama-server /v1/embeddings on 404
            if (!useOpenAiPath && (int)resp.StatusCode == 404)
            {
                using var req2 = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/embeddings")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { model = ModelId, input = documents }),
                        Encoding.UTF8,
                        "application/json")
                };
                using var resp2 = await _http.SendAsync(req2, ct).ConfigureAwait(false);
                if (!resp2.IsSuccessStatusCode)
                    return null;
                return ParseEmbeddingsResponse(await resp2.Content.ReadAsStringAsync(ct).ConfigureAwait(false), TargetDimensions);
            }

            if (!resp.IsSuccessStatusCode)
                return null;

            return ParseEmbeddingsResponse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), TargetDimensions);
        }
        catch
        {
            return null;
        }
    }

    public async Task EvictAsync(CancellationToken ct = default)
    {
        var cfg = _getConfig();
        var baseUrl = (cfg.EmbeddingBaseUrl ?? "").Trim().TrimEnd('/');
        if (!OllamaChatService.IsLoopbackEndpoint(baseUrl) || baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/embed")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { model = ModelId, input = "", keep_alive = 0 }),
                    Encoding.UTF8,
                    "application/json")
            };
            using var _ = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort model eviction
        }
    }

    internal static List<float[]>? ParseEmbeddingsResponse(string json, int targetDimensions)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var results = new List<float[]>();

        // Format 1: Ollama `/api/embed` -> { "embeddings": [[...], [...]] }
        if (root.TryGetProperty("embeddings", out var embs) && embs.ValueKind == JsonValueKind.Array)
        {
            foreach (var arr in embs.EnumerateArray())
            {
                var raw = ReadFloatArray(arr);
                results.Add(VectorMathSq8.TruncateMrlAndNormalize(raw, targetDimensions));
            }
            return results;
        }

        // Format 2: OpenAI / llama-server `/v1/embeddings` -> { "data": [{ "embedding": [...] }] }
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("embedding", out var emb))
                {
                    var raw = ReadFloatArray(emb);
                    results.Add(VectorMathSq8.TruncateMrlAndNormalize(raw, targetDimensions));
                }
            }
            return results;
        }

        return null;
    }

    private static float[] ReadFloatArray(JsonElement arr)
    {
        var list = new float[arr.GetArrayLength()];
        var i = 0;
        foreach (var el in arr.EnumerateArray())
            list[i++] = el.GetSingle();
        return list;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttp)
            _http.Dispose();
    }
}

/// <summary>
/// Loopback-only Qwen3-Reranker-0.6B client targeting llama-server (`--reranking --pooling rank`)
/// or rerankd `/v1/rerank`, enforcing strict per-query latency budgets (default 600ms).
/// </summary>
public sealed class Qwen3RerankerProvider : ILocalRerankerProvider, IDisposable
{
    private readonly Func<LocalRagConfig> _getConfig;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private DateTime _unreachableUntilUtc = DateTime.MinValue;
    private bool _disposed;

    public string ModelId => string.IsNullOrWhiteSpace(_getConfig().RerankerModel)
        ? "qwen3-reranker:0.6b"
        : _getConfig().RerankerModel.Trim();

    public bool IsConfigured
    {
        get
        {
            var cfg = _getConfig();
            return cfg.EnableReranker
                   && OllamaChatService.IsLoopbackEndpoint(cfg.RerankerBaseUrl)
                   && !string.IsNullOrWhiteSpace(cfg.RerankerModel);
        }
    }

    public Qwen3RerankerProvider(Func<LocalRagConfig> getConfig, HttpMessageHandler? httpHandler = null)
    {
        _getConfig = getConfig;
        _ownsHttp = httpHandler == null;
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) }
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<List<(int Index, double Score)>?> RerankAsync(
        string query,
        IReadOnlyList<string> documents,
        int topN,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(query) || documents.Count == 0)
            return null;

        if (DateTime.UtcNow < _unreachableUntilUtc)
            return null;

        var cfg = _getConfig();
        var baseUrl = cfg.RerankerBaseUrl.Trim().TrimEnd('/');
        if (!OllamaChatService.IsLoopbackEndpoint(baseUrl))
            return null;

        var endpoint = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/rerank"
            : $"{baseUrl}/v1/rerank";

        var timeoutMs = Math.Clamp(cfg.RerankerTimeoutMs, 100, 5000);
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(timeoutMs);

        try
        {
            // Bound each candidate length (~1600 chars / ~450 tokens) to keep 0.6B reranker latency predictable
            var boundedDocs = documents
                .Select(d => d.Length > 1600 ? d[..1600] : d)
                .ToArray();

            var payload = new
            {
                model = ModelId,
                query = query.Trim(),
                documents = boundedDocs,
                top_n = Math.Clamp(topN, 1, boundedDocs.Length)
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, budgetCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(budgetCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return null;

            var ranked = new List<(int Index, double Score)>();
            foreach (var item in results.EnumerateArray())
            {
                var idx = item.TryGetProperty("index", out var iEl) ? iEl.GetInt32() : -1;
                var score = item.TryGetProperty("relevance_score", out var sEl)
                    ? sEl.GetDouble()
                    : item.TryGetProperty("score", out var s2) ? s2.GetDouble() : 0.0;
                if (idx >= 0 && idx < documents.Count)
                    ranked.Add((idx, score));
            }
            return ranked.OrderByDescending(r => r.Score).ToList();
        }
        catch (HttpRequestException)
        {
            // Connection refused / offline daemon -> fast-fail for 60s so local search stays <15ms
            _unreachableUntilUtc = DateTime.UtcNow.AddSeconds(60);
            return null;
        }
        catch
        {
            // Strict timeout or cancelled -> gracefully return null so RRF results serve immediately
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttp)
            _http.Dispose();
    }
}
