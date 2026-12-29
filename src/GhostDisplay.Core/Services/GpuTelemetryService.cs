using System.Diagnostics;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class GpuTelemetryService : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const int PDH_MORE_DATA = unchecked((int)0x800007D2);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        [FieldOffset(0)] public IntPtr szName;
        [FieldOffset(8)] public uint CStatus;
        [FieldOffset(16)] public double doubleValue;
    }

    [DllImport("pdh.dll")]
    private static extern int PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterArrayW(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        out uint lpdwItemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(IntPtr hQuery);

    private readonly DxgiService _dxgi;
    private readonly NvmlReader _nvml;
    private readonly object _sync = new();

    private IntPtr _queryHandle;
    private IntPtr _counterHandle;
    private IntPtr _thermalQueryHandle;
    private IntPtr _thermalCounterHandle;
    private IntPtr _gpuMemQueryHandle;
    private IntPtr _gpuMemCounterHandle;
    private IntPtr _gpuMemBuf;
    private uint _gpuMemBufSize;
    private bool _gpuMemUnavailable;
    private volatile bool _uiVisible = true;
    private DateTime _lastQueryResetUtc = DateTime.MinValue;
    private bool _thermalUnavailable;
    private double _lastSystemTempC;
    private bool _hasLastSystemTemp;
    private bool _hasPrevCpuTimes;
    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private int _dwmPid;
    private string _igpuLuid = "";
    private HashSet<string> _dgpuLuids = new(StringComparer.OrdinalIgnoreCase);
    private string[] _dgpuLuidArray = Array.Empty<string>();
    private string _igpuName = "Integrated GPU";
    private string _dgpuName = "Discrete GPU";
    private long _dgpuTotalVramMb;
    private bool _hasLastValidPdh;
    private double _lastIgpu3d;
    private double _lastIgpuDwm3d;
    private double _lastDgpu3d;
    private double _lastDgpuDwm3d;
    private double _lastDgpuDwmCopy;
    private IReadOnlyDictionary<int, double> _lastProcessGpu = new Dictionary<int, double>();
    private IReadOnlyDictionary<int, double> _lastIgpuProcessGpu = new Dictionary<int, double>();
    private string _lastTopIgpuEngineName = "";

    public GpuTelemetryService(DxgiService dxgi, NvmlReader nvml)
    {
        _dxgi = dxgi;
        _nvml = nvml;
        RefreshAdapters();
        _nvml.TryInitialize();
    }

    public void RefreshAdapters()
    {
        var (igpu, dgpu) = _dxgi.IdentifyHybridGpus();
        if (igpu != null)
        {
            _igpuLuid = $"0x{igpu.LuidLow:x8}";
            _igpuName = igpu.Description;
        }
        var dgpuLuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (dgpu != null)
        {
            _dgpuName = dgpu.Description;
            _dgpuTotalVramMb = dgpu.DedicatedVideoMemoryMb;
            dgpuLuids.Add($"0x{dgpu.LuidLow:x8}");
        }
        else
        {
            _dgpuTotalVramMb = 0;
        }
        foreach (var (luidLow, _) in _dxgi.GetDgpuLuids())
            dgpuLuids.Add($"0x{luidLow:x8}");
        _dgpuLuids = dgpuLuids;
        _dgpuLuidArray = dgpuLuids.ToArray();

        if (_dwmPid > 0)
        {
            IntPtr hDwm = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)_dwmPid);
            if (hDwm != IntPtr.Zero)
            {
                Win32Native.CloseHandle(hDwm);
                return;
            }
            _dwmPid = 0;
        }

        var dwmProcs = Process.GetProcessesByName("dwm");
        try
        {
            if (dwmProcs.Length > 0)
                _dwmPid = dwmProcs[0].Id;
        }
        finally
        {
            foreach (var p in dwmProcs)
                p.Dispose();
        }
    }

    public void Prime()
    {
        lock (_sync)
        {
            EnsurePdhQuery(forceReset: true);
            EnsureThermalPdhQuery();
            ReadCpuUsagePercent();
        }
    }

    public void SetUiVisible(bool visible) => _uiVisible = visible;

    public void InvalidateQuery()
    {
        lock (_sync)
        {
            _lastQueryResetUtc = DateTime.MinValue;
        }
    }

    public GpuTelemetrySnapshot Sample()
    {
        lock (_sync)
        {
            bool didReset = false;
            int resetSeconds = _uiVisible ? 60 : 300;
            bool needReset = (DateTime.UtcNow - _lastQueryResetUtc).TotalSeconds > resetSeconds;
            if (_dwmPid == 0 || (string.IsNullOrEmpty(_igpuLuid) && _dgpuLuids.Count == 0))
                RefreshAdapters();

            if (needReset || _queryHandle == IntPtr.Zero)
                didReset = EnsurePdhQuery(forceReset: needReset);

            double igpu3d = 0, igpuDwm3d = 0;
            double dgpu3d = 0, dgpuDwm3d = 0, dgpuDwmCopy = 0;
            IReadOnlyDictionary<int, double> perProcessGpu = _lastProcessGpu;
            IReadOnlyDictionary<int, double> igpuProcessGpu = _lastIgpuProcessGpu;
            string topIgpuEngineName = _lastTopIgpuEngineName;

            if (didReset)
            {
                if (_hasLastValidPdh)
                {
                    igpu3d = _lastIgpu3d;
                    igpuDwm3d = _lastIgpuDwm3d;
                    dgpu3d = _lastDgpu3d;
                    dgpuDwm3d = _lastDgpuDwm3d;
                    dgpuDwmCopy = _lastDgpuDwmCopy;
                }
            }
            else if (_queryHandle != IntPtr.Zero && _counterHandle != IntPtr.Zero &&
                     PdhCollectQueryData(_queryHandle) == 0 &&
                     ReadCounterValues(out igpu3d, out igpuDwm3d, out dgpu3d, out dgpuDwm3d, out dgpuDwmCopy, out var sampledProcGpu, out var sampledIgpuProcGpu, out string sampledTopIgpuEng))
            {
                _lastIgpu3d = igpu3d;
                _lastIgpuDwm3d = igpuDwm3d;
                _lastDgpu3d = dgpu3d;
                _lastDgpuDwm3d = dgpuDwm3d;
                _lastDgpuDwmCopy = dgpuDwmCopy;
                _lastProcessGpu = sampledProcGpu;
                _lastIgpuProcessGpu = sampledIgpuProcGpu;
                _lastTopIgpuEngineName = sampledTopIgpuEng;
                perProcessGpu = sampledProcGpu;
                igpuProcessGpu = sampledIgpuProcGpu;
                topIgpuEngineName = sampledTopIgpuEng;
                _hasLastValidPdh = true;
            }
            else
            {
                if (_hasLastValidPdh)
                {
                    igpu3d = _lastIgpu3d;
                    igpuDwm3d = _lastIgpuDwm3d;
                    dgpu3d = _lastDgpu3d;
                    dgpuDwm3d = _lastDgpuDwm3d;
                    dgpuDwmCopy = _lastDgpuDwmCopy;
                }
                _lastQueryResetUtc = DateTime.MinValue;
            }

            double cpuPct = ReadCpuUsagePercent();
            var (ramUsedGb, ramTotalGb, ramPct) = ReadMemoryStatus();
            bool hasSysTemp = TryReadSystemTempCelsius(out double sysTempC);
            double dwmSharedGpuMb = ReadDwmSharedGpuMb();
            var nv = _nvml.Read();
            return new GpuTelemetrySnapshot
            {
                Timestamp = DateTime.Now,
                IgpuName = _igpuName,
                DgpuName = _dgpuName,
                IgpuTotal3D = Math.Round(Math.Min(100.0, igpu3d), 1),
                IgpuDwm3D = Math.Round(Math.Min(100.0, igpuDwm3d), 1),
                DgpuTotal3D = Math.Round(Math.Min(100.0, dgpu3d), 1),
                DgpuDwm3D = Math.Round(Math.Min(100.0, dgpuDwm3d), 1),
                DgpuDwmCopy = Math.Round(Math.Min(100.0, dgpuDwmCopy), 2),
                NvmlAvailable = nv.Available,
                NvPstate = nv.Pstate,
                NvPowerWatts = nv.PowerWatts,
                NvTempCelsius = nv.TempCelsius,
                NvGpuUtilPercent = nv.GpuUtilPercent,
                NvVramUsedMb = nv.VramUsedMb,
                NvVramTotalMb = nv.VramTotalMb,
                NvPcieCurrGen = nv.PcieCurrGen,
                NvPcieMaxGen = nv.PcieMaxGen,
                NvPcieCurrWidth = nv.PcieCurrWidth,
                NvPcieMaxWidth = nv.PcieMaxWidth,
                DgpuTotalVramMb = _dgpuTotalVramMb,
                CpuUsagePercent = cpuPct,
                RamUsedGb = ramUsedGb,
                RamTotalGb = ramTotalGb,
                RamUsagePercent = ramPct,
                SystemTempCelsius = sysTempC,
                SystemTempAvailable = hasSysTemp,
                ProcessGpuUsage = perProcessGpu,
                IgpuProcessUsage = igpuProcessGpu,
                TopIgpuEngineName = topIgpuEngineName,
                DwmSharedGpuMb = Math.Round(dwmSharedGpuMb, 1)
            };
        }
    }

    private bool EnsurePdhQuery(bool forceReset)
    {
        if (forceReset && _queryHandle != IntPtr.Zero)
        {
            PdhCloseQuery(_queryHandle);
            _queryHandle = IntPtr.Zero;
            _counterHandle = IntPtr.Zero;
        }

        if (_queryHandle == IntPtr.Zero)
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _queryHandle) == 0 &&
                PdhAddEnglishCounterW(_queryHandle, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counterHandle) == 0)
            {
                PdhCollectQueryData(_queryHandle);
                _lastQueryResetUtc = DateTime.UtcNow;
                return true;
            }
            else
            {
                if (_queryHandle != IntPtr.Zero) PdhCloseQuery(_queryHandle);
                _queryHandle = IntPtr.Zero;
                _counterHandle = IntPtr.Zero;
            }
        }

        return false;
    }

    private bool ReadCounterValues(
        out double igpu3d,
        out double igpuDwm3d,
        out double dgpu3d,
        out double dgpuDwm3d,
        out double dgpuDwmCopy,
        out Dictionary<int, double> perProcessGpu,
        out Dictionary<int, double> igpuProcessGpu,
        out string topIgpuEngineName)
    {
        igpu3d = 0; igpuDwm3d = 0;
        dgpu3d = 0; dgpuDwm3d = 0; dgpuDwmCopy = 0;
        perProcessGpu = new Dictionary<int, double>();
        igpuProcessGpu = new Dictionary<int, double>();
        topIgpuEngineName = "";

        uint bufSize = 0;
        int rc = PdhGetFormattedCounterArrayW(_counterHandle, PDH_FMT_DOUBLE, ref bufSize, out uint itemCount, IntPtr.Zero);
        if (rc != PDH_MORE_DATA || bufSize == 0) return false;

        IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            rc = PdhGetFormattedCounterArrayW(_counterHandle, PDH_FMT_DOUBLE, ref bufSize, out itemCount, buf);
            if (rc != 0) return false;

            var igpuEngines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var igpuDwmNodes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var igpuNodeLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var dgpuEngines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var pidIgpuMax = new Dictionary<int, Dictionary<string, double>>();
            var pidDgpuMax = new Dictionary<int, Dictionary<string, double>>();
            var activePids = new HashSet<int>();

            int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
            for (int i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(buf + i * stride);
                if (item.CStatus != 0 || item.szName == IntPtr.Zero) continue;

                double val = item.doubleValue;
                if (val <= 0.0001 || double.IsNaN(val)) continue;

                string? name = Marshal.PtrToStringUni(item.szName);
                if (string.IsNullOrEmpty(name)) continue;

                if (!GpuTelemetryMath.TryParseGpuEngineInstance(name.AsSpan(), out int pid, out var luidSpan, out var nodeSpan, out var engSpan))
                    continue;

                bool isDwm = pid == _dwmPid && _dwmPid != 0;
                bool is3d = engSpan.Equals("3d", StringComparison.OrdinalIgnoreCase);
                bool isCopy = engSpan.Equals("copy", StringComparison.OrdinalIgnoreCase);
                string nodeKey = nodeSpan.ToString();

                if (luidSpan.Equals(_igpuLuid.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    igpuEngines[nodeKey] = igpuEngines.GetValueOrDefault(nodeKey) + val;
                    if (!igpuNodeLabels.ContainsKey(nodeKey))
                        igpuNodeLabels[nodeKey] = GpuTelemetryMath.FormatEngineDisplayName(nodeKey, engSpan.ToString());
                    if (isDwm)
                        igpuDwmNodes[nodeKey] = igpuDwmNodes.GetValueOrDefault(nodeKey) + val;
                    if (pid > 4)
                    {
                        activePids.Add(pid);
                        if (!pidIgpuMax.TryGetValue(pid, out var pEng))
                        {
                            pEng = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            pidIgpuMax[pid] = pEng;
                        }
                        pEng[nodeKey] = pEng.GetValueOrDefault(nodeKey) + val;
                    }
                }
                else if (MatchesAnyLuid(luidSpan, _dgpuLuidArray))
                {
                    dgpuEngines[nodeKey] = dgpuEngines.GetValueOrDefault(nodeKey) + val;
                    if (isDwm && is3d) dgpuDwm3d += val;
                    else if (isDwm && isCopy) dgpuDwmCopy += val;
                    if (pid > 4)
                    {
                        activePids.Add(pid);
                        if (!pidDgpuMax.TryGetValue(pid, out var pEng))
                        {
                            pEng = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            pidDgpuMax[pid] = pEng;
                        }
                        pEng[nodeKey] = pEng.GetValueOrDefault(nodeKey) + val;
                    }
                }
            }

            foreach (int pid in activePids)
            {
                double igpuPeak = pidIgpuMax.TryGetValue(pid, out var ie) ? Logic.GpuTelemetryMath.ComputeTaskManagerUtilization(ie) : 0;
                double dgpuPeak = pidDgpuMax.TryGetValue(pid, out var de) ? Logic.GpuTelemetryMath.ComputeTaskManagerUtilization(de) : 0;
                if (igpuPeak >= 0.5)
                    igpuProcessGpu[pid] = igpuPeak;
                double combined = Math.Round(Math.Min(100.0, igpuPeak + dgpuPeak), 1);
                if (combined >= 0.2)
                    perProcessGpu[pid] = combined;
            }

            igpu3d = Logic.GpuTelemetryMath.ComputeTaskManagerUtilization(igpuEngines);
            dgpu3d = Logic.GpuTelemetryMath.ComputeTaskManagerUtilization(dgpuEngines);
            igpuDwm3d = Logic.GpuTelemetryMath.ComputeTaskManagerUtilization(igpuDwmNodes);

            double topIgpuVal = 0.0;
            foreach (var kv in igpuEngines)
            {
                if (kv.Value > topIgpuVal && igpuNodeLabels.TryGetValue(kv.Key, out string? label))
                {
                    topIgpuVal = kv.Value;
                    topIgpuEngineName = label;
                }
            }

            return itemCount > 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool MatchesAnyLuid(ReadOnlySpan<char> candidate, string[] targets)
    {
        for (int i = 0; i < targets.Length; i++)
        {
            if (candidate.Equals(targets[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void EnsureThermalPdhQuery()
    {
        if (_thermalUnavailable || _thermalQueryHandle != IntPtr.Zero)
            return;

        if (PdhOpenQueryW(null, IntPtr.Zero, out _thermalQueryHandle) == 0 &&
            PdhAddEnglishCounterW(_thermalQueryHandle, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out _thermalCounterHandle) == 0)
        {
            PdhCollectQueryData(_thermalQueryHandle);
        }
        else
        {
            if (_thermalQueryHandle != IntPtr.Zero)
                PdhCloseQuery(_thermalQueryHandle);
            _thermalQueryHandle = IntPtr.Zero;
            _thermalCounterHandle = IntPtr.Zero;
            _thermalUnavailable = true;
        }
    }

    private bool TryReadSystemTempCelsius(out double peakTempC)
    {
        peakTempC = _hasLastSystemTemp ? _lastSystemTempC : 0;
        if (_thermalUnavailable)
            return _hasLastSystemTemp;

        if (_thermalQueryHandle == IntPtr.Zero)
        {
            EnsureThermalPdhQuery();
            return _hasLastSystemTemp;
        }

        if (_thermalCounterHandle == IntPtr.Zero || PdhCollectQueryData(_thermalQueryHandle) != 0)
            return _hasLastSystemTemp;

        uint bufSize = 0;
        int rc = PdhGetFormattedCounterArrayW(_thermalCounterHandle, PDH_FMT_DOUBLE, ref bufSize, out uint itemCount, IntPtr.Zero);
        if (rc != PDH_MORE_DATA || bufSize == 0)
            return _hasLastSystemTemp;

        IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            rc = PdhGetFormattedCounterArrayW(_thermalCounterHandle, PDH_FMT_DOUBLE, ref bufSize, out itemCount, buf);
            if (rc != 0)
                return _hasLastSystemTemp;

            double bestC = 0;
            bool found = false;
            int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
            for (int i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(buf + i * stride);
                if (item.CStatus != 0 || double.IsNaN(item.doubleValue)) continue;

                double c = item.doubleValue - 273.15;
                if (c >= 15.0 && c <= 125.0 && (!found || c > bestC))
                {
                    bestC = c;
                    found = true;
                }
            }

            if (found)
            {
                _lastSystemTempC = Math.Round(bestC, 1);
                _hasLastSystemTemp = true;
                peakTempC = _lastSystemTempC;
            }
            return _hasLastSystemTemp;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private double ReadCpuUsagePercent()
    {
        if (!Win32Native.GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasPrevCpuTimes)
        {
            _prevIdleTime = idle;
            _prevKernelTime = kernel;
            _prevUserTime = user;
            _hasPrevCpuTimes = true;
            return 0;
        }

        ulong dIdle = idle >= _prevIdleTime ? idle - _prevIdleTime : 0;
        ulong dKernel = kernel >= _prevKernelTime ? kernel - _prevKernelTime : 0;
        ulong dUser = user >= _prevUserTime ? user - _prevUserTime : 0;

        _prevIdleTime = idle;
        _prevKernelTime = kernel;
        _prevUserTime = user;

        return PerformanceComparisonMath.ComputeCpuPercentFromFileTimes(dIdle, dKernel, dUser);
    }

    private static (double UsedGb, double TotalGb, int Percent) ReadMemoryStatus()
    {
        var mem = new Win32Native.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<Win32Native.MEMORYSTATUSEX>()
        };
        if (!Win32Native.GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
            return (0, 0, 0);

        const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;
        double totalGb = Math.Round(mem.ullTotalPhys / bytesPerGb, 2);
        double usedGb = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / bytesPerGb, 2);
        return (usedGb, totalGb, (int)mem.dwMemoryLoad);
    }

    private void EnsureGpuMemPdhQuery()
    {
        if (_gpuMemUnavailable || _gpuMemQueryHandle != IntPtr.Zero)
            return;

        if (PdhOpenQueryW(null, IntPtr.Zero, out _gpuMemQueryHandle) == 0 &&
            PdhAddEnglishCounterW(_gpuMemQueryHandle, @"\GPU Process Memory(*)\Shared Usage", IntPtr.Zero, out _gpuMemCounterHandle) == 0)
        {
            PdhCollectQueryData(_gpuMemQueryHandle);
        }
        else
        {
            if (_gpuMemQueryHandle != IntPtr.Zero)
                PdhCloseQuery(_gpuMemQueryHandle);
            _gpuMemQueryHandle = IntPtr.Zero;
            _gpuMemCounterHandle = IntPtr.Zero;
            _gpuMemUnavailable = true;
        }
    }

    private double ReadDwmSharedGpuMb()
    {
        if (_gpuMemUnavailable || _dwmPid <= 0)
            return 0;

        if (_gpuMemQueryHandle == IntPtr.Zero)
            EnsureGpuMemPdhQuery();

        if (_gpuMemQueryHandle == IntPtr.Zero || _gpuMemCounterHandle == IntPtr.Zero || PdhCollectQueryData(_gpuMemQueryHandle) != 0)
            return 0;

        uint bufSize = 0;
        int rc = PdhGetFormattedCounterArrayW(_gpuMemCounterHandle, PDH_FMT_DOUBLE, ref bufSize, out uint itemCount, IntPtr.Zero);
        if (rc != PDH_MORE_DATA || bufSize == 0)
            return 0;

        if (bufSize > _gpuMemBufSize)
        {
            if (_gpuMemBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(_gpuMemBuf);
            _gpuMemBuf = Marshal.AllocHGlobal((int)bufSize);
            _gpuMemBufSize = bufSize;
        }

        uint actualSize = _gpuMemBufSize;
        rc = PdhGetFormattedCounterArrayW(_gpuMemCounterHandle, PDH_FMT_DOUBLE, ref actualSize, out itemCount, _gpuMemBuf);
        if (rc != 0)
            return 0;

        double totalBytes = 0;
        string needle = $"pid_{_dwmPid}_";
        int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
        for (int i = 0; i < itemCount; i++)
        {
            var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(_gpuMemBuf + i * stride);
            if (item.CStatus != 0 || item.szName == IntPtr.Zero) continue;
            string? name = Marshal.PtrToStringUni(item.szName);
            if (!string.IsNullOrEmpty(name) && name.Contains(needle, StringComparison.OrdinalIgnoreCase))
                totalBytes += item.doubleValue;
        }
        return totalBytes / (1024.0 * 1024.0);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_queryHandle != IntPtr.Zero)
            {
                PdhCloseQuery(_queryHandle);
                _queryHandle = IntPtr.Zero;
                _counterHandle = IntPtr.Zero;
            }
            if (_thermalQueryHandle != IntPtr.Zero)
            {
                PdhCloseQuery(_thermalQueryHandle);
                _thermalQueryHandle = IntPtr.Zero;
                _thermalCounterHandle = IntPtr.Zero;
            }
            if (_gpuMemQueryHandle != IntPtr.Zero)
            {
                PdhCloseQuery(_gpuMemQueryHandle);
                _gpuMemQueryHandle = IntPtr.Zero;
                _gpuMemCounterHandle = IntPtr.Zero;
            }
            if (_gpuMemBuf != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_gpuMemBuf);
                _gpuMemBuf = IntPtr.Zero;
                _gpuMemBufSize = 0;
            }
        }
    }
}
