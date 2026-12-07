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

public sealed record ExpandedChunkResult(
    string DocumentId,
    string RelativePath,
    int StartLine,
    int EndLine,
    int TotalLines,
    string Content,
    string SectionBreadcrumb = "")
{
    public string CitationLabel => string.IsNullOrWhiteSpace(SectionBreadcrumb)
        ? $"[Doc: {RelativePath}#L{StartLine}-L{EndLine}]"
        : $"[Doc: {RelativePath}#L{StartLine}-L{EndLine} | {SectionBreadcrumb}]";
}

/// <summary>
/// Local-first, host-authoritative Hybrid RAG indexing engine backed by SQLite FTS5 + local
/// character/token semantic vectors fused with Reciprocal Rank Fusion (RRF).
/// Supports plain text, code, HTML, PDF (PdfPig), DOCX, PPTX, and XLSX strictly inside
/// allowlisted folders, with debounced FileSystemWatcher live auto-reindexing.
/// </summary>
public sealed partial class LocalKnowledgeService : IDisposable
{
    public const int MaxExpandLinesPerRead = 24;
    public const int MaxExpandReturnedChars = 2400;
    public const long MaxExpandSourceFileBytes = 256 * 1024; // 256 KiB cap for kb.expand_lines
    public const double KnowledgeMmrLambda = 0.75;
    public const int KnowledgeMmrPoolLimit = 16;

    private const long MaxTextFileSizeBytes = 1024 * 1024; // 1 MB for plain text/code
    private const long MaxBinaryDocSizeBytes = 10 * 1024 * 1024; // 10 MB for PDF/Office docs
    private const int MaxExtractedDocChars = 400_000;
    private const int ChunkLines = 24;
    private const int ChunkOverlap = 4;
    private const int VectorDimensions = 128;
    private const string LocalVectorModel = "local-trigram-128";
    // V8.1.1 Round 5/12 NEW-3: versioned hash salt ensures unchanged files automatically re-index with LF/CRLF/CR truncated-PEM scrubber
    private const string IndexerContentHashVersion = "rag-v4.3-trunc-pem-cr:";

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
        List<KnowledgeSearchHit> preMmrHits;

        if (_reranker is { IsConfigured: true } && rrfCandidates.Count > 1)
        {
            if (LocalRagResourceGovernor.ShouldEarlyExitRerank(rrfCandidates, query))
            {
                earlyExitSkipped = true;
                preMmrHits = rrfCandidates;
            }
            else
            {
                var docTexts = rrfCandidates
                    .Select(h => BuildContextualChunkText(h.RelativePath, h.StartLine, h.EndLine, h.Snippet, h.SectionBreadcrumb))
                    .ToList();

                List<(int Index, double Score)>? reranked = _governor != null
                    ? await _governor.RunWithSlotAsync(
                        () => _reranker.RerankAsync(query, docTexts, Math.Max(clampedLimit * 2, KnowledgeMmrPoolLimit), ct),
                        ct).ConfigureAwait(false)
                    : await _reranker.RerankAsync(query, docTexts, Math.Max(clampedLimit * 2, KnowledgeMmrPoolLimit), ct).ConfigureAwait(false);

                if (reranked is { Count: > 0 })
                {
                    usedReranker = true;
                    preMmrHits = reranked
                        .Select(r => rrfCandidates[r.Index] with { Score = r.Score })
                        .ToList();
                }
                else
                {
                    preMmrHits = rrfCandidates;
                }
            }
        }
        else
        {
            preMmrHits = rrfCandidates;
        }

        // V9 Package 2: Overlapping line-range coalescing on same doc + lexical MMR diversity (lambda=0.75)
        var finalHits = SelectKnowledgeHitsWithMmr(preMmrHits, clampedLimit, KnowledgeMmrLambda);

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

        // V9 Package 1 Security Closure: Omit raw user query prefixes from audit_log (log hit count, scope, latency only!)
        var inferredScopes = PrivacySensitivityClassifier.InferQueryScopes(query);
        var scopeLabel = inferredScopes.Count > 0 ? string.Join(",", inferredScopes) : "general";
        _db.AppendAudit(
            "knowledge",
            "search",
            "completed",
            $"hits={finalHits.Count} scope={scopeLabel} latency_ms={LastTelemetry.TotalMs} ({LastTelemetry.SummaryLabel})");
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

    public static string BuildContextualChunkText(
        string relativePath,
        int startLine,
        int endLine,
        string content,
        string? sectionBreadcrumb = null)
        => string.IsNullOrWhiteSpace(sectionBreadcrumb)
            ? $"[Doc: {relativePath} | Lines {startLine}-{endLine}]\n{content}"
            : $"[Doc: {relativePath} | Lines {startLine}-{endLine} | {sectionBreadcrumb}]\n{content}";

    /// <summary>
    /// V9 Package 4 Hardened ReadAgent-style line expansion (`kb.expand_lines`):
    /// Enforces &lt;=24 lines per read, &lt;=2,400 returned chars, &lt;=256 KiB source file cap,
    /// live allowlisted root/ignore/symlink check, `content_hash` staleness check against indexed version,
    /// and whole-doc secret redaction BEFORE line slicing across LF, CRLF, and lone-CR!
    /// </summary>
    public ExpandedChunkResult? ExpandChunkContext(
        string docId,
        int startLine,
        int endLine,
        int padLines = 12)
    {
        if (string.IsNullOrWhiteSpace(docId))
            return null;

        var doc = _db.GetKnowledgeDocumentWithHash(docId);
        if (doc == null)
            return null;

        var (resolvedId, rootId, relPath, fullPath, _, indexedContentHash) = doc.Value;
        var root = _db.ListKnowledgeRoots().FirstOrDefault(r => string.Equals(r.Id, rootId, StringComparison.Ordinal));
        if (root == null)
            return null;

        try
        {
            var canonicalRoot = Path.GetFullPath(root.FolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var rootWithSep = canonicalRoot + Path.DirectorySeparatorChar;
            var canonicalFull = Path.GetFullPath(fullPath);
            if (!canonicalFull.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                return null;

            // V8.1 P0-09 + V9 Package 4: verify root + every intermediate directory + target file has NO ReparsePoint,
            // enforce <=256 KiB source file cap, allowlisted extension, and live `.aemeathignore` rules!
            if (HasAnyReparsePointUnderRoot(canonicalRoot, canonicalFull))
                return null;

            var fi = new FileInfo(canonicalFull);
            if (!fi.Exists || fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;
            if (fi.Length <= 0 || fi.Length > MaxExpandSourceFileBytes)
            {
                _db.AppendAudit("knowledge", "expand_lines_oversize_rejected", "blocked", $"doc_id={resolvedId} bytes={fi.Length}");
                return null;
            }

            var fileName = Path.GetFileName(canonicalFull);
            if (string.Equals(fileName, ".aemeathignore", StringComparison.OrdinalIgnoreCase))
                return null;

            var ext = Path.GetExtension(canonicalFull);
            if (!SupportedExtensions.Contains(ext))
                return null;

            var ignoreRules = LoadAemeathIgnoreRules(canonicalRoot);
            var normalizedRel = Path.GetRelativePath(canonicalRoot, canonicalFull).Replace('\\', '/');
            if (IsPathOrAncestorIgnored(normalizedRel, fileName, ignoreRules))
                return null;

            var rawText = ExtractDocumentText(canonicalFull, ext);
            if (string.IsNullOrEmpty(rawText))
                return null;

            if (rawText.Length > MaxExtractedDocChars)
                rawText = rawText[..MaxExtractedDocChars];

            // V9 Package 4: Verify content_hash matches indexed version (fail-closed on stale/modified files!)
            var liveHash = ComputeSha256(IndexerContentHashVersion + rawText);
            if (string.IsNullOrWhiteSpace(indexedContentHash) ||
                !string.Equals(liveHash, indexedContentHash, StringComparison.Ordinal))
            {
                _db.AppendAudit("knowledge", "expand_lines_stale_rejected", "blocked", $"doc_id={resolvedId}");
                return null;
            }

            // V8.1 P0-09 & V8.1.1 Round 12 NEW-3 & V9 Package 4: ALWAYS redact whole-document secrets
            // BEFORE splitting lines (handling LF, CRLF, and lone CR!) & computing heading breadcrumbs!
            var (redactedDoc, _) = ContextCaptureService.RedactSensitiveText(rawText);
            var lines = redactedDoc.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            if (lines.Length == 0)
                return null;

            // V9 Package 4: Strictly bound slice to <=24 lines and <=2,400 returned chars
            var safePad = Math.Clamp(padLines, 0, MaxExpandLinesPerRead);
            var reqStart = Math.Min(startLine, endLine);
            var reqEnd = Math.Max(startLine, endLine);
            var clampedStart = Math.Clamp(reqStart - safePad, 1, lines.Length);
            var clampedEnd = Math.Clamp(reqEnd + safePad, clampedStart, lines.Length);

            if ((clampedEnd - clampedStart + 1) > MaxExpandLinesPerRead)
            {
                var coreStart = Math.Clamp(reqStart, 1, lines.Length);
                var coreEnd = Math.Clamp(reqEnd, coreStart, lines.Length);
                var coreLen = coreEnd - coreStart + 1;
                if (coreLen >= MaxExpandLinesPerRead)
                {
                    clampedStart = coreStart;
                    clampedEnd = Math.Min(lines.Length, coreStart + MaxExpandLinesPerRead - 1);
                }
                else
                {
                    var remainingPad = MaxExpandLinesPerRead - coreLen;
                    var padBefore = Math.Min(safePad, remainingPad / 2);
                    clampedStart = Math.Max(1, coreStart - padBefore);
                    clampedEnd = Math.Min(lines.Length, clampedStart + MaxExpandLinesPerRead - 1);
                    if (clampedEnd < coreEnd)
                    {
                        clampedEnd = coreEnd;
                        clampedStart = Math.Max(1, clampedEnd - MaxExpandLinesPerRead + 1);
                    }
                }
            }

            var clean = string.Join('\n', lines[(clampedStart - 1)..clampedEnd]);
            if (clean.Length > MaxExpandReturnedChars)
                clean = ContextWindowManager.HeadTailTruncate(clean, MaxExpandReturnedChars);

            var breadcrumbs = ComputeLineBreadcrumbs(lines);
            var breadcrumb = ResolveChunkBreadcrumb(breadcrumbs, clampedStart - 1, clampedEnd);

            return new ExpandedChunkResult(
                DocumentId: resolvedId,
                RelativePath: relPath,
                StartLine: clampedStart,
                EndLine: clampedEnd,
                TotalLines: lines.Length,
                Content: clean,
                SectionBreadcrumb: breadcrumb);
        }
        catch
        {
            return null;
        }
    }

    private static bool HasAnyReparsePointUnderRoot(string canonicalRoot, string canonicalFile)
    {
        try
        {
            var rootInfo = new DirectoryInfo(canonicalRoot);
            if (!rootInfo.Exists || rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;

            var dir = Path.GetDirectoryName(canonicalFile);
            while (!string.IsNullOrEmpty(dir))
            {
                var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(trimmed, canonicalRoot, StringComparison.OrdinalIgnoreCase))
                    break;
                var di = new DirectoryInfo(trimmed);
                if (!di.Exists || di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return true;
                dir = Path.GetDirectoryName(trimmed);
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsPathOrAncestorIgnored(
        string normalizedRelPath,
        string fileName,
        List<(Regex Pattern, bool DirectoryOnly, bool MatchPath)> rules)
    {
        var segments = normalizedRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var accum = "";
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var seg = segments[i];
            if (IgnoredDirectoryNames.Contains(seg))
                return true;
            accum = string.IsNullOrEmpty(accum) ? seg : $"{accum}/{seg}";
            if (IsIgnoredByRules(accum, seg, isDirectory: true, rules))
                return true;
        }

        return IsIgnoredByRules(normalizedRelPath, fileName, isDirectory: false, rules);
    }

    /// <summary>
    /// Computes per-line hierarchical Markdown heading breadcrumbs (e.g. `# Title > ## Section > ### Sub`),
    /// skipping headings inside fenced code blocks (``` or ~~~).
    /// </summary>
    public static string[] ComputeLineBreadcrumbs(string[] lines)
    {
        var result = new string[lines.Length];
        var stack = new string?[7]; // levels 1..6
        var inFence = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                result[i] = BuildBreadcrumbString(stack);
                continue;
            }

            if (!inFence)
            {
                var headingMatch = MarkdownHeadingRegex().Match(trimmed);
                if (headingMatch.Success)
                {
                    var hashes = headingMatch.Groups[1].Value;
                    var title = headingMatch.Groups[2].Value.Trim().TrimEnd('#').Trim();
                    var level = hashes.Length;
                    if (level is >= 1 and <= 6 && !string.IsNullOrEmpty(title))
                    {
                        stack[level] = $"{hashes} {title}";
                        for (var deeper = level + 1; deeper <= 6; deeper++)
                            stack[deeper] = null;
                    }
                }
            }

            result[i] = BuildBreadcrumbString(stack);
        }

        return result;
    }

    private static string BuildBreadcrumbString(string?[] stack)
    {
        var parts = new List<string>(6);
        for (var level = 1; level <= 6; level++)
        {
            if (!string.IsNullOrEmpty(stack[level]))
                parts.Add(stack[level]!);
        }
        return parts.Count == 0 ? "" : string.Join(" > ", parts);
    }

    private static string ResolveChunkBreadcrumb(string[] lineBreadcrumbs, int startIdx, int endExclusive)
    {
        var best = "";
        var bestDepth = -1;
        var limit = Math.Min(endExclusive, lineBreadcrumbs.Length);
        for (var i = Math.Max(0, startIdx); i < limit; i++)
        {
            var bc = lineBreadcrumbs[i];
            if (string.IsNullOrEmpty(bc))
                continue;
            var depth = bc.Count(c => c == '>');
            if (depth > bestDepth)
            {
                bestDepth = depth;
                best = bc;
            }
        }
        return best;
    }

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
    /// n-gram/token cosine similarity hits via Reciprocal Rank Fusion (RRF), overlapping line-range
    /// coalescing, and lexical MMR diversity (lambda=0.75).
    /// </summary>
    public List<KnowledgeSearchHit> Search(string query, int limit = 6)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<KnowledgeSearchHit>();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var clampedLimit = Math.Clamp(limit, 1, 20);
        var poolDepth = Math.Max(clampedLimit * 2, KnowledgeMmrPoolLimit);
        var lexicalHits = _db.SearchKnowledgeChunks(query, poolDepth);

        // Compute hybrid semantic recall when needed (or fuse top lexical + semantic via RRF)
        var semanticHits = SearchSemanticVectors(query, poolDepth);
        var fused = FuseWithRrf(lexicalHits, semanticHits, poolDepth);
        var finalHits = SelectKnowledgeHitsWithMmr(fused, clampedLimit, KnowledgeMmrLambda);
        sw.Stop();

        var inferredScopes = PrivacySensitivityClassifier.InferQueryScopes(query);
        var scopeLabel = inferredScopes.Count > 0 ? string.Join(",", inferredScopes) : "general";
        _db.AppendAudit(
            "knowledge",
            "search",
            "completed",
            $"hits={finalHits.Count} scope={scopeLabel} latency_ms={Math.Max(1, (int)sw.ElapsedMilliseconds)}");
        return finalHits;
    }

    /// <summary>
    /// V9 Package 2: Coalesces overlapping line ranges belonging to the same document version
    /// so duplicate overlapping chunk windows never consume redundant prompt budget.
    /// </summary>
    internal static List<KnowledgeSearchHit> CoalesceOverlappingHits(IReadOnlyList<KnowledgeSearchHit> hits)
    {
        if (hits == null || hits.Count <= 1)
            return hits?.ToList() ?? new List<KnowledgeSearchHit>();

        var result = new List<KnowledgeSearchHit>(hits.Count);
        foreach (var candidate in hits)
        {
            var mergedIdx = -1;
            for (var i = 0; i < result.Count; i++)
            {
                var existing = result[i];
                if (string.Equals(existing.DocumentId, candidate.DocumentId, StringComparison.Ordinal)
                    && existing.StartLine <= candidate.EndLine
                    && candidate.StartLine <= existing.EndLine)
                {
                    mergedIdx = i;
                    break;
                }
            }

            if (mergedIdx < 0)
            {
                result.Add(candidate);
                continue;
            }

            result[mergedIdx] = MergeOverlappingPair(result[mergedIdx], candidate);
        }

        return result;
    }

    private static KnowledgeSearchHit MergeOverlappingPair(KnowledgeSearchHit a, KnowledgeSearchHit b)
    {
        var first = a.StartLine <= b.StartLine ? a : b;
        var second = ReferenceEquals(first, a) ? b : a;

        var mergedStart = Math.Min(a.StartLine, b.StartLine);
        var mergedEnd = Math.Max(a.EndLine, b.EndLine);
        var mergedScore = Math.Max(a.Score, b.Score);

        string mergedBreadcrumb;
        if (b.Score > a.Score + 1e-9 && !string.IsNullOrWhiteSpace(b.SectionBreadcrumb))
            mergedBreadcrumb = b.SectionBreadcrumb;
        else if (!string.IsNullOrWhiteSpace(a.SectionBreadcrumb))
            mergedBreadcrumb = a.SectionBreadcrumb;
        else
            mergedBreadcrumb = b.SectionBreadcrumb;

        string mergedSnippet;
        if (first.EndLine >= second.EndLine)
        {
            mergedSnippet = first.Snippet;
        }
        else
        {
            var firstLines = (first.Snippet ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var secondLines = (second.Snippet ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var overlapLines = Math.Clamp(first.EndLine - second.StartLine + 1, 0, secondLines.Length);
            var combined = new List<string>(firstLines.Length + Math.Max(0, secondLines.Length - overlapLines));
            combined.AddRange(firstLines);
            for (var i = overlapLines; i < secondLines.Length; i++)
                combined.Add(secondLines[i]);
            mergedSnippet = string.Join('\n', combined);
        }

        if (mergedSnippet.Length > MaxExpandReturnedChars)
            mergedSnippet = ContextWindowManager.HeadTailTruncate(mergedSnippet, MaxExpandReturnedChars);

        return a with
        {
            StartLine = mergedStart,
            EndLine = mergedEnd,
            Score = mergedScore,
            Snippet = mergedSnippet,
            SectionBreadcrumb = mergedBreadcrumb
        };
    }

    /// <summary>
    /// V9 Package 2: Coalesces overlapping doc line ranges and applies lexical MMR (lambda=0.75)
    /// across &lt;=16 candidates so one document cannot crowd out distinct sources.
    /// </summary>
    internal static List<KnowledgeSearchHit> SelectKnowledgeHitsWithMmr(
        IReadOnlyList<KnowledgeSearchHit> candidates,
        int limit,
        double lambda = KnowledgeMmrLambda)
    {
        if (candidates == null || candidates.Count == 0)
            return new List<KnowledgeSearchHit>();

        var coalesced = CoalesceOverlappingHits(candidates)
            .OrderByDescending(h => h.Score)
            .Take(KnowledgeMmrPoolLimit)
            .ToList();

        var k = Math.Clamp(limit, 1, coalesced.Count);
        if (coalesced.Count <= 1)
            return coalesced;

        var maxScore = coalesced.Max(h => h.Score);

        var normRels = new double[coalesced.Count];
        for (var i = 0; i < coalesced.Count; i++)
        {
            normRels[i] = maxScore > 1e-9
                ? Math.Clamp(coalesced[i].Score / maxScore, 0.0, 1.0)
                : 1.0 / (1.0 + (0.04 * i));
        }

        var selectedIndices = new List<int>(k);
        var chosen = new bool[coalesced.Count];

        for (var pick = 0; pick < k; pick++)
        {
            var bestIdx = -1;
            var bestMmr = double.NegativeInfinity;

            for (var i = 0; i < coalesced.Count; i++)
            {
                if (chosen[i])
                    continue;

                double mmr;
                if (selectedIndices.Count == 0)
                {
                    mmr = normRels[i];
                }
                else
                {
                    var maxSim = 0.0;
                    foreach (var s in selectedIndices)
                    {
                        var sim = CanonicalMemoryManager.ComputeTokenJaccard(coalesced[i].Snippet, coalesced[s].Snippet);
                        if (string.Equals(coalesced[i].DocumentId, coalesced[s].DocumentId, StringComparison.Ordinal))
                            sim = Math.Min(1.0, sim + 0.15);
                        if (sim > maxSim)
                            maxSim = sim;
                    }
                    mmr = (lambda * normRels[i]) - ((1.0 - lambda) * maxSim);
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

        return selectedIndices.Select(i => coalesced[i]).ToList();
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
        var pendingBatch = new List<(string DocId, string RootId, string RelativePath, string FullPath, string ContentHash, int LineCount, IReadOnlyList<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount, string SectionBreadcrumb)> Chunks)>();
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

            var hash = ComputeSha256(IndexerContentHashVersion + rawText);
            if (existingHashes.TryGetValue(filePath, out var existing) &&
                string.Equals(existing.ContentHash, hash, StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }

            var docId = existing.DocId ?? Guid.NewGuid().ToString("N")[..12];
            var relPath = Path.GetRelativePath(root.FolderPath, filePath).Replace('\\', '/');
            // V8.1 P0-09 & V8.1.1 Round 12 NEW-3: Redact sensitive values BEFORE splitting lines
            // (handling LF, CRLF, and lone CR!) & computing heading breadcrumbs,
            // so secrets in Markdown headings NEVER leak into section_breadcrumb, FTS5, vectors, or citations!
            var (redactedDocText, docRedacted) = ContextCaptureService.RedactSensitiveText(rawText);
            redactedTotal += docRedacted;
            var lines = redactedDocText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            var lineBreadcrumbs = string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase)
                                  || string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase)
                ? ComputeLineBreadcrumbs(lines)
                : Array.Empty<string>();
            var chunks = new List<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount, string SectionBreadcrumb)>();

            var step = Math.Max(1, ChunkLines - ChunkOverlap);
            for (var start = 0; start < lines.Length; start += step)
            {
                var end = Math.Min(lines.Length, start + ChunkLines);
                var slice = string.Join('\n', lines[start..end]).Trim();
                if (string.IsNullOrWhiteSpace(slice))
                    continue;

                var (clean, redCount) = ContextCaptureService.RedactSensitiveText(slice);
                redactedTotal += redCount;
                var breadcrumb = lineBreadcrumbs.Length > 0
                    ? ResolveChunkBreadcrumb(lineBreadcrumbs, start, end)
                    : "";
                var chunkId = Guid.NewGuid().ToString("N")[..12];
                chunks.Add((chunkId, start + 1, end, clean, redCount + docRedacted, breadcrumb));
                var vecInput = string.IsNullOrWhiteSpace(breadcrumb) ? clean : $"{breadcrumb}\n{clean}";
                pendingVectors.Add((chunkId, LocalVectorModel, ComputeLocalSemanticVector(vecInput)));

                if (end >= lines.Length)
                    break;
            }

            pendingBatch.Add((docId, root.Id, relPath, filePath, hash, lines.Length, chunks));
            indexed++;
        }

        // Single atomic WAL transaction for all updated documents + vectors
        if (pendingBatch.Count > 0)
        {
            _db.ReplaceKnowledgeDocumentsBatchWithBreadcrumbs(pendingBatch);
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
        var ignoreRules = LoadAemeathIgnoreRules(rootDir);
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
                    var relSub = Path.GetRelativePath(rootDir, fullSub).Replace('\\', '/');
                    if (IsIgnoredByRules(relSub, di.Name, isDirectory: true, ignoreRules))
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
                var fileName = Path.GetFileName(f);
                if (string.Equals(fileName, ".aemeathignore", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!SupportedExtensions.Contains(Path.GetExtension(f)))
                    continue;
                var fullFile = Path.GetFullPath(f);
                if (!fullFile.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                    continue;
                var relFile = Path.GetRelativePath(rootDir, fullFile).Replace('\\', '/');
                if (IsIgnoredByRules(relFile, fileName, isDirectory: false, ignoreRules))
                    continue;
                yield return fullFile;
            }
        }
    }

    internal static List<(Regex Pattern, bool DirectoryOnly, bool MatchPath)> LoadAemeathIgnoreRules(string rootDir)
    {
        var rules = new List<(Regex, bool, bool)>();
        var ignorePath = Path.Combine(rootDir, ".aemeathignore");
        if (!File.Exists(ignorePath))
            return rules;

        try
        {
            foreach (var rawLine in File.ReadLines(ignorePath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;

                var dirOnly = line.EndsWith('/');
                var pattern = line.Trim('/');
                if (string.IsNullOrEmpty(pattern))
                    continue;

                var matchPath = pattern.Contains('/');
                var regexPattern = ConvertGlobToRegex(pattern);
                rules.Add((new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled), dirOnly, matchPath));
            }
        }
        catch
        {
            // Ignore unreadable .aemeathignore files safely
        }

        return rules;
    }

    private static bool IsIgnoredByRules(
        string normalizedRelativePath,
        string name,
        bool isDirectory,
        List<(Regex Pattern, bool DirectoryOnly, bool MatchPath)> rules)
    {
        if (rules.Count == 0)
            return false;

        foreach (var (pattern, dirOnly, matchPath) in rules)
        {
            if (dirOnly && !isDirectory)
                continue;

            if (matchPath)
            {
                if (pattern.IsMatch(normalizedRelativePath))
                    return true;
            }
            else if (pattern.IsMatch(name) || pattern.IsMatch(normalizedRelativePath))
            {
                return true;
            }
        }

        return false;
    }

    private static string ConvertGlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var ch = glob[i];
            if (ch == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    sb.Append(".*");
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                        i++;
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (ch == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(ch.ToString()));
            }
        }
        sb.Append('$');
        return sb.ToString();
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

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$", RegexOptions.Compiled)]
    private static partial Regex MarkdownHeadingRegex();
}
