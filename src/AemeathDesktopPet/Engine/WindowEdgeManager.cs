using System.Windows;
using System.Windows.Threading;
using AemeathDesktopPet.Interop;

namespace AemeathDesktopPet.Engine;

/// <summary>
/// Detects nearby window edges for perching, peeking, and edge-aware behaviors.
/// Uses EnvironmentDetector.GetVisibleWindows() for window bounds.
/// </summary>
public class WindowEdgeManager
{
    private readonly EnvironmentDetector _env;
    private readonly DispatcherTimer _pollTimer;
    private IntPtr _winEventHook = IntPtr.Zero;
    private Win32Api.WinEventDelegate? _hookDelegate;

    // Current nearby edge info
    public bool IsNearWindowEdge { get; private set; }
    public bool IsNearScreenEdge { get; private set; }
    public bool IsNearTaskbar { get; private set; }
    public IntPtr NearbyWindowHwnd { get; private set; }
    public string? NearbyWindowTitle { get; private set; }
    public Rect NearbyWindowBounds { get; private set; }

    // Active perched window tracking (SitWindowBar / LieOnWindow)
    public IntPtr PerchedHwnd { get; private set; }
    public Rect LastPerchedBounds { get; private set; }

    /// <summary>
    /// Fired when the window the pet was perched on closes, minimizes, or goes fullscreen.
    /// </summary>
    public event Action? PerchedWindowClosed;

    /// <summary>
    /// Fired when the actively perched window moves, reporting (deltaX, deltaY) in DIPs.
    /// </summary>
    public event Action<double, double>? PerchedWindowMoved;

    /// <summary>
    /// Fired when a suitable window edge is found/lost.
    /// </summary>
    public event Action<bool>? NearbyEdgeChanged;

    public WindowEdgeManager(EnvironmentDetector env)
    {
        _env = env;
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _pollTimer.Tick += OnPollTick;
    }

    public void Start()
    {
        _pollTimer.Start();
        InstallHook();
    }

    public void Stop()
    {
        _pollTimer.Stop();
        UninstallHook();
        ClearPerchedWindow();
    }

    /// <summary>
    /// Locks perch tracking onto a specific non-fullscreen window handle so Aemeath
    /// rides along when the user drags that window.
    /// </summary>
    public void SetPerchedWindow(IntPtr hwnd, Rect bounds)
    {
        if (hwnd == IntPtr.Zero || bounds.Top <= 2)
        {
            ClearPerchedWindow();
            return;
        }

        PerchedHwnd = hwnd;
        LastPerchedBounds = bounds;
        _pollTimer.Interval = TimeSpan.FromMilliseconds(50);
    }

    /// <summary>
    /// Clears active window perch tracking.
    /// </summary>
    public void ClearPerchedWindow()
    {
        PerchedHwnd = IntPtr.Zero;
        LastPerchedBounds = default;
    }

    /// <summary>
    /// Finds a non-fullscreen window title bar near the pet's current position.
    /// Returns null if no suitable edge found (fullscreen windows with Top &lt;= 2 are skipped).
    /// </summary>
    public (IntPtr hwnd, string title, Rect bounds)? FindNearbyWindow(
        double petX, double petY, double size,
        IReadOnlyList<(IntPtr hwnd, Rect bounds, string title)>? windowsOverride = null)
    {
        var windows = windowsOverride ?? _env.GetVisibleWindows();
        double proximity = 30; // pixels

        foreach (var (hwnd, bounds, title) in windows)
        {
            // Skip fullscreen / maximized edge-flush windows (Top <= 2)
            if (bounds.Top <= 2)
                continue;

            // Check if pet is near the top edge (title bar) of any window
            double topEdge = bounds.Top;
            double petBottom = petY + size;

            // Pet is within proximity of the window's top edge
            if (Math.Abs(petBottom - topEdge) < proximity
                && petX + size > bounds.Left && petX < bounds.Right)
            {
                return (hwnd, title, bounds);
            }
        }

        return null;
    }

    /// <summary>
    /// Finds a window title bar near the pet's current position.
    /// Returns null if no suitable edge found.
    /// </summary>
    public (string title, Rect bounds)? FindNearbyEdge(double petX, double petY, double size)
    {
        var found = FindNearbyWindow(petX, petY, size);
        return found.HasValue ? (found.Value.title, found.Value.bounds) : null;
    }

    /// <summary>
    /// Updates edge detection for the given pet position.
    /// </summary>
    public void Update(double petX, double petY, double size)
    {
        var workArea = _env.GetWorkArea();

        // Screen edge detection
        IsNearScreenEdge = petX <= workArea.Left + 20
                        || petX + size >= workArea.Right - 20
                        || petY <= workArea.Top + 20;

        // Taskbar detection (pet near bottom of work area)
        IsNearTaskbar = petY + size >= workArea.Bottom - 10;

        // Window edge detection
        var edge = FindNearbyWindow(petX, petY, size);
        bool wasNearEdge = IsNearWindowEdge;
        IsNearWindowEdge = edge.HasValue;
        NearbyWindowHwnd = edge?.hwnd ?? IntPtr.Zero;
        NearbyWindowTitle = edge?.title;
        NearbyWindowBounds = edge?.bounds ?? default;

        if (wasNearEdge != IsNearWindowEdge)
            NearbyEdgeChanged?.Invoke(IsNearWindowEdge);
    }

    /// <summary>
    /// Evaluates active perched window movement or closure against a snapshot of visible windows.
    /// Exposed internally for deterministic testing.
    /// </summary>
    internal void CheckPerchedWindow(IReadOnlyList<(IntPtr hwnd, Rect bounds, string title)> windows)
    {
        if (PerchedHwnd != IntPtr.Zero)
        {
            _pollTimer.Interval = TimeSpan.FromMilliseconds(50);

            foreach (var (hwnd, bounds, title) in windows)
            {
                if (hwnd != PerchedHwnd)
                    continue;

                // Fullscreen takeover invalidates perching -> fall cleanly
                if (bounds.Top <= 2)
                {
                    ClearPerchedWindow();
                    IsNearWindowEdge = false;
                    NearbyWindowHwnd = IntPtr.Zero;
                    NearbyWindowTitle = null;
                    PerchedWindowClosed?.Invoke();
                    NearbyEdgeChanged?.Invoke(false);
                    return;
                }

                double dx = bounds.Left - LastPerchedBounds.Left;
                double dy = bounds.Top - LastPerchedBounds.Top;
                if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
                {
                    LastPerchedBounds = bounds;
                    NearbyWindowBounds = bounds;
                    NearbyWindowTitle = title;
                    PerchedWindowMoved?.Invoke(dx, dy);
                }
                return;
            }

            // Perched window closed or minimized
            ClearPerchedWindow();
            IsNearWindowEdge = false;
            NearbyWindowHwnd = IntPtr.Zero;
            NearbyWindowTitle = null;
            PerchedWindowClosed?.Invoke();
            NearbyEdgeChanged?.Invoke(false);
            return;
        }

        // When merely near a window edge (not locked), poll faster to detect window close
        if (IsNearWindowEdge)
        {
            _pollTimer.Interval = TimeSpan.FromMilliseconds(100);

            if (NearbyWindowTitle is not null)
            {
                bool found = false;
                foreach (var (hwnd, bounds, title) in windows)
                {
                    if ((NearbyWindowHwnd != IntPtr.Zero && hwnd == NearbyWindowHwnd)
                        || (NearbyWindowHwnd == IntPtr.Zero && title == NearbyWindowTitle))
                    {
                        if (bounds.Top > 2)
                            found = true;
                        break;
                    }
                }
                if (!found)
                {
                    IsNearWindowEdge = false;
                    NearbyWindowHwnd = IntPtr.Zero;
                    NearbyWindowTitle = null;
                    PerchedWindowClosed?.Invoke();
                    NearbyEdgeChanged?.Invoke(false);
                }
            }
        }
        else
        {
            _pollTimer.Interval = TimeSpan.FromMilliseconds(500);
        }
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (PerchedHwnd != IntPtr.Zero || IsNearWindowEdge)
        {
            CheckPerchedWindow(_env.GetVisibleWindows());
        }
        else
        {
            _pollTimer.Interval = TimeSpan.FromMilliseconds(500);
        }
    }

    private void InstallHook()
    {
        if (_winEventHook != IntPtr.Zero)
            return;

        _hookDelegate = OnWinEvent;
        _winEventHook = Win32Api.SetWinEventHook(
            Win32Api.EVENT_OBJECT_LOCATIONCHANGE,
            Win32Api.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero,
            _hookDelegate,
            0, 0,
            Win32Api.WINEVENT_OUTOFCONTEXT);
    }

    private void UninstallHook()
    {
        if (_winEventHook != IntPtr.Zero)
        {
            Win32Api.UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
        _hookDelegate = null;
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        // A window moved — if we're perched or near an edge, accelerate poll checks
        if (PerchedHwnd != IntPtr.Zero || IsNearWindowEdge)
        {
            _pollTimer.Interval = TimeSpan.FromMilliseconds(50);
        }
    }
}
