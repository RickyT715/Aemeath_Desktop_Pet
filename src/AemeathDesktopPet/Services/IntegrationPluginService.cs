using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Plug-and-play external integration &amp; built-in plugin manager.
/// Discovers manifests under &lt;dataDir&gt;/plugins/*/plugin.json, seeds built-in integration manifests,
/// and resolves per-device enablement and settings via DeviceProfileService so different PCs
/// (e.g. Work PC vs Home PC) can independently plug or unplug capabilities.
/// </summary>
public sealed partial class IntegrationPluginService
{
    public const string BuiltInActivityTrackerId = "builtin-activity-tracker";
    public const string ExternalChromeMonitorId = "external-chrome-monitor";
    public const string ExternalPomodoroPipeId = "external-pomodoro-pipe";
    public const string FeishuAssistantId = "feishu-assistant";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _pluginsRoot;
    private readonly DeviceProfileService _deviceProfile;
    private readonly AssistantDatabase? _db;
    private readonly object _lock = new();
    private Dictionary<string, IntegrationPluginManifest> _manifests = new(StringComparer.OrdinalIgnoreCase);

    public string PluginsDirectory => _pluginsRoot;
    public DeviceProfileService DeviceProfile => _deviceProfile;

    public event Action? PluginsChanged;

    public IntegrationPluginService(
        string? dataDirectory,
        DeviceProfileService deviceProfile,
        AssistantDatabase? db = null)
    {
        var root = AppDataRoot.ResolveDataDirectory(dataDirectory);
        _pluginsRoot = Path.Combine(root, "plugins");
        _deviceProfile = deviceProfile;
        _db = db;

        Directory.CreateDirectory(_pluginsRoot);
        SeedBuiltInManifests();
        Reload();
    }

    public IReadOnlyList<ResolvedPluginStatus> ListPlugins()
    {
        lock (_lock)
        {
            var isWorkMode = string.Equals(_deviceProfile.Profile.Mode, "work", StringComparison.OrdinalIgnoreCase);
            return _manifests.Values
                .OrderBy(m => m.IsBuiltIn ? 0 : 1)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(m => ResolveStatusLocked(m, isWorkMode))
                .ToList();
        }
    }

    public ResolvedPluginStatus? GetPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return null;

        lock (_lock)
        {
            if (!_manifests.TryGetValue(pluginId, out var manifest))
                return null;
            var isWorkMode = string.Equals(_deviceProfile.Profile.Mode, "work", StringComparison.OrdinalIgnoreCase);
            return ResolveStatusLocked(manifest, isWorkMode);
        }
    }

    public bool IsPluginEnabled(string pluginId)
    {
        var status = GetPlugin(pluginId);
        return status is { IsEnabled: true };
    }

    public bool SetPluginEnabled(string pluginId, bool enabled)
    {
        lock (_lock)
        {
            if (!_manifests.ContainsKey(pluginId))
                return false;
        }

        _deviceProfile.SetPluginEnabled(pluginId, enabled);
        _db?.AppendAudit(
            "plugins",
            enabled ? "enable_plugin" : "disable_plugin",
            "completed",
            $"plugin={pluginId}, device={_deviceProfile.Profile.DeviceName}");
        PluginsChanged?.Invoke();
        return true;
    }

    public void SetPluginSetting(string pluginId, string key, string value)
    {
        _deviceProfile.SetPluginSetting(pluginId, key, value);
        PluginsChanged?.Invoke();
    }

    /// <summary>
    /// Applies Work PC Mode or Home Companion Mode to both the machine-local DeviceProfile
    /// and the active AppConfig, preserving schedules, reminders, knowledge, and Feishu on Work PCs.
    /// </summary>
    public void ApplyDeviceMode(string mode, AppConfig config)
    {
        var isWork = string.Equals(mode, "work", StringComparison.OrdinalIgnoreCase);
        _deviceProfile.SetDeviceMode(isWork ? "work" : "home");

        if (isWork)
        {
            config.EnableDesktopPet = false;
            config.EnableBlackCat = false;
            config.EnableProactiveChatter = false;
            config.ScreenAwareness.Enabled = false;
            config.ActivityMonitor.Enabled = false;
            config.CompanionApps.LaunchMonitor = false;
            config.Persona.PresetId = PersonaService.PresetWork;
            config.Persona.UseRoleplayEmotes = false;
            config.Persona.UpdatedAtUtc = DateTime.UtcNow;

            _deviceProfile.SetPluginEnabled(BuiltInActivityTrackerId, false);
            _deviceProfile.SetPluginEnabled(ExternalChromeMonitorId, false);
        }
        else
        {
            config.EnableDesktopPet = true;
            config.EnableProactiveChatter = true;
            config.Persona.PresetId = PersonaService.PresetCompanion;
            config.Persona.UseRoleplayEmotes = true;
            config.Persona.UpdatedAtUtc = DateTime.UtcNow;

            _deviceProfile.SetPluginEnabled(BuiltInActivityTrackerId, true);
        }

        _db?.AppendAudit(
            "plugins",
            "apply_device_mode",
            "completed",
            $"mode={(isWork ? "work" : "home")}, device={_deviceProfile.Profile.DeviceName}");
        PluginsChanged?.Invoke();
    }

    public int Reload()
    {
        var loaded = new Dictionary<string, IntegrationPluginManifest>(StringComparer.OrdinalIgnoreCase);
        var builtInIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            BuiltInActivityTrackerId,
            ExternalChromeMonitorId,
            ExternalPomodoroPipeId,
            FeishuAssistantId
        };

        if (Directory.Exists(_pluginsRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(_pluginsRoot))
            {
                var manifestPath = Path.Combine(dir, "plugin.json");
                if (!File.Exists(manifestPath))
                    continue;

                try
                {
                    var raw = File.ReadAllText(manifestPath, Encoding.UTF8);
                    var manifest = JsonSerializer.Deserialize<IntegrationPluginManifest>(raw, JsonOpts);
                    if (manifest == null || !IsValidManifest(manifest))
                        continue;

                    manifest.ManifestPath = manifestPath;
                    manifest.IsBuiltIn = builtInIds.Contains(manifest.Id);
                    loaded[manifest.Id] = manifest;
                }
                catch
                {
                    // Skip malformed plugin manifests without impacting host stability
                }
            }
        }

        lock (_lock)
        {
            _manifests = loaded;
        }

        PluginsChanged?.Invoke();
        return loaded.Count;
    }

    public static bool IsValidManifest(IntegrationPluginManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id) || !SafePluginIdRegex().IsMatch(manifest.Id))
            return false;
        if (string.IsNullOrWhiteSpace(manifest.Name))
            return false;
        if (!string.IsNullOrWhiteSpace(manifest.EntryPoint))
        {
            if (manifest.EntryPoint.Contains("..", StringComparison.Ordinal) ||
                manifest.EntryPoint.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private ResolvedPluginStatus ResolveStatusLocked(IntegrationPluginManifest manifest, bool isWorkMode)
    {
        var fallback = isWorkMode ? manifest.DefaultEnabledInWorkMode : manifest.DefaultEnabled;
        var enabled = _deviceProfile.IsPluginEnabled(manifest.Id, fallback);
        var settings = _deviceProfile.GetMergedPluginSettings(manifest.Id, manifest.DefaultSettings);
        var netTag = manifest.RequiresNetwork ? "Network" : "Offline";
        var stateLabel = enabled ? "Enabled" : "Disabled";
        return new ResolvedPluginStatus(
            manifest,
            enabled,
            isWorkMode ? "work" : "home",
            settings,
            $"{stateLabel} · {manifest.Category} · {netTag} (device: {_deviceProfile.Profile.DeviceName})");
    }

    private void SeedBuiltInManifests()
    {
        var builtIns = new[]
        {
            new IntegrationPluginManifest
            {
                Id = BuiltInActivityTrackerId,
                Name = "Built-In Activity Tracker (内置活动追踪)",
                Version = "1.0.0",
                Kind = "activity_tracker",
                Category = "tracking",
                Description = "Zero-dependency foreground window duration tracker stored locally in SQLite with privacy blacklist & redaction. Toggle off on Work PCs.",
                DefaultEnabled = true,
                DefaultEnabledInWorkMode = false,
                RequiresNetwork = false,
                Capabilities = new List<string> { "activity.track_local", "activity.summarize_recent" },
                DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sampleIntervalSeconds"] = "15",
                    ["retentionDays"] = "14"
                }
            },
            new IntegrationPluginManifest
            {
                Id = ExternalChromeMonitorId,
                Name = "Chrome & Desktop Monitor (外部监控联动)",
                Version = "1.0.0",
                Kind = "companion_app",
                Category = "tracking",
                Description = "Connects optional Computer_and_Chrome_Monitor_with_AI_Analysis SQLite database and companion launcher.",
                DefaultEnabled = false,
                DefaultEnabledInWorkMode = false,
                RequiresNetwork = false,
                Capabilities = new List<string> { "activity.external_db", "companion.launch" },
                DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["databasePath"] = "",
                    ["launcherPath"] = ""
                }
            },
            new IntegrationPluginManifest
            {
                Id = ExternalPomodoroPipeId,
                Name = "Pomodoro & To-Do Pipe (番茄钟/待办联动)",
                Version = "1.0.0",
                Kind = "named_pipe",
                Category = "productivity",
                Description = "Connects external Pomodoro / To-Do List companion via local Windows Named Pipe (AemeathDesktopPet).",
                DefaultEnabled = true,
                DefaultEnabledInWorkMode = true,
                RequiresNetwork = false,
                Capabilities = new List<string> { "pomodoro.named_pipe", "companion.launch" },
                DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["pipeName"] = "AemeathDesktopPet"
                }
            },
            new IntegrationPluginManifest
            {
                Id = FeishuAssistantId,
                Name = "Feishu Assistant (飞书助手插件)",
                Version = "1.0.0",
                Kind = "feishu_assistant",
                Category = "communication",
                Description = "Feishu (Lark) Custom Bot Webhook cards (with HMAC-SHA256 sign) + OpenAPI Calendar v4 read-only sync into Today Schedule + R3 approval-gated messaging.",
                DefaultEnabled = false,
                DefaultEnabledInWorkMode = true,
                RequiresNetwork = true,
                Capabilities = new List<string> { "feishu.sync_calendar", "feishu.send_message" },
                DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["baseUrl"] = "https://open.feishu.cn",
                    ["calendarId"] = "primary"
                }
            }
        };

        foreach (var manifest in builtIns)
        {
            var pluginDir = Path.Combine(_pluginsRoot, manifest.Id);
            var manifestPath = Path.Combine(pluginDir, "plugin.json");
            if (File.Exists(manifestPath))
                continue;

            try
            {
                Directory.CreateDirectory(pluginDir);
                var json = JsonSerializer.Serialize(manifest, JsonOpts);
                File.WriteAllText(manifestPath, json, Encoding.UTF8);
            }
            catch
            {
                // Ignore seed failures on read-only paths
            }
        }
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9\-_]{1,48}$", RegexOptions.Compiled)]
    private static partial Regex SafePluginIdRegex();
}
