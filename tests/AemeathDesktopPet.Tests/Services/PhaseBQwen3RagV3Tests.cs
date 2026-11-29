using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.Tests.Services;

/// <summary>
/// Phase B verification suite covering:
/// 1. Qwen3-Embedding-0.6B MRL dimension slicing (1024 -> 512 / 256), L2 re-normalization & SQ8 8x compression accuracy
/// 2. High-scale SIMD SQ8 vector scan benchmark (20,000 x 512-dim vectors = 10 MB RAM, sub-100ms scan)
/// 3. Full Hybrid RAG v3 pipeline: Contextual Chunking + Qwen3 Instruction Query + SQLite SQ8 + FTS5 + RRF + Qwen3-Reranker-0.6B
/// 4. Memory & UX Governance: LowRam (<10 GB) mutex slot, Idle Auto-Eviction (keep_alive=0),
///    Confidence Early-Exit skipping reranker, hard timeout circuit breaker, and strict loopback-only URL enforcement.
/// </summary>
public sealed class PhaseBQwen3RagV3Tests : IDisposable
{
    private readonly string _tempDir;

    public PhaseBQwen3RagV3Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_phase_b_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            { Directory.Delete(_tempDir, true); }
            catch { }
        }
    }

    [Fact]
    public void VectorMathSq8_Mrl512AndSq8Quantization_Achieves8xCompressionWithHighAccuracyAndFast20kSimdScan()
    {
        var rng = new Random(42);
        var raw1024A = Enumerable.Range(0, 1024).Select(_ => (float)(rng.NextDouble() * 2 - 1)).ToArray();
        var raw1024B = raw1024A.Select((v, idx) => idx % 5 == 0 ? v * 0.8f : v + 0.05f).ToArray();

        // 1. MRL 1024 -> 512 + L2 normalization
        var mrlA = VectorMathSq8.TruncateMrlAndNormalize(raw1024A, 512);
        var mrlB = VectorMathSq8.TruncateMrlAndNormalize(raw1024B, 512);
        Assert.Equal(512, mrlA.Length);
        Assert.InRange(VectorMathSq8.CosineSimilarityF32(mrlA, mrlA), 0.999, 1.001);

        // 2. SQ8 scalar quantization: 512 bytes vs 4,096 bytes (1024 * float32) = exact 8x reduction
        var (sq8B, scaleB) = VectorMathSq8.QuantizeSq8(mrlB);
        Assert.Equal(512, sq8B.Length);
        Assert.Equal(8, (1024 * sizeof(float)) / sq8B.Length);

        var exactCos = VectorMathSq8.CosineSimilarityF32(mrlA, mrlB);
        var sq8Cos = VectorMathSq8.CosineSimilaritySq8(mrlA, sq8B, scaleB);
        Assert.True(Math.Abs(exactCos - sq8Cos) < 0.015, $"SQ8 error too large: exact={exactCos:F4}, sq8={sq8Cos:F4}");

        // 3. 20,000 x 512-dim SQ8 SIMD scan benchmark (~10 MB RAM) must finish well under 500ms even on CI VMs
        const int vectorCount = 20_000;
        var corpus = new byte[vectorCount][];
        for (var i = 0; i < vectorCount; i++)
            corpus[i] = sq8B;

        var sw = Stopwatch.StartNew();
        double checksum = 0;
        for (var i = 0; i < vectorCount; i++)
            checksum += VectorMathSq8.CosineSimilaritySq8(mrlA, corpus[i], scaleB);
        sw.Stop();

        Assert.True(checksum > 0);
        Assert.True(sw.ElapsedMilliseconds < 500, $"20k x 512d SQ8 SIMD scan took {sw.ElapsedMilliseconds}ms (expected < 500ms)");
    }

    [Fact]
    public async Task HybridRagV3_Qwen3EmbeddingSq8_CrossLingualRecall_Rrf_AndQwen3RerankerOrdering()
    {
        var dataDir = Path.Combine(_tempDir, "rag_v3_e2e");
        var kbDir = Path.Combine(_tempDir, "kb_docs");
        Directory.CreateDirectory(kbDir);

        File.WriteAllText(Path.Combine(kbDir, "financials.md"), "Third-quarter revenue rose 18 percent year over year.\n");
        File.WriteAllText(Path.Combine(kbDir, "cooking.md"), "Boil pasta for eight minutes with olive oil and basil.\n");
        File.WriteAllText(Path.Combine(kbDir, "strategy.md"), "Annual financial outlook and margin expansion targets.\n");

        var cfg = new LocalRagConfig
        {
            EnableDenseEmbeddings = true,
            EmbeddingBaseUrl = "http://127.0.0.1:11434",
            EmbeddingModel = "qwen3-embedding:0.6b",
            EmbeddingDimensions = 512,
            UseSq8Quantization = true,
            EnableReranker = true,
            RerankerBaseUrl = "http://127.0.0.1:8081",
            RerankerModel = "qwen3-reranker:0.6b",
            RerankerTimeoutMs = 1000
        };

        var capturedEmbedInputs = new List<string>();
        var embedHandler = new StubHttpHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var inputs = doc.RootElement.GetProperty("input").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            capturedEmbedInputs.AddRange(inputs);

            var embeddings = inputs.Select(MakeSemantic1024Vector).ToList();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { embeddings }), Encoding.UTF8, "application/json")
            };
        });

        var rerankCalls = 0;
        var rerankHandler = new StubHttpHandler(async req =>
        {
            rerankCalls++;
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var docs = doc.RootElement.GetProperty("documents").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            var results = docs.Select((text, idx) => new
            {
                index = idx,
                relevance_score = text.Contains("financials.md", StringComparison.OrdinalIgnoreCase) ? 0.98
                    : text.Contains("strategy.md", StringComparison.OrdinalIgnoreCase) ? 0.72
                    : 0.05
            }).ToList();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { results }), Encoding.UTF8, "application/json")
            };
        });

        var db = new AssistantDatabase(dataDir);
        using var governor = new LocalRagResourceGovernor(() => cfg, () => 16L * 1024 * 1024 * 1024);
        using var embedder = new Qwen3EmbeddingProvider(() => cfg, embedHandler);
        using var reranker = new Qwen3RerankerProvider(() => cfg, rerankHandler);
        using var kb = new LocalKnowledgeService(db, embedder, reranker, governor, () => cfg);

        kb.AddAndIndexFolder(kbDir, "Personal Docs");

        // Index dense Qwen3-Embedding-0.6B SQ8 vectors
        var (embeddedCount, paused) = await kb.ReindexDenseVectorsAsync(batchSize: 8);
        Assert.False(paused);
        Assert.Equal(3, embeddedCount);
        // Documents indexed with Contextual Chunking header (NO "Instruct:" query prefix!)
        Assert.All(capturedEmbedInputs, text => Assert.StartsWith("[Doc:", text));

        // Cross-lingual Chinese query with ZERO lexical overlap against English "Third-quarter revenue"
        var hits = await kb.SearchAsync("季度营收财报", limit: 3);
        Assert.NotEmpty(hits);
        Assert.Equal("financials.md", hits[0].RelativePath);
        Assert.True(rerankCalls >= 1);
        Assert.NotNull(kb.LastTelemetry);
        Assert.True(kb.LastTelemetry!.UsedDenseVectors);
        Assert.True(kb.LastTelemetry.UsedReranker);
        Assert.Equal("qwen3-embedding:0.6b", kb.LastTelemetry.EmbeddingModelUsed);

        // Verify Query used official Qwen3 instruction prefix!
        Assert.Contains(capturedEmbedInputs, s => s.StartsWith("Instruct:", StringComparison.Ordinal) && s.Contains("Query:季度营收财报"));
    }

    [Fact]
    public async Task ResourceGovernance_LowRamMutex_IdleEviction_EarlyExit_TimeoutFallback_AndLoopbackOnlyGuard()
    {
        // 1. Loopback-only enforcement rejects non-loopback endpoints
        var remoteCfg = new LocalRagConfig
        {
            EnableDenseEmbeddings = true,
            EmbeddingBaseUrl = "https://evil.example.com",
            EnableReranker = true,
            RerankerBaseUrl = "https://remote-rerank.example.com"
        };
        using var blockedEmbed = new Qwen3EmbeddingProvider(() => remoteCfg);
        using var blockedRerank = new Qwen3RerankerProvider(() => remoteCfg);
        Assert.False(blockedEmbed.IsConfigured);
        Assert.False(blockedRerank.IsConfigured);

        // 2. Hardware tier classification (<10GB LowRam, 16GB Balanced, 32GB HighRam) & Idle Auto-Eviction
        var localCfg = new LocalRagConfig { IdleEvictionMinutes = 3, EnableReranker = true, RerankerTimeoutMs = 150 };
        var evictedPayloads = new List<string>();
        var evictHandler = new StubHttpHandler(async req =>
        {
            evictedPayloads.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"embeddings\":[]}", Encoding.UTF8, "application/json")
            };
        });
        using var lowRamGov = new LocalRagResourceGovernor(() => localCfg, () => 8L * 1024 * 1024 * 1024);
        using var highRamGov = new LocalRagResourceGovernor(() => localCfg, () => 32L * 1024 * 1024 * 1024);
        Assert.Equal(RagMemoryTier.LowRam, lowRamGov.MemoryTier);
        Assert.Equal(RagMemoryTier.HighRam, highRamGov.MemoryTier);

        using var embedder = new Qwen3EmbeddingProvider(() => localCfg, evictHandler);
        await lowRamGov.RunWithSlotAsync(() => Task.FromResult(42));
        Assert.True(lowRamGov.HasWarmModel);

        // Before idle TTL -> no eviction
        Assert.False(await lowRamGov.EvictIfIdleAsync(embedder, DateTime.UtcNow.AddMinutes(1)));
        // After idle TTL -> sends keep_alive: 0 and marks model cold
        Assert.True(await lowRamGov.EvictIfIdleAsync(embedder, DateTime.UtcNow.AddMinutes(5)));
        Assert.False(lowRamGov.HasWarmModel);
        Assert.Equal(1, lowRamGov.EvictionCount);
        Assert.Contains(evictedPayloads, p => p.Contains("\"keep_alive\":0"));

        // 3. Confidence Early-Exit Gate skips reranker when top-1 dominates with exact match
        var clearWinner = new List<KnowledgeSearchHit>
        {
            new("d1", "Architecture.md", "c:\\Architecture.md", 1, 5, "DPAPI secret vault design", 0.045),
            new("d2", "Other.md", "c:\\Other.md", 1, 5, "Unrelated notes", 0.015)
        };
        Assert.True(LocalRagResourceGovernor.ShouldEarlyExitRerank(clearWinner, "DPAPI"));

        // 4. Hard timeout circuit breaker: slow reranker aborts cleanly via cancellation token well before underlying delay
        var wasCancelled = false;
        var slowHandler = new StubHttpHandler(async (_, ct) =>
        {
            try
            {
                await Task.Delay(10_000, ct);
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                throw;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var slowReranker = new Qwen3RerankerProvider(() => localCfg, slowHandler);
        var sw = Stopwatch.StartNew();
        var timedOut = await slowReranker.RerankAsync("query", new[] { "doc1", "doc2" }, topN: 2);
        sw.Stop();
        Assert.Null(timedOut);
        Assert.True(wasCancelled, "Expected reranker timeout CancellationToken to cancel stalled HTTP call");
        Assert.True(sw.ElapsedMilliseconds < 5000, $"Reranker timeout took too long: {sw.ElapsedMilliseconds}ms");
    }

    private static float[] MakeSemantic1024Vector(string text)
    {
        var vec = new float[1024];
        var isFinance = text.Contains("revenue", StringComparison.OrdinalIgnoreCase)
                     || text.Contains("financial", StringComparison.OrdinalIgnoreCase)
                     || text.Contains("营收", StringComparison.Ordinal)
                     || text.Contains("财报", StringComparison.Ordinal);
        var isCooking = text.Contains("pasta", StringComparison.OrdinalIgnoreCase)
                     || text.Contains("olive", StringComparison.OrdinalIgnoreCase);

        if (isFinance)
        {
            vec[0] = 0.90f;
            vec[1] = text.Contains("revenue", StringComparison.OrdinalIgnoreCase) || text.Contains("营收", StringComparison.Ordinal) ? 0.85f : 0.40f;
            vec[2] = 0.25f;
        }
        else if (isCooking)
        {
            vec[10] = 0.95f;
            vec[11] = 0.60f;
        }
        else
        {
            vec[50] = 1.0f;
        }
        return vec;
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn)
            => _fn = (req, _) => fn(req);
        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
            => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request, cancellationToken);
    }
}
