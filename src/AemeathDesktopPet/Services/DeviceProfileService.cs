using System.IO;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Manages machine-local per-device profile (device-profile.json).
/// Never synced across devices so a Work PC and Home PC can run completely different plugins,
/// desktop pet visibility, screen awareness, and companion app configurations.
/// </summary>
public sealed class DeviceProfileService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _profilePath;
    private readonly object _lock = new();

    public DeviceProfile Profile { get; private set; } = new();
    public string ProfilePath => _profilePath;

    public DeviceProfileService(string? dataDirectory = null)
    {
        var dir = AppDataRoot.ResolveDataDirectory(dataDirectory);
        Directory.CreateDirectory(dir);
        _profilePath = Path.Combine(dir, "device-profile.json");
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            var dirty = false;
            if (File.Exists(_profilePath))
            {
                try
                {
                    var json = File.ReadAllText(_profilePath, Encoding.UTF8);
                    Profile = JsonSerializer.Deserialize<DeviceProfile>(json, JsonOpts) ?? new DeviceProfile();
                }
                catch
                {
                    Profile = new DeviceProfile();
                    dirty = true;
                }
            }
            else
            {
                Profile = new DeviceProfile();
                dirty = true;
            }

            if (string.IsNullOrWhiteSpace(Profile.DeviceId))
            {
                Profile.DeviceId = $"dev-{Guid.NewGuid():N}"[..16];
                dirty = true;
            }

            if (string.IsNullOrWhiteSpace(Profile.DeviceName))
            {
                Profile.DeviceName = Environment.MachineName;
                dirty = true;
            }

            Profile.Plugins ??= new Dictionary<string, DevicePluginState>(StringComparer.OrdinalIgnoreCase);

            if (dirty)
                SaveLocked();
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            SaveLocked();
        }
    }

    public bool IsPluginEnabled(string pluginId, bool fallbackDefault)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return false;

        lock (_lock)
        {
            return Profile.Plugins.TryGetValue(pluginId, out var state)
                ? state.Enabled
                : fallbackDefault;
        }
    }

    public void SetPluginEnabled(string pluginId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return;

        lock (_lock)
        {
            if (!Profile.Plugins.TryGetValue(pluginId, out var state))
            {
                state = new DevicePluginState();
                Profile.Plugins[pluginId] = state;
            }
            state.Enabled = enabled;
            state.UpdatedAtUtc = DateTime.UtcNow;
            Profile.UpdatedAtUtc = DateTime.UtcNow;
            SaveLocked();
        }
    }

    public IReadOnlyDictionary<string, string> GetMergedPluginSettings(
        string pluginId,
        IReadOnlyDictionary<string, string>? defaults)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (defaults != null)
        {
            foreach (var kv in defaults)
                merged[kv.Key] = kv.Value;
        }

        lock (_lock)
        {
            if (Profile.Plugins.TryGetValue(pluginId, out var state) && state.Settings != null)
            {
                foreach (var kv in state.Settings)
                    merged[kv.Key] = kv.Value;
            }
        }

        return merged;
    }

    public void SetPluginSetting(string pluginId, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(key))
            return;

        lock (_lock)
        {
            if (!Profile.Plugins.TryGetValue(pluginId, out var state))
            {
                state = new DevicePluginState();
                Profile.Plugins[pluginId] = state;
            }
            state.Settings[key] = value ?? "";
            state.UpdatedAtUtc = DateTime.UtcNow;
            Profile.UpdatedAtUtc = DateTime.UtcNow;
            SaveLocked();
        }
    }

    public void SetDeviceMode(string mode)
    {
        var normalized = string.Equals(mode, "work", StringComparison.OrdinalIgnoreCase) ? "work" : "home";
        lock (_lock)
        {
            Profile.Mode = normalized;
            Profile.EnableDesktopPetOverride = normalized != "work";
            Profile.EnableProactiveChatterOverride = normalized != "work";
            if (normalized == "work")
                Profile.EnableScreenAwarenessOverride = false;
            Profile.UpdatedAtUtc = DateTime.UtcNow;
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(Profile, JsonOpts);
            var temp = $"{_profilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, json, Encoding.UTF8);
                File.Move(temp, _profilePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try
                    { File.Delete(temp); }
                    catch { }
                }
            }
        }
        catch
        {
            // Ignore transient disk write failures
        }
    }
}
