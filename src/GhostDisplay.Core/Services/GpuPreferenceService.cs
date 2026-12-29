using System.Diagnostics;
using System.Text.Json;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public sealed class GpuPreferenceService
{
    private const string RegPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string BackupFileName = "gpu_prefs_backup.json";

    private static readonly string[] TargetProcessNames =
    {
        "explorer",
        "StartMenuExperienceHost",
        "SearchHost",
        "ShellExperienceHost",
        "GhostDisplay.App",
        "Taskmgr",
        "FPilot",
        "Files",
        "WindowsTerminal",
        "firefox",
        "zen",
        "brave",
        "chrome",
        "msedge",
        "Antigravity",
        "Code",
        "Discord",
        "Spotify",
        "Notion",
        "Obsidian"
    };

    private sealed record CandidateTarget(string DisplayName, string ExePath, string? MsixAumidKey = null);

    public GpuOffloadSummary GetSummary(SettingsStore store)
    {
        var targets = DiscoverTargets();
        var pendingNames = new List<string>();
        int routed = 0;

        using var key = Registry.CurrentUser.OpenSubKey(RegPath, writable: false);
        foreach (var t in targets)
        {
            bool exeRouted = IsHighPerfRouted(key?.GetValue(t.ExePath) as string);
            bool aumidRouted = string.IsNullOrEmpty(t.MsixAumidKey) ||
                               IsHighPerfRouted(key?.GetValue(t.MsixAumidKey) as string);
            if (exeRouted && aumidRouted)
                routed++;
            else
                pendingNames.Add(t.DisplayName);
        }

        string backupPath = Path.Combine(store.AppDataFolder, BackupFileName);
        return new GpuOffloadSummary(
            targets.Count,
            routed,
            pendingNames.Count,
            pendingNames,
            File.Exists(backupPath));
    }

    public (int UpdatedCount, IReadOnlyList<string> Names) OffloadPendingToRtx(SettingsStore store)
    {
        var targets = DiscoverTargets();
        if (targets.Count == 0) return (0, Array.Empty<string>());

        string backupPath = Path.Combine(store.AppDataFolder, BackupFileName);
        var backup = LoadBackup(backupPath);

        using var key = Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
        if (key == null) return (0, Array.Empty<string>());

        var updatedNames = new List<string>();
        foreach (var t in targets)
        {
            bool changed = false;

            string? existing = key.GetValue(t.ExePath) as string;
            if (!IsHighPerfRouted(existing))
            {
                if (!backup.ContainsKey(t.ExePath))
                    backup[t.ExePath] = existing;

                key.SetValue(t.ExePath, GpuPreferenceMath.BuildHighPerfValue(existing), RegistryValueKind.String);
                changed = true;
            }

            if (!string.IsNullOrEmpty(t.MsixAumidKey))
            {
                string? existingAumid = key.GetValue(t.MsixAumidKey) as string;
                if (!IsHighPerfRouted(existingAumid))
                {
                    if (!backup.ContainsKey(t.MsixAumidKey))
                        backup[t.MsixAumidKey] = existingAumid;

                    key.SetValue(t.MsixAumidKey, GpuPreferenceMath.BuildHighPerfValue(existingAumid), RegistryValueKind.String);
                    changed = true;
                }
            }

            if (changed)
                updatedNames.Add(t.DisplayName);
        }

        if (updatedNames.Count > 0)
            SaveBackup(backupPath, backup);

        return (updatedNames.Count, updatedNames);
    }

    public void SyncCurrentExePathIfPreviouslyOffloaded(SettingsStore store)
    {
        try
        {
            string? curExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(curExe) || !File.Exists(curExe))
                return;

            string backupPath = Path.Combine(store.AppDataFolder, BackupFileName);
            if (!File.Exists(backupPath))
                return;

            var backup = LoadBackup(backupPath);
            bool previouslyOffloadedApp = backup.Keys.Any(k =>
                k.EndsWith(@"\GhostDisplay.App.exe", StringComparison.OrdinalIgnoreCase));
            if (!previouslyOffloadedApp)
                return;

            using var key = Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
            if (key == null) return;

            string? existing = key.GetValue(curExe) as string;
            if (IsHighPerfRouted(existing))
                return;

            if (!backup.ContainsKey(curExe))
            {
                backup[curExe] = existing;
                SaveBackup(backupPath, backup);
            }

            key.SetValue(curExe, GpuPreferenceMath.BuildHighPerfValue(existing), RegistryValueKind.String);
            AppLogger.Info("GpuPrefs", $"Synced RTX preference for current executable '{curExe}'");
        }
        catch { }
    }

    public int RestoreBackup(SettingsStore store)
    {
        string backupPath = Path.Combine(store.AppDataFolder, BackupFileName);
        if (!File.Exists(backupPath)) return 0;

        var backup = LoadBackup(backupPath);
        if (backup.Count == 0)
        {
            File.Delete(backupPath);
            return 0;
        }

        using var key = Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
        int restored = 0;
        if (key != null)
        {
            foreach (var (exePath, original) in backup)
            {
                if (original == null)
                    key.DeleteValue(exePath, throwOnMissingValue: false);
                else
                    key.SetValue(exePath, original, RegistryValueKind.String);
                restored++;
            }
        }

        File.Delete(backupPath);
        return restored;
    }

    public (int CleanedCount, bool NeedsNotchRestart) SanitizeHybridCompositorOverrides(SettingsStore store)
    {
        int cleanedCount = 0;
        bool needsNotchRestart = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath, writable: true);
            if (key == null)
                return (0, false);

            string backupPath = Path.Combine(store.AppDataFolder, BackupFileName);
            bool backupExisted = File.Exists(backupPath);
            var backup = LoadBackup(backupPath);
            bool backupModified = false;

            foreach (string name in key.GetValueNames())
            {
                string? val = key.GetValue(name) as string;
                if (GpuPreferenceMath.IsPhysicalPanelOverlayKey(name))
                {
                    key.DeleteValue(name, throwOnMissingValue: false);
                    cleanedCount++;
                    if (backup.TryGetValue(name, out string? orig) && orig == null && backup.Remove(name))
                        backupModified = true;
                    if (name.Contains("NotchPixel", StringComparison.OrdinalIgnoreCase) && IsProcessRunning("NotchPixel"))
                        needsNotchRestart = true;
                }
                else if (GpuPreferenceMath.IsHarmfulDwmOverride(name, val))
                {
                    if (!backup.ContainsKey(name))
                    {
                        backup[name] = val;
                        backupModified = true;
                    }
                    key.DeleteValue(name, throwOnMissingValue: false);
                    cleanedCount++;
                }
            }

            if (backupModified && (backupExisted || backup.Count > 0))
                SaveBackup(backupPath, backup);

            if (cleanedCount > 0)
                AppLogger.Info("GpuPrefs", $"Sanitized {cleanedCount} harmful hybrid GPU override(s)");
        }
        catch { }

        return (cleanedCount, needsNotchRestart);
    }

    private static bool IsProcessRunning(string processName)
    {
        try
        {
            var procs = Process.GetProcessesByName(processName);
            bool any = procs.Length > 0;
            foreach (var p in procs)
                p.Dispose();
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static List<CandidateTarget> DiscoverTargets()
    {
        var byPath = new Dictionary<string, CandidateTarget>(StringComparer.OrdinalIgnoreCase);

        string winExplorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (File.Exists(winExplorer))
            byPath[winExplorer] = new CandidateTarget("explorer", winExplorer);

        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            byPath[Environment.ProcessPath] = new CandidateTarget("GhostDisplay.App", Environment.ProcessPath);

        string taskmgrPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Taskmgr.exe");
        if (File.Exists(taskmgrPath))
            byPath[taskmgrPath] = new CandidateTarget("Taskmgr", taskmgrPath);

        string fpilotPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Voidstar\FilePilot\FPilot.exe");
        if (File.Exists(fpilotPath))
            byPath[fpilotPath] = new CandidateTarget("FPilot", fpilotPath);

        foreach (string procName in TargetProcessNames)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        string? path = null;
                        try
                        {
                            path = proc.MainModule?.FileName;
                        }
                        catch { }

                        if (string.IsNullOrWhiteSpace(path))
                            Win32Native.TryGetProcessImagePath((uint)proc.Id, out path);

                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && !byPath.ContainsKey(path))
                        {
                            string? aumid = TryResolveMsixAumidForExe(path);
                            byPath[path] = new CandidateTarget(proc.ProcessName, path, aumid);
                        }
                    }
                }
            }
            catch { }
        }

        // Dynamic universal coverage: offload any running visible/minimized desktop app window,
        // not only the preset list above (e.g. Electron/CEF/WPF/Qt/blurred tools/custom utilities).
        foreach (var winApp in GetVisibleDesktopApps(includeMinimized: true))
        {
            if (byPath.ContainsKey(winApp.ExePath))
                continue;

            if (!GpuPreferenceMath.IsUserDesktopAutoOffloadCandidate(winApp.ProcessName, winApp.ExePath))
                continue;

            string? aumid = TryResolveMsixAumidForExe(winApp.ExePath);
            byPath[winApp.ExePath] = new CandidateTarget(winApp.ProcessName, winApp.ExePath, aumid);
        }

        return byPath.Values.ToList();
    }

    public readonly record struct VisibleDesktopWindowApp(
        int Pid,
        string ProcessName,
        string ExePath,
        bool IsForeground,
        bool HasDwmBackdropOrLayered,
        DateTime? StartTimeUtc,
        int ZOrderRank,
        int WindowArea);

    public static IReadOnlyList<VisibleDesktopWindowApp> GetVisibleDesktopApps(bool includeMinimized = false)
    {
        var result = new List<VisibleDesktopWindowApp>();
        var pidCache = new Dictionary<uint, (string ProcessName, string ExePath, DateTime? StartTimeUtc)?>();
        IntPtr fgHwnd = Win32Native.GetForegroundWindow();
        IntPtr shellHwnd = Win32Native.GetShellWindow();
        uint ownPid = (uint)Environment.ProcessId;
        int zRank = 0;

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || hwnd == shellHwnd || !Win32Native.IsWindowVisible(hwnd))
                return true;

            if (Win32Native.IsWindowCloaked(hwnd))
                return true;

            long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
            if ((style & Win32Native.WS_CHILD) != 0)
                return true;

            if (!Win32Native.GetWindowRect(hwnd, out var rect))
                return true;

            int width = rect.Width;
            int height = rect.Height;
            if (!includeMinimized && (rect.Left <= -16000 || rect.Top <= -16000 || width < 40 || height < 40))
                return true;

            int area = Math.Max(0, width) * Math.Max(0, height);
            int currentZ = zRank++;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid <= 4 || pid == ownPid)
                return true;

            if (!pidCache.TryGetValue(pid, out var meta))
            {
                meta = ResolveProcessMeta(pid);
                pidCache[pid] = meta;
            }
            if (meta == null)
                return true;

            long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            bool isLayered = (exStyle & Win32Native.WS_EX_LAYERED) != 0;
            bool hasBackdrop = false;
            try
            {
                if (Win32Native.DwmGetWindowAttribute(
                        hwnd,
                        Win32Native.DWMWA_SYSTEMBACKDROP_TYPE,
                        out int backdropType,
                        sizeof(int)) == 0 &&
                    backdropType > 1)
                {
                    hasBackdrop = true;
                }
            }
            catch { }

            result.Add(new VisibleDesktopWindowApp(
                (int)pid,
                meta.Value.ProcessName,
                meta.Value.ExePath,
                IsForeground: hwnd == fgHwnd,
                HasDwmBackdropOrLayered: isLayered || hasBackdrop,
                StartTimeUtc: meta.Value.StartTimeUtc,
                ZOrderRank: currentZ,
                WindowArea: area));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    private static (string ProcessName, string ExePath, DateTime? StartTimeUtc)? ResolveProcessMeta(uint pid)
    {
        if (!Win32Native.TryGetProcessImagePath(pid, out string? exePath) ||
            string.IsNullOrWhiteSpace(exePath) ||
            !File.Exists(exePath))
        {
            return null;
        }

        string procName = Path.GetFileNameWithoutExtension(exePath);
        DateTime? startUtc = null;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                procName = proc.ProcessName;
            startUtc = proc.StartTime.ToUniversalTime();
        }
        catch { }

        return string.IsNullOrWhiteSpace(procName) ? null : (procName, exePath, startUtc);
    }

    private static string? TryResolveMsixAumidForExe(string exePath)
    {
        try
        {
            string normalized = exePath.Replace('/', '\\');
            const string marker = @"\WindowsApps\";
            int markerIdx = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIdx < 0)
                return null;

            string after = normalized[(markerIdx + marker.Length)..];
            int slash = after.IndexOf('\\');
            if (slash <= 0)
                return null;

            string packageRoot = normalized[..(markerIdx + marker.Length + slash)];
            string manifestPath = Path.Combine(packageRoot, "AppxManifest.xml");
            string? manifestXml = File.Exists(manifestPath) ? File.ReadAllText(manifestPath) : null;
            return GpuPreferenceMath.TryBuildMsixAumidKey(exePath, manifestXml, out string aumidKey)
                ? aumidKey
                : null;
        }
        catch
        {
            return null;
        }
    }

    public bool IsExeRoutedToHighPerf(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath, writable: false);
            if (key == null) return false;
            if (IsHighPerfRouted(key.GetValue(exePath) as string))
                return true;
            string? aumid = TryResolveMsixAumidForExe(exePath);
            return !string.IsNullOrEmpty(aumid) && IsHighPerfRouted(key.GetValue(aumid) as string);
        }
        catch
        {
            return false;
        }
    }

    public (bool Updated, string DisplayName, string ExePath) RouteSingleProcessToDgpu(
        SettingsStore store,
        int pid,
        string? exePathOverride = null)
    {
        string? exePath = exePathOverride;
        if (string.IsNullOrWhiteSpace(exePath) && pid > 4)
            Win32Native.TryGetProcessImagePath((uint)pid, out exePath);

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "", exePath ?? "");

        string displayName = Path.GetFileNameWithoutExtension(exePath);
        try
        {
            string backupPath = Path.Combine(store.AppDataFolder, BackupFileName);
            var backup = LoadBackup(backupPath);
            using var key = Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
            if (key == null) return (false, displayName, exePath);

            bool changed = false;
            string? existing = key.GetValue(exePath) as string;
            if (!IsHighPerfRouted(existing))
            {
                if (!backup.ContainsKey(exePath))
                    backup[exePath] = existing;
                key.SetValue(exePath, GpuPreferenceMath.BuildHighPerfValue(existing), RegistryValueKind.String);
                changed = true;
            }

            string? aumid = TryResolveMsixAumidForExe(exePath);
            if (!string.IsNullOrEmpty(aumid))
            {
                string? existingAumid = key.GetValue(aumid) as string;
                if (!IsHighPerfRouted(existingAumid))
                {
                    if (!backup.ContainsKey(aumid))
                        backup[aumid] = existingAumid;
                    key.SetValue(aumid, GpuPreferenceMath.BuildHighPerfValue(existingAumid), RegistryValueKind.String);
                    changed = true;
                }
            }

            if (changed)
                SaveBackup(backupPath, backup);

            return (changed, displayName, exePath);
        }
        catch
        {
            return (false, displayName, exePath);
        }
    }

    private static bool IsHighPerfRouted(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (var token in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string t = token.Trim();
            if (t.Equals("GpuPreference=2", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("SpecificAdapter=", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static Dictionary<string, string?> LoadBackup(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var data = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
                if (data != null)
                    return new Dictionary<string, string?>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { }
        return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveBackup(string path, Dictionary<string, string?> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }
}
