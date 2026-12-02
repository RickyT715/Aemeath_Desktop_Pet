using System.Text.Json.Serialization;

namespace AemeathDesktopPet.Models;

/// <summary>
/// Declarative manifest for a plug-and-play external integration or built-in capability plugin,
/// loaded from &lt;dataDir&gt;/plugins/&lt;id&gt;/plugin.json.
/// </summary>
public sealed class IntegrationPluginManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Kind { get; set; } = "custom"; // "activity_tracker", "companion_app", "named_pipe", "feishu_assistant", "mcp_server", "custom"
    public string Category { get; set; } = "integration"; // "tracking", "productivity", "communication", "companion", "integration"
    public string Description { get; set; } = "";
    public bool DefaultEnabled { get; set; }
    public bool DefaultEnabledInWorkMode { get; set; }
    public bool RequiresNetwork { get; set; }
    public string EntryPoint { get; set; } = "";
    public List<string> Capabilities { get; set; } = new();
    public Dictionary<string, string> DefaultSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public string ManifestPath { get; set; } = "";

    [JsonIgnore]
    public bool IsBuiltIn { get; set; }
}

/// <summary>
/// Machine-local enablement and setting overrides for a plugin (stored in device-profile.json, NEVER synced).
/// </summary>
public sealed class DevicePluginState
{
    public bool Enabled { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Strictly machine-local device profile enabling different plugins &amp; Work/Home modes on each PC.
/// Never transmitted by CrossDeviceSyncService.
/// </summary>
public sealed class DeviceProfile
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = Environment.MachineName;
    public string Mode { get; set; } = "home"; // "home" or "work"
    public bool? EnableDesktopPetOverride { get; set; }
    public bool? EnableProactiveChatterOverride { get; set; }
    public bool? EnableScreenAwarenessOverride { get; set; }
    public Dictionary<string, DevicePluginState> Plugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed record ResolvedPluginStatus(
    IntegrationPluginManifest Manifest,
    bool IsEnabled,
    string DeviceMode,
    IReadOnlyDictionary<string, string> EffectiveSettings,
    string StatusSummary);

/// <summary>
/// Local foreground window activity session captured by the built-in Activity Tracker plugin.
/// Stored in SQLite Schema v6 table activity_sessions.
/// </summary>
public sealed class ActivitySessionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime EndedAtUtc { get; set; } = DateTime.UtcNow;
    public string ProcessName { get; set; } = "";
    public string WindowTitle { get; set; } = "";
    public string Category { get; set; } = "other"; // "coding", "browser", "communication", "gaming", "media", "office", "other"
    public double DurationSeconds { get; set; }
}

public sealed record ActivityCategorySummary(
    string Category,
    double TotalMinutes,
    IReadOnlyList<string> TopApps);

public sealed record ScratchNoteSyncEntry(
    string NoteId,
    string Slug,
    string Title,
    string RelativePath,
    int Version,
    string Content,
    DateTime UpdatedAtUtc);
