using System.ComponentModel;
using System.Windows;
using BandHeartRate.Bluetooth;
using BandHeartRate.Desktop;
using BandHeartRate.History;

namespace BandHeartRate;

public partial class App : Application
{
    private Mutex? _instance;
    private ConfigStore? _config;
    private HeartRateController? _monitor;
    private HistoryStore? _history;
    private OverlayWindow? _overlay;
    private TrayHost? _tray;
    private SettingsWindow? _settings;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new Mutex(false, @"Local\BandHeartRate.Desktop", out bool created);
        if (!created)
        {
            MessageBox.Show("程序正在运行，请双击系统托盘中的心形图标打开设置。", "BandHeartRate");
            Shutdown();
            return;
        }
        try
        {
            _config = new ConfigStore();
            _overlay = new OverlayWindow(_config);
            MainWindow = _overlay;
            _overlay.Closing += (_, args) =>
            {
                if (_exiting) return;
                args.Cancel = true;
                _overlay.Hide();
            };
            _monitor = new HeartRateController(new BleHeartRateSource(), _config);
            _history = new HistoryStore(_config.Value.HistoryDirectory);
            _monitor.LiveReading += _history.Record;
            _monitor.Changed += Refresh;
            _overlay.ScaleChanged += Refresh;
            _config.WarningChanged += Refresh;
            _tray = new TrayHost(_overlay);
            _monitor.Detector.Detected += item =>
            {
                _history.RecordEvent(item);
                if (item.Kind == HeartEventKind.Sustained)
                    _tray.RemindBreak(_config.Value.ReminderThreshold, item.Seconds);
            };
            _tray.Requested += Execute;
            _overlay.Show();
            _monitor.Reconnect();
            if (_tray.Warning != null || _config.Warning != null) Execute(Command.Settings);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "BandHeartRate 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            _exiting = true;
            Shutdown(1);
        }
    }

    private void Refresh()
    {
        if (_exiting || _monitor == null || _overlay == null) return;
        _overlay.SetReading(_monitor.Bpm, _monitor.Statistics);
        _settings?.Refresh(_tray?.Warning, _config?.Warning);
    }

    private void Execute(Command command)
    {
        if (_exiting || _overlay == null || _monitor == null || _config == null) return;
        switch (command)
        {
            case Command.Settings:
                if (_settings == null)
                {
                    _settings = new SettingsWindow(_monitor, _overlay, _config, Execute, _history!);
                    _settings.Closed += (_, _) => _settings = null;
                    Refresh();
                    _settings.Show();
                }
                _settings.WindowState = WindowState.Normal;
                _settings.Activate();
                break;
            case Command.Visibility:
                if (_overlay.IsVisible) _overlay.Hide();
                else
                {
                    _overlay.Show();
                    _overlay.Reposition();
                }
                break;
            case Command.Lock:
                try { _overlay.SetLocked(!_overlay.Locked); }
                catch (Win32Exception ex) { MessageBox.Show(ex.Message, "切换穿透失败"); }
                break;
            case Command.Reconnect:
                _monitor.Reconnect();
                break;
            case Command.Exit:
                _exiting = true;
                Shutdown();
                return;
        }
        Refresh();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        _monitor?.Dispose();
        _history?.Dispose();
        _tray?.Dispose();
        _config?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
