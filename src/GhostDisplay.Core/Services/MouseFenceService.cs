using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class MouseFenceService : IDisposable
{
    private readonly object _sync = new();
    private readonly Win32Native.LowLevelMouseProc _hookProc;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _hookHandle;
    private volatile bool _active;

    private MonitorRect _ghostBounds;
    private List<MonitorRect> _physicalBounds = new();

    public MouseFenceService()
    {
        _hookProc = HookCallback;
    }

    public void UpdateBounds(MonitorRect ghostBounds, IReadOnlyList<MonitorRect> physicalBounds)
    {
        lock (_sync)
        {
            _ghostBounds = ghostBounds;
            _physicalBounds = new List<MonitorRect>(physicalBounds);
        }
    }

    public void Start()
    {
        if (_active) return;
        _active = true;

        var ready = new ManualResetEventSlim(false);
        _hookThread = new Thread(() =>
        {
            _hookThreadId = Win32Native.GetCurrentThreadId();
            IntPtr hMod = Win32Native.GetModuleHandleW(null);
            _hookHandle = Win32Native.SetWindowsHookExW(Win32Native.WH_MOUSE_LL, _hookProc, hMod, 0);
            ready.Set();

            while (_active && Win32Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                Win32Native.TranslateMessage(ref msg);
                Win32Native.DispatchMessageW(ref msg);
            }

            if (_hookHandle != IntPtr.Zero)
            {
                Win32Native.UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
        })
        {
            IsBackground = true,
            Name = "GhostDisplay.MouseFence"
        };
        _hookThread.Start();
        ready.Wait(1500);
        ready.Dispose();

        WarpCursorToPhysicalIfInGhost();
    }

    public void Stop()
    {
        _active = false;
        if (_hookThreadId != 0)
        {
            Win32Native.PostThreadMessageW(_hookThreadId, Win32Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _hookThread?.Join(800);
            _hookThread = null;
            _hookThreadId = 0;
        }
    }

    public void WarpCursorToPhysicalIfInGhost()
    {
        if (!Win32Native.GetCursorPos(out var pt)) return;

        MonitorRect ghost;
        List<MonitorRect> phys;
        lock (_sync)
        {
            ghost = _ghostBounds;
            phys = _physicalBounds;
        }

        if (phys.Count == 0 || !ghost.Contains(pt.X, pt.Y)) return;

        var (nx, ny, clamped) = MouseFenceMath.ClampToPhysical(pt.X, pt.Y, ghost, phys);
        if (clamped)
            Win32Native.SetCursorPos(nx, ny);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _active && wParam == (IntPtr)Win32Native.WM_MOUSEMOVE)
        {
            bool ctrlDown = (Win32Native.GetAsyncKeyState(Win32Native.VK_CONTROL) & 0x8000) != 0;
            bool altDown = (Win32Native.GetAsyncKeyState(Win32Native.VK_MENU) & 0x8000) != 0;
            if (!(ctrlDown && altDown))
            {
                var info = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);
                MonitorRect ghost;
                List<MonitorRect> phys;
                lock (_sync)
                {
                    ghost = _ghostBounds;
                    phys = _physicalBounds;
                }

                if (!ghost.IsEmpty && phys.Count > 0 && ghost.Contains(info.pt.X, info.pt.Y))
                {
                    var (nx, ny, clamped) = MouseFenceMath.ClampToPhysical(info.pt.X, info.pt.Y, ghost, phys);
                    if (clamped)
                    {
                        Win32Native.SetCursorPos(nx, ny);
                        return (IntPtr)1;
                    }
                }
            }
        }
        return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose() => Stop();
}
