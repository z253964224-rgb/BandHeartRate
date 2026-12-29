namespace BandHeartRate.History;

// Dispatcher-owned. Only wall-clock labels go to CSV. All windows use monotonic milliseconds.
internal sealed class HeartEventDetector(Configuration options)
{
    private readonly Queue<(long At, int Bpm)> _recent = new();
    private long _sum, _last, _rapidReady, _highReady;
    private long? _ready;
    private Change? _candidate;
    private long? _highStart;
    private double _highBaseline;
    private int _highPeak, _threshold, _minutes;
    private bool _reported;
    public event Action<HeartEvent>? Detected;

    private readonly record struct Change(long Before, double Mean, int First, int Direction, int Threshold);

    public void Connected(long now)
    {
        Disconnected();
        _ready = now + 5000;
    }

    public void ResetHighStreak() => _highStart = null;

    public void Disconnected()
    {
        _ready = null;
        _recent.Clear();
        _sum = _last = 0;
        _candidate = null;
        _highStart = null;
        // Preserve both cooldowns across connection changes and simulation toggles.
    }

    public void Record(DateTime time, long now, int bpm)
    {
        if (_ready is not long ready || now < ready || now < _last || !HeartPoint.Valid(bpm)) return;
        while (_recent.TryPeek(out var p) && now - p.At > 15_000)
            _sum -= _recent.Dequeue().Bpm;
        double mean = _recent.Count == 0 ? bpm : (double)_sum / _recent.Count;
        CheckChange(time, now, bpm, mean);
        CheckHigh(time, now, bpm, mean);
        _recent.Enqueue((now, bpm));
        _sum += bpm;
        _last = now;
    }

    private void CheckChange(DateTime time, long now, int bpm, double mean)
    {
        int limit = options.RapidChangeThreshold;
        var pending = _candidate;
        _candidate = null;
        if (now < _rapidReady) return;

        // Freeze the pre-change mean for the second observation. Otherwise a first
        // sample exactly on the limit would move the baseline and mask confirmation.
        if (pending is Change c && c.Threshold == limit && now - c.Before <= 10_000 &&
            (bpm - c.Mean) * c.Direction >= limit)
        {
            bool rise = c.Direction > 0;
            int extreme = rise ? Math.Max(c.First, bpm) : Math.Min(c.First, bpm);
            _rapidReady = now + 30_000;
            Detected?.Invoke(new(time, rise ? HeartEventKind.Rise : HeartEventKind.Drop,
                c.Mean, extreme, (int)((now - c.Before) / 1000)));
            return;
        }

        if (_recent.Count >= 2 && now - _last <= 10_000 && Math.Abs(bpm - mean) >= limit)
            _candidate = new(_last, mean, bpm, Math.Sign(bpm - mean), limit);
    }

    private void CheckHigh(DateTime time, long now, int bpm, double mean)
    {
        int limit = options.ReminderThreshold;
        int minutes = options.SustainedHighMinutes;
        if (!options.HighReminderEnabled || bpm <= limit)
        {
            _highStart = null;
            return;
        }
        if (_highStart == null || now - _last > 5000 || _threshold != limit || _minutes != minutes)
        {
            _threshold = limit;
            _minutes = minutes;
            _highStart = now;
            _highPeak = bpm;
            _highBaseline = mean;
            _reported = false;
            return;
        }

        _highPeak = Math.Max(_highPeak, bpm);
        long elapsed = now - _highStart.Value;
        if (_reported || now < _highReady || elapsed < minutes * 60_000L) return;
        _reported = true;
        _highReady = now + 15 * 60_000L;
        Detected?.Invoke(new(time, HeartEventKind.Sustained, _highBaseline, _highPeak, (int)(elapsed / 1000)));
    }
}
