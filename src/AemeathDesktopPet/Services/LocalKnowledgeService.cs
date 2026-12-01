using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AemeathDesktopPet.Models;
using UglyToad.PdfPig;

namespace AemeathDesktopPet.Services;

public sealed record KnowledgeIndexReport(
    bool Succeeded,
    int IndexedFiles,
    int SkippedUnchanged,
    int RemovedFiles,
    int RedactedSecrets,
    string Message);

/// <summary>
/// Local-first, host-authoritative Hybrid RAG indexing engine backed by SQLite FTS5 + local
/// character/token semantic vectors fused with Reciprocal Rank Fusion (RRF).
/// Supports plain text, code, HTML, PDF (PdfPig), DOCX, PPTX, and XLSX strictly inside
/// allowlisted folders, with debounced FileSystemWatcher live auto-reindexing.
/// </summary>
public sealed partial class LocalKnowledgeService : IDisposable
{
    private const long MaxTextFileSizeBytes = 1024 * 1024; // 1 MB for plain text/code
    private const long MaxBinaryDocSizeBytes = 10 * 1024 * 1024; // 10 MB for PDF/Office docs
    private const int MaxExtractedDocChars = 400_000;
    private const int ChunkLines = 24;
    private const int ChunkOverlap = 4;
    private const int VectorDimensions = 128;
    private const string LocalVectorModel = "local-trigram-128";

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".cs", ".py", ".json", ".yaml", ".yml", ".xml", ".csv", ".log",
        ".toml", ".ini", ".html", ".htm", ".ts", ".js", ".rst", ".sql",
        ".pdf", ".docx", ".pptx", ".xlsx"
    };

    private static readonly HashSet<string> BinaryDocExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".pptx", ".xlsx"
    };

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".venv", "venv", "node_modules", "bin", "obj", "__pycache__", "TestResults", ".mypy_cache", ".pytest_cache"
    };

    private readonly AssistantDatabase _db;
    private readonly ILocalEmbeddingProvider? _embedder;
    private readonly ILocalRerankerProvider? _reranker;
    private readonly LocalRagResourceGovernor? _governor;
    private readonly Func<LocalRagConfig> _getRagConfig;
    private readonly Engine.EnvironmentDetector? _environment;
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounceTimers = new(StringComparer.Ordinal);
    private bool _liveWatchingEnabled;
    private bool _disposed;

    public RagRetrievalTelemetry? LastTelemetry { get; private set; }
    public event Action? KnowledgeChanged;

    public LocalKnowledgeService(
        AssistantDatabase db,
        ILocalEmbeddingProvider? embedder = null,
        ILocalRerankerProvider? reranker = null,
        LocalRagResourceGovernor? governor = null,
        Func<LocalRagConfig>? getRagConfig = null,
        Engine.EnvironmentDetector? environment = null)
    {
        _db = db;
        _embedder = embedder;
        _reranker = reranker;
        _governor = governor;
        _getRagConfig = getRagConfig ?? (() => new LocalRagConfig());
        _environment = environment;
    }

    public List<KnowledgeRootRecord> ListRoots() => _db.ListKnowledgeRoots();
    public int GetTotalDocumentCount() => _db.GetTotalKnowledgeDocumentCount();

    public void EnableLiveWatching()
    {
        if (_disposed)
            return;
        _liveWatchingEnabled = true;
        SyncWatchers();
    }

    public KnowledgeIndexReport AddAndIndexFolder(string folderPath, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return new KnowledgeIndexReport(false, 0, 0, 0, 0, "Folder path cannot be empty.");

        var normalized = NormalizeSafeFolderPath(folderPath);
        if (normalized == null)
        {
            _db.AppendAudit("knowledge", "add_folder", "blocked", $"Rejected unsafe or missing folder: {folderPath}");
            return new KnowledgeIndexReport(false, 0, 0, 0, 0,
                "Blocked: folder must exist locally and cannot be a system root, symlink, or network share.");
        }

        var existing = _db.ListKnowledgeRoots()
            .FirstOrDefault(r => string.Equals(r.FolderPath, normalized, StringComparison.OrdinalIgnoreCase));

        var root = existing ?? new KnowledgeRootRecord
        {
            FolderPath = normalized,
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? Path.GetFileName(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : displayName.Trim()
        };

        _db.UpsertKnowledgeRoot(root);
        var report = ReindexRoot(root);
        if (_liveWatchingEnabled)
            SyncWatchers();
        return report;
    }

    public KnowledgeIndexReport ReindexAll()
    {
        var roots = _db.ListKnowledgeRoots();
        var indexed = 0;
        var skipped = 0;
        var removed = 0;
        var redacted = 0;

        foreach (var root in roots)
        {
            var r = ReindexRoot(root);
            indexed += r.IndexedFiles;
            skipped += r.SkippedUnchanged;
            removed += r.RemovedFiles;
            redacted += r.RedactedSecrets;
        }

        return new KnowledgeIndexReport(
            true,
            indexed,
            skipped,
            removed,
            redacted,
            $"Synced {roots.Count} knowledge folder(s): +{indexed} updated, {skipped} unchanged, -{removed} removed.");
    }

    public bool RemoveFolder(string rootId)
    {
        var ok = _db.RemoveKnowledgeRoot(rootId);
        if (ok)
        {
            RemoveWatcher(rootId);
            _db.AppendAudit("knowledge", "remove_folder", "completed", rootId);
            KnowledgeChanged?.Invoke();
        }
        return ok;
    }

    /// <summary>
    /// Full Hybrid RAG v3 async retrieval pipeline:
    /// Stage 1: SQLite FTS5 BM25
    /// Stage 2: Qwen3-Embedding-0.6B (MRL-512 + SQ8 SQLite SIMD) with seamless fallback to local-trigram-128
    /// Stage 3: Reciprocal Rank Fusion (RRF, k=60)
    /// Stage 4: Confidence Early-Exit Gate -> Qwen3-Reranker-0.6B (600ms hard budget + LowRam mutex).
    /// </summary>
    public async Task<List<KnowledgeSearchHit>> SearchAsync(
        string query,
        int limit = 6,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<KnowledgeSearchHit>();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var clampedLimit = Math.Clamp(limit, 1, 20);
        var ragCfg = _getRagConfig();
        var candidateDepth = Math.Max(clampedLimit * 3, Math.Clamp(ragCfg.RerankerTopN, 8, 30));

        // Stage 1: SQLite FTS5 BM25 lexical recall
        var lexicalHits = _db.SearchKnowledgeChunks(query, candidateDepth);

        // Stage 2: Dense Qwen3-Embedding-0.6B SQ8 SIMD recall (fallback to local-trigram-128)
        var usedDense = false;
        var modelUsed = LocalVectorModel;
        List<KnowledgeSearchHit> semanticHits;

        if (_embedder is { IsConfigured: true })
        {
            var denseHits = await SearchDenseSq8VectorsAsync(query, candidateDepth, ct).ConfigureAwait(false);
            if (denseHits.Count > 0)
            {
                semanticHits = denseHits;
                usedDense = true;
                modelUsed = _embedder.ModelId;
            }
            else
            {
                semanticHits = SearchSemanticVectors(query, candidateDepth);
            }
        }
        else
        {
            semanticHits = SearchSemanticVectors(query, candidateDepth);
        }

        // Stage 3: Reciprocal Rank Fusion (RRF, k=60)
        var rrfPoolSize = Math.Max(clampedLimit, Math.Clamp(ragCfg.RerankerTopN, 5, 25));
        var rrfCandidates = FuseWithRrf(lexicalHits, semanticHits, rrfPoolSize);

        // Stage 4: Confidence Early-Exit Gate + Qwen3-Reranker-0.6B (bounded latency & RAM slot)
        var usedReranker = false;
        var earlyExitSkipped = false;
        List<KnowledgeSearchHit> finalHits;

        if (_reranker is { IsConfigured: true } && rrfCandidates.Count > 1)
        {
            if (LocalRagResourceGovernor.ShouldEarlyExitRerank(rrfCandidates, query))
            {
                earlyExitSkipped = true;
                finalHits = rrfCandidates.Take(clampedLimit).ToList();
            }
            else
            {
                var docTexts = rrfCandidates
                    .Select(h => BuildContextualChunkText(h.RelativePath, h.StartLine, h.EndLine, h.Snippet))
                    .ToList();

                List<(int Index, double Score)>? reranked = _governor != null
                    ? await _governor.RunWithSlotAsync(
                        () => _reranker.RerankAsync(query, docTexts, clampedLimit, ct),
                        ct).ConfigureAwait(false)
                    : await _reranker.RerankAsync(query, docTexts, clampedLimit, ct).ConfigureAwait(false);

                if (reranked is { Count: > 0 })
                {
                    usedReranker = true;
                    finalHits = reranked
                        .Take(clampedLimit)
                        .Select(r => rrfCandidates[r.Index] with { Score = r.Score })
                        .ToList();
                }
                else
                {
                    finalHits = rrfCandidates.Take(clampedLimit).ToList();
                }
            }
        }
        else
        {
            finalHits = rrfCandidates.Take(clampedLimit).ToList();
        }

        sw.Stop();
        LastTelemetry = new RagRetrievalTelemetry(
            TotalMs: Math.Max(1, (int)sw.ElapsedMilliseconds),
            EmbeddingModelUsed: modelUsed,
            UsedDenseVectors: usedDense,
            UsedReranker: usedReranker,
            EarlyExitSkippedRerank: earlyExitSkipped,
            MemoryTier: _governor?.MemoryTier ?? RagMemoryTier.Balanced,
            CandidateCount: rrfCandidates.Count,
            ReturnedCount: finalHits.Count);

        _db.AppendAudit(
            "knowledge",
            "search",
            "completed",
            $"query='{Truncate(query, 48)}' hits={finalHits.Count} ({LastTelemetry.SummaryLabel})");
        return finalHits;
    }

    /// <summary>
    /// Low-priority, fullscreen-aware background dense vector indexing using Qwen3-Embedding-0.6B
    /// with Contextual Chunking headers, MRL dimension truncation (512), and SQ8 scalar quantization.
    /// </summary>
    public async Task<(int EmbeddedChunks, bool PausedForFullscreen)> ReindexDenseVectorsAsync(
        int batchSize = 16,
        CancellationToken ct = default)
    {
        if (_embedder is not { IsConfigured: true })
            return (0, false);

        var cfg = _getRagConfig();
        if (cfg.PauseIndexingOnFullscreen && _environment?.IsFullscreenAppActive() == true)
            return (0, true);

        var chunks = _db.ListAllKnowledgeChunksWithLinesForReindex(limit: 50000);
        if (chunks.Count == 0)
            return (0, false);

        var embeddedTotal = 0;
        var clampedBatch = Math.Clamp(batchSize, 1, 64);

        for (var offset = 0; offset < chunks.Count; offset += clampedBatch)
        {
            ct.ThrowIfCancellationRequested();
            if (cfg.PauseIndexingOnFullscreen && _environment?.IsFullscreenAppActive() == true)
                return (embeddedTotal, true);

            var slice = chunks.Skip(offset).Take(clampedBatch).ToList();
            var texts = slice.Select(c => BuildContextualChunkText(c.RelativePath, c.StartLine, c.EndLine, c.Content)).ToList();

            var vectors = _governor != null
                ? await _governor.RunWithSlotAsync(() => _embedder.EmbedDocumentsBatchAsync(texts, ct), ct).ConfigureAwait(false)
                : await _embedder.EmbedDocumentsBatchAsync(texts, ct).ConfigureAwait(false);

            if (vectors == null || vectors.Count != slice.Count)
                break;

            var toStore = new List<(string ChunkId, string Model, int Dimensions, string Quantization, double Scale, byte[] Blob)>(slice.Count);
            for (var i = 0; i < slice.Count; i++)
            {
                var vec = vectors[i];
                if (vec.Length == 0)
                    continue;
                if (cfg.UseSq8Quantization)
                {
                    var (sq8Blob, scale) = VectorMathSq8.QuantizeSq8(vec);
                    toStore.Add((slice[i].ChunkId, _embedder.ModelId, vec.Length, "sq8", scale, sq8Blob));
                }
                else
                {
                    var f32Blob = new byte[vec.Length * sizeof(float)];
                    Buffer.BlockCopy(vec, 0, f32Blob, 0, f32Blob.Length);
                    toStore.Add((slice[i].ChunkId, _embedder.ModelId, vec.Length, "f32", 1.0, f32Blob));
                }
            }

            if (toStore.Count > 0)
            {
                _db.UpsertQuantizedChunkVectorsBatch(toStore);
                embeddedTotal += toStore.Count;
            }
        }

        if (embeddedTotal > 0)
        {
            _db.AppendAudit(
                "knowledge",
                "dense_reindex",
                "completed",
                $"model={_embedder.ModelId}, dims={_embedder.TargetDimensions}, sq8={cfg.UseSq8Quantization}, chunks={embeddedTotal}");
        }

        return (embeddedTotal, false);
    }

    public static string BuildContextualChunkText(string relativePath, int startLine, int endLine, string content)
        => $"[Doc: {relativePath} | Lines {startLine}-{endLine}]\n{content}";

    private async Task<List<KnowledgeSearchHit>> SearchDenseSq8VectorsAsync(
        string query,
        int limit,
        CancellationToken ct)
    {
        if (_embedder is not { IsConfigured: true })
            return new List<KnowledgeSearchHit>();

        var stored = _db.ListQuantizedKnowledgeChunkVectors(_embedder.ModelId, maxChunks: 50000);
        if (stored.Count == 0)
            return new List<KnowledgeSearchHit>();

        var queryVec = _governor != null
            ? await _governor.RunWithSlotAsync(() => _embedder.EmbedQueryAsync(query, ct), ct).ConfigureAwait(false)
            : await _embedder.EmbedQueryAsync(query, ct).ConfigureAwait(false);

        if (queryVec == null || queryVec.Length == 0)
            return new List<KnowledgeSearchHit>();

        var scored = new List<KnowledgeSearchHit>(Math.Min(stored.Count, 256));
        foreach (var (chunk, dims, quant, scale, blob) in stored)
        {
            double sim;
            if (string.Equals(quant, "sq8", StringComparison.OrdinalIgnoreCase))
            {
                sim = VectorMathSq8.CosineSimilaritySq8(queryVec, blob, scale);
            }
            else if (blob.Length == dims * sizeof(float))
            {
                var docF32 = new float[dims];
                Buffer.BlockCopy(blob, 0, docF32, 0, blob.Length);
                sim = VectorMathSq8.CosineSimilarityF32(queryVec, docF32);
            }
            else
            {
                continue;
            }

            if (sim >= 0.15)
                scored.Add(chunk with { Score = sim });
        }

        return scored
            .OrderByDescending(h => h.Score)
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// Synchronous Hybrid RAG retrieval combining SQLite FTS5 lexical BM25 hits and local semantic
    /// n-gram/token cosine similarity hits via Reciprocal Rank Fusion (RRF).
    /// </summary>
    public List<KnowledgeSearchHit> Search(string query, int limit = 6)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<KnowledgeSearchHit>();

        var clampedLimit = Math.Clamp(limit, 1, 20);
        var lexicalHits = _db.SearchKnowledgeChunks(query, clampedLimit * 2);

        // Compute hybrid semantic recall when needed (or fuse top lexical + semantic via RRF)
        var semanticHits = SearchSemanticVectors(query, clampedLimit * 2);
        var fused = FuseWithRrf(lexicalHits, semanticHits, clampedLimit);

        _db.AppendAudit("knowledge", "search", "completed", $"query='{Truncate(query, 48)}' hits={fused.Count}");
        return fused;
    }

    private List<KnowledgeSearchHit> SearchSemanticVectors(string query, int limit)
    {
        var queryVec = ComputeLocalSemanticVector(query);
        var hasSignal = queryVec.Any(v => v > 0f);
        if (!hasSignal)
            return new List<KnowledgeSearchHit>();

        var stored = _db.ListKnowledgeChunkVectors(LocalVectorModel, maxChunks: 25000);
        if (stored.Count == 0)
            return new List<KnowledgeSearchHit>();

        var scored = new List<KnowledgeSearchHit>(stored.Count);
        foreach (var (chunk, vec) in stored)
        {
            var sim = VectorMathSq8.CosineSimilarityF32(queryVec, vec);
            if (sim >= 0.16)
            {
                scored.Add(chunk with { Score = sim });
            }
        }

        return scored
            .OrderByDescending(h => h.Score)
            .Take(limit)
            .ToList();
    }

    private static List<KnowledgeSearchHit> FuseWithRrf(
        IReadOnlyList<KnowledgeSearchHit> lexical,
        IReadOnlyList<KnowledgeSearchHit> semantic,
        int limit)
    {
        const double k = 60.0;
        var map = new Dictionary<string, (KnowledgeSearchHit Hit, double RrfScore)>(StringComparer.Ordinal);

        for (var i = 0; i < lexical.Count; i++)
        {
            var hit = lexical[i];
            var key = $"{hit.DocumentId}:{hit.StartLine}:{hit.EndLine}";
            var contrib = 1.25 / (k + i + 1); // Slight weight favoring exact lexical match
            map[key] = (hit, contrib);
        }

        for (var i = 0; i < semantic.Count; i++)
        {
            var hit = semantic[i];
            var key = $"{hit.DocumentId}:{hit.StartLine}:{hit.EndLine}";
            var contrib = 1.0 / (k + i + 1);
            if (map.TryGetValue(key, out var existing))
                map[key] = (existing.Hit, existing.RrfScore + contrib);
            else
                map[key] = (hit, contrib);
        }

        return map.Values
            .OrderByDescending(x => x.RrfScore)
            .Take(limit)
            .Select(x => x.Hit with { Score = x.RrfScore })
            .ToList();
    }

    private KnowledgeIndexReport ReindexRoot(KnowledgeRootRecord root)
    {
        if (!Directory.Exists(root.FolderPath))
        {
            return new KnowledgeIndexReport(false, 0, 0, 0, 0, $"Folder no longer exists: {root.FolderPath}");
        }

        var existingHashes = _db.GetDocumentHashesForRoot(root.Id);
        var validPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingBatch = new List<(string DocId, string RootId, string RelativePath, string FullPath, string ContentHash, int LineCount, IReadOnlyList<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount)> Chunks)>();
        var pendingVectors = new List<(string ChunkId, string Model, float[] Vector)>();

        var indexed = 0;
        var skipped = 0;
        var redactedTotal = 0;

        foreach (var filePath in EnumerateSafeFiles(root.FolderPath))
        {
            var ext = Path.GetExtension(filePath);
            var isBinaryDoc = BinaryDocExtensions.Contains(ext);
            var maxSize = isBinaryDoc ? MaxBinaryDocSizeBytes : MaxTextFileSizeBytes;

            FileInfo fi;
            try
            {
                fi = new FileInfo(filePath);
                if (!fi.Exists || fi.Length == 0 || fi.Length > maxSize)
                    continue;
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
            }
            catch
            {
                continue;
            }

            var rawText = ExtractDocumentText(filePath, ext);
            if (string.IsNullOrWhiteSpace(rawText))
                continue;

            if (rawText.Length > MaxExtractedDocChars)
                rawText = rawText[..MaxExtractedDocChars];

            validPaths.Add(filePath);

            var hash = ComputeSha256(rawText);
            if (existingHashes.TryGetValue(filePath, out var existing) &&
                string.Equals(existing.ContentHash, hash, StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }

            var docId = existing.DocId ?? Guid.NewGuid().ToString("N")[..12];
            var relPath = Path.GetRelativePath(root.FolderPath, filePath).Replace('\\', '/');
            var lines = rawText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var chunks = new List<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount)>();

            var step = Math.Max(1, ChunkLines - ChunkOverlap);
            for (var start = 0; start < lines.Length; start += step)
            {
                var end = Math.Min(lines.Length, start + ChunkLines);
                var slice = string.Join('\n', lines[start..end]).Trim();
                if (string.IsNullOrWhiteSpace(slice))
                    continue;

                var (clean, redCount) = ContextCaptureService.RedactSensitiveText(slice);
                redactedTotal += redCount;
                var chunkId = Guid.NewGuid().ToString("N")[..12];
                chunks.Add((chunkId, start + 1, end, clean, redCount));
                pendingVectors.Add((chunkId, LocalVectorModel, ComputeLocalSemanticVector(clean)));

                if (end >= lines.Length)
                    break;
            }

            pendingBatch.Add((docId, root.Id, relPath, filePath, hash, lines.Length, chunks));
            indexed++;
        }

        // Single atomic WAL transaction for all updated documents + vectors
        if (pendingBatch.Count > 0)
        {
            _db.ReplaceKnowledgeDocumentsBatch(pendingBatch);
            if (pendingVectors.Count > 0)
                _db.UpsertChunkVectorsBatch(pendingVectors);
        }

        // Prune deleted files
        var removed = 0;
        foreach (var (oldPath, (docId, _)) in existingHashes)
        {
            if (!validPaths.Contains(oldPath))
            {
                _db.DeleteKnowledgeDocument(docId);
                removed++;
            }
        }

        root.LastIndexedUtc = DateTime.UtcNow;
        root.DocumentCount = validPaths.Count;
        _db.UpsertKnowledgeRoot(root);

        var msg = $"Indexed '{root.DisplayName}': {indexed} updated, {skipped} unchanged, {removed} removed" +
                  (redactedTotal > 0 ? $" ({redactedTotal} secret(s) redacted)." : ".");
        _db.AppendAudit("knowledge", "index_folder", "completed", msg);
        KnowledgeChanged?.Invoke();
        return new KnowledgeIndexReport(true, indexed, skipped, removed, redactedTotal, msg);
    }

    public static string? ExtractDocumentText(string filePath, string extension)
    {
        try
        {
            switch (extension.ToLowerInvariant())
            {
                case ".pdf":
                    return ExtractPdfText(filePath);
                case ".docx":
                    return ExtractOpenXmlText(filePath, "word/document.xml");
                case ".pptx":
                    return ExtractPptxText(filePath);
                case ".xlsx":
                    return ExtractOpenXmlText(filePath, "xl/sharedStrings.xml");
                case ".html":
                case ".htm":
                    {
                        var html = File.ReadAllText(filePath, Encoding.UTF8);
                        if (html.Contains('\0'))
                            return null;
                        return StripHtml(html);
                    }
                default:
                    {
                        var raw = File.ReadAllText(filePath, Encoding.UTF8);
                        return raw.Contains('\0') ? null : raw;
                    }
            }
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractPdfText(string filePath)
    {
        using var doc = PdfDocument.Open(filePath);
        var sb = new StringBuilder();
        var pageNum = 0;
        foreach (var page in doc.GetPages())
        {
            pageNum++;
            var text = page.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                sb.AppendLine($"[Page {pageNum}]");
                sb.AppendLine(text.Trim());
            }
            if (sb.Length >= MaxExtractedDocChars)
                break;
        }
        return sb.ToString();
    }

    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersFromEntities = 1024,
        MaxCharactersInDocument = MaxExtractedDocChars * 4
    };

    private static string ExtractOpenXmlText(string filePath, string entryPath)
    {
        using var zip = ZipFile.OpenRead(filePath);
        var entry = zip.GetEntry(entryPath);
        if (entry == null || entry.Length > 8 * 1024 * 1024)
            return "";

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, SafeXmlSettings);
        var doc = XDocument.Load(reader);
        var sb = new StringBuilder();
        foreach (var para in doc.Descendants().Where(e => e.Name.LocalName is "p" or "si"))
        {
            var text = string.Concat(para.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
            if (!string.IsNullOrWhiteSpace(text))
                sb.AppendLine(text.Trim());
            if (sb.Length >= MaxExtractedDocChars)
                break;
        }
        return sb.ToString();
    }

    private static string ExtractPptxText(string filePath)
    {
        using var zip = ZipFile.OpenRead(filePath);
        var slides = zip.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();
        var idx = 0;
        foreach (var slide in slides)
        {
            if (slide.Length > 4 * 1024 * 1024)
                continue;
            idx++;
            using var stream = slide.Open();
            using var reader = XmlReader.Create(stream, SafeXmlSettings);
            var doc = XDocument.Load(reader);
            var lines = doc.Descendants()
                .Where(e => e.Name.LocalName == "t" && !string.IsNullOrWhiteSpace(e.Value))
                .Select(e => e.Value.Trim())
                .ToList();
            if (lines.Count > 0)
            {
                sb.AppendLine($"[Slide {idx}]");
                sb.AppendLine(string.Join(" ", lines));
            }
            if (sb.Length >= MaxExtractedDocChars)
                break;
        }
        return sb.ToString();
    }

    private static string StripHtml(string html)
    {
        var noScripts = HtmlScriptStyleRegex().Replace(html, " ");
        var noTags = HtmlTagRegex().Replace(noScripts, "\n");
        var decoded = WebUtility.HtmlDecode(noTags);
        var lines = decoded.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0);
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Deterministic, zero-dependency 128-dim L2-normalized semantic vector using word tokens
    /// plus character 2-grams/3-grams (works natively for English, code identifiers, and Chinese CJK).
    /// </summary>
    public static float[] ComputeLocalSemanticVector(string text)
    {
        var vec = new float[VectorDimensions];
        if (string.IsNullOrWhiteSpace(text))
            return vec;

        var lower = text.ToLowerInvariant();
        var tokens = TokenRegex().Matches(lower);
        foreach (Match m in tokens)
        {
            var tok = m.Value;
            AddHashedFeature(vec, $"w:{tok}", 2.0f);
            if (tok.Length >= 3)
            {
                for (var i = 0; i <= tok.Length - 3; i++)
                    AddHashedFeature(vec, $"g:{tok.AsSpan(i, 3)}", 1.0f);
            }
        }

        // Character bigrams for CJK characters so Chinese semantic phrases match robustly
        var cjkChars = new List<char>();
        foreach (var ch in lower)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                cjkChars.Add(ch);
                AddHashedFeature(vec, $"c:{ch}", 1.2f);
            }
            else if (cjkChars.Count > 0)
            {
                EmitCjkBigrams(vec, cjkChars);
                cjkChars.Clear();
            }
        }
        if (cjkChars.Count > 0)
            EmitCjkBigrams(vec, cjkChars);

        // L2 normalize
        double normSq = 0;
        for (var i = 0; i < vec.Length; i++)
            normSq += vec[i] * vec[i];
        if (normSq > 1e-9)
        {
            var invNorm = (float)(1.0 / Math.Sqrt(normSq));
            for (var i = 0; i < vec.Length; i++)
                vec[i] *= invNorm;
        }

        return vec;
    }

    private static void EmitCjkBigrams(float[] vec, List<char> cjk)
    {
        for (var i = 0; i < cjk.Count - 1; i++)
            AddHashedFeature(vec, $"cb:{cjk[i]}{cjk[i + 1]}", 2.2f);
    }

    private static void AddHashedFeature(float[] vec, string feature, float weight)
    {
        // FNV-1a 32-bit hash (deterministic across processes & .NET versions)
        uint hash = 2166136261u;
        foreach (var ch in feature)
        {
            hash ^= ch;
            hash *= 16777619u;
        }
        var bucket = (int)(hash % (uint)vec.Length);
        var sign = ((hash >> 31) == 0) ? 1.0f : -1.0f;
        vec[bucket] += sign * weight;
    }

    private void SyncWatchers()
    {
        if (_disposed)
            return;

        var roots = _db.ListKnowledgeRoots();
        var activeIds = new HashSet<string>(roots.Select(r => r.Id), StringComparer.Ordinal);
        foreach (var existingId in _watchers.Keys.ToList())
        {
            if (!activeIds.Contains(existingId))
                RemoveWatcher(existingId);
        }

        foreach (var root in roots)
        {
            if (_watchers.ContainsKey(root.Id) || !Directory.Exists(root.FolderPath))
                continue;

            try
            {
                var watcher = new FileSystemWatcher(root.FolderPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true
                };
                var capturedRoot = root;
                FileSystemEventHandler onChange = (_, e) =>
                {
                    if (SupportedExtensions.Contains(Path.GetExtension(e.FullPath)))
                        ScheduleDebouncedReindex(capturedRoot);
                };
                RenamedEventHandler onRename = (_, e) =>
                {
                    if (SupportedExtensions.Contains(Path.GetExtension(e.FullPath)) ||
                        SupportedExtensions.Contains(Path.GetExtension(e.OldFullPath)))
                    {
                        ScheduleDebouncedReindex(capturedRoot);
                    }
                };
                watcher.Created += onChange;
                watcher.Changed += onChange;
                watcher.Deleted += onChange;
                watcher.Renamed += onRename;
                _watchers[root.Id] = watcher;
            }
            catch
            {
                // Ignore watch errors on restricted folders
            }
        }
    }

    private void ScheduleDebouncedReindex(KnowledgeRootRecord root)
    {
        if (_disposed)
            return;

        var cts = new CancellationTokenSource();
        var prev = _debounceTimers.AddOrUpdate(root.Id, cts, (_, old) =>
        {
            try
            { old.Cancel(); old.Dispose(); }
            catch { }
            return cts;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200, cts.Token).ConfigureAwait(false);
                if (!_disposed && !cts.Token.IsCancellationRequested)
                    ReindexRoot(root);
            }
            catch (OperationCanceledException)
            {
                // Debounced by newer event
            }
            catch
            {
                // Best-effort live reindex
            }
        });
    }

    private void RemoveWatcher(string rootId)
    {
        if (_watchers.TryRemove(rootId, out var watcher))
        {
            try
            { watcher.EnableRaisingEvents = false; watcher.Dispose(); }
            catch { }
        }
        if (_debounceTimers.TryRemove(rootId, out var cts))
        {
            try
            { cts.Cancel(); cts.Dispose(); }
            catch { }
        }
    }

    private static IEnumerable<string> EnumerateSafeFiles(string rootDir)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);
        var rootWithSep = rootDir.EndsWith(Path.DirectorySeparatorChar)
            ? rootDir
            : rootDir + Path.DirectorySeparatorChar;

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> subdirs;
            try
            { subdirs = Directory.EnumerateDirectories(current); }
            catch { continue; }

            foreach (var sub in subdirs)
            {
                try
                {
                    var di = new DirectoryInfo(sub);
                    if (di.Attributes.HasFlag(FileAttributes.ReparsePoint) || IgnoredDirectoryNames.Contains(di.Name))
                        continue;
                    var fullSub = Path.GetFullPath(sub);
                    if (!fullSub.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                        continue;
                    stack.Push(fullSub);
                }
                catch { }
            }

            IEnumerable<string> files;
            try
            { files = Directory.EnumerateFiles(current); }
            catch { continue; }

            foreach (var f in files)
            {
                if (!SupportedExtensions.Contains(Path.GetExtension(f)))
                    continue;
                var fullFile = Path.GetFullPath(f);
                if (!fullFile.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                    continue;
                yield return fullFile;
            }
        }
    }

    public static string? NormalizeSafeFolderPath(string path)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return null;

            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(full))
                return null;

            var di = new DirectoryInfo(full);
            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;

            var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return null;

            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(winDir) &&
                (string.Equals(full, winDir, StringComparison.OrdinalIgnoreCase) ||
                 full.StartsWith(winDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                return null;

            var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(progFiles) &&
                string.Equals(full, progFiles, StringComparison.OrdinalIgnoreCase))
                return null;

            return full;
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeSha256(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var id in _watchers.Keys.ToList())
            RemoveWatcher(id);
        foreach (var id in _debounceTimers.Keys.ToList())
            RemoveWatcher(id);
        GC.SuppressFinalize(this);
    }

    [GeneratedRegex(@"<(script|style)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HtmlScriptStyleRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[a-z0-9_]{2,}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();
}
