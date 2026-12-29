using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class MirrorMouseRouter : IDisposable
{
    private readonly IReadOnlyList<MonitorRect> _interactiveBounds;
    private readonly (MonitorRect Virtual, MonitorRect Physical)[] _mirrorPairs;
    private readonly MonitorRect[] _physicalBounds;
    private readonly Action? _onScreenshotShortcut;
    private Action? _onCursorHandoffWake;
    private readonly Win32Native.LowLevelMouseProc _hookProc;
    private readonly Win32Native.LowLevelKeyboardProc _kbHookProc;
    private readonly object _stateLock = new();

    private Thread? _hookThread;
    private Thread? _workerThread;
    private AutoResetEvent? _workerSignal;
    private GlassCursorOverlay? _cursorOverlay;
    private uint _hookThreadId;
    private IntPtr _hookHandle;
    private IntPtr _kbHookHandle;
    private volatile bool _active;
    private volatile bool _portalsPaused;
    private volatile bool _screenshotOverlayActive;
    private volatile bool _hasExplicitGlassRegions;
    private volatile BridgedGlassRegion[] _glassRegions = Array.Empty<BridgedGlassRegion>();

    private bool _inMsgClick;
    private BridgedGlassRegion _msgClickRegion;
    private long _msgClickStartMs;
    private long _msgClickLastActivityMs;
    private int _msgClickMkMask;
    private long _lastMsgDragForwardMs;
    private readonly Queue<(BridgedGlassRegion Region, int PhysX, int PhysY, int Msg, int MkMask, bool IsDown)> _pendingMsgMouseEvents = new();
    private (BridgedGlassRegion Region, int PhysX, int PhysY, int MkMask)? _pendingMsgDragMove;
    private IntPtr _capturedMsgTargetHwnd;

    private bool _inHoverPortal;
    private BridgedGlassRegion _hoverPortalRegion;
    private long _hoverPortalEnterMs;
    private long _hoverPortalGraceUntilMs;
    private long _hoverExitCooldownUntilMs;
    private (int X, int Y) _latestVirtualPt;
    private long _lastHoverProbeMs;
    private long _lastHoverStayCheckMs;
    private int _hoverStayMissCount;
    private long _hoverStayFirstMissMs;

    private (BridgedGlassRegion Region, int PhysX, int PhysY)? _pendingHoverEntryProbe;
    private (BridgedGlassRegion Region, int PhysX, int PhysY)? _pendingHoverStayCheck;
    private (int VirtX, int VirtY)? _pendingHoverExitWarp;
    private (IntPtr Hwnd, int PhysX, int PhysY)? _pendingHoverForward;
    private IntPtr _pendingHoverLeaveHwnd;
    private IntPtr _lastHoverHwnd;
    private long _lastHoverForwardMs;
    private readonly Dictionary<IntPtr, long> _hoverPortalExcludedUntil = new();
    private (IntPtr Hwnd, int Msg, IntPtr WParam, int PhysX, int PhysY)? _pendingWheelForward;
    private (int X, int Y)? _pendingCursorClampWarp;
    private long _lastEscapeLogMs;
    private long _lastMoveWakeMs;

    public MirrorMouseRouter(
        IReadOnlyList<MonitorRect> interactiveBounds,
        IReadOnlyList<(MonitorRect Virtual, MonitorRect Physical)>? mirrorPairs = null,
        Action? onScreenshotShortcut = null)
    {
        _interactiveBounds = interactiveBounds;
        _mirrorPairs = mirrorPairs is { Count: > 0 }
            ? mirrorPairs.ToArray()
            : Array.Empty<(MonitorRect Virtual, MonitorRect Physical)>();
        _physicalBounds = _mirrorPairs
            .Select(p => p.Physical)
            .Where(b => !b.IsEmpty)
            .ToArray();
        _onScreenshotShortcut = onScreenshotShortcut;
        _hookProc = HookCallback;
        _kbHookProc = KeyboardHookCallback;
    }

    public void AttachCursorOverlay(GlassCursorOverlay? overlay)
    {
        _cursorOverlay = overlay;
    }

    public void SetCursorHandoffWakeCallback(Action? callback)
    {
        _onCursorHandoffWake = callback;
    }

    public void UpdateGlassRegions(IReadOnlyList<BridgedGlassRegion> regions)
    {
        _hasExplicitGlassRegions = true;
        _glassRegions = regions.Count == 0 ? Array.Empty<BridgedGlassRegion>() : regions.ToArray();
    }

    public void UpdatePortals(IReadOnlyList<GlassPortalRect> portals)
    {
        if (_hasExplicitGlassRegions)
            return;

        if (portals.Count == 0)
        {
            _glassRegions = Array.Empty<BridgedGlassRegion>();
            return;
        }

        var converted = new BridgedGlassRegion[portals.Count];
        for (int i = 0; i < portals.Count; i++)
        {
            var p = portals[i];
            converted[i] = new BridgedGlassRegion(
                p.Hwnd,
                p.ProcessId,
                p.VirtualShadow,
                p.PhysicalTarget,
                p.VirtualMonitor,
                p.PhysicalMonitor,
                p.OffsetX,
                p.OffsetY,
                IsInteractive: true);
        }
        _glassRegions = converted;
    }

    public void RefreshHookOrder()
    {
        uint tid = _hookThreadId;
        if (_active && tid != 0)
            Win32Native.PostThreadMessageW(tid, (uint)Win32Native.WM_APP_REFRESH_HOOK, IntPtr.Zero, IntPtr.Zero);
    }

    public void SetPortalsPaused(bool paused)
    {
        _portalsPaused = paused;
        if (!paused)
            return;

        bool wasOnPhysical;
        BridgedGlassRegion region;
        lock (_stateLock)
        {
            wasOnPhysical = _inHoverPortal;
            region = _hoverPortalRegion;
            ClearAllPendingStateUnsafe();
        }

        _cursorOverlay?.SetClickWarpActive(false);

        if (wasOnPhysical &&
            Win32Native.GetCursorPos(out var pt) &&
            !MirrorMouseRouterMath.IsPointInsideAnyBounds(pt.X, pt.Y, _interactiveBounds))
        {
            var (vx, vy) = PortalLatchMath.MapPhysicalExitToVirtual(pt.X, pt.Y, region, _interactiveBounds);
            Win32Native.SetCursorPos(vx, vy);
            _cursorOverlay?.NotifyCursorMoved();
        }
    }

    public void SetScreenshotOverlayActive(bool active)
    {
        bool wasActive = _screenshotOverlayActive;
        if (wasActive == active)
            return;

        _screenshotOverlayActive = active;
        lock (_stateLock)
            ClearAllPendingStateUnsafe();
        _cursorOverlay?.SetClickWarpActive(false);

        if (!_active || _mirrorPairs.Length == 0)
            return;

        if (active)
        {
            if (Win32Native.GetCursorPos(out var pt) &&
                MirrorMouseRouterMath.IsPointInsideAnyBounds(pt.X, pt.Y, _interactiveBounds) &&
                ScreenshotOverlayMath.MapVirtualPointToPhysical(pt.X, pt.Y, _mirrorPairs, out int px, out int py))
            {
                Win32Native.SetCursorPos(px, py);
            }
            _onCursorHandoffWake?.Invoke();
            AppLogger.Info("Mirror", "Screenshot overlay active — handed cursor to physical display");
        }
        else
        {
            if (Win32Native.GetCursorPos(out var pt) &&
                ScreenshotOverlayMath.MapPhysicalPointToVirtual(pt.X, pt.Y, _mirrorPairs, out int vx, out int vy))
            {
                Win32Native.SetCursorPos(vx, vy);
            }
            else if (_interactiveBounds.Count > 0 &&
                     Win32Native.GetCursorPos(out var ptFallback) &&
                     !MirrorMouseRouterMath.IsPointInsideAnyBounds(ptFallback.X, ptFallback.Y, _interactiveBounds))
            {
                var (cx, cy, _) = MirrorMouseRouterMath.ClampToInteractiveBounds(ptFallback.X, ptFallback.Y, _interactiveBounds);
                Win32Native.SetCursorPos(cx, cy);
            }
            AppLogger.Info("Mirror", "Screenshot overlay closed — returned cursor to virtual display");
        }
    }

    public void Start()
    {
        if (_active) return;
        _active = true;

        _workerSignal = new AutoResetEvent(false);
        _workerThread = new Thread(BridgeWorker)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "GhostDisplay.GlassPortalWorker"
        };
        _workerThread.Start();

        var ready = new ManualResetEventSlim(false);
        _hookThread = new Thread(() =>
        {
            Win32Native.PinCurrentThreadToPcoresAndMmcss("Games", out IntPtr mmcssHandle);
            _hookThreadId = Win32Native.GetCurrentThreadId();
            IntPtr hMod = Win32Native.GetModuleHandleW(null);
            _hookHandle = Win32Native.SetWindowsHookExW(Win32Native.WH_MOUSE_LL, _hookProc, hMod, 0);
            _kbHookHandle = Win32Native.SetWindowsHookExW(Win32Native.WH_KEYBOARD_LL, _kbHookProc, hMod, 0);
            ready.Set();

            while (_active && Win32Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == Win32Native.WM_APP_REFRESH_HOOK && _active)
                {
                    if (_hookHandle != IntPtr.Zero)
                        Win32Native.UnhookWindowsHookEx(_hookHandle);
                    _hookHandle = Win32Native.SetWindowsHookExW(Win32Native.WH_MOUSE_LL, _hookProc, hMod, 0);
                    if (_kbHookHandle != IntPtr.Zero)
                        Win32Native.UnhookWindowsHookEx(_kbHookHandle);
                    _kbHookHandle = Win32Native.SetWindowsHookExW(Win32Native.WH_KEYBOARD_LL, _kbHookProc, hMod, 0);
                    continue;
                }
                Win32Native.TranslateMessage(ref msg);
                Win32Native.DispatchMessageW(ref msg);
            }

            if (_hookHandle != IntPtr.Zero)
            {
                Win32Native.UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
            if (_kbHookHandle != IntPtr.Zero)
            {
                Win32Native.UnhookWindowsHookEx(_kbHookHandle);
                _kbHookHandle = IntPtr.Zero;
            }
            Win32Native.RevertMmcss(mmcssHandle);
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Highest,
            Name = "GhostDisplay.MirrorMouseRouter"
        };
        _hookThread.Start();
        ready.Wait(1500);
        ready.Dispose();

        if (_interactiveBounds.Count > 0 && Win32Native.GetCursorPos(out var pt))
        {
            var (nx, ny, outside) = MirrorMouseRouterMath.ClampToInteractiveBounds(pt.X, pt.Y, _interactiveBounds);
            if (outside)
                Win32Native.SetCursorPos(nx, ny);
        }
        else if (_interactiveBounds.Count > 0)
        {
            Win32Native.SetCursorPos(_interactiveBounds[0].CenterX, _interactiveBounds[0].CenterY);
        }
    }

    public void Stop()
    {
        bool wasOnPhysical;
        BridgedGlassRegion region;
        lock (_stateLock)
        {
            wasOnPhysical = _inHoverPortal;
            region = _hoverPortalRegion;
            ClearAllPendingStateUnsafe();
        }

        _cursorOverlay?.SetClickWarpActive(false);
        _active = false;
        _glassRegions = Array.Empty<BridgedGlassRegion>();

        try { _workerSignal?.Set(); } catch { }
        _workerThread?.Join(800);
        _workerThread = null;
        _workerSignal?.Dispose();
        _workerSignal = null;

        if (_hookThreadId != 0)
        {
            Win32Native.PostThreadMessageW(_hookThreadId, Win32Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _hookThread?.Join(800);
            _hookThread = null;
            _hookThreadId = 0;
        }

        if (wasOnPhysical &&
            _interactiveBounds.Count > 0 &&
            Win32Native.GetCursorPos(out var pt) &&
            !MirrorMouseRouterMath.IsPointInsideAnyBounds(pt.X, pt.Y, _interactiveBounds))
        {
            var (vx, vy) = PortalLatchMath.MapPhysicalExitToVirtual(pt.X, pt.Y, region, _interactiveBounds);
            Win32Native.SetCursorPos(vx, vy);
        }
    }

    private void ClearAllPendingStateUnsafe()
    {
        _inMsgClick = false;
        _msgClickRegion = default;
        _msgClickStartMs = 0;
        _msgClickLastActivityMs = 0;
        _msgClickMkMask = 0;
        _pendingMsgMouseEvents.Clear();
        _pendingMsgDragMove = null;
        _capturedMsgTargetHwnd = IntPtr.Zero;
        _inHoverPortal = false;
        _hoverPortalRegion = default;
        _hoverPortalEnterMs = 0;
        _hoverPortalGraceUntilMs = 0;
        _hoverExitCooldownUntilMs = 0;
        _pendingHoverEntryProbe = null;
        _pendingHoverStayCheck = null;
        _pendingHoverExitWarp = null;
        _hoverStayMissCount = 0;
        _hoverStayFirstMissMs = 0;
        _pendingHoverForward = null;
        _pendingHoverLeaveHwnd = IntPtr.Zero;
        _lastHoverHwnd = IntPtr.Zero;
        _hoverPortalExcludedUntil.Clear();
        _pendingWheelForward = null;
        _pendingCursorClampWarp = null;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _active)
        {
            int msg = wParam.ToInt32();
            if (msg is Win32Native.WM_KEYDOWN or Win32Native.WM_SYSKEYDOWN)
            {
                var kb = Marshal.PtrToStructure<Win32Native.KBDLLHOOKSTRUCT>(lParam);
                if ((kb.flags & Win32Native.LLKHF_INJECTED) == 0)
                {
                    int vk = unchecked((int)kb.vkCode);
                    if (vk == Win32Native.VK_S || vk == Win32Native.VK_SNAPSHOT)
                    {
                        bool winDown = (Win32Native.GetAsyncKeyState(Win32Native.VK_LWIN) & 0x8000) != 0 ||
                                       (Win32Native.GetAsyncKeyState(Win32Native.VK_RWIN) & 0x8000) != 0;
                        bool shiftDown = (Win32Native.GetAsyncKeyState(Win32Native.VK_SHIFT) & 0x8000) != 0 ||
                                         (Win32Native.GetAsyncKeyState(Win32Native.VK_LSHIFT) & 0x8000) != 0 ||
                                         (Win32Native.GetAsyncKeyState(Win32Native.VK_RSHIFT) & 0x8000) != 0;
                        if (ScreenshotHotkeyMath.IsScreenshotShortcut(vk, winDown, shiftDown))
                            _onScreenshotShortcut?.Invoke();
                    }
                }
            }
        }

        return Win32Native.CallNextHookEx(_kbHookHandle, nCode, wParam, lParam);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_active)
            return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        int msg = wParam.ToInt32();
        bool isMove = msg == Win32Native.WM_MOUSEMOVE;
        bool isDown = msg is Win32Native.WM_LBUTTONDOWN or Win32Native.WM_RBUTTONDOWN or Win32Native.WM_MBUTTONDOWN;
        bool isUp = msg is Win32Native.WM_LBUTTONUP or Win32Native.WM_RBUTTONUP or Win32Native.WM_MBUTTONUP;
        bool isWheel = msg is Win32Native.WM_MOUSEWHEEL or Win32Native.WM_MOUSEHWHEEL;

        if (!isMove && !isDown && !isUp && !isWheel)
            return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        var info = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);

        if ((info.flags & (Win32Native.LLMHF_INJECTED | Win32Native.LLMHF_LOWER_IL_INJECTED)) != 0)
        {
            bool allowPhysicalInjected;
            lock (_stateLock)
                allowPhysicalInjected = _screenshotOverlayActive || _inHoverPortal || _inMsgClick;

            if (!allowPhysicalInjected &&
                isMove &&
                _physicalBounds.Length > 0 &&
                _interactiveBounds.Count > 0 &&
                MirrorMouseRouterMath.IsPointInsideAnyBounds(info.pt.X, info.pt.Y, _physicalBounds))
            {
                var (cx, cy, _) = MirrorMouseRouterMath.ClampToInteractiveBounds(info.pt.X, info.pt.Y, _interactiveBounds);
                lock (_stateLock)
                    _pendingCursorClampWarp = (cx, cy);
                SignalWorker();
                return (IntPtr)1;
            }
            return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        bool ctrlDown = (Win32Native.GetAsyncKeyState(Win32Native.VK_CONTROL) & 0x8000) != 0;
        bool altDown = (Win32Native.GetAsyncKeyState(Win32Native.VK_MENU) & 0x8000) != 0;
        if (ctrlDown && altDown)
            return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        if (_screenshotOverlayActive)
        {
            if (isMove && _physicalBounds.Length > 0)
            {
                var (px, py, outsidePhys) = MirrorMouseRouterMath.ClampToInteractiveBounds(info.pt.X, info.pt.Y, _physicalBounds);
                if (outsidePhys)
                {
                    lock (_stateLock)
                        _pendingCursorClampWarp = (px, py);
                    SignalWorker();
                    return (IntPtr)1;
                }
            }
            return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        if (isMove && _glassRegions.Length > 0)
            _cursorOverlay?.NotifyCursorMoved();

        long now = Environment.TickCount64;
        if (isMove && now - _lastMoveWakeMs >= 16)
        {
            _lastMoveWakeMs = now;
            _onCursorHandoffWake?.Invoke();
        }

        bool inMsgClick;
        BridgedGlassRegion msgClickRegion;
        int msgClickMkMask;
        lock (_stateLock)
        {
            inMsgClick = _inMsgClick;
            msgClickRegion = _msgClickRegion;
            msgClickMkMask = _msgClickMkMask;
        }

        if (inMsgClick)
        {
            if (isMove)
            {
                if (now - _lastMsgDragForwardMs >= 4)
                {
                    _lastMsgDragForwardMs = now;
                    var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, msgClickRegion);
                    lock (_stateLock)
                    {
                        _msgClickLastActivityMs = now;
                        _pendingMsgDragMove = (msgClickRegion, px, py, msgClickMkMask);
                    }
                    SignalWorker();
                }
            }
            else if (isDown)
            {
                int mkBit = GetMkButtonBit(msg);
                var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, msgClickRegion);
                lock (_stateLock)
                {
                    _msgClickMkMask |= mkBit;
                    _msgClickLastActivityMs = now;
                    _pendingMsgMouseEvents.Enqueue((msgClickRegion, px, py, msg, _msgClickMkMask, IsDown: true));
                }
                SignalWorker();
                return (IntPtr)1;
            }
            else if (isUp)
            {
                int mkBit = GetMkButtonBit(msg);
                var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, msgClickRegion);
                lock (_stateLock)
                {
                    _msgClickMkMask &= ~mkBit;
                    _msgClickLastActivityMs = now;
                    _pendingMsgMouseEvents.Enqueue((msgClickRegion, px, py, msg, _msgClickMkMask, IsDown: false));
                    if (_msgClickMkMask == 0)
                    {
                        _inMsgClick = false;
                        _msgClickRegion = default;
                        _pendingMsgDragMove = null;
                    }
                }
                SignalWorker();
                return (IntPtr)1;
            }
        }

        bool inHoverPortal;
        BridgedGlassRegion hoverPortalRegion;
        long hoverEnterMs;
        long hoverGraceUntilMs;
        lock (_stateLock)
        {
            inHoverPortal = _inHoverPortal;
            hoverPortalRegion = _hoverPortalRegion;
            hoverEnterMs = _hoverPortalEnterMs;
            hoverGraceUntilMs = _hoverPortalGraceUntilMs;
        }

        if (inHoverPortal)
        {
            // Note: avoid IsRegionWindowAlive() here – it calls IsWindow/IsWindowVisible/IsIconic (Win32).
            // A dead window is rare; the BridgeWorker (via hoverStayCheck every 25ms) will catch it safely.
            if (_portalsPaused || hoverPortalRegion.Hwnd == IntPtr.Zero)
            {
                var exitPt = PortalLatchMath.MapPhysicalExitToVirtual(info.pt.X, info.pt.Y, hoverPortalRegion, _interactiveBounds);
                lock (_stateLock)
                {
                    _inHoverPortal = false;
                    _hoverPortalRegion = default;
                    _hoverPortalGraceUntilMs = 0;
                    _hoverExitCooldownUntilMs = now + 200;
                    _pendingHoverStayCheck = null;
                    _pendingHoverExitWarp = exitPt;
                }
                _cursorOverlay?.SetClickWarpActive(false);
                SignalWorker();
                return (IntPtr)1;
            }

            if (isMove)
            {
                if (now < hoverGraceUntilMs &&
                    !hoverPortalRegion.PhysicalMonitor.IsEmpty &&
                    !hoverPortalRegion.PhysicalMonitor.Contains(info.pt.X, info.pt.Y))
                {
                    var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, hoverPortalRegion);
                    lock (_stateLock)
                    {
                        _pendingCursorClampWarp = (px, py);
                    }
                    SignalWorker();
                    return (IntPtr)1;
                }

                if (hoverGraceUntilMs != 0 &&
                    (hoverPortalRegion.PhysicalMonitor.IsEmpty || hoverPortalRegion.PhysicalMonitor.Contains(info.pt.X, info.pt.Y)))
                {
                    lock (_stateLock)
                        _hoverPortalGraceUntilMs = 0;
                }

                if (IsAnyMouseButtonDown())
                {
                    if (!hoverPortalRegion.PhysicalMonitor.IsEmpty &&
                        !hoverPortalRegion.PhysicalMonitor.Contains(info.pt.X, info.pt.Y))
                    {
                        int clampedX = Math.Clamp(info.pt.X, hoverPortalRegion.PhysicalMonitor.Left, hoverPortalRegion.PhysicalMonitor.Right - 1);
                        int clampedY = Math.Clamp(info.pt.Y, hoverPortalRegion.PhysicalMonitor.Top, hoverPortalRegion.PhysicalMonitor.Bottom - 1);
                        lock (_stateLock)
                            _pendingCursorClampWarp = (clampedX, clampedY);
                        SignalWorker();
                        return (IntPtr)1;
                    }
                    return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                }

                // Use cached PhysicalTarget – no Win32 calls allowed in LL hook on every mouse-move.
                // BridgeWorker refreshes _hoverPortalRegion via hoverStayCheck every 25ms.
                var cachedTarget = hoverPortalRegion.PhysicalTarget;
                bool topBezel = !hoverPortalRegion.PhysicalMonitor.IsEmpty &&
                                info.pt.Y < hoverPortalRegion.PhysicalMonitor.Top &&
                                info.pt.X >= cachedTarget.Left - 8 &&
                                info.pt.X < cachedTarget.Right + 8;
                bool insideCachedRect = !cachedTarget.IsEmpty &&
                                       info.pt.X >= cachedTarget.Left - 8 &&
                                       info.pt.X < cachedTarget.Right + 8 &&
                                       info.pt.Y >= cachedTarget.Top - 8 &&
                                       info.pt.Y < cachedTarget.Bottom + 8;

                if (!topBezel && !insideCachedRect)
                {
                    var exitPt = PortalLatchMath.MapPhysicalExitToVirtual(info.pt.X, info.pt.Y, hoverPortalRegion, _interactiveBounds);
                    lock (_stateLock)
                    {
                        _inHoverPortal = false;
                        _hoverPortalRegion = default;
                        _hoverPortalGraceUntilMs = 0;
                        _hoverExitCooldownUntilMs = now + 200;
                        _pendingHoverStayCheck = null;
                        _pendingHoverExitWarp = exitPt;
                        _hoverStayMissCount = 0;
                    }
                    _cursorOverlay?.SetClickWarpActive(false);
                    SignalWorker();
                    return (IntPtr)1;
                }

                if (now - _lastHoverStayCheckMs >= 25 && now - hoverEnterMs >= 300)
                {
                    _lastHoverStayCheckMs = now;
                    lock (_stateLock)
                        _pendingHoverStayCheck = (hoverPortalRegion, info.pt.X, info.pt.Y);
                    SignalWorker();
                }

                return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        // Virtual monitor routing + HTCLIENT-gated Hover Portal onto P1 for native Glass hover/hand/click states
        if (!_portalsPaused)
        {
            if (isMove)
            {
                BridgedGlassRegion entryCandidate = default;
                bool hasHoverEntry = now >= _hoverExitCooldownUntilMs &&
                                     !IsAnyMouseButtonDown() &&
                                     TryFindHoverEntryCandidatePure(info.pt.X, info.pt.Y, out entryCandidate);

                bool entryExcluded = false;
                lock (_stateLock)
                {
                    _latestVirtualPt = (info.pt.X, info.pt.Y);
                    if (hasHoverEntry &&
                        _hoverPortalExcludedUntil.TryGetValue(entryCandidate.Hwnd, out long untilMs) &&
                        untilMs > now)
                    {
                        entryExcluded = true;
                    }
                }

                if (hasHoverEntry && !entryExcluded)
                {
                    if (now - _lastHoverProbeMs >= 25)
                    {
                        _lastHoverProbeMs = now;
                        var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, entryCandidate);
                        lock (_stateLock)
                            _pendingHoverEntryProbe = (entryCandidate, px, py);
                        SignalWorker();
                    }
                }
                else if (TryFindInteractiveGlassRegionPure(info.pt.X, info.pt.Y, out var hoverRegion))
                {
                    if (now - _lastHoverForwardMs >= 8)
                    {
                        _lastHoverForwardMs = now;
                        var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, hoverRegion);
                        lock (_stateLock)
                        {
                            _pendingHoverForward = (hoverRegion.Hwnd, px, py);
                            if (_lastHoverHwnd != IntPtr.Zero && _lastHoverHwnd != hoverRegion.Hwnd)
                                _pendingHoverLeaveHwnd = _lastHoverHwnd;
                            _lastHoverHwnd = hoverRegion.Hwnd;
                        }
                        SignalWorker();
                    }
                }
                else
                {
                    IntPtr prevHover;
                    lock (_stateLock)
                    {
                        _pendingHoverEntryProbe = null;
                        prevHover = _lastHoverHwnd;
                        if (prevHover != IntPtr.Zero)
                        {
                            _pendingHoverLeaveHwnd = prevHover;
                            _lastHoverHwnd = IntPtr.Zero;
                        }
                    }
                    if (prevHover != IntPtr.Zero)
                        SignalWorker();
                }
            }
            else if (isWheel)
            {
                if (TryFindInteractiveGlassRegionPure(info.pt.X, info.pt.Y, out var wheelRegion))
                {
                    var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, wheelRegion);
                    int wheelDelta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                    IntPtr wParamVal = new((wheelDelta << 16));
                    lock (_stateLock)
                    {
                        _pendingWheelForward = (wheelRegion.Hwnd, msg, wParamVal, px, py);
                    }
                    SignalWorker();
                    return (IntPtr)1;
                }
            }
            else if (!inMsgClick && isDown && TryFindClickableGlassRegionPure(info.pt.X, info.pt.Y, out var clickTarget))
            {
                var (px, py) = MapVirtualToPhysical(info.pt.X, info.pt.Y, clickTarget);
                int mkBit = GetMkButtonBit(msg);

                lock (_stateLock)
                {
                    _inMsgClick = true;
                    _msgClickRegion = clickTarget;
                    _msgClickStartMs = now;
                    _msgClickLastActivityMs = now;
                    _msgClickMkMask = mkBit;
                    _pendingMsgMouseEvents.Enqueue((clickTarget, px, py, msg, mkBit, IsDown: true));
                }

                SignalWorker();
                return (IntPtr)1;
            }
        }

        if (isMove)
        {
            var (cx, cy, outside) = MirrorMouseRouterMath.ClampToInteractiveBounds(info.pt.X, info.pt.Y, _interactiveBounds);
            if (outside)
            {
                int targetX = cx;
                int targetY = cy;
                if ((Math.Abs(info.pt.X - cx) > 64 || Math.Abs(info.pt.Y - cy) > 64) &&
                    TryMapParkedCoordinateFallback(info.pt.X, info.pt.Y, out int mappedX, out int mappedY))
                {
                    targetX = mappedX;
                    targetY = mappedY;
                    LogEscapeAsync($"Recovered parked escape ({info.pt.X},{info.pt.Y}) -> ({targetX},{targetY})");
                }

                lock (_stateLock)
                    _pendingCursorClampWarp = (targetX, targetY);
                SignalWorker();
                return (IntPtr)1;
            }
        }

        return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    // ── Pure-math region finders (zero Win32 calls) ──────────────────────────────
    // These run inside the LL mouse hook callback and MUST NOT call any Win32 API.
    // They use the _glassRegions snapshot + the IsInteractive flag cached by the bridge.
    // The BridgeWorker (off-hook) handles all Win32 confirmation (IsWindow, GetWindowRect,
    // TryHitTest, GetWindowDisplayAffinity) before actually entering a hover portal.

    private bool TryFindHoverEntryCandidatePure(int virtX, int virtY, out BridgedGlassRegion matched)
    {
        var regions = _glassRegions; // volatile snapshot – no lock needed
        for (int i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            if (r.Hwnd == IntPtr.Zero || r.VirtualMonitor.IsEmpty)
                continue;

            // IsInteractive comes from the last bridge scan – worker re-checks with GetWindowLongPtr.
            var probeRect = r.IsInteractive ? r.VirtualShadow : PortalLatchMath.ComputeWakeEntryRect(r);
            if (!probeRect.IsEmpty && probeRect.Contains(virtX, virtY))
            {
                matched = r;
                return true;
            }
        }
        matched = default;
        return false;
    }

    private bool TryFindInteractiveGlassRegionPure(int virtX, int virtY, out BridgedGlassRegion matched)
    {
        var regions = _glassRegions;
        for (int i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            if (r.Hwnd == IntPtr.Zero || !r.IsInteractive)
                continue;
            if (!r.VirtualShadow.IsEmpty && r.VirtualShadow.Contains(virtX, virtY))
            {
                matched = r;
                return true;
            }
        }
        matched = default;
        return false;
    }

    private bool TryFindClickableGlassRegionPure(int virtX, int virtY, out BridgedGlassRegion matched)
    {
        var regions = _glassRegions;
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantInteractive = pass == 0;
            for (int i = 0; i < regions.Length; i++)
            {
                var r = regions[i];
                if (r.Hwnd == IntPtr.Zero || r.VirtualMonitor.IsEmpty)
                    continue;
                if (r.IsInteractive != wantInteractive)
                    continue;
                var hitRect = PortalLatchMath.ComputeWakeEntryRect(r);
                if (!hitRect.IsEmpty && hitRect.Contains(virtX, virtY))
                {
                    matched = r;
                    return true;
                }
            }
        }
        matched = default;
        return false;
    }

    // ── Win32-using region finders (BridgeWorker thread only) ────────────────────

    private static BridgedGlassRegion RefreshLiveRegion(BridgedGlassRegion r, bool isInteractiveNow)
    {
        MonitorRect liveTarget = r.PhysicalTarget;
        if (Win32Native.GetWindowRect(r.Hwnd, out var wr) && wr.Width > 0 && wr.Height > 0)
            liveTarget = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);

        return GlassBridgeMath.BuildBridgedRegion(
            r.Hwnd,
            liveTarget,
            r.VirtualMonitor,
            r.PhysicalMonitor,
            r.ProcessId,
            isInteractiveNow);
    }

    private bool TryMapParkedCoordinateFallback(int x, int y, out int vx, out int vy)
    {
        for (int i = 0; i < _mirrorPairs.Length; i++)
        {
            var (vMon, pMon) = _mirrorPairs[i];
            if (vMon.IsEmpty || pMon.IsEmpty) continue;
            if (pMon.Contains(x, y))
            {
                int offX = pMon.Left - vMon.Left;
                int offY = pMon.Top - vMon.Top;
                vx = Math.Clamp(x - offX, vMon.Left, vMon.Right - 1);
                vy = Math.Clamp(y - offY, vMon.Top, vMon.Bottom - 1);
                return true;
            }
        }
        vx = x;
        vy = y;
        return false;
    }

    private void SignalWorker()
    {
        try { _workerSignal?.Set(); } catch { }
    }

    private void BridgeWorker()
    {
        while (_active)
        {
            var sig = _workerSignal;
            if (sig == null) break;

            int waitMs;
            lock (_stateLock)
                waitMs = (_inMsgClick || _inHoverPortal) ? 20 : 60;

            try { sig.WaitOne(waitMs); } catch { break; }
            if (!_active) break;

            List<(BridgedGlassRegion Region, int PhysX, int PhysY, int Msg, int MkMask, bool IsDown)>? msgMouseEvents = null;
            (BridgedGlassRegion Region, int PhysX, int PhysY, int MkMask)? msgDragMove;
            (BridgedGlassRegion Region, int PhysX, int PhysY)? hoverEntryProbe;
            (BridgedGlassRegion Region, int PhysX, int PhysY)? hoverStayCheck;
            (int VirtX, int VirtY)? hoverExitWarp;
            (IntPtr Hwnd, int PhysX, int PhysY)? hoverForward;
            IntPtr hoverLeaveHwnd;
            (IntPtr Hwnd, int Msg, IntPtr WParam, int PhysX, int PhysY)? wheelForward;
            (int X, int Y)? clampWarp;
            bool inMsgClick;
            BridgedGlassRegion msgClickRegion;
            long msgClickLastMs;

            lock (_stateLock)
            {
                if (_pendingMsgMouseEvents.Count > 0)
                {
                    msgMouseEvents = new List<(BridgedGlassRegion, int, int, int, int, bool)>(_pendingMsgMouseEvents.Count);
                    while (_pendingMsgMouseEvents.Count > 0)
                        msgMouseEvents.Add(_pendingMsgMouseEvents.Dequeue());
                }
                msgDragMove = _pendingMsgDragMove;
                _pendingMsgDragMove = null;
                hoverEntryProbe = _pendingHoverEntryProbe;
                _pendingHoverEntryProbe = null;
                hoverStayCheck = _pendingHoverStayCheck;
                _pendingHoverStayCheck = null;
                hoverExitWarp = _pendingHoverExitWarp;
                _pendingHoverExitWarp = null;
                hoverForward = _pendingHoverForward;
                _pendingHoverForward = null;
                hoverLeaveHwnd = _pendingHoverLeaveHwnd;
                _pendingHoverLeaveHwnd = IntPtr.Zero;
                wheelForward = _pendingWheelForward;
                _pendingWheelForward = null;
                clampWarp = _pendingCursorClampWarp;
                _pendingCursorClampWarp = null;
                inMsgClick = _inMsgClick;
                msgClickRegion = _msgClickRegion;
                msgClickLastMs = _msgClickLastActivityMs;
            }

            if (hoverExitWarp.HasValue)
            {
                var ex = hoverExitWarp.Value;
                Win32Native.SetCursorPos(ex.VirtX, ex.VirtY);
                _cursorOverlay?.SetClickWarpActive(false);
                _cursorOverlay?.NotifyCursorMoved();
            }

            if (hoverEntryProbe.HasValue && Win32Native.IsWindow(hoverEntryProbe.Value.Region.Hwnd))
            {
                var ep = hoverEntryProbe.Value;
                long nowMs = Environment.TickCount64;
                bool isCapEx = Win32Native.GetWindowDisplayAffinity(ep.Region.Hwnd, out uint dispAff) &&
                               dispAff == Win32Native.WDA_EXCLUDEFROMCAPTURE;

                if (isCapEx)
                {
                    // Skip hover-portal for WDA_EXCLUDEFROMCAPTURE windows (e.g. NotchPixel).
                    // Warping the physical cursor onto P1 triggers their internal collapse/expand state machine
                    // causing glass bridge flicker; cache exclusion and stream WM_MOUSEMOVE forward instead.
                    long exStyleCapEx = Win32Native.GetWindowLongPtr(ep.Region.Hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
                    bool interactiveCapEx = (exStyleCapEx & Win32Native.WS_EX_TRANSPARENT) == 0;
                    lock (_stateLock)
                    {
                        _hoverPortalExcludedUntil[ep.Region.Hwnd] = nowMs + 600;
                        if (interactiveCapEx && !hoverForward.HasValue)
                        {
                            hoverForward = (ep.Region.Hwnd, ep.PhysX, ep.PhysY);
                            if (_lastHoverHwnd != IntPtr.Zero && _lastHoverHwnd != ep.Region.Hwnd)
                                hoverLeaveHwnd = _lastHoverHwnd;
                            _lastHoverHwnd = ep.Region.Hwnd;
                        }
                    }
                }
                else if (Win32CursorProbe.TryHitTest(ep.Region.Hwnd, ep.PhysX, ep.PhysY, out _))
                {
                    bool entered = false;
                    lock (_stateLock)
                    {
                        _hoverPortalExcludedUntil.Remove(ep.Region.Hwnd);
                        if (!_inMsgClick &&
                            !_inHoverPortal &&
                            !_portalsPaused &&
                            !IsAnyMouseButtonDown() &&
                            nowMs >= _hoverExitCooldownUntilMs)
                        {
                            long exStyleNow = Win32Native.GetWindowLongPtr(ep.Region.Hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
                            bool interactiveNow = (exStyleNow & Win32Native.WS_EX_TRANSPARENT) == 0;
                            var live = RefreshLiveRegion(ep.Region, interactiveNow);
                            var entryRect = interactiveNow
                                ? live.VirtualShadow
                                : PortalLatchMath.ComputeWakeEntryRect(live);
                            if (!entryRect.IsEmpty && entryRect.Contains(_latestVirtualPt.X, _latestVirtualPt.Y))
                            {
                                var (targetPx, targetPy) = MapVirtualToPhysical(_latestVirtualPt.X, _latestVirtualPt.Y, live);
                                _inHoverPortal = true;
                                _hoverPortalRegion = live;
                                _hoverPortalEnterMs = nowMs;
                                _hoverPortalGraceUntilMs = nowMs + 250;
                                _hoverStayMissCount = 0;
                                _hoverStayFirstMissMs = 0;
                                _pendingHoverForward = null;
                                ep = (live, targetPx, targetPy);
                                entered = true;
                            }
                        }
                    }

                    if (entered)
                    {
                        _cursorOverlay?.SetClickWarpActive(true);
                        Win32Native.SetCursorPos(ep.PhysX, ep.PhysY);
                        _cursorOverlay?.NotifyCursorMoved();
                        _onCursorHandoffWake?.Invoke();
                    }
                }
            }

            if (hoverStayCheck.HasValue && Win32Native.IsWindow(hoverStayCheck.Value.Region.Hwnd))
            {
                var st = hoverStayCheck.Value;
                long nowMs = Environment.TickCount64;

                // Refresh cached region so hook's pure bounds check stays accurate without Win32 on hook thread.
                long exStyleSt = Win32Native.GetWindowLongPtr(st.Region.Hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
                bool interactiveSt = (exStyleSt & Win32Native.WS_EX_TRANSPARENT) == 0;
                var freshRegion = RefreshLiveRegion(st.Region, interactiveSt);
                lock (_stateLock)
                {
                    if (_inHoverPortal && _hoverPortalRegion.Hwnd == st.Region.Hwnd)
                        _hoverPortalRegion = freshRegion;
                }

                if (!Win32CursorProbe.TryHitTest(st.Region.Hwnd, st.PhysX, st.PhysY, out int ht) && ht == -1)
                {
                    bool shouldExit = false;
                    (int VirtX, int VirtY) exitPt = default;
                    lock (_stateLock)
                    {
                        if (_inHoverPortal &&
                            !_inMsgClick &&
                            !IsAnyMouseButtonDown() &&
                            _hoverPortalRegion.Hwnd == st.Region.Hwnd &&
                            nowMs - _hoverPortalEnterMs >= 300)
                        {
                            if (_hoverStayMissCount == 0)
                                _hoverStayFirstMissMs = nowMs;
                            _hoverStayMissCount++;
                            if (_hoverStayMissCount >= 3 && nowMs - _hoverStayFirstMissMs >= 120)
                            {
                                _inHoverPortal = false;
                                _hoverPortalRegion = default;
                                _hoverPortalGraceUntilMs = 0;
                                _hoverExitCooldownUntilMs = nowMs + 200;
                                _hoverStayMissCount = 0;
                                exitPt = PortalLatchMath.MapPhysicalExitToVirtual(st.PhysX, st.PhysY, freshRegion, _interactiveBounds);
                                shouldExit = true;
                            }
                        }
                    }

                    if (shouldExit)
                    {
                        Win32Native.SetCursorPos(exitPt.VirtX, exitPt.VirtY);
                        _cursorOverlay?.SetClickWarpActive(false);
                        _cursorOverlay?.NotifyCursorMoved();
                    }
                }
                else
                {
                    lock (_stateLock)
                    {
                        _hoverStayMissCount = 0;
                        _hoverStayFirstMissMs = 0;
                    }
                }
            }

            if (hoverLeaveHwnd != IntPtr.Zero && Win32Native.IsWindow(hoverLeaveHwnd))
            {
                Win32Native.PostMessageW(hoverLeaveHwnd, (uint)Win32Native.WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
            }

            if (hoverForward.HasValue && Win32Native.IsWindow(hoverForward.Value.Hwnd))
            {
                var hf = hoverForward.Value;
                Win32CursorProbe.ForwardGlassMouseMove(hf.Hwnd, hf.PhysX, hf.PhysY, 0);
            }

            if (wheelForward.HasValue && Win32Native.IsWindow(wheelForward.Value.Hwnd))
            {
                var wf = wheelForward.Value;
                IntPtr wheelTarget = Win32CursorProbe.ResolveDeepestChild(wf.Hwnd, wf.PhysX, wf.PhysY, out _, out _);
                if (wheelTarget == IntPtr.Zero)
                    wheelTarget = wf.Hwnd;
                Win32Native.PostMessageW(wheelTarget, (uint)wf.Msg, wf.WParam, MakeLParam(wf.PhysX, wf.PhysY));
            }

            if (msgMouseEvents != null)
            {
                for (int i = 0; i < msgMouseEvents.Count; i++)
                {
                    var ev = msgMouseEvents[i];
                    if (ev.IsDown)
                    {
                        _capturedMsgTargetHwnd = Win32CursorProbe.ForwardGlassMouseDown(
                            ev.Region.Hwnd, ev.PhysX, ev.PhysY, ev.Msg, ev.MkMask);
                        if (_capturedMsgTargetHwnd == IntPtr.Zero)
                        {
                            lock (_stateLock)
                            {
                                _inMsgClick = false;
                                _msgClickRegion = default;
                                _msgClickMkMask = 0;
                            }
                        }
                    }
                    else
                    {
                        Win32CursorProbe.ForwardGlassMouseUp(
                            ev.Region.Hwnd, _capturedMsgTargetHwnd, ev.PhysX, ev.PhysY, ev.Msg, ev.MkMask);
                        if (ev.MkMask == 0)
                            _capturedMsgTargetHwnd = IntPtr.Zero;
                    }
                }
            }

            if (msgDragMove.HasValue && _capturedMsgTargetHwnd != IntPtr.Zero)
            {
                var dm = msgDragMove.Value;
                Win32CursorProbe.ForwardGlassMouseMove(
                    dm.Region.Hwnd, dm.PhysX, dm.PhysY, dm.MkMask, _capturedMsgTargetHwnd);
            }

            if (clampWarp.HasValue)
            {
                Win32Native.SetCursorPos(clampWarp.Value.X, clampWarp.Value.Y);
                _cursorOverlay?.NotifyCursorMoved();
            }

            // Safety auto-release: if mouse-up was lost, post clean release to target window and clear click state.
            if (inMsgClick &&
                msgMouseEvents == null &&
                !msgDragMove.HasValue &&
                Environment.TickCount64 - msgClickLastMs > 250 &&
                !IsAnyMouseButtonDown())
            {
                int relX = msgClickRegion.PhysicalTarget.CenterX;
                int relY = msgClickRegion.PhysicalTarget.CenterY;
                if (Win32Native.GetCursorPos(out var curVirt))
                    (relX, relY) = MapVirtualToPhysical(curVirt.X, curVirt.Y, msgClickRegion);

                Win32CursorProbe.ForwardGlassMouseUp(
                    msgClickRegion.Hwnd, _capturedMsgTargetHwnd, relX, relY, Win32Native.WM_LBUTTONUP, 0);
                _capturedMsgTargetHwnd = IntPtr.Zero;

                lock (_stateLock)
                {
                    _inMsgClick = false;
                    _msgClickRegion = default;
                    _msgClickMkMask = 0;
                }
            }
        }
    }

    private static (int PhysX, int PhysY) MapVirtualToPhysical(int virtX, int virtY, BridgedGlassRegion region)
    {
        if (region.PhysicalMonitor.IsEmpty)
            return (virtX + region.OffsetX, virtY + region.OffsetY);

        return (
            Math.Clamp(virtX + region.OffsetX, region.PhysicalMonitor.Left, region.PhysicalMonitor.Right - 1),
            Math.Clamp(virtY + region.OffsetY, region.PhysicalMonitor.Top, region.PhysicalMonitor.Bottom - 1));
    }

    private static bool IsAnyMouseButtonDown() =>
        (Win32Native.GetAsyncKeyState(Win32Native.VK_LBUTTON) & 0x8000) != 0 ||
        (Win32Native.GetAsyncKeyState(0x02) & 0x8000) != 0 ||
        (Win32Native.GetAsyncKeyState(0x04) & 0x8000) != 0;

    private static IntPtr MakeLParam(int x, int y) =>
        new((y << 16) | (x & 0xFFFF));

    private static int GetMkButtonBit(int msg) => msg switch
    {
        Win32Native.WM_LBUTTONDOWN or Win32Native.WM_LBUTTONUP => Win32Native.MK_LBUTTON,
        Win32Native.WM_RBUTTONDOWN or Win32Native.WM_RBUTTONUP => Win32Native.MK_RBUTTON,
        Win32Native.WM_MBUTTONDOWN or Win32Native.WM_MBUTTONUP => Win32Native.MK_MBUTTON,
        _ => Win32Native.MK_LBUTTON
    };

    private void LogEscapeAsync(string message)
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastEscapeLogMs);
        if (now - prev < 300 || Interlocked.CompareExchange(ref _lastEscapeLogMs, now, prev) != prev)
            return;

        ThreadPool.UnsafeQueueUserWorkItem(_ => AppLogger.Info("GlassPortal", message), null);
    }

    public void Dispose() => Stop();
}
