using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using GhostDisplay.Core.Native;

namespace GhostDisplay.App.Helpers;

public static class WindowBackdropHelper
{
    public static void ApplyBackdrop(Window window, string style, double tintOpacity, Border? surfaceBorder = null)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } compTarget)
            compTarget.BackgroundColor = Colors.Transparent;

        int darkMode = 1;
        Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

        int round = Win32Native.DWMWCP_ROUND;
        Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

        int noBorder = Win32Native.DWMWA_COLOR_NONE;
        Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));

        var margins = new Win32Native.MARGINS
        {
            cxLeftWidth = -1,
            cxRightWidth = -1,
            cyTopHeight = -1,
            cyBottomHeight = -1
        };
        Win32Native.DwmExtendFrameIntoClientArea(hwnd, ref margins);

        int backdrop = style switch
        {
            "Mica" => Win32Native.DWMSBT_MAINWINDOW,
            "Glass" => Win32Native.DWMSBT_TABBEDWINDOW,
            "OLED" => Win32Native.DWMSBT_NONE,
            _ => Win32Native.DWMSBT_TRANSIENTWINDOW // Acrylic
        };
        Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

        if (surfaceBorder != null)
        {
            if (style == "OLED")
            {
                surfaceBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(245, 10, 10, 13));
            }
            else
            {
                byte alpha = (byte)Math.Clamp((int)Math.Round(tintOpacity * 255.0), 28, 185);
                surfaceBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 16, 17, 21));
            }
        }
    }
}
