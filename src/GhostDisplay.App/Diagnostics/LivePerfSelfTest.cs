using System.Diagnostics;
using System.IO;
using System.Text.Json;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using GhostDisplay.Core.Services;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D3D11 = Vortice.Direct3D11;
using DXGI = Vortice.DXGI;
using WF = System.Windows.Forms;

namespace GhostDisplay.App.Diagnostics;

internal static class LivePerfSelfTest
{
    private const uint DXGI_MWA_NO_WINDOW_CHANGES = 1u << 0;
    private const uint DXGI_MWA_NO_ALT_ENTER = 1u << 1;

    private sealed class Options
    {
        public string Mode { get; set; } = "auto";
        public bool ReloadVdd { get; set; }
        public bool RebindVdd { get; set; }
        public bool SplitVdd { get; set; }
        public int DurationMs { get; set; } = 4500;
        public string? OutPath { get; set; }
    }

    public static int Run(string[] args)
    {
        var opt = ParseArgs(args);
        using var testMutex = new Mutex(false, @"Local\GhostDisplay_LivePerfTest_Mutex");
        bool hasMutex = false;
        try
        {
            hasMutex = testMutex.WaitOne(30_000);
        }
        catch (AbandonedMutexException)
        {
            hasMutex = true;
        }
        if (!hasMutex)
        {
            WriteOutput(opt.OutPath, new { Success = false, Error = "Timed out waiting for concurrent live perf test to complete." });
            return 3;
        }

        try
        {
            return RunCore(opt);
        }
        finally
        {
            try { testMutex.ReleaseMutex(); } catch { }
        }
    }

    private static int RunCore(Options opt)
    {
        var store = new SettingsStore();
        AppLogger.Initialize(store.AppDataFolder);
        var settings = store.LoadSettings();

        var dxgi = new DxgiService();
        using var nvml = new NvmlReader();
        using var telemetry = new GpuTelemetryService(dxgi, nvml);
        var vdd = new VddDriverService(dxgi);
        var topology = new DisplayTopologyService(store, dxgi);
        var wallpaperBridge = new WallpaperEngineBridgeService(store);
        var mirror = new MirrorDisplayService();
        var watchdog = new WatchdogLauncher(store);

        var initialTopo = topology.InspectTopology();
        if (initialTopo.VddActive || initialTopo.HasVirtualCloneProxy)
        {
            var blocked = new
            {
                Success = false,
                Error = "GhostDisplay virtual display or clone proxy is already active; refusing to hijack active session.",
                InitialTopology = initialTopo
            };
            WriteOutput(opt.OutPath, blocked);
            Console.Error.WriteLine(blocked.Error);
            return 2;
        }

        var dgpu = dxgi.IdentifyHybridGpus().Dgpu;
        string dgpuName = dgpu?.Description ?? "";
        VddAdapterManager.EnsureWudfHostHighPerfGpuPreference();
        VddDriverService.TryWriteAdapterTxt(dgpuName);

        bool isDualIsolatedMode = string.Equals(opt.Mode, "dual-isolated", StringComparison.OrdinalIgnoreCase);
        bool mirrorAll = !string.Equals(opt.Mode, "single", StringComparison.OrdinalIgnoreCase) &&
                         (isDualIsolatedMode ||
                          string.Equals(opt.Mode, "dual-unified", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(opt.Mode, "dual-native", StringComparison.OrdinalIgnoreCase) ||
                          settings.MirrorAllIgpuDisplays);

        bool? unifyOverride = (string.Equals(opt.Mode, "dual-native", StringComparison.OrdinalIgnoreCase) || isDualIsolatedMode)
            ? false
            : (string.Equals(opt.Mode, "dual-unified", StringComparison.OrdinalIgnoreCase) ? true : null);

        var targets = DisplayLayoutCalculator.SelectMonitorsToMirror(initialTopo.PhysicalSnapshots, mirrorAll);
        int reqCount = Math.Max(1, targets.Count);

        bool wantSplit = (opt.SplitVdd || isDualIsolatedMode) && reqCount > 1;
        bool splitAttempted = false;
        bool splitOk = false;
        string splitMsg = "";
        bool rebindAttempted = false;
        bool rebindOk = false;
        string rebindMsg = "";
        bool reloadOk = false;

        if (wantSplit && VddAdapterManager.InspectMttAdapters().InstanceCount < reqCount)
        {
            splitAttempted = true;
            (splitOk, splitMsg) = vdd.LaunchElevatedAdapterSplit(Math.Max(2, reqCount));
            if (splitOk)
            {
                var waitSplit = Stopwatch.StartNew();
                while (waitSplit.ElapsedMilliseconds < 6000)
                {
                    Thread.Sleep(250);
                    var poll = topology.InspectTopology();
                    int distinct = poll.VddMonitors.Select(v => (v.SourceAdapterLow, v.SourceAdapterHigh)).Distinct().Count();
                    if (poll.AvailableVddCount >= reqCount && distinct >= reqCount)
                    {
                        Thread.Sleep(400);
                        break;
                    }
                }
            }
        }
        else if (Win32Native.IsCurrentProcessElevated())
        {
            vdd.EnsureConfiguredForMonitorsAndReload(targets, reqCount, dgpuName);
        }

        if (opt.RebindVdd && !splitAttempted)
        {
            rebindAttempted = true;
            if (Win32Native.IsCurrentProcessElevated())
                (rebindOk, rebindMsg) = VddAdapterManager.RestartAllMttAdaptersElevated(dgpuName);
            else
                (rebindOk, rebindMsg) = vdd.RebindAdaptersToDgpu(dgpuName);
            WaitForAvailableVdd(topology, reqCount, 5000);
        }
        else if (opt.ReloadVdd && !splitAttempted)
        {
            reloadOk = VddDriverService.SendReloadCommand();
            WaitForAvailableVdd(topology, reqCount, 5000);
        }

        telemetry.Prime();
        Thread.Sleep(250);

        DisplaySnapshot? activeSnap = null;
        var intervals = new List<double>(1024);
        object intervalLock = new();
        long startStamp = 0;

        mirror.FrameIntervalRecorded += dt =>
        {
            long elapsedMs = startStamp > 0
                ? (Stopwatch.GetTimestamp() - startStamp) * 1000L / Stopwatch.Frequency
                : 0;
            if (startStamp == 0 || elapsedMs < 200)
                return;
            lock (intervalLock)
            {
                intervals.Add(dt);
            }
        };

        var stimulusCts = new CancellationTokenSource();
        Thread? stimulusThread = null;
        System.Threading.Timer? deadman = null;
        var ticks = new List<object>();

        try
        {
            watchdog.StartForActiveSession();
            deadman = new System.Threading.Timer(_ =>
            {
                try
                {
                    AppLogger.Error("LivePerfTest", "Hard deadman timer fired; emergency reverting topology");
                    stimulusCts.Cancel();
                    mirror.Stop(restoreWindowsToPhysical: false);
                    topology.RestorePhysicalPrimary(activeSnap ?? store.LoadRestoreSnapshot(), detachVdd: true, out string _);
                    wallpaperBridge.RestoreParkedMonitors();
                    watchdog.SignalCleanRevert();
                }
                catch { }
            }, null, opt.DurationMs + 8000, Timeout.Infinite);

            var baseline = topology.InspectTopology();
            var baselinePhysicals = baseline.PhysicalSnapshots.ToList();
            var selectedTargets = DisplayLayoutCalculator.SelectMonitorsToMirror(baselinePhysicals, mirrorAll).ToList();

            var swAct = Stopwatch.StartNew();
            if (!topology.ActivateGhostMultiMirror(baselinePhysicals, selectedTargets, out activeSnap, out string actErr, unifyOverride))
            {
                var errRes = new { Success = false, Error = $"ActivateGhostMultiMirror failed: {actErr}" };
                WriteOutput(opt.OutPath, errRes);
                Console.Error.WriteLine(errRes.Error);
                return 1;
            }
            long activateMs = swAct.ElapsedMilliseconds;

            Thread.Sleep(150);
            var activeTopo = topology.InspectTopology();
            var parkedPaths = activeSnap?.MirrorPairs.Select(p => p.PhysicalDevicePath).Where(p => !string.IsNullOrWhiteSpace(p)).ToList()
                ?? new List<string>();
            var vddPaths = activeSnap?.MirrorPairs.Select(p => p.VddDevicePath).Where(p => !string.IsNullOrWhiteSpace(p)).ToList()
                ?? new List<string>();

            Task? wallpaperSuppressTask = parkedPaths.Count > 0
                ? Task.Run(() => wallpaperBridge.SuppressParkedMonitors(parkedPaths, vddPaths, mirrorPairs: null))
                : null;

            var swMirror = Stopwatch.StartNew();
            if (!mirror.Start(activeTopo, activeSnap?.MirrorPairs, enableGlassBridge: true))
            {
                var errRes = new { Success = false, Error = $"MirrorDisplayService.Start failed: {mirror.LastError}" };
                WriteOutput(opt.OutPath, errRes);
                Console.Error.WriteLine(errRes.Error);
                return 1;
            }
            long mirrorStartMs = swMirror.ElapsedMilliseconds;

            if (wallpaperSuppressTask != null)
            {
                try { wallpaperSuppressTask.Wait(3500); } catch { }
            }

            var stimulusBounds = activeTopo.VddBounds;
            var stimulusReady = new ManualResetEventSlim(false);
            string stimulusErr = "";
            int stimulusFrameCount = 0;
            stimulusThread = StartD3D11StimulusThread(
                stimulusBounds,
                stimulusCts.Token,
                stimulusReady,
                err => stimulusErr = err,
                () => Interlocked.Increment(ref stimulusFrameCount));
            stimulusReady.Wait(3000);
            stimulusReady.Dispose();

            // Let Wallpaper Engine (1000ms refresh cycle) and initial startup settle cleanly
            // before counting steady-state pacing intervals and stimulus FPS.
            Thread.Sleep(450);
            Interlocked.Exchange(ref stimulusFrameCount, 0);
            var stimulusSw = Stopwatch.StartNew();
            startStamp = Stopwatch.GetTimestamp();
            int steps = Math.Max(2, opt.DurationMs / 1000);
            for (int sec = 1; sec <= steps; sec++)
            {
                Thread.Sleep(1000);
                var tSample = telemetry.Sample();
                var chSamples = mirror.GetChannelPerfSnapshots();
                ticks.Add(new
                {
                    Second = sec,
                    IgpuDwm3D = Math.Round(tSample.IgpuDwm3D, 1),
                    IgpuTotal3D = Math.Round(tSample.IgpuTotal3D, 1),
                    DgpuDwm3D = Math.Round(tSample.DgpuDwm3D, 1),
                    DgpuTotal3D = Math.Round(tSample.DgpuTotal3D, 1),
                    Channels = chSamples
                });
            }

            stimulusCts.Cancel();
            stimulusThread.Join(1500);
            double stimulusFps = stimulusSw.Elapsed.TotalSeconds > 0.1
                ? Math.Round(Volatile.Read(ref stimulusFrameCount) / stimulusSw.Elapsed.TotalSeconds, 1)
                : 0.0;

            List<double> snapshotIntervals;
            lock (intervalLock)
            {
                snapshotIntervals = intervals.ToList();
            }

            var metrics = PerformanceComparisonMath.ComputeFramePacingMetrics(snapshotIntervals);
            double baselineFt = metrics.AvgFrameTimeMs > 0 ? metrics.AvgFrameTimeMs : 6.94;
            int stutterCount = 0;
            foreach (double dt in snapshotIntervals)
            {
                if (PerformanceComparisonMath.IsStutterFrame(dt, baselineFt))
                    stutterCount++;
            }

            var finalChannels = mirror.GetChannelPerfSnapshots();
            var drvStatus = vdd.GetStatus(activeTopo, mirrorAll);
            var wudfProcs = Process.GetProcessesByName("WUDFHost")
                .Select(p =>
                {
                    try
                    {
                        return new
                        {
                            p.Id,
                            StartTime = p.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                            WorkingSetMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 2),
                            PrivateMb = Math.Round(p.PrivateMemorySize64 / (1024.0 * 1024.0), 2)
                        };
                    }
                    catch
                    {
                        return new { Id = p.Id, StartTime = "", WorkingSetMb = 0.0, PrivateMb = 0.0 };
                    }
                    finally
                    {
                        p.Dispose();
                    }
                })
                .ToList();

            mirror.Stop(restoreWindowsToPhysical: true);
            wallpaperBridge.RestoreParkedMonitors();

            bool reverted = topology.RestorePhysicalPrimary(activeSnap, detachVdd: true, out string revErr);
            Thread.Sleep(200);
            var postTopo = topology.InspectTopology();
            watchdog.SignalCleanRevert();

            var report = new
            {
                Success = reverted && !postTopo.VddActive,
                Mode = opt.Mode,
                MirrorAll = mirrorAll,
                UnifyOverride = unifyOverride,
                Elevated = Win32Native.IsCurrentProcessElevated(),
                SplitAttempted = splitAttempted,
                SplitOk = splitOk,
                SplitMessage = splitMsg,
                RebindAttempted = rebindAttempted,
                RebindOk = rebindOk,
                RebindMessage = rebindMsg,
                ReloadOk = reloadOk,
                ActivateMs = activateMs,
                MirrorStartMs = mirrorStartMs,
                StimulusFps = stimulusFps,
                StimulusError = stimulusErr,
                RestoreError = revErr,
                PostRestoreVddActive = postTopo.VddActive,
                IntervalCount = snapshotIntervals.Count,
                Metrics = metrics,
                StutterCount = stutterCount,
                DriverStatus = drvStatus,
                WudfHostProcesses = wudfProcs,
                FinalChannels = finalChannels,
                PerSecondSamples = ticks
            };

            WriteOutput(opt.OutPath, report);
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return report.Success ? 0 : 1;
        }
        finally
        {
            try { deadman?.Dispose(); } catch { }
            try
            {
                stimulusCts.Cancel();
                stimulusThread?.Join(1000);
            }
            catch { }
            stimulusCts.Dispose();
            try { mirror.Stop(restoreWindowsToPhysical: false); } catch { }
            try
            {
                var check = topology.InspectTopology();
                if (check.VddActive || check.HasVirtualCloneProxy)
                {
                    topology.RestorePhysicalPrimary(activeSnap ?? store.LoadRestoreSnapshot(), detachVdd: true, out string _);
                }
            }
            catch { }
            try { wallpaperBridge.RestoreParkedMonitors(); } catch { }
            try { watchdog.SignalCleanRevert(); } catch { }
            mirror.Dispose();
            watchdog.Dispose();
        }
    }

    private static Options ParseArgs(string[] args)
    {
        var opt = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                opt.Mode = args[++i];
            else if (string.Equals(a, "--reload-vdd", StringComparison.OrdinalIgnoreCase))
                opt.ReloadVdd = true;
            else if (string.Equals(a, "--rebind-vdd", StringComparison.OrdinalIgnoreCase))
                opt.RebindVdd = true;
            else if (string.Equals(a, "--split-vdd", StringComparison.OrdinalIgnoreCase))
                opt.SplitVdd = true;
            else if (string.Equals(a, "--duration-ms", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < args.Length &&
                     int.TryParse(args[++i], out int dur))
                opt.DurationMs = Math.Clamp(dur, 2000, 10_000);
            else if (string.Equals(a, "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                opt.OutPath = args[++i];
        }
        return opt;
    }

    private static void WaitForAvailableVdd(DisplayTopologyService topology, int requiredCount, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(250);
            var t = topology.InspectTopology();
            if (t.AvailableVddCount >= requiredCount)
            {
                Thread.Sleep(250);
                return;
            }
        }
    }

    private static void WriteOutput(string? path, object payload)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static Thread StartD3D11StimulusThread(
        MonitorRect vddBounds,
        CancellationToken ct,
        ManualResetEventSlim ready,
        Action<string> onError,
        Action? onFramePresented = null)
    {
        var th = new Thread(() =>
        {
            WF.Form? form = null;
            IDXGIFactory2? factory = null;
            IDXGIAdapter1? dgpuAdapter = null;
            ID3D11Device? dev = null;
            ID3D11DeviceContext? ctx = null;
            IDXGISwapChain1? sc = null;
            ID3D11Texture2D? backBuffer = null;
            ID3D11RenderTargetView? rtv = null;

            try
            {
                int baseX = vddBounds.Left + Math.Max(40, Math.Min(120, vddBounds.Width / 8));
                int baseY = vddBounds.Top + Math.Max(40, Math.Min(120, vddBounds.Height / 8));
                int winW = Math.Clamp(720, 320, Math.Max(320, vddBounds.Width - 160));
                int winH = Math.Clamp(420, 200, Math.Max(200, vddBounds.Height - 160));

                form = new WF.Form
                {
                    FormBorderStyle = WF.FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = WF.FormStartPosition.Manual,
                    Location = new System.Drawing.Point(baseX, baseY),
                    Size = new System.Drawing.Size(winW, winH),
                    TopMost = true
                };
                form.CreateControl();
                IntPtr hwnd = form.Handle;
                Win32Native.SetWindowPos(
                    hwnd,
                    Win32Native.HWND_TOPMOST,
                    baseX,
                    baseY,
                    winW,
                    winH,
                    Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW);

                factory = DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory2>();
                long bestVram = -1;
                for (uint i = 0; factory.EnumAdapters1(i, out var a).Success; i++)
                {
                    var d = a.Description1;
                    bool sw = (d.Flags & AdapterFlags.Software) != 0 || d.VendorId == 0x1414;
                    long vram = (long)((ulong)d.DedicatedVideoMemory);
                    if (!sw && (dgpuAdapter == null || vram > bestVram))
                    {
                        dgpuAdapter?.Dispose();
                        dgpuAdapter = a;
                        bestVram = vram;
                    }
                    else
                    {
                        a.Dispose();
                    }
                }

                D3D11.D3D11.D3D11CreateDevice(
                    dgpuAdapter,
                    dgpuAdapter != null ? DriverType.Unknown : DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    null!,
                    out dev,
                    out _,
                    out ctx).CheckError();

                sc = factory.CreateSwapChainForHwnd(dev, hwnd, new SwapChainDescription1
                {
                    Width = (uint)winW,
                    Height = (uint)winH,
                    Format = Format.B8G8R8A8_UNorm,
                    BufferCount = 2,
                    BufferUsage = Usage.RenderTargetOutput,
                    SampleDescription = new SampleDescription(1, 0),
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipDiscard,
                    AlphaMode = AlphaMode.Ignore
                });
                factory.MakeWindowAssociation(hwnd, (DXGI.WindowAssociationFlags)(DXGI_MWA_NO_WINDOW_CHANGES | DXGI_MWA_NO_ALT_ENTER));

                backBuffer = sc.GetBuffer<ID3D11Texture2D>(0);
                rtv = dev.CreateRenderTargetView(backBuffer);

                ready.Set();

                int frame = 0;
                long lastMoveMs = 0;
                long lastWinMoveMs = 0;
                while (!ct.IsCancellationRequested)
                {
                    if ((frame & 15) == 0)
                        WF.Application.DoEvents();
                    float t = (frame % 288) / 288.0f;
                    float r = 0.25f + 0.65f * MathF.Abs(MathF.Sin(t * MathF.PI));
                    float g = 0.25f + 0.65f * MathF.Abs(MathF.Sin((t + 0.33f) * MathF.PI));
                    float b = 0.25f + 0.65f * MathF.Abs(MathF.Sin((t + 0.66f) * MathF.PI));
                    ctx.ClearRenderTargetView(rtv, new Color4(r, g, b, 1.0f));
                    sc.Present(1, PresentFlags.None);
                    frame++;
                    onFramePresented?.Invoke();

                    long nowMs = Environment.TickCount64;
                    if (nowMs - lastMoveMs >= 16)
                    {
                        lastMoveMs = nowMs;
                        int dx = (frame % 48) - 24;
                        if (nowMs - lastWinMoveMs >= 250)
                        {
                            lastWinMoveMs = nowMs;
                            Win32Native.SetWindowPos(
                                hwnd,
                                IntPtr.Zero,
                                baseX + dx,
                                baseY + ((frame / 2) % 12),
                                0,
                                0,
                                Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
                        }
                        Win32Native.SetCursorPos(
                            vddBounds.Left + Math.Max(40, vddBounds.Width / 3) + dx * 2,
                            vddBounds.Top + Math.Max(40, vddBounds.Height / 3));
                    }
                }
            }
            catch (Exception ex)
            {
                onError(ex.ToString());
                ready.Set();
            }
            finally
            {
                try { rtv?.Dispose(); } catch { }
                try { backBuffer?.Dispose(); } catch { }
                try { sc?.Dispose(); } catch { }
                try { ctx?.Dispose(); } catch { }
                try { dev?.Dispose(); } catch { }
                try { dgpuAdapter?.Dispose(); } catch { }
                try { factory?.Dispose(); } catch { }
                try { form?.Close(); form?.Dispose(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "GhostDisplay.LivePerfStimulus"
        };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        return th;
    }
}
