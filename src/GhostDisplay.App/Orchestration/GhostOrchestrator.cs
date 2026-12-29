using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using Stopwatch = System.Diagnostics.Stopwatch;
using GhostDisplay.App.Services;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using GhostDisplay.Core.Services;
using Microsoft.Win32;

namespace GhostDisplay.App.Orchestration;

public sealed class GhostOrchestrator : IDisposable
{
    private readonly SettingsStore _store;
    private readonly DxgiService _dxgi;
    private readonly NvmlReader _nvml;
    private readonly GpuTelemetryService _telemetry;
    private readonly VddDriverService _vdd;
    private readonly DisplayTopologyService _topology;
    private readonly WindowShepherdService _shepherd;
    private readonly MouseFenceService _mouseFence;
    private readonly PowerAndGameMonitorService _powerGame;
    private readonly GpuPreferenceService _gpuPrefs;
    private readonly MirrorDisplayService _mirror;
    private readonly WatchdogLauncher _watchdog;
    private readonly SystemBloatCleanerService _bloatCleaner;
    private readonly SystemBoostService _boost;
    private readonly WallpaperEngineBridgeService _wallpaperBridge;
    private readonly NotchPixelGlassService _notchGlass = new();
    private readonly PerformanceComparisonService _comparison = new();
    private readonly SemaphoreSlim _transitionLock = new(1, 1);
    private readonly object _perfLogLock = new();
    private readonly object _telemetryInitLock = new();
    private readonly object _notifyLock = new();
    private readonly object _pendingRestoreLock = new();
    private readonly Dictionary<string, long> _notificationCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly UiaGlassHoverHitTester _glassHitTester = new();
    private readonly string _perfLogPath;
    private readonly string _perfPrevLogPath;
    private long _lastEngageBoostMs;
    private long _lastWallpaperOcclusionCheckMs;
    private long _lastNotchOptimizeTick;

    private System.Threading.Timer? _telemetryTimer;
    private System.Threading.Timer? _pendingRestoreTimer;
    private DisplaySnapshot? _pendingRestoreSnapshot;
    private bool _pendingRestoreDetachVdd;
    private GhostState _pendingRestoreTargetState;
    private string _pendingRestoreReason = "";
    private int _pendingRestoreInFlight;
    private DisplaySnapshot? _activeSnapshot;
    private List<PhysicalMonitorSnapshot>? _fastLockBaselinePhysicals;
    private List<PhysicalMonitorSnapshot>? _fastLockTargetsToMirror;
    private bool _fastLockUsedMirror;
    private Task? _bgInitTask;
    private bool _pausedByBatteryFromActive;
    private bool _pausedByGameFromActive;
    private bool _pausedByLockOrSuspend;
    private bool _mirrorPausedForLock;
    private volatile bool _lockMirrorServiceReady;
    private volatile bool _lockMirrorServiceSyncedThisProcess;
    private volatile bool _wallpaperRelaunchSyncInFlight;
    private bool _isWindowVisible = true;
    private volatile bool _isCompareTabActive;
    private bool _disposed;
    private bool _rebindLoggedThisSession;
    private bool _hybridRebindAttemptedThisSession;
    private volatile bool _wudfNeedsReloadForConfig;
    private long _activatingSinceTick;
    private long _lastObsSceneScanMs;
    private bool _cachedObsHasParkedCapture;
    private int _obsFixInProgress;
    private IntPtr _mainWindowHwnd;
    private DateTime _ghostActivatedUtc = DateTime.MinValue;
    private int _sustainedDwmSpikeTicks;
    private int _sustainedPcieDegradedTicks;
    private readonly object _alertsLock = new();
    private readonly List<AppNotificationItem> _notifications = new();
    private readonly HashSet<string> _dismissedAlertIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _justRoutedAppsThisSession = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _restartedPreEngageAppsThisSession = new(StringComparer.OrdinalIgnoreCase);

    public string LogsFolderPath => _store.AppDataFolder;

    public AppSettings Settings { get; private set; }
    public GhostState State { get; private set; } = GhostState.Standby;
    public string StatusSubtitle { get; private set; } = "Ready · Physical primary";
    public TopologyInfo CurrentTopology { get; private set; } = new();
    public DriverStatus CurrentDriverStatus { get; private set; } = new();
    public GpuOffloadSummary CurrentOffloadSummary { get; private set; } = new(0, 0, 0, Array.Empty<string>(), false);
    public GpuTelemetrySnapshot LatestTelemetry { get; private set; } = new();
    public string LatestIgpuLeakSummary { get; private set; } = "No user apps leaking on iGPU";
    public PerformanceComparisonSnapshot LatestComparison { get; private set; } =
        new(ComparisonPhase.StandbyBefore, false, true, new(), new(), "");
    public SystemBoostSnapshot LatestBoostSnapshot { get; private set; } = new();
    public IReadOnlyList<AppNotificationItem> Notifications
    {
        get { lock (_alertsLock) return _notifications.ToList(); }
    }
    public int UnreadNotificationCount
    {
        get { lock (_alertsLock) return _notifications.Count(n => !n.IsRead); }
    }
    public int ActionableNotificationCount
    {
        get { lock (_alertsLock) return _notifications.Count(n => n.ActionKind != NotificationActionKind.None); }
    }
    public int RescuedWindowCount => _shepherd.RescuedCount;
    public int ShellFlyoutsRescuedCount => _shepherd.ShellFlyoutsRescuedCount;
    public int CurrentMirrorFps => _mirror.CurrentMirrorFps;
    public int ActiveMirrorCount => _mirror.ActiveChannelCount;
    public string MirrorFpsSummary => _mirror.MirrorFpsSummary;
    public int MirrorableIgpuCount => CurrentTopology.PhysicalSnapshots.Count(p => !p.IsDrivenByDgpu);
    public bool IsMirrorActive => _mirror.IsRunning;
    public string ActiveGameName => _powerGame.ActiveGameName;
    public ObservableCollection<ActivityEvent> ActivityFeed { get; } = new();

    public event Action? StateChanged;
    public event Action? TelemetryUpdated;
    public event Action? BoostUpdated;
    public event Action? NotificationsChanged;
    public event Action? ConfirmationRequested;
    public event Action? ConfirmationCancelled;
    public event Action<MonitorRect>? EnsureWindowOnPhysicalRequested;
    public event Action<string, string, bool>? NotificationRequested;
    public event Action? RestartAsAdminRequested;

    public bool IsProcessElevated => Win32Native.IsCurrentProcessElevated();

    public void SetMainWindowHandle(IntPtr hwnd) => _mainWindowHwnd = hwnd;

    private bool CheckSessionHealthForWatchdog()
    {
        long actTick = Interlocked.Read(ref _activatingSinceTick);
        if (actTick != 0 && Environment.TickCount64 - actTick > 9_500)
            return false;

        if (Win32Native.IsUserInputDesktopAccessible())
        {
            IntPtr hwnd = _mainWindowHwnd;
            if (hwnd != IntPtr.Zero && Win32Native.IsWindow(hwnd) && !Win32Native.IsWindowResponsive(hwnd, 1500))
                return false;
        }

        return true;
    }

    public GhostOrchestrator()
    {
        _store = new SettingsStore();
        AppLogger.Initialize(_store.AppDataFolder);
        Settings = _store.LoadSettings();
        EnforceAlwaysOnSettings(Settings);
        _dxgi = new DxgiService();
        _nvml = new NvmlReader();
        _telemetry = new GpuTelemetryService(_dxgi, _nvml);
        _vdd = new VddDriverService(_dxgi);
        _topology = new DisplayTopologyService(_store, _dxgi);
        _shepherd = new WindowShepherdService();
        _mouseFence = new MouseFenceService();
        _powerGame = new PowerAndGameMonitorService();
        _gpuPrefs = new GpuPreferenceService();
        _mirror = new MirrorDisplayService();
        _watchdog = new WatchdogLauncher(_store);
        _bloatCleaner = new SystemBloatCleanerService();
        _boost = new SystemBoostService(_store, _bloatCleaner);
        _wallpaperBridge = new WallpaperEngineBridgeService(_store);
        _perfLogPath = Path.Combine(_store.AppDataFolder, "mirror_perf.log");
        _perfPrevLogPath = Path.Combine(_store.AppDataFolder, "mirror_perf_prev.log");

        _watchdog.SetHealthCheck(CheckSessionHealthForWatchdog);

        _mirror.SetGlassHoverHitTester(_glassHitTester);
        _shepherd.WindowRescued += OnWindowRescued;
        _powerGame.BatteryStateChanged += OnBatteryStateChanged;
        _powerGame.GameStateChanged += OnGameStateChanged;
        _mirror.CaptureExcludedWindowDetected += OnCaptureExcludedWindowDetected;
        _mirror.GlassWindowBridged += OnGlassWindowBridged;
        _mirror.ScreenshotOverlayStateChanged += active => _boost.DeferAutoReclaimFor(active ? 15_000 : 8_000);
        _mirror.ElevatedWindowBlocked += title =>
        {
            if (!Win32Native.IsCurrentProcessElevated())
            {
                NotifyActionRequired(
                    "uipi-parked-window",
                    "Elevated window on hidden screen",
                    $"'{title}' runs as Administrator. Click Elevate in Boost to manage elevated windows automatically.",
                    isWarning: true);
            }
        };
        _boost.ActionRequiredNotified += (key, title, msg) => NotifyActionRequired(key, title, msg, isWarning: true);
        _boost.SnapshotUpdated += snap =>
        {
            LatestBoostSnapshot = snap;
            BoostUpdated?.Invoke();
        };
        _boost.AutoReclaimed += res =>
        {
            AddEvent("Freed memory automatically", res.Summary, highlight: false);
            RemoveNotificationById("rec-high-ram");
        };
        _boost.AutoServicesQuieted += res =>
        {
            if (res.ItemsChanged > 0)
            {
                AddEvent("Paused background services", res.Summary, highlight: false);
                RemoveNotificationById("rec-bloat");
            }
        };
    }

    public void Initialize(bool isSmokeTest = false)
    {
        var swSync = Stopwatch.StartNew();
        var swPhase = Stopwatch.StartNew();

        if (!isSmokeTest)
            RecoverUncleanShutdownIfNeeded();
        long recoverMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();

        _powerGame.UpdateGameExclusions(Settings.GameExclusions);
        _powerGame.Start();
        if (!isSmokeTest)
            RunOnUi(() => _boost.InstallForegroundHooksOnCurrentThread());
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        long powerGameMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();

        CurrentTopology = _topology.InspectTopology();
        if (CurrentTopology.VddIsPrimary && State == GhostState.Standby)
        {
            State = GhostState.Active;
            StatusSubtitle = BuildActiveSubtitle();
        }
        else
        {
            StatusSubtitle = BuildStandbySubtitle();
        }
        long topoMs = swPhase.ElapsedMilliseconds;

        _comparison.Start(startInGhostPhase: State is GhostState.Active or GhostState.Confirming);
        LatestComparison = _comparison.GetSnapshot(standbyMonitors: BuildStandbyMonitorPlaceholders());

        RaiseStateChanged();
        AppLogger.Info("Timing", $"Orchestrator.Initialize sync={swSync.ElapsedMilliseconds}ms (recover={recoverMs}ms, powerGame={powerGameMs}ms, topo={topoMs}ms)");

        _bgInitTask = Task.Run(() =>
        {
            if (_disposed) return;
            var swBg = Stopwatch.StartNew();
            var swBgPhase = Stopwatch.StartNew();

            var drv = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
            long drvMs = swBgPhase.ElapsedMilliseconds;
            swBgPhase.Restart();

            _gpuPrefs.SyncCurrentExePathIfPreviouslyOffloaded(_store);
            var (_, initNeedNotchRestart) = _gpuPrefs.SanitizeHybridCompositorOverrides(_store);
            if (initNeedNotchRestart)
            {
                NotifyActionRequired(
                    "notch-hybrid-restart",
                    "Cleaned cross-adapter NotchPixel override",
                    "Restart NotchPixel once to drop idle iGPU/dGPU usage.");
            }
            bool wudfPrefUpdated = VddAdapterManager.EnsureWudfHostHighPerfGpuPreference();
            bool adapterTxtUpdated = VddDriverService.TryWriteAdapterTxt(drv.TargetDgpuName);
            if ((wudfPrefUpdated || adapterTxtUpdated) && drv.IgpuBoundVddCount > 0)
                _wudfNeedsReloadForConfig = true;
            var offload = _gpuPrefs.GetSummary(_store);
            long offloadMs = swBgPhase.ElapsedMilliseconds;
            swBgPhase.Restart();

            _ = Task.Run(MirrorDisplayService.WarmUpResources);
            if (IsProcessElevated && !Settings.RevertDisplayOnLock && !_lockMirrorServiceSyncedThisProcess)
            {
                _ = Task.Run(() =>
                {
                    if (_disposed) return;
                    try
                    {
                        string watchdogExe = Path.Combine(AppContext.BaseDirectory, "GhostDisplay.Watchdog.exe");
                        bool ready = SecureDesktopMirrorService.EnsureServiceInstalledAndRunning(watchdogExe);
                        _lockMirrorServiceReady = ready;
                        if (ready)
                            _lockMirrorServiceSyncedThisProcess = true;
                    }
                    catch { }
                });
            }
            _telemetry.Prime();
            long primeMs = swBgPhase.ElapsedMilliseconds;

            if (_disposed) return;
            CurrentDriverStatus = drv;
            CurrentOffloadSummary = offload;
            UpdateStateFromDisplaySnapshot();

            StartTelemetryLoop();
            _boost.Start(Settings);
            LatestBoostSnapshot = _boost.LatestSnapshot;
            RaiseStateChanged();
            AppLogger.Info("Timing", $"Orchestrator.BgInit total={swBg.ElapsedMilliseconds}ms (driver={drvMs}ms, offload={offloadMs}ms, telemetryPrime={primeMs}ms)");
            AppLogger.Info("Orchestrator", $"Initialized state={State} style={Settings.GhostModeStyle} mirrorAll={Settings.MirrorAllIgpuDisplays} revertOnLock={Settings.RevertDisplayOnLock}");
            if (State == GhostState.Standby)
            {
                _ = Task.Run(() =>
                {
                    if (!_disposed)
                        _notchGlass.RestoreAfterGhostMode(out _);
                });
            }
        });
    }

    public void SetWindowVisibility(bool visible)
    {
        _isWindowVisible = visible;
        _telemetry.SetUiVisible(visible);
        UpdateTelemetryTimerCadence(immediate: visible);
        if (!visible && Settings.AutoTrimHiddenSelf && !_disposed)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(350).ConfigureAwait(false);
                if (!_disposed && !_isWindowVisible)
                    _boost.TrimOwnUiMemory();
            });
        }
    }

    public void SetActiveUiTab(string tabTag, bool windowVisible)
    {
        _isWindowVisible = windowVisible;
        _telemetry.SetUiVisible(windowVisible);
        bool isCompare = windowVisible && string.Equals(tabTag, "Compare", StringComparison.OrdinalIgnoreCase);
        bool isBoost = windowVisible && string.Equals(tabTag, "Boost", StringComparison.OrdinalIgnoreCase);
        bool compareChanged = _isCompareTabActive != isCompare;
        _isCompareTabActive = isCompare;
        _boost.SetUiTabActive(isBoost);

        if (isCompare && !_disposed)
        {
            string mirrorSummary = _mirror.IsRunning ? _mirror.MirrorFpsSummary : "";
            LatestComparison = _comparison.GetSnapshot(mirrorSummary, BuildStandbyMonitorPlaceholders());
        }
        if (compareChanged && !_disposed)
            UpdateTelemetryTimerCadence(immediate: isCompare);
    }

    public async Task<MemoryReclaimResult> ReclaimMemoryNowAsync(bool deepStandby)
    {
        var res = await Task.Run(() => _boost.ExecuteReclaim(deepStandby, isManual: true));
        AddEvent(deepStandby ? "Deep RAM reclaim" : "Smart RAM reclaim", res.Summary, highlight: res.ReclaimedMb >= 50);
        return res;
    }

    public Task<bool> TrimProcessAsync(int pid) =>
        Task.Run(() => _boost.TrimSingleProcess(pid));

    public Task<bool> ToggleProcessEcoAsync(int pid) =>
        Task.Run(() => _boost.ToggleProcessEcoQoS(pid));

    public Task<bool> ToggleProcessCryoAsync(int pid) =>
        Task.Run(() => _boost.ToggleProcessCryoFreeze(pid));

    public async Task<BloatCleanupResult> RemoveConflictingCleanersAsync()
    {
        var res = await Task.Run(() => _boost.RemoveConflictingCleaners());
        AddEvent("Cleaner hygiene", res.Summary, highlight: res.ItemsChanged > 0);
        return res;
    }

    public async Task<BloatCleanupResult> QuietBloatServicesAsync()
    {
        var res = await Task.Run(() => _boost.QuietBloatServices());
        AddEvent("Telemetry bloat quieted", res.Summary, highlight: res.ItemsChanged > 0);
        return res;
    }

    public async Task<BloatCleanupResult> RestoreBloatServicesAsync()
    {
        var res = await Task.Run(() => _boost.RestoreBloatServices());
        AddEvent("Telemetry services restored", res.Summary, highlight: false);
        return res;
    }

    public async Task<OsMemoryOptimizationResult> OptimizeOsMemoryAsync()
    {
        var res = await Task.Run(() => _boost.OptimizeOsMemory());
        AddEvent("OS Kernel & ZRAM optimization", res.Summary, highlight: res.ItemsChanged > 0);
        return res;
    }

    public async Task<OsMemoryOptimizationResult> RestoreOsMemoryAsync()
    {
        var res = await Task.Run(() => _boost.RestoreOsMemory());
        AddEvent("OS memory defaults restored", res.Summary, highlight: false);
        return res;
    }

    public Task RefreshBoostAuditAsync() =>
        Task.Run(() => _boost.RefreshAudit());

    public void ResetPerformanceComparison()
    {
        bool inGhost = _mirror.IsRunning || State is GhostState.Active or GhostState.Confirming;
        _comparison.Reset(inGhost);
        string mirrorSummary = _mirror.IsRunning ? _mirror.MirrorFpsSummary : "";
        LatestComparison = _comparison.GetSnapshot(mirrorSummary, BuildStandbyMonitorPlaceholders());
        TelemetryUpdated?.Invoke();
    }

    public string BuildPerformanceComparisonReport() =>
        PerformanceComparisonService.BuildTextReport(
            LatestComparison,
            DxgiService.FormatShortGpuName(LatestTelemetry.IgpuName),
            DxgiService.FormatShortGpuName(LatestTelemetry.DgpuName));

    private int GetTelemetryPeriodMs()
    {
        if (_isCompareTabActive && _isWindowVisible)
            return 1000;
        if (_isWindowVisible)
            return 2000;
        return (_mirror.IsRunning || State is GhostState.Active or GhostState.Confirming)
            ? 4000
            : 5000;
    }

    private void UpdateTelemetryTimerCadence(bool immediate)
    {
        lock (_telemetryInitLock)
        {
            if (_telemetryTimer != null && !_disposed)
            {
                int periodMs = GetTelemetryPeriodMs();
                _telemetryTimer.Change(immediate ? 200 : periodMs, periodMs);
            }
        }
    }

    public void RefreshEnvironmentState()
    {
        CurrentTopology = _topology.InspectTopology();
        CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
        CurrentOffloadSummary = _gpuPrefs.GetSummary(_store);
        UpdateStateFromDisplaySnapshot();
        RaiseStateChanged();
    }

    private void RefreshDisplayEnvironmentState()
    {
        CurrentTopology = _topology.InspectTopology();
        CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
        UpdateStateFromDisplaySnapshot();
        RaiseStateChanged();
    }

    private async Task WaitForAvailableVddAndRefreshAsync(int requiredVddCount)
    {
        for (int waitIdx = 0; waitIdx < 20; waitIdx++)
        {
            await Task.Delay(250).ConfigureAwait(false);
            if (_disposed) return;
            var pollTopo = _topology.InspectTopology();
            if (pollTopo.AvailableVddCount >= requiredVddCount)
                break;
        }
        await Task.Delay(500).ConfigureAwait(false);
        if (!_disposed)
            RefreshDisplayEnvironmentState();
    }

    private void UpdateStateFromDisplaySnapshot()
    {
        if (!CurrentDriverStatus.DriverInstalled)
        {
            State = GhostState.DriverMissing;
            StatusSubtitle = "Virtual Display Driver not detected";
        }
        else if (CurrentTopology.VddIsPrimary && State == GhostState.Standby)
        {
            State = GhostState.Active;
            StatusSubtitle = BuildActiveSubtitle();
        }
        else if (State == GhostState.DriverMissing && CurrentDriverStatus.DriverInstalled)
        {
            State = GhostState.Standby;
            StatusSubtitle = BuildStandbySubtitle();
        }
        else if (State == GhostState.Standby)
        {
            StatusSubtitle = BuildStandbySubtitle();
        }
    }

    public MonitorRect GetPreferredUiMonitorBounds()
    {
        return _mirror.IsRunning && !CurrentTopology.VddBounds.IsEmpty
            ? CurrentTopology.VddBounds
            : CurrentTopology.PhysicalPrimaryBounds;
    }

    public IReadOnlyList<MonitorRect> GetInteractiveMonitorBounds()
    {
        if (!_mirror.IsRunning)
            return CurrentTopology.PhysicalBounds;

        var snap = _activeSnapshot ?? _store.LoadRestoreSnapshot();
        var mirroredPhysPaths = (snap?.MirrorPairs ?? new List<MirrorPairRecord>())
            .Select(p => p.PhysicalDevicePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var bounds = new List<MonitorRect>();
        foreach (var v in CurrentTopology.VddMonitors)
        {
            if (v.IsActive && !v.Bounds.IsEmpty)
                bounds.Add(v.Bounds);
        }

        if (bounds.Count == 0 && !CurrentTopology.VddBounds.IsEmpty)
            bounds.Add(CurrentTopology.VddBounds);

        foreach (var p in CurrentTopology.PhysicalSnapshots)
        {
            if (mirroredPhysPaths.Count == 0 &&
                string.Equals(p.DevicePath, CurrentTopology.PhysicalPrimaryDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (mirroredPhysPaths.Contains(p.DevicePath))
                continue;
            if (p.Width > 0 && p.Height > 0)
                bounds.Add(new MonitorRect(p.RelativeX, p.RelativeY, (int)p.Width, (int)p.Height));
        }

        return bounds;
    }

    public async Task ToggleGhostModeAsync()
    {
        if (State is GhostState.Active or GhostState.Confirming or GhostState.Activating)
        {
            _pausedByBatteryFromActive = false;
            _pausedByGameFromActive = false;
            await DisableGhostModeAsync(GhostState.Standby, "Switched back to physical display");
        }
        else if (State is GhostState.PausedBattery or GhostState.PausedGame or GhostState.PausedLock)
        {
            _pausedByBatteryFromActive = false;
            _pausedByGameFromActive = false;
            _pausedByLockOrSuspend = false;
            _mirrorPausedForLock = false;
            _fastLockBaselinePhysicals = null;
            _fastLockTargetsToMirror = null;
            await EnableGhostModeAsync(isManual: true);
        }
        else
        {
            await EnableGhostModeAsync(isManual: true);
        }
    }

    public Task EnableGhostModeAsync(bool isManual) => Task.Run(async () =>
    {
        var bg = _bgInitTask;
        if (bg != null && !bg.IsCompleted)
            await bg.ConfigureAwait(false);

        await _transitionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            CancelPendingTopologyRestore();

            var swTotal = Stopwatch.StartNew();
            var swPhase = Stopwatch.StartNew();

            CurrentTopology = _topology.InspectTopology();
            if (CurrentTopology.HasVirtualCloneProxy)
            {
                AppLogger.Warn("Orchestrator", "Active virtual/OS clone proxy detected before Ghost enable; dissolving to native displays first");
                _topology.RestorePhysicalPrimary(null, detachVdd: true, out _);
                await Task.Delay(150).ConfigureAwait(false);
                if (_disposed) return;
                CurrentTopology = _topology.InspectTopology();
            }

            var baselinePhysicals = CurrentTopology.PhysicalSnapshots.ToList();
            if (!string.Equals(Settings.GhostModeStyle, "Mirror", StringComparison.OrdinalIgnoreCase))
            {
                Settings.GhostModeStyle = "Mirror";
                _store.SaveSettings(Settings);
            }
            const bool isExtended = false;
            var targetsToMirror = DisplayLayoutCalculator.SelectMonitorsToMirror(
                baselinePhysicals,
                mirrorAllIgpu: Settings.MirrorAllIgpuDisplays);
            int requiredVddCount = Math.Max(1, targetsToMirror.Count);

            if (!CurrentDriverStatus.DriverInstalled ||
                CurrentDriverStatus.NeedsConfigUpdate ||
                CurrentDriverStatus.NeedsAdapterSplit ||
                CurrentDriverStatus.NeedsAdapterRebind ||
                CurrentDriverStatus.RequiredMonitorCount != Math.Clamp(requiredVddCount, 1, 4) ||
                CurrentTopology.AvailableVddCount < requiredVddCount)
            {
                CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
            }
            UpdateStateFromDisplaySnapshot();

            if (!CurrentDriverStatus.DriverInstalled)
            {
                State = GhostState.DriverMissing;
                StatusSubtitle = "Virtual Display Driver missing";
                AddEvent("Virtual Display Driver missing", "Install driver to enable Ghost Mode", highlight: true);
                RaiseStateChanged();
                return;
            }

            if (Settings.AutoPauseOnBattery && _powerGame.IsOnBattery)
            {
                State = GhostState.PausedBattery;
                StatusSubtitle = "Paused on battery power · Plug in AC to engage";
                if (isManual)
                    AddEvent("Paused on battery", "Plug in AC or turn off battery pause", highlight: true);
                RaiseStateChanged();
                return;
            }

            if (Settings.AutoPauseOnFullscreenGame && _powerGame.IsFullscreenGame)
            {
                State = GhostState.PausedGame;
                StatusSubtitle = $"Paused for fullscreen game ({_powerGame.ActiveGameName})";
                if (isManual)
                    AddEvent("Paused for fullscreen game", _powerGame.ActiveGameName, highlight: true);
                RaiseStateChanged();
                return;
            }

            string shortDgpu = DxgiService.FormatShortGpuName(CurrentDriverStatus.TargetDgpuName);
            long preCheckMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            bool adapterTopologyModified = false;
            if (!isExtended && requiredVddCount > 1 && CurrentDriverStatus.NeedsAdapterSplit)
            {
                State = GhostState.Activating;
                StatusSubtitle = $"Isolating {requiredVddCount} virtual display adapters on {shortDgpu}...";
                RaiseStateChanged();

                var (splitOk, splitMsg) = _vdd.LaunchElevatedAdapterSplit(requiredVddCount);
                if (splitOk)
                {
                    adapterTopologyModified = true;
                    _wudfNeedsReloadForConfig = false;
                    AddEvent("Isolated virtual adapters", splitMsg, highlight: true);
                    for (int waitIdx = 0; waitIdx < 24; waitIdx++)
                    {
                        await Task.Delay(250).ConfigureAwait(false);
                        if (_disposed) return;
                        var pollTopo = _topology.InspectTopology();
                        int distinctPoll = pollTopo.VddMonitors
                            .Select(v => (v.SourceAdapterLow, v.SourceAdapterHigh))
                            .Distinct()
                            .Count();
                        if (pollTopo.AvailableVddCount >= requiredVddCount && distinctPoll >= requiredVddCount)
                            break;
                    }
                    await Task.Delay(600).ConfigureAwait(false);
                    RefreshDisplayEnvironmentState();
                }
                else
                {
                    AddEvent("Adapter isolation skipped", splitMsg, highlight: true);
                }
            }

            else if (!isExtended && CurrentDriverStatus.NeedsHybridAdapterMerge)
            {
                State = GhostState.Activating;
                StatusSubtitle = $"Merging virtual displays onto {shortDgpu}...";
                RaiseStateChanged();

                var (mergeOk, mergeMsg) = _vdd.LaunchElevatedAdapterUnsplit(requiredVddCount);
                if (mergeOk)
                {
                    adapterTopologyModified = true;
                    _wudfNeedsReloadForConfig = false;
                    AddEvent("Merged virtual adapters onto dGPU", mergeMsg, highlight: true);
                    await WaitForAvailableVddAndRefreshAsync(requiredVddCount).ConfigureAwait(false);
                    if (_disposed) return;
                    CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                }
                else
                {
                    AddEvent("Adapter merge skipped", mergeMsg, highlight: true);
                    if (CurrentTopology.AvailableVddCount < requiredVddCount)
                    {
                        await WaitForAvailableVddAndRefreshAsync(requiredVddCount).ConfigureAwait(false);
                        if (_disposed) return;
                        CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                    }
                }
            }

            bool wudfPrefChanged = VddAdapterManager.EnsureWudfHostHighPerfGpuPreference();
            bool adapterTxtChanged = VddDriverService.TryWriteAdapterTxt(CurrentDriverStatus.TargetDgpuName);
            bool anyAdapterOnIgpu = CurrentDriverStatus.IgpuBoundVddCount > 0;
            bool needWudfConfigRefresh = anyAdapterOnIgpu && (wudfPrefChanged || adapterTxtChanged || _wudfNeedsReloadForConfig);
            if (!anyAdapterOnIgpu)
                _wudfNeedsReloadForConfig = false;

            // Only rebind when EVERY virtual adapter is on the iGPU. Cycling just the secondary instance
            // was measured to block engage for ~65s (black screen) and it re-attached to the iGPU anyway.
            bool allAdaptersOnIgpu = CurrentDriverStatus.DistinctVddAdapterCount <= 1 ||
                                     CurrentDriverStatus.IgpuBoundVddCount >= CurrentDriverStatus.DistinctVddAdapterCount;

            if (!adapterTopologyModified &&
                !isExtended &&
                !_hybridRebindAttemptedThisSession &&
                ((CurrentDriverStatus.IsHybridGpu && CurrentDriverStatus.NeedsAdapterRebind && allAdaptersOnIgpu) || needWudfConfigRefresh) &&
                Win32Native.IsCurrentProcessElevated())
            {
                _hybridRebindAttemptedThisSession = true;
                _wudfNeedsReloadForConfig = false;
                State = GhostState.Activating;
                StatusSubtitle = $"Rebinding virtual adapter from iGPU to {shortDgpu}...";
                RaiseStateChanged();

                var (rebindOk, rebindMsg) = _vdd.RebindAdaptersToDgpu(CurrentDriverStatus.TargetDgpuName);
                if (rebindOk)
                {
                    AddEvent("Rebound virtual adapter", rebindMsg, highlight: true);
                    await WaitForAvailableVddAndRefreshAsync(requiredVddCount).ConfigureAwait(false);
                    if (_disposed) return;
                    CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                }
                else
                {
                    AddEvent("Adapter rebind skipped", rebindMsg, highlight: true);
                    if (CurrentTopology.AvailableVddCount < requiredVddCount)
                    {
                        await WaitForAvailableVddAndRefreshAsync(requiredVddCount).ConfigureAwait(false);
                        if (_disposed) return;
                        CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                    }
                }
            }

            if (CurrentDriverStatus.IgpuBoundVddCount > 0 && !_rebindLoggedThisSession)
            {
                _rebindLoggedThisSession = true;
                if (CurrentDriverStatus.DistinctVddAdapterCount > CurrentDriverStatus.IgpuBoundVddCount)
                {
                    AppLogger.Info("Driver", $"Primary virtual adapter active on {shortDgpu}; {CurrentDriverStatus.IgpuBoundVddCount} secondary virtual adapter(s) bound to iGPU");
                }
                else
                {
                    AppLogger.Warn("Driver", $"{CurrentDriverStatus.IgpuBoundVddCount} virtual adapter(s) bound to iGPU; WGC capture fallback armed if DXGI duplication stalls");
                }
            }

            if (CurrentDriverStatus.NeedsConfigUpdate || CurrentTopology.AvailableVddCount < requiredVddCount)
            {
                StatusSubtitle = $"Configuring {requiredVddCount} virtual display(s) on {shortDgpu}...";
                State = GhostState.Activating;
                RaiseStateChanged();

                var (okCfg, reloadedCfg, msgCfg) =
                    _vdd.EnsureConfiguredForMonitorsAndReload(targetsToMirror, requiredVddCount);
                if (!okCfg)
                {
                    State = GhostState.Error;
                    StatusSubtitle = msgCfg;
                    AddEvent("Driver configuration failed", msgCfg, highlight: true);
                    RaiseStateChanged();
                    return;
                }

                if (reloadedCfg)
                {
                    AddEvent("Updated VDD profile", msgCfg, highlight: false);
                    for (int waitIdx = 0; waitIdx < 18; waitIdx++)
                    {
                        await Task.Delay(250).ConfigureAwait(false);
                        if (_disposed) return;
                        var pollTopo = _topology.InspectTopology();
                        if (pollTopo.AvailableVddCount >= requiredVddCount)
                            break;
                    }
                }
            }
            long driverCfgMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            State = GhostState.Activating;
            StatusSubtitle = $"Shifting DWM desktop composition to {shortDgpu}...";
            RaiseStateChanged();

            var fallbackSnap = new DisplaySnapshot
            {
                GhostModeActive = true,
                PhysicalPrimaryDevicePath = CurrentTopology.PhysicalPrimaryDevicePath,
                PhysicalMonitors = baselinePhysicals.ToList()
            };
            var baselinePhysicalBounds = baselinePhysicals
                .Select(p => new MonitorRect(p.RelativeX, p.RelativeY, (int)p.Width, (int)p.Height))
                .ToList();
            _boost.PrepareForSessionTransition("Pre-engage topology switch");
            var preEngageWindows = WindowLayoutSnapshotService.Capture(baselinePhysicalBounds);

            using var activationDeadman = ArmActivationDeadmanTimer(fallbackSnap);
            _boost.DeferAutoReclaimFor(15_000);
            _watchdog.StartForActiveSession();
            using var autoHideGuard = TaskbarContinuityService.BeginAutoHideTopologyGuard();

            bool activated = _topology.ActivateGhostMultiMirror(baselinePhysicals, targetsToMirror, out var snap, out var error);
            long activateMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            if (!activated || snap == null)
            {
                activationDeadman.Disarm();
                _watchdog.SignalCleanRevert();
                State = GhostState.Error;
                StatusSubtitle = string.IsNullOrWhiteSpace(error) ? "Could not activate Ghost Display" : error;
                AddEvent("Activation failed", StatusSubtitle, highlight: true);
                RaiseStateChanged();
                return;
            }

            _telemetry.InvalidateQuery();
            _activeSnapshot = snap;
            if (Settings.EnableTaskbarContinuity)
            {
                TaskbarContinuityService.EnableForGhostMode(_activeSnapshot);
                if (_activeSnapshot.TaskbarContinuityModified)
                    _store.SaveRestoreSnapshot(_activeSnapshot);
            }
            long taskbarMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            await Task.Delay(30).ConfigureAwait(false);
            autoHideGuard.Dispose();
            _ = Task.Run(TaskbarContinuityService.RefreshShellFlyoutHosts);
            long settleMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            CurrentTopology = _topology.InspectTopology();
            long topoMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            if (!isExtended && snap.MirrorPairs.Count < targetsToMirror.Count)
            {
                string detail = CurrentDriverStatus.IgpuBoundVddCount > 0
                    ? $"skipped {CurrentDriverStatus.IgpuBoundVddCount} iGPU-bound virtual adapter(s) to prevent iGPU spike; secondary display stays native"
                    : $"{CurrentTopology.AvailableVddCount} virtual outputs found";
                AddEvent(
                    "Partial multi-mirror",
                    $"Mirrored {snap.MirrorPairs.Count} of {targetsToMirror.Count} screens on {shortDgpu} ({detail})",
                    highlight: true);
            }

            _mouseFence.Stop();
            RunOnUi(() => _shepherd.Stop());

            var engageTargetMap = preEngageWindows.Count > 0
                ? BuildEngageTargetMonitorMap(baselinePhysicals, _activeSnapshot, CurrentTopology)
                : null;
            var parkedBounds = preEngageWindows.Count > 0
                ? BuildParkedPhysicalBounds(_activeSnapshot, CurrentTopology)
                : null;

            bool mirrorStarted = _mirror.Start(
                CurrentTopology,
                _activeSnapshot.MirrorPairs,
                Settings.EnableGlassAppBridge,
                moveWindowsOnStart: preEngageWindows.Count == 0,
                onBeforeGuardStart: (preEngageWindows.Count > 0 && engageTargetMap != null && parkedBounds != null)
                    ? () => WindowLayoutSnapshotService.Restore(preEngageWindows, engageTargetMap, parkedBounds, onlyIfDrifted: false)
                    : null);
            if (mirrorStarted)
            {
                if (preEngageWindows.Count > 0 && engageTargetMap != null && parkedBounds != null)
                {
                    ScheduleWindowLayoutDriftGuard(preEngageWindows, engageTargetMap, parkedBounds, isMirrorSession: true);
                }

                if (!Settings.RevertDisplayOnLock &&
                    !string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase))
                {
                    LockScreenPolicyService.EnableSkipLockCurtain();
                }
                PublishLockMirrorStateAsync(forcePreferDxgi: true);
                _telemetry.InvalidateQuery();
                ResetMirrorPerfLog();
                ScheduleSuppressParkedWallpapers(_activeSnapshot, immediate: true);
                ScheduleOptimizeNotchPixelGlass(allowRestartIfRunningOnIgpu: true);
                if (!CurrentTopology.VddBounds.IsEmpty)
                    EnsureWindowOnPhysicalRequested?.Invoke(CurrentTopology.VddBounds);
            }
            else
            {
                AddEvent("Mirror fallback", _mirror.LastError, highlight: true);
                RunOnUi(ApplyProtectionsFromTopology);
                if (CurrentTopology.PhysicalPrimaryBounds is { IsEmpty: false } physBounds)
                    EnsureWindowOnPhysicalRequested?.Invoke(physBounds);
            }
            long mirrorMs = swPhase.ElapsedMilliseconds;

            if (activationDeadman.WasTriggered)
                return;

            activationDeadman.Disarm();

            _comparison.BeginGhostModePhase();
            _boost.SetGhostMirrorActive(true);
            LatestComparison = _comparison.GetSnapshot(_mirror.IsRunning ? _mirror.MirrorFpsSummary : "", BuildStandbyMonitorPlaceholders());
            UpdateTelemetryTimerCadence(immediate: true);

            if (isManual && !Settings.SkipSafetyConfirmation)
            {
                _mirror.SetPortalsPaused(true);
                State = GhostState.Confirming;
                StatusSubtitle = "Confirm display within 15s · Auto-revert armed";
                AddEvent("Awaiting 15s confirmation", "Click Keep to stay in Ghost Mode", highlight: true);
                RaiseStateChanged();
                ConfirmationRequested?.Invoke();
            }
            else
            {
                _mirror.SetPortalsPaused(false);
                State = GhostState.Active;
                _ghostActivatedUtc = DateTime.UtcNow;
                _sustainedDwmSpikeTicks = 0;
                lock (_alertsLock)
                {
                    _restartedPreEngageAppsThisSession.Clear();
                }
                StatusSubtitle = BuildActiveSubtitle();
                string engageTitle = _mirror.IsRunning
                    ? (_mirror.ActiveChannelCount > 1 ? $"Dual True Mirror ({_mirror.ActiveChannelCount}×) engaged" : "True Mirror engaged")
                    : "Ghost Mode engaged";
                AddEvent(engageTitle, $"DWM routed to {shortDgpu}", highlight: true);
                RaiseStateChanged();
                TriggerAutoEngageBoostIfEnabled();
            }

            AppLogger.Info(
                "Timing",
                $"EnableGhostMode total={swTotal.ElapsedMilliseconds}ms (preCheck={preCheckMs}ms, driverCfg={driverCfgMs}ms, activate={activateMs}ms, taskbar={taskbarMs}ms, settle={settleMs}ms, topo={topoMs}ms, mirrorStart={mirrorMs}ms)");

            _ = Task.Run(() =>
            {
                if (_disposed) return;
                CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                RaiseStateChanged();
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("Orchestrator", "EnableGhostModeAsync failed unexpectedly", ex);
            if (Interlocked.Read(ref _activatingSinceTick) == 0 && State is GhostState.Activating or GhostState.Standby)
            {
                State = GhostState.Error;
                StatusSubtitle = $"Activation error: {ex.Message}";
                AddEvent("Activation error", ex.Message, highlight: true);
                RaiseStateChanged();
            }
        }
        finally
        {
            if (Interlocked.Read(ref _activatingSinceTick) != 0)
            {
                RestorePhysicalTopologyFromDeadman(
                    _activeSnapshot ?? _store.LoadRestoreSnapshot(),
                    "Activation exited unexpectedly while stuck in Activating — restoring physical displays",
                    GhostState.Error,
                    "Activation aborted · Physical display restored");
            }
            _transitionLock.Release();
        }
    });

    public void ConfirmGhostMode(bool dontAskAgain)
    {
        if (dontAskAgain)
        {
            Settings.SkipSafetyConfirmation = true;
            _store.SaveSettings(Settings);
        }

        if (State == GhostState.Confirming)
        {
            _mirror.SetPortalsPaused(false);
            State = GhostState.Active;
            _ghostActivatedUtc = DateTime.UtcNow;
            _sustainedDwmSpikeTicks = 0;
            lock (_alertsLock)
            {
                _restartedPreEngageAppsThisSession.Clear();
            }
            StatusSubtitle = BuildActiveSubtitle();
            _comparison.BeginGhostModePhase(settleMs: 400);
            LatestComparison = _comparison.GetSnapshot(_mirror.IsRunning ? _mirror.MirrorFpsSummary : "", BuildStandbyMonitorPlaceholders());
            AppLogger.Info("Orchestrator", $"Ghost Mode confirmed ({StatusSubtitle})");
            AddEvent("Ghost Mode confirmed", BuildActiveSubtitle(), highlight: true);
            RaiseStateChanged();
            TriggerAutoEngageBoostIfEnabled();
        }
    }

    public Task DisableGhostModeAsync(GhostState targetState, string reason) => Task.Run(async () =>
    {
        await _transitionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var swTotal = Stopwatch.StartNew();
            var swPhase = Stopwatch.StartNew();

            _ghostActivatedUtc = DateTime.MinValue;
            _sustainedDwmSpikeTicks = 0;
            lock (_alertsLock)
            {
                _justRoutedAppsThisSession.Clear();
                _restartedPreEngageAppsThisSession.Clear();
            }
            RemoveNotificationsByPrefix("dwm-blur-restart:");

            _mirrorPausedForLock = false;
            _fastLockBaselinePhysicals = null;
            _fastLockTargetsToMirror = null;
            _fastLockUsedMirror = false;

            AppLogger.Info("Orchestrator", $"DisableGhostModeAsync target={targetState} reason='{reason}'");
            ConfirmationCancelled?.Invoke();
            SecureDesktopMirrorService.ClearActiveState();
            LockScreenPolicyService.RestoreIfModified();
            using var autoHideGuard = TaskbarContinuityService.BeginAutoHideTopologyGuard();
            _boost.SetGhostMirrorActive(false);

            var snap = _activeSnapshot ?? _store.LoadRestoreSnapshot();
            IReadOnlyList<CapturedWindowLayout> preDisableWindows = Array.Empty<CapturedWindowLayout>();
            if (snap is { PhysicalMonitors.Count: > 0 })
            {
                var curTopo = CurrentTopology.PhysicalSnapshots.Count > 0 ? CurrentTopology : _topology.InspectTopology();
                var curVirtualBounds = BuildEngageTargetBoundsList(snap.PhysicalMonitors, snap, curTopo);
                _boost.PrepareForSessionTransition("Pre-disable topology switch");
                preDisableWindows = WindowLayoutSnapshotService.Capture(curVirtualBounds);
            }

            _mirror.Stop(restoreWindowsToPhysical: preDisableWindows.Count == 0);
            _mouseFence.Stop();
            RunOnUi(() => _shepherd.Stop());
            long mirrorStopMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            if (snap != null)
            {
                TaskbarContinuityService.Restore(snap);
            }
            long taskbarMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            bool restored = _topology.RestorePhysicalPrimary(snap, Settings.DetachVirtualDisplayWhenOff, out var error);
            _telemetry.InvalidateQuery();
            long restoreMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            bool deferredSecureDesktopRetry = false;
            if (restored)
            {
                CancelPendingTopologyRestore();
                _watchdog.SignalCleanRevert();
                _activeSnapshot = null;
                if (preDisableWindows.Count > 0 && snap is { PhysicalMonitors.Count: > 0 })
                {
                    var physTargetMap = new Dictionary<int, MonitorRect>(snap.PhysicalMonitors.Count);
                    for (int i = 0; i < snap.PhysicalMonitors.Count; i++)
                    {
                        var pm = snap.PhysicalMonitors[i];
                        physTargetMap[i] = new MonitorRect(pm.RelativeX, pm.RelativeY, (int)pm.Width, (int)pm.Height);
                    }
                    WindowLayoutSnapshotService.Restore(preDisableWindows, physTargetMap, Array.Empty<MonitorRect>(), onlyIfDrifted: false);
                    ScheduleWindowLayoutDriftGuard(preDisableWindows, physTargetMap, Array.Empty<MonitorRect>(), isMirrorSession: false);
                }
                _ = Task.Run(TaskbarContinuityService.RefreshShellFlyoutHosts);
                _ = Task.Run(() =>
                {
                    Thread.Sleep(250);
                    if (!_disposed)
                        _wallpaperBridge.RestoreParkedMonitors();
                });
            }
            else if (error.Contains("code 5", StringComparison.OrdinalIgnoreCase) ||
                     !Win32Native.IsUserInputDesktopAccessible())
            {
                deferredSecureDesktopRetry = true;
                AppLogger.Warn("Recovery", $"RestorePhysicalPrimary blocked by Secure Desktop ({error}); arming automatic 400ms retry until desktop unlocks");
                ArmPendingTopologyRestore(snap, Settings.DetachVirtualDisplayWhenOff, targetState, reason);
            }
            else
            {
                _watchdog.SignalCleanRevert();
                _activeSnapshot = null;
                if (!string.IsNullOrWhiteSpace(error))
                    AppLogger.Warn("Orchestrator", $"DisableGhostModeAsync restore warning: {error}");
            }

            await Task.Delay(autoHideGuard.WasAutoHidePaused ? 120 : 50).ConfigureAwait(false);
            if (restored)
                ParkedTaskbarSuppressor.RestoreAllSecondaryTaskbars();
            long settleMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            CurrentTopology = _topology.InspectTopology();
            long topoMs = swPhase.ElapsedMilliseconds;

            if (CurrentTopology.PhysicalPrimaryBounds is { IsEmpty: false } physBounds)
                EnsureWindowOnPhysicalRequested?.Invoke(physBounds);

            if (deferredSecureDesktopRetry)
            {
                State = targetState;
                StatusSubtitle = "Secure Desktop active · Auto-restoring display...";
                AddEvent("Awaiting Secure Desktop", "Display will auto-restore the instant Secure Desktop closes", highlight: true);
            }
            else if (!restored && !string.IsNullOrWhiteSpace(error))
            {
                State = GhostState.Error;
                StatusSubtitle = error;
                AddEvent("Revert warning", error, highlight: true);
            }
            else
            {
                State = targetState;
                StatusSubtitle = FormatPausedOrStandbySubtitle(targetState);
                AddEvent(reason, Settings.DetachVirtualDisplayWhenOff ? "Virtual displays detached" : "Physical primary restored", highlight: false);
            }

            if (targetState == GhostState.Standby)
            {
                _comparison.OnReturnedToStandby();
                LatestComparison = _comparison.GetSnapshot(standbyMonitors: BuildStandbyMonitorPlaceholders());
                _ = Task.Run(() =>
                {
                    if (!_disposed)
                        _notchGlass.RestoreAfterGhostMode(out _);
                });
            }
            UpdateTelemetryTimerCadence(immediate: true);

            RaiseStateChanged();
            AppLogger.Info(
                "Timing",
                $"DisableGhostMode total={swTotal.ElapsedMilliseconds}ms (mirrorStop={mirrorStopMs}ms, taskbar={taskbarMs}ms, restoreSdc={restoreMs}ms, settle={settleMs}ms, topo={topoMs}ms)");

            _ = Task.Run(() =>
            {
                if (_disposed) return;
                CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                RaiseStateChanged();
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("Orchestrator", "EnableGhostModeAsync failed unexpectedly", ex);
            if (Interlocked.Read(ref _activatingSinceTick) == 0 && State is GhostState.Activating or GhostState.Standby)
            {
                State = GhostState.Error;
                StatusSubtitle = $"Activation error: {ex.Message}";
                AddEvent("Activation error", ex.Message, highlight: true);
                RaiseStateChanged();
            }
        }
        finally
        {
            _transitionLock.Release();
        }
    });

    public async Task EmergencyRevertAsync()
    {
        AppLogger.Warn("Orchestrator", "EmergencyRevertAsync triggered");
        SecureDesktopMirrorService.ClearActiveState();
        _pausedByBatteryFromActive = false;
        _pausedByGameFromActive = false;
        _pausedByLockOrSuspend = false;
        _mirrorPausedForLock = false;
        _fastLockBaselinePhysicals = null;
        _fastLockTargetsToMirror = null;

        bool gotLock = await _transitionLock.WaitAsync(800).ConfigureAwait(false);
        if (gotLock)
        {
            _transitionLock.Release();
            await DisableGhostModeAsync(GhostState.Standby, "Emergency revert triggered").ConfigureAwait(false);
            return;
        }

        AppLogger.Error("Safety", "EmergencyRevert bypassing wedged _transitionLock — restoring physical topology directly");
        RestorePhysicalTopologyFromDeadman(
            _activeSnapshot ?? _store.LoadRestoreSnapshot(),
            "Emergency revert bypassed wedged transition lock",
            GhostState.Standby,
            BuildStandbySubtitle());
    }

    public async Task SafeLockWorkstationAsync()
    {
        AppLogger.Info("Session", "SafeLockWorkstationAsync invoked");
        if (State is GhostState.Active or GhostState.Confirming)
        {
            await FastLockForSessionAsync("Safe-paused before lock");
            await Task.Delay(50);
        }
        Win32Native.LockWorkStation();
    }

    public async Task SwitchModeStyleAsync(string newStyle)
    {
        if (string.Equals(Settings.GhostModeStyle, "Mirror", StringComparison.OrdinalIgnoreCase))
            return;

        Settings.GhostModeStyle = "Mirror";
        _store.SaveSettings(Settings);

        if (State == GhostState.Active)
        {
            await DisableGhostModeAsync(GhostState.Standby, "Switching to Mirror mode");
            await EnableGhostModeAsync(isManual: false);
            return;
        }

        RefreshEnvironmentState();
    }

    public async Task SwitchMirrorAllDisplaysAsync(bool mirrorAll)
    {
        if (Settings.MirrorAllIgpuDisplays == mirrorAll)
            return;

        Settings.MirrorAllIgpuDisplays = mirrorAll;
        _store.SaveSettings(Settings);

        if (State == GhostState.Active)
        {
            await DisableGhostModeAsync(
                GhostState.Standby,
                mirrorAll ? "Expanding True Mirror to extended displays" : "Switching True Mirror to primary display");
            await EnableGhostModeAsync(isManual: false);
            return;
        }

        RefreshEnvironmentState();
    }

    public async Task ConfigureDriverAsync()
    {
        var topo = _topology.InspectTopology();
        var targets = DisplayLayoutCalculator.SelectMonitorsToMirror(
            topo.PhysicalSnapshots,
            Settings.MirrorAllIgpuDisplays);
        int reqCount = Math.Max(1, targets.Count);

        var (ok, _, msg) = await Task.Run(() => _vdd.EnsureConfiguredForMonitorsAndReload(targets, reqCount));
        await Task.Delay(700);
        RefreshEnvironmentState();
        AddEvent(ok ? "Driver configured" : "Driver setup issue", msg, highlight: true);
        RaiseStateChanged();
    }

    public async Task SplitVirtualAdaptersAsync()
    {
        if (State is GhostState.Active or GhostState.Confirming)
            await DisableGhostModeAsync(GhostState.Standby, "Pausing before updating virtual adapters");

        var topo = _topology.InspectTopology();
        var targets = DisplayLayoutCalculator.SelectMonitorsToMirror(topo.PhysicalSnapshots, mirrorAllIgpu: true);
        int requiredCount = Math.Clamp(Math.Max(2, targets.Count), 2, 4);

        var (ok, msg) = await Task.Run(() => _vdd.LaunchElevatedAdapterSplit(requiredCount));
        await Task.Delay(900);
        RefreshEnvironmentState();
        AddEvent(ok ? "Isolated virtual adapters" : "Adapter split skipped", msg, highlight: true);
        RaiseStateChanged();
    }

    public async Task UnsplitVirtualAdaptersAsync()
    {
        if (State is GhostState.Active or GhostState.Confirming)
            await DisableGhostModeAsync(GhostState.Standby, "Pausing before updating virtual adapters");

        int monitorCount = Math.Max(1, CurrentDriverStatus.RequiredMonitorCount);
        var (ok, msg) = await Task.Run(() => _vdd.LaunchElevatedAdapterUnsplit(monitorCount));
        await Task.Delay(900);
        RefreshEnvironmentState();
        AddEvent(ok ? "Merged virtual adapters" : "Adapter merge skipped", msg, highlight: true);
        RaiseStateChanged();
    }

    public async Task DetachVirtualDisplayAsync()
    {
        var snap = _store.LoadRestoreSnapshot();
        bool ok = await Task.Run(() => _topology.RestorePhysicalPrimary(snap, detachVdd: true, out _));
        await Task.Delay(200);
        RefreshEnvironmentState();
        AddEvent(ok ? "Virtual displays detached" : "Detach skipped",
            ok ? "Virtual outputs removed cleanly" : "Could not modify display topology", highlight: false);
        RaiseStateChanged();
    }

    public async Task OffloadShellAndAppsToRtxAsync()
    {
        string shortDgpu = DxgiService.FormatShortGpuName(CurrentDriverStatus.TargetDgpuName);
        var (count, names, needNotchRestart) = await Task.Run(() =>
        {
            var (_, notchRestart) = _gpuPrefs.SanitizeHybridCompositorOverrides(_store);
            var (updated, updatedNames) = _gpuPrefs.OffloadPendingToRtx(_store);
            return (updated, updatedNames, notchRestart);
        });
        RefreshEnvironmentState();
        if (needNotchRestart)
        {
            NotifyActionRequired(
                "notch-hybrid-restart",
                "Cleaned cross-adapter NotchPixel override",
                "Restart NotchPixel once to drop idle iGPU/dGPU usage.");
        }
        if (count > 0)
        {
            string list = string.Join(", ", names.Take(4)) + (names.Count > 4 ? $" +{names.Count - 4}" : "");
            AddEvent($"Routed {count} apps to {shortDgpu}", $"{list} · Restart apps to apply", highlight: true);
        }
        else
        {
            AddEvent($"Shell & apps routed to {shortDgpu}", "Restart Explorer or running apps to apply", highlight: false);
        }
        RaiseStateChanged();
    }

    public async Task RestoreGpuPreferencesAsync()
    {
        int restored = await Task.Run(() => _gpuPrefs.RestoreBackup(_store));
        RefreshEnvironmentState();
        AddEvent("Restored GPU preferences",
            restored > 0 ? $"Reverted {restored} app routes" : "No saved backup found",
            highlight: false);
        RaiseStateChanged();
    }

    private static void EnforceAlwaysOnSettings(AppSettings s)
    {
        s.GhostModeStyle = "Mirror";
        s.EnableWindowShepherd = true;
        s.EnableMouseFence = true;
        s.EnableTaskbarContinuity = true;
        s.DetachVirtualDisplayWhenOff = true;
        s.RevertDisplayOnLock = false;
        s.AutoTrimHiddenSelf = true;
        s.AutoOptimizeOnEngage = true;
        s.EnableAutonomousSchedule = true;
        s.EnableSmartNotifications = true;
        if (s.EnableHardRamCaps && s.MemoryTrimThresholdPercent == 84)
            s.MemoryTrimThresholdPercent = 62;
        s.MemoryTrimThresholdPercent = Math.Clamp(s.MemoryTrimThresholdPercent, 50, 90);
    }

    public void ApplySettingsChange(Action<AppSettings> mutate)
    {
        mutate(Settings);
        EnforceAlwaysOnSettings(Settings);
        _store.SaveSettings(Settings);
        _powerGame.UpdateGameExclusions(Settings.GameExclusions);
        _boost.UpdateSettings(Settings);

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
                SettingsStore.SetStartWithWindows(Settings.StartWithWindows, exePath);
        }
        catch { }

        if (_mirror.IsRunning)
        {
            _mirror.SetGlassBridgeEnabled(Settings.EnableGlassAppBridge);
            if (Settings.EnableGlassAppBridge)
                ScheduleOptimizeNotchPixelGlass(allowRestartIfRunningOnIgpu: true);
        }

        if (State is GhostState.Active or GhostState.Confirming &&
            string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase))
        {
            if (Settings.EnableMouseFence)
            {
                UpdateMouseFenceBounds();
                _mouseFence.Start();
            }
            else
            {
                _mouseFence.Stop();
            }

            if (Settings.EnableWindowShepherd)
            {
                UpdateShepherdBounds();
                _shepherd.Start();
                _shepherd.SweepAllWindows();
            }
            else
            {
                _shepherd.Stop();
            }
        }

        RaiseStateChanged();
    }

    public void ClearActivityFeed()
    {
        RunOnUi(() => ActivityFeed.Clear());
        RaiseStateChanged();
    }

    public void ShutdownCleanly()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingTopologyRestore();
        _boost.PrepareForSystemSuspend();
        RunOnUi(() => _boost.UninstallForegroundHooks());
        SecureDesktopMirrorService.ClearActiveState();
        LockScreenPolicyService.RestoreIfModified();

        lock (_telemetryInitLock)
        {
            _telemetryTimer?.Dispose();
            _telemetryTimer = null;
        }
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _powerGame.Stop();
        _mirror.Stop();
        _mouseFence.Stop();
        _shepherd.Stop();

        if (State is GhostState.Active or GhostState.Confirming || CurrentTopology.VddIsPrimary)
        {
            var snap = _activeSnapshot ?? _store.LoadRestoreSnapshot();
            if (snap != null) TaskbarContinuityService.Restore(snap);
            _topology.RestorePhysicalPrimary(snap, detachVdd: true, out _);
            _wallpaperBridge.RestoreParkedMonitors();
        }
        else
        {
            _wallpaperBridge.UpdateDesktopOcclusionPause(Array.Empty<MonitorRect>(), enabled: false);
            _wallpaperBridge.RestoreParkedMonitors();
        }

        _watchdog.SignalCleanRevert();
        _telemetry.Dispose();
        _nvml.Dispose();
    }

    private void RecoverUncleanShutdownIfNeeded()
    {
        int thawed = GhostCryoService.ThawAllFromCrashJournal();
        if (thawed > 0)
            AppLogger.Warn("Recovery", $"Thawed {thawed} Cryo-frozen process(es) from crash journal");
        HybridCpuCoreService.RestorePowerPolicyIfModified();

        var snap = _store.LoadRestoreSnapshot();
        var startupTopo = _topology.InspectTopology();
        bool hasActiveSnapshot = snap is { GhostModeActive: true };
        bool hasCloneProxy = startupTopo.HasVirtualCloneProxy;
        if (hasActiveSnapshot || hasCloneProxy)
        {
            string reason = hasActiveSnapshot && hasCloneProxy
                ? "active snapshot and virtual/OS clone proxy topology"
                : (hasActiveSnapshot ? "active snapshot" : "virtual/OS clone proxy topology");
            AppLogger.Warn("Recovery", $"Detected {reason} on startup; restoring physical displays");
            if (snap != null)
                TaskbarContinuityService.Restore(snap);
            ParkedTaskbarSuppressor.RestoreAllSecondaryTaskbars();
            LockScreenPolicyService.RestoreIfModified();
            bool ok = _topology.RestorePhysicalPrimary(snap, detachVdd: true, out string err);
            _wallpaperBridge.RestoreParkedMonitors();
            if (!ok && !string.IsNullOrWhiteSpace(err))
                AppLogger.Error("Recovery", $"RecoverUncleanShutdownIfNeeded failed: {err}");
            AddEvent(
                "Recovered displays",
                ok ? "Restored physical primary after unexpected shutdown" : $"Recovery check: {err}",
                highlight: true);
        }
        else if (!startupTopo.VddIsPrimary)
        {
            LockScreenPolicyService.RestoreIfModified();
        }
    }

    private void ApplyProtectionsFromTopology()
    {
        if (Settings.EnableMouseFence)
        {
            UpdateMouseFenceBounds();
            _mouseFence.Start();
        }
        if (Settings.EnableWindowShepherd)
        {
            UpdateShepherdBounds();
            _shepherd.Start();
            _shepherd.SweepAllWindows();
        }
    }

    private void UpdateMouseFenceBounds()
    {
        if (!CurrentTopology.VddBounds.IsEmpty && CurrentTopology.PhysicalBounds.Count > 0)
            _mouseFence.UpdateBounds(CurrentTopology.VddBounds, CurrentTopology.PhysicalBounds);
    }

    private void UpdateShepherdBounds()
    {
        if (CurrentTopology.VddBounds.IsEmpty || CurrentTopology.PhysicalPrimaryBounds.IsEmpty) return;
        var phys = CurrentTopology.PhysicalPrimaryBounds;
        var workArea = WindowShepherdService.GetWorkAreaForPoint(phys.CenterX, phys.CenterY, phys);
        _shepherd.UpdateBounds(CurrentTopology.VddBounds, CurrentTopology.PhysicalBounds, phys, workArea);
    }

    private string BuildStandbySubtitle()
    {
        var b = CurrentTopology.PhysicalPrimaryBounds;
        int hz = CurrentTopology.PhysicalPrimaryRefreshHz;
        if (!b.IsEmpty && hz > 0)
        {
            int count = CurrentTopology.PhysicalSnapshots.Count;
            string multi = count > 1 ? $" · {count} screens" : "";
            return $"Ready · {b.Width}×{b.Height} @ {hz} Hz{multi}";
        }
        return "Ready · Normal display mode";
    }

    private string BuildActiveSubtitle()
    {
        string shortDgpu = DxgiService.FormatShortGpuName(
            string.IsNullOrEmpty(CurrentDriverStatus.TargetDgpuName)
                ? LatestTelemetry.DgpuName
                : CurrentDriverStatus.TargetDgpuName);
        var activeVdds = CurrentTopology.VddMonitors.Where(v => v.IsActive).ToList();
        if (activeVdds.Count > 1)
        {
            string summary = string.Join(" + ", activeVdds.Select(v =>
                $"{v.Bounds.Width}×{v.Bounds.Height}@{(v.RefreshHz > 0 ? v.RefreshHz : 60)}"));
            return $"Running on {shortDgpu} · {summary}";
        }

        string hz = CurrentTopology.VddRefreshHz > 0 ? $"{CurrentTopology.VddRefreshHz} Hz" : "Active";
        return $"Running on {shortDgpu} · {CurrentTopology.VddBounds.Width}×{CurrentTopology.VddBounds.Height} @ {hz}";
    }

    private void StartTelemetryLoop()
    {
        lock (_telemetryInitLock)
        {
            if (_disposed) return;
            _telemetryTimer?.Dispose();
            _telemetryTimer = new System.Threading.Timer(_ =>
            {
                if (_disposed) return;
                try
                {
                    var sample = _telemetry.Sample();
                    LatestTelemetry = sample;
                    _boost.UpdateProcessGpuUsage(sample.ProcessGpuUsage);
                    _boost.UpdateDwmSharedGpuMb(sample.DwmSharedGpuMb);
                    _boost.SetGhostMirrorActive(_mirror.IsRunning || State is GhostState.Active or GhostState.Confirming);
                    EvaluateLiveNotifications(sample);
                    long nowTicks = Environment.TickCount64;
                    if (nowTicks - _lastWallpaperOcclusionCheckMs >= 2000)
                    {
                        _lastWallpaperOcclusionCheckMs = nowTicks;
                        _wallpaperBridge.UpdateDesktopOcclusionPause(GetInteractiveMonitorBounds(), Settings.EnableBackgroundGpuGovernor);
                        TryHandleWallpaperEngineRelaunchWhileEngaged();
                        if (State == GhostState.Standby &&
                            !_mirror.IsRunning &&
                            !CurrentTopology.VddIsPrimary &&
                            _wallpaperBridge.HasPendingParkedBackup())
                        {
                            _wallpaperBridge.RestoreParkedMonitors();
                        }
                    }
                    var (latMs, lost) = _mirror.GetAggregateLatencyAndLost();
                    _comparison.RecordTelemetrySample(sample, latMs, lost);
                    if (_mirror.IsRunning)
                        _comparison.RecordMonitorPerfSamples(BuildLiveMonitorFpsSamples());
                    if (_isCompareTabActive)
                    {
                        string mirrorSummary = _mirror.IsRunning ? _mirror.MirrorFpsSummary : "";
                        LatestComparison = _comparison.GetSnapshot(mirrorSummary, BuildStandbyMonitorPlaceholders());
                    }
                    if (_mirror.IsRunning || State is GhostState.Active or GhostState.Confirming)
                        AppendMirrorPerfSample(sample);
                    TelemetryUpdated?.Invoke();
                }
                catch { }
            }, null, 250, GetTelemetryPeriodMs());
        }
    }

    private IReadOnlyList<MonitorFpsSnapshot> BuildStandbyMonitorPlaceholders()
    {
        var physicals = OrderPhysicalMonitorsForDisplay(CurrentTopology.PhysicalSnapshots);
        if (physicals.Count == 0)
            return Array.Empty<MonitorFpsSnapshot>();

        var result = new List<MonitorFpsSnapshot>(physicals.Count);
        for (int i = 0; i < physicals.Count; i++)
        {
            var p = physicals[i];
            int hz = (int)DisplayLayoutCalculator.ComputeRoundedRefreshHz(p.RefreshNum, p.RefreshDen);
            string friendly = FormatMonitorDisplayTitle(i + 1, p);
            result.Add(new MonitorFpsSnapshot
            {
                DisplayNumber = i + 1,
                DisplayName = friendly,
                Width = (int)p.Width,
                Height = (int)p.Height,
                NativeRefreshHz = hz,
                IsLiveMirroring = false,
                IsHealthy = true
            });
        }
        return result;
    }

    private IReadOnlyList<MonitorFpsSnapshot> BuildLiveMonitorFpsSamples()
    {
        var channels = _mirror.GetChannelPerfSnapshots();
        if (channels.Count == 0)
            return Array.Empty<MonitorFpsSnapshot>();

        var physicals = OrderPhysicalMonitorsForDisplay(CurrentTopology.PhysicalSnapshots);
        var usedPhysIndices = new HashSet<int>();
        var result = new List<MonitorFpsSnapshot>(channels.Count);

        for (int i = 0; i < channels.Count; i++)
        {
            var c = channels[i];
            int matchedIdx = -1;
            for (int pi = 0; pi < physicals.Count; pi++)
            {
                if (usedPhysIndices.Contains(pi))
                    continue;
                int pHz = (int)DisplayLayoutCalculator.ComputeRoundedRefreshHz(physicals[pi].RefreshNum, physicals[pi].RefreshDen);
                if (physicals[pi].Width == c.Width && physicals[pi].Height == c.Height && pHz == c.TargetRefreshHz)
                {
                    matchedIdx = pi;
                    break;
                }
            }
            if (matchedIdx < 0 && i < physicals.Count && !usedPhysIndices.Contains(i))
                matchedIdx = i;
            if (matchedIdx >= 0)
                usedPhysIndices.Add(matchedIdx);

            string title = matchedIdx >= 0
                ? FormatMonitorDisplayTitle(i + 1, physicals[matchedIdx])
                : $"Display {i + 1}";

            result.Add(new MonitorFpsSnapshot
            {
                DisplayNumber = i + 1,
                DisplayName = title,
                VddDeviceName = c.VddDeviceName,
                BackendName = c.BackendName,
                Width = c.Width,
                Height = c.Height,
                NativeRefreshHz = c.TargetRefreshHz,
                VirtualRefreshHz = c.VirtualRefreshHz,
                LivePresentFps = c.PresentFps,
                LiveDesktopFps = c.DesktopFps,
                AvgLatencyMs = Math.Round(c.AvgCopyMs + c.AvgPresentMs, 2),
                AccessLostCount = c.AccessLostCount,
                IsLiveMirroring = true,
                IsHealthy = c.IsHealthy
            });
        }

        return result;
    }

    private static IReadOnlyList<PhysicalMonitorSnapshot> OrderPhysicalMonitorsForDisplay(IReadOnlyList<PhysicalMonitorSnapshot> snapshots)
    {
        if (snapshots.Count <= 1)
            return snapshots;

        return snapshots
            .OrderByDescending(m => m.IsInternal ? 1 : 0)
            .ThenBy(m => m.RelativeX)
            .ThenBy(m => m.RelativeY)
            .ThenBy(m => m.DevicePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string FormatMonitorDisplayTitle(int index, PhysicalMonitorSnapshot p)
    {
        if (p.IsInternal)
            return $"Display {index} · Internal Panel";
        string name = string.IsNullOrWhiteSpace(p.FriendlyName) ? "External Display" : p.FriendlyName.Trim();
        return $"Display {index} · {name}";
    }

    private void ResetMirrorPerfLog()
    {
        try
        {
            lock (_perfLogLock)
            {
                if (File.Exists(_perfLogPath) && new FileInfo(_perfLogPath).Length > 0)
                {
                    File.Copy(_perfLogPath, _perfPrevLogPath, overwrite: true);
                }
                string header = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] SESSION START · {BuildActiveSubtitle()}{Environment.NewLine}";
                File.WriteAllText(_perfLogPath, header);
            }
        }
        catch { }
    }

    private void AppendMirrorPerfSample(GpuTelemetrySnapshot t)
    {
        try
        {
            string chSummary = _mirror.GetChannelDiagnosticsSummary();
            if (string.IsNullOrEmpty(chSummary))
                chSummary = $"mode={Settings.GhostModeStyle}";
            string pcieTag = t.NvPcieMaxGen > 0
                ? $" Gen{t.NvPcieCurrGen}/{t.NvPcieMaxGen}x{t.NvPcieCurrWidth}"
                : "";
            string line = $"[{DateTime.Now:HH:mm:ss}] iDWM={t.IgpuDwm3D:0.0}% iTotal={t.IgpuTotal3D:0.0}% | dDWM={t.DgpuDwm3D:0.0}% dTotal={t.DgpuTotal3D:0.0}% | {t.NvPowerWatts:0.0}W {t.NvTempCelsius}C{pcieTag} | {chSummary}{Environment.NewLine}";
            string rotHeader = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] LOG ROTATED · {BuildActiveSubtitle()}{Environment.NewLine}";
            lock (_perfLogLock)
            {
                RollingLogWriter.AppendWithCap(
                    _perfLogPath,
                    _perfPrevLogPath,
                    line,
                    RollingLogWriter.DefaultMaxBytes,
                    rotHeader);
            }
        }
        catch { }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed || _transitionLock.CurrentCount == 0) return;
        if (State is GhostState.Standby or GhostState.DriverMissing)
        {
            RunOnUi(RefreshEnvironmentState);
        }
    }

    private void OnWindowRescued(string procName, string title)
    {
        string shortTitle = title.Length > 34 ? title[..34] + "…" : title;
        AddEvent($"Moved {procName} to panel", shortTitle, highlight: true);
        RaiseStateChanged();
    }

    private void OnCaptureExcludedWindowDetected(string procName, string title)
    {
        AddEvent(
            $"{procName} hidden by capture flag",
            "App sets WDA_EXCLUDEFROMCAPTURE · Hidden from DXGI Mirror",
            highlight: true);
        RaiseStateChanged();
    }

    private void OnGlassWindowBridged(string procName, string title)
    {
        AddEvent(
            $"{procName} Glass bridged",
            "Visible with live glass on physical panel",
            highlight: true);
        RaiseStateChanged();
    }

    private async void OnBatteryStateChanged(bool onBattery)
    {
        if (!_disposed)
            _boost.SetOnBattery(onBattery);

        if (!Settings.AutoPauseOnBattery || _disposed) return;

        if (onBattery)
        {
            if (State is GhostState.Active or GhostState.Confirming)
            {
                _pausedByBatteryFromActive = true;
                await DisableGhostModeAsync(GhostState.PausedBattery, "Paused on battery");
            }
        }
        else
        {
            if (State == GhostState.PausedBattery && _pausedByBatteryFromActive)
            {
                _pausedByBatteryFromActive = false;
                await EnableGhostModeAsync(isManual: false);
            }
        }
    }

    private async void OnGameStateChanged(bool inGame, string gameName)
    {
        if (!_disposed)
            _boost.SetFullscreenGameActive(inGame);

        if (!Settings.AutoPauseOnFullscreenGame || _disposed) return;

        if (inGame)
        {
            if (State is GhostState.Active or GhostState.Confirming)
            {
                _pausedByGameFromActive = true;
                await DisableGhostModeAsync(GhostState.PausedGame, $"Paused for {gameName}");
            }
        }
        else
        {
            if (State == GhostState.PausedGame && _pausedByGameFromActive)
            {
                _pausedByGameFromActive = false;
                await EnableGhostModeAsync(isManual: false);
            }
        }
    }

    private void OnSystemPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Suspend || _disposed) return;

        AppLogger.Info("Session", "System suspending");
        _boost.PrepareForSystemSuspend();
        SecureDesktopMirrorService.ClearActiveState();
        LockScreenPolicyService.RestoreIfModified();
        _fastLockBaselinePhysicals = null;
        _fastLockTargetsToMirror = null;
        if (State is GhostState.Active or GhostState.Confirming or GhostState.Activating ||
            _activeSnapshot != null ||
            CurrentTopology.VddIsPrimary)
        {
            _pausedByLockOrSuspend = true;
            _mirrorPausedForLock = false;
            var snap = _activeSnapshot ?? _store.LoadRestoreSnapshot();
            if (_transitionLock.CurrentCount == 0)
            {
                Interlocked.Exchange(ref _activatingSinceTick, 0);
                ConfirmationCancelled?.Invoke();
                if (snap != null) TaskbarContinuityService.Restore(snap);
                _topology.RestorePhysicalPrimary(snap, Settings.DetachVirtualDisplayWhenOff, out _);
                ParkedTaskbarSuppressor.RestoreAllSecondaryTaskbars();
                _wallpaperBridge.RestoreParkedMonitors();
                _watchdog.SignalCleanRevert();
                _activeSnapshot = null;
                State = GhostState.PausedLock;
                StatusSubtitle = "Paused for sleep · Physical display active";
                AddEvent("Paused for sleep", "Restored physical primary immediately before suspend", highlight: false);
                RaiseStateChanged();
                _ = Task.Run(() =>
                {
                    try
                    {
                        _mirror.Stop(restoreWindowsToPhysical: false);
                        _mouseFence.Stop();
                    }
                    catch { }
                });
                RunOnUi(() => _shepherd.Stop());
                return;
            }

            _mirror.Stop();
            _mouseFence.Stop();
            _shepherd.Stop();
            if (snap != null) TaskbarContinuityService.Restore(snap);
            _topology.RestorePhysicalPrimary(snap, Settings.DetachVirtualDisplayWhenOff, out _);
            _wallpaperBridge.RestoreParkedMonitors();
            _watchdog.SignalCleanRevert();
            _activeSnapshot = null;
            State = GhostState.PausedLock;
            StatusSubtitle = "Paused for sleep · Physical display active";
            AddEvent("Paused for sleep", "Restored physical primary before suspend", highlight: false);
            RaiseStateChanged();
        }
    }

    private Task<bool> FastLockForSessionAsync(string reason) => Task.Run(async () =>
    {
        await _transitionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _pausedByLockOrSuspend || State is not (GhostState.Active or GhostState.Confirming))
                return false;

            var swTotal = Stopwatch.StartNew();
            var swPhase = Stopwatch.StartNew();
            ConfirmationCancelled?.Invoke();

            var snap = _activeSnapshot ?? _store.LoadRestoreSnapshot();
            var baselinePhysicals = snap?.PhysicalMonitors is { Count: > 0 }
                ? snap.PhysicalMonitors.ToList()
                : CurrentTopology.PhysicalSnapshots.ToList();
            bool useMirror = !string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase);
            var targetsToMirror = DisplayLayoutCalculator.SelectMonitorsToMirror(
                baselinePhysicals,
                mirrorAllIgpu: useMirror && Settings.MirrorAllIgpuDisplays);

            _fastLockBaselinePhysicals = baselinePhysicals;
            _fastLockTargetsToMirror = targetsToMirror.ToList();
            _fastLockUsedMirror = useMirror && (_mirror.IsRunning || (snap?.MirrorPairs.Count > 0));

            if (_mirror.IsRunning)
                _mirror.Stop(restoreWindowsToPhysical: true);
            long mirrorStopMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            bool restored = _topology.RestorePhysicalPrimary(snap, detachVdd: false, out var lockErr);
            long restoreMs = swPhase.ElapsedMilliseconds;

            if (!restored)
            {
                AppLogger.Warn("Session", $"FastLock RestorePhysicalPrimary failed: {lockErr}");
                if (lockErr.Contains("code 5", StringComparison.OrdinalIgnoreCase) ||
                    !Win32Native.IsUserInputDesktopAccessible())
                {
                    ArmPendingTopologyRestore(snap, detachVdd: false, GhostState.PausedLock, reason);
                }
                return false;
            }

            CancelPendingTopologyRestore();
            SecureDesktopMirrorService.ClearActiveState();
            LockScreenPolicyService.RestoreIfModified();

            _pausedByLockOrSuspend = true;
            _mouseFence.Stop();
            RunOnUi(() => _shepherd.Stop());
            _watchdog.SignalCleanRevert();
            _activeSnapshot = null;
            State = GhostState.PausedLock;
            StatusSubtitle = "Paused on lock · Physical display active";
            RaiseStateChanged();

            AppLogger.Info("Timing", $"FastLock total={swTotal.ElapsedMilliseconds}ms (mirrorStop={mirrorStopMs}ms, restoreSdc={restoreMs}ms, reason='{reason}')");
            return true;
        }
        finally
        {
            _transitionLock.Release();
        }
    });

    private Task FastUnlockResumeAsync() => Task.Run(async () =>
    {
        bool needFallbackEnable = false;
        await _transitionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !_pausedByLockOrSuspend)
                return;

            _pausedByLockOrSuspend = false;

            if (!Settings.AutoResumeAfterUnlock)
            {
                _fastLockBaselinePhysicals = null;
                _fastLockTargetsToMirror = null;
                if (Settings.DetachVirtualDisplayWhenOff)
                {
                    var snap = _store.LoadRestoreSnapshot();
                    _topology.RestorePhysicalPrimary(snap, detachVdd: true, out _);
                }
                CurrentTopology = _topology.InspectTopology();
                State = GhostState.Standby;
                StatusSubtitle = BuildStandbySubtitle();
                RaiseStateChanged();
                _ = Task.Run(() =>
                {
                    if (_disposed) return;
                    CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                    RaiseStateChanged();
                });
                return;
            }

            var swTotal = Stopwatch.StartNew();
            var swPhase = Stopwatch.StartNew();
            await Task.Delay(80).ConfigureAwait(false);
            if (_disposed) return;
            long settleMs = swPhase.ElapsedMilliseconds;
            swPhase.Restart();

            var baseline = _fastLockBaselinePhysicals;
            var targets = _fastLockTargetsToMirror;
            bool useMirror = _fastLockUsedMirror;
            _fastLockBaselinePhysicals = null;
            _fastLockTargetsToMirror = null;

            if (!useMirror || baseline is not { Count: > 0 } || targets is not { Count: > 0 })
            {
                needFallbackEnable = true;
            }
            else
            {
                CurrentTopology = _topology.InspectTopology();
                if (!DisplayLayoutCalculator.DoPhysicalTopologiesMatch(baseline, CurrentTopology.PhysicalSnapshots))
                {
                    AppLogger.Info("Session", "Physical display topology changed while locked — running full Ghost enable");
                    needFallbackEnable = true;
                }
                else
                {
                    var fastFallback = new DisplaySnapshot
                    {
                        GhostModeActive = true,
                        PhysicalPrimaryDevicePath = CurrentTopology.PhysicalPrimaryDevicePath,
                        PhysicalMonitors = baseline.ToList()
                    };
                    using var fastDeadman = ArmActivationDeadmanTimer(fastFallback);
                    _watchdog.StartForActiveSession();
                    using var autoHideGuard = TaskbarContinuityService.BeginAutoHideTopologyGuard();

                    bool activated = _topology.ActivateGhostMultiMirror(baseline, targets, out var snap, out var error);
                    long activateMs = swPhase.ElapsedMilliseconds;
                    swPhase.Restart();

                    if (!activated || snap == null)
                    {
                        fastDeadman.Disarm();
                        _watchdog.SignalCleanRevert();
                        AppLogger.Warn("Session", $"FastUnlock ActivateGhostMultiMirror fell back: {error}");
                        needFallbackEnable = true;
                    }
                    else
                    {
                        CancelPendingTopologyRestore();
                        _activeSnapshot = snap;
                        CurrentTopology = _topology.InspectTopology();
                        long topoMs = swPhase.ElapsedMilliseconds;
                        swPhase.Restart();

                        bool mirrorStarted = _mirror.Start(CurrentTopology, snap.MirrorPairs, Settings.EnableGlassAppBridge);
                        long mirrorMs = swPhase.ElapsedMilliseconds;

                        if (fastDeadman.WasTriggered)
                            return;

                        fastDeadman.Disarm();

                        if (mirrorStarted)
                        {
                            if (!Settings.RevertDisplayOnLock &&
                                !string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase))
                            {
                                LockScreenPolicyService.EnableSkipLockCurtain();
                            }
                            PublishLockMirrorStateAsync(forcePreferDxgi: true);
                            ResetMirrorPerfLog();
                            if (!CurrentTopology.VddBounds.IsEmpty)
                                EnsureWindowOnPhysicalRequested?.Invoke(CurrentTopology.VddBounds);
                            ScheduleSuppressParkedWallpapers(snap);
                            ScheduleOptimizeNotchPixelGlass(allowRestartIfRunningOnIgpu: true);

                            State = GhostState.Active;
                            StatusSubtitle = BuildActiveSubtitle();
                            RaiseStateChanged();

                            AppLogger.Info("Timing", $"FastUnlock total={swTotal.ElapsedMilliseconds}ms (settle={settleMs}ms, activateSdc={activateMs}ms, topo={topoMs}ms, mirrorStart={mirrorMs}ms)");

                            _ = Task.Run(() =>
                            {
                                if (_disposed) return;
                                CurrentDriverStatus = _vdd.GetStatus(CurrentTopology, Settings.MirrorAllIgpuDisplays);
                                RaiseStateChanged();
                            });
                        }
                        else
                        {
                            _watchdog.SignalCleanRevert();
                            AppLogger.Warn("Session", $"FastUnlock Mirror.Start failed: {_mirror.LastError}; falling back");
                            needFallbackEnable = true;
                        }
                    }
                }
            }
        }
        finally
        {
            _transitionLock.Release();
        }

        if (needFallbackEnable && !_disposed)
        {
            AppLogger.Info("Session", "Session unlocked — falling back to full EnableGhostModeAsync");
            await EnableGhostModeAsync(isManual: false).ConfigureAwait(false);
        }
    });

    private async Task ResumeDefaultMirrorAfterUnlockAsync(string trigger)
    {
        var swResume = Stopwatch.StartNew();
        _mirrorPausedForLock = false;

        await Task.Delay(180).ConfigureAwait(false);
        if (_disposed) return;

        CurrentTopology = _topology.InspectTopology();
        if (CurrentTopology.VddIsPrimary)
        {
            if (!_mirror.IsRunning)
            {
                var snap = _activeSnapshot ?? _store.LoadRestoreSnapshot();
                bool started = _mirror.Start(
                    CurrentTopology,
                    snap?.MirrorPairs,
                    Settings.EnableGlassAppBridge,
                    moveWindowsOnStart: false);

                if (!started)
                {
                    await Task.Delay(300).ConfigureAwait(false);
                    if (_disposed) return;
                    CurrentTopology = _topology.InspectTopology();
                    if (CurrentTopology.VddIsPrimary && !_mirror.IsRunning)
                    {
                        started = _mirror.Start(
                            CurrentTopology,
                            snap?.MirrorPairs,
                            Settings.EnableGlassAppBridge,
                            moveWindowsOnStart: false);
                    }
                }

                if (started || _mirror.IsRunning)
                {
                    PublishLockMirrorStateAsync(waitForInstall: false, forcePreferDxgi: true);
                    ResetMirrorPerfLog();
                    AppLogger.Info("Timing", $"UnlockResumeMirror ({trigger}) total={swResume.ElapsedMilliseconds}ms");
                    RaiseStateChanged();
                    return;
                }

                AppLogger.Error("Session", $"Mirror resume failed twice after {trigger} ({_mirror.LastError}); reverting to physical display to prevent dark/frozen screen");
                await DisableGhostModeAsync(GhostState.Standby, "Mirror resume failed after unlock — restored physical display").ConfigureAwait(false);
                return;
            }

            PublishLockMirrorStateAsync(waitForInstall: false, forcePreferDxgi: true);
            RaiseStateChanged();
            return;
        }

        AppLogger.Warn("Session", $"After {trigger}, VDD is no longer primary (VddIsPrimary=False); recovering display topology");
        if (Settings.AutoResumeAfterUnlock)
        {
            _activeSnapshot = null;
            State = GhostState.Standby;
            await EnableGhostModeAsync(isManual: false).ConfigureAwait(false);
        }
        else
        {
            await DisableGhostModeAsync(GhostState.Standby, "Display topology reset while locked").ConfigureAwait(false);
        }
    }

    private async void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (_disposed) return;

        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _boost.PrepareForSessionTransition("Session lock");
            if (State is GhostState.Active or GhostState.Confirming && !_pausedByLockOrSuspend)
            {
                bool serviceReady = _lockMirrorServiceReady || SecureDesktopMirrorService.IsServiceRunning();
                if (!serviceReady &&
                    !Settings.RevertDisplayOnLock &&
                    !string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase))
                {
                    for (int attempt = 0; attempt < 6 && !serviceReady; attempt++)
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                        serviceReady = _lockMirrorServiceReady || SecureDesktopMirrorService.IsServiceRunning();
                    }
                }
                _lockMirrorServiceReady = serviceReady;

                bool keepEngagedOnLock =
                    !Settings.RevertDisplayOnLock &&
                    !string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase) &&
                    serviceReady;

                AppLogger.Info("Session", $"SessionLock decision keepEngaged={keepEngagedOnLock} revertOnLock={Settings.RevertDisplayOnLock} serviceReady={serviceReady}");

                if (keepEngagedOnLock)
                {
                    await Task.Run(() =>
                    {
                        LockScreenPolicyService.EnableSkipLockCurtain();
                        PublishLockMirrorStateAsync(waitForInstall: false, forcePreferDxgi: true);
                        if (_mirror.IsRunning)
                        {
                            _mirror.Stop(restoreWindowsToPhysical: false, preserveIddHeartbeat: true);
                            _mirrorPausedForLock = true;
                            AppLogger.Info("Timing", "LockKeepEngagedMirrorStopped: Default mirror cleanly stopped for Winlogon handoff; topology kept engaged");
                        }
                    }).ConfigureAwait(false);
                }
                else
                {
                    if (!Settings.RevertDisplayOnLock)
                        AppLogger.Warn("Session", "GhostDisplayLockMirror service unavailable; falling back to temporary revert on lock screen");
                    await FastLockForSessionAsync("Paused on lock").ConfigureAwait(false);
                }
            }
            else if (_mirror.IsRunning)
            {
                _ = Task.Run(() => _mirror.Stop(restoreWindowsToPhysical: false));
            }
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _boost.PrepareForSessionTransition("Session unlock");
            if (_mirrorPausedForLock)
            {
                await ResumeDefaultMirrorAfterUnlockAsync("SessionUnlock").ConfigureAwait(false);
            }
            else if (_pausedByLockOrSuspend)
            {
                await FastUnlockResumeAsync().ConfigureAwait(false);
            }
            else if (State == GhostState.Active && !_mirror.IsRunning)
            {
                await ResumeDefaultMirrorAfterUnlockAsync("SessionUnlock-Active").ConfigureAwait(false);
            }
        }
        else if (e.Reason == SessionSwitchReason.ConsoleDisconnect)
        {
            if (State is GhostState.Active or GhostState.Confirming)
            {
                await Task.Run(() =>
                {
                    if (_mirror.IsRunning)
                        _mirror.Stop(restoreWindowsToPhysical: false, preserveIddHeartbeat: true);
                    if (!_pausedByLockOrSuspend)
                        _mirrorPausedForLock = true;
                    SecureDesktopMirrorService.ClearActiveState();
                    LockScreenPolicyService.RestoreIfModified();
                    AppLogger.Info("Session", "ConsoleDisconnect: stopped Default mirror and cleared lock mirror state while another Windows user is active");
                }).ConfigureAwait(false);
            }
        }
        else if (e.Reason == SessionSwitchReason.ConsoleConnect)
        {
            if (State is GhostState.Active or GhostState.Confirming && _mirrorPausedForLock)
            {
                await Task.Delay(200).ConfigureAwait(false);
                if (_disposed) return;

                if (!Win32Native.IsUserInputDesktopAccessible())
                {
                    await Task.Run(() =>
                    {
                        if (!Settings.RevertDisplayOnLock &&
                            !string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase))
                        {
                            LockScreenPolicyService.EnableSkipLockCurtain();
                        }
                        PublishLockMirrorStateAsync(waitForInstall: false, forcePreferDxgi: true);
                        AppLogger.Info("Session", "ConsoleConnect: re-armed Winlogon lock mirror for returning user");
                    }).ConfigureAwait(false);
                }
                else if (!_mirror.IsRunning)
                {
                    await ResumeDefaultMirrorAfterUnlockAsync("ConsoleConnect").ConfigureAwait(false);
                }
            }
        }
    }

    public bool TryRelaunchAsAdministrator()
    {
        if (IsProcessElevated)
            return true;

        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--elevate-wait",
                UseShellExecute = true,
                Verb = "runas"
            };

            var started = Process.Start(psi);
            if (started == null)
                return false;

            AppLogger.Info("App", "Relaunching GhostDisplay elevated via UAC");
            RestartAsAdminRequested?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("App", $"UAC elevation cancelled or failed: {ex.Message}");
            return false;
        }
    }

    private void TriggerAutoEngageBoostIfEnabled()
    {
        if (_disposed || !Settings.AutoOptimizeOnEngage)
            return;

        long now = Environment.TickCount64;
        if (now - _lastEngageBoostMs < 5000)
            return;
        _lastEngageBoostMs = now;

        _ = Task.Run(() =>
        {
            if (_disposed) return;
            try
            {
                string shortDgpu = DxgiService.FormatShortGpuName(CurrentDriverStatus.TargetDgpuName);
                var (_, notchRestart) = _gpuPrefs.SanitizeHybridCompositorOverrides(_store);
                if (notchRestart)
                {
                    NotifyActionRequired(
                        "notch-hybrid-restart",
                        "Cleaned cross-adapter NotchPixel override",
                        "Restart NotchPixel once to drop idle iGPU/dGPU usage.");
                }
                var (offCount, offNames) = _gpuPrefs.OffloadPendingToRtx(_store);
                CurrentOffloadSummary = _gpuPrefs.GetSummary(_store);
                if (offCount > 0)
                {
                    var runningPending = new List<string>();
                    foreach (var n in offNames)
                    {
                        try
                        {
                            var procs = Process.GetProcessesByName(n);
                            bool anyRunning = procs.Length > 0;
                            foreach (var p in procs) p.Dispose();
                            if (anyRunning) runningPending.Add(n);
                        }
                        catch { }
                    }

                    if (runningPending.Count > 0)
                    {
                        lock (_alertsLock)
                        {
                            foreach (var rn in runningPending)
                                _justRoutedAppsThisSession.Add(rn);
                        }
                        string sampleNames = string.Join(", ", runningPending.Take(3));
                        NotifyActionRequired(
                            "gpu-offload-restart",
                            $"GPU route updated -> {shortDgpu}",
                            $"Restart {sampleNames} once to move rendering off Intel UHD onto {shortDgpu}.");
                    }
                    else
                    {
                        AddEvent($"Auto-routed {offCount} app(s) to {shortDgpu}", string.Join(", ", offNames.Take(4)), highlight: false);
                    }
                }

                Win32Native.BoostWudfHostProcesses(true);
                if (Settings.EnableMemoryGovernor && _boost.LatestSnapshot.RamAvailableGb > 0 && _boost.LatestSnapshot.RamAvailableGb < 0.45)
                {
                    var memRes = _boost.ExecuteReclaim(deepStandby: false, isManual: false, reasonOverride: "Engage Critical RAM Guard", bypassCooldown: false);
                    LatestBoostSnapshot = _boost.LatestSnapshot;
                    if (memRes.ReclaimedMb + memRes.CombinedMb >= 15.0)
                        AddEvent("Auto-Boost on Engage", memRes.Summary, highlight: true);
                }

                BoostUpdated?.Invoke();
                RaiseStateChanged();
            }
            catch { }
        });
    }

    private static readonly HashSet<string> NonRoutableIgpuSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "csrss", "system", "idle", "audiodg", "wudfhost", "ghostdisplay.app",
        "svchost", "sihost", "fontdrvhost", "winlogon", "wininit", "lsass", "services"
    };

    private void NotifyActionRequired(string topicKey, string title, string subtitle, bool isWarning = false)
    {
        if (_disposed) return;

        UpsertNotification(new AppNotificationItem
        {
            Id = $"event:{topicKey}",
            Category = isWarning ? "Warning" : "System",
            Title = title,
            Detail = subtitle,
            Severity = isWarning ? NotificationSeverity.Warning : NotificationSeverity.Info,
            ActionKind = NotificationActionKind.None,
            Timestamp = DateTime.Now
        }, raiseToast: false);

        long now = Environment.TickCount64;
        lock (_notifyLock)
        {
            if (_notificationCooldowns.TryGetValue(topicKey, out long lastMs) && (now - lastMs) < 1_800_000)
                return;
            _notificationCooldowns[topicKey] = now;
        }

        AddEvent(title, subtitle, highlight: true);
        if (Settings.EnableSmartNotifications)
            NotificationRequested?.Invoke(title, subtitle, isWarning);
    }

    private void UpsertNotification(AppNotificationItem item, bool raiseToast = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(item.Id))
            return;

        bool addedOrChanged = false;
        lock (_alertsLock)
        {
            if (_dismissedAlertIds.Contains(item.Id))
                return;

            int idx = _notifications.FindIndex(n => string.Equals(n.Id, item.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                var prev = _notifications[idx];
                bool meaningfulChange =
                    !string.Equals(prev.Title, item.Title, StringComparison.Ordinal) ||
                    prev.ActionKind != item.ActionKind;
                _notifications[idx] = item with { IsRead = meaningfulChange ? false : prev.IsRead, Timestamp = meaningfulChange ? item.Timestamp : prev.Timestamp };
                addedOrChanged = meaningfulChange || !string.Equals(prev.Detail, item.Detail, StringComparison.Ordinal);
            }
            else
            {
                _notifications.Insert(0, item);
                if (_notifications.Count > 30)
                    _notifications.RemoveRange(30, _notifications.Count - 30);
                addedOrChanged = true;
            }
        }

        if (raiseToast && addedOrChanged && Settings.EnableSmartNotifications)
        {
            long now = Environment.TickCount64;
            bool allowToast;
            lock (_notifyLock)
            {
                if (_notificationCooldowns.TryGetValue(item.Id, out long lastMs) && (now - lastMs) < 600_000)
                {
                    allowToast = false;
                }
                else
                {
                    _notificationCooldowns[item.Id] = now;
                    allowToast = true;
                }
            }
            if (allowToast)
            {
                AddEvent(item.Title, item.Detail, highlight: item.Severity != NotificationSeverity.Info);
                NotificationRequested?.Invoke(item.Title, item.Detail, item.Severity == NotificationSeverity.Warning);
            }
        }

        if (addedOrChanged)
            NotificationsChanged?.Invoke();
    }

    private void RemoveNotificationById(string id)
    {
        bool removed;
        lock (_alertsLock)
        {
            removed = _notifications.RemoveAll(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
        }
        if (removed)
            NotificationsChanged?.Invoke();
    }

    private void RemoveNotificationsByPrefix(string prefix)
    {
        bool removed;
        lock (_alertsLock)
        {
            removed = _notifications.RemoveAll(n => n.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) > 0;
        }
        if (removed)
            NotificationsChanged?.Invoke();
    }

    private void EvaluateLiveNotifications(GpuTelemetrySnapshot sample)
    {
        if (_disposed)
            return;

        string shortIgpu = DxgiService.FormatShortGpuName(sample.IgpuName);
        string rawDgpu = string.IsNullOrEmpty(CurrentDriverStatus.TargetDgpuName)
            ? sample.DgpuName
            : CurrentDriverStatus.TargetDgpuName;
        string shortDgpu = DxgiService.FormatShortGpuName(rawDgpu);
        bool ghostActive = _mirror.IsRunning || State is GhostState.Active or GhostState.Confirming;
        double leakThreshold = ghostActive ? 3.0 : 8.0;

        string? topLeakerDesc = null;
        string? glassOverlayName = null;

        foreach (var (pid, pct) in sample.IgpuProcessUsage.OrderByDescending(kv => kv.Value))
        {
            if (pct < leakThreshold)
                break;

            string procName = "";
            try
            {
                using var proc = Process.GetProcessById(pid);
                procName = proc.ProcessName;
            }
            catch { }

            if (string.IsNullOrWhiteSpace(procName) || NonRoutableIgpuSystemProcesses.Contains(procName))
                continue;

            topLeakerDesc ??= $"{procName} ({pct:0.0}%)";

            if (!Win32Native.TryGetProcessImagePath((uint)pid, out string? exePath) ||
                string.IsNullOrWhiteSpace(exePath) ||
                !File.Exists(exePath))
            {
                continue;
            }

            if (GpuPreferenceMath.IsPhysicalPanelOverlayKey(exePath))
            {
                glassOverlayName ??= procName;
                continue;
            }

            if (_gpuPrefs.IsExeRoutedToHighPerf(exePath))
            {
                UpsertNotification(new AppNotificationItem
                {
                    Id = $"igpu-leak-restart:{procName}",
                    Category = "Graphics",
                    Title = $"{procName} is still using built-in graphics ({pct:0.0}%)",
                    Detail = $"Already set to {shortDgpu} · Restart {procName} once to finish switching.",
                    Severity = NotificationSeverity.Warning,
                    ActionKind = NotificationActionKind.RestartProcess,
                    ActionLabel = $"Restart {procName}",
                    ActionTargetPath = exePath,
                    ActionTargetPid = pid,
                    Timestamp = DateTime.Now
                }, raiseToast: ghostActive);
            }
            else
            {
                UpsertNotification(new AppNotificationItem
                {
                    Id = $"igpu-leak:{procName}",
                    Category = "Graphics",
                    Title = $"{procName} is using built-in graphics ({pct:0.0}%)",
                    Detail = $"This app is slowing things down · Switch it to {shortDgpu} (restart {procName} once).",
                    Severity = NotificationSeverity.Warning,
                    ActionKind = NotificationActionKind.RouteProcessToDgpu,
                    ActionLabel = $"Use {shortDgpu}",
                    ActionTargetPath = exePath,
                    ActionTargetPid = pid,
                    Timestamp = DateTime.Now
                }, raiseToast: ghostActive);
            }
        }

        if (ghostActive && Settings.EnableGlassAppBridge && sample.IgpuDwm3D >= 20.0 && !string.IsNullOrEmpty(glassOverlayName))
        {
            UpsertNotification(new AppNotificationItem
            {
                Id = "warn-glass-overlay-igpu",
                Category = "Graphics",
                Title = $"{glassOverlayName} glass overlay is using built-in graphics ({sample.IgpuTotal3D:0.0}%)",
                Detail = "Live glass overlays disable DirectFlip on the panel. Turn off 'Show Glass Overlays' on Home or close the overlay for 0% iGPU.",
                Severity = NotificationSeverity.Warning,
                ActionKind = NotificationActionKind.None,
                Timestamp = DateTime.Now
            }, raiseToast: false);
        }
        else if (!ghostActive || !Settings.EnableGlassAppBridge || sample.IgpuDwm3D < 12.0)
        {
            RemoveNotificationById("warn-glass-overlay-igpu");
        }

        EvaluatePreEngageDwmSpikeAlert(sample, ghostActive, shortDgpu, glassOverlayName, topLeakerDesc);
        EvaluatePcieLinkHealthAlert(sample, shortDgpu, ghostActive);

        LatestIgpuLeakSummary = topLeakerDesc ?? "No apps using built-in graphics";

        RemoveNotificationById("info-optimus-scanout");

        var off = CurrentOffloadSummary;
        if (off.PendingCount > 0)
        {
            string names = string.Join(", ", off.PendingNames.Take(4));
            UpsertNotification(new AppNotificationItem
            {
                Id = "rec-offload-pending",
                Category = "Graphics",
                Title = $"Move {off.PendingCount} app(s) to {shortDgpu}",
                Detail = $"Apps ready to switch: {names}",
                Severity = NotificationSeverity.Recommendation,
                ActionKind = NotificationActionKind.OffloadAllPendingApps,
                ActionLabel = $"Move All ({off.PendingCount})",
                Timestamp = DateTime.Now
            }, raiseToast: false);
        }
        else
        {
            RemoveNotificationById("rec-offload-pending");
        }

        int ramThresh = Math.Clamp(Settings.MemoryTrimThresholdPercent, 70, 92);
        int alertRamThresh = Settings.EnableMemoryGovernor ? Math.Max(92, ramThresh) : ramThresh;
        if (sample.RamUsagePercent >= alertRamThresh)
        {
            UpsertNotification(new AppNotificationItem
            {
                Id = "rec-high-ram",
                Category = "Memory",
                Title = $"Memory is getting full ({sample.RamUsagePercent}% · {sample.RamUsedGb:0.0} GB)",
                Detail = "Click Free RAM to clear unused background memory.",
                Severity = NotificationSeverity.Recommendation,
                ActionKind = NotificationActionKind.ReclaimMemory,
                ActionLabel = "Free RAM",
                Timestamp = DateTime.Now
            }, raiseToast: false);
        }
        else if (sample.RamUsagePercent <= alertRamThresh - 5)
        {
            RemoveNotificationById("rec-high-ram");
        }

        var boost = LatestBoostSnapshot;
        if (boost.ConflictingCleaners.Count > 0)
        {
            string cleanerNames = string.Join(", ", boost.ConflictingCleaners.Take(3).Select(c => c.Name));
            UpsertNotification(new AppNotificationItem
            {
                Id = "rec-cleaners",
                Category = "Cleanup",
                Title = $"Remove {boost.ConflictingCleaners.Count} conflicting memory cleaner app(s)",
                Detail = $"Found: {cleanerNames} · Conflicts with Ghost Display memory saver.",
                Severity = NotificationSeverity.Recommendation,
                ActionKind = NotificationActionKind.RemoveConflictingCleaners,
                ActionLabel = "Remove",
                Timestamp = DateTime.Now
            }, raiseToast: false);
        }
        else
        {
            RemoveNotificationById("rec-cleaners");
        }

        int runningBloat = boost.BloatServices.Count(b => b.IsRunning);
        if (runningBloat > 0 && !IsProcessElevated)
        {
            UpsertNotification(new AppNotificationItem
            {
                Id = "rec-bloat",
                Category = "Background",
                Title = $"Pause {runningBloat} background service(s)",
                Detail = "Safely pause unnecessary background telemetry services to free CPU & RAM.",
                Severity = NotificationSeverity.Recommendation,
                ActionKind = NotificationActionKind.QuietBloatServices,
                ActionLabel = "Pause Services",
                Timestamp = DateTime.Now
            }, raiseToast: false);
        }
        else
        {
            RemoveNotificationById("rec-bloat");
        }

        var drv = CurrentDriverStatus;
        if (drv.DriverInstalled && drv.NeedsConfigUpdate)
        {
            UpsertNotification(new AppNotificationItem
            {
                Id = "rec-vdd-config",
                Category = "Display",
                Title = $"Display driver needs quick setup ({shortDgpu})",
                Detail = "Click Setup Driver so Ghost Display can match your screen resolution and Hz.",
                Severity = NotificationSeverity.Recommendation,
                ActionKind = NotificationActionKind.ConfigureVddDriver,
                ActionLabel = "Setup Driver",
                Timestamp = DateTime.Now
            }, raiseToast: false);
        }
        else
        {
            RemoveNotificationById("rec-vdd-config");
        }

        EvaluateObsParkedCaptureAlert(shortDgpu, ghostActive);
    }

    private void EvaluateObsParkedCaptureAlert(string shortDgpu, bool ghostActive)
    {
        if (Volatile.Read(ref _obsFixInProgress) != 0)
            return;

        bool obsRunning = false;
        try
        {
            var procs = Process.GetProcessesByName("obs64");
            obsRunning = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
        }
        catch { }

        long nowMs = Environment.TickCount64;
        if (obsRunning || ghostActive || nowMs - _lastObsSceneScanMs >= 15_000)
        {
            if (nowMs - _lastObsSceneScanMs >= 15_000 || obsRunning)
            {
                _lastObsSceneScanMs = nowMs;
                _cachedObsHasParkedCapture = ScanObsScenesForParkedPhysicalCapture();
            }
        }

        if (_cachedObsHasParkedCapture)
        {
            string? activeVddPath = CurrentTopology.VddMonitors
                .FirstOrDefault(v => v.IsActive && !string.IsNullOrWhiteSpace(v.DevicePath))?.DevicePath;
            if (string.IsNullOrWhiteSpace(activeVddPath) && !string.IsNullOrWhiteSpace(CurrentTopology.VddDevicePath))
                activeVddPath = CurrentTopology.VddDevicePath;

            bool canFixNow = !string.IsNullOrWhiteSpace(activeVddPath);
            string detail = canFixNow
                ? (obsRunning
                    ? $"OBS is capturing the wrong screen and causing stutter. Click Fix OBS — Ghost Display will close OBS, switch it to {shortDgpu}, and reopen it automatically."
                    : $"OBS is set to capture the wrong screen. Click Fix OBS to switch it to {shortDgpu}.")
                : $"Turn On Ghost Mode first, then click Fix OBS to point OBS at your {shortDgpu} screen.";

            UpsertNotification(new AppNotificationItem
            {
                Id = "warn-obs-parked-capture",
                Category = "OBS Fix",
                Title = "OBS is recording the slow screen (causes lag & stutter)",
                Detail = detail,
                Severity = NotificationSeverity.Warning,
                ActionKind = canFixNow ? NotificationActionKind.FixObsCaptureTarget : NotificationActionKind.None,
                ActionLabel = canFixNow ? "Fix OBS" : "",
                ActionTargetPath = activeVddPath,
                Timestamp = DateTime.Now
            }, raiseToast: ghostActive && obsRunning);
        }
        else
        {
            RemoveNotificationById("warn-obs-parked-capture");
        }
    }

    private void EvaluatePreEngageDwmSpikeAlert(
        GpuTelemetrySnapshot sample,
        bool ghostActive,
        string shortDgpu,
        string? glassOverlayName,
        string? topLeakerDesc)
    {
        if (!ghostActive || _ghostActivatedUtc == DateTime.MinValue)
        {
            _sustainedDwmSpikeTicks = 0;
            RemoveNotificationsByPrefix("dwm-blur-restart:");
            return;
        }

        if ((DateTime.UtcNow - _ghostActivatedUtc).TotalSeconds < 4.0)
            return;

        if (sample.IgpuDwm3D < 6.0)
        {
            _sustainedDwmSpikeTicks = 0;
            RemoveNotificationsByPrefix("dwm-blur-restart:");
            return;
        }

        if (sample.IgpuDwm3D < 12.0 || !string.IsNullOrEmpty(glassOverlayName) || !string.IsNullOrEmpty(topLeakerDesc))
            return;

        _sustainedDwmSpikeTicks++;
        if (_sustainedDwmSpikeTicks < 2)
            return;

        var visibleApps = GpuPreferenceService.GetVisibleDesktopApps(includeMinimized: false);
        if (visibleApps.Count == 0)
            return;

        HashSet<string> justRouted;
        HashSet<string> alreadyRestarted;
        lock (_alertsLock)
        {
            justRouted = new HashSet<string>(_justRoutedAppsThisSession, StringComparer.OrdinalIgnoreCase);
            alreadyRestarted = new HashSet<string>(_restartedPreEngageAppsThisSession, StringComparer.OrdinalIgnoreCase);
        }

        var mapped = new List<GpuPreferenceMath.PreEngageWindowCandidate>(visibleApps.Count);
        foreach (var w in visibleApps)
        {
            if (alreadyRestarted.Contains(w.ExePath))
                continue;

            bool startedBeforeEngage = w.StartTimeUtc.HasValue && w.StartTimeUtc.Value < _ghostActivatedUtc;
            bool wasJustRouted = justRouted.Contains(w.ProcessName) || justRouted.Contains(w.ExePath);
            mapped.Add(new GpuPreferenceMath.PreEngageWindowCandidate(
                w.Pid,
                w.ProcessName,
                w.ExePath,
                w.IsForeground,
                w.HasDwmBackdropOrLayered,
                startedBeforeEngage,
                wasJustRouted,
                w.ZOrderRank,
                w.WindowArea));
        }

        var ranked = GpuPreferenceMath.SelectPreEngageDwmSpikeCandidates(mapped);
        if (ranked.Count == 0)
            return;

        var top = ranked[0];
        if (!_gpuPrefs.IsExeRoutedToHighPerf(top.ExePath))
        {
            var (updated, _, _) = _gpuPrefs.RouteSingleProcessToDgpu(_store, top.Pid, top.ExePath);
            if (updated)
                CurrentOffloadSummary = _gpuPrefs.GetSummary(_store);
        }

        string others = ranked.Count > 1
            ? $" · Also pre-Ghost: {string.Join(", ", ranked.Skip(1).Take(2).Select(c => c.ProcessName))}"
            : "";

        UpsertNotification(new AppNotificationItem
        {
            Id = $"dwm-blur-restart:{top.ProcessName}",
            Category = "Graphics",
            Title = $"{top.ProcessName} window/blur is spiking Intel iDWM ({sample.IgpuDwm3D:0.0}%)",
            Detail = $"Opened before Ghost Mode (Intel DWM/Acrylic surface) · Click Restart to move onto {shortDgpu}.{others}",
            Severity = NotificationSeverity.Warning,
            ActionKind = NotificationActionKind.RestartProcess,
            ActionLabel = $"Restart {top.ProcessName}",
            ActionTargetPath = top.ExePath,
            ActionTargetPid = top.Pid,
            Timestamp = DateTime.Now
        }, raiseToast: true);
    }

    private void EvaluatePcieLinkHealthAlert(GpuTelemetrySnapshot sample, string shortDgpu, bool ghostActive)
    {
        const string alertId = "warn-pcie-link-degraded";

        if (PcieLinkHealthMath.IsLinkHealthy(sample.NvmlAvailable, sample.NvPcieCurrGen, sample.NvPcieMaxGen))
        {
            _sustainedPcieDegradedTicks = 0;
            lock (_alertsLock)
                _dismissedAlertIds.Remove(alertId);
            RemoveNotificationById(alertId);
            return;
        }

        if (!PcieLinkHealthMath.IsLinkDegradedUnderLoad(
                sample.NvmlAvailable,
                sample.NvPcieCurrGen,
                sample.NvPcieMaxGen,
                sample.NvPstate,
                sample.NvGpuUtilPercent,
                sample.DgpuTotal3D,
                ghostActive))
        {
            _sustainedPcieDegradedTicks = 0;
            return;
        }

        _sustainedPcieDegradedTicks++;
        if (_sustainedPcieDegradedTicks < PcieLinkHealthMath.RequiredSustainedTicks)
            return;

        int factor = PcieLinkHealthMath.EstimateBandwidthPenaltyFactor(sample.NvPcieCurrGen, sample.NvPcieMaxGen);
        string widthTag = sample.NvPcieCurrWidth > 0 ? $" x{sample.NvPcieCurrWidth}" : "";
        string penaltyTag = factor >= 2 ? $" (~{factor}× bus choke)" : "";

        UpsertNotification(new AppNotificationItem
        {
            Id = alertId,
            Category = "Hardware",
            Title = $"{shortDgpu} PCIe stuck at Gen {sample.NvPcieCurrGen} (expected Gen {sample.NvPcieMaxGen})",
            Detail = $"Running Gen {sample.NvPcieCurrGen}{widthTag} instead of Gen {sample.NvPcieMaxGen} in {sample.NvPstate}{penaltyTag} — causes 100% GPU spikes. Do a full Windows Restart (and disable PEG/Native ASPM in BIOS if it returns after sleep).",
            Severity = NotificationSeverity.Warning,
            ActionKind = NotificationActionKind.None,
            Timestamp = DateTime.Now
        }, raiseToast: true);
    }

    private (bool Restarted, string DisplayName, string Message) RestartProcessSafely(
        int targetPid,
        string? exePathOverride,
        string shortDgpu)
    {
        string? exePath = exePathOverride;
        if (string.IsNullOrWhiteSpace(exePath) && targetPid > 4)
            Win32Native.TryGetProcessImagePath((uint)targetPid, out exePath);

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "", "Executable path no longer exists.");

        string procName = Path.GetFileNameWithoutExtension(exePath);
        if (GpuPreferenceMath.IsPreEngageDwmSpikeExcludedProcess(procName, exePath))
            return (false, procName, $"{procName} is managed by Windows and cannot be restarted safely here.");

        try
        {
            _gpuPrefs.RouteSingleProcessToDgpu(_store, targetPid, exePath);
        }
        catch { }

        var matchingProcs = new List<Process>();
        try
        {
            foreach (var p in Process.GetProcessesByName(procName))
            {
                try
                {
                    string? pPath = null;
                    try { pPath = p.MainModule?.FileName; } catch { }
                    if (string.IsNullOrWhiteSpace(pPath))
                        Win32Native.TryGetProcessImagePath((uint)p.Id, out pPath);

                    if (string.Equals(pPath, exePath, StringComparison.OrdinalIgnoreCase) || p.Id == targetPid)
                        matchingProcs.Add(p);
                    else
                        p.Dispose();
                }
                catch
                {
                    p.Dispose();
                }
            }

            foreach (var p in matchingProcs)
            {
                try
                {
                    if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                        p.CloseMainWindow();
                }
                catch { }
            }

            var swWait = Stopwatch.StartNew();
            while (swWait.ElapsedMilliseconds < 1800)
            {
                bool anyAlive = false;
                foreach (var p in matchingProcs)
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            anyAlive = true;
                            break;
                        }
                    }
                    catch { }
                }
                if (!anyAlive) break;
                Thread.Sleep(100);
            }

            foreach (var p in matchingProcs)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: false);
                        p.WaitForExit(800);
                    }
                }
                catch { }
            }

            lock (_alertsLock)
            {
                _restartedPreEngageAppsThisSession.Add(exePath);
                _restartedPreEngageAppsThisSession.Add(procName);
            }

            string workDir = Path.GetDirectoryName(exePath) ?? "";
            Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = workDir
            });
            _sustainedDwmSpikeTicks = 0;

            return (true, procName, $"Relaunched {procName} on {shortDgpu}.");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Orchestrator", $"RestartProcessSafely failed for '{procName}': {ex.Message}");
            return (false, procName, $"Could not restart {procName}: {ex.Message}");
        }
        finally
        {
            foreach (var p in matchingProcs)
            {
                try { p.Dispose(); } catch { }
            }
        }
    }

    private List<string> GetParkedPhysicalCandidatePaths() =>
        CurrentTopology.PhysicalSnapshots
            .Where(p => !p.IsDrivenByDgpu && !string.IsNullOrWhiteSpace(p.DevicePath))
            .Select(p => p.DevicePath)
            .ToList();

    private static string GetObsScenesFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio", "basic", "scenes");

    private bool ScanObsScenesForParkedPhysicalCapture()
    {
        try
        {
            string scenesDir = GetObsScenesFolder();
            if (!Directory.Exists(scenesDir))
                return false;

            var parkedPaths = GetParkedPhysicalCandidatePaths();
            if (parkedPaths.Count == 0)
                return false;

            foreach (string file in Directory.EnumerateFiles(scenesDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                string json = File.ReadAllText(file);
                if (ObsSceneCaptureMath.HasParkedPhysicalMonitorCapture(json, parkedPaths, out _))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private (bool Updated, int ScenesCount, string Summary) RetargetObsScenesToVirtual(string virtualDevicePath)
    {
        string scenesDir = GetObsScenesFolder();
        if (!Directory.Exists(scenesDir) || string.IsNullOrWhiteSpace(virtualDevicePath))
            return (false, 0, "OBS scenes folder or active Ghost virtual display not found.");

        var parkedPaths = GetParkedPhysicalCandidatePaths();
        if (parkedPaths.Count == 0)
            return (false, 0, "No iGPU physical display paths detected to retarget.");

        int modifiedFiles = 0;
        int totalSources = 0;
        foreach (string file in Directory.EnumerateFiles(scenesDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                string orig = File.ReadAllText(file);
                var (modified, updatedSources, updatedJson) = ObsSceneCaptureMath.RetargetParkedMonitorCapturesToVirtual(
                    orig, parkedPaths, virtualDevicePath);
                if (modified)
                {
                    string bak = file + ".ghostbak";
                    if (!File.Exists(bak))
                        File.Copy(file, bak, overwrite: false);
                    File.WriteAllText(file, updatedJson);
                    modifiedFiles++;
                    totalSources += updatedSources;
                }
            }
            catch { }
        }

        _cachedObsHasParkedCapture = ScanObsScenesForParkedPhysicalCapture();
        return modifiedFiles > 0
            ? (true, modifiedFiles, $"Retargeted {totalSources} OBS Display Capture source(s) across {modifiedFiles} scene file(s) to DXGI on Ghost Display.")
            : (false, 0, "No OBS Display Capture sources needed updating.");
    }

    private static List<Process> GetRunningObsProcesses()
    {
        var list = new List<Process>();
        foreach (string name in new[] { "obs64", "obs32" })
        {
            try
            {
                list.AddRange(Process.GetProcessesByName(name));
            }
            catch { }
        }
        return list;
    }

    /// <summary>
    /// OBS serializes its in-memory scene collection onto disk during shutdown, so we close OBS first,
    /// wait for exit, patch the scene files, and relaunch OBS cleanly with its bin directory as CWD.
    /// </summary>
    private (bool Updated, bool ObsBlockedClose, bool Relaunched, string Summary) FixObsCaptureSafely(string virtualDevicePath)
    {
        if (Interlocked.CompareExchange(ref _obsFixInProgress, 1, 0) != 0)
            return (false, false, false, "OBS fix is already running.");

        try
        {
            bool obsWasRunning = false;
            string? obsExePath = null;

            var initialProcs = GetRunningObsProcesses();
            try
            {
                obsWasRunning = initialProcs.Count > 0;
                foreach (var p in initialProcs)
                {
                    if (string.IsNullOrWhiteSpace(obsExePath) &&
                        Win32Native.TryGetProcessImagePath((uint)p.Id, out string? img) &&
                        !string.IsNullOrWhiteSpace(img) &&
                        File.Exists(img))
                    {
                        obsExePath = img;
                    }

                    try { p.CloseMainWindow(); }
                    catch { }
                }
            }
            finally
            {
                foreach (var p in initialProcs) p.Dispose();
            }

            if (obsWasRunning)
            {
                long deadline = Environment.TickCount64 + 6000;
                bool stillRunning = true;
                while (Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(150);
                    var remaining = GetRunningObsProcesses();
                    stillRunning = remaining.Count > 0;
                    foreach (var p in remaining) p.Dispose();
                    if (!stillRunning)
                        break;
                }

                if (stillRunning)
                {
                    return (false, true, false,
                        "OBS stayed open (active recording, dialog, or minimized to tray). Close OBS manually first, then click Fix OBS Capture again.");
                }

                Thread.Sleep(300);
            }

            var (updated, _, summary) = RetargetObsScenesToVirtual(virtualDevicePath);
            _lastObsSceneScanMs = Environment.TickCount64;
            _cachedObsHasParkedCapture = ScanObsScenesForParkedPhysicalCapture();

            bool relaunched = false;
            if (updated && obsWasRunning && !string.IsNullOrWhiteSpace(obsExePath) && File.Exists(obsExePath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = obsExePath,
                        WorkingDirectory = Path.GetDirectoryName(obsExePath) ?? "",
                        UseShellExecute = true
                    });
                    relaunched = true;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("OBS", $"OBS relaunch failed after patching scene: {ex.Message}");
                }
            }

            return (updated, false, relaunched, summary);
        }
        finally
        {
            Volatile.Write(ref _obsFixInProgress, 0);
        }
    }

    public async Task<(bool Ok, string Message)> ApplyNotificationActionAsync(string notificationId)
    {
        AppNotificationItem? item;
        lock (_alertsLock)
        {
            item = _notifications.FirstOrDefault(n => string.Equals(n.Id, notificationId, StringComparison.OrdinalIgnoreCase));
        }
        if (item == null)
            return (false, "Notification no longer active.");

        string shortDgpu = DxgiService.FormatShortGpuName(CurrentDriverStatus.TargetDgpuName);
        switch (item.ActionKind)
        {
            case NotificationActionKind.RouteProcessToDgpu:
            {
                var (updated, dispName, resolvedPath) = await Task.Run(() =>
                    _gpuPrefs.RouteSingleProcessToDgpu(_store, item.ActionTargetPid, item.ActionTargetPath));
                CurrentOffloadSummary = _gpuPrefs.GetSummary(_store);
                if (updated)
                {
                    AddEvent($"Routed {dispName} -> {shortDgpu}", "Restart app once so Windows moves it off Intel UHD", highlight: true);
                    UpsertNotification(item with
                    {
                        Severity = NotificationSeverity.Warning,
                        ActionKind = NotificationActionKind.RestartProcess,
                        ActionLabel = $"Restart {dispName}",
                        ActionTargetPath = string.IsNullOrWhiteSpace(resolvedPath) ? item.ActionTargetPath : resolvedPath,
                        Title = $"Routed {dispName} -> {shortDgpu}",
                        Detail = $"Preference saved · Click Restart to relaunch {dispName} on {shortDgpu}.",
                        IsRead = true
                    }, raiseToast: false);
                }
                else
                {
                    RemoveNotificationById(item.Id);
                }
                RaiseStateChanged();
                return (updated, updated ? $"Routed {dispName} -> {shortDgpu}" : $"{dispName} already routed.");
            }
            case NotificationActionKind.RestartProcess:
            {
                var (restarted, dispName, detail) = await Task.Run(() =>
                    RestartProcessSafely(item.ActionTargetPid, item.ActionTargetPath, shortDgpu));
                if (restarted)
                {
                    RemoveNotificationById(item.Id);
                    RemoveNotificationsByPrefix($"dwm-blur-restart:{dispName}");
                    RemoveNotificationsByPrefix($"igpu-leak-restart:{dispName}");
                    RemoveNotificationsByPrefix($"igpu-leak:{dispName}");
                    AddEvent($"Restarted {dispName} -> {shortDgpu}", detail, highlight: true);
                }
                CurrentOffloadSummary = _gpuPrefs.GetSummary(_store);
                RaiseStateChanged();
                return (restarted, detail);
            }
            case NotificationActionKind.OffloadAllPendingApps:
                await OffloadShellAndAppsToRtxAsync();
                RemoveNotificationById(item.Id);
                return (true, $"Routed pending apps to {shortDgpu}.");

            case NotificationActionKind.ReclaimMemory:
            {
                var res = await ReclaimMemoryNowAsync(deepStandby: false);
                RemoveNotificationById(item.Id);
                return (true, res.Summary);
            }
            case NotificationActionKind.RemoveConflictingCleaners:
            {
                var res = await RemoveConflictingCleanersAsync();
                RemoveNotificationById(item.Id);
                return (true, res.Summary);
            }
            case NotificationActionKind.QuietBloatServices:
            {
                var res = await QuietBloatServicesAsync();
                RemoveNotificationById(item.Id);
                return (true, res.Summary);
            }
            case NotificationActionKind.ConfigureVddDriver:
                await ConfigureDriverAsync();
                RemoveNotificationById(item.Id);
                return (true, "Configured Virtual Display Driver.");

            case NotificationActionKind.FixObsCaptureTarget:
            {
                string? vddPath = item.ActionTargetPath;
                if (string.IsNullOrWhiteSpace(vddPath))
                {
                    vddPath = CurrentTopology.VddMonitors
                        .FirstOrDefault(v => v.IsActive && !string.IsNullOrWhiteSpace(v.DevicePath))?.DevicePath
                        ?? CurrentTopology.VddDevicePath;
                }
                if (string.IsNullOrWhiteSpace(vddPath))
                    return (false, "Engage Ghost Mode first so the active virtual display path is known.");

                var (updated, obsBlockedClose, relaunched, summary) = await Task.Run(() => FixObsCaptureSafely(vddPath));
                if (obsBlockedClose)
                {
                    AddEvent("Close OBS first", summary, highlight: true);
                    UpsertNotification(item with
                    {
                        Detail = summary,
                        Timestamp = DateTime.Now
                    }, raiseToast: false);
                    return (false, summary);
                }

                if (updated)
                {
                    string detail = relaunched
                        ? $"{summary} OBS was closed, updated, and relaunched automatically."
                        : $"{summary} Ready for your next OBS launch.";
                    AddEvent("Fixed OBS Display Capture", detail, highlight: true);
                    RemoveNotificationById(item.Id);
                    UpsertNotification(new AppNotificationItem
                    {
                        Id = "info-obs-capture-fixed",
                        Category = "OBS Conflict",
                        Severity = NotificationSeverity.Info,
                        ActionKind = NotificationActionKind.None,
                        ActionLabel = "",
                        Title = $"Updated OBS Display Capture -> Ghost {shortDgpu} (DXGI)",
                        Detail = detail,
                        IsRead = true,
                        Timestamp = DateTime.Now
                    }, raiseToast: false);
                    return (true, detail);
                }

                RemoveNotificationById(item.Id);
                return (false, summary);
            }

            default:
                return (false, "No action attached.");
        }
    }

    public async Task<(int Applied, string Summary)> ApplyAllRecommendedActionsAsync()
    {
        List<AppNotificationItem> todo;
        lock (_alertsLock)
        {
            todo = _notifications.Where(n => n.ActionKind != NotificationActionKind.None).ToList();
        }
        int applied = 0;
        foreach (var item in todo)
        {
            var (ok, _) = await ApplyNotificationActionAsync(item.Id);
            if (ok)
                applied++;
        }
        return (applied, applied > 0 ? $"Applied {applied} optimization(s)" : "Nothing to apply");
    }

    public void DismissNotification(string notificationId)
    {
        bool changed;
        lock (_alertsLock)
        {
            _dismissedAlertIds.Add(notificationId);
            changed = _notifications.RemoveAll(n => string.Equals(n.Id, notificationId, StringComparison.OrdinalIgnoreCase)) > 0;
        }
        if (changed)
            NotificationsChanged?.Invoke();
    }

    public void ClearAllNotifications()
    {
        lock (_alertsLock)
        {
            foreach (var n in _notifications)
                _dismissedAlertIds.Add(n.Id);
            _notifications.Clear();
        }
        NotificationsChanged?.Invoke();
    }

    public void RefreshNotificationsScan()
    {
        lock (_alertsLock)
            _dismissedAlertIds.Clear();
        EvaluateLiveNotifications(LatestTelemetry);
        NotificationsChanged?.Invoke();
    }

    public void MarkAllNotificationsRead()
    {
        bool changed = false;
        lock (_alertsLock)
        {
            for (int i = 0; i < _notifications.Count; i++)
            {
                if (!_notifications[i].IsRead)
                {
                    _notifications[i] = _notifications[i] with { IsRead = true };
                    changed = true;
                }
            }
        }
        if (changed)
            NotificationsChanged?.Invoke();
    }

    private void ScheduleSuppressParkedWallpapers(DisplaySnapshot? snap, bool immediate = false)
    {
        if (_disposed || snap == null || snap.MirrorPairs.Count == 0)
            return;

        var parkedPaths = snap.MirrorPairs
            .Select(p => p.PhysicalDevicePath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        var vddPaths = snap.MirrorPairs
            .Select(p => p.VddDevicePath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        var mirrorPairs = snap.MirrorPairs
            .Where(p => !string.IsNullOrWhiteSpace(p.PhysicalDevicePath) && !string.IsNullOrWhiteSpace(p.VddDevicePath))
            .Select(p => (p.PhysicalDevicePath, p.VddDevicePath))
            .ToList();

        if (parkedPaths.Count == 0 && mirrorPairs.Count == 0)
            return;

        _ = Task.Run(() =>
        {
            if (!immediate)
                Thread.Sleep(400);
            if (_disposed || !_mirror.IsRunning)
                return;
            _wallpaperBridge.SuppressParkedMonitors(parkedPaths, vddPaths, mirrorPairs, forceOpenVirtual: true);

            // Wallpaper Engine refreshes its monitor tree every ~1000ms (windowupdaterate=1000);
            // re-apply virtual transfers and parked suppression right after that cycle completes.
            Thread.Sleep(1800);
            if (_disposed || !_mirror.IsRunning)
                return;
            _wallpaperBridge.SuppressParkedMonitors(parkedPaths, vddPaths, mirrorPairs, forceOpenVirtual: false);
        });
    }

    private void PublishLockMirrorStateAsync(bool waitForInstall = true, bool forcePreferDxgi = false)
    {
        var specs = _mirror.GetActiveChannelSpecs();
        if (specs.Count == 0)
            return;

        int sessionId = Process.GetCurrentProcess().SessionId;
        bool preferDxgi = forcePreferDxgi || !_mirror.IsAllIddDirectActive;
        bool skipLockCurtain =
            !Settings.RevertDisplayOnLock &&
            !string.Equals(Settings.GhostModeStyle, "Extended", StringComparison.OrdinalIgnoreCase);
        void PublishCore()
        {
            try
            {
                string watchdogExe = Path.Combine(AppContext.BaseDirectory, "GhostDisplay.Watchdog.exe");
                bool ready = SecureDesktopMirrorService.IsServiceRunning();
                if (IsProcessElevated && (!_lockMirrorServiceSyncedThisProcess || !ready))
                {
                    ready = SecureDesktopMirrorService.EnsureServiceInstalledAndRunning(watchdogExe);
                    if (ready)
                        _lockMirrorServiceSyncedThisProcess = true;
                }

                _lockMirrorServiceReady = ready;
                SecureDesktopMirrorService.PublishActiveState(sessionId, specs, preferDxgi, skipLockCurtain);
            }
            catch { }
        }

        if (waitForInstall)
            _ = Task.Run(PublishCore);
        else
            PublishCore();
    }

    private void TryHandleWallpaperEngineRelaunchWhileEngaged()
    {
        if (_disposed || !_mirror.IsRunning || _wallpaperRelaunchSyncInFlight)
            return;

        var snap = _activeSnapshot;
        if (snap == null || snap.MirrorPairs.Count == 0)
            return;

        if (!_wallpaperBridge.SyncIfWallpaperEngineRelaunched(allowWithoutSavedBackup: true))
            return;

        var parkedPaths = snap.MirrorPairs
            .Select(p => p.PhysicalDevicePath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        var vddPaths = snap.MirrorPairs
            .Select(p => p.VddDevicePath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        var mirrorPairs = snap.MirrorPairs
            .Where(p => !string.IsNullOrWhiteSpace(p.PhysicalDevicePath) && !string.IsNullOrWhiteSpace(p.VddDevicePath))
            .Select(p => (p.PhysicalDevicePath, p.VddDevicePath))
            .ToList();

        _wallpaperRelaunchSyncInFlight = true;
        _ = Task.Run(() =>
        {
            try
            {
                Thread.Sleep(1400);
                if (_disposed || !_mirror.IsRunning)
                    return;
                _wallpaperBridge.ForceReapplySavedVirtualWallpapers(parkedPaths, vddPaths, mirrorPairs, out bool reloadedViaConfig);
                if (reloadedViaConfig)
                    return;

                Thread.Sleep(2200);
                if (_disposed || !_mirror.IsRunning)
                    return;
                _wallpaperBridge.ForceReapplySavedVirtualWallpapers(parkedPaths, vddPaths, mirrorPairs, out _);
            }
            finally
            {
                _wallpaperRelaunchSyncInFlight = false;
            }
        });
    }

    private static List<MonitorRect> BuildEngageTargetBoundsList(
        IReadOnlyList<PhysicalMonitorSnapshot> baselinePhysicals,
        DisplaySnapshot? snap,
        TopologyInfo topo)
    {
        var map = BuildEngageTargetMonitorMap(baselinePhysicals, snap, topo);
        var list = new List<MonitorRect>(baselinePhysicals.Count);
        for (int i = 0; i < baselinePhysicals.Count; i++)
            list.Add(map.TryGetValue(i, out var r) ? r : default);
        return list;
    }

    private static Dictionary<int, MonitorRect> BuildEngageTargetMonitorMap(
        IReadOnlyList<PhysicalMonitorSnapshot> baselinePhysicals,
        DisplaySnapshot? snap,
        TopologyInfo topo)
    {
        var result = new Dictionary<int, MonitorRect>(baselinePhysicals.Count);
        var vddByPath = topo.VddMonitors
            .Where(v => v.IsActive && !string.IsNullOrWhiteSpace(v.DevicePath) && !v.Bounds.IsEmpty)
            .ToDictionary(v => v.DevicePath, v => v.Bounds, StringComparer.OrdinalIgnoreCase);
        var physByPath = topo.PhysicalSnapshots
            .Where(p => p.Width > 0 && p.Height > 0 && !string.IsNullOrWhiteSpace(p.DevicePath))
            .ToDictionary(
                p => p.DevicePath,
                p => new MonitorRect(p.RelativeX, p.RelativeY, (int)p.Width, (int)p.Height),
                StringComparer.OrdinalIgnoreCase);

        var pairVddByPhys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (snap?.MirrorPairs != null)
        {
            foreach (var mp in snap.MirrorPairs)
            {
                if (!string.IsNullOrWhiteSpace(mp.PhysicalDevicePath) && !string.IsNullOrWhiteSpace(mp.VddDevicePath))
                    pairVddByPhys[mp.PhysicalDevicePath] = mp.VddDevicePath;
            }
        }

        for (int i = 0; i < baselinePhysicals.Count; i++)
        {
            var pm = baselinePhysicals[i];
            if (pairVddByPhys.TryGetValue(pm.DevicePath, out var vddPath) &&
                vddByPath.TryGetValue(vddPath, out var vBounds))
            {
                result[i] = vBounds;
            }
            else if (physByPath.TryGetValue(pm.DevicePath, out var curPhysBounds))
            {
                result[i] = curPhysBounds;
            }
            else
            {
                result[i] = new MonitorRect(pm.RelativeX, pm.RelativeY, (int)pm.Width, (int)pm.Height);
            }
        }

        return result;
    }

    private static List<MonitorRect> BuildParkedPhysicalBounds(DisplaySnapshot? snap, TopologyInfo topo)
    {
        var parked = new List<MonitorRect>();
        if (snap?.MirrorPairs == null)
            return parked;

        var physByPath = topo.PhysicalSnapshots
            .Where(p => p.Width > 0 && p.Height > 0 && !string.IsNullOrWhiteSpace(p.DevicePath))
            .ToDictionary(
                p => p.DevicePath,
                p => new MonitorRect(p.RelativeX, p.RelativeY, (int)p.Width, (int)p.Height),
                StringComparer.OrdinalIgnoreCase);

        foreach (var mp in snap.MirrorPairs)
        {
            if (!string.IsNullOrWhiteSpace(mp.PhysicalDevicePath) &&
                physByPath.TryGetValue(mp.PhysicalDevicePath, out var rect))
            {
                parked.Add(rect);
            }
        }

        return parked;
    }

    private void ScheduleWindowLayoutDriftGuard(
        IReadOnlyList<CapturedWindowLayout> snapshot,
        IReadOnlyDictionary<int, MonitorRect> targetMap,
        IReadOnlyList<MonitorRect> parkedBounds,
        bool isMirrorSession)
    {
        if (snapshot.Count == 0 || targetMap.Count == 0)
            return;

        if (!isMirrorSession)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(450).ConfigureAwait(false);
                if (_disposed || State != GhostState.Standby) return;
                WindowLayoutSnapshotService.Restore(snapshot, targetMap, parkedBounds, onlyIfDrifted: true);
            });
            return;
        }

        _ = Task.Run(async () =>
        {
            var autoHideRestoredEvt = new ManualResetEventSlim(false);
            void OnAutoHideRestored() => autoHideRestoredEvt.Set();
            TaskbarContinuityService.AutoHideRestored += OnAutoHideRestored;
            try
            {
                await Task.Delay(1400).ConfigureAwait(false);
                if (_disposed || !_mirror.IsRunning) return;
                WindowLayoutSnapshotService.Restore(snapshot, targetMap, parkedBounds, onlyIfDrifted: true);

                // Wait up to ~6.5s more (total 8s window) for taskbar auto-hide restore; if it fires,
                // settle 350ms after SHAppBarMessage and run one final drifted-window pass.
                bool signaled = autoHideRestoredEvt.Wait(2100);
                if (!signaled)
                {
                    if (_disposed || !_mirror.IsRunning) return;
                    WindowLayoutSnapshotService.Restore(snapshot, targetMap, parkedBounds, onlyIfDrifted: true);
                    signaled = autoHideRestoredEvt.Wait(4500);
                }

                if (signaled && !_disposed && _mirror.IsRunning)
                {
                    await Task.Delay(350).ConfigureAwait(false);
                    if (_disposed || !_mirror.IsRunning) return;
                    WindowLayoutSnapshotService.Restore(snapshot, targetMap, parkedBounds, onlyIfDrifted: true);
                }
            }
            catch { }
            finally
            {
                TaskbarContinuityService.AutoHideRestored -= OnAutoHideRestored;
                autoHideRestoredEvt.Dispose();
            }
        });
    }

    private void ScheduleOptimizeNotchPixelGlass(bool allowRestartIfRunningOnIgpu)
    {
        if (_disposed)
            return;

        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastNotchOptimizeTick);
        if (prev != 0 && now - prev < 4000)
            return;
        if (Interlocked.CompareExchange(ref _lastNotchOptimizeTick, now, prev) != prev)
            return;

        _ = Task.Run(() =>
        {
            Thread.Sleep(100);
            if (_disposed || !_mirror.IsRunning)
                return;

            if (_notchGlass.EnsureNormalLiveGlassOnDgpu(allowRestartIfRunningOnIgpu, out string summary) &&
                !string.IsNullOrEmpty(summary))
            {
                AddEvent("Live Glass active", summary, highlight: true);
                RaiseStateChanged();
            }
        });
    }

    private void AddEvent(string title, string subtitle, bool highlight)
    {
        if (highlight)
            AppLogger.Info("Activity", $"{title}: {subtitle}");
        var ev = new ActivityEvent
        {
            Timestamp = DateTime.Now,
            Title = title,
            Subtitle = subtitle,
            IsHighlight = highlight
        };
        RunOnUi(() =>
        {
            ActivityFeed.Insert(0, ev);
            while (ActivityFeed.Count > 30)
                ActivityFeed.RemoveAt(ActivityFeed.Count - 1);
        });
    }

    private string FormatPausedOrStandbySubtitle(GhostState targetState)
    {
        return targetState switch
        {
            GhostState.PausedBattery => "Paused on battery to save power",
            GhostState.PausedGame => $"Paused for fullscreen game ({_powerGame.ActiveGameName})",
            GhostState.PausedLock => "Paused while locked",
            _ => BuildStandbySubtitle()
        };
    }

    private void ArmPendingTopologyRestore(
        DisplaySnapshot? snap,
        bool detachVdd,
        GhostState targetState,
        string reason)
    {
        if (_disposed || snap == null)
            return;

        lock (_pendingRestoreLock)
        {
            _pendingRestoreSnapshot = snap;
            _pendingRestoreDetachVdd = detachVdd;
            _pendingRestoreTargetState = targetState;
            _pendingRestoreReason = reason;
            _pendingRestoreTimer?.Dispose();
            _pendingRestoreTimer = new System.Threading.Timer(_ => OnPendingRestoreTick(), null, 400, 400);
        }
    }

    private void CancelPendingTopologyRestore()
    {
        System.Threading.Timer? timerToDispose;
        lock (_pendingRestoreLock)
        {
            _pendingRestoreSnapshot = null;
            _pendingRestoreReason = "";
            timerToDispose = _pendingRestoreTimer;
            _pendingRestoreTimer = null;
        }
        timerToDispose?.Dispose();
    }

    private void OnPendingRestoreTick()
    {
        if (_disposed)
        {
            CancelPendingTopologyRestore();
            return;
        }

        if (!Win32Native.IsUserInputDesktopAccessible())
            return;

        if (Interlocked.CompareExchange(ref _pendingRestoreInFlight, 1, 0) != 0)
            return;

        try
        {
            if (!_transitionLock.Wait(0))
                return;

            try
            {
                DisplaySnapshot? snap;
                bool detach;
                GhostState targetState;
                string reason;
                lock (_pendingRestoreLock)
                {
                    snap = _pendingRestoreSnapshot;
                    detach = _pendingRestoreDetachVdd;
                    targetState = _pendingRestoreTargetState;
                    reason = _pendingRestoreReason;
                }

                if (snap == null || _disposed)
                {
                    CancelPendingTopologyRestore();
                    return;
                }

                CurrentTopology = _topology.InspectTopology();
                if (!CurrentTopology.VddIsPrimary && !CurrentTopology.HasVirtualCloneProxy)
                {
                    CancelPendingTopologyRestore();
                    _activeSnapshot = null;
                    State = targetState;
                    StatusSubtitle = FormatPausedOrStandbySubtitle(targetState);
                    RaiseStateChanged();
                    return;
                }

                bool restored = _topology.RestorePhysicalPrimary(snap, detach, out string err);
                if (!restored)
                {
                    if (!err.Contains("code 5", StringComparison.OrdinalIgnoreCase))
                        AppLogger.Warn("Recovery", $"Deferred topology restore retry failed: {err}");
                    return;
                }

                CancelPendingTopologyRestore();
                _telemetry.InvalidateQuery();
                TaskbarContinuityService.Restore(snap);
                _ = Task.Run(TaskbarContinuityService.RefreshShellFlyoutHosts);
                _ = Task.Run(() =>
                {
                    Thread.Sleep(250);
                    if (!_disposed)
                        _wallpaperBridge.RestoreParkedMonitors();
                });
                _watchdog.SignalCleanRevert();
                _activeSnapshot = null;

                CurrentTopology = _topology.InspectTopology();
                if (CurrentTopology.PhysicalPrimaryBounds is { IsEmpty: false } physBounds)
                    EnsureWindowOnPhysicalRequested?.Invoke(physBounds);

                State = targetState;
                StatusSubtitle = FormatPausedOrStandbySubtitle(targetState);
                AddEvent(string.IsNullOrEmpty(reason) ? "Restored display" : reason,
                    "Deferred restore completed after Secure Desktop dismissed", highlight: true);
                if (targetState == GhostState.Standby)
                {
                    _comparison.OnReturnedToStandby();
                    LatestComparison = _comparison.GetSnapshot(standbyMonitors: BuildStandbyMonitorPlaceholders());
                }
                AppLogger.Info("Recovery", "Deferred topology restore succeeded after Secure Desktop dismissed");
                RaiseStateChanged();
            }
            finally
            {
                _transitionLock.Release();
            }
        }
        finally
        {
            Volatile.Write(ref _pendingRestoreInFlight, 0);
        }
    }

    private sealed class ActivationDeadmanGuard : IDisposable
    {
        private readonly GhostOrchestrator _owner;
        private readonly DisplaySnapshot? _fallbackSnap;
        private System.Threading.Timer? _timer;
        private int _done;
        private int _triggered;

        public bool WasTriggered => Volatile.Read(ref _triggered) != 0;

        public ActivationDeadmanGuard(GhostOrchestrator owner, DisplaySnapshot? fallbackSnap)
        {
            _owner = owner;
            _fallbackSnap = fallbackSnap;
            Interlocked.Exchange(ref _owner._activatingSinceTick, Environment.TickCount64);
            _timer = new System.Threading.Timer(_ => OnTimeout(), null, 8000, Timeout.Infinite);
        }

        private void OnTimeout()
        {
            if (Interlocked.CompareExchange(ref _done, 1, 0) != 0)
                return;

            Volatile.Write(ref _triggered, 1);
            Interlocked.Exchange(ref _owner._activatingSinceTick, 0);
            _owner.RestorePhysicalTopologyFromDeadman(
                _fallbackSnap,
                "Activation deadman (8s) triggered while stuck in Activating — restoring physical displays immediately",
                GhostState.Error,
                "Activation timed out · Physical display restored");
        }

        public void Disarm()
        {
            if (Interlocked.CompareExchange(ref _done, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _owner._activatingSinceTick, 0);
            }
            _timer?.Dispose();
            _timer = null;
        }

        public void Dispose()
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private ActivationDeadmanGuard ArmActivationDeadmanTimer(DisplaySnapshot? fallbackSnap) =>
        new(this, fallbackSnap);

    private void RestorePhysicalTopologyFromDeadman(
        DisplaySnapshot? fallbackSnap,
        string logReason,
        GhostState targetState,
        string subtitle)
    {
        Interlocked.Exchange(ref _activatingSinceTick, 0);
        AppLogger.Error("Safety", logReason);
        var snapToRestore = _activeSnapshot ?? _store.LoadRestoreSnapshot() ?? fallbackSnap;
        try
        {
            ConfirmationCancelled?.Invoke();
            if (snapToRestore != null)
            {
                _topology.RestorePhysicalPrimary(snapToRestore, detachVdd: true, out _);
                TaskbarContinuityService.Restore(snapToRestore);
            }
            else
            {
                _topology.RestorePhysicalPrimary(null, detachVdd: true, out _);
            }
            ParkedTaskbarSuppressor.RestoreAllSecondaryTaskbars();
            LockScreenPolicyService.RestoreIfModified();
            _wallpaperBridge.RestoreParkedMonitors();
            _watchdog.SignalCleanRevert();
        }
        catch { }

        _activeSnapshot = null;
        State = targetState;
        StatusSubtitle = subtitle;
        RaiseStateChanged();

        _ = Task.Run(() =>
        {
            try
            {
                _mirror.Stop(restoreWindowsToPhysical: false);
                _mouseFence.Stop();
            }
            catch { }
        });
        RunOnUi(() => _shepherd.Stop());
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    private static void RunOnUi(Action action)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp == null || disp.CheckAccess())
            action();
        else
            disp.BeginInvoke(action);
    }

    public void Dispose()
    {
        ShutdownCleanly();
        TaskbarContinuityService.FlushPendingAutoHideRestore();
        _boost.Dispose();
        _comparison.Dispose();
        _telemetry.Dispose();
        _mirror.Dispose();
        _shepherd.Dispose();
        _mouseFence.Dispose();
        _powerGame.Dispose();
        _watchdog.Dispose();
        _transitionLock.Dispose();
    }
}
