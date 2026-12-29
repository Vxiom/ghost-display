using System.Diagnostics;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public sealed class PowerAndGameMonitorService : IDisposable
{
    private readonly object _sync = new();
    private System.Threading.Timer? _timer;
    private HashSet<string> _gameExclusions = new(StringComparer.OrdinalIgnoreCase);

    private bool _isOnBattery;
    private bool _isFullscreenGame;
    private string _activeGameName = "";
    private DateTime? _resumeEligibleSinceUtc;
    private DateTime? _acEligibleSinceUtc;

    public bool IsOnBattery => _isOnBattery;
    public bool IsFullscreenGame => _isFullscreenGame;
    public string ActiveGameName => _activeGameName;

    public event Action<bool>? BatteryStateChanged;
    public event Action<bool, string>? GameStateChanged;

    public void UpdateGameExclusions(IEnumerable<string> exclusions)
    {
        lock (_sync)
        {
            _gameExclusions = new HashSet<string>(exclusions, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Start()
    {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _isOnBattery = ReadIsOnBattery();
        _timer = new System.Threading.Timer(_ => Poll(), null, 1000, 1500);
    }

    public void Stop()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _timer?.Dispose();
        _timer = null;
    }

    public static bool ReadIsOnBattery()
    {
        if (Win32Native.GetSystemPowerStatus(out var status))
        {
            // ACLineStatus: 0 = Offline (Battery), 1 = Online (AC), 255 = Unknown
            return status.ACLineStatus == 0;
        }
        return false;
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.StatusChange)
            CheckPower();
    }

    private void Poll()
    {
        CheckPower();
        CheckFullscreenGame();
    }

    private void CheckPower()
    {
        bool nowBattery = ReadIsOnBattery();
        if (nowBattery == _isOnBattery)
        {
            _acEligibleSinceUtc = null;
            return;
        }

        if (nowBattery)
        {
            _acEligibleSinceUtc = null;
            _isOnBattery = true;
            BatteryStateChanged?.Invoke(true);
        }
        else
        {
            // 3-second debounce before reporting AC restored
            _acEligibleSinceUtc ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - _acEligibleSinceUtc.Value).TotalSeconds >= 3.0)
            {
                _acEligibleSinceUtc = null;
                _isOnBattery = false;
                BatteryStateChanged?.Invoke(false);
            }
        }
    }

    private void CheckFullscreenGame()
    {
        bool detected = DetectForegroundGame(out string procName);
        if (detected == _isFullscreenGame)
        {
            _resumeEligibleSinceUtc = null;
            return;
        }

        if (detected)
        {
            _resumeEligibleSinceUtc = null;
            _isFullscreenGame = true;
            _activeGameName = procName;
            GameStateChanged?.Invoke(true, procName);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(_activeGameName) && IsProcessStillFullscreenVisible(_activeGameName))
            {
                _resumeEligibleSinceUtc = null;
                return;
            }

            _resumeEligibleSinceUtc ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - _resumeEligibleSinceUtc.Value).TotalSeconds >= 6.0)
            {
                _resumeEligibleSinceUtc = null;
                _isFullscreenGame = false;
                _activeGameName = "";
                GameStateChanged?.Invoke(false, "");
            }
        }
    }

    private static bool IsProcessStillFullscreenVisible(string processName)
    {
        var targetPids = new HashSet<uint>();
        try
        {
            foreach (var p in Process.GetProcessesByName(processName))
            {
                try { targetPids.Add((uint)p.Id); }
                finally { p.Dispose(); }
            }
        }
        catch
        {
            return false;
        }

        if (targetPids.Count == 0)
            return false;

        bool foundFullscreen = false;
        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd))
                return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!targetPids.Contains(pid))
                return true;

            if (!Win32Native.GetWindowRect(hwnd, out var wr) || wr.Width <= 0 || wr.Height <= 0)
                return true;

            IntPtr hMon = Win32Native.MonitorFromWindow(hwnd, Win32Native.MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero)
                return true;

            var mi = new Win32Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>() };
            if (!Win32Native.GetMonitorInfoW(hMon, ref mi))
                return true;

            var winRect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
            var monRect = new MonitorRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height);
            if (monRect.Area > 0 && winRect.IntersectionArea(monRect) * 100 >= monRect.Area * 85)
            {
                foundFullscreen = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return foundFullscreen;
    }

    private bool DetectForegroundGame(out string procName)
    {
        procName = "";
        IntPtr fg = Win32Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        Win32Native.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

        string? exePath = null;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            procName = p.ProcessName;
            try { exePath = p.MainModule?.FileName; } catch { }
        }
        catch
        {
            return false;
        }

        if (!Win32Native.GetWindowRect(fg, out var wr)) return false;
        var winRect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);

        MonitorRect monRect = default;
        IntPtr hMon = Win32Native.MonitorFromWindow(fg, Win32Native.MONITOR_DEFAULTTONEAREST);
        if (hMon != IntPtr.Zero)
        {
            var mi = new Win32Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>() };
            if (Win32Native.GetMonitorInfoW(hMon, ref mi))
                monRect = new MonitorRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height);
        }

        bool d3dFs = Win32Native.SHQueryUserNotificationState(out var quns) == 0 &&
                     quns == Win32Native.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN;

        HashSet<string> exclusions;
        lock (_sync)
        {
            exclusions = new HashSet<string>(_gameExclusions, StringComparer.OrdinalIgnoreCase);
        }

        return GameDetectionRules.IsFullscreenGame(procName, exePath, winRect, monRect, d3dFs, exclusions);
    }

    public void Dispose() => Stop();
}
