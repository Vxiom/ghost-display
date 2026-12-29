using System.Diagnostics;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class WindowShepherdService : IDisposable
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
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
        "TaskListThumbnailWnd"
    };

    private static readonly HashSet<string> ShellFlyoutProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost",
        "SearchHost",
        "ShellExperienceHost"
    };

    private sealed class ShepherdRescueState
    {
        public int Count;
        public long WindowStartMs;
        public long LastRescueMs;
        public long BackoffUntilMs;
    }

    private readonly object _sync = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly Win32Native.WinEventDelegate _winEventProc;
    private readonly Dictionary<IntPtr, ShepherdRescueState> _rescueHistory = new();

    private IntPtr _hookShow;
    private IntPtr _hookForeground;
    private IntPtr _hookMoveEnd;
    private IntPtr _hookLocation;
    private IntPtr _hookUncloaked;
    private System.Threading.Timer? _sweepTimer;
    private bool _running;

    private MonitorRect _ghostBounds;
    private List<MonitorRect> _physicalBounds = new();
    private MonitorRect _targetMonitorBounds;
    private MonitorRect _targetWorkArea;

    private HashSet<uint> _shellFlyoutPids = new();
    private DateTime _lastPidRefreshUtc = DateTime.MinValue;

    public int RescuedCount { get; private set; }
    public int ShellFlyoutsRescuedCount { get; private set; }

    public event Action<string, string>? WindowRescued;

    public WindowShepherdService()
    {
        _winEventProc = OnWinEvent;
    }

    public void UpdateBounds(
        MonitorRect ghostBounds,
        IReadOnlyList<MonitorRect> physicalBounds,
        MonitorRect targetMonitorBounds,
        MonitorRect targetWorkArea)
    {
        lock (_sync)
        {
            _ghostBounds = ghostBounds;
            _physicalBounds = new List<MonitorRect>(physicalBounds);
            _targetMonitorBounds = targetMonitorBounds;
            _targetWorkArea = targetWorkArea;
        }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        RefreshShellFlyoutPids(force: true);

        uint flags = Win32Native.WINEVENT_OUTOFCONTEXT | Win32Native.WINEVENT_SKIPOWNPROCESS;
        _hookShow = Win32Native.SetWinEventHook(
            Win32Native.EVENT_OBJECT_SHOW, Win32Native.EVENT_OBJECT_SHOW,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _hookForeground = Win32Native.SetWinEventHook(
            Win32Native.EVENT_SYSTEM_FOREGROUND, Win32Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _hookMoveEnd = Win32Native.SetWinEventHook(
            Win32Native.EVENT_SYSTEM_MOVESIZEEND, Win32Native.EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _hookLocation = Win32Native.SetWinEventHook(
            Win32Native.EVENT_OBJECT_LOCATIONCHANGE, Win32Native.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _hookUncloaked = Win32Native.SetWinEventHook(
            Win32Native.EVENT_OBJECT_UNCLOAKED, Win32Native.EVENT_OBJECT_UNCLOAKED,
            IntPtr.Zero, _winEventProc, 0, 0, flags);

        _sweepTimer = new System.Threading.Timer(_ => SweepAllWindows(), null, 300, 1500);
    }

    public void Stop()
    {
        _running = false;
        _sweepTimer?.Dispose();
        _sweepTimer = null;
        lock (_sync)
            _rescueHistory.Clear();

        if (_hookShow != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookShow); _hookShow = IntPtr.Zero; }
        if (_hookForeground != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookForeground); _hookForeground = IntPtr.Zero; }
        if (_hookMoveEnd != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookMoveEnd); _hookMoveEnd = IntPtr.Zero; }
        if (_hookLocation != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookLocation); _hookLocation = IntPtr.Zero; }
        if (_hookUncloaked != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookUncloaked); _hookUncloaked = IntPtr.Zero; }
    }

    public void SweepAllWindows()
    {
        if (!_running) return;
        RefreshShellFlyoutPids(force: false);
        Win32Native.EnumWindows((hwnd, _) =>
        {
            TryRescueWindow(hwnd, 0);
            return true;
        }, IntPtr.Zero);
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_running || hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;

        if (eventType == Win32Native.EVENT_OBJECT_LOCATIONCHANGE)
        {
            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!IsCachedShellFlyoutPid(pid)) return;
        }

        TryRescueWindow(hwnd, eventType);
    }

    private void TryRescueWindow(IntPtr hwnd, uint eventType)
    {
        if (!Win32Native.IsWindow(hwnd) || !Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd))
            return;

        if (hwnd == Win32Native.GetShellWindow()) return;

        Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownPid || pid == 0) return;

        long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
        if ((style & Win32Native.WS_CHILD) != 0) return;

        if (Win32Native.IsWindowCloaked(hwnd)) return;

        bool isShellFlyout = IsShellFlyoutPid(pid, allowLookup: eventType != Win32Native.EVENT_OBJECT_LOCATIONCHANGE);
        if (!isShellFlyout)
        {
            long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Win32Native.WS_EX_TOOLWINDOW) != 0) return;

            string cls = Win32Native.GetClassName(hwnd);
            if (string.IsNullOrEmpty(cls) || IgnoredClasses.Contains(cls)) return;
        }

        if (!Win32Native.GetWindowRect(hwnd, out var wr)) return;
        var winRect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
        if (winRect.Width < 40 || winRect.Height < 30) return;

        MonitorRect ghost, targetMon, targetWork;
        List<MonitorRect> physicals;
        lock (_sync)
        {
            ghost = _ghostBounds;
            physicals = _physicalBounds;
            targetMon = _targetMonitorBounds;
            targetWork = _targetWorkArea;
        }

        if (ghost.IsEmpty || targetWork.IsEmpty) return;
        if (!WindowRectMapper.ShouldRescue(winRect, ghost, physicals)) return;

        long nowMs = Environment.TickCount64;
        lock (_sync)
        {
            if (!_rescueHistory.TryGetValue(hwnd, out var st))
            {
                st = new ShepherdRescueState { WindowStartMs = nowMs };
                _rescueHistory[hwnd] = st;
            }

            if (st.BackoffUntilMs > nowMs || (st.LastRescueMs > 0 && (nowMs - st.LastRescueMs) < 1000))
                return;

            if ((nowMs - st.WindowStartMs) > 10_000)
            {
                st.WindowStartMs = nowMs;
                st.Count = 0;
            }

            st.Count++;
            st.LastRescueMs = nowMs;
            if (st.Count >= 4)
            {
                st.BackoffUntilMs = nowMs + 15_000;
                return;
            }
        }

        if (isShellFlyout)
        {
            var destMon = targetMon.IsEmpty ? targetWork : targetMon;
            var mapped = WindowRectMapper.MapShellFlyoutToMonitor(winRect, ghost, destMon);
            Win32Native.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                mapped.Left,
                mapped.Top,
                0,
                0,
                Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
            ShellFlyoutsRescuedCount++;
            return;
        }

        var destBounds = targetMon.IsEmpty ? targetWork : targetMon;
        bool moved = MirrorDisplayService.MoveWindowNonBlocking(hwnd, ghost, destBounds, wr);
        if (!moved)
            return;

        RescuedCount++;
        string title = Win32Native.GetWindowText(hwnd);
        string procName = "App";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            procName = p.ProcessName;
        }
        catch { }

        WindowRescued?.Invoke(procName, string.IsNullOrWhiteSpace(title) ? procName : title);
    }

    private bool IsCachedShellFlyoutPid(uint pid)
    {
        lock (_sync)
        {
            return _shellFlyoutPids.Contains(pid);
        }
    }

    private bool IsShellFlyoutPid(uint pid, bool allowLookup)
    {
        lock (_sync)
        {
            if (_shellFlyoutPids.Contains(pid))
                return true;
        }

        if (!allowLookup) return false;

        try
        {
            using var p = Process.GetProcessById((int)pid);
            if (ShellFlyoutProcesses.Contains(p.ProcessName))
            {
                lock (_sync)
                {
                    _shellFlyoutPids.Add(pid);
                }
                return true;
            }
        }
        catch { }

        return false;
    }

    private void RefreshShellFlyoutPids(bool force)
    {
        if (!force && (DateTime.UtcNow - _lastPidRefreshUtc).TotalSeconds < 4.0)
            return;

        var set = new HashSet<uint>();
        foreach (string name in ShellFlyoutProcesses)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    using (p)
                    {
                        set.Add((uint)p.Id);
                    }
                }
            }
            catch { }
        }

        lock (_sync)
        {
            _shellFlyoutPids = set;
            _lastPidRefreshUtc = DateTime.UtcNow;
        }
    }

    public static MonitorRect GetWorkAreaForPoint(int x, int y, MonitorRect fallback)
    {
        var pt = new Win32Native.POINT { X = x, Y = y };
        IntPtr hMon = Win32Native.MonitorFromPoint(pt, Win32Native.MONITOR_DEFAULTTONEAREST);
        if (hMon != IntPtr.Zero)
        {
            var mi = new Win32Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>() };
            if (Win32Native.GetMonitorInfoW(hMon, ref mi))
                return new MonitorRect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Width, mi.rcWork.Height);
        }
        return fallback;
    }

    public void Dispose() => Stop();
}
