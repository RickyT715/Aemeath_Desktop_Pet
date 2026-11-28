using System.IO;
using System.Security.Cryptography;
using System.Text;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record KnowledgeIndexReport(
    bool Succeeded,
    int IndexedFiles,
    int SkippedUnchanged,
    int RemovedFiles,
    int RedactedSecrets,
    string Message);

/// <summary>
/// Local-first, host-authoritative Knowledge Base & RAG indexing engine backed by SQLite FTS5.
/// Enforces explicit allowlisted folders (no silent full-disk scanning), blocks symlinks/traversal
/// outside allowed roots, redacts sensitive tokens before storing snippets, and returns exact
/// file + line-range citations.
/// </summary>
public sealed class LocalKnowledgeService
{
    private const long MaxFileSizeBytes = 1024 * 1024; // 1 MB per text file
    private const int ChunkLines = 24;
    private const int ChunkOverlap = 4;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".cs", ".py", ".json", ".yaml", ".yml", ".xml", ".csv", ".log", ".toml", ".ini", ".html", ".ts", ".js"
    };

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".venv", "venv", "node_modules", "bin", "obj", "__pycache__", "TestResults", ".mypy_cache", ".pytest_cache"
    };

    private readonly AssistantDatabase _db;

    public event Action? KnowledgeChanged;

    public LocalKnowledgeService(AssistantDatabase db)
    {
        _db = db;
    }

    public List<KnowledgeRootRecord> ListRoots() => _db.ListKnowledgeRoots();

    public int GetTotalDocumentCount() => _db.GetTotalKnowledgeDocumentCount();

    public KnowledgeIndexReport AddAndIndexFolder(string folderPath, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return new KnowledgeIndexReport(false, 0, 0, 0, 0, "Folder path is empty.");

        var normalized = NormalizeSafeFolderPath(folderPath);
        if (normalized == null)
        {
            _db.AppendAudit("knowledge", "add_folder", "blocked", $"Rejected unsafe or missing folder: {folderPath}");
            return new KnowledgeIndexReport(false, 0, 0, 0, 0,
                "Blocked: folder does not exist or points to a protected system/root directory.");
        }

        var existing = _db.ListKnowledgeRoots()
            .FirstOrDefault(r => string.Equals(r.FolderPath, normalized, StringComparison.OrdinalIgnoreCase));

        var root = existing ?? new KnowledgeRootRecord
        {
            FolderPath = normalized,
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? Path.GetFileName(normalized.TrimEnd(Path.DirectorySeparatorChar))
                : displayName.Trim(),
            AddedAtUtc = DateTime.UtcNow,
            LastIndexedUtc = DateTime.UtcNow
        };
        _db.UpsertKnowledgeRoot(root);

        return ReindexRoot(root);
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
            _db.AppendAudit("knowledge", "remove_folder", "completed", rootId);
            KnowledgeChanged?.Invoke();
        }
        return ok;
    }

    public List<KnowledgeSearchHit> Search(string query, int limit = 6)
    {
        var hits = _db.SearchKnowledgeChunks(query, limit);
        if (!string.IsNullOrWhiteSpace(query))
        {
            _db.AppendAudit("knowledge", "search", "completed", $"query='{Truncate(query, 48)}' hits={hits.Count}");
        }
        return hits;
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

        var indexed = 0;
        var skipped = 0;
        var redactedTotal = 0;

        foreach (var filePath in EnumerateSafeFiles(root.FolderPath))
        {
            FileInfo fi;
            try
            {
                fi = new FileInfo(filePath);
                if (!fi.Exists || fi.Length == 0 || fi.Length > MaxFileSizeBytes)
                    continue;
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
            }
            catch
            {
                continue;
            }

            string rawText;
            try
            {
                rawText = File.ReadAllText(filePath, Encoding.UTF8);
            }
            catch
            {
                continue;
            }

            if (rawText.Contains('\0'))
                continue; // skip binary files

            // Count ONLY valid, readable text files toward root DocumentCount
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
                chunks.Add((Guid.NewGuid().ToString("N")[..12], start + 1, end, clean, redCount));

                if (end >= lines.Length)
                    break;
            }

            pendingBatch.Add((docId, root.Id, relPath, filePath, hash, lines.Length, chunks));
            indexed++;
        }

        // Single atomic WAL transaction for all updated documents (10x-30x faster under scale!)
        if (pendingBatch.Count > 0)
            _db.ReplaceKnowledgeDocumentsBatch(pendingBatch);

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
            {
                subdirs = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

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
                catch
                {
                    // Skip unreadable subdir
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current);
            }
            catch
            {
                continue;
            }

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
                return null; // Reject UNC network paths

            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(full))
                return null;

            var di = new DirectoryInfo(full);
            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;

            // Block root drives (e.g. C:) and sensitive OS folders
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
}
