using System.Windows;
using Microsoft.Win32;

namespace AemeathDesktopPet.Services;

public enum ResolvedTheme
{
    Dark,
    Light
}

/// <summary>
/// Runtime theme switcher for Aemeath's unified "Starlight Holo" Light/Dark design system.
/// Resolves AppConfig.Theme ("dark" | "light" | "system", migrating legacy "default" -> "dark")
/// and honors AppConfig.ReduceMotion + OS ClientAreaAnimation.
/// </summary>
public static class ThemeService
{
    public const string ThemeDark = "dark";
    public const string ThemeLight = "light";
    public const string ThemeSystem = "system";

    private const string DarkTokensUri = "pack://application:,,,/AemeathDesktopPet;component/Themes/Tokens.Dark.xaml";
    private const string LightTokensUri = "pack://application:,,,/AemeathDesktopPet;component/Themes/Tokens.Light.xaml";
    private const string ControlsUri = "pack://application:,,,/AemeathDesktopPet;component/Themes/AemeathControls.xaml";

    public static ResolvedTheme CurrentTheme { get; private set; } = ResolvedTheme.Dark;
    public static string CurrentThemeSetting { get; private set; } = ThemeDark;
    public static bool ReduceMotion { get; private set; }

    public static event Action<ResolvedTheme>? ThemeChanged;

    public static string NormalizeThemeSetting(string? rawSetting)
    {
        if (string.IsNullOrWhiteSpace(rawSetting))
            return ThemeDark;

        return rawSetting.Trim().ToLowerInvariant() switch
        {
            ThemeLight => ThemeLight,
            ThemeSystem => ThemeSystem,
            _ => ThemeDark // Migrates legacy "default" and unknown values safely to Starlight Night
        };
    }

    public static ResolvedTheme ResolveEffectiveTheme(
        string? rawSetting,
        Func<bool>? systemUsesLightThemeProvider = null)
    {
        var normalized = NormalizeThemeSetting(rawSetting);
        return normalized switch
        {
            ThemeLight => ResolvedTheme.Light,
            ThemeSystem => (systemUsesLightThemeProvider ?? ReadWindowsAppsUseLightTheme)()
                ? ResolvedTheme.Light
                : ResolvedTheme.Dark,
            _ => ResolvedTheme.Dark
        };
    }

    public static bool ReadWindowsAppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
                return value != 0;
        }
        catch
        {
            // Fall back to Starlight Night dark theme when registry access is unavailable
        }
        return false;
    }

    public static bool ShouldReduceMotion(bool configReduceMotion)
        => configReduceMotion || !SystemParameters.ClientAreaAnimation;

    public static TimeSpan EffectiveMotionDuration(TimeSpan normalDuration, bool? reduceMotionOverride = null)
    {
        var reduced = reduceMotionOverride ?? ShouldReduceMotion(ReduceMotion);
        return reduced ? TimeSpan.Zero : normalDuration;
    }

    /// <summary>
    /// Toggles between Dark and Light immediately based on the currently rendered theme.
    /// </summary>
    public static string ToggleDarkLightSetting(ResolvedTheme currentResolvedTheme)
        => currentResolvedTheme == ResolvedTheme.Dark ? ThemeLight : ThemeDark;

    /// <summary>
    /// Applies the resolved theme tokens dictionary at Application.Resources level so all
    /// {DynamicResource ...} bindings across every open window update live.
    /// </summary>
    public static ResolvedTheme ApplyTheme(
        string? rawSetting,
        bool reduceMotion = false,
        Application? application = null,
        Func<bool>? systemUsesLightThemeProvider = null)
    {
        var normalized = NormalizeThemeSetting(rawSetting);
        var resolved = ResolveEffectiveTheme(normalized, systemUsesLightThemeProvider);
        CurrentThemeSetting = normalized;
        CurrentTheme = resolved;
        ReduceMotion = reduceMotion;

        var app = application ?? Application.Current;
        if (app != null)
        {
            var targetUri = resolved == ResolvedTheme.Light ? LightTokensUri : DarkTokensUri;
            var merged = app.Resources.MergedDictionaries;

            // Ensure shared controls dictionary is present once
            var hasControls = merged.Any(d =>
                d.Source != null &&
                (d.Source.OriginalString.EndsWith("AemeathControls.xaml", StringComparison.OrdinalIgnoreCase)
                 || d.Source.OriginalString.EndsWith("AemeathTokens.xaml", StringComparison.OrdinalIgnoreCase)
                 || d.Source.OriginalString.EndsWith("AemeathTheme.xaml", StringComparison.OrdinalIgnoreCase)));

            // Avoid redundant dictionary reloads when target tokens are already active at the tail
            var alreadyActive = merged.Count > 0
                && merged[^1].Source != null
                && IsTokenDictionary(merged[^1].Source!, resolved);

            if (!alreadyActive)
            {
                for (var i = merged.Count - 1; i >= 0; i--)
                {
                    var src = merged[i].Source?.OriginalString;
                    if (!string.IsNullOrEmpty(src) &&
                        (src.EndsWith("Tokens.Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                         src.EndsWith("Tokens.Light.xaml", StringComparison.OrdinalIgnoreCase)))
                    {
                        merged.RemoveAt(i);
                    }
                }

                if (!hasControls)
                {
                    merged.Add(new ResourceDictionary
                    {
                        Source = new Uri(ControlsUri, UriKind.Absolute)
                    });
                }

                // Append token dictionary last so it cleanly overrides any legacy shim dictionaries
                merged.Add(new ResourceDictionary
                {
                    Source = new Uri(targetUri, UriKind.Absolute)
                });
            }
        }

        ThemeChanged?.Invoke(resolved);
        return resolved;
    }

    private static bool IsTokenDictionary(Uri source, ResolvedTheme theme)
    {
        var text = source.OriginalString;
        return theme == ResolvedTheme.Light
            ? text.EndsWith("Tokens.Light.xaml", StringComparison.OrdinalIgnoreCase)
            : text.EndsWith("Tokens.Dark.xaml", StringComparison.OrdinalIgnoreCase);
    }
}
