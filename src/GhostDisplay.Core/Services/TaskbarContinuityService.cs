using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public sealed class TaskbarContinuityService
{
    private const string AdvancedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string EnabledName = "MMTaskbarEnabled";
    private const string ModeName = "MMTaskbarMode";

    public static readonly string[] ShellFlyoutHostProcessNames =
    {
        "SearchHost",
        "StartMenuExperienceHost"
    };

    public static int RefreshShellFlyoutHosts()
    {
        int recycled = 0;
        foreach (string procName in ShellFlyoutHostProcessNames)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        try
                        {
                            if (!proc.HasExited)
                            {
                                proc.Kill(entireProcessTree: false);
                                recycled++;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }
        return recycled;
    }

    public static (int? Enabled, int? Mode) ReadCurrent()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AdvancedKeyPath, writable: false);
        if (key == null) return (null, null);

        int? enabled = key.GetValue(EnabledName) is int e ? e : null;
        int? mode = key.GetValue(ModeName) is int m ? m : null;
        return (enabled, mode);
    }

    public static void EnableForGhostMode(DisplaySnapshot snapshot)
    {
        var (prevEnabled, prevMode) = ReadCurrent();
        snapshot.PrevMMTaskbarEnabled = prevEnabled;
        snapshot.PrevMMTaskbarMode = prevMode;

        if (!TaskbarContinuityMath.NeedsEnableWrite(prevEnabled, prevMode))
        {
            snapshot.TaskbarContinuityModified = false;
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(AdvancedKeyPath, writable: true);
        if (key == null) return;

        key.SetValue(EnabledName, 1, RegistryValueKind.DWord);
        key.SetValue(ModeName, 0, RegistryValueKind.DWord);
        snapshot.TaskbarContinuityModified = true;
        NotifyTraySettingsTargeted();
    }

    public static void Restore(DisplaySnapshot? snapshot)
    {
        if (snapshot == null) return;

        var (curEnabled, curMode) = ReadCurrent();
        if (!TaskbarContinuityMath.NeedsRestoreWrite(
                snapshot.TaskbarContinuityModified,
                curEnabled,
                curMode,
                snapshot.PrevMMTaskbarEnabled,
                snapshot.PrevMMTaskbarMode))
        {
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(AdvancedKeyPath, writable: true);
        if (key == null) return;

        if (snapshot.PrevMMTaskbarEnabled.HasValue)
            key.SetValue(EnabledName, snapshot.PrevMMTaskbarEnabled.Value, RegistryValueKind.DWord);
        else
            key.DeleteValue(EnabledName, throwOnMissingValue: false);

        if (snapshot.PrevMMTaskbarMode.HasValue)
            key.SetValue(ModeName, snapshot.PrevMMTaskbarMode.Value, RegistryValueKind.DWord);
        else
            key.DeleteValue(ModeName, throwOnMissingValue: false);

        NotifyTraySettingsTargeted();
    }

    private static void NotifyTraySettingsTargeted()
    {
        _ = Task.Run(() =>
        {
            try
            {
                IntPtr trayHwnd = Win32Native.FindWindowW("Shell_TrayWnd", null);
                if (trayHwnd == IntPtr.Zero) return;

                Win32Native.SendMessageTimeoutW(
                    trayHwnd,
                    Win32Native.WM_SETTINGCHANGE,
                    IntPtr.Zero,
                    "TraySettings",
                    Win32Native.SMTO_ABORTIFHUNG,
                    250,
                    out _);
            }
            catch { }
        });
    }

    private static readonly object AutoHideSync = new();
    private static uint? _pendingRestoreState;
    private static IntPtr _pendingTrayHwnd;
    private static CancellationTokenSource? _pendingRestoreCts;

    public static event Action? AutoHideRestored;

    public static AutoHideTopologyGuard BeginAutoHideTopologyGuard() =>
        AutoHideTopologyGuard.Create();

    public static void FlushPendingAutoHideRestore()
    {
        uint? stateToRestore;
        IntPtr trayHwnd;
        lock (AutoHideSync)
        {
            try { _pendingRestoreCts?.Cancel(); } catch { }
            try { _pendingRestoreCts?.Dispose(); } catch { }
            _pendingRestoreCts = null;
            stateToRestore = _pendingRestoreState;
            trayHwnd = _pendingTrayHwnd;
            _pendingRestoreState = null;
            _pendingTrayHwnd = IntPtr.Zero;
        }

        if (stateToRestore.HasValue)
            ApplyAutoHideState(trayHwnd, TaskbarAutoHideMath.WithAutoHide(stateToRestore.Value));
    }

    private static uint? QueryAutoHideState(IntPtr trayHwnd)
    {
        if (trayHwnd == IntPtr.Zero || !Win32Native.IsWindow(trayHwnd))
            return null;

        var abd = new Win32Native.APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.APPBARDATA>(),
            hWnd = trayHwnd
        };
        return (uint)Win32Native.SHAppBarMessage(Win32Native.ABM_GETSTATE, ref abd).ToUInt64();
    }

    private static void ApplyAutoHideState(IntPtr trayHwnd, uint targetState)
    {
        IntPtr target = trayHwnd != IntPtr.Zero && Win32Native.IsWindow(trayHwnd)
            ? trayHwnd
            : Win32Native.FindWindowW("Shell_TrayWnd", null);
        if (target == IntPtr.Zero)
            return;

        var abd = new Win32Native.APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.APPBARDATA>(),
            hWnd = target,
            lParam = new IntPtr(unchecked((int)targetState))
        };
        Win32Native.SHAppBarMessage(Win32Native.ABM_SETSTATE, ref abd);
    }

    public sealed class AutoHideTopologyGuard : IDisposable
    {
        private readonly IntPtr _trayHwnd;
        private readonly uint _originalState;
        private int _disposed;

        public bool WasAutoHidePaused { get; }

        private AutoHideTopologyGuard(IntPtr trayHwnd, uint originalState, bool paused)
        {
            _trayHwnd = trayHwnd;
            _originalState = originalState;
            WasAutoHidePaused = paused;
        }

        internal static AutoHideTopologyGuard Create()
        {
            try
            {
                lock (AutoHideSync)
                {
                    try { _pendingRestoreCts?.Cancel(); } catch { }
                    try { _pendingRestoreCts?.Dispose(); } catch { }
                    _pendingRestoreCts = null;

                    if (_pendingRestoreState.HasValue)
                    {
                        return new AutoHideTopologyGuard(_pendingTrayHwnd, _pendingRestoreState.Value, paused: true);
                    }

                    IntPtr trayHwnd = Win32Native.FindWindowW("Shell_TrayWnd", null);
                    uint? state = QueryAutoHideState(trayHwnd);
                    if (!state.HasValue || !TaskbarAutoHideMath.IsAutoHideEnabled(state.Value))
                        return new AutoHideTopologyGuard(trayHwnd, state ?? 0u, false);

                    _pendingRestoreState = state.Value;
                    _pendingTrayHwnd = trayHwnd;
                    return new AutoHideTopologyGuard(trayHwnd, state.Value, true);
                }
            }
            catch
            {
                return new AutoHideTopologyGuard(IntPtr.Zero, 0u, false);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (!WasAutoHidePaused)
            {
                TryDismissDuplicateAutoHideDialog();
                return;
            }

            CancellationToken ct;
            lock (AutoHideSync)
            {
                try { _pendingRestoreCts?.Cancel(); } catch { }
                try { _pendingRestoreCts?.Dispose(); } catch { }
                _pendingRestoreCts = new CancellationTokenSource();
                ct = _pendingRestoreCts.Token;
            }

            uint originalState = _originalState;
            IntPtr trayHwnd = _trayHwnd;
            _ = Task.Run(async () =>
            {
                try
                {
                    bool verifiedAfterSettle = false;
                    for (int i = 0; i < 16 && !ct.IsCancellationRequested; i++)
                    {
                        await Task.Delay(150, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested)
                            return;

                        bool dismissedAny = TryDismissDuplicateAutoHideDialog() > 0;
                        if (!verifiedAfterSettle && i >= 3)
                        {
                            verifiedAfterSettle = true;
                            lock (AutoHideSync)
                            {
                                _pendingRestoreState = null;
                                _pendingTrayHwnd = IntPtr.Zero;
                            }
                        }

                        if (dismissedAny || (i == 4))
                        {
                            uint? cur = QueryAutoHideState(trayHwnd);
                            if (cur.HasValue && !TaskbarAutoHideMath.IsAutoHideEnabled(cur.Value))
                            {
                                uint targetState = TaskbarAutoHideMath.WithAutoHide(originalState);
                                ApplyAutoHideState(trayHwnd, targetState);
                                AppLogger.Info("Taskbar", $"Re-enabled taskbar auto-hide after topology settle (state=0x{originalState:X})");
                                try { AutoHideRestored?.Invoke(); } catch { }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
            }, ct);
        }
    }

    public static int TryDismissDuplicateAutoHideDialog()
    {
        int dismissed = 0;
        try
        {
            Win32Native.EnumWindows((hwnd, _) =>
            {
                if (!Win32Native.IsWindow(hwnd) || !Win32Native.IsWindowVisible(hwnd))
                    return true;

                string cls = Win32Native.GetClassName(hwnd);
                if (!string.Equals(cls, "#32770", StringComparison.Ordinal))
                    return true;

                string title = Win32Native.GetWindowText(hwnd);
                if (!string.Equals(title.Trim(), "Taskbar", StringComparison.OrdinalIgnoreCase))
                    return true;

                string ownerProcName = "";
                try
                {
                    Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid != 0)
                    {
                        using var p = Process.GetProcessById((int)pid);
                        ownerProcName = p.ProcessName;
                    }
                }
                catch { }

                bool hasDirectUi = false;
                var bodyBuilder = new StringBuilder();
                Win32Native.EnumChildWindows(hwnd, (child, _) =>
                {
                    string childCls = Win32Native.GetClassName(child);
                    if (string.Equals(childCls, "DirectUIHWND", StringComparison.OrdinalIgnoreCase))
                        hasDirectUi = true;

                    var childSb = new StringBuilder(512);
                    int n = Win32Native.GetWindowTextW(child, childSb, childSb.Capacity);
                    string childText = n > 0 ? childSb.ToString() : Win32Native.GetWindowText(child);
                    if (!string.IsNullOrWhiteSpace(childText))
                    {
                        if (bodyBuilder.Length > 0) bodyBuilder.Append(' ');
                        bodyBuilder.Append(childText);
                    }
                    return true;
                }, IntPtr.Zero);

                if (TaskbarAutoHideMath.IsDuplicateAutoHideDialog(cls, title, bodyBuilder.ToString(), ownerProcName, hasDirectUi))
                {
                    Win32Native.PostMessageW(hwnd, Win32Native.WM_COMMAND, new IntPtr(Win32Native.IDOK), IntPtr.Zero);
                    Win32Native.PostMessageW(hwnd, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    dismissed++;
                }
                return true;
            }, IntPtr.Zero);

            if (dismissed > 0)
                AppLogger.Info("Taskbar", $"Dismissed {dismissed} duplicate Windows taskbar auto-hide dialog(s)");
        }
        catch { }
        return dismissed;
    }
}
