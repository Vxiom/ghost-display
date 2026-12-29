using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GhostDisplay.Core.Services;

public sealed record VddAdapterInventory(
    int InstanceCount,
    IReadOnlyList<string> InstanceIds,
    string InfPath)
{
    public bool InfFound => !string.IsNullOrEmpty(InfPath);
}

public static class VddAdapterManager
{
    public const string HardwareId = @"Root\MttVDD";
    private const uint DIGCF_PRESENT = 0x00000002u;
    private const uint DICD_GENERATE_ID = 0x00000001u;
    private const uint SPDRP_HARDWAREID = 0x00000001u;
    private const uint DIF_REMOVE = 0x00000005u;
    private const uint DIF_PROPERTYCHANGE = 0x00000012u;
    private const uint DIF_REGISTERDEVICE = 0x00000019u;
    private const uint DICS_ENABLE = 0x00000001u;
    private const uint DICS_DISABLE = 0x00000002u;
    private const uint DICS_PROPCHANGE = 0x00000003u;
    private const uint DICS_FLAG_GLOBAL = 0x00000001u;
    private const uint INSTALLFLAG_FORCE = 0x00000001u;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private static Guid DisplayClassGuid = new("4D36E968-E325-11CE-BFC1-08002BE10318");

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_CLASSINSTALL_HEADER
    {
        public uint cbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_PROPCHANGE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER ClassInstallHeader;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid ClassGuid,
        string? Enumerator,
        IntPtr hwndParent,
        uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr DeviceInfoSet,
        uint MemberIndex,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiOpenDeviceInfoW(
        IntPtr DeviceInfoSet,
        string DeviceInstanceId,
        IntPtr hwndParent,
        uint OpenFlags,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetClassInstallParamsW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        ref SP_PROPCHANGE_PARAMS ClassInstallParams,
        uint ClassInstallParamsSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        out uint PropertyRegDataType,
        byte[]? PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        char[]? DeviceInstanceId,
        uint DeviceInstanceIdSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(
        ref Guid ClassGuid,
        IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr DeviceInfoSet,
        string DeviceName,
        ref Guid ClassGuid,
        string? DeviceDescription,
        IntPtr hwndParent,
        uint CreationFlags,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        byte[] PropertyBuffer,
        uint PropertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(
        uint InstallFunction,
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr hwndParent,
        string HardwareId,
        string FullInfPath,
        uint InstallFlags,
        [MarshalAs(UnmanagedType.Bool)] out bool bRebootRequired);

    public static VddAdapterInventory InspectMttAdapters()
    {
        var ids = new List<string>();
        Guid cls = DisplayClassGuid;
        IntPtr set = SetupDiGetClassDevsW(ref cls, null, IntPtr.Zero, DIGCF_PRESENT);

        if (set != IntPtr.Zero && set != InvalidHandleValue)
        {
            try
            {
                var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref devInfo); i++)
                {
                    if (DeviceHasMttHardwareId(set, ref devInfo))
                    {
                        string id = ReadDeviceInstanceId(set, ref devInfo);
                        if (!string.IsNullOrWhiteSpace(id))
                            ids.Add(id);
                    }
                    devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }

        ids.Sort(StringComparer.OrdinalIgnoreCase);
        return new VddAdapterInventory(ids.Count, ids, FindSignedMttInfPath());
    }

    public static (bool Success, string Message) SplitIntoIsolatedInstancesElevated(
        int targetCount,
        string? dgpuFriendlyName = null)
    {
        if (!GhostDisplay.Core.Native.Win32Native.IsCurrentProcessElevated())
            return (false, "Administrator privileges are required to modify virtual display adapters.");

        int desiredCount = Math.Clamp(targetCount, 2, 4);
        var inv = InspectMttAdapters();
        if (!inv.InfFound)
            return (false, "Could not locate signed MttVDD.inf in Windows DriverStore.");

        if (!string.IsNullOrWhiteSpace(dgpuFriendlyName))
            VddDriverService.TryWriteAdapterTxt(dgpuFriendlyName);

        try
        {
            EnsureXmlMonitorCount(1, dgpuFriendlyName);
        }
        catch (Exception ex)
        {
            return (false, $"Could not update vdd_settings.xml to single-monitor mode: {ex.Message}");
        }

        var existingIds = inv.InstanceIds.ToList();
        int toCreate = Math.Max(0, desiredCount - existingIds.Count);

        for (int i = 0; i < toCreate; i++)
        {
            try
            {
                CreateRootMttVddInstance(inv.InfPath);
            }
            catch (Exception ex)
            {
                return (false, $"Failed creating isolated virtual adapter #{existingIds.Count + i + 1}: {ex.Message}");
            }
        }

        var allAfterCreate = InspectMttAdapters();
        int cycled = RestartOrCycleAdapterInstances(allAfterCreate.InstanceIds);
        if (cycled == 0)
        {
            VddDriverService.SendReloadCommand();
        }

        Thread.Sleep(600);
        GhostDisplay.Core.Native.Win32Native.BoostWudfHostProcesses(true);
        var after = InspectMttAdapters();
        if (after.InstanceCount >= desiredCount)
        {
            return (true, $"Isolated {after.InstanceCount} independent virtual display adapters (<count>1</count> each).");
        }

        return (false, $"Expected {desiredCount} virtual adapters after setup, found {after.InstanceCount}.");
    }

    public static (bool Success, string Message) RemoveExtraInstancesElevated(int preservedMonitorCount = 1, string? dgpuFriendlyName = null)
    {
        if (!GhostDisplay.Core.Native.Win32Native.IsCurrentProcessElevated())
            return (false, "Administrator privileges are required to modify virtual display adapters.");

        var inv = InspectMttAdapters();
        int countToWrite = Math.Clamp(preservedMonitorCount, 1, VddDriverService.MaxVddMonitors);
        if (inv.InstanceCount <= 1)
        {
            if (inv.InstanceCount == 1 && countToWrite > 1)
            {
                try { EnsureXmlMonitorCount(countToWrite, dgpuFriendlyName); } catch { }
                if (!VddDriverService.SendReloadCommand() && inv.InstanceIds.Count > 0)
                    RunPnpUtil($"/restart-device \"{inv.InstanceIds[0]}\"");
            }
            return (true, "Virtual Display Driver is already using a single adapter instance.");
        }

        int removed = 0;
        for (int i = inv.InstanceCount - 1; i >= 1; i--)
        {
            if (TryRemoveDeviceInstanceSetupApi(inv.InstanceIds[i]) ||
                RunPnpUtil($"/remove-device \"{inv.InstanceIds[i]}\"") == 0)
            {
                removed++;
            }
        }

        if (!string.IsNullOrWhiteSpace(dgpuFriendlyName))
            VddDriverService.TryWriteAdapterTxt(dgpuFriendlyName);

        try
        {
            EnsureXmlMonitorCount(countToWrite, dgpuFriendlyName);
        }
        catch { }

        if (inv.InstanceIds.Count > 0)
        {
            EnsureIsolatedWudfDeviceGroups(new[] { inv.InstanceIds[0] });
            EnsureWudfHostHighPerfGpuPreference();
            if (!VddDriverService.SendReloadCommand())
                RestartOrCycleAdapterInstances(new[] { inv.InstanceIds[0] });
        }

        Thread.Sleep(250);
        var after = InspectMttAdapters();
        return after.InstanceCount == 1
            ? (true, $"Removed {removed} extra virtual adapter(s); reverted to 1 adapter instance ({countToWrite} monitor(s)).")
            : (false, $"Removed {removed} adapter(s); {after.InstanceCount} adapter instance(s) remain.");
    }

    public static (bool Success, string Message) RestartAllMttAdaptersElevated(string? dgpuFriendlyName = null)
    {
        if (!GhostDisplay.Core.Native.Win32Native.IsCurrentProcessElevated())
            return (false, "Administrator privileges are required to restart the virtual display adapter.");

        var inv = InspectMttAdapters();
        if (inv.InstanceCount == 0)
            return (false, "No MttVDD adapter instances found.");

        string gpuName = dgpuFriendlyName?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(gpuName))
            VddDriverService.TryWriteAdapterTxt(gpuName);
        if (File.Exists(VddDriverService.DefaultXmlPath))
        {
            try
            {
                string existing = File.ReadAllText(VddDriverService.DefaultXmlPath, Encoding.UTF8);
                var doc = new System.Xml.XmlDocument();
                doc.LoadXml(existing);
                if (string.IsNullOrWhiteSpace(gpuName))
                {
                    gpuName = doc.SelectSingleNode("/vdd_settings/gpu/friendlyname")?.InnerText?.Trim() ?? "default";
                    if (!string.IsNullOrWhiteSpace(gpuName) && !string.Equals(gpuName, "default", StringComparison.OrdinalIgnoreCase))
                        VddDriverService.TryWriteAdapterTxt(gpuName);
                }

                int existingCount = int.TryParse(doc.SelectSingleNode("/vdd_settings/monitors/count")?.InnerText?.Trim(), out int c) ? c : 1;
                int targetCount = inv.InstanceCount > 1 ? 1 : Math.Max(1, existingCount);

                string bakPath = VddDriverService.DefaultXmlPath + ".bak";
                if (!File.Exists(bakPath))
                    File.Copy(VddDriverService.DefaultXmlPath, bakPath, overwrite: false);

                string updated = VddDriverService.UpdateSettingsXml(
                    existing,
                    gpuName,
                    minMonitorCount: targetCount,
                    requiredModes: null,
                    forceExactCount: inv.InstanceCount > 1);
                File.WriteAllText(VddDriverService.DefaultXmlPath, updated, new UTF8Encoding(false));
            }
            catch { }
        }

        IReadOnlyList<string> idsToCycle = SelectInstancesNeedingRebind(inv.InstanceIds);
        // Group/host-sharing config must always be computed over the FULL adapter set so per-instance
        // DeviceGroupId (MttVDDGroup_N) and HostProcessSharingEnabled=0 stay stable (writes are no-ops when
        // already correct). Scoping it to a subset would flip the cycled instance to the shared default group.
        int restarted = RestartOrCycleAdapterInstances(idsToCycle, inv.InstanceIds);

        // Never leave any MttVDD instance disabled (CM_PROB_DISABLED) - that strands the user on "PC screen only".
        int recovered = EnsureAllInstancesEnabled(inv.InstanceIds);

        if (restarted == 0)
            return (false, recovered > 0
                ? $"Rebind failed; re-enabled {recovered} virtual adapter(s) to keep displays alive."
                : "Failed restarting virtual display adapter(s) via PnP.");

        Thread.Sleep(500);
        GhostDisplay.Core.Native.Win32Native.BoostWudfHostProcesses(true);
        string targetLabel = string.IsNullOrWhiteSpace(gpuName) ? "dGPU" : gpuName;
        return (true, $"Rebound {restarted} virtual display adapter(s) to {targetLabel}.");
    }

    public static bool EnsureWudfHostHighPerfGpuPreference()
    {
        bool anyUpdated = false;
        try
        {
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string[] candidates =
            {
                Path.Combine(sysDir, "WUDFHost.exe"),
                Path.Combine(sysDir, "drivers", "UMDF", "WUDFHost.exe")
            };

            // Derive the dGPU adapter token (VEN&DEV&SUBSYS) from the user's DirectXUserGlobalSettings
            // so that WUDFHost in LocalService (S-1-5-19) uses SpecificAdapter instead of generic GpuPreference=2.
            string? adapterToken = null;
            try
            {
                using var hkcuDxKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\DirectX\UserGpuPreferences", writable: false);
                if (hkcuDxKey != null)
                {
                    string? globalSettings = hkcuDxKey.GetValue("DirectXUserGlobalSettings") as string;
                    adapterToken = Logic.GpuPreferenceMath.TryExtractHighPerfAdapterToken(globalSettings);
                }
            }
            catch { }

            static bool WriteGpuPref(Microsoft.Win32.RegistryKey root, string subKeyPath, string exePath,
                string? adapterToken, bool preferSpecificAdapter)
            {
                try
                {
                    using var key = root.CreateSubKey(subKeyPath, writable: true);
                    if (key == null) return false;
                    string? existing = key.GetValue(exePath) as string;

                    string updated = (preferSpecificAdapter && !string.IsNullOrEmpty(adapterToken))
                        ? Logic.GpuPreferenceMath.BuildSpecificAdapterHighPerfValue(existing, adapterToken)
                        : Logic.GpuPreferenceMath.BuildHighPerfValue(existing);

                    if (!string.Equals(existing, updated, StringComparison.Ordinal))
                    {
                        key.SetValue(exePath, updated, Microsoft.Win32.RegistryValueKind.String);
                        return true;
                    }

                    // Also ensure DirectXUserGlobalSettings has HighPerfAdapter in service accounts
                    if (preferSpecificAdapter && !string.IsNullOrEmpty(adapterToken))
                    {
                        string? existingGlobal = key.GetValue("DirectXUserGlobalSettings") as string;
                        string updatedGlobal = Logic.GpuPreferenceMath.BuildGlobalHighPerfSettingsValue(existingGlobal, adapterToken);
                        if (!string.Equals(existingGlobal, updatedGlobal, StringComparison.Ordinal))
                        {
                            key.SetValue("DirectXUserGlobalSettings", updatedGlobal, Microsoft.Win32.RegistryValueKind.String);
                            return true;
                        }
                    }
                }
                catch { }
                return false;
            }

            static bool WriteGlobalSettings(Microsoft.Win32.RegistryKey root, string subKeyPath, string? adapterToken)
            {
                if (string.IsNullOrEmpty(adapterToken)) return false;
                try
                {
                    using var key = root.CreateSubKey(subKeyPath, writable: true);
                    if (key == null) return false;
                    string? existing = key.GetValue("DirectXUserGlobalSettings") as string;
                    string updated = Logic.GpuPreferenceMath.BuildGlobalHighPerfSettingsValue(existing, adapterToken);
                    if (!string.Equals(existing, updated, StringComparison.Ordinal))
                    {
                        key.SetValue("DirectXUserGlobalSettings", updated, Microsoft.Win32.RegistryValueKind.String);
                        return true;
                    }
                }
                catch { }
                return false;
            }

            foreach (string wudfExe in candidates)
            {
                if (!File.Exists(wudfExe))
                    continue;

                // Service accounts (S-1-5-19 / S-1-5-20 / .DEFAULT): use SpecificAdapter to force RTX 4050
                anyUpdated |= WriteGpuPref(Microsoft.Win32.Registry.Users, @"S-1-5-19\Software\Microsoft\DirectX\UserGpuPreferences", wudfExe, adapterToken, preferSpecificAdapter: true);
                anyUpdated |= WriteGlobalSettings(Microsoft.Win32.Registry.Users, @"S-1-5-19\Software\Microsoft\DirectX\UserGpuPreferences", adapterToken);
                anyUpdated |= WriteGpuPref(Microsoft.Win32.Registry.Users, @"S-1-5-20\Software\Microsoft\DirectX\UserGpuPreferences", wudfExe, adapterToken, preferSpecificAdapter: true);
                anyUpdated |= WriteGlobalSettings(Microsoft.Win32.Registry.Users, @"S-1-5-20\Software\Microsoft\DirectX\UserGpuPreferences", adapterToken);
                anyUpdated |= WriteGpuPref(Microsoft.Win32.Registry.Users, @".DEFAULT\Software\Microsoft\DirectX\UserGpuPreferences", wudfExe, adapterToken, preferSpecificAdapter: true);
                anyUpdated |= WriteGlobalSettings(Microsoft.Win32.Registry.Users, @".DEFAULT\Software\Microsoft\DirectX\UserGpuPreferences", adapterToken);
                // Current user: standard GpuPreference=2 (already has SpecificAdapter set via UI for desired apps)
                anyUpdated |= WriteGpuPref(Microsoft.Win32.Registry.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", wudfExe, adapterToken, preferSpecificAdapter: false);
                anyUpdated |= WriteGpuPref(Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Microsoft\DirectX\UserGpuPreferences", wudfExe, adapterToken, preferSpecificAdapter: false);
            }
        }
        catch { }
        return anyUpdated;
    }

    private static int RestartOrCycleAdapterInstances(
        IReadOnlyList<string> instanceIds,
        IReadOnlyList<string>? allInstanceIds = null)
    {
        if (instanceIds.Count == 0)
            return 0;

        IReadOnlyList<string> groupScope = allInstanceIds is { Count: > 0 } ? allInstanceIds : instanceIds;
        EnsureIsolatedWudfDeviceGroups(groupScope);
        EnsureWudfHostHighPerfGpuPreference();

        if (instanceIds.Count > 1)
        {
            foreach (string id in instanceIds)
            {
                if (!TrySetDeviceStateSetupApi(id, DICS_DISABLE))
                    RunPnpUtil($"/disable-device \"{id}\"");
            }

            // Wait for shared or previous WUDFHost.exe instances to exit before re-enabling
            // so MttVDD globals (g_gpuLuid / IddGlobals) never bleed across adapters.
            WaitForMttWudfHostsToTearDown(minWaitMs: 350, maxWaitMs: 1200);
            int enabled = 0;
            for (int i = 0; i < instanceIds.Count; i++)
            {
                if (i > 0)
                    Thread.Sleep(280);
                if (EnableWithRetry(instanceIds[i], maxWaitMs: 3000))
                    enabled++;
            }
            return enabled;
        }

        string singleId = instanceIds[0];
        if (TrySetDeviceStateSetupApi(singleId, DICS_DISABLE))
        {
            // Give this instance's WUDFHost time to exit before re-enabling; enabling while the
            // host is still tearing down fails and used to leave the device CM_PROB_DISABLED.
            Thread.Sleep(350);
            return EnableWithRetry(singleId, maxWaitMs: 4000) ? 1 : 0;
        }

        return (TrySetDeviceStateSetupApi(singleId, DICS_PROPCHANGE) ||
                RunPnpUtil($"/restart-device \"{singleId}\"") == 0)
            ? 1
            : 0;
    }

    private const uint CR_SUCCESS = 0;
    private const uint DN_STARTED = 0x00000008;
    private const uint CM_PROB_DISABLED = 22;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    /// <summary>Returns (found, started, problem) for a device instance.</summary>
    private static (bool Found, bool Started, uint Problem) QueryDevNode(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != CR_SUCCESS)
                return (false, false, 0);
            if (CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) != CR_SUCCESS)
                return (true, false, 0);
            return (true, (status & DN_STARTED) != 0, problem);
        }
        catch
        {
            return (false, false, 0);
        }
    }

    private static bool EnableWithRetry(string instanceId, int maxWaitMs)
    {
        var sw = Stopwatch.StartNew();
        int attempt = 0;
        while (true)
        {
            attempt++;
            bool issued = TrySetDeviceStateSetupApi(instanceId, DICS_ENABLE);
            if (!issued && attempt % 2 == 0)
                issued = RunPnpUtil($"/enable-device \"{instanceId}\"") == 0;

            Thread.Sleep(200);
            var (found, started, problem) = QueryDevNode(instanceId);
            if (found && started && problem != CM_PROB_DISABLED)
                return true;

            if (sw.ElapsedMilliseconds >= maxWaitMs)
                break;
            Thread.Sleep(250);
        }

        // Last resort: pnputil enable, then accept any non-disabled state.
        RunPnpUtil($"/enable-device \"{instanceId}\"");
        Thread.Sleep(300);
        var final = QueryDevNode(instanceId);
        return final.Found && final.Problem != CM_PROB_DISABLED;
    }

    /// <summary>
    /// Safety net: re-enables any MttVDD instance that ended up disabled. Returns the number recovered.
    /// </summary>
    private static int EnsureAllInstancesEnabled(IReadOnlyList<string> instanceIds)
    {
        int recovered = 0;
        foreach (string id in instanceIds)
        {
            var (found, started, problem) = QueryDevNode(id);
            if (!found || (started && problem != CM_PROB_DISABLED))
                continue;
            if (EnableWithRetry(id, maxWaitMs: 3000))
                recovered++;
        }
        return recovered;
    }

    private static IReadOnlyList<string> SelectInstancesNeedingRebind(IReadOnlyList<string> allInstanceIds)
    {
        if (allInstanceIds.Count <= 1)
            return allInstanceIds;

        try
        {
            var dxgi = new DxgiService();
            var dgpuLuids = dxgi.GetDgpuLuids().ToHashSet();
            if (dgpuLuids.Count == 0)
                return allInstanceIds;

            var topoSvc = new DisplayTopologyService(new SettingsStore(), dxgi);
            var topo = topoSvc.InspectTopology();
            var igpuVddPaths = topo.VddMonitors
                .Where(m => !dgpuLuids.Contains((m.SourceAdapterLow, m.SourceAdapterHigh)))
                .Select(m => m.DevicePath)
                .ToList();

            if (igpuVddPaths.Count == 0)
                return allInstanceIds;

            var targeted = new List<string>(allInstanceIds.Count);
            foreach (string id in allInstanceIds)
            {
                string prefix = ReadParentIdPrefix(id);
                if (!string.IsNullOrEmpty(prefix) &&
                    igpuVddPaths.Any(p => p.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    targeted.Add(id);
                }
            }

            if (targeted.Count > 0 && targeted.Count < allInstanceIds.Count)
                return targeted;
        }
        catch { }

        return allInstanceIds;
    }

    private static string ReadParentIdPrefix(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return "";
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\{instanceId}", writable: false);
            return key?.GetValue("ParentIdPrefix") as string ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static void WaitForMttWudfHostsToTearDown(int minWaitMs, int maxWaitMs)
    {
        var sw = Stopwatch.StartNew();
        Thread.Sleep(minWaitMs);
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            if (!AnyWudfHostLoadedMttVdd())
                return;
            Thread.Sleep(60);
        }
    }

    private static bool AnyWudfHostLoadedMttVdd()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("WUDFHost"))
            {
                try
                {
                    foreach (ProcessModule mod in proc.Modules)
                    {
                        if (string.Equals(mod.ModuleName, "MttVDD.dll", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    private static bool TryRemoveDeviceInstanceSetupApi(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return false;

        Guid cls = DisplayClassGuid;
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == IntPtr.Zero || set == InvalidHandleValue)
            return false;

        try
        {
            var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref devInfo))
                return false;

            return SetupDiCallClassInstaller(DIF_REMOVE, set, ref devInfo);
        }
        catch
        {
            return false;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool TrySetDeviceStateSetupApi(string instanceId, uint stateChange)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return false;

        Guid cls = DisplayClassGuid;
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == IntPtr.Zero || set == InvalidHandleValue)
            return false;

        try
        {
            var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref devInfo))
                return false;

            var propParams = new SP_PROPCHANGE_PARAMS
            {
                ClassInstallHeader = new SP_CLASSINSTALL_HEADER
                {
                    cbSize = (uint)Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(),
                    InstallFunction = DIF_PROPERTYCHANGE
                },
                StateChange = stateChange,
                Scope = DICS_FLAG_GLOBAL,
                HwProfile = 0
            };

            if (!SetupDiSetClassInstallParamsW(set, ref devInfo, ref propParams, (uint)Marshal.SizeOf<SP_PROPCHANGE_PARAMS>()))
                return false;

            return SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref devInfo);
        }
        catch
        {
            return false;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool EnsureIsolatedWudfDeviceGroups(IReadOnlyList<string> sortedInstanceIds)
    {
        bool changed = EnsureWudfServiceAndRegistryConfiguration(isolateMultipleInstances: sortedInstanceIds.Count > 1);
        int desiredHostSharing = sortedInstanceIds.Count > 1 ? 0 : 1;

        for (int i = 0; i < sortedInstanceIds.Count; i++)
        {
            string instanceId = sortedInstanceIds[i];
            if (string.IsNullOrWhiteSpace(instanceId))
                continue;

            // Never reuse the INF default "MttVDDGroup" when running >1 isolated instance
            // so restarting an iGPU-bound instance guarantees a distinct WUDF host group.
            string desiredGroup = sortedInstanceIds.Count > 1 ? $"MttVDDGroup_{i}" : "MttVDDGroup";
            string regPath = $@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters\WUDF";
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(regPath, writable: true);
                if (key == null)
                    continue;

                string current = key.GetValue("DeviceGroupId") as string ?? "";
                if (!string.Equals(current, desiredGroup, StringComparison.Ordinal))
                {
                    key.SetValue("DeviceGroupId", desiredGroup, Microsoft.Win32.RegistryValueKind.String);
                    changed = true;
                }

                // Force UMDF WudfRd.sys [Device+0x363] isolation when running multiple MttVDD adapters
                // so each adapter spawns its own WUDFHost.exe and does not share process globals.
                object? sharingVal = key.GetValue("HostProcessSharingEnabled");
                if (sharingVal is not int currentSharing || currentSharing != desiredHostSharing)
                {
                    key.SetValue("HostProcessSharingEnabled", desiredHostSharing, Microsoft.Win32.RegistryValueKind.DWord);
                    changed = true;
                }
            }
            catch { }
        }
        return changed;
    }

    /// <summary>
    /// Ensures MttVDD can resolve its config folder cleanly from registry and sets
    /// UMDF service-level host isolation when multiple isolated adapters are active.
    /// </summary>
    private static bool EnsureWudfServiceAndRegistryConfiguration(bool isolateMultipleInstances)
    {
        bool changed = false;
        try
        {
            string? vddDir = Path.GetDirectoryName(VddDriverService.DefaultXmlPath);
            if (!string.IsNullOrEmpty(vddDir) && Directory.Exists(vddDir))
            {
                using var mttKey = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                    @"SOFTWARE\MikeTheTech\VirtualDisplayDriver", writable: true);
                if (mttKey != null)
                {
                    string existing = mttKey.GetValue("VDDPATH") as string ?? "";
                    if (!string.Equals(existing, vddDir, StringComparison.OrdinalIgnoreCase))
                    {
                        mttKey.SetValue("VDDPATH", vddDir, Microsoft.Win32.RegistryValueKind.String);
                        changed = true;
                    }
                }
            }
        }
        catch { }

        try
        {
            using var svcKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\MttVDD", writable: true);
            if (svcKey != null)
            {
                int desiredSharing = isolateMultipleInstances ? 0 : 1;
                object? val = svcKey.GetValue("HostProcessSharingEnabled");
                if (val is not int cur || cur != desiredSharing)
                {
                    svcKey.SetValue("HostProcessSharingEnabled", desiredSharing, Microsoft.Win32.RegistryValueKind.DWord);
                    changed = true;
                }
            }
        }
        catch { }

        return changed;
    }

    private static void EnsureXmlMonitorCount(int monitorCount, string? dgpuFriendlyName)
    {
        if (!File.Exists(VddDriverService.DefaultXmlPath)) return;

        string existing = File.ReadAllText(VddDriverService.DefaultXmlPath, Encoding.UTF8);
        string bakPath = VddDriverService.DefaultXmlPath + ".bak";
        if (!File.Exists(bakPath))
            File.Copy(VddDriverService.DefaultXmlPath, bakPath, overwrite: false);

        string gpuName = dgpuFriendlyName ?? "";
        if (string.IsNullOrWhiteSpace(gpuName))
        {
            var doc = new System.Xml.XmlDocument();
            doc.LoadXml(existing);
            gpuName = doc.SelectSingleNode("/vdd_settings/gpu/friendlyname")?.InnerText?.Trim() ?? "default";
        }

        string updated = VddDriverService.UpdateSettingsXml(
            existing,
            gpuName,
            minMonitorCount: Math.Clamp(monitorCount, 1, VddDriverService.MaxVddMonitors),
            requiredModes: null,
            forceExactCount: true);

        File.WriteAllText(VddDriverService.DefaultXmlPath, updated, new UTF8Encoding(false));
    }

    private static void CreateRootMttVddInstance(string infPath)
    {
        Guid cls = DisplayClassGuid;
        IntPtr devInfoSet = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (devInfoSet == IntPtr.Zero || devInfoSet == InvalidHandleValue)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfoW(devInfoSet, "DISPLAY", ref cls, null, IntPtr.Zero, DICD_GENERATE_ID, ref devInfo))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            byte[] hwId = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(devInfoSet, ref devInfo, SPDRP_HARDWAREID, hwId, (uint)hwId.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, devInfoSet, ref devInfo))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, infPath, INSTALLFLAG_FORCE, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static bool DeviceHasMttHardwareId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfo)
    {
        SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, SPDRP_HARDWAREID, out _, null, 0, out uint reqBytes);
        if (reqBytes == 0) return false;

        byte[] buf = new byte[reqBytes];
        if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, SPDRP_HARDWAREID, out _, buf, reqBytes, out _))
            return false;

        string multiSz = Encoding.Unicode.GetString(buf);
        return multiSz.Contains("MttVDD", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadDeviceInstanceId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfo)
    {
        SetupDiGetDeviceInstanceIdW(devInfoSet, ref devInfo, null, 0, out uint reqChars);
        if (reqChars == 0) return "";

        char[] buf = new char[reqChars];
        if (!SetupDiGetDeviceInstanceIdW(devInfoSet, ref devInfo, buf, reqChars, out _))
            return "";

        return new string(buf).TrimEnd('\0');
    }

    private static string FindSignedMttInfPath()
    {
        try
        {
            string repo = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32",
                "DriverStore",
                "FileRepository");
            if (!Directory.Exists(repo)) return "";

            return Directory.EnumerateFiles(repo, "mttvdd.inf", SearchOption.AllDirectories)
                .OrderByDescending(p => File.GetLastWriteTimeUtc(p))
                .FirstOrDefault() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static int RunPnpUtil(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return -1;
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return -1;
            }
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
