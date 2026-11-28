using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Provides the resolved local data root directory for Aemeath persistence,
/// supporting isolated data roots via the AEMEATH_DATA_DIR environment variable.
/// </summary>
public interface IDataRoot
{
    string DirectoryPath { get; }
    string GetFilePath(string relativeName);
}

/// <summary>
/// Default application data root resolver and atomic file I/O helpers.
/// </summary>
public sealed class AppDataRoot : IDataRoot
{
    public const string DataDirEnvironmentVariable = "AEMEATH_DATA_DIR";

    public string DirectoryPath { get; }

    public AppDataRoot(string? explicitDirectory = null)
    {
        DirectoryPath = ResolveDataDirectory(explicitDirectory);
        Directory.CreateDirectory(DirectoryPath);
    }

    public string GetFilePath(string relativeName)
    {
        return Path.Combine(DirectoryPath, relativeName);
    }

    /// <summary>
    /// Resolves the application data directory. Precedence:
    /// 1. Explicit directory argument
    /// 2. AEMEATH_DATA_DIR environment variable (used by isolated GUI/integration tests)
    /// 3. %LOCALAPPDATA%\AemeathDesktopPet
    /// </summary>
    public static string ResolveDataDirectory(string? explicitDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(explicitDirectory.Trim());
        }

        var envOverride = Environment.GetEnvironmentVariable(DataDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride.Trim());
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AemeathDesktopPet");
    }

    /// <summary>
    /// Builds a deterministic per-data-root mutex name so normal user runs enforce
    /// single-instance while isolated test directories can run independently.
    /// </summary>
    public static string GetSingleInstanceMutexName(string dataDirectory)
    {
        var normalized = Path.GetFullPath(dataDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var shortHash = Convert.ToHexString(hash)[..16];
        return $"Local\\AemeathDesktopPet_{shortHash}";
    }

    /// <summary>
    /// Atomically writes UTF-8 text to disk using a sibling temp file and rename.
    /// </summary>
    public static void WriteAllTextAtomic(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort temp cleanup
                }
            }
        }
    }
}
