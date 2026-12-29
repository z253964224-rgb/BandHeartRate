namespace BandHeartRate;

internal enum LayoutMode { Digits, Icon, Ring, Ecg }
internal enum IconSide { Left, Right, Top, Bottom }

internal sealed class StyleOptions
{
    public LayoutMode Template { get; set; } = LayoutMode.Icon;
    public bool ShowUnit { get; set; } = true;
    public IconSide IconPosition { get; set; }
    public string? IconPath { get; set; }
    public string? FramePath { get; set; }
    public int Resting { get; set; } = 50;
    public int Maximum { get; set; } = 180;
    public bool WaveBelow { get; set; } = true;
    public bool Pulse { get; set; }
    public bool ShowStats { get; set; }
    public string Font { get; set; } = "Segoe UI";
    public int Weight { get; set; } = 700;
    public string TextColor { get; set; } = "#FFFFFF";
    public bool Outline { get; set; } = true;
    public string OutlineColor { get; set; } = "#121723";
    public bool Shadow { get; set; }
    public bool Zones { get; set; }
    public int LowThreshold { get; set; } = 90;
    public int HighThreshold { get; set; } = 120;
    public string LowColor { get; set; } = "#FFFFFF";
    public string MidColor { get; set; } = "#FFA434";
    public string HighColor { get; set; } = "#FF365F";
    public bool Shake { get; set; }

    public void Normalize()
    {
        if (!Enum.IsDefined(Template)) Template = LayoutMode.Icon;
        if (!Enum.IsDefined(IconPosition)) IconPosition = IconSide.Left;
        if (string.IsNullOrWhiteSpace(IconPath)) IconPath = null;
        if (string.IsNullOrWhiteSpace(FramePath)) FramePath = null;
        if (string.IsNullOrWhiteSpace(Font) || Font.Length > 160 || Font.Contains('/') || Font.Contains('\\'))
            Font = "Segoe UI";
        Weight = Math.Clamp((int)Math.Round(Math.Clamp(Weight, 100, 900) / 100.0) * 100, 100, 900);
        Resting = Math.Clamp(Resting, 0, 998);
        Maximum = Math.Clamp(Maximum, Resting + 1, 999);
        LowThreshold = Math.Clamp(LowThreshold, 1, 998);
        HighThreshold = Math.Clamp(HighThreshold, LowThreshold + 1, 999);
        TextColor = SafeColor(TextColor, "#FFFFFF");
        OutlineColor = SafeColor(OutlineColor, "#121723");
        LowColor = SafeColor(LowColor, "#FFFFFF");
        MidColor = SafeColor(MidColor, "#FFA434");
        HighColor = SafeColor(HighColor, "#FF365F");
    }

    private static string SafeColor(string? value, string fallback) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit) ? value : fallback;

    public string Ink(int? bpm) => !Zones || !bpm.HasValue ? TextColor :
        bpm < LowThreshold ? LowColor : bpm > HighThreshold ? HighColor : MidColor;

    public double Progress(int? bpm) => Math.Clamp(((bpm ?? Resting) - Resting) / (double)(Maximum - Resting), 0, 1);

    public (int Width, int Body) Size => Template switch
    {
        LayoutMode.Digits => (ShowUnit ? 184 : 140, 80),
        LayoutMode.Icon when IconPosition is IconSide.Top or IconSide.Bottom => (ShowUnit ? 166 : 136, 136),
        LayoutMode.Icon => (ShowUnit ? 216 : 180, 72),
        LayoutMode.Ring => (140, 140),
        _ => WaveBelow ? (178, 110) : (284, 72)
    };
}
