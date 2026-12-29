using System.Diagnostics;
using System.IO;
using System.Text.Json;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public sealed class SystemBloatCleanerService
{
    private sealed record CuratedBloatService(
        string ServiceName,
        string DisplayName,
        string[] AssociatedProcesses);

    private sealed class BloatServiceBackup
    {
        public Dictionary<string, int> ServiceStartModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? IntelGraphicsRunKeyPath { get; set; }
        public string? IntelGraphicsRunValueName { get; set; }
        public string? IntelGraphicsRunCommand { get; set; }
    }

    private static readonly CuratedBloatService[] BloatCatalog =
    {
        new("ESRV_SVC_QUEENCREEK", "Intel Energy Server Service", new[] { "esrv", "esrv_svc" }),
        new("IntelGraphicsSoftwareService", "Intel Graphics Software Service", new[] { "IntelGraphicsSoftware", "IntelGraphicsSoftwareService" }),
        new("PresentMonSharedService", "Intel PresentMon Shared Service", new[] { "PresentMonService" }),
        new("IntelTelemetryAgent", "Intel Telemetry Agent", new[] { "IntelTelemetryAgent", "SUR" }),
        new("IntelCollectorService", "Intel Telemetry Collector", new[] { "IntelCollectorService" }),
        new("SystemUsageReportSvc_QUEENCREEK", "Intel System Usage Report", new[] { "SystemUsageReportSvc_QUEENCREEK" }),
        new("DSAService", "Intel Driver & Support Assistant", new[] { "DSAService" }),
        new("DSAUpdateService", "Intel Driver Assistant Updater", new[] { "DSAUpdateService" }),
        new("LGHUBUpdaterService", "Logitech G HUB Updater", new[] { "lghub_updater" }),
        new("MSI_Companion_Service", "MSI Companion Service", new[] { "MSI_TraceFPS", "Gamebar_Connect" }),
        new("MSI_Central_Service", "MSI Center Service", new[] { "MSI.CentralServer", "CC_Engine_x64", "VoiceControlEngine" }),
        new("DiagTrack", "Windows Telemetry Service", Array.Empty<string>()),
        new("dmwappushservice", "Device Telemetry Push", Array.Empty<string>()),
        new("WerSvc", "Windows Error Reporting", Array.Empty<string>()),
        new("PcaSvc", "Program Compatibility Assistant", Array.Empty<string>()),
        // Never stop DPS: on low-RAM Windows 11 it shares LocalServiceNoNetwork svchost.exe with critical CoreMessagingRegistrar.
        new("MapsBroker", "Offline Maps Updater", Array.Empty<string>()),
        new("NvTelemetryContainer", "NVIDIA Telemetry", new[] { "NvTelemetryContainer" }),
        new("gupdate", "Google Update Service", new[] { "GoogleUpdate" }),
        new("gupdatem", "Google Update Helper", new[] { "GoogleUpdate" }),
        new("edgeupdate", "Edge Update Service", new[] { "MicrosoftEdgeUpdate" }),
        new("edgeupdatem", "Edge Update Helper", new[] { "MicrosoftEdgeUpdate" }),
        new("Red Giant Service", "Red Giant Background Service", new[] { "Red Giant Service" }),
        new("Maxon Install Helper", "Maxon Install Helper", new[] { "InstallHelper" }),
        new("NoIPDUCService4", "No-IP Dynamic DNS Updater", new[] { "ducservice" }),
        new("logi_lamparray_service", "Logitech LampArray RGB", new[] { "logi_lamparray_service.AMD64" }),
        new("AsusCertService", "ASUS Certificate Service", new[] { "AsusCertService" }),
        new("asComSvc", "ASUS Com Service", new[] { "atkexComSvc" }),
        new("PnkBstrA", "PunkBuster Background Service", new[] { "PnkBstrA" }),
        new("WSAIFabricSvc", "Windows AI Fabric Service", Array.Empty<string>()),
        new("Spooler", "Print Spooler", new[] { "spoolsv" }),
        new("XboxService", "Xbox Accessory Service", new[] { "XboxService" }),
        new("WSLService", "WSL Background Service", new[] { "wslservice" })
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly (RegistryHive Hive, RegistryView View, string SubKey, string Label)[] RunKeys =
    {
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU Run"),
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKCU Startup"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKLM Run"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKLM WOW64 Run"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKLM Startup")
    };

    private static readonly (RegistryHive Hive, RegistryView View, string SubKey)[] UninstallKeys =
    {
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
    };

    public bool HasBackup(string backupPath) =>
        !string.IsNullOrWhiteSpace(backupPath) && File.Exists(backupPath);

    public static bool IsCuratedBloatService(string serviceName) =>
        !string.IsNullOrWhiteSpace(serviceName) &&
        BloatCatalog.Any(b => b.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<ConflictingCleanerInfo> ScanConflictingCleaners()
    {
        var found = new List<ConflictingCleanerInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                string name = proc.ProcessName;
                string path = "";
                try { path = proc.MainModule?.FileName ?? ""; } catch { }
                if (SystemBoostMath.IsConflictingMemoryCleanerName(name) ||
                    SystemBoostMath.IsConflictingMemoryCleanerName(path))
                {
                    string key = $"proc:{name}:{proc.Id}";
                    if (seen.Add(key))
                        found.Add(new ConflictingCleanerInfo(name, "Running", string.IsNullOrEmpty(path) ? name : path, proc.Id));
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        foreach (var (hive, view, subKey, label) in RunKeys)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(subKey, writable: false);
                if (key == null) continue;

                foreach (string valName in key.GetValueNames())
                {
                    if (string.IsNullOrWhiteSpace(valName)) continue;
                    string? rawVal = key.GetValue(valName) as string;
                    if (SystemBoostMath.IsConflictingMemoryCleanerName(valName) ||
                        SystemBoostMath.IsConflictingMemoryCleanerName(rawVal))
                    {
                        string k = $"reg:{label}:{valName}";
                        if (seen.Add(k))
                            found.Add(new ConflictingCleanerInfo(valName, label, rawVal ?? valName, 0));
                    }
                }
            }
            catch { }
        }

        foreach (var (hive, view, subKey) in UninstallKeys)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var parent = root.OpenSubKey(subKey, writable: false);
                if (parent == null) continue;

                foreach (string childName in parent.GetSubKeyNames())
                {
                    using var appKey = parent.OpenSubKey(childName, writable: false);
                    if (appKey == null) continue;

                    string display = appKey.GetValue("DisplayName") as string ?? "";
                    string installLoc = (appKey.GetValue("InstallLocation") as string ?? "").Trim().Trim('"');
                    string uninstall = appKey.GetValue("UninstallString") as string ?? "";

                    if (!SystemBoostMath.IsConflictingMemoryCleanerName(display) &&
                        !SystemBoostMath.IsConflictingMemoryCleanerName(installLoc) &&
                        !SystemBoostMath.IsConflictingMemoryCleanerName(uninstall))
                    {
                        continue;
                    }

                    string label = string.IsNullOrWhiteSpace(display) ? childName : display;
                    string k = $"inst:{label}";
                    if (seen.Add(k))
                    {
                        string locOrCmd = !string.IsNullOrWhiteSpace(installLoc) ? installLoc : uninstall;
                        found.Add(new ConflictingCleanerInfo(label, "Installed", locOrCmd, 0));
                    }
                }
            }
            catch { }
        }

        return found;
    }

    public BloatCleanupResult RemoveConflictingCleaners()
    {
        int removed = 0;
        double freedMb = 0;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                string name = proc.ProcessName;
                string path = "";
                try { path = proc.MainModule?.FileName ?? ""; } catch { }
                if (name.Contains("GhostDisplay", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("ProcessHacker", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (SystemBoostMath.IsConflictingMemoryCleanerName(name) ||
                    SystemBoostMath.IsConflictingMemoryCleanerName(path))
                {
                    double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                    freedMb += mb;
                    removed++;
                    AppLogger.Info("Boost", $"Stopped conflicting memory cleaner '{name}' (pid={proc.Id}, {mb:0.0} MB)");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Boost", $"Could not stop cleaner process '{proc.ProcessName}': {ex.Message}");
            }
            finally
            {
                proc.Dispose();
            }
        }

        foreach (var (hive, view, subKey, label) in RunKeys)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(subKey, writable: true);
                if (key == null) continue;

                foreach (string valName in key.GetValueNames())
                {
                    if (string.IsNullOrWhiteSpace(valName)) continue;
                    string? rawVal = key.GetValue(valName) as string;
                    if (SystemBoostMath.IsConflictingMemoryCleanerName(valName) ||
                        SystemBoostMath.IsConflictingMemoryCleanerName(rawVal))
                    {
                        key.DeleteValue(valName, throwOnMissingValue: false);
                        removed++;
                        AppLogger.Info("Boost", $"Removed '{valName}' from {label}");
                    }
                }
            }
            catch { }
        }

        var installDirsToClean = new List<string>();
        foreach (var (hive, view, subKey) in UninstallKeys)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var parent = root.OpenSubKey(subKey, writable: true);
                if (parent == null) continue;

                foreach (string childName in parent.GetSubKeyNames())
                {
                    bool removeKey = false;
                    string uninstallCmd = "";
                    string installLoc = "";
                    string display = "";

                    using (var appKey = parent.OpenSubKey(childName, writable: false))
                    {
                        if (appKey == null) continue;
                        display = appKey.GetValue("DisplayName") as string ?? "";
                        installLoc = (appKey.GetValue("InstallLocation") as string ?? "").Trim().Trim('"');
                        uninstallCmd = appKey.GetValue("QuietUninstallString") as string
                                       ?? appKey.GetValue("UninstallString") as string
                                       ?? "";

                        if (!SystemBoostMath.IsConflictingMemoryCleanerName(display) &&
                            !SystemBoostMath.IsConflictingMemoryCleanerName(installLoc) &&
                            !SystemBoostMath.IsConflictingMemoryCleanerName(uninstallCmd))
                        {
                            continue;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(installLoc))
                        installDirsToClean.Add(installLoc);

                    var (exe, args) = ParseExecutableAndArgs(uninstallCmd);
                    if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                    {
                        string silentArgs = string.IsNullOrWhiteSpace(args) ? "/S" : args;
                        try
                        {
                            using var p = Process.Start(new ProcessStartInfo
                            {
                                FileName = exe,
                                Arguments = silentArgs,
                                UseShellExecute = false,
                                CreateNoWindow = true
                            });
                            p?.WaitForExit(15_000);
                            removed++;
                            AppLogger.Info("Boost", $"Uninstalled conflicting cleaner '{display}' cleanly");
                            removeKey = true;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("Boost", $"Silent uninstall failed for '{display}': {ex.Message}");
                        }
                    }
                    else
                    {
                        removeKey = true;
                    }

                    if (removeKey)
                    {
                        try { parent.DeleteSubKeyTree(childName, throwOnMissingSubKey: false); } catch { }
                    }
                }
            }
            catch { }
        }

        try
        {
            string henryAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Henry++", "Mem Reduct");
            if (Directory.Exists(henryAppData))
            {
                Directory.Delete(henryAppData, recursive: true);
                removed++;
            }
        }
        catch { }

        foreach (string dir in installDirsToClean)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(dir) &&
                    Directory.Exists(dir) &&
                    SystemBoostMath.IsConflictingMemoryCleanerName(dir))
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
            }
            catch { }
        }

        string summary = removed > 0
            ? $"Removed {removed} cleaner artifact(s)"
            : "No conflicting memory cleaners found";
        return new BloatCleanupResult(removed, Math.Round(freedMb, 1), summary);
    }

    public IReadOnlyList<BloatServiceInfo> ScanBloatServices()
    {
        var procMemByName = BuildProcessPrivateAndWsMap();
        var results = new List<BloatServiceInfo>(BloatCatalog.Length);

        foreach (var svc in BloatCatalog)
        {
            int? startVal = ReadServiceStartValue(svc.ServiceName);
            if (!startVal.HasValue) continue;

            string startType = startVal.Value switch
            {
                2 => "Auto",
                3 => "Manual",
                4 => "Disabled",
                _ => $"Mode {startVal.Value}"
            };

            var (running, pid) = QueryServiceStateAndPid(svc.ServiceName);
            double mb = 0;
            if (pid > 0 && procMemByName.PidWsMb.TryGetValue(pid, out double pidMb))
            {
                mb += pidMb;
            }
            foreach (string procName in svc.AssociatedProcesses)
            {
                if (procMemByName.NameWsMb.TryGetValue(procName, out double nameMb))
                    mb = Math.Max(mb, nameMb);
            }

            results.Add(new BloatServiceInfo(
                svc.ServiceName,
                svc.DisplayName,
                running || mb > 0.1,
                startType,
                Math.Round(mb, 1)));
        }

        return results;
    }

    public BloatCleanupResult QuietBloatServices(string backupPath)
    {
        var backup = LoadBackup(backupPath) ?? new BloatServiceBackup();
        int changed = 0;
        double freedMb = 0;
        var current = ScanBloatServices();

        foreach (var item in current)
        {
            int? startVal = ReadServiceStartValue(item.ServiceName);
            if (!startVal.HasValue) continue;

            if (!backup.ServiceStartModes.ContainsKey(item.ServiceName))
                backup.ServiceStartModes[item.ServiceName] = startVal.Value;

            if (startVal.Value == 2)
            {
                if (WriteServiceStartValue(item.ServiceName, 3))
                    changed++;
            }

            if (item.IsRunning && RunSc($"stop \"{item.ServiceName}\"", 6000))
            {
                freedMb += item.MemoryMb;
                changed++;
            }
        }

        // Clean Intel Graphics Software autorun cleanly and back it up
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var runKey = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (runKey != null)
            {
                foreach (string valName in runKey.GetValueNames())
                {
                    if (valName.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
                        valName.Contains("Graphics Software", StringComparison.OrdinalIgnoreCase))
                    {
                        string? cmd = runKey.GetValue(valName) as string;
                        if (string.IsNullOrEmpty(backup.IntelGraphicsRunValueName))
                        {
                            backup.IntelGraphicsRunKeyPath = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
                            backup.IntelGraphicsRunValueName = valName;
                            backup.IntelGraphicsRunCommand = cmd;
                        }
                        runKey.DeleteValue(valName, throwOnMissingValue: false);
                        changed++;
                    }
                }
            }
        }
        catch { }

        // Stop standalone telemetry UI/helper processes attached to those catalog services
        var helperNames = BloatCatalog.SelectMany(b => b.AssociatedProcesses).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (helperNames.Contains(proc.ProcessName))
                {
                    double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                    freedMb += mb;
                    changed++;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        SaveBackup(backupPath, backup);
        AppLogger.Info("Boost", $"Paused background telemetry services (actions={changed}, ~{freedMb:0.0} MB freed)");
        return new BloatCleanupResult(
            changed,
            Math.Round(freedMb, 1),
            changed > 0 ? $"Paused {changed} background service(s) · ~{freedMb:0.0} MB freed" : "Background services already quiet");
    }

    public BloatCleanupResult RestoreBloatServices(string backupPath)
    {
        var backup = LoadBackup(backupPath);
        if (backup == null)
            return new BloatCleanupResult(0, 0, "No saved service backup");

        int restored = 0;
        foreach (var kv in backup.ServiceStartModes)
        {
            if (WriteServiceStartValue(kv.Key, kv.Value))
                restored++;
            if (kv.Value == 2)
                RunSc($"start \"{kv.Key}\"", 5000);
        }

        if (!string.IsNullOrEmpty(backup.IntelGraphicsRunValueName) &&
            !string.IsNullOrEmpty(backup.IntelGraphicsRunCommand))
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                using var runKey = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                runKey?.SetValue(backup.IntelGraphicsRunValueName, backup.IntelGraphicsRunCommand);
                restored++;
            }
            catch { }
        }

        try
        {
            if (File.Exists(backupPath))
                File.Delete(backupPath);
        }
        catch { }

        AppLogger.Info("Boost", $"Restored {restored} service/startup setting(s) from backup");
        return new BloatCleanupResult(restored, 0, $"Restored {restored} original service setting(s)");
    }

    private static int? ReadServiceStartValue(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: false);
            object? val = key?.GetValue("Start");
            return val is int i ? i : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool WriteServiceStartValue(string serviceName, int startMode)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: true);
            if (key == null) return false;
            key.SetValue("Start", startMode, RegistryValueKind.DWord);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (bool IsRunning, int Pid) QueryServiceStateAndPid(string serviceName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"queryex \"{serviceName}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p == null) return (false, 0);
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);

            bool running = output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
            int pid = 0;
            foreach (string line in output.Split('\n'))
            {
                if (line.Contains("PID", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = line.IndexOf(':');
                    if (colon >= 0 && int.TryParse(line[(colon + 1)..].Trim(), out int parsed))
                        pid = parsed;
                    break;
                }
            }
            return (running, pid);
        }
        catch
        {
            return (false, 0);
        }
    }

    private static bool RunSc(string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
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

    private static (Dictionary<int, double> PidWsMb, Dictionary<string, double> NameWsMb) BuildProcessPrivateAndWsMap()
    {
        var byPid = new Dictionary<int, double>();
        var byName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                byPid[proc.Id] = mb;
                byName.TryGetValue(proc.ProcessName, out double cur);
                byName[proc.ProcessName] = cur + mb;
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        return (byPid, byName);
    }

    private static (string ExePath, string Args) ParseExecutableAndArgs(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", "");
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('"'))
        {
            int close = trimmed.IndexOf('"', 1);
            if (close > 1)
                return (trimmed[1..close], trimmed[(close + 1)..].Trim());
        }

        int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            int split = exeIdx + 4;
            return (trimmed[..split].Trim(), trimmed[split..].Trim());
        }

        return (trimmed, "");
    }

    private static BloatServiceBackup? LoadBackup(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            return JsonSerializer.Deserialize<BloatServiceBackup>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveBackup(string path, BloatServiceBackup backup)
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
