using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using GhostDisplay.App.Helpers;
using GhostDisplay.App.Orchestration;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using GhostDisplay.Core.Services;

namespace GhostDisplay.App.Views;

public partial class MainWindow : Window
{
    private const int HotkeyToggleId = 9001;
    private const int HotkeyEmergencyId = 9002;
    private const int HotkeySafeLockId = 9003;

    private readonly GhostOrchestrator _orchestrator;
    private readonly uint _activateWindowMsg;
    private readonly uint _upgradeWindowMsg;
    private readonly Action? _requestCleanExit;
    private ConfirmOverlayWindow? _confirmOverlay;
    private HwndSource? _hwndSource;
    private bool _loadingControls = true;
    private bool _allowRealClose;
    private volatile bool _isWindowVisibleCached;
    private string _currentViewTag = "Control";
    private string _lastAppliedEffectiveBackdrop = "";
    private double _lastAppliedTint = -1;

    public MainWindow(
        GhostOrchestrator orchestrator,
        uint activateWindowMsg,
        uint upgradeWindowMsg = 0,
        Action? requestCleanExit = null)
    {
        _orchestrator = orchestrator;
        _activateWindowMsg = activateWindowMsg;
        _upgradeWindowMsg = upgradeWindowMsg;
        _requestCleanExit = requestCleanExit;
        InitializeComponent();

        _orchestrator.StateChanged += () => { if (_isWindowVisibleCached) Dispatcher.BeginInvoke(RefreshUiFromOrchestrator); };
        _orchestrator.TelemetryUpdated += () => { if (_isWindowVisibleCached) Dispatcher.BeginInvoke(RefreshTelemetryUi); };
        _orchestrator.BoostUpdated += () => { if (_isWindowVisibleCached) Dispatcher.BeginInvoke(RefreshBoostUi); };
        _orchestrator.NotificationsChanged += () => { if (_isWindowVisibleCached) Dispatcher.BeginInvoke(RefreshAlertsUi); };
        _orchestrator.ConfirmationRequested += () => Dispatcher.BeginInvoke(ShowConfirmationOverlay);
        _orchestrator.ConfirmationCancelled += () => Dispatcher.BeginInvoke(CloseConfirmationOverlay);
        _orchestrator.EnsureWindowOnPhysicalRequested += rect => Dispatcher.BeginInvoke(() => MoveSelfOntoPhysical(rect));
        _orchestrator.ActivityFeed.CollectionChanged += OnActivityFeedChanged;

        SourceInitialized += OnWindowSourceInitialized;
        Loaded += (_, _) =>
        {
            _isWindowVisibleCached = IsVisible;
            LoadSettingsIntoControls();
            RefreshUiFromOrchestrator();
            RefreshTelemetryUi();
            RefreshBoostUi();
            RefreshAlertsUi();
            RebuildActivityFeed();
        };
        IsVisibleChanged += (_, _) =>
        {
            _isWindowVisibleCached = IsVisible;
            _orchestrator.SetActiveUiTab(_currentViewTag, IsVisible);
            if (IsVisible && IsLoaded)
            {
                RefreshUiFromOrchestrator();
                RefreshTelemetryUi();
                RefreshAlertsUi();
                if (string.Equals(_currentViewTag, "Boost", StringComparison.OrdinalIgnoreCase))
                    RefreshBoostUi();
                else if (string.Equals(_currentViewTag, "Compare", StringComparison.OrdinalIgnoreCase))
                    RefreshComparisonUi();
            }
        };
        Closing += OnWindowClosing;
    }

    public void AllowCloseAndExit()
    {
        _allowRealClose = true;
        Close();
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        ApplyEffectiveBackdrop(force: true);

        var hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        Win32Native.RegisterHotKey(
            hwnd, HotkeyToggleId,
            Win32Native.MOD_CONTROL | Win32Native.MOD_ALT | Win32Native.MOD_NOREPEAT,
            0x47); // G

        Win32Native.RegisterHotKey(
            hwnd, HotkeyEmergencyId,
            Win32Native.MOD_CONTROL | Win32Native.MOD_ALT | Win32Native.MOD_SHIFT | Win32Native.MOD_NOREPEAT,
            0x52); // R

        Win32Native.RegisterHotKey(
            hwnd, HotkeySafeLockId,
            Win32Native.MOD_CONTROL | Win32Native.MOD_ALT | Win32Native.MOD_NOREPEAT,
            0x4C); // L
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyToggleId)
            {
                _ = _orchestrator.ToggleGhostModeAsync();
                handled = true;
            }
            else if (id == HotkeyEmergencyId)
            {
                _ = _orchestrator.EmergencyRevertAsync();
                handled = true;
            }
            else if (id == HotkeySafeLockId)
            {
                _ = _orchestrator.SafeLockWorkstationAsync();
                handled = true;
            }
        }
        else if (_activateWindowMsg != 0 && msg == (int)_activateWindowMsg)
        {
            RestoreFromTray();
            handled = true;
        }
        else if (_upgradeWindowMsg != 0 && msg == (int)_upgradeWindowMsg)
        {
            if (_orchestrator.State == GhostState.Standby)
                _requestCleanExit?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ApplyEffectiveBackdrop(bool force = false)
    {
        string configured = _orchestrator.Settings.BackdropStyle;
        double tint = _orchestrator.Settings.TintOpacity;

        if (!force &&
            string.Equals(configured, _lastAppliedEffectiveBackdrop, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(tint - _lastAppliedTint) <= 0.005)
        {
            return;
        }

        _lastAppliedEffectiveBackdrop = configured;
        _lastAppliedTint = tint;
        WindowBackdropHelper.ApplyBackdrop(this, configured, tint, RootSurface);
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        var hwnd = new WindowInteropHelper(this).Handle;
        var interactive = _orchestrator.GetInteractiveMonitorBounds();
        if (hwnd != IntPtr.Zero && interactive.Count > 0 && Win32Native.GetWindowRect(hwnd, out var wr))
        {
            var curRect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
            bool visibleOnInteractive = interactive.Any(b => b.Contains(curRect.CenterX, curRect.CenterY));
            if (!visibleOnInteractive)
            {
                var preferred = _orchestrator.GetPreferredUiMonitorBounds();
                if (!preferred.IsEmpty)
                    MoveSelfOntoPhysical(preferred);
            }
        }

        Activate();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (_hwndSource != null)
        {
            var hwnd = _hwndSource.Handle;
            Win32Native.UnregisterHotKey(hwnd, HotkeyToggleId);
            Win32Native.UnregisterHotKey(hwnd, HotkeyEmergencyId);
            Win32Native.UnregisterHotKey(hwnd, HotkeySafeLockId);
            _hwndSource.RemoveHook(WndProc);
        }
        CloseConfirmationOverlay();
    }

    private void LoadSettingsIntoControls()
    {
        _loadingControls = true;
        var s = _orchestrator.Settings;

        MirrorAllToggle.IsChecked = s.MirrorAllIgpuDisplays;
        MirrorAllToggle.IsEnabled = true;
        BatteryToggle.IsChecked = s.AutoPauseOnBattery;
        GameToggle.IsChecked = s.AutoPauseOnFullscreenGame;
        StartWithWindowsToggle.IsChecked = s.StartWithWindows;
        GlassBridgeToggle.IsChecked = s.EnableGlassAppBridge;
        AutoMemorySaverToggle.IsChecked = s.EnableMemoryGovernor;
        AutoHardRamCapsToggle.IsChecked = s.EnableHardRamCaps;
        OsMemoryOptToggle.IsChecked = s.EnableOsMemoryOptimization;
        AutoCpuOptimizerToggle.IsChecked = s.EnableCpuGovernor;
        UpdateAutoMemorySaverSubtitle(s.EnableMemoryGovernor);
        UpdateAutoHardRamCapsSubtitle(s.EnableHardRamCaps, 0);
        UpdateOsMemoryOptSubtitle(s.EnableOsMemoryOptimization, null);
        UpdateAutoCpuOptimizerSubtitle(s.EnableCpuGovernor);
        TintSlider.Value = s.TintOpacity;
        TintValueText.Text = $"{Math.Round(s.TintOpacity * 100):0}%";

        BackdropAcrylicRadio.IsChecked = s.BackdropStyle == "Acrylic";
        BackdropMicaRadio.IsChecked = s.BackdropStyle == "Mica";
        BackdropGlassRadio.IsChecked = s.BackdropStyle == "Glass";
        BackdropOledRadio.IsChecked = s.BackdropStyle == "OLED";
        if (BackdropAcrylicRadio.IsChecked != true && BackdropMicaRadio.IsChecked != true &&
            BackdropGlassRadio.IsChecked != true && BackdropOledRadio.IsChecked != true)
        {
            BackdropAcrylicRadio.IsChecked = true;
        }

        _loadingControls = false;
    }

    private void RefreshUiFromOrchestrator()
    {
        var state = _orchestrator.State;
        ApplyEffectiveBackdrop();

        HeroTitleText.Text = state switch
        {
            GhostState.Active => "Ghost Mode is On",
            GhostState.Activating => "Turning On Ghost Mode...",
            GhostState.Confirming => "Keep Ghost Mode?",
            GhostState.PausedBattery => "Paused on Battery",
            GhostState.PausedGame => "Paused for Fullscreen Game",
            GhostState.PausedLock => "Paused While Locked",
            GhostState.DriverMissing => "Display Driver Missing",
            GhostState.Error => "Display Needs Attention",
            _ => "Ghost Mode is Off"
        };
        HeroSubtitleText.Text = _orchestrator.StatusSubtitle;

        bool isEngaged = state is GhostState.Active or GhostState.Confirming;
        PrimaryActionButton.IsEnabled = state != GhostState.Activating && state != GhostState.DriverMissing;
        PrimaryActionButton.Content = isEngaged ? "Turn Off Ghost Mode" : "Turn On Ghost Mode";

        HeroProgressLine.Width = isEngaged ? 820 : 84;
        HeroProgressLine.Opacity = isEngaged ? 1.0 : 0.35;

        string shortIgpu = DxgiService.FormatShortGpuName(_orchestrator.LatestTelemetry.IgpuName);
        string rawDgpuName = string.IsNullOrEmpty(_orchestrator.CurrentDriverStatus.TargetDgpuName)
            ? _orchestrator.LatestTelemetry.DgpuName
            : _orchestrator.CurrentDriverStatus.TargetDgpuName;
        string shortDgpu = DxgiService.FormatShortGpuName(rawDgpuName);

        MirrorAllToggle.IsEnabled = true;
        int igpuTotal = _orchestrator.MirrorableIgpuCount;
        int extraIgpu = Math.Max(0, igpuTotal - 1);

        if (extraIgpu == 0)
        {
            MirrorAllSubtitleText.Text = "Also speed up your second screen when connected";
        }
        else
        {
            MirrorAllSubtitleText.Text = _orchestrator.Settings.MirrorAllIgpuDisplays
                ? $"Speeding up all {igpuTotal} screens with {shortDgpu}"
                : $"Main screen on {shortDgpu} · {extraIgpu} extra screen stays normal";
        }

        var off = _orchestrator.CurrentOffloadSummary;
        if (off.PendingCount > 0)
        {
            OffloadSubtitleText.Text = $"{off.PendingCount} app(s) still using {shortIgpu} instead of {shortDgpu}";
            OffloadNowButton.Visibility = Visibility.Visible;
        }
        else
        {
            OffloadSubtitleText.Text = $"All {off.TotalTargets} desktop apps set to use {shortDgpu}";
            OffloadNowButton.Visibility = Visibility.Collapsed;
        }
        RestoreOffloadButton.Visibility = off.HasBackup ? Visibility.Visible : Visibility.Collapsed;

        var drv = _orchestrator.CurrentDriverStatus;
        var topo = _orchestrator.CurrentTopology;
        if (!drv.DriverInstalled)
        {
            DriverSubtitleText.Text = "Virtual display driver is not installed";
            ConfigureDriverButton.Visibility = Visibility.Collapsed;
        }
        else if (drv.NeedsConfigUpdate)
        {
            DriverSubtitleText.Text = !drv.ConfiguredForDgpu
                ? $"Needs quick setup for {shortDgpu}"
                : (drv.ConfiguredMonitorCount < drv.RequiredMonitorCount
                    ? $"Needs setup for {drv.RequiredMonitorCount} screen(s) on {shortDgpu}"
                    : $"Missing refresh rate preset for {shortDgpu}");
            ConfigureDriverButton.Visibility = Visibility.Visible;
        }
        else
        {
            if (drv.NeedsHybridAdapterMerge || drv.NeedsAdapterSplit)
            {
                DriverSubtitleText.Text = $"Ready · Updates automatically for {shortDgpu} when turned on";
            }
            else if (topo.VddActive)
            {
                DriverSubtitleText.Text = topo.ActiveVddCount > 1
                    ? $"Running · {topo.ActiveVddCount} virtual screens powered by {shortDgpu}"
                    : $"Running · Powered by {shortDgpu}";
            }
            else
            {
                DriverSubtitleText.Text = $"Ready · Powered by {shortDgpu}";
            }

            ConfigureDriverButton.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshTelemetryUi()
    {
        if (!IsVisible)
            return;

        var t = _orchestrator.LatestTelemetry;
        string shortIgpu = DxgiService.FormatShortGpuName(t.IgpuName);
        string shortDgpu = DxgiService.FormatShortGpuName(t.DgpuName);

        IgpuHeaderText.Text = $"Built-in ({shortIgpu})";
        DgpuHeaderText.Text = $"Graphics Card ({shortDgpu})";
        DgpuPowerHeaderText.Text = t.NvmlAvailable
            ? $"{shortDgpu} Power & Heat"
            : $"{shortDgpu} Load & Memory";

        IntelDwmText.Text = $"{t.IgpuDwm3D:0.0}%";
        IntelTotalText.Text = $"desktop · {t.IgpuTotal3D:0.0}% total";

        RtxDwmText.Text = $"{t.DgpuTotal3D:0.0}%";
        if (_orchestrator.IsMirrorActive)
        {
            int targetHz = Math.Max(60, _orchestrator.CurrentTopology.PhysicalPrimaryRefreshHz);
            RtxTotalText.Text = _orchestrator.CurrentMirrorFps <= 0
                ? $"Ready · {targetHz} Hz"
                : $"on-demand · {_orchestrator.MirrorFpsSummary}";
        }
        else
        {
            RtxTotalText.Text = $"desktop {t.DgpuDwm3D:0.0}%";
        }

        if (t.NvmlAvailable)
        {
            RtxPowerText.Text = $"{t.NvPowerWatts:0.0} W · {t.NvTempCelsius} °C";
            RtxVramText.Text = $"{t.NvVramUsedMb} / {t.NvVramTotalMb} MB memory";
        }
        else
        {
            RtxPowerText.Text = $"{t.DgpuTotal3D:0.0}% load";
            RtxVramText.Text = t.DgpuTotalVramMb > 0 ? $"{t.DgpuTotalVramMb} MB memory" : "Live sensor";
        }

        RefreshComparisonUi();
        UpdateAlertsBadgeAndWatch();
    }

    private void OnActivityFeedChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildActivityFeed();
    }

    private void RebuildActivityFeed()
    {
        ActivityListPanel.Children.Clear();
        var items = _orchestrator.ActivityFeed.ToList();

        bool hasItems = items.Count > 0;
        ClearFeedButton.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        CaughtUpIndicator.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        ActivityCountText.Text = hasItems ? items.Count.ToString() : "";

        if (!hasItems) return;

        string? lastGroup = null;
        for (int i = 0; i < items.Count; i++)
        {
            var ev = items[i];
            string groupLabel = ev.Timestamp.Date == DateTime.Today
                ? "Today"
                : ev.Timestamp.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : ev.Timestamp.ToString("MMMM");

            if (groupLabel != lastGroup)
            {
                lastGroup = groupLabel;
                var hdr = new TextBlock
                {
                    Text = groupLabel.ToUpperInvariant(),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                    Margin = new Thickness(8, i == 0 ? 2 : 10, 0, 4)
                };
                ActivityListPanel.Children.Add(hdr);
            }

            bool isRecentHighlight = i == 0 && ev.IsHighlight;
            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 1, 0, 2),
                Background = isRecentHighlight
                    ? (System.Windows.Media.Brush)FindResource("RowActiveBrush")
                    : System.Windows.Media.Brushes.Transparent,
                BorderBrush = isRecentHighlight
                    ? (System.Windows.Media.Brush)FindResource("AccentSlateBlueBrush")
                    : System.Windows.Media.Brushes.Transparent,
                BorderThickness = isRecentHighlight ? new Thickness(2, 0, 0, 0) : new Thickness(0),
                Opacity = isRecentHighlight ? 1.0 : 0.72
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = ev.Title,
                FontSize = 12.5,
                FontWeight = isRecentHighlight ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = $"{ev.Subtitle} · {FormatRelativeTime(ev.Timestamp)}",
                FontSize = 11.5,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            });
            rowBorder.Child = stack;
            ActivityListPanel.Children.Add(rowBorder);
        }
    }

    private static string FormatRelativeTime(DateTime ts)
    {
        var diff = DateTime.Now - ts;
        if (diff.TotalSeconds < 20) return "just now";
        if (diff.TotalMinutes < 1) return $"{(int)diff.TotalSeconds}s ago";
        if (diff.TotalHours < 1) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalDays < 1) return $"{(int)diff.TotalHours}h ago";
        return ts.ToString("MMM d");
    }

    private void ShowConfirmationOverlay()
    {
        CloseConfirmationOverlay();

        var targetBounds = _orchestrator.IsMirrorActive && !_orchestrator.CurrentTopology.VddBounds.IsEmpty
            ? _orchestrator.CurrentTopology.VddBounds
            : _orchestrator.CurrentTopology.PhysicalPrimaryBounds;
        var workArea = targetBounds.IsEmpty
            ? new MonitorRect(0, 0, 1920, 1080)
            : WindowShepherdService.GetWorkAreaForPoint(targetBounds.CenterX, targetBounds.CenterY, targetBounds);

        _confirmOverlay = new ConfirmOverlayWindow(
            workArea,
            _orchestrator.Settings.BackdropStyle,
            _orchestrator.Settings.TintOpacity);

        _confirmOverlay.Confirmed += dontAsk => _orchestrator.ConfirmGhostMode(dontAsk);
        _confirmOverlay.Reverted += () => _ = _orchestrator.DisableGhostModeAsync(GhostState.Standby, "Reverted to physical display");
        _confirmOverlay.Show();
    }

    private void CloseConfirmationOverlay()
    {
        if (_confirmOverlay != null)
        {
            _confirmOverlay.ForceCloseWithoutCallback();
            _confirmOverlay = null;
        }
    }

    private void MoveSelfOntoPhysical(MonitorRect targetBounds)
    {
        if (targetBounds.IsEmpty) return;

        var workArea = WindowShepherdService.GetWorkAreaForPoint(targetBounds.CenterX, targetBounds.CenterY, targetBounds);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            var (fx, fy) = WindowRectMapper.ComputeCenteredPosition(workArea, (int)Math.Round(Width), (int)Math.Round(Height));
            Left = fx;
            Top = fy;
            return;
        }

        bool wasMaximized = WindowState == WindowState.Maximized || Win32Native.IsZoomed(hwnd);
        if (wasMaximized)
        {
            WindowState = WindowState.Normal;
            if (IsVisible)
                Win32Native.ShowWindow(hwnd, Win32Native.SW_RESTORE);
        }

        int w = (int)Math.Round(Width);
        int h = (int)Math.Round(Height);
        if (Win32Native.GetWindowRect(hwnd, out var wr) && wr.Width > 0 && wr.Height > 0)
        {
            w = wr.Width;
            h = wr.Height;
        }

        var (nx, ny) = WindowRectMapper.ComputeCenteredPosition(workArea, w, h);
        Win32Native.SetWindowPos(
            hwnd, IntPtr.Zero, nx, ny, 0, 0,
            Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);

        if (wasMaximized)
        {
            if (IsVisible)
                Win32Native.ShowWindow(hwnd, Win32Native.SW_SHOWMAXIMIZED);
            WindowState = WindowState.Maximized;
        }

        if (IsVisible)
            Activate();
    }

    private void OnPrimaryActionClick(object sender, RoutedEventArgs e) =>
        _ = _orchestrator.ToggleGhostModeAsync();

    private void OnEmergencyRevertClick(object sender, RoutedEventArgs e) =>
        _ = _orchestrator.EmergencyRevertAsync();

    private void OnSafeLockClick(object sender, RoutedEventArgs e) =>
        _ = _orchestrator.SafeLockWorkstationAsync();

    private void OnMirrorAllToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingControls || !IsLoaded || _orchestrator == null) return;
        bool mirrorAll = MirrorAllToggle.IsChecked == true;
        _ = _orchestrator.SwitchMirrorAllDisplaysAsync(mirrorAll);
    }

    private void OnConfigureDriverClick(object sender, RoutedEventArgs e) =>
        _ = _orchestrator.ConfigureDriverAsync();

    private void OnOffloadNowClick(object sender, RoutedEventArgs e) =>
        _ = _orchestrator.OffloadShellAndAppsToRtxAsync();

    private void OnRestoreOffloadClick(object sender, RoutedEventArgs e) =>
        _ = _orchestrator.RestoreGpuPreferencesAsync();

    private void OnClearFeedClick(object sender, RoutedEventArgs e) =>
        _orchestrator.ClearActivityFeed();

    private void OnOpenLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _orchestrator.LogsFolderPath)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("UI", "Failed to open logs folder", ex);
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnHideToTrayClick(object sender, RoutedEventArgs e) =>
        Hide();

    private void OnManageExclusionsClick(object sender, RoutedEventArgs e)
    {
        var dlg = new ExclusionsWindow(
            _orchestrator.Settings.GameExclusions,
            _orchestrator.Settings.BackdropStyle,
            _orchestrator.Settings.TintOpacity)
        {
            Owner = this
        };
        if (dlg.ShowDialog() == true)
        {
            _orchestrator.ApplySettingsChange(s => s.GameExclusions = dlg.Items.ToList());
        }
    }

    private void OnProtectionToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingControls || !IsLoaded || _orchestrator == null) return;
        _orchestrator.ApplySettingsChange(s =>
        {
            s.AutoPauseOnBattery = BatteryToggle.IsChecked == true;
            s.AutoPauseOnFullscreenGame = GameToggle.IsChecked == true;
            s.StartWithWindows = StartWithWindowsToggle.IsChecked == true;
            s.EnableGlassAppBridge = GlassBridgeToggle.IsChecked == true;
        });
    }

    private void OnBackdropRadioChecked(object sender, RoutedEventArgs e)
    {
        if (_loadingControls || !IsLoaded || _orchestrator == null ||
            sender is not System.Windows.Controls.RadioButton { Tag: string style }) return;
        _orchestrator.ApplySettingsChange(s => s.BackdropStyle = style);
        ApplyEffectiveBackdrop(force: true);
    }

    private void OnTintSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TintValueText != null)
            TintValueText.Text = $"{Math.Round(e.NewValue * 100):0}%";
        if (_loadingControls || !IsLoaded || _orchestrator == null) return;

        _orchestrator.ApplySettingsChange(s => s.TintOpacity = Math.Round(e.NewValue, 2));
        ApplyEffectiveBackdrop(force: true);
    }

    private void OnMainViewRadioChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || ControlViewGrid == null || BoostViewGrid == null || CompareViewGrid == null || AlertsViewGrid == null ||
            sender is not System.Windows.Controls.RadioButton { Tag: string view })
        {
            return;
        }

        _currentViewTag = view;
        bool isBoost = string.Equals(view, "Boost", StringComparison.OrdinalIgnoreCase);
        bool isCompare = string.Equals(view, "Compare", StringComparison.OrdinalIgnoreCase);
        bool isAlerts = string.Equals(view, "Alerts", StringComparison.OrdinalIgnoreCase);
        ControlViewGrid.Visibility = (!isBoost && !isCompare && !isAlerts) ? Visibility.Visible : Visibility.Collapsed;
        BoostViewGrid.Visibility = isBoost ? Visibility.Visible : Visibility.Collapsed;
        CompareViewGrid.Visibility = isCompare ? Visibility.Visible : Visibility.Collapsed;
        AlertsViewGrid.Visibility = isAlerts ? Visibility.Visible : Visibility.Collapsed;
        _orchestrator.SetActiveUiTab(_currentViewTag, IsVisible);

        if (isCompare)
            RefreshComparisonUi();
        else if (isBoost)
            RefreshBoostUi();
        else if (isAlerts)
        {
            _orchestrator.MarkAllNotificationsRead();
            RefreshAlertsUi();
        }
    }

    private void OnElevateAdminClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.TryRelaunchAsAdministrator();
    }

    private async void OnSmartReclaimClick(object sender, RoutedEventArgs e)
    {
        SmartReclaimButton.IsEnabled = false;
        BoostStatusText.Text = "Freeing unused memory...";
        try
        {
            await _orchestrator.ReclaimMemoryNowAsync(deepStandby: false);
            RefreshBoostUi();
        }
        finally
        {
            SmartReclaimButton.IsEnabled = true;
        }
    }

    private async void OnDeepReclaimClick(object sender, RoutedEventArgs e)
    {
        DeepReclaimButton.IsEnabled = false;
        SmartReclaimButton.IsEnabled = false;
        BoostStatusText.Text = "Running deep memory clean...";
        try
        {
            await _orchestrator.ReclaimMemoryNowAsync(deepStandby: true);
            RefreshBoostUi();
        }
        finally
        {
            DeepReclaimButton.IsEnabled = true;
            SmartReclaimButton.IsEnabled = true;
        }
    }

    private async void OnRemoveCleanersClick(object sender, RoutedEventArgs e)
    {
        RemoveCleanersButton.IsEnabled = false;
        BoostStatusText.Text = "Removing conflicting cleaner apps...";
        try
        {
            await _orchestrator.RemoveConflictingCleanersAsync();
            RefreshBoostUi();
        }
        finally
        {
            RemoveCleanersButton.IsEnabled = true;
        }
    }

    private async void OnQuietBloatClick(object sender, RoutedEventArgs e)
    {
        QuietBloatButton.IsEnabled = false;
        BoostStatusText.Text = "Pausing unnecessary background services...";
        try
        {
            await _orchestrator.QuietBloatServicesAsync();
            RefreshBoostUi();
        }
        finally
        {
            QuietBloatButton.IsEnabled = true;
        }
    }

    private async void OnRestoreBloatClick(object sender, RoutedEventArgs e)
    {
        RestoreBloatButton.IsEnabled = false;
        BoostStatusText.Text = "Restoring original background services...";
        try
        {
            await _orchestrator.RestoreBloatServicesAsync();
            RefreshBoostUi();
        }
        finally
        {
            RestoreBloatButton.IsEnabled = true;
        }
    }

    private void OnAutoMemorySaverToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingControls) return;
        bool enabled = AutoMemorySaverToggle.IsChecked == true;
        _orchestrator.ApplySettingsChange(s => s.EnableMemoryGovernor = enabled);
        UpdateAutoMemorySaverSubtitle(enabled);
        RefreshBoostUi();
    }

    private void OnAutoHardRamCapsToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingControls) return;
        bool enabled = AutoHardRamCapsToggle.IsChecked == true;
        _orchestrator.ApplySettingsChange(s => s.EnableHardRamCaps = enabled);
        UpdateAutoHardRamCapsSubtitle(enabled, _orchestrator.LatestBoostSnapshot.HardRamCappedCount);
        RefreshBoostUi();
    }

    private async void OnOsMemoryOptToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingControls) return;
        bool enabled = OsMemoryOptToggle.IsChecked == true;
        _orchestrator.ApplySettingsChange(s => s.EnableOsMemoryOptimization = enabled);
        if (enabled && _orchestrator.IsProcessElevated)
            await _orchestrator.OptimizeOsMemoryAsync();
        else if (!enabled && _orchestrator.LatestBoostSnapshot.OsMemoryStatus?.HasBackup == true && _orchestrator.IsProcessElevated)
            await _orchestrator.RestoreOsMemoryAsync();
        RefreshBoostUi();
    }

    private async void OnRestoreOsMemClick(object sender, RoutedEventArgs e)
    {
        RestoreOsMemButton.IsEnabled = false;
        BoostStatusText.Text = "Restoring original OS memory settings...";
        try
        {
            _orchestrator.ApplySettingsChange(s => s.EnableOsMemoryOptimization = false);
            await _orchestrator.RestoreOsMemoryAsync();
            RefreshBoostUi();
        }
        finally
        {
            RestoreOsMemButton.IsEnabled = true;
        }
    }

    private void OnAutoCpuOptimizerToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingControls) return;
        bool enabled = AutoCpuOptimizerToggle.IsChecked == true;
        _orchestrator.ApplySettingsChange(s =>
        {
            s.EnableCpuGovernor = enabled;
            s.EnableForegroundBoost = enabled;
            s.EnableHybridCoreSanctuary = enabled;
            s.EnableDynamicPowerPolicy = enabled;
            s.EnableBackgroundGpuGovernor = enabled;
        });
        UpdateAutoCpuOptimizerSubtitle(enabled);
        RefreshBoostUi();
    }

    private void UpdateAutoMemorySaverSubtitle(bool enabled)
    {
        if (AutoMemorySaverSubtitle == null) return;
        AutoMemorySaverSubtitle.Text = enabled
            ? "On · Quietly clears unused RAM when memory gets full"
            : "Off · Memory is only cleared when you click Free RAM Now";
    }

    private void UpdateAutoHardRamCapsSubtitle(bool enabled, int cappedCount)
    {
        if (AutoHardRamCapsSubtitle == null) return;
        AutoHardRamCapsSubtitle.Text = enabled
            ? (cappedCount > 0
                ? $"On · {cappedCount} idle hidden app(s) moved into Windows Memory Compression"
                : "On · Softly moves idle hidden apps into Windows Memory Compression")
            : "Off · Idle hidden apps stay uncompressed until RAM saver runs";
    }

    private void UpdateOsMemoryOptSubtitle(bool enabled, OsMemoryHealthStatus? status)
    {
        if (OsMemoryOptSubtitle == null) return;
        if (!enabled)
        {
            OsMemoryOptSubtitle.Text = "Off · OS kernel memory & ZRAM tweaks left unchanged";
            return;
        }
        OsMemoryOptSubtitle.Text = status != null && !string.IsNullOrWhiteSpace(status.Summary)
            ? status.Summary
            : "On · Clean Windows 11 defaults & ZRAM compression active";
    }

    private void UpdateAutoCpuOptimizerSubtitle(bool enabled)
    {
        if (AutoCpuOptimizerSubtitle == null) return;
        AutoCpuOptimizerSubtitle.Text = enabled
            ? "On · Gives full speed to your active window and slows down idle background apps"
            : "Off · All apps use default Windows CPU scheduling";
    }

    private async void OnRefreshBoostAuditClick(object sender, RoutedEventArgs e)
    {
        await _orchestrator.RefreshBoostAuditAsync();
        RefreshBoostUi();
    }

    private void RefreshBoostUi()
    {
        if (!IsVisible || BoostViewGrid == null || BoostViewGrid.Visibility != Visibility.Visible || BoostRamText == null)
            return;

        var s = _orchestrator.LatestBoostSnapshot;
        UpdateAutoMemorySaverSubtitle(_orchestrator.Settings.EnableMemoryGovernor);
        UpdateAutoHardRamCapsSubtitle(_orchestrator.Settings.EnableHardRamCaps, s.HardRamCappedCount);
        UpdateOsMemoryOptSubtitle(_orchestrator.Settings.EnableOsMemoryOptimization, s.OsMemoryStatus);
        UpdateAutoCpuOptimizerSubtitle(_orchestrator.Settings.EnableCpuGovernor);
        if (RestoreOsMemButton != null)
            RestoreOsMemButton.Visibility = s.OsMemoryStatus?.HasBackup == true ? Visibility.Visible : Visibility.Collapsed;

        if (!_loadingControls && AutoMemorySaverToggle != null)
        {
            _loadingControls = true;
            AutoMemorySaverToggle.IsChecked = _orchestrator.Settings.EnableMemoryGovernor;
            if (AutoHardRamCapsToggle != null)
                AutoHardRamCapsToggle.IsChecked = _orchestrator.Settings.EnableHardRamCaps;
            if (OsMemoryOptToggle != null)
                OsMemoryOptToggle.IsChecked = _orchestrator.Settings.EnableOsMemoryOptimization;
            if (AutoCpuOptimizerToggle != null)
                AutoCpuOptimizerToggle.IsChecked = _orchestrator.Settings.EnableCpuGovernor;
            _loadingControls = false;
        }
        if (s.RamTotalGb > 0)
        {
            BoostRamText.Text = $"{s.RamUsedGb:0.00} / {s.RamTotalGb:0.00} GB";
            BoostRamSubText.Text = $"{s.RamUsagePercent}% · {s.RamAvailableGb:0.00} GB free";
            BoostCommitText.Text = $"{s.CommitUsedGb:0.0} / {s.CommitLimitGb:0.0} GB";
            BoostCacheSubText.Text = $"{s.SystemCacheGb:0.00} GB cached";
        }

        BoostReclaimedText.Text = $"{s.SessionReclaimedMb:0.0} MB";
        BoostCombinedSubText.Text = $"{s.AutoReclaimCount} auto clean(s) · {s.SessionCombinedMb:0.0} MB merged";
        BoostEcoCountText.Text = s.IsHybridCpu
            ? $"{s.CryoFrozenCount} frozen · {s.ECoreCagedCount} E-core"
            : $"{s.CryoFrozenCount} frozen · {s.EcoQoSProcessCount} slowed";
        string fgSuffix = s.IsHybridCpu
            ? (s.ForegroundBoostActive ? " (P-Core)" : "")
            : (s.ForegroundBoostActive ? " (Boosted)" : "");
        BoostFgNameText.Text = string.IsNullOrWhiteSpace(s.ForegroundProcessName)
            ? (string.IsNullOrWhiteSpace(s.CpuTopologySummary) ? "Active: —" : s.CpuTopologySummary)
            : $"Active: {s.ForegroundProcessName}{fgSuffix}";

        if (!string.IsNullOrWhiteSpace(s.LastActionSummary))
            BoostStatusText.Text = s.LastActionSummary;

        if (ElevateAdminButton != null)
            ElevateAdminButton.Visibility = _orchestrator.IsProcessElevated ? Visibility.Collapsed : Visibility.Visible;

        if (s.ConflictingCleaners.Count > 0)
        {
            string names = string.Join(", ", s.ConflictingCleaners.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(3));
            CleanerHygieneSubtitle.Text = $"{s.ConflictingCleaners.Count} conflicting app(s): {names}";
            CleanerAllClearIndicator.Visibility = Visibility.Collapsed;
            RemoveCleanersButton.Visibility = Visibility.Visible;
        }
        else
        {
            CleanerHygieneSubtitle.Text = "No conflicting cleaner apps installed";
            CleanerAllClearIndicator.Visibility = Visibility.Visible;
            RemoveCleanersButton.Visibility = Visibility.Collapsed;
        }

        var runningBloat = s.BloatServices.Where(b => b.IsRunning || b.MemoryMb >= 1.0).ToList();
        double bloatMb = Math.Round(runningBloat.Sum(b => b.MemoryMb), 0);
        if (runningBloat.Count > 0)
        {
            string sampleNames = string.Join(", ", runningBloat.Take(2).Select(b => b.DisplayName));
            BloatHygieneSubtitle.Text = $"{runningBloat.Count} active ({bloatMb:0} MB · {sampleNames})";
            QuietBloatButton.Visibility = _orchestrator.IsProcessElevated ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            BloatHygieneSubtitle.Text = "Paused automatically to save CPU & RAM";
            QuietBloatButton.Visibility = Visibility.Collapsed;
        }
        RestoreBloatButton.Visibility = s.HasBloatServiceBackup ? Visibility.Visible : Visibility.Collapsed;

        RebuildBoostProcessList(s.TopProcesses);
    }

    private void RebuildBoostProcessList(IReadOnlyList<ProcessBoostEntry> processes)
    {
        if (BoostProcessListPanel == null) return;
        BoostProcessListPanel.Children.Clear();

        var quietBtnStyle = (Style)FindResource("QuietTextButtonStyle");
        var primaryBrush = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        var secondaryBrush = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        var mutedBrush = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
        var hoverRowBrush = (System.Windows.Media.Brush)FindResource("RowHoverBrush");
        var activeRowBrush = (System.Windows.Media.Brush)FindResource("RowActiveBrush");
        var slateBrush = (System.Windows.Media.Brush)FindResource("AccentSlateBlueBrush");
        var positiveBrush = (System.Windows.Media.Brush)FindResource("DeltaPositiveBrush");

        foreach (var p in processes)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 7, 8, 7),
                Margin = new Thickness(0, 1, 0, 2),
                Background = p.IsForeground ? activeRowBrush : System.Windows.Media.Brushes.Transparent,
                BorderBrush = p.IsForeground ? slateBrush : System.Windows.Media.Brushes.Transparent,
                BorderThickness = p.IsForeground ? new Thickness(2, 0, 0, 0) : new Thickness(0),
                Opacity = p.IsEcoQoS ? 0.72 : 1.0
            };

            row.MouseEnter += (_, _) =>
            {
                if (!p.IsForeground) row.Background = hoverRowBrush;
            };
            row.MouseLeave += (_, _) =>
            {
                if (!p.IsForeground) row.Background = System.Windows.Media.Brushes.Transparent;
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            var topLine = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            topLine.Children.Add(new TextBlock
            {
                Text = p.Name,
                FontSize = 12.5,
                FontWeight = p.IsForeground ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = primaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 175
            });

            bool isHybrid = _orchestrator.LatestBoostSnapshot.IsHybridCpu;
            string roleTag = p.IsCryoFrozen
                ? " · Frozen (0%)"
                : p.IsForeground
                    ? (isHybrid ? " · P-Core" : " · Active")
                    : p.IsJobCapped
                        ? " · Capped 20%"
                        : (p.IsECoreCaged || p.IsEcoQoS)
                            ? (isHybrid ? " · E-Core" : " · Slowed")
                            : (p.IsProtected ? " · System" : "");
            if (p.IsElevatedLocked)
                roleTag += " · Admin";
            if (!string.IsNullOrEmpty(roleTag))
            {
                topLine.Children.Add(new TextBlock
                {
                    Text = roleTag,
                    FontSize = 11,
                    Foreground = p.IsForeground ? positiveBrush : mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            textStack.Children.Add(topLine);
            string gpuText = p.GpuPercent >= 0.2 ? $" · {p.GpuPercent:0.0}% GPU" : "";
            textStack.Children.Add(new TextBlock
            {
                Text = $"{p.PrivateMb:0} MB RAM · {p.CpuPercent:0.0}% CPU{gpuText}",
                FontSize = 11,
                Foreground = secondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            });

            Grid.SetColumn(textStack, 0);
            grid.Children.Add(textStack);

            if (p.IsCryoFrozen || (!p.IsProtected && !p.IsForeground && !p.IsElevatedLocked))
            {
                var actions = new StackPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };

                int targetPid = p.Pid;
                if (!p.IsProtected && !p.IsForeground && !p.IsElevatedLocked)
                {
                    var trimBtn = new System.Windows.Controls.Button
                    {
                        Style = quietBtnStyle,
                        Content = "Free RAM",
                        Margin = new Thickness(0, 0, 2, 0)
                    };
                    trimBtn.Click += async (_, _) =>
                    {
                        trimBtn.IsEnabled = false;
                        await _orchestrator.TrimProcessAsync(targetPid);
                        if (IsLoaded)
                        {
                            trimBtn.IsEnabled = true;
                            RefreshBoostUi();
                        }
                    };

                    var ecoBtn = new System.Windows.Controls.Button
                    {
                        Style = quietBtnStyle,
                        Content = p.IsEcoQoS ? "Full Speed" : "Slow Down"
                    };
                    ecoBtn.Click += async (_, _) =>
                    {
                        ecoBtn.IsEnabled = false;
                        await _orchestrator.ToggleProcessEcoAsync(targetPid);
                        if (IsLoaded)
                        {
                            ecoBtn.IsEnabled = true;
                            RefreshBoostUi();
                        }
                    };

                    actions.Children.Add(trimBtn);
                    actions.Children.Add(ecoBtn);
                }

                if (p.IsCryoFrozen || !GhostCryoMath.IsCryoShieldedProcess(p.Name))
                {
                    var cryoBtn = new System.Windows.Controls.Button
                    {
                        Style = quietBtnStyle,
                        Content = p.IsCryoFrozen ? "Thaw" : "Freeze"
                    };
                    cryoBtn.Click += async (_, _) =>
                    {
                        cryoBtn.IsEnabled = false;
                        await _orchestrator.ToggleProcessCryoAsync(targetPid);
                        if (IsLoaded)
                        {
                            cryoBtn.IsEnabled = true;
                            RefreshBoostUi();
                        }
                    };
                    actions.Children.Add(cryoBtn);
                }
                Grid.SetColumn(actions, 1);
                grid.Children.Add(actions);
            }

            row.Child = grid;
            BoostProcessListPanel.Children.Add(row);
        }
    }

    private void OnResetCompareClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.ResetPerformanceComparison();
        RefreshComparisonUi();
        UpdateAlertsBadgeAndWatch();
    }

    private async void OnCopyCompareReportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string report = _orchestrator.BuildPerformanceComparisonReport();
            bool copied = false;
            Exception? lastEx = null;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(report, copy: false);
                    copied = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    await Task.Delay(25);
                }
            }

            if (!copied)
            {
                if (lastEx != null)
                    AppLogger.Error("UI", "Failed to copy comparison report after retries", lastEx);
                return;
            }

            CopyReportButton.Content = "Copied";
            await Task.Delay(1500);
            if (!IsLoaded) return;
            CopyReportButton.Content = "Copy Report";
        }
        catch (Exception ex)
        {
            AppLogger.Error("UI", "Failed to copy comparison report", ex);
        }
    }

    private void RefreshComparisonUi()
    {
        if (!IsVisible || ControlViewGrid == null || CompareViewGrid == null || CompareViewGrid.Visibility != Visibility.Visible || CmpFpsBefore == null)
            return;

        var snap = _orchestrator.LatestComparison;
        var t = _orchestrator.LatestTelemetry;
        var b = snap.Before;
        var a = snap.After;

        bool hasB = b.SampleCount > 0 || b.FrameCount > 0;
        bool hasA = a.SampleCount > 0 || a.FrameCount > 0;
        bool hasBf = b.FrameCount > 0;
        bool hasAf = a.FrameCount > 0;

        string shortIgpu = DxgiService.FormatShortGpuName(t.IgpuName);
        string shortDgpu = DxgiService.FormatShortGpuName(t.DgpuName);
        CmpIgpuDwmLabel.Text = $"{shortIgpu} Desktop Load";
        CmpIgpuTotLabel.Text = $"{shortIgpu} Total Load";
        CmpDgpuDwmLabel.Text = $"{shortDgpu} Desktop Load";
        CmpDgpuTotLabel.Text = $"{shortDgpu} Total Load";
        CmpGpuTempLabel.Text = $"{shortDgpu} Heat";
        CmpGpuPowerLabel.Text = $"{shortDgpu} Power";

        BeforeMetaText.Text = hasB ? $"{b.DurationSeconds:0}s · {b.FrameCount:N0} frames" : "Measuring...";
        AfterMetaText.Text = hasA
            ? $"{a.DurationSeconds:0}s · {a.FrameCount:N0} frames"
            : (snap.ActivePhase == ComparisonPhase.GhostAfter
                ? (snap.IsSettling ? "Switching..." : "Starting...")
                : "Waiting to start");

        if (!snap.IsRecording && hasA)
        {
            BeforeActiveBar.Opacity = 0.55;
            AfterActiveBar.Opacity = 0.55;
            CompareStatusText.Text = "Finished · Turn on Ghost Mode again or Reset";
        }
        else if (snap.ActivePhase == ComparisonPhase.GhostAfter)
        {
            BeforeActiveBar.Opacity = 0.18;
            AfterActiveBar.Opacity = 1.0;
            CompareStatusText.Text = snap.IsSettling
                ? "Switching displays..."
                : $"Measuring Ghost Mode · {a.DurationSeconds:0}s";
        }
        else
        {
            BeforeActiveBar.Opacity = 1.0;
            AfterActiveBar.Opacity = 0.18;
            CompareStatusText.Text = $"Measuring Normal Mode · {b.DurationSeconds:0}s";
        }

        SetMetricRow(CmpFpsBefore, CmpFpsAfter, CmpFpsDelta,
            hasBf ? $"{b.AvgFps:0.0} FPS" : "—",
            hasAf ? $"{a.AvgFps:0.0} FPS" : "—",
            hasBf && hasAf, b.AvgFps, a.AvgFps, " FPS", lowerIsBetter: false);

        SetMetricRow(CmpLow1Before, CmpLow1After, CmpLow1Delta,
            hasBf ? $"{b.OnePercentLowFps:0.0} FPS" : "—",
            hasAf ? $"{a.OnePercentLowFps:0.0} FPS" : "—",
            hasBf && hasAf, b.OnePercentLowFps, a.OnePercentLowFps, " FPS", lowerIsBetter: false);

        SetMetricRow(CmpFrameMsBefore, CmpFrameMsAfter, CmpFrameMsDelta,
            hasBf ? $"{b.AvgFrameTimeMs:0.0} / {b.P99FrameTimeMs:0.0} ms" : "—",
            hasAf ? $"{a.AvgFrameTimeMs:0.0} / {a.P99FrameTimeMs:0.0} ms" : "—",
            hasBf && hasAf, b.P99FrameTimeMs, a.P99FrameTimeMs, " ms", lowerIsBetter: true);

        SetMetricRow(CmpStutterBefore, CmpStutterAfter, CmpStutterDelta,
            hasBf ? $"{b.StutterRatePercent:0.0}% ({b.StutterCount})" : "—",
            hasAf ? $"{a.StutterRatePercent:0.0}% ({a.StutterCount})" : "—",
            hasBf && hasAf, b.StutterRatePercent, a.StutterRatePercent, "%", lowerIsBetter: true);

        bool hasBs = b.SampleCount > 0;
        bool hasAs = a.SampleCount > 0;

        SetMetricRow(CmpIgpuDwmBefore, CmpIgpuDwmAfter, CmpIgpuDwmDelta,
            hasBs ? $"{b.AvgIgpuDwmPercent:0.0}%" : "—",
            hasAs ? $"{a.AvgIgpuDwmPercent:0.0}%" : "—",
            hasBs && hasAs, b.AvgIgpuDwmPercent, a.AvgIgpuDwmPercent, "%", lowerIsBetter: true);

        SetMetricRow(CmpIgpuTotBefore, CmpIgpuTotAfter, CmpIgpuTotDelta,
            hasBs ? $"{b.AvgIgpuTotalPercent:0.0}%" : "—",
            hasAs ? $"{a.AvgIgpuTotalPercent:0.0}%" : "—",
            hasBs && hasAs, b.AvgIgpuTotalPercent, a.AvgIgpuTotalPercent, "%", lowerIsBetter: true);

        SetMetricRow(CmpDgpuDwmBefore, CmpDgpuDwmAfter, CmpDgpuDwmDelta,
            hasBs ? $"{b.AvgDgpuDwmPercent:0.0}%" : "—",
            hasAs ? $"{a.AvgDgpuDwmPercent:0.0}%" : "—",
            hasBs && hasAs, b.AvgDgpuDwmPercent, a.AvgDgpuDwmPercent, "%", lowerIsBetter: false);

        SetMetricRow(CmpDgpuTotBefore, CmpDgpuTotAfter, CmpDgpuTotDelta,
            hasBs ? $"{b.AvgDgpuTotalPercent:0.0}%" : "—",
            hasAs ? $"{a.AvgDgpuTotalPercent:0.0}%" : "—",
            hasBs && hasAs, b.AvgDgpuTotalPercent, a.AvgDgpuTotalPercent, "%", lowerIsBetter: false);

        SetMetricRow(CmpSysTempBefore, CmpSysTempAfter, CmpSysTempDelta,
            b.HasSystemTemp ? $"{b.AvgSystemTempC:0.0} / {b.PeakSystemTempC:0.0} °C" : "—",
            a.HasSystemTemp ? $"{a.AvgSystemTempC:0.0} / {a.PeakSystemTempC:0.0} °C" : "—",
            b.HasSystemTemp && a.HasSystemTemp, b.AvgSystemTempC, a.AvgSystemTempC, " °C", lowerIsBetter: true);

        SetMetricRow(CmpGpuTempBefore, CmpGpuTempAfter, CmpGpuTempDelta,
            b.HasDgpuTemp ? $"{b.AvgDgpuTempC:0.0} / {b.PeakDgpuTempC:0.0} °C" : "—",
            a.HasDgpuTemp ? $"{a.AvgDgpuTempC:0.0} / {a.PeakDgpuTempC:0.0} °C" : "—",
            b.HasDgpuTemp && a.HasDgpuTemp, b.AvgDgpuTempC, a.AvgDgpuTempC, " °C", lowerIsBetter: true);

        bool hasBp = hasBs && b.AvgDgpuPowerW > 0;
        bool hasAp = hasAs && a.AvgDgpuPowerW > 0;
        SetMetricRow(CmpGpuPowerBefore, CmpGpuPowerAfter, CmpGpuPowerDelta,
            hasBp ? $"{b.AvgDgpuPowerW:0.0} / {b.PeakDgpuPowerW:0.0} W" : "—",
            hasAp ? $"{a.AvgDgpuPowerW:0.0} / {a.PeakDgpuPowerW:0.0} W" : "—",
            hasBp && hasAp, b.AvgDgpuPowerW, a.AvgDgpuPowerW, " W", lowerIsBetter: true);

        SetMetricRow(CmpCpuBefore, CmpCpuAfter, CmpCpuDelta,
            hasBs ? $"{b.AvgCpuPercent:0.0}%" : "—",
            hasAs ? $"{a.AvgCpuPercent:0.0}%" : "—",
            hasBs && hasAs, b.AvgCpuPercent, a.AvgCpuPercent, "%", lowerIsBetter: true);

        SetMetricRow(CmpRamBefore, CmpRamAfter, CmpRamDelta,
            hasBs ? $"{b.AvgRamUsedGb:0.0} GB ({b.AvgRamPercent}%)" : "—",
            hasAs ? $"{a.AvgRamUsedGb:0.0} GB ({a.AvgRamPercent}%)" : "—",
            hasBs && hasAs, b.AvgRamUsedGb, a.AvgRamUsedGb, " GB", lowerIsBetter: true);

        SetMetricRow(CmpVramBefore, CmpVramAfter, CmpVramDelta,
            hasBs ? $"{b.AvgDgpuVramMb:0} MB" : "—",
            hasAs ? $"{a.AvgDgpuVramMb:0} MB" : "—",
            hasBs && hasAs, b.AvgDgpuVramMb, a.AvgDgpuVramMb, " MB", lowerIsBetter: true, neutralThreshold: 1.0, format: "0");

        CmpMirrorBefore.Text = hasB ? "Standby" : "—";
        CmpMirrorAfter.Text = a.AvgMirrorLatencyMs > 0
            ? $"{a.AvgMirrorLatencyMs:0.00} ms"
            : (snap.ActivePhase == ComparisonPhase.GhostAfter ? "Warming up" : "—");
        CmpMirrorDelta.Text = a.AvgMirrorLatencyMs > 0 ? $"{a.MirrorAccessLost} lost" : "—";
        CmpMirrorDelta.Foreground = (System.Windows.Media.Brush)FindResource(
            a.MirrorAccessLost > 0 ? "DeltaNegativeBrush" : "TextMutedBrush");

        RefreshPerMonitorFpsRows(snap.PerMonitorFps);
    }

    private sealed record CompareMonitorRow(
        string Title,
        string Subtitle,
        string BeforeText,
        string AfterText,
        System.Windows.Media.Brush AfterBrush,
        string DetailText,
        System.Windows.Media.Brush DetailBrush);

    private void RefreshPerMonitorFpsRows(IReadOnlyList<MonitorFpsSnapshot>? monitors)
    {
        if (CmpPerMonitorList == null)
            return;

        var primaryBrush = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        var mutedBrush = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
        var positiveBrush = (System.Windows.Media.Brush)FindResource("DeltaPositiveBrush");
        var negativeBrush = (System.Windows.Media.Brush)FindResource("DeltaNegativeBrush");

        if (monitors == null || monitors.Count == 0)
        {
            CmpPerMonitorList.ItemsSource = new[]
            {
                new CompareMonitorRow(
                    "No active displays detected",
                    "Standby",
                    "—",
                    "—",
                    mutedBrush,
                    "—",
                    mutedBrush)
            };
            return;
        }

        var rows = new List<CompareMonitorRow>(monitors.Count);
        foreach (var m in monitors)
        {
            string subtitle;
            if (m.IsLiveMirroring && !string.IsNullOrWhiteSpace(m.BackendName))
            {
                subtitle = $"{m.Width}×{m.Height} · {m.VirtualRefreshHz}→{m.NativeRefreshHz} Hz · Content {m.LiveDesktopFps} FPS · {m.BackendName}";
            }
            else if (m.PeakPresentFps > 0 && !string.IsNullOrWhiteSpace(m.BackendName))
            {
                subtitle = m.PeakDesktopFps > 0
                    ? $"{m.Width}×{m.Height} · Content avg {m.ActiveAvgDesktopFps:0.0} (pk {m.PeakDesktopFps}) · {m.BackendName}"
                    : $"{m.Width}×{m.Height} · {m.VirtualRefreshHz}→{m.NativeRefreshHz} Hz · {m.BackendName}";
            }
            else
            {
                subtitle = $"{m.Width}×{m.Height} · {m.NativeRefreshHz} Hz panel";
            }

            string beforeText = m.NativeRefreshHz > 0 ? $"{m.NativeRefreshHz} Hz panel" : "—";

            string afterText;
            System.Windows.Media.Brush afterBrush;
            if (m.IsLiveMirroring)
            {
                afterText = m.LivePresentFps == 0 && m.PeakPresentFps > 0
                    ? "0 FPS (idle)"
                    : $"{m.LivePresentFps} FPS";
                afterBrush = m.LivePresentFps > 0 ? positiveBrush : primaryBrush;
            }
            else if (m.PeakPresentFps > 0)
            {
                afterText = $"{m.ActiveAvgPresentFps:0.0} / {m.PeakPresentFps} FPS";
                afterBrush = primaryBrush;
            }
            else
            {
                afterText = "—";
                afterBrush = mutedBrush;
            }

            string detailText;
            System.Windows.Media.Brush detailBrush;
            if (m.IsLiveMirroring)
            {
                detailText = m.PeakPresentFps > 0
                    ? $"Pk {m.PeakPresentFps} · {m.AvgLatencyMs:0.00}ms"
                    : (m.IsHealthy ? "Warming up" : "Recovering");
                detailBrush = m.IsHealthy ? mutedBrush : negativeBrush;
            }
            else if (m.PeakPresentFps > 0)
            {
                detailText = $"{m.AvgLatencyMs:0.00} ms · {m.AccessLostCount} lost";
                detailBrush = m.AccessLostCount > 0 ? negativeBrush : mutedBrush;
            }
            else
            {
                detailText = "Standby";
                detailBrush = mutedBrush;
            }

            rows.Add(new CompareMonitorRow(m.DisplayName, subtitle, beforeText, afterText, afterBrush, detailText, detailBrush));
        }

        CmpPerMonitorList.ItemsSource = rows;
    }

    private void UpdateAlertsBadgeAndWatch()
    {
        if (ViewAlertsRadio != null)
        {
            int count = Math.Max(_orchestrator.UnreadNotificationCount, _orchestrator.ActionableNotificationCount);
            ViewAlertsRadio.Content = count > 0 ? $"Alerts · {count}" : "Alerts";
        }

        if (AlertsIgpuWatchText != null)
        {
            var t = _orchestrator.LatestTelemetry;
            string shortIgpu = DxgiService.FormatShortGpuName(t.IgpuName);
            AlertsIgpuWatchText.Text = $"{shortIgpu}: {t.IgpuTotal3D:0.0}% load · {_orchestrator.LatestIgpuLeakSummary}";
        }
    }

    private void RefreshAlertsUi()
    {
        UpdateAlertsBadgeAndWatch();
        if (!IsLoaded || AlertsListPanel == null || AlertsEmptyText == null || ApplyAllAlertsButton == null)
            return;

        var items = _orchestrator.Notifications;
        int actionable = items.Count(n => n.ActionKind != NotificationActionKind.None);
        ApplyAllAlertsButton.Visibility = actionable > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyAllAlertsButton.Content = actionable > 1 ? $"Fix All ({actionable})" : "Fix Now";
        ClearAlertsButton.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertsSubtitleText.Text = items.Count == 0
            ? "Checks for slow apps and one-click fixes"
            : $"{items.Count} item(s) · {actionable} quick fix(es)";

        AlertsEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertsListPanel.Children.Clear();

        var primaryBrush = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        var secondaryBrush = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        var mutedBrush = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
        var positiveBrush = (System.Windows.Media.Brush)FindResource("DeltaPositiveBrush");
        var negativeBrush = (System.Windows.Media.Brush)FindResource("DeltaNegativeBrush");
        var slateBrush = (System.Windows.Media.Brush)FindResource("AccentSlateBlueBrush");
        var rowActiveBrush = (System.Windows.Media.Brush)FindResource("RowActiveBrush");
        var quietBtnStyle = (Style)FindResource("QuietTextButtonStyle");

        foreach (var item in items)
        {
            System.Windows.Media.Brush accent = item.Severity switch
            {
                NotificationSeverity.Warning => negativeBrush,
                NotificationSeverity.Recommendation => positiveBrush,
                _ => slateBrush
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 9, 10, 9),
                Margin = new Thickness(0, 2, 0, 4),
                Background = rowActiveBrush,
                BorderBrush = accent,
                BorderThickness = new Thickness(2.5, 0, 0, 0)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var metaLine = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            metaLine.Children.Add(new TextBlock
            {
                Text = item.Category.ToUpperInvariant(),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent
            });
            metaLine.Children.Add(new TextBlock
            {
                Text = $" · {item.Timestamp:HH:mm:ss}",
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 10,
                Foreground = mutedBrush
            });
            textStack.Children.Add(metaLine);

            textStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = primaryBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });

            if (!string.IsNullOrWhiteSpace(item.Detail))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = item.Detail,
                    FontSize = 11.5,
                    Foreground = secondaryBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            Grid.SetColumn(textStack, 0);
            grid.Children.Add(textStack);

            var actions = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            string id = item.Id;
            if (item.ActionKind != NotificationActionKind.None && !string.IsNullOrWhiteSpace(item.ActionLabel))
            {
                var applyBtn = new System.Windows.Controls.Button
                {
                    Style = quietBtnStyle,
                    Content = item.ActionLabel,
                    Foreground = positiveBrush,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 4, 0)
                };
                applyBtn.Click += async (_, _) =>
                {
                    applyBtn.IsEnabled = false;
                    await _orchestrator.ApplyNotificationActionAsync(id);
                    RefreshAlertsUi();
                    RefreshUiFromOrchestrator();
                };
                actions.Children.Add(applyBtn);
            }

            var dismissBtn = new System.Windows.Controls.Button
            {
                Style = quietBtnStyle,
                Content = "Dismiss",
                Foreground = mutedBrush
            };
            dismissBtn.Click += (_, _) =>
            {
                _orchestrator.DismissNotification(id);
                RefreshAlertsUi();
            };
            actions.Children.Add(dismissBtn);

            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);

            card.Child = grid;
            AlertsListPanel.Children.Add(card);
        }
    }

    private async void OnApplyAllAlertsClick(object sender, RoutedEventArgs e)
    {
        ApplyAllAlertsButton.IsEnabled = false;
        try
        {
            await _orchestrator.ApplyAllRecommendedActionsAsync();
            RefreshAlertsUi();
            RefreshUiFromOrchestrator();
        }
        finally
        {
            ApplyAllAlertsButton.IsEnabled = true;
        }
    }

    private void OnRefreshAlertsClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.RefreshNotificationsScan();
        RefreshAlertsUi();
    }

    private void OnClearAlertsClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.ClearAllNotifications();
        RefreshAlertsUi();
    }

    private void SetMetricRow(
        System.Windows.Controls.TextBlock beforeTb,
        System.Windows.Controls.TextBlock afterTb,
        System.Windows.Controls.TextBlock deltaTb,
        string beforeText,
        string afterText,
        bool canDelta,
        double beforeVal,
        double afterVal,
        string unit,
        bool lowerIsBetter,
        double neutralThreshold = 0.05,
        string format = "0.0")
    {
        beforeTb.Text = beforeText;
        afterTb.Text = afterText;
        if (!canDelta)
        {
            deltaTb.Text = "—";
            deltaTb.Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
            return;
        }

        var (text, sentiment) = PerformanceComparisonMath.FormatDelta(
            beforeVal, afterVal, unit, lowerIsBetter, neutralThreshold, format);
        deltaTb.Text = text;
        deltaTb.Foreground = (System.Windows.Media.Brush)FindResource(sentiment switch
        {
            > 0 => "DeltaPositiveBrush",
            < 0 => "DeltaNegativeBrush",
            _ => "TextMutedBrush"
        });
    }
}
