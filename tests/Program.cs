using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BandHeartRate;
using BandHeartRate.Bluetooth;
using BandHeartRate.Desktop;
using BandHeartRate.History;

internal static partial class Program
{
    private static int _count;
    private static readonly string Temp = Path.Combine(AppContext.BaseDirectory, "test-" + Guid.NewGuid().ToString("N"));
    private static void Check(bool test, string description)
    {
        if (!test) throw new Exception("FAILED: " + description);
        Console.WriteLine("OK " + description);
        _count++;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            await Dispatcher.Yield();
            try
            {
                Directory.CreateDirectory(Temp);
                ParserAndBounds();
                TestConfig();
                TestStyle();
                TestMedia();
                await TestSession();
                await TestHeartEvents();
                if (args.Contains("--desktop")) await TestDesktop(args.Contains("--render"), args.Contains("--shared-desktop"));
                if (args.Contains("--bench")) await BenchmarkResources();
                await TestHistory(args.Contains("--bench"));
                if (args.Contains("--ble-scan")) await TestScanner();
                Console.WriteLine($"{_count} assertions passed");
                app.Shutdown(0);
            }
            catch (Exception e) { Console.Error.WriteLine(e); app.Shutdown(1); }
            finally
            {
                foreach (var file in Directory.EnumerateFiles(Temp)) File.Delete(file);
                Directory.Delete(Temp);
            }
        };
        return app.Run();
    }

    private static void ParserAndBounds()
    {
        static int Parse(byte[] value) => HeartRateMeasurement.TryParse(value, out ushort bpm) ? bpm : -1;
        Check(Parse([]) == -1 && Parse([0]) == -1 && Parse([1, 103]) == -1, "truncated notifications");
        Check(Parse([0, 0]) == 0 && Parse([0, 255]) == 255, "UINT8 endpoints");
        Check(Parse([1, 0x2C, 1]) == 300 && Parse([1, 255, 255]) == 65535, "UINT16 little endian");
        Check(Parse([0x1E, 87, 1, 2, 3, 4]) == 87 && Parse([0x19, 1, 2, 3, 4, 5, 6]) == 513,
            "energy and RR fields do not change format");
        var screen = new DisplayBounds(new PixelRect(-1920, -250, 0, 790), 144);
        var r = screen.Place(1, new PixelPoint(-3, 785), 0, 0);
        Check(r.Right == 0 && r.Bottom == 790 && r.Height == 99 && r.Width == 297, "negative origin / 150% DPI");
        r = screen.Place(1, new PixelPoint(-4000, -900), .5, .5);
        Check(r.Left == -1920 && r.Top == -250, "removed monitor and top-left clamping");
        var small = new DisplayBounds(new PixelRect(0, 0, 301, 300), 192);
        r = small.Place(5, new PixelPoint(800, 999), 0, 0);
        Check(r.Width == 300 && r.Width == 3 * r.Height && r.Bottom == 300, "fit oversized overlay");
        var empty = new DisplayBounds(new PixelRect(0, 0, 0, 0), 0);
        r = empty.Place(1, new PixelPoint(0, 0), 0, 0);
        Check(r.Width == 1 && r.Height == 1, "degenerate display bounds do not throw");
    }

    private static void TestConfig()
    {
        string path = Path.Combine(Temp, "config.json");
        File.WriteAllText(path, "{corrupt");
        using (var store = new ConfigStore(path))
        {
            Check(store.Warning != null && store.Value.Scale == 1, "invalid JSON recovery");
            store.Value.X = -300;
            store.Value.Y = 42;
            store.Value.Opacity = .35;
            store.Value.Scale = 1.72;
            store.Value.LastBluetoothAddress = 0x010203040506;
            store.Value.RandomAddress = true;
            store.Changed();
        }
        using var second = new ConfigStore(path);
        Check(second.Value is { X: -300, Y: 42, Opacity: .35, Scale: 1.72,
            LastBluetoothAddress: 0x010203040506, RandomAddress: true }, "config flush and reload");
        Check(!File.Exists(path + ".tmp"), "atomic replace completed");
        string blocked = Path.Combine(Temp, "missing-dir", "config.json");
        using (var unwritable = new ConfigStore(blocked))
        {
            unwritable.Value.Scale = 2;
            unwritable.Changed();
        }
        Check(!File.Exists(blocked + ".tmp"), "failed exit flush leaves no temp file");
    }

    private sealed class FakeSource : IHeartRateSource
    {
        public int Subscriptions, Scans;
        public Action<ushort>? Notify;
        public Action<ushort>? NoContact;
        public TaskCompletionSource Disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<BandAddress> ScanAsync(BandAddress? preferred, CancellationToken token)
        {
            Scans++;
            return Task.FromResult(preferred ?? new BandAddress(42, true));
        }

        public Task ListenAsync(BandAddress target, Action<string> subscribed, Action<ushort, bool> received,
            CancellationToken token)
        {
            Subscriptions++;
            Notify = bpm => received(bpm, true);
            NoContact = bpm => received(bpm, false);
            subscribed("test");
            Disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Disconnected.Task.WaitAsync(token);
        }
    }

    private static async Task WaitUntil(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!predicate()) await Task.Delay(15, timeout.Token);
    }

    private static async Task TestSession()
    {
        var fake = new FakeSource();
        using var config = new ConfigStore(Path.Combine(Temp, "ble.json"));
        using var controller = new HeartRateController(fake, config);
        var recorded = new List<int>();
        controller.LiveReading += (_, bpm) => recorded.Add(bpm);
        controller.Reconnect();
        Check(config.Value.LastBluetoothAddress == 42 && config.Value.RandomAddress, "remember subscribed device");
        await Task.Run(() => fake.Notify!(300));
        await WaitUntil(() => controller.Bpm == 300);
        Check(controller.Bpm == 300, "background notification dispatched to UI");
        fake.Notify!(300);
        fake.Notify!(90);
        await WaitUntil(() => controller.Bpm == 90);
        Check(controller.Statistics is { Count: 3, Max: 300, Average: 230 }, "count repeated real samples");
        fake.Disconnected.TrySetResult();
        await WaitUntil(() => controller.Bpm == null);
        Check(controller.Bpm == null, "clear stale reading on disconnect");
        await WaitUntil(() => fake.Subscriptions == 2);
        Check(fake.Subscriptions == 2 && fake.Scans == 1, "automatic retry by saved address");
        var late = fake.Notify!;
        controller.SetSimulation(true);
        controller.SetSimulatedBpm(500);
        await Task.Run(() => late(45));
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(controller.Bpm == 180, "ignore late BLE packet in simulation");
        controller.SetSimulatedBpm(30);
        Check(controller.Bpm == 60, "simulator lower bound");
        controller.SetSimulation(false);
        await WaitUntil(() => fake.Subscriptions == 3);
        Check(controller.Bpm == null && !controller.Simulating, "simulation off returns to BLE");
        Check(controller.Statistics is { Count: 3, Max: 300, Average: 230 }, "simulation does not affect live stats");
        Check(recorded.SequenceEqual(new[] { 300, 300, 90 }), "only live packets reach history, ignoring stale and simulated samples");
        controller.ResetStatistics();
        Check(controller.Statistics is { Count: 0, Max: null, Average: null }, "reset live stats");
        fake.NoContact!(150);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(controller.Bpm == 150 && recorded.Count == 3 && BleHeartRateSource.ContactValid(0) &&
            BleHeartRateSource.ContactValid(6) && !BleHeartRateSource.ContactValid(5),
            "contact-lost flag excludes history without changing existing display handling");
        fake.Notify!(0);
        fake.Notify!(65535);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(recorded.Count == 3, "invalid BLE readings excluded from the detector and CSV input");
        controller.Reconnect(true);
        await WaitUntil(() => fake.Subscriptions == 4);
        Check(fake.Scans == 2, "forget and rescan");
    }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, int msg, nint key, nint data);

    private static async Task TestDesktop(bool render, bool shared)
    {
        using var config = new ConfigStore(Path.Combine(Temp, "desktop.json"));
        config.Value.X = int.MaxValue / 2;
        config.Value.Y = -5000;
        using var monitor = new HeartRateController(new FakeSource(), config);
        monitor.SetSimulation(true);
        var overlay = new OverlayWindow(config);
        overlay.Show();
        overlay.SetReading(80);
        var hwnd = new WindowInteropHelper(overlay).Handle;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        GetWindowRect(hwnd, out var rect);
        var screen = DisplayBounds.Nearest(new PixelPoint(rect.Left, rect.Top));
        Check(rect.Width == rect.Height * 3 && rect.Left >= screen.Work.Left && rect.Right <= screen.Work.Right &&
              rect.Top >= screen.Work.Top && rect.Bottom <= screen.Work.Bottom, "HWND restored on screen");
        Check((GetWindowLongW(hwnd, -20) & 0x08080028) == 0x08080008, "layered, topmost, no activation");
        Check(overlay.EditBorderVisible && !overlay.EditBorderHighlighted, "unlocked overlay shows idle edit border");
        overlay.SetLocked(true);
        Check((GetWindowLongW(hwnd, -20) & 0x80020) == 0x80020, "locked window extended styles");
        Check(!overlay.EditBorderVisible, "locked overlay hides edit border");
        void Wheel(int delta) => overlay.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
            { RoutedEvent = UIElement.MouseWheelEvent });
        Wheel(120);
        Check(config.Value.Scale == 1, "locked window ignores wheel");
        overlay.Hide();
        using var tray = new TrayHost(overlay);
        if (shared && tray.Warning != null)
            Console.WriteLine("SKIP hotkey registration: " + tray.Warning);
        else Check(tray.Warning == null, "register tray icon and both global hotkeys");
        tray.Requested += cmd =>
        {
            if (cmd == Command.Lock) overlay.SetLocked(!overlay.Locked);
            if (cmd == Command.Visibility) overlay.Show();
        };
        SendMessageW(tray.Handle, 0x0312, (int)Command.Visibility, 0);
        Check(overlay.IsVisible && (GetWindowLongW(hwnd, -20) & 0x20) != 0, "hotkey after hide preserves lock");
        SendMessageW(tray.Handle, 0x0312, (int)Command.Lock, 0);
        Check((GetWindowLongW(hwnd, -20) & 0x20) == 0, "hotkey clears transparent bit");
        Wheel(60);
        GetWindowRect(hwnd, out var zoomed);
        Check(config.Value.Scale is > 1 and < 1.08 && zoomed.Width == 3 * zoomed.Height, "fractional wheel zoom");
        Wheel(-60);
        Check(Math.Abs(config.Value.Scale - 1) < .0001, "inverse wheel restores scale");
        using var history = new HistoryStore(Temp);
        var settings = new SettingsWindow(monitor, overlay, config, _ => { }, history)
        {
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        void Refresh() { settings.Refresh(null, null); overlay.SetReading(monitor.Bpm, monitor.Statistics); }
        monitor.Changed += Refresh;
        overlay.ScaleChanged += Refresh;
        Refresh();
        settings.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var slider = (Slider)settings.FindName("BpmSlider");
        slider.Value = 126;
        Check(slider.IsEnabled && monitor.Bpm == 126, "settings live BPM slider");
        ((Slider)settings.FindName("OpacitySlider")).Value = 85;
        Check(overlay.Opacity == .85 && config.Value.Opacity == .85, "live opacity slider");
        var scaleSlider = (Slider)settings.FindName("ScaleSlider");
        scaleSlider.Value = 150;
        GetWindowRect(hwnd, out var scaledRect);
        Check(Math.Abs(config.Value.Scale - 1.5) < .0001 && scaledRect.Width == 3 * scaledRect.Height &&
              ((TextBlock)settings.FindName("ScaleLabel")).Text == "150%", "live scale slider resizes overlay");
        Wheel(120);
        Check(scaleSlider.Value > 150 && Math.Abs(scaleSlider.Value - Math.Round(config.Value.Scale * 100)) < 1,
            "mouse wheel syncs scale slider");
        scaleSlider.Value = 100;
        if (render)
        {
            settings.UpdateLayout();
            overlay.UpdateLayout();
            SavePreview((FrameworkElement)settings.Content, "settings.png", 1.5);
            SavePreview((FrameworkElement)overlay.Content, "overlay_unlocked.png", 2);
            overlay.Display.SetPulseScaleForTest(1.35);
            overlay.UpdateLayout();
            SavePreview((FrameworkElement)overlay.Content, "overlay_pulse_max.png", 2);
            overlay.Display.SetPulseScaleForTest(1.0);
            overlay.SetLocked(true);
            overlay.UpdateLayout();
            SavePreview((FrameworkElement)overlay.Content, "overlay.png", 2);
            overlay.SetLocked(false);
        }
        var toggle = (ToggleButton)settings.FindName("Simulate");
        ((IToggleProvider)new ToggleButtonAutomationPeer(toggle)).Toggle();
        Check(!monitor.Simulating && !slider.IsEnabled, "settings toggle disables simulation");
        ((IToggleProvider)new ToggleButtonAutomationPeer(toggle)).Toggle();
        Check(monitor.Simulating && slider.IsEnabled && monitor.Bpm == 126, "settings toggle resumes simulation");
        await TestTemplates(overlay, settings, config, monitor, render);
        TestReminderControls(settings, config.Value, render);
        await TestHistoryView(settings, history, render);
        overlay.ScaleChanged -= Refresh;
        monitor.Changed -= Refresh;
        settings.Close();
        var weak = OpenAndCloseSettings(monitor, overlay, config, history);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(!weak.IsAlive, "closed settings view collectible while overlay remains alive");
        overlay.Close();
    }

    private static void TestStyle()
    {
        var s = new StyleOptions { Zones = true };
        Check(s.Ink(89) == s.LowColor && s.Ink(90) == s.MidColor && s.Ink(120) == s.MidColor &&
              s.Ink(121) == s.HighColor && s.Ink(null) == s.TextColor, "zone boundaries and disconnected ink");
        Check(s.Progress(20) == 0 && s.Progress(115) == .5 && s.Progress(250) == 1, "ring clamp and midpoint");
        Check(HeartDisplay.RingGeometry(0).IsEmpty() && HeartDisplay.RingGeometry(1).Bounds.Width == 120,
            "ring empty and full paths");
        Check(HeartDisplay.PulseProfile(85, 90, 120).Amplitude == 0.12 &&
              HeartDisplay.PulseProfile(90, 90, 120).Amplitude == 0.22 &&
              HeartDisplay.PulseProfile(120, 90, 120).Amplitude == 0.22 &&
              HeartDisplay.PulseProfile(121, 90, 120).Amplitude == 0.35,
            "graded pulse amplitude by heart rate zone");
        s.Resting = 200;
        s.Maximum = -1;
        s.LowColor = "bad";
        s.IconPath = "   ";
        s.FramePath = "";
        s.Template = (LayoutMode)55;
        s.Normalize();
        Check(s.Resting < s.Maximum && s.LowColor == "#FFFFFF" && s.Template == LayoutMode.Icon &&
              s.IconPath == null && s.FramePath == null, "style validation");

        string path = Path.Combine(Temp, "style.json");
        File.WriteAllText(path, """{"Scale":1.5,"Opacity":0.1,"X":-100,"Y":20}""");
        using (var store = new ConfigStore(path))
        {
            Check(store.Value.Style.Template == LayoutMode.Icon && store.Value.Opacity == .1, "legacy config defaults");
            store.Value.Style = new StyleOptions
            {
                Template = LayoutMode.Ring, Pulse = true, ShowUnit = false, HighThreshold = 137,
                LowThreshold = 98, Shake = true, FramePath = "test.png", IconPath = "test.gif",
                Font = "Arial", Weight = 900, TextColor = "#CCEEFF", IconPosition = IconSide.Bottom
            };
            store.Changed();
        }
        using var reload = new ConfigStore(path);
        Check(reload.Value.Style is { Template: LayoutMode.Ring, Pulse: true, ShowUnit: false, HighThreshold: 137,
            LowThreshold: 98, Shake: true, FramePath: "test.png", IconPath: "test.gif", Font: "Arial", Weight: 900,
            TextColor: "#CCEEFF", IconPosition: IconSide.Bottom } && reload.Value.X == -100,
            "style round trip with coordinates");
    }

    private static void TestMedia()
    {
        // A 2x1 GIF: red, then a partial blue pixel, then restore-previous and draw blue at x=0.
        string gif = Path.Combine(Temp, "partial.gif");
        File.WriteAllBytes(gif, Convert.FromHexString(
            "47494638396102000100800000FF00000000FF" +
            "21F904040A0000002C0000000002000100000202040A00" +
            "21F9040C0A0000002C01000000010001000002024C0100" +
            "21F904040A0000002C00000000010001000002024C01003B"));
        using var image = new OverlayImage();
        image.Load(gif, 512);
        Check(image.Animated && image.Source != null, "GIF decoder started: " + image.Error);
        using (File.Open(gif, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Check(true, "GIF file is not locked while playing");
        int[] pixels = new int[2];
        void Capture() => image.Source!.CopyPixels(pixels, 8, 0);
        Capture();
        Check(pixels[0] == pixels[1] && (pixels[0] & 0xffffff) == 0xff0000, "GIF initial frame");
        image.Advance(image.NextFrame);
        Capture();
        Check((pixels[0] & 0xffffff) == 0xff0000 && (pixels[1] & 0xffffff) == 255, "GIF partial update");
        image.Advance(image.NextFrame);
        Capture();
        Check((pixels[0] & 0xffffff) == 255 && (pixels[1] & 0xffffff) == 0xff0000, "GIF disposal restore");
        image.Dispose();
        using (File.Open(gif, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Check(!image.Animated && image.Source == null, "GIF buffers and stream released");
        foreach (var type in new[] { "png", "jpg" })
        {
            string path = Path.Combine(Temp, "image." + type);
            BitmapEncoder encoder = type == "png" ? new PngBitmapEncoder() : new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(16, 8, 96, 96, PixelFormats.Bgra32,
                null, new byte[16 * 8 * 4], 16 * 4)));
            using (var write = File.Create(path)) encoder.Save(write);
            image.Load(path, 8);
            Check(image.Source is { PixelWidth: 8, PixelHeight: 4 } && !image.Animated, type + " static downsampling");
        }
        image.Load(Path.Combine(Temp, "missing.png"), 512);
        Check(image.Error != null && image.Source == null, "missing media fallback");
    }

    private static WeakReference OpenAndCloseSettings(HeartRateController monitor, OverlayWindow overlay, ConfigStore config,
        HistoryStore history)
    {
        var view = new SettingsWindow(monitor, overlay, config, _ => { }, history)
        {
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        view.Show();
        var weak = new WeakReference(view);
        view.Close();
        return weak;
    }

    private static async Task TestTemplates(OverlayWindow overlay, SettingsWindow settings, ConfigStore config,
        HeartRateController monitor, bool render)
    {
        T Control<T>(string name) where T : FrameworkElement => (T)settings.FindName(name);
        void Toggle(string name, bool enabled = true) => Control<ToggleButton>(name).IsChecked = enabled;
        void Preview(string name)
        {
            if (!render) return;
            overlay.UpdateLayout();
            SavePreview((FrameworkElement)overlay.Content, name + ".png", 2);
        }
        var options = config.Value.Style;
        Control<Slider>("OpacitySlider").Value = 10;
        Check(config.Value.Opacity == .1 && overlay.Opacity == .1, "10 percent opacity");
        Control<Slider>("OpacitySlider").Value = 100;
        Toggle("IconMode");
        Check(overlay.Display.IconVisual is { RenderTransformOrigin: { X: 0.5, Y: 0.5 } } &&
              overlay.Display.DigitsUntransformed, "only icon animates around center while digits stay static");
        var iconEl = overlay.Display.IconVisual!;
        double iconCenterX = Canvas.GetLeft(iconEl) + iconEl.Width / 2.0;
        double iconCenterY = Canvas.GetTop(iconEl) + iconEl.Height / 2.0;
        double maxHalf = iconEl.Width * 1.35 / 2.0;
        Check(iconCenterX - maxHalf >= 6 && iconCenterY - maxHalf >= 6,
            "icon reserves safe margin for 1.35x pulse inside border");
        Toggle("PulseToggle");
        Check(overlay.AnimationRunning, "icon pulse enabled");
        Toggle("PulseToggle", false);
        Toggle("ShakeToggle");
        Check(overlay.AnimationRunning, "icon shake above high threshold");
        monitor.SetSimulatedBpm(120);
        Check(!overlay.AnimationRunning, "no icon shake at high boundary");
        Toggle("ShakeToggle", false);
        Toggle("DigitsMode");
        Toggle("UnitToggle", false);
        Toggle("ShadowToggle");
        Check(options.Template == LayoutMode.Digits && !options.ShowUnit && options.Shadow && !overlay.AnimationRunning &&
              overlay.Display.DigitsUntransformed, "static pure digits without animation timer");
        Preview("digits");
        Toggle("PulseToggle");
        Check(!overlay.AnimationRunning && overlay.Display.DigitsUntransformed,
            "pure digits ignore pulse to keep numbers completely static");
        Toggle("PulseToggle", false);
        Toggle("ZonesToggle");
        Toggle("UnitToggle");
        Toggle("RingMode");
        Control<TextBox>("RestInput").Text = "70";
        Control<TextBox>("MaxInput").Text = "65";
        Check(options.Maximum == 180, "reject invalid heart rate range");
        Control<TextBox>("MaxInput").Text = "170";
        Check(options.Progress(120) == .5 && !overlay.AnimationRunning, "ring uses configured range");
        Preview("ring");
        Toggle("EcgMode");
        var stage = (Canvas)overlay.FindName("Stage");
        Check(overlay.AnimationRunning && stage.Height == 110, "ECG below digits");
        await Task.Delay(75);
        Preview("ecg");
        Control<ComboBox>("WaveSelect").SelectedIndex = 0;
        Check(stage.Width > 250 && stage.Height < 100, "ECG beside digits");
        overlay.Hide();
        Check(!overlay.AnimationRunning && stage.Children.Count == 0, "hidden overlay releases visual tree and clock");
        overlay.Show();
        Check(overlay.AnimationRunning, "ECG resumes on show");
        overlay.SetReading(null);
        var moving = (Canvas)stage.Children[0];
        var clip = (Canvas)moving.Children[0];
        var wave = (Canvas)clip.Children[0];
        Check(!overlay.AnimationRunning && wave.Visibility == Visibility.Hidden, "disconnected ECG stops and hides outline");
        overlay.SetReading(monitor.Bpm, monitor.Statistics);
        options.IconPath = Path.Combine(Temp, "partial.gif");
        options.FramePath = Path.Combine(Temp, "image.png");
        Toggle("IconMode");
        Check(overlay.AnimationRunning && overlay.ImageError == null, "animated icon and custom background");
        for (int side = 0; side < 4; side++)
        {
            Control<ComboBox>("SideSelect").SelectedIndex = side;
            Check((int)options.IconPosition == side && (stage.Height > 100) == (side >= 2), "icon side " + side);
        }
        Toggle("StatsToggle");
        Check(stage.Height == 159, "optional overlay statistics");
        Preview("icon_stats");
        Control<Button>("ResetStats").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(monitor.Statistics.Count == 0, "reset via settings button");
        Toggle("DigitsMode");
        Check(!overlay.AnimationRunning, "switching away releases GIF clock");
        using (File.Open(options.IconPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        if (render)
        {
            Toggle("IconMode");
            var tabs = Control<TabControl>("Tabs");
            for (int i = 1; i < tabs.Items.Count - 1; i++)
            {
                tabs.SelectedIndex = i;
                settings.UpdateLayout();
                SavePreview((FrameworkElement)settings.Content, "tab" + i + ".png", 1);
            }
        }
        Toggle("DigitsMode");
        Control<Slider>("ScaleSlider").Value = 160;
        foreach (var modeName in new[] { "IconMode", "RingMode", "EcgMode", "DigitsMode" })
        {
            Toggle(modeName);
            Check(Math.Abs(config.Value.Scale - 1.6) < .0001 &&
                  Math.Abs(Control<Slider>("ScaleSlider").Value - 160) < .001,
                "scale preserved across template " + modeName);
        }
        Control<Slider>("ScaleSlider").Value = 100;
    }

    private static void SavePreview(FrameworkElement element, string file, double scale)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * scale),
            (int)Math.Ceiling(element.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, file));
        encoder.Save(stream);
    }

    private static async Task BenchmarkResources()
    {
        using var config = new ConfigStore(Path.Combine(Temp, "bench.json"));
        using var history = new HistoryStore(Temp);
        var overlay = new OverlayWindow(config);
        overlay.Show();
        overlay.SetReading(96);

        async Task Measure(string label, Action configure)
        {
            history.Record(DateTime.Now, 96);
            configure();
            overlay.ApplyStyle();
            await Task.Delay(400);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            proc.Refresh();
            var cpuBefore = proc.TotalProcessorTime;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(3000);
            sw.Stop();
            proc.Refresh();
            var cpuMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            double cpuPct = cpuMs / sw.Elapsed.TotalMilliseconds * 100.0;
            double cpuTotalPct = cpuPct / Environment.ProcessorCount;
            double privMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
            double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            double managedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            Console.WriteLine($"BENCH {label}: 1CoreCPU={cpuPct:F2}% TotalCPU={cpuTotalPct:F2}% ({cpuMs:F1}ms/{sw.ElapsedMilliseconds}ms), Private={privMb:F1}MB, WS={wsMb:F1}MB, Managed={managedMb:F2}MB, ClockRunning={overlay.AnimationRunning}");
        }

        await Measure("DigitsStatic", () =>
        {
            config.Value.Style.Template = LayoutMode.Digits;
            config.Value.Style.Pulse = false;
            config.Value.Style.Shake = false;
        });
        await Measure("EcgLive96Bpm", () =>
        {
            config.Value.Style.Template = LayoutMode.Ecg;
            config.Value.Style.Pulse = false;
            config.Value.Style.Shake = false;
        });
        await Measure("DigitsPulse96Bpm", () =>
        {
            config.Value.Style.Template = LayoutMode.Digits;
            config.Value.Style.Pulse = true;
            config.Value.Style.Shake = false;
        });
        overlay.Hide();
        await Measure("HiddenOverlay", () => { });
        overlay.Close();
    }

    private static async Task TestScanner()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await new BleHeartRateSource().ScanAsync(null, limit.Token);
            Console.WriteLine("BLE: 180D advertisement received. No connection attempted.");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        { Console.WriteLine("BLE: 3-second scan finished without 180D advertisements."); }
        catch (Exception e) { Console.WriteLine("BLE: unavailable: " + e.Message); }
    }
}
