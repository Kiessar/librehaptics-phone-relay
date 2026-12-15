using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Versioning;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace LibreHaptics.HAL.Windows.Ble;

/// <summary>
/// Windows WinRT <see cref="IBleGattTransport"/> implementation managing uncached GATT discovery,
/// CCCD notify registration, serialized writes, and explicit <see cref="GattDeviceService"/> disposal.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WinRtGattTransport : IBleGattTransport
{
    private readonly SemaphoreSlim _gattOpLock = new(1, 1);
    private readonly ConcurrentDictionary<(Guid Service, Guid Char), GattCharacteristic> _characteristics = new();
    private readonly List<GattDeviceService> _openedServices = new();
    private readonly List<GattCharacteristic> _notifiedCharacteristics = new();
    private readonly object _stateLock = new();

    private BluetoothLEDevice? _device;
    private volatile bool _connected;
    private bool _disposed;

    public bool IsConnected => _connected;
    public string? ConnectedAddress { get; private set; }
    public string? ConnectedName { get; private set; }

    public event Action<bool>? ConnectionStateChanged;
    public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
    public event Action<string>? TransportError;

    public async Task<bool> ConnectAsync(string address, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!WinRtBleAddressHelper.TryParseMacAddress(address, out ulong btAddr))
        {
            TransportError?.Invoke($"Invalid BLE MAC address: '{address}'.");
            return false;
        }

        await DisconnectAsync().ConfigureAwait(false);

        BluetoothLEDevice? device = null;
        try
        {
            device = await BluetoothLEDevice.FromBluetoothAddressAsync(btAddr).AsTask(ct).ConfigureAwait(false);
            if (device == null)
            {
                TransportError?.Invoke($"Windows could not open BLE device {address}.");
                return false;
            }

            GattDeviceServicesResult svcResult = await device
                .GetGattServicesAsync(BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .ConfigureAwait(false);

            if (svcResult.Status != GattCommunicationStatus.Success)
            {
                TransportError?.Invoke($"WinRT GATT service discovery failed for {address} ({svcResult.Status}).");
                device.Dispose();
                return false;
            }

            var discoveredServices = new List<GattDeviceService>();
            var charMap = new Dictionary<(Guid Service, Guid Char), GattCharacteristic>();

            foreach (GattDeviceService service in svcResult.Services)
            {
                discoveredServices.Add(service);
                GattCharacteristicsResult charResult = await service
                    .GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                    .AsTask(ct)
                    .ConfigureAwait(false);

                if (charResult.Status != GattCommunicationStatus.Success)
                    continue;

                foreach (GattCharacteristic ch in charResult.Characteristics)
                {
                    charMap[(service.Uuid, ch.Uuid)] = ch;
                }
            }

            lock (_stateLock)
            {
                if (_disposed)
                {
                    foreach (var s in discoveredServices) s.Dispose();
                    device.Dispose();
                    return false;
                }

                _device = device;
                _device.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
                _openedServices.AddRange(discoveredServices);
                foreach (var kvp in charMap)
                    _characteristics[kvp.Key] = kvp.Value;

                ConnectedAddress = WinRtBleAddressHelper.FormatMacAddress(btAddr);
                ConnectedName = device.Name;
                _connected = true;
            }

            // Note: BluetoothLEPreferredConnectionParametersRequest (ThroughputOptimized) requires Windows 11 SDK
            // (10.0.22000+), whereas this project targets net8.0-windows10.0.19041.0.

            ConnectionStateChanged?.Invoke(true);
            return true;
        }
        catch (OperationCanceledException)
        {
            device?.Dispose();
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            device?.Dispose();
            TransportError?.Invoke($"WinRT BLE connection failed ({address}): {ex.Message}");
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }
    }

    public async Task DisconnectAsync()
    {
        BluetoothLEDevice? device;
        List<GattDeviceService> servicesToDispose;
        List<GattCharacteristic> notifiedChars;
        bool wasConnected;

        lock (_stateLock)
        {
            device = _device;
            _device = null;
            wasConnected = _connected;
            _connected = false;
            servicesToDispose = new List<GattDeviceService>(_openedServices);
            _openedServices.Clear();
            notifiedChars = new List<GattCharacteristic>(_notifiedCharacteristics);
            _notifiedCharacteristics.Clear();
            _characteristics.Clear();
        }

        if (device != null)
        {
            device.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
        }

        foreach (GattCharacteristic ch in notifiedChars)
        {
            ch.ValueChanged -= OnCharacteristicValueChanged;
            try
            {
                await ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(350))
                    .ConfigureAwait(false);
            }
            catch
            {
            }
        }

        foreach (GattDeviceService service in servicesToDispose)
        {
            try { service.Dispose(); } catch { }
        }

        if (device != null)
        {
            try { device.Dispose(); } catch { }
        }

        ConnectedAddress = null;
        ConnectedName = null;

        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }
    }

    public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid)
        => _characteristics.ContainsKey((serviceUuid, characteristicUuid));

    public async Task<bool> WriteWithoutResponseAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
        => (await WriteWithoutResponseDetailedAsync(serviceUuid, characteristicUuid, payload, ct).ConfigureAwait(false)).Success;

    public async Task<BleWriteResult> WriteWithoutResponseDetailedAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        if (!_connected)
            return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

        if (!_characteristics.TryGetValue((serviceUuid, characteristicUuid), out GattCharacteristic? ch))
            return BleWriteResult.Fail(BleWriteFailureReason.CharacteristicNotFound);

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

            GattWriteOption option = ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;

            IBuffer buffer = MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment) && segment.Array != null
                ? segment.Array.AsBuffer(segment.Offset, segment.Count)
                : payload.ToArray().AsBuffer();
            GattWriteResult result = await ch.WriteValueWithResultAsync(buffer, option)
                .AsTask(ct)
                .ConfigureAwait(false);
            if (result.Status == GattCommunicationStatus.Success)
                return BleWriteResult.Ok;

            string detail = result.ProtocolError.HasValue
                ? $"WinRT GATT write failed ({result.Status}, proto=0x{result.ProtocolError.Value:X2})"
                : $"WinRT GATT write failed ({result.Status})";
            return BleWriteResult.Fail(BleWriteFailureReason.RejectedByStack, detail);
        }
        catch (OperationCanceledException)
        {
            return BleWriteResult.Fail(BleWriteFailureReason.Cancelled);
        }
        catch (Exception ex)
        {
            return BleWriteResult.Fail(BleWriteFailureReason.TransportException, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    public async Task<byte[]?> ReadCharacteristicAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default)
    {
        if (!_connected || !_characteristics.TryGetValue((serviceUuid, characteristicUuid), out GattCharacteristic? ch))
            return null;

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return null;

            GattReadResult result = await ch.ReadValueAsync(BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .ConfigureAwait(false);
            if (result.Status != GattCommunicationStatus.Success || result.Value == null)
                return null;

            return result.Value.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    public async Task<bool> EnableNotificationsAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default)
    {
        if (!_connected || !_characteristics.TryGetValue((serviceUuid, characteristicUuid), out GattCharacteristic? ch))
            return false;

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return false;

            GattClientCharacteristicConfigurationDescriptorValue cccdValue =
                ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)
                    ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                    : GattClientCharacteristicConfigurationDescriptorValue.Indicate;

            lock (_stateLock)
            {
                if (!_notifiedCharacteristics.Contains(ch))
                {
                    ch.ValueChanged += OnCharacteristicValueChanged;
                    _notifiedCharacteristics.Add(ch);
                }
            }

            GattCommunicationStatus status = await ch
                .WriteClientCharacteristicConfigurationDescriptorAsync(cccdValue)
                .AsTask(ct)
                .ConfigureAwait(false);

            if (status != GattCommunicationStatus.Success)
            {
                lock (_stateLock)
                {
                    _notifiedCharacteristics.Remove(ch);
                    ch.ValueChanged -= OnCharacteristicValueChanged;
                }
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    private void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        if (args.CharacteristicValue == null)
            return;

        byte[] data = args.CharacteristicValue.ToArray();
        CharacteristicNotificationReceived?.Invoke(sender.Uuid, data);
    }

    private void OnDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected && _connected)
        {
            _ = DisconnectAsync();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { DisconnectAsync().GetAwaiter().GetResult(); } catch { }
        _gattOpLock.Dispose();
    }
}
