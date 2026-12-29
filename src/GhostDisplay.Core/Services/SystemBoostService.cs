using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class SystemBoostService : IDisposable
{
    private const int TickIntervalMs = 2500;
    private const int AuditRefreshTicks = 12; // ~30s

    private static readonly HashSet<string> MediaProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Spotify", "vlc", "mpv", "audiodg", "potplayermini64", "obs64", "wallpaper64", "wallpaper32"
    };

    private static readonly HashSet<string> RecordingShieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "obs64", "obs32"
    };

    private static readonly HashSet<string> IdeShieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Antigravity", "Code", "devenv", "rider64", "idea64"
    };

    private readonly object _stateLock = new();
    private readonly object _reclaimLock = new();
    private readonly SettingsStore _store;
    private readonly SystemBloatCleanerService _bloatCleaner;
    private readonly OsMemoryOptimizerService _osMemory = new();
    private readonly string _bloatBackupPath;
    private readonly string _osMemoryBackupPath;
    private readonly bool _isSelfElevated = Win32Native.IsCurrentProcessElevated();
    private readonly NativeProcessSampler _sampler = new();
    private readonly HybridCpuCoreService _hybridCpu = new();
    private readonly GhostCryoService _cryo = new();

    private readonly Dictionary<uint, long> _lastSeenForegroundMs = new();
    private readonly Dictionary<string, long> _familyLastSeenForegroundMs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, (double TotalCpuMs, long TimestampMs)> _cpuHistory = new();
    private readonly Dictionary<uint, (ulong TotalIoBytes, long TimestampMs)> _ioHistory = new();
    private readonly Dictionary<uint, int> _runawayStreaks = new();
    private readonly Dictionary<uint, long> _minimizedSinceMs = new();
    private readonly Dictionary<string, long> _familyMinimizedSinceMs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _lastKnownNames = new();
    private readonly Dictionary<uint, (uint OrigPriority, bool AppliedEco, bool IsDeepSleep)> _throttledProcs = new();
    private readonly HashSet<uint> _hardCappedProcs = new();
    private readonly Dictionary<uint, long> _hardCapCooldownUntilMs = new();
    private readonly Dictionary<uint, long> _lastAutoPidTrimMs = new();
    private readonly Dictionary<uint, int> _bgGpuHighStreaks = new();
    private readonly Dictionary<uint, int> _bgCpuWarmStreaks = new();
    private readonly Dictionary<uint, int> _wallpaperHighStreaks = new();
    private readonly HashSet<uint> _elevatedLockedPids = new();

    private System.Threading.Timer? _timer;
    private Win32Native.WinEventDelegate? _winEventDelegate;
    private Win32Native.LowLevelMouseProc? _mouseHookDelegate;
    private IntPtr _hookFg = IntPtr.Zero;
    private IntPtr _hookMinStart = IntPtr.Zero;
    private IntPtr _hookMinEnd = IntPtr.Zero;
    private IntPtr _hookSwitchStart = IntPtr.Zero;
    private IntPtr _hookUncloaked = IntPtr.Zero;
    private IntPtr _hookMouseClick = IntPtr.Zero;
    private long _focusEpoch;
    private int _tickInFlight;
    private int _tickCounter;
    private volatile bool _running;
    private volatile bool _disposed;
    private volatile bool _isFullscreenGame;
    private volatile bool _isGhostMirrorActive;
    private volatile bool _uiTabActive;
    private volatile bool _onBattery;

    private bool _enableMemoryGovernor = true;
    private int _memoryThresholdPercent = 62;
    private bool _enableHardRamCaps = true;
    private bool _enableOsMemoryOptimization = true;
    private bool _enableCpuGovernor = true;
    private bool _enableForegroundBoost = true;
    private bool _enableBackgroundGpuGovernor = true;
    private bool _enableAutonomousSchedule = true;
    private bool _enableGhostCryo = false;
    private bool _enableHybridCoreSanctuary = true;
    private bool _enableDynamicPowerPolicy = true;
    private HashSet<string> _cryoExclusions = new(StringComparer.OrdinalIgnoreCase);

    private double _latestDwmSharedGpuMb;
    private bool _osMemoryNeedsReboot;
    private volatile bool _userRestoredOsMemoryThisSession;
    private bool _autoOsMemoryAppliedThisSession;
    private OsMemoryHealthStatus? _cachedOsMemoryStatus;

    private IReadOnlyDictionary<int, double> _latestProcessGpuUsage = new Dictionary<int, double>();
    private int _currentAutoReclaimCooldownSec = 180;
    private int _lastAutoReclaimRamPct;
    private long _lastIdleMaintenanceMs;
    private long _lastHygieneNotifyMs;
    private long _lastDwmLeakNotifyMs;
    private long _lastAutoQuietBloatMs;
    private int _autoQuietBloatRunsThisSession;
    private volatile bool _userRestoredBloatThisSession;
    private HashSet<string> _gameExclusions = new(StringComparer.OrdinalIgnoreCase);
    private double _prevTickRamUsedGb;
    private string _topGpuHogName = "";
    private double _topGpuHogPercent;

    private uint _boostedFgPid;
    private uint _boostedFgOrigPriority;
    private uint _lastFgPid;
    private string _lastFgName = "";

    private long _lastAutoReclaimMs;
    private long _autoReclaimDeferredUntilMs;
    private double _sessionReclaimedMb;
    private double _sessionCombinedMb;
    private int _autoReclaimCount;
    private string _lastActionSummary = "Automatically keeping RAM & CPU fast";

    private IReadOnlyList<ConflictingCleanerInfo> _cachedCleaners = Array.Empty<ConflictingCleanerInfo>();
    private IReadOnlyList<BloatServiceInfo> _cachedBloatServices = Array.Empty<BloatServiceInfo>();
    private bool _cachedHasBloatBackup;
    private SystemBoostSnapshot _latestSnapshot = new();

    public event Action<SystemBoostSnapshot>? SnapshotUpdated;
    public event Action<string, string, string>? ActionRequiredNotified;
    public event Action<MemoryReclaimResult>? AutoReclaimed;
    public event Action<BloatCleanupResult>? AutoServicesQuieted;

    public void UpdateProcessGpuUsage(IReadOnlyDictionary<int, double>? processGpuUsage)
    {
        if (processGpuUsage == null) return;
        lock (_stateLock)
        {
            _latestProcessGpuUsage = processGpuUsage;
        }
    }

    public void UpdateDwmSharedGpuMb(double mb) => _latestDwmSharedGpuMb = Math.Max(0, mb);

    public SystemBoostSnapshot LatestSnapshot
    {
        get { lock (_stateLock) return _latestSnapshot; }
    }

    public SystemBoostService(SettingsStore store, SystemBloatCleanerService bloatCleaner)
    {
        _store = store;
        _bloatCleaner = bloatCleaner;
        _bloatBackupPath = Path.Combine(store.AppDataFolder, "bloat_service_backup.json");
        _osMemoryBackupPath = Path.Combine(store.AppDataFolder, "os_memory_backup.json");
    }

    public void SetUiTabActive(bool active)
    {
        bool changed = _uiTabActive != active;
        _uiTabActive = active;
        if (_disposed || !_running || !changed)
            return;

        int periodMs = active ? 4000 : 5000;
        int dueMs = active ? 250 : periodMs;
        try { _timer?.Change(dueMs, periodMs); } catch { }
    }

    public void Start(AppSettings settings)
    {
        if (_disposed || _running) return;
        UpdateSettings(settings);
        _running = true;

        Win32Native.TryEnablePrivilege("SeDebugPrivilege");
        Win32Native.TryEnablePrivilege("SeIncreaseQuotaPrivilege");
        Win32Native.TryEnablePrivilege("SeProfileSingleProcessPrivilege");

        Task.Run(() =>
        {
            if (_disposed) return;
            RefreshAudit();
            TryAutoQuietBloatServicesIfNeeded(Environment.TickCount64);
            TryAutoOptimizeOsMemoryIfNeeded();
            OnTick();
        });

        int initialPeriod = _uiTabActive ? 4000 : 5000;
        _timer = new System.Threading.Timer(_ => OnTick(), null, initialPeriod, initialPeriod);
    }

    public void UpdateSettings(AppSettings settings)
    {
        bool restoreCpu;
        bool restoreFg;
        bool restoreCryo;
        bool restoreHybrid;
        bool restorePower;
        bool releaseHardCaps;
        bool runOsOpt;
        lock (_stateLock)
        {
            restoreCpu = (_enableCpuGovernor && !settings.EnableCpuGovernor) ||
                         (_enableBackgroundGpuGovernor && !settings.EnableBackgroundGpuGovernor);
            restoreFg = _enableForegroundBoost && !settings.EnableForegroundBoost;
            restoreCryo = _enableGhostCryo && !settings.EnableGhostCryo;
            restoreHybrid = (_enableHybridCoreSanctuary && !settings.EnableHybridCoreSanctuary) ||
                            (_enableCpuGovernor && !settings.EnableCpuGovernor);
            restorePower = (_enableDynamicPowerPolicy && !settings.EnableDynamicPowerPolicy) ||
                           (_enableCpuGovernor && !settings.EnableCpuGovernor);
            releaseHardCaps = (_enableHardRamCaps && !settings.EnableHardRamCaps) ||
                              (_enableMemoryGovernor && !settings.EnableMemoryGovernor);
            runOsOpt = !_enableOsMemoryOptimization && settings.EnableOsMemoryOptimization;

            _enableMemoryGovernor = settings.EnableMemoryGovernor;
            int rawThresh = Math.Clamp(settings.MemoryTrimThresholdPercent, 50, 95);
            _memoryThresholdPercent = (settings.EnableHardRamCaps && rawThresh >= 82) ? 62 : rawThresh;
            _enableHardRamCaps = settings.EnableHardRamCaps;
            _enableOsMemoryOptimization = settings.EnableOsMemoryOptimization;
            _enableCpuGovernor = settings.EnableCpuGovernor;
            _enableForegroundBoost = settings.EnableForegroundBoost;
            _enableBackgroundGpuGovernor = settings.EnableBackgroundGpuGovernor;
            _enableAutonomousSchedule = settings.EnableAutonomousSchedule;
            _enableGhostCryo = settings.EnableGhostCryo;
            _enableHybridCoreSanctuary = settings.EnableHybridCoreSanctuary;
            _enableDynamicPowerPolicy = settings.EnableDynamicPowerPolicy;
            _cryoExclusions = (settings.CryoExclusions ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => SystemBoostMath.NormalizeName(s))
                .Where(s => !string.IsNullOrEmpty(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _gameExclusions = (settings.GameExclusions ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s =>
                {
                    string t = s.Trim();
                    return t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t;
                })
                .Where(s => !string.IsNullOrEmpty(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (releaseHardCaps)
            ReleaseAllHardRamCaps();
        if (restoreCryo)
            _cryo.ThawAll("Ghost Cryo disabled");
        if (restoreHybrid)
            _hybridCpu.RestoreAll();
        else if (restorePower)
            HybridCpuCoreService.RestorePowerPolicyIfModified();
        if (restoreCpu)
            RestoreAllThrottledProcesses();
        if (restoreFg)
            RestoreForegroundBoost();
        if (runOsOpt)
        {
            _userRestoredOsMemoryThisSession = false;
            _ = Task.Run(TryAutoOptimizeOsMemoryIfNeeded);
        }
    }

    public void SetOnBattery(bool onBattery) => _onBattery = onBattery;

    public void PrepareForSystemSuspend()
    {
        try { _timer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        ReleaseAllHardRamCaps();
        _cryo.ThawAll("System suspend/shutdown");
        _hybridCpu.RestoreAll();
        RestoreAllThrottledProcesses();
        RestoreForegroundBoost();
    }

    public void PrepareForSessionTransition(string reason)
    {
        _cryo.ThawAll(reason);
        _hybridCpu.ReleaseAllRunawayCaps();
    }

    public int ThawAllCryo(string reason) => _cryo.ThawAll(reason);

    public void InstallForegroundHooksOnCurrentThread()
    {
        if (_disposed || _hookFg != IntPtr.Zero)
            return;

        try
        {
            _winEventDelegate ??= OnBoostWinEvent;
            uint flags = Win32Native.WINEVENT_OUTOFCONTEXT | Win32Native.WINEVENT_SKIPOWNPROCESS;
            _hookFg = Win32Native.SetWinEventHook(
                Win32Native.EVENT_SYSTEM_FOREGROUND,
                Win32Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                flags);
            _hookMinStart = Win32Native.SetWinEventHook(
                Win32Native.EVENT_SYSTEM_MINIMIZESTART,
                Win32Native.EVENT_SYSTEM_MINIMIZESTART,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                flags);
            _hookMinEnd = Win32Native.SetWinEventHook(
                Win32Native.EVENT_SYSTEM_MINIMIZEEND,
                Win32Native.EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                flags);
            _hookSwitchStart = Win32Native.SetWinEventHook(
                Win32Native.EVENT_SYSTEM_SWITCHSTART,
                Win32Native.EVENT_SYSTEM_SWITCHSTART,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                flags);
            _hookUncloaked = Win32Native.SetWinEventHook(
                Win32Native.EVENT_OBJECT_UNCLOAKED,
                Win32Native.EVENT_OBJECT_UNCLOAKED,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                flags);

            if (_hookMouseClick == IntPtr.Zero)
            {
                _mouseHookDelegate ??= OnBoostMouseLowLevel;
                IntPtr hMod = Win32Native.GetModuleHandleW(null);
                _hookMouseClick = Win32Native.SetWindowsHookExW(
                    Win32Native.WH_MOUSE_LL,
                    _mouseHookDelegate,
                    hMod,
                    0u);
            }
        }
        catch
        {
        }
    }

    public void UninstallForegroundHooks()
    {
        try
        {
            if (_hookFg != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookFg); _hookFg = IntPtr.Zero; }
            if (_hookMinStart != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookMinStart); _hookMinStart = IntPtr.Zero; }
            if (_hookMinEnd != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookMinEnd); _hookMinEnd = IntPtr.Zero; }
            if (_hookSwitchStart != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookSwitchStart); _hookSwitchStart = IntPtr.Zero; }
            if (_hookUncloaked != IntPtr.Zero) { Win32Native.UnhookWinEvent(_hookUncloaked); _hookUncloaked = IntPtr.Zero; }
            if (_hookMouseClick != IntPtr.Zero) { Win32Native.UnhookWindowsHookEx(_hookMouseClick); _hookMouseClick = IntPtr.Zero; }
        }
        catch
        {
        }
    }

    private IntPtr OnBoostMouseLowLevel(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            int msg = wParam.ToInt32();
            if ((msg == Win32Native.WM_LBUTTONDOWN ||
                 msg == Win32Native.WM_RBUTTONDOWN ||
                 msg == Win32Native.WM_MBUTTONDOWN) &&
                (_cryo.FrozenCount > 0 || _hybridCpu.JobCappedCount > 0 || _hybridCpu.ECoreCagedCount > 0))
            {
                try
                {
                    var hookStruct = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);
                    IntPtr hwnd = Win32Native.WindowFromPoint(hookStruct.pt);
                    if (hwnd != IntPtr.Zero)
                    {
                        IntPtr root = Win32Native.GetAncestor(hwnd, Win32Native.GA_ROOT);
                        if (root == IntPtr.Zero)
                            root = hwnd;

                        Win32Native.GetWindowThreadProcessId(root, out uint clickPid);
                        if (clickPid > 4 && clickPid != (uint)Environment.ProcessId)
                        {
                            string cls = Win32Native.GetClassName(root);
                            if (string.Equals(cls, "Ghost", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref _focusEpoch);
                                ThreadPool.QueueUserWorkItem(_ =>
                                {
                                    _cryo.ThawAll("Clicked hung DWM Ghost window");
                                    _hybridCpu.ReleaseAllRunawayCaps();
                                });
                            }
                            else if (string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(cls, "TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref _focusEpoch);
                                if (_cryo.FrozenCount > 0)
                                {
                                    ThreadPool.QueueUserWorkItem(_ =>
                                    {
                                        _cryo.ThawAll("Taskbar click with Cryo-frozen app");
                                        ReleaseDeepSleepCappedProcesses();
                                    });
                                }
                                else if (_hybridCpu.JobCappedCount > 0)
                                {
                                    ThreadPool.QueueUserWorkItem(_ => ReleaseDeepSleepCappedProcesses());
                                }
                            }
                            else
                            {
                                Interlocked.Increment(ref _focusEpoch);
                                WakeWindowTargetFast(root, clickPid, "Instant click wake");
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        return Win32Native.CallNextHookEx(_hookMouseClick, nCode, wParam, lParam);
    }

    private void ReleaseDeepSleepCappedProcesses()
    {
        List<uint> deepPids;
        lock (_stateLock)
        {
            deepPids = _throttledProcs
                .Where(kv => kv.Value.IsDeepSleep)
                .Select(kv => kv.Key)
                .ToList();
        }

        foreach (uint pid in deepPids)
        {
            _hybridCpu.ReleaseECoreCage((int)pid);
            _hybridCpu.ReleaseRunawayCpuCap((int)pid);
            _hybridCpu.ReleaseTimerResolutionStrip((int)pid);
            RestoreSingleThrottledProcess(pid);
        }
    }

    private void WakeWindowTargetFast(IntPtr hwnd, uint pid, string reason)
    {
        long nowMs = Environment.TickCount64;
        string? knownName = ResolveProcessNameFast(pid);
        List<uint> targetPids = new() { pid };
        List<string> targetNames = new();
        if (!string.IsNullOrWhiteSpace(knownName))
            targetNames.Add(knownName);

        // UWP apps host their visible window under ApplicationFrameHost while CoreWindow lives as a child HWND.
        if (string.Equals(knownName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            Win32Native.EnumChildWindows(hwnd, (child, _) =>
            {
                Win32Native.GetWindowThreadProcessId(child, out uint cPid);
                if (cPid > 4 && cPid != pid && !targetPids.Contains(cPid))
                {
                    targetPids.Add(cPid);
                    string? cName = ResolveProcessNameFast(cPid);
                    if (!string.IsNullOrWhiteSpace(cName) &&
                        !targetNames.Contains(cName, StringComparer.OrdinalIgnoreCase))
                    {
                        targetNames.Add(cName);
                    }
                }
                return true;
            }, IntPtr.Zero);
        }

        List<int> familyPids = new();
        lock (_stateLock)
        {
            foreach (uint tPid in targetPids)
            {
                _minimizedSinceMs.Remove(tPid);
                _lastSeenForegroundMs[tPid] = nowMs;
                if (!familyPids.Contains((int)tPid))
                    familyPids.Add((int)tPid);
            }

            foreach (string tName in targetNames)
            {
                _familyMinimizedSinceMs.Remove(tName);
                _familyLastSeenForegroundMs[tName] = nowMs;
                foreach (var kv in _lastKnownNames)
                {
                    if (string.Equals(kv.Value, tName, StringComparison.OrdinalIgnoreCase))
                    {
                        _minimizedSinceMs.Remove(kv.Key);
                        _lastSeenForegroundMs[kv.Key] = nowMs;
                        if (!familyPids.Contains((int)kv.Key))
                            familyPids.Add((int)kv.Key);
                    }
                }
            }
        }

        foreach (int fPid in familyPids)
        {
            if (_cryo.IsFrozen(fPid))
                _cryo.ThawProcess(fPid, reason, asyncJournal: true);
            _hybridCpu.ReleaseECoreCage(fPid);
            _hybridCpu.ReleaseRunawayCpuCap(fPid);
            _hybridCpu.ReleaseTimerResolutionStrip(fPid);
            ReleaseHardRamCap((uint)fPid);
            RestoreSingleThrottledProcess((uint)fPid);
        }

        foreach (string tName in targetNames)
        {
            _cryo.ThawFamilyByName(tName, reason, asyncJournal: true);
            RestoreThrottledFamily(tName);
        }
    }

    private string? ResolveProcessNameFast(uint pid)
    {
        lock (_stateLock)
        {
            if (_lastKnownNames.TryGetValue(pid, out string? cached) && !string.IsNullOrWhiteSpace(cached))
                return cached;
        }

        if (Win32Native.TryGetProcessImagePath(pid, out string exePath))
        {
            string name = Path.GetFileNameWithoutExtension(exePath);
            if (!string.IsNullOrWhiteSpace(name))
            {
                lock (_stateLock)
                    _lastKnownNames[pid] = name;
                return name;
            }
        }
        return null;
    }

    private void OnBoostWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        if (_disposed)
            return;

        try
        {
            if (eventType == Win32Native.EVENT_SYSTEM_SWITCHSTART)
            {
                Interlocked.Increment(ref _focusEpoch);
                if (_cryo.FrozenCount > 0)
                {
                    _ = Task.Run(() =>
                    {
                        _cryo.ThawAll("Alt-Tab task switcher active");
                        ReleaseDeepSleepCappedProcesses();
                    });
                }
                return;
            }

            if (hwnd == IntPtr.Zero)
                return;

            if (eventType == Win32Native.EVENT_OBJECT_UNCLOAKED && idObject != 0)
                return;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid <= 4 || pid == (uint)Environment.ProcessId)
                return;

            long nowMs = Environment.TickCount64;
            if (eventType == Win32Native.EVENT_SYSTEM_MINIMIZESTART)
            {
                lock (_stateLock)
                    _minimizedSinceMs[pid] = nowMs;
                return;
            }

            Interlocked.Increment(ref _focusEpoch);
            WakeWindowTargetFast(
                hwnd,
                pid,
                eventType == Win32Native.EVENT_OBJECT_UNCLOAKED
                    ? "Instant uncloak WinEvent"
                    : "Instant foreground/unminimize WinEvent");
        }
        catch
        {
        }
    }

    private bool IsUserGameExcluded(string procName)
    {
        if (string.IsNullOrWhiteSpace(procName))
            return false;
        lock (_stateLock)
            return _gameExclusions.Contains(procName);
    }

    public void SetFullscreenGameActive(bool active)
    {
        _isFullscreenGame = active;
        if (active)
        {
            ReleaseAllHardRamCaps();
            _cryo.ThawAll("Fullscreen game active");
            _hybridCpu.ReleaseAllRunawayCaps();
            RestoreForegroundBoost();
            RestoreAllThrottledProcesses();
            _hybridCpu.UpdateDynamicPowerPolicy(
                _enableCpuGovernor && _enableDynamicPowerPolicy,
                hasActiveUserInput: true,
                isForegroundGameOrMedia: true,
                isOnBattery: _onBattery);
        }
    }

    public void SetGhostMirrorActive(bool active)
    {
        _isGhostMirrorActive = active;
        if (active)
            DeferAutoReclaimFor(15_000);
    }

    public void DeferAutoReclaimFor(int durationMs)
    {
        long target = Environment.TickCount64 + Math.Max(0, durationMs);
        while (true)
        {
            long cur = Interlocked.Read(ref _autoReclaimDeferredUntilMs);
            if (cur >= target)
                return;
            if (Interlocked.CompareExchange(ref _autoReclaimDeferredUntilMs, target, cur) == cur)
                return;
        }
    }

    public void RefreshAudit()
    {
        try
        {
            var cleaners = _bloatCleaner.ScanConflictingCleaners();
            var services = _bloatCleaner.ScanBloatServices();
            bool hasBackup = _bloatCleaner.HasBackup(_bloatBackupPath);
            var osMem = _osMemory.InspectHealth(_osMemoryBackupPath, _osMemoryNeedsReboot);
            lock (_stateLock)
            {
                _cachedCleaners = cleaners;
                _cachedBloatServices = services;
                _cachedHasBloatBackup = hasBackup;
                _cachedOsMemoryStatus = osMem;
            }
            PublishSnapshotOnly();
        }
        catch { }
    }

    public OsMemoryOptimizationResult OptimizeOsMemory()
    {
        _userRestoredOsMemoryThisSession = false;
        var res = _osMemory.ApplyOptimization(_osMemoryBackupPath);
        if (res.NeedsReboot)
            _osMemoryNeedsReboot = true;
        lock (_stateLock)
            _lastActionSummary = res.Summary;
        RefreshAudit();
        return res;
    }

    public OsMemoryOptimizationResult RestoreOsMemory()
    {
        _userRestoredOsMemoryThisSession = true;
        var res = _osMemory.RestoreBackup(_osMemoryBackupPath);
        if (res.NeedsReboot)
            _osMemoryNeedsReboot = true;
        lock (_stateLock)
            _lastActionSummary = res.Summary;
        RefreshAudit();
        return res;
    }

    private void TryAutoOptimizeOsMemoryIfNeeded()
    {
        if (_disposed || !_enableOsMemoryOptimization || !_isSelfElevated || _userRestoredOsMemoryThisSession || _autoOsMemoryAppliedThisSession)
            return;

        var status = _osMemory.InspectHealth(_osMemoryBackupPath, _osMemoryNeedsReboot);
        lock (_stateLock)
            _cachedOsMemoryStatus = status;

        if (status.IsOptimized)
        {
            _autoOsMemoryAppliedThisSession = true;
            return;
        }

        _autoOsMemoryAppliedThisSession = true;
        var res = _osMemory.ApplyOptimization(_osMemoryBackupPath);
        if (res.NeedsReboot)
            _osMemoryNeedsReboot = true;
        RefreshAudit();
    }

    public BloatCleanupResult RemoveConflictingCleaners()
    {
        var res = _bloatCleaner.RemoveConflictingCleaners();
        lock (_stateLock)
            _lastActionSummary = res.Summary;
        RefreshAudit();
        return res;
    }

    public BloatCleanupResult QuietBloatServices()
    {
        _userRestoredBloatThisSession = false;
        var res = _bloatCleaner.QuietBloatServices(_bloatBackupPath);
        lock (_stateLock)
            _lastActionSummary = res.Summary;
        RefreshAudit();
        return res;
    }

    public BloatCleanupResult RestoreBloatServices()
    {
        _userRestoredBloatThisSession = true;
        var res = _bloatCleaner.RestoreBloatServices(_bloatBackupPath);
        lock (_stateLock)
            _lastActionSummary = res.Summary;
        RefreshAudit();
        return res;
    }

    private void TryAutoQuietBloatServicesIfNeeded(long nowMs)
    {
        if (_disposed || !_isSelfElevated || _userRestoredBloatThisSession)
            return;
        if (_autoQuietBloatRunsThisSession >= 2)
            return;
        if (_lastAutoQuietBloatMs != 0 && (nowMs - _lastAutoQuietBloatMs) < 7_200_000L)
            return;

        bool hasRunning;
        lock (_stateLock)
            hasRunning = _cachedBloatServices.Any(s => s.IsRunning);

        _lastAutoQuietBloatMs = nowMs;
        if (!hasRunning)
            return;

        _autoQuietBloatRunsThisSession++;
        var res = QuietBloatServices();
        if (res.ItemsChanged > 0)
        {
            try { AutoServicesQuieted?.Invoke(res); } catch { }
        }
    }

    public void TrimOwnUiMemory()
    {
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Win32Native.SetProcessWorkingSetSizeEx(new IntPtr(-1), new IntPtr(-1), new IntPtr(-1), 0u);
        }
        catch { }
    }

    public bool TrimSingleProcess(int pid)
    {
        if (pid <= 4) return false;
        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
            if (hProc == IntPtr.Zero) return false;
            bool ok = Win32Native.SetProcessWorkingSetSizeEx(hProc, new IntPtr(-1), new IntPtr(-1), 0u);
            if (ok)
            {
                lock (_stateLock)
                    _lastActionSummary = $"Trimmed cold pages on PID {pid}";
                PublishSnapshotOnly();
            }
            return ok;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hProc != IntPtr.Zero) Win32Native.CloseHandle(hProc);
        }
    }

    public bool ToggleProcessCryoFreeze(int pid)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            return false;

        if (_cryo.IsFrozen(pid))
        {
            string? frozenName = ResolveProcessNameFast((uint)pid);
            bool thawed = _cryo.ThawProcess(pid, "Manual Boost UI toggle");
            int famThawed = !string.IsNullOrWhiteSpace(frozenName)
                ? _cryo.ThawFamilyByName(frozenName, "Manual Boost UI toggle")
                : 0;

            long nowMs = Environment.TickCount64;
            Interlocked.Increment(ref _focusEpoch);
            lock (_stateLock)
            {
                _minimizedSinceMs.Remove((uint)pid);
                _lastSeenForegroundMs[(uint)pid] = nowMs;
                if (!string.IsNullOrWhiteSpace(frozenName))
                {
                    _familyMinimizedSinceMs.Remove(frozenName);
                    _familyLastSeenForegroundMs[frozenName] = nowMs;
                }
            }

            _hybridCpu.ReleaseECoreCage(pid);
            _hybridCpu.ReleaseRunawayCpuCap(pid);
            _hybridCpu.ReleaseTimerResolutionStrip(pid);
            RestoreSingleThrottledProcess((uint)pid);
            if (!string.IsNullOrWhiteSpace(frozenName))
                RestoreThrottledFamily(frozenName);

            if (thawed || famThawed > 0)
            {
                lock (_stateLock)
                    _lastActionSummary = string.IsNullOrWhiteSpace(frozenName)
                        ? $"Thawed PID {pid} cleanly"
                        : $"Thawed {frozenName} cleanly";
                PublishSnapshotOnly();
                return true;
            }
            return false;
        }

        var allSamples = _sampler.SampleAll();
        string name = "";
        long createTime = 0;
        double wsMb = 0;
        foreach (var s in allSamples)
        {
            if (s.Pid == pid)
            {
                name = s.Name;
                createTime = s.CreateTimeFileTime;
                wsMb = s.WorkingSetBytes / (1024.0 * 1024.0);
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(name) || GhostCryoMath.IsCryoShieldedProcess(name))
            return false;

        // If multi-process family (Chrome/Firefox/Electron/etc.), freeze all live sibling PIDs together
        // so IPC pipes don't stall and leave a parent window "Not Responding".
        bool isFamily = SystemBoostMath.IsMultiProcessFamily(name);
        int frozenCount = 0;
        if (isFamily)
        {
            foreach (var s in allSamples)
            {
                if (s.Pid <= 4 || s.Pid == Environment.ProcessId)
                    continue;
                if (!string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                    continue;
                double sWsMb = s.WorkingSetBytes / (1024.0 * 1024.0);
                if (_cryo.FreezeProcess(s.Pid, s.Name, s.CreateTimeFileTime, sWsMb, compressBeforeFreeze: true))
                    frozenCount++;
            }
        }
        else
        {
            if (_cryo.FreezeProcess(pid, name, createTime, wsMb, compressBeforeFreeze: true))
                frozenCount = 1;
        }

        if (frozenCount == 0 && !_cryo.IsFrozen(pid))
            return false;

        lock (_stateLock)
            _lastActionSummary = frozenCount > 1
                ? $"Froze {name} ({frozenCount} processes, 0.00% CPU)"
                : $"Froze {name} (0.00% CPU, compressed RAM)";
        PublishSnapshotOnly();
        return true;
    }

    public bool ToggleProcessEcoQoS(int pid)
    {
        if (pid <= 4) return false;
        uint uPid = (uint)pid;
        bool currentlyEco;
        lock (_stateLock)
            currentlyEco = _throttledProcs.ContainsKey(uPid);

        if (currentlyEco)
        {
            RestoreSingleThrottledProcess(uPid);
            lock (_stateLock)
                _lastActionSummary = $"Restored PID {pid} to P-Core scheduling";
        }
        else
        {
            if (!TryApplyEcoQoSToPid(uPid, stripTimerResolution: false, out uint origPrio, out _))
                return false;
            lock (_stateLock)
            {
                _throttledProcs[uPid] = (origPrio, true, false);
                _lastActionSummary = $"Moved PID {pid} to Efficiency E-Cores";
            }
        }

        PublishSnapshotOnly();
        return true;
    }

    public MemoryReclaimResult ExecuteReclaim(
        bool deepStandby,
        bool isManual,
        string? reasonOverride = null,
        bool bypassCooldown = false)
    {
        lock (_reclaimLock)
        {
            bool effectiveManual = isManual || bypassCooldown;
            var beforePerf = ReadPerfInfo();
            ulong pageSize = Math.Max(4096UL, beforePerf.PageSize.ToUInt64());
            long beforeAvail = (long)(beforePerf.PhysicalAvailable.ToUInt64() * pageSize);
            int ramPctBefore = beforePerf.PhysicalTotal.ToUInt64() > 0
                ? (int)Math.Round(100.0 * (beforePerf.PhysicalTotal.ToUInt64() - beforePerf.PhysicalAvailable.ToUInt64()) / beforePerf.PhysicalTotal.ToUInt64())
                : 0;
            long availMbBefore = beforeAvail / (1024 * 1024);

            ulong pagesCombined = 0;
            if (HybridCpuTopologyMath.ShouldRunKernelPageCombining(effectiveManual, Win32Native.GetUserIdleMilliseconds()))
            {
                try
                {
                    var combineInfo = new Win32Native.MEMORY_COMBINE_INFORMATION_EX();
                    int st = Win32Native.NtSetSystemInformation(
                        Win32Native.SystemCombinePhysicalMemoryInformation,
                        ref combineInfo,
                        Marshal.SizeOf<Win32Native.MEMORY_COMBINE_INFORMATION_EX>());
                    if (st == 0)
                        pagesCombined = combineInfo.PagesCombined.ToUInt64();
                }
                catch { }
            }

            uint fgPid = GetForegroundPid(out string fgName);
            long nowMs = Environment.TickCount64;
            int trimmedCount = 0;
            bool inGame = _isFullscreenGame;
            var trimmedBeforeWs = effectiveManual ? new Dictionary<uint, long>() : null;

            foreach (var proc in _sampler.SampleAll())
            {
                try
                {
                    if (proc.Pid <= 4)
                        continue;

                    uint pid = (uint)proc.Pid;
                    string procName = proc.Name;
                    long lastFgMs;
                    long lastPidTrimMs;
                    lock (_stateLock)
                    {
                        long pidFgMs = _lastSeenForegroundMs.TryGetValue(pid, out long seen) ? seen : 0L;
                        long famFgMs = !string.IsNullOrWhiteSpace(procName) && _familyLastSeenForegroundMs.TryGetValue(procName, out long fSeen) ? fSeen : 0L;
                        lastFgMs = Math.Max(pidFgMs, famFgMs);
                        lastPidTrimMs = _lastAutoPidTrimMs.TryGetValue(pid, out long tMs) ? tMs : 0L;
                    }

                    if (!effectiveManual && lastPidTrimMs > 0 && (nowMs - lastPidTrimMs) < 60_000)
                        continue;

                    long secSinceFg = lastFgMs > 0 ? Math.Max(0, (nowMs - lastFgMs) / 1000L) : 3600L;
                    long beforeWs = unchecked((long)proc.WorkingSetBytes);

                    bool trimRegular = SystemBoostMath.ShouldTrimBackgroundProcess(
                        procName,
                        pid,
                        fgPid,
                        fgName,
                        beforeWs,
                        secSinceFg,
                        inGame,
                        forceManual: effectiveManual);

                    bool trimColdWorker = !trimRegular &&
                                          !RecordingShieldNames.Contains(procName) &&
                                          SystemBoostMath.ShouldTrimColdMultiProcessWorker(
                                              procName,
                                              pid,
                                              fgPid,
                                              fgName,
                                              beforeWs,
                                              secSinceFg,
                                              ramPctBefore,
                                              availMbBefore,
                                              inGame);

                    if (!trimRegular && !trimColdWorker)
                    {
                        continue;
                    }

                    IntPtr hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                    if (hProc == IntPtr.Zero) continue;
                    try
                    {
                        if (Win32Native.SetProcessWorkingSetSizeEx(hProc, new IntPtr(-1), new IntPtr(-1), 0u))
                        {
                            trimmedCount++;
                            if (trimmedBeforeWs != null)
                                trimmedBeforeWs[pid] = beforeWs;
                            if (!isManual)
                            {
                                lock (_stateLock)
                                    _lastAutoPidTrimMs[pid] = nowMs;
                            }
                        }
                    }
                    finally
                    {
                        Win32Native.CloseHandle(hProc);
                    }
                }
                catch { }
            }

            bool purgedStandby = false;

            if (deepStandby && isManual)
            {
                int cmdFlush = Win32Native.MemoryFlushModifiedList;
                Win32Native.NtSetSystemInformation(Win32Native.SystemMemoryListInformation, ref cmdFlush, sizeof(int));
            }

            if ((deepStandby && isManual) ||
                effectiveManual ||
                SystemBoostMath.ShouldAllowLowPriorityStandbyPurge(ramPctBefore, availMbBefore, _memoryThresholdPercent))
            {
                int cmdLow = Win32Native.MemoryPurgeLowPriorityStandbyList;
                if (Win32Native.NtSetSystemInformation(Win32Native.SystemMemoryListInformation, ref cmdLow, sizeof(int)) == 0)
                    purgedStandby = true;
            }

            if (deepStandby && isManual)
            {
                int cmdFull = Win32Native.MemoryPurgeStandbyList;
                if (Win32Native.NtSetSystemInformation(Win32Native.SystemMemoryListInformation, ref cmdFull, sizeof(int)) == 0)
                    purgedStandby = true;
            }

            double trimmedWsFreedMb = 0;
            if (effectiveManual && (trimmedCount > 0 || purgedStandby))
            {
                Thread.Sleep(50);
                if (trimmedBeforeWs is { Count: > 0 })
                {
                    long deltaWsBytes = 0;
                    foreach (var (tPid, beforeWs) in trimmedBeforeWs)
                    {
                        try
                        {
                            using var p = Process.GetProcessById((int)tPid);
                            long afterWs = p.WorkingSet64;
                            if (beforeWs > afterWs)
                                deltaWsBytes += beforeWs - afterWs;
                        }
                        catch { }
                    }
                    trimmedWsFreedMb = Math.Round(deltaWsBytes / (1024.0 * 1024.0), 1);
                }
            }

            var afterPerf = ReadPerfInfo();
            long afterAvail = (long)(afterPerf.PhysicalAvailable.ToUInt64() * pageSize);
            double afterUsedGb = Math.Max(0, ((afterPerf.PhysicalTotal.ToUInt64() - afterPerf.PhysicalAvailable.ToUInt64()) * pageSize) / (1024.0 * 1024.0 * 1024.0));
            int afterRamPct = afterPerf.PhysicalTotal.ToUInt64() > 0
                ? (int)Math.Round(100.0 * (afterPerf.PhysicalTotal.ToUInt64() - afterPerf.PhysicalAvailable.ToUInt64()) / afterPerf.PhysicalTotal.ToUInt64())
                : ramPctBefore;
            double reclaimedMb = SystemBoostMath.ComputeReclaimedMb(beforeAvail, afterAvail, pagesCombined, pageSize);
            double combinedMb = Math.Round((pagesCombined * pageSize) / (1024.0 * 1024.0), 1);

            string mode = !string.IsNullOrEmpty(reasonOverride)
                ? reasonOverride
                : (deepStandby ? "Deep Clean" : (isManual ? "Manual Free" : "Auto Memory Saver"));
            string summary = trimmedWsFreedMb > reclaimedMb + 1.0
                ? $"{mode}: Freed {reclaimedMb:0.0} MB RAM / {trimmedWsFreedMb:0.0} MB from {trimmedCount} background apps"
                : $"{mode}: Freed {reclaimedMb:0.0} MB RAM ({trimmedCount} apps trimmed, {combinedMb:0.0} MB combined)";

            lock (_stateLock)
            {
                bool ramRebounded = _autoReclaimCount > 0 && ramPctBefore >= _lastAutoReclaimRamPct;
                _sessionReclaimedMb = Math.Round(_sessionReclaimedMb + reclaimedMb, 1);
                _sessionCombinedMb = Math.Round(_sessionCombinedMb + combinedMb, 1);
                if (!isManual)
                {
                    _autoReclaimCount++;
                    _lastAutoReclaimRamPct = afterRamPct;
                    _currentAutoReclaimCooldownSec = BoostGovernorMath.ComputeNextAutoReclaimCooldownSeconds(
                        reclaimedMb,
                        combinedMb,
                        _currentAutoReclaimCooldownSec,
                        ramRebounded);
                }
                _lastAutoReclaimMs = Environment.TickCount64;
                _prevTickRamUsedGb = afterUsedGb;
                _lastActionSummary = summary;
            }

            if (isManual || deepStandby || reclaimedMb + combinedMb >= 15.0)
                AppLogger.Info("Boost", summary);

            PublishSnapshotWithPerf(afterPerf, fgName, Array.Empty<ProcessBoostEntry>());
            var reclaimResult = new MemoryReclaimResult(reclaimedMb, combinedMb, trimmedCount, purgedStandby, summary);
            if (!isManual && !deepStandby && (reclaimedMb + combinedMb) >= 25.0)
            {
                try { AutoReclaimed?.Invoke(reclaimResult); } catch { }
            }
            return reclaimResult;
        }
    }

    private void OnTick()
    {
        if (_disposed || !_running) return;
        if (Interlocked.CompareExchange(ref _tickInFlight, 1, 0) != 0)
            return;

        try
        {
            long nowMs = Environment.TickCount64;
            int tick = Interlocked.Increment(ref _tickCounter);
            if (tick % AuditRefreshTicks == 0)
            {
                try
                {
                    var cleaners = _bloatCleaner.ScanConflictingCleaners();
                    var services = _bloatCleaner.ScanBloatServices();
                    bool hasBackup = _bloatCleaner.HasBackup(_bloatBackupPath);
                    lock (_stateLock)
                    {
                        _cachedCleaners = cleaners;
                        _cachedBloatServices = services;
                        _cachedHasBloatBackup = hasBackup;
                    }

                    TryAutoQuietBloatServicesIfNeeded(nowMs);

                    if (cleaners.Count > 0 && (nowMs - _lastHygieneNotifyMs) >= 1_200_000)
                    {
                        _lastHygieneNotifyMs = nowMs;
                        ActionRequiredNotified?.Invoke(
                            "conflicting-cleaners",
                            $"{cleaners.Count} conflicting memory cleaner app(s) found",
                            "Open Boost -> Remove so other cleaners don't slow down Windows.");
                    }
                }
                catch { }
            }

            uint fgPid = GetForegroundPid(out string fgName);
            IReadOnlyDictionary<int, double> gpuMap;
            lock (_stateLock)
            {
                _lastFgPid = fgPid;
                _lastFgName = fgName;
                if (fgPid > 4)
                    _lastSeenForegroundMs[fgPid] = nowMs;
                if (!string.IsNullOrWhiteSpace(fgName))
                    _familyLastSeenForegroundMs[fgName] = nowMs;
                gpuMap = _latestProcessGpuUsage;
            }

            bool inGame = _isFullscreenGame;
            if (_enableCpuGovernor && _enableForegroundBoost && !inGame)
                ApplyForegroundBoostIfNeeded(fgPid);

            if ((_enableCpuGovernor || _enableBackgroundGpuGovernor) && fgPid > 4)
            {
                RestoreSingleThrottledProcess(fgPid);
                RestoreThrottledFamily(fgName);
            }

            var perf = ReadPerfInfo();
            ulong pageSize = Math.Max(4096UL, perf.PageSize.ToUInt64());
            ulong physTotalBytes = perf.PhysicalTotal.ToUInt64() * pageSize;
            ulong physAvailBytes = perf.PhysicalAvailable.ToUInt64() * pageSize;
            double totalGb = physTotalBytes / (1024.0 * 1024.0 * 1024.0);
            double availGb = physAvailBytes / (1024.0 * 1024.0 * 1024.0);
            double usedGb = Math.Max(0, totalGb - availGb);
            int ramPct = physTotalBytes > 0
                ? (int)Math.Round(100.0 * (physTotalBytes - physAvailBytes) / physTotalBytes)
                : 0;
            long availMb = (long)(physAvailBytes / (1024UL * 1024UL));

            var topEntries = SampleProcessesAndRunCpuGovernor(fgPid, fgName, nowMs, inGame, gpuMap, ramPct, availMb);

            PublishSnapshotWithPerf(perf, fgName, topEntries);

            bool didReclaim = false;
            if (_enableMemoryGovernor && !inGame)
            {
                long cooldownMs;
                lock (_stateLock)
                {
                    if ((availGb < 0.35 || ramPct >= _lastAutoReclaimRamPct + 6) &&
                        BoostGovernorMath.ShouldResetAutoReclaimBackoff(ramPct, _lastAutoReclaimRamPct, availGb))
                        _currentAutoReclaimCooldownSec = 180;
                    cooldownMs = _currentAutoReclaimCooldownSec * 1000L;
                }

                long effectiveCooldownMs = BoostGovernorMath.ComputeEffectiveAutoReclaimCooldownMs(
                    ramPct, availMb, _memoryThresholdPercent, cooldownMs);

                long idleMs = Win32Native.GetUserIdleMilliseconds();
                bool criticalRam = ramPct >= 93 || availMb < 450;
                bool highPressureRam = ramPct >= 86 || availMb < 900;
                bool deferred = nowMs < Interlocked.Read(ref _autoReclaimDeferredUntilMs);
                if ((!deferred || criticalRam) &&
                    (criticalRam || highPressureRam || idleMs >= 4000) &&
                    SystemBoostMath.ShouldTriggerAutoReclaim(ramPct, availMb, _memoryThresholdPercent, nowMs, _lastAutoReclaimMs, effectiveCooldownMs))
                {
                    ExecuteReclaim(deepStandby: false, isManual: false);
                    didReclaim = true;
                }
            }

            if (!_uiTabActive && tick % 6 == 0 && Environment.WorkingSet > 35L * 1024 * 1024)
            {
                TrimOwnUiMemory();
            }

            if (!didReclaim && _enableMemoryGovernor && _enableAutonomousSchedule && !inGame)
            {
                long lastReclaimSnapshot;
                lock (_stateLock)
                    lastReclaimSnapshot = _lastAutoReclaimMs;

                if (Win32Native.GetUserIdleMilliseconds() >= 180_000 && (nowMs - _lastIdleMaintenanceMs) >= 1_800_000)
                {
                    _lastIdleMaintenanceMs = nowMs;
                    ExecuteReclaim(deepStandby: false, isManual: false, reasonOverride: "Idle Maintenance");
                }
                else if (BoostGovernorMath.ShouldTriggerPostLoadCliffReclaim(_prevTickRamUsedGb, usedGb) &&
                         (nowMs - lastReclaimSnapshot) >= 120_000)
                {
                    ExecuteReclaim(deepStandby: false, isManual: false, reasonOverride: "Post-App Cleanup");
                }
            }

            if (!didReclaim)
                _prevTickRamUsedGb = usedGb;
        }
        catch { }
        finally
        {
            Volatile.Write(ref _tickInFlight, 0);
        }
    }

    private List<ProcessBoostEntry> SampleProcessesAndRunCpuGovernor(
        uint fgPid,
        string fgName,
        long nowMs,
        bool inGame,
        IReadOnlyDictionary<int, double>? gpuMap,
        int ramPct,
        long availMb)
    {
        long tickStartFocusEpoch = Volatile.Read(ref _focusEpoch);
        var allSamples = _sampler.SampleAll();
        var sampled = new List<(uint Pid, string Name, double WsMb, double PrivMb, double CpuPct, double GpuPct, bool IsProtected)>();
        var livePids = new HashSet<uint>(allSamples.Count);
        var liveIntPids = new HashSet<int>(allSamples.Count);
        var liveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nameByPid = new Dictionary<int, string>(allSamples.Count);
        var childrenByParent = new Dictionary<int, List<int>>(allSamples.Count / 2);
        var parentByChild = new Dictionary<int, int>(allSamples.Count);

        for (int i = 0; i < allSamples.Count; i++)
        {
            var s = allSamples[i];
            if (s.Pid < 0) continue;
            uint upid = (uint)s.Pid;
            livePids.Add(upid);
            liveIntPids.Add(s.Pid);
            nameByPid[s.Pid] = s.Name;
            if (!string.IsNullOrEmpty(s.Name))
                liveNames.Add(s.Name);

            if (s.ParentPid > 4)
            {
                parentByChild[s.Pid] = s.ParentPid;
                if (!childrenByParent.TryGetValue(s.ParentPid, out var children))
                {
                    children = new List<int>(2);
                    childrenByParent[s.ParentPid] = children;
                }
                children.Add(s.Pid);
            }

            lock (_stateLock)
                _lastKnownNames[upid] = s.Name;
        }

        var fgTreePids = CollectProcessTree((int)fgPid, childrenByParent, parentByChild, nameByPid);
        var (visibleUnminimizedPids, visibleUnminimizedFamilies, minimizedPids, minimizedFamilies, uwpFgHostedPids) =
            CollectWindowVisibilityState(nameByPid);

        foreach (int hostedPid in uwpFgHostedPids)
        {
            if (hostedPid > 4)
            {
                foreach (int treePid in CollectProcessTree(hostedPid, childrenByParent, parentByChild, nameByPid))
                    fgTreePids.Add(treePid);
            }
        }

        string effectiveFgName = fgName;
        if (string.Equals(fgName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            foreach (int hostedPid in uwpFgHostedPids)
            {
                if (nameByPid.TryGetValue(hostedPid, out string? hostedName) &&
                    !string.IsNullOrEmpty(hostedName) &&
                    !string.Equals(hostedName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    effectiveFgName = hostedName;
                    break;
                }
            }
        }

        bool restrictFgToPCores = !inGame && !IdeShieldNames.Contains(effectiveFgName) && !IsUserGameExcluded(effectiveFgName);
        if (_enableCpuGovernor && _enableHybridCoreSanctuary && _hybridCpu.Partition.IsHybrid && fgTreePids.Count > 0)
            _hybridCpu.PromoteProcessTreeToSanctuary(fgTreePids, restrictFgToPCores);

        var activeAudioPids = AudioSessionShieldService.GetActiveAudioProcessIds();
        var activeAudioFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int aPid in activeAudioPids)
        {
            if (nameByPid.TryGetValue(aPid, out string? aName) && !string.IsNullOrEmpty(aName))
                activeAudioFamilies.Add(aName);
        }

        lock (_stateLock)
        {
            foreach (int fPid in fgTreePids)
            {
                if (fPid > 4)
                    _lastSeenForegroundMs[(uint)fPid] = nowMs;
            }
            if (!string.IsNullOrWhiteSpace(effectiveFgName))
                _familyLastSeenForegroundMs[effectiveFgName] = nowMs;

            foreach (string visFam in visibleUnminimizedFamilies)
                _familyMinimizedSinceMs.Remove(visFam);
            foreach (uint visPid in visibleUnminimizedPids)
                _minimizedSinceMs.Remove(visPid);
            foreach (string minFam in minimizedFamilies)
            {
                if (!visibleUnminimizedFamilies.Contains(minFam) && !_familyMinimizedSinceMs.ContainsKey(minFam))
                    _familyMinimizedSinceMs[minFam] = nowMs;
            }
            foreach (uint minPid in minimizedPids)
            {
                if (!visibleUnminimizedPids.Contains(minPid) && !_minimizedSinceMs.ContainsKey(minPid))
                    _minimizedSinceMs[minPid] = nowMs;
            }

            foreach (string famKey in _familyMinimizedSinceMs.Keys.ToList())
            {
                if (!liveNames.Contains(famKey) || !minimizedFamilies.Contains(famKey) || visibleUnminimizedFamilies.Contains(famKey))
                    _familyMinimizedSinceMs.Remove(famKey);
            }
            foreach (string famKey in _familyLastSeenForegroundMs.Keys.ToList())
            {
                if (!liveNames.Contains(famKey))
                    _familyLastSeenForegroundMs.Remove(famKey);
            }
        }

        int cores = Math.Max(1, Environment.ProcessorCount);
        string topGpuName = "";
        double topGpuVal = 0;

        var cpuByIdx = new double[allSamples.Count];
        var ioByIdx = new long[allSamples.Count];
        var familyCpuByName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var familyHighIoNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < allSamples.Count; i++)
        {
            var proc = allSamples[i];
            if (proc.Pid <= 4)
                continue;

            uint pid = (uint)proc.Pid;
            double totalCpuMs = proc.KernelAndUserTime100Ns / 10_000.0;
            double cpuPct = 0;
            if (_cpuHistory.TryGetValue(pid, out var prev) && nowMs > prev.TimestampMs)
            {
                double wallMs = nowMs - prev.TimestampMs;
                double deltaCpu = Math.Max(0, totalCpuMs - prev.TotalCpuMs);
                cpuPct = Math.Clamp((deltaCpu / (wallMs * cores)) * 100.0, 0.0, 100.0);
            }
            _cpuHistory[pid] = (totalCpuMs, nowMs);
            cpuByIdx[i] = cpuPct;

            long ioBytesPerSec = 0;
            if (_ioHistory.TryGetValue(pid, out var prevIo) && nowMs > prevIo.TimestampMs)
            {
                double wallSec = (nowMs - prevIo.TimestampMs) / 1000.0;
                ulong deltaIo = proc.IoTransferBytes >= prevIo.TotalIoBytes ? proc.IoTransferBytes - prevIo.TotalIoBytes : 0;
                if (wallSec > 0.1)
                    ioBytesPerSec = (long)(deltaIo / wallSec);
            }
            _ioHistory[pid] = (proc.IoTransferBytes, nowMs);
            ioByIdx[i] = ioBytesPerSec;

            string normName = SystemBoostMath.NormalizeName(proc.Name);
            if (!string.IsNullOrEmpty(normName))
            {
                familyCpuByName[normName] = familyCpuByName.GetValueOrDefault(normName) + cpuPct;
                if (ioBytesPerSec >= GhostCryoMath.ActiveIoBytesPerSecondThreshold)
                    familyHighIoNames.Add(normName);
            }
        }

        for (int i = 0; i < allSamples.Count; i++)
        {
            var proc = allSamples[i];
            if (proc.Pid <= 4)
                continue;

            try
            {
                uint pid = (uint)proc.Pid;
                string name = proc.Name;
                double wsMb = proc.WorkingSetBytes / (1024.0 * 1024.0);
                double privMb = proc.PrivateBytes / (1024.0 * 1024.0);
                double gpuPct = gpuMap != null && gpuMap.TryGetValue(proc.Pid, out double g) ? g : 0.0;
                bool isProtected = SystemBoostMath.IsProtectedProcessName(name);
                bool isFgFamily = fgTreePids.Contains(proc.Pid) ||
                                  string.Equals(name, effectiveFgName, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(name, fgName, StringComparison.OrdinalIgnoreCase);

                double cpuPct = cpuByIdx[i];
                long ioBytesPerSec = ioByIdx[i];

                if (!isFgFamily && gpuPct > topGpuVal)
                {
                    topGpuVal = gpuPct;
                    topGpuName = name;
                }

                bool isFrozen = _cryo.IsFrozen(proc.Pid);
                if (isFrozen || wsMb >= 30 || cpuPct >= 1.0 || gpuPct >= 1.0)
                {
                    sampled.Add((pid, name, wsMb, privMb, cpuPct, gpuPct, isProtected));
                }

                bool isGameOrExcluded = IsUserGameExcluded(name) ||
                                        RecordingShieldNames.Contains(name);
                bool isAudioActive = activeAudioPids.Contains(proc.Pid) ||
                                     activeAudioFamilies.Contains(name);

                if (!isFrozen && !inGame && _enableMemoryGovernor &&
                    HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess(
                        name, isProtected, isFgFamily, isGameOrExcluded, isAudioActive, wsMb, ramPct, availMb))
                {
                    long lastTrimMs;
                    lock (_stateLock)
                        lastTrimMs = _lastAutoPidTrimMs.TryGetValue(pid, out long tMs) ? tMs : 0L;

                    if (lastTrimMs == 0 || (nowMs - lastTrimMs) >= 60_000)
                    {
                        IntPtr hTrim = Win32Native.OpenProcess(
                            Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                            false,
                            pid);
                        if (hTrim != IntPtr.Zero)
                        {
                            try
                            {
                                if (Win32Native.SetProcessWorkingSetSizeEx(hTrim, new IntPtr(-1), new IntPtr(-1), 0u))
                                {
                                    lock (_stateLock)
                                        _lastAutoPidTrimMs[pid] = nowMs;
                                }
                            }
                            finally { Win32Native.CloseHandle(hTrim); }
                        }
                    }
                }

                double dwmSharedMb = string.Equals(name, "dwm", StringComparison.OrdinalIgnoreCase)
                    ? _latestDwmSharedGpuMb
                    : 0.0;
                if (HybridCpuTopologyMath.IsDwmMemoryLeakDetected(name, privMb, dwmSharedMb) &&
                    (_lastDwmLeakNotifyMs == 0 || (nowMs - _lastDwmLeakNotifyMs) >= 1_800_000))
                {
                    _lastDwmLeakNotifyMs = nowMs;
                    double heldMb = Math.Max(privMb, dwmSharedMb);
                    AppLogger.Warn("Boost", $"Detected Windows DWM Shared GPU memory leak: priv={privMb:0.0} MB, sharedGpu={dwmSharedMb:0.0} MB, ws={wsMb:0.0} MB");
                    ActionRequiredNotified?.Invoke(
                        "dwm-shared-mem-leak",
                        $"Windows DWM is holding {heldMb:0} MB RAM",
                        "Intel iGPU DWM memory accumulated over time. Disengage Ghost Mode and press Win+Ctrl+Shift+B (or reboot) to reclaim ~1 GB RAM.");
                }

                if (isProtected || proc.Pid == Environment.ProcessId)
                    continue;

                bool isWallpaperHost = string.Equals(name, "wallpaper64", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(name, "wallpaper32", StringComparison.OrdinalIgnoreCase);
                bool isWallpaperUi = string.Equals(name, "wallpaperui", StringComparison.OrdinalIgnoreCase);

                if (isWallpaperHost)
                {
                    if (gpuPct >= 18.0)
                    {
                        int streak = _wallpaperHighStreaks.TryGetValue(pid, out int ws) ? ws + 1 : 1;
                        _wallpaperHighStreaks[pid] = streak;
                        if (streak == 5 && IsWallpaperConfigFullscreenRun(pid))
                        {
                            ActionRequiredNotified?.Invoke(
                                "wallpaper-fullscreen-run",
                                $"Wallpaper Engine using {gpuPct:0}% GPU",
                                "Set 'Other application fullscreen' to 'Pause per monitor' in Wallpaper Engine settings to stop hidden-screen rendering.");
                        }
                    }
                    else
                    {
                        _wallpaperHighStreaks[pid] = 0;
                    }
                    continue;
                }

                if (isWallpaperUi && !isFgFamily)
                {
                    bool hasVisibleUi = visibleUnminimizedPids.Contains(pid);
                    if (!hasVisibleUi && (_enableCpuGovernor || _enableBackgroundGpuGovernor))
                    {
                        if (!_throttledProcs.ContainsKey(pid) &&
                            TryApplyEcoQoSToPid(pid, stripTimerResolution: true, out uint origPrio, out _, priorityOverride: Win32Native.IDLE_PRIORITY_CLASS))
                        {
                            lock (_stateLock)
                                _throttledProcs[pid] = (origPrio, true, false);
                        }

                        long lastTrim;
                        lock (_stateLock)
                            lastTrim = _lastAutoPidTrimMs.TryGetValue(pid, out long tMs) ? tMs : 0L;
                        if (proc.WorkingSetBytes >= 20UL * 1024 * 1024 && (lastTrim == 0 || (nowMs - lastTrim) >= 300_000))
                        {
                            IntPtr hTrim = Win32Native.OpenProcess(Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                            if (hTrim != IntPtr.Zero)
                            {
                                try
                                {
                                    if (Win32Native.SetProcessWorkingSetSizeEx(hTrim, new IntPtr(-1), new IntPtr(-1), 0u))
                                    {
                                        lock (_stateLock)
                                            _lastAutoPidTrimMs[pid] = nowMs;
                                    }
                                }
                                finally { Win32Native.CloseHandle(hTrim); }
                            }
                        }
                    }
                    continue;
                }

                if (isFgFamily || isGameOrExcluded || isAudioActive)
                {
                    if (isFrozen)
                    {
                        _cryo.ThawProcess(proc.Pid, isAudioActive ? "Active audio session" : (isFgFamily ? "Foreground focus" : "Excluded/game"));
                        _cryo.ThawFamilyByName(name, "Family active");
                    }
                    ReleaseHardRamCap(pid);
                    _hybridCpu.ReleaseECoreCage(proc.Pid);
                    _hybridCpu.ReleaseRunawayCpuCap(proc.Pid);
                    _runawayStreaks[pid] = 0;
                    _bgGpuHighStreaks[pid] = 0;
                    _bgCpuWarmStreaks[pid] = 0;
                    if (_throttledProcs.ContainsKey(pid))
                        RestoreSingleThrottledProcess(pid);
                    continue;
                }

                bool hasVisWin = visibleUnminimizedPids.Contains(pid);
                bool famHasVisWin = visibleUnminimizedFamilies.Contains(name);
                bool hasMinWinInFam = minimizedFamilies.Contains(name) || minimizedPids.Contains(pid);

                if (hasVisWin || famHasVisWin)
                {
                    ReleaseHardRamCap(pid);
                    if (isFrozen)
                    {
                        _cryo.ThawProcess(proc.Pid, "Visible window active");
                        _cryo.ThawFamilyByName(name, "Window restored");
                        isFrozen = false;
                    }

                    bool wasDeepSleep;
                    lock (_stateLock)
                        wasDeepSleep = _throttledProcs.TryGetValue(pid, out var st) && st.IsDeepSleep;

                    if (wasDeepSleep)
                    {
                        _hybridCpu.ReleaseECoreCage(proc.Pid);
                        _hybridCpu.ReleaseRunawayCpuCap(proc.Pid);
                        _hybridCpu.ReleaseTimerResolutionStrip(proc.Pid);
                        _runawayStreaks[pid] = 0;
                        RestoreSingleThrottledProcess(pid);
                    }
                }

                string normName = SystemBoostMath.NormalizeName(name);
                double familyCpuPct = familyCpuByName.GetValueOrDefault(normName);
                bool familyHighIo = familyHighIoNames.Contains(normName);
                long effectiveIoBytesPerSec = familyHighIo
                    ? Math.Max(ioBytesPerSec, GhostCryoMath.ActiveIoBytesPerSecondThreshold)
                    : ioBytesPerSec;

                // 1. Optional Ghost Cryo (explicit manual freeze or eligible worker only, never during Winlogon lock screen)
                if (_enableGhostCryo && !inGame && !isFrozen && !_cryoExclusions.Contains(name) && Win32Native.IsUserInputDesktopAccessible())
                {
                    long famMinStart = 0;
                    long famLastFgMs = 0;
                    lock (_stateLock)
                    {
                        _familyMinimizedSinceMs.TryGetValue(name, out famMinStart);
                        if (famMinStart == 0)
                            _minimizedSinceMs.TryGetValue(pid, out famMinStart);
                        _familyLastSeenForegroundMs.TryGetValue(name, out famLastFgMs);
                    }
                    double minIdleSec = famMinStart > 0 ? Math.Max(0, (nowMs - famMinStart) / 1000.0) : 0;
                    double sinceThawSec = Math.Min(
                        _cryo.GetSecondsSinceLastThaw(proc.Pid),
                        _cryo.GetSecondsSinceLastThawForFamily(name));
                    bool ownsTopLevelWin = hasVisWin || minimizedPids.Contains(pid);

                    if (GhostCryoMath.ShouldFreezeProcess(
                            name,
                            isProtected: false,
                            isForegroundTree: false,
                            isGameOrExcluded: false,
                            hasVisibleUnminimizedWindow: hasVisWin,
                            sameFamilyHasVisibleUnminimizedWindow: famHasVisWin,
                            isAudioActive: isAudioActive,
                            ioBytesPerSecond: effectiveIoBytesPerSec,
                            hasMinimizedWindowInFamily: hasMinWinInFam,
                            minimizedIdleSeconds: minIdleSec,
                            secondsSinceLastThaw: sinceThawSec,
                            manualForce: false,
                            ownsTopLevelWindow: ownsTopLevelWin) &&
                        !HasFocusChangedOrJustUsed(pid, name, tickStartFocusEpoch, nowMs, famLastFgMs))
                    {
                        if (_cryo.FreezeProcess(proc.Pid, name, proc.CreateTimeFileTime, wsMb, compressBeforeFreeze: true))
                            isFrozen = true;
                    }
                }

                if (isFrozen)
                    continue;

                // 1B. Zero-Deadlock Ghost Deep-Sleep for minimized idle apps (>=30s, hidden, silent, low I/O):
                // E-Core Cage + EcoQoS + BELOW_NORMAL priority + 15% Job CPU cap (never starves I/O or SC_RESTORE).
                long deepMinStart = 0;
                long deepFamLastFgMs = 0;
                lock (_stateLock)
                {
                    _familyMinimizedSinceMs.TryGetValue(name, out deepMinStart);
                    if (deepMinStart == 0)
                        _minimizedSinceMs.TryGetValue(pid, out deepMinStart);
                    _familyLastSeenForegroundMs.TryGetValue(name, out deepFamLastFgMs);
                }
                double deepMinIdleSec = deepMinStart > 0 ? Math.Max(0, (nowMs - deepMinStart) / 1000.0) : 0;

                if (!inGame && !_cryoExclusions.Contains(name) &&
                    _cryo.GetSecondsSinceLastThawForFamily(name) >= 15.0 &&
                    HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep(
                        name,
                        isProtected: false,
                        isForegroundTree: false,
                        isGameOrExcluded: false,
                        hasVisibleUnminimizedWindow: hasVisWin,
                        sameFamilyHasVisibleUnminimizedWindow: famHasVisWin,
                        isAudioActive: isAudioActive,
                        ioBytesPerSecond: effectiveIoBytesPerSec,
                        hasMinimizedWindowInFamily: hasMinWinInFam,
                        minimizedIdleSeconds: deepMinIdleSec) &&
                    !HasFocusChangedOrJustUsed(pid, name, tickStartFocusEpoch, nowMs, deepFamLastFgMs))
                {
                    if (_enableHybridCoreSanctuary && _hybridCpu.Partition.IsHybrid)
                        _hybridCpu.ApplyECoreCage(proc.Pid);

                    if (_enableHybridCoreSanctuary)
                        _hybridCpu.ApplyRunawayCpuCap(proc.Pid, HybridCpuTopologyMath.MinimizedDeepSleepJobCapHundredths);

                    bool alreadyDeepThrottled;
                    lock (_stateLock)
                        alreadyDeepThrottled = _throttledProcs.ContainsKey(pid);

                    if (!alreadyDeepThrottled &&
                        TryApplyEcoQoSToPid(
                            pid,
                            stripTimerResolution: true,
                            out uint origPrio,
                            out _,
                            priorityOverride: Win32Native.BELOW_NORMAL_PRIORITY_CLASS,
                            preserveIoPriority: true))
                    {
                        lock (_stateLock)
                            _throttledProcs[pid] = (origPrio, true, true);
                    }

                    long lastTrimMs;
                    lock (_stateLock)
                        lastTrimMs = _lastAutoPidTrimMs.TryGetValue(pid, out long tMs) ? tMs : 0L;

                    if (ramPct >= 75 && wsMb >= 32.0 && (lastTrimMs == 0 || (nowMs - lastTrimMs) >= 120_000))
                    {
                        IntPtr hTrim = Win32Native.OpenProcess(Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                        if (hTrim != IntPtr.Zero)
                        {
                            try
                            {
                                if (Win32Native.SetProcessWorkingSetSizeEx(hTrim, new IntPtr(-1), new IntPtr(-1), 0u))
                                {
                                    lock (_stateLock)
                                        _lastAutoPidTrimMs[pid] = nowMs;
                                }
                            }
                            finally { Win32Native.CloseHandle(hTrim); }
                        }
                    }
                    continue;
                }

                if (_enableMemoryGovernor && _enableHardRamCaps && !inGame && !hasVisWin && !famHasVisWin &&
                    nowMs >= Interlocked.Read(ref _autoReclaimDeferredUntilMs))
                {
                    long lastFgForCap;
                    long capCooldownUntil;
                    lock (_stateLock)
                    {
                        long pFg = _lastSeenForegroundMs.TryGetValue(pid, out long s1) ? s1 : 0L;
                        long fFg = _familyLastSeenForegroundMs.TryGetValue(name, out long s2) ? s2 : 0L;
                        lastFgForCap = Math.Max(pFg, fFg);
                        capCooldownUntil = _hardCapCooldownUntilMs.TryGetValue(pid, out long cd) ? cd : 0L;
                    }

                    long secSinceFgCap = lastFgForCap > 0 ? Math.Max(0, (nowMs - lastFgForCap) / 1000L) : 3600L;
                    if (nowMs >= capCooldownUntil &&
                        SystemBoostMath.ShouldApplyHardRamCap(
                            name,
                            pid,
                            isForegroundTree: false,
                            isGameOrExcluded: false,
                            isAudioActive: false,
                            isFullscreenGame: inGame,
                            workingSetMb: wsMb,
                            cpuPercent: cpuPct,
                            secondsSinceForeground: secSinceFgCap,
                            pageFaultsPerSec: 0.0,
                            out _))
                    {
                        TrySoftCompressIdleProcess(pid, nowMs);
                    }
                }

                // 2. Hybrid P-Core Sanctuary / E-Core Cage + Background Timer-Resolution Guard
                if (_enableCpuGovernor && _enableHybridCoreSanctuary && _hybridCpu.Partition.IsHybrid &&
                    HybridCpuTopologyMath.ShouldCageProcessToECores(
                        name,
                        isProtected: false,
                        isForegroundTree: false,
                        isGameOrExcluded: false,
                        isAudioActive: false,
                        isCryoFrozen: false))
                {
                    _hybridCpu.ApplyECoreCage(proc.Pid);
                }

                if (_enableCpuGovernor &&
                    HybridCpuTopologyMath.ShouldStripTimerResolution(
                        isProtected: false,
                        isForegroundTree: false,
                        isGameOrExcluded: false,
                        isAudioActive: false))
                {
                    _hybridCpu.ApplyTimerResolutionStrip(proc.Pid);
                }

                bool highIo = ioBytesPerSec >= GhostCryoMath.ActiveIoBytesPerSecondThreshold;
                bool singleRunaway = HybridCpuTopologyMath.ShouldApplyRunawayJobCap(
                    name,
                    isProtected: false,
                    isForegroundTree: false,
                    isGameOrExcluded: false,
                    isAudioActive: false,
                    cpuPct,
                    highIo);
                uint famCap = 0;
                bool famRunaway = HybridCpuTopologyMath.ShouldApplyFamilyRunawayJobCap(
                    name,
                    isProtected: false,
                    isForegroundTree: false,
                    isGameOrExcluded: false,
                    isAudioActive: false,
                    familyCpuPct,
                    familyHighIo,
                    out famCap);

                if (_enableCpuGovernor && _enableHybridCoreSanctuary && (singleRunaway || famRunaway))
                {
                    int streak = _runawayStreaks.TryGetValue(pid, out int rs) ? rs + 1 : 1;
                    _runawayStreaks[pid] = streak;
                    if (streak >= 3 && (singleRunaway || cpuPct >= 1.5))
                    {
                        uint targetCap = singleRunaway && !famRunaway
                            ? HybridCpuTopologyMath.RunawayJobCpuRatePercentHundredths
                            : (famCap > 0 ? famCap : HybridCpuTopologyMath.BackgroundRunawayJobCapHundredths);
                        _hybridCpu.ApplyRunawayCpuCap(proc.Pid, targetCap);
                    }
                }
                else
                {
                    _runawayStreaks[pid] = 0;
                }

                if (IdeShieldNames.Contains(name))
                    continue;

                bool knownHog = SystemBoostMath.IsKnownBackgroundHogName(name);
                bool stripTimer = knownHog && !MediaProcessNames.Contains(name);
                if (gpuPct >= 12.0)
                {
                    int gStreak = _bgGpuHighStreaks.TryGetValue(pid, out int gs) ? gs + 1 : 1;
                    _bgGpuHighStreaks[pid] = gStreak;

                    if (_enableCpuGovernor && _enableBackgroundGpuGovernor &&
                        BoostGovernorMath.ShouldThrottleBackgroundGpuProcess(gpuPct, gStreak, isFgFamily, isProtected, inGame))
                    {
                        if (!_throttledProcs.ContainsKey(pid))
                        {
                            if (TryApplyEcoQoSToPid(pid, stripTimerResolution: stripTimer, out uint origPrio, out bool accessDenied))
                            {
                                lock (_stateLock)
                                    _throttledProcs[pid] = (origPrio, true, false);
                                AppLogger.Info("Boost", $"GPU Governor: Throttled background GPU app '{name}' (pid={pid}, gpu={gpuPct:0.0}%)");
                            }
                            else if (accessDenied)
                            {
                                _elevatedLockedPids.Add(pid);
                                if (gpuPct >= 15.0)
                                {
                                    ActionRequiredNotified?.Invoke(
                                        $"elevated-gpu-{name}",
                                        $"{name} is using {gpuPct:0}% graphics in the background",
                                        $"Minimize {name} or click Run as Admin in Boost so Ghost Display can slow it down.");
                                }
                            }
                        }
                    }
                }
                else
                {
                    _bgGpuHighStreaks[pid] = 0;
                }

                int cpuWarmStreak = cpuPct >= 2.5
                    ? (_bgCpuWarmStreaks.TryGetValue(pid, out int cs) ? cs + 1 : 1)
                    : 0;
                _bgCpuWarmStreaks[pid] = cpuWarmStreak;

                if (_enableCpuGovernor && !_throttledProcs.ContainsKey(pid))
                {
                    long lastFgMs;
                    lock (_stateLock)
                    {
                        long pidFgMs = _lastSeenForegroundMs.TryGetValue(pid, out long seen) ? seen : 0L;
                        long famFgMs = _familyLastSeenForegroundMs.TryGetValue(name, out long fSeen) ? fSeen : 0L;
                        lastFgMs = Math.Max(pidFgMs, famFgMs);
                    }
                    long secSinceFg = lastFgMs > 0 ? Math.Max(0, (nowMs - lastFgMs) / 1000L) : 3600L;
                    bool isMedia = MediaProcessNames.Contains(name);

                    bool famEco = HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS(
                        name,
                        isProtected: false,
                        isForegroundTree: false,
                        isGameOrExcluded: false,
                        isAudioActive: false,
                        secSinceFg);

                    bool shouldThrottle =
                        famEco ||
                        SystemBoostMath.ShouldApplyEcoQoS(name, pid, fgPid, effectiveFgName, cpuPct, secSinceFg, knownHog, inGame) ||
                        SystemBoostMath.ShouldThrottleIdleBackgroundProcess(
                            name, pid, fgPid, effectiveFgName, cpuPct, unchecked((long)proc.WorkingSetBytes), secSinceFg, hasVisWin, isMedia, cpuWarmStreak, inGame);

                    if (shouldThrottle)
                    {
                        uint prio = knownHog && stripTimer ? Win32Native.IDLE_PRIORITY_CLASS : 0u;
                        bool effectiveStripTimer = stripTimer || famEco;
                        if (TryApplyEcoQoSToPid(pid, stripTimerResolution: effectiveStripTimer, out uint origPrio, out bool denied, priorityOverride: prio))
                        {
                            lock (_stateLock)
                                _throttledProcs[pid] = (origPrio, true, false);
                        }
                        else if (denied)
                        {
                            _elevatedLockedPids.Add(pid);
                        }
                    }
                }
            }
            catch { }
        }

        bool activeUserInput = Win32Native.GetUserIdleMilliseconds() < 30_000;
        _hybridCpu.UpdateDynamicPowerPolicy(
            _enableCpuGovernor && _enableDynamicPowerPolicy,
            hasActiveUserInput: activeUserInput,
            isForegroundGameOrMedia: inGame,
            isOnBattery: _onBattery);

        _cryo.PruneExitedProcesses(liveIntPids);
        _hybridCpu.PruneExitedProcesses(liveIntPids);

        // Prune exited PIDs cleanly
        if (_cpuHistory.Count > livePids.Count + 32)
        {
            foreach (uint k in _cpuHistory.Keys.Where(k => !livePids.Contains(k)).ToList())
                _cpuHistory.Remove(k);
        }
        if (_ioHistory.Count > livePids.Count + 32)
        {
            foreach (uint k in _ioHistory.Keys.Where(k => !livePids.Contains(k)).ToList())
                _ioHistory.Remove(k);
        }
        foreach (uint k in _runawayStreaks.Keys.Where(k => !livePids.Contains(k)).ToList())
            _runawayStreaks.Remove(k);
        foreach (uint k in _bgGpuHighStreaks.Keys.Where(k => !livePids.Contains(k)).ToList())
            _bgGpuHighStreaks.Remove(k);
        foreach (uint k in _bgCpuWarmStreaks.Keys.Where(k => !livePids.Contains(k)).ToList())
            _bgCpuWarmStreaks.Remove(k);
        foreach (uint k in _wallpaperHighStreaks.Keys.Where(k => !livePids.Contains(k)).ToList())
            _wallpaperHighStreaks.Remove(k);
        _elevatedLockedPids.RemoveWhere(k => !livePids.Contains(k));

        lock (_stateLock)
        {
            _topGpuHogName = topGpuName;
            _topGpuHogPercent = Math.Round(topGpuVal, 1);
            foreach (uint k in _lastSeenForegroundMs.Keys.Where(k => !livePids.Contains(k)).ToList())
                _lastSeenForegroundMs.Remove(k);
            foreach (uint k in _minimizedSinceMs.Keys.Where(k => !livePids.Contains(k)).ToList())
                _minimizedSinceMs.Remove(k);
            foreach (uint k in _lastKnownNames.Keys.Where(k => !livePids.Contains(k)).ToList())
                _lastKnownNames.Remove(k);
            foreach (uint k in _throttledProcs.Keys.Where(k => !livePids.Contains(k)).ToList())
                _throttledProcs.Remove(k);
            foreach (uint k in _lastAutoPidTrimMs.Keys.Where(k => !livePids.Contains(k)).ToList())
                _lastAutoPidTrimMs.Remove(k);
            _hardCappedProcs.RemoveWhere(k => !livePids.Contains(k));
            foreach (uint k in _hardCapCooldownUntilMs.Keys.Where(k => !livePids.Contains(k)).ToList())
                _hardCapCooldownUntilMs.Remove(k);
        }

        HashSet<uint> ecoPids;
        lock (_stateLock)
            ecoPids = _throttledProcs.Keys.ToHashSet();

        var top6 = sampled
            .OrderByDescending(x => x.PrivMb + x.CpuPct * 25.0 + x.GpuPct * 35.0)
            .Take(6)
            .ToList();

        // Always keep Cryo-frozen apps visible in the Boost list so users can always Thaw them even after CPU/GPU drop to 0%.
        foreach (var x in sampled)
        {
            if (!_cryo.IsFrozen((int)x.Pid))
                continue;
            if (!top6.Any(t => t.Pid == x.Pid))
                top6.Add(x);
        }

        var entries = new List<ProcessBoostEntry>(top6.Count);
        foreach (var x in top6)
        {
            bool isLocked = _elevatedLockedPids.Contains(x.Pid);
            if (!isLocked && !_isSelfElevated && !x.IsProtected)
            {
                IntPtr hProbe = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION, false, x.Pid);
                if (hProbe == IntPtr.Zero)
                {
                    isLocked = true;
                    _elevatedLockedPids.Add(x.Pid);
                }
                else
                {
                    Win32Native.CloseHandle(hProbe);
                }
            }

            entries.Add(new ProcessBoostEntry(
                (int)x.Pid,
                x.Name,
                Math.Round(x.WsMb, 1),
                Math.Round(x.PrivMb, 1),
                Math.Round(x.CpuPct, 1),
                ecoPids.Contains(x.Pid),
                fgTreePids.Contains((int)x.Pid) || string.Equals(x.Name, fgName, StringComparison.OrdinalIgnoreCase),
                x.IsProtected,
                Math.Round(x.GpuPct, 1),
                isLocked,
                _cryo.IsFrozen((int)x.Pid),
                _hybridCpu.IsECoreCaged((int)x.Pid),
                _hybridCpu.IsJobCapped((int)x.Pid)));
        }

        return entries;
    }

    private bool HasFocusChangedOrJustUsed(
        uint pid,
        string name,
        long tickStartFocusEpoch,
        long nowMs,
        long famLastFgMs)
    {
        if (Volatile.Read(ref _focusEpoch) != tickStartFocusEpoch)
            return true;

        if (famLastFgMs > 0 && (nowMs - famLastFgMs) < 15_000)
            return true;

        uint liveFg = GetForegroundPid(out string liveFgName);
        if (liveFg == pid || (!string.IsNullOrWhiteSpace(liveFgName) &&
                              string.Equals(liveFgName, name, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static HashSet<int> CollectProcessTree(
        int rootPid,
        Dictionary<int, List<int>> childrenByParent,
        Dictionary<int, int> parentByChild,
        IReadOnlyDictionary<int, string> nameByPid)
    {
        var tree = new HashSet<int>();
        if (rootPid <= 4)
            return tree;

        int walkRoot = rootPid;
        if (nameByPid.TryGetValue(rootPid, out string? rootName) && !string.IsNullOrEmpty(rootName))
        {
            // Walk up to immediate same-family ancestor so focusing a browser/Electron child includes the whole family tree.
            int cur = rootPid;
            for (int depth = 0; depth < 6; depth++)
            {
                if (!parentByChild.TryGetValue(cur, out int parent) || parent <= 4)
                    break;
                if (!nameByPid.TryGetValue(parent, out string? pName) ||
                    !string.Equals(pName, rootName, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                walkRoot = parent;
                cur = parent;
            }
        }

        var queue = new Queue<int>();
        queue.Enqueue(walkRoot);
        tree.Add(walkRoot);
        tree.Add(rootPid);

        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (!childrenByParent.TryGetValue(cur, out var children))
                continue;

            for (int i = 0; i < children.Count; i++)
            {
                int child = children[i];
                if (tree.Add(child))
                    queue.Enqueue(child);
            }
        }

        return tree;
    }

    private static (
        HashSet<uint> VisibleUnminimizedPids,
        HashSet<string> VisibleUnminimizedFamilies,
        HashSet<uint> MinimizedPids,
        HashSet<string> MinimizedFamilies,
        HashSet<int> UwpFgHostedPids)
        CollectWindowVisibilityState(IReadOnlyDictionary<int, string> nameByPid)
    {
        var visPids = new HashSet<uint>();
        var visFams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var minPids = new HashSet<uint>();
        var minFams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uwpFgHostedPids = new HashSet<int>();
        IntPtr fgHwnd = Win32Native.GetForegroundWindow();

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd))
                return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid <= 4)
                return true;

            bool iconic = Win32Native.IsIconic(hwnd);
            if (!iconic)
            {
                int cloaked = 0;
                Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_CLOAKED, out cloaked, sizeof(int));
                if (cloaked != 0)
                {
                    // Only treat shell-cloaked (Virtual Desktop / shell minimized) windows as minimized;
                    // ignore app-internal cloaked helper/splash windows unless no visible window exists.
                    if ((cloaked & Win32Native.DWM_CLOAKED_SHELL) != 0)
                        iconic = true;
                    else
                        return true;
                }
                else
                {
                    long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
                    bool isAppWindow = (exStyle & Win32Native.WS_EX_APPWINDOW) != 0;
                    if ((exStyle & Win32Native.WS_EX_TOOLWINDOW) != 0 && !isAppWindow)
                        return true;
                    if (!isAppWindow && Win32Native.GetWindow(hwnd, Win32Native.GW_OWNER) != IntPtr.Zero)
                        return true;
                    if ((exStyle & Win32Native.WS_EX_NOACTIVATE) != 0 && Win32Native.GetWindowTextLengthW(hwnd) == 0)
                        return true;
                    if (Win32Native.GetWindowRect(hwnd, out var rect) &&
                        ((rect.Right - rect.Left) < 40 || (rect.Bottom - rect.Top) < 40))
                    {
                        return true;
                    }
                }
            }

            if (iconic)
            {
                minPids.Add(pid);
                if (nameByPid.TryGetValue((int)pid, out string? nm) && !string.IsNullOrEmpty(nm))
                    minFams.Add(nm);
            }
            else
            {
                visPids.Add(pid);
                if (nameByPid.TryGetValue((int)pid, out string? nm) && !string.IsNullOrEmpty(nm))
                {
                    visFams.Add(nm);

                    // UWP apps wrap their real CoreWindow child inside ApplicationFrameHost.
                    if (string.Equals(nm, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        bool isFgHost = hwnd == fgHwnd;
                        Win32Native.EnumChildWindows(hwnd, (child, _) =>
                        {
                            Win32Native.GetWindowThreadProcessId(child, out uint cPid);
                            if (cPid > 4 && cPid != pid)
                            {
                                visPids.Add(cPid);
                                if (nameByPid.TryGetValue((int)cPid, out string? cNm) && !string.IsNullOrEmpty(cNm))
                                    visFams.Add(cNm);
                                if (isFgHost)
                                    uwpFgHostedPids.Add((int)cPid);
                            }
                            return true;
                        }, IntPtr.Zero);
                    }
                }
            }
            return true;
        }, IntPtr.Zero);

        foreach (string vFam in visFams)
            minFams.Remove(vFam);
        foreach (uint vPid in visPids)
            minPids.Remove(vPid);

        return (visPids, visFams, minPids, minFams, uwpFgHostedPids);
    }

    private void ApplyForegroundBoostIfNeeded(uint fgPid)
    {
        if (fgPid <= 4 || fgPid == _boostedFgPid)
            return;

        RestoreForegroundBoost();

        string? procName = null;
        try
        {
            using var p = Process.GetProcessById((int)fgPid);
            procName = p.ProcessName;
        }
        catch { }

        if (SystemBoostMath.IsProtectedProcessName(procName) ||
            string.Equals(procName, "ScreenClippingHost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(procName, "SnippingTool", StringComparison.OrdinalIgnoreCase))
            return;

        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, fgPid);
            if (hProc == IntPtr.Zero) return;

            var highQos = new Win32Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = 0u // Force P-Core high QoS
            };
            Win32Native.SetProcessInformation(
                hProc,
                Win32Native.ProcessPowerThrottling,
                ref highQos,
                (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>());

            var normalMem = new Win32Native.MEMORY_PRIORITY_INFORMATION
            {
                MemoryPriority = Win32Native.MEMORY_PRIORITY_NORMAL
            };
            Win32Native.SetProcessInformation(
                hProc,
                Win32Native.ProcessMemoryPriority,
                ref normalMem,
                (uint)Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>());

            int ioNorm = Win32Native.IoPriorityNormal;
            Win32Native.NtSetInformationProcess(hProc, Win32Native.ProcessIoPriority, ref ioNorm, sizeof(int));

            uint origPrio = Win32Native.GetPriorityClass(hProc);
            if (origPrio == Win32Native.NORMAL_PRIORITY_CLASS)
                Win32Native.SetPriorityClass(hProc, Win32Native.ABOVE_NORMAL_PRIORITY_CLASS);

            _boostedFgPid = fgPid;
            _boostedFgOrigPriority = origPrio;
        }
        catch { }
        finally
        {
            if (hProc != IntPtr.Zero) Win32Native.CloseHandle(hProc);
        }
    }

    private void RestoreForegroundBoost()
    {
        uint pid = _boostedFgPid;
        uint origPrio = _boostedFgOrigPriority;
        if (pid <= 4) return;
        _boostedFgPid = 0;
        _boostedFgOrigPriority = 0;

        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return;

            var defQos = new Win32Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = 0u,
                StateMask = 0u
            };
            Win32Native.SetProcessInformation(
                hProc,
                Win32Native.ProcessPowerThrottling,
                ref defQos,
                (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>());

            if (origPrio != 0 && origPrio == Win32Native.NORMAL_PRIORITY_CLASS)
                Win32Native.SetPriorityClass(hProc, origPrio);
        }
        catch { }
        finally
        {
            if (hProc != IntPtr.Zero) Win32Native.CloseHandle(hProc);
        }
    }

    private static bool TryApplyEcoQoSToPid(
        uint pid,
        bool stripTimerResolution,
        out uint origPriority,
        out bool accessDenied,
        uint priorityOverride = 0,
        bool preserveIoPriority = false)
    {
        origPriority = 0;
        accessDenied = false;
        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                accessDenied = Marshal.GetLastWin32Error() == 5;
                return false;
            }

            origPriority = Win32Native.GetPriorityClass(hProc);
            uint mask = Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED |
                        (stripTimerResolution ? Win32Native.PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION : 0u);
            var eco = new Win32Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = mask,
                StateMask = mask
            };
            bool ok = Win32Native.SetProcessInformation(
                hProc,
                Win32Native.ProcessPowerThrottling,
                ref eco,
                (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>());

            if (priorityOverride != 0)
                Win32Native.SetPriorityClass(hProc, priorityOverride);
            else if (origPriority == Win32Native.NORMAL_PRIORITY_CLASS || origPriority == Win32Native.ABOVE_NORMAL_PRIORITY_CLASS)
                Win32Native.SetPriorityClass(hProc, Win32Native.BELOW_NORMAL_PRIORITY_CLASS);

            if (!preserveIoPriority)
            {
                int ioLow = priorityOverride == Win32Native.IDLE_PRIORITY_CLASS
                    ? Win32Native.IoPriorityVeryLow
                    : Win32Native.IoPriorityLow;
                Win32Native.NtSetInformationProcess(hProc, Win32Native.ProcessIoPriority, ref ioLow, sizeof(int));

                var memPrio = new Win32Native.MEMORY_PRIORITY_INFORMATION
                {
                    MemoryPriority = priorityOverride == Win32Native.IDLE_PRIORITY_CLASS
                        ? Win32Native.MEMORY_PRIORITY_VERY_LOW
                        : Win32Native.MEMORY_PRIORITY_LOW
                };
                Win32Native.SetProcessInformation(
                    hProc,
                    Win32Native.ProcessMemoryPriority,
                    ref memPrio,
                    (uint)Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>());
            }
            return ok;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hProc != IntPtr.Zero) Win32Native.CloseHandle(hProc);
        }
    }

    private static bool IsWallpaperConfigFullscreenRun(uint pid)
    {
        try
        {
            if (!Win32Native.TryGetProcessImagePath(pid, out string exePath))
                return false;

            string? dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(dir)) return false;

            string cfgPath = Path.Combine(dir, "config.json");
            if (!File.Exists(cfgPath)) return false;

            return BoostGovernorMath.HasJsonStringProperty(
                File.ReadAllText(cfgPath),
                "playbackfullscreen",
                "run");
        }
        catch
        {
            return false;
        }
    }

    private void RestoreThrottledFamily(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return;

        List<uint> throttledPids;
        lock (_stateLock)
        {
            if (_throttledProcs.Count == 0)
                return;
            throttledPids = _throttledProcs.Keys.ToList();
        }

        foreach (uint pid in throttledPids)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (string.Equals(proc.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                    RestoreSingleThrottledProcess(pid);
            }
            catch { }
        }
    }

    private void RestoreSingleThrottledProcess(uint pid)
    {
        uint origPrio = 0;
        lock (_stateLock)
        {
            if (!_throttledProcs.TryGetValue(pid, out var st))
                return;
            origPrio = st.OrigPriority;
            _throttledProcs.Remove(pid);
        }

        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return;

            var defQos = new Win32Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED |
                              Win32Native.PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
                StateMask = 0u
            };
            Win32Native.SetProcessInformation(
                hProc,
                Win32Native.ProcessPowerThrottling,
                ref defQos,
                (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>());

            if (origPrio != 0)
                Win32Native.SetPriorityClass(hProc, origPrio);

            int ioNorm = Win32Native.IoPriorityNormal;
            Win32Native.NtSetInformationProcess(hProc, Win32Native.ProcessIoPriority, ref ioNorm, sizeof(int));

            var memNorm = new Win32Native.MEMORY_PRIORITY_INFORMATION
            {
                MemoryPriority = Win32Native.MEMORY_PRIORITY_NORMAL
            };
            Win32Native.SetProcessInformation(
                hProc,
                Win32Native.ProcessMemoryPriority,
                ref memNorm,
                (uint)Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>());
        }
        catch { }
        finally
        {
            if (hProc != IntPtr.Zero) Win32Native.CloseHandle(hProc);
        }
    }

    private void RestoreAllThrottledProcesses()
    {
        List<uint> pids;
        lock (_stateLock)
            pids = _throttledProcs.Keys.ToList();

        foreach (uint pid in pids)
            RestoreSingleThrottledProcess(pid);
    }

    private void TrySoftCompressIdleProcess(uint pid, long nowMs)
    {
        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = Win32Native.OpenProcess(
                Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                pid);
            if (hProc == IntPtr.Zero)
                return;

            // Non-locking soft trim only: lets Windows Memory Compression absorb cold pages with zero fault stalls.
            if (Win32Native.SetProcessWorkingSetSizeEx(hProc, new IntPtr(-1), new IntPtr(-1), 0u))
            {
                lock (_stateLock)
                {
                    _hardCappedProcs.Add(pid);
                    _hardCapCooldownUntilMs[pid] = nowMs + 180_000L;
                }
            }
        }
        catch { }
        finally
        {
            if (hProc != IntPtr.Zero) Win32Native.CloseHandle(hProc);
        }
    }

    private void ReleaseHardRamCap(uint pid)
    {
        lock (_stateLock)
            _hardCappedProcs.Remove(pid);
    }

    private void ReleaseAllHardRamCaps()
    {
        lock (_stateLock)
            _hardCappedProcs.Clear();
    }

    private void PublishSnapshotOnly()
    {
        var perf = ReadPerfInfo();
        IReadOnlyList<ProcessBoostEntry> procs;
        string fgName;
        lock (_stateLock)
        {
            var cur = _latestSnapshot.TopProcesses;
            var updated = new List<ProcessBoostEntry>(cur.Count);
            for (int i = 0; i < cur.Count; i++)
            {
                var p = cur[i];
                updated.Add(p with
                {
                    IsEcoQoS = _throttledProcs.ContainsKey((uint)p.Pid),
                    IsCryoFrozen = _cryo.IsFrozen(p.Pid),
                    IsECoreCaged = _hybridCpu.IsECoreCaged(p.Pid),
                    IsJobCapped = _hybridCpu.IsJobCapped(p.Pid)
                });
            }
            procs = updated;
            fgName = _lastFgName;
        }
        PublishSnapshotWithPerf(perf, fgName, procs);
    }

    private void PublishSnapshotWithPerf(
        Win32Native.PERFORMANCE_INFORMATION perf,
        string fgName,
        IReadOnlyList<ProcessBoostEntry> topProcesses)
    {
        ulong pageSize = Math.Max(4096UL, perf.PageSize.ToUInt64());
        double totalGb = perf.PhysicalTotal.ToUInt64() * pageSize / (1024.0 * 1024.0 * 1024.0);
        double availGb = perf.PhysicalAvailable.ToUInt64() * pageSize / (1024.0 * 1024.0 * 1024.0);
        double usedGb = Math.Max(0, totalGb - availGb);
        int pct = totalGb > 0 ? (int)Math.Round(100.0 * usedGb / totalGb) : 0;
        double commitUsedGb = perf.CommitTotal.ToUInt64() * pageSize / (1024.0 * 1024.0 * 1024.0);
        double commitLimitGb = perf.CommitLimit.ToUInt64() * pageSize / (1024.0 * 1024.0 * 1024.0);
        double cacheGb = perf.SystemCache.ToUInt64() * pageSize / (1024.0 * 1024.0 * 1024.0);

        SystemBoostSnapshot snap;
        lock (_stateLock)
        {
            snap = new SystemBoostSnapshot
            {
                RamUsedGb = Math.Round(usedGb, 2),
                RamTotalGb = Math.Round(totalGb, 2),
                RamAvailableGb = Math.Round(availGb, 2),
                RamUsagePercent = pct,
                CommitUsedGb = Math.Round(commitUsedGb, 2),
                CommitLimitGb = Math.Round(commitLimitGb, 2),
                SystemCacheGb = Math.Round(cacheGb, 2),
                SessionReclaimedMb = _sessionReclaimedMb,
                SessionCombinedMb = _sessionCombinedMb,
                AutoReclaimCount = _autoReclaimCount,
                EcoQoSProcessCount = _throttledProcs.Count,
                CryoFrozenCount = _cryo.FrozenCount,
                ECoreCagedCount = _hybridCpu.ECoreCagedCount,
                JobCappedCount = _hybridCpu.JobCappedCount,
                HardRamCappedCount = _hardCappedProcs.Count,
                DwmSharedGpuMb = Math.Round(_latestDwmSharedGpuMb, 1),
                OsMemoryStatus = _cachedOsMemoryStatus,
                IsHybridCpu = _hybridCpu.Partition.IsHybrid,
                CpuTopologySummary = _hybridCpu.GetTopologySummary(),
                ForegroundProcessName = string.IsNullOrEmpty(fgName) ? _lastFgName : fgName,
                ForegroundBoostActive = _enableForegroundBoost && !_isFullscreenGame && _boostedFgPid > 4,
                LastActionSummary = _lastActionSummary,
                TopGpuHogName = _topGpuHogName,
                TopGpuHogPercent = _topGpuHogPercent,
                ConflictingCleaners = _cachedCleaners,
                BloatServices = _cachedBloatServices,
                HasBloatServiceBackup = _cachedHasBloatBackup,
                TopProcesses = topProcesses.Count > 0 ? topProcesses : _latestSnapshot.TopProcesses
            };
            _latestSnapshot = snap;
        }

        SnapshotUpdated?.Invoke(snap);
    }

    private static Win32Native.PERFORMANCE_INFORMATION ReadPerfInfo()
    {
        var info = new Win32Native.PERFORMANCE_INFORMATION
        {
            cb = (uint)Marshal.SizeOf<Win32Native.PERFORMANCE_INFORMATION>()
        };
        Win32Native.GetPerformanceInfo(out info, info.cb);
        return info;
    }

    private static uint GetForegroundPid(out string procName)
    {
        procName = "";
        IntPtr hwnd = Win32Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return 0;
        Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid > 4)
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch { }
        }
        return pid;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        _timer?.Dispose();
        _timer = null;

        UninstallForegroundHooks();
        ReleaseAllHardRamCaps();
        _cryo.Dispose();
        _hybridCpu.Dispose();
        _sampler.Dispose();
        RestoreForegroundBoost();
        RestoreAllThrottledProcesses();
    }
}
