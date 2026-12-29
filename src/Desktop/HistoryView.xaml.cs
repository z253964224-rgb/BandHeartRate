using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BandHeartRate.History;

namespace BandHeartRate.Desktop;

internal partial class HistoryView : UserControl, IDisposable
{
    private readonly HistoryStore _store;
    private readonly int _threshold;
    private CancellationTokenSource? _loading;
    private HistoryReport? _report;
    private HeartEvent? _focus;
    private bool _updating, _disposed;
    private string _hint = "";
    private bool IsMonth => Monthly.IsChecked == true;

    internal HistoryView(HistoryStore store, int threshold)
    {
        _store = store;
        _threshold = threshold;
        InitializeComponent();
        Chart.Hover += ShowReading;
        Loaded += (_, _) => { if (_report == null && _loading == null) Reload(); };
        Daily.Checked += (_, _) => Present();
        Monthly.Checked += (_, _) => Present();
        EventFilter.SelectionChanged += (_, _) => FilterEvents();
        RangeBox.SelectionChanged += (_, _) =>
        {
            if (RangeBox.SelectedItem != FocusRange)
            {
                _focus = null;
                FocusRange.Visibility = Visibility.Collapsed;
            }
            if (!_updating) Draw();
        };
        YearBox.SelectionChanged += (_, _) =>
        {
            if (_updating || YearBox.SelectedItem is not int year || _report == null) return;
            var choices = _report.Months.Where(m => m.Year == year).ToArray();
            Reload(choices.FirstOrDefault(m => m.Month == _report.Month.Month, choices[0]));
        };
        MonthBox.SelectionChanged += (_, _) =>
        {
            if (!_updating && YearBox.SelectedItem is int year && MonthBox.SelectedItem is int month)
                Reload(new DateTime(year, month, 1));
        };
        DayBox.SelectionChanged += (_, _) =>
        {
            if (!_updating && DayBox.SelectedItem is int day) Reload(_report?.Month, day);
        };
        RefreshButton.Click += (_, _) => Reload(_report?.Day > 0 ? _report.Month : null,
            _report?.Day > 0 ? _report.Day : null, true, IsMonth ? null : _focus);
        OpenFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_store.Folder);
                Process.Start(new ProcessStartInfo(_store.Folder) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception e) when (HistoryStore.FileError(e) || e is Win32Exception or InvalidOperationException)
            {
                Notice.Text = "无法打开目录，请检查权限。" + _store.Folder;
            }
        };
    }

    private void FilterEvents()
    {
        if (_report == null) return;
        var all = _report.Events;
        EventCount.Text = $"当月 {all.Count} 条";
        var shown = EventFilter.SelectedIndex switch
        {
            1 => all.Where(e => e.Kind == HeartEventKind.Rise).ToList(),
            2 => all.Where(e => e.Kind == HeartEventKind.Drop).ToList(),
            3 => all.Where(e => e.Kind == HeartEventKind.Sustained).ToList(),
            _ => all
        };
        EventList.ItemsSource = shown;
        EventHint.Text = shown.Count == 0 ? "当月暂无匹配事件" : $"{shown.Count} 条 · 双击定位 · 均值 → 极值 (BPM)";
        if (shown.Count > 0 && EventPanel.IsExpanded) EventList.ScrollIntoView(shown[0]);
    }

    private void EventDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_loading != null || sender is not ListBoxItem { Content: HeartEvent item }) return;
        e.Handled = true;
        Reload(item.Month, item.Time.Day, focus: item);
    }

    private async void Reload(DateTime? month = null, int? day = null, bool flush = false, HeartEvent? focus = null)
    {
        if (_disposed) return;
        _loading?.Cancel();
        using var request = new CancellationTokenSource();
        _loading = request;
        var token = request.Token;
        Status.Text = "正在读取…";
        YearBox.IsEnabled = MonthBox.IsEnabled = DayBox.IsEnabled = RefreshButton.IsEnabled = false;
        try
        {
            var report = await Task.Run(() =>
            {
                if (flush) _store.Flush();
                var data = _store.Read(month, day, token);
                if (day != null && data.Points.Count == 0 && !data.Events.Any(e => e.Time.Day == day))
                    data = _store.Read(data.Month, null, token);
                return data;
            }, token);
            if (token.IsCancellationRequested) return;
            _report = report;
            _updating = true;
            YearBox.ItemsSource = report.Months.Select(x => x.Year).Distinct().ToArray();
            YearBox.SelectedItem = report.Month.Year;
            MonthBox.ItemsSource = report.Months.Where(x => x.Year == report.Month.Year).Select(x => x.Month).ToArray();
            MonthBox.SelectedItem = report.Month.Month;
            DayBox.ItemsSource = report.DailyPoints().Select(p => p.Time.Day)
                .Union(report.Events.Select(e => e.Time.Day)).Order().ToArray();
            DayBox.SelectedItem = report.Day;
            FilterEvents();
            _focus = focus is HeartEvent f && f.Month == report.Month && f.Time.Day == report.Day ? f : null;
            if (_focus.HasValue)
            {
                Daily.IsChecked = true;
                FocusRange.Visibility = Visibility.Visible;
                RangeBox.SelectedItem = FocusRange;
                EventPanel.IsExpanded = false;
                PageScroll.ScrollToTop();
            }
            else if (RangeBox.SelectedItem == FocusRange) RangeBox.SelectedIndex = 0;
            _updating = false;
            Present();
            Status.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (HistoryStore.FileError(e))
        {
            if (token.IsCancellationRequested) return;
            Status.Text = "读取失败";
            Notice.Text = "无法读取历史，请检查文件占用及权限后刷新。";
        }
        finally
        {
            if (_loading == request)
            {
                _loading = null;
                YearBox.IsEnabled = MonthBox.IsEnabled = RefreshButton.IsEnabled = true;
                DayBox.IsEnabled = DayBox.HasItems;
            }
        }
    }

    private void Present()
    {
        if (_updating) return;
        bool month = IsMonth;
        DayBox.Visibility = RangeBox.Visibility = PeaksPanel.Visibility = month ? Visibility.Collapsed : Visibility.Visible;
        Chart.Height = month ? 294 : 182;
        if (_report is not { } report) return;
        var sum = month ? report.Total : report.Days[report.Day];
        string prefix = month ? "本月" : "当天";
        AverageLabel.Text = prefix + "平均";
        HighestLabel.Text = prefix + "最高";
        LowestLabel.Text = prefix + "最低";
        DurationLabel.Text = month ? "有效天数" : "有效时长";
        Average.Text = sum.Count == 0 ? "--" : sum.Avg.ToString("0.0");
        Highest.Text = sum.Count == 0 ? "--" : sum.Max.ToString();
        Lowest.Text = sum.Count == 0 ? "--" : sum.Min.ToString();
        Duration.Text = month ? $"{report.Days.Count(d => d.Count > 0)} 天" : Elapsed(sum.Count * HeartPoint.Seconds);
        if (!month)
        {
            var (peaks, high) = report.Highlights(_threshold);
            HighDuration.Text = $"> {_threshold} BPM  约 {Elapsed(high)}";
            PeakList.ItemsSource = peaks;
        }
        Notice.Text = report.Warning ?? (sum.Count == 0 ? "暂无心率曲线。连接手环后自动记录，模拟心率不会写入。" :
            month ? "横轴为日期。空白日不计入统计，月平均按有效窗口计算。" :
            "当日统计不随图表范围变化。历史日期的最近时段截至当天最后一条记录。");
        Draw();
    }

    private static string Elapsed(int seconds) => $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";

    private void Draw()
    {
        if (_report is not { } report) return;
        Guide.Height = Chart.Height - 32;
        _hint = IsMonth ? "悬停查看每天的平均、最低和最高心率" : "悬停查看峰值时刻及该 5 秒内的心率";
        if (IsMonth)
            Chart.SetData(report.DailyPoints(), report.Month, report.Month.AddMonths(1), true);
        else
        {
            if (_focus is HeartEvent item)
                _hint = $"{item.Time:HH:mm:ss}  {item.Label}   {item.Description} BPM   {item.DurationText}";
            var (start, end) = report.Window(RangeBox.SelectedIndex switch { 1 => 60, 2 => 15, _ => 0 },
                DateTime.Now, _focus?.Time);
            Chart.SetData(report.Points, start, end, false, _focus?.Time);
        }
    }

    private void ShowReading(HeartPoint? sample, Point point)
    {
        Guide.Visibility = sample.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (sample is not HeartPoint p) { Readout.Text = _hint; return; }
        Canvas.SetLeft(Guide, point.X);
        var time = p.Time.ToString(IsMonth ? "MM-dd" : "HH:mm:ss");
        Readout.Text = $"{time}    Avg {p.Avg:0.##}    Min {p.Min}    Max {p.Max}  BPM";
    }

    public void Dispose()
    {
        _disposed = true;
        _loading?.Cancel();
        _loading = null;
        _report = null;
        EventList.ItemsSource = null;
        PeakList.ItemsSource = null;
        Chart.Hover -= ShowReading;
        Chart.SetData([], default, default, false);
    }
}
