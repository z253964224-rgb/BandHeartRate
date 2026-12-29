using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace BandHeartRate.Bluetooth;

internal sealed class BleHeartRateSource : IHeartRateSource
{
    private static readonly Guid HeartRate = new("0000180d-0000-1000-8000-00805f9b34fb");
    private static readonly Guid Measurement = new("00002a37-0000-1000-8000-00805f9b34fb");

    public async Task<BandAddress> ScanAsync(BandAddress? preferred, CancellationToken token)
    {
        // Filter in the Windows Bluetooth stack. Process only matching packets in .NET.
        int seconds = preferred.HasValue ? 4 : 8;
        try { return await ScanFilteredAsync(preferred, false, seconds, token); }
        catch (TimeoutException) { }
        try { return await ScanFilteredAsync(preferred, true, seconds / 2, token); }
        catch (TimeoutException)
        {
            return preferred ?? throw new InvalidOperationException("暂未发现心率设备");
        }
    }

    private static async Task<BandAddress> ScanFilteredAsync(BandAddress? preferred, bool serviceData,
        int seconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        if (serviceData)
        {
            // AD type 0x16 starts with a little-endian 16-bit service UUID.
            using var writer = new DataWriter { ByteOrder = ByteOrder.LittleEndian };
            writer.WriteUInt16(0x180D);
            watcher.AdvertisementFilter.BytePatterns.Add(
                new BluetoothLEAdvertisementBytePattern(0x16, 0, writer.DetachBuffer()));
        }
        else watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(HeartRate);
        var found = new TaskCompletionSource<BandAddress>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnAdvertisement(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            if (found.Task.IsCompleted || token.IsCancellationRequested) return;
            if (preferred is BandAddress saved && saved.Value != e.BluetoothAddress) return;

            found.TrySetResult(new(e.BluetoothAddress, e.BluetoothAddressType == BluetoothAddressType.Random));
        }
        void OnStopped(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
            => found.TrySetException(new InvalidOperationException($"蓝牙扫描停止（{e.Error}）"));

        watcher.Received += OnAdvertisement;
        watcher.Stopped += OnStopped;
        try
        {
            watcher.Start();
            return await found.Task.WaitAsync(TimeSpan.FromSeconds(seconds), token);
        }
        finally
        {
            watcher.Received -= OnAdvertisement;
            watcher.Stopped -= OnStopped;
            try
            {
                if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started) watcher.Stop();
            }
            catch (Exception) { }
        }
    }

    public async Task ListenAsync(BandAddress address, Action<string> subscribed, Action<ushort, bool> received,
        CancellationToken token)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            // Called on the WPF thread, since Windows can request device access here.
            var type = address.Random ? BluetoothAddressType.Random : BluetoothAddressType.Public;
            using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(address.Value, type)
                .AsTask(setup.Token) ?? throw new InvalidOperationException("未找到心率设备");
            var result = await device.GetGattServicesForUuidAsync(HeartRate, BluetoothCacheMode.Uncached)
                .AsTask(setup.Token);
            RequireSuccess(result.Status, "读取心率服务");
            if (result.Services.Count == 0) throw new InvalidOperationException("设备未开放 180D 服务");

            try
            {
                var characteristics = await result.Services[0]
                    .GetCharacteristicsForUuidAsync(Measurement, BluetoothCacheMode.Uncached)
                    .AsTask(setup.Token);
                RequireSuccess(characteristics.Status, "读取心率特征");
                var heartRate = characteristics.Characteristics.FirstOrDefault(c =>
                    c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
                    ?? throw new InvalidOperationException("设备不支持 2A37 通知");

                var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnConnection(BluetoothLEDevice sender, object args)
                {
                    if (token.IsCancellationRequested) return;
                    try
                    {
                        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                            disconnected.TrySetResult();
                    }
                    catch (ObjectDisposedException) { disconnected.TrySetResult(); }
                }

                // Read only the required prefix, even if energy/RR data follows it.
                void OnMeasurement(GattCharacteristic sender, GattValueChangedEventArgs args)
                {
                    if (token.IsCancellationRequested || disconnected.Task.IsCompleted) return;
                    try
                    {
                        var buffer = args.CharacteristicValue;
                        if (buffer == null) return;
                        using var reader = DataReader.FromBuffer(buffer);
                        int count = (int)Math.Min(3u, reader.UnconsumedBufferLength);
                        Span<byte> bytes = stackalloc byte[count];
                        for (int i = 0; i < count; ++i) bytes[i] = reader.ReadByte();
                        if (!HeartRateMeasurement.TryParse(bytes, out var bpm)) return;
                        setup.CancelAfter(TimeSpan.FromSeconds(15));
                        received(bpm, ContactValid(bytes[0]));
                    }
                    catch (Exception) { }
                }

                device.ConnectionStatusChanged += OnConnection;
                heartRate.ValueChanged += OnMeasurement;
                try
                {
                    var status = await heartRate.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(setup.Token);
                    RequireSuccess(status, "订阅心率");
                    setup.Token.ThrowIfCancellationRequested();
                    if (device.ConnectionStatus != BluetoothConnectionStatus.Connected) return;
                    subscribed(string.IsNullOrWhiteSpace(device.Name) ? "心率设备" : device.Name);
                    setup.CancelAfter(TimeSpan.FromSeconds(15));
                    await disconnected.Task.WaitAsync(setup.Token);
                }
                finally
                {
                    heartRate.ValueChanged -= OnMeasurement;
                    device.ConnectionStatusChanged -= OnConnection;
                }
            }
            finally
            {
                foreach (var service in result.Services) service.Dispose();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    // A sensor that supports contact detection (bit 2) must report contact (bit 1).
    internal static bool ContactValid(byte flags) => (flags & 0x06) != 0x04;

    private static void RequireSuccess(GattCommunicationStatus status, string operation)
    {
        if (status == GattCommunicationStatus.AccessDenied) throw new UnauthorizedAccessException();
        if (status != GattCommunicationStatus.Success)
            throw new InvalidOperationException($"{operation}失败（{status}）");
    }
}
