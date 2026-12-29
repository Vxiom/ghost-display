using System.Text.Json;
using System.Text.Json.Nodes;
using GhostDisplay.Core.Models;

namespace GhostDisplay.Core.Logic;

public static class DpiScaleMath
{
    public static readonly int[] ScaleSteps =
        { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };

    public static int GetPercentFromRelative(int minRel, int curRel)
    {
        int offset = curRel - minRel;
        int idx = Math.Clamp(offset, 0, ScaleSteps.Length - 1);
        return ScaleSteps[idx];
    }

    public static int ComputeTargetRelativeScale(int targetPercent, int vddMinRel, int vddMaxRel)
    {
        int bestIdx = 0;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < ScaleSteps.Length; i++)
        {
            int diff = Math.Abs(ScaleSteps[i] - targetPercent);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }

        int desiredRel = vddMinRel + bestIdx;
        if (vddMaxRel < vddMinRel) return vddMinRel;
        return Math.Clamp(desiredRel, vddMinRel, vddMaxRel);
    }
}

public static class DisplayLayoutCalculator
{
    public sealed record PositionedMonitor(string DevicePath, int X, int Y);

    public static IReadOnlyList<PositionedMonitor> ComputeGhostActiveLayout(
        IReadOnlyList<PhysicalMonitorSnapshot> physicals,
        int ghostWidth)
    {
        if (physicals.Count == 0) return Array.Empty<PositionedMonitor>();

        var primary = physicals.FirstOrDefault(p => p.IsInternal) ?? physicals[0];
        int baseX = primary.RelativeX;
        int baseY = primary.RelativeY;

        var result = new List<PositionedMonitor>(physicals.Count);
        foreach (var m in physicals)
        {
            int normX = (m.RelativeX - baseX) + ghostWidth;
            int normY = m.RelativeY - baseY;
            result.Add(new PositionedMonitor(m.DevicePath, normX, normY));
        }

        return result;
    }

    public static IReadOnlyList<PositionedMonitor> ComputePhysicalRestoreLayout(
        IReadOnlyList<PhysicalMonitorSnapshot> physicals,
        string primaryDevicePath)
    {
        if (physicals.Count == 0) return Array.Empty<PositionedMonitor>();

        var primary = physicals.FirstOrDefault(p =>
            string.Equals(p.DevicePath, primaryDevicePath, StringComparison.OrdinalIgnoreCase))
            ?? physicals.FirstOrDefault(p => p.IsInternal)
            ?? physicals[0];

        int baseX = primary.RelativeX;
        int baseY = primary.RelativeY;

        var result = new List<PositionedMonitor>(physicals.Count);
        foreach (var m in physicals)
        {
            result.Add(new PositionedMonitor(m.DevicePath, m.RelativeX - baseX, m.RelativeY - baseY));
        }

        return result;
    }

    public static uint ComputeRoundedRefreshHz(uint num, uint den)
    {
        if (den == 0 || num == 0) return 60u;
        int hz = (int)Math.Round((double)num / den);
        return (uint)Math.Clamp(hz, 24, 480);
    }

    public static uint SelectBestRefreshRate(IReadOnlyList<uint> availableHz, uint targetHz)
    {
        var valid = availableHz.Where(h => h > 0).Distinct().ToList();
        if (valid.Count == 0)
            return targetHz > 0 ? targetHz : 60u;

        if (targetHz > 0 && valid.Contains(targetHz))
            return targetHz;

        var usable = valid.Any(h => h >= 50)
            ? valid.Where(h => h >= 50).ToList()
            : valid;

        uint desired = targetHz > 0 ? targetHz : 60u;
        return usable
            .OrderBy(h => Math.Abs((int)h - (int)desired))
            .ThenByDescending(h => h)
            .First();
    }

    public sealed record MirrorSlotPlan(
        string PhysicalDevicePath,
        int VddX,
        int VddY,
        int ParkedPhysicalX,
        int ParkedPhysicalY,
        uint Width,
        uint Height,
        uint RefreshHz,
        int DpiPercent,
        uint Rotation);

    public sealed record NativePhysicalPlan(
        string PhysicalDevicePath,
        int X,
        int Y);

    public sealed record MultiMirrorLayoutPlan(
        IReadOnlyList<MirrorSlotPlan> MirrorSlots,
        IReadOnlyList<NativePhysicalPlan> NativePhysicals);

    public readonly record struct SourceKey(uint AdapterLow, int AdapterHigh, uint SourceId);

    public static (SourceKey Chosen, bool Reassigned) ResolveDistinctSourceKey(
        SourceKey current,
        SourceKey? preferredBaseline,
        IReadOnlyList<SourceKey> availableForTarget,
        ISet<SourceKey> usedSources)
    {
        if (!usedSources.Contains(current))
        {
            usedSources.Add(current);
            return (current, false);
        }

        if (preferredBaseline.HasValue &&
            !usedSources.Contains(preferredBaseline.Value) &&
            (availableForTarget.Count == 0 || availableForTarget.Contains(preferredBaseline.Value)))
        {
            usedSources.Add(preferredBaseline.Value);
            return (preferredBaseline.Value, true);
        }

        foreach (var cand in availableForTarget.OrderBy(c => c.SourceId))
        {
            if (!usedSources.Contains(cand))
            {
                usedSources.Add(cand);
                return (cand, true);
            }
        }

        usedSources.Add(current);
        return (current, false);
    }

    public static uint ComputeUnifiedVirtualRefreshHz(IReadOnlyList<uint> physicalRefreshRates)
    {
        if (physicalRefreshRates.Count == 0)
            return 60u;

        return Math.Clamp(physicalRefreshRates.Max(), 24u, 480u);
    }

    public static uint ComputeUnifiedVirtualRefreshHz(IReadOnlyList<MirrorSlotPlan> slots)
    {
        if (slots.Count == 0)
            return 60u;

        var rates = new uint[slots.Count];
        for (int i = 0; i < slots.Count; i++)
            rates[i] = slots[i].RefreshHz;
        return ComputeUnifiedVirtualRefreshHz(rates);
    }

    public static uint ComputeTargetVirtualRefreshHz(uint slotRefreshHz, uint unifiedVirtualHz, bool isolatedVddAdapters)
    {
        uint chosen = isolatedVddAdapters
            ? (slotRefreshHz > 0 ? slotRefreshHz : 60u)
            : (unifiedVirtualHz > 0 ? unifiedVirtualHz : 60u);
        return Math.Clamp(chosen, 24u, 480u);
    }

    public static (uint HSyncNum, ulong PixelRate) ComputeSyntheticIddSignalTiming(
        uint totalWidth,
        uint totalHeight,
        uint refreshHz)
    {
        uint hz = Math.Clamp(refreshHz > 0 ? refreshHz : 60u, 24u, 480u);
        uint hSync = totalHeight > 0 ? totalHeight * hz : 0u;
        ulong pixelRate = (totalWidth > 0 && totalHeight > 0)
            ? (ulong)totalWidth * totalHeight * hz
            : 0UL;
        return (hSync, pixelRate);
    }

    public static IReadOnlyList<PhysicalMonitorSnapshot> SelectMonitorsToMirror(
        IReadOnlyList<PhysicalMonitorSnapshot> physicals,
        bool mirrorAllIgpu)
    {
        if (physicals.Count == 0) return Array.Empty<PhysicalMonitorSnapshot>();

        var primary = physicals.FirstOrDefault(p => p.RelativeX == 0 && p.RelativeY == 0)
            ?? physicals.FirstOrDefault(p => p.IsInternal)
            ?? physicals[0];

        if (!mirrorAllIgpu)
            return new[] { primary };

        var igpuMonitors = physicals.Where(p => !p.IsDrivenByDgpu).ToList();
        if (igpuMonitors.Count == 0)
            return new[] { primary };

        return igpuMonitors
            .OrderByDescending(m => string.Equals(m.DevicePath, primary.DevicePath, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(m => m.RelativeX)
            .ThenBy(m => m.RelativeY)
            .ThenBy(m => m.DevicePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// When at least one virtual display output is bound to the dGPU, excludes iGPU-bound virtual outputs.
    /// Mirroring an iGPU physical display onto an iGPU virtual display provides zero offload and adds double
    /// iGPU DWM composition + DXGI duplication overhead (25-42% iGPU spike). Falls back to all candidates
    /// if none are on the dGPU (e.g. single-GPU systems or all-iGPU fallback).
    /// </summary>
    public static IReadOnlyList<T> FilterPreferredVddCandidates<T>(
        IReadOnlyList<T> candidates,
        Func<T, bool> isOnDgpu)
    {
        if (candidates.Count <= 1)
            return candidates;

        var dgpuOnly = new List<T>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (isOnDgpu(candidates[i]))
                dgpuOnly.Add(candidates[i]);
        }

        return dgpuOnly.Count > 0 ? dgpuOnly : candidates;
    }

    public static MultiMirrorLayoutPlan ComputeMultiMirrorLayout(
        IReadOnlyList<PhysicalMonitorSnapshot> allPhysicals,
        IReadOnlyList<string> mirroredDevicePaths)
    {
        if (allPhysicals.Count == 0)
            return new MultiMirrorLayoutPlan(Array.Empty<MirrorSlotPlan>(), Array.Empty<NativePhysicalPlan>());

        var originMonitor = allPhysicals.FirstOrDefault(p => p.RelativeX == 0 && p.RelativeY == 0)
            ?? allPhysicals.FirstOrDefault(p => p.IsInternal)
            ?? allPhysicals[0];

        int baseX = originMonitor.RelativeX;
        int baseY = originMonitor.RelativeY;

        var byPath = allPhysicals.ToDictionary(m => m.DevicePath, m => m, StringComparer.OrdinalIgnoreCase);
        var mirroredSet = new HashSet<string>(mirroredDevicePaths, StringComparer.OrdinalIgnoreCase);

        // Interactive monitors sit at their exact normalized coordinates.
        // Parking begins directly to the right of the rightmost interactive monitor, aligned on its Y edge.
        int maxRight = int.MinValue;
        int anchorY = 0;
        foreach (var m in allPhysicals)
        {
            int nx = m.RelativeX - baseX;
            int ny = m.RelativeY - baseY;
            int right = nx + (int)m.Width;
            if (right > maxRight || (right == maxRight && Math.Abs(ny) < Math.Abs(anchorY)))
            {
                maxRight = right;
                anchorY = ny;
            }
        }
        if (maxRight == int.MinValue) maxRight = 0;

        int parkX = maxRight;
        var mirrorSlots = new List<MirrorSlotPlan>();
        foreach (string path in mirroredDevicePaths)
        {
            if (!byPath.TryGetValue(path, out var m)) continue;
            int normX = m.RelativeX - baseX;
            int normY = m.RelativeY - baseY;
            mirrorSlots.Add(new MirrorSlotPlan(
                PhysicalDevicePath: m.DevicePath,
                VddX: normX,
                VddY: normY,
                ParkedPhysicalX: parkX,
                ParkedPhysicalY: anchorY,
                Width: m.Width,
                Height: m.Height,
                RefreshHz: ComputeRoundedRefreshHz(m.RefreshNum, m.RefreshDen),
                DpiPercent: m.DpiPercent,
                Rotation: m.Rotation == 0 ? 1u : m.Rotation));
            parkX += (int)m.Width;
        }

        var nativePhysicals = new List<NativePhysicalPlan>();
        foreach (var m in allPhysicals)
        {
            if (mirroredSet.Contains(m.DevicePath)) continue;
            nativePhysicals.Add(new NativePhysicalPlan(
                PhysicalDevicePath: m.DevicePath,
                X: m.RelativeX - baseX,
                Y: m.RelativeY - baseY));
        }

        return new MultiMirrorLayoutPlan(mirrorSlots, nativePhysicals);
    }

    public static bool IsVirtualCloneProxyPath(
        uint sourceAdapterLow,
        int sourceAdapterHigh,
        uint targetAdapterLow,
        int targetAdapterHigh,
        ISet<(uint Low, int High)> vddAdapterLuids) =>
        vddAdapterLuids.Contains((sourceAdapterLow, sourceAdapterHigh)) ||
        vddAdapterLuids.Contains((targetAdapterLow, targetAdapterHigh));

    public static bool IsIndirectDisplayAdapterPath(string? adapterDevicePath)
    {
        if (string.IsNullOrWhiteSpace(adapterDevicePath))
            return false;

        return adapterDevicePath.Contains("ROOT#DISPLAY", StringComparison.OrdinalIgnoreCase) ||
               adapterDevicePath.Contains("SWD#", StringComparison.OrdinalIgnoreCase) ||
               adapterDevicePath.Contains("IndirectDisplay", StringComparison.OrdinalIgnoreCase);
    }

    public readonly record struct ActivePathSummary(
        uint SourceAdapterLow,
        int SourceAdapterHigh,
        uint SourceId,
        uint TargetAdapterLow,
        int TargetAdapterHigh,
        uint TargetId,
        bool IsVddTarget,
        bool AdapterPathKnown,
        bool IsIndirectAdapter);

    public static bool HasVddOrCrossAdapterClone(IReadOnlyList<ActivePathSummary> activePaths)
    {
        if (activePaths.Count == 0)
            return false;

        var countsBySource = new Dictionary<SourceKey, (int Total, int Vdd)>();
        foreach (var p in activePaths)
        {
            if (!p.IsVddTarget && p.AdapterPathKnown && p.IsIndirectAdapter)
                return true;

            if (p.IsVddTarget && p.AdapterPathKnown && !p.IsIndirectAdapter)
                return true;

            var key = new SourceKey(p.SourceAdapterLow, p.SourceAdapterHigh, p.SourceId);
            countsBySource.TryGetValue(key, out var cur);
            countsBySource[key] = (cur.Total + 1, cur.Vdd + (p.IsVddTarget ? 1 : 0));
        }

        foreach (var counts in countsBySource.Values)
        {
            if (counts.Total > 1 && counts.Vdd > 0)
                return true;
        }

        return false;
    }

    public static IReadOnlyList<(int X, int Y)> EnsureHasOrigin(
        IReadOnlyList<(int X, int Y)> positions,
        int preferredOriginIndex = 0)
    {
        if (positions.Count == 0)
            return positions;

        for (int i = 0; i < positions.Count; i++)
        {
            if (positions[i].X == 0 && positions[i].Y == 0)
                return positions;
        }

        int anchorIdx = Math.Clamp(preferredOriginIndex, 0, positions.Count - 1);
        var (anchorX, anchorY) = positions[anchorIdx];
        var shifted = new (int X, int Y)[positions.Count];
        for (int i = 0; i < positions.Count; i++)
            shifted[i] = (positions[i].X - anchorX, positions[i].Y - anchorY);

        return shifted;
    }

    public static MonitorRect ComputeShiftedNormalRect(MonitorRect normalRect, MonitorRect src, MonitorRect dst)
    {
        if (dst.IsEmpty)
            return normalRect;

        int rawW = normalRect.Width > 0 ? normalRect.Width : Math.Min(1100, dst.Width);
        int rawH = normalRect.Height > 0 ? normalRect.Height : Math.Min(720, dst.Height);
        int w = Math.Clamp(rawW, Math.Min(120, Math.Max(1, dst.Width)), Math.Max(1, dst.Width));
        int h = Math.Clamp(rawH, Math.Min(60, Math.Max(1, dst.Height)), Math.Max(1, dst.Height));

        int relX = normalRect.IsEmpty ? Math.Max(0, (dst.Width - w) / 2) : (normalRect.Left - src.Left);
        int relY = normalRect.IsEmpty ? Math.Max(0, (dst.Height - h) / 2) : (normalRect.Top - src.Top);

        int maxX = Math.Max(dst.Left, dst.Right - w);
        int maxY = Math.Max(dst.Top, dst.Bottom - h);
        int nx = Math.Clamp(dst.Left + relX, dst.Left, maxX);
        int ny = Math.Clamp(dst.Top + relY, dst.Top, maxY);
        return new MonitorRect(nx, ny, w, h);
    }

    public static bool DoPhysicalTopologiesMatch(
        IReadOnlyList<PhysicalMonitorSnapshot> cached,
        IReadOnlyList<PhysicalMonitorSnapshot> live)
    {
        if (cached.Count != live.Count)
            return false;

        var liveByPath = new Dictionary<string, PhysicalMonitorSnapshot>(live.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in live)
        {
            if (string.IsNullOrEmpty(item.DevicePath) || !liveByPath.TryAdd(item.DevicePath, item))
                return false;
        }

        foreach (var c in cached)
        {
            if (string.IsNullOrEmpty(c.DevicePath) || !liveByPath.TryGetValue(c.DevicePath, out var l))
                return false;

            if (c.Width != l.Width ||
                c.Height != l.Height ||
                c.RelativeX != l.RelativeX ||
                c.RelativeY != l.RelativeY)
            {
                return false;
            }
        }

        return true;
    }
}

public static class GlassBridgeMath
{
    public static bool IsEligibleForGlassBridge(MonitorRect windowRect, MonitorRect virtualMonitor)
    {
        if (windowRect.Width < 16 || windowRect.Height < 16 || virtualMonitor.IsEmpty)
            return false;

        return windowRect.Width <= virtualMonitor.Width + 32 &&
               windowRect.Height <= virtualMonitor.Height + 32;
    }

    public static bool ShouldTrackPhysicalRegionGlassWindow(
        bool alreadyBridged,
        MonitorRect windowRect,
        MonitorRect virtualMonitor) =>
        alreadyBridged && IsEligibleForGlassBridge(windowRect, virtualMonitor);

    public static bool TryMapVirtualToPhysical(
        MonitorRect windowRect,
        IReadOnlyList<(MonitorRect Virtual, MonitorRect Physical)> pairs,
        out int physX,
        out int physY,
        out int pairIndex)
    {
        physX = windowRect.Left;
        physY = windowRect.Top;
        pairIndex = -1;
        if (windowRect.IsEmpty || pairs.Count == 0)
            return false;

        long bestOverlap = 0;
        for (int i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            if (pair.Virtual.IsEmpty || pair.Physical.IsEmpty) continue;
            if (pair.Virtual.Contains(windowRect.CenterX, windowRect.CenterY))
            {
                pairIndex = i;
                bestOverlap = long.MaxValue;
                break;
            }
            long overlap = windowRect.IntersectionArea(pair.Virtual);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                pairIndex = i;
            }
        }

        if (pairIndex < 0 || bestOverlap <= 0)
            return false;

        var matched = pairs[pairIndex];
        if (!IsEligibleForGlassBridge(windowRect, matched.Virtual))
        {
            pairIndex = -1;
            return false;
        }

        int relX = windowRect.Left - matched.Virtual.Left;
        int relY = windowRect.Top - matched.Virtual.Top;
        int maxX = Math.Max(matched.Physical.Left, matched.Physical.Right - windowRect.Width);
        int maxY = Math.Max(matched.Physical.Top, matched.Physical.Bottom - windowRect.Height);
        physX = Math.Clamp(matched.Physical.Left + relX, matched.Physical.Left, maxX);
        physY = Math.Clamp(matched.Physical.Top + relY, matched.Physical.Top, maxY);
        return true;
    }

    public static GlassPortalRect BuildPortalRect(
        IntPtr hwnd,
        MonitorRect physicalWindowRect,
        MonitorRect virtualMonitor,
        MonitorRect physicalMonitor,
        uint processId = 0)
    {
        int offsetX = physicalMonitor.Left - virtualMonitor.Left;
        int offsetY = physicalMonitor.Top - virtualMonitor.Top;
        var shadow = new MonitorRect(
            physicalWindowRect.Left - offsetX,
            physicalWindowRect.Top - offsetY,
            physicalWindowRect.Width,
            physicalWindowRect.Height);
        return new GlassPortalRect(
            hwnd,
            shadow,
            physicalWindowRect,
            virtualMonitor,
            physicalMonitor,
            offsetX,
            offsetY,
            processId);
    }

    public static bool ShouldCreateInteractivePortal(long exStyle, long wsExTransparent) =>
        (exStyle & wsExTransparent) == 0;

    public static BridgedGlassRegion BuildBridgedRegion(
        IntPtr hwnd,
        MonitorRect physicalTarget,
        MonitorRect virtualMonitor,
        MonitorRect physicalMonitor,
        uint processId,
        bool isInteractive)
    {
        var p = BuildPortalRect(hwnd, physicalTarget, virtualMonitor, physicalMonitor, processId);
        return new BridgedGlassRegion(
            p.Hwnd,
            p.ProcessId,
            p.VirtualShadow,
            p.PhysicalTarget,
            p.VirtualMonitor,
            p.PhysicalMonitor,
            p.OffsetX,
            p.OffsetY,
            isInteractive);
    }

    public static bool TryResolveCursorOverlayRegion(
        int cursorX,
        int cursorY,
        IReadOnlyList<BridgedGlassRegion> regions,
        out BridgedGlassRegion matched,
        out int physCursorX,
        out int physCursorY)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantInteractive = pass == 0;
            for (int i = 0; i < regions.Count; i++)
            {
                var r = regions[i];
                if (r.IsInteractive != wantInteractive)
                    continue;
                if (r.VirtualShadow.IsEmpty || r.PhysicalTarget.IsEmpty || r.PhysicalMonitor.IsEmpty)
                    continue;

                if (cursorX >= r.VirtualShadow.Left - 20 &&
                    cursorX < r.VirtualShadow.Right + 20 &&
                    cursorY >= r.VirtualShadow.Top - 20 &&
                    cursorY < r.VirtualShadow.Bottom + 16)
                {
                    matched = r;
                    physCursorX = cursorX + r.OffsetX;
                    physCursorY = cursorY + r.OffsetY;
                    return true;
                }

                if (cursorX >= r.PhysicalTarget.Left - 20 &&
                    cursorX < r.PhysicalTarget.Right + 20 &&
                    cursorY >= r.PhysicalTarget.Top - 20 &&
                    cursorY < r.PhysicalTarget.Bottom + 16)
                {
                    matched = r;
                    physCursorX = cursorX;
                    physCursorY = cursorY;
                    return true;
                }
            }
        }

        matched = default;
        physCursorX = cursorX;
        physCursorY = cursorY;
        return false;
    }

    public static IReadOnlyList<IntPtr> FilterBridgedHandlesOnMonitor(
        IReadOnlyList<BridgedGlassHandle> handles,
        MonitorRect physicalBounds)
    {
        if (handles.Count == 0 || physicalBounds.IsEmpty)
            return Array.Empty<IntPtr>();

        List<IntPtr>? matches = null;
        for (int i = 0; i < handles.Count; i++)
        {
            var entry = handles[i];
            if (entry.PhysicalMonitor == physicalBounds && entry.Hwnd != IntPtr.Zero)
            {
                matches ??= new List<IntPtr>(handles.Count);
                if (!matches.Contains(entry.Hwnd))
                    matches.Add(entry.Hwnd);
            }
        }

        return matches ?? (IReadOnlyList<IntPtr>)Array.Empty<IntPtr>();
    }

    public static bool ContainsBridgedHandle(
        IReadOnlyList<BridgedGlassHandle> handles,
        IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || handles.Count == 0)
            return false;

        for (int i = 0; i < handles.Count; i++)
        {
            if (handles[i].Hwnd == hwnd)
                return true;
        }

        return false;
    }
}

public static class WindowRectMapper
{
    public static bool ShouldRescue(
        MonitorRect windowRect,
        MonitorRect ghostBounds,
        IReadOnlyList<MonitorRect> physicalBounds)
    {
        if (windowRect.IsEmpty || ghostBounds.IsEmpty) return false;
        if (!ghostBounds.Contains(windowRect.CenterX, windowRect.CenterY)) return false;

        long ghostOverlap = windowRect.IntersectionArea(ghostBounds);
        long physOverlap = 0;
        foreach (var p in physicalBounds)
        {
            physOverlap += windowRect.IntersectionArea(p);
        }

        return ghostOverlap > physOverlap;
    }

    public static MonitorRect MapToTargetWorkArea(
        MonitorRect windowRect,
        MonitorRect ghostBounds,
        MonitorRect targetWorkArea)
    {
        int width = Math.Clamp(windowRect.Width, 120, Math.Max(120, targetWorkArea.Width));
        int height = Math.Clamp(windowRect.Height, 80, Math.Max(80, targetWorkArea.Height));

        int relX = windowRect.Left - ghostBounds.Left;
        int relY = windowRect.Top - ghostBounds.Top;

        int maxX = Math.Max(targetWorkArea.Left, targetWorkArea.Right - width);
        int maxY = Math.Max(targetWorkArea.Top, targetWorkArea.Bottom - height);

        int newX = Math.Clamp(targetWorkArea.Left + relX, targetWorkArea.Left, maxX);
        int newY = Math.Clamp(targetWorkArea.Top + relY, targetWorkArea.Top, maxY);

        return new MonitorRect(newX, newY, width, height);
    }

    public static MonitorRect MapShellFlyoutToMonitor(
        MonitorRect flyoutRect,
        MonitorRect ghostBounds,
        MonitorRect targetMonitorBounds)
    {
        int width = flyoutRect.Width;
        int height = flyoutRect.Height;

        int relX = flyoutRect.Left - ghostBounds.Left;
        int relY = flyoutRect.Top - ghostBounds.Top;

        int maxX = Math.Max(targetMonitorBounds.Left, targetMonitorBounds.Right - width);
        int maxY = Math.Max(targetMonitorBounds.Top, targetMonitorBounds.Bottom - height);

        int newX = Math.Clamp(targetMonitorBounds.Left + relX, targetMonitorBounds.Left, maxX);
        int newY = Math.Clamp(targetMonitorBounds.Top + relY, targetMonitorBounds.Top, maxY);

        return new MonitorRect(newX, newY, width, height);
    }

    public static (int X, int Y) ComputeCenteredPosition(
        MonitorRect workArea,
        int windowWidth,
        int windowHeight)
    {
        if (workArea.IsEmpty) return (0, 0);

        int w = Math.Max(0, windowWidth);
        int h = Math.Max(0, windowHeight);

        int centeredX = workArea.Left + (workArea.Width - w) / 2;
        int centeredY = workArea.Top + (workArea.Height - h) / 2;

        int maxX = Math.Max(workArea.Left, workArea.Right - w);
        int maxY = Math.Max(workArea.Top, workArea.Bottom - h);

        return (
            Math.Clamp(centeredX, workArea.Left, maxX),
            Math.Clamp(centeredY, workArea.Top, maxY));
    }
}

public static class MouseFenceMath
{
    public static (int X, int Y, bool Clamped) ClampToPhysical(
        int x,
        int y,
        MonitorRect ghostBounds,
        IReadOnlyList<MonitorRect> physicalBounds)
    {
        if (physicalBounds.Count == 0 || ghostBounds.IsEmpty)
            return (x, y, false);

        foreach (var p in physicalBounds)
        {
            if (p.Contains(x, y))
                return (x, y, false);
        }

        if (!ghostBounds.Contains(x, y))
        {
            // Also handle coordinates beyond ghost boundaries if pointer overshot far left/up
            bool insideAny = false;
            foreach (var p in physicalBounds)
            {
                if (p.Contains(x, y)) { insideAny = true; break; }
            }
            if (insideAny) return (x, y, false);
        }

        long bestDistSq = long.MaxValue;
        int bestX = x;
        int bestY = y;

        foreach (var p in physicalBounds)
        {
            if (p.IsEmpty) continue;
            int minX = p.Width > 2 ? p.Left + 1 : p.Left;
            int maxX = p.Width > 2 ? p.Right - 2 : p.Right - 1;
            int minY = p.Height > 2 ? p.Top + 1 : p.Top;
            int maxY = p.Height > 2 ? p.Bottom - 2 : p.Bottom - 1;

            int cx = Math.Clamp(x, minX, maxX);
            int cy = Math.Clamp(y, minY, maxY);

            long dx = cx - x;
            long dy = cy - y;
            long distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestX = cx;
                bestY = cy;
            }
        }

        bool changed = bestX != x || bestY != y;
        return (bestX, bestY, changed);
    }
}

public static class GameDetectionRules
{
    private static readonly HashSet<string> NonGameProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost",
        "LockApp", "ApplicationFrameHost", "SystemSettings", "Taskmgr",
        "firefox", "chrome", "msedge", "brave", "zen", "opera", "vivaldi",
        "Code", "Antigravity", "devenv", "WindowsTerminal", "cmd", "powershell", "pwsh",
        "Discord", "Spotify", "Notion", "vlc", "mpv", "potplayermini64", "obs64",
        "GhostDisplay.App", "BinaryNinja", "binaryninja"
    };

    private static readonly string[] KnownGamePathFragments =
    {
        @"\steamapps\common\",
        @"\Epic Games\",
        @"\Riot Games\",
        @"\XboxGames\",
        @"\GOG Galaxy\Games\",
        @"\Ubisoft Game Launcher\games\"
    };

    public static bool IsFullscreenGame(
        string? processName,
        string? executablePath,
        MonitorRect windowRect,
        MonitorRect monitorBounds,
        bool isD3DFullscreenNotification,
        ISet<string>? customGameList)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        if (NonGameProcesses.Contains(processName)) return false;

        bool coversMonitor = !monitorBounds.IsEmpty && !windowRect.IsEmpty &&
            windowRect.Left <= monitorBounds.Left + 2 &&
            windowRect.Top <= monitorBounds.Top + 2 &&
            windowRect.Right >= monitorBounds.Right - 2 &&
            windowRect.Bottom >= monitorBounds.Bottom - 2;

        if (!coversMonitor && !isD3DFullscreenNotification) return false;

        if (customGameList != null && customGameList.Contains(processName))
            return true;

        if (isD3DFullscreenNotification)
            return true;

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            foreach (var frag in KnownGamePathFragments)
            {
                if (executablePath.Contains(frag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }
}

public static class GpuPreferenceMath
{
    private static List<string> FilterPreferenceTokens(string? existingValue, params string[] excludedKeys)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(existingValue))
            return tokens;

        foreach (var raw in existingValue.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = raw.Trim();
            int eq = trimmed.IndexOf('=');
            if (eq <= 0 || eq >= trimmed.Length - 1) continue;

            bool validAscii = true;
            foreach (char ch in trimmed)
            {
                if (ch < 0x20 || ch > 0x7E)
                {
                    validAscii = false;
                    break;
                }
            }
            if (!validAscii) continue;

            string key = trimmed[..eq].Trim();
            bool excluded = false;
            foreach (string ex in excludedKeys)
            {
                if (key.Equals(ex, StringComparison.OrdinalIgnoreCase))
                {
                    excluded = true;
                    break;
                }
            }
            if (excluded) continue;

            string val = trimmed[(eq + 1)..].Trim();
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(val))
                tokens.Add($"{key}={val}");
        }

        return tokens;
    }

    public static string BuildHighPerfValue(string? existingValue)
    {
        var tokens = FilterPreferenceTokens(existingValue, "GpuPreference", "SpecificAdapter");
        tokens.Add("GpuPreference=2");
        return string.Join(';', tokens) + ";";
    }

    public static string BuildSpecificAdapterHighPerfValue(string? existingValue, string? adapterToken)
    {
        if (string.IsNullOrWhiteSpace(adapterToken))
            return BuildHighPerfValue(existingValue);

        var tokens = FilterPreferenceTokens(existingValue, "GpuPreference", "SpecificAdapter");
        tokens.Add($"SpecificAdapter={adapterToken.Trim()}");
        tokens.Add("GpuPreference=1073741824");
        return string.Join(';', tokens) + ";";
    }

    public static string BuildGlobalHighPerfSettingsValue(string? existingValue, string? adapterToken)
    {
        var tokens = FilterPreferenceTokens(existingValue, "HighPerfAdapter");
        bool hasSwapEffectUpgrade = tokens.Exists(t =>
            t.StartsWith("SwapEffectUpgradeEnable=", StringComparison.OrdinalIgnoreCase));
        if (!hasSwapEffectUpgrade)
            tokens.Insert(0, "SwapEffectUpgradeEnable=1");

        if (!string.IsNullOrWhiteSpace(adapterToken))
            tokens.Add($"HighPerfAdapter={adapterToken.Trim()}");

        return string.Join(';', tokens) + ";";
    }

    public static string? TryExtractHighPerfAdapterToken(string? globalSettingsValue)
    {
        if (string.IsNullOrWhiteSpace(globalSettingsValue))
            return null;

        foreach (var raw in globalSettingsValue.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = raw.Trim();
            int eq = trimmed.IndexOf('=');
            if (eq <= 0 || eq >= trimmed.Length - 1) continue;
            if (trimmed[..eq].Trim().Equals("HighPerfAdapter", StringComparison.OrdinalIgnoreCase))
            {
                string val = trimmed[(eq + 1)..].Trim();
                return string.IsNullOrEmpty(val) ? null : val;
            }
        }
        return null;
    }

    public static bool IsPhysicalPanelOverlayKey(string? regValueName)
    {
        if (string.IsNullOrWhiteSpace(regValueName))
            return false;

        return regValueName.Contains("NotchPixel", StringComparison.OrdinalIgnoreCase) ||
               regValueName.Contains("Thockly", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsHarmfulDwmOverride(string? regValueName, string? regValueData)
    {
        if (string.IsNullOrWhiteSpace(regValueName) || string.IsNullOrWhiteSpace(regValueData))
            return false;

        if (!regValueName.TrimEnd().EndsWith(@"\dwm.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        return regValueData.Contains("SwapEffectUpgradeEnable=0", StringComparison.OrdinalIgnoreCase) ||
               regValueData.Contains("SpecificAdapter=8086", StringComparison.OrdinalIgnoreCase) ||
               regValueData.Contains("GpuPreference=1", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryBuildMsixAumidKey(string? exePath, string? appxManifestXml, out string aumidKey)
    {
        aumidKey = "";
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        string normalized = exePath.Trim().Replace('/', '\\');
        const string marker = @"\WindowsApps\";
        int markerIdx = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIdx < 0)
            return false;

        string afterMarker = normalized[(markerIdx + marker.Length)..];
        int slashIdx = afterMarker.IndexOf('\\');
        string packageFolder = slashIdx > 0 ? afterMarker[..slashIdx] : afterMarker;
        int lastUnderscore = packageFolder.LastIndexOf('_');
        if (lastUnderscore <= 0 || lastUnderscore >= packageFolder.Length - 1)
            return false;

        string publisherId = packageFolder[(lastUnderscore + 1)..].Trim();
        int firstUnderscore = packageFolder.IndexOf('_');
        string fallbackPkgName = firstUnderscore > 0 ? packageFolder[..firstUnderscore].Trim() : "";
        string exeFileName = Path.GetFileName(normalized);

        string identityName = fallbackPkgName;
        string appId = "";

        if (!string.IsNullOrWhiteSpace(appxManifestXml))
        {
            try
            {
                var doc = new System.Xml.XmlDocument();
                doc.LoadXml(appxManifestXml);
                var nsmgr = new System.Xml.XmlNamespaceManager(doc.NameTable);
                string rootNs = doc.DocumentElement?.NamespaceURI ?? "";
                if (!string.IsNullOrEmpty(rootNs))
                    nsmgr.AddNamespace("m", rootNs);

                var idNode = !string.IsNullOrEmpty(rootNs)
                    ? doc.SelectSingleNode("/m:Package/m:Identity", nsmgr)
                    : doc.SelectSingleNode("/Package/Identity");
                string? xmlName = idNode?.Attributes?["Name"]?.Value?.Trim();
                if (!string.IsNullOrEmpty(xmlName))
                    identityName = xmlName;

                var appNodes = !string.IsNullOrEmpty(rootNs)
                    ? doc.SelectNodes("/m:Package/m:Applications/m:Application", nsmgr)
                    : doc.SelectNodes("/Package/Applications/Application");
                if (appNodes != null)
                {
                    foreach (System.Xml.XmlNode appNode in appNodes)
                    {
                        string? id = appNode.Attributes?["Id"]?.Value?.Trim();
                        if (string.IsNullOrEmpty(id))
                            continue;

                        if (string.IsNullOrEmpty(appId))
                            appId = id;

                        string? appExe = appNode.Attributes?["Executable"]?.Value?.Trim();
                        if (!string.IsNullOrEmpty(appExe) &&
                            string.Equals(Path.GetFileName(appExe), exeFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            appId = id;
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        if (string.IsNullOrEmpty(appId) && !string.IsNullOrEmpty(exeFileName))
            appId = Path.GetFileNameWithoutExtension(exeFileName);

        if (string.IsNullOrEmpty(identityName) || string.IsNullOrEmpty(publisherId) || string.IsNullOrEmpty(appId))
            return false;

        aumidKey = $"{identityName}_{publisherId}!{appId}";
        return true;
    }

    public readonly record struct PreEngageWindowCandidate(
        int Pid,
        string ProcessName,
        string ExePath,
        bool IsForeground,
        bool HasDwmBackdropOrLayered,
        bool StartedBeforeEngage,
        bool JustRoutedThisSession,
        int ZOrderRank,
        int WindowArea);

    private static readonly HashSet<string> ExcludedAutoOffloadProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "smss",
        "svchost",
        "fontdrvhost",
        "conhost",
        "dllhost",
        "RuntimeBroker",
        "sihost",
        "ctfmon",
        "audiodg",
        "WmiPrvSE",
        "SearchIndexer",
        "LockApp",
        "ApplicationFrameHost",
        "UserOOBEBroker",
        "ShellHost",
        "TextInputHost",
        "SecurityHealthSystray",
        "SystemSettings",
        "WidgetService",
        "Widgets",
        "smartscreen",
        "GhostDisplay.App",
        "GhostDisplay",
        "nvcontainer",
        "NVDisplay.Container",
        "igfxEM",
        "igfxCUIService",
        "OneApp.IGCC.WinService"
    };

    private static readonly HashSet<string> ExcludedDwmSpikeShellHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "ShellExperienceHost",
        "Taskmgr"
    };

    public static bool IsUserDesktopAutoOffloadCandidate(string? processName, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(exePath))
            return false;

        string cleanProc = Path.GetFileNameWithoutExtension(processName.Trim());
        if (string.IsNullOrEmpty(cleanProc) || ExcludedAutoOffloadProcesses.Contains(cleanProc))
            return false;

        if (IsPhysicalPanelOverlayKey(exePath) || IsPhysicalPanelOverlayKey(cleanProc))
            return false;

        string normalized = exePath.Trim().Replace('/', '\\');
        if (normalized.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\Windows\Servicing\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\Windows\ImmersiveControlPanel\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static bool IsPreEngageDwmSpikeExcludedProcess(string? processName, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(exePath))
            return true;

        string cleanProc = Path.GetFileNameWithoutExtension(processName.Trim());
        if (ExcludedDwmSpikeShellHosts.Contains(cleanProc))
            return true;

        return !IsUserDesktopAutoOffloadCandidate(cleanProc, exePath);
    }

    public static IReadOnlyList<PreEngageWindowCandidate> SelectPreEngageDwmSpikeCandidates(
        IEnumerable<PreEngageWindowCandidate> candidates)
    {
        if (candidates == null)
            return Array.Empty<PreEngageWindowCandidate>();

        var bestByExe = new Dictionary<string, (PreEngageWindowCandidate Candidate, int Score)>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            if (!c.StartedBeforeEngage || IsPreEngageDwmSpikeExcludedProcess(c.ProcessName, c.ExePath))
                continue;

            int score = 0;
            if (c.IsForeground) score += 1000;
            if (c.HasDwmBackdropOrLayered) score += 350;
            if (c.JustRoutedThisSession) score += 250;
            if (c.WindowArea >= 40_000) score += 100;
            score += Math.Max(0, 60 - (Math.Max(0, c.ZOrderRank) * 5));

            string key = c.ExePath.Trim();
            if (!bestByExe.TryGetValue(key, out var existing) || score > existing.Score)
                bestByExe[key] = (c, score);
        }

        return bestByExe.Values
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Candidate.WindowArea)
            .Select(x => x.Candidate)
            .ToList();
    }
}

public static class MirrorMouseRouterMath
{
    public readonly record struct RouteResult(
        int NextX,
        int NextY,
        bool ConsumeAndWarp,
        bool NowOnExternal,
        bool UpdateWarpTime);

    public static RouteResult RoutePointer(
        int x,
        int y,
        MonitorRect ghostBounds,
        MonitorRect panelBounds,
        IReadOnlyList<MonitorRect> externalBounds,
        bool wasOnExternal,
        long nowMs,
        long lastWarpMs)
    {
        if (ghostBounds.Contains(x, y))
            return new RouteResult(x, y, ConsumeAndWarp: false, NowOnExternal: false, UpdateWarpTime: false);

        foreach (var ext in externalBounds)
        {
            if (ext.Contains(x, y))
                return new RouteResult(x, y, ConsumeAndWarp: false, NowOnExternal: true, UpdateWarpTime: false);
        }

        if (nowMs - lastWarpMs < 180)
            return new RouteResult(x, y, ConsumeAndWarp: true, NowOnExternal: wasOnExternal, UpdateWarpTime: false);

        if (externalBounds.Count > 0 && panelBounds.Contains(x, y))
        {
            var firstExt = externalBounds[0];
            if (wasOnExternal || x >= panelBounds.CenterX)
            {
                int nx = Math.Max(ghostBounds.Left + 1, ghostBounds.Right - 24);
                int ny = Math.Clamp(y, ghostBounds.Top, ghostBounds.Bottom - 1);
                return new RouteResult(nx, ny, ConsumeAndWarp: true, NowOnExternal: false, UpdateWarpTime: true);
            }
            else
            {
                int nx = Math.Min(firstExt.Right - 2, firstExt.Left + 24);
                int ny = Math.Clamp(y, firstExt.Top, firstExt.Bottom - 1);
                return new RouteResult(nx, ny, ConsumeAndWarp: true, NowOnExternal: true, UpdateWarpTime: true);
            }
        }

        int clampedX = Math.Clamp(x, ghostBounds.Left, ghostBounds.Right - 1);
        int clampedY = Math.Clamp(y, ghostBounds.Top, ghostBounds.Bottom - 1);
        return new RouteResult(clampedX, clampedY, ConsumeAndWarp: true, NowOnExternal: false, UpdateWarpTime: false);
    }

    public static bool IsPointInsideAnyBounds(int x, int y, IReadOnlyList<MonitorRect> bounds)
    {
        for (int i = 0; i < bounds.Count; i++)
        {
            var rect = bounds[i];
            if (!rect.IsEmpty && rect.Contains(x, y))
                return true;
        }
        return false;
    }

    public static (int NextX, int NextY, bool ConsumeAndWarp) ClampToInteractiveBounds(
        int x,
        int y,
        IReadOnlyList<MonitorRect> interactiveBounds)
    {
        if (interactiveBounds.Count == 0 || IsPointInsideAnyBounds(x, y, interactiveBounds))
            return (x, y, false);

        long bestDistSq = long.MaxValue;
        int bestX = x;
        int bestY = y;
        bool found = false;

        foreach (var rect in interactiveBounds)
        {
            if (rect.IsEmpty) continue;
            int cx = Math.Clamp(x, rect.Left, rect.Right - 1);
            int cy = Math.Clamp(y, rect.Top, rect.Bottom - 1);
            long dx = cx - x;
            long dy = cy - y;
            long distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestX = cx;
                bestY = cy;
                found = true;
            }
        }

        return found ? (bestX, bestY, true) : (x, y, false);
    }

    public readonly record struct PortalRouteResult(
        int NextX,
        int NextY,
        bool ConsumeAndWarp,
        bool NowInPortal,
        int ActivePortalIndex,
        bool UpdateWarpTime,
        bool ConsumeOnly = false);

    public static bool ShouldEnterPortalPoint(
        int x,
        int y,
        IReadOnlyList<GlassPortalRect> portals,
        bool leftButtonDown,
        bool portalsPaused,
        long nowMs,
        long lastPortalWarpMs,
        out int portalIndex,
        out int physX,
        out int physY)
    {
        if (!portalsPaused && !leftButtonDown && nowMs - lastPortalWarpMs >= 40)
        {
            for (int i = 0; i < portals.Count; i++)
            {
                var p = portals[i];
                if (p.VirtualShadow.IsEmpty || p.PhysicalMonitor.IsEmpty) continue;
                if (p.VirtualShadow.Contains(x, y))
                {
                    physX = Math.Clamp(x + p.OffsetX, p.PhysicalMonitor.Left, p.PhysicalMonitor.Right - 1);
                    physY = Math.Clamp(y + p.OffsetY, p.PhysicalMonitor.Top, p.PhysicalMonitor.Bottom - 1);
                    portalIndex = i;
                    return true;
                }
            }
        }

        portalIndex = -1;
        physX = x;
        physY = y;
        return false;
    }

    public static PortalRouteResult RoutePointerWithPortals(
        int x,
        int y,
        IReadOnlyList<MonitorRect> interactiveBounds,
        IReadOnlyList<GlassPortalRect> portals,
        bool currentlyInPortal,
        int activePortalIndex,
        bool leftButtonDown,
        long nowMs,
        long lastPortalWarpMs,
        int fallbackOffsetX = 0,
        int fallbackOffsetY = 0)
    {
        if (!currentlyInPortal)
        {
            if (ShouldEnterPortalPoint(
                    x, y, portals, leftButtonDown, portalsPaused: false,
                    nowMs, lastPortalWarpMs, out int enterIdx, out int px, out int py))
            {
                return new PortalRouteResult(px, py, ConsumeAndWarp: true, NowInPortal: true, ActivePortalIndex: enterIdx, UpdateWarpTime: true);
            }

            var (cx, cy, consume) = ClampToInteractiveBounds(x, y, interactiveBounds);
            return new PortalRouteResult(cx, cy, consume, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: false);
        }

        bool inInteractive = IsPointInsideAnyBounds(x, y, interactiveBounds);

        int resolvedIdx = (activePortalIndex >= 0 && activePortalIndex < portals.Count) ? activePortalIndex : -1;
        if (resolvedIdx < 0)
        {
            for (int i = 0; i < portals.Count; i++)
            {
                if (ContainsInflated(portals[i].PhysicalTarget, x, y, 8) || portals[i].PhysicalMonitor.Contains(x, y))
                {
                    resolvedIdx = i;
                    break;
                }
            }
        }

        if (resolvedIdx < 0 || portals.Count == 0)
        {
            if (inInteractive)
                return new PortalRouteResult(x, y, ConsumeAndWarp: false, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: false);

            var (fx, fy, _) = ClampToInteractiveBounds(x - fallbackOffsetX, y - fallbackOffsetY, interactiveBounds);
            return new PortalRouteResult(fx, fy, ConsumeAndWarp: true, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: true);
        }

        var activePortal = portals[resolvedIdx];
        if (leftButtonDown)
        {
            var mon = activePortal.PhysicalMonitor;
            if (mon.IsEmpty)
                return new PortalRouteResult(x, y, ConsumeAndWarp: false, NowInPortal: true, ActivePortalIndex: resolvedIdx, UpdateWarpTime: false);

            int clampedX = Math.Clamp(x, mon.Left, mon.Right - 1);
            int clampedY = Math.Clamp(y, mon.Top, mon.Bottom - 1);
            return new PortalRouteResult(
                clampedX,
                clampedY,
                ConsumeAndWarp: clampedX != x || clampedY != y,
                NowInPortal: true,
                ActivePortalIndex: resolvedIdx,
                UpdateWarpTime: false);
        }

        // Top-bezel latch on top-docked Glass overlays (e.g. NotchPixel at Y=0): keep cursor latched at top edge instead of passing off-monitor Y<0 through ContainsInflated.
        if (!inInteractive &&
            !activePortal.PhysicalMonitor.IsEmpty &&
            y < activePortal.PhysicalMonitor.Top &&
            x >= activePortal.PhysicalTarget.Left - 8 &&
            x < activePortal.PhysicalTarget.Right + 8)
        {
            int cx = Math.Clamp(x, activePortal.PhysicalMonitor.Left, activePortal.PhysicalMonitor.Right - 1);
            int cy = activePortal.PhysicalMonitor.Top;
            return new PortalRouteResult(cx, cy, ConsumeAndWarp: true, NowInPortal: true, ActivePortalIndex: resolvedIdx, UpdateWarpTime: false);
        }

        if (ContainsInflated(activePortal.PhysicalTarget, x, y, 8))
            return new PortalRouteResult(x, y, ConsumeAndWarp: false, NowInPortal: true, ActivePortalIndex: resolvedIdx, UpdateWarpTime: false);

        for (int j = 0; j < portals.Count; j++)
        {
            if (j != resolvedIdx && ContainsInflated(portals[j].PhysicalTarget, x, y, 8))
                return new PortalRouteResult(x, y, ConsumeAndWarp: false, NowInPortal: true, ActivePortalIndex: j, UpdateWarpTime: false);
        }

        if (inInteractive)
        {
            if (nowMs - lastPortalWarpMs < 80)
                return new PortalRouteResult(x, y, ConsumeAndWarp: false, NowInPortal: true, ActivePortalIndex: resolvedIdx, UpdateWarpTime: false, ConsumeOnly: true);

            return new PortalRouteResult(x, y, ConsumeAndWarp: false, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: true, ConsumeOnly: false);
        }

        if (!activePortal.PhysicalMonitor.IsEmpty && !activePortal.PhysicalMonitor.Contains(x, y))
        {
            // Physical-side overshoot: map back to the paired virtual monitor via OffsetX/OffsetY, NEVER ClampToInteractiveBounds (which would snap to V2).
            if (x >= activePortal.PhysicalMonitor.Left - 16 && x < activePortal.PhysicalMonitor.Right + 16)
            {
                var pVMon = activePortal.VirtualMonitor;
                if (!pVMon.IsEmpty)
                {
                    int pvx = Math.Clamp(x - activePortal.OffsetX, pVMon.Left, pVMon.Right - 1);
                    int pvy = Math.Clamp(y - activePortal.OffsetY, pVMon.Top, pVMon.Bottom - 1);
                    return new PortalRouteResult(pvx, pvy, ConsumeAndWarp: true, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: true);
                }

                var (pfx, pfy, _) = ClampToInteractiveBounds(x - activePortal.OffsetX, y - activePortal.OffsetY, interactiveBounds);
                return new PortalRouteResult(pfx, pfy, ConsumeAndWarp: true, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: true);
            }

            // Virtual-side overshoot (e.g. stale coordinate above V1): clamp on the virtual side directly.
            var (clampedX, clampedY, _) = ClampToInteractiveBounds(x, y, interactiveBounds);
            return new PortalRouteResult(clampedX, clampedY, ConsumeAndWarp: true, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: true);
        }

        if (nowMs - lastPortalWarpMs < 40)
            return new PortalRouteResult(x, y, ConsumeAndWarp: false, NowInPortal: true, ActivePortalIndex: resolvedIdx, UpdateWarpTime: false);

        var vMon = activePortal.VirtualMonitor;
        if (vMon.IsEmpty)
        {
            var (fx, fy, _) = ClampToInteractiveBounds(x - activePortal.OffsetX, y - activePortal.OffsetY, interactiveBounds);
            return new PortalRouteResult(fx, fy, ConsumeAndWarp: true, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: true);
        }

        int vx = Math.Clamp(x - activePortal.OffsetX, vMon.Left, vMon.Right - 1);
        int vy = Math.Clamp(y - activePortal.OffsetY, vMon.Top, vMon.Bottom - 1);
        return new PortalRouteResult(vx, vy, ConsumeAndWarp: true, NowInPortal: false, ActivePortalIndex: -1, UpdateWarpTime: true);
    }

    public static (int NextX, int NextY, bool ConsumeAndWarp, bool MappedFromParked) ResolveParkedEscape(
        int x,
        int y,
        IReadOnlyList<MonitorRect> interactiveBounds,
        IReadOnlyList<(MonitorRect Virtual, MonitorRect Physical)> mirrorPairs,
        MonitorRect lastInteractiveMonitor,
        MonitorRect lastPortalPhysical,
        MonitorRect lastPortalVirtual,
        int lastPortalOffsetX,
        int lastPortalOffsetY,
        long nowMs,
        long lastPortalActiveMs)
    {
        if (interactiveBounds.Count == 0 || IsPointInsideAnyBounds(x, y, interactiveBounds))
            return (x, y, false, false);

        if (!lastPortalPhysical.IsEmpty &&
            !lastPortalVirtual.IsEmpty &&
            nowMs - lastPortalActiveMs <= 600 &&
            x >= lastPortalPhysical.Left - 32 &&
            x < lastPortalPhysical.Right + 32 &&
            y >= lastPortalPhysical.Top - 64 &&
            y < lastPortalPhysical.Bottom + 64)
        {
            int vx = Math.Clamp(x - lastPortalOffsetX, lastPortalVirtual.Left, lastPortalVirtual.Right - 1);
            int vy = Math.Clamp(y - lastPortalOffsetY, lastPortalVirtual.Top, lastPortalVirtual.Bottom - 1);
            return (vx, vy, true, true);
        }

        if (nowMs - lastPortalActiveMs > 600)
        {
            var (nearX, nearY, nearConsume) = ClampToInteractiveBounds(x, y, interactiveBounds);
            if (nearConsume && Math.Abs(x - nearX) <= 240 && Math.Abs(y - nearY) <= 240)
                return (nearX, nearY, true, false);
        }

        for (int i = 0; i < mirrorPairs.Count; i++)
        {
            var (vMon, pMon) = mirrorPairs[i];
            if (vMon.IsEmpty || pMon.IsEmpty)
                continue;

            bool nearParkedPhysical = pMon.Contains(x, y) ||
                (x >= pMon.Left && x < pMon.Right && y >= pMon.Top - 64 && y < pMon.Bottom + 64);
            if (!nearParkedPhysical)
                continue;

            if (!lastInteractiveMonitor.IsEmpty &&
                lastInteractiveMonitor != vMon &&
                nowMs - lastPortalActiveMs > 600)
            {
                int cx = Math.Clamp(x, lastInteractiveMonitor.Left, lastInteractiveMonitor.Right - 1);
                int cy = Math.Clamp(y, lastInteractiveMonitor.Top, lastInteractiveMonitor.Bottom - 1);
                if (Math.Abs(x - cx) <= 160 && Math.Abs(y - cy) <= 160)
                    return (cx, cy, true, false);
            }

            int offX = pMon.Left - vMon.Left;
            int offY = pMon.Top - vMon.Top;
            int vx = Math.Clamp(x - offX, vMon.Left, vMon.Right - 1);
            int vy = Math.Clamp(y - offY, vMon.Top, vMon.Bottom - 1);
            return (vx, vy, true, true);
        }

        var (fx, fy, c) = ClampToInteractiveBounds(x, y, interactiveBounds);
        return (fx, fy, c, false);
    }

    public static bool IsSuspectPortalJump(
        int fromX,
        int fromY,
        int toX,
        int toY,
        long elapsedSinceEnterMs,
        int maxJumpPx = 450,
        long windowMs = 120) =>
        elapsedSinceEnterMs >= 0 &&
        elapsedSinceEnterMs <= windowMs &&
        (Math.Abs(toX - fromX) > maxJumpPx || Math.Abs(toY - fromY) > maxJumpPx);

    private static bool ContainsInflated(MonitorRect rect, int x, int y, int pad)
    {
        if (rect.IsEmpty) return false;
        return x >= rect.Left - pad &&
               x < rect.Right + pad &&
               y >= rect.Top - pad &&
               y < rect.Bottom + pad;
    }
}

public static class PortalExitHysteresisMath
{
    public static bool ShouldExitAfterMiss(
        int consecutiveMisses,
        long firstMissMs,
        long nowMs,
        int minConsecutiveMisses = 2,
        long minSustainedMissMs = 120) =>
        consecutiveMisses >= minConsecutiveMisses && nowMs - firstMissMs >= minSustainedMissMs;
}

public static class MirrorPacingMath
{
    public static bool ShouldUseTearingPresent(int targetRefreshHz) =>
        targetRefreshHz >= 90;

    /// <summary>
    /// Tearing channels (&gt;=90Hz) use SyncInterval=0 with DXGI_PRESENT_ALLOW_TEARING.
    /// Tear-free channels (&lt;90Hz, e.g. 60Hz) use hardware VSync SyncInterval=1 with PresentFlags.None
    /// so Windows preserves hardware Independent Flip / DirectFlip (~0.4-1% iGPU) with zero tearing
    /// instead of falling back to DWM mailbox composition (SyncInterval=0 without AllowTearing).
    /// </summary>
    public static uint ComputePresentSyncInterval(bool allowTearing) =>
        allowTearing ? 0u : 1u;

    public static uint ComputeMirrorSwapChainBufferCount(bool allowTearing) =>
        allowTearing ? 2u : 3u;

    public static uint ComputeMaxFrameLatency(bool allowTearing) =>
        allowTearing ? 1u : 2u;

    public static bool ShouldPaceDesktopFrames(int virtualRefreshHz, int targetRefreshHz, bool allowTearing)
    {
        return (virtualRefreshHz > targetRefreshHz + 2) || targetRefreshHz < 90 || !allowTearing;
    }

    public static double ComputeMinPresentIntervalMs(int targetRefreshHz) =>
        (1000.0 / Math.Clamp(targetRefreshHz, 24, 480)) * 0.90;

    public static double ComputeMouseMinIntervalMs(int targetRefreshHz, bool paceDesktopFrames) =>
        paceDesktopFrames
            ? ComputeMinPresentIntervalMs(targetRefreshHz)
            : (1000.0 / Math.Clamp(targetRefreshHz, 24, 480)) * 0.935;

    public static double ComputeTargetFrameCapIntervalMs(int targetRefreshHz)
    {
        double exactPeriodMs = 1000.0 / Math.Clamp(targetRefreshHz, 24, 480);
        return Math.Max(1.0, exactPeriodMs - 0.05);
    }

    public static double ComputeFrameCapJitterAllowanceMs(int targetRefreshHz)
    {
        double exactPeriodMs = 1000.0 / Math.Clamp(targetRefreshHz, 24, 480);
        return Math.Min(2.0, exactPeriodMs * 0.25);
    }

    public static bool ShouldCapWithPhaseSlot(
        bool hasPresentedOnce,
        bool frameChanged,
        bool lastPresentWasMouseOnly,
        double nowMs,
        double lastPresentMs,
        double nextSlotMs,
        int targetRefreshHz,
        out double waitMs)
    {
        waitMs = 0.0;
        if (!hasPresentedOnce)
            return false;

        if (frameChanged && lastPresentWasMouseOnly)
            return false;

        double periodMs = 1000.0 / Math.Clamp(targetRefreshHz, 24, 480);
        double effectiveSlotMs = nextSlotMs > 0.0 ? nextSlotMs : lastPresentMs + periodMs;

        if (frameChanged)
        {
            double minGapMs = periodMs * 0.72;
            double earliestMs = Math.Max(
                lastPresentMs + minGapMs,
                effectiveSlotMs - ComputeFrameCapJitterAllowanceMs(targetRefreshHz));
            if (nowMs >= earliestMs)
                return false;

            waitMs = earliestMs - nowMs;
            return true;
        }

        double earliestMouseMs = Math.Max(
            lastPresentMs + ComputeMouseMinIntervalMs(targetRefreshHz, paceDesktopFrames: false),
            effectiveSlotMs);
        if (nowMs >= earliestMouseMs)
            return false;

        waitMs = earliestMouseMs - nowMs;
        return true;
    }

    public static double AdvanceFrameCapSlotMs(
        double nowMs,
        double prevNextSlotMs,
        int targetRefreshHz,
        bool isMouseToDesktopUpgrade = false)
    {
        double periodMs = 1000.0 / Math.Clamp(targetRefreshHz, 24, 480);
        if (isMouseToDesktopUpgrade || prevNextSlotMs <= 0.0 || nowMs - prevNextSlotMs > periodMs * 1.5)
            return nowMs + periodMs;

        return Math.Max(nowMs + periodMs * 0.5, prevNextSlotMs + periodMs);
    }

    public static bool ShouldCapExcessRefreshRate(
        bool hasPresentedOnce,
        bool frameChanged,
        bool lastPresentWasMouseOnly,
        double elapsedSinceLastPresentMs,
        int targetRefreshHz)
    {
        if (!hasPresentedOnce)
            return false;

        if (frameChanged && lastPresentWasMouseOnly)
            return false;

        return elapsedSinceLastPresentMs < ComputeTargetFrameCapIntervalMs(targetRefreshHz);
    }

    public static uint ComputeAcquireTimeoutMs(
        bool hasPending,
        double elapsedSinceLastPresentMs,
        int targetRefreshHz,
        bool paceDesktopFrames,
        bool cursorActiveRecently = false)
    {
        if (!hasPending)
        {
            if (cursorActiveRecently)
                return targetRefreshHz >= 90 ? 2u : 4u;
            return 16u;
        }

        if (!paceDesktopFrames)
            return 1u;

        double rem = ComputeMinPresentIntervalMs(targetRefreshHz) - elapsedSinceLastPresentMs;
        if (rem <= 0.5)
            return 0u;

        return (uint)Math.Clamp((int)Math.Ceiling(rem), 1, 8);
    }

    public static double ComputeHighResPendingWaitMs(
        bool hasPending,
        bool pendingFramePresent,
        bool paceDesktopFrames,
        double elapsedSinceLastPresentMs,
        int targetRefreshHz)
    {
        if (!hasPending)
            return 0.0;

        if (pendingFramePresent && !paceDesktopFrames)
            return 0.0;

        double targetMs = paceDesktopFrames
            ? ComputeMinPresentIntervalMs(targetRefreshHz)
            : ComputeMouseMinIntervalMs(targetRefreshHz, false);
        double rem = targetMs - elapsedSinceLastPresentMs;
        return rem > 0.05 ? rem : 0.0;
    }

    public static bool ShouldSuppressTimeoutMousePresent(
        bool desktopActiveRecently,
        double elapsedSinceLastDesktopFrameMs,
        int targetRefreshHz)
    {
        if (!desktopActiveRecently)
            return false;

        double framePeriodMs = 1000.0 / Math.Clamp(targetRefreshHz, 30, 480);
        return elapsedSinceLastDesktopFrameMs < framePeriodMs * 0.30;
    }

    public static bool ShouldPresentFrame(
        bool hasPresentedOnce,
        bool frameChanged,
        bool mouseChanged,
        bool cursorActiveOrWasDrawn,
        double elapsedSinceLastPresentMs,
        int targetRefreshHz,
        bool paceDesktopFrames = false,
        bool lastPresentWasMouseOnly = false)
    {
        if (!hasPresentedOnce)
            return true;

        double minIntervalMs = ComputeMinPresentIntervalMs(targetRefreshHz);

        if (frameChanged)
        {
            if (paceDesktopFrames)
                return elapsedSinceLastPresentMs >= minIntervalMs;

            return true;
        }

        if (!mouseChanged || !cursorActiveOrWasDrawn)
            return false;

        return elapsedSinceLastPresentMs >= ComputeMouseMinIntervalMs(targetRefreshHz, paceDesktopFrames);
    }
}

public static class MirrorCopyMath
{
    public static bool ComputeCursorDirtyRect(
        int pointerX,
        int pointerY,
        int hotSpotX,
        int hotSpotY,
        int cursorWidth,
        int cursorHeight,
        int frameWidth,
        int frameHeight,
        out int left,
        out int top,
        out int right,
        out int bottom)
    {
        if (cursorWidth <= 0 || cursorHeight <= 0 || frameWidth <= 0 || frameHeight <= 0)
        {
            left = top = right = bottom = 0;
            return false;
        }

        int dx = pointerX - hotSpotX;
        int dy = pointerY - hotSpotY;
        return ClampDirtyRect(
            dx - 1,
            dy - 1,
            dx + cursorWidth + 1,
            dy + cursorHeight + 1,
            frameWidth,
            frameHeight,
            out left,
            out top,
            out right,
            out bottom);
    }

    public static bool ShouldUsePartialPresent(
        int fullPresentCountdown,
        bool exactMatch,
        int unionRectCount,
        long totalUnionPixels,
        int frameWidth,
        int frameHeight,
        int maxRects = 24) =>
        fullPresentCountdown <= 0 &&
        exactMatch &&
        unionRectCount > 0 &&
        unionRectCount <= maxRects &&
        frameWidth > 0 &&
        frameHeight > 0 &&
        totalUnionPixels > 0 &&
        totalUnionPixels * 100L < (long)frameWidth * frameHeight * 40L;

    public static bool ShouldUseDirtyRectCopy(
        bool hasValidCache,
        bool sizeAndFormatMatch,
        int moveRectCount,
        int dirtyRectCount,
        long totalDirtyPixels,
        int frameWidth,
        int frameHeight) =>
        hasValidCache &&
        sizeAndFormatMatch &&
        moveRectCount == 0 &&
        dirtyRectCount > 0 &&
        dirtyRectCount <= 32 &&
        frameWidth > 0 &&
        frameHeight > 0 &&
        totalDirtyPixels > 0 &&
        totalDirtyPixels * 100L < (long)frameWidth * frameHeight * 45L;

    public static bool ClampDirtyRect(
        int left,
        int top,
        int right,
        int bottom,
        int frameWidth,
        int frameHeight,
        out int cl,
        out int ct,
        out int cr,
        out int cb)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            cl = ct = cr = cb = 0;
            return false;
        }

        cl = Math.Clamp(left, 0, frameWidth);
        cr = Math.Clamp(right, 0, frameWidth);
        ct = Math.Clamp(top, 0, frameHeight);
        cb = Math.Clamp(bottom, 0, frameHeight);
        return cr > cl && cb > ct;
    }
}

public static class GpuTelemetryMath
{
    public static bool TryParseGpuEngineInstance(
        ReadOnlySpan<char> name,
        out int pid,
        out ReadOnlySpan<char> luidLowHex,
        out ReadOnlySpan<char> engineType)
    {
        if (!TryParseGpuEngineInstance(name, out pid, out luidLowHex, out var nodeKey, out engineType))
            return false;

        if (engineType.IsEmpty)
            engineType = nodeKey;
        return true;
    }

    public static bool TryParseGpuEngineInstance(
        ReadOnlySpan<char> name,
        out int pid,
        out ReadOnlySpan<char> luidLowHex,
        out ReadOnlySpan<char> engineNodeKey,
        out ReadOnlySpan<char> engineType)
    {
        pid = 0;
        luidLowHex = default;
        engineNodeKey = default;
        engineType = default;

        if (!name.StartsWith("pid_", StringComparison.Ordinal))
            return false;

        int luidIdx = name.IndexOf("_luid_0x", StringComparison.Ordinal);
        if (luidIdx <= 4 || !int.TryParse(name.Slice(4, luidIdx - 4), out pid))
            return false;

        int firstHexStart = luidIdx + "_luid_".Length;
        ReadOnlySpan<char> afterFirstHex = name.Slice(firstHexStart);
        int sepIdx = afterFirstHex.IndexOf("_0x", StringComparison.Ordinal);
        if (sepIdx <= 2)
            return false;

        ReadOnlySpan<char> afterSecondPrefix = afterFirstHex.Slice(sepIdx + 1);
        int physRelIdx = afterSecondPrefix.IndexOf("_phys_", StringComparison.Ordinal);
        if (physRelIdx <= 2)
            return false;

        luidLowHex = afterSecondPrefix.Slice(0, physRelIdx);

        int physAbsIdx = firstHexStart + sepIdx + 1 + physRelIdx;
        int nodeStart = physAbsIdx + "_phys_".Length;
        int engTypeIdx = name.IndexOf("_engtype_", StringComparison.Ordinal);
        if (engTypeIdx <= nodeStart)
            return false;

        engineNodeKey = name.Slice(nodeStart, engTypeIdx - nodeStart);
        if (engineNodeKey.IsEmpty)
            return false;

        int typeStart = engTypeIdx + "_engtype_".Length;
        engineType = typeStart < name.Length ? name.Slice(typeStart) : ReadOnlySpan<char>.Empty;
        return true;
    }

    public static string FormatEngineDisplayName(string nodeKey, string engineType)
    {
        if (!string.IsNullOrWhiteSpace(engineType))
            return engineType.Trim();

        int engIdx = nodeKey.IndexOf("eng_", StringComparison.OrdinalIgnoreCase);
        if (engIdx >= 0)
            return $"Engine {nodeKey[(engIdx + 4)..]} (Blit/Copy)";

        return string.IsNullOrWhiteSpace(nodeKey) ? "Engine" : nodeKey;
    }

    public static double ComputeTaskManagerUtilization(IReadOnlyDictionary<string, double> engineSums)
    {
        double peak = 0;
        foreach (var val in engineSums.Values)
        {
            if (val > peak && !double.IsNaN(val))
                peak = val;
        }
        return Math.Round(Math.Min(100.0, peak), 1);
    }
}

public static class ParkedTaskbarMath
{
    public static bool IsSuppressibleParkedOverlayClass(string? className) =>
        !string.IsNullOrEmpty(className) &&
        (string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
         className.StartsWith("Windhawk", StringComparison.OrdinalIgnoreCase));

    public static bool IsSuppressibleParkedGlassOverlayProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        return string.Equals(processName.Trim(), "NotchPixel", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSystemScreenshotOverlayProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string trimmed = processName.Trim();
        return string.Equals(trimmed, "ScreenClippingHost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "SnippingTool", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSuppressibleParkedGlassOverlay(string? processName, bool isCaptureExcluded)
    {
        if (IsSystemScreenshotOverlayProcess(processName))
            return false;
        return isCaptureExcluded || IsSuppressibleParkedGlassOverlayProcess(processName);
    }

    public static bool IsInsideAnyParkedMonitor(MonitorRect trayRect, IReadOnlyList<MonitorRect> parkedBounds)
    {
        if (trayRect.IsEmpty || parkedBounds.Count == 0)
            return false;

        long trayArea = trayRect.Area;
        foreach (var parked in parkedBounds)
        {
            if (parked.IsEmpty) continue;
            if (parked.Contains(trayRect.CenterX, trayRect.CenterY))
                return true;
            if (trayArea > 0 && trayRect.IntersectionArea(parked) * 2 > trayArea)
                return true;
            if (trayRect.Width >= trayRect.Height)
            {
                int overlapW = Math.Min(trayRect.Right, parked.Right) - Math.Max(trayRect.Left, parked.Left);
                int overlapH = Math.Min(trayRect.Bottom, parked.Bottom) - Math.Max(trayRect.Top, parked.Top);
                if (overlapH > 0 && overlapW > 0 && (long)overlapW * 2 > trayRect.Width)
                    return true;
            }
        }
        return false;
    }

    public static bool ShouldRestoreRelocatedTray(
        MonitorRect rect,
        IReadOnlyList<MonitorRect> parkedBounds,
        IReadOnlyList<MonitorRect> interactiveBounds)
    {
        if (rect.IsEmpty || interactiveBounds.Count == 0)
            return false;
        if (IsInsideAnyParkedMonitor(rect, parkedBounds))
            return false;
        return IsInsideAnyParkedMonitor(rect, interactiveBounds);
    }
}

public static class ParkedWindowMapper
{
    public static bool TryMapParkedWindowToVirtual(
        MonitorRect windowRect,
        IReadOnlyList<(MonitorRect ParkedPhysical, MonitorRect VirtualDest)> pairs,
        out int newX,
        out int newY) =>
        TryMapParkedWindowToVirtual(windowRect, pairs, out newX, out newY, out _);

    public static bool TryMapParkedWindowToVirtual(
        MonitorRect windowRect,
        IReadOnlyList<(MonitorRect ParkedPhysical, MonitorRect VirtualDest)> pairs,
        out int newX,
        out int newY,
        out MonitorRect matchedDest)
    {
        newX = windowRect.Left;
        newY = windowRect.Top;
        matchedDest = default;
        if (windowRect.IsEmpty || pairs.Count == 0)
            return false;

        foreach (var p in pairs)
        {
            if (!p.VirtualDest.IsEmpty && p.VirtualDest.Contains(windowRect.CenterX, windowRect.CenterY))
                return false;
        }

        MonitorRect matchedSrc = default;
        MonitorRect matchedDst = default;
        long bestOverlap = 0;

        foreach (var p in pairs)
        {
            if (p.ParkedPhysical.IsEmpty || p.VirtualDest.IsEmpty) continue;
            if (p.ParkedPhysical.Contains(windowRect.CenterX, windowRect.CenterY))
            {
                matchedSrc = p.ParkedPhysical;
                matchedDst = p.VirtualDest;
                bestOverlap = long.MaxValue;
                break;
            }
            long overlap = windowRect.IntersectionArea(p.ParkedPhysical);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                matchedSrc = p.ParkedPhysical;
                matchedDst = p.VirtualDest;
            }
        }

        if (bestOverlap <= 0 || matchedDst.IsEmpty)
            return false;

        long virtualOverlap = 0;
        foreach (var p in pairs)
        {
            if (!p.VirtualDest.IsEmpty)
                virtualOverlap += windowRect.IntersectionArea(p.VirtualDest);
        }
        if (bestOverlap != long.MaxValue && virtualOverlap >= bestOverlap)
            return false;

        int relX = windowRect.Left - matchedSrc.Left;
        int relY = windowRect.Top - matchedSrc.Top;
        int maxX = Math.Max(matchedDst.Left, matchedDst.Right - windowRect.Width);
        int maxY = Math.Max(matchedDst.Top, matchedDst.Bottom - windowRect.Height);
        newX = Math.Clamp(matchedDst.Left + relX, matchedDst.Left, maxX);
        newY = Math.Clamp(matchedDst.Top + relY, matchedDst.Top, maxY);
        matchedDest = matchedDst;
        return true;
    }
}

public static class WindowMoveFilterMath
{
    public static bool IsEligibleTopLevelWindow(
        long style,
        long exStyle,
        int width,
        int height,
        string? className,
        long wsChild,
        long wsExToolWindow,
        long wsExNoActivate,
        long wsExTransparent)
    {
        if ((style & wsChild) != 0) return false;
        if ((exStyle & (wsExToolWindow | wsExNoActivate | wsExTransparent)) != 0) return false;
        if (width < 120 || height < 60) return false;
        if (!string.IsNullOrEmpty(className) &&
            className.StartsWith("Windhawk", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }
}

public static class TaskbarContinuityMath
{
    // Windows 11 defaults when absent: MMTaskbarEnabled = 1, MMTaskbarMode = 0
    public static bool NeedsEnableWrite(int? currentEnabled, int? currentMode) =>
        (currentEnabled ?? 1) != 1 || (currentMode ?? 0) != 0;

    public static bool NeedsRestoreWrite(bool modified, int? currentEnabled, int? currentMode, int? prevEnabled, int? prevMode) =>
        modified || currentEnabled != prevEnabled || currentMode != prevMode;
}

public static class TaskbarAutoHideMath
{
    public const uint AbsAutoHide = 0x00000001u;

    public static bool IsAutoHideEnabled(uint appBarState) =>
        (appBarState & AbsAutoHide) != 0;

    public static uint WithoutAutoHide(uint appBarState) =>
        appBarState & ~AbsAutoHide;

    public static uint WithAutoHide(uint appBarState) =>
        appBarState | AbsAutoHide;

    public static bool IsDuplicateAutoHideDialog(
        string? className,
        string? title,
        string? bodyText,
        string? ownerProcessName = null,
        bool hasDirectUiChild = false)
    {
        if (!string.Equals(className, "#32770", StringComparison.Ordinal))
            return false;
        if (!string.Equals(title?.Trim(), "Taskbar", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(bodyText) &&
            bodyText.Contains("already hidden on this side", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // On Windows 11 / Windhawk win32-ui-modernizer, TaskDialog renders body inside DirectUIHWND
        // where GetWindowTextW returns empty; Explorer never shows any other "#32770" dialog titled "Taskbar".
        return hasDirectUiChild &&
               string.Equals(ownerProcessName?.Trim(), "explorer", StringComparison.OrdinalIgnoreCase);
    }
}

public static class RollingLogWriter
{
    public const long DefaultMaxBytes = 256 * 1024;

    public static void AppendWithCap(
        string logPath,
        string archivePath,
        string line,
        long maxBytes = DefaultMaxBytes,
        string? rotationHeader = null)
    {
        if (string.IsNullOrWhiteSpace(logPath) || string.IsNullOrEmpty(line))
            return;

        long cap = Math.Max(1024, maxBytes);
        if (File.Exists(logPath) && new FileInfo(logPath).Length >= cap)
        {
            if (!string.IsNullOrWhiteSpace(archivePath))
                File.Copy(logPath, archivePath, overwrite: true);

            string startContent = string.IsNullOrEmpty(rotationHeader) ? line : rotationHeader + line;
            File.WriteAllText(logPath, startContent);
            return;
        }

        File.AppendAllText(logPath, line);
    }
}

public static class PerformanceComparisonMath
{
    public const double MaxContinuousMotionIntervalMs = 38.0;
    public const double MaxMidBurstHitchMs = 166.7;

    public readonly record struct FramePacingMetrics(
        double AvgFps,
        double OnePercentLowFps,
        double AvgFrameTimeMs,
        double P99FrameTimeMs);

    public static double ComputePercentile(IReadOnlyList<double> sortedValues, double percentile)
    {
        if (sortedValues.Count == 0)
            return 0;
        if (sortedValues.Count == 1)
            return sortedValues[0];

        double clampedPct = Math.Clamp(percentile, 0.0, 100.0);
        double pos = (clampedPct / 100.0) * (sortedValues.Count - 1);
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        double frac = pos - lo;
        return sortedValues[lo] + (sortedValues[hi] - sortedValues[lo]) * frac;
    }

    public static bool IsStutterFrame(double frameTimeMs, double baselineFrameTimeMs)
    {
        if (frameTimeMs <= 0 ||
            double.IsNaN(frameTimeMs) ||
            double.IsInfinity(frameTimeMs) ||
            frameTimeMs > MaxMidBurstHitchMs ||
            baselineFrameTimeMs <= 0)
        {
            return false;
        }

        return frameTimeMs >= Math.Max(baselineFrameTimeMs * 1.85, 22.0);
    }

    public static FramePacingMetrics ComputeFramePacingMetrics(IReadOnlyList<double> frameTimesMs)
    {
        if (frameTimesMs.Count == 0)
            return default;

        var valid = new List<double>(frameTimesMs.Count);
        double sum = 0;
        for (int i = 0; i < frameTimesMs.Count; i++)
        {
            double dt = frameTimesMs[i];
            if (dt >= 1.0 && dt <= MaxMidBurstHitchMs && !double.IsNaN(dt) && !double.IsInfinity(dt))
            {
                valid.Add(dt);
                sum += dt;
            }
        }

        if (valid.Count == 0)
            return default;

        valid.Sort();
        double avgMs = sum / valid.Count;
        double p99Ms = ComputePercentile(valid, 99.0);
        double avgFps = avgMs > 0 ? Math.Round(1000.0 / avgMs, 1) : 0;
        double low1Fps = p99Ms > 0 ? Math.Round(Math.Min(avgFps, 1000.0 / Math.Max(0.1, p99Ms)), 1) : 0;
        return new FramePacingMetrics(avgFps, low1Fps, Math.Round(avgMs, 2), Math.Round(p99Ms, 2));
    }

    public static double ComputeCpuPercentFromFileTimes(ulong deltaIdle, ulong deltaKernel, ulong deltaUser)
    {
        ulong total = deltaKernel + deltaUser;
        if (total == 0)
            return 0.0;

        ulong busy = total > deltaIdle ? total - deltaIdle : 0UL;
        return Math.Round(Math.Clamp(100.0 * busy / total, 0.0, 100.0), 1);
    }

    public static (string Text, int Sentiment) FormatDelta(
        double before,
        double after,
        string unit,
        bool lowerIsBetter,
        double neutralThreshold = 0.05,
        string format = "0.0")
    {
        double diff = after - before;
        if (double.IsNaN(diff) || double.IsInfinity(diff) || Math.Abs(diff) < neutralThreshold)
        {
            string zero = 0.0.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
            return ($"{zero}{unit}", 0);
        }

        string sign = diff > 0 ? "+" : "-";
        string mag = Math.Abs(diff).ToString(format, System.Globalization.CultureInfo.InvariantCulture);
        int sentiment = lowerIsBetter
            ? (diff < 0 ? 1 : -1)
            : (diff > 0 ? 1 : -1);
        return ($"{sign}{mag}{unit}", sentiment);
    }
}

public static class SystemBoostMath
{
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "explorer", "GhostDisplay.App", "GhostDisplay.Watchdog", "NotchPixel",
        "WUDFHost", "WUDFRd", "AggregatorHost", "DesktopExtension",
        "audiodg", "System", "Memory Compression", "Registry", "Idle",
        "csrss", "lsass", "services", "smss", "wininit", "winlogon",
        "StartMenuExperienceHost", "SearchHost", "TextInputHost", "sihost",
        "ctfmon", "fontdrvhost", "svchost", "WmiPrvSE", "MsMpEng",
        "SecurityHealthService", "NVDisplay.Container", "conhost", "windhawk",
        "dllhost", "RuntimeBroker", "Taskmgr"
    };

    private static readonly HashSet<string> MemoryTrimProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "explorer", "GhostDisplay.App", "GhostDisplay.Watchdog", "NotchPixel",
        "WUDFHost", "WUDFRd", "AggregatorHost", "DesktopExtension",
        "audiodg", "System", "Memory Compression", "Registry", "Idle",
        "csrss", "lsass", "services", "smss", "wininit", "winlogon",
        "sihost", "ctfmon", "fontdrvhost", "svchost", "MsMpEng",
        "SecurityHealthService", "NVDisplay.Container", "windhawk", "Taskmgr"
    };

    private static readonly HashSet<string> MultiProcessFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "firefox", "chrome", "msedge", "brave", "zen", "opera", "opera_gx", "vivaldi",
        "waterfox", "arc",
        "msedgewebview2", "qtwebengineprocess",
        "Discord", "Teams", "ms-teams", "Slack", "Code", "Cursor", "Antigravity", "Zed",
        "liner", "notion", "obsidian", "spotify", "figma", "canva",
        "acrobat", "acrord32", "foxitpdfreader",
        "SnippingTool", "ScreenClippingHost"
    };

    private static readonly HashSet<string> KnownBackgroundHogs = new(StringComparer.OrdinalIgnoreCase)
    {
        "IntelGraphicsSoftware", "esrv", "esrv_svc", "PresentMonService",
        "DSAService", "DSAUpdateService", "IntelTelemetryAgent", "IntelCollectorService",
        "AnyDesk", "lghub_agent", "lghub_updater", "msedgewebview2",
        "SearchIndexer", "SearchProtocolHost", "TiWorker", "TrustedInstaller",
        "MoUsoCoreWorker", "OneDrive", "Teams", "ms-teams",
        "RazerCentral", "RzSynapse", "CCXProcess", "AdobeIPCBroker",
        "Creative Cloud", "GoogleUpdate", "jusched",
        "WinStore.App", "Widgets", "WidgetService",
        "PhoneExperienceHost", "CrossDeviceService", "YourPhone", "GameBar",
        "GameBarPresenceWriter", "AggregatorHost", "CompPkgSrv",
        "MSI_TraceFPS", "Gamebar_Connect", "MSI.CentralServer",
        "MSI_Companion_Service", "CC_Engine_x64", "VoiceControlEngine",
        "steamwebhelper", "EpicWebHelper", "DiscordUpdate", "crashpad_handler",
        "NvTelemetryContainer", "GoogleCrashHandler", "GoogleCrashHandler64",
        "AdobeUpdateService", "ArmouryCrate", "NahimicService",
        "MozillaMaintenance", "MicrosoftEdgeUpdate", "OneDriveStandaloneUpdater"
    };

    private static readonly string[] ConflictingCleanerTokens =
    {
        "memreduct",
        "mem reduct",
        "memx",
        "islc",
        "intelligent standby list cleaner",
        "wisememoryopt",
        "wise memory optimizer",
        "cleanmem",
        "memory cleaner",
        "quickmemory",
        "razer cortex"
    };

    private static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    public static string NormalizeName(string? name) => NormalizeProcessName(name);

    public static bool IsProtectedProcessName(string? processName)
    {
        string norm = NormalizeProcessName(processName);
        return !string.IsNullOrEmpty(norm) && ProtectedProcesses.Contains(norm);
    }

    public static bool IsProtectedFromMemoryTrim(string? processName)
    {
        string norm = NormalizeProcessName(processName);
        return !string.IsNullOrEmpty(norm) && MemoryTrimProtectedProcesses.Contains(norm);
    }

    public static bool IsMultiProcessFamily(string? processName)
    {
        string norm = NormalizeProcessName(processName);
        return !string.IsNullOrEmpty(norm) && MultiProcessFamilies.Contains(norm);
    }

    public static bool IsKnownBackgroundHogName(string? processName)
    {
        string norm = NormalizeProcessName(processName);
        return !string.IsNullOrEmpty(norm) && KnownBackgroundHogs.Contains(norm);
    }

    public static bool IsConflictingMemoryCleanerName(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath))
            return false;
        if (nameOrPath.Contains("GhostDisplay", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var token in ConflictingCleanerTokens)
        {
            if (nameOrPath.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsSameProcessFamily(string? processName, string? foregroundName)
    {
        string a = NormalizeProcessName(processName);
        string b = NormalizeProcessName(foregroundName);
        return !string.IsNullOrEmpty(a) &&
               !string.IsNullOrEmpty(b) &&
               string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldTrimBackgroundProcess(
        string? processName,
        uint pid,
        uint foregroundPid,
        string? foregroundName,
        long workingSetBytes,
        long secondsSinceForeground,
        bool isFullscreenGame,
        bool forceManual)
    {
        if (pid <= 4 || isFullscreenGame || pid == foregroundPid)
            return false;
        if (IsProtectedFromMemoryTrim(processName))
            return false;

        if (IsSameProcessFamily(processName, foregroundName))
        {
            return forceManual &&
                   secondsSinceForeground >= 60 &&
                   workingSetBytes >= 180L * 1024 * 1024;
        }

        long minSec = forceManual ? 10 : 45;
        long minBytes = forceManual ? 16L * 1024 * 1024 : 24L * 1024 * 1024;
        return secondsSinceForeground >= minSec && workingSetBytes >= minBytes;
    }

    public static bool ShouldApplyEcoQoS(
        string? processName,
        uint pid,
        uint foregroundPid,
        string? foregroundName,
        double cpuPercent,
        long secondsSinceForeground,
        bool isKnownHog,
        bool isFullscreenGame)
    {
        if (pid <= 4 || pid == foregroundPid)
            return false;
        if (IsProtectedProcessName(processName) || IsSameProcessFamily(processName, foregroundName))
            return false;

        if (isKnownHog && secondsSinceForeground >= 20)
            return true;

        return !isFullscreenGame && cpuPercent >= 5.0 && secondsSinceForeground >= 25;
    }

    public static bool ShouldThrottleIdleBackgroundProcess(
        string? processName,
        uint pid,
        uint foregroundPid,
        string? foregroundName,
        double cpuPercent,
        long workingSetBytes,
        long secondsSinceForeground,
        bool hasVisibleWindow,
        bool isMediaOrRecording,
        int sustainedCpuTicks,
        bool isFullscreenGame)
    {
        if (pid <= 4 || pid == foregroundPid || isFullscreenGame || isMediaOrRecording)
            return false;
        if (IsProtectedProcessName(processName) ||
            IsMultiProcessFamily(processName) ||
            IsSameProcessFamily(processName, foregroundName))
        {
            return false;
        }

        string norm = NormalizeProcessName(processName);
        if (string.Equals(norm, "Thockly", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(norm, "language_server", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (secondsSinceForeground < 60)
            return false;

        if (cpuPercent >= 2.5 && sustainedCpuTicks >= 3)
            return true;

        return !hasVisibleWindow && cpuPercent >= 1.5;
    }

    public static bool ShouldTrimColdMultiProcessWorker(
        string? processName,
        uint pid,
        uint foregroundPid,
        string? foregroundName,
        long workingSetBytes,
        long secondsSinceForeground,
        int ramUsagePercent,
        long availableRamMb,
        bool isFullscreenGame)
    {
        if (pid <= 4 || pid == foregroundPid || isFullscreenGame)
            return false;
        if (IsProtectedFromMemoryTrim(processName))
            return false;
        if (ramUsagePercent < 88 && availableRamMb >= 700)
            return false;
        if (!IsMultiProcessFamily(processName) || !IsSameProcessFamily(processName, foregroundName))
            return false;

        return secondsSinceForeground >= 90 && workingSetBytes >= 140L * 1024 * 1024;
    }

    // Strict allowlist ONLY: never touch NVIDIA/display/shell/system/overlay/service processes.
    private static readonly HashSet<string> IdleSoftCompressAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord", "Spotify", "Notion", "Obsidian",
        "chrome", "msedge", "firefox", "zen", "brave", "opera", "vivaldi",
        "liner", "Cloudflare WARP", "lghub_system_tray", "v2rayN", "monoshot",
        "SearchHost", "StartMenuExperienceHost", "TextInputHost"
    };

    public static bool ShouldApplyHardRamCap(
        string? processName,
        uint pid,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool isAudioActive,
        bool isFullscreenGame,
        double workingSetMb,
        double cpuPercent,
        long secondsSinceForeground,
        double pageFaultsPerSec,
        out int maxCapMb)
    {
        maxCapMb = 0;
        if (pid <= 4 || isFullscreenGame || isForegroundTree || isGameOrExcluded || isAudioActive)
            return false;

        string norm = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(norm) || !IdleSoftCompressAllowlist.Contains(norm))
            return false;

        if (cpuPercent >= 0.3 || pageFaultsPerSec >= 50.0)
            return false;

        if (secondsSinceForeground < 60 || workingSetMb < 40.0)
            return false;

        return true;
    }

    public static bool ShouldTriggerAutoReclaim(
        int ramUsagePercent,
        long availableRamMb,
        int thresholdPercent,
        long nowMs,
        long lastAutoReclaimMs,
        long cooldownMs = 120_000)
    {
        if (nowMs - lastAutoReclaimMs < cooldownMs)
            return false;

        int clamped = Math.Clamp(thresholdPercent, 50, 95);
        return ramUsagePercent >= clamped || availableRamMb < 650;
    }

    public static bool ShouldAllowLowPriorityStandbyPurge(
        int ramUsagePercent,
        long availableRamMb,
        int thresholdPercent)
    {
        int gate = Math.Clamp(thresholdPercent, 50, 95);
        return ramUsagePercent >= gate || availableRamMb < 1200;
    }

    public static double ComputeReclaimedMb(
        long beforeAvailableBytes,
        long afterAvailableBytes,
        ulong pagesCombined,
        ulong pageSize = 4096)
    {
        long deltaAvail = Math.Max(0L, afterAvailableBytes - beforeAvailableBytes);
        long combinedBytes = (long)(pagesCombined * Math.Max(4096UL, pageSize));
        long bestBytes = Math.Max(deltaAvail, combinedBytes);
        return Math.Round(bestBytes / (1024.0 * 1024.0), 1);
    }
}

public static class GlassCursorClassificationMath
{
    private static readonly string[] InteractiveTokens =
    {
        "Button", "Hyperlink", "TabItem", "Switch", "Slider", "Toggle",
        "CheckBox", "RadioButton", "ComboBox", "MenuItem", "Thumb",
        "ListBoxItem", "ListViewItem", "TaskListButton"
    };

    public static GlassCursorKind ClassifyControl(
        int controlTypeId,
        bool canInvoke,
        bool canToggle,
        bool canSelect,
        bool canExpand,
        bool canRangeValue,
        bool isEditableText,
        string? className,
        string? itemType)
    {
        if (isEditableText || controlTypeId == 50004)
            return GlassCursorKind.IBeam;

        if (controlTypeId == 50030 && isEditableText)
            return GlassCursorKind.IBeam;

        if (canInvoke || canToggle || canSelect || canExpand || canRangeValue)
            return GlassCursorKind.Hand;

        if (controlTypeId is 50000 or 50002 or 50003 or 50005 or 50007 or 50009 or 50010 or
            50011 or 50013 or 50015 or 50018 or 50019 or 50024 or 50027 or 50031)
        {
            return GlassCursorKind.Hand;
        }

        if (!string.IsNullOrEmpty(className))
        {
            for (int i = 0; i < InteractiveTokens.Length; i++)
            {
                if (className.Contains(InteractiveTokens[i], StringComparison.OrdinalIgnoreCase))
                    return GlassCursorKind.Hand;
            }
        }

        if (!string.IsNullOrEmpty(itemType))
        {
            for (int i = 0; i < InteractiveTokens.Length; i++)
            {
                if (itemType.Contains(InteractiveTokens[i], StringComparison.OrdinalIgnoreCase))
                    return GlassCursorKind.Hand;
            }
        }

        return GlassCursorKind.Default;
    }
}

public static class BoostGovernorMath
{
    public enum ParkedWallpaperAction
    {
        None = 0,
        HideWindow = 1,
        ClipToInteractive = 2
    }

    public static int ComputeNextAutoReclaimCooldownSeconds(
        double reclaimedMb,
        double combinedMb,
        int currentCooldownSec,
        bool ramReboundedAboveThreshold = false)
    {
        if (!ramReboundedAboveThreshold && reclaimedMb + combinedMb >= 48.0)
            return 180;

        int maxCap = ramReboundedAboveThreshold ? 1800 : 600;
        int doubled = Math.Max(360, currentCooldownSec * 2);
        return Math.Min(maxCap, doubled);
    }

    public static long ComputeEffectiveAutoReclaimCooldownMs(
        int ramPct,
        long availMb,
        int thresholdPct,
        long backoffCooldownMs)
    {
        long normalizedBackoffMs = Math.Max(180_000L, backoffCooldownMs);
        if (ramPct >= Math.Max(95, thresholdPct + 10) || availMb < 350)
            return Math.Min(normalizedBackoffMs, 180_000L);
        return normalizedBackoffMs;
    }

    public static bool ShouldResetAutoReclaimBackoff(
        int currentRamPct,
        int lastReclaimRamPct,
        double availRamGb)
    {
        return availRamGb < 0.65 || currentRamPct >= lastReclaimRamPct + 4;
    }

    public static bool ShouldThrottleBackgroundGpuProcess(
        double gpuPercent,
        int consecutiveHighTicks,
        bool isForeground,
        bool isProtected,
        bool isGame)
    {
        return !isForeground &&
               !isProtected &&
               !isGame &&
               gpuPercent >= 12.0 &&
               consecutiveHighTicks >= 3;
    }

    public static bool ShouldTriggerPostLoadCliffReclaim(
        double prevRamUsedGb,
        double curRamUsedGb)
    {
        return prevRamUsedGb > 0 && (prevRamUsedGb - curRamUsedGb) >= 0.60;
    }

    public static ParkedWallpaperAction ClassifyWallpaperWindowAction(
        MonitorRect windowRect,
        IReadOnlyList<MonitorRect> interactiveBounds,
        IReadOnlyList<MonitorRect> parkedBounds)
    {
        if (windowRect.IsEmpty || parkedBounds.Count == 0)
            return ParkedWallpaperAction.None;

        long parkArea = 0;
        for (int i = 0; i < parkedBounds.Count; i++)
        {
            var pb = parkedBounds[i];
            if (!pb.IsEmpty)
                parkArea += windowRect.IntersectionArea(pb);
        }

        if (parkArea <= 0)
            return ParkedWallpaperAction.None;

        long interArea = 0;
        for (int i = 0; i < interactiveBounds.Count; i++)
        {
            var ib = interactiveBounds[i];
            if (!ib.IsEmpty)
                interArea += windowRect.IntersectionArea(ib);
        }

        return interArea == 0
            ? ParkedWallpaperAction.HideWindow
            : ParkedWallpaperAction.ClipToInteractive;
    }

    public static bool HasJsonStringProperty(
        string? jsonContent,
        string propertyName,
        string expectedValue,
        int maxDepth = 8)
    {
        if (string.IsNullOrWhiteSpace(jsonContent) || string.IsNullOrWhiteSpace(propertyName))
            return false;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(jsonContent);
            return HasJsonStringPropertyCore(doc.RootElement, propertyName, expectedValue, depth: 0, maxDepth);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasJsonStringPropertyCore(
        System.Text.Json.JsonElement element,
        string propertyName,
        string expectedValue,
        int depth,
        int maxDepth)
    {
        if (depth > maxDepth)
            return false;

        if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == System.Text.Json.JsonValueKind.String &&
                    string.Equals(prop.Value.GetString(), expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (prop.Value.ValueKind is System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array &&
                    HasJsonStringPropertyCore(prop.Value, propertyName, expectedValue, depth + 1, maxDepth))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind is System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array &&
                    HasJsonStringPropertyCore(item, propertyName, expectedValue, depth + 1, maxDepth))
                {
                    return true;
                }
            }
        }

        return false;
    }
}

public static class PortalLatchMath
{
    public static MonitorRect ComputeWakeEntryRect(BridgedGlassRegion region)
    {
        if (region.VirtualShadow.IsEmpty)
            return default;

        if (region.IsInteractive)
            return region.VirtualShadow;

        // For click-through overlays (WS_EX_TRANSPARENT), top-docked notch/island windows expose
        // their full horizontal top bar (up to 48px tall) so every left/right icon wakes immediately,
        // while leaving browser address bars and page inputs below Y=48 completely untouched.
        if (!region.PhysicalMonitor.IsEmpty &&
            region.PhysicalTarget.Top <= region.PhysicalMonitor.Top + 16 &&
            region.VirtualShadow.Height > 40)
        {
            int width = region.VirtualShadow.Width;
            int height = Math.Min(48, region.VirtualShadow.Height);
            if (width > 0 && height > 0)
            {
                return new MonitorRect(
                    region.VirtualShadow.Left,
                    region.VirtualShadow.Top,
                    width,
                    height);
            }
        }

        return default;
    }

    public static bool ShouldStayLatchedOnPhysical(
        int physX,
        int physY,
        MonitorRect livePhysicalTarget,
        MonitorRect physicalMonitor,
        bool isWindowInteractiveNow,
        bool anyMouseButtonDown,
        long elapsedSinceEntryMs,
        bool pointHitsWindow)
    {
        if (anyMouseButtonDown)
            return true;

        if (livePhysicalTarget.IsEmpty)
            return false;

        if (!physicalMonitor.IsEmpty &&
            physY < physicalMonitor.Top &&
            physX >= livePhysicalTarget.Left - 8 &&
            physX < livePhysicalTarget.Right + 8)
        {
            return true;
        }

        if (physX < livePhysicalTarget.Left - 8 ||
            physX >= livePhysicalTarget.Right + 8 ||
            physY < livePhysicalTarget.Top - 8 ||
            physY >= livePhysicalTarget.Bottom + 8)
        {
            return false;
        }

        if (elapsedSinceEntryMs < 450)
            return isWindowInteractiveNow || physY <= livePhysicalTarget.Top + 48;

        if (!isWindowInteractiveNow)
            return false;

        return pointHitsWindow || physY <= livePhysicalTarget.Top + 48;
    }

    public static (int VirtX, int VirtY) MapPhysicalExitToVirtual(
        int x,
        int y,
        BridgedGlassRegion region,
        IReadOnlyList<MonitorRect> interactiveBounds)
    {
        if (MirrorMouseRouterMath.IsPointInsideAnyBounds(x, y, interactiveBounds))
            return (x, y);

        int vx = x - region.OffsetX;
        int vy = y - region.OffsetY;
        if (!region.VirtualMonitor.IsEmpty)
        {
            vx = Math.Clamp(vx, region.VirtualMonitor.Left, region.VirtualMonitor.Right - 1);
            vy = Math.Clamp(vy, region.VirtualMonitor.Top, region.VirtualMonitor.Bottom - 1);
        }

        return (vx, vy);
    }
}

public static class WallpaperConfigParser
{
    public readonly record struct ParkedWallpaperEntry(string DevicePath, int Location, string WallpaperFile);
    public readonly record struct VirtualSyncEntry(int VirtualLocation, string DesiredWallpaperFile);
    public readonly record struct VirtualPropertySyncEntry(int VirtualLocation, string PropertiesJson);

    public static IReadOnlyList<ParkedWallpaperEntry> ParseMonitorLocationsAndWallpapers(
        string? jsonContent,
        IReadOnlyList<string> parkedDevicePaths,
        IReadOnlyList<string>? activeVirtualDevicePaths = null)
    {
        if (string.IsNullOrWhiteSpace(jsonContent) || parkedDevicePaths.Count == 0)
            return Array.Empty<ParkedWallpaperEntry>();

        if (!TryExtractConfigMaps(jsonContent, out var monitorMap, out var selectedFiles))
            return Array.Empty<ParkedWallpaperEntry>();

        var virtualLocations = new HashSet<int>();
        if (activeVirtualDevicePaths != null)
        {
            foreach (var vp in activeVirtualDevicePaths)
            {
                int vLoc = ResolveMonitorLocation(vp, monitorMap);
                if (vLoc >= 0)
                    virtualLocations.Add(vLoc);
            }
        }

        var seenLocations = new HashSet<int>();
        var results = new List<ParkedWallpaperEntry>();
        foreach (var parkedPath in parkedDevicePaths)
        {
            int loc = ResolveMonitorLocation(parkedPath, monitorMap);
            if (loc < 0 || virtualLocations.Contains(loc) || !seenLocations.Add(loc))
                continue;

            selectedFiles.TryGetValue(loc, out string? file);
            results.Add(new ParkedWallpaperEntry(parkedPath, loc, file ?? ""));
        }

        return results;
    }

    public static IReadOnlyList<VirtualSyncEntry> ParseVirtualSyncEntries(
        string? jsonContent,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)> mirrorPairs,
        IReadOnlyDictionary<int, string>? fallbackPhysicalWallpapers = null,
        bool forceOpen = false)
    {
        if (string.IsNullOrWhiteSpace(jsonContent) || mirrorPairs.Count == 0)
            return Array.Empty<VirtualSyncEntry>();

        if (!TryExtractConfigMaps(jsonContent, out var monitorMap, out var selectedFiles))
            return Array.Empty<VirtualSyncEntry>();

        var seenVirtualLocations = new HashSet<int>();
        var results = new List<VirtualSyncEntry>();
        foreach (var (physPath, virtPath) in mirrorPairs)
        {
            int pLoc = ResolveMonitorLocation(physPath, monitorMap);
            int vLoc = ResolveMonitorLocation(virtPath, monitorMap);
            if (pLoc < 0 || vLoc < 0 || pLoc == vLoc || !seenVirtualLocations.Add(vLoc))
                continue;

            if (!selectedFiles.TryGetValue(pLoc, out string? pFile) || string.IsNullOrWhiteSpace(pFile))
            {
                if (fallbackPhysicalWallpapers == null ||
                    !fallbackPhysicalWallpapers.TryGetValue(pLoc, out pFile) ||
                    string.IsNullOrWhiteSpace(pFile))
                {
                    continue;
                }
            }

            selectedFiles.TryGetValue(vLoc, out string? vFile);
            if (forceOpen || !AreSameWallpaperTarget(pFile, vFile))
            {
                results.Add(new VirtualSyncEntry(vLoc, pFile));
            }
        }

        return results;
    }

    public static IReadOnlyList<VirtualPropertySyncEntry> ParseVirtualPropertySyncEntries(
        string? jsonContent,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)> mirrorPairs,
        IReadOnlyDictionary<int, string>? fallbackPhysicalWallpapers = null)
    {
        if (string.IsNullOrWhiteSpace(jsonContent) || mirrorPairs.Count == 0)
            return Array.Empty<VirtualPropertySyncEntry>();

        if (!TryExtractFullConfigMaps(
                jsonContent,
                out var monitorMap,
                out var selectedFiles,
                out var wpropertiesMap,
                out var mutedMonitors))
        {
            return Array.Empty<VirtualPropertySyncEntry>();
        }

        var seenVirtualLocations = new HashSet<int>();
        var results = new List<VirtualPropertySyncEntry>();
        foreach (var (physPath, virtPath) in mirrorPairs)
        {
            int pLoc = ResolveMonitorLocation(physPath, monitorMap);
            int vLoc = ResolveMonitorLocation(virtPath, monitorMap);
            if (pLoc < 0 || vLoc < 0 || pLoc == vLoc || !seenVirtualLocations.Add(vLoc))
                continue;

            if (!selectedFiles.TryGetValue(pLoc, out string? pFile) || string.IsNullOrWhiteSpace(pFile))
            {
                if (fallbackPhysicalWallpapers == null ||
                    !fallbackPhysicalWallpapers.TryGetValue(pLoc, out pFile) ||
                    string.IsNullOrWhiteSpace(pFile))
                {
                    continue;
                }
            }

            Dictionary<int, Dictionary<string, JsonNode?>>? perMonitorProps = null;
            foreach (var kv in wpropertiesMap)
            {
                if (AreSameWallpaperTarget(kv.Key, pFile))
                {
                    perMonitorProps = kv.Value;
                    break;
                }
            }

            Dictionary<string, JsonNode?>? physProps = null;
            perMonitorProps?.TryGetValue(pLoc, out physProps);
            bool isMuted = mutedMonitors.Contains(pLoc);

            if ((physProps == null || physProps.Count == 0) && !isMuted)
                continue;

            var merged = new JsonObject();
            if (physProps != null)
            {
                foreach (var propKv in physProps)
                {
                    merged[propKv.Key] = propKv.Value?.DeepClone();
                }
            }

            if (isMuted)
            {
                if (!merged.ContainsKey("videoaudiooutput"))
                    merged["videoaudiooutput"] = false;
                if (!merged.ContainsKey("volume"))
                    merged["volume"] = 0;
            }

            if (merged.Count == 0)
                continue;

            string compactJson = merged.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
            if (string.IsNullOrWhiteSpace(compactJson) || compactJson.Contains(")~END", StringComparison.Ordinal))
                continue;

            results.Add(new VirtualPropertySyncEntry(vLoc, compactJson));
        }

        return results;
    }

    public static string ResolveCliWallpaperFile(string? rawConfigFile, Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(rawConfigFile))
            return "";

        string normalized = rawConfigFile.Trim().Replace('/', '\\');
        var exists = fileExists ?? File.Exists;
        string? dir = Path.GetDirectoryName(normalized);
        if (!string.IsNullOrEmpty(dir) &&
            !normalized.EndsWith("\\project.json", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Equals("project.json", StringComparison.OrdinalIgnoreCase))
        {
            string projectJson = Path.Combine(dir, "project.json");
            if (exists(projectJson))
                return projectJson;
        }

        return normalized;
    }

    public readonly record struct SavedVirtualWallpaperAssignment(
        int VirtualLocation,
        string VirtualDevicePath,
        string PhysicalDevicePath,
        string WallpaperFile,
        string? PropertiesJson);

    public static int ResolveMonitorLocationForDevice(string? jsonContent, string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(jsonContent) || string.IsNullOrWhiteSpace(devicePath))
            return -1;

        if (!TryExtractConfigMaps(jsonContent, out var monitorMap, out _))
            return -1;

        return ResolveMonitorLocation(devicePath, monitorMap);
    }

    public static IReadOnlyList<SavedVirtualWallpaperAssignment> BuildSavedVirtualAssignments(
        string? jsonContent,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)> mirrorPairs,
        IReadOnlyDictionary<int, string>? fallbackPhysicalWallpapers = null)
    {
        if (string.IsNullOrWhiteSpace(jsonContent) || mirrorPairs.Count == 0)
            return Array.Empty<SavedVirtualWallpaperAssignment>();

        if (!TryExtractFullConfigMaps(
                jsonContent,
                out var monitorMap,
                out var selectedFiles,
                out var wpropertiesMap,
                out var mutedMonitors))
        {
            return Array.Empty<SavedVirtualWallpaperAssignment>();
        }

        var seenVirtualLocations = new HashSet<int>();
        var results = new List<SavedVirtualWallpaperAssignment>();
        foreach (var (physPath, virtPath) in mirrorPairs)
        {
            int pLoc = ResolveMonitorLocation(physPath, monitorMap);
            int vLoc = ResolveMonitorLocation(virtPath, monitorMap);
            if (pLoc < 0 || vLoc < 0 || pLoc == vLoc || !seenVirtualLocations.Add(vLoc))
                continue;

            if (!selectedFiles.TryGetValue(pLoc, out string? pFile) || string.IsNullOrWhiteSpace(pFile))
            {
                if (fallbackPhysicalWallpapers == null ||
                    !fallbackPhysicalWallpapers.TryGetValue(pLoc, out pFile) ||
                    string.IsNullOrWhiteSpace(pFile))
                {
                    continue;
                }
            }

            Dictionary<int, Dictionary<string, JsonNode?>>? perMonitorProps = null;
            foreach (var kv in wpropertiesMap)
            {
                if (AreSameWallpaperTarget(kv.Key, pFile))
                {
                    perMonitorProps = kv.Value;
                    break;
                }
            }

            Dictionary<string, JsonNode?>? physProps = null;
            perMonitorProps?.TryGetValue(pLoc, out physProps);
            bool isMuted = mutedMonitors.Contains(pLoc);

            string? propsJson = null;
            if ((physProps != null && physProps.Count > 0) || isMuted)
            {
                var merged = new JsonObject();
                if (physProps != null)
                {
                    foreach (var propKv in physProps)
                        merged[propKv.Key] = propKv.Value?.DeepClone();
                }

                if (isMuted)
                {
                    if (!merged.ContainsKey("videoaudiooutput"))
                        merged["videoaudiooutput"] = false;
                    if (!merged.ContainsKey("volume"))
                        merged["volume"] = 0;
                }

                if (merged.Count > 0)
                {
                    string compact = merged.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
                    if (!string.IsNullOrWhiteSpace(compact) && !compact.Contains(")~END", StringComparison.Ordinal))
                        propsJson = compact;
                }
            }

            results.Add(new SavedVirtualWallpaperAssignment(vLoc, virtPath, physPath, pFile, propsJson));
        }

        return results;
    }

    private static bool AreSameWallpaperTarget(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;

        string normA = NormalizeDevicePath(a);
        string normB = NormalizeDevicePath(b);
        if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
            return true;

        int slashA = normA.LastIndexOf('/');
        int slashB = normB.LastIndexOf('/');
        if (slashA <= 0 || slashA != slashB)
            return false;

        if (!normA.AsSpan(0, slashA).Equals(normB.AsSpan(0, slashB), StringComparison.OrdinalIgnoreCase))
            return false;

        string fileA = normA[(slashA + 1)..];
        string fileB = normB[(slashB + 1)..];
        return (fileA.Equals("scene.pkg", StringComparison.OrdinalIgnoreCase) && fileB.Equals("project.json", StringComparison.OrdinalIgnoreCase)) ||
               (fileA.Equals("project.json", StringComparison.OrdinalIgnoreCase) && fileB.Equals("scene.pkg", StringComparison.OrdinalIgnoreCase));
    }

    public static bool AreAllMonitorsOccluded(
        IReadOnlyList<MonitorRect> interactiveMonitors,
        IReadOnlyList<MonitorRect> opaqueWindows)
    {
        if (interactiveMonitors.Count == 0 || opaqueWindows.Count == 0)
            return false;

        int checkedMonitors = 0;
        for (int i = 0; i < interactiveMonitors.Count; i++)
        {
            var mon = interactiveMonitors[i];
            if (mon.IsEmpty)
                continue;

            checkedMonitors++;
            long usableHeight = Math.Max(100, mon.Height - 64);
            long minCoverArea = (long)(mon.Width * usableHeight * 0.90);

            bool covered = false;
            for (int j = 0; j < opaqueWindows.Count; j++)
            {
                var win = opaqueWindows[j];
                if (!win.IsEmpty && win.IntersectionArea(mon) >= minCoverArea)
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
                return false;
        }

        return checkedMonitors > 0;
    }

    private static bool TryExtractConfigMaps(
        string jsonContent,
        out Dictionary<string, (int Location, long Timestamp)> monitorMap,
        out Dictionary<int, string> selectedFiles) =>
        TryExtractFullConfigMaps(jsonContent, out monitorMap, out selectedFiles, out _, out _);

    private static bool TryExtractFullConfigMaps(
        string jsonContent,
        out Dictionary<string, (int Location, long Timestamp)> monitorMap,
        out Dictionary<int, string> selectedFiles,
        out Dictionary<string, Dictionary<int, Dictionary<string, JsonNode?>>> wpropertiesMap,
        out HashSet<int> mutedMonitors)
    {
        monitorMap = new Dictionary<string, (int Location, long Timestamp)>(StringComparer.OrdinalIgnoreCase);
        selectedFiles = new Dictionary<int, string>();
        wpropertiesMap = new Dictionary<string, Dictionary<int, Dictionary<string, JsonNode?>>>(StringComparer.OrdinalIgnoreCase);
        mutedMonitors = new HashSet<int>();

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            ExtractConfigMapsCore(doc.RootElement, monitorMap, selectedFiles, wpropertiesMap, mutedMonitors, depth: 0, maxDepth: 6);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ExtractConfigMapsCore(
        JsonElement element,
        Dictionary<string, (int Location, long Timestamp)> monitorMap,
        Dictionary<int, string> selectedFiles,
        Dictionary<string, Dictionary<int, Dictionary<string, JsonNode?>>> wpropertiesMap,
        HashSet<int> mutedMonitors,
        int depth,
        int maxDepth)
    {
        if (depth > maxDepth || element.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals("wallpaperconfigrecent", StringComparison.OrdinalIgnoreCase))
                continue;

            if (prop.Name.Equals("monitormap", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in prop.Value.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    if (entry.Value.TryGetProperty("location", out var locProp) &&
                        locProp.TryGetInt32(out int loc) &&
                        loc >= 0)
                    {
                        long ts = 0;
                        if (entry.Value.TryGetProperty("timestamp", out var tsProp))
                            tsProp.TryGetInt64(out ts);

                        string normKey = NormalizeDevicePath(entry.Name);
                        if (!monitorMap.TryGetValue(normKey, out var existing) || ts >= existing.Timestamp)
                            monitorMap[normKey] = (loc, ts);
                    }
                }
                continue;
            }

            if (prop.Name.Equals("selectedwallpapers", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var monProp in prop.Value.EnumerateObject())
                {
                    if (monProp.Name.StartsWith("Monitor", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(monProp.Name.AsSpan(7), out int monIdx) &&
                        monProp.Value.ValueKind == JsonValueKind.Object &&
                        monProp.Value.TryGetProperty("file", out var fileProp) &&
                        fileProp.ValueKind == JsonValueKind.String)
                    {
                        string? f = fileProp.GetString();
                        if (!string.IsNullOrWhiteSpace(f))
                            selectedFiles[monIdx] = f;
                    }
                }
                continue;
            }

            if (prop.Name.Equals("usermonitors", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var monProp in prop.Value.EnumerateObject())
                {
                    if (monProp.Name.StartsWith("Monitor", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(monProp.Name.AsSpan(7), out int monIdx) &&
                        monProp.Value.ValueKind == JsonValueKind.Object &&
                        monProp.Value.TryGetProperty("videoaudiooutput", out var audioProp) &&
                        audioProp.ValueKind == JsonValueKind.False)
                    {
                        mutedMonitors.Add(monIdx);
                    }
                }
                continue;
            }

            if (prop.Name.Equals("wproperties", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var fileProp in prop.Value.EnumerateObject())
                {
                    if (fileProp.Value.ValueKind != JsonValueKind.Object)
                        continue;

                    string normFile = NormalizeDevicePath(fileProp.Name);
                    var perMon = new Dictionary<int, Dictionary<string, JsonNode?>>();
                    foreach (var monProp in fileProp.Value.EnumerateObject())
                    {
                        if (!monProp.Name.StartsWith("Monitor", StringComparison.OrdinalIgnoreCase) ||
                            !int.TryParse(monProp.Name.AsSpan(7), out int monIdx) ||
                            monProp.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var propDict = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                        foreach (var kvProp in monProp.Value.EnumerateObject())
                        {
                            propDict[kvProp.Name] = JsonNode.Parse(kvProp.Value.GetRawText());
                        }
                        if (propDict.Count > 0)
                            perMon[monIdx] = propDict;
                    }
                    if (perMon.Count > 0)
                        wpropertiesMap[normFile] = perMon;
                }
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                ExtractConfigMapsCore(prop.Value, monitorMap, selectedFiles, wpropertiesMap, mutedMonitors, depth + 1, maxDepth);
            }
        }
    }

    private static int ResolveMonitorLocation(
        string? rawPath,
        IReadOnlyDictionary<string, (int Location, long Timestamp)> monitorMap)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || monitorMap.Count == 0)
            return -1;

        string norm = NormalizeDevicePath(rawPath);
        if (monitorMap.TryGetValue(norm, out var exact))
            return exact.Location;

        string parentPrefix = ExtractDisplayParentPrefix(norm);
        if (!string.IsNullOrEmpty(parentPrefix))
        {
            int bestParentLoc = -1;
            long bestParentTs = long.MinValue;
            foreach (var kv in monitorMap)
            {
                if (kv.Key.Contains(parentPrefix, StringComparison.OrdinalIgnoreCase) && kv.Value.Timestamp >= bestParentTs)
                {
                    bestParentTs = kv.Value.Timestamp;
                    bestParentLoc = kv.Value.Location;
                }
            }
            if (bestParentLoc >= 0)
                return bestParentLoc;
        }

        string hwId = ExtractDisplayHardwareId(norm);
        if (string.IsNullOrEmpty(hwId))
            return -1;

        int uniqueLoc = -1;
        long bestTs = long.MinValue;
        string token = $"DISPLAY#{hwId}#";
        foreach (var kv in monitorMap)
        {
            if (!kv.Key.Contains(token, StringComparison.OrdinalIgnoreCase))
                continue;

            if (uniqueLoc >= 0 && kv.Value.Location != uniqueLoc)
                return -1;

            if (kv.Value.Timestamp >= bestTs)
            {
                bestTs = kv.Value.Timestamp;
                uniqueLoc = kv.Value.Location;
            }
        }
        return uniqueLoc;
    }

    private static string NormalizeDevicePath(string p) => p.Trim().Replace('\\', '/');

    private static string ExtractDisplayParentPrefix(string normPath)
    {
        int idx = normPath.IndexOf("DISPLAY#", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        int secondHash = normPath.IndexOf('#', idx + 8);
        if (secondHash < 0) return "";
        int amp1 = normPath.IndexOf('&', secondHash + 1);
        if (amp1 < 0) return "";
        int amp2 = normPath.IndexOf('&', amp1 + 1);
        if (amp2 < 0) return "";
        return normPath[idx..(amp2 + 1)];
    }

    private static string ExtractDisplayHardwareId(string normPath)
    {
        int idx = normPath.IndexOf("DISPLAY#", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        int start = idx + 8;
        int end = normPath.IndexOf('#', start);
        return end > start ? normPath[start..end] : "";
    }

    public static bool TryBuildSyncedVirtualConfigJson(
        string? jsonContent,
        IReadOnlyList<(string PhysicalPath, string VirtualPath)> mirrorPairs,
        IReadOnlyDictionary<int, string>? fallbackPhysicalWallpapers,
        out string updatedJson,
        out int syncedWallpapers,
        out int syncedPropertyMonitors)
    {
        updatedJson = "";
        syncedWallpapers = 0;
        syncedPropertyMonitors = 0;

        if (string.IsNullOrWhiteSpace(jsonContent) || mirrorPairs.Count == 0)
            return false;

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(jsonContent) as JsonObject;
        }
        catch
        {
            return false;
        }

        if (root == null)
            return false;

        bool anyConfigChanged = false;
        var seenPairsGlobal = new HashSet<int>();

        foreach (var sectionKv in root)
        {
            if (sectionKv.Key.StartsWith("?", StringComparison.Ordinal))
                continue;
            if (sectionKv.Value is not JsonObject userSection)
                continue;
            if (userSection["general"] is not JsonObject generalObj)
                continue;
            if (generalObj["user"] is not JsonObject userObj)
                continue;
            if (userObj["monitormap"] is not JsonObject monitorMapObj || monitorMapObj.Count == 0)
                continue;

            var sectionMonitorMap = ParseMonitorMapNode(monitorMapObj);
            if (sectionMonitorMap.Count == 0)
                continue;

            var wallpaperConfigObj = generalObj["wallpaperconfig"] as JsonObject;
            var selectedWallpapersObj = wallpaperConfigObj?["selectedwallpapers"] as JsonObject;
            var userMonitorsObj = userObj["usermonitors"] as JsonObject;
            var wpropertiesObj = userSection["wproperties"] as JsonObject;

            var resolvedPairs = new List<(int PhysLoc, int VirtLoc, string PhysFile)>();
            var localSeenVirt = new HashSet<int>();
            foreach (var (physPath, virtPath) in mirrorPairs)
            {
                int pLoc = ResolveMonitorLocation(physPath, sectionMonitorMap);
                int vLoc = ResolveMonitorLocation(virtPath, sectionMonitorMap);
                if (pLoc < 0 || vLoc < 0 || pLoc == vLoc || !localSeenVirt.Add(vLoc))
                    continue;

                string? pFile = null;
                if (selectedWallpapersObj?[$"Monitor{pLoc}"] is JsonObject selPhysObj &&
                    selPhysObj["file"] is JsonValue selVal &&
                    selVal.TryGetValue<string>(out string? sf) &&
                    !string.IsNullOrWhiteSpace(sf))
                {
                    pFile = sf;
                }
                else if (fallbackPhysicalWallpapers != null &&
                         fallbackPhysicalWallpapers.TryGetValue(pLoc, out string? fb) &&
                         !string.IsNullOrWhiteSpace(fb))
                {
                    pFile = fb;
                }

                if (!string.IsNullOrWhiteSpace(pFile))
                    resolvedPairs.Add((pLoc, vLoc, pFile));
            }

            if (resolvedPairs.Count == 0)
                continue;

            bool needsPropertyOrUserMonSync = false;

            foreach (var (pLoc, vLoc, pFile) in resolvedPairs)
            {
                string physKey = $"Monitor{pLoc}";
                string virtKey = $"Monitor{vLoc}";

                if (wpropertiesObj != null)
                {
                    JsonObject? perMonitorProps = null;
                    foreach (var wpEntry in wpropertiesObj)
                    {
                        if (AreSameWallpaperTarget(wpEntry.Key, pFile) && wpEntry.Value is JsonObject pobj)
                        {
                            perMonitorProps = pobj;
                            break;
                        }
                    }

                    if (perMonitorProps != null && perMonitorProps[physKey] is JsonObject physPropsObj && physPropsObj.Count > 0)
                    {
                        if (perMonitorProps[virtKey] is not JsonObject virtPropsObj || !JsonNode.DeepEquals(physPropsObj, virtPropsObj))
                        {
                            perMonitorProps[virtKey] = physPropsObj.DeepClone();
                            needsPropertyOrUserMonSync = true;
                            syncedPropertyMonitors++;
                        }
                    }
                }

                if (userMonitorsObj != null && userMonitorsObj[physKey] is JsonObject physUmObj && physUmObj.Count > 0)
                {
                    if (userMonitorsObj[virtKey] is not JsonObject virtUmObj || !JsonNode.DeepEquals(physUmObj, virtUmObj))
                    {
                        userMonitorsObj[virtKey] = physUmObj.DeepClone();
                        needsPropertyOrUserMonSync = true;
                    }
                }
            }

            if (!needsPropertyOrUserMonSync)
                continue;

            if (wallpaperConfigObj == null)
            {
                wallpaperConfigObj = new JsonObject();
                generalObj["wallpaperconfig"] = wallpaperConfigObj;
            }
            if (selectedWallpapersObj == null)
            {
                selectedWallpapersObj = new JsonObject();
                wallpaperConfigObj["selectedwallpapers"] = selectedWallpapersObj;
            }

            foreach (var (pLoc, vLoc, pFile) in resolvedPairs)
            {
                string physKey = $"Monitor{pLoc}";
                string virtKey = $"Monitor{vLoc}";
                selectedWallpapersObj[virtKey] = new JsonObject { ["file"] = pFile };
                selectedWallpapersObj.Remove(physKey);
                if (seenPairsGlobal.Add(vLoc))
                    syncedWallpapers++;
            }

            anyConfigChanged = true;
        }

        if (!anyConfigChanged)
            return false;

        updatedJson = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        return !string.IsNullOrWhiteSpace(updatedJson);
    }

    public static bool TryRestorePhysicalSelectedWallpapersInConfigJson(
        string? jsonContent,
        IReadOnlyDictionary<int, string>? physicalBackups,
        out string updatedJson)
    {
        updatedJson = "";
        if (string.IsNullOrWhiteSpace(jsonContent) || physicalBackups == null || physicalBackups.Count == 0)
            return false;

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(jsonContent) as JsonObject;
        }
        catch
        {
            return false;
        }

        if (root == null)
            return false;

        bool changed = false;
        foreach (var sectionKv in root)
        {
            if (sectionKv.Key.StartsWith("?", StringComparison.Ordinal) ||
                sectionKv.Value is not JsonObject userSection ||
                userSection["general"] is not JsonObject generalObj ||
                userSection["general"]?["user"]?["monitormap"] is not JsonObject mmObj ||
                mmObj.Count == 0)
            {
                continue;
            }

            var wallpaperConfigObj = generalObj["wallpaperconfig"] as JsonObject ?? new JsonObject();
            generalObj["wallpaperconfig"] = wallpaperConfigObj;
            var selectedObj = wallpaperConfigObj["selectedwallpapers"] as JsonObject ?? new JsonObject();
            wallpaperConfigObj["selectedwallpapers"] = selectedObj;

            foreach (var (loc, file) in physicalBackups)
            {
                if (loc < 0 || string.IsNullOrWhiteSpace(file))
                    continue;
                string key = $"Monitor{loc}";
                string? existingFile = (selectedObj[key] as JsonObject)?["file"]?.GetValue<string>();
                if (!AreSameWallpaperTarget(existingFile, file))
                {
                    selectedObj[key] = new JsonObject { ["file"] = file };
                    changed = true;
                }
            }
        }

        if (!changed)
            return false;

        updatedJson = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        return !string.IsNullOrWhiteSpace(updatedJson);
    }

    private static Dictionary<string, (int Location, long Timestamp)> ParseMonitorMapNode(JsonObject monitorMapObj)
    {
        var map = new Dictionary<string, (int Location, long Timestamp)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in monitorMapObj)
        {
            if (entry.Value is not JsonObject entryObj)
                continue;
            if (entryObj["location"] is not JsonValue locVal || !locVal.TryGetValue<int>(out int loc) || loc < 0)
                continue;
            long ts = 0;
            if (entryObj["timestamp"] is JsonValue tsVal)
                tsVal.TryGetValue<long>(out ts);

            string normKey = NormalizeDevicePath(entry.Key);
            if (!map.TryGetValue(normKey, out var existing) || ts >= existing.Timestamp)
                map[normKey] = (loc, ts);
        }
        return map;
    }
}

public enum MirrorRecoveryAction
{
    None,
    WaitAccessDenied,
    RecreateDuplication,
    RebindOutputAndDuplication,
    FallbackToWgc
}

public static class MirrorRecoveryMath
{
    /// <summary>
    /// Classifies how a DXGI desktop duplication channel should recover after an
    /// AcquireNextFrame or DuplicateOutput failure so it never loops infinitely
    /// over a black MirrorViewportForm or triggers false fallbacks on Lock/UAC.
    /// </summary>
    public static MirrorRecoveryAction DecideRecoveryAction(
        bool isDesktopAccessible,
        bool isAccessDenied,
        bool isInvalidCallOrDeviceError,
        int consecutiveFailures,
        long failureSpanMs,
        bool hasPresentedValidFrame,
        long startupElapsedMs)
    {
        if (!isDesktopAccessible || isAccessDenied)
            return MirrorRecoveryAction.WaitAccessDenied;

        if (!hasPresentedValidFrame)
        {
            if (isInvalidCallOrDeviceError && consecutiveFailures >= 2)
                return MirrorRecoveryAction.FallbackToWgc;

            if (consecutiveFailures >= 5 || (consecutiveFailures >= 2 && failureSpanMs >= 350))
                return MirrorRecoveryAction.FallbackToWgc;

            if (startupElapsedMs >= 1100 && failureSpanMs >= 250)
                return MirrorRecoveryAction.FallbackToWgc;

            return consecutiveFailures >= 2
                ? MirrorRecoveryAction.RebindOutputAndDuplication
                : MirrorRecoveryAction.RecreateDuplication;
        }

        if (isInvalidCallOrDeviceError && consecutiveFailures >= 28 && failureSpanMs >= 3500)
            return MirrorRecoveryAction.FallbackToWgc;

        if (consecutiveFailures >= 40 && failureSpanMs >= 4500)
            return MirrorRecoveryAction.FallbackToWgc;

        return (isInvalidCallOrDeviceError || consecutiveFailures >= 2)
            ? MirrorRecoveryAction.RebindOutputAndDuplication
            : MirrorRecoveryAction.RecreateDuplication;
    }

    /// <summary>
    /// Detects when DXGI has returned zero real desktop frames during startup for too long
    /// (for example repeated timeouts on an incompatible hybrid output) so WGC can take over.
    /// </summary>
    public static bool HasStartupCaptureTimedOut(
        bool hasPresentedValidFrame,
        long startupElapsedMs,
        bool isDesktopAccessible,
        long timeoutMs = 1500,
        bool isDuplicationHealthy = false) =>
        !hasPresentedValidFrame &&
        !isDuplicationHealthy &&
        isDesktopAccessible &&
        startupElapsedMs >= timeoutMs;

    public static int ComputeRetryDelayMs(MirrorRecoveryAction action, int consecutiveFailures) => action switch
    {
        MirrorRecoveryAction.WaitAccessDenied => 150,
        MirrorRecoveryAction.RebindOutputAndDuplication => Math.Clamp(40 + consecutiveFailures * 10, 40, 140),
        MirrorRecoveryAction.RecreateDuplication => Math.Clamp(25 + consecutiveFailures * 10, 25, 80),
        _ => 16
    };
}

public static class ObsSceneCaptureMath
{
    public static string ExtractDisplayHardwareToken(string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
            return "";

        int idx = devicePath.IndexOf("DISPLAY#", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return "";

        ReadOnlySpan<char> after = devicePath.AsSpan(idx + "DISPLAY#".Length);
        int hash = after.IndexOf('#');
        if (hash <= 0)
            return "";

        return string.Concat("DISPLAY#", after.Slice(0, hash));
    }

    private static bool MatchesParkedPhysical(string monitorId, IReadOnlyList<string> parkedPhysicalDevicePaths)
    {
        if (string.IsNullOrWhiteSpace(monitorId) ||
            monitorId.Contains("MTT1337", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string monHw = ExtractDisplayHardwareToken(monitorId);
        for (int i = 0; i < parkedPhysicalDevicePaths.Count; i++)
        {
            string p = parkedPhysicalDevicePaths[i];
            if (string.IsNullOrWhiteSpace(p))
                continue;

            if (string.Equals(monitorId, p, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrEmpty(monHw) &&
                string.Equals(monHw, ExtractDisplayHardwareToken(p), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool HasParkedPhysicalMonitorCapture(
        string? sceneJson,
        IReadOnlyList<string> parkedPhysicalDevicePaths,
        out int matchCount)
    {
        matchCount = 0;
        if (string.IsNullOrWhiteSpace(sceneJson) || parkedPhysicalDevicePaths.Count == 0)
            return false;

        try
        {
            var root = JsonNode.Parse(sceneJson) as JsonObject;
            if (root?["sources"] is not JsonArray sources)
                return false;

            foreach (var node in sources)
            {
                if (node is not JsonObject src)
                    continue;
                if (!IsMonitorCaptureSource(src))
                    continue;
                string? monitorId = src["settings"]?["monitor_id"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(monitorId) && MatchesParkedPhysical(monitorId, parkedPhysicalDevicePaths))
                    matchCount++;
            }
            return matchCount > 0;
        }
        catch
        {
            matchCount = 0;
            return false;
        }
    }

    public static (bool Modified, int UpdatedSources, string UpdatedJson) RetargetParkedMonitorCapturesToVirtual(
        string? sceneJson,
        IReadOnlyList<string> parkedPhysicalDevicePaths,
        string virtualDisplayDevicePath)
    {
        if (string.IsNullOrWhiteSpace(sceneJson) ||
            parkedPhysicalDevicePaths.Count == 0 ||
            string.IsNullOrWhiteSpace(virtualDisplayDevicePath))
        {
            return (false, 0, sceneJson ?? "");
        }

        try
        {
            var root = JsonNode.Parse(sceneJson) as JsonObject;
            if (root?["sources"] is not JsonArray sources)
                return (false, 0, sceneJson);

            int updated = 0;
            foreach (var node in sources)
            {
                if (node is not JsonObject src || !IsMonitorCaptureSource(src))
                    continue;
                if (src["settings"] is not JsonObject settings)
                    continue;

                string? monitorId = settings["monitor_id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(monitorId) || !MatchesParkedPhysical(monitorId, parkedPhysicalDevicePaths))
                    continue;

                settings["monitor_id"] = virtualDisplayDevicePath;
                settings["method"] = 1; // 1 = DXGI Desktop Duplication (avoids Intel WGC stall)
                updated++;
            }

            if (updated == 0)
                return (false, 0, sceneJson);

            string outJson = root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            return (true, updated, outJson);
        }
        catch
        {
            return (false, 0, sceneJson);
        }
    }

    private static bool IsMonitorCaptureSource(JsonObject src)
    {
        string? id = src["id"]?.GetValue<string>();
        string? verId = src["versioned_id"]?.GetValue<string>();
        return string.Equals(id, "monitor_capture", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(verId, "monitor_capture", StringComparison.OrdinalIgnoreCase);
    }
}

public static class NotchPixelGlassMath
{
    public sealed record NotchPixelGlassState(
        bool IsValid,
        string Surface,
        bool GlassInRecordings,
        bool CustomTaskbar,
        bool TaskbarEveryScreen);

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    public static NotchPixelGlassState EvaluateSettingsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new NotchPixelGlassState(false, "", false, false, false);

        try
        {
            if (JsonNode.Parse(json) is not JsonObject obj)
                return new NotchPixelGlassState(false, "", false, false, false);

            string surface = TryGetString(obj["Surface"]) ?? "";
            bool glassInRecordings = TryGetBool(obj["GlassInRecordings"]);
            bool customTaskbar = TryGetBool(obj["CustomTaskbar"]);
            bool taskbarEveryScreen = TryGetBool(obj["TaskbarEveryScreen"]);
            return new NotchPixelGlassState(true, surface, glassInRecordings, customTaskbar, taskbarEveryScreen);
        }
        catch
        {
            return new NotchPixelGlassState(false, "", false, false, false);
        }
    }

    public static (string UpdatedJson, bool Changed) ApplyLowGpuGlassJson(string json, bool preferAcrylic = false)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (json ?? "", false);

        try
        {
            if (JsonNode.Parse(json) is not JsonObject obj)
                return (json, false);

            bool changed = false;
            if (!TryGetBool(obj["GlassInRecordings"]))
            {
                obj["GlassInRecordings"] = true;
                changed = true;
            }

            if (preferAcrylic)
            {
                string surface = TryGetString(obj["Surface"]) ?? "";
                if (!string.Equals(surface, "acrylic", StringComparison.OrdinalIgnoreCase))
                {
                    obj["Surface"] = "acrylic";
                    changed = true;
                }
            }

            if (!changed)
                return (json, false);

            return (obj.ToJsonString(IndentedJsonOptions), true);
        }
        catch
        {
            return (json, false);
        }
    }

    public static (string UpdatedJson, bool Changed) ApplyNormalLiveGlassJson(
        string json,
        bool suppressMultiScreenTaskbar = true)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (json ?? "", false);

        try
        {
            if (JsonNode.Parse(json) is not JsonObject obj)
                return (json, false);

            bool changed = false;
            if (TryGetBool(obj["GlassInRecordings"]))
            {
                obj["GlassInRecordings"] = false;
                changed = true;
            }

            if (suppressMultiScreenTaskbar && TryGetBool(obj["TaskbarEveryScreen"]))
            {
                obj["TaskbarEveryScreen"] = false;
                changed = true;
            }

            if (!changed)
                return (json, false);

            return (obj.ToJsonString(IndentedJsonOptions), true);
        }
        catch
        {
            return (json, false);
        }
    }

    public static (string UpdatedJson, bool Changed) RestoreTaskbarEveryScreenJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (json ?? "", false);

        try
        {
            if (JsonNode.Parse(json) is not JsonObject obj)
                return (json, false);

            if (TryGetBool(obj["TaskbarEveryScreen"]))
                return (json, false);

            obj["TaskbarEveryScreen"] = true;
            return (obj.ToJsonString(IndentedJsonOptions), true);
        }
        catch
        {
            return (json, false);
        }
    }

    public static bool IsLastNotchStartOnIntel(string? logText)
    {
        if (string.IsNullOrWhiteSpace(logText))
            return false;

        string[] lines = logText.Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string line = lines[i];
            int idx = line.IndexOf("NotchPixel started on ", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                continue;

            bool isIntel = line.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isDiscrete = line.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              line.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              line.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              line.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0;
            return isIntel && !isDiscrete;
        }

        return false;
    }

    private static string? TryGetString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool TryGetBool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}

public readonly record struct IddSlotCandidate(
    int SlotIndex,
    uint Magic,
    uint Version,
    uint AdapterLuidLow,
    int AdapterLuidHigh,
    int Width,
    int Height,
    long LastQpc);

public static class IddSharedSlotMath
{
    public const uint ExpectedMagic = 0x47494444u; // 'GIDD'
    public const uint ExpectedVersion = 1u;

    public static bool IsSlotFresh(long lastQpc, long nowQpc, long qpcFreq, double maxAgeSeconds = 5.0)
    {
        if (lastQpc <= 0 || qpcFreq <= 0 || maxAgeSeconds <= 0.0)
            return false;
        long delta = nowQpc - lastQpc;
        if (delta <= 0)
            return true;
        return delta <= (long)(qpcFreq * maxAgeSeconds);
    }

    public static bool IsClaimedSlotHealthy(
        uint magic,
        uint version,
        int width,
        int height,
        int expectedWidth,
        int expectedHeight,
        uint ownerPid,
        bool ownerAlive)
    {
        return magic == ExpectedMagic &&
               version == ExpectedVersion &&
               width == expectedWidth &&
               height == expectedHeight &&
               ownerPid > 4 &&
               ownerAlive;
    }

    public static int MatchSlotIndex(
        IReadOnlyList<IddSlotCandidate> slots,
        uint adapterLuidLow,
        int adapterLuidHigh,
        int width,
        int height,
        long nowQpc,
        long qpcFreq,
        IReadOnlySet<int>? alreadyClaimed = null)
    {
        if (slots == null || slots.Count == 0 || width <= 0 || height <= 0)
            return -1;

        int fallbackResMatch = -1;
        foreach (var s in slots)
        {
            if (s.SlotIndex < 0 || s.Magic != ExpectedMagic || s.Version != ExpectedVersion)
                continue;
            if (alreadyClaimed != null && alreadyClaimed.Contains(s.SlotIndex))
                continue;
            if (s.Width != width || s.Height != height)
                continue;
            if (!IsSlotFresh(s.LastQpc, nowQpc, qpcFreq))
                continue;

            if (s.AdapterLuidLow == adapterLuidLow && s.AdapterLuidHigh == adapterLuidHigh)
                return s.SlotIndex;

            if (fallbackResMatch < 0)
                fallbackResMatch = s.SlotIndex;
        }

        return fallbackResMatch;
    }
}

public static class ScreenshotOverlayMath
{
    public static bool IsFullscreenScreenshotOverlay(
        string? processName,
        string? className,
        MonitorRect windowRect,
        IReadOnlyList<MonitorRect> physicalMonitors)
    {
        if (windowRect.IsEmpty || physicalMonitors == null || physicalMonitors.Count == 0)
            return false;

        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string proc = processName.Trim();
        bool isScreenClippingHost = string.Equals(proc, "ScreenClippingHost", StringComparison.OrdinalIgnoreCase);
        bool isSnippingXaml = string.Equals(proc, "SnippingTool", StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(className, "XamlWindow", StringComparison.OrdinalIgnoreCase);
        bool isMonoshot = string.Equals(proc, "monoshot", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(className, "MonoshotOverlayClass", StringComparison.OrdinalIgnoreCase);
        if (!isScreenClippingHost && !isSnippingXaml && !isMonoshot)
            return false;

        foreach (var phys in physicalMonitors)
        {
            if (phys.IsEmpty || phys.Area <= 0)
                continue;
            long interArea = windowRect.IntersectionArea(phys);
            if (interArea * 2 >= phys.Area)
                return true;
        }

        return false;
    }

    public static bool MapVirtualPointToPhysical(
        int virtX,
        int virtY,
        IReadOnlyList<(MonitorRect Virtual, MonitorRect Physical)> pairs,
        out int physX,
        out int physY)
    {
        physX = virtX;
        physY = virtY;
        if (pairs == null || pairs.Count == 0)
            return false;

        foreach (var (virt, phys) in pairs)
        {
            if (virt.IsEmpty || phys.IsEmpty)
                continue;
            if (virt.Contains(virtX, virtY))
            {
                int relX = virtX - virt.Left;
                int relY = virtY - virt.Top;
                int mappedX = phys.Width == virt.Width || virt.Width <= 0
                    ? phys.Left + relX
                    : phys.Left + (int)Math.Round(relX * (double)phys.Width / virt.Width);
                int mappedY = phys.Height == virt.Height || virt.Height <= 0
                    ? phys.Top + relY
                    : phys.Top + (int)Math.Round(relY * (double)phys.Height / virt.Height);
                physX = Math.Clamp(mappedX, phys.Left, Math.Max(phys.Left, phys.Right - 1));
                physY = Math.Clamp(mappedY, phys.Top, Math.Max(phys.Top, phys.Bottom - 1));
                return true;
            }
        }

        return false;
    }

    public static bool MapPhysicalPointToVirtual(
        int physX,
        int physY,
        IReadOnlyList<(MonitorRect Virtual, MonitorRect Physical)> pairs,
        out int virtX,
        out int virtY)
    {
        virtX = physX;
        virtY = physY;
        if (pairs == null || pairs.Count == 0)
            return false;

        foreach (var (virt, phys) in pairs)
        {
            if (virt.IsEmpty || phys.IsEmpty)
                continue;
            if (phys.Contains(physX, physY))
            {
                int relX = physX - phys.Left;
                int relY = physY - phys.Top;
                int mappedX = virt.Width == phys.Width || phys.Width <= 0
                    ? virt.Left + relX
                    : virt.Left + (int)Math.Round(relX * (double)virt.Width / phys.Width);
                int mappedY = virt.Height == phys.Height || phys.Height <= 0
                    ? virt.Top + relY
                    : virt.Top + (int)Math.Round(relY * (double)virt.Height / phys.Height);
                virtX = Math.Clamp(mappedX, virt.Left, Math.Max(virt.Left, virt.Right - 1));
                virtY = Math.Clamp(mappedY, virt.Top, Math.Max(virt.Top, virt.Bottom - 1));
                return true;
            }
        }

        return false;
    }
}

public static class StartMenuDedupeMath
{
    public static bool IsNotchPixelStartWindow(string? processName, string? title, MonitorRect rect)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(title))
            return false;
        if (rect.IsEmpty || rect.Width < 300 || rect.Height < 300)
            return false;

        return string.Equals(processName.Trim(), "NotchPixel", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(title.Trim(), "Start", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNativeStartMenuWindow(string? processName, string? className, MonitorRect rect)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(className))
            return false;
        if (rect.IsEmpty || rect.Width < 200 || rect.Height < 200)
            return false;

        return string.Equals(processName.Trim(), "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(className.Trim(), "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldDismissDuplicateNativeStart(bool notchStartVisible, bool nativeStartVisible) =>
        notchStartVisible && nativeStartVisible;
}

public static class ScreenshotHotkeyMath
{
    public const int VkSnapshot = 0x2C;
    public const int VkS = 0x53;

    public static bool IsScreenshotShortcut(int vkCode, bool winDown, bool shiftDown) =>
        vkCode == VkSnapshot || (vkCode == VkS && winDown && shiftDown);

    public static bool IsCursorSuppressed(bool overlayActive, long suppressUntilMs, long nowMs) =>
        overlayActive || (suppressUntilMs > 0 && nowMs < suppressUntilMs);
}

public readonly record struct CapturedWindowLayout(
    IntPtr Hwnd,
    int MonitorIndex,
    bool IsZoomed,
    bool IsIconic,
    MonitorRect OriginalRect,
    MonitorRect OriginalNormalRect,
    int RelLeft,
    int RelTop,
    int Width,
    int Height);

public static class WindowLayoutSnapshotMath
{
    public static int FindOwningMonitorIndex(MonitorRect rect, IReadOnlyList<MonitorRect> monitors)
    {
        if (monitors == null || monitors.Count == 0 || rect.IsEmpty)
            return -1;

        int bestIdx = -1;
        long bestIntersectArea = -1;
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            if (m.IsEmpty) continue;
            int ix0 = Math.Max(rect.Left, m.Left);
            int iy0 = Math.Max(rect.Top, m.Top);
            int ix1 = Math.Min(rect.Right, m.Right);
            int iy1 = Math.Min(rect.Bottom, m.Bottom);
            long w = Math.Max(0, ix1 - ix0);
            long h = Math.Max(0, iy1 - iy0);
            long area = w * h;
            if (area > bestIntersectArea)
            {
                bestIntersectArea = area;
                bestIdx = i;
            }
        }

        if (bestIntersectArea > 0 && bestIdx >= 0)
            return bestIdx;

        for (int i = 0; i < monitors.Count; i++)
        {
            if (!monitors[i].IsEmpty && monitors[i].Contains(rect.CenterX, rect.CenterY))
                return i;
        }

        int nearestIdx = -1;
        long nearestDistSq = long.MaxValue;
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            if (m.IsEmpty) continue;
            long dx = (long)rect.CenterX - m.CenterX;
            long dy = (long)rect.CenterY - m.CenterY;
            long d2 = (dx * dx) + (dy * dy);
            if (d2 < nearestDistSq)
            {
                nearestDistSq = d2;
                nearestIdx = i;
            }
        }

        return nearestIdx;
    }

    public static MonitorRect ComputeMaximizedInteriorRect(CapturedWindowLayout entry, MonitorRect targetMonitor)
    {
        if (targetMonitor.IsEmpty)
            return entry.OriginalNormalRect;

        int rw = Math.Clamp(entry.Width > 0 ? entry.Width : (targetMonitor.Width * 3 / 4), 320, Math.Max(320, targetMonitor.Width - 160));
        int rh = Math.Clamp(entry.Height > 0 ? entry.Height : (targetMonitor.Height * 3 / 4), 200, Math.Max(200, targetMonitor.Height - 120));
        int rx = targetMonitor.Left + Math.Max(0, (targetMonitor.Width - rw) / 2);
        int ry = targetMonitor.Top + Math.Max(0, (targetMonitor.Height - rh) / 2);
        return new MonitorRect(rx, ry, rw, rh);
    }

    public static MonitorRect ComputeRestoredNormalRect(CapturedWindowLayout entry, MonitorRect targetMonitor)
    {
        if (targetMonitor.IsEmpty)
            return entry.OriginalNormalRect;

        int w = Math.Max(200, Math.Min(entry.Width > 0 ? entry.Width : entry.OriginalNormalRect.Width, targetMonitor.Width));
        int h = Math.Max(120, Math.Min(entry.Height > 0 ? entry.Height : entry.OriginalNormalRect.Height, targetMonitor.Height));
        int maxLeft = Math.Max(targetMonitor.Left, targetMonitor.Right - w);
        int maxTop = Math.Max(targetMonitor.Top, targetMonitor.Bottom - h);
        int left = Math.Clamp(targetMonitor.Left + entry.RelLeft, targetMonitor.Left, maxLeft);
        int top = Math.Clamp(targetMonitor.Top + entry.RelTop, targetMonitor.Top, maxTop);
        return new MonitorRect(left, top, w, h);
    }

    public static bool HasWindowDriftedFromMonitor(
        MonitorRect currentRect,
        MonitorRect expectedMonitor,
        IReadOnlyList<MonitorRect> parkedBounds)
    {
        if (currentRect.IsEmpty || expectedMonitor.IsEmpty)
            return false;

        if (parkedBounds != null)
        {
            foreach (var p in parkedBounds)
            {
                if (!p.IsEmpty && p.Contains(currentRect.CenterX, currentRect.CenterY))
                    return true;
            }
        }

        var inflated = new MonitorRect(
            expectedMonitor.Left - 24,
            expectedMonitor.Top - 24,
            expectedMonitor.Width + 48,
            expectedMonitor.Height + 48);
        return !inflated.Contains(currentRect.CenterX, currentRect.CenterY);
    }
}

public static class LockMirrorDesktopMath
{
    public static bool ShouldStopWinlogonMirror(
        string? desktopName,
        int consecutiveExplicitNonWinlogonPolls,
        long emptyDesktopDurationMs)
    {
        if (string.Equals(desktopName, "Winlogon", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(desktopName))
            return emptyDesktopDurationMs >= 2000;

        return consecutiveExplicitNonWinlogonPolls >= 2;
    }

    public static int ComputeStartFailureBackoffMs(int consecutiveFailures)
    {
        if (consecutiveFailures <= 0) return 0;
        if (consecutiveFailures == 1) return 1000;
        if (consecutiveFailures == 2) return 1500;
        return 2500;
    }

    public static bool IsServiceRuntimeFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        string name = fileName.Trim();
        if (name.StartsWith("GhostDisplay.App.", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(name, "GhostDisplay.Watchdog.exe", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "GhostDisplay.Watchdog.deps.json", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "GhostDisplay.Watchdog.runtimeconfig.json", StringComparison.OrdinalIgnoreCase);
    }
}

public static class PcieLinkHealthMath
{
    public const int RequiredSustainedTicks = 3;

    public static int ParsePstateNumber(string? pstate)
    {
        if (string.IsNullOrWhiteSpace(pstate))
            return -1;
        string s = pstate.Trim();
        if (s.Length < 2 || (s[0] != 'P' && s[0] != 'p'))
            return -1;
        return int.TryParse(s.AsSpan(1), out int num) && num >= 0 && num <= 15 ? num : -1;
    }

    public static bool IsLinkHealthy(bool nvmlAvailable, int currGen, int maxGen) =>
        nvmlAvailable && maxGen >= 2 && currGen >= maxGen;

    public static bool IsLinkDegradedUnderLoad(
        bool nvmlAvailable,
        int currGen,
        int maxGen,
        string? pstate,
        int nvGpuUtilPercent,
        double dgpuTotal3d,
        bool ghostActive)
    {
        if (!nvmlAvailable || currGen <= 0 || maxGen < 3 || currGen >= maxGen)
            return false;

        int pstateNum = ParsePstateNumber(pstate);
        if (pstateNum < 0 || pstateNum > 3)
            return false;

        bool underLoad = nvGpuUtilPercent >= 15 ||
                         dgpuTotal3d >= 20.0 ||
                         (ghostActive && dgpuTotal3d >= 12.0);
        if (!underLoad)
            return false;

        return currGen == 1 || pstateNum == 0;
    }

    public static int EstimateBandwidthPenaltyFactor(int currGen, int maxGen)
    {
        if (currGen <= 0 || maxGen <= currGen || currGen > 5 || maxGen > 5)
            return 1;
        int currScale = 1 << (currGen - 1);
        int maxScale = 1 << (maxGen - 1);
        return Math.Max(1, maxScale / currScale);
    }
}

public readonly record struct CpuSetDescriptor(
    uint Id,
    byte CoreIndex,
    byte LogicalProcessorIndex,
    byte EfficiencyClass,
    bool Parked,
    bool Allocated);

public sealed record HybridCpuPartition(
    bool IsHybrid,
    uint[] PCoreIds,
    uint[] ECoreIds,
    int PCoreCount,
    int ECoreCount);

public static class HybridCpuTopologyMath
{
    public const int RunawayCpuThresholdPercent = 18;
    public const int RunawayCapSustainedTicks = 4;
    public const uint RunawayJobCpuRatePercentHundredths = 2000; // 20.00%
    public const double BackgroundFamilyRunawayCpuThresholdPercent = 6.0;
    public const uint MessagingBackgroundJobCapHundredths = 1200; // 12.00%
    public const uint BackgroundRunawayJobCapHundredths = 1500; // 15.00%
    public const int MinimizedDeepSleepIdleSeconds = 30;
    public const uint MinimizedDeepSleepJobCapHundredths = 1500; // 15.00% hard CPU cap so taskbar/click wake stays instant

    public static HybridCpuPartition PartitionCpuSets(IReadOnlyList<CpuSetDescriptor>? descriptors)
    {
        if (descriptors == null || descriptors.Count == 0)
            return new HybridCpuPartition(false, Array.Empty<uint>(), Array.Empty<uint>(), 0, 0);

        byte minEff = byte.MaxValue;
        byte maxEff = byte.MinValue;
        for (int i = 0; i < descriptors.Count; i++)
        {
            byte eff = descriptors[i].EfficiencyClass;
            if (eff < minEff) minEff = eff;
            if (eff > maxEff) maxEff = eff;
        }

        if (maxEff <= minEff)
        {
            int physCount = descriptors.Select(d => d.CoreIndex).Distinct().Count();
            return new HybridCpuPartition(false, Array.Empty<uint>(), Array.Empty<uint>(), physCount, 0);
        }

        var pIds = new List<uint>();
        var eIds = new List<uint>();
        var pCores = new HashSet<byte>();
        var eCores = new HashSet<byte>();

        for (int i = 0; i < descriptors.Count; i++)
        {
            var d = descriptors[i];
            if (d.EfficiencyClass == maxEff)
            {
                pIds.Add(d.Id);
                pCores.Add(d.CoreIndex);
            }
            else if (d.EfficiencyClass == minEff)
            {
                eIds.Add(d.Id);
                eCores.Add(d.CoreIndex);
            }
        }

        bool validHybrid = pIds.Count > 0 && eIds.Count > 0;
        return new HybridCpuPartition(
            validHybrid,
            validHybrid ? pIds.ToArray() : Array.Empty<uint>(),
            validHybrid ? eIds.ToArray() : Array.Empty<uint>(),
            pCores.Count,
            eCores.Count);
    }

    public static bool ShouldCageProcessToECores(
        string? processName,
        bool isProtected,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool isAudioActive,
        bool isCryoFrozen)
    {
        if (isProtected || isForegroundTree || isGameOrExcluded || isAudioActive || isCryoFrozen)
            return false;

        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string key = SystemBoostMath.NormalizeName(processName);
        if (SystemBoostMath.IsProtectedProcessName(key) ||
            GhostCryoMath.DeveloperAndActiveToolShields.Contains(key))
            return false;

        // Background notification/messaging apps stay awake on E-cores so alerts arrive immediately without waking P-cores.
        if (GhostCryoMath.MessagingNotificationApps.Contains(key))
            return true;

        return SystemBoostMath.IsKnownBackgroundHogName(key) ||
               SystemBoostMath.IsMultiProcessFamily(key) ||
               GhostCryoMath.IsFreezableAppName(key);
    }

    public static bool ShouldStripTimerResolution(
        bool isProtected,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool isAudioActive)
    {
        return !isProtected && !isForegroundTree && !isGameOrExcluded && !isAudioActive;
    }

    public static bool ShouldApplyRunawayJobCap(
        string? processName,
        bool isProtected,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool isAudioActive,
        double cpuPercent,
        bool isHighIoTransfer)
    {
        if (isProtected || isForegroundTree || isGameOrExcluded || isAudioActive || isHighIoTransfer)
            return false;

        if (cpuPercent < RunawayCpuThresholdPercent)
            return false;

        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string key = SystemBoostMath.NormalizeName(processName);
        if (SystemBoostMath.IsProtectedProcessName(key) ||
            GhostCryoMath.DeveloperAndActiveToolShields.Contains(key))
        {
            return false;
        }

        return SystemBoostMath.IsKnownBackgroundHogName(key) ||
               SystemBoostMath.IsMultiProcessFamily(key) ||
               GhostCryoMath.IsFreezableAppName(key);
    }

    public static bool ShouldApplyBackgroundFamilyEcoQoS(
        string? processName,
        bool isProtected,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool isAudioActive,
        long secondsSinceForeground)
    {
        if (isProtected || isForegroundTree || isGameOrExcluded || isAudioActive || secondsSinceForeground < 15)
            return false;

        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string key = SystemBoostMath.NormalizeName(processName);
        if (SystemBoostMath.IsProtectedProcessName(key) ||
            GhostCryoMath.DeveloperAndActiveToolShields.Contains(key))
        {
            return false;
        }

        return GhostCryoMath.MessagingNotificationApps.Contains(key) ||
               SystemBoostMath.IsMultiProcessFamily(key) ||
               SystemBoostMath.IsKnownBackgroundHogName(key);
    }

    public static bool ShouldApplyFamilyRunawayJobCap(
        string? processName,
        bool isProtected,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool isAudioActive,
        double familyCpuPercent,
        bool isHighIoTransfer,
        out uint capHundredths)
    {
        capHundredths = 0;
        if (isProtected || isForegroundTree || isGameOrExcluded || isAudioActive || isHighIoTransfer)
            return false;

        if (familyCpuPercent < BackgroundFamilyRunawayCpuThresholdPercent)
            return false;

        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string key = SystemBoostMath.NormalizeName(processName);
        if (SystemBoostMath.IsProtectedProcessName(key) ||
            GhostCryoMath.DeveloperAndActiveToolShields.Contains(key))
        {
            return false;
        }

        if (GhostCryoMath.MessagingNotificationApps.Contains(key))
        {
            capHundredths = MessagingBackgroundJobCapHundredths;
            return true;
        }

        if (SystemBoostMath.IsMultiProcessFamily(key) ||
            SystemBoostMath.IsKnownBackgroundHogName(key) ||
            GhostCryoMath.IsFreezableAppName(key))
        {
            capHundredths = BackgroundRunawayJobCapHundredths;
            return true;
        }

        return false;
    }

    public static (uint EppPercent, uint HeteroPolicy) ComputeDynamicEppValues(
        bool hasActiveUserInput,
        bool isForegroundGameOrMedia,
        bool isOnBattery)
    {
        if (isForegroundGameOrMedia && !isOnBattery)
            return (0u, 4u);   // Max P-core turbo & Thread Director performance bias

        if (!hasActiveUserInput || isOnBattery)
            return (75u, 2u);  // Power-efficient ramp & prefer E-cores for background trickle

        return (45u, 4u);      // Balanced AC desktop feel (avoids pinning light work to max turbo)
    }

    public static bool ShouldMicroTrimBackgroundProcess(
        string? processName,
        bool isProtectedFromCpu,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool isAudioActive,
        double workingSetMb,
        int systemRamPercent,
        long availableRamMb)
    {
        if (isForegroundTree || isGameOrExcluded || isAudioActive)
            return false;

        if (string.IsNullOrWhiteSpace(processName))
            return false;

        if (SystemBoostMath.IsProtectedFromMemoryTrim(processName))
            return false;

        if (systemRamPercent < 80 && availableRamMb >= 1400)
            return false;

        string key = SystemBoostMath.NormalizeName(processName);
        if (string.Equals(key, "SearchHost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "Widgets", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "WidgetService", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "msedgewebview2", StringComparison.OrdinalIgnoreCase))
        {
            return workingSetMb >= 40.0;
        }

        if (isProtectedFromCpu || GhostCryoMath.DeveloperAndActiveToolShields.Contains(key))
            return false;

        if (GhostCryoMath.MessagingNotificationApps.Contains(key) ||
            SystemBoostMath.IsMultiProcessFamily(key) ||
            SystemBoostMath.IsKnownBackgroundHogName(key))
        {
            return workingSetMb >= 120.0;
        }

        return false;
    }

    public static bool ShouldRunKernelPageCombining(bool isManual, long userIdleMs) =>
        isManual || userIdleMs >= 15_000;

    public static bool IsDwmMemoryLeakDetected(string? processName, double privateMemoryMb, double sharedGpuMb = 0.0) =>
        string.Equals(SystemBoostMath.NormalizeName(processName), "dwm", StringComparison.OrdinalIgnoreCase) &&
        (privateMemoryMb >= 650.0 || sharedGpuMb >= 650.0);

    public static bool ShouldApplyMinimizedDeepSleep(
        string? processName,
        bool isProtected,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool hasVisibleUnminimizedWindow,
        bool sameFamilyHasVisibleUnminimizedWindow,
        bool isAudioActive,
        long ioBytesPerSecond,
        bool hasMinimizedWindowInFamily,
        double minimizedIdleSeconds)
    {
        if (isProtected || isForegroundTree || isGameOrExcluded)
            return false;

        if (GhostCryoMath.IsCryoShieldedProcess(processName))
            return false;

        if (hasVisibleUnminimizedWindow || sameFamilyHasVisibleUnminimizedWindow)
            return false;

        if (isAudioActive || ioBytesPerSecond >= GhostCryoMath.ActiveIoBytesPerSecondThreshold)
            return false;

        if (!hasMinimizedWindowInFamily || minimizedIdleSeconds < MinimizedDeepSleepIdleSeconds)
            return false;

        return true;
    }
}

public static class GhostCryoMath
{
    public const int DefaultIdleSecondsBeforeFreeze = 45;
    public const long ActiveIoBytesPerSecondThreshold = 64 * 1024; // 64 KB/s protects downloads/copies
    public const int ThawCooldownSeconds = 45;

    // Never frozen: notifications, calls, alarms, emails MUST fire reliably 24/7.
    public static readonly HashSet<string> MessagingNotificationApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord", "discordptb", "discordcanary",
        "whatsapp", "whatsapp.root",
        "telegram", "telegram desktop",
        "signal", "slack", "teams", "ms-teams", "msteams",
        "skype", "zoom", "viber", "element", "wechat", "line",
        "messenger", "beeper", "rave",
        "outlook", "olk", "hxoutlook", "thunderbird",
        "freealarmclock", "ayo", "awna"
    };

    // Never frozen: IDEs, terminals, compilers, build tools, download managers, screen/audio tools, launchers.
    public static readonly HashSet<string> DeveloperAndActiveToolShields = new(StringComparer.OrdinalIgnoreCase)
    {
        "devenv", "code", "cursor", "antigravity", "rider64", "idea64", "pycharm64", "clion64", "webstorm64",
        "msbuild", "dotnet", "node", "python", "pythonw", "pwsh", "powershell", "cmd", "windowsterminal", "conhost",
        "git", "robocopy", "aria2c", "qbittorrent", "fdm", "idm", "idman",
        "obs64", "obs32", "steam", "epicgameslauncher", "battlenet", "ea", "riotclientservices",
        "ghostdisplay.app", "ghostdisplay.watchdog", "wallpaper32", "wallpaper64", "ui32",
        "nvcontainer", "nvdisplay.container", "nvidia overlay", "rtss", "msiafterburner",
        "wpnuserservice", "shellexperiencehost", "startmenuexperiencehost", "audiodg",
        "lenovovantage", "vantage", "vantageservice", "lenovo.modern.imcontroller",
        "gamingservices", "lsass", "csrss", "smss", "wininit", "services", "winlogon",
        "dwm", "explorer", "svchost", "sihost", "fontdrvhost", "ctfmon", "taskmgr",
        "notchpixel", "windhawk", "thockly", "cloudflare warp",
        "securityhealthservice", "msmpeng", "searchhost", "runtimebroker", "dllhost", "textinputhost",
        "system", "idle", "registry", "memory compression"
    };

    // Standard desktop/browser/media/office apps eligible for Cryo freeze once minimized/cloaked & idle.
    public static readonly HashSet<string> FreezableAppAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi",
        "spotify", "itunes", "vlc", "mpv",
        "winword", "excel", "powerpnt", "onenote",
        "acrobat", "acrord32", "foxitpdfreader",
        "notion", "obsidian", "figma", "canva",
        "notepad", "notepad++", "mspaint", "calc", "calculatorapp",
        "photos", "microsoft.photos", "snippingtool"
    };

    public static bool IsCryoShieldedProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return true;

        string key = SystemBoostMath.NormalizeName(processName);
        if (SystemBoostMath.IsProtectedProcessName(key))
            return true;
        if (MessagingNotificationApps.Contains(key))
            return true;
        if (DeveloperAndActiveToolShields.Contains(key))
            return true;

        return false;
    }

    public static bool IsFreezableAppName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;
        return FreezableAppAllowlist.Contains(SystemBoostMath.NormalizeName(processName));
    }

    public static bool ShouldFreezeProcess(
        string? processName,
        bool isProtected,
        bool isForegroundTree,
        bool isGameOrExcluded,
        bool hasVisibleUnminimizedWindow,
        bool sameFamilyHasVisibleUnminimizedWindow,
        bool isAudioActive,
        long ioBytesPerSecond,
        bool hasMinimizedWindowInFamily,
        double minimizedIdleSeconds,
        double secondsSinceLastThaw,
        bool manualForce = false,
        bool ownsTopLevelWindow = false)
    {
        if (isProtected || isForegroundTree || isGameOrExcluded)
            return false;

        if (IsCryoShieldedProcess(processName))
            return false;

        if (hasVisibleUnminimizedWindow || sameFamilyHasVisibleUnminimizedWindow)
            return false;

        if (!manualForce && ownsTopLevelWindow)
            return false;

        if (!manualForce && SystemBoostMath.IsMultiProcessFamily(processName))
            return false;

        if (isAudioActive)
            return false;

        if (ioBytesPerSecond >= ActiveIoBytesPerSecondThreshold)
            return false;

        if (!manualForce)
        {
            if (!hasMinimizedWindowInFamily)
                return false;
            if (minimizedIdleSeconds < DefaultIdleSecondsBeforeFreeze)
                return false;
            if (secondsSinceLastThaw < ThawCooldownSeconds)
                return false;
        }

        return true;
    }
}

public readonly record struct CursorProbePoint(int X, int Y, byte B, byte G, byte R, bool IsDark);

public sealed class CursorProbeSignature
{
    public int Width { get; }
    public int Height { get; }
    public int HotSpotX { get; }
    public int HotSpotY { get; }
    public CursorProbePoint[] DarkPoints { get; }
    public CursorProbePoint[] BrightPoints { get; }
    public bool CanProbe => DarkPoints.Length >= 6 && BrightPoints.Length >= 6;

    public CursorProbeSignature(
        int width,
        int height,
        int hotSpotX,
        int hotSpotY,
        CursorProbePoint[] darkPoints,
        CursorProbePoint[] brightPoints)
    {
        Width = width;
        Height = height;
        HotSpotX = hotSpotX;
        HotSpotY = hotSpotY;
        DarkPoints = darkPoints;
        BrightPoints = brightPoints;
    }
}

public static class IddCursorBakeMath
{
    private const int MaxSamplesPerTone = 48;
    private const int ChannelTolerance = 28;

    public static CursorProbeSignature ExtractProbeSignature(
        ReadOnlySpan<byte> premulBgra,
        int width,
        int height,
        int hotSpotX,
        int hotSpotY)
    {
        if (width <= 0 || height <= 0 || premulBgra.Length < width * height * 4)
        {
            return new CursorProbeSignature(
                width,
                height,
                hotSpotX,
                hotSpotY,
                Array.Empty<CursorProbePoint>(),
                Array.Empty<CursorProbePoint>());
        }

        var dark = new List<CursorProbePoint>(64);
        var bright = new List<CursorProbePoint>(64);

        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int idx = rowBase + x * 4;
                byte b = premulBgra[idx];
                byte g = premulBgra[idx + 1];
                byte r = premulBgra[idx + 2];
                byte a = premulBgra[idx + 3];
                if (a < 240)
                    continue;

                int luma = (r * 77 + g * 150 + b * 29) >> 8;
                if (luma < 80)
                    dark.Add(new CursorProbePoint(x, y, b, g, r, IsDark: true));
                else if (luma > 175)
                    bright.Add(new CursorProbePoint(x, y, b, g, r, IsDark: false));
            }
        }

        return new CursorProbeSignature(
            width,
            height,
            hotSpotX,
            hotSpotY,
            SubsamplePoints(dark, MaxSamplesPerTone),
            SubsamplePoints(bright, MaxSamplesPerTone));
    }

    private static CursorProbePoint[] SubsamplePoints(List<CursorProbePoint> source, int maxCount)
    {
        if (source.Count <= maxCount)
            return source.ToArray();

        var result = new CursorProbePoint[maxCount];
        for (int i = 0; i < maxCount; i++)
        {
            int srcIdx = (int)((long)i * source.Count / maxCount);
            result[i] = source[srcIdx];
        }
        return result;
    }

    public static bool EvaluateBakedCursorPatch(
        ReadOnlySpan<byte> patchBgra,
        int patchStride,
        int patchW,
        int patchH,
        CursorProbeSignature? sig)
    {
        if (sig == null || !sig.CanProbe || patchW <= 0 || patchH <= 0 || patchStride < patchW * 4)
            return false;
        if (patchBgra.Length < (patchH - 1) * patchStride + patchW * 4)
            return false;

        ReadOnlySpan<(int Ox, int Oy)> shifts = stackalloc (int, int)[]
        {
            (0, 0), (-1, 0), (1, 0), (0, -1), (0, 1)
        };

        for (int s = 0; s < shifts.Length; s++)
        {
            int ox = shifts[s].Ox;
            int oy = shifts[s].Oy;

            int darkChecked = 0;
            int darkMatched = 0;
            for (int i = 0; i < sig.DarkPoints.Length; i++)
            {
                var p = sig.DarkPoints[i];
                int px = p.X + ox;
                int py = p.Y + oy;
                if ((uint)px >= (uint)patchW || (uint)py >= (uint)patchH)
                    continue;

                darkChecked++;
                int idx = py * patchStride + px * 4;
                if (Math.Abs(patchBgra[idx] - p.B) <= ChannelTolerance &&
                    Math.Abs(patchBgra[idx + 1] - p.G) <= ChannelTolerance &&
                    Math.Abs(patchBgra[idx + 2] - p.R) <= ChannelTolerance)
                {
                    darkMatched++;
                }
            }

            if (darkChecked < 6 || darkMatched * 100 < darkChecked * 80)
                continue;

            int brightChecked = 0;
            int brightMatched = 0;
            for (int i = 0; i < sig.BrightPoints.Length; i++)
            {
                var p = sig.BrightPoints[i];
                int px = p.X + ox;
                int py = p.Y + oy;
                if ((uint)px >= (uint)patchW || (uint)py >= (uint)patchH)
                    continue;

                brightChecked++;
                int idx = py * patchStride + px * 4;
                if (Math.Abs(patchBgra[idx] - p.B) <= ChannelTolerance &&
                    Math.Abs(patchBgra[idx + 1] - p.G) <= ChannelTolerance &&
                    Math.Abs(patchBgra[idx + 2] - p.R) <= ChannelTolerance)
                {
                    brightMatched++;
                }
            }

            if (brightChecked >= 6 && brightMatched * 100 >= brightChecked * 80)
                return true;
        }

        return false;
    }
}
