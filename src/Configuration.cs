using System.IO;
using System.Security;
using System.Text.Json;
using System.Windows.Threading;

namespace BandHeartRate;

internal sealed class Configuration
{
    public const double MinScale = 0.50;
    public const double MaxScale = 3.00;
    // Physical desktop pixels. Negative coordinates are valid on secondary displays.
    public int? X { get; set; }
    public int? Y { get; set; }
    public double Scale { get; set; } = 1;
    public double Opacity { get; set; } = 1;
    public ulong? LastBluetoothAddress { get; set; }
    public bool RandomAddress { get; set; }
    public StyleOptions Style { get; set; } = new();
    public string? HistoryDirectory { get; set; }
    public int RapidChangeThreshold { get; set; } = 25;
    public bool HighReminderEnabled { get; set; } = true;
    public bool LinkHighThreshold { get; set; }
    public int SustainedHighThreshold { get; set; } = 110;
    public int SustainedHighMinutes { get; set; } = 10;
    [System.Text.Json.Serialization.JsonIgnore]
    public int ReminderThreshold => LinkHighThreshold ? Style.HighThreshold : SustainedHighThreshold;

    internal void Normalize()
    {
        if (!X.HasValue || !Y.HasValue) X = Y = null;
        Scale = Math.Clamp(Scale, MinScale, MaxScale);
        Opacity = Math.Clamp(Opacity, 0.10, 1.0);
        (Style ??= new()).Normalize();
        RapidChangeThreshold = Math.Clamp(RapidChangeThreshold, 1, 280);
        SustainedHighThreshold = Math.Clamp(SustainedHighThreshold, 20, 299);
        SustainedHighMinutes = Math.Clamp(SustainedHighMinutes, 1, 1440);
        if (LastBluetoothAddress is null or 0 or > 0xFFFFFFFFFFFFUL)
        {
            LastBluetoothAddress = null;
            RandomAddress = false;
        }
    }
}

internal sealed class ConfigStore : IDisposable
{
    private readonly string _path;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private bool _disposed;
    public Configuration Value { get; }
    public string? Warning { get; private set; }
    public event Action? WarningChanged;

    public ConfigStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppContext.BaseDirectory, "config.json");
        try
        {
            if (File.Exists(_path))
                Value = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(_path)) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or NotSupportedException or SecurityException)
        {
            Warning = "无法读取 config.json，已使用默认值。";
        }
        Value ??= new();
        Value.Normalize();
        _saveTimer.Tick += OnSaveTick;
    }

    private void OnSaveTick(object? sender, EventArgs e) => Flush();

    public void Changed()
    {
        if (_disposed) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Flush()
    {
        _saveTimer.Stop();
        string? previous = Warning;
        string temp = _path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(Value, Options));
            File.Move(temp, _path, overwrite: true);
            Warning = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or NotSupportedException or SecurityException)
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception) { }
            Warning = "设置未保存，请检查程序目录是否可写。";
        }
        if (!_disposed && Warning != previous) WarningChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _saveTimer.Tick -= OnSaveTick;
        if (_saveTimer.IsEnabled) Flush();
    }
}
