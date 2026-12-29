using System.Text.Json;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

/// <summary>
/// Implements "Ghost Cryo" deep-freeze for idle minimized/background Win32 & Electron apps:
/// trims physical RAM immediately before suspending threads via NtSuspendProcess (0.00% CPU),
/// verifies process CreateTime before thawing to prevent PID-reuse bugs, and writes a crash-safe
/// journal thawed automatically by Startup & GhostDisplay.Watchdog.
/// </summary>
public sealed class GhostCryoService : IDisposable
{
    public sealed record CryoJournalEntry(int Pid, long CreateTimeFileTime, string Name);

    public sealed record FrozenProcessRecord(
        int Pid,
        string Name,
        long CreateTimeFileTime,
        DateTime FrozenAtUtc,
        double WorkingSetBeforeMb);

    private enum ResumeResult
    {
        Resumed,
        ProcessGoneOrReused,
        TransientFailure
    }

    private readonly object _gate = new();
    private readonly object _journalLock = new();
    private readonly Dictionary<int, FrozenProcessRecord> _frozen = new();
    private readonly HashSet<int> _freezingInFlight = new();
    private readonly HashSet<int> _cancelFreezeRequested = new();
    private readonly Dictionary<int, DateTime> _lastThawedUtc = new();
    private readonly Dictionary<string, DateTime> _lastThawedFamilyUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _journalPath;
    private bool _disposed;

    public static string DefaultJournalPath =>
        Path.Combine(SecureDesktopMirrorService.CommonFolder, "cryo_journal.json");

    public GhostCryoService(string? journalPath = null)
    {
        _journalPath = string.IsNullOrWhiteSpace(journalPath) ? DefaultJournalPath : journalPath;
    }

    public int FrozenCount
    {
        get { lock (_gate) return _frozen.Count; }
    }

    public bool IsFrozen(int pid)
    {
        lock (_gate) return _frozen.ContainsKey(pid);
    }

    public IReadOnlyList<FrozenProcessRecord> GetFrozenSnapshot()
    {
        lock (_gate) return _frozen.Values.ToArray();
    }

    public double GetSecondsSinceLastThaw(int pid)
    {
        lock (_gate)
        {
            if (!_lastThawedUtc.TryGetValue(pid, out DateTime dt))
                return double.MaxValue;
            return Math.Max(0, (DateTime.UtcNow - dt).TotalSeconds);
        }
    }

    public double GetSecondsSinceLastThawForFamily(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return double.MaxValue;

        string target = SystemBoostMath.NormalizeName(processName);
        lock (_gate)
        {
            if (!_lastThawedFamilyUtc.TryGetValue(target, out DateTime dt))
                return double.MaxValue;
            return Math.Max(0, (DateTime.UtcNow - dt).TotalSeconds);
        }
    }

    public bool FreezeProcess(int pid, string name, long expectedCreateTimeFileTime, double workingSetMb, bool compressBeforeFreeze = true)
    {
        if (pid <= 4 || pid == Environment.ProcessId || GhostCryoMath.IsCryoShieldedProcess(name))
            return false;

        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_frozen.ContainsKey(pid))
                return true;
            if (_freezingInFlight.Contains(pid))
                return false;
            _freezingInFlight.Add(pid);
            _cancelFreezeRequested.Remove(pid);
        }

        IntPtr hProc = IntPtr.Zero;
        bool addedInFlightJournal = false;
        try
        {
            hProc = Win32Native.OpenProcess(
                Win32Native.PROCESS_SUSPEND_RESUME | Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                (uint)pid);

            if (hProc == IntPtr.Zero)
            {
                hProc = Win32Native.OpenProcess(
                    Win32Native.PROCESS_SUSPEND_RESUME | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                    false,
                    (uint)pid);
            }
            if (hProc == IntPtr.Zero)
                return false;

            if (!Win32Native.GetProcessTimes(hProc, out long actualCreateTime, out _, out _, out _))
                return false;

            if (expectedCreateTimeFileTime > 0 && actualCreateTime != expectedCreateTimeFileTime)
                return false;

            lock (_gate)
            {
                if (_disposed || _cancelFreezeRequested.Contains(pid))
                    return false;
            }

            if (compressBeforeFreeze)
            {
                Win32Native.SetProcessWorkingSetSizeEx(hProc, new IntPtr(-1), new IntPtr(-1), 0u);
            }

            // Persist crash journal BEFORE NtSuspendProcess so a sudden crash mid-call cannot orphan a suspended PID.
            var pendingEntry = new CryoJournalEntry(pid, actualCreateTime, name);
            PersistJournalSafe(pendingEntry);
            addedInFlightJournal = true;

            lock (_gate)
            {
                if (_disposed || _cancelFreezeRequested.Contains(pid))
                {
                    addedInFlightJournal = false;
                    PersistJournalSafe();
                    return false;
                }
            }

            int status = Win32Native.NtSuspendProcess(hProc);
            if (status != 0)
            {
                addedInFlightJournal = false;
                PersistJournalSafe();
                return false;
            }

            bool cancelNow;
            lock (_gate)
            {
                cancelNow = _disposed || _cancelFreezeRequested.Contains(pid);
                if (!cancelNow)
                {
                    _frozen[pid] = new FrozenProcessRecord(pid, name, actualCreateTime, DateTime.UtcNow, workingSetMb);
                }
            }

            if (cancelNow)
            {
                Win32Native.NtResumeProcess(hProc);
                addedInFlightJournal = false;
                PersistJournalSafe();
                return false;
            }

            addedInFlightJournal = false;
            PersistJournalSafe();
            AppLogger.Info("Cryo", $"Froze {name} (PID {pid}, {workingSetMb:0} MB)");
            return true;
        }
        catch
        {
            if (addedInFlightJournal)
                PersistJournalSafe();
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _freezingInFlight.Remove(pid);
                _cancelFreezeRequested.Remove(pid);
            }
            if (hProc != IntPtr.Zero)
                Win32Native.CloseHandle(hProc);
        }
    }

    public bool ThawProcess(int pid, string reason, bool asyncJournal = false)
    {
        FrozenProcessRecord? record;
        lock (_gate)
        {
            if (_freezingInFlight.Contains(pid))
                _cancelFreezeRequested.Add(pid);

            if (!_frozen.TryGetValue(pid, out record))
                return false;
        }

        ResumeResult res = ResumePidVerifiedDetailed(pid, record.CreateTimeFileTime);
        if (res == ResumeResult.TransientFailure)
        {
            AppLogger.Warn("Cryo", $"Transient failure resuming {record.Name} (PID {pid}); keeping tracked for retry");
            return false;
        }

        lock (_gate)
        {
            _frozen.Remove(pid);
            DateTime now = DateTime.UtcNow;
            _lastThawedUtc[pid] = now;
            string norm = SystemBoostMath.NormalizeName(record.Name);
            if (!string.IsNullOrEmpty(norm))
                _lastThawedFamilyUtc[norm] = now;
        }

        if (asyncJournal)
            _ = Task.Run(() => PersistJournalSafe());
        else
            PersistJournalSafe();

        if (res == ResumeResult.Resumed)
        {
            AppLogger.Info("Cryo", $"Thawed {record.Name} (PID {pid}): {reason}");
            return true;
        }

        return false;
    }

    public int ThawProcessTree(IReadOnlyCollection<int> pids, string reason, bool asyncJournal = false)
    {
        int count = 0;
        foreach (int pid in pids)
        {
            if (ThawProcess(pid, reason, asyncJournal))
                count++;
        }
        return count;
    }

    public int ThawFamilyByName(string? processName, string reason, bool asyncJournal = false)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return 0;

        string target = SystemBoostMath.NormalizeName(processName);
        int[] matchingPids;
        lock (_gate)
        {
            _lastThawedFamilyUtc[target] = DateTime.UtcNow;
            matchingPids = _frozen.Values
                .Where(r => string.Equals(SystemBoostMath.NormalizeName(r.Name), target, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.Pid)
                .ToArray();
        }

        return ThawProcessTree(matchingPids, reason, asyncJournal);
    }

    public void PruneExitedProcesses(IReadOnlySet<int> alivePids)
    {
        bool changed = false;
        DateTime cutoff = DateTime.UtcNow.AddMinutes(-10);
        lock (_gate)
        {
            foreach (int pid in _frozen.Keys.ToArray())
            {
                if (!alivePids.Contains(pid))
                {
                    _frozen.Remove(pid);
                    changed = true;
                }
            }

            foreach (int pid in _lastThawedUtc.Keys.ToArray())
            {
                if (!alivePids.Contains(pid))
                    _lastThawedUtc.Remove(pid);
            }

            foreach (var kv in _lastThawedFamilyUtc.Where(kv => kv.Value < cutoff).ToArray())
                _lastThawedFamilyUtc.Remove(kv.Key);
        }

        if (changed)
            PersistJournalSafe();
    }

    public int ThawAll(string reason)
    {
        FrozenProcessRecord[] records;
        lock (_gate)
        {
            records = _frozen.Values.ToArray();
            _frozen.Clear();
            foreach (var r in records)
                _lastThawedUtc[r.Pid] = DateTime.UtcNow;
        }

        int thawed = 0;
        foreach (var rec in records)
        {
            if (ResumePidVerified(rec.Pid, rec.CreateTimeFileTime))
                thawed++;
        }

        DeleteJournalSafe();
        if (thawed > 0)
            AppLogger.Info("Cryo", $"Thawed {thawed} frozen processes ({reason}).");
        return thawed;
    }

    public static int ThawAllFromCrashJournal(string? journalPath = null)
    {
        string path = string.IsNullOrWhiteSpace(journalPath) ? DefaultJournalPath : journalPath;
        try
        {
            if (!File.Exists(path))
                return 0;

            string json = File.ReadAllText(path);
            var entries = JsonSerializer.Deserialize<List<CryoJournalEntry>>(json);
            int thawed = 0;
            if (entries != null)
            {
                foreach (var entry in entries)
                {
                    if (ResumePidVerified(entry.Pid, entry.CreateTimeFileTime))
                        thawed++;
                }
            }

            DeleteFileQuiet(path);
            return thawed;
        }
        catch
        {
            DeleteFileQuiet(path);
            return 0;
        }
    }

    private static ResumeResult ResumePidVerifiedDetailed(int pid, long expectedCreateTime)
    {
        if (pid <= 4)
            return ResumeResult.ProcessGoneOrReused;

        IntPtr hProc = Win32Native.OpenProcess(
            Win32Native.PROCESS_SUSPEND_RESUME | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);
        if (hProc == IntPtr.Zero)
        {
            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            // ERROR_INVALID_PARAMETER (87) means process has exited; ERROR_ACCESS_DENIED (5) or others may be transient/PPL
            return err == 87 ? ResumeResult.ProcessGoneOrReused : ResumeResult.TransientFailure;
        }

        try
        {
            if (Win32Native.GetExitCodeProcess(hProc, out uint exitCode) && exitCode != 259u) // STILL_ACTIVE = 259
                return ResumeResult.ProcessGoneOrReused;

            if (expectedCreateTime > 0 &&
                Win32Native.GetProcessTimes(hProc, out long actualCreateTime, out _, out _, out _) &&
                actualCreateTime != expectedCreateTime)
            {
                return ResumeResult.ProcessGoneOrReused;
            }

            return Win32Native.NtResumeProcess(hProc) == 0
                ? ResumeResult.Resumed
                : ResumeResult.TransientFailure;
        }
        catch
        {
            return ResumeResult.TransientFailure;
        }
        finally
        {
            Win32Native.CloseHandle(hProc);
        }
    }

    private static bool ResumePidVerified(int pid, long expectedCreateTime) =>
        ResumePidVerifiedDetailed(pid, expectedCreateTime) == ResumeResult.Resumed;

    private void PersistJournalSafe(CryoJournalEntry? pendingEntry = null)
    {
        lock (_journalLock)
        {
            string? tmp = null;
            try
            {
                List<CryoJournalEntry> entries;
                lock (_gate)
                {
                    entries = _frozen.Values
                        .Select(v => new CryoJournalEntry(v.Pid, v.CreateTimeFileTime, v.Name))
                        .ToList();
                    if (pendingEntry != null && !_frozen.ContainsKey(pendingEntry.Pid))
                        entries.Add(pendingEntry);
                }

                if (entries.Count == 0)
                {
                    DeleteJournalSafe();
                    return;
                }

                string? dir = Path.GetDirectoryName(_journalPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                tmp = $"{_journalPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(entries));
                File.Move(tmp, _journalPath, overwrite: true);
                tmp = null;
            }
            catch
            {
            }
            finally
            {
                if (tmp != null)
                    DeleteFileQuiet(tmp);
            }
        }
    }

    private void DeleteJournalSafe() => DeleteFileQuiet(_journalPath);

    private static void DeleteFileQuiet(string path)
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

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        ThawAll("Dispose");
    }
}
