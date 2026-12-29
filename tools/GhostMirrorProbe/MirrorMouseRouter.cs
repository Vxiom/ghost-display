using System.Runtime.InteropServices;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostMirrorProbe;

public sealed class MirrorMouseRouter : IDisposable
{
    private readonly MonitorRect _ghostBounds;
    private readonly MonitorRect _panelBounds;
    private readonly IReadOnlyList<MonitorRect> _externalBounds;
    private readonly Win32Native.LowLevelMouseProc _hookProc;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _hookHandle;
    private volatile bool _active;
    private bool _wasOnExternal;
    private long _lastWarpTickMs;

    public MirrorMouseRouter(
        MonitorRect ghostBounds,
        MonitorRect panelBounds,
        IReadOnlyList<MonitorRect> externalBounds)
    {
        _ghostBounds = ghostBounds;
        _panelBounds = panelBounds;
        _externalBounds = externalBounds;
        _hookProc = HookCallback;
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
            Name = "GhostMirrorProbe.MouseRouter"
        };
        _hookThread.Start();
        ready.Wait(1500);
        ready.Dispose();

        Win32Native.SetCursorPos(_ghostBounds.CenterX, _ghostBounds.CenterY);
        _wasOnExternal = false;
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

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _active && wParam == (IntPtr)Win32Native.WM_MOUSEMOVE)
        {
            var info = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);
            int x = info.pt.X;
            int y = info.pt.Y;

            if (_ghostBounds.Contains(x, y))
            {
                _wasOnExternal = false;
                return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            foreach (var ext in _externalBounds)
            {
                if (ext.Contains(x, y))
                {
                    _wasOnExternal = true;
                    return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                }
            }

            // Pointer entered the mirror viewport (Display 1) or went out of bounds
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastWarpTickMs < 180)
            {
                return (IntPtr)1;
            }

            int nx, ny;
            if (_externalBounds.Count > 0 && _panelBounds.Contains(x, y))
            {
                var firstExt = _externalBounds[0];
                if (_wasOnExternal || x >= _panelBounds.CenterX)
                {
                    // Crossed left from external monitor back onto RTX Ghost screen
                    nx = Math.Max(_ghostBounds.Left + 1, _ghostBounds.Right - 24);
                    ny = Math.Clamp(y, _ghostBounds.Top, _ghostBounds.Bottom - 1);
                    _wasOnExternal = false;
                }
                else
                {
                    // Crossed right from Ghost screen toward external monitor
                    nx = Math.Min(firstExt.Right - 2, firstExt.Left + 24);
                    ny = Math.Clamp(y, firstExt.Top, firstExt.Bottom - 1);
                    _wasOnExternal = true;
                }
                _lastWarpTickMs = nowMs;
            }
            else
            {
                nx = Math.Clamp(x, _ghostBounds.Left, _ghostBounds.Right - 1);
                ny = Math.Clamp(y, _ghostBounds.Top, _ghostBounds.Bottom - 1);
                _wasOnExternal = false;
            }

            Win32Native.SetCursorPos(nx, ny);
            return (IntPtr)1;
        }

        return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose() => Stop();
}
