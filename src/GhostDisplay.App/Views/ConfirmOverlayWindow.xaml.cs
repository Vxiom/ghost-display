using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using GhostDisplay.App.Helpers;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;

namespace GhostDisplay.App.Views;

public partial class ConfirmOverlayWindow : Window
{
    private const double TotalSeconds = 15.0;
    private readonly DispatcherTimer _timer;
    private readonly DateTime _startedUtc;
    private readonly MonitorRect _targetWorkArea;
    private int _lastRenderedSecs = -1;
    private bool _resolved;

    public event Action<bool>? Confirmed;
    public event Action? Reverted;

    public ConfirmOverlayWindow(MonitorRect targetWorkArea, string backdropStyle, double tintOpacity)
    {
        InitializeComponent();
        _targetWorkArea = targetWorkArea;

        if (!targetWorkArea.IsEmpty)
        {
            var (cx, cy) = WindowRectMapper.ComputeCenteredPosition(
                targetWorkArea,
                (int)Math.Round(Width),
                (int)Math.Round(Height));
            Left = cx;
            Top = cy;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        SourceInitialized += (_, _) =>
        {
            WindowBackdropHelper.ApplyBackdrop(this, backdropStyle, Math.Max(0.45, tintOpacity), RootSurface);
            if (!_targetWorkArea.IsEmpty)
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero && Win32Native.GetWindowRect(hwnd, out var wr))
                {
                    int w = wr.Width > 0 ? wr.Width : (int)Math.Round(Width);
                    int h = wr.Height > 0 ? wr.Height : (int)Math.Round(Height);
                    var (nx, ny) = WindowRectMapper.ComputeCenteredPosition(_targetWorkArea, w, h);
                    Win32Native.SetWindowPos(
                        hwnd, IntPtr.Zero, nx, ny, 0, 0,
                        Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);
                }
            }
        };

        Loaded += (_, _) => Activate();

        _startedUtc = DateTime.UtcNow;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_resolved) return;
        double elapsed = (DateTime.UtcNow - _startedUtc).TotalSeconds;
        double remaining = Math.Max(0, TotalSeconds - elapsed);
        int secs = (int)Math.Ceiling(remaining);

        if (secs != _lastRenderedSecs)
        {
            _lastRenderedSecs = secs;
            CountdownText.Text = $"Confirm display clarity — reverting to primary display in {secs}s";
        }
        ProgressFill.Width = Math.Max(0, Width * (remaining / TotalSeconds));

        if (remaining <= 0)
        {
            _resolved = true;
            _timer.Stop();
            Reverted?.Invoke();
            Close();
        }
    }

    private void OnKeepClick(object sender, RoutedEventArgs e)
    {
        if (_resolved) return;
        _resolved = true;
        _timer.Stop();
        Confirmed?.Invoke(DontAskAgainCheck.IsChecked == true);
        Close();
    }

    private void OnRevertClick(object sender, RoutedEventArgs e)
    {
        if (_resolved) return;
        _resolved = true;
        _timer.Stop();
        Reverted?.Invoke();
        Close();
    }

    public void ForceCloseWithoutCallback()
    {
        _resolved = true;
        _timer.Stop();
        Close();
    }
}
