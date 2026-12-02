using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AemeathDesktopPet.Services;

public sealed record BackupOperationResult(
    bool Succeeded,
    string ArchivePath,
    int FileCount,
    string Message);

internal sealed record BackupManifest(
    int FormatVersion,
    DateTime ExportedAtUtc,
    bool ExcludesSecretsVault,
    Dictionary<string, string> ChecksumsSha256);

/// <summary>
/// Portable local-first backup & restore service (.zip archive).
/// Captures a WAL-consistent hot backup of assistant.db, versioned scratch notes/, and sanitized config.json.
/// Explicitly EXCLUDES DPAPI secrets (secrets.dpapi.json) and blocks Zip-Slip traversal on restore.
/// </summary>
public sealed class DataBackupService
{
    private static readonly JsonSerializerOptions IndentedManifestJson = new() { WriteIndented = true };
    private readonly IDataRoot _dataRoot;
    private readonly AssistantDatabase _db;

    public DataBackupService(IDataRoot dataRoot, AssistantDatabase db)
    {
        _dataRoot = dataRoot;
        _db = db;
    }

    public BackupOperationResult ExportBackupZip(string destinationZipPath)
    {
        if (string.IsNullOrWhiteSpace(destinationZipPath))
            return new BackupOperationResult(false, "", 0, "Backup destination path is empty.");

        var stagingDir = Path.Combine(Path.GetTempPath(), $"aemeath_bk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var checksums = new Dictionary<string, string>(StringComparer.Ordinal);

            // 1. Hot WAL-consistent SQLite backup
            var dbSnapshotPath = Path.Combine(stagingDir, "assistant.db");
            _db.BackupToFile(dbSnapshotPath);
            checksums["assistant.db"] = ComputeFileSha256(dbSnapshotPath);

            // 2. Copy sanitized config.json (never secrets.dpapi.json!)
            var configSrc = Path.Combine(_dataRoot.DirectoryPath, "config.json");
            if (File.Exists(configSrc))
            {
                var configDst = Path.Combine(stagingDir, "config.json");
                File.Copy(configSrc, configDst, overwrite: true);
                checksums["config.json"] = ComputeFileSha256(configDst);
            }

            // 3. Copy versioned notes/ directory
            var notesSrc = Path.Combine(_dataRoot.DirectoryPath, "notes");
            if (Directory.Exists(notesSrc))
            {
                var notesDst = Path.Combine(stagingDir, "notes");
                Directory.CreateDirectory(notesDst);
                foreach (var file in Directory.EnumerateFiles(notesSrc, "*.md", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(file);
                    var dst = Path.Combine(notesDst, name);
                    File.Copy(file, dst, overwrite: true);
                    checksums[$"notes/{name}"] = ComputeFileSha256(dst);
                }
            }

            // 4. Write integrity manifest
            var manifest = new BackupManifest(1, DateTime.UtcNow, ExcludesSecretsVault: true, checksums);
            var manifestPath = Path.Combine(stagingDir, "manifest.json");
            File.WriteAllText(
                manifestPath,
                JsonSerializer.Serialize(manifest, IndentedManifestJson),
                Encoding.UTF8);

            // 5. Pack ZIP atomically
            var fullZip = Path.GetFullPath(destinationZipPath);
            var parent = Path.GetDirectoryName(fullZip);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            var tmpZip = fullZip + ".tmp";
            if (File.Exists(tmpZip))
                File.Delete(tmpZip);
            ZipFile.CreateFromDirectory(stagingDir, tmpZip, CompressionLevel.Optimal, includeBaseDirectory: false);
            File.Move(tmpZip, fullZip, overwrite: true);

            _db.AppendAudit("backup", "export", "completed", $"files={checksums.Count} path={Path.GetFileName(fullZip)}");
            return new BackupOperationResult(
                true,
                fullZip,
                checksums.Count,
                $"Exported portable backup ({checksums.Count} file(s), DPAPI secrets excluded) to {Path.GetFileName(fullZip)}.");
        }
        catch (Exception ex)
        {
            _db.AppendAudit("backup", "export", "error", ex.GetType().Name);
            return new BackupOperationResult(false, destinationZipPath, 0, $"Backup export failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                    Directory.Delete(stagingDir, true);
            }
            catch
            {
                // Best effort
            }
        }
    }

    public BackupOperationResult VerifyAndRestoreBackupZip(string sourceZipPath)
    {
        if (string.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath))
            return new BackupOperationResult(false, sourceZipPath ?? "", 0, "Backup archive not found.");

        var extractDir = Path.Combine(Path.GetTempPath(), $"aemeath_restore_{Guid.NewGuid():N}");
        Directory.CreateDirectory(extractDir);

        try
        {
            var extractRoot = Path.GetFullPath(extractDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            using (var archive = ZipFile.OpenRead(sourceZipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    // Guard against Zip-Slip path traversal
                    if (entry.FullName.Contains("..", StringComparison.Ordinal) ||
                        Path.IsPathRooted(entry.FullName))
                    {
                        return new BackupOperationResult(false, sourceZipPath, 0, "Blocked: unsafe path traversal inside backup archive.");
                    }

                    // Never overwrite local DPAPI vault from an external archive
                    if (entry.Name.Equals("secrets.dpapi.json", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var targetPath = Path.GetFullPath(Path.Combine(extractDir, entry.FullName));
                    if (!targetPath.StartsWith(extractRoot, StringComparison.OrdinalIgnoreCase))
                        return new BackupOperationResult(false, sourceZipPath, 0, "Blocked: archive entry escaped extraction root.");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(targetPath);
                        continue;
                    }

                    var dir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    entry.ExtractToFile(targetPath, overwrite: true);
                }
            }

            // Verify manifest SHA-256 checksums before touching live data root
            var manifestPath = Path.Combine(extractDir, "manifest.json");
            if (!File.Exists(manifestPath))
                return new BackupOperationResult(false, sourceZipPath, 0, "Invalid backup archive: manifest.json missing.");

            var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (manifest == null || manifest.ChecksumsSha256.Count == 0)
                return new BackupOperationResult(false, sourceZipPath, 0, "Invalid backup manifest.");

            foreach (var (relPath, expectedHash) in manifest.ChecksumsSha256)
            {
                var candidate = Path.GetFullPath(Path.Combine(extractDir, relPath.Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(extractRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                    return new BackupOperationResult(false, sourceZipPath, 0, $"Integrity error: missing '{relPath}'.");

                var actual = ComputeFileSha256(candidate);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                    return new BackupOperationResult(false, sourceZipPath, 0, $"Checksum mismatch on '{relPath}'.");
            }

            // Restore verified files into data root
            var restored = 0;
            var dbSrc = Path.Combine(extractDir, "assistant.db");
            if (File.Exists(dbSrc))
            {
                var dbDst = Path.Combine(_dataRoot.DirectoryPath, "assistant.db");
                _db.CloseConnections();
                foreach (var suffix in new[] { "-wal", "-shm" })
                {
                    var sidecar = dbDst + suffix;
                    if (File.Exists(sidecar))
                    {
                        try
                        { File.Delete(sidecar); }
                        catch { }
                    }
                }
                File.Copy(dbSrc, dbDst, overwrite: true);
                _db.EnsureWalMode();
                restored++;
            }

            var notesSrc = Path.Combine(extractDir, "notes");
            if (Directory.Exists(notesSrc))
            {
                var notesDst = Path.Combine(_dataRoot.DirectoryPath, "notes");
                Directory.CreateDirectory(notesDst);
                foreach (var md in Directory.EnumerateFiles(notesSrc, "*.md", SearchOption.TopDirectoryOnly))
                {
                    File.Copy(md, Path.Combine(notesDst, Path.GetFileName(md)), overwrite: true);
                    restored++;
                }
            }

            _db.AppendAudit("backup", "restore", "completed", $"restored={restored} files");
            return new BackupOperationResult(
                true,
                sourceZipPath,
                restored,
                $"Verified SHA-256 manifest and restored {restored} file(s).");
        }
        catch (Exception ex)
        {
            return new BackupOperationResult(false, sourceZipPath, 0, $"Restore failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(extractDir))
                    Directory.Delete(extractDir, true);
            }
            catch
            {
                // Best effort
            }
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }
}
