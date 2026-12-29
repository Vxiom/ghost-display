using System.Diagnostics;
using System.Globalization;
using System.Text;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed class PerformanceComparisonService : IDisposable
{
    private const int FrameRingCapacity = 4096;
    private const int BaselineWindowSize = 8;
    private const long MaxStandbyBaselineFrames = 4096;

    private sealed class PhaseAccumulator
    {
        private readonly double[] _frameRing = new double[FrameRingCapacity];
        private readonly double[] _baselineWindow = new double[BaselineWindowSize];
        private readonly double[] _baselineSortScratch = new double[BaselineWindowSize];

        private int _ringHead;
        private int _ringCount;
        private int _baselineHead;
        private int _baselineCount;
        private int _consecutiveActiveFrames;
        private double _pendingMidBurstHitchMs;

        public long FrameCount;
        public int StutterCount;

        public int SampleCount;
        public long FirstTimestampMs;
        public long LastTimestampMs;

        public double SumIgpuDwm;
        public double SumIgpuTotal;
        public double SumDgpuDwm;
        public double SumDgpuTotal;
        public double SumCpu;
        public double SumRamUsedGb;
        public double SumRamPct;

        public double SumSysTempC;
        public double PeakSysTempC;
        public int SysTempCount;

        public double SumDgpuTempC;
        public double PeakDgpuTempC;
        public int DgpuTempCount;

        public double SumDgpuPowerW;
        public double PeakDgpuPowerW;
        public double SumDgpuVramMb;
        public int NvmlSampleCount;

        public double SumMirrorLatencyMs;
        public int MirrorLatencySamples;
        public int MaxMirrorAccessLost;
        private PerformancePhaseStats? _cachedStats;

        public void Reset()
        {
            _cachedStats = null;
            Array.Clear(_frameRing);
            Array.Clear(_baselineWindow);
            _ringHead = 0;
            _ringCount = 0;
            _baselineHead = 0;
            _baselineCount = 0;
            _consecutiveActiveFrames = 0;
            _pendingMidBurstHitchMs = 0;

            FrameCount = 0;
            StutterCount = 0;

            SampleCount = 0;
            FirstTimestampMs = 0;
            LastTimestampMs = 0;

            SumIgpuDwm = 0;
            SumIgpuTotal = 0;
            SumDgpuDwm = 0;
            SumDgpuTotal = 0;
            SumCpu = 0;
            SumRamUsedGb = 0;
            SumRamPct = 0;

            SumSysTempC = 0;
            PeakSysTempC = 0;
            SysTempCount = 0;

            SumDgpuTempC = 0;
            PeakDgpuTempC = 0;
            DgpuTempCount = 0;

            SumDgpuPowerW = 0;
            PeakDgpuPowerW = 0;
            SumDgpuVramMb = 0;
            NvmlSampleCount = 0;

            SumMirrorLatencyMs = 0;
            MirrorLatencySamples = 0;
            MaxMirrorAccessLost = 0;
        }

        public bool HasAnyData => SampleCount > 0 || FrameCount > 0;

        public void AddFrameInterval(double dtMs, long nowMs)
        {
            if (dtMs < 1.0 || double.IsNaN(dtMs) || double.IsInfinity(dtMs))
                return;

            if (dtMs <= PerformanceComparisonMath.MaxContinuousMotionIntervalMs)
            {
                if (_pendingMidBurstHitchMs > 0)
                {
                    CommitInterval(_pendingMidBurstHitchMs, nowMs);
                    _pendingMidBurstHitchMs = 0;
                }

                _consecutiveActiveFrames++;
                if (_consecutiveActiveFrames >= 2)
                    CommitInterval(dtMs, nowMs);
                return;
            }

            if (dtMs <= PerformanceComparisonMath.MaxMidBurstHitchMs)
            {
                if (_consecutiveActiveFrames >= 6 && _pendingMidBurstHitchMs <= 0)
                {
                    _pendingMidBurstHitchMs = dtMs;
                    return;
                }
            }

            _consecutiveActiveFrames = 0;
            _pendingMidBurstHitchMs = 0;
        }

        private void CommitInterval(double dtMs, long nowMs)
        {
            _cachedStats = null;
            TouchTimestamp(nowMs);

            double baselineMs = GetCurrentBaselineMedian();
            if (_baselineCount >= 4 && PerformanceComparisonMath.IsStutterFrame(dtMs, baselineMs))
                StutterCount++;

            _frameRing[_ringHead] = dtMs;
            _ringHead = (_ringHead + 1) % FrameRingCapacity;
            if (_ringCount < FrameRingCapacity)
                _ringCount++;

            _baselineWindow[_baselineHead] = dtMs;
            _baselineHead = (_baselineHead + 1) % BaselineWindowSize;
            if (_baselineCount < BaselineWindowSize)
                _baselineCount++;

            FrameCount++;
        }

        public void AddTelemetry(GpuTelemetrySnapshot s, double mirrorLatencyMs, int mirrorAccessLost, long nowMs)
        {
            _cachedStats = null;
            TouchTimestamp(nowMs);

            SampleCount++;
            SumIgpuDwm += s.IgpuDwm3D;
            SumIgpuTotal += s.IgpuTotal3D;
            SumDgpuDwm += s.DgpuDwm3D;
            SumDgpuTotal += s.DgpuTotal3D;
            SumCpu += s.CpuUsagePercent;
            SumRamUsedGb += s.RamUsedGb;
            SumRamPct += s.RamUsagePercent;

            if (s.SystemTempAvailable && s.SystemTempCelsius > 0)
            {
                SumSysTempC += s.SystemTempCelsius;
                if (s.SystemTempCelsius > PeakSysTempC)
                    PeakSysTempC = s.SystemTempCelsius;
                SysTempCount++;
            }

            if (s.NvmlAvailable)
            {
                NvmlSampleCount++;
                SumDgpuPowerW += s.NvPowerWatts;
                if (s.NvPowerWatts > PeakDgpuPowerW)
                    PeakDgpuPowerW = s.NvPowerWatts;

                SumDgpuVramMb += s.NvVramUsedMb;

                if (s.NvTempCelsius > 0)
                {
                    SumDgpuTempC += s.NvTempCelsius;
                    if (s.NvTempCelsius > PeakDgpuTempC)
                        PeakDgpuTempC = s.NvTempCelsius;
                    DgpuTempCount++;
                }
            }

            if (mirrorLatencyMs > 0)
            {
                SumMirrorLatencyMs += mirrorLatencyMs;
                MirrorLatencySamples++;
            }

            if (mirrorAccessLost > MaxMirrorAccessLost)
                MaxMirrorAccessLost = mirrorAccessLost;
        }

        private void TouchTimestamp(long nowMs)
        {
            if (FirstTimestampMs == 0)
                FirstTimestampMs = nowMs;
            if (nowMs >= LastTimestampMs)
                LastTimestampMs = nowMs;
        }

        private double GetCurrentBaselineMedian()
        {
            if (_baselineCount == 0)
                return 0;

            Array.Copy(_baselineWindow, _baselineSortScratch, _baselineCount);
            Array.Sort(_baselineSortScratch, 0, _baselineCount);
            return _baselineSortScratch[_baselineCount / 2];
        }

        public PerformancePhaseStats ToStats() => _cachedStats ??= ComputeStats();

        private PerformancePhaseStats ComputeStats()
        {
            var frames = new double[_ringCount];
            if (_ringCount > 0)
            {
                if (_ringCount < FrameRingCapacity)
                {
                    Array.Copy(_frameRing, 0, frames, 0, _ringCount);
                }
                else
                {
                    int firstPart = FrameRingCapacity - _ringHead;
                    Array.Copy(_frameRing, _ringHead, frames, 0, firstPart);
                    Array.Copy(_frameRing, 0, frames, firstPart, _ringHead);
                }
            }

            var pacing = PerformanceComparisonMath.ComputeFramePacingMetrics(frames);

            double durationSec = (FirstTimestampMs > 0 && LastTimestampMs >= FirstTimestampMs)
                ? Math.Round((LastTimestampMs - FirstTimestampMs) / 1000.0, 1)
                : 0.0;
            if (durationSec <= 0 && SampleCount > 0)
                durationSec = SampleCount * 2.0;

            double stutterRatePct = FrameCount > 0
                ? Math.Round(100.0 * StutterCount / FrameCount, 2)
                : 0.0;
            double stuttersPerMin = durationSec >= 1.0
                ? Math.Round(StutterCount * 60.0 / durationSec, 1)
                : 0.0;

            int n = Math.Max(1, SampleCount);
            bool hasSamples = SampleCount > 0;

            return new PerformancePhaseStats
            {
                SampleCount = SampleCount,
                DurationSeconds = durationSec,
                FrameCount = FrameCount,
                AvgFps = pacing.AvgFps,
                OnePercentLowFps = pacing.OnePercentLowFps,
                AvgFrameTimeMs = pacing.AvgFrameTimeMs,
                P99FrameTimeMs = pacing.P99FrameTimeMs,
                StutterRatePercent = stutterRatePct,
                StuttersPerMinute = stuttersPerMin,
                StutterCount = StutterCount,
                AvgIgpuDwmPercent = hasSamples ? Math.Round(SumIgpuDwm / n, 1) : 0,
                AvgIgpuTotalPercent = hasSamples ? Math.Round(SumIgpuTotal / n, 1) : 0,
                AvgDgpuDwmPercent = hasSamples ? Math.Round(SumDgpuDwm / n, 1) : 0,
                AvgDgpuTotalPercent = hasSamples ? Math.Round(SumDgpuTotal / n, 1) : 0,
                AvgCpuPercent = hasSamples ? Math.Round(SumCpu / n, 1) : 0,
                AvgRamUsedGb = hasSamples ? Math.Round(SumRamUsedGb / n, 2) : 0,
                AvgRamPercent = hasSamples ? (int)Math.Round(SumRamPct / n) : 0,
                AvgSystemTempC = SysTempCount > 0 ? Math.Round(SumSysTempC / SysTempCount, 1) : 0,
                PeakSystemTempC = SysTempCount > 0 ? Math.Round(PeakSysTempC, 1) : 0,
                HasSystemTemp = SysTempCount > 0,
                AvgDgpuTempC = DgpuTempCount > 0 ? Math.Round(SumDgpuTempC / DgpuTempCount, 1) : 0,
                PeakDgpuTempC = DgpuTempCount > 0 ? Math.Round(PeakDgpuTempC, 1) : 0,
                HasDgpuTemp = DgpuTempCount > 0,
                AvgDgpuPowerW = NvmlSampleCount > 0 ? Math.Round(SumDgpuPowerW / NvmlSampleCount, 1) : 0,
                PeakDgpuPowerW = NvmlSampleCount > 0 ? Math.Round(PeakDgpuPowerW, 1) : 0,
                AvgDgpuVramMb = NvmlSampleCount > 0 ? Math.Round(SumDgpuVramMb / NvmlSampleCount, 0) : 0,
                AvgMirrorLatencyMs = MirrorLatencySamples > 0 ? Math.Round(SumMirrorLatencyMs / MirrorLatencySamples, 2) : 0,
                MirrorAccessLost = MaxMirrorAccessLost
            };
        }
    }

    private sealed class MonitorFpsAccumulator
    {
        private const int MotionFpsThreshold = 12;

        public int DisplayNumber;
        public string DisplayName = "";
        public string VddDeviceName = "";
        public string BackendName = "";
        public int Width;
        public int Height;
        public int NativeRefreshHz;
        public int VirtualRefreshHz;
        public int LastLivePresentFps;
        public int LastLiveDesktopFps;
        public double SumMotionPresentFps;
        public int MotionPresentSamples;
        public double SumAnyPresentFps;
        public int AnyPresentSamples;
        public int PeakPresentFps;
        public double SumMotionDesktopFps;
        public int MotionDesktopSamples;
        public double SumAnyDesktopFps;
        public int AnyDesktopSamples;
        public int PeakDesktopFps;
        public double SumLatencyMs;
        public int LatencySamples;
        public int MaxAccessLost;
        public bool IsLiveMirroring;
        public bool IsHealthy = true;

        public void Update(MonitorFpsSnapshot s, bool recordStats)
        {
            DisplayNumber = s.DisplayNumber;
            DisplayName = s.DisplayName;
            VddDeviceName = s.VddDeviceName;
            BackendName = s.BackendName;
            Width = s.Width;
            Height = s.Height;
            NativeRefreshHz = s.NativeRefreshHz;
            VirtualRefreshHz = s.VirtualRefreshHz;
            LastLivePresentFps = s.LivePresentFps;
            LastLiveDesktopFps = s.LiveDesktopFps;
            IsLiveMirroring = s.IsLiveMirroring;
            IsHealthy = s.IsHealthy;

            if (!recordStats)
                return;

            if (s.LivePresentFps > 0)
            {
                SumAnyPresentFps += s.LivePresentFps;
                AnyPresentSamples++;
                if (s.LivePresentFps >= MotionFpsThreshold)
                {
                    SumMotionPresentFps += s.LivePresentFps;
                    MotionPresentSamples++;
                }
                if (s.LivePresentFps > PeakPresentFps)
                    PeakPresentFps = s.LivePresentFps;
            }

            if (s.LiveDesktopFps > 0)
            {
                SumAnyDesktopFps += s.LiveDesktopFps;
                AnyDesktopSamples++;
                if (s.LiveDesktopFps >= MotionFpsThreshold)
                {
                    SumMotionDesktopFps += s.LiveDesktopFps;
                    MotionDesktopSamples++;
                }
                if (s.LiveDesktopFps > PeakDesktopFps)
                    PeakDesktopFps = s.LiveDesktopFps;
            }

            if (s.AvgLatencyMs > 0)
            {
                SumLatencyMs += s.AvgLatencyMs;
                LatencySamples++;
            }

            if (s.AccessLostCount > MaxAccessLost)
                MaxAccessLost = s.AccessLostCount;
        }

        public MonitorFpsSnapshot ToSnapshot() => new()
        {
            DisplayNumber = DisplayNumber,
            DisplayName = DisplayName,
            VddDeviceName = VddDeviceName,
            BackendName = BackendName,
            Width = Width,
            Height = Height,
            NativeRefreshHz = NativeRefreshHz,
            VirtualRefreshHz = VirtualRefreshHz,
            LivePresentFps = LastLivePresentFps,
            LiveDesktopFps = LastLiveDesktopFps,
            ActiveAvgPresentFps = MotionPresentSamples > 0
                ? Math.Round(SumMotionPresentFps / MotionPresentSamples, 1)
                : (AnyPresentSamples > 0 ? Math.Round(SumAnyPresentFps / AnyPresentSamples, 1) : 0),
            PeakPresentFps = PeakPresentFps,
            ActiveAvgDesktopFps = MotionDesktopSamples > 0
                ? Math.Round(SumMotionDesktopFps / MotionDesktopSamples, 1)
                : (AnyDesktopSamples > 0 ? Math.Round(SumAnyDesktopFps / AnyDesktopSamples, 1) : 0),
            PeakDesktopFps = PeakDesktopFps,
            AvgLatencyMs = LatencySamples > 0 ? Math.Round(SumLatencyMs / LatencySamples, 2) : 0,
            AccessLostCount = MaxAccessLost,
            IsLiveMirroring = IsLiveMirroring,
            IsHealthy = IsHealthy
        };
    }

    private readonly object _sync = new();
    private readonly PhaseAccumulator _before = new();
    private readonly PhaseAccumulator _after = new();
    private readonly List<MonitorFpsAccumulator> _monitorAccums = new();
    private readonly ManualResetEventSlim _pacerGate = new(false);

    private ComparisonPhase _activePhase = ComparisonPhase.StandbyBefore;
    private bool _isRecording = true;
    private long _settleUntilMs;
    private volatile bool _running;
    private Thread? _pacerThread;

    public void Start(bool startInGhostPhase = false, bool startFramePacerThread = true)
    {
        lock (_sync)
        {
            _before.Reset();
            _after.Reset();
            _monitorAccums.Clear();
            _activePhase = startInGhostPhase ? ComparisonPhase.GhostAfter : ComparisonPhase.StandbyBefore;
            _isRecording = true;
            _settleUntilMs = 0;
            UpdatePacerGateLocked(startFramePacerThread);
        }

        if (startFramePacerThread && !_running)
        {
            _running = true;
            lock (_sync)
                UpdatePacerGateLocked(true);
            _pacerThread = new Thread(FramePacerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "GhostDisplay.FramePacer"
            };
            _pacerThread.Start();
        }
    }

    public void BeginGhostModePhase(int settleMs = 1500)
    {
        lock (_sync)
        {
            _after.Reset();
            _monitorAccums.Clear();
            _activePhase = ComparisonPhase.GhostAfter;
            _isRecording = true;
            _settleUntilMs = settleMs > 0 ? Environment.TickCount64 + settleMs : 0;
            UpdatePacerGateLocked(_running);
        }
    }

    public void OnReturnedToStandby(int settleMs = 1000)
    {
        lock (_sync)
        {
            _activePhase = ComparisonPhase.StandbyBefore;
            if (_after.HasAnyData || _monitorAccums.Count > 0)
            {
                // Preserve completed Before vs. After comparison for inspection until user clicks Reset or re-engages.
                _isRecording = false;
                _settleUntilMs = 0;
                foreach (var m in _monitorAccums)
                    m.IsLiveMirroring = false;
            }
            else
            {
                _isRecording = true;
                _settleUntilMs = settleMs > 0 ? Environment.TickCount64 + settleMs : 0;
            }
            UpdatePacerGateLocked(_running);
        }
    }

    public void Reset(bool currentlyInGhostMode)
    {
        lock (_sync)
        {
            _before.Reset();
            _after.Reset();
            _monitorAccums.Clear();
            _activePhase = currentlyInGhostMode ? ComparisonPhase.GhostAfter : ComparisonPhase.StandbyBefore;
            _isRecording = true;
            _settleUntilMs = 0;
            UpdatePacerGateLocked(_running);
        }
    }

    public void RecordFrameInterval(double dtMs, long nowMs)
    {
        lock (_sync)
        {
            if (!_isRecording || nowMs < _settleUntilMs)
                return;

            if (_activePhase == ComparisonPhase.StandbyBefore)
            {
                _before.AddFrameInterval(dtMs, nowMs);
                if (_before.FrameCount >= MaxStandbyBaselineFrames)
                    UpdatePacerGateLocked(_running);
            }
            else
            {
                _after.AddFrameInterval(dtMs, nowMs);
            }
        }
    }

    private void UpdatePacerGateLocked(bool pacerEnabled)
    {
        bool needDwmPacer = pacerEnabled &&
                            _isRecording &&
                            (_activePhase == ComparisonPhase.GhostAfter ||
                             _before.FrameCount < MaxStandbyBaselineFrames);
        if (needDwmPacer)
            _pacerGate.Set();
        else
            _pacerGate.Reset();
    }

    public void RecordTelemetrySample(
        GpuTelemetrySnapshot sample,
        double mirrorLatencyMs = 0,
        int mirrorAccessLost = 0,
        long? nowMsOverride = null)
    {
        long nowMs = nowMsOverride ?? Environment.TickCount64;
        lock (_sync)
        {
            if (!_isRecording || nowMs < _settleUntilMs)
                return;

            var bucket = _activePhase == ComparisonPhase.StandbyBefore ? _before : _after;
            bucket.AddTelemetry(sample, mirrorLatencyMs, mirrorAccessLost, nowMs);
        }
    }

    public void RecordMonitorPerfSamples(
        IReadOnlyList<MonitorFpsSnapshot> liveSamples,
        long? nowMsOverride = null)
    {
        if (liveSamples.Count == 0)
            return;

        long nowMs = nowMsOverride ?? Environment.TickCount64;
        lock (_sync)
        {
            if (!_isRecording || _activePhase != ComparisonPhase.GhostAfter)
                return;

            bool recordStats = nowMs >= _settleUntilMs;
            while (_monitorAccums.Count < liveSamples.Count)
                _monitorAccums.Add(new MonitorFpsAccumulator());
            if (_monitorAccums.Count > liveSamples.Count)
                _monitorAccums.RemoveRange(liveSamples.Count, _monitorAccums.Count - liveSamples.Count);

            for (int i = 0; i < liveSamples.Count; i++)
                _monitorAccums[i].Update(liveSamples[i], recordStats);
        }
    }

    public PerformanceComparisonSnapshot GetSnapshot(
        string activeMirrorSummary = "",
        IReadOnlyList<MonitorFpsSnapshot>? standbyMonitors = null)
    {
        long nowMs = Environment.TickCount64;
        lock (_sync)
        {
            IReadOnlyList<MonitorFpsSnapshot> perMonitor;
            if (_monitorAccums.Count > 0)
            {
                var list = new List<MonitorFpsSnapshot>(_monitorAccums.Count);
                for (int i = 0; i < _monitorAccums.Count; i++)
                    list.Add(_monitorAccums[i].ToSnapshot());
                perMonitor = list;
            }
            else
            {
                perMonitor = standbyMonitors ?? Array.Empty<MonitorFpsSnapshot>();
            }

            return new PerformanceComparisonSnapshot(
                ActivePhase: _activePhase,
                IsSettling: _isRecording && nowMs < _settleUntilMs,
                IsRecording: _isRecording,
                Before: _before.ToStats(),
                After: _after.ToStats(),
                ActiveMirrorSummary: activeMirrorSummary,
                PerMonitorFps: perMonitor);
        }
    }

    public static string BuildTextReport(
        PerformanceComparisonSnapshot snap,
        string igpuName,
        string dgpuName)
    {
        var b = snap.Before;
        var a = snap.After;
        bool hasB = b.SampleCount > 0 || b.FrameCount > 0;
        bool hasA = a.SampleCount > 0 || a.FrameCount > 0;

        var sb = new StringBuilder();
        sb.AppendLine("Ghost Display — Before vs After Performance Report");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"Duration: Before {b.DurationSeconds:0}s ({b.FrameCount} frames) | After {a.DurationSeconds:0}s ({a.FrameCount} frames)"));
        sb.AppendLine();

        AppendReportLine(sb, "Desktop FPS", hasB && b.FrameCount > 0 ? $"{b.AvgFps:0.0} FPS" : "—", hasA && a.FrameCount > 0 ? $"{a.AvgFps:0.0} FPS" : "—",
            hasB && hasA && b.FrameCount > 0 && a.FrameCount > 0 ? PerformanceComparisonMath.FormatDelta(b.AvgFps, a.AvgFps, " FPS", false).Text : "—");
        AppendReportLine(sb, "1% Low FPS", hasB && b.FrameCount > 0 ? $"{b.OnePercentLowFps:0.0} FPS" : "—", hasA && a.FrameCount > 0 ? $"{a.OnePercentLowFps:0.0} FPS" : "—",
            hasB && hasA && b.FrameCount > 0 && a.FrameCount > 0 ? PerformanceComparisonMath.FormatDelta(b.OnePercentLowFps, a.OnePercentLowFps, " FPS", false).Text : "—");
        AppendReportLine(sb, "Frame Time (Avg / P99)", hasB && b.FrameCount > 0 ? $"{b.AvgFrameTimeMs:0.0} / {b.P99FrameTimeMs:0.0} ms" : "—", hasA && a.FrameCount > 0 ? $"{a.AvgFrameTimeMs:0.0} / {a.P99FrameTimeMs:0.0} ms" : "—",
            hasB && hasA && b.FrameCount > 0 && a.FrameCount > 0 ? PerformanceComparisonMath.FormatDelta(b.P99FrameTimeMs, a.P99FrameTimeMs, " ms", true).Text : "—");
        AppendReportLine(sb, "Stuttering", hasB && b.FrameCount > 0 ? $"{b.StutterRatePercent:0.0}% ({b.StutterCount})" : "—", hasA && a.FrameCount > 0 ? $"{a.StutterRatePercent:0.0}% ({a.StutterCount})" : "—",
            hasB && hasA && b.FrameCount > 0 && a.FrameCount > 0 ? PerformanceComparisonMath.FormatDelta(b.StutterRatePercent, a.StutterRatePercent, "%", true).Text : "—");
        AppendReportLine(sb, $"{igpuName} DWM", hasB ? $"{b.AvgIgpuDwmPercent:0.0}%" : "—", hasA ? $"{a.AvgIgpuDwmPercent:0.0}%" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgIgpuDwmPercent, a.AvgIgpuDwmPercent, "%", true).Text : "—");
        AppendReportLine(sb, $"{igpuName} Total", hasB ? $"{b.AvgIgpuTotalPercent:0.0}%" : "—", hasA ? $"{a.AvgIgpuTotalPercent:0.0}%" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgIgpuTotalPercent, a.AvgIgpuTotalPercent, "%", true).Text : "—");
        AppendReportLine(sb, $"{dgpuName} DWM", hasB ? $"{b.AvgDgpuDwmPercent:0.0}%" : "—", hasA ? $"{a.AvgDgpuDwmPercent:0.0}%" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgDgpuDwmPercent, a.AvgDgpuDwmPercent, "%", false).Text : "—");
        AppendReportLine(sb, $"{dgpuName} Total", hasB ? $"{b.AvgDgpuTotalPercent:0.0}%" : "—", hasA ? $"{a.AvgDgpuTotalPercent:0.0}%" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgDgpuTotalPercent, a.AvgDgpuTotalPercent, "%", false).Text : "—");
        AppendReportLine(sb, "System / CPU Temp", b.HasSystemTemp ? $"{b.AvgSystemTempC:0.0} °C" : "—", a.HasSystemTemp ? $"{a.AvgSystemTempC:0.0} °C" : "—",
            b.HasSystemTemp && a.HasSystemTemp ? PerformanceComparisonMath.FormatDelta(b.AvgSystemTempC, a.AvgSystemTempC, " °C", true).Text : "—");
        AppendReportLine(sb, $"{dgpuName} Temp", b.HasDgpuTemp ? $"{b.AvgDgpuTempC:0.0} °C" : "—", a.HasDgpuTemp ? $"{a.AvgDgpuTempC:0.0} °C" : "—",
            b.HasDgpuTemp && a.HasDgpuTemp ? PerformanceComparisonMath.FormatDelta(b.AvgDgpuTempC, a.AvgDgpuTempC, " °C", true).Text : "—");
        AppendReportLine(sb, $"{dgpuName} Power", hasB ? $"{b.AvgDgpuPowerW:0.0} W" : "—", hasA ? $"{a.AvgDgpuPowerW:0.0} W" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgDgpuPowerW, a.AvgDgpuPowerW, " W", true).Text : "—");
        AppendReportLine(sb, "CPU Usage", hasB ? $"{b.AvgCpuPercent:0.0}%" : "—", hasA ? $"{a.AvgCpuPercent:0.0}%" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgCpuPercent, a.AvgCpuPercent, "%", true).Text : "—");
        AppendReportLine(sb, "System RAM", hasB ? $"{b.AvgRamUsedGb:0.0} GB ({b.AvgRamPercent}%)" : "—", hasA ? $"{a.AvgRamUsedGb:0.0} GB ({a.AvgRamPercent}%)" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgRamUsedGb, a.AvgRamUsedGb, " GB", true).Text : "—");
        AppendReportLine(sb, "VRAM Usage", hasB ? $"{b.AvgDgpuVramMb:0} MB" : "—", hasA ? $"{a.AvgDgpuVramMb:0} MB" : "—",
            hasB && hasA ? PerformanceComparisonMath.FormatDelta(b.AvgDgpuVramMb, a.AvgDgpuVramMb, " MB", true, neutralThreshold: 0.5, format: "0").Text : "—");
        AppendReportLine(sb, "True Mirror Latency", "Standby", a.AvgMirrorLatencyMs > 0 ? $"{a.AvgMirrorLatencyMs:0.00} ms (lost={a.MirrorAccessLost})" : "—", "—");

        if (snap.PerMonitorFps is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Per-Monitor FPS");
            foreach (var m in snap.PerMonitorFps)
            {
                string label = $"{m.DisplayName} ({m.Width}x{m.Height})";
                string beforeCol = m.NativeRefreshHz > 0 ? $"{m.NativeRefreshHz} Hz panel" : "—";
                string afterCol = m.IsLiveMirroring
                    ? $"{m.LivePresentFps} FPS"
                    : (m.PeakPresentFps > 0 ? $"{m.ActiveAvgPresentFps:0.0} / {m.PeakPresentFps} FPS" : "—");
                string deltaCol = m.PeakPresentFps > 0
                    ? (m.IsLiveMirroring
                        ? $"Content {m.LiveDesktopFps} · Pk {m.PeakPresentFps} · {m.AvgLatencyMs:0.00} ms"
                        : (m.PeakDesktopFps > 0
                            ? $"Content {m.ActiveAvgDesktopFps:0.0} (pk {m.PeakDesktopFps}) · {m.AvgLatencyMs:0.00} ms"
                            : $"{m.AvgLatencyMs:0.00} ms · {m.AccessLostCount} lost"))
                    : "Standby";
                AppendReportLine(sb, label, beforeCol, afterCol, deltaCol);
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendReportLine(StringBuilder sb, string label, string before, string after, string delta) =>
        sb.AppendLine($"{label,-24} | Before: {before,-18} | After: {after,-18} | Delta: {delta}");

    private void FramePacerLoop()
    {
        long prevTs = Stopwatch.GetTimestamp();
        while (_running)
        {
            if (!_pacerGate.IsSet)
            {
                _pacerGate.Wait(250);
                prevTs = Stopwatch.GetTimestamp();
                continue;
            }

            if (Environment.TickCount64 < Volatile.Read(ref _settleUntilMs))
            {
                Thread.Sleep(50);
                prevTs = Stopwatch.GetTimestamp();
                continue;
            }

            int hr;
            try
            {
                hr = Win32Native.DwmFlush();
            }
            catch
            {
                Thread.Sleep(50);
                prevTs = Stopwatch.GetTimestamp();
                continue;
            }

            if (!_running) break;

            if (hr != 0)
            {
                Thread.Sleep(50);
                prevTs = Stopwatch.GetTimestamp();
                continue;
            }

            long nowTs = Stopwatch.GetTimestamp();
            double dtMs = (nowTs - prevTs) * 1000.0 / Stopwatch.Frequency;
            prevTs = nowTs;

            if (dtMs < 4.0)
            {
                Thread.Sleep(5);
                prevTs = Stopwatch.GetTimestamp();
                continue;
            }

            RecordFrameInterval(dtMs, Environment.TickCount64);
        }
    }

    public void Dispose()
    {
        _running = false;
        _pacerGate.Set();
        _pacerThread?.Join(500);
        _pacerThread = null;
        _pacerGate.Dispose();
    }
}
