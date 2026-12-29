using System.Diagnostics;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class ParkedTaskbarSuppressor : IDisposable
{
    private const string SecondaryTrayClass = "Shell_SecondaryTrayWnd";

    private static readonly HashSet<string> IgnoredWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Xaml_WindowedPopupClass",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "EdgeUiInputTopWndClass",
        "MultitaskingViewFrame",
        "TaskListThumbnailWnd",
        "tooltips_class32",
        "SysShadow",
        "IME",
        "MSCTFIME UI",
        "#32768",
        "Ghost"
    };

    private sealed class RescueThrottleState
    {
        public int Count;
        public long WindowStartMs;
        public long LastRescueMs;
        public long BackoffUntilMs;
        public int LastAttemptLeft;
        public int LastAttemptTop;
    }

    private static readonly HashSet<string> WallpaperHostProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "wallpaper64",
        "wallpaper32",
        "Lively",
        "Rainmeter",
        "Sucrose.WallpaperEngine"
    };

    private readonly object _sync = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly IReadOnlyList<MonitorRect> _parkedBounds;
    private readonly IReadOnlyList<MonitorRect> _interactiveBounds;
    private readonly IReadOnlyList<(MonitorRect ParkedPhysical, MonitorRect VirtualDest)> _pairs;
    private readonly Action? _onParkedTraySuppressed;
    private readonly Action<string, string>? _onCaptureExcludedWindow;
    private readonly Action? _onPeriodicSweep;
    private readonly Action<string>? _onElevatedWindowBlocked;
    private readonly Func<IntPtr, bool>? _isBridgedGlassHandle;
    private volatile bool _skipCaptureExcludedRescue;
    private readonly Win32Native.WinEventDelegate _winEventProc;
    private readonly HashSet<IntPtr> _hiddenTrays = new();
    private readonly HashSet<IntPtr> _hiddenParkedOverlays = new();
    private readonly Dictionary<IntPtr, RescueThrottleState> _rescueHistory = new();
    private readonly HashSet<IntPtr> _loggedAffinityHwnds = new();
    private readonly HashSet<IntPtr> _uipiBlockedHandles = new();
    private readonly HashSet<IntPtr> _hiddenWallpaperWindows = new();
    private readonly HashSet<IntPtr> _clippedWallpaperWindows = new();
    private readonly HashSet<IntPtr> _minimizedStubbornParkedWindows = new();

    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _hookForeground;
    private IntPtr _hookShow;
    private IntPtr _hookReorder;
    private IntPtr _hookLocation;
    private System.Threading.Timer? _sweepTimer;
    private readonly Dictionary<IntPtr, (MonitorRect Rect, long LastLogMs)> _trayLogHistory = new();
    private readonly Dictionary<IntPtr, (MonitorRect Rect, long LastLogMs)> _overlayLogHistory = new();
    private long _lastStartDedupeMs;
    private long _lastStartDedupeLogMs;
    private int _sweepTickCount;
    private MonitorRect _lastClippedUnion;
    private volatile bool _active;

    public ParkedTaskbarSuppressor(
        IReadOnlyList<(MonitorRect ParkedPhysical, MonitorRect VirtualDest)> parkedToVirtualPairs,
        Action? onParkedTraySuppressed = null,
        Action<string, string>? onCaptureExcludedWindow = null,
        Action? onPeriodicSweep = null,
        bool skipCaptureExcludedRescue = true,
        Action<string>? onElevatedWindowBlocked = null,
        IReadOnlyList<MonitorRect>? interactiveBounds = null,
        Func<IntPtr, bool>? isBridgedGlassHandle = null)
    {
        _pairs = parkedToVirtualPairs
            .Where(p => !p.ParkedPhysical.IsEmpty && !p.VirtualDest.IsEmpty)
            .ToList();
        _parkedBounds = _pairs.Select(p => p.ParkedPhysical).ToList();
        _interactiveBounds = interactiveBounds is { Count: > 0 }
            ? interactiveBounds.Where(b => !b.IsEmpty).ToList()
            : _pairs.Select(p => p.VirtualDest).ToList();
        _onParkedTraySuppressed = onParkedTraySuppressed;
        _onCaptureExcludedWindow = onCaptureExcludedWindow;
        _onPeriodicSweep = onPeriodicSweep;
        _skipCaptureExcludedRescue = skipCaptureExcludedRescue;
        _onElevatedWindowBlocked = onElevatedWindowBlocked;
        _isBridgedGlassHandle = isBridgedGlassHandle;
        _winEventProc = OnWinEvent;
    }

    public ParkedTaskbarSuppressor(
        IReadOnlyList<MonitorRect> parkedPhysicalBounds,
        Action? onParkedTraySuppressed = null)
    {
        _parkedBounds = parkedPhysicalBounds.Where(b => !b.IsEmpty).ToList();
        _interactiveBounds = Array.Empty<MonitorRect>();
        _pairs = Array.Empty<(MonitorRect ParkedPhysical, MonitorRect VirtualDest)>();
        _onParkedTraySuppressed = onParkedTraySuppressed;
        _onCaptureExcludedWindow = null;
        _onPeriodicSweep = null;
        _skipCaptureExcludedRescue = false;
        _onElevatedWindowBlocked = null;
        _isBridgedGlassHandle = null;
        _winEventProc = OnWinEvent;
    }

    public void SetSkipCaptureExcludedRescue(bool skip) => _skipCaptureExcludedRescue = skip;

    public void TriggerImmediateSweep()
    {
        if (_active)
            SweepParkedMonitors();
    }

    public void Start()
    {
        if (_active || _parkedBounds.Count == 0) return;
        _active = true;

        var ready = new ManualResetEventSlim(false);
        _hookThread = new Thread(() =>
        {
            _hookThreadId = Win32Native.GetCurrentThreadId();
            uint baseFlags = Win32Native.WINEVENT_OUTOFCONTEXT | Win32Native.WINEVENT_SKIPOWNPROCESS;
            uint explorerPid = FindExplorerPid();

            _hookForeground = Win32Native.SetWinEventHook(
                Win32Native.EVENT_SYSTEM_FOREGROUND,
                Win32Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                baseFlags);

            // Hook EVENT_OBJECT_SHOW system-wide (pid=0) so Shell_SecondaryTrayWnd
            // popping up on a parked monitor is caught immediately without waiting for the sweep timer.
            _hookShow = Win32Native.SetWinEventHook(
                Win32Native.EVENT_OBJECT_SHOW,
                Win32Native.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                baseFlags);

            if (explorerPid != 0)
            {
                _hookReorder = Win32Native.SetWinEventHook(
                    Win32Native.EVENT_OBJECT_REORDER,
                    Win32Native.EVENT_OBJECT_REORDER,
                    IntPtr.Zero,
                    _winEventProc,
                    explorerPid,
                    0,
                    baseFlags);

                _hookLocation = Win32Native.SetWinEventHook(
                    Win32Native.EVENT_OBJECT_LOCATIONCHANGE,
                    Win32Native.EVENT_OBJECT_LOCATIONCHANGE,
                    IntPtr.Zero,
                    _winEventProc,
                    explorerPid,
                    0,
                    baseFlags);
            }

            ready.Set();

            while (_active && Win32Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                Win32Native.TranslateMessage(ref msg);
                Win32Native.DispatchMessageW(ref msg);
            }

            UnhookAll();
        })
        {
            IsBackground = true,
            Name = "GhostDisplay.ParkedTaskbarSuppressor"
        };
        _hookThread.Start();
        ready.Wait(1500);
        ready.Dispose();

        _ = Task.Run(() =>
        {
            if (!_active) return;
            int initial = SweepParkedMonitors();
            if (initial > 0)
                AppLogger.Info("Taskbar", $"Suppressed {initial} parked overlay/taskbar window(s) on start");
        });

        _sweepTimer = new System.Threading.Timer(_ =>
        {
            if (_active) SweepParkedMonitors();
        }, null, 500, 1500);
    }

    public void Stop(bool restoreSecondaryTraysNow = true)
    {
        if (!_active &&
            _hiddenTrays.Count == 0 &&
            _hiddenParkedOverlays.Count == 0 &&
            _hiddenWallpaperWindows.Count == 0 &&
            _clippedWallpaperWindows.Count == 0)
        {
            return;
        }
        _active = false;

        _sweepTimer?.Dispose();
        _sweepTimer = null;

        if (_hookThreadId != 0)
        {
            Win32Native.PostThreadMessageW(_hookThreadId, Win32Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _hookThread?.Join(800);
            _hookThread = null;
            _hookThreadId = 0;
        }

        List<IntPtr> toRestore;
        List<IntPtr> hiddenOverlays;
        List<IntPtr> hiddenWallpapers;
        List<IntPtr> clippedWallpapers;
        List<IntPtr> minimizedStubborn;
        lock (_sync)
        {
            toRestore = _hiddenTrays.ToList();
            hiddenOverlays = _hiddenParkedOverlays.ToList();
            hiddenWallpapers = _hiddenWallpaperWindows.ToList();
            clippedWallpapers = _clippedWallpaperWindows.ToList();
            minimizedStubborn = _minimizedStubbornParkedWindows.ToList();
            _hiddenTrays.Clear();
            _hiddenParkedOverlays.Clear();
            _hiddenWallpaperWindows.Clear();
            _clippedWallpaperWindows.Clear();
            _minimizedStubbornParkedWindows.Clear();
            _rescueHistory.Clear();
            _loggedAffinityHwnds.Clear();
            _uipiBlockedHandles.Clear();
            _lastClippedUnion = default;
        }

        int restored = 0;
        foreach (var hwnd in toRestore)
        {
            if (!Win32Native.IsWindow(hwnd))
                continue;

            string cls = Win32Native.GetClassName(hwnd);
            if (!ParkedTaskbarMath.IsSuppressibleParkedOverlayClass(cls))
                continue;

            if (!restoreSecondaryTraysNow &&
                string.Equals(cls, SecondaryTrayClass, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWNA);
            restored++;
        }

        foreach (var hwnd in hiddenOverlays)
        {
            if (Win32Native.IsWindow(hwnd))
            {
                Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWNA);
                restored++;
            }
        }

        foreach (var wp in hiddenWallpapers)
        {
            if (Win32Native.IsWindow(wp))
                Win32Native.ShowWindowAsync(wp, Win32Native.SW_SHOWNA);
        }

        foreach (var wp in clippedWallpapers)
        {
            if (Win32Native.IsWindow(wp))
                Win32Native.SetWindowRgn(wp, IntPtr.Zero, true);
        }

        foreach (var stubbornHwnd in minimizedStubborn)
        {
            if (Win32Native.IsWindow(stubbornHwnd) && Win32Native.IsIconic(stubbornHwnd))
                Win32Native.ShowWindowAsync(stubbornHwnd, Win32Native.SW_RESTORE);
        }

        if (restored > 0)
            AppLogger.Info("Taskbar", $"Restored {restored} parked secondary overlay/taskbar(s)");
    }

    public static int RestoreAllSecondaryTaskbars()
    {
        int restored = 0;
        try
        {
            Win32Native.EnumWindows((hwnd, _) =>
            {
                if (!Win32Native.IsWindow(hwnd)) return true;
                if (!string.Equals(Win32Native.GetClassName(hwnd), SecondaryTrayClass, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!Win32Native.IsWindowVisible(hwnd))
                {
                    Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWNA);
                    restored++;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return restored;
    }

    private bool TryRestoreRelocatedHiddenTray(IntPtr hwnd)
    {
        bool isTrackedTray;
        bool isTrackedOverlay;
        lock (_sync)
        {
            isTrackedTray = _hiddenTrays.Contains(hwnd);
            isTrackedOverlay = _hiddenParkedOverlays.Contains(hwnd);
        }
        if ((!isTrackedTray && !isTrackedOverlay) ||
            !Win32Native.IsWindow(hwnd) ||
            !Win32Native.GetWindowRect(hwnd, out var wr))
        {
            return false;
        }

        var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
        if (!ParkedTaskbarMath.ShouldRestoreRelocatedTray(rect, _parkedBounds, _interactiveBounds))
            return false;

        lock (_sync)
        {
            _hiddenTrays.Remove(hwnd);
            _hiddenParkedOverlays.Remove(hwnd);
        }
        Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWNA);
        AppLogger.Info("Taskbar", $"Restored relocated taskbar/overlay at ({rect.Left},{rect.Top}) {rect.Width}x{rect.Height}");
        return true;
    }

    private void RestoreRelocatedHiddenTrays()
    {
        List<IntPtr> snapshot;
        lock (_sync)
        {
            if (_hiddenTrays.Count == 0 && _hiddenParkedOverlays.Count == 0)
                return;
            snapshot = new List<IntPtr>(_hiddenTrays.Count + _hiddenParkedOverlays.Count);
            snapshot.AddRange(_hiddenTrays);
            foreach (var h in _hiddenParkedOverlays)
            {
                if (!_hiddenTrays.Contains(h))
                    snapshot.Add(h);
            }
        }

        foreach (var hwnd in snapshot)
        {
            if (!Win32Native.IsWindow(hwnd))
            {
                lock (_sync)
                {
                    _hiddenTrays.Remove(hwnd);
                    _hiddenParkedOverlays.Remove(hwnd);
                }
                continue;
            }

            TryRestoreRelocatedHiddenTray(hwnd);
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (!_active || hwnd == IntPtr.Zero || idObject != 0 || idChild != 0)
            return;

        if (!Win32Native.IsWindow(hwnd))
            return;

        if (!Win32Native.IsWindowVisible(hwnd))
        {
            if (eventType == Win32Native.EVENT_OBJECT_LOCATIONCHANGE)
                TryRestoreRelocatedHiddenTray(hwnd);
            return;
        }

        string cls = Win32Native.GetClassName(hwnd);
        if (ParkedTaskbarMath.IsSuppressibleParkedOverlayClass(cls))
        {
            TrySuppressIfParked(hwnd, cls);
            return;
        }

        if ((eventType == Win32Native.EVENT_OBJECT_SHOW || eventType == Win32Native.EVENT_SYSTEM_FOREGROUND) &&
            string.Equals(cls, "XamlWindow", StringComparison.OrdinalIgnoreCase))
        {
            var cb = _onPeriodicSweep;
            if (cb != null)
                ThreadPool.QueueUserWorkItem(_ => { if (_active) cb(); });
        }

        if ((eventType == Win32Native.EVENT_OBJECT_SHOW || eventType == Win32Native.EVENT_SYSTEM_FOREGROUND) &&
            (string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(Win32Native.GetWindowText(hwnd), "Start", StringComparison.OrdinalIgnoreCase)))
        {
            ThreadPool.QueueUserWorkItem(_ => { if (_active) TryDismissDuplicateNativeStartMenu(); });
        }

        if (eventType == Win32Native.EVENT_OBJECT_SHOW && TrySuppressParkedGlassOverlay(hwnd))
            return;

        if (eventType == Win32Native.EVENT_SYSTEM_FOREGROUND)
        {
            if (_pairs.Count > 0)
            {
                TryRescueParkedWindow(hwnd, cls);
                CheckCaptureExclusionAffinity(hwnd);
            }
            var cb = _onPeriodicSweep;
            if (cb != null)
                ThreadPool.QueueUserWorkItem(_ => { if (_active) cb(); });
        }
    }

    private int SweepParkedMonitors()
    {
        if (!_active)
            return 0;
        RestoreRelocatedHiddenTrays();
        int suppressedTrays = 0;
        try
        {
            Win32Native.EnumWindows((hwnd, _) =>
            {
                if (!_active) return false;
                if (!Win32Native.IsWindow(hwnd)) return true;

                string cls = Win32Native.GetClassName(hwnd);
                if (!Win32Native.IsWindowVisible(hwnd))
                {
                    if (string.Equals(cls, SecondaryTrayClass, StringComparison.OrdinalIgnoreCase))
                    {
                        bool wasHiddenByUs;
                        lock (_sync)
                            wasHiddenByUs = _hiddenTrays.Contains(hwnd);
                        if (!wasHiddenByUs)
                            return true;

                        if (Win32Native.GetWindowRect(hwnd, out var hiddenWr))
                        {
                            var hiddenRect = new MonitorRect(hiddenWr.Left, hiddenWr.Top, hiddenWr.Width, hiddenWr.Height);
                            if (ParkedTaskbarMath.ShouldRestoreRelocatedTray(hiddenRect, _parkedBounds, _interactiveBounds))
                            {
                                lock (_sync) _hiddenTrays.Remove(hwnd);
                                Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWNA);
                                AppLogger.Info("Taskbar", $"Unhid interactive {SecondaryTrayClass} at ({hiddenRect.Left},{hiddenRect.Top}) {hiddenRect.Width}x{hiddenRect.Height}");
                            }
                        }
                    }
                    return true;
                }

                if (ParkedTaskbarMath.IsSuppressibleParkedOverlayClass(cls))
                {
                    if (TrySuppressIfParked(hwnd, cls))
                        suppressedTrays++;
                    return true;
                }

                if (TrySuppressParkedGlassOverlay(hwnd))
                {
                    suppressedTrays++;
                    return true;
                }

                if (_pairs.Count > 0)
                    TryRescueParkedWindow(hwnd, cls);

                return true;
            }, IntPtr.Zero);
        }
        catch { }

        if (_active)
        {
            TryDismissDuplicateNativeStartMenu();
            _onPeriodicSweep?.Invoke();
            Interlocked.Increment(ref _sweepTickCount);
        }
        return suppressedTrays;
    }

    private void SuppressParkedWallpapers()
    {
        if (!_active || _parkedBounds.Count == 0)
            return;

        MonitorRect interUnion = default;
        if (_interactiveBounds.Count > 0)
        {
            int minL = int.MaxValue, minT = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
            foreach (var ib in _interactiveBounds)
            {
                if (ib.IsEmpty) continue;
                minL = Math.Min(minL, ib.Left);
                minT = Math.Min(minT, ib.Top);
                maxR = Math.Max(maxR, ib.Right);
                maxB = Math.Max(maxB, ib.Bottom);
            }
            if (maxR > minL && maxB > minT)
                interUnion = new MonitorRect(minL, minT, maxR - minL, maxB - minT);
        }

        var pidNameCache = new Dictionary<uint, string>();

        string ResolveProc(uint pid)
        {
            if (pid == 0 || pid == _ownPid) return "";
            if (pidNameCache.TryGetValue(pid, out var cached)) return cached;
            string name = TryGetProcessName(pid);
            pidNameCache[pid] = name;
            return name;
        }

        void EvaluateWallpaperHwnd(IntPtr targetHwnd)
        {
            if (!_active || !Win32Native.IsWindow(targetHwnd) || !Win32Native.IsWindowVisible(targetHwnd))
                return;

            Win32Native.GetWindowThreadProcessId(targetHwnd, out uint wPid);
            string procName = ResolveProc(wPid);
            if (!WallpaperHostProcesses.Contains(procName))
                return;

            if (!Win32Native.GetWindowRect(targetHwnd, out var wr))
                return;

            var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
            var action = BoostGovernorMath.ClassifyWallpaperWindowAction(rect, _interactiveBounds, _parkedBounds);
            if (action == BoostGovernorMath.ParkedWallpaperAction.HideWindow)
            {
                bool newlyHidden;
                lock (_sync)
                    newlyHidden = _hiddenWallpaperWindows.Add(targetHwnd);

                Win32Native.ShowWindowAsync(targetHwnd, Win32Native.SW_HIDE);
                if (newlyHidden)
                    AppLogger.Info("Wallpaper", $"Hid hidden-screen wallpaper surface ({procName} {rect.Width}x{rect.Height} at {rect.Left},{rect.Top})");
            }
            else if (action == BoostGovernorMath.ParkedWallpaperAction.ClipToInteractive && !interUnion.IsEmpty)
            {
                bool needsClip;
                lock (_sync)
                {
                    needsClip = !_clippedWallpaperWindows.Contains(targetHwnd) || _lastClippedUnion != interUnion;
                }
                if (!needsClip)
                    return;

                IntPtr hRgn = Win32Native.CreateRectRgn(
                    interUnion.Left - rect.Left,
                    interUnion.Top - rect.Top,
                    interUnion.Right - rect.Left,
                    interUnion.Bottom - rect.Top);
                if (hRgn != IntPtr.Zero)
                {
                    if (Win32Native.SetWindowRgn(targetHwnd, hRgn, true) == 0)
                    {
                        Win32Native.DeleteObject(hRgn);
                    }
                    else
                    {
                        bool added;
                        lock (_sync)
                        {
                            added = _clippedWallpaperWindows.Add(targetHwnd);
                            _lastClippedUnion = interUnion;
                        }
                        if (added)
                            AppLogger.Info("Wallpaper", $"Clipped spanned wallpaper surface ({procName}) to interactive display bounds ({interUnion.Width}x{interUnion.Height})");
                    }
                }
            }
        }

        try
        {
            Win32Native.EnumWindows((hwnd, _) =>
            {
                if (!_active) return false;
                if (!Win32Native.IsWindow(hwnd) || !Win32Native.IsWindowVisible(hwnd)) return true;

                string cls = Win32Native.GetClassName(hwnd);
                if (string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase))
                {
                    Win32Native.EnumChildWindows(hwnd, (childHwnd, _) =>
                    {
                        EvaluateWallpaperHwnd(childHwnd);
                        return _active;
                    }, IntPtr.Zero);
                    return true;
                }

                EvaluateWallpaperHwnd(hwnd);
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    private bool TrySuppressIfParked(IntPtr hwnd, string? cls = null)
    {
        if (!Win32Native.GetWindowRect(hwnd, out var wr))
            return false;

        var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
        if (!ParkedTaskbarMath.IsInsideAnyParkedMonitor(rect, _parkedBounds))
            return false;

        lock (_sync)
        {
            _hiddenTrays.Add(hwnd);
        }

        Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_HIDE);
        _onParkedTraySuppressed?.Invoke();

        long now = Environment.TickCount64;
        bool shouldLog = false;
        lock (_sync)
        {
            if (!_trayLogHistory.TryGetValue(hwnd, out var prevEntry) ||
                prevEntry.Rect != rect ||
                (now - prevEntry.LastLogMs) >= 300_000)
            {
                _trayLogHistory[hwnd] = (rect, now);
                shouldLog = true;
            }
        }
        if (shouldLog)
        {
            string label = string.IsNullOrEmpty(cls) ? SecondaryTrayClass : cls;
            AppLogger.Info("Taskbar", $"Suppressed parked {label} at ({rect.Left},{rect.Top}) {rect.Width}x{rect.Height}");
        }

        return true;
    }

    private bool TrySuppressParkedGlassOverlay(IntPtr hwnd)
    {
        if (_skipCaptureExcludedRescue || _parkedBounds.Count == 0 || !Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd))
            return false;

        if (_isBridgedGlassHandle?.Invoke(hwnd) == true)
            return false;

        Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _ownPid)
            return false;

        string procName = TryGetProcessName(pid);
        if (ParkedTaskbarMath.IsSystemScreenshotOverlayProcess(procName))
            return false;

        long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
        if ((style & Win32Native.WS_CHILD) != 0)
            return false;

        if (!Win32Native.GetWindowRect(hwnd, out var wr))
            return false;

        var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
        if (!ParkedTaskbarMath.IsInsideAnyParkedMonitor(rect, _parkedBounds))
            return false;

        bool isCaptureExcluded = Win32Native.GetWindowDisplayAffinity(hwnd, out uint aff) &&
                                 aff == Win32Native.WDA_EXCLUDEFROMCAPTURE;
        if (!ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay(procName, isCaptureExcluded))
            return false;

        lock (_sync)
        {
            _hiddenParkedOverlays.Add(hwnd);
        }

        Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_HIDE);
        _onParkedTraySuppressed?.Invoke();

        long now = Environment.TickCount64;
        bool shouldLog = false;
        lock (_sync)
        {
            if (!_overlayLogHistory.TryGetValue(hwnd, out var prevEntry) ||
                prevEntry.Rect != rect ||
                (now - prevEntry.LastLogMs) >= 300_000)
            {
                _overlayLogHistory[hwnd] = (rect, now);
                shouldLog = true;
            }
        }
        if (shouldLog)
        {
            AppLogger.Info("Taskbar", $"Suppressed parked {procName} overlay at ({rect.Left},{rect.Top}) {rect.Width}x{rect.Height}");
        }

        return true;
    }

    private bool TryRescueParkedWindow(IntPtr hwnd, string? cachedClass)
    {
        if (WindowLayoutSnapshotService.IsRestoreInFlight)
            return false;

        if (_pairs.Count == 0 || Win32Native.IsIconic(hwnd))
            return false;

        if (!Win32Native.GetWindowRect(hwnd, out var wr))
            return false;

        var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
        if (rect.Width < 120 || rect.Height < 60)
            return false;

        if (!ParkedWindowMapper.TryMapParkedWindowToVirtual(rect, _pairs, out int nx, out int ny, out var matchedDst))
            return false;

        string cls = cachedClass ?? Win32Native.GetClassName(hwnd);
        if (string.IsNullOrEmpty(cls) || IgnoredWindowClasses.Contains(cls))
            return false;

        Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _ownPid)
            return false;

        string procName = TryGetProcessName(pid);
        if (ParkedTaskbarMath.IsSystemScreenshotOverlayProcess(procName))
            return false;

        long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
        long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
        if (!WindowMoveFilterMath.IsEligibleTopLevelWindow(
                style,
                exStyle,
                rect.Width,
                rect.Height,
                cls,
                Win32Native.WS_CHILD,
                Win32Native.WS_EX_TOOLWINDOW,
                Win32Native.WS_EX_NOACTIVATE,
                Win32Native.WS_EX_TRANSPARENT))
        {
            return false;
        }

        if (Win32Native.IsWindowCloaked(hwnd))
            return false;

        if (_skipCaptureExcludedRescue &&
            Win32Native.GetWindowDisplayAffinity(hwnd, out uint affinity) &&
            affinity == Win32Native.WDA_EXCLUDEFROMCAPTURE)
        {
            return false;
        }

        long now = Environment.TickCount64;
        bool uipiBlocked = false;
        bool forceRestoreZoomed = false;
        bool minimizeStubborn = false;
        lock (_sync)
        {
            if (_uipiBlockedHandles.Contains(hwnd))
                return false;

            if (!_rescueHistory.TryGetValue(hwnd, out var st))
            {
                st = new RescueThrottleState { WindowStartMs = now };
                _rescueHistory[hwnd] = st;
            }

            if (st.BackoffUntilMs > now || now - st.LastRescueMs < 250)
                return false;

            bool unmoved = st.Count >= 1 &&
                Math.Abs(wr.Left - st.LastAttemptLeft) <= 2 &&
                Math.Abs(wr.Top - st.LastAttemptTop) <= 2;

            if (unmoved && !Win32Native.IsCurrentProcessElevated() && Win32Native.IsProcessElevated(pid))
            {
                uipiBlocked = true;
                _uipiBlockedHandles.Add(hwnd);
            }
            else
            {
                if (now - st.WindowStartMs > 10_000)
                {
                    st.WindowStartMs = now;
                    st.Count = 0;
                }

                st.Count++;
                st.LastRescueMs = now;
                st.LastAttemptLeft = wr.Left;
                st.LastAttemptTop = wr.Top;
                minimizeStubborn = unmoved &&
                    (st.Count >= 3 ||
                     (st.Count >= 2 && string.Equals(cls, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)));
                if (minimizeStubborn)
                {
                    st.BackoffUntilMs = now + 2_000;
                    _minimizedStubbornParkedWindows.Add(hwnd);
                }
                else
                {
                    forceRestoreZoomed = unmoved && st.Count >= 2;
                    if (st.Count >= 6)
                    {
                        st.BackoffUntilMs = now + 15_000;
                        string backOffTitle = Win32Native.GetWindowText(hwnd);
                        AppLogger.Warn("Mirror", $"Window rescue backoff (15s) for {(unmoved ? "stubborn" : "oscillating")} window '{backOffTitle}' (0x{hwnd.ToInt64():X})");
                        return false;
                    }
                }
            }
        }

        string title = Win32Native.GetWindowText(hwnd);
        string displayTitle = string.IsNullOrWhiteSpace(title) ? procName : title;

        if (uipiBlocked)
        {
            AppLogger.Warn("Mirror", $"Skipped UIPI-protected window '{displayTitle}' ({procName}) on parked display");
            _onElevatedWindowBlocked?.Invoke(displayTitle);
            return false;
        }

        if (minimizeStubborn)
        {
            MoveWindowPlacementToTarget(hwnd, matchedDst, Win32Native.SW_SHOWMINNOACTIVE, preserveRestoreMaximized: Win32Native.IsZoomed(hwnd));
            Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWMINNOACTIVE);
            AppLogger.Info("Mirror", $"Minimized stubborn parked window '{displayTitle}' ({cls}) off parked display to preserve Independent Flip");
            _onParkedTraySuppressed?.Invoke();
            return true;
        }

        MonitorRect matchedSrc = default;
        foreach (var p in _pairs)
        {
            if (p.VirtualDest == matchedDst)
            {
                matchedSrc = p.ParkedPhysical;
                break;
            }
        }

        bool moved;
        if (forceRestoreZoomed && Win32Native.IsZoomed(hwnd))
        {
            MoveWindowPlacementToTarget(hwnd, matchedDst, Win32Native.SW_SHOWNORMAL, preserveRestoreMaximized: false);
            Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_RESTORE);
            int targetW = Math.Clamp(wr.Width, 120, Math.Max(120, matchedDst.Width));
            int targetH = Math.Clamp(wr.Height, 80, Math.Max(80, matchedDst.Height));
            moved = Win32Native.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                nx,
                ny,
                targetW,
                targetH,
                Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
        }
        else
        {
            moved = MirrorDisplayService.MoveWindowNonBlocking(hwnd, matchedSrc, matchedDst, wr);
        }

        if (!moved)
        {
            if (!Win32Native.IsCurrentProcessElevated() && Win32Native.IsProcessElevated(pid))
            {
                lock (_sync)
                    _uipiBlockedHandles.Add(hwnd);
                AppLogger.Warn("Mirror", $"Blocked from moving elevated window '{displayTitle}' ({procName}) under UIPI");
                _onElevatedWindowBlocked?.Invoke(displayTitle);
            }
            return false;
        }

        AppLogger.Info("Mirror", $"Rescued trapped window '{displayTitle}' ({procName}) ({rect.Left},{rect.Top}) -> ({nx},{ny})");
        CheckCaptureExclusionAffinity(hwnd, procName, title);
        return true;
    }

    private static void MoveWindowPlacementToTarget(
        IntPtr hwnd,
        MonitorRect target,
        int showCmd,
        bool preserveRestoreMaximized)
    {
        if (target.IsEmpty)
            return;

        try
        {
            var wp = new Win32Native.WINDOWPLACEMENT
            {
                length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
            };
            if (!Win32Native.GetWindowPlacement(hwnd, ref wp))
                return;

            int curW = wp.rcNormalPosition.Right - wp.rcNormalPosition.Left;
            int curH = wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top;
            int w = Math.Clamp(curW > 120 ? curW : target.Width - 160, 480, Math.Max(480, target.Width - 120));
            int h = Math.Clamp(curH > 120 ? curH : target.Height - 120, 320, Math.Max(320, target.Height - 80));
            int left = target.Left + Math.Max(0, (target.Width - w) / 2);
            int top = target.Top + Math.Max(0, (target.Height - h) / 2);

            wp.ptMaxPosition = new Win32Native.POINT { X = -1, Y = -1 };
            wp.rcNormalPosition = new Win32Native.RECT
            {
                Left = left,
                Top = top,
                Right = left + w,
                Bottom = top + h
            };
            wp.flags = preserveRestoreMaximized
                ? (Win32Native.WPF_ASYNCWINDOWPLACEMENT | Win32Native.WPF_RESTORETOMAXIMIZED)
                : Win32Native.WPF_ASYNCWINDOWPLACEMENT;
            wp.showCmd = (uint)showCmd;
            Win32Native.SetWindowPlacement(hwnd, ref wp);
        }
        catch { }
    }

    private void TryDismissDuplicateNativeStartMenu()
    {
        if (!_active)
            return;

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastStartDedupeMs) < 120)
            return;

        IntPtr notchStartHwnd = IntPtr.Zero;
        IntPtr nativeStartHwnd = IntPtr.Zero;

        try
        {
            Win32Native.EnumWindows((hwnd, _) =>
            {
                if (!_active) return false;
                if (!Win32Native.IsWindow(hwnd) || !Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd))
                    return true;
                if (Win32Native.IsWindowCloaked(hwnd))
                    return true;

                string cls = Win32Native.GetClassName(hwnd);
                bool isCoreWindow = string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase);
                string title = isCoreWindow ? "" : Win32Native.GetWindowText(hwnd);
                bool isStartTitle = !isCoreWindow && string.Equals(title, "Start", StringComparison.OrdinalIgnoreCase);
                if (!isCoreWindow && !isStartTitle)
                    return true;

                if (!Win32Native.GetWindowRect(hwnd, out var wr))
                    return true;
                var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
                if (rect.IsEmpty)
                    return true;

                Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == _ownPid)
                    return true;

                string procName = TryGetProcessName(pid);
                if (StartMenuDedupeMath.IsNotchPixelStartWindow(procName, title, rect))
                {
                    notchStartHwnd = hwnd;
                }
                else if (StartMenuDedupeMath.IsNativeStartMenuWindow(procName, cls, rect))
                {
                    nativeStartHwnd = hwnd;
                }

                return notchStartHwnd == IntPtr.Zero || nativeStartHwnd == IntPtr.Zero;
            }, IntPtr.Zero);
        }
        catch { }

        if (!StartMenuDedupeMath.ShouldDismissDuplicateNativeStart(notchStartHwnd != IntPtr.Zero, nativeStartHwnd != IntPtr.Zero))
            return;

        Volatile.Write(ref _lastStartDedupeMs, now);
        Win32Native.PostMessageW(nativeStartHwnd, (uint)Win32Native.WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero);

        IntPtr fg = Win32Native.GetForegroundWindow();
        uint myTid = Win32Native.GetCurrentThreadId();
        uint fgTid = fg != IntPtr.Zero ? Win32Native.GetWindowThreadProcessId(fg, out _) : 0;
        bool attached = fgTid != 0 && fgTid != myTid && Win32Native.AttachThreadInput(myTid, fgTid, true);
        try
        {
            Win32Native.SetForegroundWindow(notchStartHwnd);
        }
        catch { }
        finally
        {
            if (attached)
                Win32Native.AttachThreadInput(myTid, fgTid, false);
        }

        long prevLog = Interlocked.Read(ref _lastStartDedupeLogMs);
        if (now - prevLog >= 5000 && Interlocked.CompareExchange(ref _lastStartDedupeLogMs, now, prevLog) == prevLog)
            AppLogger.Info("Taskbar", "Dismissed duplicate native Start menu behind NotchPixel Start");
    }

    private void CheckCaptureExclusionAffinity(IntPtr hwnd, string? cachedProcName = null, string? cachedTitle = null)
    {
        if (_onCaptureExcludedWindow == null)
            return;

        try
        {
            lock (_sync)
            {
                if (_loggedAffinityHwnds.Contains(hwnd))
                    return;
            }

            if (!Win32Native.GetWindowDisplayAffinity(hwnd, out uint affinity) ||
                affinity != Win32Native.WDA_EXCLUDEFROMCAPTURE)
            {
                return;
            }

            lock (_sync)
            {
                if (!_loggedAffinityHwnds.Add(hwnd))
                    return;
            }

            string procName = cachedProcName ?? "";
            if (string.IsNullOrEmpty(procName))
            {
                Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
                procName = TryGetProcessName(pid);
            }

            string title = cachedTitle ?? Win32Native.GetWindowText(hwnd);
            string displayTitle = string.IsNullOrWhiteSpace(title) ? procName : title;
            AppLogger.Warn(
                "Mirror",
                $"Window '{displayTitle}' ({procName}) sets WDA_EXCLUDEFROMCAPTURE (0x11) — Windows DXGI hides it from True Mirror");
            _onCaptureExcludedWindow?.Invoke(procName, displayTitle);
        }
        catch { }
    }

    private static string TryGetProcessName(uint pid)
    {
        if (pid == 0) return "App";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return "App";
        }
    }

    private void UnhookAll()
    {
        if (_hookForeground != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookForeground); _hookForeground = IntPtr.Zero; }
        if (_hookShow != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookShow); _hookShow = IntPtr.Zero; }
        if (_hookReorder != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookReorder); _hookReorder = IntPtr.Zero; }
        if (_hookLocation != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookLocation); _hookLocation = IntPtr.Zero; }
    }

    private static uint FindExplorerPid()
    {
        try
        {
            IntPtr shell = Win32Native.GetShellWindow();
            if (shell != IntPtr.Zero)
            {
                Win32Native.GetWindowThreadProcessId(shell, out uint pid);
                if (pid != 0) return pid;
            }
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                using (p)
                {
                    if (p.Id != 0) return (uint)p.Id;
                }
            }
        }
        catch { }
        return 0;
    }

    public void Dispose() => Stop();
}
