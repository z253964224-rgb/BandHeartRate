using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BandHeartRate.Desktop;
using BandHeartRate.History;

internal static partial class Program
{
    private static async Task TestHistory(bool bench)
    {
        var last = new DateTime(2024, 12, 31, 23, 59, 55);
        var next = last.AddSeconds(5);
        var dec = Path.Combine(Temp, "2024-12.csv");
        var jan = Path.Combine(Temp, "2025-01.csv");
        using (var store = new HistoryStore(Temp))
        {
            foreach (int bad in new[] { 0, -1, 1, 301, 65535 }) store.Record(last, bad);
            Check(!store.Read(null, null, default).Months.Contains(new DateTime(2024, 12, 1)) && !File.Exists(dec),
                "invalid rates do not reach history");
            store.Record(last, 60);
            store.Record(last.AddSeconds(3), 180);
            store.Record(last.AddSeconds(4), 90);
            store.Record(next, 110);
            var buffered = store.Read(new(2024, 12, 1), null, default);
            Check(!File.Exists(dec) && !File.Exists(jan) && buffered.Total is { Count: 1, Max: 180, Min: 60, Avg: 110 },
                "five-second buffered average and extrema before flushing");
            store.Flush();
            Check(File.ReadAllLines(dec).SequenceEqual(new[] { "Timestamp,Avg,Min,Max", "2024-12-31 23:59:58,110,60,180" }),
                "four invariant CSV fields preserve actual peak second across year boundary");
            store.Record(next.AddSeconds(5), 91);
            store.Record(next.AddSeconds(7), 110);
            store.Record(next.AddSeconds(8), 93);
            store.Record(next.AddDays(2), 180);
        }
        Check(File.ReadAllLines(jan) is [_, _, "2025-01-01 00:00:07,98,91,110", "2025-01-03 00:00:00,180,180,180"],
            "dispose flushes partial bucket and appends without a second header");
        File.AppendAllText(jan, "bad line\n2025-01-02 11:00:00,NaN,70,80\n2025-01-02 12:00:00,100,150,90\n" +
            "2025-01-02 28:00:00,100,90,110\n2025-01-02 11:0x:01,100,90,110\n2025-01-32 11:23:56,100,90,110\n" +
            new string('x', 5000) + "\n2025-01-03 00:00:10,80,60,100");
        using (var store = new HistoryStore(Temp))
        {
            var report = store.Read(new(2025, 1, 1), null, default);
            Check(report.Day == 3 && report.Total is { Count: 4, Avg: 117, Min: 60, Max: 180 } &&
                report.DailyPoints().Length == 2 && report.Days[1].Avg == 104, "weighted month and daily summaries, skip broken rows");
            Check(report.Points.Count == 2 && report.Highlights(110).HighSeconds == 5, "gaps do not count as time");
            var first = store.Read(new(2025, 1, 1), 1, default);
            Check(first.Highlights(110).HighSeconds == 0 && first.Highlights(109).HighSeconds == 10,
                "strict threshold reapplied to recorded maxima");
            var sample = new DateTime(2025, 1, 1, 21, 0, 0);
            for (int i = 0; i < 8; i++) store.Record(sample.AddSeconds(i * 5), 150 + i);
            var full = store.Read(new(2025, 1, 1), 1, default);
            Check(full.Highlights(110).Peaks.Select(p => p.Max).SequenceEqual(new[] { 157, 156, 155, 154, 153 }),
                "top five sorted windows");
            var recent = full.Window(15, next.AddMonths(1));
            Check(recent.End == sample.AddSeconds(40) && recent.Start == recent.End.AddMinutes(-15) &&
                full.Window(60, sample).Start == sample.AddHours(-1) &&
                full.Window(0, sample).End == next.AddDays(1), "historical and current time windows");
        }
        var path = Path.Combine(Temp, "2023-01.csv");
        var t = new DateTime(2023, 1, 1);
        using (var store = new HistoryStore(Temp, TimeSpan.FromMilliseconds(100)))
        {
            using (File.Open(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                store.Record(t, 123);
                store.Flush();
                Check(store.Warning != null, "busy file is nonfatal");
            }
            await WaitUntil(() => store.Warning == null && new FileInfo(path).Length > 0);
            Check(File.ReadAllLines(path).Length == 2, "timer retries buffered rows once after file unlock");
        }

        var start = new DateTime(2022, 1, 1);
        using var large = new HistoryStore(Temp);
        var sw = Stopwatch.StartNew();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 86400; i++)
            large.Record(start.AddSeconds(i), i == 3053 ? 199 : i == 3058 ? 43 : 89);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        sw.Stop();
        if (bench) Console.WriteLine($"BENCH History 86400 samples: {sw.Elapsed.TotalMilliseconds:F2} ms, {allocated} bytes allocated");
        large.Flush();
        var data = large.Read(start, null, default);
        var reduced = HistoryChart.Reduce(data.Points, start, start.AddDays(1), 365, out var min);
        Check(reduced.Count <= 365 && data.Points.Count == 17280 && reduced.MaxBy(p => p.Max).Time == start.AddSeconds(3053)
            && min?.Min == 43, "one-second spike and trough retained from a full day at 365 pixels");
        if (bench)
        {
            string file = Path.Combine(Temp, "2022-01.csv");
            Console.WriteLine($"BENCH Full day CSV: {new FileInfo(file).Length} bytes");
            string content = File.ReadAllText(file);
            using (var writer = File.AppendText(file))
                for (int i = 2; i <= 31; i++) writer.Write(content.Replace("2022-01-01", $"2022-01-{i:00}"));
            before = GC.GetAllocatedBytesForCurrentThread();
            sw.Restart();
            var all = large.Read(start, null, default);
            sw.Stop();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(all.Total.Count == 535680 && all.Points.Count == 17280, "full month streams with only selected day in memory");
            Console.WriteLine($"BENCH Month 535680 rows: {sw.Elapsed.TotalMilliseconds:F2} ms, {allocated} bytes allocated");
        }
    }

    private static async Task TestHistoryView(SettingsWindow settings, HistoryStore history, bool render)
    {
        var tab = (TabItem)settings.FindName("HistoryTab");
        Check(tab.Content == null, "history is lazy");
        var date = new DateTime(2026, 2, 1);
        history.Record(date.AddMonths(-2), 84);
        history.Record(date.AddMonths(-1), 89);
        for (int d = 0; d < 24; d++)
        {
            if (d == 6) continue;
            history.Record(date.AddDays(d), 70 + d % 9);
            history.Record(date.AddDays(d).AddSeconds(1), 104 + d % 6 * 6);
        }
        var day = date.AddDays(23);
        history.RecordEvent(new(day.AddHours(13), HeartEventKind.Sustained, 86, 118, 600));
        history.RecordEvent(new(date.AddSeconds(3), HeartEventKind.Drop, 99, 71, 2));
        history.RecordEvent(new(day.AddHours(20), HeartEventKind.Rise, 90, 122, 3));
        for (int i = 1; i < 17280; i++)
        {
            if (i is > 3500 and < 4500) continue;
            var time = day.AddSeconds(i * 5);
            int value = 81 + (int)(9 * Math.Sin(i / 260.0) + 4 * Math.Cos(i / 43.0));
            history.Record(time, value);
            history.Record(time.AddSeconds(3), i % 2700 == 2300 ? 140 + i / 700 : value + i % 8);
            if (i % 120 == 0) history.Flush();
        }
        tab.IsSelected = true;
        var view = (HistoryView)tab.Content!;
        var dayBox = (ComboBox)view.FindName("DayBox");
        await WaitUntil(() => dayBox.SelectedItem is 24);
        settings.UpdateLayout();
        var label = (TextBlock)view.FindName("Highest");
        Check(label.Text == "162" && dayBox.Items.Count == 23 &&
            ((ItemsControl)view.FindName("PeakList")).Items.Count == 5, "history tab loads recorded dates and top five");
        if (render) SavePreview((FrameworkElement)settings.Content, "history-day.png", 1.5);
        CheckReadout(view);
        var range = (ComboBox)view.FindName("RangeBox");
        range.SelectedIndex = 2;
        settings.UpdateLayout();
        Check(label.Text == "162", "zooming leaves daily cards intact");
        if (render) SavePreview((FrameworkElement)settings.Content, "history-15min.png", 1.5);
        ((RadioButton)view.FindName("Monthly")).IsChecked = true;
        settings.UpdateLayout();
        Check(((TextBlock)view.FindName("Duration")).Text == "23 天" && !range.IsVisible, "monthly chart and recorded day count");
        if (render) SavePreview((FrameworkElement)settings.Content, "history-month.png", 1.5);
        ((ComboBox)view.FindName("YearBox")).SelectedItem = 2025;
        await WaitUntil(() => label.Text == "84");
        ((ComboBox)view.FindName("YearBox")).SelectedItem = 2026;
        await WaitUntil(() => label.Text == "162");
        ((ComboBox)view.FindName("MonthBox")).SelectedItem = 1;
        await WaitUntil(() => label.Text == "89");
        ((ComboBox)view.FindName("MonthBox")).SelectedItem = 2;
        await WaitUntil(() => label.Text == "162");
        Check(dayBox.SelectedItem is 24, "change history year and month, selecting most recent valid day");
        await TestEventNavigation(settings, view, render);
        ((RadioButton)view.FindName("Daily")).IsChecked = true;
        dayBox.SelectedItem = 1;
        await WaitUntil(() => dayBox.IsEnabled && label.Text == "104");
        history.Record(date.AddHours(5), 171);
        ((Button)view.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => label.Text == "171");
        var weak = new WeakReference(view.FindName("Chart"));
        ((TabControl)settings.FindName("Tabs")).SelectedIndex = 0;
        Check(tab.Content == null, "leaving history releases content and cancels work");
        view = null!;
        label = null!;
        dayBox = range = null!;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(!weak.IsAlive, "chart collected while settings and monitor stay alive");
        tab.IsSelected = true;
    }

    private static void CheckReadout(HistoryView view)
    {
        var chart = (HistoryChart)view.FindName("Chart");
        chart.UpdateCursor(new Point(30 + (chart.ActualWidth - 45) * 79003 / 86400, 20));
        var text = ((TextBlock)view.FindName("Readout")).Text;
        Check(text.Contains("21:56:43") && text.Contains("Avg ") && text.Contains("Min ") && text.Contains("Max 162"),
            "hover retrieves the exact second and values of the retained peak");
    }
}
