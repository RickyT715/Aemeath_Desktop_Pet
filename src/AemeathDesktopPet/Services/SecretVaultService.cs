using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public static class SecretKeys
{
    public const string AnthropicApiKey = "ai.anthropic_api_key";
    public const string GeminiApiKey = "ai.gemini_api_key";
    public const string VoiceSttApiKey = "voice.stt_api_key";
    public const string VisionApiKey = "vision.api_key";
    public const string VisionHybridCloudApiKey = "vision.hybrid_cloud_api_key";
    public const string TtsElevenLabsApiKey = "tts.elevenlabs_api_key";
    public const string TtsFishAudioApiKey = "tts.fishaudio_api_key";
    public const string TtsOpenAiApiKey = "tts.openai_api_key";
    public const string BackendTavilyApiKey = "backend.tavily_api_key";
    public const string BackendOpenWeatherApiKey = "backend.openweather_api_key";
    public const string OpenAiCompatApiKey = "ai.openai_compat_api_key";
    public const string FeishuAppSecret = "feishu.app_secret";
    public const string FeishuWebhookUrl = "feishu.webhook_url";
    public const string FeishuWebhookSignSecret = "feishu.webhook_sign_secret";
    public const string SyncPassphrase = "sync.passphrase";
    public const string MemoryDataEncryptionKey = "memory.dek_b64";
}

public sealed record VaultHealthStatus(
    bool IsHealthy,
    int StoredKeyCount,
    string VaultPath,
    string? LastError);

public interface ISecretStore
{
    string? GetSecret(string key);
    void SetSecret(string key, string value);
    void DeleteSecret(string key);
    bool HasSecret(string key);
    IReadOnlyCollection<string> ListKeys();
    VaultHealthStatus GetHealth();
}

/// <summary>
/// Windows DPAPI (CurrentUser) encrypted secret vault persisted atomically to secrets.vault.
/// Never logs or exposes plaintext secrets in diagnostics.
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AemeathDesktopPet.SecretVault.v1");
    private readonly string _vaultPath;
    private readonly object _lock = new();
    private Dictionary<string, string> _secrets = new(StringComparer.Ordinal);
    private string? _lastError;

    public DpapiSecretStore(string? dataDirectory = null)
    {
        var dir = AppDataRoot.ResolveDataDirectory(dataDirectory);
        Directory.CreateDirectory(dir);
        _vaultPath = Path.Combine(dir, "secrets.vault");
        LoadFromDisk();
    }

    public string? GetSecret(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        lock (_lock)
        {
            return _secrets.TryGetValue(key, out var val) ? val : null;
        }
    }

    public void SetSecret(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                if (_secrets.Remove(key))
                    SaveToDisk();
                return;
            }

            if (_secrets.TryGetValue(key, out var existing) && string.Equals(existing, value, StringComparison.Ordinal))
                return;

            _secrets[key] = value;
            SaveToDisk();
        }
    }

    public void DeleteSecret(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        lock (_lock)
        {
            if (_secrets.Remove(key))
                SaveToDisk();
        }
    }

    public bool HasSecret(string key)
    {
        lock (_lock)
        {
            return _secrets.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value);
        }
    }

    public IReadOnlyCollection<string> ListKeys()
    {
        lock (_lock)
        {
            return _secrets.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        }
    }

    public VaultHealthStatus GetHealth()
    {
        lock (_lock)
        {
            return new VaultHealthStatus(
                IsHealthy: _lastError == null,
                StoredKeyCount: _secrets.Count,
                VaultPath: _vaultPath,
                LastError: _lastError);
        }
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_vaultPath))
            return;

        try
        {
            var encrypted = File.ReadAllBytes(_vaultPath);
            if (encrypted.Length == 0)
                return;

            var decrypted = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(decrypted);
            _secrets = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            _lastError = null;
        }
        catch (Exception ex)
        {
            _secrets = new Dictionary<string, string>(StringComparer.Ordinal);
            _lastError = $"Vault unreadable: {ex.GetType().Name}";
        }
    }

    private void SaveToDisk()
    {
        try
        {
            var json = JsonSerializer.Serialize(_secrets);
            var plainBytes = Encoding.UTF8.GetBytes(json);
            var encrypted = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);

            var tempPath = $"{_vaultPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tempPath, encrypted);
                File.Move(tempPath, _vaultPath, overwrite: true);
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
                        // Ignore cleanup failure
                    }
                }
            }

            _lastError = null;
        }
        catch (Exception ex)
        {
            _lastError = $"Vault write failed: {ex.GetType().Name}";
        }
    }
}

/// <summary>
/// Coordinates migration of plaintext API keys from legacy config.json into the DPAPI vault
/// and guarantees serialized config.json never contains plaintext secrets.
/// </summary>
public static class SecretMigrationHelper
{
    public static bool MigrateAndHydrate(AppConfig config, ISecretStore vault)
    {
        var migratedAny = false;

        migratedAny |= MigrateField(config.ApiKey, SecretKeys.AnthropicApiKey, v => config.ApiKey = v, vault);
        migratedAny |= MigrateField(config.GeminiApiKey, SecretKeys.GeminiApiKey, v => config.GeminiApiKey = v, vault);
        migratedAny |= MigrateField(config.VoiceInput.SttApiKey, SecretKeys.VoiceSttApiKey, v => config.VoiceInput.SttApiKey = v, vault);
        migratedAny |= MigrateField(config.ScreenAwareness.VisionApiKey, SecretKeys.VisionApiKey, v => config.ScreenAwareness.VisionApiKey = v, vault);
        migratedAny |= MigrateField(config.ScreenAwareness.HybridCloudApiKey, SecretKeys.VisionHybridCloudApiKey, v => config.ScreenAwareness.HybridCloudApiKey = v, vault);
        migratedAny |= MigrateField(config.Tts.ElevenLabsApiKey, SecretKeys.TtsElevenLabsApiKey, v => config.Tts.ElevenLabsApiKey = v, vault);
        migratedAny |= MigrateField(config.Tts.FishAudioApiKey, SecretKeys.TtsFishAudioApiKey, v => config.Tts.FishAudioApiKey = v, vault);
        migratedAny |= MigrateField(config.Tts.OpenAiTtsApiKey, SecretKeys.TtsOpenAiApiKey, v => config.Tts.OpenAiTtsApiKey = v, vault);
        migratedAny |= MigrateField(config.Backend.TavilyApiKey, SecretKeys.BackendTavilyApiKey, v => config.Backend.TavilyApiKey = v, vault);
        migratedAny |= MigrateField(config.Backend.OpenWeatherMapApiKey, SecretKeys.BackendOpenWeatherApiKey, v => config.Backend.OpenWeatherMapApiKey = v, vault);
        migratedAny |= MigrateField(config.OpenAiCompatApiKey, SecretKeys.OpenAiCompatApiKey, v => config.OpenAiCompatApiKey = v, vault);
        migratedAny |= MigrateField(config.Feishu.AppSecret, SecretKeys.FeishuAppSecret, v => config.Feishu.AppSecret = v, vault);
        migratedAny |= MigrateField(config.Feishu.WebhookUrl, SecretKeys.FeishuWebhookUrl, v => config.Feishu.WebhookUrl = v, vault);
        migratedAny |= MigrateField(config.Feishu.WebhookSignSecret, SecretKeys.FeishuWebhookSignSecret, v => config.Feishu.WebhookSignSecret = v, vault);
        migratedAny |= MigrateField(config.Sync.Passphrase, SecretKeys.SyncPassphrase, v => config.Sync.Passphrase = v, vault);

        config.SecretsStoredInVault = true;
        config.VaultSecretKeys = vault.ListKeys().ToList();
        return migratedAny;
    }

    public static void PersistSecretsToVault(AppConfig config, ISecretStore vault)
    {
        vault.SetSecret(SecretKeys.AnthropicApiKey, config.ApiKey);
        vault.SetSecret(SecretKeys.GeminiApiKey, config.GeminiApiKey);
        vault.SetSecret(SecretKeys.VoiceSttApiKey, config.VoiceInput.SttApiKey);
        vault.SetSecret(SecretKeys.VisionApiKey, config.ScreenAwareness.VisionApiKey);
        vault.SetSecret(SecretKeys.VisionHybridCloudApiKey, config.ScreenAwareness.HybridCloudApiKey);
        vault.SetSecret(SecretKeys.TtsElevenLabsApiKey, config.Tts.ElevenLabsApiKey);
        vault.SetSecret(SecretKeys.TtsFishAudioApiKey, config.Tts.FishAudioApiKey);
        vault.SetSecret(SecretKeys.TtsOpenAiApiKey, config.Tts.OpenAiTtsApiKey);
        vault.SetSecret(SecretKeys.BackendTavilyApiKey, config.Backend.TavilyApiKey);
        vault.SetSecret(SecretKeys.BackendOpenWeatherApiKey, config.Backend.OpenWeatherMapApiKey);
        vault.SetSecret(SecretKeys.OpenAiCompatApiKey, config.OpenAiCompatApiKey);
        vault.SetSecret(SecretKeys.FeishuAppSecret, config.Feishu.AppSecret);
        vault.SetSecret(SecretKeys.FeishuWebhookUrl, config.Feishu.WebhookUrl);
        vault.SetSecret(SecretKeys.FeishuWebhookSignSecret, config.Feishu.WebhookSignSecret);
        vault.SetSecret(SecretKeys.SyncPassphrase, config.Sync.Passphrase);

        config.SecretsStoredInVault = true;
        config.VaultSecretKeys = vault.ListKeys().ToList();
    }

    public static AppConfig CreateSanitizedCopyForDisk(AppConfig source, JsonSerializerOptions options)
    {
        var json = JsonSerializer.Serialize(source, options);
        var clone = JsonSerializer.Deserialize<AppConfig>(json, options) ?? new AppConfig();
        clone.ApiKey = "";
        clone.GeminiApiKey = "";
        clone.OpenAiCompatApiKey = "";
        clone.VoiceInput.SttApiKey = "";
        clone.ScreenAwareness.VisionApiKey = "";
        clone.ScreenAwareness.HybridCloudApiKey = "";
        clone.Tts.ElevenLabsApiKey = "";
        clone.Tts.FishAudioApiKey = "";
        clone.Tts.OpenAiTtsApiKey = "";
        clone.Backend.TavilyApiKey = "";
        clone.Backend.OpenWeatherMapApiKey = "";
        clone.Feishu.AppSecret = "";
        clone.Feishu.WebhookUrl = "";
        clone.Feishu.WebhookSignSecret = "";
        clone.Sync.Passphrase = "";
        clone.SecretsStoredInVault = true;
        return clone;
    }

    private static bool MigrateField(
        string currentValue,
        string secretKey,
        Action<string> setter,
        ISecretStore vault)
    {
        if (!string.IsNullOrWhiteSpace(currentValue))
        {
            vault.SetSecret(secretKey, currentValue);
            return true;
        }

        var stored = vault.GetSecret(secretKey);
        if (!string.IsNullOrEmpty(stored))
        {
            setter(stored);
        }

        return false;
    }
}
