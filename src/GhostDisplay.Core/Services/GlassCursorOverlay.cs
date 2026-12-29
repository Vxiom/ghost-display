using System.Runtime.InteropServices;
using System.Windows.Forms;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class GlassCursorOverlay : IDisposable
{
    private const int MaxDibCacheEntries = 16;

    private sealed class OverlayHostForm : Form
    {
        public OverlayHostForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Bounds = new System.Drawing.Rectangle(0, 0, 32, 32);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOPMOST = 0x00000008;
                const int WS_EX_TRANSPARENT = 0x00000020;
                const int WS_EX_TOOLWINDOW = 0x00000080;
                const int WS_EX_LAYERED = 0x00080000;
                const int WS_EX_NOACTIVATE = 0x08000000;
                var cp = base.CreateParams;
                cp.Style = Win32Native.WS_POPUP;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_GETOBJECT = 0x003D;
            const int WM_NCHITTEST = 0x0084;
            if (m.Msg == WM_NCHITTEST)
            {
                m.Result = new IntPtr(-1); // HTTRANSPARENT
                return;
            }
            if (m.Msg == WM_GETOBJECT)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }
    }

    private sealed class VirtualGlassShieldForm : Form
    {
        private readonly Func<IntPtr> _getCursor;

        public VirtualGlassShieldForm(Func<IntPtr> getCursor)
        {
            _getCursor = getCursor;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = System.Drawing.Color.Black;
            Bounds = new System.Drawing.Rectangle(0, 0, 32, 32);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOPMOST = 0x00000008;
                const int WS_EX_TOOLWINDOW = 0x00000080;
                const int WS_EX_LAYERED = 0x00080000;
                const int WS_EX_NOACTIVATE = 0x08000000;
                var cp = base.CreateParams;
                cp.Style = Win32Native.WS_POPUP;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32Native.SetLayeredWindowAttributes(Handle, 0u, 1, Win32Native.LWA_ALPHA);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_GETOBJECT = 0x003D;
            const int WM_MOUSEACTIVATE = 0x0021;
            const int MA_NOACTIVATE = 3;
            if (m.Msg == Win32Native.WM_SETCURSOR)
            {
                IntPtr cur = _getCursor();
                if (cur != IntPtr.Zero)
                    Win32Native.SetCursor(cur);
                m.Result = new IntPtr(1);
                return;
            }
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            if (m.Msg == WM_GETOBJECT)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }
    }

    private sealed class DibCursorEntry : IDisposable
    {
        public IntPtr Key;
        public IntPtr MemDc;
        public IntPtr HBmp;
        public IntPtr OldBmp;
        public int Width;
        public int Height;
        public int HotSpotX;
        public int HotSpotY;

        public void Dispose()
        {
            if (MemDc != IntPtr.Zero && OldBmp != IntPtr.Zero)
            {
                Win32Native.SelectObject(MemDc, OldBmp);
                OldBmp = IntPtr.Zero;
            }
            if (HBmp != IntPtr.Zero)
            {
                Win32Native.DeleteObject(HBmp);
                HBmp = IntPtr.Zero;
            }
            if (MemDc != IntPtr.Zero)
            {
                Win32Native.DeleteDC(MemDc);
                MemDc = IntPtr.Zero;
            }
        }
    }

    private readonly object _stateLock = new();
    private readonly object _probeLock = new();
    private readonly Dictionary<IntPtr, DibCursorEntry> _dibCache = new();
    private readonly Queue<IntPtr> _dibOrder = new();

    private volatile IGlassHoverHitTester? _hoverHitTester;
    private volatile BridgedGlassRegion[] _regions = Array.Empty<BridgedGlassRegion>();
    private volatile bool _running;
    private bool _visibleState;
    private MonitorRect _activePhysicalMonitor;

    private AutoResetEvent? _wakeSignal;
    private AutoResetEvent? _probeSignal;
    private Thread? _uiThread;
    private Thread? _probeThread;
    private OverlayHostForm? _form;
    private IntPtr _hwnd;
    private VirtualGlassShieldForm? _shieldForm;
    private IntPtr _shieldHwnd;
    private bool _shieldVisible;
    private MonitorRect _shieldBounds;
    private IntPtr _shieldCursor;
    private volatile bool _clickWarpActive;
    private long _screenshotSuppressUntilMs;
    private volatile bool _screenshotOverlaySuppressed;
    private DibCursorEntry? _fallbackEntry;
    private bool _localVisible;
    private IntPtr _lastCursorKey;
    private int _lastW;
    private int _lastH;
    private int _lastDstX;
    private int _lastDstY;

    private IntPtr _pendingProbeHwnd;
    private uint _pendingProbePid;
    private int _pendingProbePhysX;
    private int _pendingProbePhysY;
    private bool _probeRequested;
    private IntPtr _lastSubmittedHwnd;
    private int _lastSubmittedPhysX;
    private int _lastSubmittedPhysY;
    private IntPtr _probedHwnd;
    private GlassCursorKind _probedKind;
    private IntPtr _probedNativeCursor;
    private IntPtr _arrowCursor;
    private IntPtr _handCursor;
    private IntPtr _ibeamCursor;
    private IntPtr _waitCursor;
    private IntPtr _appStartingCursor;
    private long _nativeOk;
    private long _nativeHand;
    private long _nativeIBeam;
    private long _nativeFail;
    private int _lastNativeErr;
    private bool _loggedNativeFail;

    public void SetHoverHitTester(IGlassHoverHitTester? hitTester) => _hoverHitTester = hitTester;

    public void SetClickWarpActive(bool active)
    {
        _clickWarpActive = active;
        try { _wakeSignal?.Set(); } catch { }
    }

    public void SuppressForScreenshot(int durationMs)
    {
        long untilMs = Environment.TickCount64 + Math.Max(0, durationMs);
        Interlocked.Exchange(ref _screenshotSuppressUntilMs, untilMs);
        try { _wakeSignal?.Set(); } catch { }
    }

    public void SetScreenshotSuppressed(bool suppressed)
    {
        _screenshotOverlaySuppressed = suppressed;
        if (!suppressed)
            Interlocked.Exchange(ref _screenshotSuppressUntilMs, 0);
        try { _wakeSignal?.Set(); } catch { }
    }

    public bool IsShowingOnMonitor(MonitorRect physicalBounds)
    {
        if (physicalBounds.IsEmpty) return false;
        lock (_stateLock)
        {
            return _visibleState && _activePhysicalMonitor == physicalBounds;
        }
    }

    public void UpdateRegions(IReadOnlyList<BridgedGlassRegion> regions)
    {
        _regions = regions.Count == 0 ? Array.Empty<BridgedGlassRegion>() : regions.ToArray();
        try { _wakeSignal?.Set(); } catch { }
    }

    public void NotifyCursorMoved()
    {
        bool active;
        lock (_stateLock)
        {
            active = _visibleState || _regions.Length > 0;
        }
        if (!active) return;
        try { _wakeSignal?.Set(); } catch { }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _wakeSignal = new AutoResetEvent(false);
        _probeSignal = new AutoResetEvent(false);

        _probeThread = new Thread(HoverProbeLoop)
        {
            IsBackground = true,
            Name = "GhostDisplay.GlassHoverProbe"
        };
        _probeThread.SetApartmentState(ApartmentState.MTA);
        _probeThread.Start();

        var ready = new ManualResetEventSlim(false);
        _uiThread = new Thread(() =>
        {
            Win32Native.PinCurrentThreadToPcoresAndMmcss("Games", out IntPtr mmcssHandle);
            try
            {
                _arrowCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_ARROW));
                _waitCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_WAIT));
                _appStartingCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_APPSTARTING));
                _shieldCursor = _arrowCursor;
                _form = new OverlayHostForm();
                _hwnd = _form.Handle;
                Win32Native.ShowWindow(_hwnd, Win32Native.SW_HIDE);

                _shieldForm = new VirtualGlassShieldForm(() => Volatile.Read(ref _shieldCursor));
                _shieldHwnd = _shieldForm.Handle;
                Win32Native.ShowWindow(_shieldHwnd, Win32Native.SW_HIDE);
            }
            catch
            {
                _hwnd = IntPtr.Zero;
                _shieldHwnd = IntPtr.Zero;
            }
            finally
            {
                ready.Set();
            }

            try
            {
                while (_running && _hwnd != IntPtr.Zero)
                {
                    while (Win32Native.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, Win32Native.PM_REMOVE))
                    {
                        if (msg.message == Win32Native.WM_QUIT)
                        {
                            _running = false;
                            break;
                        }
                        Win32Native.TranslateMessage(ref msg);
                        Win32Native.DispatchMessageW(ref msg);
                    }
                    if (!_running) break;

                    TickOverlay();

                    int waitMs = _localVisible ? 7 : 200;
                    var sig = _wakeSignal;
                    if (sig != null)
                    {
                        var safeHandle = sig.SafeWaitHandle;
                        bool addedRef = false;
                        try
                        {
                            safeHandle.DangerousAddRef(ref addedRef);
                            IntPtr[] waitHandles = { safeHandle.DangerousGetHandle() };
                            uint res = Win32Native.MsgWaitForMultipleObjectsEx(
                                1u,
                                waitHandles,
                                (uint)waitMs,
                                Win32Native.QS_ALLINPUT,
                                0u);
                            if (res == 0u)
                                sig.Reset();
                        }
                        finally
                        {
                            if (addedRef)
                                safeHandle.DangerousRelease();
                        }
                    }
                    else
                    {
                        Thread.Sleep(waitMs);
                    }
                }
            }
            catch { }
            finally
            {
                HideOverlay();
                ClearDibCache();
                Win32Native.RevertMmcss(mmcssHandle);
                try
                {
                    if (_form != null && !_form.IsDisposed)
                        _form.Dispose();
                    if (_shieldForm != null && !_shieldForm.IsDisposed)
                        _shieldForm.Dispose();
                }
                catch { }
                _form = null;
                _hwnd = IntPtr.Zero;
                _shieldForm = null;
                _shieldHwnd = IntPtr.Zero;
                _shieldVisible = false;
                _shieldBounds = default;
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Highest,
            Name = "GhostDisplay.GlassCursorOverlay"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        ready.Wait(1500);
        ready.Dispose();
    }

    public void Stop()
    {
        if (!_running && _uiThread == null && _probeThread == null)
            return;

        _running = false;
        try { _wakeSignal?.Set(); } catch { }
        try { _probeSignal?.Set(); } catch { }
        _uiThread?.Join(800);
        _uiThread = null;
        _probeThread?.Join(500);
        _probeThread = null;
        _wakeSignal?.Dispose();
        _wakeSignal = null;
        _probeSignal?.Dispose();
        _probeSignal = null;
        _regions = Array.Empty<BridgedGlassRegion>();

        long ok = Interlocked.Exchange(ref _nativeOk, 0);
        long hand = Interlocked.Exchange(ref _nativeHand, 0);
        long ibeam = Interlocked.Exchange(ref _nativeIBeam, 0);
        long fail = Interlocked.Exchange(ref _nativeFail, 0);
        int lastErr = Interlocked.Exchange(ref _lastNativeErr, 0);
        _loggedNativeFail = false;
        if (ok > 0 || fail > 0)
        {
            AppLogger.Info("GlassCursor", $"Native probe ok={ok} hand={hand} ibeam={ibeam} fail={fail} lastErr={lastErr}");
        }

        ResetProbeState();
        lock (_stateLock)
        {
            _visibleState = false;
            _activePhysicalMonitor = default;
        }
    }

    private void TickOverlay()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (ScreenshotHotkeyMath.IsCursorSuppressed(
                _screenshotOverlaySuppressed,
                Interlocked.Read(ref _screenshotSuppressUntilMs),
                Environment.TickCount64))
        {
            HideOverlay();
            return;
        }

        var regions = _regions;
        if (regions.Length == 0)
        {
            HideOverlay();
            return;
        }

        var ci = new Win32Native.CURSORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.CURSORINFO>() };
        if (!Win32Native.GetCursorInfo(ref ci) ||
            (ci.flags & Win32Native.CURSOR_SHOWING) == 0 ||
            !GlassBridgeMath.TryResolveCursorOverlayRegion(
                ci.ptScreenPos.X,
                ci.ptScreenPos.Y,
                regions,
                out var matched,
                out int physX,
                out int physY))
        {
            HideOverlay();
            return;
        }

        bool cursorIsOnPhysical = !matched.PhysicalMonitor.IsEmpty &&
                                  matched.PhysicalMonitor.Contains(ci.ptScreenPos.X, ci.ptScreenPos.Y);

        if (cursorIsOnPhysical)
        {
            HideOverlay(keepShield: false);
            return;
        }

        IntPtr effectiveCursor = ResolveEffectiveCursor(ci.hCursor, cursorIsOnPhysical, matched, physX, physY);

        if (!_clickWarpActive && matched.IsInteractive && !matched.VirtualShadow.IsEmpty)
        {
            UpdateShieldOverlay(matched.VirtualShadow, effectiveCursor);
        }
        else
        {
            HideShield();
        }

        var entry = GetOrCreateDibEntry(effectiveCursor);
        if (entry == null)
        {
            HideOverlay();
            return;
        }

        int dstX = physX - entry.HotSpotX;
        int dstY = physY - entry.HotSpotY;
        bool wasVisible = _localVisible;
        bool shapeChanged = !wasVisible || entry.Key != _lastCursorKey || entry.Width != _lastW || entry.Height != _lastH;
        bool posChanged = !wasVisible || dstX != _lastDstX || dstY != _lastDstY;

        if (shapeChanged)
        {
            var dstPt = new Win32Native.POINT { X = dstX, Y = dstY };
            var size = new Win32Native.SIZE { cx = entry.Width, cy = entry.Height };
            var srcPt = new Win32Native.POINT { X = 0, Y = 0 };
            var blend = new Win32Native.BLENDFUNCTION
            {
                BlendOp = Win32Native.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = Win32Native.AC_SRC_ALPHA
            };
            Win32Native.UpdateLayeredWindow(
                _hwnd,
                IntPtr.Zero,
                ref dstPt,
                ref size,
                entry.MemDc,
                ref srcPt,
                0u,
                ref blend,
                Win32Native.ULW_ALPHA);

            Win32Native.SetWindowPos(
                _hwnd,
                Win32Native.HWND_TOPMOST,
                dstX,
                dstY,
                entry.Width,
                entry.Height,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW);
        }
        else
        {
            bool buried = IsBuriedBelowBridgedWindow(regions);
            if (posChanged || buried)
            {
                uint flags = Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW;
                if (!buried)
                    flags |= Win32Native.SWP_NOZORDER;
                if (!posChanged)
                    flags |= Win32Native.SWP_NOMOVE;

                Win32Native.SetWindowPos(
                    _hwnd,
                    Win32Native.HWND_TOPMOST,
                    dstX,
                    dstY,
                    0,
                    0,
                    flags);
            }
        }

        _lastCursorKey = entry.Key;
        _lastW = entry.Width;
        _lastH = entry.Height;
        _lastDstX = dstX;
        _lastDstY = dstY;
        _localVisible = true;

        lock (_stateLock)
        {
            _visibleState = true;
            _activePhysicalMonitor = matched.PhysicalMonitor;
        }
    }

    private bool IsBuriedBelowBridgedWindow(BridgedGlassRegion[] regions)
    {
        IntPtr cur = _hwnd;
        for (int hop = 0; hop < 8; hop++)
        {
            cur = Win32Native.GetWindow(cur, Win32Native.GW_HWNDPREV);
            if (cur == IntPtr.Zero)
                break;

            for (int i = 0; i < regions.Length; i++)
            {
                if (regions[i].Hwnd == cur)
                    return true;
            }
        }
        return false;
    }

    private void UpdateShieldOverlay(MonitorRect bounds, IntPtr effectiveCursor)
    {
        if (_shieldHwnd == IntPtr.Zero || bounds.IsEmpty)
            return;

        IntPtr targetCursor = effectiveCursor != IntPtr.Zero ? effectiveCursor : _arrowCursor;
        IntPtr prevCursor = Interlocked.Exchange(ref _shieldCursor, targetCursor);

        bool boundsChanged = !_shieldVisible || _shieldBounds != bounds;
        if (boundsChanged)
        {
            Win32Native.SetWindowPos(
                _shieldHwnd,
                Win32Native.HWND_TOPMOST,
                bounds.Left,
                bounds.Top,
                bounds.Width,
                bounds.Height,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW);
            _shieldBounds = bounds;
            _shieldVisible = true;
        }

        if (boundsChanged || prevCursor != targetCursor)
        {
            Win32Native.PostMessageW(
                _shieldHwnd,
                (uint)Win32Native.WM_SETCURSOR,
                _shieldHwnd,
                new IntPtr(1 | (Win32Native.WM_MOUSEMOVE << 16)));
        }
    }

    private void HideShield()
    {
        if (_arrowCursor != IntPtr.Zero)
            Interlocked.Exchange(ref _shieldCursor, _arrowCursor);

        if (_shieldVisible && _shieldHwnd != IntPtr.Zero)
            Win32Native.ShowWindow(_shieldHwnd, Win32Native.SW_HIDE);

        _shieldVisible = false;
        _shieldBounds = default;
    }

    private void HideOverlay(bool keepShield = false)
    {
        if (!keepShield)
            HideShield();

        if (_localVisible && _hwnd != IntPtr.Zero)
            Win32Native.ShowWindow(_hwnd, Win32Native.SW_HIDE);

        _localVisible = false;
        if (!keepShield)
            ResetProbeState();
        lock (_stateLock)
        {
            _visibleState = false;
            _activePhysicalMonitor = default;
        }
    }

    public static IntPtr SelectSafeFallbackCursor(IntPtr fallbackCursor, bool cursorIsOnPhysical, IntPtr arrowCursor)
    {
        if (cursorIsOnPhysical && fallbackCursor != IntPtr.Zero)
            return fallbackCursor;

        return arrowCursor != IntPtr.Zero ? arrowCursor : fallbackCursor;
    }

    private bool IsDisallowedWaitCursor(IntPtr cur) =>
        cur != IntPtr.Zero &&
        ((_waitCursor != IntPtr.Zero && cur == _waitCursor) ||
         (_appStartingCursor != IntPtr.Zero && cur == _appStartingCursor) ||
         Win32CursorProbe.IsDisallowedWaitCursor(cur));

    private IntPtr ResolveEffectiveCursor(
        IntPtr fallbackCursor,
        bool cursorIsOnPhysical,
        BridgedGlassRegion matched,
        int physX,
        int physY)
    {
        if (_arrowCursor == IntPtr.Zero)
            _arrowCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_ARROW));

        IntPtr safeDefault = SelectSafeFallbackCursor(fallbackCursor, cursorIsOnPhysical, _arrowCursor);
        if (IsDisallowedWaitCursor(safeDefault))
            safeDefault = _arrowCursor != IntPtr.Zero ? _arrowCursor : fallbackCursor;

        // When the portal has latched the physical cursor onto P1, Windows already drives the
        // native cursor directly from the physical Glass app without needing virtual probing.
        if (cursorIsOnPhysical)
            return IsDisallowedWaitCursor(fallbackCursor) ? safeDefault : (fallbackCursor != IntPtr.Zero ? fallbackCursor : safeDefault);

        if (matched.Hwnd == IntPtr.Zero)
            return safeDefault;

        long exStyle = Win32Native.GetWindowLongPtr(matched.Hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
        bool isInteractive = (exStyle & Win32Native.WS_EX_TRANSPARENT) == 0;
        if (!isInteractive)
        {
            ResetProbeState();
            return safeDefault;
        }

        GlassCursorKind currentKind;
        IntPtr currentNative;
        bool shouldSignal = false;
        lock (_probeLock)
        {
            bool match = _probedHwnd == matched.Hwnd;
            currentKind = match ? _probedKind : GlassCursorKind.Default;
            currentNative = match ? _probedNativeCursor : IntPtr.Zero;
            if (matched.Hwnd != _lastSubmittedHwnd ||
                Math.Abs(physX - _lastSubmittedPhysX) >= 1 ||
                Math.Abs(physY - _lastSubmittedPhysY) >= 1)
            {
                _pendingProbeHwnd = matched.Hwnd;
                _pendingProbePid = matched.ProcessId;
                _pendingProbePhysX = physX;
                _pendingProbePhysY = physY;
                _probeRequested = true;
                _lastSubmittedHwnd = matched.Hwnd;
                _lastSubmittedPhysX = physX;
                _lastSubmittedPhysY = physY;
                shouldSignal = true;
            }
        }

        if (shouldSignal)
        {
            try { _probeSignal?.Set(); } catch { }
        }

        if (currentNative != IntPtr.Zero && !IsDisallowedWaitCursor(currentNative))
            return currentNative;

        if (currentKind == GlassCursorKind.Hand)
        {
            if (_handCursor == IntPtr.Zero)
                _handCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_HAND));
            if (_handCursor != IntPtr.Zero)
                return _handCursor;
        }
        else if (currentKind == GlassCursorKind.IBeam)
        {
            if (_ibeamCursor == IntPtr.Zero)
                _ibeamCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_IBEAM));
            if (_ibeamCursor != IntPtr.Zero)
                return _ibeamCursor;
        }

        return safeDefault;
    }

    private void ResetProbeState()
    {
        lock (_probeLock)
        {
            _probeRequested = false;
            _pendingProbeHwnd = IntPtr.Zero;
            _lastSubmittedHwnd = IntPtr.Zero;
            _probedHwnd = IntPtr.Zero;
            _probedKind = GlassCursorKind.Default;
            _probedNativeCursor = IntPtr.Zero;
        }
    }

    private void HoverProbeLoop()
    {
        Win32Native.PeekMessageW(out _, IntPtr.Zero, 0, 0, Win32Native.PM_NOREMOVE);
        IntPtr handCur = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_HAND));
        IntPtr ibeamCur = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_IBEAM));

        long lastProbeTickMs = 0;
        while (_running)
        {
            try
            {
                _probeSignal?.WaitOne(120);
            }
            catch
            {
                break;
            }

            if (!_running) break;
            if (_clickWarpActive) continue;

            bool hasWork;
            lock (_probeLock)
                hasWork = _probeRequested;
            if (!hasWork) continue;

            long sinceLast = Environment.TickCount64 - lastProbeTickMs;
            if (sinceLast is >= 0 and < 10)
                Thread.Sleep((int)(10 - sinceLast));

            if (!_running) break;
            if (_clickWarpActive) continue;

            IntPtr hwnd;
            uint pid;
            int px;
            int py;
            lock (_probeLock)
            {
                if (!_probeRequested) continue;
                _probeRequested = false;
                hwnd = _pendingProbeHwnd;
                pid = _pendingProbePid;
                px = _pendingProbePhysX;
                py = _pendingProbePhysY;
            }

            if (hwnd == IntPtr.Zero)
                continue;

            GlassCursorKind nextKind = GlassCursorKind.Default;
            IntPtr nextNative = IntPtr.Zero;

            if (Win32CursorProbe.TryProbeCursor(hwnd, px, py, out IntPtr probedCur, out int probeErr, out bool isHitTransparent) &&
                !IsDisallowedWaitCursor(probedCur))
            {
                nextNative = probedCur;
                if (handCur != IntPtr.Zero && probedCur == handCur)
                {
                    nextKind = GlassCursorKind.Hand;
                    Interlocked.Increment(ref _nativeHand);
                }
                else if (ibeamCur != IntPtr.Zero && probedCur == ibeamCur)
                {
                    nextKind = GlassCursorKind.IBeam;
                    Interlocked.Increment(ref _nativeIBeam);
                }
                Interlocked.Increment(ref _nativeOk);
            }
            else if (isHitTransparent)
            {
                nextKind = GlassCursorKind.Default;
                nextNative = IntPtr.Zero;
            }
            else
            {
                Interlocked.Increment(ref _nativeFail);
                Interlocked.Exchange(ref _lastNativeErr, probeErr);
                if (!_loggedNativeFail && probeErr != 0)
                {
                    _loggedNativeFail = true;
                    AppLogger.Warn("GlassCursor", $"Native cursor probe failed err={probeErr}; falling back to UIA");
                }

                var tester = _hoverHitTester;
                if (tester != null)
                {
                    try
                    {
                        nextKind = tester.ProbeCursorKind(hwnd, pid, px, py);
                    }
                    catch
                    {
                        nextKind = GlassCursorKind.Default;
                    }
                }
            }
            lastProbeTickMs = Environment.TickCount64;

            bool changed = false;
            lock (_probeLock)
            {
                if (_pendingProbeHwnd == hwnd &&
                    (_probedHwnd != hwnd || _probedKind != nextKind || _probedNativeCursor != nextNative))
                {
                    _probedHwnd = hwnd;
                    _probedKind = nextKind;
                    _probedNativeCursor = nextNative;
                    changed = true;
                }
            }

            if (changed)
            {
                try { _wakeSignal?.Set(); } catch { }
            }
        }
    }

    private DibCursorEntry? GetOrCreateDibEntry(IntPtr hCursor)
    {
        if (hCursor != IntPtr.Zero && _dibCache.TryGetValue(hCursor, out var cached))
            return cached;

        if (hCursor != IntPtr.Zero && Win32CursorIconExtractor.TryExtract(hCursor, out var sprite))
        {
            var entry = CreateDibEntry(hCursor, sprite);
            if (entry != null)
            {
                if (_dibCache.Count >= MaxDibCacheEntries && _dibOrder.Count > 0)
                {
                    IntPtr oldest = _dibOrder.Dequeue();
                    if (_dibCache.Remove(oldest, out var evicted))
                        evicted.Dispose();
                }

                _dibCache[hCursor] = entry;
                _dibOrder.Enqueue(hCursor);
                return entry;
            }
        }

        if (_fallbackEntry == null)
        {
            var fallback = new CursorCompositor();
            _fallbackEntry = CreateDibEntry(
                new IntPtr(-1),
                new CursorSprite(fallback.Width, fallback.Height, fallback.HotSpotX, fallback.HotSpotY, fallback.PremultipliedBgra));
        }
        return _fallbackEntry;
    }

    private static DibCursorEntry? CreateDibEntry(IntPtr key, CursorSprite sprite)
    {
        if (sprite.Width <= 0 || sprite.Height <= 0 || sprite.PremultipliedBgra.Length < sprite.Width * sprite.Height * 4)
            return null;

        IntPtr screenDc = Win32Native.GetDC(IntPtr.Zero);
        IntPtr memDc = Win32Native.CreateCompatibleDC(screenDc);
        Win32Native.ReleaseDC(IntPtr.Zero, screenDc);
        if (memDc == IntPtr.Zero)
            return null;

        var bmi = new Win32Native.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Win32Native.BITMAPINFOHEADER>(),
            biWidth = sprite.Width,
            biHeight = -sprite.Height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0u
        };

        IntPtr hBmp = Win32Native.CreateDIBSection(memDc, ref bmi, Win32Native.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0u);
        if (hBmp == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (hBmp != IntPtr.Zero) Win32Native.DeleteObject(hBmp);
            Win32Native.DeleteDC(memDc);
            return null;
        }

        Marshal.Copy(sprite.PremultipliedBgra, 0, bits, sprite.Width * sprite.Height * 4);
        IntPtr oldBmp = Win32Native.SelectObject(memDc, hBmp);

        return new DibCursorEntry
        {
            Key = key,
            MemDc = memDc,
            HBmp = hBmp,
            OldBmp = oldBmp,
            Width = sprite.Width,
            Height = sprite.Height,
            HotSpotX = sprite.HotSpotX,
            HotSpotY = sprite.HotSpotY
        };
    }

    private void ClearDibCache()
    {
        foreach (var entry in _dibCache.Values)
            entry.Dispose();
        _dibCache.Clear();
        _dibOrder.Clear();
        _fallbackEntry?.Dispose();
        _fallbackEntry = null;
    }

    public void Dispose() => Stop();
}
