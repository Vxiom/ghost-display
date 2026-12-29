using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2D = Vortice.Direct2D1;
using D3D11 = Vortice.Direct3D11;
using D3DFeatureLevel = Vortice.Direct3D.FeatureLevel;
using DCommonAlphaMode = Vortice.DCommon.AlphaMode;
using DxgiAlphaMode = Vortice.DXGI.AlphaMode;

namespace GhostDisplay.Core.Services;

internal sealed class MirrorViewportForm : Form
{
    private readonly MonitorRect _bounds;
    private bool _readyToSurface;

    public MonitorRect PhysicalBounds => _bounds;
    public bool IsReadyToSurface => Volatile.Read(ref _readyToSurface);

    public MirrorViewportForm(MonitorRect bounds)
    {
        _bounds = bounds;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = new System.Drawing.Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        BackColor = System.Drawing.Color.Black;
        ShowInTaskbar = false;
        TopMost = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOPMOST = 0x00000008;
            const int WS_EX_TRANSPARENT = 0x00000020;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_NOACTIVATE = 0x08000000;
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public void EnsureHandleCreated()
    {
        if (!IsDisposed && !IsHandleCreated)
            CreateHandle();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ExcludeFromAeroPeek();
        if (IsReadyToSurface)
            EnforcePhysicalBounds();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ExcludeFromAeroPeek();
        if (IsReadyToSurface)
            EnforcePhysicalBounds();
    }

    private void ExcludeFromAeroPeek()
    {
        if (!IsHandleCreated) return;
        int exclude = 1;
        Win32Native.DwmSetWindowAttribute(
            Handle,
            Win32Native.DWMWA_EXCLUDED_FROM_PEEK,
            ref exclude,
            sizeof(int));
    }

    public void EnforcePhysicalBounds() => EnforcePhysicalBoundsBelow(Win32Native.HWND_TOPMOST);

    public void SurfaceWithZOrder(IntPtr insertAfterHwnd)
    {
        if (IsDisposed) return;
        Volatile.Write(ref _readyToSurface, true);
        bool wasVisible = Visible;
        if (!wasVisible)
        {
            Show();
        }
        EnforcePhysicalBoundsBelow(insertAfterHwnd, includeShowFlag: !wasVisible);
    }

    public void EnforcePhysicalBoundsBelow(IntPtr insertAfterHwnd, bool includeShowFlag = false)
    {
        if (!IsHandleCreated || _bounds.IsEmpty)
            return;

        if (!IsReadyToSurface)
        {
            Win32Native.SetWindowPos(
                Handle,
                IntPtr.Zero,
                _bounds.Left,
                _bounds.Top,
                _bounds.Width,
                _bounds.Height,
                Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);
            return;
        }

        uint flags = Win32Native.SWP_NOACTIVATE | (includeShowFlag || !Visible ? Win32Native.SWP_SHOWWINDOW : 0u);
        if (Win32Native.GetWindowRect(Handle, out var wr) &&
            wr.Left == _bounds.Left &&
            wr.Top == _bounds.Top &&
            wr.Width == _bounds.Width &&
            wr.Height == _bounds.Height)
        {
            flags |= Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE;
        }

        Win32Native.SetWindowPos(
            Handle,
            insertAfterHwnd == IntPtr.Zero ? Win32Native.HWND_TOPMOST : insertAfterHwnd,
            _bounds.Left,
            _bounds.Top,
            _bounds.Width,
            _bounds.Height,
            flags);
    }
}

internal interface IMirrorChannel : IDisposable
{
    string BackendName { get; }
    string VddDeviceName { get; }
    MonitorRect VddBounds { get; }
    MonitorRect PhysicalBounds { get; }
    int TargetRefreshHz { get; }
    int VirtualRefreshHz { get; }
    MirrorViewportForm? Form { get; set; }
    int CurrentFps { get; }
    int CurrentDesktopFps { get; }
    bool TearingEnabled { get; }
    double LastAvgCopyMs { get; }
    double LastAvgPresentMs { get; }
    int AccessLostCount { get; }
    bool HasPresentedValidFrame { get; }
    bool NeedsFallback { get; }
    bool IsCaptureHealthy { get; }
    event Action<IMirrorChannel>? FirstFramePresented;
    event Action<IMirrorChannel>? FallbackRequested;
    event Action<double>? FrameIntervalRecorded;
    void InitializeGraphics();
    void StartSwapchainAndRender(int channelIndex);
    void SuppressCursorForScreenshot(int durationMs);
    void SetScreenshotOverlayCursorSuppressed(bool suppressed);
    void WakeForCursorStateChange();
    void SignalStop();
    void WaitStop(int timeoutMs = 500);
    void StopRender();
}

internal sealed class MirrorChannel : IMirrorChannel
{
    private const uint DXGI_ERROR_WAIT_TIMEOUT = 0x887A0027;
    private const uint DXGI_ERROR_ACCESS_LOST = 0x887A0026;
    private const uint DXGI_ERROR_INVALID_CALL = 0x887A0001;
    private const uint DXGI_ERROR_DEVICE_REMOVED = 0x887A0005;
    private const uint DXGI_ERROR_DEVICE_RESET = 0x887A0007;
    private const uint E_ACCESSDENIED = 0x80070005;

    private readonly string _vddDeviceName;
    private readonly Func<MonitorRect, bool>? _isOverlayActiveOnMonitor;
    private readonly CursorCompositor _cursor = new();
    private IntPtr _lastWin32HCursor;

    private IDXGIFactory2? _factory;
    private IDXGIAdapter1? _adapter;
    private IDXGIOutput1? _vddOutput1;
    private uint _adapterLuidLow;
    private int _adapterLuidHigh;
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private ID2D1Bitmap1? _cursorBitmap;
    private D3D11CursorRenderer? _d3dCursorRenderer;
    private IDXGISwapChain1? _swapChain;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _lastDesktopTex;
    private OutduplMoveRect[] _moveRectBuf = new OutduplMoveRect[32];
    private Vortice.RawRect[] _dirtyRectBuf = new Vortice.RawRect[64];
    private Thread? _renderThread;
    private volatile bool _running;
    private volatile bool _allowTearing;
    private int _frameAccum;
    private int _desktopFrameAccum;
    private long _lastFpsTickMs;
    private double _copyAccumMs;
    private int _copySamples;
    private double _presentAccumMs;
    private int _presentSamples;
    private long _lastPresentTimestamp;
    private double _nextCapSlotMs;
    private long _lastDesktopFrameTimestamp;
    private bool _lastPresentWasMouseOnly;
    private bool _pendingFramePresent;
    private bool _pendingMousePresent;
    private bool _drewCursorLastFrame;
    private bool _hasPresentedOnce;
    private bool _hasValidDesktopCache;
    private bool _needFullFrameCopy;
    private bool _hasPresentedValidFrame;
    private bool _needsFallback;
    private long _renderStartMs;
    private int _consecutiveAcquireFailures;
    private long _firstConsecutiveFailureMs;
    private bool _lastFailureWasAccessDenied;
    private bool _lastFailureWasInvalidOrDevice;
    private bool _wasWaitingForInputDesktop;
    private int _accessLostCount;
    private long _lastErrorLogMs;
    private long _lastCursorMoveMs;
    private int _presentStallSeconds;
    private int _presentHealthySeconds;
    private uint _activeMaxFrameLatency;
    private IntPtr _highResTimer;
    private long _screenshotCursorSuppressUntilMs;
    private volatile bool _screenshotOverlayCursorSuppressed;
    private bool _dxgiHasMouseInfo;
    private bool _dxgiPointerVisible = true;
    private double _pendingCaptureCopyMs;
    private readonly List<Vortice.RawRect> _accumulatedDesktopDirty = new(32);

    public string BackendName => "DXGI";
    public string VddDeviceName => _vddDeviceName;
    public MonitorRect VddBounds { get; }
    public MonitorRect PhysicalBounds { get; }
    public int TargetRefreshHz { get; }
    public int VirtualRefreshHz { get; }
    public MirrorViewportForm? Form { get; set; }
    public int CurrentFps { get; private set; }
    public int CurrentDesktopFps { get; private set; }
    public bool TearingEnabled => _allowTearing;
    public double LastAvgCopyMs { get; private set; }
    public double LastAvgPresentMs { get; private set; }
    public int AccessLostCount { get; private set; }
    public bool HasPresentedValidFrame => Volatile.Read(ref _hasPresentedValidFrame);
    public bool NeedsFallback => Volatile.Read(ref _needsFallback);
    public bool IsCaptureHealthy => _duplication != null && _consecutiveAcquireFailures == 0 && !Volatile.Read(ref _needsFallback);

    public event Action<IMirrorChannel>? FirstFramePresented;
    public event Action<IMirrorChannel>? FallbackRequested;
    public event Action<double>? FrameIntervalRecorded;

    public MirrorChannel(
        string vddDeviceName,
        MonitorRect vddBounds,
        MonitorRect physicalBounds,
        int physicalRefreshHz = 60,
        int virtualRefreshHz = 0,
        Func<MonitorRect, bool>? isOverlayActiveOnMonitor = null)
    {
        _vddDeviceName = vddDeviceName;
        VddBounds = vddBounds;
        PhysicalBounds = physicalBounds;
        TargetRefreshHz = physicalRefreshHz > 0 ? physicalRefreshHz : 60;
        VirtualRefreshHz = virtualRefreshHz > 0 ? virtualRefreshHz : TargetRefreshHz;
        _isOverlayActiveOnMonitor = isOverlayActiveOnMonitor;
    }

    public void InitializeGraphics()
    {
        _factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory2>();

        for (uint ai = 0; _factory.EnumAdapters1(ai, out var adapter).Success; ai++)
        {
            var desc = adapter.Description1;
            bool isSoftware = (desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId == 0x1414;
            if (!isSoftware)
            {
                for (uint oi = 0; adapter.EnumOutputs(oi, out var output).Success; oi++)
                {
                    if (string.Equals(output.Description.DeviceName, _vddDeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        _adapter = adapter;
                        _adapterLuidLow = (uint)desc.Luid.LowPart;
                        _adapterLuidHigh = desc.Luid.HighPart;
                        _vddOutput1 = output.QueryInterface<IDXGIOutput1>();
                        output.Dispose();
                        break;
                    }
                    output.Dispose();
                }
                if (_adapter != null) break;
            }
            adapter.Dispose();
        }

        if (_adapter == null || _vddOutput1 == null)
            throw new InvalidOperationException($"Could not locate {_vddDeviceName} on any hardware GPU adapter.");

        D3D11.D3D11.D3D11CreateDevice(
            _adapter,
            DriverType.Unknown,
            DeviceCreationFlags.BgraSupport,
            null!,
            out ID3D11Device dev,
            out _,
            out ID3D11DeviceContext ctx).CheckError();
        _d3dDevice = dev;
        _d3dContext = ctx;

        _d3dCursorRenderer = D3D11CursorRenderer.TryCreate(_d3dDevice, _d3dContext, _cursor);
        if (_d3dCursorRenderer is not { IsReady: true })
            EnsureD2DFallbackInitialized();
        _hasValidDesktopCache = false;

        _lastDesktopTex = _d3dDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Math.Max(1, VddBounds.Width),
            Height = (uint)Math.Max(1, VddBounds.Height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource
        });
    }

    public void StartSwapchainAndRender(int channelIndex)
    {
        if (Form == null || _factory == null || _d3dDevice == null || _vddOutput1 == null)
            throw new InvalidOperationException("Mirror channel resources not initialized.");

        Form.EnsureHandleCreated();
        Form.EnforcePhysicalBounds();

        bool canTear = false;
        using (var factory5 = _factory.QueryInterfaceOrNull<IDXGIFactory5>())
        {
            if (factory5 != null)
            {
                try { canTear = factory5.PresentAllowTearing; } catch { canTear = false; }
            }
        }
        _allowTearing = canTear && MirrorPacingMath.ShouldUseTearingPresent(TargetRefreshHz);

        _d3dCursorRenderer?.ClearBackBufferCache();
        (_swapChain, _allowTearing) = MirrorDisplayService.CreateMirrorSwapChainForHwnd(
            _factory, _d3dDevice, Form.Handle, PhysicalBounds, _allowTearing);
        _activeMaxFrameLatency = MirrorPacingMath.ComputeMaxFrameLatency(_allowTearing);
        TrySetMaximumFrameLatency(_activeMaxFrameLatency);
        if (_highResTimer == IntPtr.Zero)
            _highResTimer = Win32Native.CreateHighResolutionWaitableTimer();

        _running = true;
        _frameAccum = 0;
        _desktopFrameAccum = 0;
        _copyAccumMs = 0;
        _copySamples = 0;
        _presentAccumMs = 0;
        _presentSamples = 0;
        _lastFpsTickMs = Environment.TickCount64;
        _renderStartMs = _lastFpsTickMs;
        _screenshotOverlayCursorSuppressed = false;
        Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, 0);
        _dxgiHasMouseInfo = false;
        _dxgiPointerVisible = true;
        _pendingCaptureCopyMs = 0;
        _lastPresentTimestamp = 0;
        _nextCapSlotMs = 0.0;
        _lastDesktopFrameTimestamp = 0;
        _lastPresentWasMouseOnly = false;
        _lastErrorLogMs = 0;
        _lastCursorMoveMs = 0;
        _presentStallSeconds = 0;
        _presentHealthySeconds = 0;
        _accumulatedDesktopDirty.Clear();
        _pendingFramePresent = false;
        _pendingMousePresent = false;
        _hasPresentedOnce = false;
        _hasValidDesktopCache = false;
        _needFullFrameCopy = false;
        Volatile.Write(ref _hasPresentedValidFrame, false);
        Volatile.Write(ref _needsFallback, false);
        _consecutiveAcquireFailures = 0;
        _firstConsecutiveFailureMs = 0;
        _lastFailureWasAccessDenied = false;
        _lastFailureWasInvalidOrDevice = false;
        _accessLostCount = 0;
        CurrentFps = 0;
        CurrentDesktopFps = 0;
        LastAvgCopyMs = 0;
        LastAvgPresentMs = 0;
        AccessLostCount = 0;

        try
        {
            _duplication = _vddOutput1.DuplicateOutput(_d3dDevice);
        }
        catch (Exception ex)
        {
            _duplication = null;
            _consecutiveAcquireFailures = 1;
            _firstConsecutiveFailureMs = Environment.TickCount64;
            _lastFailureWasAccessDenied = unchecked((uint)ex.HResult) == E_ACCESSDENIED;
            _lastFailureWasInvalidOrDevice = unchecked((uint)ex.HResult) == DXGI_ERROR_INVALID_CALL;
            AppLogger.Warn("Mirror", $"{_vddDeviceName} initial DuplicateOutput failed (hr=0x{ex.HResult:X8}); attempting recovery/fallback", ex);
        }

        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = $"GhostDisplay.MirrorRender.{channelIndex}"
        };
        _renderThread.Start();
    }

    private void TrySetMaximumFrameLatency(uint maxLatency)
    {
        if (_d3dDevice == null) return;
        using var dxgiDev1 = _d3dDevice.QueryInterfaceOrNull<IDXGIDevice1>();
        try { dxgiDev1?.SetMaximumFrameLatency(maxLatency); } catch { }
    }

    public void SuppressCursorForScreenshot(int durationMs)
    {
        long untilMs = Environment.TickCount64 + Math.Max(0, durationMs);
        Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, untilMs);
    }

    public void SetScreenshotOverlayCursorSuppressed(bool suppressed)
    {
        _screenshotOverlayCursorSuppressed = suppressed;
        if (!suppressed)
            Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, 0);
    }

    public void WakeForCursorStateChange()
    {
    }

    public void SignalStop()
    {
        _running = false;
        CurrentFps = 0;
    }

    public void WaitStop(int timeoutMs = 500)
    {
        _renderThread?.Join(timeoutMs);
        _renderThread = null;
    }

    public void StopRender()
    {
        SignalStop();
        WaitStop(1000);
    }

    private void RenderLoop()
    {
        if (_d3dDevice == null || _d3dContext == null || _swapChain == null || _lastDesktopTex == null)
        {
            return;
        }

        Win32Native.PinCurrentThreadToPcoresAndMmcss("Games", out IntPtr mmcssHandle);
        try
        {
        byte[] shapeScratch = new byte[65536];

        while (_running)
        {
            bool paceDesktopFrames = MirrorPacingMath.ShouldPaceDesktopFrames(VirtualRefreshHz, TargetRefreshHz, _allowTearing);
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastFpsTickMs >= 1000)
            {
                CurrentFps = Interlocked.Exchange(ref _frameAccum, 0);
                CurrentDesktopFps = Interlocked.Exchange(ref _desktopFrameAccum, 0);
                int copySamples = _copySamples;
                LastAvgCopyMs = copySamples > 0 ? Math.Round(_copyAccumMs / copySamples, 2) : 0;
                _copyAccumMs = 0;
                _copySamples = 0;

                int samples = _presentSamples;
                LastAvgPresentMs = samples > 0 ? Math.Round(_presentAccumMs / samples, 2) : 0;
                _presentAccumMs = 0;
                _presentSamples = 0;
                AccessLostCount = Volatile.Read(ref _accessLostCount);
                _lastFpsTickMs = nowMs;

                if (_allowTearing)
                {
                    if (_allowTearing && LastAvgPresentMs >= 8.0 && CurrentFps >= 10)
                    {
                        _presentHealthySeconds = 0;
                        if (++_presentStallSeconds >= 2 && _activeMaxFrameLatency < 2u)
                        {
                            _activeMaxFrameLatency = 2u;
                            TrySetMaximumFrameLatency(2u);
                            AppLogger.Warn("Mirror", $"{_vddDeviceName} detected external DWM/WGC capture stall (pres={LastAvgPresentMs:0.0}ms); raising MaxFrameLatency to 2");
                        }
                    }
                    else if (LastAvgPresentMs > 0.0 && LastAvgPresentMs < 2.0)
                    {
                        _presentStallSeconds = 0;
                        uint baseLatency = MirrorPacingMath.ComputeMaxFrameLatency(_allowTearing);
                        if (++_presentHealthySeconds >= 3 && _activeMaxFrameLatency > baseLatency)
                        {
                            _activeMaxFrameLatency = baseLatency;
                            TrySetMaximumFrameLatency(baseLatency);
                        }
                    }
                    else
                    {
                        _presentStallSeconds = 0;
                        _presentHealthySeconds = 0;
                    }
                }
            }

            if (!_hasPresentedValidFrame &&
                nowMs - _renderStartMs >= 1500 &&
                MirrorRecoveryMath.HasStartupCaptureTimedOut(
                    HasPresentedValidFrame,
                    nowMs - _renderStartMs,
                    Win32Native.IsUserInputDesktopAccessible(),
                    isDuplicationHealthy: IsCaptureHealthy))
            {
                RequestWgcFallback($"DXGI startup timed out after {nowMs - _renderStartMs}ms with 0 captured frames");
                break;
            }

            if (_duplication == null)
            {
                if (!HandleRecoveryStep(
                        nowMs,
                        _lastFailureWasAccessDenied,
                        _lastFailureWasInvalidOrDevice,
                        incrementCount: false))
                {
                    break;
                }
                continue;
            }

            bool hasPending = _pendingFramePresent || _pendingMousePresent;
            double nowTsMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
            double lastPresMs = _lastPresentTimestamp > 0
                ? _lastPresentTimestamp * 1000.0 / Stopwatch.Frequency
                : 0.0;
            double elapsedBeforeAcquireMs = (hasPending && _lastPresentTimestamp > 0)
                ? nowTsMs - lastPresMs
                : 0.0;
            bool cursorActiveRecently = _lastCursorMoveMs > 0 && (nowMs - _lastCursorMoveMs) <= 120;
            double pendingWaitMs = MirrorPacingMath.ComputeHighResPendingWaitMs(
                hasPending,
                _pendingFramePresent,
                paceDesktopFrames,
                elapsedBeforeAcquireMs,
                TargetRefreshHz);

            if (hasPending &&
                MirrorPacingMath.ShouldCapWithPhaseSlot(
                    _hasPresentedOnce,
                    _pendingFramePresent,
                    _lastPresentWasMouseOnly,
                    nowTsMs,
                    lastPresMs,
                    _nextCapSlotMs,
                    TargetRefreshHz,
                    out double capWaitMs) &&
                capWaitMs > pendingWaitMs)
            {
                pendingWaitMs = capWaitMs;
            }

            uint acquireTimeoutMs;
            bool waitedHighResForPending = false;
            if (pendingWaitMs > 0.05 && _highResTimer != IntPtr.Zero)
            {
                Win32Native.WaitHighResolutionTimer(_highResTimer, pendingWaitMs + 0.05);
                waitedHighResForPending = true;
                acquireTimeoutMs = 0u;
            }
            else
            {
                acquireTimeoutMs = MirrorPacingMath.ComputeAcquireTimeoutMs(
                    hasPending,
                    elapsedBeforeAcquireMs,
                    TargetRefreshHz,
                    paceDesktopFrames,
                    cursorActiveRecently);
            }

            var res = _duplication.AcquireNextFrame(acquireTimeoutMs, out var frameInfo, out var desktopRes);
            if (res.Code == unchecked((int)DXGI_ERROR_WAIT_TIMEOUT))
            {
                _consecutiveAcquireFailures = 0;
                _firstConsecutiveFailureMs = 0;
                _lastFailureWasAccessDenied = false;
                _lastFailureWasInvalidOrDevice = false;

                if (!_hasValidDesktopCache)
                    continue;

                bool mouseChangedTimeout = SyncCursorFromOs();
                if (mouseChangedTimeout)
                    _lastCursorMoveMs = nowMs;
                bool overlayActiveHere = _isOverlayActiveOnMonitor?.Invoke(PhysicalBounds) == true;
                bool suppressCursorHere = ScreenshotHotkeyMath.IsCursorSuppressed(
                    _screenshotOverlayCursorSuppressed,
                    Interlocked.Read(ref _screenshotCursorSuppressUntilMs),
                    nowMs);
                bool hasCursorAsset = (_d3dCursorRenderer is { IsReady: true }) || _cursorBitmap != null || !overlayActiveHere;
                bool drawCursorNow = _cursor.PointerVisible && !overlayActiveHere && !suppressCursorHere && hasCursorAsset;

                if (!mouseChangedTimeout && !_pendingFramePresent && !_pendingMousePresent && drawCursorNow == _drewCursorLastFrame)
                    continue;

                if (drawCursorNow != _drewCursorLastFrame)
                {
                    PresentCachedDesktop(drawCursorNow, isMouseOnly: !_pendingFramePresent);
                    _pendingFramePresent = false;
                    _pendingMousePresent = false;
                }
                else if (_pendingFramePresent || _pendingMousePresent || (mouseChangedTimeout && drawCursorNow))
                {
                    long curTs = Stopwatch.GetTimestamp();
                    double elapsedSinceDesktopMs = _lastDesktopFrameTimestamp > 0
                        ? (curTs - _lastDesktopFrameTimestamp) * 1000.0 / Stopwatch.Frequency
                        : double.MaxValue;
                    bool desktopActiveRecently = elapsedSinceDesktopMs <= 35.0;

                    if (!_pendingFramePresent &&
                        !waitedHighResForPending &&
                        MirrorPacingMath.ShouldSuppressTimeoutMousePresent(
                            desktopActiveRecently,
                            elapsedSinceDesktopMs,
                            TargetRefreshHz))
                    {
                        if (mouseChangedTimeout && drawCursorNow)
                            _pendingMousePresent = true;
                        continue;
                    }

                    long presCurTs = Stopwatch.GetTimestamp();
                    double curTsMs = presCurTs * 1000.0 / Stopwatch.Frequency;
                    double lastPresTimeoutMs = _lastPresentTimestamp > 0
                        ? _lastPresentTimestamp * 1000.0 / Stopwatch.Frequency
                        : 0.0;
                    double elapsedSincePresentMs = _lastPresentTimestamp > 0
                        ? curTsMs - lastPresTimeoutMs
                        : double.MaxValue;
                    bool wantTimeoutMouse = _pendingMousePresent || mouseChangedTimeout;
                    bool cursorOrWas = drawCursorNow || _drewCursorLastFrame;

                    if (MirrorPacingMath.ShouldPresentFrame(
                            _hasPresentedOnce,
                            _pendingFramePresent,
                            wantTimeoutMouse,
                            cursorOrWas,
                            elapsedSincePresentMs,
                            TargetRefreshHz,
                            paceDesktopFrames,
                            _lastPresentWasMouseOnly) &&
                        !MirrorPacingMath.ShouldCapWithPhaseSlot(
                            _hasPresentedOnce,
                            _pendingFramePresent,
                            _lastPresentWasMouseOnly,
                            curTsMs,
                            lastPresTimeoutMs,
                            _nextCapSlotMs,
                            TargetRefreshHz,
                            out _))
                    {
                        PresentCachedDesktop(drawCursorNow, isMouseOnly: !_pendingFramePresent);
                        _pendingFramePresent = false;
                        _pendingMousePresent = false;
                    }
                    else
                    {
                        if (mouseChangedTimeout && drawCursorNow)
                            _pendingMousePresent = true;
                        else if (!_pendingFramePresent && !cursorOrWas)
                            _pendingMousePresent = false;
                    }
                }
                continue;
            }
            if (res.Code == unchecked((int)DXGI_ERROR_ACCESS_LOST))
            {
                int lost = Interlocked.Increment(ref _accessLostCount);
                if (lost <= 5 || lost % 10 == 0)
                    AppLogger.Warn("Mirror", $"{_vddDeviceName} DXGI_ERROR_ACCESS_LOST (count={lost}); recreating duplication");
                desktopRes?.Dispose();
                DisposeDuplicationOnly();
                if (!HandleRecoveryStep(nowMs, isAccessDenied: false, isInvalidOrDevice: false, incrementCount: true))
                    break;
                continue;
            }
            if (res.Failure)
            {
                uint errCode = unchecked((uint)res.Code);
                bool isAccessDenied = errCode == E_ACCESSDENIED;
                bool isInvalidOrDevice = errCode is DXGI_ERROR_INVALID_CALL or DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_RESET;
                long errNow = Environment.TickCount64;
                if (errNow - _lastErrorLogMs >= 5000)
                {
                    _lastErrorLogMs = errNow;
                    AppLogger.Warn("Mirror", $"{_vddDeviceName} AcquireNextFrame failed hr=0x{res.Code:X8}");
                }
                desktopRes?.Dispose();
                DisposeDuplicationOnly();
                if (!HandleRecoveryStep(nowMs, isAccessDenied, isInvalidOrDevice, incrementCount: true))
                    break;
                continue;
            }

            _consecutiveAcquireFailures = 0;
            _firstConsecutiveFailureMs = 0;
            _lastFailureWasAccessDenied = false;
            _lastFailureWasInvalidOrDevice = false;

            bool frameChanged = false;
            bool mouseChanged = false;
            try
            {
                if (frameInfo.AccumulatedFrames > 0 && desktopRes != null)
                {
                    long copyT0 = Stopwatch.GetTimestamp();
                    using var desktopTex = desktopRes.QueryInterface<ID3D11Texture2D>();
                    var srcTexDesc = desktopTex.Description;
                    bool cacheMatched = EnsureLastDesktopTexMatches(srcTexDesc);
                    if (_needFullFrameCopy ||
                        !TryCopyDirtyRegions(desktopTex, srcTexDesc, frameInfo.TotalMetadataBufferSize, cacheMatched))
                    {
                        _d3dContext.CopyResource(_lastDesktopTex!, desktopTex);
                        _hasValidDesktopCache = true;
                        _needFullFrameCopy = false;
                        _accumulatedDesktopDirty.Clear();
                    }
                    _pendingCaptureCopyMs += (Stopwatch.GetTimestamp() - copyT0) * 1000.0 / Stopwatch.Frequency;
                    Interlocked.Increment(ref _desktopFrameAccum);
                    _lastDesktopFrameTimestamp = Stopwatch.GetTimestamp();
                    frameChanged = true;
                }

                if (frameInfo.LastMouseUpdateTime != 0)
                {
                    mouseChanged = true;
                    if (frameInfo.PointerShapeBufferSize > 0)
                    {
                        uint reqSize = (uint)frameInfo.PointerShapeBufferSize;
                        if (shapeScratch.Length < reqSize)
                            shapeScratch = new byte[reqSize];

                        unsafe
                        {
                            fixed (byte* pBuf = shapeScratch)
                            {
                                var shapeRes = _duplication.GetFramePointerShape(
                                    (uint)shapeScratch.Length,
                                    (IntPtr)pBuf,
                                    out uint written,
                                    out var shapeInfo);
                                if (shapeRes.Success && written > 0)
                                {
                                    _cursor.UpdateFromDxgiShape(shapeInfo, shapeScratch.AsSpan(0, (int)written));
                                    _d3dCursorRenderer?.UpdateCursorShape(_cursor);
                                    if (_d2dContext != null)
                                    {
                                        _cursorBitmap?.Dispose();
                                        _cursorBitmap = MirrorDisplayService.CreateD2DCursorBitmap(_d2dContext, _cursor);
                                    }
                                    var curCi = new Win32Native.CURSORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.CURSORINFO>() };
                                    if (Win32Native.GetCursorInfo(ref curCi) && curCi.hCursor != IntPtr.Zero)
                                        _lastWin32HCursor = curCi.hCursor;
                                }
                            }
                        }
                    }

                    _dxgiHasMouseInfo = true;
                    _dxgiPointerVisible = frameInfo.PointerPosition.Visible;
                    if (frameInfo.PointerPosition.Visible)
                        _lastCursorMoveMs = nowMs;
                    _cursor.PointerVisible = frameInfo.PointerPosition.Visible;
                    _cursor.PointerX = frameInfo.PointerPosition.Position.X + _cursor.HotSpotX;
                    _cursor.PointerY = frameInfo.PointerPosition.Position.Y + _cursor.HotSpotY;
                }
            }
            finally
            {
                desktopRes?.Dispose();
                try { _duplication.ReleaseFrame(); } catch { }
            }

            if (SyncCursorFromOs())
            {
                mouseChanged = true;
                if (_cursor.PointerVisible)
                    _lastCursorMoveMs = nowMs;
            }

            bool overlayActiveOnPhys = _isOverlayActiveOnMonitor?.Invoke(PhysicalBounds) == true;
            bool suppressCursorAfter = ScreenshotHotkeyMath.IsCursorSuppressed(
                _screenshotOverlayCursorSuppressed,
                Interlocked.Read(ref _screenshotCursorSuppressUntilMs),
                nowMs);
            bool hasCursorAssetAfter = (_d3dCursorRenderer is { IsReady: true }) || _cursorBitmap != null || !overlayActiveOnPhys;
            bool drawCursorHere = _cursor.PointerVisible && !overlayActiveOnPhys && !suppressCursorAfter && hasCursorAssetAfter;

            long curFrameTs = Stopwatch.GetTimestamp();
            double curFrameTsMs = curFrameTs * 1000.0 / Stopwatch.Frequency;
            double lastFramePresMs = _lastPresentTimestamp > 0
                ? _lastPresentTimestamp * 1000.0 / Stopwatch.Frequency
                : 0.0;
            double elapsedMs = _lastPresentTimestamp > 0
                ? curFrameTsMs - lastFramePresMs
                : double.MaxValue;

            bool cursorOrWasAfter = drawCursorHere || _drewCursorLastFrame;
            bool wantFrame = frameChanged || _pendingFramePresent;
            bool wantMouse = mouseChanged || _pendingMousePresent;
            if (_hasValidDesktopCache &&
                MirrorPacingMath.ShouldPresentFrame(
                    _hasPresentedOnce,
                    wantFrame,
                    wantMouse,
                    cursorOrWasAfter,
                    elapsedMs,
                    TargetRefreshHz,
                    paceDesktopFrames,
                    _lastPresentWasMouseOnly) &&
                !MirrorPacingMath.ShouldCapWithPhaseSlot(
                    _hasPresentedOnce,
                    wantFrame,
                    _lastPresentWasMouseOnly,
                    curFrameTsMs,
                    lastFramePresMs,
                    _nextCapSlotMs,
                    TargetRefreshHz,
                    out _))
            {
                PresentCachedDesktop(drawCursorHere, isMouseOnly: !wantFrame);
                _pendingFramePresent = false;
                _pendingMousePresent = false;
            }
            else if (_hasValidDesktopCache)
            {
                if (frameChanged)
                    _pendingFramePresent = true;
                if (mouseChanged && cursorOrWasAfter)
                    _pendingMousePresent = true;
            }
        }
        }
        finally
        {
            Win32Native.RevertMmcss(mmcssHandle);
        }
    }

    private bool SyncCursorFromOs()
    {
        // When DXGI Desktop Duplication explicitly reports PointerPosition.Visible == false,
        // DWM is software-compositing the cursor directly into the desktop texture.
        // Never override that signal or a second cursor will be drawn on top.
        if (_dxgiHasMouseInfo && !_dxgiPointerVisible)
        {
            if (_cursor.PointerVisible)
            {
                _cursor.PointerVisible = false;
                return true;
            }
            return false;
        }

        var ci = new Win32Native.CURSORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.CURSORINFO>() };
        if (!Win32Native.GetCursorInfo(ref ci))
            return false;

        bool showingOnVdd = (ci.flags & Win32Native.CURSOR_SHOWING) != 0 &&
                            VddBounds.Contains(ci.ptScreenPos.X, ci.ptScreenPos.Y);
        if (showingOnVdd)
        {
            bool changed = false;
            if (ci.hCursor != IntPtr.Zero &&
                ci.hCursor != _lastWin32HCursor &&
                Win32CursorIconExtractor.TryExtract(ci.hCursor, out var sprite))
            {
                _lastWin32HCursor = ci.hCursor;
                _cursor.UpdateFromPremultipliedBgra(
                    sprite.Width,
                    sprite.Height,
                    sprite.HotSpotX,
                    sprite.HotSpotY,
                    sprite.PremultipliedBgra);
                _d3dCursorRenderer?.UpdateCursorShape(_cursor);
                if (_d2dContext != null)
                {
                    _cursorBitmap?.Dispose();
                    _cursorBitmap = MirrorDisplayService.CreateD2DCursorBitmap(_d2dContext, _cursor);
                }
                changed = true;
            }

            int nx = ci.ptScreenPos.X - VddBounds.Left;
            int ny = ci.ptScreenPos.Y - VddBounds.Top;
            if (!_cursor.PointerVisible || _cursor.PointerX != nx || _cursor.PointerY != ny)
            {
                _cursor.PointerVisible = true;
                _cursor.PointerX = nx;
                _cursor.PointerY = ny;
                changed = true;
            }
            return changed;
        }

        if (_cursor.PointerVisible)
        {
            _cursor.PointerVisible = false;
            return true;
        }

        return false;
    }

    private bool TryCopyDirtyRegions(
        ID3D11Texture2D desktopTex,
        Texture2DDescription srcDesc,
        uint totalMetadataBytes,
        bool cacheMatched)
    {
        if (!_hasValidDesktopCache || !cacheMatched || totalMetadataBytes == 0 ||
            _duplication == null || _d3dContext == null || _lastDesktopTex == null)
        {
            return false;
        }

        try
        {
            uint moveStructBytes = (uint)Marshal.SizeOf<OutduplMoveRect>();
            uint reqMoveCap = Math.Max((uint)_moveRectBuf.Length, (totalMetadataBytes + moveStructBytes - 1) / moveStructBytes);
            if (_moveRectBuf.Length < reqMoveCap)
                _moveRectBuf = new OutduplMoveRect[reqMoveCap];

            var moveRes = _duplication.GetFrameMoveRects((uint)(_moveRectBuf.Length * moveStructBytes), _moveRectBuf, out uint moveReqBytes);
            if (moveRes.Failure)
                return false;

            int moveCount = (int)(moveReqBytes / moveStructBytes);
            if (moveCount > 0)
                return false;

            uint dirtyStructBytes = (uint)Marshal.SizeOf<Vortice.RawRect>();
            uint reqDirtyCap = Math.Max((uint)_dirtyRectBuf.Length, (totalMetadataBytes + dirtyStructBytes - 1) / dirtyStructBytes);
            if (_dirtyRectBuf.Length < reqDirtyCap)
                _dirtyRectBuf = new Vortice.RawRect[reqDirtyCap];

            var dirtyRes = _duplication.GetFrameDirtyRects((uint)(_dirtyRectBuf.Length * dirtyStructBytes), _dirtyRectBuf, out uint dirtyReqBytes);
            if (dirtyRes.Failure)
                return false;

            int dirtyCount = (int)(dirtyReqBytes / dirtyStructBytes);
            if (dirtyCount <= 0 || dirtyCount > 32)
                return false;

            int fw = (int)srcDesc.Width;
            int fh = (int)srcDesc.Height;
            long totalDirtyPixels = 0;
            for (int i = 0; i < dirtyCount; i++)
            {
                var r = _dirtyRectBuf[i];
                if (MirrorCopyMath.ClampDirtyRect(r.Left, r.Top, r.Right, r.Bottom, fw, fh, out int cl, out int ct, out int cr, out int cb))
                    totalDirtyPixels += (long)(cr - cl) * (cb - ct);
            }

            if (!MirrorCopyMath.ShouldUseDirtyRectCopy(
                    _hasValidDesktopCache,
                    cacheMatched,
                    moveCount,
                    dirtyCount,
                    totalDirtyPixels,
                    fw,
                    fh))
            {
                return false;
            }

            bool overflowedDirty = _accumulatedDesktopDirty.Count + dirtyCount > 24;
            for (int i = 0; i < dirtyCount; i++)
            {
                var r = _dirtyRectBuf[i];
                if (MirrorCopyMath.ClampDirtyRect(r.Left, r.Top, r.Right, r.Bottom, fw, fh, out int cl, out int ct, out int cr, out int cb))
                {
                    _d3dContext.CopySubresourceRegion(
                        _lastDesktopTex,
                        0u,
                        (uint)cl,
                        (uint)ct,
                        0u,
                        desktopTex,
                        0u,
                        new Box(cl, ct, 0, cr, cb, 1));
                    if (!overflowedDirty)
                        _accumulatedDesktopDirty.Add(new Vortice.RawRect(cl, ct, cr, cb));
                }
            }

            if (overflowedDirty)
                _accumulatedDesktopDirty.Clear();

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void EnsureD2DFallbackInitialized()
    {
        if (_d2dContext != null || _d3dDevice == null)
            return;

        using var dxgiDev = _d3dDevice.QueryInterface<IDXGIDevice>();
        _d2dFactory = D2D.D2D1.D2D1CreateFactory<ID2D1Factory1>();
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDev);
        _d2dContext = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _cursorBitmap = MirrorDisplayService.CreateD2DCursorBitmap(_d2dContext, _cursor);
    }

    private void PresentCachedDesktop(bool drawCursor, bool isMouseOnly = false)
    {
        if (!_hasValidDesktopCache || _swapChain == null || _d3dContext == null || _lastDesktopTex == null)
            return;

        long preT0 = Stopwatch.GetTimestamp();
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        var srcDesc = _lastDesktopTex.Description;
        var dstDesc = backBuffer.Description;
        bool exactMatch = srcDesc.Width == dstDesc.Width &&
                          srcDesc.Height == dstDesc.Height &&
                          srcDesc.Format == dstDesc.Format;

        bool drewCursor = false;
        if (exactMatch)
        {
            _d3dContext.CopyResource(backBuffer, _lastDesktopTex);
            if (drawCursor)
            {
                if (_d3dCursorRenderer is { IsReady: true })
                {
                    float dx = _cursor.PointerX - _cursor.HotSpotX;
                    float dy = _cursor.PointerY - _cursor.HotSpotY;
                    _d3dCursorRenderer.DrawCursor(
                        backBuffer,
                        (int)dstDesc.Width,
                        (int)dstDesc.Height,
                        dx,
                        dy,
                        _cursor.Width,
                        _cursor.Height);
                    drewCursor = true;
                }
                else
                {
                    EnsureD2DFallbackInitialized();
                    if (_cursorBitmap != null)
                    {
                        DrawWithD2D(backBuffer, dstDesc, srcDesc, exactMatch: true, drawCursor: true);
                        drewCursor = true;
                    }
                }
            }
        }
        else
        {
            EnsureD2DFallbackInitialized();
            bool drawD2dCursor = drawCursor && _cursorBitmap != null;
            DrawWithD2D(backBuffer, dstDesc, srcDesc, exactMatch: false, drawCursor: drawD2dCursor);
            drewCursor = drawD2dCursor;
        }

        double preMs = (Stopwatch.GetTimestamp() - preT0) * 1000.0 / Stopwatch.Frequency;
        _copyAccumMs += preMs + _pendingCaptureCopyMs;
        _pendingCaptureCopyMs = 0;
        _copySamples++;

        _drewCursorLastFrame = drewCursor;
        long t0 = Stopwatch.GetTimestamp();
        uint syncInterval = MirrorPacingMath.ComputePresentSyncInterval(_allowTearing);
        var presentFlags = _allowTearing ? PresentFlags.AllowTearing : PresentFlags.None;
        SharpGen.Runtime.Result presRes = _swapChain.Present(syncInterval, presentFlags);
        if (presRes.Failure && _allowTearing)
        {
            _allowTearing = false;
            presRes = _swapChain.Present(MirrorPacingMath.ComputePresentSyncInterval(false), PresentFlags.None);
        }

        _accumulatedDesktopDirty.Clear();

        long endTs = Stopwatch.GetTimestamp();
        double endTsMs = endTs * 1000.0 / Stopwatch.Frequency;
        double presMs = (endTs - t0) * 1000.0 / Stopwatch.Frequency;
        long prevPresTs = _lastPresentTimestamp;
        _lastPresentTimestamp = endTs;
        _nextCapSlotMs = MirrorPacingMath.AdvanceFrameCapSlotMs(
            endTsMs,
            _nextCapSlotMs,
            TargetRefreshHz,
            isMouseToDesktopUpgrade: !isMouseOnly && _lastPresentWasMouseOnly);
        _lastPresentWasMouseOnly = isMouseOnly;
        _presentAccumMs += presMs;
        _presentSamples++;
        if (prevPresTs > 0 && presRes.Success)
        {
            double frameDtMs = (endTs - prevPresTs) * 1000.0 / Stopwatch.Frequency;
            FrameIntervalRecorded?.Invoke(frameDtMs);
        }
        bool notifyFirst = presRes.Success && !Volatile.Read(ref _hasPresentedValidFrame);
        _hasPresentedOnce = true;
        Interlocked.Increment(ref _frameAccum);
        if (notifyFirst)
        {
            Volatile.Write(ref _hasPresentedValidFrame, true);
            try { FirstFramePresented?.Invoke(this); } catch { }
        }
    }

    private void DrawWithD2D(
        ID3D11Texture2D backBuffer,
        Texture2DDescription dstDesc,
        Texture2DDescription srcDesc,
        bool exactMatch,
        bool drawCursor)
    {
        if (_d2dContext == null || _lastDesktopTex == null)
            return;

        _d3dCursorRenderer?.InvalidatePipelineState();

        using var dstSurface = backBuffer.QueryInterface<IDXGISurface>();
        using var targetBmp = _d2dContext.CreateBitmapFromDxgiSurface(
            dstSurface,
            new BitmapProperties1(
                new PixelFormat(Format.B8G8R8A8_UNorm, DCommonAlphaMode.Ignore),
                96f, 96f,
                BitmapOptions.Target | BitmapOptions.CannotDraw));

        _d2dContext.Target = targetBmp;
        _d2dContext.BeginDraw();

        if (!exactMatch)
        {
            using var srcSurface = _lastDesktopTex.QueryInterface<IDXGISurface>();
            using var srcBmp = _d2dContext.CreateBitmapFromDxgiSurface(
                srcSurface,
                new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, DCommonAlphaMode.Ignore),
                    96f, 96f,
                    BitmapOptions.None));
            _d2dContext.DrawBitmap(
                srcBmp,
                new Vortice.Mathematics.Rect(0, 0, dstDesc.Width, dstDesc.Height),
                1.0f,
                BitmapInterpolationMode.Linear,
                new Vortice.Mathematics.Rect(0, 0, srcDesc.Width, srcDesc.Height));
        }

        if (drawCursor && _cursorBitmap != null)
        {
            float scaleX = srcDesc.Width > 0 ? (float)dstDesc.Width / srcDesc.Width : 1f;
            float scaleY = srcDesc.Height > 0 ? (float)dstDesc.Height / srcDesc.Height : 1f;
            float dx = (_cursor.PointerX - _cursor.HotSpotX) * scaleX;
            float dy = (_cursor.PointerY - _cursor.HotSpotY) * scaleY;
            var destRect = new Vortice.Mathematics.Rect(dx, dy, _cursor.Width * scaleX, _cursor.Height * scaleY);
            var srcRect = new Vortice.Mathematics.Rect(0, 0, _cursor.Width, _cursor.Height);
            _d2dContext.DrawBitmap(_cursorBitmap, destRect, 1.0f, BitmapInterpolationMode.NearestNeighbor, srcRect);
        }

        _d2dContext.EndDraw();
        _d2dContext.Target = null;
    }

    private bool EnsureLastDesktopTexMatches(Texture2DDescription srcDesc)
    {
        if (_d3dDevice == null) return false;
        if (_lastDesktopTex != null &&
            _lastDesktopTex.Description.Width == srcDesc.Width &&
            _lastDesktopTex.Description.Height == srcDesc.Height &&
            _lastDesktopTex.Description.Format == srcDesc.Format)
        {
            return true;
        }

        _hasValidDesktopCache = false;
        _lastDesktopTex?.Dispose();
        _lastDesktopTex = _d3dDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = srcDesc.Width,
            Height = srcDesc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = srcDesc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource
        });
        return false;
    }

    private void DisposeDuplicationOnly()
    {
        _needFullFrameCopy = true;
        _dxgiHasMouseInfo = false;
        _dxgiPointerVisible = true;
        _accumulatedDesktopDirty.Clear();
        try { _duplication?.Dispose(); } catch { }
        _duplication = null;
    }

    private void RequestWgcFallback(string reason)
    {
        if (Volatile.Read(ref _needsFallback))
            return;

        Volatile.Write(ref _needsFallback, true);
        AppLogger.Warn("Mirror", $"{_vddDeviceName} {reason}; requesting WGC fallback");
        try { FallbackRequested?.Invoke(this); } catch { }
    }

    private bool HandleRecoveryStep(long nowMs, bool isAccessDenied, bool isInvalidOrDevice, bool incrementCount)
    {
        if (incrementCount)
        {
            _consecutiveAcquireFailures++;
            if (_firstConsecutiveFailureMs == 0)
                _firstConsecutiveFailureMs = nowMs;
            _lastFailureWasAccessDenied = isAccessDenied;
            _lastFailureWasInvalidOrDevice = isInvalidOrDevice;
        }
        else if (_firstConsecutiveFailureMs == 0)
        {
            _firstConsecutiveFailureMs = nowMs;
        }

        var action = MirrorRecoveryMath.DecideRecoveryAction(
            Win32Native.IsUserInputDesktopAccessible(),
            isAccessDenied,
            isInvalidOrDevice,
            _consecutiveAcquireFailures,
            Math.Max(0, nowMs - _firstConsecutiveFailureMs),
            HasPresentedValidFrame,
            Math.Max(0, nowMs - _renderStartMs));

        if (action == MirrorRecoveryAction.FallbackToWgc)
        {
            RequestWgcFallback($"DXGI unrecoverable after {_consecutiveAcquireFailures} failure(s) over {Math.Max(0, nowMs - _firstConsecutiveFailureMs)}ms");
            return false;
        }

        int delayMs = MirrorRecoveryMath.ComputeRetryDelayMs(action, _consecutiveAcquireFailures);
        if (delayMs > 0)
            Thread.Sleep(delayMs);

        if (!_running)
            return false;

        if (action == MirrorRecoveryAction.WaitAccessDenied)
        {
            _wasWaitingForInputDesktop = true;
            _consecutiveAcquireFailures = 0;
            _firstConsecutiveFailureMs = 0;
            return true;
        }

        return TryRebindAndRecreateDuplication(
            rebindOutput: action == MirrorRecoveryAction.RebindOutputAndDuplication,
            countFailureOnDuplicateError: !incrementCount);
    }

    private bool TryRebindAndRecreateDuplication(bool rebindOutput, bool countFailureOnDuplicateError = true)
    {
        if (!_running || _d3dDevice == null)
            return false;

        try
        {
            if (_d3dDevice.DeviceRemovedReason.Failure)
            {
                RequestWgcFallback($"D3D11 device removed/reset (0x{_d3dDevice.DeviceRemovedReason.Code:X8})");
                return false;
            }
        }
        catch { }

        DisposeDuplicationOnly();

        if (rebindOutput)
        {
            try
            {
                _vddOutput1?.Dispose(); _vddOutput1 = null;
                _adapter?.Dispose(); _adapter = null;
                _factory?.Dispose(); _factory = null;

                _factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory2>();
                for (uint ai = 0; _factory.EnumAdapters1(ai, out var adapter).Success; ai++)
                {
                    var desc = adapter.Description1;
                    bool isSoftware = (desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId == 0x1414;
                    if (!isSoftware)
                    {
                        for (uint oi = 0; adapter.EnumOutputs(oi, out var output).Success; oi++)
                        {
                            if (string.Equals(output.Description.DeviceName, _vddDeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                bool sameAdapter = (uint)desc.Luid.LowPart == _adapterLuidLow &&
                                                   desc.Luid.HighPart == _adapterLuidHigh;
                                if (!sameAdapter)
                                {
                                    output.Dispose();
                                    adapter.Dispose();
                                    RequestWgcFallback("DXGI output moved to a different GPU adapter");
                                    return false;
                                }
                                _adapter = adapter;
                                _vddOutput1 = output.QueryInterface<IDXGIOutput1>();
                                output.Dispose();
                                break;
                            }
                            output.Dispose();
                        }
                        if (_adapter != null) break;
                    }
                    adapter.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Mirror", $"{_vddDeviceName} DXGI output rebind failed", ex);
            }
        }

        try
        {
            if (_vddOutput1 != null && _d3dDevice != null && _running)
            {
                _duplication = _vddOutput1.DuplicateOutput(_d3dDevice);
                if (_wasWaitingForInputDesktop)
                {
                    _wasWaitingForInputDesktop = false;
                    try { FirstFramePresented?.Invoke(this); } catch { }
                }
                return true;
            }
            if (countFailureOnDuplicateError)
                _consecutiveAcquireFailures++;
            return true;
        }
        catch (Exception ex)
        {
            _duplication = null;
            if (countFailureOnDuplicateError)
                _consecutiveAcquireFailures++;
            if (_firstConsecutiveFailureMs == 0)
                _firstConsecutiveFailureMs = Environment.TickCount64;
            uint hr = unchecked((uint)ex.HResult);
            _lastFailureWasAccessDenied = hr == E_ACCESSDENIED;
            _lastFailureWasInvalidOrDevice = HasPresentedValidFrame
                ? (hr is DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_RESET)
                : (hr is DXGI_ERROR_INVALID_CALL or DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_RESET);

            long errNow = Environment.TickCount64;
            if (errNow - _lastErrorLogMs >= 5000)
            {
                _lastErrorLogMs = errNow;
                AppLogger.Warn("Mirror", $"{_vddDeviceName} DuplicateOutput recreate failed (hr=0x{ex.HResult:X8})", ex);
            }
            return true;
        }
    }

    public void Dispose()
    {
        StopRender();
        if (_highResTimer != IntPtr.Zero)
        {
            Win32Native.CloseHandle(_highResTimer);
            _highResTimer = IntPtr.Zero;
        }
        try
        {
            _d3dContext?.ClearState();
            _d3dContext?.Flush();
        }
        catch { }
        _d3dCursorRenderer?.Dispose(); _d3dCursorRenderer = null;
        _cursorBitmap?.Dispose(); _cursorBitmap = null;
        _lastDesktopTex?.Dispose(); _lastDesktopTex = null;
        _duplication?.Dispose(); _duplication = null;
        _swapChain?.Dispose(); _swapChain = null;
        _d2dContext?.Dispose(); _d2dContext = null;
        _d2dDevice?.Dispose(); _d2dDevice = null;
        _d2dFactory?.Dispose(); _d2dFactory = null;
        _d3dContext?.Dispose(); _d3dContext = null;
        _d3dDevice?.Dispose(); _d3dDevice = null;
        _vddOutput1?.Dispose(); _vddOutput1 = null;
        _adapter?.Dispose(); _adapter = null;
        _factory?.Dispose(); _factory = null;
    }
}

public sealed class MirrorDisplayService : IDisposable
{
    public event Action<bool>? ScreenshotOverlayStateChanged;

    public static void WarmUpResources() => D3D11CursorRenderer.WarmUpShaders();

    internal static (IDXGISwapChain1 SwapChain, bool AllowTearing) CreateMirrorSwapChainForHwnd(
        IDXGIFactory2 factory,
        ID3D11Device d3dDevice,
        IntPtr hwnd,
        MonitorRect physicalBounds,
        bool allowTearing)
    {
        var scDesc = new SwapChainDescription1
        {
            Width = (uint)physicalBounds.Width,
            Height = (uint)physicalBounds.Height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = MirrorPacingMath.ComputeMirrorSwapChainBufferCount(allowTearing),
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = DxgiAlphaMode.Ignore,
            Flags = allowTearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None
        };

        IDXGISwapChain1 swapChain;
        try
        {
            swapChain = factory.CreateSwapChainForHwnd(d3dDevice, hwnd, scDesc);
        }
        catch when (allowTearing)
        {
            allowTearing = false;
            scDesc.Flags = SwapChainFlags.None;
            scDesc.BufferCount = MirrorPacingMath.ComputeMirrorSwapChainBufferCount(false);
            swapChain = factory.CreateSwapChainForHwnd(d3dDevice, hwnd, scDesc);
        }

        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
        return (swapChain, allowTearing);
    }

    private readonly object _sync = new();
    private readonly List<IMirrorChannel> _channels = new();
    private volatile IMirrorChannel[] _channelsSnapshot = Array.Empty<IMirrorChannel>();
    private readonly List<MirrorViewportForm> _forms = new();
    private volatile MirrorViewportForm[] _formsSnapshot = Array.Empty<MirrorViewportForm>();
    private volatile bool _lastScreenshotOverlayVisible;
    private long _lastZOrderReassertLogMs;
    private long _lastGlassRelayerLogMs;
    private string _lastOccludingLogClass = "";
    private int _suppressedOccludingLogCount;

    private Thread? _uiThread;
    private ApplicationContext? _appContext;
    private MirrorMouseRouter? _mouseRouter;
    private ParkedTaskbarSuppressor? _parkedTaskbarSuppressor;
    private CaptureExcludedBridge? _glassBridge;
    private GlassCursorOverlay? _glassCursorOverlay;
    private volatile IGlassHoverHitTester? _glassHoverHitTester;
    private volatile bool _glassBridgeEnabled = true;
    private volatile bool _running;
    private bool _timerPeriodActive;
    private CancellationTokenSource? _dxgiPromotionCts;
    private Task? _dxgiPromotionTask;

    public bool IsRunning => _running;
    public int ActiveChannelCount
    {
        get { lock (_sync) return _running ? _channels.Count : 0; }
    }

    public int CurrentMirrorFps
    {
        get
        {
            lock (_sync)
            {
                if (!_running || _channels.Count == 0) return 0;
                return _channels[0].CurrentFps;
            }
        }
    }

    public static string FormatFpsSummary(IReadOnlyList<int> channelFps)
    {
        if (channelFps.Count == 0) return "—";
        if (channelFps.All(f => f <= 0)) return "Idle";
        return string.Join(" / ", channelFps.Select(f => f > 0 ? $"{f} FPS" : "Idle"));
    }

    public string MirrorFpsSummary
    {
        get
        {
            lock (_sync)
            {
                if (!_running || _channels.Count == 0) return "—";
                return FormatFpsSummary(_channels.Select(c => c.CurrentFps).ToList());
            }
        }
    }

    public string ActiveBackendSummary
    {
        get
        {
            lock (_sync)
            {
                if (!_running || _channels.Count == 0) return "";
                return string.Join("+", _channels.Select(c => c.BackendName).Distinct(StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    public readonly record struct ChannelPerfSample(
        string VddDeviceName,
        string BackendName,
        int Width,
        int Height,
        int VirtualRefreshHz,
        int TargetRefreshHz,
        int DesktopFps,
        int PresentFps,
        double AvgCopyMs,
        double AvgPresentMs,
        bool TearingEnabled,
        int AccessLostCount,
        bool IsHealthy);

    public IReadOnlyList<ChannelPerfSample> GetChannelPerfSnapshots()
    {
        lock (_sync)
        {
            if (!_running || _channels.Count == 0)
                return Array.Empty<ChannelPerfSample>();

            var list = new List<ChannelPerfSample>(_channels.Count);
            foreach (var c in _channels)
            {
                list.Add(new ChannelPerfSample(
                    c.VddDeviceName,
                    c.BackendName,
                    c.VddBounds.Width,
                    c.VddBounds.Height,
                    c.VirtualRefreshHz,
                    c.TargetRefreshHz,
                    c.CurrentDesktopFps,
                    c.CurrentFps,
                    c.LastAvgCopyMs,
                    c.LastAvgPresentMs,
                    c.TearingEnabled,
                    c.AccessLostCount,
                    c.IsCaptureHealthy));
            }
            return list;
        }
    }

    public string GetChannelDiagnosticsSummary()
    {
        lock (_sync)
        {
            if (!_running || _channels.Count == 0) return "";
            string baseSummary = string.Join(" | ", _channels.Select(c =>
                $"{c.VddDeviceName} [{c.BackendName}] {c.VddBounds.Width}x{c.VddBounds.Height}({c.VirtualRefreshHz}->{c.TargetRefreshHz}Hz) desk={c.CurrentDesktopFps}fps pres={c.CurrentFps}fps copy={c.LastAvgCopyMs:0.00}ms pres={c.LastAvgPresentMs:0.00}ms(tear={(c.TearingEnabled ? 1 : 0)},lost={c.AccessLostCount})"));
            return $"{baseSummary} | glass={(_glassBridge?.BridgedCount ?? 0)}/{(_glassBridge?.PortalCount ?? 0)}";
        }
    }

    public (double AvgTotalLatencyMs, int TotalAccessLost) GetAggregateLatencyAndLost()
    {
        lock (_sync)
        {
            if (!_running || _channels.Count == 0) return (0, 0);
            double sumMs = 0;
            int count = 0;
            int lost = 0;
            foreach (var c in _channels)
            {
                lost += c.AccessLostCount;
                double chLat = c.LastAvgCopyMs + c.LastAvgPresentMs;
                if (chLat > 0)
                {
                    sumMs += chLat;
                    count++;
                }
            }
            return (count > 0 ? Math.Round(sumMs / count, 2) : 0, lost);
        }
    }

    public IReadOnlyList<LockMirrorChannelSpec> GetActiveChannelSpecs()
    {
        lock (_sync)
        {
            if (_channels.Count == 0)
                return Array.Empty<LockMirrorChannelSpec>();

            var result = new List<LockMirrorChannelSpec>(_channels.Count);
            foreach (var ch in _channels)
            {
                if (string.IsNullOrWhiteSpace(ch.VddDeviceName) || ch.VddBounds.IsEmpty || ch.PhysicalBounds.IsEmpty)
                    continue;
                result.Add(new LockMirrorChannelSpec(
                    ch.VddDeviceName,
                    ch.VddBounds,
                    ch.PhysicalBounds,
                    ch.TargetRefreshHz,
                    ch.VirtualRefreshHz));
            }
            return result;
        }
    }

    public void SetGlassHoverHitTester(IGlassHoverHitTester? hitTester)
    {
        _glassHoverHitTester = hitTester;
        GlassCursorOverlay? overlay;
        lock (_sync)
        {
            overlay = _glassCursorOverlay;
        }
        overlay?.SetHoverHitTester(hitTester);
    }

    public void SetPortalsPaused(bool paused)
    {
        MirrorMouseRouter? router;
        lock (_sync)
        {
            router = _mouseRouter;
        }
        router?.SetPortalsPaused(paused);
    }

    public bool IsAllIddDirectActive
    {
        get { lock (_sync) return IsAllIddDirectActiveLocked(); }
    }

    private bool IsAllIddDirectActiveLocked() =>
        _channels.Count > 0 && _channels.All(c => c is IddSharedMirrorChannel);

    public void SetGlassBridgeEnabled(bool enabled)
    {
        lock (_sync)
        {
            _glassBridgeEnabled = enabled;
            if (!_running) return;

            bool effectiveBridge = enabled && !IsAllIddDirectActiveLocked();
            _parkedTaskbarSuppressor?.SetSkipCaptureExcludedRescue(effectiveBridge);

            if (!effectiveBridge)
            {
                if (_glassBridge != null)
                {
                    _glassBridge.Stop(restoreWindowsToVirtual: true);
                    _glassBridge = null;
                    _mouseRouter?.UpdateGlassRegions(Array.Empty<BridgedGlassRegion>());
                    _mouseRouter?.UpdatePortals(Array.Empty<GlassPortalRect>());
                    _glassCursorOverlay?.Stop();
                    _glassCursorOverlay = null;
                    ReassertMirrorViewportsTopMost();
                    _parkedTaskbarSuppressor?.TriggerImmediateSweep();
                    AppLogger.Info("GlassBridge", "Glass & Notch App Bridge disabled live");
                }
            }
            else if (_glassBridge == null && _channels.Count > 0)
            {
                var v2pPairs = _channels.Select(c => (Virtual: c.VddBounds, Physical: c.PhysicalBounds)).ToList();
                var interactiveBounds = _channels.Select(c => c.VddBounds).Where(b => !b.IsEmpty).ToList();
                if (_glassCursorOverlay == null)
                {
                    _glassCursorOverlay = new GlassCursorOverlay();
                    _glassCursorOverlay.SetHoverHitTester(_glassHoverHitTester);
                    _glassCursorOverlay.Start();
                    _mouseRouter?.AttachCursorOverlay(_glassCursorOverlay);
                }
                _glassBridge = new CaptureExcludedBridge(
                    v2pPairs,
                    portals => _mouseRouter?.UpdatePortals(portals),
                    ReassertMirrorViewportsTopMost,
                    (proc, title) =>
                    {
                        _mouseRouter?.RefreshHookOrder();
                        GlassWindowBridged?.Invoke(proc, title);
                    },
                    regions =>
                    {
                        _glassCursorOverlay?.UpdateRegions(regions);
                        _mouseRouter?.UpdateGlassRegions(regions);
                    });
                _glassBridge.Start();
                AppLogger.Info("GlassBridge", "Glass & Notch App Bridge enabled live");
            }
        }
    }

    public string LastError { get; private set; } = "";
    public event Action<string, string>? CaptureExcludedWindowDetected;
    public event Action<string, string>? GlassWindowBridged;
    public event Action<string>? ElevatedWindowBlocked;
    public event Action<double>? FrameIntervalRecorded;

    public static object CheckMirrorGraphicsInit()
    {
        var store = new SettingsStore();
        var dxgi = new DxgiService();
        var topology = new DisplayTopologyService(store, dxgi);
        var topo = topology.InspectTopology();

        var activeVddNames = topo.VddMonitors
            .Where(v => v.IsActive && !string.IsNullOrWhiteSpace(v.GdiDeviceName))
            .Select(v => v.GdiDeviceName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        IDXGIAdapter1? bestAdapter = null;
        long bestVram = -1;
        string adapterName = "";
        int vddOutputsOnDgpu = 0;

        for (uint ai = 0; factory.EnumAdapters1(ai, out var adapter).Success; ai++)
        {
            var desc = adapter.Description1;
            bool isSoftware = (desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId == 0x1414;
            if (isSoftware)
            {
                adapter.Dispose();
                continue;
            }

            long vram = (long)((ulong)desc.DedicatedVideoMemory);
            int matchedOutputs = 0;
            for (uint oi = 0; adapter.EnumOutputs(oi, out var output).Success; oi++)
            {
                using (output)
                {
                    if (activeVddNames.Contains(output.Description.DeviceName))
                        matchedOutputs++;
                }
            }

            bool isBetter = bestAdapter == null ||
                            (matchedOutputs > vddOutputsOnDgpu) ||
                            (matchedOutputs == vddOutputsOnDgpu && vram > bestVram);
            if (isBetter)
            {
                bestAdapter?.Dispose();
                bestAdapter = adapter;
                bestVram = vram;
                adapterName = desc.Description.Trim();
                vddOutputsOnDgpu = Math.Max(vddOutputsOnDgpu, matchedOutputs);
            }
            else
            {
                adapter.Dispose();
            }
        }

        if (bestAdapter == null)
            throw new InvalidOperationException("No hardware DXGI GPU adapter found.");

        uint testW = (uint)Math.Max(1, topo.PhysicalPrimaryBounds.Width > 0 ? topo.PhysicalPrimaryBounds.Width : 1920);
        uint testH = (uint)Math.Max(1, topo.PhysicalPrimaryBounds.Height > 0 ? topo.PhysicalPrimaryBounds.Height : 1080);

        try
        {
            D3D11.D3D11.D3D11CreateDevice(
                bestAdapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                null!,
                out ID3D11Device d3dDevice,
                out D3DFeatureLevel featureLevel,
                out ID3D11DeviceContext d3dContext).CheckError();

            using (d3dDevice)
            using (d3dContext)
            using (var dxgiDev = d3dDevice.QueryInterface<IDXGIDevice>())
            using (var d2dFactory = D2D.D2D1.D2D1CreateFactory<ID2D1Factory1>())
            using (var d2dDevice = d2dFactory.CreateDevice(dxgiDev))
            using (var d2dCtx = d2dDevice.CreateDeviceContext(DeviceContextOptions.None))
            using (var testTex = d3dDevice.CreateTexture2D(new Texture2DDescription
            {
                Width = testW,
                Height = testH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
            }))
            {
                var cursor = new CursorCompositor();
                using var bmp = CreateD2DCursorBitmap(d2dCtx, cursor);
                bool d3dCursorReady = D3D11CursorRenderer.SelfTestCompileAndCreate(d3dDevice, d3dContext, out string d3dCursorErr);
                var (wgcSupported, wgcInteropReady, wgcProbeError) = WgcInterop.ProbeWgcReadiness(dxgiDev.NativePointer);
                var adapterInv = VddAdapterManager.InspectMttAdapters();
                return new
                {
                    Ready = testTex.Description.Width == testW && bmp != null && d3dCursorReady,
                    DgpuAdapter = adapterName,
                    FeatureLevel = featureLevel.ToString(),
                    AvailableVddCount = topo.AvailableVddCount,
                    ActiveVddCount = topo.ActiveVddCount,
                    VddOutputsFoundOnDgpu = vddOutputsOnDgpu,
                    D3dCursorShaderReady = d3dCursorReady,
                    D3dCursorShaderError = d3dCursorErr,
                    WgcSupported = wgcSupported,
                    WgcInteropReady = wgcInteropReady,
                    WgcProbeError = wgcProbeError,
                    MttAdapterInstanceCount = adapterInv.InstanceCount,
                    MttInstanceIds = adapterInv.InstanceIds,
                    MttInfFound = adapterInv.InfFound,
                    MttInfPath = adapterInv.InfPath
                };
            }
        }
        finally
        {
            bestAdapter.Dispose();
        }
    }

    public bool Start(
        TopologyInfo topology,
        IReadOnlyList<MirrorPairRecord>? pairs = null,
        bool enableGlassBridge = true,
        bool moveWindowsOnStart = true,
        Action? onBeforeGuardStart = null)
    {
        lock (_sync)
        {
            if (_running) return true;
            LastError = "";
            _glassBridgeEnabled = enableGlassBridge;
            var swTotal = Stopwatch.StartNew();
            var swPhase = Stopwatch.StartNew();

            var channelSpecs = BuildChannelSpecs(topology, pairs);
            if (channelSpecs.Count == 0)
            {
                LastError = "Mirror requires at least one active Ghost virtual display paired with a physical monitor.";
                return false;
            }

            try
            {
                D3D11CursorRenderer.WarmUpShaders();
                bool iddInitialized = false;
                var requiredSizes = channelSpecs.Select(s => (s.VddBounds.Width, s.VddBounds.Height)).ToList();
                if (IddSharedFeedRegistry.HasAnyFreshSlotForSpecs(requiredSizes, waitMs: 3000))
                {
                    try
                    {
                        InitializeChannelsForSpecs(channelSpecs, spec => new IddSharedMirrorChannel(
                            spec.VddGdiDevice,
                            spec.VddBounds,
                            spec.PhysicalBounds,
                            spec.PhysicalRefreshHz,
                            spec.VirtualRefreshHz,
                            physBounds => _glassCursorOverlay?.IsShowingOnMonitor(physBounds) == true));
                        iddInitialized = true;
                    }
                    catch (Exception iddEx)
                    {
                        AppLogger.Warn("Mirror", "IDD shared mirror channel init failed; falling back to DXGI", iddEx);
                        DisposeChannels();
                    }
                }
                else
                {
                    AppLogger.Warn("Mirror", "IDD shared feed did not publish a fresh slot within 3000ms; falling back to DXGI");
                }

                if (!iddInitialized)
                {
                    try
                    {
                        InitializeChannelsForSpecs(channelSpecs, spec => new MirrorChannel(
                            spec.VddGdiDevice,
                            spec.VddBounds,
                            spec.PhysicalBounds,
                            spec.PhysicalRefreshHz,
                            spec.VirtualRefreshHz,
                            physBounds => _glassCursorOverlay?.IsShowingOnMonitor(physBounds) == true));
                    }
                    catch (Exception dxgiEx) when (WgcInterop.IsSupported())
                    {
                        AppLogger.Warn("Mirror", "DXGI mirror channel init failed; falling back to WGC", dxgiEx);
                        DisposeChannels();

                        InitializeChannelsForSpecs(channelSpecs, spec => new WgcMirrorChannel(
                            spec.VddGdiDevice,
                            spec.VddBounds,
                            spec.PhysicalBounds,
                            spec.PhysicalRefreshHz,
                            spec.VirtualRefreshHz,
                            physBounds => _glassCursorOverlay?.IsShowingOnMonitor(physBounds) == true));
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = $"Mirror graphics init failed: {ex.Message}";
                AppLogger.Error("Mirror", "Mirror graphics init failed", ex);
                DisposeChannels();
                return false;
            }
            long gfxInitMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            var mirroredPhysicals = _channels.Select(c => c.PhysicalBounds).ToHashSet();
            var interactiveBounds = new List<MonitorRect>();
            interactiveBounds.AddRange(_channels.Select(c => c.VddBounds));
            interactiveBounds.AddRange(topology.PhysicalBounds.Where(b => !b.IsEmpty && !mirroredPhysicals.Contains(b)));

            var ready = new ManualResetEventSlim(false);
            string uiThreadErr = "";
            _lastScreenshotOverlayVisible = false;
            _running = true;

            _uiThread = new Thread(() =>
            {
                try
                {
                    _appContext = new ApplicationContext();
                    foreach (var ch in _channels)
                    {
                        var form = new MirrorViewportForm(ch.PhysicalBounds);
                        form.EnsureHandleCreated();
                        ch.Form = form;
                        _forms.Add(form);
                    }
                    _formsSnapshot = _forms.ToArray();

                    for (int i = 0; i < _channels.Count; i++)
                    {
                        var ch = _channels[i];
                        WireChannelCallbacks(ch, isPrimaryChannel: i == 0);
                        try
                        {
                            ch.StartSwapchainAndRender(i);
                        }
                        catch (Exception ex)
                        {
                            if ((ch is MirrorChannel || ch is IddSharedMirrorChannel) && WgcInterop.IsSupported())
                            {
                                AppLogger.Warn("Mirror", $"{ch.VddDeviceName} {ch.BackendName} StartSwapchain failed; staging fallback", ex);
                            }
                            else
                            {
                                uiThreadErr = ex.Message;
                                AppLogger.Error("Mirror", "Mirror viewport UI start failed", ex);
                                _running = false;
                                ready.Set();
                                return;
                            }
                        }
                    }

                    ready.Set();
                    Application.Run(_appContext);
                }
                catch (Exception ex)
                {
                    uiThreadErr = ex.Message;
                    _running = false;
                    ready.Set();
                }
            })
            {
                IsBackground = true,
                Name = "GhostDisplay.MirrorViewportHost"
            };
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Start();

            ready.Wait(5000);
            ready.Dispose();
            long viewportUiMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            if (!_running || !string.IsNullOrEmpty(uiThreadErr))
            {
                LastError = string.IsNullOrEmpty(uiThreadErr) ? "Mirror viewport failed to start." : uiThreadErr;
                AppLogger.Error("Mirror", LastError);
                Stop();
                return false;
            }

            long moveWinMs;
            try
            {
                if (!_timerPeriodActive &&
                    !Win32Native.SupportsHighResolutionWaitableTimer() &&
                    Win32Native.timeBeginPeriod(1) == 0)
                {
                    _timerPeriodActive = true;
                }

                var v2pPairs = _channels.Select(c => (Virtual: c.VddBounds, Physical: c.PhysicalBounds)).ToList();
                _mouseRouter = new MirrorMouseRouter(interactiveBounds, v2pPairs, OnScreenshotShortcutTriggered);
                _mouseRouter.SetCursorHandoffWakeCallback(() =>
                {
                    var channels = _channelsSnapshot;
                    for (int i = 0; i < channels.Length; i++)
                        channels[i].WakeForCursorStateChange();
                });
                _mouseRouter.Start();

                // Move open windows from each parked physical display onto its matching virtual display
                // after the viewport and mouse router are already live.
                bool useGlassBridgeNow = enableGlassBridge && !IsAllIddDirectActiveLocked();
                if (moveWindowsOnStart)
                {
                    MoveWindowsBetweenRegions(
                        _channels.Select(c => (Source: c.PhysicalBounds, Dest: c.VddBounds)).ToList(),
                        skipCaptureExcluded: useGlassBridgeNow);
                }
                onBeforeGuardStart?.Invoke();
                moveWinMs = swPhase.ElapsedMilliseconds;
                _ = Task.Run(() => Win32Native.BoostWudfHostProcesses(boost: true));

                // Wait briefly for initial captured frames so physical screens never turn solid black
                // if DXGI/IDD duplication hits an error storm or adapter mismatch right on activation.
                EnsureStartupCaptureHealthOrFallbackLocked();
                useGlassBridgeNow = enableGlassBridge && !IsAllIddDirectActiveLocked();
                if (_running && _channels.Any(c => c is WgcMirrorChannel))
                    EnsureDxgiPromotionMonitorStartedLocked();
                if (_running &&
                    Win32Native.IsUserInputDesktopAccessible() &&
                    _channels.All(c => !c.HasPresentedValidFrame && !c.IsCaptureHealthy))
                {
                    LastError = "Mirror capture could not deliver an initial desktop frame from IDD, DXGI, or WGC.";
                    AppLogger.Error("Mirror", LastError);
                    Stop();
                    return false;
                }

                var parkedPairs = _channels.Select(c => (c.PhysicalBounds, c.VddBounds)).ToList();
                bool iddDirectActive = IsAllIddDirectActiveLocked();
                _parkedTaskbarSuppressor = new ParkedTaskbarSuppressor(
                    parkedPairs,
                    ReassertMirrorViewportsTopMost,
                    iddDirectActive ? null : ((proc, title) => CaptureExcludedWindowDetected?.Invoke(proc, title)),
                    EnsureViewportsStrictlyTopMost,
                    skipCaptureExcludedRescue: useGlassBridgeNow,
                    onElevatedWindowBlocked: title => ElevatedWindowBlocked?.Invoke(title),
                    interactiveBounds: interactiveBounds,
                    isBridgedGlassHandle: hwnd => _glassBridge?.IsBridgedHandle(hwnd) ?? false);
                _parkedTaskbarSuppressor.Start();

                if (useGlassBridgeNow)
                {
                    _ = Task.Run(() =>
                    {
                        lock (_sync)
                        {
                            if (!_running || _glassBridge != null || !_glassBridgeEnabled || IsAllIddDirectActiveLocked())
                                return;
                            SetGlassBridgeEnabled(true);
                        }
                    });
                }

                _ = Task.Delay(400).ContinueWith(_ => { if (_running) EnsureViewportsStrictlyTopMost(); }, TaskScheduler.Default);
                _ = Task.Delay(1500).ContinueWith(_ => { if (_running) EnsureViewportsStrictlyTopMost(); }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                AppLogger.Error("Mirror", "Mirror guard start failed", ex);
                Stop();
                return false;
            }

            string summary = string.Join(" + ", _channels.Select(c =>
                $"{c.VddDeviceName}[{c.BackendName}] {c.VddBounds.Width}x{c.VddBounds.Height}({c.VirtualRefreshHz}->{c.TargetRefreshHz}Hz)"));
            AppLogger.Info("Mirror", $"Mirror started: {summary}");
            AppLogger.Info("Timing", $"Mirror.Start total={swTotal.ElapsedMilliseconds}ms (gfxInit={gfxInitMs}ms, viewportUi={viewportUiMs}ms, moveWin={moveWinMs}ms)");
            return true;
        }
    }

    private void InitializeChannelsForSpecs<TSpec>(
        IReadOnlyList<TSpec> specs,
        Func<TSpec, IMirrorChannel> factory)
    {
        if (specs.Count == 1)
        {
            var ch = factory(specs[0]);
            try
            {
                ch.InitializeGraphics();
                _channels.Add(ch);
                _channelsSnapshot = _channels.ToArray();
            }
            catch
            {
                ch.Dispose();
                throw;
            }
            return;
        }

        var initialized = new IMirrorChannel?[specs.Count];
        Exception? firstError = null;
        var tasks = new Task[specs.Count];
        for (int i = 0; i < specs.Count; i++)
        {
            int idx = i;
            var spec = specs[idx];
            tasks[idx] = Task.Run(() =>
            {
                var ch = factory(spec);
                try
                {
                    ch.InitializeGraphics();
                    initialized[idx] = ch;
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstError, ex, null);
                    try { ch.Dispose(); } catch { }
                }
            });
        }
        Task.WaitAll(tasks);

        if (firstError != null)
        {
            foreach (var ch in initialized)
            {
                try { ch?.Dispose(); } catch { }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
        }

        foreach (var ch in initialized)
        {
            if (ch != null)
                _channels.Add(ch);
        }
        _channelsSnapshot = _channels.ToArray();
    }

    private void WireChannelCallbacks(IMirrorChannel ch, bool isPrimaryChannel = false)
    {
        ch.FirstFramePresented += OnChannelFirstFramePresented;
        ch.FallbackRequested += OnChannelFallbackRequested;
        if (isPrimaryChannel)
            ch.FrameIntervalRecorded += OnPrimaryFrameIntervalRecorded;
    }

    private void UnwireChannelCallbacks(IMirrorChannel ch)
    {
        ch.FirstFramePresented -= OnChannelFirstFramePresented;
        ch.FallbackRequested -= OnChannelFallbackRequested;
        ch.FrameIntervalRecorded -= OnPrimaryFrameIntervalRecorded;
    }

    private void OnPrimaryFrameIntervalRecorded(double dtMs) => FrameIntervalRecorded?.Invoke(dtMs);

    private void OnChannelFirstFramePresented(IMirrorChannel ch)
    {
        if (!_running) return;
        var form = ch.Form;
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;

        try
        {
            void Surface()
            {
                if (!_running || form.IsDisposed) return;
                ApplyCorrectFormZOrder(form, forceSurface: true);
            }

            if (form.InvokeRequired)
                form.BeginInvoke(Surface);
            else
                Surface();
        }
        catch { }
    }

    private void OnChannelFallbackRequested(IMirrorChannel failedChannel)
    {
        if (!_running) return;
        _ = Task.Run(() =>
        {
            lock (_sync)
            {
                if (!_running) return;
                int idx = _channels.IndexOf(failedChannel);
                if (idx >= 0)
                {
                    if (failedChannel is IddSharedMirrorChannel)
                    {
                        if (TryReplaceChannelWithDxgiLocked(idx, "runtime IDD shared feed failure"))
                        {
                            if (_glassBridgeEnabled && _glassBridge == null && !IsAllIddDirectActiveLocked())
                                SetGlassBridgeEnabled(true);
                            return;
                        }
                    }
                    if (WgcInterop.IsSupported() && Win32Native.IsUserInputDesktopAccessible())
                    {
                        TryReplaceChannelWithWgcLocked(idx, "runtime capture failure");
                        if (_glassBridgeEnabled && _glassBridge == null && !IsAllIddDirectActiveLocked())
                            SetGlassBridgeEnabled(true);
                    }
                }
            }
        });
    }

    private void EnsureStartupCaptureHealthOrFallbackLocked()
    {
        var sw = Stopwatch.StartNew();
        long waitBudgetMs = _channels.Any(c => c is IddSharedMirrorChannel) ? 1300 : 350;
        while (_running && sw.ElapsedMilliseconds < waitBudgetMs)
        {
            bool allReady = true;
            for (int i = 0; i < _channels.Count; i++)
            {
                var ch = _channels[i];
                if (ch.HasPresentedValidFrame)
                    continue;

                if (ch is IddSharedMirrorChannel)
                {
                    if (ch.NeedsFallback)
                    {
                        if (!TryReplaceChannelWithDxgiLocked(i, "IDD startup failure") &&
                            WgcInterop.IsSupported() &&
                            Win32Native.IsUserInputDesktopAccessible())
                        {
                            TryReplaceChannelWithWgcLocked(i, "IDD startup fallback to WGC");
                        }
                        if (!_channels[i].HasPresentedValidFrame)
                            allReady = false;
                    }
                    else
                    {
                        allReady = false;
                    }
                }
                else if (ch is MirrorChannel && ch.NeedsFallback && WgcInterop.IsSupported() && Win32Native.IsUserInputDesktopAccessible())
                {
                    TryReplaceChannelWithWgcLocked(i, "DXGI startup duplication failure");
                    if (!_channels[i].HasPresentedValidFrame)
                        allReady = false;
                }
                else if (ch is MirrorChannel && ch.IsCaptureHealthy && sw.ElapsedMilliseconds >= 50)
                {
                    continue;
                }
                else
                {
                    allReady = false;
                }
            }

            if (allReady)
                return;

            Thread.Sleep(20);
        }

        if (!_running || !Win32Native.IsUserInputDesktopAccessible())
            return;

        for (int i = 0; i < _channels.Count; i++)
        {
            var ch = _channels[i];
            if (ch is IddSharedMirrorChannel && !ch.HasPresentedValidFrame && !ch.IsCaptureHealthy)
            {
                if (!TryReplaceChannelWithDxgiLocked(i, "IDD startup capture unhealthy") && WgcInterop.IsSupported())
                    TryReplaceChannelWithWgcLocked(i, "IDD startup unhealthy -> WGC");
            }
            else if (ch is MirrorChannel && !ch.HasPresentedValidFrame && !ch.IsCaptureHealthy && WgcInterop.IsSupported())
            {
                TryReplaceChannelWithWgcLocked(i, "DXGI startup duplication unhealthy");
            }
        }
    }

    private bool TryReplaceChannelWithDxgiLocked(int channelIndex, string reason)
    {
        if (!_running || channelIndex < 0 || channelIndex >= _channels.Count)
            return false;

        var oldCh = _channels[channelIndex];
        if (oldCh is MirrorChannel)
            return true;

        var uiInvoker = _forms.FirstOrDefault(f => !f.IsDisposed && f.IsHandleCreated);
        if (uiInvoker == null)
            return false;

        var oldForm = oldCh.Form;
        UnwireChannelCallbacks(oldCh);
        oldCh.Dispose();

        var dxgi = new MirrorChannel(
            oldCh.VddDeviceName,
            oldCh.VddBounds,
            oldCh.PhysicalBounds,
            oldCh.TargetRefreshHz,
            oldCh.VirtualRefreshHz,
            physBounds => _glassCursorOverlay?.IsShowingOnMonitor(physBounds) == true);

        try
        {
            dxgi.InitializeGraphics();
        }
        catch (Exception ex)
        {
            dxgi.Dispose();
            AppLogger.Error("Mirror", $"{oldCh.VddDeviceName} IDD -> DXGI init failed", ex);
            return false;
        }

        MirrorViewportForm? newForm = null;
        try
        {
            uiInvoker.Invoke(() =>
            {
                if (!_running) return;
                newForm = new MirrorViewportForm(dxgi.PhysicalBounds);
                newForm.EnsureHandleCreated();
                bool wasPrimary = ReferenceEquals(oldCh, _channels.FirstOrDefault());
                dxgi.Form = newForm;
                WireChannelCallbacks(dxgi, isPrimaryChannel: channelIndex == 0 || wasPrimary);
                dxgi.StartSwapchainAndRender(channelIndex);
                _channels[channelIndex] = dxgi;
                _channelsSnapshot = _channels.ToArray();
                _forms[channelIndex] = newForm;
                _formsSnapshot = _forms.ToArray();
            });
        }
        catch (Exception ex)
        {
            UnwireChannelCallbacks(dxgi);
            dxgi.Dispose();
            if (newForm != null && !newForm.IsDisposed)
            {
                try { uiInvoker.BeginInvoke(() => { try { if (!newForm.IsDisposed) newForm.Dispose(); } catch { } }); } catch { }
            }
            AppLogger.Error("Mirror", $"{dxgi.VddDeviceName} IDD -> DXGI UI start failed", ex);
            return false;
        }

        AppLogger.Warn("Mirror", $"{dxgi.VddDeviceName} switched IDD -> DXGI ({reason})");

        var waitSw = Stopwatch.StartNew();
        while (_running && !dxgi.HasPresentedValidFrame && waitSw.ElapsedMilliseconds < 500)
            Thread.Sleep(15);

        if (dxgi.HasPresentedValidFrame && newForm != null)
            OnChannelFirstFramePresented(dxgi);

        if (oldForm != null && !oldForm.IsDisposed)
        {
            try
            {
                if (newForm != null && !newForm.IsDisposed && newForm.IsHandleCreated)
                    newForm.BeginInvoke(() => { try { if (!oldForm.IsDisposed) oldForm.Dispose(); } catch { } });
                else if (uiInvoker != oldForm && !uiInvoker.IsDisposed && uiInvoker.IsHandleCreated)
                    uiInvoker.BeginInvoke(() => { try { if (!oldForm.IsDisposed) oldForm.Dispose(); } catch { } });
            }
            catch { }
        }

        return true;
    }

    private bool TryReplaceChannelWithWgcLocked(int channelIndex, string reason)
    {
        if (!_running || channelIndex < 0 || channelIndex >= _channels.Count)
            return false;

        var oldCh = _channels[channelIndex];
        if (oldCh is WgcMirrorChannel)
            return true;

        var uiInvoker = _forms.FirstOrDefault(f => !f.IsDisposed && f.IsHandleCreated);
        if (uiInvoker == null)
            return false;

        var oldForm = oldCh.Form;
        UnwireChannelCallbacks(oldCh);
        oldCh.Dispose();

        var wgc = new WgcMirrorChannel(
            oldCh.VddDeviceName,
            oldCh.VddBounds,
            oldCh.PhysicalBounds,
            oldCh.TargetRefreshHz,
            oldCh.VirtualRefreshHz,
            physBounds => _glassCursorOverlay?.IsShowingOnMonitor(physBounds) == true);

        try
        {
            wgc.InitializeGraphics();
        }
        catch (Exception ex)
        {
            wgc.Dispose();
            AppLogger.Error("Mirror", $"{oldCh.VddDeviceName} WGC fallback init failed", ex);
            return false;
        }

        MirrorViewportForm? newForm = null;
        try
        {
            uiInvoker.Invoke(() =>
            {
                if (!_running) return;
                newForm = new MirrorViewportForm(wgc.PhysicalBounds);
                newForm.EnsureHandleCreated();
                bool wasPrimary = ReferenceEquals(oldCh, _channels.FirstOrDefault());
                wgc.Form = newForm;
                WireChannelCallbacks(wgc, isPrimaryChannel: channelIndex == 0 || wasPrimary);
                wgc.StartSwapchainAndRender(channelIndex);
                _channels[channelIndex] = wgc;
                _channelsSnapshot = _channels.ToArray();
                _forms[channelIndex] = newForm;
                _formsSnapshot = _forms.ToArray();
            });
        }
        catch (Exception ex)
        {
            UnwireChannelCallbacks(wgc);
            wgc.Dispose();
            if (newForm != null && !newForm.IsDisposed)
            {
                try { uiInvoker.BeginInvoke(() => { try { if (!newForm.IsDisposed) newForm.Dispose(); } catch { } }); } catch { }
            }
            AppLogger.Error("Mirror", $"{oldCh.VddDeviceName} WGC fallback UI start failed", ex);
            return false;
        }

        AppLogger.Warn("Mirror", $"{wgc.VddDeviceName} switched DXGI -> WGC ({reason})");

        var waitSw = Stopwatch.StartNew();
        while (_running && !wgc.HasPresentedValidFrame && waitSw.ElapsedMilliseconds < 650)
            Thread.Sleep(20);

        if (wgc.HasPresentedValidFrame && newForm != null)
            OnChannelFirstFramePresented(wgc);

        if (oldForm != null && !oldForm.IsDisposed)
        {
            try
            {
                if (newForm != null && !newForm.IsDisposed && newForm.IsHandleCreated)
                    newForm.BeginInvoke(() => { try { if (!oldForm.IsDisposed) oldForm.Dispose(); } catch { } });
                else if (uiInvoker != oldForm && !uiInvoker.IsDisposed && uiInvoker.IsHandleCreated)
                    uiInvoker.BeginInvoke(() => { try { if (!oldForm.IsDisposed) oldForm.Dispose(); } catch { } });
            }
            catch { }
        }

        EnsureDxgiPromotionMonitorStartedLocked();
        return true;
    }

    private void EnsureDxgiPromotionMonitorStartedLocked()
    {
        if (!_running || (_dxgiPromotionTask != null && !_dxgiPromotionTask.IsCompleted))
            return;

        _dxgiPromotionCts?.Cancel();
        _dxgiPromotionCts?.Dispose();
        _dxgiPromotionCts = new CancellationTokenSource();
        var ct = _dxgiPromotionCts.Token;

        _dxgiPromotionTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested && _running)
                {
                    await Task.Delay(3000, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || !_running)
                        break;

                    if (!Win32Native.IsUserInputDesktopAccessible())
                        continue;

                    List<(int Index, string DeviceName)> wgcTargets;
                    lock (_sync)
                    {
                        if (!_running)
                            break;
                        wgcTargets = _channels
                            .Select((ch, i) => (Channel: ch, Index: i))
                            .Where(x => x.Channel is WgcMirrorChannel)
                            .Select(x => (x.Index, x.Channel.VddDeviceName))
                            .ToList();
                    }

                    if (wgcTargets.Count == 0)
                        break;

                    foreach (var target in wgcTargets)
                    {
                        if (ct.IsCancellationRequested || !_running)
                            break;

                        if (!CanOpenDxgiDuplicationOnHardwareGpu(target.DeviceName))
                            continue;

                        lock (_sync)
                        {
                            if (!_running ||
                                target.Index < 0 ||
                                target.Index >= _channels.Count ||
                                _channels[target.Index] is not WgcMirrorChannel currentWgc ||
                                !string.Equals(currentWgc.VddDeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            TryPromoteWgcChannelToDxgiLocked(target.Index);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private static bool CanOpenDxgiDuplicationOnHardwareGpu(string vddDeviceName)
    {
        if (string.IsNullOrWhiteSpace(vddDeviceName))
            return false;

        try
        {
            var (igpu, dgpu) = new DxgiService().IdentifyHybridGpus();
            bool enforceDgpu = igpu != null && dgpu != null;

            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory2>();
            for (uint ai = 0; factory.EnumAdapters1(ai, out var adapter).Success; ai++)
            {
                using (adapter)
                {
                    var desc = adapter.Description1;
                    bool isSoftware = (desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId == 0x1414;
                    if (isSoftware)
                        continue;
                    if (enforceDgpu && ((uint)desc.Luid.LowPart != dgpu!.LuidLow || desc.Luid.HighPart != dgpu.LuidHigh))
                        continue;

                    for (uint oi = 0; adapter.EnumOutputs(oi, out var output).Success; oi++)
                    {
                        using (output)
                        {
                            if (!string.Equals(output.Description.DeviceName, vddDeviceName, StringComparison.OrdinalIgnoreCase))
                                continue;

                            using var output1 = output.QueryInterfaceOrNull<IDXGIOutput1>();
                            if (output1 == null)
                                return false;

                            D3D11.D3D11.D3D11CreateDevice(
                                adapter,
                                DriverType.Unknown,
                                DeviceCreationFlags.BgraSupport,
                                null!,
                                out ID3D11Device dev,
                                out _,
                                out ID3D11DeviceContext ctx).CheckError();

                            using (dev)
                            using (ctx)
                            using (var dupl = output1.DuplicateOutput(dev))
                            {
                                var res = dupl.AcquireNextFrame(35, out _, out var desktopRes);
                                desktopRes?.Dispose();
                                if (res.Success)
                                {
                                    try { dupl.ReleaseFrame(); } catch { }
                                    return true;
                                }
                                return res.Code == unchecked((int)0x887A0027);
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private bool TryPromoteWgcChannelToDxgiLocked(int channelIndex)
    {
        if (!_running || channelIndex < 0 || channelIndex >= _channels.Count)
            return false;

        if (_channels[channelIndex] is not WgcMirrorChannel oldWgc)
            return false;

        var uiInvoker = _forms.FirstOrDefault(f => !f.IsDisposed && f.IsHandleCreated);
        if (uiInvoker == null)
            return false;

        var dxgi = new MirrorChannel(
            oldWgc.VddDeviceName,
            oldWgc.VddBounds,
            oldWgc.PhysicalBounds,
            oldWgc.TargetRefreshHz,
            oldWgc.VirtualRefreshHz,
            physBounds => _glassCursorOverlay?.IsShowingOnMonitor(physBounds) == true);

        try
        {
            dxgi.InitializeGraphics();
        }
        catch (Exception ex)
        {
            dxgi.Dispose();
            AppLogger.Warn("Mirror", $"{oldWgc.VddDeviceName} WGC -> DXGI init skipped", ex);
            return false;
        }

        var oldForm = oldWgc.Form;
        UnwireChannelCallbacks(oldWgc);
        oldWgc.Dispose();

        MirrorViewportForm? newForm = null;
        try
        {
            uiInvoker.Invoke(() =>
            {
                if (!_running) return;
                newForm = new MirrorViewportForm(dxgi.PhysicalBounds);
                newForm.EnsureHandleCreated();
                bool wasPrimary = ReferenceEquals(oldWgc, _channels.FirstOrDefault());
                dxgi.Form = newForm;
                WireChannelCallbacks(dxgi, isPrimaryChannel: channelIndex == 0 || wasPrimary);
                dxgi.StartSwapchainAndRender(channelIndex);
                _channels[channelIndex] = dxgi;
                _channelsSnapshot = _channels.ToArray();
                _forms[channelIndex] = newForm;
                _formsSnapshot = _forms.ToArray();
            });
        }
        catch (Exception ex)
        {
            UnwireChannelCallbacks(dxgi);
            dxgi.Dispose();
            if (newForm != null && !newForm.IsDisposed)
            {
                try { uiInvoker.BeginInvoke(() => { try { if (!newForm.IsDisposed) newForm.Dispose(); } catch { } }); } catch { }
            }
            AppLogger.Warn("Mirror", $"{dxgi.VddDeviceName} WGC -> DXGI UI promote failed", ex);
            return false;
        }

        var waitSw = Stopwatch.StartNew();
        while (_running && !dxgi.HasPresentedValidFrame && waitSw.ElapsedMilliseconds < 500)
            Thread.Sleep(15);

        if (dxgi.HasPresentedValidFrame && newForm != null)
            OnChannelFirstFramePresented(dxgi);

        if (oldForm != null && !oldForm.IsDisposed)
        {
            try
            {
                if (newForm != null && !newForm.IsDisposed && newForm.IsHandleCreated)
                    newForm.BeginInvoke(() => { try { if (!oldForm.IsDisposed) oldForm.Dispose(); } catch { } });
                else if (uiInvoker != oldForm && !uiInvoker.IsDisposed && uiInvoker.IsHandleCreated)
                    uiInvoker.BeginInvoke(() => { try { if (!oldForm.IsDisposed) oldForm.Dispose(); } catch { } });
            }
            catch { }
        }

        AppLogger.Info("Mirror", $"{dxgi.VddDeviceName} promoted WGC -> DXGI (duplication recovered)");
        return true;
    }

    private void ReassertMirrorViewportsTopMost()
    {
        if (!_running) return;
        var snapshot = _formsSnapshot;
        MirrorViewportForm? anchor = null;
        foreach (var f in snapshot)
        {
            if (!f.IsDisposed && f.IsHandleCreated && f.IsReadyToSurface)
            {
                anchor = f;
                break;
            }
        }
        if (anchor == null) return;

        try
        {
            Action act = () =>
            {
                if (!_running) return;
                foreach (var f in _formsSnapshot)
                {
                    ApplyCorrectFormZOrder(f);
                }
            };

            if (anchor.InvokeRequired)
                anchor.BeginInvoke(act);
            else
                act();
        }
        catch { }
    }

    private void ApplyCorrectFormZOrder(MirrorViewportForm form, bool forceSurface = false)
    {
        if (!_running || form.IsDisposed) return;
        if (!forceSurface && !form.IsReadyToSurface) return;
        if (!form.IsHandleCreated) form.EnsureHandleCreated();
        var bridged = _glassBridgeEnabled
            ? _glassBridge?.GetBridgedHandlesOnMonitor(form.PhysicalBounds)
            : null;
        IntPtr insertAfter = (bridged is { Count: > 0 })
            ? FindLowestZOrderHwnd(bridged)
            : IntPtr.Zero;
        form.SurfaceWithZOrder(insertAfter);
    }

    private static bool IsVisibleTopMostWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero &&
        Win32Native.IsWindow(hwnd) &&
        Win32Native.IsWindowVisible(hwnd) &&
        (Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64() & Win32Native.WS_EX_TOPMOST) != 0;

    private static IntPtr FindLowestZOrderHwnd(IReadOnlyList<IntPtr> handles)
    {
        if (handles.Count == 0) return IntPtr.Zero;
        if (handles.Count == 1)
        {
            var single = handles[0];
            return IsVisibleTopMostWindow(single) ? single : IntPtr.Zero;
        }

        var targetSet = new HashSet<IntPtr>();
        foreach (var h in handles)
        {
            if (IsVisibleTopMostWindow(h))
                targetSet.Add(h);
        }
        if (targetSet.Count == 0) return IntPtr.Zero;
        if (targetSet.Count == 1) return targetSet.First();

        IntPtr cur = Win32Native.GetWindow(targetSet.First(), Win32Native.GW_HWNDFIRST);
        IntPtr lowest = IntPtr.Zero;
        int remaining = targetSet.Count;
        while (cur != IntPtr.Zero && remaining > 0)
        {
            if (targetSet.Contains(cur))
            {
                lowest = cur;
                remaining--;
            }
            cur = Win32Native.GetWindow(cur, Win32Native.GW_HWNDNEXT);
        }
        return lowest;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, string> _zOrderProcNameCache = new();

    private static string TryGetProcessNameSafe(uint pid)
    {
        if (_zOrderProcNameCache.TryGetValue(pid, out string? cached))
            return cached;

        string name = "";
        try
        {
            if (Win32Native.TryGetProcessImagePath(pid, out string imgPath) && !string.IsNullOrWhiteSpace(imgPath))
            {
                name = Path.GetFileNameWithoutExtension(imgPath);
            }
            else
            {
                using var p = Process.GetProcessById((int)pid);
                name = p.ProcessName;
            }
        }
        catch { }

        if (_zOrderProcNameCache.Count > 128)
            _zOrderProcNameCache.Clear();
        _zOrderProcNameCache[pid] = name;
        return name;
    }

    private void OnScreenshotShortcutTriggered()
    {
        if (!_running) return;
        var channels = _channelsSnapshot;
        for (int i = 0; i < channels.Length; i++)
            channels[i].SuppressCursorForScreenshot(1500);
        _glassCursorOverlay?.SuppressForScreenshot(1500);
    }

    private void EnsureViewportsStrictlyTopMost()
    {
        if (!_running) return;
        var snapshot = _formsSnapshot;
        if (snapshot.Length == 0) return;

        uint ownPid = (uint)Environment.ProcessId;
        string? occludingClass = null;
        bool anyBridgedBuried = false;
        bool screenshotOverlayVisible = false;
        var physicalBoundsList = new List<MonitorRect>(snapshot.Length);
        foreach (var f in snapshot)
        {
            if (!f.PhysicalBounds.IsEmpty)
                physicalBoundsList.Add(f.PhysicalBounds);
        }

        foreach (var form in snapshot)
        {
            if (form.IsDisposed || !form.IsHandleCreated || !form.IsReadyToSurface) continue;

            IntPtr hwnd = form.Handle;
            bool occluded = false;
            bool bridgedBuried = false;
            IntPtr cur = hwnd;

            for (int hop = 0; hop < 64; hop++)
            {
                IntPtr prev = Win32Native.GetWindow(cur, Win32Native.GW_HWNDPREV);
                if (prev == IntPtr.Zero) break;
                cur = prev;

                if (!Win32Native.IsWindowVisible(prev)) continue;
                if (Win32Native.IsWindowCloaked(prev)) continue;

                Win32Native.GetWindowThreadProcessId(prev, out uint pid);
                if (pid == 0 || pid == ownPid) continue;

                if (!Win32Native.GetWindowRect(prev, out var pr)) continue;
                var prevRect = new MonitorRect(pr.Left, pr.Top, pr.Width, pr.Height);
                if (prevRect.IntersectionArea(form.PhysicalBounds) <= 0) continue;

                string prevClass = Win32Native.GetClassName(prev);
                string prevProc = TryGetProcessNameSafe(pid);
                if (ScreenshotOverlayMath.IsFullscreenScreenshotOverlay(prevProc, prevClass, prevRect, physicalBoundsList))
                {
                    screenshotOverlayVisible = true;
                    continue;
                }

                if (_glassBridge?.IsBridgedHandle(prev) == true) continue;
                if (_glassBridgeEnabled &&
                    Win32Native.GetWindowDisplayAffinity(prev, out uint aff) &&
                    aff == Win32Native.WDA_EXCLUDEFROMCAPTURE)
                {
                    continue;
                }

                occluded = true;
                occludingClass ??= prevClass;
                break;
            }

            if (!occluded && _glassBridgeEnabled)
            {
                var bridgedHandles = _glassBridge?.GetBridgedHandlesOnMonitor(form.PhysicalBounds);
                if (bridgedHandles is { Count: > 0 })
                {
                    HashSet<IntPtr>? topMostBridged = null;
                    foreach (var bh in bridgedHandles)
                    {
                        if (IsVisibleTopMostWindow(bh))
                        {
                            topMostBridged ??= new HashSet<IntPtr>(bridgedHandles.Count);
                            topMostBridged.Add(bh);
                        }
                    }

                    if (topMostBridged != null)
                    {
                        IntPtr next = hwnd;
                        for (int hop = 0; hop < 64; hop++)
                        {
                            next = Win32Native.GetWindow(next, Win32Native.GW_HWNDNEXT);
                            if (next == IntPtr.Zero) break;
                            if (topMostBridged.Contains(next))
                            {
                                bridgedBuried = true;
                                anyBridgedBuried = true;
                                break;
                            }
                        }
                    }
                }
            }

            if (!screenshotOverlayVisible && (occluded || bridgedBuried))
            {
                try
                {
                    if (form.InvokeRequired)
                        form.BeginInvoke(() => ApplyCorrectFormZOrder(form));
                    else
                        ApplyCorrectFormZOrder(form);
                }
                catch { }
            }
        }

        if (screenshotOverlayVisible != _lastScreenshotOverlayVisible)
        {
            _lastScreenshotOverlayVisible = screenshotOverlayVisible;
            var channels = _channelsSnapshot;
            if (screenshotOverlayVisible)
            {
                for (int i = 0; i < channels.Length; i++)
                    channels[i].SetScreenshotOverlayCursorSuppressed(true);
                _glassCursorOverlay?.SetScreenshotSuppressed(true);
                _mouseRouter?.SetScreenshotOverlayActive(true);
            }
            else
            {
                _mouseRouter?.SetScreenshotOverlayActive(false);
                for (int i = 0; i < channels.Length; i++)
                    channels[i].SetScreenshotOverlayCursorSuppressed(false);
                _glassCursorOverlay?.SetScreenshotSuppressed(false);
            }
            try { ScreenshotOverlayStateChanged?.Invoke(screenshotOverlayVisible); } catch { }
        }
        else
        {
            _mouseRouter?.SetScreenshotOverlayActive(screenshotOverlayVisible);
        }

        if (!screenshotOverlayVisible && !string.IsNullOrEmpty(occludingClass))
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastZOrderReassertLogMs);
            bool sameClass = string.Equals(_lastOccludingLogClass, occludingClass, StringComparison.Ordinal);
            long minIntervalMs = sameClass ? 120_000 : 15_000;
            if (prev == 0 || (now - prev) >= minIntervalMs)
            {
                if (Interlocked.CompareExchange(ref _lastZOrderReassertLogMs, now, prev) == prev)
                {
                    int suppressed = Interlocked.Exchange(ref _suppressedOccludingLogCount, 0);
                    _lastOccludingLogClass = occludingClass;
                    string suffix = suppressed > 0 ? $" (+{suppressed} suppressed)" : "";
                    AppLogger.Info("Mirror", $"Reasserted MirrorViewport topmost over '{occludingClass}' on parked monitor{suffix}");
                }
            }
            else if (sameClass)
            {
                Interlocked.Increment(ref _suppressedOccludingLogCount);
            }
        }
        else if (anyBridgedBuried)
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastGlassRelayerLogMs);
            if (now - prev >= 15_000 && Interlocked.CompareExchange(ref _lastGlassRelayerLogMs, now, prev) == prev)
            {
                AppLogger.Info("Mirror", "Re-layered MirrorViewport below bridged Glass window(s) on parked monitor");
            }
        }
    }

    public void Stop(bool restoreWindowsToPhysical = true, bool preserveIddHeartbeat = false)
    {
        lock (_sync)
        {
            bool wasActive = _running || _channels.Count > 0 || _uiThread != null;
            if (!wasActive && _parkedTaskbarSuppressor == null && _mouseRouter == null && _glassBridge == null && _glassCursorOverlay == null)
                return;

            var swTotal = Stopwatch.StartNew();
            var swPhase = Stopwatch.StartNew();
            _running = false;
            _lastScreenshotOverlayVisible = false;
            try { _dxgiPromotionCts?.Cancel(); } catch { }
            try { _dxgiPromotionCts?.Dispose(); } catch { }
            _dxgiPromotionCts = null;
            _dxgiPromotionTask = null;
            _formsSnapshot = Array.Empty<MirrorViewportForm>();
            _channelsSnapshot = Array.Empty<IMirrorChannel>();

            _glassBridge?.Stop(restoreWindowsToVirtual: !restoreWindowsToPhysical);
            _glassBridge = null;

            _parkedTaskbarSuppressor?.Stop(restoreSecondaryTraysNow: !restoreWindowsToPhysical);
            _parkedTaskbarSuppressor?.Dispose();
            _parkedTaskbarSuppressor = null;
            long guardStopMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            foreach (var ch in _channels)
                ch.SignalStop();
            foreach (var ch in _channels)
                ch.WaitStop(500);
            long renderStopMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            _mouseRouter?.Dispose();
            _mouseRouter = null;

            _glassCursorOverlay?.Dispose();
            _glassCursorOverlay = null;

            var ctx = _appContext;
            var anchorForm = _forms.FirstOrDefault(f => !f.IsDisposed && f.IsHandleCreated);
            if (ctx != null)
            {
                try
                {
                    if (anchorForm != null && anchorForm.InvokeRequired)
                        anchorForm.BeginInvoke(() => ctx.ExitThread());
                    else
                        ctx.ExitThread();
                }
                catch { }
            }

            _uiThread?.Join(1200);
            _uiThread = null;
            _appContext?.Dispose();
            _appContext = null;

            foreach (var f in _forms)
            {
                try
                {
                    if (!f.IsDisposed) f.Dispose();
                }
                catch { }
            }
            _forms.Clear();
            long uiCloseMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            // Move ALL visible windows currently sitting on each virtual display back onto its paired
            // parked physical monitor BEFORE RestorePhysicalPrimary detaches virtual displays (skipped on lock-pause).
            if (restoreWindowsToPhysical && _channels.Count > 0)
            {
                MoveWindowsBetweenRegions(
                    _channels.Select(c => (Source: c.VddBounds, Dest: c.PhysicalBounds)).ToList());
            }
            long moveBackMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            DisposeChannels(preserveIddHeartbeat);
            if (preserveIddHeartbeat)
                IddSharedFeedRegistry.PulseHeartbeat();
            Win32Native.BoostWudfHostProcesses(boost: false);
            if (_timerPeriodActive)
            {
                Win32Native.timeEndPeriod(1);
                _timerPeriodActive = false;
            }
            long disposeMs = swPhase.ElapsedMilliseconds;
            if (wasActive)
            {
                AppLogger.Info("Mirror", $"Mirror stopped (restoreWindowsToPhysical={restoreWindowsToPhysical})");
                AppLogger.Info("Timing", $"Mirror.Stop total={swTotal.ElapsedMilliseconds}ms (guardStop={guardStopMs}ms, renderStop={renderStopMs}ms, uiClose={uiCloseMs}ms, moveBack={moveBackMs}ms, dispose={disposeMs}ms)");
            }
        }
    }

    private void DisposeChannels(bool preserveIddHeartbeat = false)
    {
        foreach (var ch in _channels)
        {
            UnwireChannelCallbacks(ch);
            if (preserveIddHeartbeat && ch is IddSharedMirrorChannel idd)
                idd.PreserveHeartbeatOnDispose = true;
            ch.Dispose();
        }
        _channels.Clear();
        _channelsSnapshot = Array.Empty<IMirrorChannel>();
    }

    private static List<(string VddGdiDevice, MonitorRect VddBounds, MonitorRect PhysicalBounds, int PhysicalRefreshHz, int VirtualRefreshHz)> BuildChannelSpecs(
        TopologyInfo topology,
        IReadOnlyList<MirrorPairRecord>? pairs)
    {
        var specs = new List<(string VddGdiDevice, MonitorRect VddBounds, MonitorRect PhysicalBounds, int PhysicalRefreshHz, int VirtualRefreshHz)>();

        if (pairs is { Count: > 0 } && topology.VddMonitors.Count > 0 && topology.PhysicalSnapshots.Count > 0)
        {
            var vddByPath = topology.VddMonitors
                .Where(v => v.IsActive && !string.IsNullOrWhiteSpace(v.GdiDeviceName) && !v.Bounds.IsEmpty)
                .ToDictionary(v => v.DevicePath, v => v, StringComparer.OrdinalIgnoreCase);

            var physByPath = topology.PhysicalSnapshots
                .Where(p => p.Width > 0 && p.Height > 0)
                .ToDictionary(
                    p => p.DevicePath,
                    p => (
                        Bounds: new MonitorRect(p.RelativeX, p.RelativeY, (int)p.Width, (int)p.Height),
                        RefreshHz: (int)DisplayLayoutCalculator.ComputeRoundedRefreshHz(p.RefreshNum, p.RefreshDen)),
                    StringComparer.OrdinalIgnoreCase);

            foreach (var pair in pairs)
            {
                if (vddByPath.TryGetValue(pair.VddDevicePath, out var vdd) &&
                    physByPath.TryGetValue(pair.PhysicalDevicePath, out var phys))
                {
                    int physHz = phys.RefreshHz > 0 ? phys.RefreshHz : 60;
                    int vddHz = vdd.RefreshHz > 0 ? vdd.RefreshHz : physHz;
                    specs.Add((vdd.GdiDeviceName, vdd.Bounds, phys.Bounds, physHz, vddHz));
                }
            }
        }

        if (specs.Count == 0 &&
            topology.VddActive &&
            !string.IsNullOrWhiteSpace(topology.VddDeviceName) &&
            !topology.VddBounds.IsEmpty &&
            !topology.PhysicalPrimaryBounds.IsEmpty)
        {
            int physHz = topology.PhysicalPrimaryRefreshHz > 0 ? topology.PhysicalPrimaryRefreshHz : 60;
            int vddHz = topology.VddRefreshHz > 0 ? topology.VddRefreshHz : physHz;
            specs.Add((topology.VddDeviceName, topology.VddBounds, topology.PhysicalPrimaryBounds, physHz, vddHz));
        }

        return specs;
    }

    private static void MoveWindowsBetweenRegions(
        IReadOnlyList<(MonitorRect Source, MonitorRect Dest)> mappings,
        bool skipCaptureExcluded = false)
    {
        if (mappings.Count == 0) return;

        uint ownPid = (uint)Environment.ProcessId;
        int movedCount = 0;
        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd)) return true;
            if (Win32Native.IsWindowCloaked(hwnd)) return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == ownPid || pid == 0) return true;

            if (skipCaptureExcluded &&
                Win32Native.GetWindowDisplayAffinity(hwnd, out uint affinity) &&
                affinity == Win32Native.WDA_EXCLUDEFROMCAPTURE)
            {
                return true;
            }

            long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
            long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            if ((style & Win32Native.WS_CHILD) != 0) return true;

            string cls = Win32Native.GetClassName(hwnd);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or
                "Windows.UI.Core.CoreWindow" or "NotifyIconOverflowWindow" or
                "TopLevelWindowForOverflowXamlIsland" or "Xaml_WindowedPopupClass" or
                "ForegroundStaging" or "ApplicationManager_DesktopShellWindow" or
                "EdgeUiInputTopWndClass" or "MultitaskingViewFrame" or "TaskListThumbnailWnd" or
                "tooltips_class32" or "SysShadow" or "IME" or "MSCTFIME UI" or "#32768" or "Ghost")
            {
                return true;
            }

            if (!Win32Native.GetWindowRect(hwnd, out var wr)) return true;
            var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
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
                return true;
            }

            MonitorRect src = default;
            MonitorRect dst = default;
            bool matched = false;
            foreach (var m in mappings)
            {
                if (m.Source.Contains(rect.CenterX, rect.CenterY))
                {
                    src = m.Source;
                    dst = m.Dest;
                    matched = true;
                    break;
                }
            }
            if (!matched || dst.IsEmpty) return true;

            MoveWindowNonBlocking(hwnd, src, dst, wr);
            movedCount++;
            return true;
        }, IntPtr.Zero);

        if (movedCount > 0)
            AppLogger.Info("Mirror", $"Moved {movedCount} window(s) between display regions");
    }

    public static bool MoveWindowNonBlocking(IntPtr hwnd, MonitorRect src, MonitorRect dst, Win32Native.RECT wr)
    {
        if (Win32Native.IsZoomed(hwnd))
        {
            var wp = new Win32Native.WINDOWPLACEMENT
            {
                length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
            };
            if (Win32Native.GetWindowPlacement(hwnd, ref wp))
            {
                var normRect = new MonitorRect(
                    wp.rcNormalPosition.Left,
                    wp.rcNormalPosition.Top,
                    wp.rcNormalPosition.Right - wp.rcNormalPosition.Left,
                    wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top);
                var shifted = DisplayLayoutCalculator.ComputeShiftedNormalRect(normRect, src, dst);
                int shiftedW = Math.Max(200, shifted.Width);
                int shiftedH = Math.Max(120, shifted.Height);
                shifted = new MonitorRect(shifted.Left, shifted.Top, shiftedW, shiftedH);

                wp.ptMaxPosition = new Win32Native.POINT { X = -1, Y = -1 };
                wp.rcNormalPosition = new Win32Native.RECT
                {
                    Left = shifted.Left,
                    Top = shifted.Top,
                    Right = shifted.Left + shiftedW,
                    Bottom = shifted.Top + shiftedH
                };
                wp.flags = (wp.flags | Win32Native.WPF_ASYNCWINDOWPLACEMENT) & ~Win32Native.WPF_RESTORETOMAXIMIZED;
                wp.showCmd = (uint)Win32Native.SW_SHOWNORMAL;
                bool okPlace = Win32Native.SetWindowPlacement(hwnd, ref wp);
                Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_RESTORE);
                bool okAsyncPos = Win32Native.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    shifted.Left,
                    shifted.Top,
                    shiftedW,
                    shiftedH,
                    Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(40).ConfigureAwait(false);
                        if (Win32Native.IsWindow(hwnd) && !Win32Native.IsIconic(hwnd))
                        {
                            Win32Native.SetWindowPos(
                                hwnd,
                                IntPtr.Zero,
                                shifted.Left,
                                shifted.Top,
                                shiftedW,
                                shiftedH,
                                Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
                        }

                        await Task.Delay(45).ConfigureAwait(false);
                        if (Win32Native.IsWindow(hwnd) && !Win32Native.IsIconic(hwnd))
                            Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWMAXIMIZED);
                    }
                    catch { }
                });

                return okPlace || okAsyncPos;
            }
        }

        int width = Math.Max(120, wr.Width);
        int height = Math.Max(60, wr.Height);
        int relX = src.IsEmpty ? Math.Max(0, (dst.Width - width) / 2) : (wr.Left - src.Left);
        int relY = src.IsEmpty ? Math.Max(0, (dst.Height - height) / 2) : (wr.Top - src.Top);
        int nx = Math.Clamp(dst.Left + relX, dst.Left, Math.Max(dst.Left, dst.Right - width));
        int ny = Math.Clamp(dst.Top + relY, dst.Top, Math.Max(dst.Top, dst.Bottom - height));

        return Win32Native.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            nx,
            ny,
            0,
            0,
            Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
    }

    internal static unsafe ID2D1Bitmap1 CreateD2DCursorBitmap(ID2D1DeviceContext ctx, CursorCompositor cursor)
    {
        fixed (byte* pData = cursor.PremultipliedBgra)
        {
            return ctx.CreateBitmap(
                new SizeI(cursor.Width, cursor.Height),
                (IntPtr)pData,
                (uint)(cursor.Width * 4),
                new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, DCommonAlphaMode.Premultiplied),
                    96f, 96f,
                    BitmapOptions.None));
        }
    }

    public void Dispose() => Stop();
}
