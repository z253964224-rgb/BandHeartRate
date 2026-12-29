using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BandHeartRate.Bluetooth;

namespace BandHeartRate.Desktop;

// There is only one active visual tree. Glyph geometry is independent of the animation clock.
internal sealed class HeartDisplay : IDisposable
{
    private readonly Canvas _stage;
    private readonly StyleOptions _style;
    private readonly OverlayImage _icon = new(), _frame = new();
    private readonly DispatcherTimer _clock = new(DispatcherPriority.Background);
    private readonly ScaleTransform _pulse = new();
    private readonly TranslateTransform _shake = new(), _scroll = new();
    private readonly TransformGroup _iconTransform = new();
    private readonly Canvas _moving = new();
    private readonly Glyph _digits = new(), _unit = new(), _summary = new();
    private FrameworkElement? _iconVisual;
    private Path? _arc;
    private Polyline? _trace;
    private Canvas? _wave;
    private int? _bpm;
    private SessionStats? _stats;
    private bool _visible;
    private long _last;
    private double _phase;
    private string? _ink;
    private const double Cycle = 72;
    public bool Running => _clock.IsEnabled;
    public string? ImageError => _icon.Error ?? _frame.Error;
    internal FrameworkElement? IconVisual => _iconVisual;
    internal bool DigitsUntransformed =>
        ReferenceEquals(_digits.RenderTransform, Transform.Identity) &&
        ReferenceEquals(_unit.RenderTransform, Transform.Identity) &&
        ReferenceEquals(_digits.Parent, _stage);

    public HeartDisplay(Canvas stage, StyleOptions style)
    {
        _stage = stage;
        _style = style;
        _clock.Tick += Tick;
        _moving.RenderTransform = _shake;
        _iconTransform.Children.Add(_pulse);
        _iconTransform.Children.Add(_shake);
        SetSize();
    }

    private void SetSize()
    {
        var (width, body) = _style.Size;
        _stage.Width = width;
        _stage.Height = body + (_style.ShowStats ? 23 : 0);
    }

    public void SetVisible(bool visible)
    {
        _visible = visible;
        Rebuild();
    }

    public void Rebuild(bool reload = false)
    {
        _clock.Stop();
        _stage.Children.Clear();
        _moving.Children.Clear();
        _iconVisual = null;
        _trace = null;
        _wave = null;
        _arc = null;
        _ink = null;
        _pulse.ScaleX = _pulse.ScaleY = 1;
        _shake.X = 0;
        SetSize();
        var mode = _style.Template;
        if (!_visible || mode != LayoutMode.Icon)
        {
            _icon.Dispose();
            _frame.Dispose();
        }
        if (!_visible) return;

        var (w, h) = _style.Size;
        Rect number = new(8, 6, w - 16, h - 12);
        if (mode == LayoutMode.Icon)
        {
            _frame.Load(_style.FramePath, 1024, reload);
            _icon.Load(_style.IconPath, 512, reload);
            if (_frame.Source != null)
                Add(_stage, new Image { Source = _frame.Source, Stretch = Stretch.Fill }, new Rect(0, 0, w, h));
            bool row = _style.IconPosition is IconSide.Left or IconSide.Right;
            bool first = _style.IconPosition is IconSide.Left or IconSide.Top;
            // Reserve >= 1.35x scale + shake + border clearance around the 40x40 icon box.
            Rect image = row ? new Rect(first ? 16 : w - 56, 16, 40, 40)
                : new Rect(w / 2.0 - 20, first ? 14 : h - 54, 40, 40);
            number = row ? new Rect(first ? 68 : 10, 9, w - 78, 54)
                : new Rect(10, first ? 64 : 12, w - 20, 58);
            _iconVisual = _icon.Source != null ? new Image { Source = _icon.Source } : DefaultHeart();
            _iconVisual.RenderTransformOrigin = new Point(0.5, 0.5);
            _iconVisual.RenderTransform = _iconTransform;
            Add(_stage, _iconVisual, image);
        }
        if (mode == LayoutMode.Ring)
        {
            var track = new EllipseGeometry(new Point(70, 70), 60, 60);
            _moving.Children.Add(new Path { Data = track, Stroke = BrushOf("#161C29"), StrokeThickness = 11, Opacity = .78 });
            _moving.Children.Add(new Path { Data = track, Stroke = Brushes.White, StrokeThickness = 7, Opacity = .32 });
            _arc = new Path { StrokeThickness = 7, StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round };
            _moving.Children.Add(_arc);
            number = _style.ShowUnit ? new Rect(23, 36, 94, 46) : new Rect(23, 43, 94, 54);
        }
        if (mode == LayoutMode.Ecg)
        {
            number = _style.WaveBelow ? new Rect(10, 4, 158, 54) : new Rect(6, 7, 142, 56);
            BuildTrace(_style.WaveBelow ? new Rect(9, 60, 160, 46) : new Rect(155, 9, 122, 54));
        }

        var face = new Typeface(new FontFamily(_style.Font), FontStyles.Normal,
            FontWeight.FromOpenTypeWeight(_style.Weight), FontStretches.Normal);
        Brush? outline = _style.Outline ? BrushOf(_style.OutlineColor) : null;
        if (_moving.Children.Count > 0) _stage.Children.Add(_moving);
        if (_style.ShowUnit)
        {
            Rect unit;
            if (mode == LayoutMode.Ring) unit = new Rect(46, 86, 48, 16);
            else
            {
                unit = new Rect(number.Right - 40, number.Top + number.Height * .54, 40, 16);
                number.Width -= 50;
            }
            _unit.Configure(face, outline, _style.Shadow, 2.3);
            _unit.Text = "BPM";
            Add(_stage, _unit, unit);
        }
        _digits.Configure(face, outline, _style.Shadow, 3.8);
        Add(_stage, _digits, number);
        if (_style.ShowStats)
        {
            _summary.Configure(new Typeface("Segoe UI Semibold"), outline, _style.Shadow, 2.2);
            _summary.Ink = BrushOf(_style.TextColor);
            Add(_stage, _summary, new Rect(5, h + 2, w - 10, 15));
        }
        DrawReading();
        RefreshStats();
        _last = Environment.TickCount64;
        Animate(_last);
    }

    private static void Add(Canvas parent, FrameworkElement element, Rect box)
    {
        element.Width = box.Width;
        element.Height = box.Height;
        Canvas.SetLeft(element, box.Left);
        Canvas.SetTop(element, box.Top);
        parent.Children.Add(element);
    }

    private static Viewbox DefaultHeart()
    {
        var heart = new Canvas { Width = 46, Height = 44 };
        heart.Children.Add(new Path { Fill = BrushOf("#FF365F"), Stroke = BrushOf("#471421"),
            StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse("M 22,41 C 16,35 1,25 1,13 C 1,1 15,-3 22,7 C 30,-3 44,1 44,13 C 44,25 29,36 22,41 Z") });
        heart.Children.Add(new Path { Stroke = Brushes.White, StrokeThickness = 2.6,
            StrokeLineJoin = PenLineJoin.Round, Data = Geometry.Parse("M 8,19 H 15 L 19,11 L 24,27 L 28,16 L 31,19 H 37") });
        return new Viewbox { Child = heart };
    }

    public static SolidColorBrush BrushOf(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        brush.Freeze();
        return brush;
    }

    public void Update(int? bpm, SessionStats? stats)
    {
        _stats = stats;
        if (_visible && _style.ShowStats) RefreshStats();
        if (_bpm == bpm) return;
        long now = Environment.TickCount64;
        AdvancePhase(now);
        _bpm = bpm;
        if (bpm is null or <= 0) _phase = 0;
        if (!_visible) return;
        DrawReading();
        Animate(now);
    }

    private void RefreshStats()
    {
        if (!_style.ShowStats) return;
        _summary.Text = $"MAX {_stats?.Max?.ToString() ?? "--"}    AVG {_stats?.Average?.ToString("0.0", CultureInfo.InvariantCulture) ?? "--"}";
    }

    private void DrawReading()
    {
        _digits.Text = _bpm?.ToString(CultureInfo.InvariantCulture) ?? "--";
        var ink = _style.Ink(_bpm);
        if (_ink != ink)
        {
            _ink = ink;
            _digits.Ink = _unit.Ink = BrushOf(ink);
            var accent = _style.Zones ? _digits.Ink : BrushOf("#FF365F");
            if (_trace != null) _trace.Stroke = accent;
            if (_arc != null) _arc.Stroke = accent;
        }
        if (_arc != null) _arc.Data = RingGeometry(_style.Progress(_bpm));
        if (_wave != null) _wave.Visibility = _bpm > 0 ? Visibility.Visible : Visibility.Hidden;
    }

    private static readonly Geometry FullRing = Freeze(new EllipseGeometry(new Point(70, 70), 60, 60));

    private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }

    internal static Geometry RingGeometry(double progress)
    {
        if (progress <= 0) return Geometry.Empty;
        if (progress >= 1) return FullRing;
        double angle = Math.Tau * progress;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(70, 10), false, false);
            context.ArcTo(new Point(70 + 60 * Math.Sin(angle), 70 - 60 * Math.Cos(angle)),
                new Size(60, 60), 0, progress > .5, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private void BuildTrace(Rect box)
    {
        // Stylized periodic waveform, not recorded ECG. Move one immutable strip under a clip.
        var points = new PointCollection();
        static double Bump(double x, double center, double width) => Math.Exp(-Math.Pow((x - center) / width, 2));
        for (double i = 0; i <= box.Width + Cycle; i += 1.5)
        {
            double x = i % Cycle / Cycle;
            double y = .12 * Bump(x, .17, .05) - .17 * Bump(x, .31, .023)
                + .94 * Bump(x, .375, .028) - .39 * Bump(x, .44, .033) + .23 * Bump(x, .67, .085);
            points.Add(new Point(i, (.64 - y * .58) * box.Height));
        }
        points.Freeze();
        var clip = new Canvas { ClipToBounds = true };
        _wave = new Canvas { RenderTransform = _scroll };
        if (_style.Outline)
            _wave.Children.Add(new Polyline { Points = points, Stroke = BrushOf(_style.OutlineColor),
                StrokeThickness = 4.5, StrokeLineJoin = PenLineJoin.Round });
        _trace = new Polyline { Points = points, StrokeThickness = 2.6, StrokeLineJoin = PenLineJoin.Round };
        _wave.Children.Add(_trace);
        clip.Children.Add(_wave);
        Add(_moving, clip, box);
    }

    private void AdvancePhase(long now)
    {
        if (_bpm > 0) _phase = (_phase + (now - _last) * _bpm.Value / 60000.0) % 1;
        _last = now;
    }

    private void Tick(object? sender, EventArgs e) => Animate(Environment.TickCount64);

    internal static (double Amplitude, double Span) PulseProfile(int bpm, int lowThreshold, int highThreshold) =>
        bpm < lowThreshold ? (0.12, 0.40) : bpm > highThreshold ? (0.35, 0.28) : (0.22, 0.34);

    internal void SetPulseScaleForTest(double scale) => _pulse.ScaleX = _pulse.ScaleY = scale;

    private void Animate(long now)
    {
        AdvancePhase(now);
        bool live = _bpm > 0;
        bool hasIcon = _iconVisual != null;
        bool hasShakeTarget = hasIcon || _arc != null || _wave != null;
        bool beat = live && _style.Pulse && hasIcon;
        bool shake = live && _style.Shake && _bpm > _style.HighThreshold && hasShakeTarget;
        if (beat)
        {
            var (amplitude, span) = PulseProfile(_bpm!.Value, _style.LowThreshold, _style.HighThreshold);
            double bump = _phase < span ? Math.Sin(_phase * Math.PI / span) : 0;
            _pulse.ScaleX = _pulse.ScaleY = 1 + amplitude * bump;
        }
        else _pulse.ScaleX = _pulse.ScaleY = 1;

        _shake.X = shake && _phase < .34 ? 1.8 * Math.Sin(_phase * Math.Tau * 6) * (1 - _phase / .34) : 0;
        if (_trace != null) _scroll.X = -Cycle * _phase;

        _icon.Advance(now);
        _frame.Advance(now);
        long wait = Math.Min(_icon.NextFrame, _frame.NextFrame) - now;
        if (live && _trace != null) wait = Math.Min(wait, 33);
        else if (beat || shake)
        {
            double span = beat ? PulseProfile(_bpm!.Value, _style.LowThreshold, _style.HighThreshold).Span : 0;
            double activeWindow = Math.Max(beat ? span + 0.03 : 0, shake ? 0.36 : 0);
            wait = Math.Min(wait, _phase < activeWindow ? 20 : (long)((1 - _phase) * 60000 / _bpm!.Value));
        }
        if (wait > int.MaxValue) { _clock.Stop(); return; }
        var interval = TimeSpan.FromMilliseconds(Math.Max(10, wait));
        if (_clock.Interval != interval) _clock.Interval = interval;
        if (!_clock.IsEnabled) _clock.Start();
    }

    public void Dispose()
    {
        SetVisible(false);
        _clock.Tick -= Tick;
    }

    private sealed class Glyph : FrameworkElement
    {
        private Typeface _face = new("Segoe UI");
        private Pen? _pen;
        private bool _shadow;
        private string _text = "";
        private Brush _ink = Brushes.White;
        public string Text
        {
            set { if (_text == value) return; _text = value; InvalidateVisual(); }
        }
        public Brush Ink
        {
            get => _ink;
            set { _ink = value; InvalidateVisual(); }
        }

        public void Configure(Typeface face, Brush? outline, bool shadow, double thickness)
        {
            _face = face;
            _shadow = shadow;
            _pen = outline == null ? null : new Pen(outline, thickness) { LineJoin = PenLineJoin.Round };
            _pen?.Freeze();
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_text.Length == 0) return;
            var label = new FormattedText(_text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                _face, 64, Brushes.White, 1);
            var geometry = label.BuildGeometry(new Point());
            var b = geometry.Bounds;
            if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) return;
            double scale = Math.Min(Width / b.Width, Height / b.Height);
            if (_text == "--") scale = Math.Min(scale, Height / 46);
            geometry.Transform = new MatrixTransform(scale, 0, 0, scale,
                (Width - b.Width * scale) / 2 - b.X * scale, (Height - b.Height * scale) / 2 - b.Y * scale);
            geometry.Freeze();
            if (_shadow)
            {
                dc.PushTransform(new TranslateTransform(2, 2.5));
                dc.PushOpacity(.65);
                dc.DrawGeometry(Brushes.Black, null, geometry);
                dc.Pop();
                dc.Pop();
            }
            if (_pen != null) dc.DrawGeometry(null, _pen, geometry);
            dc.DrawGeometry(_ink, null, geometry);
        }
    }
}
