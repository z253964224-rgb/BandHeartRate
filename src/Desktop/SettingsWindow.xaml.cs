using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using BandHeartRate.Bluetooth;
using BandHeartRate.History;

namespace BandHeartRate.Desktop;

public partial class SettingsWindow : Window
{
    private readonly HeartRateController _monitor;
    private readonly OverlayWindow _overlay;
    private readonly Action<Command> _command;
    private readonly Configuration _config;
    private StyleOptions StyleData => _config.Style;
    private string? _hotkeyWarning, _saveWarning;
    private bool _fontListOpen, _syncingScale;
    private readonly int[] _palette = Enumerable.Repeat(0xffffff, 16).ToArray();

    internal SettingsWindow(HeartRateController monitor, OverlayWindow overlay, ConfigStore config,
        Action<Command> command, HistoryStore history)
    {
        _monitor = monitor;
        _overlay = overlay;
        _command = command;
        _config = config.Value;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        Simulate.Checked += (_, _) => monitor.SetSimulation(true);
        Simulate.Unchecked += (_, _) => monitor.SetSimulation(false);
        BpmSlider.Value = monitor.SimulatedBpm;
        BpmSlider.ValueChanged += (_, e) => monitor.SetSimulatedBpm((int)e.NewValue);
        OpacitySlider.Value = Math.Round(config.Value.Opacity * 100);
        OpacityLabel.Text = $"{OpacitySlider.Value}%";
        OpacitySlider.ValueChanged += (_, e) =>
        {
            config.Value.Opacity = overlay.Opacity = e.NewValue / 100;
            OpacityLabel.Text = $"{e.NewValue}%";
            config.Changed();
        };
        ScaleSlider.Value = Math.Round(config.Value.Scale * 100);
        ScaleLabel.Text = $"{ScaleSlider.Value:0}%";
        ScaleSlider.ValueChanged += (_, e) =>
        {
            ScaleLabel.Text = $"{Math.Round(e.NewValue):0}%";
            if (_syncingScale) return;
            overlay.SetScale(e.NewValue / 100.0);
        };
        InitializeStyleControls();
        InitializeEventControls(config);
        ResetStats.Click += (_, _) => monitor.ResetStatistics();
        Tabs.SelectionChanged += (_, args) =>
        {
            if (args.OriginalSource != Tabs) return;
            bool showHistory = HistoryTab.IsSelected;
            LiveHeader.Visibility = TemplatePicker.Visibility = showHistory ? Visibility.Collapsed : Visibility.Visible;
            ReleaseHistory();
            if (showHistory) HistoryTab.Content = new HistoryView(history, StyleData.HighThreshold);
        };
        Closed += (_, _) =>
        {
            ReleaseHistory();
            FontSelect.DropDownOpened -= LoadFonts;
            FontSelect.ItemsSource = null;
            // Window-local handlers are collected with this view. No monitor subscriptions.
            DataContext = null;
        };
    }

    private void ReleaseHistory()
    {
        if (HistoryTab.Content is HistoryView view) view.Dispose();
        HistoryTab.Content = null;
    }

    private void InitializeEventControls(ConfigStore store)
    {
        ReminderToggle.IsChecked = _config.HighReminderEnabled;
        LinkToggle.IsChecked = _config.LinkHighThreshold;
        ChangeInput.Text = _config.RapidChangeThreshold.ToString();
        MinutesInput.Text = _config.SustainedHighMinutes.ToString();
        void SyncThreshold()
        {
            ReminderInput.IsEnabled = !_config.LinkHighThreshold;
            ReminderInput.Text = _config.ReminderThreshold.ToString();
        }
        SyncThreshold();
        ReminderToggle.Checked += ReminderChanged;
        ReminderToggle.Unchecked += ReminderChanged;
        void ReminderChanged(object sender, RoutedEventArgs e)
        {
            _config.HighReminderEnabled = ReminderToggle.IsChecked == true;
            _monitor.Detector.ResetHighStreak();
            store.Changed();
        }
        LinkToggle.Checked += LinkChanged;
        LinkToggle.Unchecked += LinkChanged;
        void LinkChanged(object sender, RoutedEventArgs e)
        {
            _config.LinkHighThreshold = LinkToggle.IsChecked == true;
            SyncThreshold();
            store.Changed();
        }
        HighInput.TextChanged += (_, _) => { if (_config.LinkHighThreshold) SyncThreshold(); };
        LowInput.TextChanged += (_, _) => { if (_config.LinkHighThreshold) SyncThreshold(); };
        Bind(ChangeInput, 1, 280, "变化阈值", () => _config.RapidChangeThreshold, n => _config.RapidChangeThreshold = n);
        Bind(MinutesInput, 1, 1440, "持续分钟数", () => _config.SustainedHighMinutes, n => _config.SustainedHighMinutes = n);
        Bind(ReminderInput, 20, 299, "持续高心率阈值", () => _config.ReminderThreshold, n => _config.SustainedHighThreshold = n);

        void Bind(TextBox input, int min, int max, string label, Func<int> read, Action<int> set)
        {
            input.LostKeyboardFocus += (_, _) => input.Text = read().ToString();
            input.TextChanged += (_, _) =>
            {
                if (input == ReminderInput && _config.LinkHighThreshold) { EventError.Text = ""; return; }
                if (!int.TryParse(input.Text, out int value) || value < min || value > max)
                {
                    EventError.Text = $"{label}须为 {min}–{max} 的整数，仍使用上次有效值。";
                    return;
                }
                EventError.Text = "";
                if (read() == value) return;
                set(value);
                store.Changed();
            };
        }
    }

    private void InitializeStyleControls()
    {
        var s = StyleData;
        var buttons = new[] { DigitsMode, IconMode, RingMode, EcgMode };
        buttons[(int)s.Template].IsChecked = true;
        for (int i = 0; i < buttons.Length; i++)
        {
            var layout = (LayoutMode)i;
            buttons[i].Checked += (_, _) =>
            {
                s.Template = layout;
                UpdatePanels();
                Apply();
            };
        }
        UpdatePanels();
        BindSwitch(UnitToggle, s.ShowUnit, v => s.ShowUnit = v);
        BindSwitch(PulseToggle, s.Pulse, v => s.Pulse = v);
        BindSwitch(StatsToggle, s.ShowStats, v => s.ShowStats = v);
        BindSwitch(StrokeToggle, s.Outline, v => s.Outline = v);
        BindSwitch(ShadowToggle, s.Shadow, v => s.Shadow = v);
        BindSwitch(ZonesToggle, s.Zones, v => s.Zones = v);
        BindSwitch(ShakeToggle, s.Shake, v => s.Shake = v);
        BindChoices(SideSelect, ["左侧", "右侧", "上方", "下方"], (int)s.IconPosition, i => s.IconPosition = (IconSide)i);
        BindChoices(WaveSelect, ["数字右侧", "数字下方"], s.WaveBelow ? 1 : 0, i => s.WaveBelow = i == 1);
        BindChoices(WeightSelect, ["100 极细", "200 纤细", "300 细体", "400 常规", "500 中等",
            "600 半粗", "700 粗体", "800 特粗", "900 黑体"], s.Weight / 100 - 1, i => s.Weight = (i + 1) * 100);
        BindRange(RestInput, MaxInput, RangeError, s.Resting, s.Maximum, 0, (a, b) => (s.Resting, s.Maximum) = (a, b));
        BindRange(LowInput, HighInput, ZoneError, s.LowThreshold, s.HighThreshold, 1,
            (a, b) => (s.LowThreshold, s.HighThreshold) = (a, b));
        BindFile(PickSymbol, ClearSymbol, SymbolName, () => s.IconPath, path => s.IconPath = path, "默认心形");
        BindFile(PickFrame, ClearFrame, FrameName, () => s.FramePath, path => s.FramePath = path, "透明背景");
        BindColor(BaseInk, s.TextColor, c => s.TextColor = c);
        BindColor(StrokeInk, s.OutlineColor, c => s.OutlineColor = c);
        BindColor(LowInk, s.LowColor, c => s.LowColor = c);
        BindColor(MidInk, s.MidColor, c => s.MidColor = c);
        BindColor(HighInk, s.HighColor, c => s.HighColor = c);

        FontSelect.ItemsSource = new[] { s.Font };
        FontSelect.SelectedIndex = 0;
        FontSelect.DropDownOpened += LoadFonts;
        FontSelect.SelectionChanged += (_, _) =>
        {
            if (!_fontListOpen && FontSelect.SelectedItem is string font && s.Font != font)
            {
                s.Font = font;
                Apply();
            }
        };
    }

    private void LoadFonts(object? sender, EventArgs e)
    {
        FontSelect.DropDownOpened -= LoadFonts;
        _fontListOpen = true;
        var font = StyleData.Font;
        var items = Fonts.SystemFontFamilies.Select(f => f.Source).Append(font)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        FontSelect.ItemsSource = items;
        FontSelect.SelectedItem = items.FirstOrDefault(f => string.Equals(f, font, StringComparison.OrdinalIgnoreCase));
        _fontListOpen = false;
    }

    private void UpdatePanels()
    {
        foreach (var (element, mode) in new (FrameworkElement, LayoutMode)[]
            { (DigitsHint, LayoutMode.Digits), (IconPanel, LayoutMode.Icon),
              (RingPanel, LayoutMode.Ring), (WavePanel, LayoutMode.Ecg) })
            element.Visibility = StyleData.Template == mode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Apply(bool reloadImages = false)
    {
        _overlay.ApplyStyle(reloadImages);
        UpdateNotice();
    }

    private void BindSwitch(CheckBox check, bool value, Action<bool> set)
    {
        check.IsChecked = value;
        check.Checked += Changed;
        check.Unchecked += Changed;
        void Changed(object sender, RoutedEventArgs e) { set(check.IsChecked == true); Apply(); }
    }

    private void BindChoices(ComboBox box, string[] choices, int selected, Action<int> set)
    {
        box.ItemsSource = choices;
        box.SelectedIndex = selected;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex < 0) return;
            set(box.SelectedIndex);
            Apply();
        };
    }

    private void BindRange(TextBox low, TextBox high, TextBlock error, int first, int last, int min,
        Action<int, int> set)
    {
        low.Text = first.ToString();
        high.Text = last.ToString();
        error.Visibility = Visibility.Collapsed;
        low.TextChanged += Changed;
        high.TextChanged += Changed;
        void Changed(object sender, TextChangedEventArgs e)
        {
            if (int.TryParse(low.Text, out int a) && int.TryParse(high.Text, out int b) &&
                a >= min && b > a && b <= 999)
            {
                error.Visibility = Visibility.Collapsed;
                set(a, b);
                Apply();
            }
            else error.Visibility = Visibility.Visible;
        }
    }

    private void BindFile(Button choose, Button clear, TextBlock caption, Func<string?> get,
        Action<string?> set, string fallback)
    {
        void Describe()
        {
            var path = get();
            caption.Text = path == null ? fallback : System.IO.Path.GetFileName(path);
            caption.ToolTip = path;
            clear.IsEnabled = path != null;
        }
        Describe();
        choose.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog
            {
                Filter = "图片文件|*.png;*.jpg;*.jpeg;*.gif", CheckFileExists = true,
                Multiselect = false, Title = choose.Content.ToString()!
            };
            if (dialog.ShowDialog(this) != true) return;
            set(dialog.FileName);
            Describe();
            Apply(true);
        };
        clear.Click += (_, _) => { set(null); Describe(); Apply(); };
    }

    private void BindColor(Button button, string hex, Action<string> set)
    {
        void Show()
        {
            var swatch = new Border { Background = HeartDisplay.BrushOf(hex), Width = 16, Height = 16,
                BorderBrush = Brushes.Gray, BorderThickness = new Thickness(.5), CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 8, 0) };
            button.Content = new StackPanel { Orientation = Orientation.Horizontal,
                Children = { swatch, new TextBlock { Text = hex, FontFamily = new FontFamily("Consolas") } } };
        }
        Show();
        button.Click += (_, _) =>
        {
            var color = HeartDisplay.BrushOf(hex).Color;
            var data = new ColorDialog
            {
                Size = Marshal.SizeOf<ColorDialog>(), Owner = new WindowInteropHelper(this).Handle,
                Result = color.R | (color.G << 8) | (color.B << 16), Flags = 3,
                Custom = Marshal.AllocHGlobal(16 * sizeof(int))
            };
            try
            {
                Marshal.Copy(_palette, 0, data.Custom, 16);
                if (!ChooseColorW(ref data)) return;
                Marshal.Copy(data.Custom, _palette, 0, 16);
                int rgb = data.Result;
                hex = $"#{rgb & 255:X2}{(rgb >> 8) & 255:X2}{(rgb >> 16) & 255:X2}";
                set(hex);
                Show();
                Apply();
            }
            finally { Marshal.FreeHGlobal(data.Custom); }
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorDialog
    {
        public int Size;
        public nint Owner, Instance;
        public int Result;
        public nint Custom;
        public int Flags;
        public nint Data, Hook, Template;
    }

    [DllImport("comdlg32.dll", ExactSpelling = true)]
    private static extern bool ChooseColorW(ref ColorDialog data);

    internal void Refresh(string? hotkeyWarning, string? saveWarning)
    {
        _hotkeyWarning = hotkeyWarning;
        _saveWarning = saveWarning;
        var stats = _monitor.Statistics;
        StatsTitle.Text = _monitor.Simulating ? "本次运行 · 模拟数据" : "本次运行 · 手环数据";
        MaxReading.Text = stats.Max?.ToString() ?? "--";
        AvgReading.Text = stats.Average?.ToString("0.0", CultureInfo.InvariantCulture) ?? "--";
        Samples.Text = $"有效读数 {stats.Count:N0} 次";
        var address = _config.LastBluetoothAddress;
        DeviceRow.Visibility = address.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (address.HasValue)
        {
            string hex = address.Value.ToString("X12", CultureInfo.InvariantCulture);
            Address.Text = string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(2 * i, 2)));
        }
        Reading.Text = _monitor.Bpm?.ToString(CultureInfo.InvariantCulture) ?? "--";
        Connection.Text = _monitor.Status;
        Simulate.IsChecked = _monitor.Simulating;
        BpmLabel.Text = $"{_monitor.SimulatedBpm} BPM";
        double scalePercent = Math.Round(_config.Scale * 100);
        _syncingScale = true;
        ScaleSlider.Value = Math.Clamp(scalePercent, ScaleSlider.Minimum, ScaleSlider.Maximum);
        ScaleLabel.Text = $"{scalePercent:0}%";
        _syncingScale = false;
        LockButton.Content = _overlay.Locked ? "解锁穿透" : "锁定穿透";
        VisibilityButton.Content = _overlay.IsVisible ? "隐藏悬浮窗" : "显示悬浮窗";
        UpdateNotice();
    }

    private void UpdateNotice()
    {
        Notice.Text = string.Join(Environment.NewLine,
            new[] { _hotkeyWarning, _saveWarning, _overlay.ImageError }.Where(s => !string.IsNullOrEmpty(s)));
        Notice.Visibility = Notice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LockClick(object sender, RoutedEventArgs e) => _command(Command.Lock);
    private void VisibilityClick(object sender, RoutedEventArgs e) => _command(Command.Visibility);
    private void ReconnectClick(object sender, RoutedEventArgs e) => _command(Command.Reconnect);
    private void ForgetClick(object sender, RoutedEventArgs e) => _monitor.Reconnect(forgetDevice: true);
}
