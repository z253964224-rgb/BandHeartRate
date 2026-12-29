using System.Windows.Threading;
using BandHeartRate.History;

namespace BandHeartRate.Bluetooth;

internal readonly record struct BandAddress(ulong Value, bool Random);

// Constant space, with a separate accumulator for preview samples.
internal sealed class SessionStats
{
    public long Count { get; private set; }
    public int? Max { get; private set; }
    private long _sum;
    public double? Average => Count == 0 ? null : (double)_sum / Count;

    public void Record(int bpm)
    {
        if (bpm <= 0) return;
        Count++;
        _sum += bpm;
        Max = Math.Max(Max ?? 0, bpm);
    }

    public void Reset() { Count = _sum = 0; Max = null; }
}

internal interface IHeartRateSource
{
    Task<BandAddress> ScanAsync(BandAddress? preferred, CancellationToken token);
    Task ListenAsync(BandAddress device, Action<string> subscribed, Action<ushort, bool> received,
        CancellationToken token);
}

// All state transitions happen on the WPF dispatcher. A previous session may finish
// asynchronously, but its late notifications must never replace a simulated reading.
internal sealed class HeartRateController(IHeartRateSource source, ConfigStore config, Func<long>? ticksMs = null) : IDisposable
{
    private long TicksMs() => ticksMs?.Invoke() ?? Environment.TickCount64;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly SemaphoreSlim _connection = new(1);
    private CancellationTokenSource? _session;
    public bool Simulating { get; private set; }
    public int SimulatedBpm { get; private set; } = 80;
    public int? Bpm { get; private set; }
    public string Status { get; private set; } = "等待连接";
    public event Action? Changed;
    public event Action<DateTime, int>? LiveReading;
    internal HeartEventDetector Detector { get; } = new(config.Value);
    private readonly SessionStats _live = new(), _simulation = new();
    public SessionStats Statistics => Simulating ? _simulation : _live;

    public void ResetStatistics()
    {
        Statistics.Reset();
        Changed?.Invoke();
    }

    private void Sample(int bpm, string status)
    {
        // Repeated readings still count. Redrawing and connection events do not.
        Statistics.Record(bpm);
        if (Bpm == bpm && Status == status) Changed?.Invoke();
        else Update(bpm, status);
    }

    public void SetSimulation(bool enabled)
    {
        if (enabled == Simulating) return;
        if (!enabled) { Reconnect(); return; }
        Stop();
        Simulating = true;
        Sample(SimulatedBpm, "模拟模式 · 蓝牙已暂停");
    }

    public void SetSimulatedBpm(int bpm)
    {
        SimulatedBpm = Math.Clamp(bpm, 60, 180);
        if (Simulating) Sample(SimulatedBpm, Status);
    }

    public void Reconnect(bool forgetDevice = false)
    {
        Stop();
        Simulating = false;
        if (forgetDevice)
        {
            config.Value.LastBluetoothAddress = null;
            config.Value.RandomAddress = false;
            config.Changed();
        }
        Update(null, "正在准备蓝牙…");
        _session = new CancellationTokenSource();
        _ = RunAsync(_session.Token);
    }

    private void Update(int? bpm, string status)
    {
        if (_ui.HasShutdownStarted) return;
        _ui.VerifyAccess();
        if (Bpm == bpm && Status == status) return;
        Bpm = bpm;
        Status = status;
        Changed?.Invoke();
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            await _connection.WaitAsync(token);
            try
            {
                int delay = 2;
                bool retry = false;
                while (!token.IsCancellationRequested)
                {
                    var saved = config.Value;
                    BandAddress? preferred = saved.LastBluetoothAddress is ulong address
                        ? new(address, saved.RandomAddress) : null;
                    string reason = "连接已断开";
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var current = attempt.Token;
                    try
                    {
                        // Try the remembered address immediately. If the OS lost its cache,
                        // refresh it via advertisements before the next direct connection.
                        var candidate = preferred;
                        if (candidate == null || retry)
                        {
                            Update(null, preferred == null ? "正在搜索心率设备…" : "正在搜索上次的设备…");
                            candidate = await source.ScanAsync(preferred, current);
                            current.ThrowIfCancellationRequested();
                        }

                        BandAddress target = candidate.Value;
                        Update(null, "正在订阅心率通知…");
                        await source.ListenAsync(target, name =>
                        {
                            if (current.IsCancellationRequested) return;
                            Detector.Connected(TicksMs());
                            delay = 2;
                            if (preferred != target)
                            {
                                saved.LastBluetoothAddress = target.Value;
                                saved.RandomAddress = target.Random;
                                config.Changed();
                            }
                            // Some sensors notify before the CCCD write completes.
                            Update(Bpm, $"已连接 · {name}");
                        }, (bpm, contactValid) =>
                        {
                            // The BLE notification can originate on a WinRT worker thread.
                            if (current.IsCancellationRequested || _ui.HasShutdownStarted) return;
                            var receivedAt = DateTime.Now;
                            long ticks = TicksMs();
                            _ui.InvokeAsync(() =>
                            {
                                if (current.IsCancellationRequested || _ui.HasShutdownStarted || Simulating) return;
                                if (contactValid && HeartPoint.Valid(bpm))
                                {
                                    LiveReading?.Invoke(receivedAt, bpm);
                                    Detector.Record(receivedAt, ticks, bpm);
                                }
                                Sample(bpm, Status);
                            });
                        }, current);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (UnauthorizedAccessException) { reason = "蓝牙访问被拒绝，请检查权限或配对"; }
                    catch (TimeoutException) { reason = "心率通知超时"; }
                    catch (InvalidOperationException e) { reason = e.Message; }
                    catch (Exception e) { reason = $"蓝牙不可用（0x{e.HResult:X8}）"; }
                    finally { attempt.Cancel(); Detector.Disconnected(); }

                    if (token.IsCancellationRequested) return;
                    Update(null, $"{reason} · {delay} 秒后重试");
                    await Task.Delay(TimeSpan.FromSeconds(delay), token);
                    delay = Math.Min(delay * 2, 30);
                    retry = preferred != null;
                }
            }
            finally { _connection.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void Stop()
    {
        Detector.Disconnected();
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
    }

    public void Dispose() => Stop();
}
