using System.Globalization;
using System.IO;

namespace BandHeartRate.History;

internal struct Summary
{
    public int Count { get; private set; }
    private double _sum;
    public double Avg => Count == 0 ? 0 : _sum / Count;
    public int Max { get; private set; }
    public int Min { get; private set; }
    public void Add(HeartPoint point)
    {
        Min = Count == 0 ? point.Min : Math.Min(Min, point.Min);
        Max = Math.Max(Max, point.Max);
        Count++;
        _sum += point.Avg;
    }
}

// Keep 31 daily totals and at most one day's five-second windows. No per-row strings.
internal sealed class HistoryReport(DateTime month, int? requestedDay, DateTime[] months, string? warning)
{
    public DateTime Month { get; } = month;
    public DateTime[] Months { get; } = months;
    public string? Warning { get; set; } = warning;
    public List<HeartEvent> Events { get; } = new();
    public Summary[] Days { get; } = new Summary[32];
    public Summary Total;
    public int Day { get; private set; } = requestedDay ?? 0;
    public List<HeartPoint> Points { get; } = new();
    private HeartPoint? _last;
    private bool _needsSort;

    public void ReadFile(string path, CancellationToken token)
    {
        using var reader = new StreamReader(path);
        int lastDay = DateTime.DaysInMonth(Month.Year, Month.Month);
        string prefix = Month.ToString("yyyy-MM-", CultureInfo.InvariantCulture);
        if (reader.BaseStream.Length >= 500_000) Points.EnsureCapacity(86400 / HeartPoint.Seconds);
        void ParseLine(ReadOnlySpan<char> row)
        {
            if (HeartPoint.TryParse(row.TrimEnd('\r'), Month, prefix, lastDay, out var p)) Add(p);
        }
        Span<char> buffer = stackalloc char[4096];
        int carry = 0;
        bool skip = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = reader.Read(buffer[carry..]);
            var slice = buffer[..(carry + read)];
            int end;
            while ((end = slice.IndexOf('\n')) >= 0)
            {
                if (!skip) ParseLine(slice[..end]);
                slice = slice[(end + 1)..];
                skip = false;
            }
            if (read == 0)
            {
                if (!skip) ParseLine(slice);
                break;
            }
            if (slice.Length == buffer.Length) skip = true;
            carry = skip ? 0 : slice.Length;
            if (carry != 0) slice.CopyTo(buffer);
        }
    }

    public void Add(HeartPoint point)
    {
        if (point.Month != Month) return;
        if (_last is HeartPoint previous)
        {
            // A restart within five seconds can split a single bucket between two rows.
            if (previous.Bucket == point.Bucket)
            {
                _last = new(previous.Max >= point.Max ? previous.Time : point.Time,
                    (previous.Avg + point.Avg) / 2, Math.Min(previous.Min, point.Min), Math.Max(previous.Max, point.Max));
                return;
            }
            Commit(previous);
        }
        _last = point;
    }

    private void Commit(HeartPoint point)
    {
        int day = point.Time.Day;
        Days[day].Add(point);
        Total.Add(point);
        if (requestedDay == null && day > Day)
        {
            Day = day;
            Points.Clear();
        }
        if (day == Day)
        {
            if (Points.Count > 0 && point.Time < Points[^1].Time) _needsSort = true;
            Points.Add(point);
        }
    }

    public void Finish()
    {
        if (_last is HeartPoint last) Commit(last);
        _last = null;
        if (_needsSort) Points.Sort(static (a, b) => a.Time.CompareTo(b.Time));
        Events.Sort(static (a, b) => b.Time.CompareTo(a.Time));
        if (Day == 0 && Events.Count > 0) Day = Events[0].Time.Day;
    }

    public (List<HeartPoint> Peaks, int HighSeconds) Highlights(int threshold)
    {
        List<HeartPoint> peaks = new(6);
        int seconds = 0;
        foreach (var point in Points)
        {
            if (point.Max > threshold) seconds += HeartPoint.Seconds;
            int rank = peaks.Count;
            while (rank > 0 && peaks[rank - 1].Max < point.Max) rank--;
            if (rank >= 5) continue;
            peaks.Insert(rank, point);
            if (peaks.Count > 5) peaks.RemoveAt(5);
        }
        return (peaks, seconds);
    }

    public HeartPoint[] DailyPoints() => Enumerable.Range(1, 31)
        .Where(d => Days[d].Count > 0)
        .Select(d => new HeartPoint(Month.AddDays(d - 1), Days[d].Avg, Days[d].Min, Days[d].Max)).ToArray();

    public (DateTime Start, DateTime End) Window(int minutes, DateTime now, DateTime? focus = null)
    {
        var start = Month.AddDays(Math.Max(0, Day - 1));
        if (focus is DateTime at && at.Date == start)
        {
            var offset = Math.Clamp(at.TimeOfDay.TotalSeconds - 450, 0, 86400 - 900);
            return (start.AddSeconds(offset), start.AddSeconds(offset + 900));
        }
        if (minutes == 0 || Points.Count == 0) return (start, start.AddDays(1));
        var end = start == now.Date ? now : Points[^1].Bucket.AddSeconds(HeartPoint.Seconds);
        return (end.AddMinutes(-minutes) < start ? start : end.AddMinutes(-minutes), end);
    }
}
