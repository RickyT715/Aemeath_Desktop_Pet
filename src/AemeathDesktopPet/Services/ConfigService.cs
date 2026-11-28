using System.IO;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Loads, saves, and manages user configuration from config.json.
/// All API keys are persisted exclusively in the Windows DPAPI vault (secrets.vault)
/// and never written in plaintext to config.json.
/// </summary>
public class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _configPath;
    private readonly ISecretStore _secretStore;

    public AppConfig Config { get; private set; } = new();
    public ISecretStore SecretStore => _secretStore;

    public ConfigService()
        : this(AppDataRoot.ResolveDataDirectory(), null)
    {
    }

    /// <summary>
    /// Constructor for isolated data roots and testing.
    /// </summary>
    internal ConfigService(string configDir, ISecretStore? secretStore = null)
    {
        Directory.CreateDirectory(configDir);
        _configPath = Path.Combine(configDir, "config.json");
        _secretStore = secretStore ?? new DpapiSecretStore(configDir);
    }

    public void Load()
    {
        if (File.Exists(_configPath))
        {
            try
            {
                var json = File.ReadAllText(_configPath);
                Config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            }
            catch
            {
                Config = new AppConfig();
            }

            var migratedPlaintext = SecretMigrationHelper.MigrateAndHydrate(Config, _secretStore);
            if (migratedPlaintext)
            {
                // Immediately scrub plaintext secrets from disk after DPAPI migration
                SaveSanitizedConfigOnly();
            }
        }
        else
        {
            Config = new AppConfig();
            SecretMigrationHelper.MigrateAndHydrate(Config, _secretStore);
            Save();
        }
    }

    public void Save()
    {
        try
        {
            SecretMigrationHelper.PersistSecretsToVault(Config, _secretStore);
            SaveSanitizedConfigOnly();
        }
        catch
        {
            // Silently fail — config save is non-critical
        }
    }

    private void SaveSanitizedConfigOnly()
    {
        var sanitized = SecretMigrationHelper.CreateSanitizedCopyForDisk(Config, JsonOptions);
        var json = JsonSerializer.Serialize(sanitized, JsonOptions);
        AppDataRoot.WriteAllTextAtomic(_configPath, json);
    }

    /// <summary>
    /// Saves the pet's current position for restoration on next launch.
    /// </summary>
    public void SavePosition(double x, double y)
    {
        Config.LastX = x;
        Config.LastY = y;
        Save();
    }
}
