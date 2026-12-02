using System.Text;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Built-in plug-and-play Activity Tracker plugin (zero external dependencies).
/// Samples the active foreground window ONLY when the "builtin-activity-tracker" plugin is enabled
/// on the current device, honors privacy blacklists and protected-window checks, redacts sensitive
/// title tokens, and stores aggregated sessions in SQLite Schema v6 (activity_sessions).
/// </summary>
public sealed class BuiltInActivityTrackerService
{
    private readonly AssistantDatabase _db;
    private readonly EnvironmentDetector _environment;
    private readonly IntegrationPluginService _plugins;
    private readonly Func<ScreenAwarenessConfig> _getPrivacyConfig;
    private readonly object _sampleLock = new();

    private ActivitySessionRecord? _activeSession;

    public bool IsEnabled => _plugins.IsPluginEnabled(IntegrationPluginService.BuiltInActivityTrackerId);

    public BuiltInActivityTrackerService(
        AssistantDatabase db,
        EnvironmentDetector environment,
        IntegrationPluginService plugins,
        Func<ScreenAwarenessConfig> getPrivacyConfig)
    {
        _db = db;
        _environment = environment;
        _plugins = plugins;
        _getPrivacyConfig = getPrivacyConfig;
    }

    /// <summary>
    /// Samples the live foreground Windows app once. Safe to call on a periodic timer (e.g. every 15s).
    /// Returns true if a session was recorded.
    /// </summary>
    public bool SampleForegroundOnce(double elapsedSeconds = 15.0, DateTime? nowUtc = null)
    {
        if (!IsEnabled)
            return false;

        var privacy = _getPrivacyConfig();
        try
        {
            if (privacy.EnableProtectedWindowCheck && _environment.HasProtectedWindowVisible())
                return false;
        }
        catch
        {
            // Ignore Win32 errors in restricted/headless test sessions
        }

        var (processName, title) = _environment.GetForegroundAppInfo();
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        if (IsBlacklisted(processName, title, privacy.BlacklistedApps))
            return false;

        return RecordSample(processName, title, elapsedSeconds, nowUtc ?? DateTime.UtcNow);
    }

    /// <summary>
    /// Deterministic sample recorder used by both live sampling and unit tests.
    /// Redacts secrets from window titles and merges contiguous samples of the same app+title.
    /// </summary>
    public bool RecordSample(string processName, string windowTitle, double elapsedSeconds, DateTime nowUtc)
    {
        if (!IsEnabled)
            return false;

        var cleanProc = (processName ?? "").Trim();
        if (string.IsNullOrEmpty(cleanProc))
            return false;

        if (cleanProc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            cleanProc = cleanProc[..^4];

        var safeSeconds = Math.Clamp(elapsedSeconds, 1.0, 3600.0);
        var (redactedTitle, _) = ContextCaptureService.RedactSensitiveText(windowTitle ?? "");
        if (redactedTitle.Length > 140)
            redactedTitle = redactedTitle[..140] + "...";

        var category = ClassifyProcess(cleanProc, redactedTitle);

        lock (_sampleLock)
        {
            if (_activeSession != null &&
                string.Equals(_activeSession.ProcessName, cleanProc, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_activeSession.WindowTitle, redactedTitle, StringComparison.Ordinal) &&
                (nowUtc - _activeSession.EndedAtUtc).TotalSeconds <= 90)
            {
                _activeSession.EndedAtUtc = nowUtc;
                _activeSession.DurationSeconds += safeSeconds;
                _db.UpsertActivitySession(_activeSession);
                return true;
            }

            _activeSession = new ActivitySessionRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                StartedAtUtc = nowUtc.AddSeconds(-safeSeconds),
                EndedAtUtc = nowUtc,
                ProcessName = cleanProc,
                WindowTitle = redactedTitle,
                Category = category,
                DurationSeconds = safeSeconds
            };
            _db.UpsertActivitySession(_activeSession);
            return true;
        }
    }

    public List<ActivitySessionRecord> ListRecentSessions(TimeSpan lookback, DateTime? nowUtc = null, int limit = 200)
    {
        var since = (nowUtc ?? DateTime.UtcNow).Subtract(lookback);
        return _db.ListActivitySessions(since, limit);
    }

    public List<ActivityCategorySummary> GetCategoryBreakdown(TimeSpan lookback, DateTime? nowUtc = null)
    {
        var sessions = ListRecentSessions(lookback, nowUtc);
        return sessions
            .GroupBy(s => s.Category, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ActivityCategorySummary(
                Category: g.Key,
                TotalMinutes: Math.Round(g.Sum(x => x.DurationSeconds) / 60.0, 1),
                TopApps: g.GroupBy(x => x.ProcessName, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(ap => ap.Sum(x => x.DurationSeconds))
                    .Take(3)
                    .Select(ap => ap.Key)
                    .ToList()))
            .OrderByDescending(c => c.TotalMinutes)
            .ToList();
    }

    /// <summary>
    /// Builds a concise, human-readable summary of recent desktop activity for proactive chatter
    /// or Daily Planner reflection (returns empty string if disabled or no sessions).
    /// </summary>
    public string GetRecentActivitySummary(TimeSpan lookback, DateTime? nowUtc = null)
    {
        if (!IsEnabled)
            return "";

        var breakdown = GetCategoryBreakdown(lookback, nowUtc);
        if (breakdown.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.Append("Recent local activity: ");
        var parts = breakdown.Take(4).Select(c =>
        {
            var apps = c.TopApps.Count > 0 ? $" ({string.Join(", ", c.TopApps)})" : "";
            return $"{c.Category} {c.TotalMinutes:F1}m{apps}";
        });
        sb.Append(string.Join("; ", parts));
        return sb.ToString();
    }

    public static string ClassifyProcess(string processName, string windowTitle)
    {
        var p = (processName ?? "").Trim().ToLowerInvariant();
        var t = (windowTitle ?? "").Trim().ToLowerInvariant();

        if (p is "code" or "devenv" or "rider64" or "idea64" or "pycharm64" or "windowsterminal" or "wt" or "powershell" or "pwsh" or "cursor" or "antigravity" or "windsurf")
            return "coding";

        if (p is "feishu" or "lark" or "wechat" or "weixin" or "dingtalk" or "slack" or "teams" or "ms-teams" or "discord" or "telegram" or "qq")
            return "communication";

        if (p is "winword" or "excel" or "powerpnt" or "onenote" or "notion" or "obsidian" or "wps")
            return "office";

        if (p is "vlc" or "mpv" or "potplayermini64" or "spotify" or "cloudmusic" or "qqmusic")
            return "media";

        if (p is "client-win64-shipping" or "wuthering waves" or "genshinimpact" or "starrail" or "steam" or "eldenring" or "cyberpunk2077" or "league of legends" or "valorant")
            return "gaming";

        if (p is "chrome" or "msedge" or "firefox" or "brave" or "arc")
        {
            if (t.Contains("bilibili") || t.Contains("youtube") || t.Contains("twitch") || t.Contains("netflix"))
                return "media";
            if (t.Contains("github") || t.Contains("stackoverflow") || t.Contains("localhost") || t.Contains("docs"))
                return "coding";
            if (t.Contains("feishu") || t.Contains("lark") || t.Contains("mail") || t.Contains("calendar"))
                return "communication";
            return "browser";
        }

        return "other";
    }

    private static bool IsBlacklisted(string processName, string title, IReadOnlyList<string> blacklistedApps)
    {
        foreach (var entry in blacklistedApps)
        {
            var parts = entry.Split(':', 2);
            var appPattern = parts[0].Trim();

            var procMatch = string.Equals(processName + ".exe", appPattern, StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, appPattern, StringComparison.OrdinalIgnoreCase);
            if (!procMatch)
                continue;

            if (parts.Length < 2)
                return true;

            if (ScreenAwarenessService.MatchGlob(title, parts[1].Trim()))
                return true;
        }
        return false;
    }
}
