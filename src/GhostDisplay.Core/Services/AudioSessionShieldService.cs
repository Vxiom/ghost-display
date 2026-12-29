using System.Runtime.InteropServices;

namespace GhostDisplay.Core.Services;

/// <summary>
/// Queries Windows Core Audio WASAPI active render and capture sessions so
/// apps playing sound, in voice calls, or recording mic audio are never frozen or throttled.
/// </summary>
public static class AudioSessionShieldService
{
    private const int AudioSessionStateActive = 1;
    private const int CLSCTX_ALL = 23;
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public static HashSet<int> GetActiveAudioProcessIds()
    {
        var activePids = new HashSet<int>();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            Type? enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType == null)
                return activePids;

            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator == null)
                return activePids;

            CollectFlowActivePids(enumerator, dataFlow: 0, role: 1, activePids); // eRender, eMultimedia
            CollectFlowActivePids(enumerator, dataFlow: 1, role: 1, activePids); // eCapture, eMultimedia
        }
        catch
        {
            // Audio devices may be temporarily absent or mid-transition.
        }
        finally
        {
            if (enumerator != null)
                Marshal.ReleaseComObject(enumerator);
        }

        return activePids;
    }

    private static void CollectFlowActivePids(
        IMMDeviceEnumerator enumerator,
        int dataFlow,
        int role,
        HashSet<int> activePids)
    {
        IMMDevice? device = null;
        object? mgrObj = null;
        IAudioSessionEnumerator? sessionEnum = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(dataFlow, role, out device) != 0 || device == null)
                return;

            Guid iid = IID_IAudioSessionManager2;
            if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out mgrObj) != 0 ||
                mgrObj is not IAudioSessionManager2 sessionMgr)
            {
                return;
            }

            if (sessionMgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum == null)
                return;

            if (sessionEnum.GetCount(out int count) != 0 || count <= 0)
                return;

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl == null)
                        continue;

                    if (ctrl.GetState(out int state) == 0 &&
                        state == AudioSessionStateActive &&
                        ctrl is IAudioSessionControl2 ctrl2 &&
                        ctrl2.GetProcessId(out uint pid) == 0 &&
                        pid > 0)
                    {
                        if (dataFlow == 0 &&
                            ctrl is IAudioMeterInformation meter &&
                            meter.GetPeakValue(out float peak) == 0 &&
                            peak < 0.0005f)
                        {
                            continue;
                        }

                        activePids.Add(unchecked((int)pid));
                    }
                }
                catch
                {
                }
                finally
                {
                    if (ctrl != null)
                        Marshal.ReleaseComObject(ctrl);
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (sessionEnum != null)
                Marshal.ReleaseComObject(sessionEnum);
            if (mgrObj != null && Marshal.IsComObject(mgrObj))
                Marshal.ReleaseComObject(mgrObj);
            if (device != null)
                Marshal.ReleaseComObject(device);
        }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig]
        int GetAudioSessionControl(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr SessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr AudioVolume);

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int SessionCount);

        [PreserveSig]
        int GetSession(int SessionCount, out IAudioSessionControl Session);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig]
        int GetState(out int pRetVal);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid pRetVal);

        [PreserveSig]
        int SetGroupingParam(ref Guid Override, ref Guid EventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr NewNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr NewNotifications);
    }

    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig]
        int GetState(out int pRetVal);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid pRetVal);

        [PreserveSig]
        int SetGroupingParam(ref Guid Override, ref Guid EventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr NewNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr NewNotifications);

        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int GetProcessId(out uint pRetVal);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig]
        int GetPeakValue(out float pfPeak);
    }
}
