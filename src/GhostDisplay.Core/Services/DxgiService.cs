using System.Runtime.InteropServices;

namespace GhostDisplay.Core.Services;

public sealed record DxgiAdapterInfo(
    string Description,
    uint VendorId,
    uint DeviceId,
    uint LuidLow,
    int LuidHigh,
    long DedicatedVideoMemoryMb,
    bool IsSoftware,
    IReadOnlyList<string> AttachedOutputs,
    uint SubSysId = 0);

public sealed class DxgiService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public LUID AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        int SetPrivateData();
        int SetPrivateDataInterface();
        int GetPrivateData();
        int GetParent();
        int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        int MakeWindowAssociation();
        int GetWindowAssociation();
        int CreateSwapChain();
        int CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1 ppAdapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        int SetPrivateData();
        int SetPrivateDataInterface();
        int GetPrivateData();
        int GetParent();
        [PreserveSig] int EnumOutputs(uint output, out IDXGIOutput ppOutput);
        int GetDesc();
        int CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }

    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        int SetPrivateData();
        int SetPrivateDataInterface();
        int GetPrivateData();
        int GetParent();
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC pDesc);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 ppFactory);

    public IReadOnlyList<DxgiAdapterInfo> EnumerateAdapters()
    {
        var list = new List<DxgiAdapterInfo>();
        try
        {
            var factoryGuid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref factoryGuid, out var factory) != 0 || factory == null)
                return list;

            try
            {
                for (uint i = 0; ; i++)
                {
                    if (factory.EnumAdapters1(i, out var adapter) != 0 || adapter == null) break;
                    try
                    {
                        adapter.GetDesc1(out var desc);
                        var outputs = new List<string>();
                        for (uint o = 0; ; o++)
                        {
                            if (adapter.EnumOutputs(o, out var output) != 0 || output == null) break;
                            try
                            {
                                if (output.GetDesc(out var od) == 0 && od.AttachedToDesktop != 0)
                                    outputs.Add(od.DeviceName);
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(output);
                            }
                        }

                        bool isSoftware = (desc.Flags & 2) != 0 || desc.VendorId == 0x1414;
                        long vramMb = (long)((ulong)desc.DedicatedVideoMemory / (1024UL * 1024UL));

                        list.Add(new DxgiAdapterInfo(
                            desc.Description?.Trim() ?? "Unknown GPU",
                            desc.VendorId,
                            desc.DeviceId,
                            desc.AdapterLuid.LowPart,
                            desc.AdapterLuid.HighPart,
                            vramMb,
                            isSoftware,
                            outputs,
                            desc.SubSysId));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            // Ignore transient DXGI factory errors during mode transitions
        }

        return list;
    }

    public (DxgiAdapterInfo? Igpu, DxgiAdapterInfo? Dgpu) IdentifyHybridGpus()
    {
        var adapters = EnumerateAdapters().Where(a => !a.IsSoftware).ToList();
        return IdentifyHybridGpusFrom(adapters);
    }

    public IReadOnlyList<(uint LuidLow, int LuidHigh)> GetDgpuLuids()
    {
        var adapters = EnumerateAdapters().Where(a => !a.IsSoftware).ToList();
        var (_, dgpu) = IdentifyHybridGpusFrom(adapters);
        if (dgpu == null) return Array.Empty<(uint, int)>();

        return adapters
            .Where(a => a.VendorId == dgpu.VendorId && a.DeviceId == dgpu.DeviceId)
            .Select(a => (a.LuidLow, a.LuidHigh))
            .Distinct()
            .ToList();
    }

    public bool IsDgpuLuid(uint luidLow, int luidHigh)
    {
        foreach (var (dl, dh) in GetDgpuLuids())
        {
            if (dl == luidLow && dh == luidHigh)
                return true;
        }
        return false;
    }

    public bool IsOutputAttachedToDgpu(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return false;
        var adapters = EnumerateAdapters().Where(a => !a.IsSoftware).ToList();
        var (_, dgpu) = IdentifyHybridGpusFrom(adapters);
        if (dgpu == null) return false;

        return adapters
            .Where(a => a.VendorId == dgpu.VendorId && a.DeviceId == dgpu.DeviceId)
            .SelectMany(a => a.AttachedOutputs)
            .Any(o => string.Equals(o, gdiDeviceName, StringComparison.OrdinalIgnoreCase));
    }

    public static string FormatShortGpuName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "GPU";
        string s = fullName.Trim()
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Laptop GPU", " Laptop", StringComparison.OrdinalIgnoreCase);

        while (s.Contains("  ", StringComparison.Ordinal))
            s = s.Replace("  ", " ", StringComparison.Ordinal);

        return s.Trim();
    }

    private static (DxgiAdapterInfo? Igpu, DxgiAdapterInfo? Dgpu) IdentifyHybridGpusFrom(List<DxgiAdapterInfo> adapters)
    {
        var dgpu = adapters
            .OrderByDescending(a => a.DedicatedVideoMemoryMb)
            .ThenByDescending(a => (a.VendorId == 0x10DE || a.VendorId == 0x1002) ? 1 : 0)
            .FirstOrDefault();

        var igpu = adapters
            .Where(a => dgpu == null || a.VendorId != dgpu.VendorId || a.DeviceId != dgpu.DeviceId)
            .OrderBy(a => a.DedicatedVideoMemoryMb)
            .ThenByDescending(a => a.VendorId == 0x8086 ? 1 : 0)
            .FirstOrDefault();

        return (igpu, dgpu);
    }
}
