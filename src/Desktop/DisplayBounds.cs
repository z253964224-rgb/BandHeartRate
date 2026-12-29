using System.Runtime.InteropServices;

namespace BandHeartRate.Desktop;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PixelPoint(int X, int Y);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

internal readonly record struct DisplayBounds(PixelRect Work, uint Dpi)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(PixelPoint point, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);

    public static bool TryNearest(PixelPoint point, out DisplayBounds bounds)
    {
        nint monitor = MonitorFromPoint(point, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info) || info.Work.Width <= 0 || info.Work.Height <= 0)
        {
            bounds = default;
            return false;
        }
        if (GetDpiForMonitor(monitor, 0, out uint dpi, out _) != 0 || dpi == 0) dpi = 96;
        bounds = new DisplayBounds(info.Work, dpi);
        return true;
    }

    public static DisplayBounds Nearest(PixelPoint point) =>
        TryNearest(point, out var bounds) ? bounds : throw new InvalidOperationException("无法读取屏幕工作区。");

    // Use the selected layout's natural size, preserving its aspect ratio on every DPI.
    public PixelRect Place(double scale, PixelPoint anchor, double pivotX, double pivotY,
        double naturalWidth = 198, double naturalHeight = 66)
    {
        if (Work.Width < 1 || Work.Height < 1) return new PixelRect(Work.Left, Work.Top, Work.Left + 1, Work.Top + 1);
        double aspect = naturalWidth > 0 && naturalHeight > 0 ? naturalWidth / naturalHeight : 3.0;
        double baseHeight = naturalHeight > 0 ? naturalHeight : 66;
        int limit = Math.Min(Work.Height, (int)Math.Floor(Work.Width / aspect));
        int h = Math.Clamp((int)Math.Round(baseHeight * scale * (Dpi == 0 ? 96 : Dpi) / 96.0), 1, Math.Max(1, limit));
        int w = Math.Clamp((int)Math.Round(h * aspect), 1, Work.Width);
        int x = (int)Math.Clamp(Math.Round(anchor.X - pivotX * w), Work.Left, Work.Right - w);
        int y = (int)Math.Clamp(Math.Round(anchor.Y - pivotY * h), Work.Top, Work.Bottom - h);
        return new PixelRect(x, y, x + w, y + h);
    }
}
