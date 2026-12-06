using System.Diagnostics;
using System.Windows;
using AemeathDesktopPet.Interop;

namespace AemeathDesktopPet.Engine;

/// <summary>
/// Detects screen bounds, taskbar, fullscreen applications, and visible windows.
/// </summary>
public class EnvironmentDetector
{
    /// <summary>
    /// Returns the work area (screen minus taskbar).
    /// </summary>
    public Rect GetWorkArea()
    {
        // Use WPF's SystemParameters which returns DIPs (device-independent pixels),
        // matching WPF Window.Left/Top coordinate space.
        // Win32Api.GetWorkArea() returns physical pixels and causes DPI mismatch.
        return SystemParameters.WorkArea;
    }

    /// <summary>
    /// Returns the primary screen full bounds.
    /// </summary>
    public Rect GetScreenBounds()
    {
        return new Rect(0, 0,
            SystemParameters.PrimaryScreenWidth,
            SystemParameters.PrimaryScreenHeight);
    }

    /// <summary>
    /// Checks if a fullscreen application is currently active.
    /// </summary>
    public bool IsFullscreenAppActive()
    {
        var foreground = Win32Api.GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return false;

        // Skip shell and desktop windows
        if (foreground == Win32Api.GetShellWindow())
            return false;
        if (foreground == Win32Api.GetDesktopWindow())
            return false;

        if (!Win32Api.GetWindowRect(foreground, out var rect))
            return false;

        // Win32Api.GetWindowRect returns physical pixels; compare against physical primary monitor dimensions.
        var (scaleX, scaleY) = GetPrimaryDpiScale();
        var screenW = SystemParameters.PrimaryScreenWidth * scaleX;
        var screenH = SystemParameters.PrimaryScreenHeight * scaleY;

        // A window is "fullscreen" if it covers the entire screen
        return rect.Left <= 0 && rect.Top <= 0
            && rect.Width >= screenW - 2 && rect.Height >= screenH - 2;
    }

    /// <summary>
    /// Re-asserts HWND_TOPMOST Z-order above borderless fullscreen games and fullscreen videos
    /// without activating or stealing keyboard/mouse focus. Never hides the pet window.
    /// </summary>
    public bool ReassertTopmostOverFullscreen(IntPtr petHwnd)
    {
        if (petHwnd == IntPtr.Zero)
            return false;

        return Win32Api.SetWindowPos(
            petHwnd,
            Win32Api.HWND_TOPMOST,
            0, 0, 0, 0,
            Win32Api.SWP_NOMOVE | Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE | Win32Api.SWP_NOOWNERZORDER);
    }

    private static readonly HashSet<string> CodingProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "devenv", "rider64", "rustrover64", "idea64", "pycharm64",
        "cursor", "windsurf", "wezterm-gui", "windowsterminal", "nvim", "zed"
    };

    /// <summary>
    /// Returns true if the given foreground process name is an IDE or developer terminal.
    /// </summary>
    public static bool IsCodingProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        var normalized = processName.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^4];

        return CodingProcessNames.Contains(normalized);
    }

    private static (double ScaleX, double ScaleY) GetPrimaryDpiScale()
    {
        // Thread-safe Win32 DPI query (safe to call from background threads without touching WPF MainWindow)
        try
        {
            var dpi = GetDpiForSystem();
            if (dpi >= 96)
            {
                var scale = dpi / 96.0;
                return (scale, scale);
            }
        }
        catch
        {
            // Fall back to 1.0 on older OSes
        }

        return (1.0, 1.0);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    /// <summary>
    /// Gets the foreground window's process name and title (for app blacklist checks).
    /// </summary>
    public (string processName, string title) GetForegroundAppInfo()
    {
        var hwnd = Win32Api.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return ("", "");

        string title = Win32Api.GetWindowTitle(hwnd);

        _ = Win32Api.GetWindowThreadProcessId(hwnd, out uint pid);
        string processName = "";
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;
        }
        catch { }

        return (processName, title);
    }

    /// <summary>
    /// Checks if any visible window has a non-zero display affinity (DRM-protected content).
    /// </summary>
    public bool HasProtectedWindowVisible()
    {
        bool found = false;
        var shellWnd = Win32Api.GetShellWindow();
        var desktopWnd = Win32Api.GetDesktopWindow();

        Win32Api.EnumWindows((hwnd, _) =>
        {
            if (hwnd == shellWnd || hwnd == desktopWnd)
                return true;
            if (!Win32Api.IsWindowVisible(hwnd))
                return true;
            if (Win32Api.IsWindowCloaked(hwnd))
                return true;

            if (Win32Api.GetWindowDisplayAffinity(hwnd, out uint affinity) && affinity != 0)
            {
                found = true;
                return false; // stop enumeration
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    /// <summary>
    /// Enumerates all visible, non-cloaked windows and returns their bounds.
    /// </summary>
    public List<(IntPtr hwnd, Rect bounds, string title)> GetVisibleWindows()
    {
        var results = new List<(IntPtr, Rect, string)>();
        var shellWnd = Win32Api.GetShellWindow();
        var desktopWnd = Win32Api.GetDesktopWindow();
        var (scaleX, scaleY) = GetPrimaryDpiScale();

        Win32Api.EnumWindows((hwnd, _) =>
        {
            if (hwnd == shellWnd || hwnd == desktopWnd)
                return true;
            if (!Win32Api.IsWindowVisible(hwnd))
                return true;
            if (Win32Api.IsWindowCloaked(hwnd))
                return true;

            if (Win32Api.TryGetExtendedFrameBounds(hwnd, out var rawBounds))
            {
                var bounds = scaleX > 0 && scaleY > 0
                    ? new Rect(rawBounds.Left / scaleX, rawBounds.Top / scaleY, rawBounds.Width / scaleX, rawBounds.Height / scaleY)
                    : rawBounds;

                // Filter out tiny windows (toolbars, popups)
                if (bounds.Width > 100 && bounds.Height > 50)
                {
                    string title = Win32Api.GetWindowTitle(hwnd);
                    if (!string.IsNullOrEmpty(title))
                        results.Add((hwnd, bounds, title));
                }
            }
            return true;
        }, IntPtr.Zero);

        return results;
    }
}
