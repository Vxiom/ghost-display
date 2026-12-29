using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using GhostDisplay.Core.Services;

namespace GhostDisplay.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        TestDpiScaleMath();
        TestDisplayLayoutCalculator();
        TestMultiMirrorLayoutAndSelection();
        TestSourceKeyUncloning();
        TestRefreshRateMath();
        TestSelectBestRefreshRate();
        TestComputeTargetVirtualRefreshHz();
        TestDevModeStructLayout();
        TestRollingLogWriter();
        TestWindowRectMapper();
        TestShellFlyoutMapper();
        TestMouseFenceMath();
        TestMirrorMouseRouterMath();
        TestInteractiveMouseBoundsClamping();
        TestMirrorPacingAndSummary();
        TestParkedTaskbarMath();
        TestParkedWindowMapper();
        TestWindowMoveFilterMath();
        TestVirtualProxyAndPlacementMath();
        TestGlassBridgeAndPortals();
        TestPhysicalTopologyMatching();
        TestCloneProxyAndTopologyOriginFixes();
        TestConfirmOverlayAndParkedOverlaySuppression();
        TestMirrorHardwareReadiness();
        TestTaskbarContinuityMath();
        TestCursorCompositor();
        TestGameDetectionRules();
        TestGpuPreferenceMath();
        TestShortGpuNameFormatting();
        TestVddSettingsXmlUpdater();
        TestShellFlyoutRefreshTargets();
        TestAppSettingsDefaultsAndLogger();
        TestSettingsStoreRoundTrip();
        TestPerformanceComparisonMathAndService();
        TestSystemBoostMathAndKernelInterop();
        TestZeroWarpCursorOverlayAndBridge();
        TestUniversalGlassCursorAndBoostGovernor();
        TestPortalLatchAndWallpaperParser();
        TestNativeCursorProbe();
        TestMirrorRecoveryAndRebindGuards();
        TestMaximizedWindowCrossMonitorMove();
        TestCrossProcessWindowApisNeverBlockOnHungThread();
        TestWpfZeroWarpGlassClickAndHitTransparent();
        TestLivePerfAndPacingRegressions();
        TestIddSharedSlotMathAndScreenshotExemption();
        TestLockPolicyAndWallpaperConfigSyncAndMinWindowRestore();
        TestPcieLinkHealthMath();
        TestHybridCpuTopologyAndCryoRules();

        Console.WriteLine($"Tests completed: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Assert(bool condition, string name)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        else
        {
            _failed++;
            Console.Error.WriteLine($"[FAIL] {name}");
        }
    }

    private static void TestDpiScaleMath()
    {
        Assert(DpiScaleMath.GetPercentFromRelative(-1, -1) == 100, "DPI (-1,-1) -> 100%");
        Assert(DpiScaleMath.GetPercentFromRelative(-1, 0) == 125, "DPI (-1,0) -> 125%");
        Assert(DpiScaleMath.GetPercentFromRelative(0, 1) == 125, "DPI (0,1) -> 125%");
        Assert(DpiScaleMath.ComputeTargetRelativeScale(100, 0, 2) == 0, "DPI target 100 on [0..2] -> 0");
        Assert(DpiScaleMath.ComputeTargetRelativeScale(125, 0, 2) == 1, "DPI target 125 on [0..2] -> 1");
        Assert(DpiScaleMath.ComputeTargetRelativeScale(200, 0, 2) == 2, "DPI target 200 clamped to max 2");
    }

    private static void TestDisplayLayoutCalculator()
    {
        var physicals = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "PANEL", RelativeX = 0, RelativeY = 0, Width = 1920, Height = 1080, IsInternal = true },
            new() { DevicePath = "HDMI", RelativeX = 1920, RelativeY = 0, Width = 1366, Height = 768, IsInternal = false }
        };

        var ghostLayout = DisplayLayoutCalculator.ComputeGhostActiveLayout(physicals, 1920);
        Assert(ghostLayout[0].X == 1920 && ghostLayout[0].Y == 0, "Ghost active shifts Panel to (1920,0)");
        Assert(ghostLayout[1].X == 3840 && ghostLayout[1].Y == 0, "Ghost active shifts HDMI to (3840,0)");

        var shifted = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "PANEL", RelativeX = 1920, RelativeY = 0, Width = 1920, Height = 1080, IsInternal = true },
            new() { DevicePath = "HDMI", RelativeX = 3840, RelativeY = 0, Width = 1366, Height = 768, IsInternal = false }
        };
        var restored = DisplayLayoutCalculator.ComputePhysicalRestoreLayout(shifted, "PANEL");
        Assert(restored[0].X == 0 && restored[0].Y == 0, "Restore puts Panel back at (0,0)");
        Assert(restored[1].X == 1920 && restored[1].Y == 0, "Restore preserves HDMI at (1920,0)");
    }

    private static void TestWindowRectMapper()
    {
        var ghost = new MonitorRect(0, 0, 1920, 1080);
        var panel = new MonitorRect(1920, 0, 1920, 1080);
        var hdmi = new MonitorRect(3840, 0, 1366, 768);
        var physicals = new List<MonitorRect> { panel, hdmi };
        var work = new MonitorRect(1920, 0, 1920, 1032);

        var onGhost = new MonitorRect(200, 150, 800, 600);
        Assert(WindowRectMapper.ShouldRescue(onGhost, ghost, physicals), "Rescue window inside Ghost");
        var mapped = WindowRectMapper.MapToTargetWorkArea(onGhost, ghost, work);
        Assert(mapped == new MonitorRect(2120, 150, 800, 600), "Map preserves relative coords on Display 1");

        var oversized = new MonitorRect(-50, -20, 2400, 1400);
        var mappedOver = WindowRectMapper.MapToTargetWorkArea(oversized, ghost, work);
        Assert(mappedOver == new MonitorRect(1920, 0, 1920, 1032), "Oversized window clamped cleanly to work area");

        var onPanel = new MonitorRect(2100, 100, 900, 700);
        Assert(!WindowRectMapper.ShouldRescue(onPanel, ghost, physicals), "Ignore window on Display 1");

        var onHdmi = new MonitorRect(3900, 50, 600, 500);
        Assert(!WindowRectMapper.ShouldRescue(onHdmi, ghost, physicals), "Ignore window on Display 2");

        var centerPrimary = WindowRectMapper.ComputeCenteredPosition(new MonitorRect(0, 0, 1920, 1032), 860, 640);
        Assert(centerPrimary == (530, 196), "Centers normal window inside primary work area");

        var centerOversized = WindowRectMapper.ComputeCenteredPosition(new MonitorRect(0, 0, 1366, 720), 1600, 900);
        Assert(centerOversized == (0, 0), "Clamps oversized window cleanly to work area origin");

        var centerOffset = WindowRectMapper.ComputeCenteredPosition(new MonitorRect(1920, 0, 1366, 728), 860, 640);
        Assert(centerOffset == (2173, 44), "Centers window inside offset secondary monitor work area");
    }

    private static void TestShellFlyoutMapper()
    {
        var ghost = new MonitorRect(0, 0, 1920, 1080);
        var panel = new MonitorRect(1920, 0, 1920, 1080);

        // Full-screen Win11 CoreWindow Start host
        var fullStart = new MonitorRect(0, 0, 1920, 1080);
        Assert(
            WindowRectMapper.MapShellFlyoutToMonitor(fullStart, ghost, panel) == new MonitorRect(1920, 0, 1920, 1080),
            "Full-screen CoreWindow Start host maps directly onto Display 1");

        // Centered Start card
        var startCard = new MonitorRect(640, 300, 640, 720);
        Assert(
            WindowRectMapper.MapShellFlyoutToMonitor(startCard, ghost, panel) == new MonitorRect(2560, 300, 640, 720),
            "Centered Start card preserves relative offset on Display 1");

        // Right-aligned Quick Settings / Notification Center panel
        var quickSettings = new MonitorRect(1500, 420, 400, 600);
        Assert(
            WindowRectMapper.MapShellFlyoutToMonitor(quickSettings, ghost, panel) == new MonitorRect(3420, 420, 400, 600),
            "Quick Settings panel maps to right edge of Display 1");
    }

    private static void TestGpuPreferenceMath()
    {
        Assert(GpuPreferenceMath.BuildHighPerfValue(null) == "GpuPreference=2;", "Null GPU pref -> GpuPreference=2;");
        Assert(GpuPreferenceMath.BuildHighPerfValue("") == "GpuPreference=2;", "Empty GPU pref -> GpuPreference=2;");
        Assert(
            GpuPreferenceMath.BuildHighPerfValue("SwapEffectUpgradeEnable=0;GpuPreference=1;") == "SwapEffectUpgradeEnable=0;GpuPreference=2;",
            "Preserves SwapEffectUpgradeEnable=0 and upgrades GpuPreference to 2");
        Assert(
            GpuPreferenceMath.BuildHighPerfValue("SpecificAdapter=8086&46A3;GpuPreference=1073741824;SwapEffectUpgradeEnable=0;") == "SwapEffectUpgradeEnable=0;GpuPreference=2;",
            "Replaces SpecificAdapter and upgrades GpuPreference to 2");
        Assert(
            GpuPreferenceMath.BuildHighPerfValue("GpuPreference=1; \u32F6\u7FFC") == "GpuPreference=2;",
            "Strips corrupted non-ASCII trailing garbage");

        // BuildSpecificAdapterHighPerfValue
        Assert(
            GpuPreferenceMath.BuildSpecificAdapterHighPerfValue(null, "10DE&28A1&13B61462") == "SpecificAdapter=10DE&28A1&13B61462;GpuPreference=1073741824;",
            "Null existing -> SpecificAdapter + GpuPreference=1073741824");
        Assert(
            GpuPreferenceMath.BuildSpecificAdapterHighPerfValue("SwapEffectUpgradeEnable=0;GpuPreference=2;", "10DE&28A1&13B61462")
                == "SwapEffectUpgradeEnable=0;SpecificAdapter=10DE&28A1&13B61462;GpuPreference=1073741824;",
            "Preserves SwapEffectUpgradeEnable, replaces GpuPreference with SpecificAdapter variant");
        Assert(
            GpuPreferenceMath.BuildSpecificAdapterHighPerfValue("SpecificAdapter=8086&46A3;GpuPreference=1073741824;", "10DE&28A1&13B61462")
                == "SpecificAdapter=10DE&28A1&13B61462;GpuPreference=1073741824;",
            "Replaces old iGPU SpecificAdapter with RTX adapter token");
        Assert(
            GpuPreferenceMath.BuildSpecificAdapterHighPerfValue(null, null) == "GpuPreference=2;",
            "Null adapter token falls back to BuildHighPerfValue");

        // BuildGlobalHighPerfSettingsValue
        Assert(
            GpuPreferenceMath.BuildGlobalHighPerfSettingsValue(null, "10DE&28A1&13B61462") == "SwapEffectUpgradeEnable=1;HighPerfAdapter=10DE&28A1&13B61462;",
            "Null global settings -> SwapEffectUpgradeEnable=1 + HighPerfAdapter");
        Assert(
            GpuPreferenceMath.BuildGlobalHighPerfSettingsValue("SwapEffectUpgradeEnable=1;HighPerfAdapter=8086&46A3;", "10DE&28A1&13B61462")
                == "SwapEffectUpgradeEnable=1;HighPerfAdapter=10DE&28A1&13B61462;",
            "Replaces stale HighPerfAdapter with RTX adapter token");

        // TryExtractHighPerfAdapterToken
        Assert(
            GpuPreferenceMath.TryExtractHighPerfAdapterToken("SwapEffectUpgradeEnable=1;HighPerfAdapter=10DE&28A1&13B61462;") == "10DE&28A1&13B61462",
            "Extracts HighPerfAdapter token from DirectXUserGlobalSettings");
        Assert(
            GpuPreferenceMath.TryExtractHighPerfAdapterToken("SwapEffectUpgradeEnable=1;") == null,
            "Returns null when HighPerfAdapter is absent");
        Assert(
            GpuPreferenceMath.TryExtractHighPerfAdapterToken(null) == null,
            "Returns null for null input");
    }

    private static void TestMouseFenceMath()
    {
        var ghost = new MonitorRect(0, 0, 1920, 1080);
        var panel = new MonitorRect(1920, 0, 1920, 1080);
        var hdmi = new MonitorRect(3840, 0, 1366, 768);
        var physicals = new List<MonitorRect> { panel, hdmi };

        var c1 = MouseFenceMath.ClampToPhysical(1890, 500, ghost, physicals);
        Assert(c1.Clamped && c1.X == 1921 && c1.Y == 500, "Mouse clamped from Ghost edge to Display 1 left edge");

        var c2 = MouseFenceMath.ClampToPhysical(2500, 400, ghost, physicals);
        Assert(!c2.Clamped && c2.X == 2500 && c2.Y == 400, "Mouse on Display 1 stays untouched");

        var c3 = MouseFenceMath.ClampToPhysical(4200, 300, ghost, physicals);
        Assert(!c3.Clamped && c3.X == 4200 && c3.Y == 300, "Mouse on Display 2 stays untouched");
    }

    private static void TestRefreshRateMath()
    {
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(34206000, 237536) == 144u, "Exact 144Hz panel rational rounds to 144");
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(8550000, 143001) == 60u, "Exact 59.8Hz rational rounds to 60");
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(0, 0) == 60u, "Zero rational defaults to 60");
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(48000, 1000) == 48u, "48Hz rational stays 48Hz");
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(75000, 1000) == 75u, "75Hz rational stays 75Hz");
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(165000, 1000) == 165u, "165Hz rational stays 165Hz");
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(240000, 1000) == 240u, "240Hz rational stays 240Hz");
        Assert(DisplayLayoutCalculator.ComputeRoundedRefreshHz(360000, 1000) == 360u, "360Hz rational stays 360Hz");
    }

    private static void TestMultiMirrorLayoutAndSelection()
    {
        // 1. Standard 1080p@144 panel + 768p@60 iGPU extended monitor
        var dualIgpu = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "PANEL", RelativeX = 0, RelativeY = 0, Width = 1920, Height = 1080, RefreshNum = 144, RefreshDen = 1, IsInternal = true, DpiPercent = 100, IsDrivenByDgpu = false },
            new() { DevicePath = "HDMI", RelativeX = 1920, RelativeY = 0, Width = 1366, Height = 768, RefreshNum = 60, RefreshDen = 1, IsInternal = false, DpiPercent = 100, IsDrivenByDgpu = false }
        };

        var selectedAll = DisplayLayoutCalculator.SelectMonitorsToMirror(dualIgpu, mirrorAllIgpu: true);
        Assert(selectedAll.Count == 2 && selectedAll[0].DevicePath == "PANEL" && selectedAll[1].DevicePath == "HDMI", "Selects both iGPU displays primary-first");

        var selectedOne = DisplayLayoutCalculator.SelectMonitorsToMirror(dualIgpu, mirrorAllIgpu: false);
        Assert(selectedOne.Count == 1 && selectedOne[0].DevicePath == "PANEL", "Selects primary-only when MirrorAll is false");

        var dualPlan = DisplayLayoutCalculator.ComputeMultiMirrorLayout(dualIgpu, selectedAll.Select(x => x.DevicePath).ToList());
        Assert(
            dualPlan.MirrorSlots.Count == 2 &&
            dualPlan.MirrorSlots[0].VddX == 0 && dualPlan.MirrorSlots[0].VddY == 0 && dualPlan.MirrorSlots[0].RefreshHz == 144 &&
            dualPlan.MirrorSlots[1].VddX == 1920 && dualPlan.MirrorSlots[1].VddY == 0 && dualPlan.MirrorSlots[1].RefreshHz == 60 &&
            dualPlan.MirrorSlots[0].ParkedPhysicalX == 3286 && dualPlan.MirrorSlots[1].ParkedPhysicalX == 5206,
            "Dual mirror parks physical monitors contiguously past V2 (3286, 5206)");

        // 2. External monitor on the LEFT (-2560, -180) + restore round-trip back to (-2560, -180)
        var leftLayout = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "PANEL", RelativeX = 0, RelativeY = 0, Width = 1920, Height = 1080, RefreshNum = 144, RefreshDen = 1, IsInternal = true, IsDrivenByDgpu = false },
            new() { DevicePath = "LEFT_EXT", RelativeX = -2560, RelativeY = -180, Width = 2560, Height = 1440, RefreshNum = 165, RefreshDen = 1, IsInternal = false, IsDrivenByDgpu = false }
        };
        var leftPlan = DisplayLayoutCalculator.ComputeMultiMirrorLayout(leftLayout, new[] { "PANEL", "LEFT_EXT" });
        Assert(
            leftPlan.MirrorSlots[0].VddX == 0 && leftPlan.MirrorSlots[0].VddY == 0 &&
            leftPlan.MirrorSlots[1].VddX == -2560 && leftPlan.MirrorSlots[1].VddY == -180 &&
            leftPlan.MirrorSlots[0].ParkedPhysicalX == 1920 && leftPlan.MirrorSlots[1].ParkedPhysicalX == 3840,
            "Left-extended monitor keeps (-2560,-180) virtual coords while parking right of 1920");

        var leftRestored = DisplayLayoutCalculator.ComputePhysicalRestoreLayout(leftLayout, "PANEL");
        Assert(
            leftRestored[0].X == 0 && leftRestored[0].Y == 0 &&
            leftRestored[1].X == -2560 && leftRestored[1].Y == -180,
            "Restore round-trip puts left-extended monitor back at (-2560,-180)");

        // 3. External monitor stacked on TOP (0, -1080)
        var topLayout = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "PANEL", RelativeX = 0, RelativeY = 0, Width = 1920, Height = 1080, IsInternal = true },
            new() { DevicePath = "TOP_EXT", RelativeX = 0, RelativeY = -1080, Width = 1920, Height = 1080, IsInternal = false }
        };
        var topPlan = DisplayLayoutCalculator.ComputeMultiMirrorLayout(topLayout, new[] { "PANEL", "TOP_EXT" });
        Assert(
            topPlan.MirrorSlots[1].VddX == 0 && topPlan.MirrorSlots[1].VddY == -1080 &&
            topPlan.MirrorSlots[0].ParkedPhysicalX == 1920 && topPlan.MirrorSlots[1].ParkedPhysicalX == 3840,
            "Top-stacked monitor preserves (0,-1080) and parks side-by-side at 1920+");

        // 4. Mixed iGPU + dGPU monitor leaves dGPU-native monitor unmirrored
        var mixedGpus = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "IGPU_PANEL", RelativeX = 0, RelativeY = 0, Width = 1920, Height = 1080, IsInternal = true, IsDrivenByDgpu = false },
            new() { DevicePath = "DGPU_EXT", RelativeX = 1920, RelativeY = 0, Width = 2560, Height = 1440, IsInternal = false, IsDrivenByDgpu = true }
        };
        var mixedSelected = DisplayLayoutCalculator.SelectMonitorsToMirror(mixedGpus, mirrorAllIgpu: true);
        Assert(mixedSelected.Count == 1 && mixedSelected[0].DevicePath == "IGPU_PANEL", "Skips dGPU-native monitor when MirrorAll is enabled");

        var mixedPlan = DisplayLayoutCalculator.ComputeMultiMirrorLayout(mixedGpus, mixedSelected.Select(x => x.DevicePath).ToList());
        Assert(
            mixedPlan.MirrorSlots.Count == 1 && mixedPlan.MirrorSlots[0].ParkedPhysicalX == 4480 &&
            mixedPlan.NativePhysicals.Count == 1 && mixedPlan.NativePhysicals[0].PhysicalDevicePath == "DGPU_EXT" &&
            mixedPlan.NativePhysicals[0].X == 1920 && mixedPlan.NativePhysicals[0].Y == 0,
            "Leaves native dGPU external display at (1920,0) and parks iGPU panel past 4480");

        // 5. Single ultrawide 3440x1440@165Hz
        var ultrawide = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "UW", RelativeX = 0, RelativeY = 0, Width = 3440, Height = 1440, RefreshNum = 165, RefreshDen = 1 }
        };
        var uwPlan = DisplayLayoutCalculator.ComputeMultiMirrorLayout(ultrawide, new[] { "UW" });
        Assert(
            uwPlan.MirrorSlots.Count == 1 && uwPlan.MirrorSlots[0].Width == 3440 && uwPlan.MirrorSlots[0].Height == 1440 &&
            uwPlan.MirrorSlots[0].RefreshHz == 165 && uwPlan.MirrorSlots[0].ParkedPhysicalX == 3440,
            "Ultrawide 3440x1440@165Hz configures virtual and parked layout dynamically");

        // 6. Unified virtual refresh rate + dynamic mixed-Hz mode provisioning
        Assert(DisplayLayoutCalculator.ComputeUnifiedVirtualRefreshHz(Array.Empty<uint>()) == 60u, "Unified Hz defaults to 60 for empty input");
        Assert(DisplayLayoutCalculator.ComputeUnifiedVirtualRefreshHz(new uint[] { 144 }) == 144u, "Unified Hz keeps single 144Hz");
        Assert(DisplayLayoutCalculator.ComputeUnifiedVirtualRefreshHz(new uint[] { 144, 60 }) == 144u, "Unified Hz picks 144Hz for 144+60 dual mirror");
        Assert(DisplayLayoutCalculator.ComputeUnifiedVirtualRefreshHz(new uint[] { 60, 240, 75 }) == 240u, "Unified Hz picks 240Hz for 60+240+75 setup");
        Assert(DisplayLayoutCalculator.ComputeUnifiedVirtualRefreshHz(dualPlan.MirrorSlots) == 144u, "Unified Hz computes 144Hz from dual MirrorSlotPlan");

        var reqModes = VddDriverService.BuildRequiredModes(dualIgpu);
        Assert(
            reqModes.Any(m => m.Width == 1920 && m.Height == 1080 && m.RefreshHz == 144) &&
            reqModes.Any(m => m.Width == 1366 && m.Height == 768 && m.RefreshHz == 60) &&
            reqModes.Any(m => m.Width == 1366 && m.Height == 768 && m.RefreshHz == 144),
            "BuildRequiredModes provisions both native 60Hz and unified 144Hz for secondary display");
    }

    private static void TestSourceKeyUncloning()
    {
        var availableForTarget = new[]
        {
            new DisplayLayoutCalculator.SourceKey(75910, 0, 0),
            new DisplayLayoutCalculator.SourceKey(75910, 0, 1)
        };

        // 1. Two cloned monitors both reporting SourceId=0 un-clone onto SourceId=0 and SourceId=1 via baseline
        var usedCloned = new HashSet<DisplayLayoutCalculator.SourceKey>();
        var first = DisplayLayoutCalculator.ResolveDistinctSourceKey(
            new DisplayLayoutCalculator.SourceKey(75910, 0, 0),
            new DisplayLayoutCalculator.SourceKey(75910, 0, 0),
            availableForTarget,
            usedCloned);
        var second = DisplayLayoutCalculator.ResolveDistinctSourceKey(
            new DisplayLayoutCalculator.SourceKey(75910, 0, 0),
            new DisplayLayoutCalculator.SourceKey(75910, 0, 1),
            availableForTarget,
            usedCloned);
        Assert(
            first.Chosen.SourceId == 0 && !first.Reassigned &&
            second.Chosen.SourceId == 1 && second.Reassigned &&
            usedCloned.Count == 2,
            "Cloned physical monitors un-clone to distinct SourceId 0 and SourceId 1");

        // 2. Already extended monitors (SourceId=0 and SourceId=1) stay untouched
        var usedExtended = new HashSet<DisplayLayoutCalculator.SourceKey>();
        var ext1 = DisplayLayoutCalculator.ResolveDistinctSourceKey(
            new DisplayLayoutCalculator.SourceKey(75910, 0, 0), null, availableForTarget, usedExtended);
        var ext2 = DisplayLayoutCalculator.ResolveDistinctSourceKey(
            new DisplayLayoutCalculator.SourceKey(75910, 0, 1), null, availableForTarget, usedExtended);
        Assert(
            ext1.Chosen.SourceId == 0 && !ext1.Reassigned &&
            ext2.Chosen.SourceId == 1 && !ext2.Reassigned,
            "Already extended monitors keep distinct SourceIds untouched");

        // 3. Cloned monitor without preferred baseline still selects lowest unused SourceId from candidates
        var usedNoPref = new HashSet<DisplayLayoutCalculator.SourceKey>
        {
            new DisplayLayoutCalculator.SourceKey(75910, 0, 0)
        };
        var fallback = DisplayLayoutCalculator.ResolveDistinctSourceKey(
            new DisplayLayoutCalculator.SourceKey(75910, 0, 0),
            preferredBaseline: null,
            availableForTarget,
            usedNoPref);
        Assert(fallback.Chosen.SourceId == 1 && fallback.Reassigned,
            "Cloned monitor without baseline selects lowest unused candidate SourceId");
    }

    private static void TestInteractiveMouseBoundsClamping()
    {
        var v1 = new MonitorRect(0, 0, 1920, 1080);
        var v2 = new MonitorRect(1920, 0, 1366, 768);
        var interactive = new List<MonitorRect> { v1, v2 };

        var onV1 = MirrorMouseRouterMath.ClampToInteractiveBounds(960, 540, interactive);
        Assert(!onV1.ConsumeAndWarp && onV1.NextX == 960 && onV1.NextY == 540, "Mouse inside V1 stays untouched");

        var onV2 = MirrorMouseRouterMath.ClampToInteractiveBounds(2500, 400, interactive);
        Assert(!onV2.ConsumeAndWarp && onV2.NextX == 2500 && onV2.NextY == 400, "Mouse inside V2 moves seamlessly");

        var parkedOvershoot = MirrorMouseRouterMath.ClampToInteractiveBounds(3350, 400, interactive);
        Assert(parkedOvershoot.ConsumeAndWarp && parkedOvershoot.NextX == 3285 && parkedOvershoot.NextY == 400,
            "Overshoot into parked region clamps back to V2 right edge (3285)");

        var stepMismatch = MirrorMouseRouterMath.ClampToInteractiveBounds(2200, 900, interactive);
        Assert(stepMismatch.ConsumeAndWarp && stepMismatch.NextX == 2200 && stepMismatch.NextY == 767,
            "Vertical mismatch below shorter extended screen clamps cleanly to Y=767");
    }

    private static void TestShortGpuNameFormatting()
    {
        Assert(DxgiService.FormatShortGpuName("NVIDIA GeForce RTX 4050 Laptop GPU") == "RTX 4050 Laptop", "Formats NVIDIA GPU name concisely");
        Assert(DxgiService.FormatShortGpuName("AMD Radeon(TM) RX 7700S") == "Radeon RX 7700S", "Formats AMD GPU name concisely");
        Assert(DxgiService.FormatShortGpuName("Intel(R) UHD Graphics") == "Intel UHD Graphics", "Formats Intel GPU name concisely");
    }

    private static void TestMirrorMouseRouterMath()
    {
        var ghost = new MonitorRect(0, 0, 1920, 1080);
        var panel = new MonitorRect(1920, 0, 1920, 1080);
        var ext = new List<MonitorRect> { new(3840, 0, 1366, 768) };

        var insideGhost = MirrorMouseRouterMath.RoutePointer(500, 400, ghost, panel, ext, false, 1000, 0);
        Assert(!insideGhost.ConsumeAndWarp && !insideGhost.NowOnExternal, "Pointer inside Ghost untouched");

        var insideExt = MirrorMouseRouterMath.RoutePointer(4200, 300, ghost, panel, ext, true, 1000, 0);
        Assert(!insideExt.ConsumeAndWarp && insideExt.NowOnExternal, "Pointer inside External untouched");

        var toExt = MirrorMouseRouterMath.RoutePointer(1925, 300, ghost, panel, ext, false, 1000, 0);
        Assert(toExt.ConsumeAndWarp && toExt.NextX == 3864 && toExt.NowOnExternal && toExt.UpdateWarpTime, "Ghost -> External warps cleanly with 24px inset");

        var cooldownDrop = MirrorMouseRouterMath.RoutePointer(3835, 300, ghost, panel, ext, true, 1050, 1000);
        Assert(cooldownDrop.ConsumeAndWarp && !cooldownDrop.UpdateWarpTime, "180ms cooldown suppresses bounce");

        var backToGhost = MirrorMouseRouterMath.RoutePointer(3835, 300, ghost, panel, ext, true, 1300, 1000);
        Assert(backToGhost.ConsumeAndWarp && backToGhost.NextX == 1896 && !backToGhost.NowOnExternal && backToGhost.UpdateWarpTime, "External -> Ghost returns cleanly with 24px inset");
    }

    private static void TestMirrorPacingAndSummary()
    {
        Assert(MirrorPacingMath.ShouldPresentFrame(false, false, false, false, 0, 144), "Always presents initial frame");
        Assert(MirrorPacingMath.ShouldPresentFrame(true, true, false, false, 0.5, 144), "Always presents immediately when desktop frame changed");
        Assert(!MirrorPacingMath.ShouldPresentFrame(true, false, true, true, 2.0, 144), "144Hz throttles mouse-only present at 2ms");
        Assert(MirrorPacingMath.ShouldPresentFrame(true, false, true, true, 6.5, 144), "144Hz allows mouse-only present at 6.5ms");
        Assert(!MirrorPacingMath.ShouldPresentFrame(true, false, true, true, 10.0, 60), "60Hz throttles mouse-only present at 10ms");
        Assert(MirrorPacingMath.ShouldPresentFrame(true, false, true, true, 16.0, 60), "60Hz allows mouse-only present at 16ms");
        Assert(!MirrorPacingMath.ShouldPresentFrame(true, false, false, true, 100.0, 144), "Skips idle non-mouse no-op frames");
        Assert(MirrorPacingMath.ShouldPresentFrame(true, true, false, false, 0.5, 144, paceDesktopFrames: false), "Unpaced desktop frame presents immediately at 0.5ms");
        Assert(MirrorPacingMath.ShouldPresentFrame(false, true, false, false, 0.0, 60, paceDesktopFrames: true), "Paced mode always presents initial desktop frame at 0ms");
        Assert(!MirrorPacingMath.ShouldPresentFrame(true, true, false, false, 5.0, 60, paceDesktopFrames: true), "Paced 144->60Hz mode throttles desktop frame at 5ms");
        Assert(MirrorPacingMath.ShouldPresentFrame(true, true, false, false, 15.5, 60, paceDesktopFrames: true), "Paced 144->60Hz mode allows desktop frame at 15.5ms");

        Assert(MirrorDisplayService.FormatFpsSummary(new[] { 0 }) == "Idle", "Single idle channel shows Idle");
        Assert(MirrorDisplayService.FormatFpsSummary(new[] { 0, 0 }) == "Idle", "All-idle channels show Idle");
        Assert(MirrorDisplayService.FormatFpsSummary(new[] { 142 }) == "142 FPS", "Active channel shows FPS");
        Assert(MirrorDisplayService.FormatFpsSummary(new[] { 142, 0 }) == "142 FPS / Idle", "Mixed active + idle channel formatted cleanly");
        Assert(MirrorDisplayService.FormatFpsSummary(new[] { 142, 60 }) == "142 FPS / 60 FPS", "Multi active channels formatted cleanly");

        Assert(
            !MirrorPacingMath.ShouldPaceDesktopFrames(144, 144, allowTearing: true) &&
            MirrorPacingMath.ShouldPaceDesktopFrames(60, 60, allowTearing: false) &&
            MirrorPacingMath.ShouldPaceDesktopFrames(144, 60, allowTearing: true) &&
            MirrorPacingMath.ShouldPaceDesktopFrames(60, 60, allowTearing: true),
            "ShouldPaceDesktopFrames paces tear-free, <90Hz, and mismatched channels while keeping 90Hz+ tear-enabled matched channels unthrottled");

        Assert(
            MirrorPacingMath.ComputeAcquireTimeoutMs(false, 0, 144, false) == 16u &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(true, 0, 144, false) == 1u &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(true, 12.5, 60, true) == 3u &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(true, 14.8, 60, true) == 0u &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(true, 16.0, 60, true) == 0u,
            "ComputeAcquireTimeoutMs uses exact remaining milliseconds to lock 60Hz pacing without 15.6ms oversleep");

        Assert(
            MirrorCopyMath.ShouldUseDirtyRectCopy(true, true, 0, 2, 120_000, 1920, 1080) &&
            !MirrorCopyMath.ShouldUseDirtyRectCopy(false, true, 0, 2, 120_000, 1920, 1080) &&
            !MirrorCopyMath.ShouldUseDirtyRectCopy(true, false, 0, 2, 120_000, 1920, 1080) &&
            !MirrorCopyMath.ShouldUseDirtyRectCopy(true, true, 1, 2, 120_000, 1920, 1080) &&
            !MirrorCopyMath.ShouldUseDirtyRectCopy(true, true, 0, 33, 120_000, 1920, 1080) &&
            !MirrorCopyMath.ShouldUseDirtyRectCopy(true, true, 0, 2, 1_000_000, 1920, 1080),
            "MirrorCopyMath.ShouldUseDirtyRectCopy selects dirty-rect path strictly for valid, static-move, sparse updates under 45% area");

        Assert(
            MirrorCopyMath.ClampDirtyRect(-10, -5, 1950, 120, 1920, 1080, out int cl1, out int ct1, out int cr1, out int cb1) &&
            cl1 == 0 && ct1 == 0 && cr1 == 1920 && cb1 == 120 &&
            !MirrorCopyMath.ClampDirtyRect(2000, 0, 2100, 100, 1920, 1080, out _, out _, out _, out _),
            "MirrorCopyMath.ClampDirtyRect clamps partially outside rects and rejects completely offscreen rects");

        Assert(
            MirrorPacingMath.ShouldUseTearingPresent(144) &&
            MirrorPacingMath.ShouldUseTearingPresent(120) &&
            MirrorPacingMath.ShouldUseTearingPresent(90) &&
            !MirrorPacingMath.ShouldUseTearingPresent(75) &&
            !MirrorPacingMath.ShouldUseTearingPresent(60) &&
            !MirrorPacingMath.ShouldUseTearingPresent(48) &&
            !MirrorPacingMath.ShouldUseTearingPresent(30) &&
            !MirrorPacingMath.ShouldUseTearingPresent(0),
            "ShouldUseTearingPresent enables AllowTearing only for >=90Hz displays while <90Hz (including 60Hz) uses triple-buffered tear-free VBlank-synced mailbox present");

        Assert(
            MirrorPacingMath.ComputePresentSyncInterval(allowTearing: true) == 0u &&
            MirrorPacingMath.ComputePresentSyncInterval(allowTearing: false) == 1u,
            "ComputePresentSyncInterval uses SyncInterval=0 for tearing (>=90Hz) and hardware VSync SyncInterval=1 for tear-free (<90Hz) DirectFlip");

        // Triple-buffering for tear-free channels prevents Present(0) VBlank stalls.
        Assert(MirrorPacingMath.ComputeMirrorSwapChainBufferCount(allowTearing: true) == 2u,
            "Tearing channel uses 2 swapchain buffers (flip-immediate)");
        Assert(MirrorPacingMath.ComputeMirrorSwapChainBufferCount(allowTearing: false) == 3u,
            "Tear-free channel uses 3 swapchain buffers to avoid Present(0) VBlank stall at 60Hz");

        // Max frame latency matches buffer count so the present queue never blocks.
        Assert(MirrorPacingMath.ComputeMaxFrameLatency(allowTearing: true) == 1u,
            "Tearing channel: MaxFrameLatency=1 (immediate flip)");
        Assert(MirrorPacingMath.ComputeMaxFrameLatency(allowTearing: false) == 2u,
            "Tear-free channel: MaxFrameLatency=2 matches triple-buffer depth");

        var mixedEngines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["3D"] = 2.5,
            ["VideoDecode"] = 18.4,
            ["Copy"] = 3.1
        };
        var clippedEngines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["3D"] = 114.6,
            ["Copy"] = 12.0
        };
        Assert(
            GpuTelemetryMath.ComputeTaskManagerUtilization(mixedEngines) == 18.4 &&
            GpuTelemetryMath.ComputeTaskManagerUtilization(clippedEngines) == 100.0 &&
            GpuTelemetryMath.ComputeTaskManagerUtilization(new Dictionary<string, double>()) == 0.0,
            "GpuTelemetryMath.ComputeTaskManagerUtilization computes max engine sum matching Task Manager");
    }

    private static void TestParkedTaskbarMath()
    {
        var parked = new List<MonitorRect>
        {
            new(3286, 0, 1920, 1080),
            new(5206, 0, 1366, 768)
        };
        Assert(
            ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(3286, 1032, 1920, 48), parked) &&
            ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(5206, 720, 1366, 48), parked),
            "ParkedTaskbarMath matches secondary taskbars on parked physical displays");
        Assert(
            !ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(0, 1032, 1920, 48), parked) &&
            !ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(1920, 720, 1366, 48), parked) &&
            !ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(1920, 720, 1374, 48), parked),
            "ParkedTaskbarMath leaves interactive virtual taskbars (even with 8px border overhang) untouched");

        var interactive = new List<MonitorRect>
        {
            new(0, 0, 1920, 1080),
            new(1920, 0, 1366, 768)
        };
        Assert(
            ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(5206, 748, 1366, 48), parked) &&
            ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(5206, 766, 1366, 48), parked) &&
            ParkedTaskbarMath.IsInsideAnyParkedMonitor(new MonitorRect(5206, -46, 1366, 48), parked) &&
            !ParkedTaskbarMath.ShouldRestoreRelocatedTray(new MonitorRect(5206, 748, 1366, 48), parked, interactive) &&
            !ParkedTaskbarMath.ShouldRestoreRelocatedTray(new MonitorRect(5206, 768, 1366, 48), parked, interactive) &&
            ParkedTaskbarMath.ShouldRestoreRelocatedTray(new MonitorRect(1920, 720, 1366, 48), parked, interactive) &&
            ParkedTaskbarMath.ShouldRestoreRelocatedTray(new MonitorRect(1920, 748, 1366, 48), parked, interactive),
            "ParkedTaskbarMath catches auto-hidden peeking parked taskbars and only restores trays relocated onto interactive monitors");
    }

    private static void TestCursorCompositor()
    {
        // Color: B=100, G=200, R=50, A=128 -> premultiplied ~50,100,25,128
        byte[] colorSrc = { 100, 200, 50, 128 };
        byte[] colorDst = CursorCompositor.ConvertColor(1, 1, 4, colorSrc);
        Assert(colorDst[3] == 128 && colorDst[0] == 50 && colorDst[1] == 100, "Color cursor premultiplies alpha");

        // MaskedColor: 2 pixels (opaque RGB with mask=0, transparent with mask=255 & RGB=0)
        byte[] maskedSrc = { 10, 20, 30, 0, 0, 0, 0, 255 };
        byte[] maskedDst = CursorCompositor.ConvertMaskedColor(2, 1, 8, maskedSrc);
        Assert(maskedDst[3] == 255 && maskedDst[0] == 10 && maskedDst[7] == 0, "MaskedColor handles opaque mask=0 and transparent mask=255");

        // Monochrome 2x1: top AND row = 0b1000_0000 (pixel0=transparent, pixel1=black if XOR=0)
        // bottom XOR row = 0b0000_0000 -> pixel0 transparent (A=0), pixel1 black (A=255, B=0)
        byte[] monoSrc = { 0x80, 0x00 };
        byte[] monoDst = CursorCompositor.ConvertMonochrome(2, 1, 1, monoSrc);
        Assert(monoDst[3] == 0 && monoDst[7] == 255 && monoDst[4] == 0, "Monochrome decodes AND/XOR planes");
    }

    private static void TestGameDetectionRules()
    {
        var mon = new MonitorRect(1920, 0, 1920, 1080);
        var full = new MonitorRect(1920, 0, 1920, 1080);
        var custom = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cs2" };

        Assert(GameDetectionRules.IsFullscreenGame("cs2", null, full, mon, false, custom), "Detect listed fullscreen game");
        Assert(!GameDetectionRules.IsFullscreenGame("firefox", null, full, mon, true, custom), "Never pause for fullscreen browser");
        Assert(!GameDetectionRules.IsFullscreenGame("WindowsTerminal", null, full, mon, false, custom), "Never pause for Windows Terminal");
        Assert(GameDetectionRules.IsFullscreenGame("Hades", @"C:\Program Files (x86)\Steam\steamapps\common\Hades\Hades.exe", full, mon, false, custom), "Detect Steam game path");
        Assert(!GameDetectionRules.IsFullscreenGame("cs2", null, new MonitorRect(1950, 50, 1280, 720), mon, false, custom), "Windowed game does not trigger fullscreen pause");
    }

    private static void TestVddSettingsXmlUpdater()
    {
        const string sampleXml = """
            <?xml version='1.0' encoding='utf-8'?>
            <vdd_settings>
                <monitors>
                    <count>0</count>
                </monitors>
                <gpu>
                    <friendlyname>default</friendlyname>
                </gpu>
                <!-- keep comment -->
                <global>
                    <g_refresh_rate>60</g_refresh_rate>
                </global>
                <resolutions>
                    <resolution><width>800</width><height>600</height><refresh_rate>30</refresh_rate></resolution>
                </resolutions>
            </vdd_settings>
            """;

        string updated = VddDriverService.UpdateSettingsXml(sampleXml, "NVIDIA GeForce RTX 4050 Laptop GPU");
        Assert(updated.Contains("<friendlyname>NVIDIA GeForce RTX 4050 Laptop GPU</friendlyname>"), "XML friendlyname updated");
        Assert(updated.Contains("<count>1</count>"), "XML count normalized from 0 to 1");
        Assert(updated.Contains("<!-- keep comment -->"), "XML preserves existing comments");
        Assert(updated.Contains("<width>1920</width>") && updated.Contains("<g_refresh_rate>144</g_refresh_rate>"), "XML ensures 1920x1080 and 144Hz");

        var dynamicModes = new List<VddModeRequirement>
        {
            new(1366, 768, 60),
            new(2560, 1600, 165),
            new(1920, 1080, 360)
        };
        string multiUpdated = VddDriverService.UpdateSettingsXml(sampleXml, "AMD Radeon RX 7700S", minMonitorCount: 2, dynamicModes);
        Assert(multiUpdated.Contains("<friendlyname>AMD Radeon RX 7700S</friendlyname>"), "Multi XML updates non-NVIDIA GPU friendlyname");
        Assert(multiUpdated.Contains("<count>2</count>"), "Multi XML sets monitor count to 2");
        Assert(
            multiUpdated.Contains("<width>1366</width>") &&
            multiUpdated.Contains("<width>2560</width>") &&
            multiUpdated.Contains("<height>1600</height>") &&
            multiUpdated.Contains("<g_refresh_rate>165</g_refresh_rate>") &&
            multiUpdated.Contains("<g_refresh_rate>360</g_refresh_rate>"),
            "Multi XML provisions arbitrary resolutions and refresh rates");

        const string sampleWith30 = """
            <?xml version='1.0' encoding='utf-8'?>
            <vdd_settings>
                <monitors><count>1</count></monitors>
                <gpu><friendlyname>NVIDIA GeForce RTX 4050 Laptop GPU</friendlyname></gpu>
                <global><g_refresh_rate>60</g_refresh_rate></global>
                <resolutions>
                    <resolution><width>800</width><height>600</height><refresh_rate>30</refresh_rate></resolution>
                    <resolution><width>1920</width><height>1080</height><refresh_rate>30</refresh_rate></resolution>
                </resolutions>
            </vdd_settings>
            """;
        string upgradedXml = VddDriverService.UpdateSettingsXml(
            sampleWith30,
            "NVIDIA GeForce RTX 4050 Laptop GPU",
            minMonitorCount: 2,
            new List<VddModeRequirement> { new(1920, 1080, 144) });
        Assert(
            upgradedXml.Contains("<width>1920</width><height>1080</height><refresh_rate>144</refresh_rate>") &&
            upgradedXml.Contains("<width>800</width><height>600</height><refresh_rate>30</refresh_rate>"),
            "Upgrades existing 1920x1080 <=30Hz entry to 144Hz without touching unrelated modes");

        string shrunkXml = VddDriverService.UpdateSettingsXml(
            multiUpdated,
            "AMD Radeon RX 7700S",
            minMonitorCount: 1,
            requiredModes: null,
            forceExactCount: true);
        Assert(shrunkXml.Contains("<count>1</count>"), "forceExactCount shrinks <count>2</count> back to <count>1</count>");

        var sharedOneAdapter = new DriverStatus
        {
            DriverInstalled = true,
            ConfiguredForDgpu = true,
            HasAllRequiredModes = true,
            RequiredMonitorCount = 2,
            ConfiguredMonitorCount = 2,
            VddAdapterInstanceCount = 1,
            AvailableVddCount = 2
        };
        Assert(sharedOneAdapter.NeedsAdapterSplit && !sharedOneAdapter.NeedsConfigUpdate,
            "Detects NeedsAdapterSplit when 2 screens share 1 MTT adapter");

        var splitReady = new DriverStatus
        {
            DriverInstalled = true,
            ConfiguredForDgpu = true,
            HasAllRequiredModes = true,
            RequiredMonitorCount = 2,
            ConfiguredMonitorCount = 1,
            VddAdapterInstanceCount = 2,
            AvailableVddCount = 2
        };
        Assert(!splitReady.NeedsAdapterSplit && !splitReady.NeedsConfigUpdate,
            "Isolated 2-adapter layout with <count>1</count> needs neither split nor config update");

        var splitNeedsShrink = splitReady with { ConfiguredMonitorCount = 2 };
        Assert(splitNeedsShrink.NeedsConfigUpdate,
            "Isolated 2-adapter layout with <count>2</count> flags NeedsConfigUpdate to shrink back to 1");
    }

    private static void TestSelectBestRefreshRate()
    {
        Assert(DisplayLayoutCalculator.SelectBestRefreshRate(new uint[] { 30, 60, 120, 144 }, 144) == 144u, "SelectBestRefreshRate matches exact 144Hz");
        Assert(DisplayLayoutCalculator.SelectBestRefreshRate(new uint[] { 30, 60, 120 }, 40) == 60u, "SelectBestRefreshRate avoids <=30Hz when >=50Hz exists");
        Assert(DisplayLayoutCalculator.SelectBestRefreshRate(new uint[] { 60, 120, 144, 240 }, 165) == 144u, "SelectBestRefreshRate picks closest mode to 165Hz");
        Assert(DisplayLayoutCalculator.SelectBestRefreshRate(new uint[] { 60, 120 }, 90) == 120u, "SelectBestRefreshRate breaks equidistant ties toward higher Hz");
        Assert(DisplayLayoutCalculator.SelectBestRefreshRate(Array.Empty<uint>(), 144) == 144u &&
               DisplayLayoutCalculator.SelectBestRefreshRate(Array.Empty<uint>(), 0) == 60u,
            "SelectBestRefreshRate handles empty mode lists cleanly");
    }

    private static void TestComputeTargetVirtualRefreshHz()
    {
        Assert(
            DisplayLayoutCalculator.ComputeTargetVirtualRefreshHz(144, 144, isolatedVddAdapters: true) == 144u &&
            DisplayLayoutCalculator.ComputeTargetVirtualRefreshHz(60, 144, isolatedVddAdapters: true) == 60u,
            "Isolated multi-adapter VDD picks per-slot native Hz (144Hz / 60Hz)");
        Assert(
            DisplayLayoutCalculator.ComputeTargetVirtualRefreshHz(60, 144, isolatedVddAdapters: false) == 144u,
            "Shared single-adapter VDD picks unified Hz (144Hz)");
        Assert(
            DisplayLayoutCalculator.ComputeTargetVirtualRefreshHz(0, 0, isolatedVddAdapters: true) == 60u &&
            DisplayLayoutCalculator.ComputeTargetVirtualRefreshHz(0, 0, isolatedVddAdapters: false) == 60u,
            "ComputeTargetVirtualRefreshHz defaults safely to 60Hz when invalid");
        Assert(
            DisplayLayoutCalculator.ComputeSyntheticIddSignalTiming(1920, 1080, 144) == (155520u, 298598400UL) &&
            DisplayLayoutCalculator.ComputeSyntheticIddSignalTiming(1366, 768, 60) == (46080u, 62945280UL),
            "ComputeSyntheticIddSignalTiming computes exact HSync and pixel rate for 1080p@144 and 768p@60");
    }

    private static void TestDevModeStructLayout()
    {
        Assert(Marshal.SizeOf<Win32Native.DEVMODEW>() == 220, "Win32 DEVMODEW Unicode struct size is exactly 220 bytes");
        Assert(Marshal.SizeOf<Win32Native.MONITORINFOEXW>() == 104, "Win32 MONITORINFOEXW Unicode struct size is exactly 104 bytes");
        Assert(Marshal.SizeOf<VddAdapterManager.SP_DEVINFO_DATA>() == 32, "Win32 SP_DEVINFO_DATA struct size is 32 bytes on x64");
        Assert(
            Win32Native.ENUM_CURRENT_SETTINGS == -1 &&
            Win32Native.DM_POSITION == 0x00000020u &&
            Win32Native.CDS_RESET == 0x40000000u &&
            Win32Native.CDS_NORESET == 0x10000000u &&
            Win32Native.DWMWA_EXCLUDED_FROM_PEEK == 12 &&
            Win32Native.SW_HIDE == 0 &&
            Win32Native.SW_SHOW == 5 &&
            Win32Native.EVENT_OBJECT_REORDER == 0x8004u,
            "Win32 mode-change, show, event, and DWM Aero Peek constants match SDK values");
    }

    private static void TestRollingLogWriter()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "GhostDisplayLogTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string logPath = Path.Combine(tempDir, "mirror_perf.log");
            string archivePath = Path.Combine(tempDir, "mirror_perf_prev.log");

            string line1 = new string('A', 600) + Environment.NewLine;
            string line2 = new string('B', 600) + Environment.NewLine;
            RollingLogWriter.AppendWithCap(logPath, archivePath, line1, maxBytes: 1024);
            Assert(File.Exists(logPath) && !File.Exists(archivePath), "RollingLogWriter appends below cap without rotating");

            RollingLogWriter.AppendWithCap(logPath, archivePath, line2, maxBytes: 1024);
            Assert(File.Exists(logPath) && File.ReadAllText(logPath).Contains('A') && File.ReadAllText(logPath).Contains('B'),
                "RollingLogWriter keeps growing cleanly until cap is reached");

            string line3 = "ROTATED_NEW_ENTRY" + Environment.NewLine;
            string header = "ROTATION_HEADER" + Environment.NewLine;
            RollingLogWriter.AppendWithCap(logPath, archivePath, line3, maxBytes: 1024, rotationHeader: header);

            string activeText = File.ReadAllText(logPath);
            string archiveText = File.ReadAllText(archivePath);
            Assert(
                archiveText.Contains('A') && archiveText.Contains('B') &&
                activeText.StartsWith(header) && activeText.Contains("ROTATED_NEW_ENTRY"),
                "RollingLogWriter archives previous log and writes rotation header + new line");

            string line4 = "AFTER_ROTATE" + Environment.NewLine;
            RollingLogWriter.AppendWithCap(logPath, archivePath, line4, maxBytes: 1024, rotationHeader: header);
            Assert(File.ReadAllText(logPath).Contains("AFTER_ROTATE"), "RollingLogWriter appends normally after rotation");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestShellFlyoutRefreshTargets()
    {
        var targets = TaskbarContinuityService.ShellFlyoutHostProcessNames;
        Assert(
            targets.Contains("SearchHost", StringComparer.OrdinalIgnoreCase) &&
            targets.Contains("StartMenuExperienceHost", StringComparer.OrdinalIgnoreCase) &&
            !targets.Contains("explorer", StringComparer.OrdinalIgnoreCase),
            "ShellFlyoutHostProcessNames includes SearchHost and StartMenuExperienceHost without touching explorer");
    }

    private static void TestParkedWindowMapper()
    {
        var parkedPrimary = new MonitorRect(3286, 0, 1920, 1080);
        var parkedSecondary = new MonitorRect(5206, 0, 1366, 768);
        var vddPrimary = new MonitorRect(0, 0, 1920, 1080);
        var vddSecondary = new MonitorRect(1920, 0, 1366, 768);
        var pairs = new List<(MonitorRect ParkedPhysical, MonitorRect VirtualDest)>
        {
            (parkedPrimary, vddPrimary),
            (parkedSecondary, vddSecondary)
        };

        var trappedOnPrimary = new MonitorRect(3486, 120, 720, 560);
        bool moved1 = ParkedWindowMapper.TryMapParkedWindowToVirtual(trappedOnPrimary, pairs, out int nx1, out int ny1);
        Assert(moved1 && nx1 == 200 && ny1 == 120,
            "ParkedWindowMapper rescues NotchPixel/app window from parked primary (3286,0) -> (0,0)");

        var trappedOnSecondary = new MonitorRect(5306, 80, 600, 420);
        bool moved2 = ParkedWindowMapper.TryMapParkedWindowToVirtual(trappedOnSecondary, pairs, out int nx2, out int ny2);
        Assert(moved2 && nx2 == 2020 && ny2 == 80,
            "ParkedWindowMapper rescues window from parked secondary (5206,0) -> (1920,0)");

        var alreadyVisible = new MonitorRect(150, 100, 720, 560);
        Assert(!ParkedWindowMapper.TryMapParkedWindowToVirtual(alreadyVisible, pairs, out _, out _),
            "ParkedWindowMapper leaves windows already on virtual panel untouched");

        var clippedOnEdge = new MonitorRect(4700, 800, 700, 500);
        bool moved3 = ParkedWindowMapper.TryMapParkedWindowToVirtual(clippedOnEdge, pairs, out int nx3, out int ny3, out var matchedDst3);
        Assert(moved3 && nx3 >= 0 && nx3 <= 1220 && ny3 >= 0 && ny3 <= 580 && matchedDst3 == vddPrimary,
            "ParkedWindowMapper clamps rescued edge-clipped window inside destination virtual monitor and outputs matchedDest");

        bool moved4 = ParkedWindowMapper.TryMapParkedWindowToVirtual(trappedOnSecondary, pairs, out _, out _, out var matchedDst4);
        Assert(moved4 && matchedDst4 == vddSecondary,
            "ParkedWindowMapper 5-arg overload outputs exact secondary destination rect");
    }

    private static void TestWindowMoveFilterMath()
    {
        bool normalApp = WindowMoveFilterMath.IsEligibleTopLevelWindow(
            style: 0x16CF0000L,
            exStyle: 0x00000100L,
            width: 900,
            height: 620,
            className: "CabinetWClass",
            wsChild: Win32Native.WS_CHILD,
            wsExToolWindow: Win32Native.WS_EX_TOOLWINDOW,
            wsExNoActivate: Win32Native.WS_EX_NOACTIVATE,
            wsExTransparent: Win32Native.WS_EX_TRANSPARENT);
        Assert(normalApp, "WindowMoveFilterMath accepts standard interactive top-level app windows");

        Assert(!WindowMoveFilterMath.IsEligibleTopLevelWindow(
            Win32Native.WS_CHILD, 0, 900, 620, "CabinetWClass",
            Win32Native.WS_CHILD, Win32Native.WS_EX_TOOLWINDOW, Win32Native.WS_EX_NOACTIVATE, Win32Native.WS_EX_TRANSPARENT),
            "WindowMoveFilterMath rejects WS_CHILD windows");

        Assert(!WindowMoveFilterMath.IsEligibleTopLevelWindow(
            0, Win32Native.WS_EX_TOOLWINDOW, 900, 620, "ToolClass",
            Win32Native.WS_CHILD, Win32Native.WS_EX_TOOLWINDOW, Win32Native.WS_EX_NOACTIVATE, Win32Native.WS_EX_TRANSPARENT),
            "WindowMoveFilterMath rejects WS_EX_TOOLWINDOW overlays");

        Assert(!WindowMoveFilterMath.IsEligibleTopLevelWindow(
            0, Win32Native.WS_EX_NOACTIVATE, 900, 620, "OverlayClass",
            Win32Native.WS_CHILD, Win32Native.WS_EX_TOOLWINDOW, Win32Native.WS_EX_NOACTIVATE, Win32Native.WS_EX_TRANSPARENT),
            "WindowMoveFilterMath rejects WS_EX_NOACTIVATE overlays");

        Assert(!WindowMoveFilterMath.IsEligibleTopLevelWindow(
            0, Win32Native.WS_EX_TRANSPARENT, 900, 620, "ClickThroughClass",
            Win32Native.WS_CHILD, Win32Native.WS_EX_TOOLWINDOW, Win32Native.WS_EX_NOACTIVATE, Win32Native.WS_EX_TRANSPARENT),
            "WindowMoveFilterMath rejects WS_EX_TRANSPARENT overlays");

        Assert(!WindowMoveFilterMath.IsEligibleTopLevelWindow(
            0, 0, 1920, 1080, "WindhawkCorner",
            Win32Native.WS_CHILD, Win32Native.WS_EX_TOOLWINDOW, Win32Native.WS_EX_NOACTIVATE, Win32Native.WS_EX_TRANSPARENT),
            "WindowMoveFilterMath rejects Windhawk blur/corner helper windows");

        Assert(!WindowMoveFilterMath.IsEligibleTopLevelWindow(
            0, 0, 110, 500, "SmallClass",
            Win32Native.WS_CHILD, Win32Native.WS_EX_TOOLWINDOW, Win32Native.WS_EX_NOACTIVATE, Win32Native.WS_EX_TRANSPARENT) &&
               !WindowMoveFilterMath.IsEligibleTopLevelWindow(
                   0, 0, 400, 48, "ThinStripClass",
                   Win32Native.WS_CHILD, Win32Native.WS_EX_TOOLWINDOW, Win32Native.WS_EX_NOACTIVATE, Win32Native.WS_EX_TRANSPARENT),
            "WindowMoveFilterMath rejects small windows under 120x60");
    }

    private static void TestVirtualProxyAndPlacementMath()
    {
        Assert(Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>() == 44, "Win32 WINDOWPLACEMENT struct size is 44 bytes");

        var vddLuids = new HashSet<(uint Low, int High)>
        {
            (1750770307u, 0),
            (1750771462u, 0)
        };
        Assert(
            DisplayLayoutCalculator.IsVirtualCloneProxyPath(1750770307u, 0, 75910u, 0, vddLuids) &&
            DisplayLayoutCalculator.IsVirtualCloneProxyPath(75910u, 0, 1750771462u, 0, vddLuids) &&
            !DisplayLayoutCalculator.IsVirtualCloneProxyPath(75910u, 0, 75910u, 0, vddLuids),
            "IsVirtualCloneProxyPath flags MttVDD proxy adapters while keeping native iGPU paths");

        var srcMon = new MonitorRect(3286, 0, 1920, 1080);
        var dstMon = new MonitorRect(0, 0, 1920, 1080);
        var normWin = new MonitorRect(3420, 110, 1100, 720);
        var shifted = DisplayLayoutCalculator.ComputeShiftedNormalRect(normWin, srcMon, dstMon);
        Assert(
            shifted.Left == 134 && shifted.Top == 110 && shifted.Width == 1100 && shifted.Height == 720,
            "ComputeShiftedNormalRect preserves restored size and shifts origin relative to destination monitor");

        var oversizedNorm = new MonitorRect(5100, 900, 1600, 900);
        var smallDst = new MonitorRect(1920, 0, 1366, 768);
        var clamped = DisplayLayoutCalculator.ComputeShiftedNormalRect(oversizedNorm, srcMon, smallDst);
        Assert(
            clamped.Left >= smallDst.Left && clamped.Right <= smallDst.Right &&
            clamped.Top >= smallDst.Top && clamped.Bottom <= smallDst.Bottom &&
            clamped.Width == 1366 && clamped.Height == 768,
            "ComputeShiftedNormalRect clamps oversized restored rect safely inside smaller destination monitor");

        string tempDir = Path.Combine(Path.GetTempPath(), "GhostDisplayMigrateTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, "{\n  \"GhostModeStyle\": \"Clone\",\n  \"MirrorAllIgpuDisplays\": true\n}");
            var store = new SettingsStore(tempDir);
            var loaded = store.LoadSettings();
            File.WriteAllText(settingsPath, "{\n  \"GhostModeStyle\": \"Extended\",\n  \"MirrorAllIgpuDisplays\": true\n}");
            var loadedExt = store.LoadSettings();
            Assert(
                string.Equals(loaded.GhostModeStyle, "Mirror", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(loadedExt.GhostModeStyle, "Mirror", StringComparison.OrdinalIgnoreCase) &&
                !File.ReadAllText(settingsPath).Contains("\"Extended\""),
                "SettingsStore.LoadSettings automatically migrates legacy GhostModeStyle 'Clone' and 'Extended' to 'Mirror'");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestTaskbarContinuityMath()
    {
        Assert(
            !TaskbarContinuityMath.NeedsEnableWrite(1, 0) &&
            !TaskbarContinuityMath.NeedsEnableWrite(null, null) &&
            !TaskbarContinuityMath.NeedsEnableWrite(1, null) &&
            !TaskbarContinuityMath.NeedsEnableWrite(null, 0),
            "TaskbarContinuityMath skips registry/IPC when Windows 11 defaults (null/1, null/0) are active");
        Assert(
            TaskbarContinuityMath.NeedsEnableWrite(0, null) &&
            TaskbarContinuityMath.NeedsEnableWrite(0, 0) &&
            TaskbarContinuityMath.NeedsEnableWrite(1, 1) &&
            TaskbarContinuityMath.NeedsEnableWrite(null, 2),
            "TaskbarContinuityMath writes only when explicit taskbar settings differ from (1, 0)");
        Assert(!TaskbarContinuityMath.NeedsRestoreWrite(modified: false, 1, 0, 1, 0) &&
               !TaskbarContinuityMath.NeedsRestoreWrite(modified: false, null, null, null, null),
            "TaskbarContinuityMath skips restore broadcast when unchanged");
        Assert(
            TaskbarContinuityMath.NeedsRestoreWrite(modified: true, 1, 0, 1, 0) &&
            TaskbarContinuityMath.NeedsRestoreWrite(modified: false, 1, 1, 1, 0),
            "TaskbarContinuityMath restores when modified or drifted");

        Assert(
            Marshal.SizeOf<Win32Native.APPBARDATA>() == 48 &&
            TaskbarAutoHideMath.IsAutoHideEnabled(0x03u) &&
            !TaskbarAutoHideMath.IsAutoHideEnabled(0x02u) &&
            TaskbarAutoHideMath.WithoutAutoHide(0x03u) == 0x02u &&
            TaskbarAutoHideMath.WithAutoHide(0x02u) == 0x03u &&
            TaskbarAutoHideMath.IsDuplicateAutoHideDialog("#32770", "Taskbar", "A toolbar is already hidden on this side of your screen. You can have only one auto-hide toolbar per side.") &&
            !TaskbarAutoHideMath.IsDuplicateAutoHideDialog("#32770", "Notepad", "already hidden on this side") &&
            !TaskbarAutoHideMath.IsDuplicateAutoHideDialog("Chrome_WidgetWin_1", "Taskbar", "already hidden on this side") &&
            !TaskbarAutoHideMath.IsDuplicateAutoHideDialog("#32770", "Taskbar", "Something else") &&
            TaskbarAutoHideMath.IsDuplicateAutoHideDialog("#32770", "Taskbar", "", "explorer", hasDirectUiChild: true) &&
            !TaskbarAutoHideMath.IsDuplicateAutoHideDialog("#32770", "Taskbar", "", "explorer", hasDirectUiChild: false) &&
            !TaskbarAutoHideMath.IsDuplicateAutoHideDialog("#32770", "Taskbar", "", "notepad", hasDirectUiChild: true),
            "TaskbarAutoHideMath handles APPBARDATA size, state bitmask toggling, and duplicate auto-hide dialog matching");
    }

    private static void TestAppSettingsDefaultsAndLogger()
    {
        var defaults = new AppSettings();
        Assert(!defaults.RevertDisplayOnLock, "AppSettings.RevertDisplayOnLock defaults to false to keep Ghost Mode engaged on Winlogon lock screen");
        Assert(defaults.EnableGlassAppBridge, "AppSettings.EnableGlassAppBridge defaults to true for NotchPixel/Glass apps");
        var customSettings = new AppSettings { RevertDisplayOnLock = true, EnableGlassAppBridge = false };
        var clonedSettings = customSettings.Clone();
        Assert(clonedSettings.RevertDisplayOnLock && !clonedSettings.EnableGlassAppBridge,
            "AppSettings.Clone preserves RevertDisplayOnLock and EnableGlassAppBridge");

        string tempDir = Path.Combine(Path.GetTempPath(), "GhostDisplayAppLogTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string logPath = Path.Combine(tempDir, "ghost_app.log");
            string archivePath = Path.Combine(tempDir, "ghost_app_prev.log");

            AppLogger.WriteToPath(logPath, archivePath, "INFO", "Session", new string('X', 700), maxBytes: 1024);
            AppLogger.WriteToPath(logPath, archivePath, "ERROR", "Mirror", new string('Y', 700), new InvalidOperationException("boom"), maxBytes: 1024);
            AppLogger.WriteToPath(logPath, archivePath, "INFO", "AfterRotate", "rotated line", maxBytes: 1024);

            Assert(
                File.Exists(archivePath) &&
                File.ReadAllText(archivePath).Contains("[INFO] [Session]") &&
                File.ReadAllText(archivePath).Contains("InvalidOperationException: boom") &&
                File.ReadAllText(logPath).Contains("[INFO] [AfterRotate] rotated line"),
                "AppLogger formats entries with exceptions and rotates cleanly");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestSettingsStoreRoundTrip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "GhostDisplayTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(tempDir);
            var snap = new DisplaySnapshot
            {
                GhostModeActive = true,
                IsMultiMirror = true,
                MirrorPairs = new List<MirrorPairRecord>
                {
                    new(@"\\?\DISPLAY#MTT1337#UID256", @"\\?\DISPLAY#CMN1521"),
                    new(@"\\?\DISPLAY#MTT1337#UID257", @"\\?\DISPLAY#SAM06A3")
                },
                PhysicalPrimaryDevicePath = @"\\?\DISPLAY#CMN1521",
                PhysicalPrimaryWidth = 1920,
                PhysicalPrimaryHeight = 1080,
                PhysicalPrimaryRefreshNum = 144,
                PhysicalPrimaryRefreshDen = 1,
                PhysicalPrimaryDpiPercent = 100,
                PrevMMTaskbarEnabled = 1,
                PrevMMTaskbarMode = 0,
                TaskbarContinuityModified = true,
                PhysicalMonitors = new List<PhysicalMonitorSnapshot>
                {
                    new() { DevicePath = @"\\?\DISPLAY#CMN1521", Width = 1920, Height = 1080, IsInternal = true }
                }
            };
            store.SaveRestoreSnapshot(snap);
            var loaded = store.LoadRestoreSnapshot();
            Assert(loaded != null && loaded.GhostModeActive && loaded.IsMultiMirror &&
                   loaded.TaskbarContinuityModified &&
                   loaded.MirrorPairs.Count == 2 && loaded.PhysicalMonitors.Count == 1,
                "Snapshot JSON round-trip preserves MirrorPairs, IsMultiMirror, and TaskbarContinuityModified");

            store.MarkGhostInactiveInSnapshot();
            var inactive = store.LoadRestoreSnapshot();
            Assert(inactive != null && !inactive.GhostModeActive, "MarkGhostInactiveInSnapshot persists false");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestGlassBridgeAndPortals()
    {
        var v1 = new MonitorRect(0, 0, 1920, 1080);
        var p1 = new MonitorRect(3286, 0, 1920, 1080);
        var v2 = new MonitorRect(1920, 0, 1366, 768);
        var p2 = new MonitorRect(5206, 0, 1366, 768);
        var pairs = new List<(MonitorRect Virtual, MonitorRect Physical)>
        {
            (v1, p1),
            (v2, p2)
        };

        var pillOnV1 = new MonitorRect(854, 0, 212, 42);
        Assert(
            GlassBridgeMath.IsEligibleForGlassBridge(pillOnV1, v1) &&
            GlassBridgeMath.TryMapVirtualToPhysical(pillOnV1, pairs, out int px1, out int py1, out int pidx1) &&
            pidx1 == 0 && px1 == 4140 && py1 == 0,
            "GlassBridgeMath maps NotchPixel pill 212x42 from V1 to parked physical P1");

        var glassOnV2 = new MonitorRect(2120, 40, 500, 380);
        Assert(
            GlassBridgeMath.TryMapVirtualToPhysical(glassOnV2, pairs, out int px2, out int py2, out int pidx2) &&
            pidx2 == 1 && px2 == 5406 && py2 == 40,
            "GlassBridgeMath maps secondary-display Glass window from V2 to P2");

        var multiSpan = new MonitorRect(-100, 0, 3200, 1080);
        Assert(
            !GlassBridgeMath.IsEligibleForGlassBridge(multiSpan, v1) &&
            !GlassBridgeMath.TryMapVirtualToPhysical(multiSpan, pairs, out _, out _, out _),
            "GlassBridgeMath rejects multi-monitor desktop spans");

        var islandPortal = GlassBridgeMath.BuildPortalRect(new IntPtr(0x1111), new MonitorRect(4140, 0, 212, 42), v1, p1);
        Assert(
            islandPortal.OffsetX == 3286 &&
            islandPortal.OffsetY == 0 &&
            islandPortal.VirtualShadow == pillOnV1 &&
            islandPortal.PhysicalTarget == new MonitorRect(4140, 0, 212, 42),
            "BuildPortalRect computes exact VirtualShadow and offsets");

        var settingsPortal = GlassBridgeMath.BuildPortalRect(new IntPtr(0x2222), new MonitorRect(3746, 180, 680, 520), v1, p1);
        var portals = new[] { islandPortal, settingsPortal };
        var interactive = new[] { v1, v2 };

        var enter = MirrorMouseRouterMath.RoutePointerWithPortals(
            900, 20, interactive, portals,
            currentlyInPortal: false, activePortalIndex: -1,
            leftButtonDown: false, nowMs: 1000, lastPortalWarpMs: 0);
        Assert(
            enter.ConsumeAndWarp && enter.NowInPortal && enter.ActivePortalIndex == 0 &&
            enter.UpdateWarpTime && enter.NextX == 4186 && enter.NextY == 20,
            "RoutePointerWithPortals warps pointer cleanly from VirtualShadow into physical Glass pill");

        var dragOutside = MirrorMouseRouterMath.RoutePointerWithPortals(
            900, 20, interactive, portals,
            currentlyInPortal: false, activePortalIndex: -1,
            leftButtonDown: true, nowMs: 1200, lastPortalWarpMs: 0);
        Assert(
            !dragOutside.ConsumeAndWarp && !dragOutside.NowInPortal,
            "RoutePointerWithPortals skips portal entry while left mouse button is dragging");

        var insideExpandPad = MirrorMouseRouterMath.RoutePointerWithPortals(
            4138, 43, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1100, lastPortalWarpMs: 1000);
        Assert(
            !insideExpandPad.ConsumeAndWarp && insideExpandPad.NowInPortal && insideExpandPad.ActivePortalIndex == 0,
            "RoutePointerWithPortals keeps pointer inside portal across 4px border / dynamic expansion");

        var dragLatch = MirrorMouseRouterMath.RoutePointerWithPortals(
            6000, 500, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 1,
            leftButtonDown: true, nowMs: 1200, lastPortalWarpMs: 1000);
        Assert(
            dragLatch.ConsumeAndWarp && dragLatch.NowInPortal && dragLatch.ActivePortalIndex == 1 &&
            dragLatch.NextX == 5205 && dragLatch.NextY == 500,
            "RoutePointerWithPortals latches left-button drags inside physical monitor bounds");

        var antiBounce = MirrorMouseRouterMath.RoutePointerWithPortals(
            4200, 90, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1025, lastPortalWarpMs: 1000);
        Assert(
            !antiBounce.ConsumeAndWarp && antiBounce.NowInPortal,
            "RoutePointerWithPortals honors 40ms debounce before exiting portal");

        var exit = MirrorMouseRouterMath.RoutePointerWithPortals(
            4200, 90, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1100, lastPortalWarpMs: 1000);
        Assert(
            exit.ConsumeAndWarp && !exit.NowInPortal && exit.ActivePortalIndex == -1 &&
            exit.UpdateWarpTime && exit.NextX == 914 && exit.NextY == 90,
            "RoutePointerWithPortals returns pointer smoothly from physical portal to virtual screen on exit");

        var closedPortalRecover = MirrorMouseRouterMath.RoutePointerWithPortals(
            4186, 25, interactive, Array.Empty<GlassPortalRect>(),
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1300, lastPortalWarpMs: 1000,
            fallbackOffsetX: 3286, fallbackOffsetY: 0);
        Assert(
            closedPortalRecover.ConsumeAndWarp && !closedPortalRecover.NowInPortal &&
            closedPortalRecover.NextX == 900 && closedPortalRecover.NextY == 25,
            "RoutePointerWithPortals safely recovers pointer back to virtual desktop if Glass window closes");

        Assert(
            MirrorMouseRouterMath.IsPointInsideAnyBounds(960, 20, interactive) &&
            MirrorMouseRouterMath.IsPointInsideAnyBounds(2100, 100, interactive) &&
            !MirrorMouseRouterMath.IsPointInsideAnyBounds(4246, 20, interactive),
            "IsPointInsideAnyBounds distinguishes virtual desktop points from parked physical monitors");

        var virtualInFlightCollapsed = MirrorMouseRouterMath.RoutePointerWithPortals(
            960, 20, interactive, Array.Empty<GlassPortalRect>(),
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1020, lastPortalWarpMs: 1000,
            fallbackOffsetX: 3286, fallbackOffsetY: 0);
        Assert(
            !virtualInFlightCollapsed.ConsumeAndWarp && !virtualInFlightCollapsed.NowInPortal &&
            virtualInFlightCollapsed.NextX == 960 && virtualInFlightCollapsed.NextY == 20,
            "RoutePointerWithPortals exits portal in-place without subtracting OffsetX when virtual coordinate arrives after portal collapse");

        var virtualInFlightGrace = MirrorMouseRouterMath.RoutePointerWithPortals(
            960, 20, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1030, lastPortalWarpMs: 1000,
            fallbackOffsetX: 3286, fallbackOffsetY: 0);
        Assert(
            !virtualInFlightGrace.ConsumeAndWarp && virtualInFlightGrace.ConsumeOnly && virtualInFlightGrace.NowInPortal &&
            virtualInFlightGrace.NextX == 960 && virtualInFlightGrace.NextY == 20,
            "RoutePointerWithPortals consumes in-flight virtual coordinates during 80ms grace window without yanking cursor back to V1");

        var virtualInFlightExpired = MirrorMouseRouterMath.RoutePointerWithPortals(
            960, 20, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1180, lastPortalWarpMs: 1000,
            fallbackOffsetX: 3286, fallbackOffsetY: 0);
        Assert(
            !virtualInFlightExpired.ConsumeAndWarp && !virtualInFlightExpired.ConsumeOnly &&
            virtualInFlightExpired.UpdateWarpTime && !virtualInFlightExpired.NowInPortal &&
            virtualInFlightExpired.NextX == 960 && virtualInFlightExpired.NextY == 20,
            "RoutePointerWithPortals exits portal in-place without teleporting left when virtual coordinate arrives after 80ms grace");

        var topBezelNotch = MirrorMouseRouterMath.RoutePointerWithPortals(
            4200, -1, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1200, lastPortalWarpMs: 1000,
            fallbackOffsetX: 3286, fallbackOffsetY: 0);
        Assert(
            topBezelNotch.ConsumeAndWarp && topBezelNotch.NowInPortal &&
            topBezelNotch.NextX == 4200 && topBezelNotch.NextY == 0,
            "RoutePointerWithPortals latches top-bezel overshoot over NotchPixel onto P1 instead of escaping to V2");

        var physSideOvershoot = MirrorMouseRouterMath.RoutePointerWithPortals(
            4800, -1, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1200, lastPortalWarpMs: 1000,
            fallbackOffsetX: 3286, fallbackOffsetY: 0);
        Assert(
            physSideOvershoot.ConsumeAndWarp && !physSideOvershoot.NowInPortal &&
            physSideOvershoot.NextX == 1514 && physSideOvershoot.NextY == 0,
            "RoutePointerWithPortals maps physical-side top overshoot outside NotchPixel back to V1, never V2");

        var virtSideOvershoot = MirrorMouseRouterMath.RoutePointerWithPortals(
            788, -1, interactive, portals,
            currentlyInPortal: true, activePortalIndex: 0,
            leftButtonDown: false, nowMs: 1200, lastPortalWarpMs: 1000,
            fallbackOffsetX: 3286, fallbackOffsetY: 0);
        Assert(
            virtSideOvershoot.ConsumeAndWarp && !virtSideOvershoot.NowInPortal &&
            virtSideOvershoot.NextX == 788 && virtSideOvershoot.NextY == 0,
            "RoutePointerWithPortals clamps virtual-side top overshoot directly on V1");

        var escRecentPortal = MirrorMouseRouterMath.ResolveParkedEscape(
            4200, 50, interactive, pairs, v2, p1, v1, 3286, 0, nowMs: 1250, lastPortalActiveMs: 1000);
        Assert(
            escRecentPortal.ConsumeAndWarp && escRecentPortal.MappedFromParked &&
            escRecentPortal.NextX == 914 && escRecentPortal.NextY == 50,
            "ResolveParkedEscape recovers stale P1 coordinate after NotchPixel exit back to V1 instead of snapping to V2");

        var escDeepP1 = MirrorMouseRouterMath.ResolveParkedEscape(
            4200, 50, interactive, pairs, v1, p1, v1, 3286, 0, nowMs: 5000, lastPortalActiveMs: 1000);
        Assert(
            escDeepP1.ConsumeAndWarp && escDeepP1.MappedFromParked &&
            escDeepP1.NextX == 914 && escDeepP1.NextY == 50,
            "ResolveParkedEscape maps deep P1 coordinates beyond 600ms cleanly back onto paired V1");

        var escEdgeBumpV2 = MirrorMouseRouterMath.ResolveParkedEscape(
            3340, 300, interactive, pairs, v2, p1, v1, 3286, 0, nowMs: 5000, lastPortalActiveMs: 1000);
        Assert(
            escEdgeBumpV2.ConsumeAndWarp && !escEdgeBumpV2.MappedFromParked &&
            escEdgeBumpV2.NextX == 3285 && escEdgeBumpV2.NextY == 300,
            "ResolveParkedEscape clamps genuine right-edge overshoot from V2 onto V2 instead of jumping left to V1");

        var escEdgeV2EvenWhenLastV1 = MirrorMouseRouterMath.ResolveParkedEscape(
            3291, -8, interactive, pairs, v1, p1, v1, 3286, 0, nowMs: 5000, lastPortalActiveMs: 1000);
        Assert(
            escEdgeV2EvenWhenLastV1.ConsumeAndWarp && !escEdgeV2EvenWhenLastV1.MappedFromParked &&
            escEdgeV2EvenWhenLastV1.NextX == 3285 && escEdgeV2EvenWhenLastV1.NextY == 0,
            "ResolveParkedEscape clamps near-edge overshoot (3291,-8) onto V2 (3285,0) even when lastInteractiveMonitor was V1");

        var escEdgeV2WhenLastEmpty = MirrorMouseRouterMath.ResolveParkedEscape(
            3309, 1, interactive, pairs, default, p1, v1, 3286, 0, nowMs: 5000, lastPortalActiveMs: 1000);
        Assert(
            escEdgeV2WhenLastEmpty.ConsumeAndWarp && !escEdgeV2WhenLastEmpty.MappedFromParked &&
            escEdgeV2WhenLastEmpty.NextX == 3285 && escEdgeV2WhenLastEmpty.NextY == 1,
            "ResolveParkedEscape clamps near-edge overshoot (3309,1) onto V2 (3285,1) when lastInteractiveMonitor is empty");

        Assert(
            MirrorMouseRouterMath.IsSuspectPortalJump(4018, 2, 3309, 1, 40) &&
            !MirrorMouseRouterMath.IsSuspectPortalJump(4018, 2, 3980, 10, 40) &&
            !MirrorMouseRouterMath.IsSuspectPortalJump(4018, 2, 3309, 1, 200),
            "IsSuspectPortalJump flags >450px jumps within 120ms of portal entry while allowing normal movement and later exits");

        Assert(
            !PortalExitHysteresisMath.ShouldExitAfterMiss(1, 1000, 1200) &&
            !PortalExitHysteresisMath.ShouldExitAfterMiss(2, 1000, 1100) &&
            PortalExitHysteresisMath.ShouldExitAfterMiss(2, 1000, 1125),
            "PortalExitHysteresisMath requires >=2 misses and >=120ms sustained miss before exiting portal");
    }

    private static void TestPhysicalTopologyMatching()
    {
        var baseList = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "MON_A", RelativeX = 0, RelativeY = 0, Width = 1920, Height = 1080 },
            new() { DevicePath = "MON_B", RelativeX = 1920, RelativeY = 0, Width = 1366, Height = 768 }
        };
        var reorderedSame = new List<PhysicalMonitorSnapshot>
        {
            new() { DevicePath = "MON_B", RelativeX = 1920, RelativeY = 0, Width = 1366, Height = 768 },
            new() { DevicePath = "MON_A", RelativeX = 0, RelativeY = 0, Width = 1920, Height = 1080 }
        };
        Assert(DisplayLayoutCalculator.DoPhysicalTopologiesMatch(baseList, reorderedSame),
            "DoPhysicalTopologiesMatch treats identical reordered topologies as matching");

        Assert(!DisplayLayoutCalculator.DoPhysicalTopologiesMatch(baseList, new[] { baseList[0] }),
            "DoPhysicalTopologiesMatch detects unplugged monitor");

        Assert(!DisplayLayoutCalculator.DoPhysicalTopologiesMatch(new[] { baseList[0] }, baseList),
            "DoPhysicalTopologiesMatch detects newly hotplugged monitor");

        var resizedMonB = new List<PhysicalMonitorSnapshot>
        {
            baseList[0],
            new() { DevicePath = "MON_B", RelativeX = 1920, RelativeY = 0, Width = 800, Height = 600 }
        };
        Assert(!DisplayLayoutCalculator.DoPhysicalTopologiesMatch(baseList, resizedMonB),
            "DoPhysicalTopologiesMatch detects resolution changes cleanly");
    }

    private static void TestCloneProxyAndTopologyOriginFixes()
    {
        Assert(
            (CcdNative.SDC_APPLY_TOPOLOGY_EXTEND & CcdNative.SDC_ALLOW_CHANGES) == 0 &&
            (CcdNative.SDC_APPLY_TOPOLOGY_INTERNAL & CcdNative.SDC_ALLOW_CHANGES) == 0,
            "CCD topology fallback constants omit illegal SDC_ALLOW_CHANGES flag");

        Assert(
            DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(@"\\?\ROOT#DISPLAY#0001#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}") &&
            DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(@"\\?\SWD#DRIVERENUM#MttVDD#...#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}") &&
            DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(@"\\?\IndirectDisplay#0000") &&
            !DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(@"\\?\PCI#VEN_8086&DEV_46A3&SUBSYS_13B61462&REV_0C#3&11583659&0&10#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}") &&
            !DisplayLayoutCalculator.IsIndirectDisplayAdapterPath(@"\\?\PCI#VEN_10DE&DEV_28A1#..."),
            "IsIndirectDisplayAdapterPath distinguishes MttVDD/SWD indirect adapters from PCI GPUs");

        var liveStuckClone = new[]
        {
            new DisplayLayoutCalculator.ActivePathSummary(1750770307u, 0, 0u, 1750770307u, 0, 256u, true, true, true),
            new DisplayLayoutCalculator.ActivePathSummary(1750770307u, 0, 0u, 1750770307u, 0, 25165904u, false, true, true),
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 1u, 75910u, 0, 4145u, false, true, false),
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 1u, 75910u, 0, 234881280u, true, true, false)
        };
        Assert(DisplayLayoutCalculator.HasVddOrCrossAdapterClone(liveStuckClone),
            "HasVddOrCrossAdapterClone detects captured 4-path cross-adapter clone topology");

        var singlePhysOnIndirect = new[]
        {
            new DisplayLayoutCalculator.ActivePathSummary(1750770307u, 0, 0u, 1750770307u, 0, 25165904u, false, true, true),
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 1u, 75910u, 0, 4145u, false, true, false)
        };
        Assert(DisplayLayoutCalculator.HasVddOrCrossAdapterClone(singlePhysOnIndirect),
            "HasVddOrCrossAdapterClone detects single-sided physical proxy hosted on indirect adapter");

        var singleVddOnPci = new[]
        {
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 0u, 75910u, 0, 8388688u, false, true, false),
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 1u, 75910u, 0, 234881280u, true, true, false)
        };
        Assert(DisplayLayoutCalculator.HasVddOrCrossAdapterClone(singleVddOnPci),
            "HasVddOrCrossAdapterClone detects single-sided VDD proxy hosted on PCI adapter");

        var normalDualTrueMirror = new[]
        {
            new DisplayLayoutCalculator.ActivePathSummary(1750770307u, 0, 0u, 1750770307u, 0, 256u, true, true, true),
            new DisplayLayoutCalculator.ActivePathSummary(1750771462u, 0, 0u, 1750771462u, 0, 256u, true, true, true),
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 0u, 75910u, 0, 8388688u, false, true, false),
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 1u, 75910u, 0, 4145u, false, true, false)
        };
        Assert(!DisplayLayoutCalculator.HasVddOrCrossAdapterClone(normalDualTrueMirror),
            "HasVddOrCrossAdapterClone allows normal Dual True Mirror topology");

        var normalStandby = new[]
        {
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 0u, 75910u, 0, 8388688u, false, true, false),
            new DisplayLayoutCalculator.ActivePathSummary(75910u, 0, 1u, 75910u, 0, 4145u, false, true, false)
        };
        Assert(!DisplayLayoutCalculator.HasVddOrCrossAdapterClone(normalStandby),
            "HasVddOrCrossAdapterClone allows normal Standby physical topology");

        var withOrigin = new[] { (1920, 0), (0, 0) };
        var keptOrigin = DisplayLayoutCalculator.EnsureHasOrigin(withOrigin);
        Assert(keptOrigin[0] == (1920, 0) && keptOrigin[1] == (0, 0),
            "EnsureHasOrigin preserves layouts that already include (0,0)");

        var orphaned = new[] { (1920, 0), (3286, 0) };
        var normalized = DisplayLayoutCalculator.EnsureHasOrigin(orphaned);
        Assert(normalized[0] == (0, 0) && normalized[1] == (1366, 0),
            "EnsureHasOrigin shifts orphaned layouts lacking (0,0) back to origin");

        var liveTopo = new DisplayTopologyService(new SettingsStore()).InspectTopology();
        var internalMonitors = liveTopo.PhysicalSnapshots.Where(p => p.IsInternal).ToList();
        Assert(
            internalMonitors.All(p => !p.IsDrivenByDgpu),
            $"Live InspectTopology classifies internal panel(s) as iGPU (internalCount={internalMonitors.Count}, hasProxy={liveTopo.HasVirtualCloneProxy})");
    }

    private static void TestConfirmOverlayAndParkedOverlaySuppression()
    {
        Assert(
            ParkedTaskbarMath.IsSuppressibleParkedOverlayClass("Shell_SecondaryTrayWnd") &&
            ParkedTaskbarMath.IsSuppressibleParkedOverlayClass("WindhawkCorner") &&
            ParkedTaskbarMath.IsSuppressibleParkedOverlayClass("windhawkcorner") &&
            ParkedTaskbarMath.IsSuppressibleParkedOverlayClass("WindhawkBorder") &&
            ParkedTaskbarMath.IsSuppressibleParkedOverlayClass("WindhawkAccent") &&
            !ParkedTaskbarMath.IsSuppressibleParkedOverlayClass("Chrome_WidgetWin_1") &&
            !ParkedTaskbarMath.IsSuppressibleParkedOverlayClass("NotchPixel") &&
            !ParkedTaskbarMath.IsSuppressibleParkedOverlayClass(null) &&
            !ParkedTaskbarMath.IsSuppressibleParkedOverlayClass(""),
            "ParkedTaskbarMath.IsSuppressibleParkedOverlayClass suppresses parked Shell_SecondaryTrayWnd and Windhawk* overlays only");

        var v1 = new MonitorRect(0, 0, 1920, 1080);
        var p1 = new MonitorRect(3286, 0, 1920, 1080);
        var notchPhys = new MonitorRect(4140, 0, 212, 42);
        var portals = new[] { GlassBridgeMath.BuildPortalRect(new IntPtr(0x1234), notchPhys, v1, p1) };

        Assert(
            !MirrorMouseRouterMath.ShouldEnterPortalPoint(
                900, 20, portals, leftButtonDown: false, portalsPaused: true, nowMs: 1000, lastPortalWarpMs: 0,
                out _, out _, out _),
            "ShouldEnterPortalPoint blocks portal entry when portalsPaused is true");

        Assert(
            !MirrorMouseRouterMath.ShouldEnterPortalPoint(
                900, 20, portals, leftButtonDown: true, portalsPaused: false, nowMs: 1000, lastPortalWarpMs: 0,
                out _, out _, out _),
            "ShouldEnterPortalPoint blocks portal entry while left mouse button is down");

        Assert(
            !MirrorMouseRouterMath.ShouldEnterPortalPoint(
                900, 20, portals, leftButtonDown: false, portalsPaused: false, nowMs: 1020, lastPortalWarpMs: 1000,
                out _, out _, out _),
            "ShouldEnterPortalPoint respects 40ms warp debounce");

        bool entered = MirrorMouseRouterMath.ShouldEnterPortalPoint(
            900, 20, portals, leftButtonDown: false, portalsPaused: false, nowMs: 1100, lastPortalWarpMs: 1000,
            out int pIdx, out int physX, out int physY);
        Assert(
            entered && pIdx == 0 && physX == 4186 && physY == 20,
            "ShouldEnterPortalPoint maps eligible VirtualShadow point accurately to physical coords");

        var workArea = new MonitorRect(0, 0, 1920, 1032);
        var (cx, cy) = WindowRectMapper.ComputeCenteredPosition(workArea, 420, 142);
        var confirmRect = new MonitorRect(cx, cy, 420, 142);
        var topNotch = new MonitorRect(854, 0, 212, 42);
        Assert(
            cx == 750 && cy == 445 && confirmRect.IntersectionArea(topNotch) == 0,
            "ConfirmOverlayWindow centers cleanly at (750,445) clear of top-center notch region");

        Assert(
            !GlassBridgeMath.ShouldCreateInteractivePortal(0x082800A8L, Win32Native.WS_EX_TRANSPARENT) &&
            GlassBridgeMath.ShouldCreateInteractivePortal(0x08280088L, Win32Native.WS_EX_TRANSPARENT),
            "ShouldCreateInteractivePortal skips WS_EX_TRANSPARENT click-through windows while allowing interactive Glass windows");

        var p2 = new MonitorRect(5206, 0, 1366, 768);
        var notchHwnd = new IntPtr(0x1111);
        var secondaryHwnd = new IntPtr(0x2222);
        var bridgedHandles = new[]
        {
            new BridgedGlassHandle(notchHwnd, p1),
            new BridgedGlassHandle(notchHwnd, p1),
            new BridgedGlassHandle(IntPtr.Zero, p1),
            new BridgedGlassHandle(secondaryHwnd, p2)
        };

        var p1Handles = GlassBridgeMath.FilterBridgedHandlesOnMonitor(bridgedHandles, p1);
        Assert(
            p1Handles.Count == 1 && p1Handles[0] == notchHwnd,
            "FilterBridgedHandlesOnMonitor returns deduplicated click-through Glass handles on matching physical monitor");

        var p2Handles = GlassBridgeMath.FilterBridgedHandlesOnMonitor(bridgedHandles, p2);
        Assert(
            p2Handles.Count == 1 && p2Handles[0] == secondaryHwnd,
            "FilterBridgedHandlesOnMonitor isolates handles per physical monitor");

        Assert(
            GlassBridgeMath.FilterBridgedHandlesOnMonitor(bridgedHandles, default).Count == 0 &&
            GlassBridgeMath.ContainsBridgedHandle(bridgedHandles, notchHwnd) &&
            GlassBridgeMath.ContainsBridgedHandle(bridgedHandles, secondaryHwnd) &&
            !GlassBridgeMath.ContainsBridgedHandle(bridgedHandles, IntPtr.Zero) &&
            !GlassBridgeMath.ContainsBridgedHandle(bridgedHandles, new IntPtr(0x9999)),
            "ContainsBridgedHandle and FilterBridgedHandlesOnMonitor validate zero and unknown handles cleanly");
    }

    private static void TestMirrorHardwareReadiness()
    {
        var diagObj = MirrorDisplayService.CheckMirrorGraphicsInit();
        string json = JsonSerializer.Serialize(diagObj);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        bool ready = root.GetProperty("Ready").GetBoolean();
        string dgpu = root.GetProperty("DgpuAdapter").GetString() ?? "";
        string feat = root.GetProperty("FeatureLevel").GetString() ?? "";
        bool d3dCursorShaderReady = root.GetProperty("D3dCursorShaderReady").GetBoolean();
        string d3dCursorErr = root.GetProperty("D3dCursorShaderError").GetString() ?? "";
        bool wgc = root.GetProperty("WgcSupported").GetBoolean();
        int mttCount = root.GetProperty("MttAdapterInstanceCount").GetInt32();
        bool infFound = root.GetProperty("MttInfFound").GetBoolean();

        Console.WriteLine($"[INFO] Hardware readiness: Ready={ready}, dGPU='{dgpu}', FeatureLevel={feat}, D3dCursor={d3dCursorShaderReady}({d3dCursorErr}), MTT={mttCount}, INF={infFound}, WGC={wgc}");
        Assert(ready && d3dCursorShaderReady && !string.IsNullOrWhiteSpace(dgpu) && mttCount >= 1 && wgc,
            "Mirror hardware graphics readiness (D3D11/HLSL cursor shader/DXGI/D2D/MTT/WGC) verified live");
    }

    private static void TestPerformanceComparisonMathAndService()
    {
        var sorted = new[] { 6.0, 7.0, 8.0, 10.0, 20.0 };
        Assert(
            Math.Abs(PerformanceComparisonMath.ComputePercentile(sorted, 50) - 8.0) < 0.001 &&
            Math.Abs(PerformanceComparisonMath.ComputePercentile(sorted, 100) - 20.0) < 0.001 &&
            PerformanceComparisonMath.ComputePercentile(Array.Empty<double>(), 99) == 0.0,
            "ComputePercentile interpolates percentiles and handles empty series safely");

        var frames = new List<double>();
        for (int i = 0; i < 98; i++) frames.Add(6.94); // ~144 FPS steady
        frames.Add(35.0);                               // worst 2% stutter tail so P99 hits 35.0ms
        frames.Add(35.0);
        frames.Add(420.0);                              // display-switch gap ignored (>250ms)
        var pacing = PerformanceComparisonMath.ComputeFramePacingMetrics(frames);
        Assert(
            Math.Abs(pacing.AvgFrameTimeMs - 7.50) < 0.05 &&
            Math.Abs(pacing.AvgFps - 133.3) < 0.5 &&
            Math.Abs(pacing.P99FrameTimeMs - 35.0) < 0.05 &&
            pacing.OnePercentLowFps < pacing.AvgFps &&
            pacing.OnePercentLowFps > 0,
            "ComputeFramePacingMetrics computes avg FPS, 1% low FPS, and P99 frame time while ignoring >250ms switch gaps");

        Assert(
            !PerformanceComparisonMath.IsStutterFrame(6.94, 6.94) &&
            !PerformanceComparisonMath.IsStutterFrame(16.67, 16.67) &&
            !PerformanceComparisonMath.IsStutterFrame(33.33, 33.33) &&
            PerformanceComparisonMath.IsStutterFrame(35.0, 16.67) &&
            PerformanceComparisonMath.IsStutterFrame(23.0, 7.0) &&
            !PerformanceComparisonMath.IsStutterFrame(220.0, 7.0),
            "IsStutterFrame distinguishes steady 30Hz/60Hz/144Hz cadence from >=1.85x hitches and ignores >166.7ms idle sleeps");

        Assert(
            Math.Abs(PerformanceComparisonMath.ComputeCpuPercentFromFileTimes(700, 800, 200) - 30.0) < 0.05 &&
            PerformanceComparisonMath.ComputeCpuPercentFromFileTimes(0, 0, 0) == 0.0,
            "ComputeCpuPercentFromFileTimes computes accurate busy CPU% from GetSystemTimes deltas");

        var fpsUp = PerformanceComparisonMath.FormatDelta(60.0, 144.0, " FPS", lowerIsBetter: false);
        var heatDown = PerformanceComparisonMath.FormatDelta(74.0, 69.5, " °C", lowerIsBetter: true);
        var flat = PerformanceComparisonMath.FormatDelta(10.0, 10.01, "%", lowerIsBetter: true);
        Assert(
            fpsUp.Text == "+84.0 FPS" && fpsUp.Sentiment == 1 &&
            heatDown.Text == "-4.5 °C" && heatDown.Sentiment == 1 &&
            flat.Text == "0.0%" && flat.Sentiment == 0,
            "FormatDelta computes exact sign, unit, and sentiment");

        using var svc = new PerformanceComparisonService();
        svc.Start(startInGhostPhase: false, startFramePacerThread: false);

        for (int i = 0; i < 11; i++)
            svc.RecordFrameInterval(i == 9 ? 35.0 : 16.67, 1000 + i * 20);

        svc.RecordTelemetrySample(new GpuTelemetrySnapshot
        {
            IgpuName = "Intel UHD",
            DgpuName = "RTX 4050",
            IgpuDwm3D = 24.0,
            IgpuTotal3D = 26.0,
            DgpuDwm3D = 0.0,
            DgpuTotal3D = 2.0,
            CpuUsagePercent = 28.0,
            RamUsedGb = 6.8,
            RamUsagePercent = 88,
            SystemTempAvailable = true,
            SystemTempCelsius = 78.0,
            NvmlAvailable = true,
            NvTempCelsius = 58,
            NvPowerWatts = 14.0,
            NvVramUsedMb = 900
        }, mirrorLatencyMs: 0, mirrorAccessLost: 0, nowMsOverride: 2000);

        svc.BeginGhostModePhase(settleMs: 0);

        // Static desktop 200ms idle pauses & 500ms caret blinks before/after 144Hz burst must NOT pollute 144Hz FPS
        svc.RecordFrameInterval(200.0, 2600);
        svc.RecordFrameInterval(500.0, 2800);
        for (int i = 0; i < 11; i++)
            svc.RecordFrameInterval(6.94, 3000 + i * 10);
        svc.RecordFrameInterval(210.0, 3250);

        svc.RecordTelemetrySample(new GpuTelemetrySnapshot
        {
            IgpuName = "Intel UHD",
            DgpuName = "RTX 4050",
            IgpuDwm3D = 0.2,
            IgpuTotal3D = 0.4,
            DgpuDwm3D = 1.4,
            DgpuTotal3D = 4.5,
            CpuUsagePercent = 18.0,
            RamUsedGb = 6.9,
            RamUsagePercent = 89,
            SystemTempAvailable = true,
            SystemTempCelsius = 72.0,
            NvmlAvailable = true,
            NvTempCelsius = 52,
            NvPowerWatts = 13.0,
            NvVramUsedMb = 1050
        }, mirrorLatencyMs: 0.28, mirrorAccessLost: 0, nowMsOverride: 5000);

        svc.OnReturnedToStandby();
        var doneSnap = svc.GetSnapshot();
        Assert(
            !doneSnap.IsRecording &&
            doneSnap.Before.FrameCount == 10 &&
            doneSnap.Before.StutterCount == 1 &&
            Math.Abs(doneSnap.Before.AvgIgpuDwmPercent - 24.0) < 0.05 &&
            doneSnap.After.FrameCount == 10 &&
            doneSnap.After.StutterCount == 0 &&
            doneSnap.After.AvgFps > 140.0 &&
            doneSnap.After.OnePercentLowFps > 140.0 &&
            Math.Abs(doneSnap.After.AvgIgpuDwmPercent - 0.2) < 0.05 &&
            Math.Abs(doneSnap.After.AvgMirrorLatencyMs - 0.28) < 0.01,
            "PerformanceComparisonService freezes Before, gates After to active motion bursts (144 FPS + 144 1% low), and preserves comparison on Standby");

        // Verify a real 85ms mid-burst hitch inside a 144Hz burst IS caught in P99, 1% Low, and StutterCount
        using var hitchSvc = new PerformanceComparisonService();
        hitchSvc.Start(startInGhostPhase: true, startFramePacerThread: false);
        for (int i = 0; i < 12; i++)
            hitchSvc.RecordFrameInterval(6.94, 1000 + i * 7);
        hitchSvc.RecordFrameInterval(85.0, 1200);
        for (int i = 0; i < 10; i++)
            hitchSvc.RecordFrameInterval(6.94, 1210 + i * 7);
        var hitchSnap = hitchSvc.GetSnapshot();
        Assert(
            hitchSnap.After.FrameCount == 22 &&
            hitchSnap.After.StutterCount == 1 &&
            hitchSnap.After.P99FrameTimeMs >= 30.0 &&
            hitchSnap.After.OnePercentLowFps < 35.0,
            "PerformanceComparisonService captures real 85ms mid-burst hitches in P99, 1% Low, and StutterCount");

        string report = PerformanceComparisonService.BuildTextReport(doneSnap, "Intel UHD", "RTX 4050");
        Assert(
            report.Contains("Desktop FPS") &&
            report.Contains("1% Low FPS") &&
            report.Contains("System / CPU Temp") &&
            report.Contains("-23.8%"),
            "BuildTextReport formats complete Before vs After summary with deltas");

        // Verify per-monitor FPS recording, active-only average, Standby preservation, Reset, and report output
        svc.BeginGhostModePhase(settleMs: 0);
        svc.RecordMonitorPerfSamples(new[]
        {
            new MonitorFpsSnapshot
            {
                DisplayNumber = 1, DisplayName = "Display 1 · Internal Panel", BackendName = "DXGI",
                Width = 1920, Height = 1080, NativeRefreshHz = 144, VirtualRefreshHz = 144,
                LivePresentFps = 144, LiveDesktopFps = 144, AvgLatencyMs = 0.14, AccessLostCount = 0, IsLiveMirroring = true
            },
            new MonitorFpsSnapshot
            {
                DisplayNumber = 2, DisplayName = "Display 2 · SME1920N", BackendName = "DXGI",
                Width = 1366, Height = 768, NativeRefreshHz = 60, VirtualRefreshHz = 144,
                LivePresentFps = 60, LiveDesktopFps = 60, AvgLatencyMs = 0.30, AccessLostCount = 0, IsLiveMirroring = true
            }
        }, nowMsOverride: 2000);
        svc.RecordMonitorPerfSamples(new[]
        {
            new MonitorFpsSnapshot
            {
                DisplayNumber = 1, DisplayName = "Display 1 · Internal Panel", BackendName = "DXGI",
                Width = 1920, Height = 1080, NativeRefreshHz = 144, VirtualRefreshHz = 144,
                LivePresentFps = 3, LiveDesktopFps = 3, AvgLatencyMs = 0.10, AccessLostCount = 0, IsLiveMirroring = true
            },
            new MonitorFpsSnapshot
            {
                DisplayNumber = 2, DisplayName = "Display 2 · SME1920N", BackendName = "DXGI",
                Width = 1366, Height = 768, NativeRefreshHz = 60, VirtualRefreshHz = 144,
                LivePresentFps = 58, LiveDesktopFps = 82, AvgLatencyMs = 0.28, AccessLostCount = 0, IsLiveMirroring = true
            }
        }, nowMsOverride: 3000);

        svc.OnReturnedToStandby();
        var monDoneSnap = svc.GetSnapshot();
        string monReport = PerformanceComparisonService.BuildTextReport(monDoneSnap, "Intel UHD", "RTX 4050");
        Assert(
            monDoneSnap.PerMonitorFps is { Count: 2 } &&
            !monDoneSnap.PerMonitorFps[0].IsLiveMirroring &&
            Math.Abs(monDoneSnap.PerMonitorFps[0].ActiveAvgPresentFps - 144.0) < 0.05 &&
            Math.Abs(monDoneSnap.PerMonitorFps[0].ActiveAvgDesktopFps - 144.0) < 0.05 &&
            monDoneSnap.PerMonitorFps[0].PeakPresentFps == 144 &&
            monDoneSnap.PerMonitorFps[0].PeakDesktopFps == 144 &&
            Math.Abs(monDoneSnap.PerMonitorFps[1].ActiveAvgPresentFps - 59.0) < 0.05 &&
            Math.Abs(monDoneSnap.PerMonitorFps[1].ActiveAvgDesktopFps - 71.0) < 0.05 &&
            monDoneSnap.PerMonitorFps[1].PeakDesktopFps == 82 &&
            monReport.Contains("Per-Monitor FPS") &&
            monReport.Contains("Content") &&
            monReport.Contains("Display 1") &&
            monReport.Contains("Display 2"),
            "PerformanceComparisonService tracks motion-weighted per-monitor Mirror & Content FPS without 3 FPS idle dilution");

        svc.Reset(currentlyInGhostMode: false);
        var cleared = svc.GetSnapshot();
        Assert(
            cleared.IsRecording &&
            cleared.ActivePhase == ComparisonPhase.StandbyBefore &&
            cleared.Before.FrameCount == 0 &&
            cleared.After.FrameCount == 0,
            "PerformanceComparisonService.Reset clears both Before and After phases cleanly");
    }

    private static void TestSystemBoostMathAndKernelInterop()
    {
        Assert(
            Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>() == 12 &&
            Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>() == 4 &&
            Marshal.SizeOf<Win32Native.MEMORY_COMBINE_INFORMATION_EX>() == 24 &&
            Marshal.SizeOf<Win32Native.PERFORMANCE_INFORMATION>() == 104,
            "Win32 kernel memory & EcoQoS structs match exact x64 ABI sizes (12, 4, 24, 104 bytes)");

        var perf = new Win32Native.PERFORMANCE_INFORMATION
        {
            cb = (uint)Marshal.SizeOf<Win32Native.PERFORMANCE_INFORMATION>()
        };
        bool gotPerf = Win32Native.GetPerformanceInfo(out perf, perf.cb);
        Assert(
            gotPerf && perf.PhysicalTotal.ToUInt64() > 0 && perf.PageSize.ToUInt64() == 4096UL,
            "Live Win32 GetPerformanceInfo returns valid physical RAM & 4KB page metrics");

        Assert(
            SystemBoostMath.IsProtectedProcessName("dwm") &&
            SystemBoostMath.IsProtectedProcessName("GhostDisplay.App.exe") &&
            SystemBoostMath.IsProtectedProcessName("NotchPixel") &&
            SystemBoostMath.IsProtectedProcessName("audiodg") &&
            SystemBoostMath.IsProtectedProcessName("SearchHost") &&
            !SystemBoostMath.IsProtectedFromMemoryTrim("SearchHost") &&
            SystemBoostMath.IsProtectedFromMemoryTrim("dwm") &&
            SystemBoostMath.IsProtectedFromMemoryTrim("NotchPixel") &&
            !SystemBoostMath.IsProtectedProcessName("firefox") &&
            !SystemBoostMath.IsProtectedProcessName("esrv"),
            "SystemBoostMath protects compositor, audio, NotchPixel, and GhostDisplay while unlocking dormant shell caches for cold memory trims");

        Assert(
            SystemBoostMath.IsProtectedProcessName("Taskmgr") &&
            SystemBoostMath.IsProtectedFromMemoryTrim("svchost") &&
            SystemBoostMath.IsProtectedFromMemoryTrim("Taskmgr") &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("svchost", 502, 999, "Antigravity", 120L * 1024 * 1024, 300, false, forceManual: true) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("Taskmgr", 503, 999, "Antigravity", 120L * 1024 * 1024, 300, false, forceManual: true) &&
            !SystemBoostMath.IsProtectedFromMemoryTrim("RuntimeBroker") &&
            !SystemBloatCleanerService.IsCuratedBloatService("DPS"),
            "SystemBoostMath protects svchost/Taskmgr from trims, preserves RuntimeBroker trimming, and excludes DPS from bloat stopping");

        Assert(
            !SystemBoostMath.ShouldTrimBackgroundProcess("dwm", 500, 999, "Antigravity", 300L * 1024 * 1024, 300, false, forceManual: true) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("NotchPixel", 501, 999, "Antigravity", 120L * 1024 * 1024, 300, false, forceManual: true) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("firefox", 101, 101, "firefox", 300L * 1024 * 1024, 300, false, forceManual: true) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("firefox", 101, 202, "firefox", 250L * 1024 * 1024, 300, false, forceManual: false) &&
            SystemBoostMath.ShouldTrimBackgroundProcess("firefox", 101, 202, "firefox", 220L * 1024 * 1024, 120, false, forceManual: true) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("Notepad", 101, 202, "Notepad", 64L * 1024 * 1024, 300, false, forceManual: false) &&
            SystemBoostMath.ShouldTrimBackgroundProcess("SearchHost", 601, 202, "firefox", 120L * 1024 * 1024, 120, false, forceManual: false) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("esrv", 303, 202, "firefox", 300L * 1024 * 1024, 300, true, forceManual: true) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("esrv", 303, 202, "firefox", 18L * 1024 * 1024, 120, false, forceManual: false) &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("esrv", 303, 202, "firefox", 64L * 1024 * 1024, 30, false, forceManual: false) &&
            SystemBoostMath.ShouldTrimBackgroundProcess("esrv", 303, 202, "firefox", 32L * 1024 * 1024, 60, false, forceManual: false),
            "SystemBoostMath.ShouldTrimBackgroundProcess shields active PID, dwm, NotchPixel, and games while allowing >=24MB/45s auto trims and >=180MB manual child trims");

        Assert(
            !SystemBoostMath.ShouldApplyEcoQoS("dwm", 500, 202, "firefox", 25.0, 120, isKnownHog: false, isFullscreenGame: false) &&
            !SystemBoostMath.ShouldApplyEcoQoS("firefox", 101, 202, "firefox", 25.0, 120, isKnownHog: false, isFullscreenGame: false) &&
            SystemBoostMath.ShouldApplyEcoQoS("MSI_TraceFPS", 404, 202, "firefox", 0.5, 30, isKnownHog: SystemBoostMath.IsKnownBackgroundHogName("MSI_TraceFPS"), isFullscreenGame: true) &&
            !SystemBoostMath.ShouldApplyEcoQoS("RandomApp", 405, 202, "firefox", 3.5, 30, isKnownHog: false, isFullscreenGame: false) &&
            SystemBoostMath.ShouldApplyEcoQoS("RandomApp", 405, 202, "firefox", 6.0, 30, isKnownHog: false, isFullscreenGame: false) &&
            !SystemBoostMath.ShouldApplyEcoQoS("RandomApp", 405, 202, "firefox", 10.0, 30, isKnownHog: false, isFullscreenGame: true),
            "SystemBoostMath.ShouldApplyEcoQoS throttles MSI_TraceFPS and sustained >=5% CPU background burners while shielding focus families and games");

        Assert(
            !SystemBoostMath.ShouldTriggerAutoReclaim(90, 500, 82, nowMs: 20_000, lastAutoReclaimMs: 1_000) &&
            !SystemBoostMath.ShouldTriggerAutoReclaim(80, 750, 82, nowMs: 200_000, lastAutoReclaimMs: 1_000) &&
            SystemBoostMath.ShouldTriggerAutoReclaim(82, 1300, 82, nowMs: 200_000, lastAutoReclaimMs: 1_000) &&
            SystemBoostMath.ShouldTriggerAutoReclaim(62, 1800, 62, nowMs: 200_000, lastAutoReclaimMs: 1_000) &&
            SystemBoostMath.ShouldTriggerAutoReclaim(70, 580, 82, nowMs: 200_000, lastAutoReclaimMs: 1_000) &&
            SystemBoostMath.ShouldAllowLowPriorityStandbyPurge(82, 1400, 82) &&
            SystemBoostMath.ShouldAllowLowPriorityStandbyPurge(62, 1800, 62) &&
            !SystemBoostMath.ShouldAllowLowPriorityStandbyPurge(75, 1600, 82),
            "SystemBoostMath honors 50-95% threshold, 120s cooldown, <650MB pressure gate, and low-priority standby purge gate");

        Assert(
            SystemBoostMath.ShouldApplyHardRamCap("SearchHost", 300, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 42.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out int tightCap) &&
            tightCap == 0 &&
            SystemBoostMath.ShouldApplyHardRamCap("Discord", 301, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 68.0, cpuPercent: 0.1, secondsSinceForeground: 90, pageFaultsPerSec: 5.0, out int wideCap) &&
            wideCap == 0 &&
            !SystemBoostMath.ShouldApplyHardRamCap("nvcontainer", 302, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("ShellHost", 303, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("ShellExperienceHost", 304, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("LockApp", 305, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("warp-svc", 306, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("tailscaled", 307, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("msedgewebview2", 308, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("NotchPixel", 309, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("argus-admin", 310, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("FPilot", 311, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 120.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("Discord", 312, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 68.0, cpuPercent: 0.5, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("SearchHost", 313, isForegroundTree: true, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: false, workingSetMb: 68.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _) &&
            !SystemBoostMath.ShouldApplyHardRamCap("SearchHost", 314, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, isFullscreenGame: true, workingSetMb: 68.0, cpuPercent: 0.0, secondsSinceForeground: 90, pageFaultsPerSec: 0.0, out _),
            "SystemBoostMath.ShouldApplyHardRamCap strictly soft-trims only idle allowlisted apps while excluding drivers, shell hosts, NotchPixel, active CPU, foreground, and fullscreen games");

        Assert(
            MirrorCopyMath.ComputeCursorDirtyRect(500, 400, 4, 4, 32, 32, 1920, 1080, out int cl, out int ct, out int cr, out int cb) &&
            cl == 495 && ct == 395 && cr == 529 && cb == 429 &&
            MirrorCopyMath.ComputeCursorDirtyRect(0, 0, 2, 2, 32, 32, 1920, 1080, out int el, out int et, out int er, out int eb) &&
            el == 0 && et == 0 && er == 31 && eb == 31 &&
            !MirrorCopyMath.ComputeCursorDirtyRect(-100, -100, 0, 0, 32, 32, 1920, 1080, out _, out _, out _, out _),
            "MirrorCopyMath.ComputeCursorDirtyRect adds 1px safety margin, clamps screen edges, and rejects off-screen cursors");

        Assert(
            MirrorCopyMath.ShouldUsePartialPresent(0, exactMatch: true, unionRectCount: 2, totalUnionPixels: 4608, 1920, 1080) &&
            !MirrorCopyMath.ShouldUsePartialPresent(1, exactMatch: true, unionRectCount: 2, totalUnionPixels: 4608, 1920, 1080) &&
            !MirrorCopyMath.ShouldUsePartialPresent(0, exactMatch: true, unionRectCount: 25, totalUnionPixels: 4608, 1920, 1080) &&
            !MirrorCopyMath.ShouldUsePartialPresent(0, exactMatch: true, unionRectCount: 2, totalUnionPixels: 900_000, 1920, 1080),
            "MirrorCopyMath.ShouldUsePartialPresent enforces 2-buffer countdown, <=24 rects, and <40% screen area threshold");

        Assert(
            SystemBoostMath.IsConflictingMemoryCleanerName(@"C:\Program Files\Mem Reduct\memreduct.exe") &&
            SystemBoostMath.IsConflictingMemoryCleanerName("MemX") &&
            SystemBoostMath.IsConflictingMemoryCleanerName("Intelligent Standby List Cleaner ISLC") &&
            !SystemBoostMath.IsConflictingMemoryCleanerName("Process Hacker 2.39") &&
            !SystemBoostMath.IsConflictingMemoryCleanerName("GhostDisplay.App"),
            "SystemBoostMath.IsConflictingMemoryCleanerName flags Mem Reduct/MemX/ISLC and ignores Process Hacker & GhostDisplay");

        Assert(
            Math.Abs(SystemBoostMath.ComputeReclaimedMb(1000L * 1024 * 1024, 1256L * 1024 * 1024, 1024) - 256.0) < 0.05 &&
            Math.Abs(SystemBoostMath.ComputeReclaimedMb(1000L * 1024 * 1024, 1000L * 1024 * 1024, 25600) - 100.0) < 0.05,
            "SystemBoostMath.ComputeReclaimedMb accurately reports free-RAM delta and combined pages");

        var defSettings = new AppSettings();
        Assert(
            defSettings.EnableHardRamCaps &&
            defSettings.EnableOsMemoryOptimization &&
            defSettings.EnableCpuGovernor &&
            defSettings.MemoryTrimThresholdPercent == 62,
            "AppSettings defaults EnableHardRamCaps, EnableOsMemoryOptimization, EnableCpuGovernor to true and threshold to 62%");

        var boostSettings = new AppSettings
        {
            EnableMemoryGovernor = false,
            MemoryTrimThresholdPercent = 88,
            EnableHardRamCaps = false,
            EnableOsMemoryOptimization = false,
            EnableCpuGovernor = false,
            EnableForegroundBoost = false,
            AutoTrimHiddenSelf = false
        };
        var clonedBoost = boostSettings.Clone();
        Assert(
            !clonedBoost.EnableMemoryGovernor &&
            clonedBoost.MemoryTrimThresholdPercent == 88 &&
            !clonedBoost.EnableHardRamCaps &&
            !clonedBoost.EnableOsMemoryOptimization &&
            !clonedBoost.EnableCpuGovernor &&
            !clonedBoost.EnableForegroundBoost &&
            !clonedBoost.AutoTrimHiddenSelf,
            "AppSettings.Clone preserves all Boost RAM & CPU governor settings");
    }

    private static void TestZeroWarpCursorOverlayAndBridge()
    {
        Assert(
            Marshal.SizeOf<Win32Native.INPUT>() == 40 &&
            Marshal.SizeOf<Win32Native.CURSORINFO>() == 24,
            "Win32 INPUT (40B) and CURSORINFO (24B) match exact x64 ABI sizes");

        static int CountVisiblePixels(CursorSprite sprite)
        {
            int count = 0;
            for (int i = 3; i < sprite.PremultipliedBgra.Length; i += 4)
            {
                if (sprite.PremultipliedBgra[i] > 0) count++;
            }
            return count;
        }

        IntPtr hArrow = Win32Native.LoadCursorW(IntPtr.Zero, (IntPtr)Win32Native.IDC_ARROW);
        IntPtr hIbeam = Win32Native.LoadCursorW(IntPtr.Zero, (IntPtr)Win32Native.IDC_IBEAM);
        IntPtr hHand = Win32Native.LoadCursorW(IntPtr.Zero, (IntPtr)Win32Native.IDC_HAND);

        bool gotArrow = Win32CursorIconExtractor.TryExtract(hArrow, out var arrowSprite);
        bool gotIbeam = Win32CursorIconExtractor.TryExtract(hIbeam, out var ibeamSprite);
        bool gotHand = Win32CursorIconExtractor.TryExtract(hHand, out var handSprite);

        Assert(
            gotArrow && arrowSprite.Width > 0 && arrowSprite.Height > 0 && CountVisiblePixels(arrowSprite) >= 20 &&
            gotIbeam && ibeamSprite.Width > 0 && ibeamSprite.Height > 0 && CountVisiblePixels(ibeamSprite) >= 20 &&
            gotHand && handSprite.Width > 0 && handSprite.Height > 0 && CountVisiblePixels(handSprite) >= 20,
            "Win32CursorIconExtractor extracts IDC_ARROW, IDC_IBEAM, and IDC_HAND cursors with >= 20 opaque pixels");

        var v1 = new MonitorRect(0, 0, 1920, 1080);
        var p1 = new MonitorRect(3286, 0, 1920, 1080);
        var pillRect = new MonitorRect(4140, 0, 212, 42);
        var collapsedPill = new[]
        {
            GlassBridgeMath.BuildBridgedRegion(new IntPtr(0x1111), pillRect, v1, p1, 100u, isInteractive: false)
        };

        bool hitCollapsedPill = GlassBridgeMath.TryResolveCursorOverlayRegion(
            960, 20, collapsedPill, out var matchedCollapsed, out int physCollapsedX, out int physCollapsedY);
        bool missBelowPill = !GlassBridgeMath.TryResolveCursorOverlayRegion(
            960, 200, collapsedPill, out _, out _, out _);

        Assert(
            hitCollapsedPill && matchedCollapsed.Hwnd == new IntPtr(0x1111) &&
            physCollapsedX == 4246 && physCollapsedY == 20 && missBelowPill,
            "TryResolveCursorOverlayRegion matches collapsed Glass pill (Y=20) and skips desktop far below (Y=200)");

        var notchRect = new MonitorRect(4018, 0, 456, 302);
        var tallClickThroughHud = new[]
        {
            GlassBridgeMath.BuildBridgedRegion(new IntPtr(0x3333), new MonitorRect(3386, 600, 400, 320), v1, p1, 102u, isInteractive: false)
        };
        Assert(
            GlassBridgeMath.TryResolveCursorOverlayRegion(300, 880, tallClickThroughHud, out _, out int tallPx, out int tallPy) &&
            tallPx == 3586 && tallPy == 880,
            "TryResolveCursorOverlayRegion supports tall/bottom-docked Glass overlays past Y+80");

        var expandedNotch = new[]
        {
            GlassBridgeMath.BuildBridgedRegion(new IntPtr(0x1111), notchRect, v1, p1, 100u, isInteractive: true)
        };
        bool hitExpandedCard = GlassBridgeMath.TryResolveCursorOverlayRegion(
            960, 200, expandedNotch, out var matchedExpanded, out int physExpandedX, out int physExpandedY);
        bool keepPhysicalDuringClick = GlassBridgeMath.TryResolveCursorOverlayRegion(
            4246, 200, expandedNotch, out _, out int physClickX, out int physClickY);

        Assert(
            hitExpandedCard && matchedExpanded.IsInteractive && physExpandedX == 4246 && physExpandedY == 200 &&
            keepPhysicalDuringClick && physClickX == 4246 && physClickY == 200,
            "TryResolveCursorOverlayRegion covers full 456x302 expanded NotchPixel and preserves physical click coordinates");

        using (var overlay = new GlassCursorOverlay())
        {
            overlay.Start();
            overlay.UpdateRegions(expandedNotch);
            overlay.NotifyCursorMoved();
            Assert(!overlay.IsShowingOnMonitor(new MonitorRect(99999, 0, 100, 100)),
                "GlassCursorOverlay starts, updates regions, and disposes cleanly");
            overlay.Stop();
        }

        Assert(
            GlassCursorOverlay.SelectSafeFallbackCursor(hHand, cursorIsOnPhysical: false, hArrow) == hArrow &&
            GlassCursorOverlay.SelectSafeFallbackCursor(hHand, cursorIsOnPhysical: true, hArrow) == hHand &&
            GlassCursorOverlay.SelectSafeFallbackCursor(IntPtr.Zero, cursorIsOnPhysical: true, hArrow) == hArrow,
            "GlassCursorOverlay.SelectSafeFallbackCursor prevents virtual-monitor IDC_HAND self-latching after physical click warps");

        var rebindNeeded = new DriverStatus
        {
            DriverInstalled = true,
            TargetDgpuName = "NVIDIA GeForce RTX 4050 Laptop GPU",
            IgpuBoundVddCount = 1
        };
        var rebindClean = new DriverStatus
        {
            DriverInstalled = true,
            TargetDgpuName = "NVIDIA GeForce RTX 4050 Laptop GPU",
            IgpuBoundVddCount = 0
        };
        Assert(
            rebindNeeded.NeedsAdapterRebind && !rebindClean.NeedsAdapterRebind,
            "DriverStatus.NeedsAdapterRebind flags iGPU-bound MttVDD adapters");

        const string sampleAppxManifest = """
        <?xml version="1.0" encoding="utf-8"?>
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
          <Identity Name="KOREINDUSTRIES.NotchPixel" Publisher="CN=Test" Version="0.5.126.0" />
          <Applications>
            <Application Id="NotchPixel" Executable="NotchPixel.exe" EntryPoint="Windows.FullTrustApplication" />
          </Applications>
        </Package>
        """;
        bool gotAumid = GpuPreferenceMath.TryBuildMsixAumidKey(
            @"C:\Program Files\WindowsApps\KOREINDUSTRIES.NotchPixel_0.5.126.0_x64__qgfctd1hmk5vm\NotchPixel.exe",
            sampleAppxManifest,
            out string parsedAumid);
        Assert(
            gotAumid && parsedAumid == "KOREINDUSTRIES.NotchPixel_qgfctd1hmk5vm!NotchPixel",
            "GpuPreferenceMath.TryBuildMsixAumidKey builds exact Windows Store AUMID key for NotchPixel");
    }

    private static void TestUniversalGlassCursorAndBoostGovernor()
    {
        Assert(
            GlassCursorClassificationMath.ClassifyControl(50000, false, false, false, false, false, false, "Button", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50005, false, false, false, false, false, false, "Hyperlink", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50015, false, false, false, false, false, false, "Slider", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50019, false, false, false, false, false, false, "TabItem", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50011, false, false, false, false, false, false, "MenuItem", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50020, true, false, false, false, false, false, "TextBlock", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50020, false, false, false, false, false, false, "ToggleSwitch", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50020, false, false, false, false, false, false, "RadioButton", null) == GlassCursorKind.Hand &&
            GlassCursorClassificationMath.ClassifyControl(50004, false, false, false, false, false, true, "TextBox", null) == GlassCursorKind.IBeam &&
            GlassCursorClassificationMath.ClassifyControl(50030, false, false, false, false, false, false, "Chrome_RenderWidgetHostHWND", null) == GlassCursorKind.Default &&
            GlassCursorClassificationMath.ClassifyControl(50020, false, false, false, false, false, false, "TextBlock", null) == GlassCursorKind.Default,
            "GlassCursorClassificationMath distinguishes clickable buttons/links/toggles/menus (Hand), editable inputs (IBeam), and static surfaces (Default)");

        Assert(
            BoostGovernorMath.ComputeNextAutoReclaimCooldownSeconds(60.0, 0.0, 360) == 180 &&
            BoostGovernorMath.ComputeNextAutoReclaimCooldownSeconds(60.0, 0.0, 360, ramReboundedAboveThreshold: true) == 720 &&
            BoostGovernorMath.ComputeNextAutoReclaimCooldownSeconds(60.0, 0.0, 1200, ramReboundedAboveThreshold: true) == 1800 &&
            BoostGovernorMath.ComputeNextAutoReclaimCooldownSeconds(0.1, 0.0, 180) == 360 &&
            BoostGovernorMath.ComputeNextAutoReclaimCooldownSeconds(10.0, 5.0, 360) == 600 &&
            BoostGovernorMath.ComputeNextAutoReclaimCooldownSeconds(10.0, 5.0, 600) == 600,
            "BoostGovernorMath backs off Auto Pressure Reclaim up to 1800s when RAM rebounds and 600s when yield < 48 MB");

        Assert(
            BoostGovernorMath.ShouldResetAutoReclaimBackoff(80, 79, availRamGb: 0.50) &&
            BoostGovernorMath.ShouldResetAutoReclaimBackoff(85, 80, availRamGb: 1.50) &&
            !BoostGovernorMath.ShouldResetAutoReclaimBackoff(82, 80, availRamGb: 1.40),
            "BoostGovernorMath resets reclaim backoff when memory spikes +4% or free RAM drops below 0.65 GB");

        Assert(
            BoostGovernorMath.ShouldThrottleBackgroundGpuProcess(20.0, 3, isForeground: false, isProtected: false, isGame: false) &&
            !BoostGovernorMath.ShouldThrottleBackgroundGpuProcess(20.0, 2, isForeground: false, isProtected: false, isGame: false) &&
            !BoostGovernorMath.ShouldThrottleBackgroundGpuProcess(20.0, 5, isForeground: true, isProtected: false, isGame: false) &&
            !BoostGovernorMath.ShouldThrottleBackgroundGpuProcess(20.0, 5, isForeground: false, isProtected: true, isGame: false) &&
            !BoostGovernorMath.ShouldThrottleBackgroundGpuProcess(20.0, 5, isForeground: false, isProtected: false, isGame: true),
            "BoostGovernorMath throttles unfocused sustained >=12% GPU burners while protecting foreground, system, and games");

        Assert(
            BoostGovernorMath.ShouldTriggerPostLoadCliffReclaim(7.2, 6.5) &&
            !BoostGovernorMath.ShouldTriggerPostLoadCliffReclaim(7.0, 6.7),
            "BoostGovernorMath detects >=0.60 GB post-app exit RAM drops for quiet page combining");

        var interactive = new[] { new MonitorRect(0, 0, 1920, 1080), new MonitorRect(1920, 0, 1366, 768) };
        var parked = new[] { new MonitorRect(3286, 0, 1920, 1080), new MonitorRect(5206, 0, 1366, 768) };
        Assert(
            BoostGovernorMath.ClassifyWallpaperWindowAction(new MonitorRect(3286, 0, 1920, 1080), interactive, parked) == BoostGovernorMath.ParkedWallpaperAction.HideWindow &&
            BoostGovernorMath.ClassifyWallpaperWindowAction(new MonitorRect(0, 0, 6572, 1080), interactive, parked) == BoostGovernorMath.ParkedWallpaperAction.ClipToInteractive &&
            BoostGovernorMath.ClassifyWallpaperWindowAction(new MonitorRect(0, 0, 1920, 1080), interactive, parked) == BoostGovernorMath.ParkedWallpaperAction.None,
            "BoostGovernorMath hides parked-only wallpaper surfaces and clips spanned wallpaper hosts to interactive screens");

        var autoSettings = new AppSettings
        {
            AutoOptimizeOnEngage = false,
            EnableBackgroundGpuGovernor = false,
            EnableAutonomousSchedule = false,
            EnableSmartNotifications = false
        };
        var clonedAuto = autoSettings.Clone();
        Assert(
            !clonedAuto.AutoOptimizeOnEngage &&
            !clonedAuto.EnableBackgroundGpuGovernor &&
            !clonedAuto.EnableAutonomousSchedule &&
            !clonedAuto.EnableSmartNotifications,
            "AppSettings.Clone preserves AutoOptimizeOnEngage, BackgroundGpuGovernor, AutonomousSchedule, and SmartNotifications");

        Assert(
            Marshal.SizeOf<Win32Native.THREAD_POWER_THROTTLING_STATE>() == 12 &&
            Marshal.SizeOf<Win32Native.LASTINPUTINFO>() == 8,
            "Win32 THREAD_POWER_THROTTLING_STATE (12B) and LASTINPUTINFO (8B) match exact x64 ABI sizes");

        const string wallpaperRunJson = """
        {
          "UserProfile": {
            "general": {
              "browser": {
                "playbackfullscreen": "run"
              }
            }
          }
        }
        """;
        const string wallpaperPauseJson = """
        {
          "UserProfile": {
            "general": {
              "browser": {
                "playbackfullscreen": "pause"
              }
            }
          }
        }
        """;
        Assert(
            BoostGovernorMath.HasJsonStringProperty(wallpaperRunJson, "playbackfullscreen", "run") &&
            !BoostGovernorMath.HasJsonStringProperty(wallpaperPauseJson, "playbackfullscreen", "run") &&
            !BoostGovernorMath.HasJsonStringProperty("{ invalid", "playbackfullscreen", "run"),
            "BoostGovernorMath.HasJsonStringProperty detects 4-level nested Wallpaper Engine playbackfullscreen='run'");
    }

    private static void TestPortalLatchAndWallpaperParser()
    {
        var v1 = new MonitorRect(0, 0, 1920, 1080);
        var p1 = new MonitorRect(3286, 0, 1920, 1080);
        var v2 = new MonitorRect(1920, 0, 1366, 768);
        var interactiveBounds = new[] { v1, v2 };

        var collapsedNotch = GlassBridgeMath.BuildBridgedRegion(
            new IntPtr(0x1111),
            new MonitorRect(4018, 0, 456, 302),
            v1,
            p1,
            28244u,
            isInteractive: false);

        var wakeZone = PortalLatchMath.ComputeWakeEntryRect(collapsedNotch);
        Assert(
            wakeZone == new MonitorRect(732, 0, 456, 48) &&
            wakeZone.Contains(756, 13) &&
            wakeZone.Contains(900, 18) &&
            !wakeZone.Contains(756, 75),
            "PortalLatchMath wakes collapsed top notch across its full 456x48 bar (including left icon 756,13) while leaving browser inputs below untouched");

        var settingsWindow = GlassBridgeMath.BuildBridgedRegion(
            new IntPtr(0x2222),
            new MonitorRect(3846, 170, 800, 740),
            v1,
            p1,
            28244u,
            isInteractive: true);
        Assert(
            PortalLatchMath.ComputeWakeEntryRect(settingsWindow) == new MonitorRect(560, 170, 800, 740),
            "PortalLatchMath grants full 800x740 wake rect to interactive bridged Glass windows");

        Assert(
            PortalLatchMath.ShouldStayLatchedOnPhysical(4200, -2, collapsedNotch.PhysicalTarget, p1, false, false, 50, false) &&
            PortalLatchMath.ShouldStayLatchedOnPhysical(4200, 18, collapsedNotch.PhysicalTarget, p1, false, false, 120, false) &&
            !PortalLatchMath.ShouldStayLatchedOnPhysical(4200, 150, collapsedNotch.PhysicalTarget, p1, false, false, 500, true) &&
            PortalLatchMath.ShouldStayLatchedOnPhysical(4200, 200, collapsedNotch.PhysicalTarget, p1, true, false, 900, true) &&
            !PortalLatchMath.ShouldStayLatchedOnPhysical(4200, 320, collapsedNotch.PhysicalTarget, p1, true, false, 900, false),
            "PortalLatchMath latches top bezel & 450ms expand grace, unlatches static click-through overlays, and exits below expanded card");

        var exitFromPhysical = PortalLatchMath.MapPhysicalExitToVirtual(4150, 320, collapsedNotch, interactiveBounds);
        var noDoubleSubVirtual = PortalLatchMath.MapPhysicalExitToVirtual(864, 320, collapsedNotch, interactiveBounds);
        Assert(
            exitFromPhysical == (864, 320) && noDoubleSubVirtual == (864, 320),
            "PortalLatchMath maps physical exit (4150,320) to V1 (864,320) and never double-subtracts already-virtual coordinates");

        const string sampleWallpaperConfig = """
        {
          "TestUser": {
            "general": {
              "user": {
                "monitormap": {
                  "//?/DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 0,
                    "timestamp": 1795266949
                  },
                  "//?/DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 1,
                    "timestamp": 1795266949
                  },
                  "//?/DISPLAY#MTT1337#1&28a6823a&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 2,
                    "timestamp": 1795441125
                  },
                  "//?/DISPLAY#MTT1337#1&15ecd195&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 3,
                    "timestamp": 1795464810
                  }
                }
              },
              "wallpaperconfig": {
                "selectedwallpapers": {
                  "Monitor0": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg" },
                  "Monitor1": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3499970162/scene.pkg" },
                  "Monitor2": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3657878074/scene.pkg" },
                  "Monitor3": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg" }
                }
              },
              "wallpaperconfigrecent": {
                "selectedwallpapers": {
                  "Monitor0": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/STALE_RECENT/scene.pkg" },
                  "Monitor1": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/STALE_RECENT/scene.pkg" }
                }
              }
            }
          }
        }
        """;

        var parkedEntries = WallpaperConfigParser.ParseMonitorLocationsAndWallpapers(
            sampleWallpaperConfig,
            new[]
            {
                @"\\?\DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                @"\\?\DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
            },
            new[]
            {
                @"\\?\DISPLAY#MTT1337#1&15ecd195&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                @"\\?\DISPLAY#MTT1337#1&28a6823a&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
            });

        Assert(
            parkedEntries.Count == 2 &&
            parkedEntries[0].Location == 0 &&
            parkedEntries[0].WallpaperFile.Contains("3242549151/scene.pkg") &&
            parkedEntries[1].Location == 1 &&
            parkedEntries[1].WallpaperFile.Contains("3499970162/scene.pkg"),
            "WallpaperConfigParser resolves parked Monitor0/Monitor1 scene paths while excluding virtual MTT1337 monitors");

        var syncEntries = WallpaperConfigParser.ParseVirtualSyncEntries(
            sampleWallpaperConfig,
            new[]
            {
                (
                    @"\\?\DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                    @"\\?\DISPLAY#MTT1337#1&15ecd195&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
                ),
                (
                    @"\\?\DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                    @"\\?\DISPLAY#MTT1337#1&28a6823a&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
                )
            });

        Assert(
            syncEntries.Count == 1 &&
            syncEntries[0].VirtualLocation == 2 &&
            syncEntries[0].DesiredWallpaperFile.Contains("3499970162/scene.pkg"),
            "WallpaperConfigParser.ParseVirtualSyncEntries aligns virtual Monitor2 to paired SAM06A3 Monitor1 scene and skips already-matching Monitor3");

        Assert(
            WallpaperConfigParser.AreAllMonitorsOccluded(
                new[] { v1, v2 },
                new[] { new MonitorRect(0, 0, 1920, 1032), new MonitorRect(1920, 0, 1366, 720) }) &&
            !WallpaperConfigParser.AreAllMonitorsOccluded(
                new[] { v1, v2 },
                new[] { new MonitorRect(0, 0, 1920, 1032) }) &&
            !WallpaperConfigParser.AreAllMonitorsOccluded(
                new[] { v1, v2 },
                Array.Empty<MonitorRect>()),
            "WallpaperConfigParser.AreAllMonitorsOccluded detects full desktop occlusion across all interactive screens");

        string resolvedProjectJson = WallpaperConfigParser.ResolveCliWallpaperFile(
            "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg",
            fileExists: p => p.EndsWith("\\3513326485\\project.json", StringComparison.OrdinalIgnoreCase));
        string resolvedVideo = WallpaperConfigParser.ResolveCliWallpaperFile(
            "D:/Media/loop.mp4",
            fileExists: _ => false);
        Assert(
            resolvedProjectJson.Equals(@"C:\Desktop\Wallpaper engine\projects\myprojects\3513326485\project.json", StringComparison.OrdinalIgnoreCase) &&
            resolvedVideo.Equals(@"D:\Media\loop.mp4", StringComparison.OrdinalIgnoreCase),
            "WallpaperConfigParser.ResolveCliWallpaperFile upgrades scene.pkg to sibling project.json when present and preserves direct video/image paths");

        string closedParkedConfigJson = """
        {
          "testuser": {
            "general": {
              "user": {
                "monitormap": {
                  "//?/DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 0,
                    "timestamp": 1795266949
                  },
                  "//?/DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 1,
                    "timestamp": 1795266949
                  },
                  "//?/DISPLAY#MTT1337#1&28a6823a&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 2,
                    "timestamp": 1795441125
                  },
                  "//?/DISPLAY#MTT1337#1&15ecd195&4&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 3,
                    "timestamp": 1796170866
                  }
                }
              },
              "wallpaperconfig": {
                "selectedwallpapers": {
                  "Monitor2": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/project.json" }
                }
              }
            }
          }
        }
        """;

        var backupWallpapers = new Dictionary<int, string>
        {
            [0] = "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg",
            [1] = "C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg"
        };
        var pass2SyncEntries = WallpaperConfigParser.ParseVirtualSyncEntries(
            closedParkedConfigJson,
            new[]
            {
                (
                    @"\\?\DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                    @"\\?\DISPLAY#MTT1337#1&28a6823a&4&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
                ),
                (
                    @"\\?\DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                    @"\\?\DISPLAY#MTT1337#1&15ecd195&5&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
                )
            },
            backupWallpapers);

        Assert(
            pass2SyncEntries.Count == 1 &&
            pass2SyncEntries[0].VirtualLocation == 3 &&
            pass2SyncEntries[0].DesiredWallpaperFile.Contains("3242549151/scene.pkg"),
            "WallpaperConfigParser disambiguates dual MTT1337 instance prefixes, skips matching project.json/scene.pkg pairs, and uses backup fallback on Pass 2");

        string propsConfigJson = """
        {
          "testuser": {
            "general": {
              "user": {
                "monitormap": {
                  "//?/DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 0,
                    "timestamp": 1795266949
                  },
                  "//?/DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 1,
                    "timestamp": 1795266949
                  },
                  "//?/DISPLAY#MTT1337#1&28a6823a&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 2,
                    "timestamp": 1795441125
                  },
                  "//?/DISPLAY#MTT1337#1&15ecd195&4&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": {
                    "location": 3,
                    "timestamp": 1796170866
                  }
                },
                "usermonitors": {
                  "Monitor0": { "videoaudiooutput": false },
                  "Monitor1": { "videoaudiooutput": false }
                }
              },
              "wallpaperconfig": {
                "selectedwallpapers": {
                  "Monitor2": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/project.json" }
                }
              }
            },
            "wproperties": {
              "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg": {
                "Monitor0": {
                  "volume": 0,
                  "wcc_v": "k23_b",
                  "wec_e": true,
                  "wec_sa": 100
                }
              }
            }
          }
        }
        """;

        var propSyncEntries = WallpaperConfigParser.ParseVirtualPropertySyncEntries(
            propsConfigJson,
            new[]
            {
                (
                    @"\\?\DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                    @"\\?\DISPLAY#MTT1337#1&28a6823a&4&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
                ),
                (
                    @"\\?\DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                    @"\\?\DISPLAY#MTT1337#1&15ecd195&5&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
                )
            },
            backupWallpapers);

        Assert(
            propSyncEntries.Count == 2 &&
            propSyncEntries[0].VirtualLocation == 2 &&
            propSyncEntries[0].PropertiesJson.Contains("\"wcc_v\":\"k23_b\"", StringComparison.Ordinal) &&
            propSyncEntries[0].PropertiesJson.Contains("\"wec_sa\":100", StringComparison.Ordinal) &&
            propSyncEntries[0].PropertiesJson.Contains("\"videoaudiooutput\":false", StringComparison.Ordinal) &&
            propSyncEntries[1].VirtualLocation == 3 &&
            propSyncEntries[1].PropertiesJson.Contains("\"videoaudiooutput\":false", StringComparison.Ordinal) &&
            propSyncEntries[1].PropertiesJson.Contains("\"volume\":0", StringComparison.Ordinal),
            "WallpaperConfigParser.ParseVirtualPropertySyncEntries transfers wproperties color/audio overrides and usermonitors mute settings to virtual screens");
    }

    private sealed class NativeCursorProbeTestForm : System.Windows.Forms.Form
    {
        private readonly IntPtr _arrow;
        private readonly IntPtr _hand;
        private readonly IntPtr _ibeam;
        private IntPtr _desired;

        public NativeCursorProbeTestForm(IntPtr arrow, IntPtr hand, IntPtr ibeam)
        {
            _arrow = arrow;
            _hand = hand;
            _ibeam = ibeam;
            _desired = arrow;
            AutoScaleMode = System.Windows.Forms.AutoScaleMode.None;
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
            StartPosition = System.Windows.Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
            Opacity = 0.01;
            Bounds = new System.Drawing.Rectangle(-3000, 0, 120, 50);
        }

        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref System.Windows.Forms.Message m)
        {
            if (m.Msg == Win32Native.WM_NCHITTEST)
            {
                int sx = unchecked((short)((long)m.LParam & 0xFFFF));
                int cx = sx - (-3000);
                m.Result = new IntPtr(cx >= 105 ? -1 : 1);
                return;
            }

            if (m.Msg == Win32Native.WM_MOUSEMOVE)
            {
                int cx = unchecked((short)((long)m.LParam & 0xFFFF));
                _desired = cx < 40 ? _arrow : (cx < 80 ? _hand : _ibeam);
                m.Result = IntPtr.Zero;
                return;
            }

            if (m.Msg == Win32Native.WM_SETCURSOR)
            {
                Win32Native.SetCursor(_desired);
                m.Result = new IntPtr(1);
                return;
            }

            base.WndProc(ref m);
        }
    }

    private static void TestNativeCursorProbe()
    {
        Win32Native.PeekMessageW(out _, IntPtr.Zero, 0, 0, Win32Native.PM_NOREMOVE);
        IntPtr hArrow = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_ARROW));
        IntPtr hHand = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_HAND));
        IntPtr hIBeam = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_IBEAM));

        IntPtr hwnd = IntPtr.Zero;
        NativeCursorProbeTestForm? form = null;
        using var ready = new ManualResetEventSlim(false);
        var uiThread = new Thread(() =>
        {
            form = new NativeCursorProbeTestForm(hArrow, hHand, hIBeam);
            hwnd = form.Handle;
            form.Show();
            ready.Set();
            System.Windows.Forms.Application.Run(form);
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();

        bool initialized = ready.Wait(3000) && hwnd != IntPtr.Zero;
        IntPtr c1 = IntPtr.Zero, c2 = IntPtr.Zero, c3 = IntPtr.Zero;
        int err1 = 0, err2 = 0, err3 = 0;
        try
        {
            bool ok1 = initialized && Win32CursorProbe.TryProbeCursor(hwnd, -3000 + 15, 10, out c1, out err1);
            bool ok2 = initialized && Win32CursorProbe.TryProbeCursor(hwnd, -3000 + 60, 10, out c2, out err2);
            bool ok3 = initialized && Win32CursorProbe.TryProbeCursor(hwnd, -3000 + 100, 10, out c3, out err3);
            Assert(
                initialized && ok1 && ok2 && ok3 &&
                c1 == hArrow && c2 == hHand && c3 == hIBeam,
                $"Win32CursorProbe.TryProbeCursor resolves Arrow (0x{c1:X}), Hand (0x{c2:X}), and IBeam (0x{c3:X}) across Win32 STA threads (errs={err1}/{err2}/{err3})");

            int htIn = 0, htOut = 0;
            bool hitInside = initialized && Win32CursorProbe.TryHitTest(hwnd, -3000 + 60, 10, out htIn) && htIn == 1;
            bool hitTransparent = initialized && !Win32CursorProbe.TryHitTest(hwnd, -3000 + 110, 10, out htOut) && htOut == -1;
            Win32CursorProbe.TryProbeCursor(hwnd, -3000 + 60, 10, out _, out _, out bool probeHitInTrans);
            Win32CursorProbe.TryProbeCursor(hwnd, -3000 + 110, 10, out _, out _, out bool probeHitOutTrans);
            Assert(
                hitInside && hitTransparent && !probeHitInTrans && probeHitOutTrans,
                $"Win32CursorProbe.TryHitTest & TryProbeCursor distinguish HTCLIENT ({htIn}, trans={probeHitInTrans}) from HTTRANSPARENT ({htOut}, trans={probeHitOutTrans})");

            IntPtr hWait = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_WAIT));
            IntPtr hAppStart = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_APPSTARTING));
            Assert(
                Win32CursorProbe.IsDisallowedWaitCursor(hWait) &&
                Win32CursorProbe.IsDisallowedWaitCursor(hAppStart) &&
                !Win32CursorProbe.IsDisallowedWaitCursor(hArrow) &&
                !Win32CursorProbe.IsDisallowedWaitCursor(hHand),
                "Win32CursorProbe.IsDisallowedWaitCursor filters IDC_WAIT/IDC_APPSTARTING while allowing Arrow/Hand");

            var hybridStatus = new DriverStatus
            {
                DriverInstalled = true,
                IsHybridGpu = true,
                RequiredMonitorCount = 2,
                VddAdapterInstanceCount = 1
            };
            var discreteStatus = hybridStatus with { IsHybridGpu = false };
            var isolatedDualStatus = hybridStatus with { VddAdapterInstanceCount = 2 };
            var extraUnusedAdapterStatus = hybridStatus with { RequiredMonitorCount = 1, VddAdapterInstanceCount = 2 };
            Assert(
                hybridStatus.NeedsAdapterSplit &&
                discreteStatus.NeedsAdapterSplit &&
                !isolatedDualStatus.NeedsAdapterSplit &&
                !isolatedDualStatus.NeedsHybridAdapterMerge &&
                extraUnusedAdapterStatus.NeedsHybridAdapterMerge,
                "DriverStatus splits dual-monitor setups across isolated MTT adapters on all GPUs while merging only leftover adapters");
        }
        finally
        {
            if (form != null && !form.IsDisposed)
            {
                try { form.BeginInvoke(new Action(() => form.Close())); } catch { }
            }
            uiThread.Join(1500);
        }
    }

    private static void TestMirrorRecoveryAndRebindGuards()
    {
        var lockAction = MirrorRecoveryMath.DecideRecoveryAction(
            isDesktopAccessible: false,
            isAccessDenied: true,
            isInvalidCallOrDeviceError: false,
            consecutiveFailures: 20,
            failureSpanMs: 5000,
            hasPresentedValidFrame: true,
            startupElapsedMs: 5000);
        Assert(
            lockAction == MirrorRecoveryAction.WaitAccessDenied,
            "MirrorRecoveryMath waits cleanly on lock/UAC Secure Desktop without WGC fallback");

        var startupInvalidFallback = MirrorRecoveryMath.DecideRecoveryAction(
            isDesktopAccessible: true,
            isAccessDenied: false,
            isInvalidCallOrDeviceError: true,
            consecutiveFailures: 2,
            failureSpanMs: 100,
            hasPresentedValidFrame: false,
            startupElapsedMs: 250);
        Assert(
            startupInvalidFallback == MirrorRecoveryAction.FallbackToWgc,
            "MirrorRecoveryMath triggers WGC fallback immediately on repeated 0x887A0001 during startup");

        var startupStormFallback = MirrorRecoveryMath.DecideRecoveryAction(
            isDesktopAccessible: true,
            isAccessDenied: false,
            isInvalidCallOrDeviceError: false,
            consecutiveFailures: 5,
            failureSpanMs: 180,
            hasPresentedValidFrame: false,
            startupElapsedMs: 300);
        Assert(
            startupStormFallback == MirrorRecoveryAction.FallbackToWgc,
            "MirrorRecoveryMath triggers WGC fallback on startup ACCESS_LOST storm (5+ failures)");

        var midTransientRecreate = MirrorRecoveryMath.DecideRecoveryAction(
            isDesktopAccessible: true,
            isAccessDenied: false,
            isInvalidCallOrDeviceError: false,
            consecutiveFailures: 1,
            failureSpanMs: 0,
            hasPresentedValidFrame: true,
            startupElapsedMs: 10000);
        var midRebind = MirrorRecoveryMath.DecideRecoveryAction(
            isDesktopAccessible: true,
            isAccessDenied: false,
            isInvalidCallOrDeviceError: false,
            consecutiveFailures: 3,
            failureSpanMs: 150,
            hasPresentedValidFrame: true,
            startupElapsedMs: 10000);
        var midPersistentRebind = MirrorRecoveryMath.DecideRecoveryAction(
            isDesktopAccessible: true,
            isAccessDenied: false,
            isInvalidCallOrDeviceError: true,
            consecutiveFailures: 5,
            failureSpanMs: 400,
            hasPresentedValidFrame: true,
            startupElapsedMs: 10000);
        var midPersistentFallback = MirrorRecoveryMath.DecideRecoveryAction(
            isDesktopAccessible: true,
            isAccessDenied: false,
            isInvalidCallOrDeviceError: true,
            consecutiveFailures: 30,
            failureSpanMs: 4000,
            hasPresentedValidFrame: true,
            startupElapsedMs: 14000);
        Assert(
            midTransientRecreate == MirrorRecoveryAction.RecreateDuplication &&
            midRebind == MirrorRecoveryAction.RebindOutputAndDuplication &&
            midPersistentRebind == MirrorRecoveryAction.RebindOutputAndDuplication &&
            midPersistentFallback == MirrorRecoveryAction.FallbackToWgc,
            "MirrorRecoveryMath holds DXGI across brief mid-session resets and only falls back after sustained failure");

        Assert(
            MirrorRecoveryMath.HasStartupCaptureTimedOut(false, 1500, isDesktopAccessible: true) &&
            !MirrorRecoveryMath.HasStartupCaptureTimedOut(true, 1500, isDesktopAccessible: true) &&
            !MirrorRecoveryMath.HasStartupCaptureTimedOut(false, 1500, isDesktopAccessible: false),
            "MirrorRecoveryMath.HasStartupCaptureTimedOut fires only when unlocked and 0 frames presented");

        var singleIgpuRebind = new DriverStatus
        {
            DriverInstalled = true,
            TargetDgpuName = "NVIDIA GeForce RTX 4050 Laptop GPU",
            VddAdapterInstanceCount = 1,
            DistinctVddAdapterCount = 1,
            IgpuBoundVddCount = 1
        };
        var dualMixedRebind = singleIgpuRebind with
        {
            VddAdapterInstanceCount = 2,
            DistinctVddAdapterCount = 2,
            IgpuBoundVddCount = 1
        };
        var dualAllIgpuRebind = singleIgpuRebind with
        {
            VddAdapterInstanceCount = 2,
            DistinctVddAdapterCount = 2,
            IgpuBoundVddCount = 2
        };
        Assert(
            singleIgpuRebind.NeedsAdapterRebind &&
            dualMixedRebind.NeedsAdapterRebind &&
            dualAllIgpuRebind.NeedsAdapterRebind,
            "DriverStatus.NeedsAdapterRebind flags any iGPU-bound MttVDD adapter");

        var mixedVddCands = new[] { ("rtx0", true), ("igpu1", false) };
        var dualDgpuCands = new[] { ("rtx0", true), ("rtx1", true) };
        var allIgpuCands = new[] { ("igpu0", false), ("igpu1", false) };
        var singleVddCand = new[] { ("igpu0", false) };
        var filteredMixed = DisplayLayoutCalculator.FilterPreferredVddCandidates(mixedVddCands, x => x.Item2);
        var filteredDualDgpu = DisplayLayoutCalculator.FilterPreferredVddCandidates(dualDgpuCands, x => x.Item2);
        var filteredAllIgpu = DisplayLayoutCalculator.FilterPreferredVddCandidates(allIgpuCands, x => x.Item2);
        var filteredSingle = DisplayLayoutCalculator.FilterPreferredVddCandidates(singleVddCand, x => x.Item2);
        Assert(
            filteredMixed.Count == 1 && filteredMixed[0].Item1 == "rtx0" &&
            filteredDualDgpu.Count == 2 &&
            filteredAllIgpu.Count == 2 &&
            filteredSingle.Count == 1,
            "DisplayLayoutCalculator.FilterPreferredVddCandidates excludes iGPU VDD outputs only when a dGPU VDD exists");

        Assert(
            WatchdogLauncher.HeartbeatEventNameForPid(1234) == @"Local\GhostDisplay_Heartbeat_1234",
            "WatchdogLauncher.HeartbeatEventNameForPid formats expected Local heartbeat event name");

        bool p3d = GpuTelemetryMath.TryParseGpuEngineInstance(
            "pid_2500_luid_0x00000000_0x2208cc7e_phys_0_eng_0_engtype_3D",
            out int pid3d, out var luid3d, out var eng3d);
        bool pCopy = GpuTelemetryMath.TryParseGpuEngineInstance(
            "pid_14716_luid_0x00000000_0x00012ea4_phys_0_eng_4_engtype_Copy",
            out int pidCopy, out var luidCopy, out var engCopy);
        bool pVid = GpuTelemetryMath.TryParseGpuEngineInstance(
            "pid_99_luid_0x00000001_0x000abcde_phys_1_eng_2_engtype_VideoDecode",
            out int pidVid, out var luidVid, out var engVid);
        bool pBad = GpuTelemetryMath.TryParseGpuEngineInstance("not_a_counter", out _, out _, out _);
        bool pIntelUnnamed4 = GpuTelemetryMath.TryParseGpuEngineInstance(
            "pid_10140_luid_0x00000000_0x0001261d_phys_0_eng_6_engtype_",
            out int pidUn4, out var luidUn4, out var engUn4);
        bool pIntelUnnamed5 = GpuTelemetryMath.TryParseGpuEngineInstance(
            "pid_10140_luid_0x00000000_0x0001261d_phys_0_eng_6_engtype_",
            out int pidUn5, out var luidUn5, out var nodeUn5, out var engUn5);
        Assert(
            p3d && pid3d == 2500 && luid3d.Equals("0x2208cc7e", StringComparison.Ordinal) && eng3d.Equals("3D", StringComparison.Ordinal) &&
            pCopy && pidCopy == 14716 && luidCopy.Equals("0x00012ea4", StringComparison.Ordinal) && engCopy.Equals("Copy", StringComparison.Ordinal) &&
            pVid && pidVid == 99 && luidVid.Equals("0x000abcde", StringComparison.Ordinal) && engVid.Equals("VideoDecode", StringComparison.Ordinal) &&
            pIntelUnnamed4 && pidUn4 == 10140 && luidUn4.Equals("0x0001261d", StringComparison.Ordinal) && engUn4.Equals("0_eng_6", StringComparison.Ordinal) &&
            pIntelUnnamed5 && pidUn5 == 10140 && luidUn5.Equals("0x0001261d", StringComparison.Ordinal) && nodeUn5.Equals("0_eng_6", StringComparison.Ordinal) && engUn5.IsEmpty &&
            GpuTelemetryMath.FormatEngineDisplayName("0_eng_6", "") == "Engine 6 (Blit/Copy)" &&
            !pBad,
            "GpuTelemetryMath.TryParseGpuEngineInstance extracts PID, low LUID hex, engine node, and unnamed Intel engines cleanly");

        Assert(
            MirrorPacingMath.ShouldSuppressTimeoutMousePresent(true, 1.5, 144) &&
            !MirrorPacingMath.ShouldSuppressTimeoutMousePresent(true, 4.0, 144) &&
            !MirrorPacingMath.ShouldSuppressTimeoutMousePresent(false, 1.5, 144),
            "MirrorPacingMath.ShouldSuppressTimeoutMousePresent only suppresses within 0.30x frame period (~2.1ms at 144Hz) so 144Hz cursor never starves");

        Assert(
            MirrorPacingMath.ShouldPresentFrame(true, true, false, true, 0.5, 144, paceDesktopFrames: false, lastPresentWasMouseOnly: true) &&
            MirrorPacingMath.ShouldPresentFrame(true, true, false, true, 4.0, 144, paceDesktopFrames: false, lastPresentWasMouseOnly: true),
            "MirrorPacingMath.ShouldPresentFrame always presents real unpaced desktop frames immediately without beat-frequency delay");

        Assert(
            GpuPreferenceMath.IsPhysicalPanelOverlayKey(@"C:\Program Files\WindowsApps\KOREINDUSTRIES.NotchPixel_0.5.129.0_x64__qgfctd1hmk5vm\NotchPixel.exe") &&
            GpuPreferenceMath.IsPhysicalPanelOverlayKey("KOREINDUSTRIES.NotchPixel_qgfctd1hmk5vm!NotchPixel") &&
            GpuPreferenceMath.IsPhysicalPanelOverlayKey(@"C:\Apps\Thockly\Thockly.exe") &&
            !GpuPreferenceMath.IsPhysicalPanelOverlayKey(@"C:\Program Files\Mozilla Firefox\firefox.exe") &&
            GpuPreferenceMath.IsHarmfulDwmOverride(@"C:\Windows\System32\dwm.exe", "SpecificAdapter=8086&46A3&13B61462;GpuPreference=1073741824;SwapEffectUpgradeEnable=0;") &&
            !GpuPreferenceMath.IsHarmfulDwmOverride(@"C:\Program Files\Mozilla Firefox\firefox.exe", "GpuPreference=2;") &&
            !GpuPreferenceMath.IsHarmfulDwmOverride(@"C:\Windows\System32\dwm.exe", "GpuPreference=2;"),
            "GpuPreferenceMath detects NotchPixel/Thockly cross-adapter overlay keys and harmful dwm.exe SwapEffectUpgradeEnable=0 overrides");

        Assert(
            MirrorPacingMath.ComputeAcquireTimeoutMs(false, 0, 144, false, cursorActiveRecently: true) == 2u &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(false, 0, 144, false, cursorActiveRecently: false) == 16u &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(true, 4.2, 144, false) == 1u &&
            MirrorPacingMath.ComputeHighResPendingWaitMs(true, false, false, 4.2, 144) > 1.5 &&
            MirrorPacingMath.ComputeHighResPendingWaitMs(true, true, false, 1.0, 144) == 0.0,
            "MirrorPacingMath avoids AcquireNextFrame(0) spinlocks, paces pending cursor via HighResWait (>1.5ms), and presents desktop frames immediately");

        Assert(
            SystemBoostMath.IsProtectedProcessName("WUDFHost") &&
            !SystemBoostMath.ShouldTrimBackgroundProcess("WUDFHost", 555, 999, "Antigravity", 300L * 1024 * 1024, 300, false, forceManual: true) &&
            !SystemBoostMath.ShouldApplyEcoQoS("WUDFHost", 555, 202, "firefox", 25.0, 120, false, false),
            "SystemBoostMath shields WUDFHost from EcoQoS throttling and working-set trimming");

        Assert(
            !MirrorRecoveryMath.HasStartupCaptureTimedOut(false, 3000, isDesktopAccessible: true, isDuplicationHealthy: true) &&
            MirrorRecoveryMath.HasStartupCaptureTimedOut(false, 1500, isDesktopAccessible: true, isDuplicationHealthy: false),
            "MirrorRecoveryMath.HasStartupCaptureTimedOut suppresses false WGC fallback while DXGI duplication is healthy");
    }

    private static void TestMaximizedWindowCrossMonitorMove()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var srcBounds = screens.Length > 0
            ? new MonitorRect(screens[0].Bounds.Left, screens[0].Bounds.Top, screens[0].Bounds.Width, screens[0].Bounds.Height)
            : new MonitorRect(0, 0, 1920, 1080);
        var dstBounds = screens.Length > 1
            ? new MonitorRect(screens[1].Bounds.Left, screens[1].Bounds.Top, screens[1].Bounds.Width, screens[1].Bounds.Height)
            : new MonitorRect(srcBounds.Right, srcBounds.Top, Math.Min(1280, srcBounds.Width), Math.Min(720, srcBounds.Height));

        IntPtr hwnd = IntPtr.Zero;
        using var ready = new ManualResetEventSlim(false);
        System.Windows.Forms.Form? testForm = null;
        System.Windows.Forms.ApplicationContext? ctx = null;

        var uiThread = new Thread(() =>
        {
            ctx = new System.Windows.Forms.ApplicationContext();
            testForm = new System.Windows.Forms.Form
            {
                Text = "GhostDisplayMaxMoveTest",
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                ShowInTaskbar = false,
                TopMost = false,
                Bounds = new System.Drawing.Rectangle(srcBounds.Left + 80, srcBounds.Top + 80, 500, 350)
            };
            testForm.Show();
            testForm.WindowState = System.Windows.Forms.FormWindowState.Maximized;
            hwnd = testForm.Handle;
            ready.Set();
            System.Windows.Forms.Application.Run(ctx);
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        try
        {
            bool initialized = ready.Wait(3000) && hwnd != IntPtr.Zero;
            Thread.Sleep(80);

            Win32Native.RECT initialWr = default;
            bool gotRect = initialized && Win32Native.GetWindowRect(hwnd, out initialWr);
            bool moveResult = gotRect &&
                MirrorDisplayService.MoveWindowNonBlocking(hwnd, srcBounds, dstBounds, initialWr);
            Thread.Sleep(220);

            var wpAfter = new Win32Native.WINDOWPLACEMENT
            {
                length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
            };
            bool gotWp = initialized && Win32Native.GetWindowPlacement(hwnd, ref wpAfter);
            Win32Native.RECT finalWr = default;
            bool gotFinalRect = initialized && Win32Native.GetWindowRect(hwnd, out finalWr);
            bool stayedZoomed = initialized && Win32Native.IsZoomed(hwnd);

            int normCx = (wpAfter.rcNormalPosition.Left + wpAfter.rcNormalPosition.Right) / 2;
            int normCy = (wpAfter.rcNormalPosition.Top + wpAfter.rcNormalPosition.Bottom) / 2;
            bool normInDst = dstBounds.Contains(normCx, normCy);
            bool maxInDst = screens.Length <= 1 || dstBounds.Contains(
                (finalWr.Left + finalWr.Right) / 2,
                (finalWr.Top + finalWr.Bottom) / 2);

            Assert(
                initialized && gotRect && moveResult && gotWp && gotFinalRect && normInDst && maxInDst && stayedZoomed,
                $"MirrorDisplayService.MoveWindowNonBlocking moves maximized window cross-thread from {srcBounds} to {dstBounds} (normCenter=({normCx},{normCy}), final=({finalWr.Left},{finalWr.Top}), zoomed={stayedZoomed})");
        }
        finally
        {
            try
            {
                if (testForm != null && !testForm.IsDisposed && testForm.IsHandleCreated)
                    testForm.BeginInvoke(() => { try { testForm.Close(); ctx?.ExitThread(); } catch { } });
                else if (ctx != null)
                    ctx.ExitThread();
            }
            catch { }
            uiThread.Join(1500);
        }
    }

    private static void TestCrossProcessWindowApisNeverBlockOnHungThread()
    {
        var srcBounds = new MonitorRect(0, 0, 1920, 1080);
        var dstBounds = new MonitorRect(1920, 0, 1920, 1080);
        IntPtr hungHwnd = IntPtr.Zero;
        using var ready = new ManualResetEventSlim(false);
        using var unblockUi = new ManualResetEventSlim(false);
        System.Windows.Forms.Form? hungForm = null;
        System.Windows.Forms.ApplicationContext? ctx = null;

        var uiThread = new Thread(() =>
        {
            ctx = new System.Windows.Forms.ApplicationContext();
            hungForm = new System.Windows.Forms.Form
            {
                Text = "GhostDisplayHungThreadTest",
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                ShowInTaskbar = false,
                TopMost = false,
                Bounds = new System.Drawing.Rectangle(120, 120, 480, 320)
            };
            hungForm.Show();
            hungForm.WindowState = System.Windows.Forms.FormWindowState.Maximized;
            hungHwnd = hungForm.Handle;
            System.Windows.Forms.Application.DoEvents();
            hungForm.BeginInvoke(() =>
            {
                ready.Set();
                unblockUi.Wait(2000);
            });
            System.Windows.Forms.Application.Run(ctx);
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();

        try
        {
            bool initialized = ready.Wait(3000) && hungHwnd != IntPtr.Zero;
            Thread.Sleep(40);
            Win32Native.RECT wr = default;
            bool gotRect = initialized && Win32Native.GetWindowRect(hungHwnd, out wr);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string title = initialized ? Win32Native.GetWindowText(hungHwnd) : "";
            bool moved = gotRect && MirrorDisplayService.MoveWindowNonBlocking(hungHwnd, srcBounds, dstBounds, wr);
            long elapsedMs = sw.ElapsedMilliseconds;

            Assert(
                initialized && gotRect && moved && title == "GhostDisplayHungThreadTest" && elapsedMs < 80,
                $"GetWindowText & MoveWindowNonBlocking stay non-blocking ({elapsedMs}ms < 80ms) on a stalled window thread");
        }
        finally
        {
            unblockUi.Set();
            try
            {
                if (hungForm != null && !hungForm.IsDisposed && hungForm.IsHandleCreated)
                    hungForm.BeginInvoke(() => { try { hungForm.Close(); ctx?.ExitThread(); } catch { } });
                else if (ctx != null)
                    ctx.ExitThread();
            }
            catch { }
            uiThread.Join(1500);
        }
    }

    private static void TestWpfZeroWarpGlassClickAndHitTransparent()
    {
        IntPtr wpfHwnd = IntPtr.Zero;
        int buttonClicks = 0;
        bool toggleChecked = false;
        int btnX = 0, btnY = 0;
        int togX = 0, togY = 0;
        int slStartX = 0, slStartY = 0, slEndX = 0, slEndY = 0;
        System.Windows.Window? wpfWin = null;
        System.Windows.Controls.Slider? sliderCtrl = null;
        System.Windows.Threading.Dispatcher? wpfDisp = null;
        using var ready = new ManualResetEventSlim(false);
        using var clickedDone = new ManualResetEventSlim(false);

        var uiThread = new Thread(() =>
        {
            wpfDisp = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            var btn = new System.Windows.Controls.Button
            {
                Content = "Action",
                Width = 140,
                Height = 32,
                Margin = new System.Windows.Thickness(0, 4, 0, 4)
            };
            btn.Click += (_, _) => Interlocked.Increment(ref buttonClicks);

            var tog = new System.Windows.Controls.Primitives.ToggleButton
            {
                Content = "Toggle",
                Width = 140,
                Height = 32,
                Margin = new System.Windows.Thickness(0, 4, 0, 4)
            };
            tog.Checked += (_, _) =>
            {
                Volatile.Write(ref toggleChecked, true);
                clickedDone.Set();
            };

            sliderCtrl = new System.Windows.Controls.Slider
            {
                Width = 160,
                Height = 28,
                Minimum = 0,
                Maximum = 100,
                Value = 10,
                IsMoveToPointEnabled = true,
                Margin = new System.Windows.Thickness(0, 4, 0, 4)
            };

            var stack = new System.Windows.Controls.StackPanel
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            };
            stack.Children.Add(btn);
            stack.Children.Add(tog);
            stack.Children.Add(sliderCtrl);

            var card = new System.Windows.Controls.Border
            {
                Width = 220,
                Height = 140,
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(240, 32, 32, 36)),
                Child = stack,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Top,
                Margin = new System.Windows.Thickness(0, 10, 0, 0)
            };

            wpfWin = new System.Windows.Window
            {
                WindowStyle = System.Windows.WindowStyle.None,
                AllowsTransparency = true,
                ShowActivated = false,
                ShowInTaskbar = false,
                Topmost = true,
                Background = System.Windows.Media.Brushes.Transparent,
                Left = -3200,
                Top = 0,
                Width = 320,
                Height = 200,
                Content = card
            };

            wpfWin.SourceInitialized += (_, _) =>
            {
                wpfHwnd = new System.Windows.Interop.WindowInteropHelper(wpfWin).Handle;
                long ex = Win32Native.GetWindowLongPtr(wpfHwnd, Win32Native.GWL_EXSTYLE).ToInt64();
                SetWindowLongPtrW(
                    wpfHwnd,
                    Win32Native.GWL_EXSTYLE,
                    new IntPtr(ex | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_TOPMOST));
            };

            wpfWin.Loaded += (_, _) =>
            {
                wpfWin.UpdateLayout();
                var bPt = btn.PointToScreen(new System.Windows.Point(btn.ActualWidth / 2.0, btn.ActualHeight / 2.0));
                var tPt = tog.PointToScreen(new System.Windows.Point(tog.ActualWidth / 2.0, tog.ActualHeight / 2.0));
                var s1Pt = sliderCtrl.PointToScreen(new System.Windows.Point(20.0, sliderCtrl.ActualHeight / 2.0));
                var s2Pt = sliderCtrl.PointToScreen(new System.Windows.Point(sliderCtrl.ActualWidth - 20.0, sliderCtrl.ActualHeight / 2.0));
                btnX = (int)Math.Round(bPt.X);
                btnY = (int)Math.Round(bPt.Y);
                togX = (int)Math.Round(tPt.X);
                togY = (int)Math.Round(tPt.Y);
                slStartX = (int)Math.Round(s1Pt.X);
                slStartY = (int)Math.Round(s1Pt.Y);
                slEndX = (int)Math.Round(s2Pt.X);
                slEndY = (int)Math.Round(s2Pt.Y);
                ready.Set();
            };

            wpfWin.Show();
            System.Windows.Threading.Dispatcher.Run();
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();

        bool initialized = ready.Wait(3000) && wpfHwnd != IntPtr.Zero;
        try
        {
            Win32Native.GetCursorPos(out var beforeCursor);
            IntPtr t1 = initialized
                ? Win32CursorProbe.ForwardGlassMouseDown(wpfHwnd, btnX, btnY, Win32Native.WM_LBUTTONDOWN, Win32Native.MK_LBUTTON)
                : IntPtr.Zero;
            Thread.Sleep(35);
            if (t1 != IntPtr.Zero)
                Win32CursorProbe.ForwardGlassMouseUp(wpfHwnd, t1, btnX, btnY, Win32Native.WM_LBUTTONUP, 0);

            IntPtr t2 = initialized
                ? Win32CursorProbe.ForwardGlassMouseDown(wpfHwnd, togX, togY, Win32Native.WM_LBUTTONDOWN, Win32Native.MK_LBUTTON)
                : IntPtr.Zero;
            if (t2 != IntPtr.Zero)
                Win32CursorProbe.ForwardGlassMouseUp(wpfHwnd, t2, togX, togY, Win32Native.WM_LBUTTONUP, 0);

            IntPtr t3 = initialized
                ? Win32CursorProbe.ForwardGlassMouseDown(wpfHwnd, slStartX, slStartY, Win32Native.WM_LBUTTONDOWN, Win32Native.MK_LBUTTON)
                : IntPtr.Zero;
            if (t3 != IntPtr.Zero)
            {
                Thread.Sleep(20);
                Win32CursorProbe.ForwardGlassMouseMove(wpfHwnd, slEndX, slEndY, Win32Native.MK_LBUTTON, t3);
                Thread.Sleep(20);
                Win32CursorProbe.ForwardGlassMouseUp(wpfHwnd, t3, slEndX, slEndY, Win32Native.WM_LBUTTONUP, 0);
            }

            clickedDone.Wait(500);
            double sliderVal = initialized && wpfDisp != null && sliderCtrl != null
                ? wpfDisp.Invoke(() => sliderCtrl.Value)
                : 0.0;
            Win32Native.GetCursorPos(out var afterCursor);

            Assert(
                initialized &&
                Volatile.Read(ref buttonClicks) == 1 &&
                Volatile.Read(ref toggleChecked) &&
                sliderVal > 70.0 &&
                afterCursor.X != btnX &&
                afterCursor.X != togX &&
                Math.Abs(afterCursor.X - beforeCursor.X) < 10,
                $"Win32CursorProbe.ForwardGlassMouseDown/Move/Up fires WPF Button.Click ({buttonClicks}), ToggleButton ({toggleChecked}), and Slider drag ({sliderVal:0.0}) without warping OS cursor ({beforeCursor.X} -> {afterCursor.X})");
        }
        finally
        {
            try
            {
                wpfDisp?.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);
            }
            catch { }
            uiThread.Join(1500);
        }
    }

    private static void TestLivePerfAndPacingRegressions()
    {
        double minMouse144 = MirrorPacingMath.ComputeMouseMinIntervalMs(144, paceDesktopFrames: false);
        Assert(
            minMouse144 >= 6.4 && minMouse144 <= 6.55 &&
            !MirrorPacingMath.ShouldPresentFrame(true, false, true, true, 2.0, 144, paceDesktopFrames: false) &&
            MirrorPacingMath.ShouldPresentFrame(true, false, true, true, 6.5, 144, paceDesktopFrames: false),
            "ComputeMouseMinIntervalMs (144Hz unpaced) uses 0.935 frame period margin while preserving 2ms throttle and 6.5ms present");

        Assert(
            MirrorPacingMath.ShouldCapExcessRefreshRate(true, true, lastPresentWasMouseOnly: false, 5.0, 144) &&
            !MirrorPacingMath.ShouldCapExcessRefreshRate(true, true, lastPresentWasMouseOnly: true, 1.0, 144) &&
            !MirrorPacingMath.ShouldCapExcessRefreshRate(true, true, lastPresentWasMouseOnly: false, 7.0, 144) &&
            MirrorPacingMath.ShouldCapExcessRefreshRate(true, true, lastPresentWasMouseOnly: false, 15.5, 60) &&
            !MirrorPacingMath.ShouldCapExcessRefreshRate(true, true, lastPresentWasMouseOnly: false, 16.7, 60),
            "ShouldCapExcessRefreshRate caps channels strictly at <=144Hz and <=60Hz without delaying mouse-to-desktop upgrades");

        // Phase-slot rate limiter: permits a 6.5ms catch-up frame after a 7.4ms jittered frame on 144Hz
        // while keeping a sustained 244Hz flood capped <= 144 FPS and a 60Hz channel <= 60 FPS.
        double slot144 = MirrorPacingMath.AdvanceFrameCapSlotMs(0.0, 0.0, 144);
        double f1Ts = 7.40;
        bool capF1 = MirrorPacingMath.ShouldCapWithPhaseSlot(true, true, false, f1Ts, 0.0, slot144, 144, out _);
        slot144 = MirrorPacingMath.AdvanceFrameCapSlotMs(f1Ts, slot144, 144);
        double f2Ts = 13.90;
        bool capF2 = MirrorPacingMath.ShouldCapWithPhaseSlot(true, true, false, f2Ts, f1Ts, slot144, 144, out _);
        Assert(
            !capF1 && !capF2,
            "ShouldCapWithPhaseSlot allows a 6.5ms catch-up desktop frame after a 7.4ms jittered frame on 144Hz");

        int presented144 = 0;
        double simLast = 0.0;
        double simSlot = 0.0;
        double t144 = 0.0;
        while (t144 < 1000.0)
        {
            if (presented144 == 0 ||
                !MirrorPacingMath.ShouldCapWithPhaseSlot(true, true, false, t144, simLast, simSlot, 144, out double wait144))
            {
                presented144++;
                simLast = t144;
                simSlot = MirrorPacingMath.AdvanceFrameCapSlotMs(t144, simSlot, 144);
                t144 += 4.10; // next 244Hz source frame
            }
            else
            {
                t144 += Math.Max(wait144, 0.05); // RenderLoop waits waitMs via high-res timer and presents immediately
            }
        }
        int presented60 = 0;
        simLast = 0.0;
        simSlot = 0.0;
        double t60 = 0.0;
        while (t60 < 1000.0)
        {
            if (presented60 == 0 ||
                !MirrorPacingMath.ShouldCapWithPhaseSlot(true, true, false, t60, simLast, simSlot, 60, out double wait60))
            {
                presented60++;
                simLast = t60;
                simSlot = MirrorPacingMath.AdvanceFrameCapSlotMs(t60, simSlot, 60);
                t60 += 6.94; // next 144Hz source frame
            }
            else
            {
                t60 += Math.Max(wait60, 0.05);
            }
        }
        Assert(
            presented144 <= 145 && presented144 >= 142 &&
            presented60 <= 61 && presented60 >= 59,
            $"ShouldCapWithPhaseSlot bounds 244Hz->144Hz ({presented144}) and 144Hz->60Hz ({presented60}) cleanly within nominal refresh");

        // Mouse-only 144Hz phase-slot simulation must hold 140..145 FPS without phase-drift drops,
        // and idle cursor acquire timeouts should stay 2ms (>=90Hz) vs 4ms (<=75Hz).
        int presentedMouse144 = 0;
        simLast = 0.0;
        simSlot = 0.0;
        double tm144 = 0.0;
        while (tm144 < 1000.0)
        {
            if (presentedMouse144 == 0 ||
                !MirrorPacingMath.ShouldCapWithPhaseSlot(true, false, true, tm144, simLast, simSlot, 144, out double wMouse144))
            {
                presentedMouse144++;
                simLast = tm144;
                simSlot = MirrorPacingMath.AdvanceFrameCapSlotMs(tm144, simSlot, 144);
                tm144 += 2.0; // polling/cursor tick
            }
            else
            {
                tm144 += Math.Max(wMouse144, 0.05);
            }
        }
        Assert(
            presentedMouse144 >= 140 && presentedMouse144 <= 145 &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(false, 0, 144, false, cursorActiveRecently: true) == 2u &&
            MirrorPacingMath.ComputeAcquireTimeoutMs(false, 0, 60, true, cursorActiveRecently: true) == 4u,
            $"Mouse-only 144Hz phase slot holds {presentedMouse144} FPS without drift and uses 2ms/4ms acquire timeouts by Hz");

        string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string win11Wudf = Path.Combine(sysDir, "WUDFHost.exe");
        string legacyWudf = Path.Combine(sysDir, "drivers", "UMDF", "WUDFHost.exe");
        Assert(
            File.Exists(win11Wudf) || File.Exists(legacyWudf),
            "At least one WUDFHost.exe path exists on Windows for GPU preference registration");

        string tmpAdapterDir = Path.Combine(Path.GetTempPath(), "GhostDisplayAdapterTxt_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpAdapterDir);
            string adapterPath = Path.Combine(tmpAdapterDir, "adapter.txt");
            bool firstWrite = VddDriverService.TryWriteAdapterTxt("NVIDIA GeForce RTX 4050 Laptop GPU", adapterPath);
            bool secondWrite = VddDriverService.TryWriteAdapterTxt("NVIDIA GeForce RTX 4050 Laptop GPU", adapterPath);
            string written = File.Exists(adapterPath) ? File.ReadAllText(adapterPath) : "";
            Assert(
                firstWrite && !secondWrite && written == "NVIDIA GeForce RTX 4050 Laptop GPU",
                "VddDriverService.TryWriteAdapterTxt writes exact dGPU friendly name idempotently");
        }
        finally
        {
            if (Directory.Exists(tmpAdapterDir))
                Directory.Delete(tmpAdapterDir, recursive: true);
        }

        const string sampleObsSceneJson = """
            {
              "sources": [
                {
                  "name": "Display Capture 2",
                  "id": "monitor_capture",
                  "versioned_id": "monitor_capture",
                  "settings": {
                    "monitor_id": "\\\\?\\DISPLAY#CMN1521#4&26abd569&2&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
                  }
                },
                {
                  "name": "Display Capture",
                  "id": "monitor_capture",
                  "versioned_id": "monitor_capture",
                  "settings": {
                    "monitor_id": "\\\\?\\DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
                    "method": 2
                  }
                }
              ]
            }
            """;
        var parkedList = new[]
        {
            @"\\?\DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"
        };
        const string vddTargetPath = @"\\?\DISPLAY#MTT1337#1&12345&0&UID1#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        bool hasParkedObs = ObsSceneCaptureMath.HasParkedPhysicalMonitorCapture(sampleObsSceneJson, parkedList, out int parkedObsCount);
        var retargetedObs = ObsSceneCaptureMath.RetargetParkedMonitorCapturesToVirtual(sampleObsSceneJson, parkedList, vddTargetPath);
        bool hasParkedAfter = ObsSceneCaptureMath.HasParkedPhysicalMonitorCapture(retargetedObs.UpdatedJson, parkedList, out _);
        Assert(
            hasParkedObs && parkedObsCount == 2 &&
            retargetedObs.Modified && retargetedObs.UpdatedSources == 2 &&
            retargetedObs.UpdatedJson.Contains("MTT1337#1&12345&0&UID1", StringComparison.Ordinal) &&
            !retargetedObs.UpdatedJson.Contains("\\u0026", StringComparison.Ordinal) &&
            retargetedObs.UpdatedJson.Contains("\"method\": 1", StringComparison.Ordinal) &&
            !hasParkedAfter,
            "ObsSceneCaptureMath detects all parked CMN1521 monitor_capture sources and retargets cleanly to unescaped MTT1337 DXGI");

        Assert(
            SystemBoostMath.ShouldThrottleIdleBackgroundProcess("RandomHelper", 500, 100, "Antigravity", 3.1, 50L * 1024 * 1024, 90, hasVisibleWindow: true, isMediaOrRecording: false, sustainedCpuTicks: 3, isFullscreenGame: false) &&
            SystemBoostMath.ShouldThrottleIdleBackgroundProcess("TrayUpdater", 501, 100, "Antigravity", 1.8, 96L * 1024 * 1024, 90, hasVisibleWindow: false, isMediaOrRecording: false, sustainedCpuTicks: 0, isFullscreenGame: false) &&
            !SystemBoostMath.ShouldThrottleIdleBackgroundProcess("obs64", 502, 100, "Antigravity", 8.0, 200L * 1024 * 1024, 120, hasVisibleWindow: false, isMediaOrRecording: true, sustainedCpuTicks: 4, isFullscreenGame: false) &&
            !SystemBoostMath.ShouldThrottleIdleBackgroundProcess("firefox", 503, 100, "Antigravity", 0.8, 220L * 1024 * 1024, 120, hasVisibleWindow: false, isMediaOrRecording: false, sustainedCpuTicks: 1, isFullscreenGame: false) &&
            !SystemBoostMath.ShouldThrottleIdleBackgroundProcess("Thockly", 504, 100, "Antigravity", 2.0, 90L * 1024 * 1024, 120, hasVisibleWindow: false, isMediaOrRecording: false, sustainedCpuTicks: 2, isFullscreenGame: false),
            "SystemBoostMath.ShouldThrottleIdleBackgroundProcess throttles sustained CPU/headless hogs while shielding browsers, multi-process apps, OBS, and Thockly");

        Assert(
            SystemBoostMath.ShouldTrimColdMultiProcessWorker("firefox", 505, 100, "firefox", 180L * 1024 * 1024, 120, ramUsagePercent: 89, availableRamMb: 650, isFullscreenGame: false) &&
            !SystemBoostMath.ShouldTrimColdMultiProcessWorker("firefox", 505, 100, "firefox", 180L * 1024 * 1024, 120, ramUsagePercent: 84, availableRamMb: 1000, isFullscreenGame: false) &&
            !SystemBoostMath.ShouldTrimColdMultiProcessWorker("firefox", 100, 100, "firefox", 180L * 1024 * 1024, 120, ramUsagePercent: 92, availableRamMb: 500, isFullscreenGame: false),
            "SystemBoostMath.ShouldTrimColdMultiProcessWorker trims cold background browser workers only under critical memory pressure");

        const string sampleNotchGlassJson = """
            {
              "Surface": "glass",
              "GlassInRecordings": false,
              "CustomTaskbar": true,
              "TaskbarEveryScreen": true,
              "Hotkeys": [{ "Action": "hide", "Gesture": "Ctrl+Alt+H" }]
            }
            """;
        var evalGlass = NotchPixelGlassMath.EvaluateSettingsJson(sampleNotchGlassJson);
        var evalAcrylic = NotchPixelGlassMath.EvaluateSettingsJson("""{"Surface":"acrylic","GlassInRecordings":true,"CustomTaskbar":false,"TaskbarEveryScreen":false}""");
        var evalInvalid = NotchPixelGlassMath.EvaluateSettingsJson("{not valid json");
        Assert(
            evalGlass.IsValid && evalGlass.Surface == "glass" && !evalGlass.GlassInRecordings && evalGlass.CustomTaskbar && evalGlass.TaskbarEveryScreen &&
            evalAcrylic.IsValid && evalAcrylic.Surface == "acrylic" && evalAcrylic.GlassInRecordings && !evalAcrylic.CustomTaskbar &&
            !evalInvalid.IsValid && !NotchPixelGlassMath.EvaluateSettingsJson("").IsValid,
            "NotchPixelGlassMath.EvaluateSettingsJson parses glass/acrylic/taskbar flags and rejects invalid JSON");

        var patchedGlass = NotchPixelGlassMath.ApplyLowGpuGlassJson(sampleNotchGlassJson, preferAcrylic: false);
        var patchedEval = NotchPixelGlassMath.EvaluateSettingsJson(patchedGlass.UpdatedJson);
        var noOpGlass = NotchPixelGlassMath.ApplyLowGpuGlassJson(patchedGlass.UpdatedJson, preferAcrylic: false);
        var patchedAcrylic = NotchPixelGlassMath.ApplyLowGpuGlassJson(sampleNotchGlassJson, preferAcrylic: true);
        var patchedAcrylicEval = NotchPixelGlassMath.EvaluateSettingsJson(patchedAcrylic.UpdatedJson);
        Assert(
            patchedGlass.Changed && patchedEval.IsValid && patchedEval.GlassInRecordings &&
            patchedEval.Surface == "glass" &&
            patchedGlass.UpdatedJson.Contains("Ctrl", StringComparison.Ordinal) &&
            !noOpGlass.Changed &&
            patchedAcrylic.Changed && patchedAcrylicEval.Surface == "acrylic" && patchedAcrylicEval.GlassInRecordings,
            "NotchPixelGlassMath.ApplyLowGpuGlassJson enables GlassInRecordings while preserving Liquid Glass unless preferAcrylic is requested");

        Assert(
            NotchPixelGlassMath.IsLastNotchStartOnIntel("2026-12-02 04:02:34.139 NotchPixel started on Intel(R) UHD Graphics, 1 island(s)") &&
            !NotchPixelGlassMath.IsLastNotchStartOnIntel("2026-12-02 04:01:00.000 NotchPixel started on Intel(R) UHD Graphics, 1 island(s)\n2026-12-02 04:02:34.139 NotchPixel started on NVIDIA GeForce RTX 4050 Laptop GPU, 1 island(s)") &&
            NotchPixelGlassMath.IsLastNotchStartOnIntel("2026-12-02 04:01:00.000 NotchPixel started on NVIDIA GeForce RTX 4050 Laptop GPU, 1 island(s)\n2026-12-02 04:02:34.139 NotchPixel started on Intel(R) UHD Graphics, 1 island(s)") &&
            !NotchPixelGlassMath.IsLastNotchStartOnIntel("") &&
            !NotchPixelGlassMath.IsLastNotchStartOnIntel("some unrelated log line"),
            "NotchPixelGlassMath.IsLastNotchStartOnIntel checks the most recent NotchPixel startup adapter line");

        Assert(
            ParkedTaskbarMath.IsSuppressibleParkedGlassOverlayProcess("NotchPixel") &&
            ParkedTaskbarMath.IsSuppressibleParkedGlassOverlayProcess(" notchpixel ") &&
            !ParkedTaskbarMath.IsSuppressibleParkedGlassOverlayProcess("explorer") &&
            !ParkedTaskbarMath.IsSuppressibleParkedGlassOverlayProcess("chrome") &&
            !ParkedTaskbarMath.IsSuppressibleParkedGlassOverlayProcess("") &&
            !ParkedTaskbarMath.IsSuppressibleParkedGlassOverlayProcess(null),
            "ParkedTaskbarMath.IsSuppressibleParkedGlassOverlayProcess targets only NotchPixel overlays");

        Assert(
            ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay("AnyGlassApp", isCaptureExcluded: true) &&
            ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay("NotchPixel", isCaptureExcluded: false) &&
            !ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay("firefox", isCaptureExcluded: false),
            "ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay dynamically suppresses any capture-excluded parked overlay plus NotchPixel");

        var v2pTest = new[]
        {
            (Virtual: new MonitorRect(0, 0, 1920, 1080), Physical: new MonitorRect(3286, 0, 1920, 1080)),
            (Virtual: new MonitorRect(1920, 0, 1366, 768), Physical: new MonitorRect(5206, 0, 1366, 768))
        };
        Assert(
            GlassBridgeMath.ShouldTrackPhysicalRegionGlassWindow(alreadyBridged: true, new MonitorRect(3286, 978, 1920, 102), v2pTest[0].Virtual) &&
            !GlassBridgeMath.ShouldTrackPhysicalRegionGlassWindow(alreadyBridged: false, new MonitorRect(3286, 978, 1920, 102), v2pTest[0].Virtual) &&
            !GlassBridgeMath.ShouldTrackPhysicalRegionGlassWindow(alreadyBridged: true, new MonitorRect(3286, 0, 2200, 1080), v2pTest[0].Virtual),
            "GlassBridgeMath.ShouldTrackPhysicalRegionGlassWindow only preserves already-bridged windows on physical monitors and prevents duplicate parked adoption");

        var restoredLiveGlass = NotchPixelGlassMath.ApplyNormalLiveGlassJson(patchedGlass.UpdatedJson);
        var restoredEval = NotchPixelGlassMath.EvaluateSettingsJson(restoredLiveGlass.UpdatedJson);
        var noOpNormalGlass = NotchPixelGlassMath.ApplyNormalLiveGlassJson(sampleNotchGlassJson, suppressMultiScreenTaskbar: false);
        var restoredMultiTaskbar = NotchPixelGlassMath.RestoreTaskbarEveryScreenJson(restoredLiveGlass.UpdatedJson);
        Assert(
            restoredLiveGlass.Changed &&
            !restoredEval.GlassInRecordings &&
            !restoredEval.TaskbarEveryScreen &&
            string.Equals(restoredEval.Surface, "glass", StringComparison.OrdinalIgnoreCase) &&
            !noOpNormalGlass.Changed &&
            restoredMultiTaskbar.Changed &&
            NotchPixelGlassMath.EvaluateSettingsJson(restoredMultiTaskbar.UpdatedJson).TaskbarEveryScreen,
            "NotchPixelGlassMath.ApplyNormalLiveGlassJson disables GlassInRecordings & TaskbarEveryScreen for Ghost Mode while preserving Surface=glass, and RestoreTaskbarEveryScreenJson restores it");
    }

    private static void TestIddSharedSlotMathAndScreenshotExemption()
    {
        const long qpcFreq = 10_000_000L;
        const long nowQpc = 1_000_000_000L;
        var slots = new[]
        {
            new IddSlotCandidate(0, IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 78418u, 0, 1920, 1080, nowQpc - 1000),
            new IddSlotCandidate(1, IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 78418u, 0, 1366, 768, nowQpc - 1000),
            new IddSlotCandidate(2, IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 78418u, 0, 1920, 1080, nowQpc - (10L * qpcFreq)), // stale
            new IddSlotCandidate(3, 0u, 1u, 78418u, 0, 1920, 1080, nowQpc - 100), // inactive magic
            new IddSlotCandidate(4, IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 99999u, 0, 1920, 1080, nowQpc - 500),
        };

        int m0 = IddSharedSlotMath.MatchSlotIndex(slots, 78418u, 0, 1920, 1080, nowQpc, qpcFreq);
        int m1 = IddSharedSlotMath.MatchSlotIndex(slots, 78418u, 0, 1366, 768, nowQpc, qpcFreq);
        var claimed = new HashSet<int> { 0 };
        int mFallback = IddSharedSlotMath.MatchSlotIndex(slots, 78418u, 0, 1920, 1080, nowQpc, qpcFreq, claimed);
        int mNone = IddSharedSlotMath.MatchSlotIndex(slots, 78418u, 0, 2560, 1440, nowQpc, qpcFreq);

        Assert(
            m0 == 0 && m1 == 1 && mFallback == 4 && mNone == -1 &&
            IddSharedSlotMath.IsSlotFresh(nowQpc - qpcFreq, nowQpc, qpcFreq) &&
            !IddSharedSlotMath.IsSlotFresh(nowQpc - (6L * qpcFreq), nowQpc, qpcFreq) &&
            !IddSharedSlotMath.IsSlotFresh(0, nowQpc, qpcFreq),
            "IddSharedSlotMath matches LUID+resolution, respects claimed slots, and rejects stale/empty slots");

        Assert(
            ParkedTaskbarMath.IsSystemScreenshotOverlayProcess("ScreenClippingHost") &&
            ParkedTaskbarMath.IsSystemScreenshotOverlayProcess(" SnippingTool ") &&
            !ParkedTaskbarMath.IsSystemScreenshotOverlayProcess("NotchPixel") &&
            !ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay("ScreenClippingHost", isCaptureExcluded: true) &&
            !ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay("SnippingTool", isCaptureExcluded: true) &&
            ParkedTaskbarMath.IsSuppressibleParkedGlassOverlay("NotchPixel", isCaptureExcluded: true),
            "ParkedTaskbarMath exempts ScreenClippingHost and SnippingTool from parked glass overlay suppression");

        var screenshotPairs = new List<(MonitorRect Virtual, MonitorRect Physical)>
        {
            (new MonitorRect(0, 0, 1920, 1080), new MonitorRect(3286, 0, 1920, 1080)),
            (new MonitorRect(1920, 0, 1366, 768), new MonitorRect(5206, 0, 1366, 768))
        };
        var physList = new[] { screenshotPairs[0].Physical, screenshotPairs[1].Physical };
        bool v2p1 = ScreenshotOverlayMath.MapVirtualPointToPhysical(960, 540, screenshotPairs, out int px1, out int py1);
        bool p2v1 = ScreenshotOverlayMath.MapPhysicalPointToVirtual(px1, py1, screenshotPairs, out int vx1, out int vy1);
        bool v2p2 = ScreenshotOverlayMath.MapVirtualPointToPhysical(2120, 200, screenshotPairs, out int px2, out int py2);
        bool p2v2 = ScreenshotOverlayMath.MapPhysicalPointToVirtual(px2, py2, screenshotPairs, out int vx2, out int vy2);

        Assert(
            ScreenshotOverlayMath.IsFullscreenScreenshotOverlay("ScreenClippingHost", "XamlWindow", new MonitorRect(3286, 0, 1920, 1080), physList) &&
            ScreenshotOverlayMath.IsFullscreenScreenshotOverlay("SnippingTool", "XamlWindow", new MonitorRect(3286, 0, 3286, 1080), physList) &&
            !ScreenshotOverlayMath.IsFullscreenScreenshotOverlay("SnippingTool", "ApplicationFrameWindow", new MonitorRect(3386, 100, 800, 500), physList) &&
            !ScreenshotOverlayMath.IsFullscreenScreenshotOverlay("ScreenClippingHost", "XamlWindow", new MonitorRect(3386, 100, 300, 200), physList) &&
            v2p1 && px1 == 4246 && py1 == 540 && p2v1 && vx1 == 960 && vy1 == 540 &&
            v2p2 && px2 == 5406 && py2 == 200 && p2v2 && vx2 == 2120 && vy2 == 200,
            "ScreenshotOverlayMath detects fullscreen snipping overlays and round-trips cursor coordinates cleanly across monitors");

        Assert(
            StartMenuDedupeMath.IsNotchPixelStartWindow("NotchPixel", "Start", new MonitorRect(660, 382, 600, 640)) &&
            !StartMenuDedupeMath.IsNotchPixelStartWindow("NotchPixel", "NotchPixel", new MonitorRect(0, 978, 1920, 102)) &&
            !StartMenuDedupeMath.IsNotchPixelStartWindow("StartMenuExperienceHost", "Start", new MonitorRect(660, 382, 600, 640)) &&
            StartMenuDedupeMath.IsNativeStartMenuWindow("StartMenuExperienceHost", "Windows.UI.Core.CoreWindow", new MonitorRect(630, 340, 660, 680)) &&
            !StartMenuDedupeMath.IsNativeStartMenuWindow("explorer", "Shell_TrayWnd", new MonitorRect(0, 1032, 1920, 48)) &&
            StartMenuDedupeMath.ShouldDismissDuplicateNativeStart(true, true) &&
            !StartMenuDedupeMath.ShouldDismissDuplicateNativeStart(true, false) &&
            !StartMenuDedupeMath.ShouldDismissDuplicateNativeStart(false, true),
            "StartMenuDedupeMath accurately identifies concurrent NotchPixel and native Windows Start menus");

        Assert(
            ScreenshotHotkeyMath.IsScreenshotShortcut(ScreenshotHotkeyMath.VkS, winDown: true, shiftDown: true) &&
            ScreenshotHotkeyMath.IsScreenshotShortcut(ScreenshotHotkeyMath.VkSnapshot, winDown: false, shiftDown: false) &&
            !ScreenshotHotkeyMath.IsScreenshotShortcut(ScreenshotHotkeyMath.VkS, winDown: false, shiftDown: true) &&
            !ScreenshotHotkeyMath.IsScreenshotShortcut(ScreenshotHotkeyMath.VkS, winDown: true, shiftDown: false) &&
            !ScreenshotHotkeyMath.IsScreenshotShortcut(0x41, winDown: true, shiftDown: true) &&
            ScreenshotHotkeyMath.IsCursorSuppressed(overlayActive: true, suppressUntilMs: 0, nowMs: 1000) &&
            ScreenshotHotkeyMath.IsCursorSuppressed(overlayActive: false, suppressUntilMs: 2500, nowMs: 1000) &&
            !ScreenshotHotkeyMath.IsCursorSuppressed(overlayActive: false, suppressUntilMs: 1000, nowMs: 1000) &&
            !ScreenshotHotkeyMath.IsCursorSuppressed(overlayActive: false, suppressUntilMs: 0, nowMs: 1000),
            "ScreenshotHotkeyMath detects Win+Shift+S / PrintScreen shortcuts and enforces timed + overlay cursor suppression");

        Assert(
            GpuPreferenceMath.IsUserDesktopAutoOffloadCandidate("FPilot", @"C:\Users\Test\AppData\Local\Voidstar\FilePilot\FPilot.exe") &&
            GpuPreferenceMath.IsUserDesktopAutoOffloadCandidate("SomeBlurredElectronApp", @"C:\Program Files\SomeApp\SomeBlurredElectronApp.exe") &&
            !GpuPreferenceMath.IsUserDesktopAutoOffloadCandidate("dwm", @"C:\Windows\System32\dwm.exe") &&
            !GpuPreferenceMath.IsUserDesktopAutoOffloadCandidate("NotchPixel", @"C:\Program Files\NotchPixel\NotchPixel.exe") &&
            !GpuPreferenceMath.IsUserDesktopAutoOffloadCandidate("GhostDisplay.App", @"D:\GhostDisplay\GhostDisplay.App.exe") &&
            GpuPreferenceMath.IsPreEngageDwmSpikeExcludedProcess("explorer", @"C:\Windows\explorer.exe") &&
            GpuPreferenceMath.IsPreEngageDwmSpikeExcludedProcess("StartMenuExperienceHost", @"C:\Windows\SystemApps\StartMenuExperienceHost\StartMenuExperienceHost.exe") &&
            !GpuPreferenceMath.IsPreEngageDwmSpikeExcludedProcess("SomeCustomApp", @"C:\Apps\SomeCustomApp.exe"),
            "GpuPreferenceMath dynamically includes arbitrary visible desktop apps while excluding OS hosts and panel overlays");

        var rankedDwm = GpuPreferenceMath.SelectPreEngageDwmSpikeCandidates(new[]
        {
            new GpuPreferenceMath.PreEngageWindowCandidate(101, "explorer", @"C:\Windows\explorer.exe", IsForeground: true, HasDwmBackdropOrLayered: true, StartedBeforeEngage: true, JustRoutedThisSession: false, ZOrderRank: 0, WindowArea: 1920 * 48),
            new GpuPreferenceMath.PreEngageWindowCandidate(102, "AlreadyRestarted", @"C:\Apps\AlreadyRestarted.exe", IsForeground: true, HasDwmBackdropOrLayered: true, StartedBeforeEngage: false, JustRoutedThisSession: false, ZOrderRank: 1, WindowArea: 1000 * 700),
            new GpuPreferenceMath.PreEngageWindowCandidate(103, "BgIdleTool", @"C:\Apps\BgIdleTool.exe", IsForeground: false, HasDwmBackdropOrLayered: false, StartedBeforeEngage: true, JustRoutedThisSession: false, ZOrderRank: 4, WindowArea: 800 * 600),
            new GpuPreferenceMath.PreEngageWindowCandidate(104, "AnyBlurredApp", @"C:\Apps\AnyBlurredApp.exe", IsForeground: true, HasDwmBackdropOrLayered: true, StartedBeforeEngage: true, JustRoutedThisSession: true, ZOrderRank: 2, WindowArea: 1200 * 800)
        });
        Assert(
            rankedDwm.Count == 2 &&
            rankedDwm[0].ProcessName == "AnyBlurredApp" &&
            rankedDwm[1].ProcessName == "BgIdleTool",
            "SelectPreEngageDwmSpikeCandidates ranks pre-engage blurred/foreground apps first and ignores post-engage or OS hosts");

        Assert(
            IddSharedSlotMath.IsClaimedSlotHealthy(IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 1366, 768, 1366, 768, 4200u, ownerAlive: true) &&
            !IddSharedSlotMath.IsClaimedSlotHealthy(IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 1366, 768, 1366, 768, 4200u, ownerAlive: false) &&
            !IddSharedSlotMath.IsClaimedSlotHealthy(IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 1920, 1080, 1366, 768, 4200u, ownerAlive: true) &&
            !IddSharedSlotMath.IsClaimedSlotHealthy(0x1234u, IddSharedSlotMath.ExpectedVersion, 1366, 768, 1366, 768, 4200u, ownerAlive: true) &&
            !IddSharedSlotMath.IsClaimedSlotHealthy(IddSharedSlotMath.ExpectedMagic, IddSharedSlotMath.ExpectedVersion, 1366, 768, 1366, 768, 4u, ownerAlive: true),
            "IddSharedSlotMath.IsClaimedSlotHealthy keeps idle slots alive when owner process is alive and rejects dead/mismatched slots");

        Assert(
            BoostGovernorMath.ComputeEffectiveAutoReclaimCooldownMs(89, 700, 84, 600_000L) == 600_000L &&
            BoostGovernorMath.ComputeEffectiveAutoReclaimCooldownMs(92, 620, 84, 360_000L) == 360_000L &&
            BoostGovernorMath.ComputeEffectiveAutoReclaimCooldownMs(89, 700, 84, 45_000L) == 180_000L &&
            BoostGovernorMath.ComputeEffectiveAutoReclaimCooldownMs(96, 500, 84, 600_000L) == 180_000L &&
            BoostGovernorMath.ComputeEffectiveAutoReclaimCooldownMs(88, 300, 84, 600_000L) == 180_000L,
            "BoostGovernorMath.ComputeEffectiveAutoReclaimCooldownMs stops 45s thrashing loops on 8GB systems and only shortens under true <350MB/>=95% pressure");

        var monList = new[]
        {
            new MonitorRect(0, 0, 1920, 1080),
            new MonitorRect(1920, 0, 1366, 768)
        };
        var parkedList = new[]
        {
            new MonitorRect(3286, 0, 1920, 1080),
            new MonitorRect(5206, 0, 1366, 768)
        };
        int maxIdx1 = WindowLayoutSnapshotMath.FindOwningMonitorIndex(new MonitorRect(-8, -8, 1936, 1096), monList);
        int normIdx2 = WindowLayoutSnapshotMath.FindOwningMonitorIndex(new MonitorRect(2020, 60, 1000, 620), monList);
        var capMon2 = new CapturedWindowLayout(
            new IntPtr(1002),
            normIdx2,
            IsZoomed: false,
            IsIconic: false,
            OriginalRect: new MonitorRect(2020, 60, 1000, 620),
            OriginalNormalRect: new MonitorRect(2020, 60, 1000, 620),
            RelLeft: 100,
            RelTop: 60,
            Width: 1000,
            Height: 620);
        var restoredMon2 = WindowLayoutSnapshotMath.ComputeRestoredNormalRect(capMon2, monList[1]);

        Assert(
            maxIdx1 == 0 &&
            normIdx2 == 1 &&
            restoredMon2 == new MonitorRect(2020, 60, 1000, 620) &&
            !WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(restoredMon2, monList[1], parkedList) &&
            WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(new MonitorRect(5250, 40, 1000, 620), monList[1], parkedList) &&
            WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(new MonitorRect(200, 100, 1000, 620), monList[1], parkedList),
            "WindowLayoutSnapshotMath preserves exact monitor ownership and detects cross-monitor / parked drift cleanly");

        const string sampleWpCfg = """
        {
          "TestUser": {
            "general": {
              "wallpaperconfig": {
                "selectedwallpapers": {
                  "Monitor0": { "file": "C:/WP/main1/scene.pkg" },
                  "Monitor1": { "file": "C:/WP/main2/scene.pkg" }
                }
              },
              "wproperties": {
                "C:/WP/main1/scene.pkg": {
                  "Monitor0": { "rate": 60, "bloom": true }
                }
              },
              "monitormap": {
                "\\\\.\\DISPLAY1": { "location": 0, "timestamp": 100 },
                "\\\\.\\DISPLAY2": { "location": 1, "timestamp": 100 },
                "\\\\.\\DISPLAY6": { "location": 2, "timestamp": 100 },
                "\\\\.\\DISPLAY7": { "location": 3, "timestamp": 100 }
              }
            }
          }
        }
        """;
        var savedWp = WallpaperConfigParser.BuildSavedVirtualAssignments(
            sampleWpCfg,
            new[] { (@"\\.\DISPLAY1", @"\\.\DISPLAY6"), (@"\\.\DISPLAY2", @"\\.\DISPLAY7") });
        int liveLoc1 = WallpaperConfigParser.ResolveMonitorLocationForDevice(sampleWpCfg, @"\\.\DISPLAY6");
        int liveLoc2 = WallpaperConfigParser.ResolveMonitorLocationForDevice(sampleWpCfg, @"\\.\DISPLAY7");

        Assert(
            savedWp.Count == 2 &&
            savedWp[0].VirtualLocation == 2 &&
            savedWp[0].WallpaperFile == "C:/WP/main1/scene.pkg" &&
            !string.IsNullOrWhiteSpace(savedWp[0].PropertiesJson) &&
            savedWp[0].PropertiesJson!.Contains("bloom") &&
            savedWp[1].VirtualLocation == 3 &&
            savedWp[1].WallpaperFile == "C:/WP/main2/scene.pkg" &&
            liveLoc1 == 2 &&
            liveLoc2 == 3,
            "WallpaperConfigParser builds saved virtual wallpaper assignments with properties and resolves live Monitor indices cleanly");

        var snappedMon2 = new CapturedWindowLayout(
            new IntPtr(2002),
            MonitorIndex: 1,
            IsZoomed: false,
            IsIconic: false,
            OriginalRect: new MonitorRect(1920, 0, 683, 720),
            OriginalNormalRect: new MonitorRect(1920, 0, 683, 720),
            RelLeft: 0,
            RelTop: 0,
            Width: 683,
            Height: 720);
        var restoredSnapMon2 = WindowLayoutSnapshotMath.ComputeRestoredNormalRect(snappedMon2, monList[1]);
        var driftedMaxToMon1 = new MonitorRect(-8, -8, 1936, 1096);
        Assert(
            restoredSnapMon2 == new MonitorRect(1920, 0, 683, 720) &&
            WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(driftedMaxToMon1, monList[1], parkedList) &&
            !WindowLayoutSnapshotMath.HasWindowDriftedFromMonitor(new MonitorRect(1912, -8, 1382, 784), monList[1], parkedList),
            "WindowLayoutSnapshotMath preserves Aero-snapped Monitor 2 bounds and detects cross-monitor maximized drift accurately");

        Assert(
            !LockMirrorDesktopMath.ShouldStopWinlogonMirror("Winlogon", 5, 5000) &&
            !LockMirrorDesktopMath.ShouldStopWinlogonMirror("", 0, 500) &&
            LockMirrorDesktopMath.ShouldStopWinlogonMirror("", 0, 2000) &&
            !LockMirrorDesktopMath.ShouldStopWinlogonMirror("Default", 1, 0) &&
            LockMirrorDesktopMath.ShouldStopWinlogonMirror("Default", 2, 0),
            "LockMirrorDesktopMath debounces transient empty desktop and requires 2 explicit non-Winlogon polls before stopping");

        var zoomedCap1 = new CapturedWindowLayout(new IntPtr(3001), 0, true, false, default, default, 0, 0, 0, 0);
        var zoomedCap2 = new CapturedWindowLayout(new IntPtr(3002), 1, true, false, default, default, 0, 0, 1000, 600);
        var int1 = WindowLayoutSnapshotMath.ComputeMaximizedInteriorRect(zoomedCap1, monList[0]);
        var int2 = WindowLayoutSnapshotMath.ComputeMaximizedInteriorRect(zoomedCap2, monList[1]);
        Assert(
            monList[0].Contains(int1.CenterX, int1.CenterY) &&
            int1 == new MonitorRect(240, 135, 1440, 810) &&
            monList[1].Contains(int2.CenterX, int2.CenterY) &&
            int2 == new MonitorRect(2103, 84, 1000, 600),
            "WindowLayoutSnapshotMath.ComputeMaximizedInteriorRect centers interior rect on target primary and secondary monitors");

        var stateWithDxgi = new LockMirrorState(
            1234,
            1,
            new List<LockMirrorChannelSpec>
            {
                new(@"\\.\DISPLAY6", new MonitorRect(0, 0, 1920, 1080), new MonitorRect(3840, 0, 1920, 1080), 60, 60)
            },
            PreferDxgi: true);
        string stateJson = System.Text.Json.JsonSerializer.Serialize(stateWithDxgi);
        var stateRoundTrip = System.Text.Json.JsonSerializer.Deserialize<LockMirrorState>(stateJson);
        string legacyJson = """{"GhostPid":1234,"SessionId":1,"Channels":[{"VddDeviceName":"\\\\.\\DISPLAY6","VddBounds":{"Left":0,"Top":0,"Width":1920,"Height":1080},"PhysicalBounds":{"Left":3840,"Top":0,"Width":1920,"Height":1080},"PhysicalRefreshHz":60,"VirtualRefreshHz":60}]}""";
        var legacyRoundTrip = System.Text.Json.JsonSerializer.Deserialize<LockMirrorState>(legacyJson);
        Assert(
            stateRoundTrip is { PreferDxgi: true, Channels.Count: 1 } &&
            legacyRoundTrip is { PreferDxgi: false, Channels.Count: 1 },
            "LockMirrorState JSON round-trips PreferDxgi and stays backwards-compatible when PreferDxgi is omitted");

        Assert(
            LockMirrorDesktopMath.IsServiceRuntimeFile("WinRT.Runtime.dll") &&
            LockMirrorDesktopMath.IsServiceRuntimeFile("Microsoft.Windows.SDK.NET.dll") &&
            LockMirrorDesktopMath.IsServiceRuntimeFile("System.Text.Json.dll") &&
            LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.Core.dll") &&
            LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.Watchdog.dll") &&
            LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.Watchdog.exe") &&
            LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.Watchdog.deps.json") &&
            LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.Watchdog.runtimeconfig.json") &&
            !LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.App.dll") &&
            !LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.App.exe") &&
            !LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.Core.pdb") &&
            !LockMirrorDesktopMath.IsServiceRuntimeFile("GhostDisplay.Watchdog.pdb"),
            "LockMirrorDesktopMath.IsServiceRuntimeFile includes WinRT.Runtime and all service DLLs/configs while excluding App/PDBs");

        Assert(
            !WindowLayoutSnapshotService.IsRestoreInFlight,
            "WindowLayoutSnapshotService.IsRestoreInFlight defaults to false when idle");

        string tmpShareDir = Path.Combine(Path.GetTempPath(), "GhostDisplayTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpShareDir);
        try
        {
            string livePath = Path.Combine(tmpShareDir, "state.json");
            string swapTmp = livePath + ".tmp";
            File.WriteAllText(livePath, "{\"ok\":1}");
            var readerOpened = new ManualResetEventSlim(false);
            var readerTask = Task.Run(() =>
            {
                using var reader = new FileStream(livePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                readerOpened.Set();
                Thread.Sleep(45);
            });
            readerOpened.Wait(1000);
            File.WriteAllText(swapTmp, "{\"ok\":2}");
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(swapTmp, livePath, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 6)
                {
                    Thread.Sleep(35);
                }
            }
            readerTask.Wait(1000);
            Assert(
                File.ReadAllText(livePath) == "{\"ok\":2}",
                "File.Move retry succeeds cleanly after transient concurrent FileShare.ReadWrite | FileShare.Delete read completes");
        }
        finally
        {
            try { Directory.Delete(tmpShareDir, recursive: true); } catch { }
        }

            Assert(
            MirrorRecoveryMath.DecideRecoveryAction(
                isDesktopAccessible: false,
                isAccessDenied: true,
                isInvalidCallOrDeviceError: false,
                consecutiveFailures: 25,
                failureSpanMs: 120_000,
                hasPresentedValidFrame: true,
                startupElapsedMs: 120_000) == MirrorRecoveryAction.WaitAccessDenied &&
            MirrorRecoveryMath.DecideRecoveryAction(
                isDesktopAccessible: false,
                isAccessDenied: false,
                isInvalidCallOrDeviceError: false,
                consecutiveFailures: 10,
                failureSpanMs: 60_000,
                hasPresentedValidFrame: true,
                startupElapsedMs: 60_000) == MirrorRecoveryAction.WaitAccessDenied,
            "MirrorRecoveryMath holds WaitAccessDenied across long lock-screen sessions without triggering WGC fallback");
    }

    private static void TestLockPolicyAndWallpaperConfigSyncAndMinWindowRestore()
    {
        Assert(
            LockMirrorDesktopMath.ComputeStartFailureBackoffMs(0) == 0 &&
            LockMirrorDesktopMath.ComputeStartFailureBackoffMs(1) == 1000 &&
            LockMirrorDesktopMath.ComputeStartFailureBackoffMs(2) == 1500 &&
            LockMirrorDesktopMath.ComputeStartFailureBackoffMs(3) == 2500 &&
            LockMirrorDesktopMath.ComputeStartFailureBackoffMs(10) == 2500,
            "LockMirrorDesktopMath.ComputeStartFailureBackoffMs returns expected backoff schedule");

        string sampleCfg = """
        {
          "?installdirectory": "C:/Desktop/Wallpaper engine/wallpaper64.exe",
          "TestUser": {
            "general": {
              "user": {
                "monitormap": {
                  "//?/DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": { "location": 0, "timestamp": 100 },
                  "//?/DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": { "location": 1, "timestamp": 100 },
                  "//?/DISPLAY#MTT1337#1&28a6823a&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": { "location": 2, "timestamp": 200 },
                  "//?/DISPLAY#MTT1337#1&15ecd195&4&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}": { "location": 3, "timestamp": 200 }
                },
                "usermonitors": {
                  "Monitor0": { "videoaudiooutput": false },
                  "Monitor1": { "videoaudiooutput": false }
                }
              },
              "wallpaperconfig": {
                "selectedwallpapers": {
                  "Monitor0": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg" },
                  "Monitor1": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg" },
                  "Monitor2": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg" },
                  "Monitor3": { "file": "C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg" }
                }
              }
            },
            "wproperties": {
              "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg": {
                "Monitor0": { "volume": 0, "wcc_v": "k23_b", "wec_e": true, "wec_sa": 100 },
                "Monitor2": { "volume": 0 }
              }
            }
          }
        }
        """;

        var pairs = new List<(string PhysicalPath, string VirtualPath)>
        {
            (@"\\?\DISPLAY#CMN1521#4&26abd569&3&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", @"\\?\DISPLAY#MTT1337#1&28a6823a&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"),
            (@"\\?\DISPLAY#SAM06A3#4&26abd569&3&UID4145#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", @"\\?\DISPLAY#MTT1337#1&15ecd195&4&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}")
        };

        var skipSync = WallpaperConfigParser.ParseVirtualSyncEntries(sampleCfg, pairs, forceOpen: false);
        var forceSync = WallpaperConfigParser.ParseVirtualSyncEntries(sampleCfg, pairs, forceOpen: true);
        Assert(
            skipSync.Count == 0 && forceSync.Count == 2 && forceSync[0].VirtualLocation == 2 && forceSync[1].VirtualLocation == 3,
            "WallpaperConfigParser.ParseVirtualSyncEntries respects forceOpen=true even when stale Monitor2/Monitor3 match");

        bool synced = WallpaperConfigParser.TryBuildSyncedVirtualConfigJson(
            sampleCfg,
            pairs,
            fallbackPhysicalWallpapers: null,
            out string updatedJson,
            out int syncedWps,
            out int syncedPropMons);
        Assert(
            synced && syncedWps == 2 && syncedPropMons == 1 &&
            updatedJson.Contains("\"Monitor2\"") &&
            updatedJson.Contains("\"wcc_v\": \"k23_b\"") &&
            updatedJson.Contains("\"wec_sa\": 100"),
            "WallpaperConfigParser.TryBuildSyncedVirtualConfigJson deep-clones built-in wproperties + usermonitors to virtual monitors");

        bool idempotentSecondCall = WallpaperConfigParser.TryBuildSyncedVirtualConfigJson(
            updatedJson,
            pairs,
            new Dictionary<int, string>
            {
                [0] = "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg",
                [1] = "C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg"
            },
            out _,
            out _,
            out _);
        Assert(
            !idempotentSecondCall,
            "WallpaperConfigParser.TryBuildSyncedVirtualConfigJson is idempotent once virtual monitors match physical settings");

        using (var doc = JsonDocument.Parse(updatedJson))
        {
            var sel = doc.RootElement.GetProperty("TestUser").GetProperty("general").GetProperty("wallpaperconfig").GetProperty("selectedwallpapers");
            var w0 = doc.RootElement.GetProperty("TestUser").GetProperty("wproperties").GetProperty("C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg").GetProperty("Monitor0");
            Assert(
                sel.TryGetProperty("Monitor2", out _) && sel.TryGetProperty("Monitor3", out _) &&
                !sel.TryGetProperty("Monitor0", out _) && !sel.TryGetProperty("Monitor1", out _) &&
                w0.GetProperty("wec_sa").GetInt32() == 100,
                "WallpaperConfigParser sets virtual selectedwallpapers, clears parked selectedwallpapers, and preserves Monitor0 wproperties");
        }

        // Simulate Wallpaper Engine launched *after* engaging (selectedwallpapers already only has Monitor2/Monitor3, Monitor2 wproperties missing wcc_v/wec_*)
        string postEngageMissingPropsCfg = sampleCfg
            .Replace("\"Monitor0\": { \"file\": \"C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg\" },\r\n", "")
            .Replace("\"Monitor1\": { \"file\": \"C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg\" },\r\n", "");
        var savedFallback = new Dictionary<int, string>
        {
            [0] = "C:/Desktop/Wallpaper engine/projects/myprojects/3513326485/scene.pkg",
            [1] = "C:/Desktop/Wallpaper engine/projects/myprojects/3242549151/scene.pkg"
        };
        bool postEngageSynced = WallpaperConfigParser.TryBuildSyncedVirtualConfigJson(
            postEngageMissingPropsCfg,
            pairs,
            savedFallback,
            out string postEngageUpdatedJson,
            out int postEngageWps,
            out int postEngagePropMons);
        bool postEngageIdempotent = WallpaperConfigParser.TryBuildSyncedVirtualConfigJson(
            postEngageUpdatedJson,
            pairs,
            savedFallback,
            out _,
            out _,
            out _);
        Assert(
            postEngageSynced && postEngageWps == 2 && postEngagePropMons == 1 &&
            !postEngageIdempotent &&
            postEngageUpdatedJson.Contains("\"wcc_v\": \"k23_b\"") &&
            postEngageUpdatedJson.Contains("\"wec_sa\": 100"),
            "WallpaperConfigParser.TryBuildSyncedVirtualConfigJson syncs full built-in properties via saved fallback even when Wallpaper Engine launches after engage");

        // Test LockScreenPolicyService round-trip safely under HKCU test subkey
        string testSubKey = @"Software\GhostDisplayUnitTest_" + Guid.NewGuid().ToString("N");
        string tmpDir = Path.Combine(Path.GetTempPath(), "GhostPolicyTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string backupPath = Path.Combine(tmpDir, "lock_policy_backup.json");
        try
        {
            // Case 1: key & value did not originally exist
            bool en1 = LockScreenPolicyService.EnableSkipLockCurtainInRoot(Microsoft.Win32.Registry.CurrentUser, testSubKey, backupPath);
            using (var k1 = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(testSubKey))
            {
                Assert(en1 && k1 != null && Convert.ToInt32(k1.GetValue(LockScreenPolicyService.ValueName)) == 1,
                    "LockScreenPolicyService enables NoLockScreen=1 and creates backup when key originally absent");
            }

            // Re-enabling preserves original backup state (KeyExisted=false, ValueExisted=false)
            string backupBefore = File.ReadAllText(backupPath);
            bool en2 = LockScreenPolicyService.EnableSkipLockCurtainInRoot(Microsoft.Win32.Registry.CurrentUser, testSubKey, backupPath);
            Assert(en2 && File.ReadAllText(backupPath) == backupBefore,
                "LockScreenPolicyService preserves original backup on idempotent repeat enable");

            bool rest1 = LockScreenPolicyService.RestoreIfModifiedInRoot(Microsoft.Win32.Registry.CurrentUser, testSubKey, backupPath);
            using var kAfter1 = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(testSubKey);
            Assert(rest1 && kAfter1 == null && !File.Exists(backupPath),
                "LockScreenPolicyService restores absent key/value cleanly and deletes backup");

            // Case 2: pre-existing value=0 is preserved and restored
            using (var pre = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(testSubKey, true))
                pre!.SetValue(LockScreenPolicyService.ValueName, 0, Microsoft.Win32.RegistryValueKind.DWord);
            bool en3 = LockScreenPolicyService.EnableSkipLockCurtainInRoot(Microsoft.Win32.Registry.CurrentUser, testSubKey, backupPath);
            bool rest2 = LockScreenPolicyService.RestoreIfModifiedInRoot(Microsoft.Win32.Registry.CurrentUser, testSubKey, backupPath);
            using var kAfter2 = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(testSubKey);
            Assert(en3 && rest2 && kAfter2 != null && Convert.ToInt32(kAfter2.GetValue(LockScreenPolicyService.ValueName)) == 0,
                "LockScreenPolicyService restores pre-existing NoLockScreen=0 value cleanly");
        }
        finally
        {
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // Real Win32 minimized-from-maximized & minimized-normal window preservation test
        var screens = System.Windows.Forms.Screen.AllScreens;
        var mon0 = screens.Length > 0
            ? new MonitorRect(screens[0].Bounds.Left, screens[0].Bounds.Top, screens[0].Bounds.Width, screens[0].Bounds.Height)
            : new MonitorRect(0, 0, 1920, 1080);
        var mon1 = screens.Length > 1
            ? new MonitorRect(screens[1].Bounds.Left, screens[1].Bounds.Top, screens[1].Bounds.Width, screens[1].Bounds.Height)
            : new MonitorRect(mon0.Right, mon0.Top, 1366, 768);
        var parkedMon0 = new MonitorRect(mon0.Right + mon1.Width, 0, mon0.Width, mon0.Height);

        IntPtr hMinMax = IntPtr.Zero;
        IntPtr hMinNorm = IntPtr.Zero;
        IntPtr hVisMax = IntPtr.Zero;
        System.Windows.Forms.Form? fMinMax = null, fMinNorm = null, fVisMax = null;
        System.Windows.Forms.ApplicationContext? winCtx = null;
        using var winReady = new ManualResetEventSlim(false);
        var winThread = new Thread(() =>
        {
            winCtx = new System.Windows.Forms.ApplicationContext();
            fMinMax = new System.Windows.Forms.Form
            {
                Text = "GhostMinMaxTest",
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                ShowInTaskbar = false,
                Bounds = new System.Drawing.Rectangle(mon0.Left + 80, mon0.Top + 80, 640, 400)
            };
            fMinNorm = new System.Windows.Forms.Form
            {
                Text = "GhostMinNormTest",
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                ShowInTaskbar = false,
                Bounds = new System.Drawing.Rectangle(mon0.Left + 140, mon0.Top + 140, 700, 420)
            };
            fVisMax = new System.Windows.Forms.Form
            {
                Text = "GhostVisMaxTest",
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                ShowInTaskbar = false,
                Bounds = new System.Drawing.Rectangle(mon1.Left + 60, mon1.Top + 60, 500, 340)
            };

            fMinMax.Show();
            System.Windows.Forms.Application.DoEvents();
            fMinMax.WindowState = System.Windows.Forms.FormWindowState.Maximized;
            System.Windows.Forms.Application.DoEvents();
            fMinMax.WindowState = System.Windows.Forms.FormWindowState.Minimized;
            System.Windows.Forms.Application.DoEvents();

            fMinNorm.Show();
            System.Windows.Forms.Application.DoEvents();
            fMinNorm.WindowState = System.Windows.Forms.FormWindowState.Minimized;
            System.Windows.Forms.Application.DoEvents();

            fVisMax.Show();
            System.Windows.Forms.Application.DoEvents();
            fVisMax.WindowState = System.Windows.Forms.FormWindowState.Maximized;
            System.Windows.Forms.Application.DoEvents();

            hMinMax = fMinMax.Handle;
            hMinNorm = fMinNorm.Handle;
            hVisMax = fVisMax.Handle;
            winReady.Set();
            System.Windows.Forms.Application.Run(winCtx);
        });
        winThread.SetApartmentState(ApartmentState.STA);
        winThread.Start();

        try
        {
            bool ok = winReady.Wait(3000) && hMinMax != IntPtr.Zero && hMinNorm != IntPtr.Zero && hVisMax != IntPtr.Zero;
            Thread.Sleep(150);

            var captured = WindowLayoutSnapshotService.Capture(new[] { mon0, mon1 }, excludeOwnProcess: false);
            int idxMinMax = -1, idxMinNorm = -1, idxVisMax = -1;
            for (int ci = 0; ci < captured.Count; ci++)
            {
                if (captured[ci].Hwnd == hMinMax) idxMinMax = ci;
                else if (captured[ci].Hwnd == hMinNorm) idxMinNorm = ci;
                else if (captured[ci].Hwnd == hVisMax) idxVisMax = ci;
            }
            Assert(
                ok && idxMinMax >= 0 && captured[idxMinMax].IsIconic && captured[idxMinMax].IsZoomed &&
                idxMinNorm >= 0 && captured[idxMinNorm].IsIconic && !captured[idxMinNorm].IsZoomed &&
                idxVisMax >= 0 && !captured[idxVisMax].IsIconic && captured[idxVisMax].IsZoomed && captured[idxVisMax].MonitorIndex == 1,
                "WindowLayoutSnapshotService.Capture preserves WPF_RESTORETOMAXIMIZED for minimized windows and tracks Monitor 2 maximized window");

            if (idxMinMax >= 0 && idxMinNorm >= 0 && idxVisMax >= 0)
            {
                var cMinMax = captured[idxMinMax];
                var cMinNorm = captured[idxMinNorm];
                var cVisMax = captured[idxVisMax];
                // Simulate SetDisplayConfig popping minimized windows up onto a parked/shifted location and moving VisMax
                fMinMax!.BeginInvoke(() =>
                {
                    fMinMax.WindowState = System.Windows.Forms.FormWindowState.Normal;
                    fMinMax.WindowState = System.Windows.Forms.FormWindowState.Maximized;
                    fMinNorm!.WindowState = System.Windows.Forms.FormWindowState.Normal;
                    fVisMax!.WindowState = System.Windows.Forms.FormWindowState.Normal;
                    fVisMax.Bounds = new System.Drawing.Rectangle(mon0.Left + 50, mon0.Top + 50, 500, 340);
                });
                Thread.Sleep(220);

                var targets = new Dictionary<int, MonitorRect> { [0] = mon0, [1] = mon1 };
                WindowLayoutSnapshotService.Restore(
                    new[] { cMinMax, cMinNorm, cVisMax },
                    targets,
                    new[] { parkedMon0 },
                    onlyIfDrifted: false);
                Thread.Sleep(750);

                var wpMinMax = new Win32Native.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>() };
                Win32Native.GetWindowPlacement(hMinMax, ref wpMinMax);
                var wpMinNorm = new Win32Native.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>() };
                Win32Native.GetWindowPlacement(hMinNorm, ref wpMinNorm);

                Win32Native.GetWindowRect(hVisMax, out var visWr);
                var visRect = new MonitorRect(visWr.Left, visWr.Top, visWr.Width, visWr.Height);

                Assert(
                    Win32Native.IsIconic(hMinMax) &&
                    (wpMinMax.flags & Win32Native.WPF_RESTORETOMAXIMIZED) != 0 &&
                    Win32Native.IsIconic(hMinNorm) &&
                    (wpMinNorm.flags & Win32Native.WPF_RESTORETOMAXIMIZED) == 0 &&
                    !Win32Native.IsIconic(hVisMax) &&
                    Win32Native.IsZoomed(hVisMax) &&
                    mon1.Contains(visRect.CenterX, visRect.CenterY),
                    "WindowLayoutSnapshotService.Restore re-minimizes popped-up windows, keeps WPF_RESTORETOMAXIMIZED, and restores Monitor 2 maximized window");
            }
        }
        finally
        {
            try { fMinMax?.BeginInvoke(() => winCtx?.ExitThread()); } catch { }
            winThread.Join(1000);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static void TestPcieLinkHealthMath()
    {
        Assert(
            PcieLinkHealthMath.ParsePstateNumber("P0") == 0 &&
            PcieLinkHealthMath.ParsePstateNumber("p3") == 3 &&
            PcieLinkHealthMath.ParsePstateNumber("P8") == 8 &&
            PcieLinkHealthMath.ParsePstateNumber("—") == -1 &&
            PcieLinkHealthMath.ParsePstateNumber(null) == -1,
            "PcieLinkHealthMath.ParsePstateNumber parses valid P-states and rejects invalid strings");

        Assert(
            PcieLinkHealthMath.IsLinkDegradedUnderLoad(true, 1, 4, "P0", 60, 50.0, false) &&
            PcieLinkHealthMath.IsLinkDegradedUnderLoad(true, 1, 4, "P3", 16, 15.0, false) &&
            PcieLinkHealthMath.IsLinkDegradedUnderLoad(true, 1, 4, "P3", 5, 15.0, true) &&
            PcieLinkHealthMath.IsLinkDegradedUnderLoad(true, 2, 4, "P0", 50, 45.0, false) &&
            !PcieLinkHealthMath.IsLinkDegradedUnderLoad(true, 4, 4, "P0", 60, 50.0, false) &&
            !PcieLinkHealthMath.IsLinkDegradedUnderLoad(true, 1, 4, "P8", 2, 2.0, false) &&
            !PcieLinkHealthMath.IsLinkDegradedUnderLoad(true, 1, 4, "P3", 4, 5.0, false) &&
            !PcieLinkHealthMath.IsLinkDegradedUnderLoad(false, 1, 4, "P0", 60, 50.0, false),
            "PcieLinkHealthMath.IsLinkDegradedUnderLoad catches Gen1/4 choke under load without idle P8 false positives");

        Assert(
            PcieLinkHealthMath.IsLinkHealthy(true, 4, 4) &&
            !PcieLinkHealthMath.IsLinkHealthy(true, 1, 4) &&
            !PcieLinkHealthMath.IsLinkHealthy(false, 4, 4),
            "PcieLinkHealthMath.IsLinkHealthy detects recovery to max PCIe generation");

        Assert(
            PcieLinkHealthMath.EstimateBandwidthPenaltyFactor(1, 4) == 8 &&
            PcieLinkHealthMath.EstimateBandwidthPenaltyFactor(1, 3) == 4 &&
            PcieLinkHealthMath.EstimateBandwidthPenaltyFactor(2, 4) == 4 &&
            PcieLinkHealthMath.EstimateBandwidthPenaltyFactor(4, 4) == 1,
            "PcieLinkHealthMath.EstimateBandwidthPenaltyFactor computes expected link choke multiplier");
    }

    private static void TestHybridCpuTopologyAndCryoRules()
    {
        var mockHybrid = new List<CpuSetDescriptor>();
        uint id = 256;
        for (byte c = 0; c < 4; c++)
        {
            mockHybrid.Add(new CpuSetDescriptor(id++, c, (byte)(c * 2), 1, false, false));
            mockHybrid.Add(new CpuSetDescriptor(id++, c, (byte)(c * 2 + 1), 1, false, false));
        }
        for (byte c = 4; c < 8; c++)
        {
            mockHybrid.Add(new CpuSetDescriptor(id++, c, (byte)(4 + c), 0, false, false));
        }

        var part = HybridCpuTopologyMath.PartitionCpuSets(mockHybrid);
        Assert(
            part.IsHybrid && part.PCoreCount == 4 && part.ECoreCount == 4 &&
            part.PCoreIds.Length == 8 && part.ECoreIds.Length == 4,
            "HybridCpuTopologyMath.PartitionCpuSets partitions 4P(8T)+4E(4T) accurately");

        var uniform = new[]
        {
            new CpuSetDescriptor(256, 0, 0, 0, false, false),
            new CpuSetDescriptor(257, 0, 1, 0, false, false),
            new CpuSetDescriptor(258, 1, 2, 0, false, false),
            new CpuSetDescriptor(259, 1, 3, 0, false, false)
        };
        var uniformPart = HybridCpuTopologyMath.PartitionCpuSets(uniform);
        Assert(!uniformPart.IsHybrid && uniformPart.PCoreCount == 2,
            "HybridCpuTopologyMath.PartitionCpuSets disables hybrid caging on uniform CPUs");

        Assert(
            HybridCpuTopologyMath.ShouldCageProcessToECores("Discord", false, false, false, false, false) &&
            !HybridCpuTopologyMath.ShouldCageProcessToECores("Discord", false, false, false, isAudioActive: true, false) &&
            !HybridCpuTopologyMath.ShouldCageProcessToECores("cs2", false, false, isGameOrExcluded: true, false, false) &&
            !HybridCpuTopologyMath.ShouldCageProcessToECores("chrome", false, isForegroundTree: true, false, false, false) &&
            !HybridCpuTopologyMath.ShouldCageProcessToECores("dwm", isProtected: true, false, false, false, false),
            "HybridCpuTopologyMath.ShouldCageProcessToECores cages background notification/browser apps unless audio, foreground, game, or protected");

        Assert(
            HybridCpuTopologyMath.ShouldApplyRunawayJobCap("msedge", false, false, false, false, 24.0, isHighIoTransfer: false) &&
            !HybridCpuTopologyMath.ShouldApplyRunawayJobCap("msedge", false, false, false, false, 12.0, isHighIoTransfer: false) &&
            !HybridCpuTopologyMath.ShouldApplyRunawayJobCap("Antigravity", false, false, false, false, 55.0, isHighIoTransfer: false) &&
            !HybridCpuTopologyMath.ShouldApplyRunawayJobCap("msedge", false, false, false, isAudioActive: true, 30.0, isHighIoTransfer: false),
            "HybridCpuTopologyMath.ShouldApplyRunawayJobCap targets sustained >=18% background CPU hogs while shielding IDEs and audio");

        var gameEpp = HybridCpuTopologyMath.ComputeDynamicEppValues(true, true, false);
        var idleEpp = HybridCpuTopologyMath.ComputeDynamicEppValues(false, false, false);
        var deskEpp = HybridCpuTopologyMath.ComputeDynamicEppValues(true, false, false);
        Assert(
            gameEpp == (0u, 4u) && idleEpp == (75u, 2u) && deskEpp == (45u, 4u),
            "HybridCpuTopologyMath.ComputeDynamicEppValues selects dynamic HWP EPP and Hetero policies");

        Assert(
            GhostCryoMath.IsCryoShieldedProcess("Discord") &&
            GhostCryoMath.IsCryoShieldedProcess("WhatsApp") &&
            GhostCryoMath.IsCryoShieldedProcess("Telegram") &&
            GhostCryoMath.IsCryoShieldedProcess("Slack") &&
            GhostCryoMath.IsCryoShieldedProcess("Teams") &&
            GhostCryoMath.IsCryoShieldedProcess("Outlook") &&
            GhostCryoMath.IsCryoShieldedProcess("olk") &&
            GhostCryoMath.IsCryoShieldedProcess("Rave") &&
            GhostCryoMath.IsCryoShieldedProcess("FreeAlarmClock") &&
            GhostCryoMath.IsCryoShieldedProcess("WpnUserService") &&
            GhostCryoMath.IsCryoShieldedProcess("Antigravity") &&
            GhostCryoMath.IsCryoShieldedProcess("NotchPixel") &&
            GhostCryoMath.IsCryoShieldedProcess("Taskmgr") &&
            GhostCryoMath.IsCryoShieldedProcess("Windhawk") &&
            !GhostCryoMath.ShouldFreezeProcess("Discord", false, false, false, false, false, false, 0, true, 600, 999) &&
            !GhostCryoMath.ShouldFreezeProcess("WhatsApp", false, false, false, false, false, false, 0, true, 600, 999) &&
            !GhostCryoMath.ShouldFreezeProcess("Telegram", false, false, false, false, false, false, 0, true, 600, 999) &&
            !GhostCryoMath.ShouldFreezeProcess("NotchPixel", false, false, false, false, false, false, 0, true, 600, 999),
            "GhostCryoMath NEVER freezes messaging, notification, alarm, mail, NotchPixel, Taskmgr, or IDE processes");

        Assert(
            HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("firefox", false, false, false, false, false, false, 1024, true, 45) &&
            HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("chrome", false, false, false, false, false, false, 1024, true, 45) &&
            HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("liner", false, false, false, false, false, false, 1024, true, 35) &&
            HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("FPilot", false, false, false, false, false, false, 1024, true, 35) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("Discord", false, false, false, false, false, false, 0, true, 600) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("WhatsApp", false, false, false, false, false, false, 0, true, 600) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("Antigravity", false, false, false, false, false, false, 0, true, 600) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("firefox", false, false, false, hasVisibleUnminimizedWindow: true, false, false, 0, true, 150) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("firefox", false, false, false, false, sameFamilyHasVisibleUnminimizedWindow: true, false, 0, true, 150) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("spotify", false, false, false, false, false, isAudioActive: true, 0, true, 300) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("firefox", false, false, false, false, false, false, 256_000, true, 300) &&
            !HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep("firefox", false, false, false, false, false, false, 0, true, 15),
            "HybridCpuTopologyMath.ShouldApplyMinimizedDeepSleep throttles minimized idle Firefox/browsers/Liner/File Pilot after >=30s without NtSuspendProcess while shielding notifications, IDEs, audio, visible windows, and I/O");

        Assert(
            GhostCryoMath.ShouldFreezeProcess("winword", false, false, false, false, false, false, 1024, true, 60, 120) &&
            GhostCryoMath.ShouldFreezeProcess("FPilot", false, false, false, false, false, false, 1024, true, 60, 120) &&
            !GhostCryoMath.ShouldFreezeProcess("firefox", false, false, false, false, false, false, 0, true, 300, 120, manualForce: false) &&
            !GhostCryoMath.ShouldFreezeProcess("chrome", false, false, false, false, false, false, 0, true, 300, 120, manualForce: false) &&
            !GhostCryoMath.ShouldFreezeProcess("liner", false, false, false, false, false, false, 0, true, 300, 120, manualForce: false),
            "GhostCryoMath never auto-suspends multi-process Gecko/Chromium/Electron families so GPU IPC deadlocks are impossible");

        uint famCapDiscord = 0;
        uint famCapIde = 0;
        uint famCapAudio = 0;
        Assert(
            HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS("Discord", false, false, false, false, 20) &&
            HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS("liner", false, false, false, false, 20) &&
            HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS("SnippingTool", false, false, false, false, 20) &&
            HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS("chrome", false, false, false, false, 20) &&
            !HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS("Discord", false, false, false, isAudioActive: true, 60) &&
            !HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS("Discord", false, isForegroundTree: true, false, false, 60) &&
            !HybridCpuTopologyMath.ShouldApplyBackgroundFamilyEcoQoS("Antigravity", false, false, false, false, 60) &&
            HybridCpuTopologyMath.ShouldApplyFamilyRunawayJobCap("Discord", false, false, false, false, 8.0, false, out famCapDiscord) &&
            famCapDiscord == HybridCpuTopologyMath.MessagingBackgroundJobCapHundredths &&
            !HybridCpuTopologyMath.ShouldApplyFamilyRunawayJobCap("Discord", false, false, false, isAudioActive: true, 12.0, false, out famCapAudio) &&
            !HybridCpuTopologyMath.ShouldApplyFamilyRunawayJobCap("Antigravity", false, false, false, false, 20.0, false, out famCapIde),
            "HybridCpuTopologyMath enforces background EcoQoS & 12% family job cap on unfocused silent Discord/Liner/SnippingTool/browsers while shielding active audio and IDEs");

        Assert(
            HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("SearchHost", isProtectedFromCpu: true, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, workingSetMb: 145.0, systemRamPercent: 85, availableRamMb: 900) &&
            HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("StartMenuExperienceHost", isProtectedFromCpu: true, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, workingSetMb: 160.0, systemRamPercent: 85, availableRamMb: 900) &&
            HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("Discord", isProtectedFromCpu: false, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, workingSetMb: 350.0, systemRamPercent: 85, availableRamMb: 900) &&
            !HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("dwm", isProtectedFromCpu: true, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, workingSetMb: 250.0, systemRamPercent: 95, availableRamMb: 200) &&
            !HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("NotchPixel", isProtectedFromCpu: true, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, workingSetMb: 180.0, systemRamPercent: 95, availableRamMb: 200) &&
            !HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("Antigravity", isProtectedFromCpu: false, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, workingSetMb: 900.0, systemRamPercent: 95, availableRamMb: 200) &&
            !HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("Discord", isProtectedFromCpu: false, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: true, workingSetMb: 350.0, systemRamPercent: 95, availableRamMb: 200) &&
            !HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess("SearchHost", isProtectedFromCpu: true, isForegroundTree: false, isGameOrExcluded: false, isAudioActive: false, workingSetMb: 145.0, systemRamPercent: 70, availableRamMb: 2200),
            "HybridCpuTopologyMath.ShouldMicroTrimBackgroundProcess trims dormant shell webviews & Discord under RAM pressure while shielding DWM, NotchPixel, Antigravity, and active audio");

        Assert(
            HybridCpuTopologyMath.ShouldRunKernelPageCombining(isManual: true, userIdleMs: 0) &&
            !HybridCpuTopologyMath.ShouldRunKernelPageCombining(isManual: false, userIdleMs: 500) &&
            HybridCpuTopologyMath.ShouldRunKernelPageCombining(isManual: false, userIdleMs: 20_000) &&
            HybridCpuTopologyMath.IsDwmMemoryLeakDetected("dwm", 1099.8) &&
            HybridCpuTopologyMath.IsDwmMemoryLeakDetected("dwm", 390.0, 1080.0) &&
            !HybridCpuTopologyMath.IsDwmMemoryLeakDetected("dwm", 390.0, 200.0) &&
            !HybridCpuTopologyMath.IsDwmMemoryLeakDetected("dwm", 240.0) &&
            !HybridCpuTopologyMath.IsDwmMemoryLeakDetected("chrome", 1200.0),
            "HybridCpuTopologyMath gates heavy page combining to manual/idle>=15s and detects >=650MB dwm.exe leaks");

        using var sampler = new NativeProcessSampler();
        var samples = sampler.SampleAll();
        using var cur = System.Diagnostics.Process.GetCurrentProcess();
        var self = samples.FirstOrDefault(s => s.Pid == cur.Id);
        Assert(
            samples.Count > 20 &&
            self != null &&
            string.Equals(self.Name, cur.ProcessName, StringComparison.OrdinalIgnoreCase) &&
            self.CreateTimeFileTime > 0 &&
            self.WorkingSetBytes > 1024 * 1024 &&
            self.PrivateBytes > 1024 * 1024,
            "NativeProcessSampler matches Process.GetCurrentProcess() x64 offsets accurately");

        var livePart = HybridCpuCoreService.ProbeHardwareTopology();
        Assert(
            livePart.PCoreCount > 0 &&
            (!livePart.IsHybrid || (livePart.ECoreCount > 0 && livePart.PCoreIds.Length >= livePart.PCoreCount)),
            $"HybridCpuCoreService.ProbeHardwareTopology detects live CPU topology ({livePart.PCoreCount}P/{livePart.ECoreCount}E)");

        string fakeJournal = Path.Combine(Path.GetTempPath(), $"ghost_cryo_test_{Guid.NewGuid():N}.json");
        File.WriteAllText(fakeJournal, System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new GhostCryoService.CryoJournalEntry(cur.Id, 12345L, cur.ProcessName)
        }));
        int fakeResumed = GhostCryoService.ThawAllFromCrashJournal(fakeJournal);
        Assert(fakeResumed == 0 && !File.Exists(fakeJournal),
            "GhostCryoService.ThawAllFromCrashJournal rejects CreateTime mismatch (PID-reuse safe) and cleans journal");

        using (var hybridCapProbe = new HybridCpuCoreService())
            hybridCapProbe.ReleaseAllRunawayCaps();

        Assert(
            !GhostCryoMath.ShouldFreezeProcess("firefox", false, false, false, false, false, false, 0, true, 120, 999, manualForce: false, ownsTopLevelWindow: true) &&
            !GhostCryoMath.ShouldFreezeProcess("FPilot", false, false, false, false, false, false, 0, true, 120, 999, manualForce: false, ownsTopLevelWindow: true) &&
            GhostCryoMath.ShouldFreezeProcess("winword", false, false, false, false, false, false, 0, true, 120, 999, manualForce: false, ownsTopLevelWindow: false),
            "GhostCryoMath protects HWND-owning main UI PIDs from Cryo suspension so taskbar restore clicks never deadlock");

        using var dummyForm = new System.Windows.Forms.Form
        {
            StartPosition = System.Windows.Forms.FormStartPosition.Manual,
            Bounds = new System.Drawing.Rectangle(3286, 50, 800, 600),
            ShowInTaskbar = false
        };
        _ = dummyForm.Handle;
        var wpProbe = new Win32Native.WINDOWPLACEMENT
        {
            length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
        };
        bool gotWp = Win32Native.GetWindowPlacement(dummyForm.Handle, ref wpProbe);
        wpProbe.ptMaxPosition = new Win32Native.POINT { X = -1, Y = -1 };
        wpProbe.rcNormalPosition = new Win32Native.RECT { Left = 80, Top = 60, Right = 960, Bottom = 660 };
        wpProbe.flags = Win32Native.WPF_RESTORETOMAXIMIZED;
        wpProbe.showCmd = (uint)Win32Native.SW_SHOWMINNOACTIVE;
        bool setWp = Win32Native.SetWindowPlacement(dummyForm.Handle, ref wpProbe);
        var wpVerify = new Win32Native.WINDOWPLACEMENT
        {
            length = (uint)Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>()
        };
        Win32Native.GetWindowPlacement(dummyForm.Handle, ref wpVerify);
        Assert(
            gotWp && setWp &&
            wpVerify.rcNormalPosition.Left == 80 &&
            wpVerify.rcNormalPosition.Top == 60 &&
            (wpVerify.flags & Win32Native.WPF_RESTORETOMAXIMIZED) != 0,
            "SetWindowPlacement relocates parked rcNormalPosition onto target monitor cleanly before minimizing");

        // IddCursorBakeMath tests: synthetic 32x32 black-outline + white-fill arrow cursor
        byte[] arrowSprite = new byte[32 * 32 * 4];
        for (int y = 4; y < 20; y++)
        {
            for (int x = 4; x <= y; x++)
            {
                bool border = x == 4 || x == y || y == 19;
                int idx = (y * 32 + x) * 4;
                byte val = border ? (byte)0 : (byte)255;
                arrowSprite[idx + 0] = val;
                arrowSprite[idx + 1] = val;
                arrowSprite[idx + 2] = val;
                arrowSprite[idx + 3] = 255;
            }
        }
        var sig = IddCursorBakeMath.ExtractProbeSignature(arrowSprite, 32, 32, 4, 4);

        byte[] patchWithCursor = new byte[32 * 32 * 4];
        byte[] patchShifted = new byte[32 * 32 * 4];
        byte[] patchAllWhite = new byte[32 * 32 * 4];
        byte[] patchAllBlack = new byte[32 * 32 * 4];
        byte[] patchFlatGray = new byte[32 * 32 * 4];
        for (int i = 0; i < patchWithCursor.Length; i += 4)
        {
            patchWithCursor[i] = 120; patchWithCursor[i + 1] = 130; patchWithCursor[i + 2] = 140; patchWithCursor[i + 3] = 255;
            patchShifted[i] = 120; patchShifted[i + 1] = 130; patchShifted[i + 2] = 140; patchShifted[i + 3] = 255;
            patchAllWhite[i] = 255; patchAllWhite[i + 1] = 255; patchAllWhite[i + 2] = 255; patchAllWhite[i + 3] = 255;
            patchAllBlack[i] = 0; patchAllBlack[i + 1] = 0; patchAllBlack[i + 2] = 0; patchAllBlack[i + 3] = 255;
            patchFlatGray[i] = 128; patchFlatGray[i + 1] = 128; patchFlatGray[i + 2] = 128; patchFlatGray[i + 3] = 255;
        }
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                int idx = (y * 32 + x) * 4;
                if (arrowSprite[idx + 3] == 255)
                {
                    patchWithCursor[idx + 0] = arrowSprite[idx + 0];
                    patchWithCursor[idx + 1] = arrowSprite[idx + 1];
                    patchWithCursor[idx + 2] = arrowSprite[idx + 2];
                    if (x + 1 < 32)
                    {
                        int sIdx = (y * 32 + (x + 1)) * 4;
                        patchShifted[sIdx + 0] = arrowSprite[idx + 0];
                        patchShifted[sIdx + 1] = arrowSprite[idx + 1];
                        patchShifted[sIdx + 2] = arrowSprite[idx + 2];
                    }
                }
            }
        }
        byte[] solidWhiteCursor = new byte[16 * 16 * 4];
        Array.Fill(solidWhiteCursor, (byte)255);
        var monoSig = IddCursorBakeMath.ExtractProbeSignature(solidWhiteCursor, 16, 16, 0, 0);

        Assert(
            sig.CanProbe &&
            IddCursorBakeMath.EvaluateBakedCursorPatch(patchWithCursor, 32 * 4, 32, 32, sig) &&
            IddCursorBakeMath.EvaluateBakedCursorPatch(patchShifted, 32 * 4, 32, 32, sig) &&
            !IddCursorBakeMath.EvaluateBakedCursorPatch(patchAllWhite, 32 * 4, 32, 32, sig) &&
            !IddCursorBakeMath.EvaluateBakedCursorPatch(patchAllBlack, 32 * 4, 32, 32, sig) &&
            !IddCursorBakeMath.EvaluateBakedCursorPatch(patchFlatGray, 32 * 4, 32, 32, sig) &&
            !monoSig.CanProbe,
            "IddCursorBakeMath detects baked software cursors cleanly (exact & 1px shifted) without false positives on flat/solid regions");

        var monoshotPhysList = new[] { new MonitorRect(3286, 0, 1920, 1080) };
        Assert(
            ScreenshotOverlayMath.IsFullscreenScreenshotOverlay("monoshot", "MonoshotOverlayClass", new MonitorRect(3286, 0, 1920, 1080), monoshotPhysList) &&
            ScreenshotOverlayMath.IsFullscreenScreenshotOverlay("Monoshot", "SomeClass", new MonitorRect(3286, 0, 1920, 1080), monoshotPhysList),
            "ScreenshotOverlayMath detects Monoshot fullscreen screenshot overlays");

        Assert(
            SystemBoostMath.IsMultiProcessFamily("acrobat") &&
            SystemBoostMath.IsMultiProcessFamily("canva") &&
            SystemBoostMath.IsMultiProcessFamily("msedgewebview2") &&
            SystemBoostMath.IsMultiProcessFamily("Antigravity") &&
            SystemBoostMath.IsMultiProcessFamily("Zed") &&
            SystemBoostMath.IsMultiProcessFamily("notion") &&
            SystemBoostMath.IsMultiProcessFamily("figma"),
            "SystemBoostMath.IsMultiProcessFamily shields extended multi-process families from single-PID Cryo suspension");

        using (var cryoProbe = new GhostCryoService(Path.Combine(Path.GetTempPath(), $"ghost_cryo_probe_{Guid.NewGuid():N}.json")))
        {
            cryoProbe.PruneExitedProcesses(new HashSet<int>());
            Assert(
                cryoProbe.GetSecondsSinceLastThaw(999999) == double.MaxValue &&
                cryoProbe.GetSecondsSinceLastThawForFamily("nonexistent_app") == double.MaxValue,
                "GhostCryoService tracks and prunes per-PID and per-family thaw cooldowns cleanly");
        }
    }
}
