using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DesktopHost.Services;

public static class WindowRegionHelper
{
    public static void ApplyRoundedRegion(Window window, double radius)
    {
        if (window.IsLoaded)
        {
            ApplyNow(window, radius);
            return;
        }

        window.Loaded += (_, _) => ApplyNow(window, radius);
    }

    public static void ApplyEllipseRegion(Window window)
    {
        if (window.IsLoaded)
        {
            ApplyEllipseNow(window);
            return;
        }

        window.Loaded += (_, _) => ApplyEllipseNow(window);
    }

    private static void ApplyNow(Window window, double radius)
    {
        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(window);
        var width = Math.Max(1, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));
        var diameterX = Math.Max(1, (int)Math.Round(radius * 2 * dpi.DpiScaleX));
        var diameterY = Math.Max(1, (int)Math.Round(radius * 2 * dpi.DpiScaleY));
        var region = CreateRoundRectRgn(0, 0, width + 1, height + 1, diameterX, diameterY);
        SetWindowRgn(helper.Handle, region, true);
    }

    private static void ApplyEllipseNow(Window window)
    {
        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(window);
        var width = Math.Max(1, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));
        var region = CreateEllipticRgn(0, 0, width + 1, height + 1);
        SetWindowRgn(helper.Handle, region, true);
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(
        int left,
        int top,
        int right,
        int bottom,
        int ellipseWidth,
        int ellipseHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateEllipticRgn(int left, int top, int right, int bottom);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr windowHandle, IntPtr regionHandle, bool redraw);
}
