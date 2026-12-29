using System.Runtime.InteropServices;

namespace GhostDisplay.Core.Services;

public sealed record NvmlSample(
    bool Available,
    string Pstate,
    double PowerWatts,
    int TempCelsius,
    int GpuUtilPercent,
    int VramUsedMb,
    int VramTotalMb,
    int PcieCurrGen = 0,
    int PcieMaxGen = 0,
    int PcieCurrWidth = 0,
    int PcieMaxWidth = 0);

public sealed class NvmlReader : IDisposable
{
    private const int NVML_TEMPERATURE_GPU = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct nvmlUtilization_t
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct nvmlMemory_t
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPerformanceState(IntPtr device, out int pState);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out nvmlUtilization_t utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out nvmlMemory_t memory);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr device, out uint currLinkGen);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMaxPcieLinkGeneration(IntPtr device, out uint maxLinkGen);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint currLinkWidth);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMaxPcieLinkWidth(IntPtr device, out uint maxLinkWidth);

    private bool _initialized;
    private IntPtr _deviceHandle;

    public bool TryInitialize()
    {
        if (_initialized) return _deviceHandle != IntPtr.Zero;
        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _deviceHandle) == 0)
            {
                _initialized = true;
                return true;
            }
        }
        catch (DllNotFoundException)
        {
            _initialized = false;
        }
        catch
        {
            _initialized = false;
        }
        return false;
    }

    public NvmlSample Read()
    {
        if (!_initialized && !TryInitialize())
            return new NvmlSample(false, "—", 0, 0, 0, 0, 0);

        try
        {
            string pstateStr = "—";
            if (nvmlDeviceGetPerformanceState(_deviceHandle, out int pstate) == 0 && pstate >= 0 && pstate <= 15)
                pstateStr = $"P{pstate}";

            double watts = 0;
            if (nvmlDeviceGetPowerUsage(_deviceHandle, out uint mw) == 0)
                watts = Math.Round(mw / 1000.0, 1);

            int tempC = 0;
            if (nvmlDeviceGetTemperature(_deviceHandle, NVML_TEMPERATURE_GPU, out uint t) == 0)
                tempC = (int)t;

            int gpuUtil = 0;
            if (nvmlDeviceGetUtilizationRates(_deviceHandle, out var util) == 0)
                gpuUtil = (int)util.gpu;

            int usedMb = 0, totalMb = 0;
            if (nvmlDeviceGetMemoryInfo(_deviceHandle, out var mem) == 0)
            {
                usedMb = (int)(mem.used / (1024UL * 1024UL));
                totalMb = (int)(mem.total / (1024UL * 1024UL));
            }

            int pcieCurrGen = 0, pcieMaxGen = 0, pcieCurrWidth = 0, pcieMaxWidth = 0;
            if (nvmlDeviceGetCurrPcieLinkGeneration(_deviceHandle, out uint cg) == 0)
                pcieCurrGen = (int)cg;
            if (nvmlDeviceGetMaxPcieLinkGeneration(_deviceHandle, out uint mg) == 0)
                pcieMaxGen = (int)mg;
            if (nvmlDeviceGetCurrPcieLinkWidth(_deviceHandle, out uint cw) == 0)
                pcieCurrWidth = (int)cw;
            if (nvmlDeviceGetMaxPcieLinkWidth(_deviceHandle, out uint maxW) == 0)
                pcieMaxWidth = (int)maxW;

            return new NvmlSample(true, pstateStr, watts, tempC, gpuUtil, usedMb, totalMb, pcieCurrGen, pcieMaxGen, pcieCurrWidth, pcieMaxWidth);
        }
        catch
        {
            return new NvmlSample(false, "—", 0, 0, 0, 0, 0);
        }
    }

    public void Dispose()
    {
        if (_initialized)
        {
            try { nvmlShutdown(); } catch { }
            _initialized = false;
            _deviceHandle = IntPtr.Zero;
        }
    }
}
