using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using BandHeartRate;
using BandHeartRate.Desktop;
using BandHeartRate.History;

internal static partial class Program
{
    private static async Task TestHeartEvents()
    {
        await TestEventInput();
        var start = new DateTime(2020, 12, 31, 23, 59, 00);
        var cfg = new Configuration();
        Check(cfg is { RapidChangeThreshold: 25, HighReminderEnabled: true,
            SustainedHighMinutes: 10, ReminderThreshold: 110 }, "event defaults for legacy config");
        var detector = new HeartEventDetector(cfg);
        var events = new List<HeartEvent>();
        detector.Detected += events.Add;
        void At(int seconds, int bpm) => detector.Record(start.AddSeconds(seconds), seconds * 1000L, bpm);
        void Run(int from, int through, int bpm)
        {
            for (int i = from; i <= through; i++) At(i, bpm);
        }

        Run(0, 10, 80);
        At(11, 130); At(12, 130);
        detector.Connected(0);
        Run(0, 4, 40);
        At(5, 80); At(6, 80); At(7, 0); At(8, 301);
        Check(events.Count == 0, "ignore unsubscribed, first five seconds and invalid observations");
        At(9, 105);
        Check(events.Count == 0, "one threshold sample cannot raise an event");
        At(10, 105);
        Check(events is [{ Kind: HeartEventKind.Rise, Baseline: 80, Extreme: 105, Delta: 25, Seconds: 4 }],
            "two qualifying samples at the exact threshold use the same pre-change mean");
        detector.Disconnected();
        detector.Connected(11000);
        Run(11, 15, 30);
        Run(16, 36, 100);
        At(37, 70); At(38, 60);
        Check(events.Count == 1, "reconnect does not bypass 30-second cooldown");
        Run(39, 55, 100);
        At(56, 74); At(57, 68);
        Check(events.Count == 2 && events[1] is { Kind: HeartEventKind.Drop, Baseline: 100, Extreme: 68, Delta: -32 },
            "rolling window expires old data, retains the trough and signed drop");

        detector.Connected(100000);
        Run(105, 120, 80);
        At(121, 110); At(122, 45); At(123, 80);
        At(124, 110); At(134, 115);
        Check(events.Count == 2, "opposite directions and confirmation beyond ten seconds rejected");
        detector.Connected(140000);
        At(145, 70); At(146, 70); At(147, 120);
        detector.Disconnected();
        At(148, 120);
        detector.Connected(149000);
        Run(149, 153, 170);
        Run(154, 171, 80);
        Check(events.Count == 2, "candidate and baseline never cross BLE sessions");
        cfg.RapidChangeThreshold = 40;
        At(172, 110); At(173, 110);
        Check(events.Count == 2, "custom change threshold");
        Run(174, 190, 80);
        At(191, 121); At(200, 123);
        Check(events.Count == 3 && events[^1].Seconds == 10, "ten-second boundary inclusive");

        events.Clear();
        cfg.RapidChangeThreshold = 280;
        detector.Connected(210000);
        Run(210, 214, 180);
        Run(215, 220, 82);
        Run(221, 820, 111);
        Check(events.Count == 0, "599 seconds above 110 are insufficient");
        At(821, 149);
        Check(events is [{ Kind: HeartEventKind.Sustained, Seconds: 600, Extreme: 149, Baseline: 82 }],
            "ten minutes above threshold produces one rest reminder");
        cfg.SustainedHighMinutes = 1;
        At(822, 110);
        Run(823, 1720, 120);
        Check(events.Count == 1, "15-minute cooldown blocks a second episode");
        At(1721, 120);
        Run(1722, 2800, 130);
        Check(events.Count == 2, "cooldown ends at 15 minutes, no repeat in one continuous episode");
        detector.Connected(3000000);
        Run(3000, 3064, 115);
        At(3065, 110);
        Run(3066, 3100, 121);
        Run(3120, 3150, 121);
        Check(events.Count == 2, "equal threshold, reconnect warmup and missing-data gaps break high streak");
        detector.Disconnected();
        detector.Connected(3151000);
        Run(3156, 3190, 130);
        cfg.HighReminderEnabled = false;
        Run(3191, 3320, 130);
        cfg.HighReminderEnabled = true;
        cfg.LinkHighThreshold = true;
        cfg.Style.HighThreshold = 135;
        Run(3321, 3420, 130);
        Check(events.Count == 2, "disabled reminders and linked threshold");
        Run(3421, 3481, 136);
        Check(events.Count == 3 && events[^1].Seconds == 60, "linked threshold and adjustable duration");

        string config = Path.Combine(Temp, "event-settings.json");
        using (var settings = new ConfigStore(config))
        {
            settings.Value.HistoryDirectory = Temp;
            settings.Value.RapidChangeThreshold = 37;
            settings.Value.LinkHighThreshold = true;
            settings.Value.SustainedHighMinutes = 2;
            settings.Changed();
        }
        using var loaded = new ConfigStore(config);
        Check(loaded.Value is { RapidChangeThreshold: 37, LinkHighThreshold: true, SustainedHighMinutes: 2 }
            && loaded.Value.HistoryDirectory == Temp, "event settings and custom history folder round trip");

        HeartEvent drop = new(start.AddSeconds(55), HeartEventKind.Drop, 104.25, 70, 2);
        HeartEvent rise = new(start.AddSeconds(4), HeartEventKind.Rise, 75, 112, 3);
        HeartEvent high = new(start.AddMinutes(12), HeartEventKind.Sustained, 90, 145, 600);
        string dec = Path.Combine(Temp, "events-2020-12.csv"), jan = Path.Combine(Temp, "events-2021-01.csv");
        using (var history = new HistoryStore(loaded.Value.HistoryDirectory))
        {
            history.RecordEvent(rise);
            history.RecordEvent(drop);
            history.RecordEvent(high);
            var report = history.Read(new(2020, 12, 1), null, default);
            Check(!File.Exists(dec) && report.Events.SequenceEqual(new[] { drop, rise }) && report.Total.Count == 0,
                "buffered event-only month, descending order and independent sample totals");
            using (File.Open(dec, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                history.Record(start, 88);
                history.Flush();
                Check(history.Warning != null && File.Exists(Path.Combine(Temp, "2020-12.csv")),
                    "locked events file cannot block ordinary history");
            }
        }
        Check(File.ReadAllLines(dec) is [HeartEvent.Header, _, "2020-12-31 23:59:55,骤降,104.25,70,-34.25,2"] &&
            File.ReadAllLines(jan).Length == 2, "exit retries event batch, six CSV fields and monthly rollover");
        File.AppendAllText(jan, "broken row\n2021-01-01 13:00:00,骤降,NaN,85,0,2\n");
        using var timer = new HistoryStore(Temp, TimeSpan.FromMilliseconds(100));
        long initialSize = new FileInfo(jan).Length;
        timer.RecordEvent(high with { Time = high.Time.AddMinutes(30) });
        await WaitUntil(() => new FileInfo(jan).Length > initialSize);
        var reloaded = timer.Read(new(2021, 1, 1), null, default);
        Check(File.ReadAllLines(jan).Length == 5 && reloaded.Events.Count == 2 && reloaded.Events[^1] == high && reloaded.Day == 1,
            "event-only timer flush, parse valid rows and skip malformed events");
        var window = reloaded.Window(0, start, new DateTime(2021, 1, 1, 23, 59, 58));
        Check(window.Start.Hour == 23 && window.Start.Minute == 45 && window.End.Day == 2,
            "focus window remains inside the chosen date at midnight");
    }

    private static async Task TestEventInput()
    {
        var source = new FakeSource();
        using var config = new ConfigStore(Path.Combine(Temp, "sensor-test.json"));
        long clock = 0;
        using var monitor = new BandHeartRate.Bluetooth.HeartRateController(source, config, () => clock);
        var events = new List<HeartEvent>();
        monitor.Detector.Detected += events.Add;
        monitor.Reconnect();
        void Emit(int seconds, ushort bpm)
        {
            clock = seconds * 1000L;
            source.Notify!(bpm);
        }
        Emit(0, 100); Emit(1, 100); Emit(2, 150); Emit(3, 150);
        Emit(5, 80); Emit(6, 80);
        source.NoContact!(170); source.NoContact!(170);
        Emit(7, 0); Emit(8, 65535); Emit(9, 125);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(events.Count == 0, "BLE callback excludes warmup, invalid and contact-lost packets from events");
        var stale = source.Notify!;
        monitor.SetSimulation(true);
        monitor.SetSimulatedBpm(160); monitor.SetSimulatedBpm(165);
        stale(135);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(events.Count == 0, "simulation and stale packets never confirm a live event");
        monitor.SetSimulation(false);
        await WaitUntil(() => source.Subscriptions == 2);
        Emit(10, 160); Emit(11, 160); Emit(12, 80); Emit(13, 80);
        Emit(14, 75); Emit(15, 75); Emit(16, 100); Emit(17, 100);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(events is [{ Kind: HeartEventKind.Rise, Baseline: 75, Extreme: 100 }],
            "reconnected sensor starts a new clean baseline at five seconds");
    }

    private static void TestReminderControls(SettingsWindow view, Configuration cfg, bool render)
    {
        ((TabControl)view.FindName("Tabs")).SelectedIndex = 3;
        var reminder = (CheckBox)view.FindName("ReminderToggle");
        var link = (CheckBox)view.FindName("LinkToggle");
        var input = (TextBox)view.FindName("ReminderInput");
        var change = (TextBox)view.FindName("ChangeInput");
        var duration = (TextBox)view.FindName("MinutesInput");
        view.UpdateLayout();
        if (render) SavePreview((FrameworkElement)view.Content, "event-settings.png", 1.5);
        reminder.IsChecked = false;
        Check(!cfg.HighReminderEnabled && !duration.IsEnabled, "disable reminder in settings");
        reminder.IsChecked = true;
        input.Text = "114";
        duration.Text = "2";
        change.Text = "27";
        change.Text = "0";
        Check(cfg.RapidChangeThreshold == 27 && cfg.SustainedHighMinutes == 2 && cfg.ReminderThreshold == 114,
            "threshold controls preserve last valid values");
        link.IsChecked = true;
        ((TextBox)view.FindName("HighInput")).Text = "132";
        Check(!input.IsEnabled && input.Text == "132" && cfg.ReminderThreshold == 132, "linked high threshold updates live");
        link.IsChecked = false;
        Check(input.Text == "114" && cfg.ReminderThreshold == 114, "unlink restores independent reminder threshold");
    }

    private static async Task TestEventNavigation(SettingsWindow settings, HistoryView view, bool render)
    {
        var panel = (Expander)view.FindName("EventPanel");
        panel.IsExpanded = true;
        var list = (ListBox)view.FindName("EventList");
        var filter = (ComboBox)view.FindName("EventFilter");
        settings.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (render) SavePreview((FrameworkElement)settings.Content, "event-list.png", 1.5);
        Check(list.Items.Count == 3 && list.Items[0] is HeartEvent { Kind: HeartEventKind.Rise },
            "month event list newest first");
        filter.SelectedIndex = 2;
        settings.UpdateLayout();
        Check(list.Items.Count == 1 && list.Items[0] is HeartEvent { Kind: HeartEventKind.Drop }, "event type filter");
        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent });
        await WaitUntil(() => ((ComboBox)view.FindName("DayBox")).SelectedItem is 1 && !panel.IsExpanded);
        settings.UpdateLayout();
        Check(((RadioButton)view.FindName("Daily")).IsChecked == true &&
            ((ComboBox)view.FindName("RangeBox")).SelectedIndex == 3 &&
            ((TextBlock)view.FindName("Readout")).Text.Contains("00:00:03"), "double-click focuses exact event on another day");
        if (render) SavePreview((FrameworkElement)settings.Content, "event-focus.png", 1.5);
    }
}
