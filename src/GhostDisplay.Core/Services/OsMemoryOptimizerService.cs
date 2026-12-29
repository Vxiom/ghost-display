using System.Diagnostics;
using System.IO;
using System.Text.Json;
using GhostDisplay.Core.Models;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public sealed class OsMemoryOptimizerService
{
    private const string MemoryManagementSubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
    private const string SysMainSubKey = @"SYSTEM\CurrentControlSet\Services\SysMain";

    private sealed class OsMemoryBackup
    {
        public Dictionary<string, int?> MemoryManagementValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int? SysMainStart { get; set; }
        public bool? MemCompressionWasEnabled { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public OsMemoryHealthStatus InspectHealth(string backupPath, bool sessionNeedsReboot = false)
    {
        bool hasSabotagedReg = false;
        bool sysMainDisabled = false;
        bool hasBackup = !string.IsNullOrWhiteSpace(backupPath) && File.Exists(backupPath);

        try
        {
            using var mmKey = Registry.LocalMachine.OpenSubKey(MemoryManagementSubKey, writable: false);
            if (mmKey != null)
            {
                if (ReadDword(mmKey, "DisablePagingExecutive") is int dpe && dpe != 0)
                    hasSabotagedReg = true;
                if (ReadDword(mmKey, "LargeSystemCache") is int lsc && lsc != 0)
                    hasSabotagedReg = true;
                if (ReadDword(mmKey, "PagedPoolSize") is int pps && pps != 0)
                    hasSabotagedReg = true;
                if (ReadDword(mmKey, "PoolUsageMaximum") is int pum && pum >= 90)
                    hasSabotagedReg = true;
                if (ReadDword(mmKey, "IoPageLockLimit") is int ipl && ipl > 0)
                    hasSabotagedReg = true;
            }
        }
        catch { }

        try
        {
            using var smKey = Registry.LocalMachine.OpenSubKey(SysMainSubKey, writable: false);
            int? startVal = ReadDword(smKey, "Start");
            if (startVal == 4 || !IsServiceRunning("SysMain"))
                sysMainDisabled = true;
        }
        catch { }

        bool isOptimized = !hasSabotagedReg && !sysMainDisabled;
        string summary;
        if (sessionNeedsReboot && !hasSabotagedReg)
            summary = "Applied · Restart PC once to free locked kernel RAM";
        else if (isOptimized)
            summary = "On · Clean Windows 11 defaults & ZRAM compression active";
        else if (hasSabotagedReg && sysMainDisabled)
            summary = "Needs fix · Kernel lock tweaks & disabled Memory Compression";
        else if (hasSabotagedReg)
            summary = "Needs fix · Kernel memory lock tweaks detected";
        else
            summary = "Needs fix · Native Memory Compression is disabled";

        return new OsMemoryHealthStatus(
            IsOptimized: isOptimized,
            HasSabotagedRegistry: hasSabotagedReg,
            MemoryCompressionDisabled: sysMainDisabled,
            HasBackup: hasBackup,
            NeedsReboot: sessionNeedsReboot,
            Summary: summary);
    }

    public OsMemoryOptimizationResult ApplyOptimization(string backupPath)
    {
        int changed = 0;
        bool needsReboot = false;

        try
        {
            bool backupExists = !string.IsNullOrWhiteSpace(backupPath) && File.Exists(backupPath);
            var backup = backupExists ? LoadBackup(backupPath) : null;
            bool createBackup = backup == null;
            backup ??= new OsMemoryBackup();

            using (var mmKey = Registry.LocalMachine.OpenSubKey(MemoryManagementSubKey, writable: true))
            {
                if (mmKey != null)
                {
                    changed += ResetDwordIfNeeded(mmKey, "DisablePagingExecutive", 0, backup, createBackup, ref needsReboot);
                    changed += ResetDwordIfNeeded(mmKey, "LargeSystemCache", 0, backup, createBackup, ref needsReboot);
                    changed += ResetDwordIfNeeded(mmKey, "PagedPoolSize", 0, backup, createBackup, ref needsReboot);
                    changed += DeleteValIfNeeded(mmKey, "PoolUsageMaximum", minThresholdToDelete: 90, backup, createBackup, ref needsReboot);
                    changed += DeleteValIfNeeded(mmKey, "IoPageLockLimit", minThresholdToDelete: 1, backup, createBackup, ref needsReboot);
                }
            }

            using (var smKey = Registry.LocalMachine.OpenSubKey(SysMainSubKey, writable: true))
            {
                if (smKey != null)
                {
                    int? curStart = ReadDword(smKey, "Start");
                    if (createBackup && !backup.SysMainStart.HasValue)
                        backup.SysMainStart = curStart;
                    if (curStart != 2)
                    {
                        smKey.SetValue("Start", 2, RegistryValueKind.DWord);
                        changed++;
                    }
                }
            }

            if (!IsServiceRunning("SysMain"))
            {
                if (RunProcess("sc.exe", "start SysMain", 6000))
                    changed++;
            }

            // Enable native ZRAM Memory Compression + Page Combining while keeping SSD app-launch preloading OFF.
            RunProcess(
                "powershell.exe",
                "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"Enable-MMAgent -MemoryCompression -PageCombining -ErrorAction SilentlyContinue; Disable-MMAgent -ApplicationLaunchPrefetching -ErrorAction SilentlyContinue\"",
                10000);

            if (createBackup && changed > 0 && !string.IsNullOrWhiteSpace(backupPath))
                SaveBackup(backupPath, backup);

            string summary = needsReboot
                ? $"Applied {changed} kernel & ZRAM fix(es) · Restart PC once to complete"
                : (changed > 0 ? $"Enabled ZRAM memory compression ({changed} change(s))" : "OS kernel & ZRAM compression already optimal");

            AppLogger.Info("OsMemory", summary);
            return new OsMemoryOptimizationResult(changed, needsReboot, summary);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OsMemory", $"OS memory optimization skipped/failed: {ex.Message}");
            return new OsMemoryOptimizationResult(0, false, $"Needs Admin rights ({ex.Message})");
        }
    }

    public OsMemoryOptimizationResult RestoreBackup(string backupPath)
    {
        var backup = LoadBackup(backupPath);
        if (backup == null)
            return new OsMemoryOptimizationResult(0, false, "No saved OS memory backup");

        int restored = 0;
        bool needsReboot = false;
        try
        {
            using (var mmKey = Registry.LocalMachine.OpenSubKey(MemoryManagementSubKey, writable: true))
            {
                if (mmKey != null)
                {
                    foreach (var (name, origVal) in backup.MemoryManagementValues)
                    {
                        if (origVal.HasValue)
                            mmKey.SetValue(name, origVal.Value, RegistryValueKind.DWord);
                        else
                            mmKey.DeleteValue(name, throwOnMissingValue: false);
                        restored++;
                        needsReboot = true;
                    }
                }
            }

            if (backup.SysMainStart.HasValue)
            {
                using var smKey = Registry.LocalMachine.OpenSubKey(SysMainSubKey, writable: true);
                if (smKey != null)
                {
                    smKey.SetValue("Start", backup.SysMainStart.Value, RegistryValueKind.DWord);
                    restored++;
                    if (backup.SysMainStart.Value == 4)
                        RunProcess("sc.exe", "stop SysMain", 6000);
                }
            }

            try
            {
                if (File.Exists(backupPath))
                    File.Delete(backupPath);
            }
            catch { }

            string summary = $"Restored {restored} original OS memory setting(s)";
            AppLogger.Info("OsMemory", summary);
            return new OsMemoryOptimizationResult(restored, needsReboot, summary);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OsMemory", $"OS memory restore failed: {ex.Message}");
            return new OsMemoryOptimizationResult(restored, needsReboot, $"Restore failed: {ex.Message}");
        }
    }

    private static int ResetDwordIfNeeded(
        RegistryKey key,
        string name,
        int targetValue,
        OsMemoryBackup backup,
        bool recordBackup,
        ref bool needsReboot)
    {
        int? cur = ReadDword(key, name);
        if (recordBackup && !backup.MemoryManagementValues.ContainsKey(name))
            backup.MemoryManagementValues[name] = cur;

        if (!cur.HasValue || cur.Value == targetValue)
            return 0;

        key.SetValue(name, targetValue, RegistryValueKind.DWord);
        needsReboot = true;
        return 1;
    }

    private static int DeleteValIfNeeded(
        RegistryKey key,
        string name,
        int minThresholdToDelete,
        OsMemoryBackup backup,
        bool recordBackup,
        ref bool needsReboot)
    {
        int? cur = ReadDword(key, name);
        if (recordBackup && !backup.MemoryManagementValues.ContainsKey(name))
            backup.MemoryManagementValues[name] = cur;

        if (!cur.HasValue || cur.Value < minThresholdToDelete)
            return 0;

        key.DeleteValue(name, throwOnMissingValue: false);
        needsReboot = true;
        return 1;
    }

    private static int? ReadDword(RegistryKey? key, string name)
    {
        if (key == null) return null;
        try
        {
            object? val = key.GetValue(name);
            return val is int i ? i : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsServiceRunning(string serviceName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"query \"{serviceName}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p == null) return false;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool RunProcess(string exe, string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return false;
            p.WaitForExit(timeoutMs);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static OsMemoryBackup? LoadBackup(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            return JsonSerializer.Deserialize<OsMemoryBackup>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveBackup(string path, OsMemoryBackup backup)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(backup, JsonOpts));
        }
        catch { }
    }
}
