using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        UpdateOutlineThickness(VisualTreeHelper.GetDpi(this));
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(BoundMaximizedWindow);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateOutlineThickness(newDpi);
    }

    // Keep the outline one physical pixel wide without changing the resize hit area.
    private void UpdateOutlineThickness(DpiScale dpi) =>
        WindowOutline.BorderThickness = new Thickness(1 / dpi.DpiScaleX, 1 / dpi.DpiScaleY,
            1 / dpi.DpiScaleX, 1 / dpi.DpiScaleY);

    private IntPtr BoundMaximizedWindow(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int getMinMaxInfo = 0x0024;
        if (message != getMinMaxInfo || lParam == IntPtr.Zero || !TryGetMonitorInfo(hwnd, out var info))
            return IntPtr.Zero;

        // The monitor and window constraints are measured in physical pixels by Win32.
        var bounds = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        bounds.MaxPosition = new(info.Work.Left - info.Monitor.Left, info.Work.Top - info.Monitor.Top);
        bounds.MaxSize = new(info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
        var dpi = VisualTreeHelper.GetDpi(this);
        bounds.MinTrackSize.X = Math.Max(bounds.MinTrackSize.X, (int)Math.Ceiling(MinWidth * dpi.DpiScaleX));
        bounds.MinTrackSize.Y = Math.Max(bounds.MinTrackSize.Y, (int)Math.Ceiling(MinHeight * dpi.DpiScaleY));
        Marshal.StructureToPtr(bounds, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    private Size GetCurrentMonitorWorkArea()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source || !TryGetMonitorInfo(source.Handle, out var info))
            return SystemParameters.WorkArea.Size;

        var dpi = VisualTreeHelper.GetDpi(this);
        return new((info.Work.Right - info.Work.Left) / dpi.DpiScaleX,
            (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY);
    }

    private static bool TryGetMonitorInfo(IntPtr hwnd, out MonitorInfo info)
    {
        const uint monitorDefaultToNearest = 2;
        var monitor = MonitorFromWindow(hwnd, monitorDefaultToNearest);
        info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }
}
