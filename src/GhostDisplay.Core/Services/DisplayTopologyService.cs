using System.Diagnostics;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class DisplayTopologyService
{
    private readonly SettingsStore _store;
    private readonly DxgiService _dxgi;

    public DisplayTopologyService(SettingsStore store, DxgiService? dxgi = null)
    {
        _store = store;
        _dxgi = dxgi ?? new DxgiService();
    }

    public TopologyInfo InspectTopology()
    {
        if (!TryQueryPaths(CcdNative.QDC_ALL_PATHS, out var allPaths, out _))
            return new TopologyInfo();

        TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out var activeModes);

        var dgpuLuids = new HashSet<(uint Low, int High)>(_dxgi.GetDgpuLuids());
        var adapterCache = new Dictionary<(uint Low, int High), string>();
        var activePathSummaries = new List<DisplayLayoutCalculator.ActivePathSummary>(activePaths.Length);
        var vddMonitors = new List<VddMonitorSnapshot>();
        var seenVddTargets = new HashSet<(uint AdapterLow, int AdapterHigh, uint TargetId)>();
        var physicals = new List<PhysicalMonitorSnapshot>();
        var physicalBounds = new List<MonitorRect>();

        for (int i = 0; i < activePaths.Length; i++)
        {
            var p = activePaths[i];
            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            var src = GetSourceDeviceName(p.sourceInfo.adapterId, p.sourceInfo.id);

            bool isVdd = IsVddTarget(tgt);
            string adapterPath = GetAdapterPathCached(p.sourceInfo.adapterId, adapterCache);
            bool adapterKnown = !string.IsNullOrWhiteSpace(adapterPath);
            bool isIndirectAdapter = adapterKnown && DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(adapterPath);
            activePathSummaries.Add(new DisplayLayoutCalculator.ActivePathSummary(
                p.sourceInfo.adapterId.LowPart,
                p.sourceInfo.adapterId.HighPart,
                p.sourceInfo.id,
                p.targetInfo.adapterId.LowPart,
                p.targetInfo.adapterId.HighPart,
                p.targetInfo.id,
                isVdd,
                adapterKnown,
                isIndirectAdapter));

            var sm = GetSourceMode(p, activeModes);
            var tm = GetTargetMode(p, activeModes);
            var (minRel, curRel, _) = GetDpiScale(p.sourceInfo.adapterId, p.sourceInfo.id);
            int dpiPct = DpiScaleMath.GetPercentFromRelative(minRel, curRel);
            uint rotation = p.targetInfo.rotation == 0 ? 1u : p.targetInfo.rotation;

            if (isVdd)
            {
                var tgtKey = (p.targetInfo.adapterId.LowPart, p.targetInfo.adapterId.HighPart, p.targetInfo.id);
                seenVddTargets.Add(tgtKey);
                vddMonitors.Add(new VddMonitorSnapshot
                {
                    DevicePath = tgt.monitorDevicePath ?? "",
                    FriendlyName = tgt.monitorFriendlyDeviceName ?? "",
                    GdiDeviceName = src.viewGdiDeviceName ?? "",
                    SourceAdapterLow = p.sourceInfo.adapterId.LowPart,
                    SourceAdapterHigh = p.sourceInfo.adapterId.HighPart,
                    SourceId = p.sourceInfo.id,
                    TargetId = p.targetInfo.id,
                    IsActive = true,
                    IsPrimary = sm.position.x == 0 && sm.position.y == 0,
                    Bounds = new MonitorRect(sm.position.x, sm.position.y, (int)sm.width, (int)sm.height),
                    DpiPercent = dpiPct,
                    RefreshHz = ComputeHz(tm.targetVideoSignalInfo.vSyncFreq),
                    Rotation = rotation
                });
                continue;
            }

            bool isInternal = tgt.outputTechnology == CcdNative.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL;
            bool isDgpu = !isIndirectAdapter && dgpuLuids.Contains((p.sourceInfo.adapterId.LowPart, p.sourceInfo.adapterId.HighPart));
            var snap = new PhysicalMonitorSnapshot
            {
                DevicePath = tgt.monitorDevicePath ?? "",
                FriendlyName = tgt.monitorFriendlyDeviceName ?? "",
                GdiDeviceName = src.viewGdiDeviceName ?? "",
                SourceAdapterLow = p.sourceInfo.adapterId.LowPart,
                SourceAdapterHigh = p.sourceInfo.adapterId.HighPart,
                SourceId = p.sourceInfo.id,
                TargetAdapterLow = p.targetInfo.adapterId.LowPart,
                TargetAdapterHigh = p.targetInfo.adapterId.HighPart,
                TargetId = p.targetInfo.id,
                RelativeX = sm.position.x,
                RelativeY = sm.position.y,
                Width = sm.width,
                Height = sm.height,
                RefreshNum = tm.targetVideoSignalInfo.vSyncFreq.Numerator,
                RefreshDen = tm.targetVideoSignalInfo.vSyncFreq.Denominator,
                IsInternal = isInternal,
                DpiPercent = dpiPct,
                Rotation = rotation,
                SignalWidth = tm.targetVideoSignalInfo.activeSize.cx,
                SignalHeight = tm.targetVideoSignalInfo.activeSize.cy,
                IsDrivenByDgpu = isDgpu
            };
            physicals.Add(snap);
            physicalBounds.Add(new MonitorRect(sm.position.x, sm.position.y, (int)sm.width, (int)sm.height));
        }

        for (int i = 0; i < allPaths.Length; i++)
        {
            var p = allPaths[i];
            if (!p.targetInfo.targetAvailable) continue;
            var tgtKey = (p.targetInfo.adapterId.LowPart, p.targetInfo.adapterId.HighPart, p.targetInfo.id);
            if (seenVddTargets.Contains(tgtKey)) continue;

            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            if (!IsVddTarget(tgt)) continue;

            seenVddTargets.Add(tgtKey);
            vddMonitors.Add(new VddMonitorSnapshot
            {
                DevicePath = tgt.monitorDevicePath ?? "",
                FriendlyName = tgt.monitorFriendlyDeviceName ?? "",
                SourceAdapterLow = p.sourceInfo.adapterId.LowPart,
                SourceAdapterHigh = p.sourceInfo.adapterId.HighPart,
                SourceId = p.sourceInfo.id,
                TargetId = p.targetInfo.id,
                IsActive = false
            });
        }

        vddMonitors = vddMonitors
            .OrderByDescending(v => v.IsActive)
            .ThenByDescending(v => v.IsPrimary)
            .ThenBy(v => v.TargetId)
            .ThenBy(v => v.SourceAdapterLow)
            .ToList();

        int activeVddCount = vddMonitors.Count(v => v.IsActive);
        bool vddActive = activeVddCount > 0;
        bool hasVirtualCloneProxy = DisplayLayoutCalculator.HasVddOrCrossAdapterClone(activePathSummaries);
        var primaryVdd = vddMonitors.FirstOrDefault(v => v.IsActive && v.IsPrimary)
            ?? vddMonitors.FirstOrDefault(v => v.IsActive)
            ?? vddMonitors.FirstOrDefault();

        PhysicalMonitorSnapshot? physPrimary = null;
        if (!vddActive)
        {
            physPrimary = physicals.FirstOrDefault(p => p.RelativeX == 0 && p.RelativeY == 0)
                ?? physicals.FirstOrDefault(p => p.IsInternal)
                ?? physicals.FirstOrDefault();
        }
        else
        {
            var savedSnap = _store.LoadRestoreSnapshot();
            if (savedSnap != null && !string.IsNullOrEmpty(savedSnap.PhysicalPrimaryDevicePath))
            {
                physPrimary = physicals.FirstOrDefault(p =>
                    string.Equals(p.DevicePath, savedSnap.PhysicalPrimaryDevicePath, StringComparison.OrdinalIgnoreCase));
            }
            physPrimary ??= physicals.FirstOrDefault(p => p.IsInternal)
                ?? physicals.FirstOrDefault(p => p.RelativeX == 0 && p.RelativeY == 0)
                ?? physicals.FirstOrDefault();
        }

        MonitorRect physPrimaryBounds = physPrimary != null
            ? new MonitorRect(physPrimary.RelativeX, physPrimary.RelativeY, (int)physPrimary.Width, (int)physPrimary.Height)
            : default;

        int physHz = physPrimary != null && physPrimary.RefreshDen > 0
            ? (int)Math.Round((double)physPrimary.RefreshNum / physPrimary.RefreshDen)
            : 60;

        return new TopologyInfo
        {
            HasVddPath = vddMonitors.Count > 0,
            VddActive = vddActive,
            VddIsPrimary = primaryVdd?.IsPrimary ?? false,
            HasVirtualCloneProxy = hasVirtualCloneProxy,
            VddDeviceName = primaryVdd?.GdiDeviceName ?? "",
            VddDevicePath = primaryVdd?.DevicePath ?? "",
            VddBounds = primaryVdd?.Bounds ?? default,
            VddDpiPercent = primaryVdd?.DpiPercent ?? 100,
            VddRefreshHz = primaryVdd?.RefreshHz ?? 0,
            VddMonitors = vddMonitors,
            AvailableVddCount = vddMonitors.Count,
            ActiveVddCount = activeVddCount,
            PhysicalPrimaryDeviceName = physPrimary?.GdiDeviceName ?? "",
            PhysicalPrimaryDevicePath = physPrimary?.DevicePath ?? "",
            PhysicalPrimaryBounds = physPrimaryBounds,
            PhysicalPrimaryDpiPercent = physPrimary?.DpiPercent ?? 100,
            PhysicalPrimaryRefreshHz = physHz,
            PhysicalBounds = physicalBounds,
            PhysicalSnapshots = physicals
        };
    }

    public bool DissolveActiveCloneTopologyIfNeeded(out string detail)
    {
        detail = "No virtual/OS clone proxy detected.";
        if (!TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out var activeModes))
        {
            detail = "QueryDisplayConfig failed while checking for clone proxy.";
            return false;
        }

        TryQueryPaths(CcdNative.QDC_ALL_PATHS, out var allPaths, out _);
        var adapterCache = new Dictionary<(uint Low, int High), string>();
        bool dissolved = DissolveActiveVddClonesIfNeeded(ref activePaths, ref activeModes, ref allPaths, adapterCache);
        detail = dissolved ? "Dissolved active virtual/OS clone topology." : "No virtual/OS clone proxy detected.";
        return dissolved;
    }

    public bool ActivateGhostMultiMirror(
        IReadOnlyList<PhysicalMonitorSnapshot> baselinePhysicals,
        IReadOnlyList<PhysicalMonitorSnapshot> targetsToMirror,
        out DisplaySnapshot? snapshot,
        out string error,
        bool? unifyMultiMonitorRefreshOverride = null)
    {
        snapshot = null;
        error = "";
        var swTotal = Stopwatch.StartNew();
        var swPhase = Stopwatch.StartNew();

        if (baselinePhysicals.Count == 0 || targetsToMirror.Count == 0)
        {
            error = "No active physical monitors detected to mirror.";
            return false;
        }

        var physPrimary = baselinePhysicals.FirstOrDefault(p => p.RelativeX == 0 && p.RelativeY == 0)
            ?? baselinePhysicals.FirstOrDefault(p => p.IsInternal)
            ?? baselinePhysicals[0];

        if (!TryQueryPaths(CcdNative.QDC_ALL_PATHS, out var allPaths, out _) ||
            !TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out var activeModes))
        {
            error = "QueryDisplayConfig failed.";
            return false;
        }

        var adapterCache = new Dictionary<(uint Low, int High), string>();
        DissolveActiveVddClonesIfNeeded(ref activePaths, ref activeModes, ref allPaths, adapterCache);
        long queryMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();

        var dgpuLuids = new HashSet<(uint Low, int High)>(_dxgi.GetDgpuLuids());
        var vddCandidates = CollectDistinctAvailableVddPaths(activePaths, allPaths, adapterCache, dgpuLuids);
        if (vddCandidates.Count == 0)
        {
            error = "Could not locate any available Virtual Display Driver (VDD by MTT) output.";
            return false;
        }

        if (dgpuLuids.Count > 0)
        {
            vddCandidates = DisplayLayoutCalculator.FilterPreferredVddCandidates(
                vddCandidates,
                c => dgpuLuids.Contains((c.Path.sourceInfo.adapterId.LowPart, c.Path.sourceInfo.adapterId.HighPart))).ToList();
        }

        int pairCount = Math.Min(vddCandidates.Count, targetsToMirror.Count);
        var chosenPhysicalTargets = targetsToMirror.Take(pairCount).ToList();
        var plan = DisplayLayoutCalculator.ComputeMultiMirrorLayout(
            baselinePhysicals,
            chosenPhysicalTargets.Select(t => t.DevicePath).ToList());

        if (plan.MirrorSlots.Count == 0)
        {
            error = "Could not build multi-mirror display layout.";
            return false;
        }

        pairCount = Math.Min(vddCandidates.Count, plan.MirrorSlots.Count);
        int distinctVddAdapters = vddCandidates
            .Take(pairCount)
            .Select(c => (c.Path.sourceInfo.adapterId.LowPart, c.Path.sourceInfo.adapterId.HighPart))
            .Distinct()
            .Count();
        bool allSelectedOnSameDgpu = pairCount > 1 &&
                                     dgpuLuids.Count > 0 &&
                                     vddCandidates.Take(pairCount).All(c =>
                                         dgpuLuids.Contains((c.Path.sourceInfo.adapterId.LowPart, c.Path.sourceInfo.adapterId.HighPart)));
        // When multiple virtual outputs render on the same dGPU (e.g., two split RTX adapters),
        // running mixed refresh rates (144Hz + 60Hz) causes DWM's single render-GPU compositor to halve
        // the 144Hz display to 72fps whenever the 60Hz display animates. Unify to max Hz (144->60Hz paced).
        bool isolatedVddAdapters = pairCount <= 1 ||
                                   (unifyMultiMonitorRefreshOverride == false) ||
                                   (distinctVddAdapters >= pairCount && !allSelectedOnSameDgpu && unifyMultiMonitorRefreshOverride != true);
        uint unifiedVirtualHz = DisplayLayoutCalculator.ComputeUnifiedVirtualRefreshHz(plan.MirrorSlots.Take(pairCount).ToList());
        var mirrorPairs = new List<MirrorPairRecord>(pairCount);
        var dpiTargets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hzTargets = new Dictionary<string, (uint Width, uint Height, uint RefreshHz)>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < pairCount; i++)
        {
            string vddPathStr = vddCandidates[i].TargetName.monitorDevicePath ?? "";
            var slot = plan.MirrorSlots[i];
            uint desiredVddHz = DisplayLayoutCalculator.ComputeTargetVirtualRefreshHz(
                slot.RefreshHz, unifiedVirtualHz, isolatedVddAdapters);
            mirrorPairs.Add(new MirrorPairRecord(vddPathStr, slot.PhysicalDevicePath));
            if (!string.IsNullOrEmpty(vddPathStr))
            {
                dpiTargets[vddPathStr] = slot.DpiPercent;
                hzTargets[vddPathStr] = (slot.Width, slot.Height, desiredVddHz);
            }
        }

        snapshot = new DisplaySnapshot
        {
            TimestampUtc = DateTime.UtcNow,
            GhostModeActive = true,
            PhysicalPrimaryDevicePath = physPrimary.DevicePath,
            PhysicalPrimaryWidth = physPrimary.Width,
            PhysicalPrimaryHeight = physPrimary.Height,
            PhysicalPrimaryRefreshNum = physPrimary.RefreshNum,
            PhysicalPrimaryRefreshDen = physPrimary.RefreshDen,
            PhysicalPrimaryDpiPercent = physPrimary.DpiPercent,
            PhysicalMonitors = baselinePhysicals.ToList(),
            MirrorPairs = mirrorPairs,
            IsMultiMirror = pairCount > 1
        };
        _store.SaveRestoreSnapshot(snapshot);

        var newPaths = new List<CcdNative.DISPLAYCONFIG_PATH_INFO>();
        var newModes = new List<CcdNative.DISPLAYCONFIG_MODE_INFO>();
        var usedSources = new HashSet<DisplayLayoutCalculator.SourceKey>();

        // 1. Add active Ghost VDD paths with full target video signal timing so SetDisplayConfig succeeds in 1 shot
        for (int i = 0; i < pairCount; i++)
        {
            var slot = plan.MirrorSlots[i];
            uint desiredVddHz = DisplayLayoutCalculator.ComputeTargetVirtualRefreshHz(
                slot.RefreshHz, unifiedVirtualHz, isolatedVddAdapters);
            AddVddPathAndModes(
                vddCandidates[i].Path,
                slot.VddX,
                slot.VddY,
                slot.Width,
                slot.Height,
                desiredVddHz,
                slot.Rotation,
                activeModes,
                usedSources,
                newPaths,
                newModes);
        }

        // 2. Keep unmirrored native monitors in place and park mirrored physical panels right of the interactive edge
        var slotByPhys = plan.MirrorSlots.ToDictionary(s => s.PhysicalDevicePath, s => s, StringComparer.OrdinalIgnoreCase);
        var nativeByPhys = plan.NativePhysicals.ToDictionary(n => n.PhysicalDevicePath, n => n, StringComparer.OrdinalIgnoreCase);
        var baselineByPath = baselinePhysicals.ToDictionary(b => b.DevicePath, b => b, StringComparer.OrdinalIgnoreCase);
        var addedPhysPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vddAdapterLuids = CollectIndirectVddAdapterLuids(activePaths, allPaths, adapterCache);

        var activePhysEntries = new List<(CcdNative.DISPLAYCONFIG_PATH_INFO Path, string PhysKey)>();
        foreach (var ap in activePaths)
        {
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (IsVddTarget(tgt)) continue;
            string physKey = tgt.monitorDevicePath ?? "";
            if (!string.IsNullOrEmpty(physKey))
                activePhysEntries.Add((ap, physKey));
        }

        // Process monitors whose active SourceId already matches their baseline SourceId first
        activePhysEntries = activePhysEntries
            .OrderByDescending(e => baselineByPath.TryGetValue(e.PhysKey, out var b) &&
                                    b.SourceId == e.Path.sourceInfo.id &&
                                    b.SourceAdapterLow == e.Path.sourceInfo.adapterId.LowPart ? 1 : 0)
            .ToList();

        foreach (var (ap, physKey) in activePhysEntries)
        {
            if (!addedPhysPaths.Add(physKey)) continue;

            int posX = 0, posY = 0;
            if (slotByPhys.TryGetValue(physKey, out var slot))
            {
                posX = slot.ParkedPhysicalX;
                posY = slot.ParkedPhysicalY;
            }
            else if (nativeByPhys.TryGetValue(physKey, out var nat))
            {
                posX = nat.X;
                posY = nat.Y;
            }

            baselineByPath.TryGetValue(physKey, out var baseMon);
            if (DisplayLayoutCalculator.IsVirtualCloneProxyPath(
                    ap.sourceInfo.adapterId.LowPart,
                    ap.sourceInfo.adapterId.HighPart,
                    ap.targetInfo.adapterId.LowPart,
                    ap.targetInfo.adapterId.HighPart,
                    vddAdapterLuids))
            {
                var realPath = FindRealPhysicalPath(allPaths, vddAdapterLuids, baseMon, physKey);
                if (!realPath.HasValue ||
                    !AddPhysicalPathAndModes(
                        realPath.Value,
                        baseMon,
                        posX,
                        posY,
                        Array.Empty<CcdNative.DISPLAYCONFIG_MODE_INFO>(),
                        allPaths,
                        usedSources,
                        newPaths,
                        newModes))
                {
                    addedPhysPaths.Remove(physKey);
                }
                continue;
            }

            if (!AddPhysicalPathAndModes(
                    ap,
                    baseMon,
                    posX,
                    posY,
                    activeModes,
                    allPaths,
                    usedSources,
                    newPaths,
                    newModes))
            {
                addedPhysPaths.Remove(physKey);
            }
        }

        // Recover any baseline physical display temporarily deactivated by Windows PnP during adapter split
        foreach (var baseMon in baselinePhysicals)
        {
            if (string.IsNullOrEmpty(baseMon.DevicePath) || addedPhysPaths.Contains(baseMon.DevicePath))
                continue;

            var inactiveMatch = FindRealPhysicalPath(allPaths, vddAdapterLuids, baseMon, baseMon.DevicePath);
            if (!inactiveMatch.HasValue) continue;

            int posX = 0, posY = 0;
            if (slotByPhys.TryGetValue(baseMon.DevicePath, out var slot))
            {
                posX = slot.ParkedPhysicalX;
                posY = slot.ParkedPhysicalY;
            }
            else if (nativeByPhys.TryGetValue(baseMon.DevicePath, out var nat))
            {
                posX = nat.X;
                posY = nat.Y;
            }

            if (AddPhysicalPathAndModes(
                    inactiveMatch.Value,
                    baseMon,
                    posX,
                    posY,
                    Array.Empty<CcdNative.DISPLAYCONFIG_MODE_INFO>(),
                    allPaths,
                    usedSources,
                    newPaths,
                    newModes))
            {
                addedPhysPaths.Add(baseMon.DevicePath);
            }
        }

        NormalizeSourceModeOrigins(newPaths, newModes);

        uint sdcFlags = CcdNative.SDC_APPLY | CcdNative.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                        CcdNative.SDC_ALLOW_CHANGES | CcdNative.SDC_SAVE_TO_DATABASE;

        int rc = ApplyConfigWithProgressiveFallback(newPaths, newModes, vddPrefixCount: pairCount, sdcFlags, "activate");
        long sdcMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();
        if (rc != 0)
        {
            snapshot.GhostModeActive = false;
            _store.SaveRestoreSnapshot(snapshot);
            error = $"SetDisplayConfig failed with error code {rc}.";
            return false;
        }

        Thread.Sleep(50);
        long settleMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();

        SyncVddDpis(dpiTargets);
        long dpiMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();

        EnsureVddRefreshRates(hzTargets);
        long hzMs = swPhase.ElapsedMilliseconds;

        AppLogger.Info("Timing", $"ActivateGhostMultiMirror total={swTotal.ElapsedMilliseconds}ms (query={queryMs}ms, sdc={sdcMs}ms, settle={settleMs}ms, dpi={dpiMs}ms, hzVerify={hzMs}ms)");
        return true;
    }

    public bool ActivateGhostPrimary(out DisplaySnapshot? snapshot, out string error)
    {
        var topo = InspectTopology();
        if (!topo.HasVddPath)
        {
            snapshot = null;
            error = "Virtual Display Driver output (VDD by MTT) was not detected.";
            return false;
        }

        var targets = DisplayLayoutCalculator.SelectMonitorsToMirror(topo.PhysicalSnapshots, mirrorAllIgpu: false);
        return ActivateGhostMultiMirror(topo.PhysicalSnapshots, targets, out snapshot, out error);
    }

    public bool RestorePhysicalPrimary(DisplaySnapshot? snapshot, bool detachVdd, out string error)
    {
        error = "";
        var swTotal = Stopwatch.StartNew();
        var swPhase = Stopwatch.StartNew();

        if (!TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out var activeModes))
        {
            error = "QueryDisplayConfig failed during restore.";
            return false;
        }

        TryQueryPaths(CcdNative.QDC_ALL_PATHS, out var allPaths, out _);
        var adapterCache = new Dictionary<(uint Low, int High), string>();
        DissolveActiveVddClonesIfNeeded(ref activePaths, ref activeModes, ref allPaths, adapterCache);
        long queryMs = swPhase.ElapsedMilliseconds;
        swPhase.Restart();

        // Build live physical snapshots directly from activePaths/activeModes to avoid redundant InspectTopology() queries
        var livePhysicals = new List<PhysicalMonitorSnapshot>();
        for (int i = 0; i < activePaths.Length; i++)
        {
            var ap = activePaths[i];
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (IsVddTarget(tgt)) continue;
            string dp = tgt.monitorDevicePath ?? "";
            if (string.IsNullOrEmpty(dp)) continue;
            var sm = GetSourceMode(ap, activeModes);
            var tm = GetTargetMode(ap, activeModes);
            livePhysicals.Add(new PhysicalMonitorSnapshot
            {
                DevicePath = dp,
                FriendlyName = tgt.monitorFriendlyDeviceName ?? "",
                SourceAdapterLow = ap.sourceInfo.adapterId.LowPart,
                SourceAdapterHigh = ap.sourceInfo.adapterId.HighPart,
                SourceId = ap.sourceInfo.id,
                TargetAdapterLow = ap.targetInfo.adapterId.LowPart,
                TargetAdapterHigh = ap.targetInfo.adapterId.HighPart,
                TargetId = ap.targetInfo.id,
                RelativeX = sm.position.x,
                RelativeY = sm.position.y,
                Width = sm.width,
                Height = sm.height,
                RefreshNum = tm.targetVideoSignalInfo.vSyncFreq.Numerator,
                RefreshDen = tm.targetVideoSignalInfo.vSyncFreq.Denominator,
                IsInternal = tgt.outputTechnology == CcdNative.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL,
                Rotation = ap.targetInfo.rotation == 0 ? 1u : ap.targetInfo.rotation
            });
        }

        string primaryPath = !string.IsNullOrEmpty(snapshot?.PhysicalPrimaryDevicePath)
            ? snapshot.PhysicalPrimaryDevicePath
            : (livePhysicals.FirstOrDefault(p => p.IsInternal)
               ?? livePhysicals.FirstOrDefault(p => p.RelativeX == 0 && p.RelativeY == 0)
               ?? livePhysicals.FirstOrDefault())?.DevicePath ?? "";

        // Always prefer the pre-Ghost snapshot coordinates so non-trivial multi-monitor arrangements
        // (left, top, vertically offset) return to their exact original positions instead of parked slots.
        IReadOnlyList<DisplayLayoutCalculator.PositionedMonitor> restoredLayout;
        if (snapshot?.PhysicalMonitors.Count > 0)
        {
            restoredLayout = DisplayLayoutCalculator.ComputePhysicalRestoreLayout(snapshot.PhysicalMonitors, primaryPath);
        }
        else if (livePhysicals.Count > 0)
        {
            restoredLayout = DisplayLayoutCalculator.ComputePhysicalRestoreLayout(livePhysicals, primaryPath);
        }
        else
        {
            error = "No physical monitor records available to restore.";
            return false;
        }

        var posByPath = restoredLayout.ToDictionary(x => x.DevicePath, x => x, StringComparer.OrdinalIgnoreCase);

        // If any new physical monitor appeared while Ghost Mode was active, append it cleanly to the right
        int maxRestoredRight = 0;
        var sourceMonitorsForSize = snapshot?.PhysicalMonitors.Count > 0 ? snapshot.PhysicalMonitors : livePhysicals;
        foreach (var m in sourceMonitorsForSize)
        {
            if (posByPath.TryGetValue(m.DevicePath, out var p))
                maxRestoredRight = Math.Max(maxRestoredRight, p.X + (int)m.Width);
        }
        foreach (var live in livePhysicals)
        {
            if (!posByPath.ContainsKey(live.DevicePath))
            {
                posByPath[live.DevicePath] = new DisplayLayoutCalculator.PositionedMonitor(live.DevicePath, maxRestoredRight, 0);
                maxRestoredRight += (int)live.Width;
            }
        }

        var newPaths = new List<CcdNative.DISPLAYCONFIG_PATH_INFO>();
        var newModes = new List<CcdNative.DISPLAYCONFIG_MODE_INFO>();
        var usedSources = new HashSet<DisplayLayoutCalculator.SourceKey>();
        int parkedVddLeft = 0;

        foreach (var ap in activePaths)
        {
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (!IsVddTarget(tgt) || detachVdd) continue;

            var srcKey = new DisplayLayoutCalculator.SourceKey(
                ap.sourceInfo.adapterId.LowPart,
                ap.sourceInfo.adapterId.HighPart,
                ap.sourceInfo.id);
            if (!usedSources.Add(srcKey)) continue;

            var vddCopy = ap;
            vddCopy.flags = CcdNative.DISPLAYCONFIG_PATH_ACTIVE;
            vddCopy.sourceInfo.statusFlags = 0;
            if (ap.sourceInfo.modeInfoIdx < activeModes.Length)
            {
                var smCopy = activeModes[ap.sourceInfo.modeInfoIdx];
                int vddW = (int)Math.Max(800u, smCopy.sourceMode.width);
                parkedVddLeft -= vddW;
                smCopy.sourceMode.position = new CcdNative.POINTL { x = parkedVddLeft, y = 0 };
                vddCopy.sourceInfo.modeInfoIdx = (uint)newModes.Count;
                newModes.Add(smCopy);
            }
            if (ap.targetInfo.modeInfoIdx < activeModes.Length)
            {
                vddCopy.targetInfo.modeInfoIdx = (uint)newModes.Count;
                newModes.Add(activeModes[ap.targetInfo.modeInfoIdx]);
            }
            newPaths.Add(vddCopy);
        }

        var baselineByPath = sourceMonitorsForSize.ToDictionary(b => b.DevicePath, b => b, StringComparer.OrdinalIgnoreCase);
        var addedPhysPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vddAdapterLuids = CollectIndirectVddAdapterLuids(activePaths, allPaths, adapterCache);

        foreach (var ap in activePaths)
        {
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (IsVddTarget(tgt)) continue;
            string physKey = tgt.monitorDevicePath ?? "";
            if (string.IsNullOrEmpty(physKey) || !addedPhysPaths.Add(physKey)) continue;

            int posX = 0, posY = 0;
            if (posByPath.TryGetValue(physKey, out var pos))
            {
                posX = pos.X;
                posY = pos.Y;
            }
            baselineByPath.TryGetValue(physKey, out var baseMon);

            if (DisplayLayoutCalculator.IsVirtualCloneProxyPath(
                    ap.sourceInfo.adapterId.LowPart,
                    ap.sourceInfo.adapterId.HighPart,
                    ap.targetInfo.adapterId.LowPart,
                    ap.targetInfo.adapterId.HighPart,
                    vddAdapterLuids))
            {
                var realPath = FindRealPhysicalPath(allPaths, vddAdapterLuids, baseMon, physKey);
                if (!realPath.HasValue ||
                    !AddPhysicalPathAndModes(
                        realPath.Value,
                        baseMon,
                        posX,
                        posY,
                        Array.Empty<CcdNative.DISPLAYCONFIG_MODE_INFO>(),
                        allPaths,
                        usedSources,
                        newPaths,
                        newModes))
                {
                    addedPhysPaths.Remove(physKey);
                }
                continue;
            }

            if (!AddPhysicalPathAndModes(
                    ap,
                    baseMon,
                    posX,
                    posY,
                    activeModes,
                    allPaths,
                    usedSources,
                    newPaths,
                    newModes))
            {
                addedPhysPaths.Remove(physKey);
            }
        }

        foreach (var baseMon in sourceMonitorsForSize)
        {
            if (string.IsNullOrEmpty(baseMon.DevicePath) || !addedPhysPaths.Add(baseMon.DevicePath))
                continue;

            var realPath = FindRealPhysicalPath(allPaths, vddAdapterLuids, baseMon, baseMon.DevicePath);
            if (!realPath.HasValue)
            {
                addedPhysPaths.Remove(baseMon.DevicePath);
                continue;
            }

            int posX = 0, posY = 0;
            if (posByPath.TryGetValue(baseMon.DevicePath, out var pos))
            {
                posX = pos.X;
                posY = pos.Y;
            }

            if (!AddPhysicalPathAndModes(
                    realPath.Value,
                    baseMon,
                    posX,
                    posY,
                    Array.Empty<CcdNative.DISPLAYCONFIG_MODE_INFO>(),
                    allPaths,
                    usedSources,
                    newPaths,
                    newModes))
            {
                addedPhysPaths.Remove(baseMon.DevicePath);
            }
        }

        if (newPaths.Count == 0)
        {
            error = "Cannot restore zero physical display paths.";
            return false;
        }

        NormalizeSourceModeOrigins(newPaths, newModes);

        uint sdcFlags = CcdNative.SDC_APPLY | CcdNative.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                        CcdNative.SDC_ALLOW_CHANGES | CcdNative.SDC_SAVE_TO_DATABASE;

        int rc = ApplyConfigWithProgressiveFallback(newPaths, newModes, vddPrefixCount: 0, sdcFlags, "restore");
        if (rc != 0)
        {
            AppLogger.Warn("Topology", $"Restore attempt failed rc={rc}; trying mode-less supplied paths");
            var barePaths = newPaths.ToArray();
            for (int i = 0; i < barePaths.Length; i++)
            {
                barePaths[i].flags = CcdNative.DISPLAYCONFIG_PATH_ACTIVE;
                barePaths[i].sourceInfo.statusFlags = 0;
                barePaths[i].sourceInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                barePaths[i].targetInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                barePaths[i].targetInfo.refreshRate = default;
            }
            rc = CcdNative.SetDisplayConfig((uint)barePaths.Length, barePaths, 0, null, sdcFlags);
            if (rc == 0)
                AppLogger.Info("Topology", $"SetDisplayConfig (restore mode-less) succeeded cleanly (paths={barePaths.Length})");
        }
        if (rc != 0)
        {
            AppLogger.Warn("Topology", $"Mode-less restore failed rc={rc}; falling back to SDC_APPLY_TOPOLOGY_EXTEND");
            rc = CcdNative.SetDisplayConfig(0, null, 0, null, CcdNative.SDC_APPLY_TOPOLOGY_EXTEND);
            if (rc != 0)
            {
                AppLogger.Warn("Topology", $"SDC_APPLY_TOPOLOGY_EXTEND failed rc={rc}; falling back to SDC_APPLY_TOPOLOGY_INTERNAL");
                rc = CcdNative.SetDisplayConfig(0, null, 0, null, CcdNative.SDC_APPLY_TOPOLOGY_INTERNAL);
            }
            if (rc == 0)
            {
                AppLogger.Info("Topology", "SetDisplayConfig (restore topology fallback) succeeded cleanly");
                if (detachVdd)
                    TryBestEffortDetachVddAfterTopologyFallback();
            }
        }

        long sdcMs = swPhase.ElapsedMilliseconds;
        AppLogger.Info("Timing", $"RestorePhysicalPrimary detachVdd={detachVdd} rc={rc} total={swTotal.ElapsedMilliseconds}ms (query={queryMs}ms, sdc={sdcMs}ms)");
        if (rc != 0)
        {
            error = $"SetDisplayConfig restore failed with code {rc}.";
            return false;
        }

        _store.MarkGhostInactiveInSnapshot();
        return true;
    }

    private static void AddVddPathAndModes(
        CcdNative.DISPLAYCONFIG_PATH_INFO templatePath,
        int posX,
        int posY,
        uint width,
        uint height,
        uint desiredVddHz,
        uint rotation,
        CcdNative.DISPLAYCONFIG_MODE_INFO[] activeModes,
        HashSet<DisplayLayoutCalculator.SourceKey> usedSources,
        List<CcdNative.DISPLAYCONFIG_PATH_INFO> newPaths,
        List<CcdNative.DISPLAYCONFIG_MODE_INFO> newModes)
    {
        var vdd = templatePath;
        bool wasActiveVdd = (vdd.flags & CcdNative.DISPLAYCONFIG_PATH_ACTIVE) != 0;
        uint origTgtModeIdx = vdd.targetInfo.modeInfoIdx;

        vdd.flags = CcdNative.DISPLAYCONFIG_PATH_ACTIVE;
        vdd.sourceInfo.statusFlags = 0;
        vdd.targetInfo.rotation = rotation == 0 ? 1u : rotation;
        if (vdd.targetInfo.scaling == 0)
            vdd.targetInfo.scaling = CcdNative.DISPLAYCONFIG_SCALING_PREFERRED;

        var vddSrcMode = new CcdNative.DISPLAYCONFIG_MODE_INFO
        {
            infoType = CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE,
            id = vdd.sourceInfo.id,
            adapterId = vdd.sourceInfo.adapterId,
            sourceMode = new CcdNative.DISPLAYCONFIG_SOURCE_MODE
            {
                width = width,
                height = height,
                pixelFormat = CcdNative.DISPLAYCONFIG_PIXELFORMAT_32BPP,
                position = new CcdNative.POINTL { x = posX, y = posY }
            }
        };
        vdd.sourceInfo.modeInfoIdx = (uint)newModes.Count;
        newModes.Add(vddSrcMode);

        CcdNative.DISPLAYCONFIG_MODE_INFO vddTgtMode;
        if (wasActiveVdd &&
            origTgtModeIdx < activeModes.Length &&
            activeModes[origTgtModeIdx].infoType == CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET &&
            activeModes[origTgtModeIdx].id == vdd.targetInfo.id &&
            activeModes[origTgtModeIdx].adapterId.LowPart == vdd.targetInfo.adapterId.LowPart &&
            activeModes[origTgtModeIdx].adapterId.HighPart == vdd.targetInfo.adapterId.HighPart &&
            activeModes[origTgtModeIdx].targetMode.targetVideoSignalInfo.activeSize.cx == width &&
            activeModes[origTgtModeIdx].targetMode.targetVideoSignalInfo.activeSize.cy == height)
        {
            vddTgtMode = activeModes[origTgtModeIdx];
            var sig = vddTgtMode.targetMode.targetVideoSignalInfo;
            uint curHz = DisplayLayoutCalculator.ComputeRoundedRefreshHz(sig.vSyncFreq.Numerator, sig.vSyncFreq.Denominator);
            if (curHz != desiredVddHz)
            {
                uint totW = sig.totalSize.cx > 0 ? sig.totalSize.cx : width;
                uint totH = sig.totalSize.cy > 0 ? sig.totalSize.cy : height;
                var (hSyncNum, pixelRate) = DisplayLayoutCalculator.ComputeSyntheticIddSignalTiming(totW, totH, desiredVddHz);
                sig.vSyncFreq = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = desiredVddHz, Denominator = 1u };
                if (hSyncNum > 0)
                    sig.hSyncFreq = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = hSyncNum, Denominator = 1u };
                if (pixelRate > 0)
                    sig.pixelRate = pixelRate;
                vddTgtMode.targetMode.targetVideoSignalInfo = sig;
            }
        }
        else
        {
            var (hSyncNum, pixelRate) = DisplayLayoutCalculator.ComputeSyntheticIddSignalTiming(
                width, height, desiredVddHz);
            vddTgtMode = new CcdNative.DISPLAYCONFIG_MODE_INFO
            {
                infoType = CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET,
                id = vdd.targetInfo.id,
                adapterId = vdd.targetInfo.adapterId,
                targetMode = new CcdNative.DISPLAYCONFIG_TARGET_MODE
                {
                    targetVideoSignalInfo = new CcdNative.DISPLAYCONFIG_VIDEO_SIGNAL_INFO
                    {
                        pixelRate = pixelRate,
                        hSyncFreq = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = hSyncNum, Denominator = 1u },
                        vSyncFreq = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = desiredVddHz, Denominator = 1u },
                        activeSize = new CcdNative.DISPLAYCONFIG_2DREGION { cx = width, cy = height },
                        totalSize = new CcdNative.DISPLAYCONFIG_2DREGION { cx = width, cy = height },
                        videoStandard = CcdNative.DISPLAYCONFIG_VIDEO_STANDARD_IDD_OTHER,
                        scanLineOrdering = CcdNative.DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE
                    }
                }
            };
        }

        vdd.targetInfo.modeInfoIdx = (uint)newModes.Count;
        newModes.Add(vddTgtMode);
        vdd.targetInfo.scanLineOrdering = vddTgtMode.targetMode.targetVideoSignalInfo.scanLineOrdering > 0
            ? vddTgtMode.targetMode.targetVideoSignalInfo.scanLineOrdering
            : CcdNative.DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
        vdd.targetInfo.refreshRate = vddTgtMode.targetMode.targetVideoSignalInfo.vSyncFreq;

        usedSources.Add(new DisplayLayoutCalculator.SourceKey(
            vdd.sourceInfo.adapterId.LowPart,
            vdd.sourceInfo.adapterId.HighPart,
            vdd.sourceInfo.id));
        newPaths.Add(vdd);
    }

    private bool AddPhysicalPathAndModes(
        CcdNative.DISPLAYCONFIG_PATH_INFO ap,
        PhysicalMonitorSnapshot? baseMon,
        int posX,
        int posY,
        CcdNative.DISPLAYCONFIG_MODE_INFO[] activeModes,
        CcdNative.DISPLAYCONFIG_PATH_INFO[] allPaths,
        HashSet<DisplayLayoutCalculator.SourceKey> usedSources,
        List<CcdNative.DISPLAYCONFIG_PATH_INFO> newPaths,
        List<CcdNative.DISPLAYCONFIG_MODE_INFO> newModes)
    {
        var curKey = new DisplayLayoutCalculator.SourceKey(
            ap.sourceInfo.adapterId.LowPart,
            ap.sourceInfo.adapterId.HighPart,
            ap.sourceInfo.id);

        DisplayLayoutCalculator.SourceKey? prefKey = baseMon != null &&
            baseMon.SourceAdapterLow == ap.targetInfo.adapterId.LowPart &&
            baseMon.SourceAdapterHigh == ap.targetInfo.adapterId.HighPart
            ? new DisplayLayoutCalculator.SourceKey(baseMon.SourceAdapterLow, baseMon.SourceAdapterHigh, baseMon.SourceId)
            : null;

        var candidates = FindCandidateSourcesForTarget(allPaths, ap.targetInfo.adapterId, ap.targetInfo.id);
        var (chosenSrc, reassigned) = DisplayLayoutCalculator.ResolveDistinctSourceKey(curKey, prefKey, candidates, usedSources);

        foreach (var existing in newPaths)
        {
            if (existing.sourceInfo.adapterId.LowPart == chosenSrc.AdapterLow &&
                existing.sourceInfo.adapterId.HighPart == chosenSrc.AdapterHigh &&
                existing.sourceInfo.id == chosenSrc.SourceId)
            {
                AppLogger.Warn("Topology", $"Skipping duplicate source ({chosenSrc.AdapterLow},{chosenSrc.SourceId}) for target ({ap.targetInfo.adapterId.LowPart},{ap.targetInfo.id})");
                return false;
            }
        }

        var pathCopy = ap;
        pathCopy.flags = CcdNative.DISPLAYCONFIG_PATH_ACTIVE;
        pathCopy.sourceInfo.statusFlags = 0;
        pathCopy.sourceInfo.adapterId = new CcdNative.LUID
        {
            LowPart = chosenSrc.AdapterLow,
            HighPart = chosenSrc.AdapterHigh
        };
        pathCopy.sourceInfo.id = chosenSrc.SourceId;

        CcdNative.DISPLAYCONFIG_MODE_INFO smCopy;
        if (ap.sourceInfo.modeInfoIdx < activeModes.Length)
        {
            smCopy = activeModes[ap.sourceInfo.modeInfoIdx];
        }
        else
        {
            smCopy = new CcdNative.DISPLAYCONFIG_MODE_INFO
            {
                infoType = CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE,
                sourceMode = new CcdNative.DISPLAYCONFIG_SOURCE_MODE
                {
                    width = baseMon?.Width > 0 ? baseMon.Width : 1920u,
                    height = baseMon?.Height > 0 ? baseMon.Height : 1080u,
                    pixelFormat = CcdNative.DISPLAYCONFIG_PIXELFORMAT_32BPP
                }
            };
        }

        smCopy.infoType = CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE;
        smCopy.id = chosenSrc.SourceId;
        smCopy.adapterId = pathCopy.sourceInfo.adapterId;

        if (baseMon != null && baseMon.Width > 0 && baseMon.Height > 0 &&
            (reassigned || smCopy.sourceMode.width != baseMon.Width || smCopy.sourceMode.height != baseMon.Height))
        {
            smCopy.sourceMode.width = baseMon.Width;
            smCopy.sourceMode.height = baseMon.Height;
            reassigned = true;
        }

        smCopy.sourceMode.position = new CcdNative.POINTL { x = posX, y = posY };
        pathCopy.sourceInfo.modeInfoIdx = (uint)newModes.Count;
        newModes.Add(smCopy);

        if (!reassigned && ap.targetInfo.modeInfoIdx < activeModes.Length)
        {
            pathCopy.targetInfo.modeInfoIdx = (uint)newModes.Count;
            newModes.Add(activeModes[ap.targetInfo.modeInfoIdx]);
        }
        else
        {
            pathCopy.targetInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            pathCopy.targetInfo.refreshRate = default;
            if (baseMon != null && baseMon.Rotation > 0)
                pathCopy.targetInfo.rotation = baseMon.Rotation;
        }

        newPaths.Add(pathCopy);
        return true;
    }

    private static IReadOnlyList<DisplayLayoutCalculator.SourceKey> FindCandidateSourcesForTarget(
        CcdNative.DISPLAYCONFIG_PATH_INFO[] allPaths,
        CcdNative.LUID targetAdapterId,
        uint targetId)
    {
        var list = new List<DisplayLayoutCalculator.SourceKey>();
        var seen = new HashSet<DisplayLayoutCalculator.SourceKey>();

        foreach (var p in allPaths)
        {
            if (p.targetInfo.id == targetId &&
                p.targetInfo.adapterId.LowPart == targetAdapterId.LowPart &&
                p.targetInfo.adapterId.HighPart == targetAdapterId.HighPart)
            {
                var key = new DisplayLayoutCalculator.SourceKey(
                    p.sourceInfo.adapterId.LowPart,
                    p.sourceInfo.adapterId.HighPart,
                    p.sourceInfo.id);
                if (seen.Add(key))
                    list.Add(key);
            }
        }

        return list;
    }

    private static CcdNative.DISPLAYCONFIG_PATH_INFO? FindRealPhysicalPath(
        CcdNative.DISPLAYCONFIG_PATH_INFO[] allPaths,
        ISet<(uint Low, int High)> vddAdapterLuids,
        PhysicalMonitorSnapshot? baseMon,
        string physDevicePath)
    {
        if (baseMon != null &&
            baseMon.TargetAdapterLow != 0 &&
            !vddAdapterLuids.Contains((baseMon.TargetAdapterLow, baseMon.TargetAdapterHigh)))
        {
            CcdNative.DISPLAYCONFIG_PATH_INFO? exact = null;
            foreach (var p in allPaths)
            {
                if (!p.targetInfo.targetAvailable) continue;
                if (DisplayLayoutCalculator.IsVirtualCloneProxyPath(
                        p.sourceInfo.adapterId.LowPart,
                        p.sourceInfo.adapterId.HighPart,
                        p.targetInfo.adapterId.LowPart,
                        p.targetInfo.adapterId.HighPart,
                        vddAdapterLuids))
                {
                    continue;
                }

                if (p.targetInfo.adapterId.LowPart == baseMon.TargetAdapterLow &&
                    p.targetInfo.adapterId.HighPart == baseMon.TargetAdapterHigh &&
                    p.targetInfo.id == baseMon.TargetId)
                {
                    if (p.sourceInfo.id == baseMon.SourceId)
                        return p;
                    if (!exact.HasValue || p.sourceInfo.id < exact.Value.sourceInfo.id)
                        exact = p;
                }
            }
            if (exact.HasValue)
                return exact;
        }

        CcdNative.DISPLAYCONFIG_PATH_INFO? byDevicePath = null;
        foreach (var p in allPaths)
        {
            if (!p.targetInfo.targetAvailable) continue;
            if (DisplayLayoutCalculator.IsVirtualCloneProxyPath(
                    p.sourceInfo.adapterId.LowPart,
                    p.sourceInfo.adapterId.HighPart,
                    p.targetInfo.adapterId.LowPart,
                    p.targetInfo.adapterId.HighPart,
                    vddAdapterLuids))
            {
                continue;
            }

            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            if (!IsVddTarget(tgt) &&
                string.Equals(tgt.monitorDevicePath, physDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                if (!byDevicePath.HasValue || p.sourceInfo.id < byDevicePath.Value.sourceInfo.id)
                    byDevicePath = p;
            }
        }
        return byDevicePath;
    }

    private int ApplyConfigWithProgressiveFallback(
        List<CcdNative.DISPLAYCONFIG_PATH_INFO> paths,
        List<CcdNative.DISPLAYCONFIG_MODE_INFO> modes,
        int vddPrefixCount,
        uint sdcFlags,
        string context)
    {
        var swSdc = Stopwatch.StartNew();
        var pathArr = paths.ToArray();
        var modeArr = modes.ToArray();
        int rc = CcdNative.SetDisplayConfig((uint)pathArr.Length, pathArr, (uint)modeArr.Length, modeArr, sdcFlags);

        if (rc == 0)
        {
            AppLogger.Info("Topology", $"SetDisplayConfig ({context}) succeeded on attempt 1 in {swSdc.ElapsedMilliseconds}ms (paths={pathArr.Length})");
            return rc;
        }

        if (vddPrefixCount > 0)
        {
            AppLogger.Warn("Topology", $"SetDisplayConfig ({context}) attempt 1 failed rc={rc}; trying compact relaxed VDD timings");
            var pathArr2 = (CcdNative.DISPLAYCONFIG_PATH_INFO[])pathArr.Clone();
            var modes2 = new List<CcdNative.DISPLAYCONFIG_MODE_INFO>(modeArr.Length);
            int limit = Math.Min(vddPrefixCount, pathArr2.Length);

            for (int i = 0; i < pathArr2.Length; i++)
            {
                uint srcIdx = pathArr2[i].sourceInfo.modeInfoIdx;
                if (srcIdx < modeArr.Length && modeArr[srcIdx].infoType == CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
                {
                    pathArr2[i].sourceInfo.modeInfoIdx = (uint)modes2.Count;
                    modes2.Add(modeArr[srcIdx]);
                }
                else
                {
                    pathArr2[i].sourceInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                }

                if (i < limit)
                {
                    pathArr2[i].targetInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    pathArr2[i].targetInfo.refreshRate = default;
                    pathArr2[i].targetInfo.scaling = CcdNative.DISPLAYCONFIG_SCALING_PREFERRED;
                    pathArr2[i].targetInfo.scanLineOrdering = 0;
                }
                else
                {
                    uint tgtIdx = pathArr2[i].targetInfo.modeInfoIdx;
                    if (tgtIdx < modeArr.Length && modeArr[tgtIdx].infoType == CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET)
                    {
                        pathArr2[i].targetInfo.modeInfoIdx = (uint)modes2.Count;
                        modes2.Add(modeArr[tgtIdx]);
                    }
                    else
                    {
                        pathArr2[i].targetInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    }
                }
            }

            var modeArr2 = modes2.ToArray();
            rc = CcdNative.SetDisplayConfig((uint)pathArr2.Length, pathArr2, (uint)modeArr2.Length, modeArr2, sdcFlags);
            if (rc == 0)
            {
                AppLogger.Info("Topology", $"SetDisplayConfig ({context}) succeeded on attempt 2 in {swSdc.ElapsedMilliseconds}ms (paths={pathArr2.Length})");
                return rc;
            }
        }

        AppLogger.Warn("Topology", $"SetDisplayConfig ({context}) attempt 2 failed rc={rc}; trying compact source-only modes");
        // Attempt 3: Strip all target modes and rebuild compact source-only mode array (no unused modes)
        var sourceOnlyModes = new List<CcdNative.DISPLAYCONFIG_MODE_INFO>(pathArr.Length);
        for (int i = 0; i < pathArr.Length; i++)
        {
            uint srcIdx = pathArr[i].sourceInfo.modeInfoIdx;
            if (srcIdx < modeArr.Length && modeArr[srcIdx].infoType == CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
            {
                pathArr[i].sourceInfo.modeInfoIdx = (uint)sourceOnlyModes.Count;
                sourceOnlyModes.Add(modeArr[srcIdx]);
            }
            else
            {
                pathArr[i].sourceInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            }
            pathArr[i].targetInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            pathArr[i].targetInfo.refreshRate = default;
        }
        var srcModeArr = sourceOnlyModes.ToArray();
        rc = CcdNative.SetDisplayConfig((uint)pathArr.Length, pathArr, (uint)srcModeArr.Length, srcModeArr, sdcFlags);
        if (rc != 0)
        {
            AppLogger.Error("Topology", $"SetDisplayConfig ({context}) failed all fallbacks rc={rc} ({swSdc.ElapsedMilliseconds}ms)");
            DumpTopologyError(context, rc, pathArr, srcModeArr);
        }
        else
        {
            AppLogger.Info("Topology", $"SetDisplayConfig ({context}) succeeded on attempt 3 in {swSdc.ElapsedMilliseconds}ms");
        }

        return rc;
    }

    private void DumpTopologyError(
        string context,
        int errorCode,
        CcdNative.DISPLAYCONFIG_PATH_INFO[] paths,
        CcdNative.DISPLAYCONFIG_MODE_INFO[] modes)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] SetDisplayConfig ({context}) failed rc={errorCode}");
            for (int i = 0; i < paths.Length; i++)
            {
                var p = paths[i];
                string posDesc = p.sourceInfo.modeInfoIdx < modes.Length
                    ? $"{modes[p.sourceInfo.modeInfoIdx].sourceMode.width}x{modes[p.sourceInfo.modeInfoIdx].sourceMode.height}@({modes[p.sourceInfo.modeInfoIdx].sourceMode.position.x},{modes[p.sourceInfo.modeInfoIdx].sourceMode.position.y})"
                    : "no-src-mode";
                sb.AppendLine($"  Path[{i}]: src=({p.sourceInfo.adapterId.LowPart},{p.sourceInfo.id}) tgt=({p.targetInfo.adapterId.LowPart},{p.targetInfo.id}) scaling={p.targetInfo.scaling} rot={p.targetInfo.rotation} {posDesc}");
            }
            File.WriteAllText(Path.Combine(_store.AppDataFolder, "topology_error.log"), sb.ToString());
        }
        catch { }
    }

    public void SyncVddDpiToTarget(int targetDpiPercent)
    {
        if (!TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out _))
            return;

        foreach (var p in activePaths)
        {
            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            if (!IsVddTarget(tgt)) continue;
            ApplyDpiScale(p.sourceInfo.adapterId, p.sourceInfo.id, targetDpiPercent);
        }
    }

    public void SyncVddDpis(IReadOnlyDictionary<string, int> dpiByVddDevicePath)
    {
        if (dpiByVddDevicePath.Count == 0 ||
            !TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out _))
        {
            return;
        }

        foreach (var p in activePaths)
        {
            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            if (!IsVddTarget(tgt)) continue;

            string path = tgt.monitorDevicePath ?? "";
            if (dpiByVddDevicePath.TryGetValue(path, out int targetDpi))
            {
                ApplyDpiScale(p.sourceInfo.adapterId, p.sourceInfo.id, targetDpi);
            }
        }
    }

    public void EnsureVddRefreshRates(
        IReadOnlyDictionary<string, (uint Width, uint Height, uint RefreshHz)> targetByVddDevicePath)
    {
        if (targetByVddDevicePath.Count == 0 ||
            !TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out var activeModes))
        {
            return;
        }

        var activeVdds = new List<(string DevicePath, string GdiDeviceName, MonitorRect Bounds, int RefreshHz)>();
        for (int i = 0; i < activePaths.Length; i++)
        {
            var p = activePaths[i];
            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            if (!IsVddTarget(tgt)) continue;

            string dp = tgt.monitorDevicePath ?? "";
            if (string.IsNullOrEmpty(dp) || !targetByVddDevicePath.ContainsKey(dp)) continue;

            var src = GetSourceDeviceName(p.sourceInfo.adapterId, p.sourceInfo.id);
            string gdi = src.viewGdiDeviceName ?? "";
            if (string.IsNullOrWhiteSpace(gdi)) continue;

            var sm = GetSourceMode(p, activeModes);
            var tm = GetTargetMode(p, activeModes);
            var bounds = new MonitorRect(sm.position.x, sm.position.y, (int)sm.width, (int)sm.height);
            int hz = ComputeHz(tm.targetVideoSignalInfo.vSyncFreq);
            activeVdds.Add((dp, gdi, bounds, hz));
        }

        var diagnostics = new List<string>();
        string refreshLogPath = Path.Combine(_store.AppDataFolder, "refresh_error.log");

        foreach (var vdd in activeVdds)
        {
            if (!targetByVddDevicePath.TryGetValue(vdd.DevicePath, out var target)) continue;

            bool curDmOk = TryReadCurrentDisplaySettings(vdd.GdiDeviceName, out var curDm);
            int beforeHz = curDmOk && curDm.dmDisplayFrequency > 0 ? (int)curDm.dmDisplayFrequency : vdd.RefreshHz;

            if (beforeHz > 30 && Math.Abs(beforeHz - (int)target.RefreshHz) <= 1)
                continue;

            var (modes, availHz) = EnumerateMatchingDisplayModes(vdd.GdiDeviceName, target.Width, target.Height, vdd.Bounds);
            if (availHz.Count == 0)
            {
                Thread.Sleep(200);
                (modes, availHz) = EnumerateMatchingDisplayModes(vdd.GdiDeviceName, target.Width, target.Height, vdd.Bounds);
            }
            if (availHz.Count == 0)
            {
                diagnostics.Add($"{vdd.GdiDeviceName}: no matching {target.Width}x{target.Height} 32bpp modes exposed (before={beforeHz}Hz, target={target.RefreshHz}Hz)");
                continue;
            }

            uint bestHz = DisplayLayoutCalculator.SelectBestRefreshRate(availHz, target.RefreshHz);
            if (beforeHz > 0 && Math.Abs(beforeHz - (int)bestHz) <= 1)
                continue;

            int gdiRc = -1;
            int ccdRc = -1;
            uint targetW = target.Width > 0 ? target.Width : (uint)Math.Max(1, vdd.Bounds.Width);
            uint targetH = target.Height > 0 ? target.Height : (uint)Math.Max(1, vdd.Bounds.Height);

            if (TryApplyVddRefreshViaCcd(vdd.DevicePath, bestHz, out ccdRc))
                Thread.Sleep(100);

            int verifyHz = TryReadCurrentDisplaySettings(vdd.GdiDeviceName, out var verifyDm) && verifyDm.dmDisplayFrequency > 0
                ? (int)verifyDm.dmDisplayFrequency
                : beforeHz;

            if (Math.Abs(verifyHz - (int)bestHz) > 1)
            {
                if (curDmOk)
                {
                    var chosen = curDm;
                    chosen.dmSize = (ushort)Marshal.SizeOf<Win32Native.DEVMODEW>();
                    chosen.dmDisplayFrequency = bestHz;
                    chosen.dmFields = Win32Native.DM_DISPLAYFREQUENCY;

                    gdiRc = ApplyGdiDisplayMode(vdd.GdiDeviceName, ref chosen);
                }

                if (gdiRc != Win32Native.DISP_CHANGE_SUCCESSFUL)
                {
                    int matchIdx = modes.FindIndex(m => m.dmDisplayFrequency == bestHz);
                    if (matchIdx >= 0)
                    {
                        var fallbackDm = modes[matchIdx];
                        fallbackDm.dmSize = (ushort)Marshal.SizeOf<Win32Native.DEVMODEW>();
                        fallbackDm.dmBitsPerPel = 32;
                        fallbackDm.dmDisplayFrequency = bestHz;
                        fallbackDm.dmFields = Win32Native.DM_PELSWIDTH |
                                              Win32Native.DM_PELSHEIGHT |
                                              Win32Native.DM_BITSPERPEL |
                                              Win32Native.DM_DISPLAYFREQUENCY;

                        gdiRc = ApplyGdiDisplayMode(vdd.GdiDeviceName, ref fallbackDm);
                    }
                }

                verifyHz = TryReadCurrentDisplaySettings(vdd.GdiDeviceName, out var verifyAfterGdi) && verifyAfterGdi.dmDisplayFrequency > 0
                    ? (int)verifyAfterGdi.dmDisplayFrequency
                    : verifyHz;
            }

            if (Math.Abs(verifyHz - (int)bestHz) > 1)
            {
                string availList = string.Join(",", availHz.Distinct().OrderBy(x => x));
                string msg = $"{vdd.GdiDeviceName} ({targetW}x{targetH}): before={beforeHz}Hz target={target.RefreshHz}Hz best={bestHz}Hz actual={verifyHz}Hz gdiRc={gdiRc} ccdRc={ccdRc} avail=[{availList}]";
                diagnostics.Add(msg);
                AppLogger.Warn("RefreshRate", msg);
            }
            else
            {
                AppLogger.Info("RefreshRate", $"{vdd.GdiDeviceName} ({targetW}x{targetH}): {beforeHz}Hz -> {verifyHz}Hz (target={target.RefreshHz}Hz, ccdRc={ccdRc}, gdiRc={gdiRc})");
            }
        }

        try
        {
            if (diagnostics.Count > 0)
            {
                var lines = new List<string> { $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] EnsureVddRefreshRates partial/failed:" };
                lines.AddRange(diagnostics.Select(d => "  " + d));
                File.WriteAllLines(refreshLogPath, lines);
            }
            else if (File.Exists(refreshLogPath))
            {
                File.Delete(refreshLogPath);
            }
        }
        catch { }
    }

    private static int ApplyGdiDisplayMode(string gdiDeviceName, ref Win32Native.DEVMODEW dm)
    {
        int rc = Win32Native.ChangeDisplaySettingsExW(
            gdiDeviceName,
            ref dm,
            IntPtr.Zero,
            Win32Native.CDS_UPDATEREGISTRY,
            IntPtr.Zero);

        if (rc != Win32Native.DISP_CHANGE_SUCCESSFUL)
        {
            rc = Win32Native.ChangeDisplaySettingsExW(
                gdiDeviceName,
                ref dm,
                IntPtr.Zero,
                Win32Native.CDS_UPDATEREGISTRY | Win32Native.CDS_RESET,
                IntPtr.Zero);
        }

        if (rc != Win32Native.DISP_CHANGE_SUCCESSFUL)
        {
            rc = Win32Native.ChangeDisplaySettingsExW(
                gdiDeviceName,
                ref dm,
                IntPtr.Zero,
                Win32Native.CDS_UPDATEREGISTRY | Win32Native.CDS_NORESET,
                IntPtr.Zero);
            if (rc == Win32Native.DISP_CHANGE_SUCCESSFUL)
            {
                rc = Win32Native.ChangeDisplaySettingsExW(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            }
        }

        return rc;
    }

    private static bool TryReadCurrentDisplaySettings(string gdiDeviceName, out Win32Native.DEVMODEW dm)
    {
        dm = new Win32Native.DEVMODEW
        {
            dmSize = (ushort)Marshal.SizeOf<Win32Native.DEVMODEW>()
        };
        return Win32Native.EnumDisplaySettingsExW(gdiDeviceName, Win32Native.ENUM_CURRENT_SETTINGS, ref dm, 0);
    }

    private static (List<Win32Native.DEVMODEW> Modes, List<uint> AvailHz) EnumerateMatchingDisplayModes(
        string gdiDeviceName,
        uint targetWidth,
        uint targetHeight,
        MonitorRect vddBounds)
    {
        var modes = new List<Win32Native.DEVMODEW>();
        var availHz = new List<uint>();

        var dm = new Win32Native.DEVMODEW
        {
            dmSize = (ushort)Marshal.SizeOf<Win32Native.DEVMODEW>()
        };

        for (int modeIdx = 0; Win32Native.EnumDisplaySettingsExW(gdiDeviceName, modeIdx, ref dm, 0); modeIdx++)
        {
            if (dm.dmBitsPerPel == 32 &&
                dm.dmDisplayFrequency > 0 &&
                ((dm.dmPelsWidth == targetWidth && dm.dmPelsHeight == targetHeight) ||
                 (vddBounds.Width > 0 && dm.dmPelsWidth == (uint)vddBounds.Width && dm.dmPelsHeight == (uint)vddBounds.Height)))
            {
                modes.Add(dm);
                availHz.Add(dm.dmDisplayFrequency);
            }

            dm = new Win32Native.DEVMODEW
            {
                dmSize = (ushort)Marshal.SizeOf<Win32Native.DEVMODEW>()
            };
        }

        return (modes, availHz);
    }

    private static bool TryApplyVddRefreshViaCcd(string vddDevicePath, uint bestHz, out int ccdRc)
    {
        ccdRc = -1;
        if (string.IsNullOrWhiteSpace(vddDevicePath) ||
            !TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var activePaths, out var activeModes))
        {
            return false;
        }

        int matchIdx = -1;
        for (int i = 0; i < activePaths.Length; i++)
        {
            var tgt = GetTargetDeviceName(activePaths[i].targetInfo.adapterId, activePaths[i].targetInfo.id);
            if (IsVddTarget(tgt) &&
                string.Equals(tgt.monitorDevicePath, vddDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                matchIdx = i;
                break;
            }
        }

        if (matchIdx < 0)
            return false;

        uint sdcFlags = CcdNative.SDC_APPLY | CcdNative.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                        CcdNative.SDC_ALLOW_CHANGES | CcdNative.SDC_SAVE_TO_DATABASE;

        // Attempt 1 & 2: preserve MttVDD's active DISPLAYCONFIG_TARGET_MODE and update signal timing in-place
        var paths1 = (CcdNative.DISPLAYCONFIG_PATH_INFO[])activePaths.Clone();
        var modes1 = (CcdNative.DISPLAYCONFIG_MODE_INFO[])activeModes.Clone();
        uint tgtModeIdx = paths1[matchIdx].targetInfo.modeInfoIdx;
        bool hasValidTargetMode = tgtModeIdx < modes1.Length &&
                                  modes1[tgtModeIdx].infoType == CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET;

        if (hasValidTargetMode)
        {
            var sig = modes1[tgtModeIdx].targetMode.targetVideoSignalInfo;
            uint totW = sig.totalSize.cx > 0 ? sig.totalSize.cx : sig.activeSize.cx;
            uint totH = sig.totalSize.cy > 0 ? sig.totalSize.cy : sig.activeSize.cy;
            var (hSyncNum, pixelRate) = DisplayLayoutCalculator.ComputeSyntheticIddSignalTiming(totW, totH, bestHz);

            sig.vSyncFreq = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = bestHz, Denominator = 1u };
            if (hSyncNum > 0)
                sig.hSyncFreq = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = hSyncNum, Denominator = 1u };
            if (pixelRate > 0)
                sig.pixelRate = pixelRate;

            modes1[tgtModeIdx].targetMode.targetVideoSignalInfo = sig;
            paths1[matchIdx].targetInfo.refreshRate = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = bestHz, Denominator = 1u };
            if (paths1[matchIdx].targetInfo.scanLineOrdering == 0)
                paths1[matchIdx].targetInfo.scanLineOrdering = 1u;

            ccdRc = CcdNative.SetDisplayConfig((uint)paths1.Length, paths1, (uint)modes1.Length, modes1, sdcFlags);
            if (ccdRc == 0)
                return true;

            // Attempt 2: milli-Hz rational fallback on intact target mode
            var milliHz = new CcdNative.DISPLAYCONFIG_RATIONAL { Numerator = bestHz * 1000u, Denominator = 1000u };
            modes1[tgtModeIdx].targetMode.targetVideoSignalInfo.vSyncFreq = milliHz;
            paths1[matchIdx].targetInfo.refreshRate = milliHz;

            ccdRc = CcdNative.SetDisplayConfig((uint)paths1.Length, paths1, (uint)modes1.Length, modes1, sdcFlags);
            if (ccdRc == 0)
                return true;
        }

        // Attempt 3: rebuild compact mode array without target mode on matched VDD path
        var pathArr = new CcdNative.DISPLAYCONFIG_PATH_INFO[activePaths.Length];
        var compactModes = new List<CcdNative.DISPLAYCONFIG_MODE_INFO>(activeModes.Length);

        for (int i = 0; i < activePaths.Length; i++)
        {
            var p = activePaths[i];
            if (p.sourceInfo.modeInfoIdx < activeModes.Length)
            {
                p.sourceInfo.modeInfoIdx = (uint)compactModes.Count;
                compactModes.Add(activeModes[activePaths[i].sourceInfo.modeInfoIdx]);
            }
            else
            {
                p.sourceInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            }

            if (i == matchIdx)
            {
                p.targetInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                if (p.targetInfo.scanLineOrdering == 0)
                    p.targetInfo.scanLineOrdering = 1u;
                p.targetInfo.refreshRate = new CcdNative.DISPLAYCONFIG_RATIONAL
                {
                    Numerator = bestHz,
                    Denominator = 1u
                };
            }
            else if (p.targetInfo.modeInfoIdx < activeModes.Length)
            {
                p.targetInfo.modeInfoIdx = (uint)compactModes.Count;
                compactModes.Add(activeModes[activePaths[i].targetInfo.modeInfoIdx]);
            }
            else
            {
                p.targetInfo.modeInfoIdx = CcdNative.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            }

            pathArr[i] = p;
        }

        var modeArr = compactModes.ToArray();
        ccdRc = CcdNative.SetDisplayConfig((uint)pathArr.Length, pathArr, (uint)modeArr.Length, modeArr, sdcFlags);
        return ccdRc == 0;
    }

    private static void ApplyDpiScale(CcdNative.LUID adapterId, uint sourceId, int targetDpiPercent)
    {
        var (minRel, curRel, maxRel) = GetDpiScale(adapterId, sourceId);
        int targetRel = DpiScaleMath.ComputeTargetRelativeScale(targetDpiPercent, minRel, maxRel);
        if (targetRel == curRel) return;

        var req = new CcdNative.DISPLAYCONFIG_SET_DPI
        {
            header = new CcdNative.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = CcdNative.DISPLAYCONFIG_DEVICE_INFO_SET_DPI_SCALE,
                size = (uint)Marshal.SizeOf<CcdNative.DISPLAYCONFIG_SET_DPI>(),
                adapterId = adapterId,
                id = sourceId
            },
            scaleRel = targetRel
        };
        CcdNative.DisplayConfigSetDeviceInfo(ref req);
    }

    private static List<(CcdNative.DISPLAYCONFIG_PATH_INFO Path, CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME TargetName)>
        CollectDistinctAvailableVddPaths(
            CcdNative.DISPLAYCONFIG_PATH_INFO[] activePaths,
            CcdNative.DISPLAYCONFIG_PATH_INFO[] allPaths,
            Dictionary<(uint Low, int High), string> adapterCache,
            ISet<(uint Low, int High)>? preferredDgpuLuids = null)
    {
        var result = new List<(CcdNative.DISPLAYCONFIG_PATH_INFO Path, CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME TargetName)>();
        var usedTargets = new HashSet<(uint AdapterLow, int AdapterHigh, uint TargetId)>();
        var usedSources = new HashSet<(uint AdapterLow, int AdapterHigh, uint SourceId)>();

        bool IsNonIndirectAdapter(CcdNative.LUID adapterId)
        {
            string adapterPath = GetAdapterPathCached(adapterId, adapterCache);
            return !string.IsNullOrEmpty(adapterPath) &&
                   !DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(adapterPath);
        }

        // 1. Reserve source IDs already held by non-VDD active paths (e.g., native HDMI on dGPU)
        foreach (var ap in activePaths)
        {
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (!IsVddTarget(tgt))
            {
                usedSources.Add((ap.sourceInfo.adapterId.LowPart, ap.sourceInfo.adapterId.HighPart, ap.sourceInfo.id));
            }
        }

        // 2. Include currently active VDD paths first (sorted deterministically by targetId), skipping PCI clone proxies
        var activeVddItems = new List<(CcdNative.DISPLAYCONFIG_PATH_INFO Path, CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME TargetName)>();
        foreach (var ap in activePaths)
        {
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (!IsVddTarget(tgt)) continue;
            if (IsNonIndirectAdapter(ap.sourceInfo.adapterId) || IsNonIndirectAdapter(ap.targetInfo.adapterId))
                continue;
            activeVddItems.Add((ap, tgt));
        }

        foreach (var item in activeVddItems.OrderBy(x => x.Path.targetInfo.id))
        {
            var tgtKey = (item.Path.targetInfo.adapterId.LowPart, item.Path.targetInfo.adapterId.HighPart, item.Path.targetInfo.id);
            if (!usedTargets.Add(tgtKey)) continue;
            usedSources.Add((item.Path.sourceInfo.adapterId.LowPart, item.Path.sourceInfo.adapterId.HighPart, item.Path.sourceInfo.id));
            result.Add(item);
        }

        // 3. Group remaining available VDD paths by unique target and assign distinct sourceIds
        var candidatesByTarget = new Dictionary<(uint AdapterLow, int AdapterHigh, uint TargetId),
            (CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME TargetName, List<CcdNative.DISPLAYCONFIG_PATH_INFO> Paths)>();

        foreach (var p in allPaths)
        {
            if (!p.targetInfo.targetAvailable) continue;
            var tgtKey = (p.targetInfo.adapterId.LowPart, p.targetInfo.adapterId.HighPart, p.targetInfo.id);
            if (usedTargets.Contains(tgtKey)) continue;

            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            if (!IsVddTarget(tgt)) continue;
            if (IsNonIndirectAdapter(p.sourceInfo.adapterId) || IsNonIndirectAdapter(p.targetInfo.adapterId))
                continue;

            if (!candidatesByTarget.TryGetValue(tgtKey, out var entry))
            {
                entry = (tgt, new List<CcdNative.DISPLAYCONFIG_PATH_INFO>());
                candidatesByTarget[tgtKey] = entry;
            }
            entry.Paths.Add(p);
        }

        foreach (var kv in candidatesByTarget.OrderBy(k => k.Key.TargetId))
        {
            var chosen = kv.Value.Paths
                .OrderBy(p => p.sourceInfo.id)
                .FirstOrDefault(p => !usedSources.Contains((p.sourceInfo.adapterId.LowPart, p.sourceInfo.adapterId.HighPart, p.sourceInfo.id)));

            if (!chosen.targetInfo.targetAvailable && kv.Value.Paths.Count > 0)
            {
                // Fallback if every source ID reported in allPaths was marked used; pick lowest sourceId
                chosen = kv.Value.Paths.OrderBy(p => p.sourceInfo.id).First();
            }

            usedTargets.Add(kv.Key);
            usedSources.Add((chosen.sourceInfo.adapterId.LowPart, chosen.sourceInfo.adapterId.HighPart, chosen.sourceInfo.id));
            result.Add((chosen, kv.Value.TargetName));
        }

        return result
            .OrderByDescending(x => preferredDgpuLuids != null &&
                                    preferredDgpuLuids.Contains((x.Path.sourceInfo.adapterId.LowPart, x.Path.sourceInfo.adapterId.HighPart)) ? 1 : 0)
            .ThenBy(x => x.Path.targetInfo.id)
            .ThenBy(x => x.Path.targetInfo.adapterId.HighPart)
            .ThenBy(x => x.Path.targetInfo.adapterId.LowPart)
            .ToList();
    }

    private static List<DisplayLayoutCalculator.ActivePathSummary> BuildActivePathSummaries(
        CcdNative.DISPLAYCONFIG_PATH_INFO[] activePaths,
        Dictionary<(uint Low, int High), string> adapterCache)
    {
        var list = new List<DisplayLayoutCalculator.ActivePathSummary>(activePaths.Length);
        foreach (var p in activePaths)
        {
            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            bool isVdd = IsVddTarget(tgt);
            string adapterPath = GetAdapterPathCached(p.sourceInfo.adapterId, adapterCache);
            bool adapterKnown = !string.IsNullOrWhiteSpace(adapterPath);
            bool isIndirect = adapterKnown && DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(adapterPath);
            list.Add(new DisplayLayoutCalculator.ActivePathSummary(
                p.sourceInfo.adapterId.LowPart,
                p.sourceInfo.adapterId.HighPart,
                p.sourceInfo.id,
                p.targetInfo.adapterId.LowPart,
                p.targetInfo.adapterId.HighPart,
                p.targetInfo.id,
                isVdd,
                adapterKnown,
                isIndirect));
        }
        return list;
    }

    private static HashSet<(uint Low, int High)> CollectIndirectVddAdapterLuids(
        CcdNative.DISPLAYCONFIG_PATH_INFO[] activePaths,
        CcdNative.DISPLAYCONFIG_PATH_INFO[] allPaths,
        Dictionary<(uint Low, int High), string> adapterCache)
    {
        var result = new HashSet<(uint Low, int High)>();

        void CheckAdapter(CcdNative.LUID adapterId)
        {
            string adapterPath = GetAdapterPathCached(adapterId, adapterCache);
            if (DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(adapterPath))
                result.Add((adapterId.LowPart, adapterId.HighPart));
        }

        foreach (var p in activePaths)
        {
            CheckAdapter(p.sourceInfo.adapterId);
            CheckAdapter(p.targetInfo.adapterId);
        }

        foreach (var p in allPaths)
        {
            CheckAdapter(p.sourceInfo.adapterId);
            CheckAdapter(p.targetInfo.adapterId);
        }

        // Defensive fallback only when GetAdapterDeviceName returned empty for an adapter
        var nonVddActiveSources = new HashSet<DisplayLayoutCalculator.SourceKey>();
        foreach (var ap in activePaths)
        {
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (!IsVddTarget(tgt))
            {
                nonVddActiveSources.Add(new DisplayLayoutCalculator.SourceKey(
                    ap.sourceInfo.adapterId.LowPart,
                    ap.sourceInfo.adapterId.HighPart,
                    ap.sourceInfo.id));
            }
        }

        foreach (var ap in activePaths)
        {
            string adapterPath = GetAdapterPathCached(ap.sourceInfo.adapterId, adapterCache);
            if (!string.IsNullOrEmpty(adapterPath)) continue;

            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (!IsVddTarget(tgt)) continue;

            var key = new DisplayLayoutCalculator.SourceKey(
                ap.sourceInfo.adapterId.LowPart,
                ap.sourceInfo.adapterId.HighPart,
                ap.sourceInfo.id);
            if (!nonVddActiveSources.Contains(key))
                result.Add((ap.sourceInfo.adapterId.LowPart, ap.sourceInfo.adapterId.HighPart));
        }

        return result;
    }

    private static bool DissolveActiveVddClonesIfNeeded(
        ref CcdNative.DISPLAYCONFIG_PATH_INFO[] activePaths,
        ref CcdNative.DISPLAYCONFIG_MODE_INFO[] activeModes,
        ref CcdNative.DISPLAYCONFIG_PATH_INFO[] allPaths,
        Dictionary<(uint Low, int High), string> adapterCache)
    {
        var summaries = BuildActivePathSummaries(activePaths, adapterCache);
        if (!DisplayLayoutCalculator.HasVddOrCrossAdapterClone(summaries))
            return false;

        AppLogger.Warn("Topology", "Detected active virtual/OS clone proxy path; dissolving via SDC_APPLY_TOPOLOGY_EXTEND");
        int rc = CcdNative.SetDisplayConfig(0, null, 0, null, CcdNative.SDC_APPLY_TOPOLOGY_EXTEND);
        if (rc != 0)
        {
            AppLogger.Warn("Topology", $"SDC_APPLY_TOPOLOGY_EXTEND failed rc={rc}; trying SDC_APPLY_TOPOLOGY_INTERNAL");
            rc = CcdNative.SetDisplayConfig(0, null, 0, null, CcdNative.SDC_APPLY_TOPOLOGY_INTERNAL);
        }

        if (rc != 0)
        {
            AppLogger.Error("Topology", $"DissolveActiveVddClonesIfNeeded failed rc={rc}");
            return false;
        }

        Thread.Sleep(150);
        for (int retry = 0; retry < 4; retry++)
        {
            adapterCache.Clear();
            TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out activePaths, out activeModes);
            TryQueryPaths(CcdNative.QDC_ALL_PATHS, out allPaths, out _);

            var postSummaries = BuildActivePathSummaries(activePaths, adapterCache);
            if (!DisplayLayoutCalculator.HasVddOrCrossAdapterClone(postSummaries))
                break;

            if (retry < 3)
                Thread.Sleep(100);
        }

        AppLogger.Info("Topology", $"Dissolved virtual/OS clone proxy (activePaths={activePaths.Length})");
        return true;
    }

    private void TryBestEffortDetachVddAfterTopologyFallback()
    {
        Thread.Sleep(120);
        if (!TryQueryPaths(CcdNative.QDC_ONLY_ACTIVE_PATHS, out var postPaths, out var postModes))
            return;

        bool anyActiveVdd = false;
        foreach (var p in postPaths)
        {
            var tgt = GetTargetDeviceName(p.targetInfo.adapterId, p.targetInfo.id);
            if (IsVddTarget(tgt))
            {
                anyActiveVdd = true;
                break;
            }
        }
        if (!anyActiveVdd)
            return;

        TryQueryPaths(CcdNative.QDC_ALL_PATHS, out var postAllPaths, out _);
        var adapterCache = new Dictionary<(uint Low, int High), string>();
        var vddAdapterLuids = CollectIndirectVddAdapterLuids(postPaths, postAllPaths, adapterCache);
        var cleanPaths = new List<CcdNative.DISPLAYCONFIG_PATH_INFO>();
        var cleanModes = new List<CcdNative.DISPLAYCONFIG_MODE_INFO>();
        var usedSources = new HashSet<DisplayLayoutCalculator.SourceKey>();
        var addedPhys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ap in postPaths)
        {
            var tgt = GetTargetDeviceName(ap.targetInfo.adapterId, ap.targetInfo.id);
            if (IsVddTarget(tgt)) continue;

            string physKey = tgt.monitorDevicePath ?? "";
            if (string.IsNullOrEmpty(physKey) || !addedPhys.Add(physKey)) continue;

            var sm = GetSourceMode(ap, postModes);
            if (DisplayLayoutCalculator.IsVirtualCloneProxyPath(
                    ap.sourceInfo.adapterId.LowPart,
                    ap.sourceInfo.adapterId.HighPart,
                    ap.targetInfo.adapterId.LowPart,
                    ap.targetInfo.adapterId.HighPart,
                    vddAdapterLuids))
            {
                var realPath = FindRealPhysicalPath(postAllPaths, vddAdapterLuids, null, physKey);
                if (!realPath.HasValue ||
                    !AddPhysicalPathAndModes(
                        realPath.Value,
                        null,
                        sm.position.x,
                        sm.position.y,
                        Array.Empty<CcdNative.DISPLAYCONFIG_MODE_INFO>(),
                        postAllPaths,
                        usedSources,
                        cleanPaths,
                        cleanModes))
                {
                    addedPhys.Remove(physKey);
                }
                continue;
            }

            AddPhysicalPathAndModes(
                ap,
                null,
                sm.position.x,
                sm.position.y,
                postModes,
                postAllPaths,
                usedSources,
                cleanPaths,
                cleanModes);
        }

        if (cleanPaths.Count == 0)
            return;

        NormalizeSourceModeOrigins(cleanPaths, cleanModes);
        uint sdcFlags = CcdNative.SDC_APPLY | CcdNative.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                        CcdNative.SDC_ALLOW_CHANGES | CcdNative.SDC_SAVE_TO_DATABASE;
        int cleanRc = ApplyConfigWithProgressiveFallback(cleanPaths, cleanModes, vddPrefixCount: 0, sdcFlags, "restore-detach-cleanup");
        AppLogger.Info("Topology", $"Post-fallback VDD detach pass finished rc={cleanRc} (paths={cleanPaths.Count})");
    }

    private static void NormalizeSourceModeOrigins(
        List<CcdNative.DISPLAYCONFIG_PATH_INFO> paths,
        List<CcdNative.DISPLAYCONFIG_MODE_INFO> modes,
        int preferredOriginPathIndex = 0)
    {
        var modeIndices = new List<int>(paths.Count);
        var seenModeIdx = new HashSet<int>();
        for (int i = 0; i < paths.Count; i++)
        {
            if ((paths[i].flags & CcdNative.DISPLAYCONFIG_PATH_ACTIVE) == 0)
                continue;

            uint idx = paths[i].sourceInfo.modeInfoIdx;
            if (idx < modes.Count &&
                modes[(int)idx].infoType == CcdNative.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE &&
                seenModeIdx.Add((int)idx))
            {
                modeIndices.Add((int)idx);
            }
        }

        if (modeIndices.Count == 0)
            return;

        int prefPos = 0;
        if (preferredOriginPathIndex >= 0 && preferredOriginPathIndex < paths.Count)
        {
            uint prefModeIdx = paths[preferredOriginPathIndex].sourceInfo.modeInfoIdx;
            int found = modeIndices.IndexOf((int)prefModeIdx);
            if (found >= 0)
                prefPos = found;
        }

        var positions = new (int X, int Y)[modeIndices.Count];
        for (int k = 0; k < modeIndices.Count; k++)
        {
            var pos = modes[modeIndices[k]].sourceMode.position;
            positions[k] = (pos.x, pos.y);
        }

        var normalized = DisplayLayoutCalculator.EnsureHasOrigin(positions, prefPos);
        for (int k = 0; k < modeIndices.Count; k++)
        {
            if (normalized[k].X == positions[k].X && normalized[k].Y == positions[k].Y)
                continue;

            int idx = modeIndices[k];
            var mode = modes[idx];
            mode.sourceMode.position = new CcdNative.POINTL { x = normalized[k].X, y = normalized[k].Y };
            modes[idx] = mode;
        }
    }

    private static bool TryQueryPaths(
        uint flags,
        out CcdNative.DISPLAYCONFIG_PATH_INFO[] paths,
        out CcdNative.DISPLAYCONFIG_MODE_INFO[] modes)
    {
        paths = Array.Empty<CcdNative.DISPLAYCONFIG_PATH_INFO>();
        modes = Array.Empty<CcdNative.DISPLAYCONFIG_MODE_INFO>();

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CcdNative.GetDisplayConfigBufferSizes(flags, out uint np, out uint nm) != 0)
                return false;

            paths = new CcdNative.DISPLAYCONFIG_PATH_INFO[np];
            modes = new CcdNative.DISPLAYCONFIG_MODE_INFO[nm];
            int rc = CcdNative.QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (rc == 0)
            {
                Array.Resize(ref paths, (int)np);
                Array.Resize(ref modes, (int)nm);
                return true;
            }
            if (rc != 122) return false; // ERROR_INSUFFICIENT_BUFFER
        }
        return false;
    }

    private static string GetAdapterPathCached(
        CcdNative.LUID adapterId,
        Dictionary<(uint Low, int High), string> cache)
    {
        var key = (adapterId.LowPart, adapterId.HighPart);
        if (cache.TryGetValue(key, out string? existing))
            return existing;

        string path = GetAdapterDeviceName(adapterId).adapterDevicePath ?? "";
        cache[key] = path;
        return path;
    }

    private static CcdNative.DISPLAYCONFIG_ADAPTER_NAME GetAdapterDeviceName(CcdNative.LUID adapterId)
    {
        var req = new CcdNative.DISPLAYCONFIG_ADAPTER_NAME
        {
            header = new CcdNative.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = CcdNative.DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME,
                size = (uint)Marshal.SizeOf<CcdNative.DISPLAYCONFIG_ADAPTER_NAME>(),
                adapterId = adapterId,
                id = 0
            }
        };
        if (CcdNative.DisplayConfigGetDeviceInfo(ref req) != 0)
            req.adapterDevicePath = "";
        return req;
    }

    private static CcdNative.DISPLAYCONFIG_SOURCE_DEVICE_NAME GetSourceDeviceName(CcdNative.LUID adapterId, uint sourceId)
    {
        var req = new CcdNative.DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            header = new CcdNative.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = CcdNative.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size = (uint)Marshal.SizeOf<CcdNative.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                adapterId = adapterId,
                id = sourceId
            }
        };
        CcdNative.DisplayConfigGetDeviceInfo(ref req);
        return req;
    }

    private static CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME GetTargetDeviceName(CcdNative.LUID adapterId, uint targetId)
    {
        var req = new CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            header = new CcdNative.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = CcdNative.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size = (uint)Marshal.SizeOf<CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                adapterId = adapterId,
                id = targetId
            }
        };
        CcdNative.DisplayConfigGetDeviceInfo(ref req);
        return req;
    }

    private static (int MinRel, int CurRel, int MaxRel) GetDpiScale(CcdNative.LUID adapterId, uint sourceId)
    {
        var req = new CcdNative.DISPLAYCONFIG_GET_DPI
        {
            header = new CcdNative.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = CcdNative.DISPLAYCONFIG_DEVICE_INFO_GET_DPI_SCALE,
                size = (uint)Marshal.SizeOf<CcdNative.DISPLAYCONFIG_GET_DPI>(),
                adapterId = adapterId,
                id = sourceId
            }
        };
        if (CcdNative.DisplayConfigGetDeviceInfo(ref req) == 0)
            return (req.minScaleRel, req.curScaleRel, req.maxScaleRel);
        return (0, 0, 0);
    }

    private static CcdNative.DISPLAYCONFIG_SOURCE_MODE GetSourceMode(
        CcdNative.DISPLAYCONFIG_PATH_INFO p, CcdNative.DISPLAYCONFIG_MODE_INFO[] modes) =>
        p.sourceInfo.modeInfoIdx < modes.Length ? modes[p.sourceInfo.modeInfoIdx].sourceMode : default;

    private static CcdNative.DISPLAYCONFIG_TARGET_MODE GetTargetMode(
        CcdNative.DISPLAYCONFIG_PATH_INFO p, CcdNative.DISPLAYCONFIG_MODE_INFO[] modes) =>
        p.targetInfo.modeInfoIdx < modes.Length ? modes[p.targetInfo.modeInfoIdx].targetMode : default;

    private static int ComputeHz(CcdNative.DISPLAYCONFIG_RATIONAL r) =>
        r.Denominator > 0 ? (int)Math.Round((double)r.Numerator / r.Denominator) : 0;

    private static bool IsVddTarget(CcdNative.DISPLAYCONFIG_TARGET_DEVICE_NAME tgt)
    {
        string fn = tgt.monitorFriendlyDeviceName ?? "";
        string dp = tgt.monitorDevicePath ?? "";
        return fn.Contains("VDD", StringComparison.OrdinalIgnoreCase) ||
               dp.Contains("MTT1337", StringComparison.OrdinalIgnoreCase);
    }
}
