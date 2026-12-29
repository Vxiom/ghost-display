using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using GhostDisplay.App.Orchestration;
using GhostDisplay.App.Services;
using GhostDisplay.App.Views;
using GhostDisplay.Core.Native;
using GhostDisplay.Core.Services;

namespace GhostDisplay.App;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\GhostDisplay_SingleInstance_Mutex";
    private const string ActivateMsgName = "GhostDisplay_ActivateWindow_Msg";
    private const string UpgradeHandoffMsgName = "GhostDisplay_UpgradeHandoff_Msg";

    private Mutex? _instanceMutex;
    private GhostOrchestrator? _orchestrator;
    private TrayIconService? _tray;
    private MainWindow? _mainWindow;

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--diagnose", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            int code = RunDiagnose();
            Shutdown(code);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--live-perf-test", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            int code = Diagnostics.LivePerfSelfTest.Run(e.Args);
            Shutdown(code);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--smoke-ui", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            RunSmokeUi();
            return;
        }

        if (TryHandleElevatedAdapterCommand(e.Args, out int elevatedExitCode))
        {
            Shutdown(elevatedExitCode);
            return;
        }

        if (TryForwardStaleVerifyLaunch(e.Args))
        {
            Shutdown(0);
            return;
        }

        uint activateMsg = Win32Native.RegisterWindowMessageW(ActivateMsgName);
        uint upgradeMsg = Win32Native.RegisterWindowMessageW(UpgradeHandoffMsgName);
        bool replaceRequested = e.Args.Any(a => string.Equals(a, "--replace", StringComparison.OrdinalIgnoreCase));
        bool waitHandoff = e.Args.Any(a => string.Equals(a, "--elevate-wait", StringComparison.OrdinalIgnoreCase));
        bool createdNew = false;
        bool upgradeBroadcasted = false;
        int maxAttempts = waitHandoff ? 20 : 16;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            _instanceMutex?.Dispose();
            _instanceMutex = new Mutex(true, MutexName, out createdNew);
            if (createdNew)
                break;

            if (attempt == 0 && !waitHandoff)
            {
                bool shouldHandoff = replaceRequested || HasOlderRunningGhostDisplayInstance();
                if (!shouldHandoff || upgradeMsg == 0)
                    break;

                Win32Native.PostMessageW(Win32Native.HWND_BROADCAST, upgradeMsg, IntPtr.Zero, IntPtr.Zero);
                upgradeBroadcasted = true;
            }

            if (waitHandoff || upgradeBroadcasted)
                Thread.Sleep(150);
            else
                break;
        }
        if (!createdNew)
        {
            if (activateMsg != 0)
                Win32Native.PostMessageW(Win32Native.HWND_BROADCAST, activateMsg, IntPtr.Zero, IntPtr.Zero);
            Shutdown(0);
            return;
        }

        var swStartup = Stopwatch.StartNew();
        var swPhase = Stopwatch.StartNew();

        var appStore = new SettingsStore();
        AppLogger.Initialize(appStore.AppDataFolder);
        string exePath = Environment.ProcessPath ?? "unknown";
        DateTime builtAt = File.Exists(exePath) ? File.GetLastWriteTime(exePath) : DateTime.MinValue;
        AppLogger.Info("App", $"Starting GhostDisplay exe='{exePath}' built={builtAt:yyyy-MM-dd HH:mm:ss} elevated={Win32Native.IsCurrentProcessElevated()} args=[{string.Join(" ", e.Args)}]");

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("UnhandledException", args.ExceptionObject as Exception);
            _orchestrator?.ShutdownCleanly();
            _tray?.Dispose();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            _orchestrator?.ShutdownCleanly();
            _tray?.Dispose();
            args.Handled = false;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        _orchestrator = new GhostOrchestrator();
        _orchestrator.Initialize();
        long initMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();

        _tray = new TrayIconService();
        _mainWindow = new MainWindow(
            _orchestrator,
            activateMsg,
            upgradeMsg,
            () => Dispatcher.BeginInvoke(ExitApplicationCleanly));
        _mainWindow.SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(_mainWindow).Handle;
            _orchestrator?.SetMainWindowHandle(hwnd);
        };

        _orchestrator.StateChanged += () =>
        {
            Dispatcher.BeginInvoke(() => _tray?.UpdateState(_orchestrator.State, _orchestrator.StatusSubtitle));
        };
        _orchestrator.NotificationRequested += (title, message, isWarning) =>
        {
            Dispatcher.BeginInvoke(() => _tray?.ShowNotification(title, message, isWarning));
        };
        _orchestrator.RestartAsAdminRequested += () =>
        {
            Dispatcher.BeginInvoke(ExitApplicationCleanly);
        };

        _tray.OpenRequested += () => Dispatcher.BeginInvoke(() => _mainWindow.RestoreFromTray());
        _tray.ToggleRequested += () => _ = _orchestrator.ToggleGhostModeAsync();
        _tray.ReclaimRamRequested += () => _ = _orchestrator.ReclaimMemoryNowAsync(deepStandby: false);
        _tray.SafeLockRequested += () => _ = _orchestrator.SafeLockWorkstationAsync();
        _tray.EmergencyRevertRequested += () => _ = _orchestrator.EmergencyRevertAsync();
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplicationCleanly);

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (startMinimized)
        {
            // Force HWND creation so hotkeys & single-instance message work while hidden
            var helper = new System.Windows.Interop.WindowInteropHelper(_mainWindow);
            IntPtr hwnd = helper.EnsureHandle();
            _orchestrator.SetMainWindowHandle(hwnd);
            _orchestrator.SetWindowVisibility(false);
        }
        else
        {
            _mainWindow.Show();
        }
        long uiMs = swPhase.ElapsedMilliseconds;
        AppLogger.Info("Timing", $"AppStartup windowShown={swStartup.ElapsedMilliseconds}ms (init={initMs}ms, ui={uiMs}ms)");
    }

    private static bool HasOlderRunningGhostDisplayInstance()
    {
        try
        {
            string? selfPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(selfPath) || !File.Exists(selfPath))
                return false;

            DateTime selfWriteUtc = File.GetLastWriteTimeUtc(selfPath);
            int selfPid = Environment.ProcessId;
            foreach (var proc in Process.GetProcessesByName("GhostDisplay.App"))
            {
                using (proc)
                {
                    if (proc.Id == selfPid)
                        continue;

                    try
                    {
                        string? otherPath = proc.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(otherPath) && File.Exists(otherPath))
                        {
                            if (File.GetLastWriteTimeUtc(otherPath) < selfWriteUtc.AddSeconds(-2))
                                return true;
                        }
                        else if (proc.StartTime.ToUniversalTime() < selfWriteUtc.AddSeconds(-2))
                        {
                            return true;
                        }
                    }
                    catch
                    {
                        try
                        {
                            if (proc.StartTime.ToUniversalTime() < selfWriteUtc.AddSeconds(-2))
                                return true;
                        }
                        catch { }
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool TryHandleElevatedAdapterCommand(string[] args, out int exitCode)
    {
        exitCode = 0;
        bool split = false;
        bool unsplit = false;
        bool rebind = false;
        int targetCount = 2;
        string? resultFile = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--split-vdd", StringComparison.OrdinalIgnoreCase))
            {
                split = true;
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out int parsed))
                    targetCount = parsed;
            }
            else if (string.Equals(arg, "--unsplit-vdd", StringComparison.OrdinalIgnoreCase))
            {
                unsplit = true;
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedUnsplit))
                    targetCount = parsedUnsplit;
            }
            else if (string.Equals(arg, "--rebind-vdd", StringComparison.OrdinalIgnoreCase))
            {
                rebind = true;
            }
            else if (string.Equals(arg, "--result-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                resultFile = args[i + 1];
            }
        }

        if (!split && !unsplit && !rebind)
            return false;

        if (!Win32Native.IsCurrentProcessElevated())
        {
            if (!string.IsNullOrWhiteSpace(resultFile))
            {
                try { File.WriteAllText(resultFile, "Administrator privileges are required.", System.Text.Encoding.UTF8); } catch { }
            }
            exitCode = 1;
            return true;
        }

        string? dgpuName = new DxgiService().IdentifyHybridGpus().Dgpu?.Description;
        var (ok, msg) = split
            ? VddAdapterManager.SplitIntoIsolatedInstancesElevated(targetCount, dgpuName)
            : (rebind
                ? VddAdapterManager.RestartAllMttAdaptersElevated(dgpuName)
                : VddAdapterManager.RemoveExtraInstancesElevated(targetCount, dgpuName));

        if (!string.IsNullOrWhiteSpace(resultFile))
        {
            try { File.WriteAllText(resultFile, msg, System.Text.Encoding.UTF8); } catch { }
        }

        exitCode = ok ? 0 : 1;
        return true;
    }

    private static bool TryForwardStaleVerifyLaunch(string[] args)
    {
        try
        {
            string? selfPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(selfPath) ||
                !selfPath.Contains(@"\bin\ReleaseVerify\", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string? selfDir = Path.GetDirectoryName(selfPath);
            if (string.IsNullOrEmpty(selfDir))
                return false;

            string canonical = Path.GetFullPath(Path.Combine(
                selfDir,
                "..",
                "Release",
                "net8.0-windows10.0.26100.0",
                "GhostDisplay.App.exe"));

            if (!File.Exists(canonical) ||
                string.Equals(canonical, selfPath, StringComparison.OrdinalIgnoreCase) ||
                File.GetLastWriteTimeUtc(canonical) <= File.GetLastWriteTimeUtc(selfPath).AddSeconds(5))
            {
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = canonical,
                UseShellExecute = false
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            return Process.Start(psi) != null;
        }
        catch
        {
            return false;
        }
    }

    private void ExitApplicationCleanly()
    {
        _orchestrator?.ShutdownCleanly();
        _tray?.Dispose();
        _mainWindow?.AllowCloseAndExit();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _orchestrator?.Dispose();
        _tray?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static int RunDiagnose()
    {
        try
        {
            var store = new SettingsStore();
            var settings = store.LoadSettings();
            var dxgi = new DxgiService();
            using var nvml = new NvmlReader();
            using var telemetry = new GpuTelemetryService(dxgi, nvml);
            var vdd = new VddDriverService(dxgi);
            var topology = new DisplayTopologyService(store, dxgi);

            telemetry.Prime();
            Thread.Sleep(450);
            var sample = telemetry.Sample();
            var topo = topology.InspectTopology();
            var driver = vdd.GetStatus(topo, settings.MirrorAllIgpuDisplays);
            var adapters = dxgi.EnumerateAdapters();
            string watchdogPath = Path.Combine(AppContext.BaseDirectory, "GhostDisplay.Watchdog.exe");

            var report = new
            {
                Timestamp = DateTime.Now,
                WatchdogPresent = File.Exists(watchdogPath),
                WatchdogPath = watchdogPath,
                Adapters = adapters,
                Topology = topo,
                Driver = driver,
                MirrorGraphicsInit = MirrorDisplayService.CheckMirrorGraphicsInit(),
                TelemetrySample = sample
            };

            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Diagnose failed: {ex}");
            return 1;
        }
    }

    private void RunSmokeUi()
    {
        try
        {
            var orchestrator = new GhostOrchestrator();
            orchestrator.Initialize(isSmokeTest: true);

            bool mainLoaded = false;
            bool confirmLoaded = false;
            bool exclLoaded = false;

            DispatcherUnhandledException += (_, args) =>
            {
                Console.Error.WriteLine($"SMOKE_UI_ERROR: {args.Exception}");
                args.Handled = true;
                Shutdown(1);
            };

            var main = new MainWindow(orchestrator, 0) { ShowInTaskbar = false };
            main.Loaded += (_, _) => mainLoaded = true;
            main.Show();

            var smokeBounds = !orchestrator.CurrentTopology.PhysicalPrimaryBounds.IsEmpty
                ? orchestrator.CurrentTopology.PhysicalPrimaryBounds
                : new Core.Models.MonitorRect(0, 0, 1920, 1080);
            var confirm = new ConfirmOverlayWindow(smokeBounds, "Acrylic", 0.32);
            confirm.Loaded += (_, _) => confirmLoaded = true;
            confirm.Show();

            var excl = new ExclusionsWindow(orchestrator.Settings.GameExclusions, "Acrylic", 0.32);
            excl.Loaded += (_, _) => exclLoaded = true;
            excl.Show();

            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(350)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                confirm.ForceCloseWithoutCallback();
                excl.Close();
                main.AllowCloseAndExit();
                orchestrator.Dispose();

                if (mainLoaded && confirmLoaded && exclLoaded)
                {
                    Console.WriteLine("SMOKE_UI_OK");
                    Shutdown(0);
                }
                else
                {
                    Console.Error.WriteLine($"SMOKE_UI_INCOMPLETE: main={mainLoaded} confirm={confirmLoaded} excl={exclLoaded}");
                    Shutdown(1);
                }
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SMOKE_UI_EXCEPTION: {ex}");
            Shutdown(1);
        }
    }

    private static void LogCrash(string source, Exception? ex)
    {
        AppLogger.Error("Crash", source, ex);
        try
        {
            var store = new SettingsStore();
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(store.AppDataFolder, "crash.log"), line);
        }
        catch { }
    }
}
