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
using D2D = Vortice.Direct2D1;
using D3D11 = Vortice.Direct3D11;
using DCommonAlphaMode = Vortice.DCommon.AlphaMode;

namespace GhostDisplay.Core.Services;

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct GhostIddSlotInfoNative
{
    public uint Magic;
    public uint Version;
    public uint OwnerPid;
    public uint Generation;
    public ulong SwapChainKey;
    public uint AdapterLuidLow;
    public int AdapterLuidHigh;
    public uint Width;
    public uint Height;
    public uint Format;
    public int ActiveBuf;
    public long FrameSeq;
    public long LastQpc;
}

internal sealed class IddSharedFeedRegistry
{
    public const string TableMappingName = @"Global\GhostDisplay_IddSlots_v1";
    public const string EventPrefix = @"Global\GhostDisplay_IddEvt_";
    public const string TexPrefix = @"Global\GhostDisplay_IddTex_";
    public const int MaxSlots = 8;
    public const int NumBuffers = 3;
    public const int TableSizeBytes = 544;
    private const int OffsetQpcFrequency = 8;
    private const int OffsetConsumerHeartbeatQpc = 16;
    private const int OffsetSlots = 32;

    private static readonly object Sync = new();
    private static IntPtr _hMap;
    private static IntPtr _view;
    private static int _activeConsumers;
    private static readonly HashSet<int> _claimedSlots = new();

    public static bool IsAvailableAndPulseHeartbeat(int waitMs = 150)
    {
        int deadline = Environment.TickCount + Math.Max(0, waitMs);
        while (true)
        {
            lock (Sync)
            {
                if (EnsureMappedLocked())
                {
                    uint magic = unchecked((uint)Marshal.ReadInt32(_view, 0));
                    uint version = unchecked((uint)Marshal.ReadInt32(_view, 4));
                    if (magic == IddSharedSlotMath.ExpectedMagic && version == IddSharedSlotMath.ExpectedVersion)
                    {
                        Win32Native.QueryPerformanceCounter(out long qpc);
                        Marshal.WriteInt64(_view, OffsetConsumerHeartbeatQpc, qpc);
                        return true;
                    }
                }
            }

            if (waitMs <= 0 || unchecked(Environment.TickCount - deadline) >= 0)
                return false;
            Thread.Sleep(25);
        }
    }

    public static bool HasAnyFreshSlotForSpecs(IReadOnlyList<(int Width, int Height)> requiredSizes, int waitMs = 250)
    {
        int deadline = Environment.TickCount + Math.Max(0, waitMs);
        while (true)
        {
            lock (Sync)
            {
                if (EnsureMappedLocked())
                {
                    uint magic = unchecked((uint)Marshal.ReadInt32(_view, 0));
                    uint version = unchecked((uint)Marshal.ReadInt32(_view, 4));
                    if (magic == IddSharedSlotMath.ExpectedMagic && version == IddSharedSlotMath.ExpectedVersion)
                    {
                        Win32Native.QueryPerformanceCounter(out long nowQpc);
                        Marshal.WriteInt64(_view, OffsetConsumerHeartbeatQpc, nowQpc);

                        long qpcFreq = Marshal.ReadInt64(_view, OffsetQpcFrequency);
                        if (qpcFreq <= 0)
                            Win32Native.QueryPerformanceFrequency(out qpcFreq);

                        int slotSz = Marshal.SizeOf<GhostIddSlotInfoNative>();
                        for (int i = 0; i < MaxSlots; i++)
                        {
                            var s = Marshal.PtrToStructure<GhostIddSlotInfoNative>(IntPtr.Add(_view, OffsetSlots + i * slotSz));
                            if (s.Magic != IddSharedSlotMath.ExpectedMagic ||
                                s.Version != IddSharedSlotMath.ExpectedVersion ||
                                !IddSharedSlotMath.IsSlotFresh(s.LastQpc, nowQpc, qpcFreq))
                            {
                                continue;
                            }

                            if (requiredSizes == null || requiredSizes.Count == 0)
                                return true;

                            foreach (var (w, h) in requiredSizes)
                            {
                                if (s.Width == w && s.Height == h)
                                    return true;
                            }
                        }
                    }
                }
            }

            if (waitMs <= 0 || unchecked(Environment.TickCount - deadline) >= 0)
                return false;
            Thread.Sleep(25);
        }
    }

    public static void RegisterActiveConsumer()
    {
        lock (Sync)
        {
            _activeConsumers++;
            if (EnsureMappedLocked())
            {
                Win32Native.QueryPerformanceCounter(out long qpc);
                Marshal.WriteInt64(_view, OffsetConsumerHeartbeatQpc, qpc);
            }
        }
    }

    public static void UnregisterActiveConsumer(int claimedSlot, bool preserveHeartbeat = false)
    {
        lock (Sync)
        {
            if (claimedSlot >= 0)
                _claimedSlots.Remove(claimedSlot);
            if (_activeConsumers > 0)
                _activeConsumers--;
            if (_activeConsumers == 0)
            {
                if (_view != IntPtr.Zero)
                {
                    if (!preserveHeartbeat)
                    {
                        try { Marshal.WriteInt64(_view, OffsetConsumerHeartbeatQpc, 0); } catch { }
                    }
                    try { Win32Native.UnmapViewOfFile(_view); } catch { }
                    _view = IntPtr.Zero;
                }
                if (_hMap != IntPtr.Zero)
                {
                    try { Win32Native.CloseHandle(_hMap); } catch { }
                    _hMap = IntPtr.Zero;
                }
            }
        }
    }

    public static void PulseHeartbeat()
    {
        lock (Sync)
        {
            if (_view == IntPtr.Zero && !EnsureMappedLocked())
                return;
            Win32Native.QueryPerformanceCounter(out long qpc);
            Marshal.WriteInt64(_view, OffsetConsumerHeartbeatQpc, qpc);
        }
    }

    public static void ReleaseClaimedSlot(int slotIndex)
    {
        if (slotIndex < 0) return;
        lock (Sync)
        {
            _claimedSlots.Remove(slotIndex);
        }
    }

    public static bool TryGetActiveRenderAdapterLuid(int targetWidth, int targetHeight, out uint luidLow, out int luidHigh)
    {
        luidLow = 0;
        luidHigh = 0;
        lock (Sync)
        {
            if (!EnsureMappedLocked())
                return false;

            uint magic = unchecked((uint)Marshal.ReadInt32(_view, 0));
            uint version = unchecked((uint)Marshal.ReadInt32(_view, 4));
            if (magic != IddSharedSlotMath.ExpectedMagic || version != IddSharedSlotMath.ExpectedVersion)
                return false;

            Win32Native.QueryPerformanceCounter(out long nowQpc);
            long qpcFreq = Marshal.ReadInt64(_view, OffsetQpcFrequency);
            if (qpcFreq <= 0)
                Win32Native.QueryPerformanceFrequency(out qpcFreq);

            int slotSz = Marshal.SizeOf<GhostIddSlotInfoNative>();
            uint fallbackLow = 0;
            int fallbackHigh = 0;
            bool hasFallback = false;

            for (int i = 0; i < MaxSlots; i++)
            {
                var s = Marshal.PtrToStructure<GhostIddSlotInfoNative>(IntPtr.Add(_view, OffsetSlots + i * slotSz));
                if (s.Magic != IddSharedSlotMath.ExpectedMagic ||
                    s.Version != IddSharedSlotMath.ExpectedVersion ||
                    (s.AdapterLuidLow == 0 && s.AdapterLuidHigh == 0) ||
                    !IddSharedSlotMath.IsSlotFresh(s.LastQpc, nowQpc, qpcFreq))
                {
                    continue;
                }

                if (s.Width == targetWidth && s.Height == targetHeight)
                {
                    luidLow = s.AdapterLuidLow;
                    luidHigh = s.AdapterLuidHigh;
                    return true;
                }

                if (!hasFallback)
                {
                    fallbackLow = s.AdapterLuidLow;
                    fallbackHigh = s.AdapterLuidHigh;
                    hasFallback = true;
                }
            }

            if (hasFallback)
            {
                luidLow = fallbackLow;
                luidHigh = fallbackHigh;
                return true;
            }
            return false;
        }
    }

    public static int TryClaimSlot(uint adapterLuidLow, int adapterLuidHigh, int width, int height)
    {
        lock (Sync)
        {
            if (!EnsureMappedLocked())
                return -1;

            uint magic = unchecked((uint)Marshal.ReadInt32(_view, 0));
            uint version = unchecked((uint)Marshal.ReadInt32(_view, 4));
            if (magic != IddSharedSlotMath.ExpectedMagic || version != IddSharedSlotMath.ExpectedVersion)
                return -1;

            Win32Native.QueryPerformanceCounter(out long nowQpc);
            Marshal.WriteInt64(_view, OffsetConsumerHeartbeatQpc, nowQpc);

            long qpcFreq = Marshal.ReadInt64(_view, OffsetQpcFrequency);
            if (qpcFreq <= 0)
                Win32Native.QueryPerformanceFrequency(out qpcFreq);

            int slotSz = Marshal.SizeOf<GhostIddSlotInfoNative>();
            var candidates = new List<IddSlotCandidate>(MaxSlots);
            for (int i = 0; i < MaxSlots; i++)
            {
                var native = Marshal.PtrToStructure<GhostIddSlotInfoNative>(IntPtr.Add(_view, OffsetSlots + i * slotSz));
                candidates.Add(new IddSlotCandidate(
                    i,
                    native.Magic,
                    native.Version,
                    native.AdapterLuidLow,
                    native.AdapterLuidHigh,
                    (int)native.Width,
                    (int)native.Height,
                    native.LastQpc));
            }

            int matched = IddSharedSlotMath.MatchSlotIndex(
                candidates,
                adapterLuidLow,
                adapterLuidHigh,
                width,
                height,
                nowQpc,
                qpcFreq,
                _claimedSlots);

            if (matched >= 0)
                _claimedSlots.Add(matched);

            return matched;
        }
    }

    public static bool TryReadSlot(int slotIndex, out GhostIddSlotInfoNative info, out long nowQpc, out long qpcFreq)
    {
        info = default;
        nowQpc = 0;
        qpcFreq = 0;
        if (slotIndex < 0 || slotIndex >= MaxSlots)
            return false;

        lock (Sync)
        {
            if (!EnsureMappedLocked())
                return false;

            Win32Native.QueryPerformanceCounter(out nowQpc);
            qpcFreq = Marshal.ReadInt64(_view, OffsetQpcFrequency);
            if (qpcFreq <= 0)
                Win32Native.QueryPerformanceFrequency(out qpcFreq);

            int slotSz = Marshal.SizeOf<GhostIddSlotInfoNative>();
            info = Marshal.PtrToStructure<GhostIddSlotInfoNative>(IntPtr.Add(_view, OffsetSlots + slotIndex * slotSz));
            return info.Magic == IddSharedSlotMath.ExpectedMagic &&
                   info.Version == IddSharedSlotMath.ExpectedVersion;
        }
    }

    private static bool EnsureMappedLocked()
    {
        if (_view != IntPtr.Zero)
            return true;

        if (_hMap == IntPtr.Zero)
        {
            _hMap = Win32Native.OpenFileMappingW(Win32Native.FILE_MAP_ALL_ACCESS, false, TableMappingName);
            if (_hMap == IntPtr.Zero)
                return false;
        }

        _view = Win32Native.MapViewOfFile(_hMap, Win32Native.FILE_MAP_ALL_ACCESS, 0, 0, (UIntPtr)TableSizeBytes);
        if (_view == IntPtr.Zero)
        {
            Win32Native.CloseHandle(_hMap);
            _hMap = IntPtr.Zero;
            return false;
        }
        return true;
    }
}

internal sealed class IddSharedMirrorChannel : IMirrorChannel
{
    private const int ProbeMaxSize = 64;

    private readonly string _vddDeviceName;
    private readonly Func<MonitorRect, bool>? _isOverlayActiveOnMonitor;
    private readonly CursorCompositor _cursor = new();
    private IntPtr _lastWin32HCursor;

    private ID3D11Texture2D?[] _cursorProbeStaging = new ID3D11Texture2D?[2];
    private readonly bool[] _probePending = new bool[2];
    private readonly CursorProbeSignature?[] _probeSig = new CursorProbeSignature?[2];
    private readonly int[] _probeW = new int[2];
    private readonly int[] _probeH = new int[2];
    private byte[] _probeScratch = new byte[ProbeMaxSize * ProbeMaxSize * 4];
    private int _probeWriteIdx;
    private CursorProbeSignature? _currentCursorSig;
    private bool _iddCursorBakedIn;
    private int _bakedHitStreak;
    private int _bakedMissStreak;
    private long _lastProbeQueuedMs;
    private long _channelStartMs;
    private double _pendingCaptureCopyMs;

    private IDXGIFactory2? _factory;
    private IDXGIAdapter1? _adapter;
    private uint _adapterLuidLow;
    private int _adapterLuidHigh;
    private ID3D11Device? _d3dDevice;
    private ID3D11Device1? _d3dDevice1;
    private ID3D11DeviceContext? _d3dContext;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private ID2D1Bitmap1? _cursorBitmap;
    private D3D11CursorRenderer? _d3dCursorRenderer;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _lastDesktopTex;

    private readonly ID3D11Texture2D?[] _sharedTextures = new ID3D11Texture2D?[IddSharedFeedRegistry.NumBuffers];
    private readonly IDXGIKeyedMutex?[] _sharedMutexes = new IDXGIKeyedMutex?[IddSharedFeedRegistry.NumBuffers];
    private IntPtr _slotEvent = IntPtr.Zero;
    private IntPtr _wakeEvent = IntPtr.Zero;
    private int _claimedSlot = -1;
    private uint _openedGeneration;
    private long _lastSeenFrameSeq;
    private long _screenshotCursorSuppressUntilMs;
    private volatile bool _screenshotOverlayCursorSuppressed;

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
    private bool _hasPresentedValidFrame;
    private bool _needsFallback;
    private long _renderStartMs;
    private long _lastHeartbeatMs;
    private long _lastCursorMoveMs;
    private long _lastOwnerAliveCheckMs;
    private bool _lastOwnerAlive = true;
    private uint _activeMaxFrameLatency;
    private IntPtr _highResTimer;
    private bool _consumerRegistered;

    public string BackendName => "IDD";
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
    public bool NeedsFallback => Volatile.Read(ref _needsFallback);
    public bool IsCaptureHealthy => _claimedSlot >= 0 && !Volatile.Read(ref _needsFallback);
    public bool PreserveHeartbeatOnDispose { get; set; }

    public event Action<IMirrorChannel>? FirstFramePresented;
    public event Action<IMirrorChannel>? FallbackRequested;
    public event Action<double>? FrameIntervalRecorded;

    public IddSharedMirrorChannel(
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
        _factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();

        if (IddSharedFeedRegistry.TryGetActiveRenderAdapterLuid(VddBounds.Width, VddBounds.Height, out uint renderLow, out int renderHigh))
        {
            for (uint ai = 0; _factory.EnumAdapters1(ai, out var adapter).Success; ai++)
            {
                var desc = adapter.Description1;
                bool isSoftware = (desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId == 0x1414;
                if (!isSoftware && (uint)desc.Luid.LowPart == renderLow && desc.Luid.HighPart == renderHigh)
                {
                    _adapter = adapter;
                    _adapterLuidLow = renderLow;
                    _adapterLuidHigh = renderHigh;
                    break;
                }
                adapter.Dispose();
            }
        }

        if (_adapter == null)
        {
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

        if (_adapter == null)
            throw new InvalidOperationException($"Could not locate GPU render adapter for {_vddDeviceName}.");

        D3D11.D3D11.D3D11CreateDevice(
            _adapter,
            DriverType.Unknown,
            DeviceCreationFlags.BgraSupport,
            null!,
            out ID3D11Device dev,
            out _,
            out ID3D11DeviceContext ctx).CheckError();
        _d3dDevice = dev;
        _d3dDevice1 = dev.QueryInterface<ID3D11Device1>();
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
        if (Form == null || _factory == null || _d3dDevice == null || _d3dDevice1 == null)
            throw new InvalidOperationException("IDD mirror channel resources not initialized.");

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
        if (_wakeEvent == IntPtr.Zero)
            _wakeEvent = Win32Native.CreateEventW(IntPtr.Zero, false, false, null);

        if (!_consumerRegistered)
        {
            IddSharedFeedRegistry.RegisterActiveConsumer();
            _consumerRegistered = true;
        }

        _running = true;
        _frameAccum = 0;
        _desktopFrameAccum = 0;
        _copyAccumMs = 0;
        _copySamples = 0;
        _presentAccumMs = 0;
        _presentSamples = 0;
        _lastFpsTickMs = Environment.TickCount64;
        _renderStartMs = _lastFpsTickMs;
        _lastHeartbeatMs = _lastFpsTickMs;
        _screenshotOverlayCursorSuppressed = false;
        Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, 0);
        _lastPresentTimestamp = 0;
        _nextCapSlotMs = 0.0;
        _lastDesktopFrameTimestamp = 0;
        _lastPresentWasMouseOnly = false;
        _lastCursorMoveMs = 0;
        _lastOwnerAliveCheckMs = 0;
        _lastOwnerAlive = true;
        _pendingFramePresent = false;
        _pendingMousePresent = false;
        _hasPresentedOnce = false;
        _hasValidDesktopCache = false;
        _lastSeenFrameSeq = 0;
        _channelStartMs = _lastFpsTickMs;
        _lastProbeQueuedMs = 0;
        _iddCursorBakedIn = false;
        _bakedHitStreak = 0;
        _bakedMissStreak = 0;
        _probePending[0] = false;
        _probePending[1] = false;
        _probeWriteIdx = 0;
        _pendingCaptureCopyMs = 0;
        Volatile.Write(ref _hasPresentedValidFrame, false);
        Volatile.Write(ref _needsFallback, false);
        CurrentFps = 0;
        CurrentDesktopFps = 0;
        LastAvgCopyMs = 0;
        LastAvgPresentMs = 0;

        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = $"GhostDisplay.IddMirrorRender.{channelIndex}"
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
        IntPtr wake = _wakeEvent;
        if (wake != IntPtr.Zero)
            Win32Native.SetEvent(wake);
    }

    public void SetScreenshotOverlayCursorSuppressed(bool suppressed)
    {
        _screenshotOverlayCursorSuppressed = suppressed;
        if (!suppressed)
            Interlocked.Exchange(ref _screenshotCursorSuppressUntilMs, 0);
        IntPtr wake = _wakeEvent;
        if (wake != IntPtr.Zero)
            Win32Native.SetEvent(wake);
    }

    public void WakeForCursorStateChange()
    {
        IntPtr wake = _wakeEvent;
        if (wake != IntPtr.Zero)
            Win32Native.SetEvent(wake);
    }

    public void SignalStop()
    {
        _running = false;
        CurrentFps = 0;
        IntPtr wake = _wakeEvent;
        if (wake != IntPtr.Zero)
            Win32Native.SetEvent(wake);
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

    private static bool IsProcessAlive(uint pid)
    {
        if (pid <= 4)
            return false;

        IntPtr hProc = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            const int ERROR_ACCESS_DENIED = 5;
            return Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED;
        }

        Win32Native.CloseHandle(hProc);
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private void RenderLoop()
    {
        if (_d3dDevice == null || _d3dDevice1 == null || _d3dContext == null || _swapChain == null || _lastDesktopTex == null)
            return;

        Win32Native.PinCurrentThreadToPcoresAndMmcss("Games", out IntPtr mmcssHandle);
        try
        {
            var waitHandles = new IntPtr[2];
            while (_running)
            {
                bool paceDesktopFrames = MirrorPacingMath.ShouldPaceDesktopFrames(VirtualRefreshHz, TargetRefreshHz, _allowTearing);
                long nowMs = Environment.TickCount64;

                if (nowMs - _lastHeartbeatMs >= 200)
                {
                    IddSharedFeedRegistry.PulseHeartbeat();
                    _lastHeartbeatMs = nowMs;
                }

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
                    _lastFpsTickMs = nowMs;
                }

                if (!_hasPresentedValidFrame && nowMs - _renderStartMs >= 1200)
                {
                    RequestFallback($"IDD shared feed produced no frames within {nowMs - _renderStartMs}ms");
                    break;
                }

                if (_claimedSlot < 0)
                {
                    int claimed = IddSharedFeedRegistry.TryClaimSlot(
                        _adapterLuidLow,
                        _adapterLuidHigh,
                        VddBounds.Width,
                        VddBounds.Height);
                    if (claimed >= 0)
                    {
                        _claimedSlot = claimed;
                        AppLogger.Info("Mirror", $"{_vddDeviceName} claimed IDD slot {claimed} ({VddBounds.Width}x{VddBounds.Height})");
                    }
                    else
                    {
                        Thread.Sleep(25);
                        continue;
                    }
                }

                bool hasSlot = IddSharedFeedRegistry.TryReadSlot(_claimedSlot, out var slotInfo, out long nowQpc, out long qpcFreq);
                bool slotFresh = hasSlot && IddSharedSlotMath.IsSlotFresh(slotInfo.LastQpc, nowQpc, qpcFreq);
                bool slotHealthy = slotFresh;
                if (hasSlot && _hasPresentedValidFrame && !slotFresh)
                {
                    if (nowMs - _lastOwnerAliveCheckMs >= 1000 || _lastOwnerAliveCheckMs == 0)
                    {
                        _lastOwnerAliveCheckMs = nowMs;
                        _lastOwnerAlive = IsProcessAlive(slotInfo.OwnerPid);
                    }
                    slotHealthy = IddSharedSlotMath.IsClaimedSlotHealthy(
                        slotInfo.Magic,
                        slotInfo.Version,
                        (int)slotInfo.Width,
                        (int)slotInfo.Height,
                        VddBounds.Width,
                        VddBounds.Height,
                        slotInfo.OwnerPid,
                        _lastOwnerAlive);
                }

                if (!hasSlot || !slotHealthy)
                {
                    // Release stale claim so we can re-claim or trigger startup/runtime fallback
                    ReleaseSharedSlotResources();
                    IddSharedFeedRegistry.ReleaseClaimedSlot(_claimedSlot);
                    _claimedSlot = -1;
                    if (_hasPresentedValidFrame)
                    {
                        RequestFallback("IDD shared slot became inactive/stale");
                        break;
                    }
                    Thread.Sleep(25);
                    continue;
                }

                if (slotInfo.Generation > 0 &&
                    (_openedGeneration != slotInfo.Generation || _sharedTextures[0] == null))
                {
                    if (!OpenSlotResources(_claimedSlot, slotInfo.Generation))
                    {
                        Thread.Sleep(20);
                        continue;
                    }
                }

                bool hasPending = _pendingFramePresent || _pendingMousePresent;
                double nowTsMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
                double lastPresMs = _lastPresentTimestamp > 0
                    ? _lastPresentTimestamp * 1000.0 / Stopwatch.Frequency
                    : 0.0;
                double elapsedBeforeWaitMs = (hasPending && _lastPresentTimestamp > 0)
                    ? nowTsMs - lastPresMs
                    : 0.0;
                bool cursorActiveRecently = _lastCursorMoveMs > 0 && (nowMs - _lastCursorMoveMs) <= 120;

                double pendingWaitMs = MirrorPacingMath.ComputeHighResPendingWaitMs(
                    hasPending,
                    _pendingFramePresent,
                    paceDesktopFrames,
                    elapsedBeforeWaitMs,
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

                uint waitTimeoutMs;
                bool waitedHighResForPending = false;
                if (pendingWaitMs > 0.05 && _highResTimer != IntPtr.Zero)
                {
                    Win32Native.WaitHighResolutionTimer(_highResTimer, pendingWaitMs + 0.05);
                    waitedHighResForPending = true;
                    waitTimeoutMs = 0u;
                }
                else
                {
                    waitTimeoutMs = MirrorPacingMath.ComputeAcquireTimeoutMs(
                        hasPending,
                        elapsedBeforeWaitMs,
                        TargetRefreshHz,
                        paceDesktopFrames,
                        cursorActiveRecently);

                    if (!hasPending && !cursorActiveRecently && waitTimeoutMs == 16u)
                    {
                        bool cursorQuiet = _lastCursorMoveMs == 0 || (nowMs - _lastCursorMoveMs) > 500;
                        bool desktopQuiet = _lastDesktopFrameTimestamp == 0 ||
                            ((Stopwatch.GetTimestamp() - _lastDesktopFrameTimestamp) * 1000.0 / Stopwatch.Frequency) > 500.0;
                        if (cursorQuiet && desktopQuiet)
                            waitTimeoutMs = 80u;
                    }
                }

                if (_screenshotOverlayCursorSuppressed && !_drewCursorLastFrame && _hasPresentedOnce)
                {
                    IddSharedFeedRegistry.TryReadSlot(_claimedSlot, out _, out _, out _);
                    if (_wakeEvent != IntPtr.Zero)
                        Win32Native.WaitForSingleObject(_wakeEvent, 40u);
                    else
                        Thread.Sleep(40);
                    continue;
                }

                IddSharedFeedRegistry.TryReadSlot(_claimedSlot, out slotInfo, out _, out _);
                bool hasNewSeq = slotInfo.FrameSeq > _lastSeenFrameSeq && slotInfo.Generation == _openedGeneration;

                if (!hasNewSeq && waitTimeoutMs > 0)
                {
                    if (_slotEvent != IntPtr.Zero && _wakeEvent != IntPtr.Zero)
                    {
                        waitHandles[0] = _slotEvent;
                        waitHandles[1] = _wakeEvent;
                        Win32Native.WaitForMultipleObjects(2u, waitHandles, false, waitTimeoutMs);
                    }
                    else if (_slotEvent != IntPtr.Zero)
                        Win32Native.WaitForSingleObject(_slotEvent, waitTimeoutMs);
                    else if (_wakeEvent != IntPtr.Zero)
                        Win32Native.WaitForSingleObject(_wakeEvent, waitTimeoutMs);
                    else
                        Thread.Sleep((int)Math.Min(waitTimeoutMs, 4u));

                    if (!_running) break;
                    if (_screenshotOverlayCursorSuppressed && !_drewCursorLastFrame && _hasPresentedOnce)
                        continue;

                    IddSharedFeedRegistry.TryReadSlot(_claimedSlot, out slotInfo, out _, out _);
                    if (slotInfo.Generation != _openedGeneration && slotInfo.Generation > 0)
                    {
                        OpenSlotResources(_claimedSlot, slotInfo.Generation);
                        continue;
                    }
                    hasNewSeq = slotInfo.FrameSeq > _lastSeenFrameSeq && slotInfo.Generation == _openedGeneration;
                }

                bool frameChanged = false;
                bool mouseChanged = false;

                if (hasNewSeq && paceDesktopFrames && _hasValidDesktopCache && _hasPresentedOnce)
                {
                    double copyNowMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
                    double copyLastPresMs = _lastPresentTimestamp > 0
                        ? _lastPresentTimestamp * 1000.0 / Stopwatch.Frequency
                        : 0.0;
                    double minIntervalRemMs = _lastPresentTimestamp > 0
                        ? MirrorPacingMath.ComputeMinPresentIntervalMs(TargetRefreshHz) - (copyNowMs - copyLastPresMs)
                        : 0.0;
                    double phaseWaitMs = 0.0;
                    bool phaseCapped = MirrorPacingMath.ShouldCapWithPhaseSlot(
                        _hasPresentedOnce,
                        frameChanged: true,
                        _lastPresentWasMouseOnly,
                        copyNowMs,
                        copyLastPresMs,
                        _nextCapSlotMs,
                        TargetRefreshHz,
                        out phaseWaitMs);
                    double deferWaitMs = Math.Max(phaseCapped ? phaseWaitMs : 0.0, minIntervalRemMs);
                    if (deferWaitMs > 0.5)
                    {
                        _pendingFramePresent = true;
                        continue;
                    }
                }

                if (hasNewSeq)
                {
                    int bufIdx = slotInfo.ActiveBuf;
                    if (bufIdx >= 0 && bufIdx < IddSharedFeedRegistry.NumBuffers)
                    {
                        var sharedTex = _sharedTextures[bufIdx];
                        var km = _sharedMutexes[bufIdx];
                        if (sharedTex != null && km != null)
                        {
                            try
                            {
                                long copyT0 = Stopwatch.GetTimestamp();
                                km.AcquireSync(0, 5);
                                try
                                {
                                    var srcDesc = sharedTex.Description;
                                    EnsureLastDesktopTexMatches(srcDesc);
                                    _d3dContext.CopyResource(_lastDesktopTex, sharedTex);
                                    _hasValidDesktopCache = true;
                                    _lastSeenFrameSeq = slotInfo.FrameSeq;
                                    frameChanged = true;
                                }
                                finally
                                {
                                    try { km.ReleaseSync(0); } catch { }
                                }
                                _pendingCaptureCopyMs += (Stopwatch.GetTimestamp() - copyT0) * 1000.0 / Stopwatch.Frequency;
                                Interlocked.Increment(ref _desktopFrameAccum);
                                _lastDesktopFrameTimestamp = Stopwatch.GetTimestamp();
                            }
                            catch
                            {
                                // KeyedMutex brief contention or generation roll; retry on next tick
                            }
                        }
                    }
                }

                if (!_hasValidDesktopCache)
                    continue;

                if (SyncCursorFromOs())
                {
                    mouseChanged = true;
                    if (_cursor.PointerVisible)
                        _lastCursorMoveMs = nowMs;
                }

                long cursorCheckMs = Environment.TickCount64;
                bool overlayActiveOnPhys = _isOverlayActiveOnMonitor?.Invoke(PhysicalBounds) == true;
                bool suppressCursor = ScreenshotHotkeyMath.IsCursorSuppressed(
                    _screenshotOverlayCursorSuppressed,
                    Interlocked.Read(ref _screenshotCursorSuppressUntilMs),
                    cursorCheckMs);

                TryCompleteBakedCursorProbe();
                TryQueueBakedCursorProbe(cursorCheckMs, suppressCursor, overlayActiveOnPhys);

                bool drawCursorHere = !suppressCursor && !overlayActiveOnPhys && !_iddCursorBakedIn && _cursor.PointerVisible;
                if (_iddCursorBakedIn || overlayActiveOnPhys)
                    mouseChanged = false;

                if (!frameChanged && !mouseChanged && !_pendingFramePresent && !_pendingMousePresent && drawCursorHere == _drewCursorLastFrame)
                    continue;

                if (!frameChanged && drawCursorHere != _drewCursorLastFrame)
                {
                    PresentCachedDesktop(drawCursorHere, isMouseOnly: !_pendingFramePresent);
                    _pendingFramePresent = false;
                    _pendingMousePresent = false;
                    continue;
                }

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

                if (!wantFrame && wantMouse && !waitedHighResForPending)
                {
                    double elapsedSinceDesktopMs = _lastDesktopFrameTimestamp > 0
                        ? (curFrameTs - _lastDesktopFrameTimestamp) * 1000.0 / Stopwatch.Frequency
                        : double.MaxValue;
                    bool desktopActiveRecently = elapsedSinceDesktopMs <= 35.0;
                    if (MirrorPacingMath.ShouldSuppressTimeoutMousePresent(desktopActiveRecently, elapsedSinceDesktopMs, TargetRefreshHz))
                    {
                        if (mouseChanged && drawCursorHere)
                            _pendingMousePresent = true;
                        continue;
                    }
                }

                if (MirrorPacingMath.ShouldPresentFrame(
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
                else
                {
                    if (frameChanged)
                        _pendingFramePresent = true;
                    if (mouseChanged && cursorOrWasAfter)
                        _pendingMousePresent = true;
                    else if (!wantFrame && !cursorOrWasAfter)
                        _pendingMousePresent = false;
                }
            }
        }
        finally
        {
            Win32Native.RevertMmcss(mmcssHandle);
        }
    }

    private bool OpenSlotResources(int slotIndex, uint generation)
    {
        if (_d3dDevice1 == null)
            return false;

        ReleaseSharedSlotResources();

        if (_slotEvent == IntPtr.Zero)
        {
            _slotEvent = Win32Native.OpenEventW(
                Win32Native.SYNCHRONIZE,
                false,
                $"{IddSharedFeedRegistry.EventPrefix}{slotIndex}");
        }

        try
        {
            for (int b = 0; b < IddSharedFeedRegistry.NumBuffers; b++)
            {
                string texName = $"{IddSharedFeedRegistry.TexPrefix}{slotIndex}_{generation}_{b}";
                var tex = _d3dDevice1.OpenSharedResourceByName<ID3D11Texture2D>(
                    texName,
                    D3D11.SharedResourceFlags.Read | D3D11.SharedResourceFlags.Write);
                var km = tex.QueryInterface<IDXGIKeyedMutex>();
                _sharedTextures[b] = tex;
                _sharedMutexes[b] = km;
            }

            _openedGeneration = generation;
            AppLogger.Info("Mirror", $"{_vddDeviceName} opened IDD shared buffers slot={slotIndex} gen={generation}");
            return true;
        }
        catch (Exception ex)
        {
            ReleaseSharedSlotResources();
            AppLogger.Warn("Mirror", $"{_vddDeviceName} OpenSharedResourceByName slot={slotIndex} gen={generation} failed (hr=0x{ex.HResult:X8})");
            return false;
        }
    }

    private void ReleaseSharedSlotResources()
    {
        for (int b = 0; b < IddSharedFeedRegistry.NumBuffers; b++)
        {
            try { _sharedMutexes[b]?.Dispose(); } catch { }
            _sharedMutexes[b] = null;
            try { _sharedTextures[b]?.Dispose(); } catch { }
            _sharedTextures[b] = null;
        }
        if (_slotEvent != IntPtr.Zero)
        {
            Win32Native.CloseHandle(_slotEvent);
            _slotEvent = IntPtr.Zero;
        }
        _openedGeneration = 0;
    }

    private bool SyncCursorFromOs()
    {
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
                _currentCursorSig = IddCursorBakeMath.ExtractProbeSignature(
                    sprite.PremultipliedBgra,
                    sprite.Width,
                    sprite.Height,
                    sprite.HotSpotX,
                    sprite.HotSpotY);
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

    private void EnsureLastDesktopTexMatches(Texture2DDescription srcDesc)
    {
        if (_d3dDevice == null) return;
        if (_lastDesktopTex != null &&
            _lastDesktopTex.Description.Width == srcDesc.Width &&
            _lastDesktopTex.Description.Height == srcDesc.Height &&
            _lastDesktopTex.Description.Format == srcDesc.Format)
        {
            return;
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

    private void TryCompleteBakedCursorProbe()
    {
        if (_d3dContext == null)
            return;

        for (int s = 0; s < 2; s++)
        {
            if (!_probePending[s])
                continue;

            var tex = _cursorProbeStaging[s];
            var sig = _probeSig[s];
            if (tex == null || sig == null)
            {
                _probePending[s] = false;
                continue;
            }

            var mapRes = _d3dContext.Map(tex, 0u, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var mapped);
            if (mapRes.Failure)
                continue;

            bool matched = false;
            try
            {
                int w = _probeW[s];
                int h = _probeH[s];
                int rowBytes = w * 4;
                if (w > 0 && h > 0 && rowBytes * h <= _probeScratch.Length)
                {
                    for (int y = 0; y < h; y++)
                    {
                        IntPtr srcRow = IntPtr.Add(mapped.DataPointer, checked((int)(y * mapped.RowPitch)));
                        Marshal.Copy(srcRow, _probeScratch, y * rowBytes, rowBytes);
                    }
                    matched = IddCursorBakeMath.EvaluateBakedCursorPatch(_probeScratch, rowBytes, w, h, sig);
                }
            }
            finally
            {
                _d3dContext.Unmap(tex, 0u);
                _probePending[s] = false;
            }

            if (matched)
            {
                _bakedHitStreak++;
                _bakedMissStreak = 0;
                if (!_iddCursorBakedIn && _bakedHitStreak >= 2)
                {
                    _iddCursorBakedIn = true;
                    AppLogger.Info("Mirror", $"{_vddDeviceName} detected DWM software-composited cursor in IDD feed — suppressing duplicate D3D11 cursor");
                }
            }
            else
            {
                _bakedMissStreak++;
                _bakedHitStreak = 0;
                if (_iddCursorBakedIn && _bakedMissStreak >= 2)
                {
                    _iddCursorBakedIn = false;
                    AppLogger.Info("Mirror", $"{_vddDeviceName} hardware cursor mode restored — enabling D3D11 cursor overlay");
                }
            }
        }
    }

    private void TryQueueBakedCursorProbe(long nowMs, bool suppressCursor, bool overlayActiveOnPhys)
    {
        if (_d3dDevice == null || _d3dContext == null || _lastDesktopTex == null || !_hasValidDesktopCache)
            return;
        if (suppressCursor || overlayActiveOnPhys || !_cursor.PointerVisible)
            return;
        if (_currentCursorSig is not { CanProbe: true } sig)
            return;
        if (_lastCursorMoveMs == 0 || (nowMs - _lastCursorMoveMs) < 25 || _lastDesktopFrameTimestamp <= 0)
            return;

        long probeIntervalMs = (nowMs - _channelStartMs) < 3000
            ? 100
            : (!_iddCursorBakedIn && _bakedMissStreak >= 5 ? 2500 : 400);
        if (_lastProbeQueuedMs != 0 && (nowMs - _lastProbeQueuedMs) < probeIntervalMs)
            return;

        int slot = _probeWriteIdx;
        if (_probePending[slot])
            return;

        var desc = _lastDesktopTex.Description;
        int dx = _cursor.PointerX - sig.HotSpotX;
        int dy = _cursor.PointerY - sig.HotSpotY;
        int w = Math.Min(ProbeMaxSize, sig.Width);
        int h = Math.Min(ProbeMaxSize, sig.Height);
        if (dx < 0 || dy < 0 || w <= 0 || h <= 0 || dx + w > (int)desc.Width || dy + h > (int)desc.Height)
            return;

        if (_cursorProbeStaging[slot] == null)
        {
            _cursorProbeStaging[slot] = _d3dDevice.CreateTexture2D(new Texture2DDescription
            {
                Width = ProbeMaxSize,
                Height = ProbeMaxSize,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read
            });
        }

        _d3dContext.CopySubresourceRegion(
            _cursorProbeStaging[slot]!,
            0u,
            0u,
            0u,
            0u,
            _lastDesktopTex,
            0u,
            new Vortice.Mathematics.Box(dx, dy, 0, dx + w, dy + h, 1));

        _probeSig[slot] = sig;
        _probeW[slot] = w;
        _probeH[slot] = h;
        _probePending[slot] = true;
        _probeWriteIdx = slot ^ 1;
        _lastProbeQueuedMs = nowMs;
    }

    private void RequestFallback(string reason)
    {
        if (Volatile.Read(ref _needsFallback))
            return;

        Volatile.Write(ref _needsFallback, true);
        AppLogger.Warn("Mirror", $"{_vddDeviceName} {reason}; requesting DXGI/WGC fallback");
        try { FallbackRequested?.Invoke(this); } catch { }
    }

    public void Dispose()
    {
        StopRender();
        if (_consumerRegistered)
        {
            IddSharedFeedRegistry.UnregisterActiveConsumer(_claimedSlot, PreserveHeartbeatOnDispose);
            _consumerRegistered = false;
            _claimedSlot = -1;
        }
        else if (_claimedSlot >= 0)
        {
            IddSharedFeedRegistry.ReleaseClaimedSlot(_claimedSlot);
            _claimedSlot = -1;
        }

        ReleaseSharedSlotResources();

        if (_highResTimer != IntPtr.Zero)
        {
            Win32Native.CloseHandle(_highResTimer);
            _highResTimer = IntPtr.Zero;
        }
        if (_wakeEvent != IntPtr.Zero)
        {
            Win32Native.CloseHandle(_wakeEvent);
            _wakeEvent = IntPtr.Zero;
        }
        try
        {
            _d3dContext?.ClearState();
            _d3dContext?.Flush();
        }
        catch { }

        _d3dCursorRenderer?.Dispose(); _d3dCursorRenderer = null;
        _cursorBitmap?.Dispose(); _cursorBitmap = null;
        for (int s = 0; s < _cursorProbeStaging.Length; s++)
        {
            _cursorProbeStaging[s]?.Dispose();
            _cursorProbeStaging[s] = null;
        }
        _lastDesktopTex?.Dispose(); _lastDesktopTex = null;
        _swapChain?.Dispose(); _swapChain = null;
        _d2dContext?.Dispose(); _d2dContext = null;
        _d2dDevice?.Dispose(); _d2dDevice = null;
        _d2dFactory?.Dispose(); _d2dFactory = null;
        _d3dContext?.Dispose(); _d3dContext = null;
        _d3dDevice1?.Dispose(); _d3dDevice1 = null;
        _d3dDevice?.Dispose(); _d3dDevice = null;
        _adapter?.Dispose(); _adapter = null;
        _factory?.Dispose(); _factory = null;
    }
}
