using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace BandHeartRate.Desktop;

internal enum Command { Settings = 1, Lock, Visibility, Reconnect, Exit }

// A hidden top-level HWND keeps receiving hotkeys even when the overlay is hidden.
// It also receives the registered TaskbarCreated message when Explorer restarts.
internal sealed class TrayHost : IDisposable
{
    private const int Callback = 0x8001, HotKey = 0x0312;
    private const uint Add = 0, Modify = 1, Delete = 2, AltCtrlNoRepeat = 0x4003;
    private readonly HwndSource _host;
    private readonly OverlayWindow _overlay;
    private readonly int _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly List<Command> _registered = [];
    private NotifyIconData _icon;
    private bool _disposed;

    public event Action<Command>? Requested;
    internal nint Handle => _host.Handle;
    public string? Warning { get; }

    public TrayHost(OverlayWindow overlay)
    {
        _overlay = overlay;
        _host = new HwndSource(new HwndSourceParameters("BandHeartRate.Tray")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP without WS_VISIBLE
            ExtendedWindowStyle = 0x80, Width = 0, Height = 0
        });
        _host.AddHook(WndProc);
        nint icon = 0;
        if (Environment.ProcessPath is string exe && ExtractIconExW(exe, 0, 0, out nint extracted, 1) > 0)
            icon = extracted;
        _icon = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Window = _host.Handle, Id = 1, Flags = 1 | 2 | 4, Message = Callback,
            Icon = icon, Tip = "BandHeartRate · 双击打开设置"
        };
        if (!Shell_NotifyIconW(Add, ref _icon))
        {
            Dispose();
            throw new InvalidOperationException("无法创建系统托盘图标。");
        }

        var unavailable = new List<string>();
        foreach (var (command, key) in new[] { (Command.Visibility, 'H'), (Command.Lock, 'L') })
        {
            if (RegisterHotKey(_host.Handle, (int)command, AltCtrlNoRepeat, key))
                _registered.Add(command);
            else unavailable.Add("Ctrl+Alt+" + key);
        }
        if (unavailable.Count > 0) Warning = string.Join("、", unavailable) + " 注册失败，请使用托盘菜单。";
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed) return 0;
        if (msg == _taskbarCreated && _taskbarCreated != 0) Shell_NotifyIconW(Add, ref _icon);
        if (msg == 0x0010) // WM_CLOSE on the tray owner
        {
            handled = true;
            Requested?.Invoke(Command.Exit);
        }
        else if (msg == HotKey)
        {
            handled = true;
            Requested?.Invoke((Command)(int)wParam);
        }
        else if (msg == Callback)
        {
            handled = true;
            switch ((int)lParam)
            {
                case 0x0203: Requested?.Invoke(Command.Settings); break; // WM_LBUTTONDBLCLK
                case 0x0205: ShowMenu(hwnd); break; // WM_RBUTTONUP
            }
        }
        return 0;
    }

    internal void RemindBreak(int threshold, int seconds)
    {
        if (_disposed) return;
        // One silent shell notification. Never activate a window or queue a stale balloon.
        var notice = _icon;
        notice.Flags = 0x10 | 0x40; // NIF_INFO | NIF_REALTIME
        notice.InfoFlags = 0x01 | 0x10 | 0x80; // INFO | NOSOUND | RESPECT_QUIET_TIME
        notice.Title = "心率持续偏高 · 休息提醒";
        notice.Info = $"心率已连续 {seconds / 60} 分钟高于 {threshold} BPM。方便的话，暂停片刻，休息一下。";
        Shell_NotifyIconW(Modify, ref notice);
    }

    private void ShowMenu(nint hwnd)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        int selected;
        try
        {
            AppendMenuW(menu, 0, (uint)Command.Settings, "打开设置");
            AppendMenuW(menu, 0x800, 0, null);
            AppendMenuW(menu, 0, (uint)Command.Lock,
                (_overlay.Locked ? "解锁穿透" : "锁定穿透") + "\tCtrl+Alt+L");
            AppendMenuW(menu, 0, (uint)Command.Visibility,
                (_overlay.IsVisible ? "隐藏" : "显示") + "\tCtrl+Alt+H");
            AppendMenuW(menu, 0, (uint)Command.Reconnect, "重新连接");
            AppendMenuW(menu, 0x800, 0, null);
            AppendMenuW(menu, 0, (uint)Command.Exit, "退出");
            GetCursorPos(out var cursor);
            SetForegroundWindow(hwnd);
            selected = TrackPopupMenuEx(menu, 0x0102, cursor.X, cursor.Y, hwnd, 0);
            PostMessageW(hwnd, 0, 0, 0);
        }
        finally { DestroyMenu(menu); }
        if (selected != 0) Requested?.Invoke((Command)selected);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var item in _registered) UnregisterHotKey(_host.Handle, (int)item);
        Shell_NotifyIconW(Delete, ref _icon);
        if (_icon.Icon != 0) DestroyIcon(_icon.Icon);
        _host.RemoveHook(WndProc);
        _host.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string path, int index, nint large, out nint small, uint count);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessageW(string message);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
}
