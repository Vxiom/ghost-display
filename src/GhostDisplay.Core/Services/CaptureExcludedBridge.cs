using System.Diagnostics;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class CaptureExcludedBridge : IDisposable
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "tooltips_class32",
        "SysShadow",
        "IME",
        "MSCTFIME UI",
        "#32768"
    };

    private sealed class BridgedWindowState
    {
        public int PairIndex;
        public bool WasOriginallyTopMost;
        public int MoveCount;
        public long WindowStartMs;
        public long LastMoveMs;
        public long BackoffUntilMs;
        public bool LoggedBridged;
    }

    private readonly object _sync = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly IReadOnlyList<(MonitorRect Virtual, MonitorRect Physical)> _pairs;
    private readonly Action<IReadOnlyList<GlassPortalRect>> _onPortalsChanged;
    private readonly Action? _onBridgeLayoutChanged;
    private readonly Action<string, string>? _onWindowBridged;
    private readonly Action<IReadOnlyList<BridgedGlassRegion>>? _onRegionsChanged;
    private readonly Dictionary<IntPtr, BridgedWindowState> _bridged = new();

    private volatile GlassPortalRect[] _portalSnapshot = Array.Empty<GlassPortalRect>();
    private volatile BridgedGlassHandle[] _bridgedHandlesSnapshot = Array.Empty<BridgedGlassHandle>();
    private volatile BridgedGlassRegion[] _regionSnapshot = Array.Empty<BridgedGlassRegion>();
    private System.Threading.Timer? _scanTimer;
    private volatile bool _active;
    private int _scanInProgress;
    private int _scanTickCount;

    public CaptureExcludedBridge(
        IReadOnlyList<(MonitorRect Virtual, MonitorRect Physical)> pairs,
        Action<IReadOnlyList<GlassPortalRect>> onPortalsChanged,
        Action? onBridgeLayoutChanged = null,
        Action<string, string>? onWindowBridged = null,
        Action<IReadOnlyList<BridgedGlassRegion>>? onRegionsChanged = null)
    {
        _pairs = pairs
            .Where(p => !p.Virtual.IsEmpty && !p.Physical.IsEmpty)
            .ToList();
        _onPortalsChanged = onPortalsChanged;
        _onBridgeLayoutChanged = onBridgeLayoutChanged;
        _onWindowBridged = onWindowBridged;
        _onRegionsChanged = onRegionsChanged;
    }

    public int BridgedCount
    {
        get { lock (_sync) return _bridged.Count; }
    }

    public int PortalCount => _portalSnapshot.Length;

    public IReadOnlyList<IntPtr> GetBridgedHandlesOnMonitor(MonitorRect physicalBounds) =>
        GlassBridgeMath.FilterBridgedHandlesOnMonitor(_bridgedHandlesSnapshot, physicalBounds);

    public bool IsBridgedHandle(IntPtr hwnd) =>
        GlassBridgeMath.ContainsBridgedHandle(_bridgedHandlesSnapshot, hwnd);

    public void Start()
    {
        if (_active || _pairs.Count == 0) return;
        _active = true;
        _scanTickCount = 0;
        ScanAndSync();
        _scanTimer = new System.Threading.Timer(_ =>
        {
            if (_active) OnScanTick();
        }, null, 120, 120);
    }

    private void OnScanTick()
    {
        if (!_active) return;
        int tick = Interlocked.Increment(ref _scanTickCount);
        if ((tick % 4) == 0)
        {
            ScanAndSync();
            return;
        }

        if (_bridgedHandlesSnapshot.Length > 0)
            RefreshTrackedPortals();
    }

    private void RefreshTrackedPortals()
    {
        if (!_active || Interlocked.CompareExchange(ref _scanInProgress, 1, 0) != 0)
            return;

        try
        {
            List<(IntPtr Hwnd, int PairIndex)> tracked;
            lock (_sync)
            {
                if (_bridged.Count == 0)
                    return;
                tracked = new List<(IntPtr, int)>(_bridged.Count);
                foreach (var kv in _bridged)
                    tracked.Add((kv.Key, kv.Value.PairIndex));
            }

            bool needsFullDiscovery = false;
            var newPortals = new List<GlassPortalRect>(tracked.Count);
            var newRegions = new List<BridgedGlassRegion>(tracked.Count);
            foreach (var (hwnd, pairIdx) in tracked)
            {
                if (!_active) return;

                if (!Win32Native.IsWindow(hwnd) ||
                    !Win32Native.IsWindowVisible(hwnd) ||
                    Win32Native.IsIconic(hwnd) ||
                    !Win32Native.GetWindowDisplayAffinity(hwnd, out uint affinity) ||
                    affinity != Win32Native.WDA_EXCLUDEFROMCAPTURE ||
                    !Win32Native.GetWindowRect(hwnd, out var wr))
                {
                    needsFullDiscovery = true;
                    break;
                }

                var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
                if (rect.IsEmpty || rect.Width < 16 || rect.Height < 16 || pairIdx < 0 || pairIdx >= _pairs.Count)
                {
                    needsFullDiscovery = true;
                    break;
                }

                var pair = _pairs[pairIdx];
                if (!pair.Physical.Contains(rect.CenterX, rect.CenterY) && rect.IntersectionArea(pair.Physical) <= 0)
                {
                    needsFullDiscovery = true;
                    break;
                }

                long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
                bool isInteractive = GlassBridgeMath.ShouldCreateInteractivePortal(exStyle, Win32Native.WS_EX_TRANSPARENT);
                Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (isInteractive)
                {
                    newPortals.Add(GlassBridgeMath.BuildPortalRect(hwnd, rect, pair.Virtual, pair.Physical, pid));
                }
                newRegions.Add(GlassBridgeMath.BuildBridgedRegion(hwnd, rect, pair.Virtual, pair.Physical, pid, isInteractive));
            }

            if (needsFullDiscovery)
            {
                ScanAndSyncCore();
                return;
            }

            PublishSnapshots(newPortals, newRegions);
        }
        catch { }
        finally
        {
            Volatile.Write(ref _scanInProgress, 0);
        }
    }

    public void Stop(bool restoreWindowsToVirtual = false)
    {
        if (!_active && _portalSnapshot.Length == 0 && _bridgedHandlesSnapshot.Length == 0)
        {
            lock (_sync)
            {
                if (_bridged.Count == 0) return;
            }
        }

        _active = false;
        _scanTimer?.Dispose();
        _scanTimer = null;

        List<(IntPtr Hwnd, BridgedWindowState State)> tracked;
        lock (_sync)
        {
            tracked = _bridged.Select(kv => (kv.Key, kv.Value)).ToList();
            _bridged.Clear();
        }

        _bridgedHandlesSnapshot = Array.Empty<BridgedGlassHandle>();
        _portalSnapshot = Array.Empty<GlassPortalRect>();
        _regionSnapshot = Array.Empty<BridgedGlassRegion>();
        try { _onPortalsChanged(Array.Empty<GlassPortalRect>()); } catch { }
        try { _onRegionsChanged?.Invoke(Array.Empty<BridgedGlassRegion>()); } catch { }

        foreach (var (hwnd, state) in tracked)
        {
            if (!Win32Native.IsWindow(hwnd)) continue;

            if (!state.WasOriginallyTopMost)
            {
                Win32Native.SetWindowPos(
                    hwnd,
                    Win32Native.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
            }

            if (restoreWindowsToVirtual &&
                state.PairIndex >= 0 &&
                state.PairIndex < _pairs.Count &&
                Win32Native.IsWindowVisible(hwnd) &&
                !Win32Native.IsIconic(hwnd) &&
                Win32Native.GetWindowRect(hwnd, out var wr))
            {
                var pair = _pairs[state.PairIndex];
                MirrorDisplayService.MoveWindowNonBlocking(hwnd, pair.Physical, pair.Virtual, wr);
            }
        }
    }

    private void ScanAndSync()
    {
        if (!_active || Interlocked.CompareExchange(ref _scanInProgress, 1, 0) != 0)
            return;

        try
        {
            ScanAndSyncCore();
        }
        catch { }
        finally
        {
            Volatile.Write(ref _scanInProgress, 0);
        }
    }

    private void ScanAndSyncCore()
    {
        var seenHwnds = new HashSet<IntPtr>();
        var newBridgedHandles = new List<BridgedGlassHandle>();
        var newPortals = new List<GlassPortalRect>();
        var newRegions = new List<BridgedGlassRegion>();
        var newlyBridgedNotifications = new List<(uint Pid, string Title, MonitorRect Rect, long ExStyle, bool IsClickThrough)>();
        bool layoutChanged = false;
        long now = Environment.TickCount64;

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!_active) return false;
            if (!Win32Native.IsWindow(hwnd) || !Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd))
                return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _ownPid) return true;

            long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
            if ((style & Win32Native.WS_CHILD) != 0) return true;

            if (!Win32Native.GetWindowRect(hwnd, out var wr)) return true;
            var rect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
            if (rect.IsEmpty || rect.Width < 16 || rect.Height < 16) return true;

            if (!Win32Native.GetWindowDisplayAffinity(hwnd, out uint affinity) ||
                affinity != Win32Native.WDA_EXCLUDEFROMCAPTURE)
            {
                return true;
            }

            if (Win32Native.IsWindowCloaked(hwnd))
                return true;

            string cls = Win32Native.GetClassName(hwnd);
            if (string.IsNullOrEmpty(cls) ||
                IgnoredClasses.Contains(cls) ||
                cls.StartsWith("Windhawk", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            bool isTopMost = (exStyle & Win32Native.WS_EX_TOPMOST) != 0;
            bool createPortal = GlassBridgeMath.ShouldCreateInteractivePortal(exStyle, Win32Native.WS_EX_TRANSPARENT);
            bool isClickThrough = !createPortal;

            if (GlassBridgeMath.TryMapVirtualToPhysical(rect, _pairs, out int physX, out int physY, out int vIdx))
            {
                seenHwnds.Add(hwnd);
                bool shouldMove = false;
                bool shouldNotify = false;

                lock (_sync)
                {
                    if (!_bridged.TryGetValue(hwnd, out var st))
                    {
                        st = new BridgedWindowState
                        {
                            PairIndex = vIdx,
                            WasOriginallyTopMost = isTopMost,
                            WindowStartMs = now
                        };
                        _bridged[hwnd] = st;
                        layoutChanged = true;
                    }
                    else
                    {
                        st.PairIndex = vIdx;
                    }

                    if (st.BackoffUntilMs <= now && now - st.LastMoveMs >= 150)
                    {
                        if (now - st.WindowStartMs > 4000)
                        {
                            st.WindowStartMs = now;
                            st.MoveCount = 0;
                        }
                        st.MoveCount++;
                        st.LastMoveMs = now;
                        if (st.MoveCount >= 10)
                        {
                            st.BackoffUntilMs = now + 2_000;
                            AppLogger.Warn("GlassBridge", $"Backoff (2s) for oscillating Glass window 0x{hwnd.ToInt64():X}");
                        }
                        else
                        {
                            shouldMove = true;
                        }
                    }

                    if (!st.LoggedBridged)
                    {
                        st.LoggedBridged = true;
                        shouldNotify = true;
                    }
                }

                if (shouldMove)
                {
                    Win32Native.SetWindowPos(
                        hwnd,
                        Win32Native.HWND_TOPMOST,
                        physX,
                        physY,
                        0,
                        0,
                        Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
                    layoutChanged = true;
                }

                var pair = _pairs[vIdx];
                newBridgedHandles.Add(new BridgedGlassHandle(hwnd, pair.Physical));
                var effectivePhysRect = new MonitorRect(physX, physY, wr.Width, wr.Height);
                if (createPortal)
                {
                    newPortals.Add(GlassBridgeMath.BuildPortalRect(hwnd, effectivePhysRect, pair.Virtual, pair.Physical, pid));
                }
                newRegions.Add(GlassBridgeMath.BuildBridgedRegion(hwnd, effectivePhysRect, pair.Virtual, pair.Physical, pid, createPortal));

                if (shouldNotify)
                {
                    newlyBridgedNotifications.Add((pid, Win32Native.GetWindowText(hwnd), effectivePhysRect, exStyle, isClickThrough));
                }
                return true;
            }

            bool alreadyBridged;
            lock (_sync)
                alreadyBridged = _bridged.ContainsKey(hwnd);
            int pIdx = alreadyBridged ? FindMatchingPhysicalPairIndex(rect) : -1;
            if (pIdx >= 0 && GlassBridgeMath.ShouldTrackPhysicalRegionGlassWindow(alreadyBridged, rect, _pairs[pIdx].Virtual))
            {
                seenHwnds.Add(hwnd);
                bool shouldNotify = false;

                lock (_sync)
                {
                    if (!_bridged.TryGetValue(hwnd, out var st))
                    {
                        st = new BridgedWindowState
                        {
                            PairIndex = pIdx,
                            WasOriginallyTopMost = isTopMost,
                            WindowStartMs = now
                        };
                        _bridged[hwnd] = st;
                        layoutChanged = true;
                    }
                    else
                    {
                        st.PairIndex = pIdx;
                    }

                    if (!st.LoggedBridged)
                    {
                        st.LoggedBridged = true;
                        shouldNotify = true;
                    }
                }

                if (!isTopMost)
                {
                    Win32Native.SetWindowPos(
                        hwnd,
                        Win32Native.HWND_TOPMOST,
                        0, 0, 0, 0,
                        Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
                    layoutChanged = true;
                }

                var physPair = _pairs[pIdx];
                newBridgedHandles.Add(new BridgedGlassHandle(hwnd, physPair.Physical));
                if (createPortal)
                {
                    newPortals.Add(GlassBridgeMath.BuildPortalRect(hwnd, rect, physPair.Virtual, physPair.Physical, pid));
                }
                newRegions.Add(GlassBridgeMath.BuildBridgedRegion(hwnd, rect, physPair.Virtual, physPair.Physical, pid, createPortal));

                if (shouldNotify)
                {
                    newlyBridgedNotifications.Add((pid, Win32Native.GetWindowText(hwnd), rect, exStyle, isClickThrough));
                }
            }

            return true;
        }, IntPtr.Zero);

        List<(IntPtr Hwnd, BridgedWindowState State)>? staleEntries = null;
        lock (_sync)
        {
            foreach (var kv in _bridged)
            {
                if (!seenHwnds.Contains(kv.Key))
                {
                    staleEntries ??= new List<(IntPtr, BridgedWindowState)>();
                    staleEntries.Add((kv.Key, kv.Value));
                }
            }

            if (staleEntries != null)
            {
                foreach (var (hwnd, _) in staleEntries)
                    _bridged.Remove(hwnd);
                layoutChanged = true;
            }
        }

        if (staleEntries != null)
        {
            foreach (var (hwnd, st) in staleEntries)
            {
                if (!Win32Native.IsWindow(hwnd)) continue;

                if (!st.WasOriginallyTopMost)
                {
                    Win32Native.SetWindowPos(
                        hwnd,
                        Win32Native.HWND_NOTOPMOST,
                        0, 0, 0, 0,
                        Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
                }

                // If user switched an already-bridged Glass window off WDA_EXCLUDEFROMCAPTURE while Ghost Mode
                // is still active, return it to its virtual desktop monitor so it never stays stranded on parked physical.
                if (st.PairIndex >= 0 &&
                    st.PairIndex < _pairs.Count &&
                    Win32Native.IsWindowVisible(hwnd) &&
                    !Win32Native.IsIconic(hwnd) &&
                    (!Win32Native.GetWindowDisplayAffinity(hwnd, out uint curAff) || curAff != Win32Native.WDA_EXCLUDEFROMCAPTURE) &&
                    Win32Native.GetWindowRect(hwnd, out var curWr))
                {
                    var pair = _pairs[st.PairIndex];
                    var curRect = new MonitorRect(curWr.Left, curWr.Top, curWr.Width, curWr.Height);
                    if (pair.Physical.Contains(curRect.CenterX, curRect.CenterY) || curRect.IntersectionArea(pair.Physical) > 0)
                        MirrorDisplayService.MoveWindowNonBlocking(hwnd, pair.Physical, pair.Virtual, curWr);
                }
            }
        }

        var prevHandles = _bridgedHandlesSnapshot;
        if (!BridgedHandlesEqual(prevHandles, newBridgedHandles))
        {
            _bridgedHandlesSnapshot = newBridgedHandles.Count == 0
                ? Array.Empty<BridgedGlassHandle>()
                : newBridgedHandles.ToArray();
            layoutChanged = true;
        }

        PublishSnapshots(newPortals, newRegions);

        if (layoutChanged)
        {
            try { _onBridgeLayoutChanged?.Invoke(); } catch { }
        }

        foreach (var (pid, title, logRect, logExStyle, logClickThrough) in newlyBridgedNotifications)
        {
            string procName = TryGetProcessName(pid);
            string displayTitle = string.IsNullOrWhiteSpace(title) ? procName : title;
            AppLogger.Info(
                "GlassBridge",
                $"Bridged capture-excluded window '{displayTitle}' ({procName}) rect=({logRect.Left},{logRect.Top} {logRect.Width}x{logRect.Height}) ex=0x{logExStyle:X} portal={(logClickThrough ? 0 : 1)}");
            try { _onWindowBridged?.Invoke(procName, displayTitle); } catch { }
        }
    }

    private int FindMatchingPhysicalPairIndex(MonitorRect rect)
    {
        int bestIdx = -1;
        long bestOverlap = 0;

        for (int i = 0; i < _pairs.Count; i++)
        {
            var phys = _pairs[i].Physical;
            if (phys.IsEmpty) continue;
            if (phys.Contains(rect.CenterX, rect.CenterY))
                return i;

            long overlap = rect.IntersectionArea(phys);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                bestIdx = i;
            }
        }

        return bestOverlap > 0 ? bestIdx : -1;
    }

    private void PublishSnapshots(List<GlassPortalRect> newPortals, List<BridgedGlassRegion> newRegions)
    {
        if (!SnapshotsEqual(_portalSnapshot, newPortals))
        {
            var nextPortals = newPortals.Count == 0 ? Array.Empty<GlassPortalRect>() : newPortals.ToArray();
            _portalSnapshot = nextPortals;
            try { _onPortalsChanged(nextPortals); } catch { }
        }

        if (!SnapshotsEqual(_regionSnapshot, newRegions))
        {
            var nextRegions = newRegions.Count == 0 ? Array.Empty<BridgedGlassRegion>() : newRegions.ToArray();
            _regionSnapshot = nextRegions;
            try { _onRegionsChanged?.Invoke(nextRegions); } catch { }
        }
    }

    private static bool BridgedHandlesEqual(BridgedGlassHandle[] prev, List<BridgedGlassHandle> next) =>
        SnapshotsEqual(prev, next);

    private static bool SnapshotsEqual<T>(T[] prev, List<T> next)
    {
        if (prev.Length != next.Count) return false;
        var cmp = EqualityComparer<T>.Default;
        for (int i = 0; i < prev.Length; i++)
        {
            if (!cmp.Equals(prev[i], next[i])) return false;
        }
        return true;
    }

    private static string TryGetProcessName(uint pid)
    {
        if (pid == 0) return "App";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return "App";
        }
    }

    public void Dispose() => Stop(restoreWindowsToVirtual: false);
}
