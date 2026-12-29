using System.Diagnostics;

namespace GhostDisplay.Core.Services;

public sealed class WatchdogLauncher : IDisposable
{
    private readonly SettingsStore _store;
    private EventWaitHandle? _cleanExitEvent;
    private EventWaitHandle? _heartbeatEvent;
    private System.Threading.Timer? _heartbeatTimer;
    private Func<bool>? _healthCheck;
    private Process? _watchdogProcess;

    public WatchdogLauncher(SettingsStore store)
    {
        _store = store;
    }

    public static string CleanEventNameForPid(int pid) => $@"Local\GhostDisplay_CleanExit_{pid}";
    public static string HeartbeatEventNameForPid(int pid) => $@"Local\GhostDisplay_Heartbeat_{pid}";

    public void SetHealthCheck(Func<bool>? healthCheck) => _healthCheck = healthCheck;

    public void StartForActiveSession()
    {
        try
        {
            if (_watchdogProcess is { HasExited: false }) return;

            int pid = Environment.ProcessId;
            _cleanExitEvent?.Dispose();
            _cleanExitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, CleanEventNameForPid(pid));

            _heartbeatEvent?.Dispose();
            _heartbeatEvent = new EventWaitHandle(true, EventResetMode.AutoReset, HeartbeatEventNameForPid(pid));
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = new System.Threading.Timer(_ => PulseHeartbeat(), null, 1000, 1000);

            string exeDir = AppContext.BaseDirectory;
            string watchdogExe = Path.Combine(exeDir, "GhostDisplay.Watchdog.exe");
            if (!File.Exists(watchdogExe)) return;

            var psi = new ProcessStartInfo
            {
                FileName = watchdogExe,
                Arguments = $"{pid} \"{_store.RestoreStatePath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = exeDir
            };
            _watchdogProcess = Process.Start(psi);
        }
        catch
        {
            // Non-fatal: main app still protects via startup recovery and AppDomain unhandled handler
        }
    }

    private void PulseHeartbeat()
    {
        bool healthy = true;
        try
        {
            var check = _healthCheck;
            if (check != null)
                healthy = check();
        }
        catch
        {
            healthy = false;
        }

        if (healthy)
        {
            try { _heartbeatEvent?.Set(); } catch { }
        }
    }

    public void SignalCleanRevert()
    {
        try
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            _cleanExitEvent?.Set();
            if (_watchdogProcess is { HasExited: false })
            {
                _watchdogProcess.WaitForExit(1000);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
        finally
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            _watchdogProcess?.Dispose();
            _watchdogProcess = null;
            _heartbeatEvent?.Dispose();
            _heartbeatEvent = null;
            _cleanExitEvent?.Dispose();
            _cleanExitEvent = null;
        }
    }

    public void Dispose() => SignalCleanRevert();
}
