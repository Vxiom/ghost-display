using System.Diagnostics;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public static class WindowLayoutSnapshotService
{
    private static long _restoreInFlightUntilMs;

    public static bool IsRestoreInFlight => Environment.TickCount64 < Interlocked.Read(ref _restoreInFlightUntilMs);

    private static void MarkRestoreInFlight(int durationMs)
    {
        long target = Environment.TickCount64 + Math.Max(0, durationMs);
        while (true)
        {
            long cur = Interlocked.Read(ref _restoreInFlightUntilMs);
            if (cur >= target)
                return;
            if (Interlocked.CompareExchange(ref _restoreInFlightUntilMs, target, cur) == cur)
                return;
        }
    }

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
        "Windows.UI.Core.CoreWindow", "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland", "Xaml_WindowedPopupClass",
        "ForegroundStaging", "ApplicationManager_DesktopShellWindow",
        "EdgeUiInputTopWndClass", "MultitaskingViewFrame", "TaskListThumbnailWnd",
        "tooltips_class32", "SysShadow", "IME", "MSCTFIME UI", "#32768", "Ghost"
    };

    public static IReadOnlyList<CapturedWindowLayout> Capture(
        IReadOnlyList<MonitorRect> sourceMonitors,
        bool excludeOwnProcess = true)
    {
        if (sourceMonitors == null || sourceMonitors.Count == 0)
            return Array.Empty<CapturedWindowLayout>();

        uint ownPid = (uint)Environment.ProcessId;
        var results = new List<CapturedWindowLayout>();

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsWindowCloaked(hwnd))
                return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || (excludeOwnProcess && pid == ownPid))
                return true;

            long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
            long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            if ((style & Win32Native.WS_CHILD) != 0)
                return true;

            string cls = Win32Native.GetClassName(hwnd);
            if (!string.IsNullOrEmpty(cls) && IgnoredClasses.Contains(cls))
                return true;

            if (Win32Native.GetWindowDisplayAffinity(hwnd, out uint affinity) &&
                affinity == Win32Native.WDA_EXCLUDEFROMCAPTURE)
            {
                return true;
            }

            var wp = new Win32Native.WINDOWPLACEMENT
            {
                length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
            };
            bool hasPlacement = Win32Native.GetWindowPlacement(hwnd, ref wp);
            bool isIconic = Win32Native.IsIconic(hwnd);
            bool isZoomed = isIconic
                ? (hasPlacement && (wp.flags & Win32Native.WPF_RESTORETOMAXIMIZED) != 0)
                : Win32Native.IsZoomed(hwnd);

            var normalRect = hasPlacement
                ? new MonitorRect(
                    wp.rcNormalPosition.Left,
                    wp.rcNormalPosition.Top,
                    wp.rcNormalPosition.Right - wp.rcNormalPosition.Left,
                    wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top)
                : default;

            MonitorRect currentRect = default;
            if (!isIconic && Win32Native.GetWindowRect(hwnd, out var wr))
                currentRect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);

            MonitorRect matchRect = isIconic ? normalRect : (currentRect.IsEmpty ? normalRect : currentRect);
            if (matchRect.IsEmpty)
                return true;

            if (!WindowMoveFilterMath.IsEligibleTopLevelWindow(
                    style,
                    exStyle,
                    matchRect.Width,
                    matchRect.Height,
                    cls,
                    Win32Native.WS_CHILD,
                    Win32Native.WS_EX_TOOLWINDOW,
                    Win32Native.WS_EX_NOACTIVATE,
                    Win32Native.WS_EX_TRANSPARENT))
            {
                return true;
            }

            int monIdx = WindowLayoutSnapshotMath.FindOwningMonitorIndex(matchRect, sourceMonitors);
            if (monIdx < 0 || monIdx >= sourceMonitors.Count)
                return true;

            var owningMon = sourceMonitors[monIdx];
            MonitorRect refNormal;
            if (!isZoomed && !isIconic)
            {
                // Preserve exact current bounds (critical for Aero-snapped / tiled windows whose rcNormalPosition may point elsewhere).
                refNormal = matchRect;
            }
            else if (isZoomed)
            {
                int normMonIdx = normalRect.IsEmpty ? -1 : WindowLayoutSnapshotMath.FindOwningMonitorIndex(normalRect, sourceMonitors);
                if (normMonIdx == monIdx)
                {
                    refNormal = normalRect;
                }
                else
                {
                    int rw = Math.Clamp(owningMon.Width * 3 / 4, 320, Math.Max(320, owningMon.Width - 160));
                    int rh = Math.Clamp(owningMon.Height * 3 / 4, 200, Math.Max(200, owningMon.Height - 120));
                    int rx = owningMon.Left + Math.Max(0, (owningMon.Width - rw) / 2);
                    int ry = owningMon.Top + Math.Max(0, (owningMon.Height - rh) / 2);
                    refNormal = new MonitorRect(rx, ry, rw, rh);
                }
            }
            else
            {
                refNormal = normalRect.IsEmpty ? matchRect : normalRect;
            }

            int relLeft = refNormal.Left - owningMon.Left;
            int relTop = refNormal.Top - owningMon.Top;

            results.Add(new CapturedWindowLayout(
                hwnd,
                monIdx,
                isZoomed,
                isIconic,
                matchRect,
                refNormal,
                relLeft,
                relTop,
                refNormal.Width,
                refNormal.Height));
            return true;
        }, IntPtr.Zero);

        if (results.Count > 0)
        {
            string summary = string.Join(", ", results.Select(r =>
                $"{GetProcessNameSafe(r.Hwnd)}[mon={r.MonitorIndex},zoom={r.IsZoomed},min={r.IsIconic},{r.OriginalRect.Left},{r.OriginalRect.Top},{r.OriginalRect.Width}x{r.OriginalRect.Height}]"));
            AppLogger.Info("WindowLayout", $"Captured {results.Count} window(s) across {sourceMonitors.Count} monitor(s): {summary}");
        }
        else
        {
            AppLogger.Info("WindowLayout", $"Captured 0 window(s) across {sourceMonitors.Count} monitor(s)");
        }
        return results;
    }

    private static string GetProcessNameSafe(IntPtr hwnd)
    {
        try
        {
            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
                return "?";
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return "?";
        }
    }

    private static Win32Native.RECT ToWin32Rect(MonitorRect r) => new()
    {
        Left = r.Left,
        Top = r.Top,
        Right = r.Right,
        Bottom = r.Bottom
    };

    public static int Restore(
        IReadOnlyList<CapturedWindowLayout> snapshot,
        IReadOnlyDictionary<int, MonitorRect> targetMonitorsByIndex,
        IReadOnlyList<MonitorRect> parkedBounds,
        bool onlyIfDrifted = false)
    {
        if (snapshot == null || snapshot.Count == 0 || targetMonitorsByIndex.Count == 0)
            return 0;

        int restoredCount = 0;
        foreach (var entry in snapshot)
        {
            if (entry.Hwnd == IntPtr.Zero || !Win32Native.IsWindow(entry.Hwnd))
                continue;
            if (!targetMonitorsByIndex.TryGetValue(entry.MonitorIndex, out var target) || target.IsEmpty)
                continue;

            bool nowIconic = Win32Native.IsIconic(entry.Hwnd);
            if (entry.IsIconic)
            {
                var normRect = WindowLayoutSnapshotMath.ComputeRestoredNormalRect(entry, target);
                var wp = new Win32Native.WINDOWPLACEMENT
                {
                    length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
                };
                bool hasWp = Win32Native.GetWindowPlacement(entry.Hwnd, ref wp);
                bool normDrifted = hasWp && WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(
                    new MonitorRect(
                        wp.rcNormalPosition.Left,
                        wp.rcNormalPosition.Top,
                        wp.rcNormalPosition.Right - wp.rcNormalPosition.Left,
                        wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top),
                    target,
                    parkedBounds);

                if (!nowIconic || (!onlyIfDrifted && normDrifted))
                {
                    if (hasWp)
                    {
                        wp.ptMaxPosition = new Win32Native.POINT { X = -1, Y = -1 };
                        wp.rcNormalPosition = ToWin32Rect(normRect);
                        wp.flags = (wp.flags | Win32Native.WPF_ASYNCWINDOWPLACEMENT) & ~Win32Native.WPF_RESTORETOMAXIMIZED;
                        if (entry.IsZoomed)
                            wp.flags |= Win32Native.WPF_RESTORETOMAXIMIZED;
                        wp.showCmd = (uint)Win32Native.SW_SHOWMINNOACTIVE;
                        Win32Native.SetWindowPlacement(entry.Hwnd, ref wp);
                    }
                    if (!nowIconic)
                    {
                        Win32Native.ShowWindowAsync(entry.Hwnd, Win32Native.SW_SHOWMINNOACTIVE);
                        string procMin = GetProcessNameSafe(entry.Hwnd);
                        AppLogger.Info("WindowLayout", $"Re-minimized '{procMin}' mon={entry.MonitorIndex} restoreMax={entry.IsZoomed} (un-minimized by topology switch)");
                    }
                    restoredCount++;
                }
                continue;
            }

            if (nowIconic)
            {
                if (onlyIfDrifted)
                    continue;

                var normRect = WindowLayoutSnapshotMath.ComputeRestoredNormalRect(entry, target);
                var wp = new Win32Native.WINDOWPLACEMENT
                {
                    length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
                };
                if (Win32Native.GetWindowPlacement(entry.Hwnd, ref wp))
                {
                    var curNorm = new MonitorRect(
                        wp.rcNormalPosition.Left,
                        wp.rcNormalPosition.Top,
                        wp.rcNormalPosition.Right - wp.rcNormalPosition.Left,
                        wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top);
                    if (WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(curNorm, target, parkedBounds))
                    {
                        wp.ptMaxPosition = new Win32Native.POINT { X = -1, Y = -1 };
                        wp.rcNormalPosition = ToWin32Rect(normRect);
                        wp.flags = (wp.flags | Win32Native.WPF_ASYNCWINDOWPLACEMENT) & ~Win32Native.WPF_RESTORETOMAXIMIZED;
                        if (entry.IsZoomed)
                            wp.flags |= Win32Native.WPF_RESTORETOMAXIMIZED;
                        wp.showCmd = (uint)Win32Native.SW_SHOWMINNOACTIVE;
                        if (Win32Native.SetWindowPlacement(entry.Hwnd, ref wp))
                            restoredCount++;
                    }
                }
                continue;
            }

            if (!Win32Native.GetWindowRect(entry.Hwnd, out var wr))
                continue;
            var curRect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);

            bool drifted = WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(curRect, target, parkedBounds);
            bool nowZoomed = Win32Native.IsZoomed(entry.Hwnd);

            if (!drifted)
            {
                if (entry.IsZoomed && !nowZoomed)
                {
                    string procNameRe = GetProcessNameSafe(entry.Hwnd);
                    Win32Native.ShowWindowAsync(entry.Hwnd, Win32Native.SW_SHOWMAXIMIZED);
                    AppLogger.Info("WindowLayout", $"Re-maximized '{procNameRe}' mon={entry.MonitorIndex} at {curRect.Left},{curRect.Top}");
                    restoredCount++;
                }
                continue;
            }

            string procName = GetProcessNameSafe(entry.Hwnd);

            if (entry.IsZoomed)
            {
                MarkRestoreInFlight(1400);
                _ = RestoreZoomedWindowVerifiedAsync(entry.Hwnd, procName, entry, target, parkedBounds, curRect);
                restoredCount++;
            }
            else
            {
                var restoredRect = WindowLayoutSnapshotMath.ComputeRestoredNormalRect(entry, target);
                if (nowZoomed)
                {
                    MarkRestoreInFlight(900);
                    _ = RestoreNormalFromZoomedVerifiedAsync(entry.Hwnd, procName, entry, restoredRect, target, parkedBounds, curRect);
                    restoredCount++;
                }
                else if (Win32Native.SetWindowPos(
                             entry.Hwnd,
                             IntPtr.Zero,
                             restoredRect.Left,
                             restoredRect.Top,
                             restoredRect.Width,
                             restoredRect.Height,
                             Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS))
                {
                    AppLogger.Info("WindowLayout", $"Restored(async) '{procName}' mon={entry.MonitorIndex} zoomed=False {curRect.Left},{curRect.Top} -> {restoredRect.Left},{restoredRect.Top} (target={target.Left},{target.Top})");
                    restoredCount++;
                }
            }
        }

        if (restoredCount > 0)
            AppLogger.Info("WindowLayout", $"Restored {restoredCount}/{snapshot.Count} window(s) (onlyIfDrifted={onlyIfDrifted})");

        return restoredCount;
    }

    private static async Task RestoreZoomedWindowVerifiedAsync(
        IntPtr hwnd,
        string procName,
        CapturedWindowLayout entry,
        MonitorRect target,
        IReadOnlyList<MonitorRect> parkedBounds,
        MonitorRect startRect)
    {
        try
        {
            var interiorRect = WindowLayoutSnapshotMath.ComputeMaximizedInteriorRect(entry, target);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!Win32Native.IsWindow(hwnd) || Win32Native.IsIconic(hwnd))
                    return;

                var wp = new Win32Native.WINDOWPLACEMENT
                {
                    length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
                };
                if (Win32Native.GetWindowPlacement(hwnd, ref wp))
                {
                    wp.ptMaxPosition = new Win32Native.POINT { X = -1, Y = -1 };
                    wp.rcNormalPosition = ToWin32Rect(interiorRect);
                    wp.flags = (wp.flags | Win32Native.WPF_ASYNCWINDOWPLACEMENT) & ~Win32Native.WPF_RESTORETOMAXIMIZED;
                    wp.showCmd = (uint)Win32Native.SW_SHOWNORMAL;
                    Win32Native.SetWindowPlacement(hwnd, ref wp);
                }

                for (int elapsed = 0; elapsed < 350 && Win32Native.IsWindow(hwnd) && Win32Native.IsZoomed(hwnd); elapsed += 25)
                    await Task.Delay(25).ConfigureAwait(false);

                if (!Win32Native.IsWindow(hwnd) || Win32Native.IsIconic(hwnd))
                    return;

                uint moveFlags = Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE;
                if (attempt == 0 || Win32Native.IsHungAppWindow(hwnd))
                    moveFlags |= Win32Native.SWP_ASYNCWINDOWPOS;

                Win32Native.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    interiorRect.Left,
                    interiorRect.Top,
                    interiorRect.Width,
                    interiorRect.Height,
                    moveFlags);

                bool reissuedMidpoint = false;
                for (int elapsed = 0; elapsed < 350 && Win32Native.IsWindow(hwnd); elapsed += 25)
                {
                    await Task.Delay(25).ConfigureAwait(false);
                    if (Win32Native.GetWindowRect(hwnd, out var curWr))
                    {
                        var r = new MonitorRect(curWr.Left, curWr.Top, curWr.Width, curWr.Height);
                        if (!WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(r, target, parkedBounds))
                            break;
                    }
                    if (!reissuedMidpoint && elapsed >= 150)
                    {
                        reissuedMidpoint = true;
                        Win32Native.SetWindowPos(
                            hwnd,
                            IntPtr.Zero,
                            interiorRect.Left,
                            interiorRect.Top,
                            interiorRect.Width,
                            interiorRect.Height,
                            moveFlags);
                    }
                }

                await Task.Delay(60).ConfigureAwait(false);
                if (!Win32Native.IsWindow(hwnd) || Win32Native.IsIconic(hwnd))
                    return;

                Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWMAXIMIZED);

                for (int elapsed = 0; elapsed < 350 && Win32Native.IsWindow(hwnd) && !Win32Native.IsZoomed(hwnd); elapsed += 25)
                    await Task.Delay(25).ConfigureAwait(false);

                await Task.Delay(40).ConfigureAwait(false);

                if (!Win32Native.IsWindow(hwnd))
                    return;

                Win32Native.GetWindowRect(hwnd, out var finalWr);
                var finalRect = new MonitorRect(finalWr.Left, finalWr.Top, finalWr.Width, finalWr.Height);
                bool finalZoomed = Win32Native.IsZoomed(hwnd);
                bool finalIconic = Win32Native.IsIconic(hwnd);
                bool finalOnTarget = !WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(finalRect, target, parkedBounds);

                if (finalOnTarget && finalZoomed && !finalIconic)
                {
                    AppLogger.Info("WindowLayout", $"Restored(verified) '{procName}' mon={entry.MonitorIndex} zoomed=True {startRect.Left},{startRect.Top} -> {finalRect.Left},{finalRect.Top} {finalRect.Width}x{finalRect.Height} (target={target.Left},{target.Top})");
                    return;
                }

                if (attempt == 0)
                {
                    MarkRestoreInFlight(1400);
                    await Task.Delay(150).ConfigureAwait(false);
                }
                else
                {
                    if (!finalOnTarget)
                    {
                        var fixWp = new Win32Native.WINDOWPLACEMENT
                        {
                            length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
                        };
                        if (Win32Native.GetWindowPlacement(hwnd, ref fixWp))
                        {
                            fixWp.ptMaxPosition = new Win32Native.POINT { X = -1, Y = -1 };
                            fixWp.rcNormalPosition = ToWin32Rect(interiorRect);
                            fixWp.flags = (fixWp.flags | Win32Native.WPF_ASYNCWINDOWPLACEMENT | Win32Native.WPF_RESTORETOMAXIMIZED);
                            fixWp.showCmd = (uint)Win32Native.SW_SHOWMAXIMIZED;
                            Win32Native.SetWindowPlacement(hwnd, ref fixWp);
                        }
                    }
                    AppLogger.Warn("WindowLayout", $"Restore(zoomed) '{procName}' mon={entry.MonitorIndex} finished incomplete onTarget={finalOnTarget} zoomed={finalZoomed} iconic={finalIconic} final={finalRect.Left},{finalRect.Top} {finalRect.Width}x{finalRect.Height} (target={target.Left},{target.Top})");
                }
            }
        }
        catch { }
    }

    private static async Task RestoreNormalFromZoomedVerifiedAsync(
        IntPtr hwnd,
        string procName,
        CapturedWindowLayout entry,
        MonitorRect restoredRect,
        MonitorRect target,
        IReadOnlyList<MonitorRect> parkedBounds,
        MonitorRect startRect)
    {
        try
        {
            if (!Win32Native.IsWindow(hwnd) || Win32Native.IsIconic(hwnd))
                return;

            Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_RESTORE);
            for (int elapsed = 0; elapsed < 350 && Win32Native.IsWindow(hwnd) && Win32Native.IsZoomed(hwnd); elapsed += 25)
                await Task.Delay(25).ConfigureAwait(false);

            if (!Win32Native.IsWindow(hwnd) || Win32Native.IsIconic(hwnd))
                return;

            Win32Native.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                restoredRect.Left,
                restoredRect.Top,
                restoredRect.Width,
                restoredRect.Height,
                Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);

            bool reissuedMidpoint = false;
            for (int elapsed = 0; elapsed < 350 && Win32Native.IsWindow(hwnd); elapsed += 25)
            {
                await Task.Delay(25).ConfigureAwait(false);
                if (Win32Native.GetWindowRect(hwnd, out var curWr))
                {
                    var r = new MonitorRect(curWr.Left, curWr.Top, curWr.Width, curWr.Height);
                    if (!WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(r, target, parkedBounds))
                        break;
                }
                if (!reissuedMidpoint && elapsed >= 150)
                {
                    reissuedMidpoint = true;
                    Win32Native.SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        restoredRect.Left,
                        restoredRect.Top,
                        restoredRect.Width,
                        restoredRect.Height,
                        Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
                }
            }

            await Task.Delay(60).ConfigureAwait(false);
            if (Win32Native.IsWindow(hwnd) && Win32Native.GetWindowRect(hwnd, out var finalWr))
            {
                AppLogger.Info("WindowLayout", $"Restored(verified) '{procName}' mon={entry.MonitorIndex} zoomed=False {startRect.Left},{startRect.Top} -> {finalWr.Left},{finalWr.Top} {finalWr.Width}x{finalWr.Height} (target={target.Left},{target.Top})");
            }
        }
        catch { }
    }
}
