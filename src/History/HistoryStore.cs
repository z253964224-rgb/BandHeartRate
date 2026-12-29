using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace BandHeartRate.History;

internal readonly record struct HeartPoint(DateTime Time, double Avg, int Min, int Max)
{
    public const int Seconds = 5;
    public static bool Valid(int bpm) => bpm is >= 20 and <= 300;
    public static DateTime Start(DateTime time) => time.AddTicks(-(time.Ticks % (Seconds * TimeSpan.TicksPerSecond)));
    public DateTime Bucket => Start(Time);
    public DateTime Month => new(Time.Year, Time.Month, 1);

    public static bool TryParse(ReadOnlySpan<char> line, DateTime month, string prefix, int lastDay, out HeartPoint point)
    {
        point = default;
        // Validate fixed-width local timestamps without a general-purpose date parser per row.
        if (line.Length < 25 || !line.StartsWith(prefix, StringComparison.Ordinal) ||
            line[10] != ' ' || line[13] != ':' || line[16] != ':' || line[19] != ',') return false;
        static int Pair(ReadOnlySpan<char> s, int i) =>
            char.IsAsciiDigit(s[i]) && char.IsAsciiDigit(s[i + 1]) ? 10 * (s[i] - '0') + (s[i + 1] - '0') : 99;
        int day = Pair(line, 8), hour = Pair(line, 11), minute = Pair(line, 14), second = Pair(line, 17);
        if (day == 0 || day > lastDay || hour > 23 || minute > 59 || second > 59) return false;
        Span<Range> fields = stackalloc Range[3];
        var invariant = CultureInfo.InvariantCulture;
        var values = line[20..];
        if (values.Split(fields, ',') != 3 ||
            !double.TryParse(values[fields[0]], NumberStyles.AllowDecimalPoint, invariant, out double avg) ||
            !int.TryParse(values[fields[1]], NumberStyles.None, invariant, out int min) ||
            !int.TryParse(values[fields[2]], NumberStyles.None, invariant, out int max) ||
            !Valid(min) || !Valid(max) || !double.IsFinite(avg) || min > avg || avg > max) return false;
        DateTime time = new(month.Year, month.Month, day, hour, minute, second);
        point = new(time, avg, min, max);
        return true;
    }
}

// The dispatcher only updates the current bucket and queue. Disk operations never hold _samples.
internal sealed class HistoryStore : IDisposable
{
    private const int Capacity = 86400 / HeartPoint.Seconds;
    private readonly object _samples = new(), _disk = new();
    private readonly Queue<HeartPoint> _pending = new();
    private readonly Queue<HeartEvent> _events = new();
    private readonly Timer _timer;
    private readonly TimeSpan _interval;
    private bool _scheduled, _disposed, _overflow;
    private DateTime _peak;
    private int _min, _max, _count;
    private long _sum;
    public string Folder { get; }
    public string? Warning { get; private set; }

    public HistoryStore(string? folder = null, TimeSpan? interval = null)
    {
        Folder = Path.Combine(AppContext.BaseDirectory, string.IsNullOrWhiteSpace(folder) ? "history" : folder.Trim());
        _interval = interval ?? TimeSpan.FromMinutes(1);
        _timer = new Timer(_ => Flush());
    }

    public void Record(DateTime time, int bpm)
    {
        if (!HeartPoint.Valid(bpm)) return;
        lock (_samples)
        {
            if (_disposed) return;
            if (_count != 0 && HeartPoint.Start(time) != HeartPoint.Start(_peak)) Seal();
            if (_count == 0) _min = bpm;
            if (_count == 0 || bpm > _max) { _max = bpm; _peak = time; }
            _min = Math.Min(_min, bpm);
            _sum += bpm;
            _count++;
            Schedule();
        }
    }

    public void RecordEvent(HeartEvent item)
    {
        lock (_samples)
        {
            if (_disposed) return;
            if (_events.Count < 4096) _events.Enqueue(item);
            else _overflow = true;
            Schedule();
        }
    }

    private void Schedule()
    {
        if (_scheduled || _disposed) return;
        _scheduled = true;
        _timer.Change(_interval, Timeout.InfiniteTimeSpan);
    }

    private HeartPoint Current => new(_peak, Math.Round((double)_sum / _count, 2), _min, _max);

    private void Seal()
    {
        if (_count == 0) return;
        if (_pending.Count < Capacity) _pending.Enqueue(Current);
        else _overflow = true;
        _count = 0;
        _sum = 0;
    }

    private string FilePath(DateTime month, string prefix = "") =>
        Path.Combine(Folder, prefix + month.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".csv");

    internal static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException
        or NotSupportedException or SecurityException or ArgumentException;

    internal void Flush()
    {
        lock (_disk)
        {
            HeartPoint[] batch;
            HeartEvent[] events;
            lock (_samples)
            {
                _scheduled = false;
                if (_disposed || (_count > 0 && HeartPoint.Start(_peak).AddSeconds(HeartPoint.Seconds) <= DateTime.Now))
                    Seal();
                batch = _pending.ToArray();
                events = _events.ToArray();
                if (_count > 0) Schedule();
            }

            bool saved = FlushQueue(_pending, batch, "", "Timestamp,Avg,Min,Max", p => p.Month,
                p => FormattableString.Invariant($"{p.Time:yyyy-MM-dd HH:mm:ss},{p.Avg:0.##},{p.Min},{p.Max}"));
            bool eventsSaved = FlushQueue(_events, events, "events-", HeartEvent.Header, e => e.Month, e => e.Csv);
            lock (_samples)
            {
                Warning = !saved || !eventsSaved ? "部分记录未写入，请检查目录权限、文件占用及剩余空间。" :
                    _overflow ? "目录长时间不可写，部分记录已丢失。" : null;
                if (!saved || !eventsSaved) Schedule();
            }
        }
    }

    // A locked event file must not stall the ordinary sample queue, or vice versa.
    private bool FlushQueue<T>(Queue<T> queue, T[] batch, string prefix, string header,
        Func<T, DateTime> getMonth, Func<T, string> format)
    {
        try
        {
            if (batch.Length > 0) Directory.CreateDirectory(Folder);
            for (int index = 0; index < batch.Length;)
            {
                var month = getMonth(batch[index]);
                int end = index + 1;
                while (end < batch.Length && getMonth(batch[end]) == month) end++;
                Append<T>(FilePath(month, prefix), batch.AsSpan(index, end - index), header, format);
                lock (_samples)
                    for (; index < end; index++) queue.Dequeue();
            }
            return true;
        }
        catch (Exception e) when (FileError(e)) { return false; }
    }

    private static void Append<T>(string path, ReadOnlySpan<T> points, string header, Func<T, string> format)
    {
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        long length = file.Length;
        if (length > 0) file.Position = length - 1;
        bool newline = length > 0 && file.ReadByte() != '\n';
        try
        {
            using var writer = new StreamWriter(file, new UTF8Encoding(false), 4096, leaveOpen: true);
            if (length == 0) writer.WriteLine(header);
            else if (newline) writer.WriteLine();
            foreach (var p in points) writer.WriteLine(format(p));
        }
        catch (Exception e) when (FileError(e))
        {
            // Roll back a partial batch before retrying, including a torn last row.
            file.SetLength(length);
            throw;
        }
    }

    // A consistent snapshot of disk + unsaved windows, including the current partial window.
    public HistoryReport Read(DateTime? month, int? day, CancellationToken token)
    {
        lock (_disk)
        {
            token.ThrowIfCancellationRequested();
            var months = new SortedSet<DateTime>();
            if (Directory.Exists(Folder))
                foreach (var file in Directory.EnumerateFiles(Folder, "*.csv"))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (name.StartsWith("events-", StringComparison.OrdinalIgnoreCase)) name = name[7..];
                    if (DateTime.TryParseExact(name, "yyyy-MM",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year < 9999)
                        months.Add(date);
                }
            List<HeartPoint> buffer;
            HeartEvent[] events;
            lock (_samples)
            {
                buffer = [.. _pending];
                events = _events.ToArray();
                if (_count > 0) buffer.Add(Current);
            }
            foreach (var point in buffer) months.Add(point.Month);
            foreach (var item in events) months.Add(item.Month);
            var now = DateTime.Now;
            DateTime selected = month.HasValue && months.Contains(month.Value) ? month.Value :
                months.Count > 0 ? months.Max : new(now.Year, now.Month, 1);
            months.Add(selected);
            var report = new HistoryReport(selected, day, months.Reverse().ToArray(), Warning);
            var path = FilePath(selected);
            if (File.Exists(path)) report.ReadFile(path, token);
            foreach (var point in buffer) report.Add(point);
            var eventPath = FilePath(selected, "events-");
            try
            {
                if (File.Exists(eventPath))
                    foreach (var row in File.ReadLines(eventPath))
                    {
                        token.ThrowIfCancellationRequested();
                        if (HeartEvent.TryParse(row, out var item) && item.Month == selected)
                            report.Events.Add(item);
                    }
            }
            catch (Exception e) when (FileError(e)) { report.Warning = "事件文件暂时无法读取，请稍后刷新。"; }
            foreach (var item in events)
                if (item.Month == selected) report.Events.Add(item);
            report.Finish();
            return report;
        }
    }

    public void Dispose()
    {
        lock (_samples)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
        }
        Flush();
    }
}
