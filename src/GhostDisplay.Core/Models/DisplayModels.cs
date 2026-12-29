namespace GhostDisplay.Core.Models;

public enum GhostState
{
    Standby,
    Activating,
    Confirming,
    Active,
    PausedBattery,
    PausedGame,
    PausedLock,
    DriverMissing,
    Error
}

public readonly record struct MonitorRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int x, int y) =>
        x >= Left && x < Right && y >= Top && y < Bottom;

    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;

    public long Area => Math.Max(0L, Width) * Math.Max(0L, Height);

    public long IntersectionArea(MonitorRect other)
    {
        int x1 = Math.Max(Left, other.Left);
        int y1 = Math.Max(Top, other.Top);
        int x2 = Math.Min(Right, other.Right);
        int y2 = Math.Min(Bottom, other.Bottom);
        if (x2 <= x1 || y2 <= y1) return 0;
        return (long)(x2 - x1) * (y2 - y1);
    }
}

public readonly record struct VddModeRequirement(uint Width, uint Height, uint RefreshHz);

public sealed record MirrorPairRecord(string VddDevicePath, string PhysicalDevicePath);

public readonly record struct GlassPortalRect(
    IntPtr Hwnd,
    MonitorRect VirtualShadow,
    MonitorRect PhysicalTarget,
    MonitorRect VirtualMonitor,
    MonitorRect PhysicalMonitor,
    int OffsetX,
    int OffsetY,
    uint ProcessId = 0);

public readonly record struct BridgedGlassHandle(
    IntPtr Hwnd,
    MonitorRect PhysicalMonitor);

public enum GlassCursorKind
{
    Default = 0,
    Hand = 1,
    IBeam = 2
}

public interface IGlassHoverHitTester
{
    GlassCursorKind ProbeCursorKind(IntPtr targetHwnd, uint targetPid, int physX, int physY);
}

public readonly record struct BridgedGlassRegion(
    IntPtr Hwnd,
    uint ProcessId,
    MonitorRect VirtualShadow,
    MonitorRect PhysicalTarget,
    MonitorRect VirtualMonitor,
    MonitorRect PhysicalMonitor,
    int OffsetX,
    int OffsetY,
    bool IsInteractive);

public sealed record VddMonitorSnapshot
{
    public string DevicePath { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string GdiDeviceName { get; init; } = "";
    public uint SourceAdapterLow { get; init; }
    public int SourceAdapterHigh { get; init; }
    public uint SourceId { get; init; }
    public uint TargetId { get; init; }
    public bool IsActive { get; init; }
    public bool IsPrimary { get; init; }
    public MonitorRect Bounds { get; init; }
    public int DpiPercent { get; init; } = 100;
    public int RefreshHz { get; init; }
    public uint Rotation { get; init; } = 1;
}

public sealed record PhysicalMonitorSnapshot
{
    public string DevicePath { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string GdiDeviceName { get; init; } = "";
    public uint SourceAdapterLow { get; init; }
    public int SourceAdapterHigh { get; init; }
    public uint SourceId { get; init; }
    public uint TargetAdapterLow { get; init; }
    public int TargetAdapterHigh { get; init; }
    public uint TargetId { get; init; }
    public int RelativeX { get; init; }
    public int RelativeY { get; init; }
    public uint Width { get; init; }
    public uint Height { get; init; }
    public uint RefreshNum { get; init; }
    public uint RefreshDen { get; init; }
    public bool IsInternal { get; init; }
    public int DpiPercent { get; init; } = 100;
    public uint Rotation { get; init; } = 1;
    public uint SignalWidth { get; init; }
    public uint SignalHeight { get; init; }
    public bool IsDrivenByDgpu { get; init; }
}

public sealed class DisplaySnapshot
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public bool GhostModeActive { get; set; }
    public string PhysicalPrimaryDevicePath { get; set; } = "";
    public uint PhysicalPrimaryWidth { get; set; } = 1920;
    public uint PhysicalPrimaryHeight { get; set; } = 1080;
    public uint PhysicalPrimaryRefreshNum { get; set; } = 60;
    public uint PhysicalPrimaryRefreshDen { get; set; } = 1;
    public int PhysicalPrimaryDpiPercent { get; set; } = 100;
    public List<PhysicalMonitorSnapshot> PhysicalMonitors { get; set; } = new();
    public List<MirrorPairRecord> MirrorPairs { get; set; } = new();
    public bool IsMultiMirror { get; set; }
    public int? PrevMMTaskbarEnabled { get; set; }
    public int? PrevMMTaskbarMode { get; set; }
    public bool TaskbarContinuityModified { get; set; }
}

public sealed class AppSettings
{
    public bool AutoPauseOnBattery { get; set; } = true;
    public bool AutoPauseOnFullscreenGame { get; set; } = true;
    public bool EnableWindowShepherd { get; set; } = true;
    public bool EnableMouseFence { get; set; } = true;
    public bool EnableTaskbarContinuity { get; set; } = true;
    public bool EnableGlassAppBridge { get; set; } = true;
    public bool DetachVirtualDisplayWhenOff { get; set; } = true;
    public bool SkipSafetyConfirmation { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public string GhostModeStyle { get; set; } = "Mirror";
    public bool MirrorAllIgpuDisplays { get; set; } = false;
    public bool AutoResumeAfterUnlock { get; set; } = true;
    public bool RevertDisplayOnLock { get; set; } = false;
    public string BackdropStyle { get; set; } = "Acrylic";
    public double TintOpacity { get; set; } = 0.32;
    public bool EnableMemoryGovernor { get; set; } = true;
    public int MemoryTrimThresholdPercent { get; set; } = 62;
    public bool EnableHardRamCaps { get; set; } = true;
    public bool EnableOsMemoryOptimization { get; set; } = true;
    public bool EnableCpuGovernor { get; set; } = true;
    public bool EnableForegroundBoost { get; set; } = true;
    public bool AutoTrimHiddenSelf { get; set; } = true;
    public bool AutoOptimizeOnEngage { get; set; } = true;
    public bool EnableBackgroundGpuGovernor { get; set; } = true;
    public bool EnableAutonomousSchedule { get; set; } = true;
    public bool EnableSmartNotifications { get; set; } = true;
    public bool EnableGhostCryo { get; set; } = false;
    public bool EnableHybridCoreSanctuary { get; set; } = true;
    public bool EnableDynamicPowerPolicy { get; set; } = true;
    public List<string> CryoExclusions { get; set; } = new();
    public List<string> GameExclusions { get; set; } = new()
    {
        "cs2",
        "Cyberpunk2077",
        "Brawlhalla",
        "VALORANT-Win64-Shipping",
        "eldenring",
        "FortniteClient-Win64-Shipping",
        "GTA5",
        "r5apex"
    };

    public AppSettings Clone() => new()
    {
        AutoPauseOnBattery = AutoPauseOnBattery,
        AutoPauseOnFullscreenGame = AutoPauseOnFullscreenGame,
        EnableWindowShepherd = EnableWindowShepherd,
        EnableMouseFence = EnableMouseFence,
        EnableTaskbarContinuity = EnableTaskbarContinuity,
        EnableGlassAppBridge = EnableGlassAppBridge,
        DetachVirtualDisplayWhenOff = DetachVirtualDisplayWhenOff,
        SkipSafetyConfirmation = SkipSafetyConfirmation,
        StartWithWindows = StartWithWindows,
        GhostModeStyle = GhostModeStyle,
        MirrorAllIgpuDisplays = MirrorAllIgpuDisplays,
        AutoResumeAfterUnlock = AutoResumeAfterUnlock,
        RevertDisplayOnLock = RevertDisplayOnLock,
        BackdropStyle = BackdropStyle,
        TintOpacity = TintOpacity,
        EnableMemoryGovernor = EnableMemoryGovernor,
        MemoryTrimThresholdPercent = MemoryTrimThresholdPercent,
        EnableHardRamCaps = EnableHardRamCaps,
        EnableOsMemoryOptimization = EnableOsMemoryOptimization,
        EnableCpuGovernor = EnableCpuGovernor,
        EnableForegroundBoost = EnableForegroundBoost,
        AutoTrimHiddenSelf = AutoTrimHiddenSelf,
        AutoOptimizeOnEngage = AutoOptimizeOnEngage,
        EnableBackgroundGpuGovernor = EnableBackgroundGpuGovernor,
        EnableAutonomousSchedule = EnableAutonomousSchedule,
        EnableSmartNotifications = EnableSmartNotifications,
        EnableGhostCryo = EnableGhostCryo,
        EnableHybridCoreSanctuary = EnableHybridCoreSanctuary,
        EnableDynamicPowerPolicy = EnableDynamicPowerPolicy,
        CryoExclusions = new List<string>(CryoExclusions),
        GameExclusions = new List<string>(GameExclusions)
    };
}

public sealed record GpuTelemetrySnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string IgpuName { get; init; } = "Integrated GPU";
    public string DgpuName { get; init; } = "Discrete GPU";
    public double IgpuTotal3D { get; init; }
    public double IgpuDwm3D { get; init; }
    public double DgpuTotal3D { get; init; }
    public double DgpuDwm3D { get; init; }
    public double DgpuDwmCopy { get; init; }
    public bool NvmlAvailable { get; init; }
    public string NvPstate { get; init; } = "—";
    public double NvPowerWatts { get; init; }
    public int NvTempCelsius { get; init; }
    public int NvGpuUtilPercent { get; init; }
    public int NvVramUsedMb { get; init; }
    public int NvVramTotalMb { get; init; }
    public int NvPcieCurrGen { get; init; }
    public int NvPcieMaxGen { get; init; }
    public int NvPcieCurrWidth { get; init; }
    public int NvPcieMaxWidth { get; init; }
    public long DgpuTotalVramMb { get; init; }
    public double CpuUsagePercent { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public int RamUsagePercent { get; init; }
    public double SystemTempCelsius { get; init; }
    public bool SystemTempAvailable { get; init; }
    public IReadOnlyDictionary<int, double> ProcessGpuUsage { get; init; } = new Dictionary<int, double>();
    public IReadOnlyDictionary<int, double> IgpuProcessUsage { get; init; } = new Dictionary<int, double>();
    public string TopIgpuEngineName { get; init; } = "";
    public double DwmSharedGpuMb { get; init; }
}

public enum NotificationSeverity
{
    Info,
    Recommendation,
    Warning
}

public enum NotificationActionKind
{
    None,
    RouteProcessToDgpu,
    RestartProcess,
    OffloadAllPendingApps,
    ReclaimMemory,
    RemoveConflictingCleaners,
    QuietBloatServices,
    ConfigureVddDriver,
    FixObsCaptureTarget
}

public sealed record AppNotificationItem
{
    public string Id { get; init; } = "";
    public string Category { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public NotificationSeverity Severity { get; init; } = NotificationSeverity.Info;
    public NotificationActionKind ActionKind { get; init; } = NotificationActionKind.None;
    public string ActionLabel { get; init; } = "";
    public string? ActionTargetPath { get; init; }
    public int ActionTargetPid { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public bool IsRead { get; init; }
}

public enum ComparisonPhase
{
    StandbyBefore,
    GhostAfter
}

public sealed record PerformancePhaseStats
{
    public int SampleCount { get; init; }
    public double DurationSeconds { get; init; }
    public long FrameCount { get; init; }
    public double AvgFps { get; init; }
    public double OnePercentLowFps { get; init; }
    public double AvgFrameTimeMs { get; init; }
    public double P99FrameTimeMs { get; init; }
    public double StutterRatePercent { get; init; }
    public double StuttersPerMinute { get; init; }
    public int StutterCount { get; init; }
    public double AvgIgpuDwmPercent { get; init; }
    public double AvgIgpuTotalPercent { get; init; }
    public double AvgDgpuDwmPercent { get; init; }
    public double AvgDgpuTotalPercent { get; init; }
    public double AvgCpuPercent { get; init; }
    public double AvgRamUsedGb { get; init; }
    public int AvgRamPercent { get; init; }
    public double AvgSystemTempC { get; init; }
    public double PeakSystemTempC { get; init; }
    public bool HasSystemTemp { get; init; }
    public double AvgDgpuTempC { get; init; }
    public double PeakDgpuTempC { get; init; }
    public bool HasDgpuTemp { get; init; }
    public double AvgDgpuPowerW { get; init; }
    public double PeakDgpuPowerW { get; init; }
    public double AvgDgpuVramMb { get; init; }
    public double AvgMirrorLatencyMs { get; init; }
    public int MirrorAccessLost { get; init; }
}

public sealed record MonitorFpsSnapshot
{
    public int DisplayNumber { get; init; }
    public string DisplayName { get; init; } = "";
    public string VddDeviceName { get; init; } = "";
    public string BackendName { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int NativeRefreshHz { get; init; }
    public int VirtualRefreshHz { get; init; }
    public int LivePresentFps { get; init; }
    public int LiveDesktopFps { get; init; }
    public double ActiveAvgPresentFps { get; init; }
    public int PeakPresentFps { get; init; }
    public double ActiveAvgDesktopFps { get; init; }
    public int PeakDesktopFps { get; init; }
    public double AvgLatencyMs { get; init; }
    public int AccessLostCount { get; init; }
    public bool IsLiveMirroring { get; init; }
    public bool IsHealthy { get; init; } = true;
}

public sealed record PerformanceComparisonSnapshot(
    ComparisonPhase ActivePhase,
    bool IsSettling,
    bool IsRecording,
    PerformancePhaseStats Before,
    PerformancePhaseStats After,
    string ActiveMirrorSummary,
    IReadOnlyList<MonitorFpsSnapshot>? PerMonitorFps = null);

public sealed record ProcessBoostEntry(
    int Pid,
    string Name,
    double WorkingSetMb,
    double PrivateMb,
    double CpuPercent,
    bool IsEcoQoS,
    bool IsForeground,
    bool IsProtected,
    double GpuPercent = 0,
    bool IsElevatedLocked = false,
    bool IsCryoFrozen = false,
    bool IsECoreCaged = false,
    bool IsJobCapped = false);

public sealed record ConflictingCleanerInfo(
    string Name,
    string Source,
    string Path,
    int RunningPid);

public sealed record BloatServiceInfo(
    string ServiceName,
    string DisplayName,
    bool IsRunning,
    string StartType,
    double MemoryMb);

public sealed record MemoryReclaimResult(
    double ReclaimedMb,
    double CombinedMb,
    int ProcessesTrimmed,
    bool StandbyPurged,
    string Summary);

public sealed record BloatCleanupResult(
    int ItemsChanged,
    double EstimatedFreedMb,
    string Summary);

public sealed record OsMemoryHealthStatus(
    bool IsOptimized,
    bool HasSabotagedRegistry,
    bool MemoryCompressionDisabled,
    bool HasBackup,
    bool NeedsReboot,
    string Summary);

public sealed record OsMemoryOptimizationResult(
    int ItemsChanged,
    bool NeedsReboot,
    string Summary);

public sealed record SystemBoostSnapshot
{
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public double RamAvailableGb { get; init; }
    public int RamUsagePercent { get; init; }
    public double CommitUsedGb { get; init; }
    public double CommitLimitGb { get; init; }
    public double SystemCacheGb { get; init; }
    public double SessionReclaimedMb { get; init; }
    public double SessionCombinedMb { get; init; }
    public int AutoReclaimCount { get; init; }
    public int EcoQoSProcessCount { get; init; }
    public int CryoFrozenCount { get; init; }
    public int ECoreCagedCount { get; init; }
    public int JobCappedCount { get; init; }
    public int HardRamCappedCount { get; init; }
    public double DwmSharedGpuMb { get; init; }
    public OsMemoryHealthStatus? OsMemoryStatus { get; init; }
    public string CpuTopologySummary { get; init; } = "";
    public bool IsHybridCpu { get; init; }
    public string ForegroundProcessName { get; init; } = "";
    public bool ForegroundBoostActive { get; init; }
    public string LastActionSummary { get; init; } = "Monitoring memory & CPU scheduling";
    public double TopGpuHogPercent { get; init; }
    public string TopGpuHogName { get; init; } = "";
    public IReadOnlyList<ConflictingCleanerInfo> ConflictingCleaners { get; init; } = Array.Empty<ConflictingCleanerInfo>();
    public IReadOnlyList<BloatServiceInfo> BloatServices { get; init; } = Array.Empty<BloatServiceInfo>();
    public bool HasBloatServiceBackup { get; init; }
    public IReadOnlyList<ProcessBoostEntry> TopProcesses { get; init; } = Array.Empty<ProcessBoostEntry>();
}

public sealed record DriverStatus
{
    public bool DriverInstalled { get; init; }
    public bool SettingsXmlExists { get; init; }
    public string ConfiguredFriendlyName { get; init; } = "";
    public string TargetDgpuName { get; init; } = "";
    public bool IsHybridGpu { get; init; }
    public bool ConfiguredForDgpu { get; init; }
    public int ConfiguredMonitorCount { get; init; }
    public int RequiredMonitorCount { get; init; } = 1;
    public int VddAdapterInstanceCount { get; init; }
    public int DistinctVddAdapterCount { get; init; }
    public int AvailableVddCount { get; init; }
    public bool HasAllRequiredModes { get; init; } = true;
    public int ActiveVddCount { get; init; }
    public bool NeedsAdapterSplit =>
        RequiredMonitorCount > 1 &&
        DriverInstalled &&
        VddAdapterInstanceCount > 0 &&
        VddAdapterInstanceCount < RequiredMonitorCount;
    public bool NeedsHybridAdapterMerge =>
        IsHybridGpu &&
        DriverInstalled &&
        VddAdapterInstanceCount > Math.Max(1, RequiredMonitorCount);
    public bool NeedsConfigUpdate =>
        !ConfiguredForDgpu ||
        !HasAllRequiredModes ||
        (VddAdapterInstanceCount >= RequiredMonitorCount && RequiredMonitorCount > 1
            ? ConfiguredMonitorCount != 1
            : (AvailableVddCount < RequiredMonitorCount && ConfiguredMonitorCount < RequiredMonitorCount));
    public bool PipeAvailable { get; init; }
    public bool DxgiAttachedToDgpu { get; init; }
    public int IgpuBoundVddCount { get; init; }
    public bool NeedsAdapterRebind =>
        DriverInstalled &&
        !string.IsNullOrEmpty(TargetDgpuName) &&
        IgpuBoundVddCount > 0 &&
        !NeedsHybridAdapterMerge;
    public string VddGdiDeviceName { get; init; } = "";
}

public sealed record TopologyInfo
{
    public bool HasVddPath { get; init; }
    public bool VddActive { get; init; }
    public bool VddIsPrimary { get; init; }
    public bool HasVirtualCloneProxy { get; init; }
    public string VddDeviceName { get; init; } = "";
    public string VddDevicePath { get; init; } = "";
    public MonitorRect VddBounds { get; init; }
    public int VddDpiPercent { get; init; } = 100;
    public int VddRefreshHz { get; init; }
    public List<VddMonitorSnapshot> VddMonitors { get; init; } = new();
    public int AvailableVddCount { get; init; }
    public int ActiveVddCount { get; init; }
    public string PhysicalPrimaryDeviceName { get; init; } = "";
    public string PhysicalPrimaryDevicePath { get; init; } = "";
    public MonitorRect PhysicalPrimaryBounds { get; init; }
    public int PhysicalPrimaryDpiPercent { get; init; } = 100;
    public int PhysicalPrimaryRefreshHz { get; init; }
    public List<MonitorRect> PhysicalBounds { get; init; } = new();
    public List<PhysicalMonitorSnapshot> PhysicalSnapshots { get; init; } = new();
}

public sealed record ActivityEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public bool IsHighlight { get; init; }
}

public sealed record GpuOffloadSummary(
    int TotalTargets,
    int RoutedCount,
    int PendingCount,
    IReadOnlyList<string> PendingNames,
    bool HasBackup);
