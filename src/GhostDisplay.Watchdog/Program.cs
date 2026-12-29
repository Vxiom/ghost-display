using System.Diagnostics;
using GhostDisplay.Core.Native;
using GhostDisplay.Core.Services;

namespace GhostDisplay.Watchdog;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && string.Equals(args[0], "--lock-service", StringComparison.OrdinalIgnoreCase))
        {
            SecureDesktopMirrorService.RunService();
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--winlogon-mirror", StringComparison.OrdinalIgnoreCase))
        {
            SecureDesktopMirrorService.RunWinlogonMirror(args[1]);
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--recover", StringComparison.OrdinalIgnoreCase))
        {
            string path = args[1];
            RecoverIfNeeded(path, "Manual/startup recovery");
            return 0;
        }

        if (args.Length < 2 || !int.TryParse(args[0], out int parentPid))
            return 1;

        string restoreStatePath = args[1];
        string eventName = WatchdogLauncher.CleanEventNameForPid(parentPid);

        EventWaitHandle? cleanEvent = null;
        try
        {
            cleanEvent = EventWaitHandle.OpenExisting(eventName);
        }
        catch
        {
            cleanEvent = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        }

        Process? parent = null;
        try
        {
            parent = Process.GetProcessById(parentPid);
        }
        catch
        {
            // Parent already dead before watchdog attached
            if (!cleanEvent.WaitOne(0))
                RecoverIfNeeded(restoreStatePath, $"Parent PID {parentPid} exited before watchdog attached");
            cleanEvent.Dispose();
            return 0;
        }

        EventWaitHandle.TryOpenExisting(WatchdogLauncher.HeartbeatEventNameForPid(parentPid), out EventWaitHandle? heartbeatEvent);

        using (cleanEvent)
        using (heartbeatEvent)
        using (parent)
        {
            TrimOwnWorkingSetQuiet();
            long prevTick = Environment.TickCount64;
            long missedHeartbeatMs = 0;
            int loopTicks = 0;

            while (true)
            {
                if (cleanEvent.WaitOne(250))
                    return 0;

                if (++loopTicks % 240 == 0)
                    TrimOwnWorkingSetQuiet();

                if (parent.HasExited)
                    break;

                if (heartbeatEvent != null)
                {
                    long nowTick = Environment.TickCount64;
                    long dt = Math.Max(0, nowTick - prevTick);
                    prevTick = nowTick;

                    if (heartbeatEvent.WaitOne(0) ||
                        dt > 3000 ||
                        !Win32Native.IsUserInputDesktopAccessible())
                    {
                        missedHeartbeatMs = 0;
                    }
                    else
                    {
                        missedHeartbeatMs += dt;
                        if (missedHeartbeatMs >= 12_000)
                        {
                            RecoverIfNeeded(restoreStatePath, $"Parent PID {parentPid} unresponsive for {missedHeartbeatMs}ms (heartbeat deadman)");
                            missedHeartbeatMs = 0;
                        }
                    }
                }
            }

            if (cleanEvent.WaitOne(0))
                return 0;

            RecoverIfNeeded(restoreStatePath, $"Parent PID {parentPid} terminated unexpectedly");
        }

        return 0;
    }

    private static void RecoverIfNeeded(string restoreStatePath, string reason)
    {
        try
        {
            GhostCryoService.ThawAllFromCrashJournal();
            HybridCpuCoreService.RestorePowerPolicyIfModified();

            string? folder = Path.GetDirectoryName(restoreStatePath);
            var store = new SettingsStore(folder);
            var snapshot = store.LoadRestoreSnapshot(restoreStatePath);
            if (snapshot is not { GhostModeActive: true })
                return;

            var topology = new DisplayTopologyService(store);
            bool ok = topology.RestorePhysicalPrimary(snapshot, detachVdd: true, out string err);
            TaskbarContinuityService.Restore(snapshot);
            int restoredTrays = ParkedTaskbarSuppressor.RestoreAllSecondaryTaskbars();
            LockScreenPolicyService.RestoreIfModified();

            string logLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {reason} | RestoreOk={ok} | RestoredTrays={restoredTrays} | Err={err}{Environment.NewLine}";
            File.AppendAllText(store.WatchdogLogPath, logLine);
        }
        catch (Exception ex)
        {
            try
            {
                string logDir = Path.GetDirectoryName(restoreStatePath) ?? AppContext.BaseDirectory;
                File.AppendAllText(
                    Path.Combine(logDir, "watchdog.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Watchdog exception: {ex.Message}{Environment.NewLine}");
            }
            catch { }
        }
    }

    private static void TrimOwnWorkingSetQuiet()
    {
        try
        {
            using var cur = Process.GetCurrentProcess();
            Win32Native.SetProcessWorkingSetSizeEx(cur.Handle, new IntPtr(-1), new IntPtr(-1), 0u);
        }
        catch { }
    }
}
