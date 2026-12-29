using System.Runtime.InteropServices;
using System.Text.Json;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

/// <summary>
/// Manages hybrid P-Core / E-Core hardware partitioning (SetProcessDefaultCpuSets),
/// background timer-resolution stripping, runaway Job Object CPU hard caps (20%),
/// and crash-safe Intel HWP EPP / Hetero scheduler power policy tuning.
/// </summary>
public sealed class HybridCpuCoreService : IDisposable
{
    private sealed record PowerBackupState(
        string SchemeGuid,
        uint? OriginalEpp,
        uint? OriginalEpp1,
        uint? OriginalHeteroPolicy);

    private readonly object _gate = new();
    private readonly Dictionary<int, IntPtr> _jobCapsByPid = new();
    private readonly Dictionary<int, uint> _jobCapRatesByPid = new();
    private readonly HashSet<int> _cagedPids = new();
    private readonly HashSet<int> _sanctuaryPids = new();
    private readonly HashSet<int> _timerStrippedPids = new();
    private uint? _lastAppliedEpp;
    private uint? _lastAppliedHetero;
    private bool _disposed;

    public HybridCpuPartition Partition { get; }

    public static string PowerBackupPath =>
        Path.Combine(SecureDesktopMirrorService.CommonFolder, "power_policy_backup.json");

    public HybridCpuCoreService()
    {
        Partition = ProbeHardwareTopology();
    }

    public int ECoreCagedCount
    {
        get { lock (_gate) return _cagedPids.Count; }
    }

    public int JobCappedCount
    {
        get { lock (_gate) return _jobCapsByPid.Count; }
    }

    public int TimerStrippedCount
    {
        get { lock (_gate) return _timerStrippedPids.Count; }
    }

    public bool IsECoreCaged(int pid)
    {
        lock (_gate) return _cagedPids.Contains(pid);
    }

    public bool IsJobCapped(int pid)
    {
        lock (_gate) return _jobCapsByPid.ContainsKey(pid);
    }

    public string GetTopologySummary()
    {
        if (!Partition.IsHybrid)
            return Partition.PCoreCount > 0 ? $"Uniform {Partition.PCoreCount} cores" : "Standard CPU";

        return $"{Partition.PCoreCount}P ({Partition.PCoreIds.Length}T) / {Partition.ECoreCount}E ({Partition.ECoreIds.Length}T)";
    }

    public static HybridCpuPartition ProbeHardwareTopology()
    {
        uint needed = 0;
        Win32Native.GetSystemCpuSetInformation(IntPtr.Zero, 0, out needed, IntPtr.Zero, 0);
        if (needed < 32)
            return new HybridCpuPartition(false, Array.Empty<uint>(), Array.Empty<uint>(), 0, 0);

        byte[] buf = new byte[needed];
        IntPtr ptr = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!Win32Native.GetSystemCpuSetInformation(ptr, needed, out uint actual, IntPtr.Zero, 0) || actual < 32)
                return new HybridCpuPartition(false, Array.Empty<uint>(), Array.Empty<uint>(), 0, 0);

            Marshal.Copy(ptr, buf, 0, (int)actual);
            var list = new List<CpuSetDescriptor>(32);
            int offset = 0;
            while (offset + 24 <= (int)actual)
            {
                int size = BitConverter.ToInt32(buf, offset);
                int type = BitConverter.ToInt32(buf, offset + 4);
                if (size <= 0 || offset + size > (int)actual)
                    break;

                if (type == 0) // CpuSetInformation
                {
                    uint id = BitConverter.ToUInt32(buf, offset + 8);
                    byte logicalIdx = buf[offset + 14];
                    byte coreIdx = buf[offset + 15];
                    byte effClass = buf[offset + 18];
                    byte flags = buf[offset + 19];
                    bool parked = (flags & 0x01) != 0;
                    bool allocated = (flags & 0x02) != 0;
                    list.Add(new CpuSetDescriptor(id, coreIdx, logicalIdx, effClass, parked, allocated));
                }

                offset += size;
            }

            return HybridCpuTopologyMath.PartitionCpuSets(list);
        }
        catch
        {
            return new HybridCpuPartition(false, Array.Empty<uint>(), Array.Empty<uint>(), 0, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public void PromoteProcessTreeToSanctuary(IReadOnlyCollection<int> treePids, bool restrictToPCores = true)
    {
        var activeSet = new HashSet<int>(treePids);
        int[] retiredSanctuary;
        lock (_gate)
        {
            retiredSanctuary = _sanctuaryPids
                .Where(p => !activeSet.Contains(p) && !_cagedPids.Contains(p))
                .ToArray();
            foreach (int oldPid in retiredSanctuary)
                _sanctuaryPids.Remove(oldPid);
        }

        foreach (int oldPid in retiredSanctuary)
            SetProcessCpuSetsInternal(oldPid, null);

        foreach (int pid in treePids)
        {
            if (pid <= 4 || pid == Environment.ProcessId)
                continue;

            bool hadCage;
            bool hadSanctuary;
            lock (_gate)
            {
                hadCage = _cagedPids.Remove(pid);
                hadSanctuary = _sanctuaryPids.Contains(pid);
                _timerStrippedPids.Remove(pid);
            }

            if (restrictToPCores && Partition.IsHybrid)
            {
                if (!hadSanctuary || hadCage)
                {
                    if (SetProcessCpuSetsInternal(pid, Partition.PCoreIds))
                    {
                        lock (_gate)
                            _sanctuaryPids.Add(pid);
                    }
                }
            }
            else if (hadSanctuary || hadCage)
            {
                SetProcessCpuSetsInternal(pid, null);
                lock (_gate)
                    _sanctuaryPids.Remove(pid);
            }

            RestoreTimerResolutionInternal(pid);
            ReleaseRunawayCpuCap(pid);
        }
    }

    public bool ApplyECoreCage(int pid)
    {
        if (!Partition.IsHybrid || pid <= 4 || pid == Environment.ProcessId)
            return false;

        lock (_gate)
        {
            if (_cagedPids.Contains(pid))
                return true;
        }

        if (!SetProcessCpuSetsInternal(pid, Partition.ECoreIds))
            return false;

        lock (_gate)
            _cagedPids.Add(pid);
        return true;
    }

    public void ReleaseECoreCage(int pid)
    {
        bool had;
        lock (_gate)
            had = _cagedPids.Remove(pid);

        if (had)
            SetProcessCpuSetsInternal(pid, null);
    }

    public bool ApplyTimerResolutionStrip(int pid)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            return false;

        lock (_gate)
        {
            if (_timerStrippedPids.Contains(pid))
                return true;
        }

        if (!SetTimerIgnoreInternal(pid, ignore: true))
            return false;

        lock (_gate)
            _timerStrippedPids.Add(pid);
        return true;
    }

    public void ReleaseTimerResolutionStrip(int pid)
    {
        bool had;
        lock (_gate)
            had = _timerStrippedPids.Remove(pid);

        if (had)
            SetTimerIgnoreInternal(pid, ignore: false);
    }

    public bool ApplyRunawayCpuCap(int pid, uint cpuRatePercentHundredths = HybridCpuTopologyMath.RunawayJobCpuRatePercentHundredths)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            return false;

        uint clampedRate = Math.Clamp(cpuRatePercentHundredths, 100u, 10000u);
        IntPtr existingJob = IntPtr.Zero;
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_jobCapsByPid.TryGetValue(pid, out existingJob))
            {
                if (_jobCapRatesByPid.TryGetValue(pid, out uint currentRate) && currentRate == clampedRate)
                    return true;
            }
        }

        if (existingJob != IntPtr.Zero)
        {
            var updateInfo = new Win32Native.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
            {
                ControlFlags = Win32Native.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | Win32Native.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                CpuRate = clampedRate
            };
            if (!Win32Native.SetInformationJobObject(
                    existingJob,
                    Win32Native.JobObjectCpuRateControlInformation,
                    ref updateInfo,
                    (uint)Marshal.SizeOf<Win32Native.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>()))
            {
                return false;
            }

            lock (_gate)
            {
                if (_jobCapsByPid.ContainsKey(pid))
                    _jobCapRatesByPid[pid] = clampedRate;
            }
            return true;
        }

        IntPtr hProc = IntPtr.Zero;
        IntPtr hJob = IntPtr.Zero;
        try
        {
            // Never set KILL_ON_JOB_CLOSE so closing the job handle leaves the process unharmed.
            hProc = Win32Native.OpenProcess(
                Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_TERMINATE,
                false,
                (uint)pid);
            if (hProc == IntPtr.Zero)
            {
                hProc = Win32Native.OpenProcess(
                    Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                    false,
                    (uint)pid);
            }
            if (hProc == IntPtr.Zero)
                return false;

            hJob = Win32Native.CreateJobObjectW(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero)
                return false;

            var info = new Win32Native.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
            {
                ControlFlags = Win32Native.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | Win32Native.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                CpuRate = clampedRate
            };

            if (!Win32Native.SetInformationJobObject(
                    hJob,
                    Win32Native.JobObjectCpuRateControlInformation,
                    ref info,
                    (uint)Marshal.SizeOf<Win32Native.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>()))
            {
                Win32Native.CloseHandle(hJob);
                return false;
            }

            if (!Win32Native.AssignProcessToJobObject(hJob, hProc))
            {
                Win32Native.CloseHandle(hJob);
                return false;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    ClearJobRateControl(hJob);
                    Win32Native.CloseHandle(hJob);
                    return false;
                }
                _jobCapsByPid[pid] = hJob;
                _jobCapRatesByPid[pid] = clampedRate;
            }
            return true;
        }
        catch
        {
            if (hJob != IntPtr.Zero)
                Win32Native.CloseHandle(hJob);
            return false;
        }
        finally
        {
            if (hProc != IntPtr.Zero)
                Win32Native.CloseHandle(hProc);
        }
    }

    public void ReleaseRunawayCpuCap(int pid)
    {
        IntPtr hJob = IntPtr.Zero;
        lock (_gate)
        {
            if (_jobCapsByPid.TryGetValue(pid, out hJob))
            {
                _jobCapsByPid.Remove(pid);
                _jobCapRatesByPid.Remove(pid);
            }
        }

        if (hJob != IntPtr.Zero)
        {
            ClearJobRateControl(hJob);
            Win32Native.CloseHandle(hJob);
        }
    }

    public void ReleaseRunawayCapsForPids(IEnumerable<int> pids)
    {
        foreach (int pid in pids)
            ReleaseRunawayCpuCap(pid);
    }

    public void ReleaseAllRunawayCaps()
    {
        KeyValuePair<int, IntPtr>[] jobs;
        lock (_gate)
        {
            if (_jobCapsByPid.Count == 0)
                return;
            jobs = _jobCapsByPid.ToArray();
            _jobCapsByPid.Clear();
            _jobCapRatesByPid.Clear();
        }

        foreach (var (_, hJob) in jobs)
        {
            ClearJobRateControl(hJob);
            Win32Native.CloseHandle(hJob);
        }
    }

    public void PruneExitedProcesses(IReadOnlySet<int> alivePids)
    {
        List<int> deadJobPids = new();
        lock (_gate)
        {
            _cagedPids.RemoveWhere(p => !alivePids.Contains(p));
            _sanctuaryPids.RemoveWhere(p => !alivePids.Contains(p));
            _timerStrippedPids.RemoveWhere(p => !alivePids.Contains(p));
            foreach (int pid in _jobCapsByPid.Keys)
            {
                if (!alivePids.Contains(pid))
                    deadJobPids.Add(pid);
            }
        }

        foreach (int pid in deadJobPids)
            ReleaseRunawayCpuCap(pid);
    }

    public void UpdateDynamicPowerPolicy(
        bool enabled,
        bool hasActiveUserInput,
        bool isForegroundGameOrMedia,
        bool isOnBattery)
    {
        if (!enabled)
            return;

        var (epp, hetero) = HybridCpuTopologyMath.ComputeDynamicEppValues(
            hasActiveUserInput,
            isForegroundGameOrMedia,
            isOnBattery);

        lock (_gate)
        {
            if (_disposed || (_lastAppliedEpp == epp && _lastAppliedHetero == hetero))
                return;
        }

        try
        {
            if (!TryGetActiveSchemeGuid(out Guid scheme))
                return;

            Guid subGroup = Win32Native.GUID_PROCESSOR_SETTINGS_SUBGROUP;
            Guid eppGuid = Win32Native.GUID_PROCESSOR_PERF_EPP;
            Guid epp1Guid = Win32Native.GUID_PROCESSOR_PERF_EPP1;
            Guid heteroGuid = Win32Native.GUID_PROCESSOR_HETERO_POLICY;

            if (!EnsurePowerBackupSaved(scheme, subGroup, eppGuid, epp1Guid, heteroGuid, out bool createdBackup))
                return;

            uint r1 = Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref eppGuid, epp);
            uint r2 = Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref epp1Guid, epp);
            uint r3 = Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref heteroGuid, hetero);
            if (r1 != 0 && r2 != 0 && r3 != 0)
            {
                if (createdBackup)
                    TryDeleteFile(PowerBackupPath);
                return;
            }

            Win32Native.PowerSetActiveScheme(IntPtr.Zero, ref scheme);

            lock (_gate)
            {
                _lastAppliedEpp = epp;
                _lastAppliedHetero = hetero;
            }
        }
        catch
        {
        }
    }

    public void RestoreAll()
    {
        int[] caged;
        int[] sanctuary;
        int[] stripped;
        KeyValuePair<int, IntPtr>[] jobs;

        lock (_gate)
        {
            caged = _cagedPids.ToArray();
            _cagedPids.Clear();
            sanctuary = _sanctuaryPids.ToArray();
            _sanctuaryPids.Clear();
            stripped = _timerStrippedPids.ToArray();
            _timerStrippedPids.Clear();
            jobs = _jobCapsByPid.ToArray();
            _jobCapsByPid.Clear();
            _lastAppliedEpp = null;
            _lastAppliedHetero = null;
        }

        foreach (int pid in caged)
            SetProcessCpuSetsInternal(pid, null);
        foreach (int pid in sanctuary)
            SetProcessCpuSetsInternal(pid, null);

        foreach (int pid in stripped)
            RestoreTimerResolutionInternal(pid);

        foreach (var (_, hJob) in jobs)
        {
            ClearJobRateControl(hJob);
            Win32Native.CloseHandle(hJob);
        }

        RestorePowerPolicyIfModified();
    }

    public static bool RestorePowerPolicyIfModified()
    {
        try
        {
            string path = PowerBackupPath;
            if (!File.Exists(path))
                return true;

            string json = File.ReadAllText(path);
            var backup = JsonSerializer.Deserialize<PowerBackupState>(json);
            if (backup == null || !Guid.TryParse(backup.SchemeGuid, out Guid scheme))
            {
                File.Delete(path);
                return false;
            }

            Guid subGroup = Win32Native.GUID_PROCESSOR_SETTINGS_SUBGROUP;
            Guid eppGuid = Win32Native.GUID_PROCESSOR_PERF_EPP;
            Guid epp1Guid = Win32Native.GUID_PROCESSOR_PERF_EPP1;
            Guid heteroGuid = Win32Native.GUID_PROCESSOR_HETERO_POLICY;

            if (backup.OriginalEpp.HasValue)
                Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref eppGuid, backup.OriginalEpp.Value);
            if (backup.OriginalEpp1.HasValue)
                Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref epp1Guid, backup.OriginalEpp1.Value);
            if (backup.OriginalHeteroPolicy.HasValue)
                Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref heteroGuid, backup.OriginalHeteroPolicy.Value);
            Win32Native.PowerSetActiveScheme(IntPtr.Zero, ref scheme);

            TryDeleteFile(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetActiveSchemeGuid(out Guid scheme)
    {
        scheme = Guid.Empty;
        if (Win32Native.PowerGetActiveScheme(IntPtr.Zero, out IntPtr guidPtr) != 0 || guidPtr == IntPtr.Zero)
            return false;
        try
        {
            scheme = Marshal.PtrToStructure<Guid>(guidPtr);
            return scheme != Guid.Empty;
        }
        finally
        {
            Win32Native.LocalFree(guidPtr);
        }
    }

    private static bool EnsurePowerBackupSaved(
        Guid scheme,
        Guid subGroup,
        Guid eppGuid,
        Guid epp1Guid,
        Guid heteroGuid,
        out bool createdBackup)
    {
        createdBackup = false;
        string path = PowerBackupPath;
        if (File.Exists(path))
            return true;

        uint? origEpp = Win32Native.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref eppGuid, out uint vEpp) == 0 ? vEpp : null;
        uint? origEpp1 = Win32Native.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref epp1Guid, out uint vEpp1) == 0 ? vEpp1 : null;
        uint? origHetero = Win32Native.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref heteroGuid, out uint vHet) == 0 ? vHet : null;

        if (!origEpp.HasValue && !origEpp1.HasValue && !origHetero.HasValue)
            return false;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new PowerBackupState(
            scheme.ToString("D"),
            origEpp,
            origEpp1,
            origHetero)));
        File.Move(tmp, path, overwrite: true);
        createdBackup = true;
        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static bool SetProcessCpuSetsInternal(int pid, uint[]? cpuSetIds)
    {
        IntPtr hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION, false, (uint)pid);
        if (hProc == IntPtr.Zero)
            return false;
        try
        {
            return Win32Native.SetProcessDefaultCpuSets(
                hProc,
                cpuSetIds,
                cpuSetIds == null ? 0u : (uint)cpuSetIds.Length);
        }
        finally
        {
            Win32Native.CloseHandle(hProc);
        }
    }

    private static bool SetTimerIgnoreInternal(int pid, bool ignore)
    {
        IntPtr hProc = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION, false, (uint)pid);
        if (hProc == IntPtr.Zero)
            return false;
        try
        {
            var throttle = new Win32Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = Win32Native.PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
                StateMask = ignore ? Win32Native.PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION : 0u
            };

            return Win32Native.SetProcessInformation(
                hProc,
                Win32Native.ProcessPowerThrottling,
                ref throttle,
                (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>());
        }
        finally
        {
            Win32Native.CloseHandle(hProc);
        }
    }

    private static void RestoreTimerResolutionInternal(int pid) => SetTimerIgnoreInternal(pid, ignore: false);

    private static void ClearJobRateControl(IntPtr hJob)
    {
        try
        {
            var info = new Win32Native.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
            {
                ControlFlags = 0u,
                CpuRate = 0u
            };
            Win32Native.SetInformationJobObject(
                hJob,
                Win32Native.JobObjectCpuRateControlInformation,
                ref info,
                (uint)Marshal.SizeOf<Win32Native.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>());
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        RestoreAll();
    }
}
