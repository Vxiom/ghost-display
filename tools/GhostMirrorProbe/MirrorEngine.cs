using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using GhostDisplay.Core.Services;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2D = Vortice.Direct2D1;
using D3D11 = Vortice.Direct3D11;
using D3DFeatureLevel = Vortice.Direct3D.FeatureLevel;
using DxgiAlphaMode = Vortice.DXGI.AlphaMode;
using DCommonAlphaMode = Vortice.DCommon.AlphaMode;

namespace GhostMirrorProbe;

public sealed class MirrorViewportForm : Form
{
    private const int HotkeyExitMirror = 9101;
    private const int HotkeyEmergency = 9102;

    public event Action? ExitRequested;

    public MirrorViewportForm(MonitorRect bounds)
    {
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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32Native.RegisterHotKey(
            Handle, HotkeyExitMirror,
            Win32Native.MOD_CONTROL | Win32Native.MOD_ALT | Win32Native.MOD_NOREPEAT,
            0x4D); // Ctrl+Alt+M
        Win32Native.RegisterHotKey(
            Handle, HotkeyEmergency,
            Win32Native.MOD_CONTROL | Win32Native.MOD_ALT | Win32Native.MOD_SHIFT | Win32Native.MOD_NOREPEAT,
            0x52); // Ctrl+Alt+Shift+R
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32Native.WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HotkeyExitMirror || id == HotkeyEmergency)
            {
                ExitRequested?.Invoke();
                return;
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Win32Native.UnregisterHotKey(Handle, HotkeyExitMirror);
        Win32Native.UnregisterHotKey(Handle, HotkeyEmergency);
        base.OnHandleDestroyed(e);
    }
}

public sealed class MirrorEngine : IDisposable
{
    private const uint DXGI_ERROR_WAIT_TIMEOUT = 0x887A0027;
    private const uint DXGI_ERROR_ACCESS_LOST = 0x887A0026;

    private readonly string _csvPath;
    private readonly int _durationSeconds;
    private readonly TopologyInfo _topology;
    private readonly CursorCompositor _cursor = new();
    private readonly Dictionary<IntPtr, Win32Native.RECT> _movedWindows = new();

    private IDXGIFactory2? _factory;
    private IDXGIAdapter1? _rtxAdapter;
    private IDXGIOutput1? _vddOutput1;
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private ID2D1Bitmap1? _cursorBitmap;
    private IDXGISwapChain1? _swapChain;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _lastDesktopTex;

    private MirrorViewportForm? _viewport;
    private MirrorMouseRouter? _mouseRouter;
    private Thread? _renderThread;
    private System.Threading.Timer? _telemetryTimer;
    private volatile bool _running;
    private int _frameCounter;

    public MirrorEngine(TopologyInfo topology, string csvPath, int durationSeconds)
    {
        _topology = topology;
        _csvPath = csvPath;
        _durationSeconds = Math.Clamp(durationSeconds, 5, 300);
    }

    public static object CheckInit()
    {
        var store = new SettingsStore();
        var topology = new DisplayTopologyService(store);
        var topo = topology.InspectTopology();
        var dxgiSvc = new DxgiService();
        using var nvml = new NvmlReader();
        using var telemetry = new GpuTelemetryService(dxgiSvc, nvml);

        using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        IDXGIAdapter1? rtxAdapter = null;
        string adapterName = "";
        bool vddOutputFound = false;

        for (uint ai = 0; factory.EnumAdapters1(ai, out var adapter).Success; ai++)
        {
            var desc = adapter.Description1;
            if (desc.VendorId == 0x10DE)
            {
                if (rtxAdapter == null)
                {
                    rtxAdapter = adapter;
                    adapterName = desc.Description.Trim();
                }

                for (uint oi = 0; adapter.EnumOutputs(oi, out var output).Success; oi++)
                {
                    using (output)
                    {
                        if (!string.IsNullOrEmpty(topo.VddDeviceName) &&
                            string.Equals(output.Description.DeviceName, topo.VddDeviceName, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!ReferenceEquals(rtxAdapter, adapter))
                            {
                                rtxAdapter.Dispose();
                                rtxAdapter = adapter;
                                adapterName = desc.Description.Trim();
                            }
                            vddOutputFound = true;
                        }
                    }
                }

                if (!ReferenceEquals(rtxAdapter, adapter))
                    adapter.Dispose();
            }
            else
            {
                adapter.Dispose();
            }
        }

        if (rtxAdapter == null)
            throw new InvalidOperationException("No NVIDIA DXGI adapter found.");

        try
        {
            D3D11.D3D11.D3D11CreateDevice(
                rtxAdapter,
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
                Width = 1920,
                Height = 1080,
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

                telemetry.Prime();
                Thread.Sleep(250);
                var sample = telemetry.Sample();

                return new
                {
                    Status = "CHECK_INIT_OK",
                    RtxAdapter = adapterName,
                    FeatureLevel = featureLevel.ToString(),
                    VddDeviceName = topo.VddDeviceName,
                    VddIsPrimary = topo.VddIsPrimary,
                    VddOutputFoundOnRtx = vddOutputFound,
                    FallbackCursorSize = $"{cursor.Width}x{cursor.Height}",
                    TestTextureCreated = testTex.Description.Width == 1920 && bmp != null,
                    Telemetry = sample
                };
            }
        }
        finally
        {
            rtxAdapter.Dispose();
        }
    }

    public void Run()
    {
        InitializeGraphics();

        var ghostBounds = _topology.VddBounds;
        var panelBounds = _topology.PhysicalPrimaryBounds;
        var externalBounds = _topology.PhysicalBounds
            .Where(b => b != panelBounds)
            .ToList();

        MovePanelWindowsToGhost(ghostBounds, panelBounds);

        _viewport = new MirrorViewportForm(panelBounds);
        _viewport.ExitRequested += StopAndClose;
        _viewport.Shown += (_, _) => StartMirrorLoops(ghostBounds, panelBounds, externalBounds);

        var autoStopTimer = new System.Windows.Forms.Timer { Interval = _durationSeconds * 1000 };
        autoStopTimer.Tick += (_, _) =>
        {
            autoStopTimer.Stop();
            StopAndClose();
        };
        autoStopTimer.Start();

        Application.Run(_viewport);
        autoStopTimer.Dispose();
    }

    private void InitializeGraphics()
    {
        _factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory2>();

        for (uint ai = 0; _factory.EnumAdapters1(ai, out var adapter).Success; ai++)
        {
            if (adapter.Description1.VendorId == 0x10DE)
            {
                for (uint oi = 0; adapter.EnumOutputs(oi, out var output).Success; oi++)
                {
                    if (string.Equals(output.Description.DeviceName, _topology.VddDeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        _rtxAdapter = adapter;
                        _vddOutput1 = output.QueryInterface<IDXGIOutput1>();
                        output.Dispose();
                        break;
                    }
                    output.Dispose();
                }
                if (_rtxAdapter != null) break;
            }
            adapter.Dispose();
        }

        if (_rtxAdapter == null || _vddOutput1 == null)
            throw new InvalidOperationException($"Could not locate {_topology.VddDeviceName} on NVIDIA RTX adapter.");

        D3D11.D3D11.D3D11CreateDevice(
            _rtxAdapter,
            DriverType.Unknown,
            DeviceCreationFlags.BgraSupport,
            null!,
            out ID3D11Device dev,
            out _,
            out ID3D11DeviceContext ctx).CheckError();
        _d3dDevice = dev;
        _d3dContext = ctx;

        using var dxgiDev = _d3dDevice.QueryInterface<IDXGIDevice>();
        _d2dFactory = D2D.D2D1.D2D1CreateFactory<ID2D1Factory1>();
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDev);
        _d2dContext = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _cursorBitmap = CreateD2DCursorBitmap(_d2dContext, _cursor);

        _lastDesktopTex = _d3dDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Math.Max(1, _topology.VddBounds.Width),
            Height = (uint)Math.Max(1, _topology.VddBounds.Height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
        });
    }

    private void StartMirrorLoops(
        MonitorRect ghostBounds,
        MonitorRect panelBounds,
        IReadOnlyList<MonitorRect> externalBounds)
    {
        if (_viewport == null || _factory == null || _d3dDevice == null || _vddOutput1 == null)
            return;

        _swapChain = _factory.CreateSwapChainForHwnd(
            _d3dDevice,
            _viewport.Handle,
            new SwapChainDescription1
            {
                Width = (uint)panelBounds.Width,
                Height = (uint)panelBounds.Height,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = DxgiAlphaMode.Ignore,
                Flags = SwapChainFlags.None
            });
        _factory.MakeWindowAssociation(_viewport.Handle, WindowAssociationFlags.IgnoreAll);

        _duplication = _vddOutput1.DuplicateOutput(_d3dDevice);

        _mouseRouter = new MirrorMouseRouter(ghostBounds, panelBounds, externalBounds);
        _mouseRouter.Start();

        _running = true;
        StartTelemetryCsvLogger();

        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "GhostMirrorProbe.Render"
        };
        _renderThread.Start();
    }

    private void RenderLoop()
    {
        if (_d3dContext == null || _swapChain == null || _lastDesktopTex == null || _d2dContext == null)
            return;

        byte[] shapeScratch = new byte[65536];

        while (_running)
        {
            if (_duplication == null)
            {
                Thread.Sleep(50);
                TryRecreateDuplication();
                continue;
            }

            var res = _duplication.AcquireNextFrame(50, out var frameInfo, out var desktopRes);
            if (res.Code == unchecked((int)DXGI_ERROR_WAIT_TIMEOUT))
            {
                continue;
            }
            if (res.Code == unchecked((int)DXGI_ERROR_ACCESS_LOST))
            {
                desktopRes?.Dispose();
                TryRecreateDuplication();
                continue;
            }
            if (res.Failure)
            {
                desktopRes?.Dispose();
                Thread.Sleep(16);
                continue;
            }

            try
            {
                if (frameInfo.AccumulatedFrames > 0 && desktopRes != null)
                {
                    using var desktopTex = desktopRes.QueryInterface<ID3D11Texture2D>();
                    _d3dContext.CopyResource(_lastDesktopTex, desktopTex);
                }

                if (frameInfo.LastMouseUpdateTime != 0)
                {
                    _cursor.PointerVisible = frameInfo.PointerPosition.Visible;
                    _cursor.PointerX = frameInfo.PointerPosition.Position.X;
                    _cursor.PointerY = frameInfo.PointerPosition.Position.Y;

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
                                    _cursorBitmap?.Dispose();
                                    _cursorBitmap = CreateD2DCursorBitmap(_d2dContext, _cursor);
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                desktopRes?.Dispose();
                try { _duplication.ReleaseFrame(); } catch { }
            }

            using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _d3dContext.CopyResource(backBuffer, _lastDesktopTex);

            if (_cursor.PointerVisible && _cursorBitmap != null)
            {
                using var surface = backBuffer.QueryInterface<IDXGISurface>();
                using var targetBmp = _d2dContext.CreateBitmapFromDxgiSurface(
                    surface,
                    new BitmapProperties1(
                        new PixelFormat(Format.B8G8R8A8_UNorm, DCommonAlphaMode.Ignore),
                        96f, 96f,
                        BitmapOptions.Target | BitmapOptions.CannotDraw));

                float dx = _cursor.PointerX - _cursor.HotSpotX;
                float dy = _cursor.PointerY - _cursor.HotSpotY;
                var destRect = new Vortice.Mathematics.Rect(dx, dy, _cursor.Width, _cursor.Height);
                var srcRect = new Vortice.Mathematics.Rect(0, 0, _cursor.Width, _cursor.Height);

                _d2dContext.Target = targetBmp;
                _d2dContext.BeginDraw();
                _d2dContext.DrawBitmap(_cursorBitmap, destRect, 1.0f, BitmapInterpolationMode.NearestNeighbor, srcRect);
                _d2dContext.EndDraw();
                _d2dContext.Target = null;
            }

            _swapChain.Present(1, PresentFlags.None);
            Interlocked.Increment(ref _frameCounter);
        }
    }

    private void TryRecreateDuplication()
    {
        try
        {
            _duplication?.Dispose();
            _duplication = null;
            if (_vddOutput1 != null && _d3dDevice != null && _running)
                _duplication = _vddOutput1.DuplicateOutput(_d3dDevice);
        }
        catch
        {
            Thread.Sleep(50);
        }
    }

    private void StartTelemetryCsvLogger()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_csvPath)!);
        File.WriteAllText(_csvPath, "Timestamp,ElapsedSec,MirrorFps,IntelDwm3D,IntelTotal3D,RtxDwm3D,RtxTotal3D,NvPstate,NvWatts,NvTempC" + Environment.NewLine);

        var dxgi = new DxgiService();
        var nvml = new NvmlReader();
        var telemetry = new GpuTelemetryService(dxgi, nvml);
        telemetry.Prime();
        var sw = Stopwatch.StartNew();

        _telemetryTimer = new System.Threading.Timer(_ =>
        {
            if (!_running)
            {
                telemetry.Dispose();
                nvml.Dispose();
                return;
            }
            try
            {
                int fps = Interlocked.Exchange(ref _frameCounter, 0);
                var s = telemetry.Sample();
                string line = $"{DateTime.Now:yyyy-MM-ddTHH:mm:ss},{sw.Elapsed.TotalSeconds:0.0},{fps},{s.IgpuDwm3D:0.0},{s.IgpuTotal3D:0.0},{s.DgpuDwm3D:0.0},{s.DgpuTotal3D:0.0},{s.NvPstate},{s.NvPowerWatts:0.0},{s.NvTempCelsius}{Environment.NewLine}";
                File.AppendAllText(_csvPath, line);
            }
            catch { }
        }, null, 1000, 1000);
    }

    private void MovePanelWindowsToGhost(MonitorRect ghostBounds, MonitorRect panelBounds)
    {
        uint ownPid = (uint)Environment.ProcessId;
        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd)) return true;
            if (Win32Native.IsWindowCloaked(hwnd)) return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == ownPid || pid == 0) return true;

            long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
            if ((style & Win32Native.WS_CHILD) != 0) return true;
            long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Win32Native.WS_EX_TOOLWINDOW) != 0) return true;

            string cls = Win32Native.GetClassName(hwnd);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW") return true;

            if (!Win32Native.GetWindowRect(hwnd, out var wr)) return true;
            var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
            if (rect.Width < 80 || rect.Height < 60) return true;
            if (!panelBounds.Contains(rect.CenterX, rect.CenterY)) return true;

            _movedWindows[hwnd] = wr;
            int relX = wr.Left - panelBounds.Left;
            int relY = wr.Top - panelBounds.Top;
            int nx = Math.Clamp(ghostBounds.Left + relX, ghostBounds.Left, Math.Max(ghostBounds.Left, ghostBounds.Right - rect.Width));
            int ny = Math.Clamp(ghostBounds.Top + relY, ghostBounds.Top, Math.Max(ghostBounds.Top, ghostBounds.Bottom - rect.Height));

            Win32Native.SetWindowPos(
                hwnd, IntPtr.Zero, nx, ny, 0, 0,
                Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);
            return true;
        }, IntPtr.Zero);
    }

    private void RestoreMovedWindows()
    {
        foreach (var (hwnd, wr) in _movedWindows)
        {
            if (!Win32Native.IsWindow(hwnd)) continue;
            Win32Native.SetWindowPos(
                hwnd, IntPtr.Zero, wr.Left, wr.Top, 0, 0,
                Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);
        }
        _movedWindows.Clear();
    }

    private static unsafe ID2D1Bitmap1 CreateD2DCursorBitmap(ID2D1DeviceContext ctx, CursorCompositor cursor)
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

    private void StopAndClose()
    {
        _running = false;
        if (_viewport != null && !_viewport.IsDisposed)
        {
            if (_viewport.InvokeRequired)
                _viewport.BeginInvoke(() => _viewport.Close());
            else
                _viewport.Close();
        }
    }

    public void Dispose()
    {
        _running = false;
        _renderThread?.Join(1000);
        _telemetryTimer?.Dispose();
        _mouseRouter?.Dispose();
        RestoreMovedWindows();

        _cursorBitmap?.Dispose();
        _lastDesktopTex?.Dispose();
        _duplication?.Dispose();
        _swapChain?.Dispose();
        _d2dContext?.Dispose();
        _d2dDevice?.Dispose();
        _d2dFactory?.Dispose();
        _d3dContext?.Dispose();
        _d3dDevice?.Dispose();
        _vddOutput1?.Dispose();
        _rtxAdapter?.Dispose();
        _factory?.Dispose();
        _viewport?.Dispose();
    }
}
