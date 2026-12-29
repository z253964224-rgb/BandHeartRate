using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BandHeartRate.History;

namespace BandHeartRate.Desktop;

// One retained WPF drawing. Mouse movement updates the readout, never rebuilds the plot.
internal sealed class HistoryChart : FrameworkElement
{
    private static readonly Brush Ink = Frozen("#637086"), Peak = Frozen("#E92D56"),
        Mean = Frozen("#00867F"), Low = Frozen("#4564AD");
    private static readonly Pen GridPen = new(Frozen("#E9EDF3"), 1);
    private static readonly Typeface Face = new("Segoe UI");
    private readonly List<(Point Position, HeartPoint Sample)> _hits = new();
    private IReadOnlyList<HeartPoint> _data = [];
    private DateTime _start, _end;
    private DateTime? _focus;
    private bool _monthly;
    public event Action<HeartPoint?, Point>? Hover;

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    public void SetData(IReadOnlyList<HeartPoint> points, DateTime start, DateTime end, bool monthly,
        DateTime? focus = null)
    {
        _focus = focus;
        _data = points;
        _start = start;
        _end = end;
        _monthly = monthly;
        _hits.Clear();
        Hover?.Invoke(null, default);
        InvalidateVisual();
    }

    // Each visible column retains its strongest real observation, even on a full-day plot.
    internal static List<HeartPoint> Reduce(IReadOnlyList<HeartPoint> points, DateTime start,
        DateTime end, int width, out HeartPoint? lowest)
    {
        List<HeartPoint> result = new();
        lowest = null;
        int previous = -1;
        if (end <= start) return result;
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.Time < start || p.Time >= end) continue;
            if (lowest == null || p.Min < lowest.Value.Min) lowest = p;
            int column = (int)((p.Bucket - start).TotalSeconds / (end - start).TotalSeconds * width);
            if (column != previous) result.Add(p);
            else if (result[^1].Max < p.Max) result[^1] = p;
            previous = column;
        }
        return result;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _hits.Clear();
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        double left = 30, top = 23, width = ActualWidth - left - 15, height = ActualHeight - top - 37;
        if (width < 40 || height < 30 || _end <= _start) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string value, double x, double y, Brush color, double align = .5)
        {
            var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                Face, 11.5, color, dpi);
            dc.DrawText(text, new Point(Math.Clamp(x - text.Width * align, 0, Math.Max(0, ActualWidth - text.Width)), y));
        }

        var points = Reduce(_data, _start, _end, (int)width, out var low);
        if (low == null)
        {
            dc.DrawText(new FormattedText("所选时段暂无手环记录", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 13, Ink, dpi) { TextAlignment = TextAlignment.Center },
                new Point(ActualWidth / 2, ActualHeight / 2 - 9));
            return;
        }
        var high = points.MaxBy(p => p.Max);
        double bottom = Math.Max(0, (low.Value.Min / 10) * 10 - 5);
        double step = Math.Max(5, Math.Ceiling((high.Max + 5 - bottom) / 20) * 5);
        double span = (_end - _start).TotalSeconds;
        double X(HeartPoint p) => left + width * ((p.Time - _start).TotalSeconds + (_monthly ? 43200 : 0)) / span;
        double Y(double bpm) => top + height * (1 - (bpm - bottom) / (4 * step));
        for (int i = 0; i <= 4; i++)
        {
            double value = bottom + i * step, y = Y(value);
            dc.DrawLine(GridPen, new(left, y), new(left + width, y));
            Label(value.ToString("0"), left - 6, y - 8, Ink, 1);
            if (!_monthly)
            {
                var tick = _start.AddSeconds(span * i / 4);
                Label(tick.Date > _start.Date ? "24:00" : tick.ToString("HH:mm"),
                    left + width * i / 4, top + height + 16, Ink);
            }
        }
        if (_monthly)
        {
            int days = DateTime.DaysInMonth(_start.Year, _start.Month);
            foreach (int d in new[] { 1, 5, 10, 15, 20, 25, days })
                Label(d.ToString(), left + width * (d - .5) / days, top + height + 16, Ink);
        }

        void Series(Brush brush, Func<HeartPoint, double> value)
        {
            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                HeartPoint? previous = null;
                double gap = _monthly ? 86400 : span <= width * HeartPoint.Seconds ? HeartPoint.Seconds : 2 * span / width + 5;
                foreach (var p in points)
                {
                    Point xy = new(X(p), Y(value(p)));
                    bool start = previous == null || (p.Bucket - previous.Value.Bucket).TotalSeconds > gap;
                    if (start) ctx.BeginFigure(xy, false, false);
                    else ctx.LineTo(xy, true, false);
                    if (start || _monthly) dc.DrawEllipse(brush, null, xy, 2.5, 2.5);
                    previous = p;
                }
            }
            line.Freeze();
            dc.DrawGeometry(null, new Pen(brush, 1.6) { LineJoin = PenLineJoin.Round }, line);
        }
        if (_monthly)
            foreach (var p in points)
                dc.DrawLine(GridPen, new(X(p), Y(p.Avg)), new(X(p), Y(p.Max)));
        Series(Mean, p => p.Avg);
        Series(Peak, p => p.Max);
        if (_focus is DateTime at && at >= _start && at < _end)
        {
            double x = left + width * (at - _start).TotalSeconds / span;
            dc.DrawLine(new Pen(Low, 1.5) { DashStyle = DashStyles.Dash }, new(x, top), new(x, top + height));
            dc.DrawEllipse(Low, null, new(x, top), 3, 3);
        }
        foreach (var p in points) _hits.Add((new Point(X(p), Y(p.Max)), p));
        void Extremum(HeartPoint point, int value, Brush brush, int offset)
        {
            Point xy = new(X(point), Y(value));
            dc.DrawEllipse(brush, new Pen(Brushes.White, 1), xy, 3.7, 3.7);
            Label(value.ToString(), Math.Max(xy.X, left + 12), xy.Y + offset, brush);
            _hits.Add((xy, point));
        }
        Extremum(high, high.Max, Peak, -20);
        Extremum(low.Value, low.Value.Min, Low, 3);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateCursor(e.GetPosition(this));
    }

    internal void UpdateCursor(Point cursor)
    {
        if (_hits.Count == 0) return;
        var nearest = _hits[0];
        foreach (var hit in _hits)
        {
            double dx = Math.Abs(hit.Position.X - cursor.X);
            double best = Math.Abs(nearest.Position.X - cursor.X);
            if (dx < best || (dx == best && Math.Abs(hit.Position.Y - cursor.Y) < Math.Abs(nearest.Position.Y - cursor.Y)))
                nearest = hit;
        }
        if (Math.Abs(nearest.Position.X - cursor.X) < 12) Hover?.Invoke(nearest.Sample, nearest.Position);
        else Hover?.Invoke(null, default);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        Hover?.Invoke(null, default);
    }
}
