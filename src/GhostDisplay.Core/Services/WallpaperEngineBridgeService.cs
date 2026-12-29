using System.Diagnostics;
using System.Text.Json;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class WallpaperEngineBridgeService
{
    private const string BackupFileName = "wallpaper_parked_backup.json";
    private const string VirtualSyncBackupFileName = "wallpaper_virtual_sync_backup.json";

    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd"
    };

    private readonly object _sync = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly string _backupPath;
    private readonly string _virtualSyncBackupPath;
    private Dictionary<int, string> _memoryBackup = new();
    private List<WallpaperConfigParser.SavedVirtualWallpaperAssignment> _savedVirtualAssignments = new();
    private int _lastSeenWallpaperPid;
    private bool _pausedByOcclusion;
    private int _occludedStreak;
    private long _lastOcclusionToggleMs;
    private long _suppressOcclusionUntilMs;
    private bool _loggedZeroParkedEntries;

    public WallpaperEngineBridgeService(SettingsStore store)
    {
        _backupPath = Path.Combine(store.AppDataFolder, BackupFileName);
        _virtualSyncBackupPath = Path.Combine(store.AppDataFolder, VirtualSyncBackupFileName);
    }

    public bool HasPendingParkedBackup()
    {
        lock (_sync)
        {
            return _memoryBackup.Count > 0 || File.Exists(_backupPath);
        }
    }

    private void SuppressOcclusionPauseFor(int durationMs)
    {
        long target = Environment.TickCount64 + Math.Max(0, durationMs);
        lock (_sync)
        {
            _occludedStreak = 0;
            if (target > _suppressOcclusionUntilMs)
                _suppressOcclusionUntilMs = target;
        }
        ResumeFromOcclusionPause();
    }

    public int SuppressParkedMonitors(
        IReadOnlyList<string> parkedPhysicalDevicePaths,
        IReadOnlyList<string>? activeVirtualDevicePaths = null,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)>? mirrorPairs = null,
        bool forceOpenVirtual = false)
    {
        if (parkedPhysicalDevicePaths.Count == 0 && (mirrorPairs == null || mirrorPairs.Count == 0))
            return 0;

        SuppressOcclusionPauseFor(10_000);

        if (!TryGetWallpaperEnginePidAndExe(out int curWpPid, out string exePath))
            return 0;

        lock (_sync)
        {
            _lastSeenWallpaperPid = curWpPid;
        }

        string? dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir))
            return 0;

        string cfgPath = Path.Combine(dir, "config.json");
        if (!File.Exists(cfgPath))
            return 0;

        string json;
        try
        {
            json = File.ReadAllText(cfgPath);
        }
        catch
        {
            return 0;
        }

        var entries = WallpaperConfigParser.ParseMonitorLocationsAndWallpapers(
            json,
            parkedPhysicalDevicePaths,
            activeVirtualDevicePaths);

        Dictionary<int, string>? backupSnapshot = null;
        if (entries.Count > 0)
        {
            lock (_sync)
            {
                var backup = LoadBackupUnsafe();
                foreach (var entry in entries)
                {
                    if (!string.IsNullOrWhiteSpace(entry.WallpaperFile))
                        backup[entry.Location] = entry.WallpaperFile;
                    else if (!backup.ContainsKey(entry.Location))
                        backup[entry.Location] = "";
                }
                _memoryBackup = backup;
                SaveBackupUnsafe(backup);
                backupSnapshot = new Dictionary<int, string>(backup);
            }
        }
        else
        {
            lock (_sync)
            {
                var backup = _memoryBackup.Count > 0 ? _memoryBackup : LoadBackupUnsafe();
                if (backup.Count > 0)
                    backupSnapshot = new Dictionary<int, string>(backup);
            }
        }

        if (mirrorPairs is { Count: > 0 })
        {
            var savedVirtuals = WallpaperConfigParser.BuildSavedVirtualAssignments(json, mirrorPairs, backupSnapshot);
            if (savedVirtuals.Count > 0)
            {
                lock (_sync)
                {
                    _savedVirtualAssignments = savedVirtuals.ToList();
                    SaveVirtualBackupUnsafe(_savedVirtualAssignments);
                }
            }

            if (WallpaperConfigParser.TryBuildSyncedVirtualConfigJson(
                    json,
                    mirrorPairs,
                    backupSnapshot,
                    out _,
                    out _,
                    out int cfgPropCount))
            {
                if (TryApplyConfigSyncAndReload(exePath, dir, cfgPath, mirrorPairs, backupSnapshot, out int appliedWps))
                {
                    AppLogger.Info(
                        "Wallpaper",
                        $"Synced full wallpaper settings (including color/LUT filters) to {appliedWps}/{cfgPropCount} virtual screen(s) via config.json and reloaded Wallpaper Engine");
                    return entries.Count;
                }
            }

            var syncEntries = WallpaperConfigParser.ParseVirtualSyncEntries(
                json,
                mirrorPairs,
                backupSnapshot,
                forceOpen: forceOpenVirtual);
            int syncedCount = 0;
            var syncedLocs = new List<string>(syncEntries.Count);
            foreach (var sync in syncEntries)
            {
                string cliFile = WallpaperConfigParser.ResolveCliWallpaperFile(sync.DesiredWallpaperFile);
                if (string.IsNullOrWhiteSpace(cliFile) || !File.Exists(cliFile))
                    continue;
                if (RunControlCommand(exePath, $"-control openWallpaper -file \"{cliFile}\" -location Monitor{sync.VirtualLocation}"))
                {
                    syncedCount++;
                    syncedLocs.Add($"Monitor{sync.VirtualLocation}");
                }
            }

            if (syncedCount > 0)
            {
                AppLogger.Info("Wallpaper", $"Transferred {syncedCount} wallpaper(s) to virtual screen(s) ({string.Join(", ", syncedLocs)})");
            }

            var propEntries = WallpaperConfigParser.ParseVirtualPropertySyncEntries(json, mirrorPairs, backupSnapshot);
            if (propEntries.Count > 0)
            {
                if (syncedCount > 0)
                    Thread.Sleep(700);

                int propsApplied = 0;
                var propLocs = new List<string>(propEntries.Count);
                foreach (var prop in propEntries)
                {
                    if (RunControlCommand(exePath, $"-control applyProperties -properties RAW~({prop.PropertiesJson})~END -location Monitor{prop.VirtualLocation}"))
                    {
                        propsApplied++;
                        propLocs.Add($"Monitor{prop.VirtualLocation}");
                    }
                }

                if (propsApplied > 0)
                {
                    AppLogger.Info("Wallpaper", $"Applied saved wallpaper settings to {propsApplied} virtual screen(s) ({string.Join(", ", propLocs)})");
                }
            }
        }

        if (entries.Count == 0)
        {
            bool shouldLog = false;
            lock (_sync)
            {
                if (!_loggedZeroParkedEntries)
                {
                    _loggedZeroParkedEntries = true;
                    shouldLog = true;
                }
            }
            if (shouldLog)
            {
                AppLogger.Warn(
                    "Wallpaper",
                    $"No parked Wallpaper Engine monitor entries matched config.json ({parkedPhysicalDevicePaths.Count} parked path(s))");
            }
            return 0;
        }

        int closed = 0;
        var closedLocs = new List<string>(entries.Count);
        foreach (var entry in entries)
        {
            if (RunControlCommand(exePath, $"-control closeWallpaper -location Monitor{entry.Location}"))
            {
                closed++;
                closedLocs.Add($"Monitor{entry.Location}");
            }
        }

        if (closed > 0)
        {
            AppLogger.Info(
                "Wallpaper",
                $"Removed wallpapers from {closed} parked physical monitor(s) ({string.Join(", ", closedLocs)})");
        }

        return closed;
    }

    public int RestoreParkedMonitors()
    {
        ResumeFromOcclusionPause();

        Dictionary<int, string> backup;
        lock (_sync)
        {
            backup = _memoryBackup.Count > 0 ? new Dictionary<int, string>(_memoryBackup) : LoadBackupUnsafe();
        }

        if (backup.Count == 0)
            return 0;

        if (!TryGetWallpaperEngineExe(out string exePath))
            return 0;

        int restored = 0;
        foreach (var (location, rawFile) in backup)
        {
            if (string.IsNullOrWhiteSpace(rawFile))
                continue;

            string cliFile = WallpaperConfigParser.ResolveCliWallpaperFile(rawFile);
            if (string.IsNullOrWhiteSpace(cliFile) || !File.Exists(cliFile))
                continue;

            if (RunControlCommand(exePath, $"-control openWallpaper -file \"{cliFile}\" -location Monitor{location}"))
                restored++;
        }

        lock (_sync)
        {
            _memoryBackup.Clear();
            DeleteBackupUnsafe();
            _savedVirtualAssignments.Clear();
            DeleteVirtualBackupUnsafe();
            _lastSeenWallpaperPid = 0;
        }

        if (restored > 0)
            AppLogger.Info("Wallpaper", $"Restored Wallpaper Engine wallpapers on {restored} physical monitor(s)");

        return restored;
    }

    public bool SyncIfWallpaperEngineRelaunched(bool allowWithoutSavedBackup = false)
    {
        if (!TryGetWallpaperEnginePidAndExe(out int pid, out _))
        {
            lock (_sync)
            {
                _lastSeenWallpaperPid = 0;
            }
            return false;
        }

        lock (_sync)
        {
            if (pid == _lastSeenWallpaperPid)
                return false;

            _lastSeenWallpaperPid = pid;
            bool hasSaved = _savedVirtualAssignments.Count > 0 || File.Exists(_virtualSyncBackupPath);
            return allowWithoutSavedBackup || hasSaved;
        }
    }

    public int ForceReapplySavedVirtualWallpapers(
        IReadOnlyList<string> parkedPhysicalDevicePaths,
        IReadOnlyList<string>? activeVirtualDevicePaths = null,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)>? mirrorPairs = null) =>
        ForceReapplySavedVirtualWallpapers(parkedPhysicalDevicePaths, activeVirtualDevicePaths, mirrorPairs, out _);

    public int ForceReapplySavedVirtualWallpapers(
        IReadOnlyList<string> parkedPhysicalDevicePaths,
        IReadOnlyList<string>? activeVirtualDevicePaths,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)>? mirrorPairs,
        out bool reloadedViaConfig)
    {
        reloadedViaConfig = false;
        SuppressOcclusionPauseFor(10_000);
        if (!TryGetWallpaperEnginePidAndExe(out int pid, out string exePath))
            return 0;

        List<WallpaperConfigParser.SavedVirtualWallpaperAssignment> saved;
        Dictionary<int, string> backupSnapshot;
        lock (_sync)
        {
            _lastSeenWallpaperPid = pid;
            saved = _savedVirtualAssignments.Count > 0
                ? new List<WallpaperConfigParser.SavedVirtualWallpaperAssignment>(_savedVirtualAssignments)
                : LoadVirtualBackupUnsafe();
            if (_savedVirtualAssignments.Count == 0 && saved.Count > 0)
                _savedVirtualAssignments = new List<WallpaperConfigParser.SavedVirtualWallpaperAssignment>(saved);

            var rawBackup = _memoryBackup.Count > 0 ? _memoryBackup : LoadBackupUnsafe();
            backupSnapshot = new Dictionary<int, string>(rawBackup);
        }

        string? dir = Path.GetDirectoryName(exePath);
        string? cfgPath = !string.IsNullOrEmpty(dir) ? Path.Combine(dir, "config.json") : null;
        string? cfgJson = null;
        if (!string.IsNullOrEmpty(cfgPath))
        {
            try
            {
                if (File.Exists(cfgPath))
                    cfgJson = File.ReadAllText(cfgPath);
            }
            catch { }
        }

        var effectivePairs = new List<(string PhysicalPath, string VirtualPath)>();
        if (mirrorPairs is { Count: > 0 })
        {
            effectivePairs.AddRange(mirrorPairs.Where(p =>
                !string.IsNullOrWhiteSpace(p.PhysicalPath) && !string.IsNullOrWhiteSpace(p.VirtualPath)));
        }
        else
        {
            foreach (var item in saved)
            {
                if (!string.IsNullOrWhiteSpace(item.PhysicalDevicePath) && !string.IsNullOrWhiteSpace(item.VirtualDevicePath))
                    effectivePairs.Add((item.PhysicalDevicePath, item.VirtualDevicePath));
            }
        }

        if (!string.IsNullOrWhiteSpace(cfgJson))
        {
            foreach (var item in saved)
            {
                if (string.IsNullOrWhiteSpace(item.PhysicalDevicePath) || string.IsNullOrWhiteSpace(item.WallpaperFile))
                    continue;
                int pLoc = WallpaperConfigParser.ResolveMonitorLocationForDevice(cfgJson, item.PhysicalDevicePath);
                if (pLoc >= 0 && (!backupSnapshot.TryGetValue(pLoc, out string? existing) || string.IsNullOrWhiteSpace(existing)))
                    backupSnapshot[pLoc] = item.WallpaperFile;
            }

            if (effectivePairs.Count > 0)
            {
                if (saved.Count == 0)
                {
                    var rebuilt = WallpaperConfigParser.BuildSavedVirtualAssignments(cfgJson, effectivePairs, backupSnapshot);
                    if (rebuilt.Count > 0)
                    {
                        saved = rebuilt.ToList();
                        lock (_sync)
                        {
                            _savedVirtualAssignments = new List<WallpaperConfigParser.SavedVirtualWallpaperAssignment>(saved);
                            SaveVirtualBackupUnsafe(_savedVirtualAssignments);
                        }
                    }
                }

                if (!string.IsNullOrEmpty(dir) &&
                    !string.IsNullOrEmpty(cfgPath) &&
                    WallpaperConfigParser.TryBuildSyncedVirtualConfigJson(
                        cfgJson,
                        effectivePairs,
                        backupSnapshot,
                        out _,
                        out _,
                        out int cfgPropCount))
                {
                    if (TryApplyConfigSyncAndReload(exePath, dir, cfgPath, effectivePairs, backupSnapshot, out int appliedWps))
                    {
                        reloadedViaConfig = true;
                        AppLogger.Info(
                            "Wallpaper",
                            $"Synced full wallpaper settings (including color/LUT filters) to {appliedWps}/{cfgPropCount} virtual screen(s) after Wallpaper Engine launch/relaunch");
                        return Math.Max(appliedWps, 1);
                    }
                }
            }
        }

        if (saved.Count == 0)
            return 0;

        int applied = 0;
        var appliedLocs = new List<(int Loc, string? Props)>(saved.Count);
        foreach (var item in saved)
        {
            string cliFile = WallpaperConfigParser.ResolveCliWallpaperFile(item.WallpaperFile);
            if (string.IsNullOrWhiteSpace(cliFile) || !File.Exists(cliFile))
                continue;

            int liveLoc = !string.IsNullOrWhiteSpace(cfgJson)
                ? WallpaperConfigParser.ResolveMonitorLocationForDevice(cfgJson, item.VirtualDevicePath)
                : -1;
            int targetLoc = liveLoc >= 0 ? liveLoc : item.VirtualLocation;

            if (RunControlCommand(exePath, $"-control openWallpaper -file \"{cliFile}\" -location Monitor{targetLoc}"))
            {
                applied++;
                appliedLocs.Add((targetLoc, item.PropertiesJson));
            }
        }

        if (applied > 0)
        {
            Thread.Sleep(700);
            foreach (var (loc, propsJson) in appliedLocs)
            {
                if (!string.IsNullOrWhiteSpace(propsJson))
                    RunControlCommand(exePath, $"-control applyProperties -properties RAW~({propsJson})~END -location Monitor{loc}");
            }
        }

        if (!string.IsNullOrWhiteSpace(cfgJson) && parkedPhysicalDevicePaths.Count > 0)
        {
            var parkedEntries = WallpaperConfigParser.ParseMonitorLocationsAndWallpapers(
                cfgJson,
                parkedPhysicalDevicePaths,
                activeVirtualDevicePaths);
            foreach (var pe in parkedEntries)
                RunControlCommand(exePath, $"-control closeWallpaper -location Monitor{pe.Location}");
        }

        if (applied > 0)
        {
            AppLogger.Info("Wallpaper", $"Re-applied {applied} saved main wallpaper(s) + settings after Wallpaper Engine relaunch");
        }

        return applied;
    }

    public void UpdateDesktopOcclusionPause(IReadOnlyList<MonitorRect> interactiveMonitors, bool enabled)
    {
        if (!IsWallpaperEngineRunning())
        {
            lock (_sync)
            {
                _pausedByOcclusion = false;
                _occludedStreak = 0;
            }
            return;
        }

        if (!enabled || interactiveMonitors.Count == 0)
        {
            ResumeFromOcclusionPause();
            return;
        }

        long suppressUntil;
        lock (_sync)
        {
            suppressUntil = _suppressOcclusionUntilMs;
        }
        if (Environment.TickCount64 < suppressUntil)
        {
            ResumeFromOcclusionPause();
            return;
        }

        var opaqueWindows = new List<MonitorRect>(16);
        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindow(hwnd) ||
                !Win32Native.IsWindowVisible(hwnd) ||
                Win32Native.IsIconic(hwnd))
            {
                return true;
            }

            long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
            if ((style & Win32Native.WS_CHILD) != 0)
                return true;

            long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            if ((exStyle & (Win32Native.WS_EX_TRANSPARENT | Win32Native.WS_EX_LAYERED)) != 0)
                return true;

            if (!Win32Native.GetWindowRect(hwnd, out var wr) || wr.Width < 400 || wr.Height < 300)
                return true;

            if (Win32Native.IsWindowCloaked(hwnd))
                return true;

            string cls = Win32Native.GetClassName(hwnd);
            if (!string.IsNullOrEmpty(cls) && ShellClasses.Contains(cls))
                return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _ownPid)
                return true;

            opaqueWindows.Add(new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height));
            return true;
        }, IntPtr.Zero);

        bool allCovered = WallpaperConfigParser.AreAllMonitorsOccluded(interactiveMonitors, opaqueWindows);
        long nowMs = Environment.TickCount64;
        bool shouldPauseNow = false;
        bool shouldResumeNow = false;

        lock (_sync)
        {
            bool cooldownReady = _lastOcclusionToggleMs == 0 || (nowMs - _lastOcclusionToggleMs) >= 3_500;
            if (allCovered)
            {
                _occludedStreak++;
                if (!_pausedByOcclusion && _occludedStreak >= 2 && cooldownReady)
                    shouldPauseNow = true;
            }
            else
            {
                _occludedStreak = 0;
                if (_pausedByOcclusion && cooldownReady)
                    shouldResumeNow = true;
            }
        }

        if (shouldPauseNow && TryGetWallpaperEngineExe(out string pauseExe))
        {
            if (RunControlCommand(pauseExe, "-control pause"))
            {
                lock (_sync)
                {
                    _pausedByOcclusion = true;
                    _lastOcclusionToggleMs = Environment.TickCount64;
                }
                AppLogger.Info("Wallpaper", "Auto-paused Wallpaper Engine (all interactive screens covered by opaque windows -> 0% GPU)");
            }
        }
        else if (shouldResumeNow)
        {
            ResumeFromOcclusionPause();
        }
    }

    private void ResumeFromOcclusionPause()
    {
        bool wasPaused;
        lock (_sync)
        {
            wasPaused = _pausedByOcclusion;
            _occludedStreak = 0;
            _pausedByOcclusion = false;
            if (wasPaused)
                _lastOcclusionToggleMs = Environment.TickCount64;
        }

        if (!wasPaused)
            return;

        if (TryGetWallpaperEngineExe(out string exePath) &&
            RunControlCommand(exePath, "-control play"))
        {
            AppLogger.Info("Wallpaper", "Resumed Wallpaper Engine (desktop visible)");
        }
    }

    private bool TryApplyConfigSyncAndReload(
        string exePath,
        string dir,
        string cfgPath,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)> mirrorPairs,
        IReadOnlyDictionary<int, string>? fallbackPhysicalWallpapers,
        out int appliedWallpapers)
    {
        appliedWallpapers = 0;
        try
        {
            foreach (string procName in new[] { "wallpaperui", "wallpaper64", "wallpaper32" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        using (p)
                        {
                            try
                            {
                                if (p.MainWindowHandle != IntPtr.Zero)
                                    p.CloseMainWindow();
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            var deadline = Environment.TickCount64 + 1200;
            while (Environment.TickCount64 < deadline && IsWallpaperEngineRunning())
                Thread.Sleep(100);

            foreach (string procName in new[] { "wallpaper64", "wallpaper32" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        using (p)
                        {
                            try
                            {
                                if (!p.HasExited)
                                {
                                    p.Kill(entireProcessTree: false);
                                    p.WaitForExit(1500);
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            Thread.Sleep(200);

            try
            {
                using var wpKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WallpaperEngine", writable: true);
                wpKey?.DeleteValue("faultyShutdown", throwOnMissingValue: false);
            }
            catch { }

            string freshJson = File.ReadAllText(cfgPath);
            if (WallpaperConfigParser.TryBuildSyncedVirtualConfigJson(
                    freshJson,
                    mirrorPairs,
                    fallbackPhysicalWallpapers,
                    out string updatedJson,
                    out appliedWallpapers,
                    out _))
            {
                string tmp = cfgPath + ".tmp";
                File.WriteAllText(tmp, updatedJson);
                File.Move(tmp, cfgPath, overwrite: true);
            }

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "-silent",
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = false
            };
            using var launched = Process.Start(psi);
            if (launched != null)
            {
                lock (_sync)
                {
                    _lastSeenWallpaperPid = launched.Id;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Wallpaper", $"TryApplyConfigSyncAndReload failed: {ex.Message}");
            return false;
        }
    }

    private static bool IsWallpaperEngineRunning()
    {
        foreach (string procName in new[] { "wallpaper64", "wallpaper32" })
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                bool any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (any)
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static bool TryGetWallpaperEngineExe(out string exePath) =>
        TryGetWallpaperEnginePidAndExe(out _, out exePath);

    private static bool TryGetWallpaperEnginePidAndExe(out int pid, out string exePath)
    {
        pid = 0;
        exePath = "";
        foreach (string procName in new[] { "wallpaper64", "wallpaper32" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    using (p)
                    {
                        string? path = null;
                        try { path = p.MainModule?.FileName; } catch { }
                        if (string.IsNullOrWhiteSpace(path))
                            Win32Native.TryGetProcessImagePath((uint)p.Id, out path);
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        {
                            pid = p.Id;
                            exePath = path;
                            return true;
                        }
                    }
                }
            }
            catch { }
        }
        return false;
    }

    private static bool RunControlCommand(string exePath, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return false;

            proc.WaitForExit(1500);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private Dictionary<int, string> LoadBackupUnsafe()
    {
        try
        {
            if (File.Exists(_backupPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<int, string>>(File.ReadAllText(_backupPath));
                if (parsed != null)
                    return parsed;
            }
        }
        catch { }
        return new Dictionary<int, string>();
    }

    private void SaveBackupUnsafe(Dictionary<int, string> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_backupPath)!);
            File.WriteAllText(_backupPath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void DeleteBackupUnsafe()
    {
        try
        {
            if (File.Exists(_backupPath))
                File.Delete(_backupPath);
        }
        catch { }
    }

    private List<WallpaperConfigParser.SavedVirtualWallpaperAssignment> LoadVirtualBackupUnsafe()
    {
        try
        {
            if (File.Exists(_virtualSyncBackupPath))
            {
                var parsed = JsonSerializer.Deserialize<List<WallpaperConfigParser.SavedVirtualWallpaperAssignment>>(
                    File.ReadAllText(_virtualSyncBackupPath));
                if (parsed != null)
                    return parsed;
            }
        }
        catch { }
        return new List<WallpaperConfigParser.SavedVirtualWallpaperAssignment>();
    }

    private void SaveVirtualBackupUnsafe(List<WallpaperConfigParser.SavedVirtualWallpaperAssignment> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_virtualSyncBackupPath)!);
            File.WriteAllText(_virtualSyncBackupPath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void DeleteVirtualBackupUnsafe()
    {
        try
        {
            if (File.Exists(_virtualSyncBackupPath))
                File.Delete(_virtualSyncBackupPath);
        }
        catch { }
    }
}
