using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed record LockMirrorChannelSpec(
    string VddDeviceName,
    MonitorRect VddBounds,
    MonitorRect PhysicalBounds,
    int PhysicalRefreshHz,
    int VirtualRefreshHz);

public sealed record LockMirrorState(
    int GhostPid,
    int SessionId,
    List<LockMirrorChannelSpec> Channels,
    bool PreferDxgi = false,
    bool SkipLockCurtain = true);

public static class SecureDesktopMirrorService
{
    public const string ServiceName = "GhostDisplayLockMirror";
    private const string ServiceDisplayName = "Ghost Display Lock Screen Mirror";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly object LogSync = new();

    private static Win32Native.ServiceMainProc? _serviceMainDelegate;
    private static Win32Native.ServiceHandlerExProc? _handlerDelegate;
    private static IntPtr _statusHandle;
    private static readonly ManualResetEventSlim ServiceStopEvent = new(false);
    private static readonly AutoResetEvent SessionChangeWake = new(false);

    public static string CommonFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GhostDisplay");

    public static string StateFilePath => Path.Combine(CommonFolder, "lock_mirror_state.json");
    private static string ServiceLogPath => Path.Combine(CommonFolder, "lock_mirror.log");
    private static string ServiceBinFolder => Path.Combine(CommonFolder, "service");
    private static string ShadowWatchdogExePath => Path.Combine(ServiceBinFolder, "GhostDisplay.Watchdog.exe");

    private static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(CommonFolder);
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}{Environment.NewLine}";
            lock (LogSync)
            {
                File.AppendAllText(ServiceLogPath, line);
            }
        }
        catch { }
    }

    public static bool IsServiceRunning()
    {
        try
        {
            var (exit, output) = RunSc("query \"" + ServiceName + "\"");
            return exit == 0 && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static List<string> CollectServiceRuntimeFiles(string srcDir)
    {
        var files = new List<string>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                if (LockMirrorDesktopMath.IsServiceRuntimeFile(name))
                    files.Add(file);
            }
        }
        catch { }
        return files;
    }

    private static (bool Ready, bool Updated) SyncServiceBinaries(string srcDir)
    {
        try
        {
            Directory.CreateDirectory(ServiceBinFolder);
            var runtimeFiles = CollectServiceRuntimeFiles(srcDir);
            bool anyDifferent = !File.Exists(ShadowWatchdogExePath);
            if (!anyDifferent)
            {
                foreach (string src in runtimeFiles)
                {
                    string dst = Path.Combine(ServiceBinFolder, Path.GetFileName(src));
                    var srcInfo = new FileInfo(src);
                    var dstInfo = new FileInfo(dst);
                    if (!dstInfo.Exists ||
                        dstInfo.Length != srcInfo.Length ||
                        Math.Abs((dstInfo.LastWriteTimeUtc - srcInfo.LastWriteTimeUtc).TotalSeconds) > 1.0)
                    {
                        anyDifferent = true;
                        break;
                    }
                }
            }

            if (!anyDifferent)
                return (true, false);

            if (IsServiceRunning())
            {
                RunSc($"stop \"{ServiceName}\"");
                for (int i = 0; i < 20 && IsServiceRunning(); i++)
                    Thread.Sleep(150);
            }

            WaitForShadowWatchdogExit(3000);

            foreach (string src in runtimeFiles)
            {
                string dst = Path.Combine(ServiceBinFolder, Path.GetFileName(src));
                CopyFileWithRetry(src, dst, maxAttempts: 5);
            }

            bool ready = File.Exists(ShadowWatchdogExePath);
            return (ready, ready);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LockMirror", $"SyncServiceBinaries failed: {ex.Message}");
            return (false, false);
        }
    }

    private static void WaitForShadowWatchdogExit(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        string normFolder = ServiceBinFolder.TrimEnd('\\');
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            bool anyRunning = false;
            try
            {
                foreach (var proc in Process.GetProcessesByName("GhostDisplay.Watchdog"))
                {
                    using (proc)
                    {
                        try
                        {
                            string? path = proc.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(path) &&
                                path.StartsWith(normFolder, StringComparison.OrdinalIgnoreCase) &&
                                !proc.HasExited)
                            {
                                anyRunning = true;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            if (!anyRunning)
                return;

            Thread.Sleep(150);
        }
    }

    private static void CopyFileWithRetry(string src, string dst, int maxAttempts)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(src, dst, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(120);
            }
        }
    }

    public static bool EnsureServiceInstalledAndRunning(string watchdogExePath)
    {
        if (string.IsNullOrWhiteSpace(watchdogExePath) || !File.Exists(watchdogExePath))
            return false;

        try
        {
            EnsureCommonFolderWritable();
            string srcDir = Path.GetDirectoryName(watchdogExePath) ?? AppContext.BaseDirectory;
            var (shadowReady, updated) = SyncServiceBinaries(srcDir);
            string effectiveExe = shadowReady ? ShadowWatchdogExePath : watchdogExePath;
            string binArg = $"\\\"{effectiveExe}\\\" --lock-service";
            var (qcExit, qcOut) = RunSc($"qc \"{ServiceName}\"");
            if (qcExit != 0)
            {
                var (createExit, createOut) = RunSc(
                    $"create \"{ServiceName}\" binPath= \"{binArg}\" start= auto obj= LocalSystem DisplayName= \"{ServiceDisplayName}\"");
                if (createExit != 0)
                {
                    AppLogger.Warn("LockMirror", $"sc create failed ({createExit}): {createOut.Trim()}");
                    return false;
                }
                RunSc($"description \"{ServiceName}\" \"Keeps Ghost Display mirroring active cleanly on the Windows lock screen and UAC prompts.\"");
            }
            else if (!qcOut.Contains(effectiveExe, StringComparison.OrdinalIgnoreCase))
            {
                var (cfgExit, cfgOut) = RunSc(
                    $"config \"{ServiceName}\" binPath= \"{binArg}\" start= auto obj= LocalSystem");
                if (cfgExit != 0)
                    AppLogger.Warn("LockMirror", $"sc config failed ({cfgExit}): {cfgOut.Trim()}");
                else if (IsServiceRunning())
                {
                    RunSc($"stop \"{ServiceName}\"");
                    for (int i = 0; i < 20 && IsServiceRunning(); i++)
                        Thread.Sleep(150);
                }
            }
            else if (updated && IsServiceRunning())
            {
                RunSc($"stop \"{ServiceName}\"");
                for (int i = 0; i < 20 && IsServiceRunning(); i++)
                    Thread.Sleep(150);
            }

            if (IsServiceRunning())
                return true;

            var (startExit, startOut) = RunSc($"start \"{ServiceName}\"");
            if (startExit != 0 && !startOut.Contains("1056", StringComparison.Ordinal))
            {
                AppLogger.Warn("LockMirror", $"sc start failed ({startExit}): {startOut.Trim()}");
                return false;
            }

            for (int i = 0; i < 15; i++)
            {
                if (IsServiceRunning())
                    return true;
                Thread.Sleep(150);
            }

            return IsServiceRunning();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LockMirror", $"EnsureServiceInstalledAndRunning failed: {ex.Message}");
            return false;
        }
    }

    public static bool PublishActiveState(
        int sessionId,
        IReadOnlyList<LockMirrorChannelSpec> channels,
        bool preferDxgi = false,
        bool skipLockCurtain = true)
    {
        if (channels == null || channels.Count == 0)
            return false;

        try
        {
            Directory.CreateDirectory(CommonFolder);
            var state = new LockMirrorState(
                Environment.ProcessId,
                sessionId > 0 ? sessionId : Process.GetCurrentProcess().SessionId,
                channels.ToList(),
                preferDxgi,
                skipLockCurtain);

            string tmp = StateFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts));
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tmp, StateFilePath, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 4)
                {
                    Thread.Sleep(35);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LockMirror", $"PublishActiveState failed: {ex.Message}");
            return false;
        }
    }

    public static void ClearActiveState()
    {
        try
        {
            if (File.Exists(StateFilePath))
                File.Delete(StateFilePath);
        }
        catch { }
    }

    public static void RunService()
    {
        Log("Service starting dispatcher");
        _serviceMainDelegate = ServiceMain;
        var table = new Win32Native.SERVICE_TABLE_ENTRYW[]
        {
            new()
            {
                lpServiceName = ServiceName,
                lpServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMainDelegate)
            },
            new() { lpServiceName = null, lpServiceProc = IntPtr.Zero }
        };

        if (!Win32Native.StartServiceCtrlDispatcherW(table))
        {
            Log($"StartServiceCtrlDispatcherW failed err={Marshal.GetLastWin32Error()}");
        }
    }

    private static void ServiceMain(uint dwNumServicesArgs, IntPtr lpServiceArgVectors)
    {
        _handlerDelegate = ServiceControlHandler;
        _statusHandle = Win32Native.RegisterServiceCtrlHandlerExW(ServiceName, _handlerDelegate, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            Log($"RegisterServiceCtrlHandlerExW failed err={Marshal.GetLastWin32Error()}");
            return;
        }

        SetStatus(Win32Native.SERVICE_START_PENDING, waitHint: 3000);
        ServiceStopEvent.Reset();

        Win32Native.TryEnablePrivilege("SeAssignPrimaryTokenPrivilege");
        Win32Native.TryEnablePrivilege("SeIncreaseQuotaPrivilege");
        Win32Native.TryEnablePrivilege("SeTcbPrivilege");

        SetStatus(
            Win32Native.SERVICE_RUNNING,
            controlsAccepted: Win32Native.SERVICE_ACCEPT_STOP | Win32Native.SERVICE_ACCEPT_SHUTDOWN | Win32Native.SERVICE_ACCEPT_SESSIONCHANGE);
        Log("Service RUNNING");
        TrimOwnWorkingSetQuiet();
        int idleTrimCounter = 0;

        Process? helperProc = null;
        int helperSessionId = -1;
        int helperGhostPid = -1;
        bool lockCurtainEnabledByService = false;

        try
        {
            string? watchdogExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(watchdogExe) || !File.Exists(watchdogExe))
                watchdogExe = Path.Combine(AppContext.BaseDirectory, "GhostDisplay.Watchdog.exe");

            while (!ServiceStopEvent.IsSet)
            {
                var state = TryReadValidState(StateFilePath);
                if (state != null)
                {
                    if (state.SkipLockCurtain && !lockCurtainEnabledByService)
                    {
                        if (LockScreenPolicyService.EnableSkipLockCurtain())
                            lockCurtainEnabledByService = true;
                    }
                    else if (!state.SkipLockCurtain && lockCurtainEnabledByService)
                    {
                        LockScreenPolicyService.RestoreIfModified();
                        lockCurtainEnabledByService = false;
                    }

                    uint consoleSid = Win32Native.WTSGetActiveConsoleSessionId();
                    int targetSid = state.SessionId > 0
                        ? state.SessionId
                        : (consoleSid != 0xFFFFFFFFu ? (int)consoleSid : -1);

                    bool sessionMatches = targetSid > 0 && (consoleSid == 0xFFFFFFFFu || consoleSid == (uint)targetSid);
                    bool helperAlive = helperProc is { HasExited: false };

                    if (sessionMatches &&
                        (!helperAlive || helperSessionId != targetSid || helperGhostPid != state.GhostPid))
                    {
                        KillProcessSafely(ref helperProc);
                        helperProc = SpawnWinlogonHelper(watchdogExe, targetSid, StateFilePath);
                        helperSessionId = targetSid;
                        helperGhostPid = state.GhostPid;
                    }
                    else if (!sessionMatches && helperAlive)
                    {
                        KillProcessSafely(ref helperProc);
                        helperSessionId = -1;
                        helperGhostPid = -1;
                    }
                }
                else
                {
                    if (lockCurtainEnabledByService)
                    {
                        LockScreenPolicyService.RestoreIfModified();
                        lockCurtainEnabledByService = false;
                    }
                    else
                    {
                        LockScreenPolicyService.RestoreIfModified();
                    }

                    if (helperProc != null)
                    {
                        KillProcessSafely(ref helperProc);
                        helperSessionId = -1;
                        helperGhostPid = -1;
                    }
                }

                if (++idleTrimCounter % 240 == 0)
                    TrimOwnWorkingSetQuiet();

                WaitHandle.WaitAny(new WaitHandle[] { ServiceStopEvent.WaitHandle, SessionChangeWake }, 250);
            }
        }
        catch (Exception ex)
        {
            Log($"Service loop exception: {ex.Message}");
        }
        finally
        {
            KillProcessSafely(ref helperProc);
            LockScreenPolicyService.RestoreIfModified();
            SetStatus(Win32Native.SERVICE_STOPPED);
            Log("Service STOPPED");
        }
    }

    private static uint ServiceControlHandler(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext)
    {
        switch (dwControl)
        {
            case Win32Native.SERVICE_CONTROL_STOP:
            case Win32Native.SERVICE_CONTROL_SHUTDOWN:
                SetStatus(Win32Native.SERVICE_STOP_PENDING, waitHint: 3000);
                ServiceStopEvent.Set();
                return 0;

            case Win32Native.SERVICE_CONTROL_SESSIONCHANGE:
                if (dwEventType == Win32Native.WTS_SESSION_LOCK ||
                    dwEventType == Win32Native.WTS_SESSION_UNLOCK ||
                    dwEventType == Win32Native.WTS_CONSOLE_CONNECT ||
                    dwEventType == Win32Native.WTS_CONSOLE_DISCONNECT)
                {
                    try { SessionChangeWake.Set(); } catch { }
                }
                return 0;

            case Win32Native.SERVICE_CONTROL_INTERROGATE:
                return 0;

            default:
                return 0;
        }
    }

    private static void SetStatus(uint state, uint controlsAccepted = 0, uint waitHint = 0)
    {
        if (_statusHandle == IntPtr.Zero) return;
        var s = new Win32Native.SERVICE_STATUS
        {
            dwServiceType = Win32Native.SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = controlsAccepted,
            dwWin32ExitCode = 0,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = 0,
            dwWaitHint = waitHint
        };
        Win32Native.SetServiceStatus(_statusHandle, ref s);
    }

    private static Process? SpawnWinlogonHelper(string watchdogExe, int sessionId, string statePath)
    {
        IntPtr curToken = IntPtr.Zero;
        IntPtr dupToken = IntPtr.Zero;
        var pi = new Win32Native.PROCESS_INFORMATION();
        try
        {
            if (!Win32Native.OpenProcessToken(
                    new IntPtr(-1),
                    Win32Native.TOKEN_DUPLICATE | Win32Native.TOKEN_ASSIGN_PRIMARY | Win32Native.TOKEN_QUERY |
                    Win32Native.TOKEN_ADJUST_DEFAULT | Win32Native.TOKEN_ADJUST_SESSIONID,
                    out curToken))
            {
                Log($"OpenProcessToken failed err={Marshal.GetLastWin32Error()}");
                return null;
            }

            if (!Win32Native.DuplicateTokenEx(
                    curToken,
                    Win32Native.TOKEN_ALL_ACCESS,
                    IntPtr.Zero,
                    Win32Native.SecurityImpersonationLevel,
                    Win32Native.TokenTypePrimary,
                    out dupToken))
            {
                Log($"DuplicateTokenEx failed err={Marshal.GetLastWin32Error()}");
                return null;
            }

            uint sid = (uint)sessionId;
            if (!Win32Native.SetTokenInformation(dupToken, Win32Native.TokenSessionId, ref sid, sizeof(uint)))
            {
                Log($"SetTokenInformation(SessionId={sid}) failed err={Marshal.GetLastWin32Error()}");
                return null;
            }

            var si = new Win32Native.STARTUPINFOW
            {
                cb = (uint)Marshal.SizeOf<Win32Native.STARTUPINFOW>(),
                lpDesktop = @"winsta0\winlogon",
                dwFlags = Win32Native.STARTF_USESHOWWINDOW,
                wShowWindow = Win32Native.SW_HIDE_STARTINFO
            };

            string cmdLine = $"\"{watchdogExe}\" --winlogon-mirror \"{statePath}\"";
            string workDir = Path.GetDirectoryName(watchdogExe) ?? CommonFolder;

            if (!Win32Native.CreateProcessAsUserW(
                    dupToken,
                    watchdogExe,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: false,
                    Win32Native.CREATE_NO_WINDOW | Win32Native.NORMAL_PRIORITY_CLASS,
                    IntPtr.Zero,
                    workDir,
                    ref si,
                    out pi))
            {
                Log($"CreateProcessAsUserW failed err={Marshal.GetLastWin32Error()}");
                return null;
            }

            Log($"Spawned winlogon helper pid={pi.dwProcessId} session={sessionId}");
            try { return Process.GetProcessById((int)pi.dwProcessId); }
            catch { return null; }
        }
        catch (Exception ex)
        {
            Log($"SpawnWinlogonHelper exception: {ex.Message}");
            return null;
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) Win32Native.CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) Win32Native.CloseHandle(pi.hProcess);
            if (dupToken != IntPtr.Zero) Win32Native.CloseHandle(dupToken);
            if (curToken != IntPtr.Zero) Win32Native.CloseHandle(curToken);
        }
    }

    public static void RunWinlogonMirror(string statePath)
    {
        try
        {
            Win32Native.SetProcessDpiAwarenessContext(Win32Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        }
        catch { }

        Log($"Winlogon mirror worker started pid={Environment.ProcessId} state='{statePath}'");
        Win32Native.PinCurrentThreadToPcoresAndMmcss("DisplayPostProcessing", out IntPtr _);
        TrimOwnWorkingSetQuiet();
        int winlogonTrimCounter = 0;

        using var activeMirror = new WinlogonActiveMirrorSession();
        long lastStateCheckMs = 0;
        var cachedState = TryReadValidState(statePath);
        if (cachedState == null)
        {
            Log("Winlogon mirror exiting: initial state missing or owner exited");
            return;
        }

        string lastDeskName = "";
        int consecutiveExplicitNonWinlogon = 0;
        long emptyDeskSinceMs = 0;
        int consecutiveStartFailures = 0;
        long nextStartAttemptMs = 0;

        while (true)
        {
            long nowMs = Environment.TickCount64;
            if (nowMs - lastStateCheckMs >= 500)
            {
                lastStateCheckMs = nowMs;
                cachedState = TryReadValidState(statePath);
                if (cachedState == null)
                {
                    activeMirror.Stop();
                    Log("Winlogon mirror exiting: state cleared or GhostDisplay exited");
                    return;
                }
            }

            string deskName = Win32Native.GetActiveInputDesktopName();
            if (!string.Equals(deskName, lastDeskName, StringComparison.OrdinalIgnoreCase))
            {
                Log($"Desktop transition: '{lastDeskName}' -> '{deskName}'");
                lastDeskName = deskName;
            }

            bool isWinlogon = string.Equals(deskName, "Winlogon", StringComparison.OrdinalIgnoreCase);

            if (isWinlogon)
            {
                consecutiveExplicitNonWinlogon = 0;
                emptyDeskSinceMs = 0;

                if (!activeMirror.IsRunning && nowMs >= nextStartAttemptMs)
                {
                    uint activeConsole = Win32Native.WTSGetActiveConsoleSessionId();
                    bool consoleOwnsSession =
                        activeConsole == 0xFFFFFFFFu ||
                        cachedState.SessionId <= 0 ||
                        activeConsole == (uint)cachedState.SessionId;

                    if (consoleOwnsSession)
                    {
                        Thread.Sleep(50);
                        var freshState = TryReadValidState(statePath);
                        if (freshState == null)
                        {
                            Log("Winlogon mirror exiting before start: state vanished");
                            return;
                        }
                        cachedState = freshState;
                        string recheck = Win32Native.GetActiveInputDesktopName();
                        if (string.Equals(recheck, "Winlogon", StringComparison.OrdinalIgnoreCase))
                        {
                            activeMirror.Start(cachedState.Channels, cachedState.PreferDxgi);
                            if (activeMirror.IsRunning)
                            {
                                consecutiveStartFailures = 0;
                                nextStartAttemptMs = 0;
                            }
                            else
                            {
                                consecutiveStartFailures++;
                                int backoffMs = LockMirrorDesktopMath.ComputeStartFailureBackoffMs(consecutiveStartFailures);
                                nextStartAttemptMs = Environment.TickCount64 + backoffMs;
                            }
                        }
                    }
                    else
                    {
                        nextStartAttemptMs = nowMs + 1000;
                    }
                }
            }
            else if (activeMirror.IsRunning)
            {
                consecutiveStartFailures = 0;
                nextStartAttemptMs = 0;
                if (string.IsNullOrWhiteSpace(deskName))
                {
                    if (emptyDeskSinceMs == 0)
                        emptyDeskSinceMs = nowMs;
                }
                else
                {
                    emptyDeskSinceMs = 0;
                    consecutiveExplicitNonWinlogon++;
                }

                long emptyDurationMs = emptyDeskSinceMs > 0 ? nowMs - emptyDeskSinceMs : 0;
                if (LockMirrorDesktopMath.ShouldStopWinlogonMirror(deskName, consecutiveExplicitNonWinlogon, emptyDurationMs))
                {
                    Log($"Stopping Winlogon mirror: desk='{deskName}' polls={consecutiveExplicitNonWinlogon} emptyMs={emptyDurationMs}");
                    activeMirror.Stop();
                    consecutiveExplicitNonWinlogon = 0;
                    emptyDeskSinceMs = 0;
                }
            }
            else
            {
                consecutiveExplicitNonWinlogon = 0;
                emptyDeskSinceMs = 0;
                consecutiveStartFailures = 0;
                nextStartAttemptMs = 0;
            }

            if (!activeMirror.IsRunning && ++winlogonTrimCounter % 750 == 0)
                TrimOwnWorkingSetQuiet();

            Thread.Sleep(isWinlogon ? 60 : 80);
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

    private sealed class WinlogonActiveMirrorSession : IDisposable
    {
        private readonly object _sync = new();
        private readonly List<IMirrorChannel> _channels = new();
        private readonly List<MirrorViewportForm> _forms = new();
        private Thread? _uiThread;
        private ApplicationContext? _appCtx;
        private MirrorMouseRouter? _mouseRouter;
        private IReadOnlyList<LockMirrorChannelSpec> _lastSpecs = Array.Empty<LockMirrorChannelSpec>();
        private volatile bool _running;
        private int _dxgiSwitchInFlight;
        private long _lastInitErrorLogMs;
        private int _suppressedInitErrorCount;

        public bool IsRunning => _running;

        public void Start(IReadOnlyList<LockMirrorChannelSpec> specs, bool preferDxgi = false)
        {
            lock (_sync)
            {
                if (_running || specs.Count == 0)
                    return;

                _lastSpecs = specs.ToList();
                Interlocked.Exchange(ref _dxgiSwitchInFlight, 0);

                var created = new List<IMirrorChannel>(specs.Count);
                bool iddReady = false;
                try
                {
                    D3D11CursorRenderer.WarmUpShaders();
                    var requiredSizes = specs.Select(s => (s.VddBounds.Width, s.VddBounds.Height)).ToList();
                    if (!preferDxgi && IddSharedFeedRegistry.HasAnyFreshSlotForSpecs(requiredSizes, waitMs: 50))
                    {
                        try
                        {
                            foreach (var spec in specs)
                            {
                                var ch = new IddSharedMirrorChannel(
                                    spec.VddDeviceName,
                                    spec.VddBounds,
                                    spec.PhysicalBounds,
                                    spec.PhysicalRefreshHz,
                                    spec.VirtualRefreshHz);
                                ch.InitializeGraphics();
                                created.Add(ch);
                            }
                            iddReady = true;
                        }
                        catch (Exception iddEx)
                        {
                            Log($"Winlogon IDD init failed, falling back to DXGI: {iddEx.Message}");
                            foreach (var ch in created)
                            {
                                try { ch.Dispose(); } catch { }
                            }
                            created.Clear();
                        }
                    }

                    if (!iddReady)
                    {
                        foreach (var spec in specs)
                        {
                            var ch = new MirrorChannel(
                                spec.VddDeviceName,
                                spec.VddBounds,
                                spec.PhysicalBounds,
                                spec.PhysicalRefreshHz,
                                spec.VirtualRefreshHz);
                            ch.InitializeGraphics();
                            created.Add(ch);
                        }
                        Log($"Winlogon DXGI initialized channels={created.Count} (preferDxgi={preferDxgi})");
                    }
                }
                catch (Exception ex)
                {
                    long errNowMs = Environment.TickCount64;
                    if (_lastInitErrorLogMs == 0 || errNowMs - _lastInitErrorLogMs >= 5000)
                    {
                        string suffix = _suppressedInitErrorCount > 0
                            ? $" (+{_suppressedInitErrorCount} suppressed)"
                            : "";
                        Log($"Winlogon mirror InitializeGraphics failed: {ex.Message}{suffix}");
                        _lastInitErrorLogMs = errNowMs;
                        _suppressedInitErrorCount = 0;
                    }
                    else
                    {
                        _suppressedInitErrorCount++;
                    }
                    foreach (var ch in created)
                    {
                        try { ch.Dispose(); } catch { }
                    }
                    return;
                }

                _lastInitErrorLogMs = 0;
                _suppressedInitErrorCount = 0;
                _channels.Clear();
                _channels.AddRange(created);
                _running = true;

                var ready = new ManualResetEventSlim(false);
                string uiErr = "";

                _uiThread = new Thread(() =>
                {
                    try
                    {
                        _appCtx = new ApplicationContext();
                        foreach (var ch in _channels)
                        {
                            var form = new MirrorViewportForm(ch.PhysicalBounds);
                            form.EnsureHandleCreated();
                            ch.Form = form;
                            ch.FirstFramePresented += OnChannelFirstFramePresented;
                            if (ch is IddSharedMirrorChannel)
                                ch.FallbackRequested += OnIddChannelFallbackRequested;
                            _forms.Add(form);
                        }

                        for (int i = 0; i < _channels.Count; i++)
                            _channels[i].StartSwapchainAndRender(i);

                        ready.Set();
                        Application.Run(_appCtx);
                    }
                    catch (Exception ex)
                    {
                        uiErr = ex.Message;
                        ready.Set();
                    }
                    finally
                    {
                        foreach (var f in _forms)
                        {
                            try { if (!f.IsDisposed) f.Dispose(); } catch { }
                        }
                        _forms.Clear();
                        _appCtx?.Dispose();
                        _appCtx = null;
                    }
                })
                {
                    IsBackground = true,
                    Name = "GhostDisplay.WinlogonMirrorUI"
                };
                _uiThread.SetApartmentState(ApartmentState.STA);
                _uiThread.Start();
                ready.Wait(3000);

                if (!string.IsNullOrEmpty(uiErr))
                {
                    Log($"Winlogon mirror UI failed: {uiErr}");
                    Stop();
                    return;
                }

                if (iddReady)
                {
                    var swIdd = Stopwatch.StartNew();
                    while (_running && swIdd.ElapsedMilliseconds < 550)
                    {
                        if (_channels.All(c => c.HasPresentedValidFrame))
                            break;
                        if (_channels.Any(c => c.NeedsFallback))
                            break;
                        Thread.Sleep(20);
                    }

                    if (_running && (_channels.Any(c => !c.HasPresentedValidFrame || c.NeedsFallback)))
                    {
                        Log($"Winlogon IDD produced no frames within {swIdd.ElapsedMilliseconds}ms; switching to DXGI");
                        var retrySpecs = _lastSpecs;
                        Stop();
                        if (retrySpecs.Count > 0)
                            Start(retrySpecs, preferDxgi: true);
                        return;
                    }
                }
                else
                {
                    var dxgiSnapshot = _channels.ToArray();
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(1200).ConfigureAwait(false);
                        if (!_running) return;
                        int presented = dxgiSnapshot.Count(c => c.HasPresentedValidFrame);
                        Log($"Winlogon DXGI first-frame check: {presented}/{dxgiSnapshot.Length}");
                        if (presented == 0)
                        {
                            await Task.Delay(800).ConfigureAwait(false);
                            if (!_running) return;
                            int presentedLater = dxgiSnapshot.Count(c => c.HasPresentedValidFrame);
                            if (presentedLater == 0)
                                Log("Winlogon DXGI warning: 0 frames presented after 2000ms (forms kept hidden)");
                        }
                    });
                }

                try
                {
                    var interactiveBounds = _channels.Select(c => c.VddBounds).ToList();
                    var v2pPairs = _channels.Select(c => (Virtual: c.VddBounds, Physical: c.PhysicalBounds)).ToList();
                    _mouseRouter = new MirrorMouseRouter(interactiveBounds, v2pPairs);
                    _mouseRouter.Start();
                }
                catch { }

                _ = Task.Run(async () =>
                {
                    foreach (int delayMs in new[] { 150, 600 })
                    {
                        await Task.Delay(delayMs).ConfigureAwait(false);
                        if (!_running) break;
                        ReassertTopMost();
                    }
                });

                Log($"Winlogon mirror ENGAGED backend={(iddReady ? "IDD" : "DXGI")} channels={_channels.Count}");
            }
        }

        private void OnChannelFirstFramePresented(IMirrorChannel ch)
        {
            if (!_running) return;
            var form = ch.Form;
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;

            Log($"Winlogon first frame presented [{ch.BackendName}] {ch.VddDeviceName}");
            try
            {
                void Surface()
                {
                    if (!_running || form.IsDisposed) return;
                    form.SurfaceWithZOrder(IntPtr.Zero);
                }

                if (form.InvokeRequired)
                    form.BeginInvoke(Surface);
                else
                    Surface();
            }
            catch { }
        }

        private void OnIddChannelFallbackRequested(IMirrorChannel ch)
        {
            if (!_running || Interlocked.CompareExchange(ref _dxgiSwitchInFlight, 1, 0) != 0)
                return;

            _ = Task.Run(() =>
            {
                lock (_sync)
                {
                    if (!_running) return;
                    Log($"Winlogon IDD runtime fallback requested for {ch.VddDeviceName}; switching to DXGI");
                    var retrySpecs = _lastSpecs;
                    Stop();
                    if (retrySpecs.Count > 0)
                        Start(retrySpecs, preferDxgi: true);
                }
            });
        }

        private void ReassertTopMost()
        {
            foreach (var f in _forms.ToArray())
            {
                try
                {
                    if (!f.IsDisposed && f.IsHandleCreated && f.IsReadyToSurface)
                        f.BeginInvoke(() => f.EnforcePhysicalBoundsBelow(Win32Native.HWND_TOPMOST));
                }
                catch { }
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (!_running && _channels.Count == 0)
                    return;

                _running = false;
                try { _mouseRouter?.Dispose(); } catch { }
                _mouseRouter = null;

                foreach (var ch in _channels)
                {
                    ch.FirstFramePresented -= OnChannelFirstFramePresented;
                    ch.FallbackRequested -= OnIddChannelFallbackRequested;
                    if (ch is IddSharedMirrorChannel idd)
                        idd.PreserveHeartbeatOnDispose = true;
                    try { ch.SignalStop(); } catch { }
                }
                foreach (var ch in _channels)
                {
                    try { ch.WaitStop(600); } catch { }
                }

                var ctx = _appCtx;
                if (ctx != null)
                {
                    foreach (var f in _forms.ToArray())
                    {
                        try
                        {
                            if (!f.IsDisposed && f.IsHandleCreated)
                                f.BeginInvoke(() => ctx.ExitThread());
                            break;
                        }
                        catch { }
                    }
                    try { ctx.ExitThread(); } catch { }
                }

                try { _uiThread?.Join(800); } catch { }
                _uiThread = null;

                foreach (var ch in _channels)
                {
                    try { ch.Dispose(); } catch { }
                }
                _channels.Clear();
                Log("Winlogon mirror STOPPED");
            }
        }

        public void Dispose() => Stop();
    }

    private static LockMirrorState? TryReadValidState(string statePath)
    {
        try
        {
            if (!File.Exists(statePath))
                return null;
            using var fs = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            string json = sr.ReadToEnd();
            var state = JsonSerializer.Deserialize<LockMirrorState>(json);
            if (state == null || state.GhostPid <= 4 || state.Channels.Count == 0)
                return null;
            if (!IsProcessAlive(state.GhostPid))
                return null;
            return state;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 4) return false;
        IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero)
            return Marshal.GetLastWin32Error() == 5;

        try
        {
            return Win32Native.GetExitCodeProcess(h, out uint code) && code == 259u; // STILL_ACTIVE
        }
        finally
        {
            Win32Native.CloseHandle(h);
        }
    }

    private static void KillProcessSafely(ref Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1000);
            }
        }
        catch { }
        finally
        {
            try { proc.Dispose(); } catch { }
            proc = null;
        }
    }

    private static void EnsureCommonFolderWritable()
    {
        try
        {
            bool existed = Directory.Exists(CommonFolder);
            Directory.CreateDirectory(CommonFolder);
            if (!existed)
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "icacls.exe",
                    Arguments = $"\"{CommonFolder}\" /grant *S-1-5-11:(OI)(CI)M /Q",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                p?.WaitForExit(1500);
            }
        }
        catch { }
    }

    private static (int ExitCode, string Output) RunSc(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return (-1, "");
            string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit(4000);
            return (proc.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
