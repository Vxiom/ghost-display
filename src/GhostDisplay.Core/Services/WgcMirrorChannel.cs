using System.Diagnostics;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using D2D = Vortice.Direct2D1;
using D3D11 = Vortice.Direct3D11;
using DCommonAlphaMode = Vortice.DCommon.AlphaMode;
using DxgiAlphaMode = Vortice.DXGI.AlphaMode;
using Wgc = Windows.Graphics.Capture;
using WinRtD3D = Windows.Graphics.DirectX.Direct3D11;
using WinRtDX = Windows.Graphics.DirectX;
using WinRtMeta = Windows.Foundation.Metadata;

namespace GhostDisplay.Core.Services;

internal static class WgcInterop
{
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidId3d11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    public static bool IsSupported()
    {
        try
        {
            return Wgc.GraphicsCaptureSession.IsSupported();
        }
        catch
        {
            return false;
        }
    }

    public static WinRtD3D.IDirect3DDevice CreateWinRtDevice(IntPtr dxgiDeviceNativePtr)
    {
        if (dxgiDeviceNativePtr == IntPtr.Zero)
            throw new ArgumentException("DXGI device pointer must not be null.", nameof(dxgiDeviceNativePtr));

        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDeviceNativePtr, out IntPtr graphicsDevicePtr);
        Marshal.ThrowExceptionForHR(hr);
        if (graphicsDevicePtr == IntPtr.Zero)
            throw new InvalidOperationException("CreateDirect3D11DeviceFromDXGIDevice returned a null device.");

        try
        {
            return WinRT.MarshalInterface<WinRtD3D.IDirect3DDevice>.FromAbi(graphicsDevicePtr);
        }
        finally
        {
            Marshal.Release(graphicsDevicePtr);
        }
    }

    public static unsafe Wgc.GraphicsCaptureItem CreateItemForMonitor(IntPtr hMonitor)
    {
        if (hMonitor == IntPtr.Zero)
            throw new ArgumentException("Monitor handle must not be null.", nameof(hMonitor));

        Guid interopIid = IidGraphicsCaptureItemInterop;
        Guid itemIid = IidGraphicsCaptureItem;
        IntPtr hstr = IntPtr.Zero;
        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr itemPtr = IntPtr.Zero;

        try
        {
            const string classId = "Windows.Graphics.Capture.GraphicsCaptureItem";
            int hr = WindowsCreateString(classId, (uint)classId.Length, out hstr);
            Marshal.ThrowExceptionForHR(hr);

            hr = RoGetActivationFactory(hstr, ref interopIid, out factoryPtr);
            Marshal.ThrowExceptionForHR(hr);

            IntPtr* vtable = *(IntPtr**)factoryPtr;
            var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtable[4];
            hr = createForMonitor(factoryPtr, hMonitor, &itemIid, &itemPtr);
            Marshal.ThrowExceptionForHR(hr);

            return WinRT.MarshalInspectable<Wgc.GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != IntPtr.Zero) Marshal.Release(itemPtr);
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
        }
    }

    public static unsafe ID3D11Texture2D? GetTextureFromSurface(WinRtD3D.IDirect3DSurface surface)
    {
        IntPtr surfacePtr = IntPtr.Zero;
        IntPtr accessPtr = IntPtr.Zero;

        try
        {
            surfacePtr = WinRT.MarshalInterface<WinRtD3D.IDirect3DSurface>.FromManaged(surface);
            if (surfacePtr == IntPtr.Zero) return null;

            Guid accessIid = IidDirect3DDxgiInterfaceAccess;
            int hr = Marshal.QueryInterface(surfacePtr, ref accessIid, out accessPtr);
            if (hr != 0 || accessPtr == IntPtr.Zero) return null;

            Guid texIid = IidId3d11Texture2D;
            IntPtr texPtr = IntPtr.Zero;
            IntPtr* vtable = *(IntPtr**)accessPtr;
            var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtable[3];
            hr = getInterface(accessPtr, &texIid, &texPtr);
            if (hr != 0 || texPtr == IntPtr.Zero) return null;

            return new ID3D11Texture2D(texPtr);
        }
        finally
        {
            if (accessPtr != IntPtr.Zero) Marshal.Release(accessPtr);
            if (surfacePtr != IntPtr.Zero) Marshal.Release(surfacePtr);
        }
    }

    public static (bool Supported, bool InteropReady, string Error) ProbeWgcReadiness(IntPtr dxgiDeviceNativePtr)
    {
        bool supported = IsSupported();
        if (!supported)
            return (false, false, "GraphicsCaptureSession.IsSupported() returned false.");

        IntPtr hstr = IntPtr.Zero;
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            using var winrtDev = CreateWinRtDevice(dxgiDeviceNativePtr);
            Guid interopIid = IidGraphicsCaptureItemInterop;
            const string classId = "Windows.Graphics.Capture.GraphicsCaptureItem";
            int hr = WindowsCreateString(classId, (uint)classId.Length, out hstr);
            Marshal.ThrowExceptionForHR(hr);

            hr = RoGetActivationFactory(hstr, ref interopIid, out factoryPtr);
            Marshal.ThrowExceptionForHR(hr);

            return (true, factoryPtr != IntPtr.Zero && winrtDev != null, "");
        }
        catch (Exception ex)
        {
            return (supported, false, ex.Message);
        }
        finally
        {
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
        }
    }
}

internal sealed class WgcMirrorChannel : IMirrorChannel
{
    private readonly string _vddDeviceName;
    private readonly Func<MonitorRect, bool>? _isOverlayActiveOnMonitor;
    private readonly object _texLock = new();
    private readonly AutoResetEvent _frameSignal = new(false);
    private long _screenshotCursorSuppressUntilMs;
    private volatile bool _screenshotOverlayCursorSuppressed;
    private bool _lastCursorCaptureEnabled = true;
    private double _pendingCaptureCopyMs;

    private IDXGIFactory2? _factory;
    private IDXGIAdapter1? _adapter;
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _lastDesktopTex;

    private WinRtD3D.IDirect3DDevice? _winrtDevice;
    private Wgc.GraphicsCaptureItem? _captureItem;
    private Wgc.Direct3D11CaptureFramePool? _framePool;
    private Wgc.GraphicsCaptureSession? _session;
    private SizeInt32 _poolSize;

    private Thread? _presentThread;
    private volatile bool _running;
    private volatile bool _allowTearing;
    private bool _hasFreshFrame;
    private bool _pendingPresent;
    private bool _hasPresentedOnce;

    private int _frameAccum;
    private int _desktopFrameAccum;
    private long _lastFpsTickMs;
    private double _copyAccumMs;
    private int _copySamples;
    private double _presentAccumMs;
    private int _presentSamples;
    private long _lastPresentTimestamp;
    private double _nextCapSlotMs;

    public string BackendName => "WGC";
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
    public int AccessLostCount => 0;
    public bool HasPresentedValidFrame => Volatile.Read(ref _hasPresentedValidFrame);
    public bool NeedsFallback => false;
    public bool IsCaptureHealthy => true;

    public event Action<IMirrorChannel>? FirstFramePresented;
    public event Action<IMirrorChannel>? FallbackRequested { add { } remove { } }
    public event Action<double>? FrameIntervalRecorded;

    private bool _hasPresentedValidFrame;

    public WgcMirrorChannel(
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

        var (_, dgpu) = new DxgiService().IdentifyHybridGpus();
        IDXGIAdapter1? fallbackBest = null;
        long bestVram = -1;

        for (uint ai = 0; _factory.EnumAdapters1(ai, out var adapter).Success; ai++)
        {
            var desc = adapter.Description1;
            bool isSoftware = (desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId == 0x1414;
            if (isSoftware)
            {
                adapter.Dispose();
                continue;
            }

            if (dgpu != null && (uint)desc.Luid.LowPart == dgpu.LuidLow && desc.Luid.HighPart == dgpu.LuidHigh)
            {
                _adapter = adapter;
                fallbackBest?.Dispose();
                fallbackBest = null;
                break;
            }

            long vram = (long)(ulong)desc.DedicatedVideoMemory;
            if (fallbackBest == null || vram > bestVram)
            {
                fallbackBest?.Dispose();
                fallbackBest = adapter;
                bestVram = vram;
            }
            else
            {
                adapter.Dispose();
            }
        }

        _adapter ??= fallbackBest;
        if (_adapter == null)
            throw new InvalidOperationException("Could not locate hardware discrete GPU adapter for WGC.");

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

        using (var mt = _d3dDevice.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            mt?.SetMultithreadProtected(true);
        }

        using (var dxgiDev1 = _d3dDevice.QueryInterfaceOrNull<IDXGIDevice1>())
        {
            try { dxgiDev1?.SetMaximumFrameLatency(1); } catch { }
        }
        using var dxgiDev = _d3dDevice.QueryInterface<IDXGIDevice>();
        _winrtDevice = WgcInterop.CreateWinRtDevice(dxgiDev.NativePointer);

        _d2dFactory = D2D.D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.MultiThreaded);
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDev);
        _d2dContext = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);

        _lastDesktopTex = _d3dDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Math.Max(1, VddBounds.Width),
            Height = (uint)Math.Max(1, VddBounds.Height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
        });
    }

    public void StartSwapchainAndRender(int channelIndex)
    {
        if (Form == null || _factory == null || _d3dDevice == null || _winrtDevice == null)
            throw new InvalidOperationException("WGC mirror channel resources not initialized.");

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

        (_swapChain, _allowTearing) = MirrorDisplayService.CreateMirrorSwapChainForHwnd(
            _factory, _d3dDevice, Form.Handle, PhysicalBounds, _allowTearing);

        // Set frame latency to match buffer count: 1 for tearing (2-buffer), 2 for tear-free (3-buffer).
        using (var dxgiDev1 = _d3dDevice.QueryInterfaceOrNull<IDXGIDevice1>())
        {
            try { dxgiDev1?.SetMaximumFrameLatency(MirrorPacingMath.ComputeMaxFrameLatency(_allowTearing)); } catch { }
        }

        IntPtr hMonitor = Win32Native.FindMonitorHandleByDeviceName(_vddDeviceName, VddBounds.CenterX, VddBounds.CenterY);
        if (hMonitor == IntPtr.Zero)
            throw new InvalidOperationException($"Could not resolve HMONITOR for {_vddDeviceName}.");

        _captureItem = WgcInterop.CreateItemForMonitor(hMonitor);
        _poolSize = _captureItem.Size;
        if (_poolSize.Width <= 0 || _poolSize.Height <= 0)
            _poolSize = new SizeInt32(Math.Max(1, VddBounds.Width), Math.Max(1, VddBounds.Height));

        _framePool = Wgc.Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            WinRtDX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
            3,
            _poolSize);

        _session = _framePool.CreateCaptureSession(_captureItem);
        _screenshotOverlayCursorSuppressed = false;
        Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, 0);
        _lastCursorCaptureEnabled = _isOverlayActiveOnMonitor?.Invoke(PhysicalBounds) != true;
        _session.IsCursorCaptureEnabled = _lastCursorCaptureEnabled;
        _pendingCaptureCopyMs = 0;
        if (WinRtMeta.ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
        {
            try { _session.IsBorderRequired = false; } catch { }
        }

        _running = true;
        _hasFreshFrame = false;
        _pendingPresent = false;
        _hasPresentedOnce = false;
        Volatile.Write(ref _hasPresentedValidFrame, false);
        _frameAccum = 0;
        _desktopFrameAccum = 0;
        _copyAccumMs = 0;
        _copySamples = 0;
        _presentAccumMs = 0;
        _presentSamples = 0;
        _lastFpsTickMs = Environment.TickCount64;
        _lastPresentTimestamp = 0;
        _nextCapSlotMs = 0.0;
        CurrentFps = 0;
        CurrentDesktopFps = 0;
        LastAvgCopyMs = 0;
        LastAvgPresentMs = 0;

        _presentThread = new Thread(PresentLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = $"GhostDisplay.WgcPresent.{channelIndex}"
        };
        _presentThread.Start();

        _framePool.FrameArrived += OnFrameArrived;
        _session.StartCapture();
    }

    private void OnFrameArrived(Wgc.Direct3D11CaptureFramePool sender, object args)
    {
        Wgc.Direct3D11CaptureFrame? latest = null;
        try
        {
            while (true)
            {
                var next = sender.TryGetNextFrame();
                if (next == null)
                    break;
                latest?.Dispose();
                latest = next;
                if (!_running)
                    break;
            }

            if (latest == null || !_running) return;

            var contentSize = latest.ContentSize;
            using var srcTex = WgcInterop.GetTextureFromSurface(latest.Surface);
            if (srcTex == null) return;

            lock (_texLock)
            {
                if (!_running || _d3dDevice == null || _d3dContext == null)
                    return;

                if (contentSize.Width > 0 && contentSize.Height > 0 &&
                    (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height) &&
                    _winrtDevice != null)
                {
                    _poolSize = contentSize;
                    try
                    {
                        sender.Recreate(_winrtDevice, WinRtDX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, _poolSize);
                    }
                    catch { }
                }

                long copyT0 = Stopwatch.GetTimestamp();
                EnsureLastDesktopTexMatchesLocked(srcTex.Description);
                if (_lastDesktopTex != null)
                {
                    _d3dContext.CopyResource(_lastDesktopTex, srcTex);
                    double copyMs = (Stopwatch.GetTimestamp() - copyT0) * 1000.0 / Stopwatch.Frequency;
                    _pendingCaptureCopyMs += copyMs;
                    _hasFreshFrame = true;
                }
            }

            Interlocked.Increment(ref _desktopFrameAccum);
            _frameSignal.Set();
        }
        catch
        {
            // Ignore transient frame-arrived races during teardown or mode changes
        }
        finally
        {
            latest?.Dispose();
        }
    }

    private void PresentLoop()
    {
        if (_swapChain == null)
            return;

        bool paceDesktopFrames = MirrorPacingMath.ShouldPaceDesktopFrames(VirtualRefreshHz, TargetRefreshHz, _allowTearing);
        Win32Native.PinCurrentThreadToPcoresAndMmcss("Games", out IntPtr mmcssHandle);
        try
        {
        while (_running)
        {
            long nowWaitTs = Stopwatch.GetTimestamp();
            double nowWaitMs = nowWaitTs * 1000.0 / Stopwatch.Frequency;
            double lastPresWaitMs = _lastPresentTimestamp > 0
                ? _lastPresentTimestamp * 1000.0 / Stopwatch.Frequency
                : 0.0;
            double elapsedBeforeWaitMs = (_pendingPresent && _lastPresentTimestamp > 0)
                ? nowWaitMs - lastPresWaitMs
                : 0.0;
            int capSleepMs = 0;
            if (_pendingPresent &&
                MirrorPacingMath.ShouldCapWithPhaseSlot(
                    _hasPresentedOnce,
                    frameChanged: true,
                    lastPresentWasMouseOnly: false,
                    nowWaitMs,
                    lastPresWaitMs,
                    _nextCapSlotMs,
                    TargetRefreshHz,
                    out double phaseWaitMs))
            {
                // +0.05ms margin prevents early OS wakeup from landing before the cap slot
                capSleepMs = (int)Math.Ceiling(Math.Max(0.0, phaseWaitMs + 0.05));
            }
            int waitMs = _pendingPresent
                ? Math.Max(
                    (int)MirrorPacingMath.ComputeAcquireTimeoutMs(true, elapsedBeforeWaitMs, TargetRefreshHz, paceDesktopFrames),
                    capSleepMs)
                : 100;
            if (waitMs > 0)
                _frameSignal.WaitOne(waitMs);
            if (!_running) break;

            long nowMs = Environment.TickCount64;
            UpdateCursorCaptureVisibility(nowMs);
            if (nowMs - _lastFpsTickMs >= 1000)
            {
                CurrentFps = Interlocked.Exchange(ref _frameAccum, 0);
                CurrentDesktopFps = Interlocked.Exchange(ref _desktopFrameAccum, 0);
                lock (_texLock)
                {
                    int copySamples = _copySamples;
                    LastAvgCopyMs = copySamples > 0 ? Math.Round(_copyAccumMs / copySamples, 2) : 0;
                    _copyAccumMs = 0;
                    _copySamples = 0;
                }
                int presSamples = _presentSamples;
                LastAvgPresentMs = presSamples > 0 ? Math.Round(_presentAccumMs / presSamples, 2) : 0;
                _presentAccumMs = 0;
                _presentSamples = 0;
                _lastFpsTickMs = nowMs;
            }

            bool hasData;
            lock (_texLock)
            {
                hasData = _hasFreshFrame || _pendingPresent;
            }
            if (!hasData) continue;

            long curTs = Stopwatch.GetTimestamp();
            double curTsMs = curTs * 1000.0 / Stopwatch.Frequency;
            double lastPresMs = _lastPresentTimestamp > 0
                ? _lastPresentTimestamp * 1000.0 / Stopwatch.Frequency
                : 0.0;
            double elapsedMs = _lastPresentTimestamp > 0
                ? curTsMs - lastPresMs
                : double.MaxValue;

            if (!MirrorPacingMath.ShouldPresentFrame(
                    _hasPresentedOnce,
                    frameChanged: true,
                    mouseChanged: false,
                    cursorActiveOrWasDrawn: false,
                    elapsedMs,
                    TargetRefreshHz,
                    paceDesktopFrames) ||
                MirrorPacingMath.ShouldCapWithPhaseSlot(
                    _hasPresentedOnce,
                    frameChanged: true,
                    lastPresentWasMouseOnly: false,
                    curTsMs,
                    lastPresMs,
                    _nextCapSlotMs,
                    TargetRefreshHz,
                    out _))
            {
                _pendingPresent = true;
                continue;
            }

            bool copied = CopyCachedDesktopToBackBuffer();
            if (!copied || _swapChain == null) continue;

            long t0 = Stopwatch.GetTimestamp();
            uint syncInterval = MirrorPacingMath.ComputePresentSyncInterval(_allowTearing);
            var presentFlags = _allowTearing ? PresentFlags.AllowTearing : PresentFlags.None;
            var presRes = _swapChain.Present(syncInterval, presentFlags);
            if (presRes.Failure && _allowTearing)
            {
                _allowTearing = false;
                presRes = _swapChain.Present(MirrorPacingMath.ComputePresentSyncInterval(false), PresentFlags.None);
            }
            long endTs = Stopwatch.GetTimestamp();
            double endTsMs = endTs * 1000.0 / Stopwatch.Frequency;
            double presMs = (endTs - t0) * 1000.0 / Stopwatch.Frequency;
            long prevPresTs = _lastPresentTimestamp;
            _lastPresentTimestamp = endTs;
            _nextCapSlotMs = MirrorPacingMath.AdvanceFrameCapSlotMs(endTsMs, _nextCapSlotMs, TargetRefreshHz);
            _presentAccumMs += presMs;
            _presentSamples++;
            if (prevPresTs > 0 && presRes.Success)
            {
                double frameDtMs = (endTs - prevPresTs) * 1000.0 / Stopwatch.Frequency;
                FrameIntervalRecorded?.Invoke(frameDtMs);
            }
            bool notifyFirstFrame = presRes.Success && !Volatile.Read(ref _hasPresentedValidFrame);
            _hasPresentedOnce = true;
            _pendingPresent = false;
            Interlocked.Increment(ref _frameAccum);
            if (notifyFirstFrame)
            {
                Volatile.Write(ref _hasPresentedValidFrame, true);
                try { FirstFramePresented?.Invoke(this); } catch { }
            }
        }
        }
        finally
        {
            Win32Native.RevertMmcss(mmcssHandle);
        }
    }

    private bool CopyCachedDesktopToBackBuffer()
    {
        lock (_texLock)
        {
            if (!_running || _swapChain == null || _d3dContext == null || _lastDesktopTex == null)
                return false;

            _hasFreshFrame = false;
            long preT0 = Stopwatch.GetTimestamp();

            using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            var srcDesc = _lastDesktopTex.Description;
            var dstDesc = backBuffer.Description;
            bool exactMatch = srcDesc.Width == dstDesc.Width &&
                              srcDesc.Height == dstDesc.Height &&
                              srcDesc.Format == dstDesc.Format;

            if (exactMatch)
            {
                _d3dContext.CopyResource(backBuffer, _lastDesktopTex);
            }
            else if (_d2dContext != null)
            {
                using var dstSurface = backBuffer.QueryInterface<IDXGISurface>();
                using var targetBmp = _d2dContext.CreateBitmapFromDxgiSurface(
                    dstSurface,
                    new BitmapProperties1(
                        new PixelFormat(Format.B8G8R8A8_UNorm, DCommonAlphaMode.Ignore),
                        96f, 96f,
                        BitmapOptions.Target | BitmapOptions.CannotDraw));

                _d2dContext.Target = targetBmp;
                _d2dContext.BeginDraw();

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

                _d2dContext.EndDraw();
                _d2dContext.Target = null;
            }

            double preMs = (Stopwatch.GetTimestamp() - preT0) * 1000.0 / Stopwatch.Frequency;
            _copyAccumMs += preMs + _pendingCaptureCopyMs;
            _pendingCaptureCopyMs = 0;
            _copySamples++;
            return true;
        }
    }

    private void EnsureLastDesktopTexMatchesLocked(Texture2DDescription srcDesc)
    {
        if (_d3dDevice == null) return;
        if (_lastDesktopTex != null &&
            _lastDesktopTex.Description.Width == srcDesc.Width &&
            _lastDesktopTex.Description.Height == srcDesc.Height &&
            _lastDesktopTex.Description.Format == srcDesc.Format)
        {
            return;
        }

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
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
        });
    }

    private void UpdateCursorCaptureVisibility(long nowMs)
    {
        try
        {
            var session = _session;
            if (session == null)
                return;

            bool suppressScreenshot = ScreenshotHotkeyMath.IsCursorSuppressed(
                _screenshotOverlayCursorSuppressed,
                Interlocked.Read(ref _screenshotCursorSuppressUntilMs),
                nowMs);
            bool overlayActive = _isOverlayActiveOnMonitor?.Invoke(PhysicalBounds) == true;
            bool shouldCapture = !suppressScreenshot && !overlayActive;
            if (shouldCapture != _lastCursorCaptureEnabled)
            {
                _lastCursorCaptureEnabled = shouldCapture;
                session.IsCursorCaptureEnabled = shouldCapture;
            }
        }
        catch { }
    }

    public void SuppressCursorForScreenshot(int durationMs)
    {
        long untilMs = Environment.TickCount64 + Math.Max(0, durationMs);
        Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, untilMs);
        UpdateCursorCaptureVisibility(Environment.TickCount64);
        try { _frameSignal.Set(); } catch { }
    }

    public void SetScreenshotOverlayCursorSuppressed(bool suppressed)
    {
        _screenshotOverlayCursorSuppressed = suppressed;
        if (!suppressed)
            Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, 0);
        UpdateCursorCaptureVisibility(Environment.TickCount64);
        try { _frameSignal.Set(); } catch { }
    }

    public void WakeForCursorStateChange()
    {
        UpdateCursorCaptureVisibility(Environment.TickCount64);
        try { _frameSignal.Set(); } catch { }
    }

    public void SignalStop()
    {
        _running = false;
        CurrentFps = 0;
        CurrentDesktopFps = 0;

        if (_framePool != null)
        {
            try { _framePool.FrameArrived -= OnFrameArrived; } catch { }
        }
        try { _session?.Dispose(); } catch { }
        _session = null;
        try { _framePool?.Dispose(); } catch { }
        _framePool = null;
        _captureItem = null;

        try { _frameSignal.Set(); } catch { }
    }

    public void WaitStop(int timeoutMs = 500)
    {
        _presentThread?.Join(timeoutMs);
        _presentThread = null;
    }

    public void StopRender()
    {
        SignalStop();
        WaitStop(1000);
    }

    public void Dispose()
    {
        StopRender();
        lock (_texLock)
        {
            try
            {
                _d3dContext?.ClearState();
                _d3dContext?.Flush();
            }
            catch { }
            _lastDesktopTex?.Dispose(); _lastDesktopTex = null;
            _swapChain?.Dispose(); _swapChain = null;
            _d2dContext?.Dispose(); _d2dContext = null;
            _d2dDevice?.Dispose(); _d2dDevice = null;
            _d2dFactory?.Dispose(); _d2dFactory = null;
            _d3dContext?.Dispose(); _d3dContext = null;
            _d3dDevice?.Dispose(); _d3dDevice = null;
            _adapter?.Dispose(); _adapter = null;
            _factory?.Dispose(); _factory = null;
            try { _winrtDevice?.Dispose(); } catch { }
            _winrtDevice = null;
        }
        _frameSignal.Dispose();
    }
}
