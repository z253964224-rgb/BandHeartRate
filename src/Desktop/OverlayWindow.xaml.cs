using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using BandHeartRate.Bluetooth;
using System.Windows.Threading;

namespace BandHeartRate.Desktop;

public partial class OverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
    private const uint NoActivation = 0x0010, FrameChanged = 0x0020, NoSizeOrMove = 0x0003;
    private static readonly nint TopmostHandle = new(-1);
    private static readonly SolidColorBrush IdleBackdrop = HeartDisplay.BrushOf("#36101828");
    private static readonly SolidColorBrush ActiveBackdrop = HeartDisplay.BrushOf("#48102038");
    private static readonly SolidColorBrush IdleBorder = HeartDisplay.BrushOf("#CCFFFFFF");
    private static readonly SolidColorBrush ActiveBorder = HeartDisplay.BrushOf("#FF38BDF8");
    private static readonly SolidColorBrush IdleGrip = HeartDisplay.BrushOf("#D8FFFFFF");
    private readonly record struct ResizeState(PixelPoint Anchor, int OffsetX, int OffsetY, double BaseWidth, double BaseHeight);
    private readonly HeartDisplay _display;
    private readonly ConfigStore _config;
    private nint _hwnd;
    private HwndSource? _source;
    private (double X, double Y)? _drag;
    private ResizeState? _resize;
    private bool _reflowPending;
    private string _reading = "";
    public bool Locked { get; private set; }
    internal event Action? ScaleChanged;

    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out PixelRect rect);

    internal OverlayWindow(ConfigStore config)
    {
        _config = config;
        InitializeComponent();
        Opacity = config.Value.Opacity;
        _display = new HeartDisplay(Stage, config.Value.Style);
        IsVisibleChanged += (_, e) => _display.SetVisible((bool)e.NewValue);
        Closed += (_, _) =>
        {
            _source?.RemoveHook(WindowProc);
            _source = null;
            _display.Dispose();
        };
        SetReading(null);
        UpdateEditVisual();
    }

    internal bool AnimationRunning => _display.Running;
    internal string? ImageError => _display.ImageError;
    internal bool EditBorderVisible => EditChrome.Visibility == Visibility.Visible;
    internal bool EditBorderHighlighted => ReferenceEquals(EditBorder.Stroke, ActiveBorder);
    internal HeartDisplay Display => _display;

    internal void SetScale(double scale)
    {
        double clamped = Math.Clamp(scale, Configuration.MinScale, Configuration.MaxScale);
        var c = _config.Value;
        if (Math.Abs(c.Scale - clamped) < 0.0001) return;
        c.Scale = clamped;
        if (IsVisible && _hwnd != 0 && GetWindowRect(_hwnd, out var r) && r.Width > 0 && r.Height > 0)
            Position(new PixelPoint(r.Left + r.Width / 2, r.Top + r.Height / 2), 0.5, 0.5);
        else _config.Changed();
        ScaleChanged?.Invoke();
    }

    internal void ApplyStyle(bool reloadImages = false)
    {
        var before = (Stage.Width, Stage.Height);
        _display.Rebuild(reloadImages);
        if (_hwnd != 0 && before != (Stage.Width, Stage.Height)) Reposition();
        _config.Changed();
    }

    internal void SetReading(int? bpm, SessionStats? stats = null)
    {
        _display.Update(bpm, stats);
        string value = bpm?.ToString(CultureInfo.InvariantCulture) ?? "--";
        if (_reading == value) return;
        _reading = value;
        AutomationProperties.SetName(this, value + " BPM");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WindowProc);
        SetLocked(false);
        Reposition();
    }

    internal void SetLocked(bool locked)
    {
        _drag = null;
        _resize = null;
        ReleaseMouseCapture();
        ResizeGrip.ReleaseMouseCapture();
        int style = GetWindowLongW(_hwnd, GwlExStyle) | Layered | ToolWindow | NoActivate;
        style = locked ? style | Transparent : style & ~Transparent;
        if (SetWindowLongW(_hwnd, GwlExStyle, style) == 0 && Marshal.GetLastWin32Error() != 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        SetWindowPos(_hwnd, TopmostHandle, 0, 0, 0, 0, NoActivation | NoSizeOrMove | FrameChanged);
        Locked = locked;
        UpdateEditVisual();
    }

    private void UpdateEditVisual()
    {
        var visible = Locked ? Visibility.Collapsed : Visibility.Visible;
        EditBackdrop.Visibility = visible;
        EditChrome.Visibility = visible;
        Cursor = Locked ? Cursors.Arrow : Cursors.SizeAll;
        bool active = !Locked && (_drag != null || _resize != null);
        EditBackdrop.Background = active ? ActiveBackdrop : IdleBackdrop;
        EditBorder.Stroke = active ? ActiveBorder : IdleBorder;
        EditBorder.StrokeThickness = active ? 2.0 : 1.5;
        GripMark.Stroke = active ? ActiveBorder : IdleGrip;
    }

    private nint WindowProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0021) // WM_MOUSEACTIVATE / MA_NOACTIVATE
        {
            handled = true;
            return 3;
        }
        if (msg is 0x007E or 0x001A or 0x02E0 && !_reflowPending) // display / work area / DPI
        {
            _reflowPending = true;
            Dispatcher.InvokeAsync(() =>
            {
                _reflowPending = false;
                if (IsVisible && _drag == null && _resize == null) Reposition();
            }, DispatcherPriority.Loaded);
        }
        return 0;
    }

    internal void Reposition()
    {
        var c = _config.Value;
        if (c.X is int x && c.Y is int y)
        {
            Position(new PixelPoint(x, y), 0, 0);
            return;
        }
        if (!DisplayBounds.TryNearest(new PixelPoint(0, 0), out var primary)) return;
        Position(new PixelPoint(primary.Work.Right - 24, primary.Work.Top + 24), 1, 0);
    }

    private void Position(PixelPoint point, double pivotX, double pivotY)
    {
        if (_hwnd == 0 || !DisplayBounds.TryNearest(point, out var screen)) return;
        var c = _config.Value;
        var rect = screen.Place(c.Scale, point, pivotX, pivotY, Stage.Width, Stage.Height);
        if (SetWindowPos(_hwnd, TopmostHandle, rect.Left, rect.Top, rect.Width, rect.Height, NoActivation))
        {
            c.X = rect.Left;
            c.Y = rect.Top;
            _config.Changed();
        }
    }

    private (double X, double Y) Pivot(PixelPoint point)
    {
        if (!GetWindowRect(_hwnd, out var r) || r.Width == 0 || r.Height == 0) return (0.5, 0.5);
        return ((point.X - r.Left) / (double)r.Width, (point.Y - r.Top) / (double)r.Height);
    }

    private void BeginDrag(object sender, MouseButtonEventArgs e)
    {
        if (!Locked && _resize == null && GetCursorPos(out var point) && CaptureMouse())
        {
            _drag = Pivot(point);
            UpdateEditVisual();
            e.Handled = true;
        }
    }

    private void MoveDrag(object sender, MouseEventArgs e)
    {
        if (_drag is not { } drag) return;
        if (e.LeftButton == MouseButtonState.Released) { ReleaseMouseCapture(); return; }
        if (GetCursorPos(out var point)) Position(point, drag.X, drag.Y);
    }

    private void EndDrag(object sender, MouseButtonEventArgs e) => ReleaseMouseCapture();

    private void LostCapture(object sender, MouseEventArgs e)
    {
        _drag = null;
        UpdateEditVisual();
    }

    private void BeginResize(object sender, MouseButtonEventArgs e)
    {
        if (Locked || _hwnd == 0 || !GetCursorPos(out var point) || !GetWindowRect(_hwnd, out var rect)) return;
        if (!DisplayBounds.TryNearest(new PixelPoint(rect.Left, rect.Top), out var screen)) return;
        double dpiScale = (screen.Dpi == 0 ? 96 : screen.Dpi) / 96.0;
        double baseW = Stage.Width * dpiScale;
        double baseH = Stage.Height * dpiScale;
        if (baseW <= 0 || baseH <= 0 || !ResizeGrip.CaptureMouse()) return;
        _resize = new ResizeState(new PixelPoint(rect.Left, rect.Top),
            rect.Right - point.X, rect.Bottom - point.Y, baseW, baseH);
        UpdateEditVisual();
        e.Handled = true;
    }

    private void MoveResize(object sender, MouseEventArgs e)
    {
        if (_resize is not { } resize) return;
        if (e.LeftButton == MouseButtonState.Released) { ResizeGrip.ReleaseMouseCapture(); return; }
        if (!GetCursorPos(out var point)) return;
        double desiredW = Math.Max(16, point.X + resize.OffsetX - resize.Anchor.X);
        double desiredH = Math.Max(16, point.Y + resize.OffsetY - resize.Anchor.Y);
        double denom = resize.BaseWidth * resize.BaseWidth + resize.BaseHeight * resize.BaseHeight;
        double next = Math.Clamp((desiredW * resize.BaseWidth + desiredH * resize.BaseHeight) / denom,
            Configuration.MinScale, Configuration.MaxScale);
        var c = _config.Value;
        if (Math.Abs(c.Scale - next) < 0.001) return;
        c.Scale = next;
        Position(resize.Anchor, 0, 0);
        ScaleChanged?.Invoke();
    }

    private void EndResize(object sender, MouseButtonEventArgs e)
    {
        if (_resize == null) return;
        ResizeGrip.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void LostResizeCapture(object sender, MouseEventArgs e)
    {
        _resize = null;
        UpdateEditVisual();
    }

    private void Zoom(object sender, MouseWheelEventArgs e)
    {
        if (Locked || !GetCursorPos(out var point)) return;
        var pivot = Pivot(point);
        var c = _config.Value;
        double next = Math.Clamp(c.Scale * Math.Pow(1.08, e.Delta / 120.0),
            Configuration.MinScale, Configuration.MaxScale);
        if (Math.Abs(c.Scale - next) < 0.0001) { e.Handled = true; return; }
        c.Scale = next;
        Position(point, pivot.X, pivot.Y);
        ScaleChanged?.Invoke();
        e.Handled = true;
    }
}
