using System.Globalization;

namespace BandHeartRate.History;

internal enum HeartEventKind { Rise, Drop, Sustained }

internal readonly record struct HeartEvent(DateTime Time, HeartEventKind Kind, double Baseline, int Extreme, int Seconds)
{
    public const string Header = "时间,事件类型,变化前均值,峰值/谷值,变化幅度,持续秒数";
    public DateTime Month => new(Time.Year, Time.Month, 1);
    public string Label => Kind switch
    {
        HeartEventKind.Rise => "骤升",
        HeartEventKind.Drop => "骤降",
        _ => "持续偏高"
    };
    public double Delta => Extreme - Baseline;
    public string Description => $"{Baseline:0.#} → {Extreme} ({Delta:+0.#;-0.#;0})";
    public string DurationText => Seconds < 60 ? $"{Seconds} 秒" : $"{Seconds / 60}分{Seconds % 60:00}秒";
    public string Csv => FormattableString.Invariant(
        $"{Time:yyyy-MM-dd HH:mm:ss},{Label},{Baseline:0.##},{Extreme},{Delta:0.##},{Seconds}");

    public static bool TryParse(string row, out HeartEvent item)
    {
        item = default;
        var fields = row.Split(',');
        var culture = CultureInfo.InvariantCulture;
        if (fields.Length != 6 ||
            !DateTime.TryParseExact(fields[0], "yyyy-MM-dd HH:mm:ss", culture, DateTimeStyles.None, out var time) ||
            !double.TryParse(fields[2], NumberStyles.Float, culture, out double mean) ||
            !double.IsFinite(mean) || mean is < 20 or > 300 ||
            !int.TryParse(fields[3], NumberStyles.None, culture, out int extreme) || !HeartPoint.Valid(extreme) ||
            !double.TryParse(fields[4], NumberStyles.Float, culture, out double delta) || !double.IsFinite(delta) ||
            Math.Abs(delta - (extreme - mean)) > .011 ||
            !int.TryParse(fields[5], NumberStyles.None, culture, out int seconds)) return false;
        HeartEventKind? kind = fields[1] switch
        {
            "骤升" => HeartEventKind.Rise,
            "骤降" => HeartEventKind.Drop,
            "持续偏高" => HeartEventKind.Sustained,
            _ => null
        };
        if (!kind.HasValue) return false;
        item = new(time, kind.Value, mean, extreme, seconds);
        return true;
    }
}
