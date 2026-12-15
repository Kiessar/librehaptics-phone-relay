using System.Collections.Concurrent;
using Tmds.DBus.Protocol;

namespace LibreHaptics.HAL.Linux.Bluez;

/// <summary>
/// <see cref="IBleGattTransport"/> implementation backed by BlueZ D-Bus GATT interfaces.
/// </summary>
public sealed class BluezGattTransport : IBleGattTransport
{
    private readonly BluezAdapterSession _session;
    private readonly SemaphoreSlim _gattOpLock = new(1, 1);
    private readonly ConcurrentDictionary<(Guid Service, Guid Char), string> _characteristicPaths = new();
    private readonly ConcurrentDictionary<string, Guid> _notifiedCharPathToUuid = new(StringComparer.Ordinal);
    private readonly object _stateLock = new();

    private TaskCompletionSource<bool>? _servicesResolvedTcs;
    private string? _devicePath;
    private volatile bool _connected;
    private bool _disposed;

    public bool IsConnected => _connected;
    public string? ConnectedAddress { get; private set; }
    public string? ConnectedName { get; private set; }

    public event Action<bool>? ConnectionStateChanged;
    public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
    public event Action<string>? TransportError;

    public BluezGattTransport(BluezAdapterSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _session.DevicePropertiesChanged += OnDevicePropertiesChanged;
        _session.CharacteristicValueChanged += OnCharacteristicValueChanged;
        _session.SessionError += OnSessionError;
    }

    public async Task<bool> ConnectAsync(string address, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(address))
            return false;

        await DisconnectAsync().ConfigureAwait(false);

        if (!await _session.EnsureConnectedAsync(ct).ConfigureAwait(false))
            return false;

        string normalizedAddr = address.Trim();
        var objects = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
        string? foundPath = null;
        BluezDeviceSnapshot? foundSnap = null;

        foreach (var kvp in objects)
        {
            if (kvp.Value.TryGetValue(BluezAdapterSession.DeviceInterface, out var props) &&
                BluezAdapterSession.TryExtractDeviceSnapshot(kvp.Key, props, out var snap) &&
                string.Equals(snap.Address, normalizedAddr, StringComparison.OrdinalIgnoreCase))
            {
                foundPath = kvp.Key;
                foundSnap = snap;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(foundPath))
        {
            TransportError?.Invoke($"BLE device {normalizedAddr} was not found in BlueZ. Scan first before connecting.");
            return false;
        }

        var resolvedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock)
        {
            _devicePath = foundPath;
            _servicesResolvedTcs = resolvedTcs;
        }

        if (foundSnap?.ServicesResolved == true)
        {
            resolvedTcs.TrySetResult(true);
        }

        try
        {
            if (foundSnap?.Connected != true)
            {
                await _session.ConnectDeviceAsync(foundPath, ct).ConfigureAwait(false);
            }

            // Re-check managed objects after ConnectAsync in case ServicesResolved already became true
            var postConnectObjects = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
            if (postConnectObjects.TryGetValue(foundPath, out var devIfaces) &&
                devIfaces.TryGetValue(BluezAdapterSession.DeviceInterface, out var devProps) &&
                BluezAdapterSession.TryGetBool(devProps, "ServicesResolved"))
            {
                resolvedTcs.TrySetResult(true);
            }

            if (!resolvedTcs.Task.IsCompleted)
            {
                await resolvedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(8000), ct).ConfigureAwait(false);
            }

            postConnectObjects = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
            BuildCharacteristicMap(foundPath, postConnectObjects);

            ConnectedAddress = normalizedAddr;
            ConnectedName = foundSnap?.Name;
            _connected = true;
            ConnectionStateChanged?.Invoke(true);
            return true;
        }
        catch (TimeoutException)
        {
            TransportError?.Invoke($"Timed out waiting for BlueZ GATT service discovery on {normalizedAddr}.");
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException)
        {
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            TransportError?.Invoke($"BlueZ connection error ({normalizedAddr}): {ex.Message}");
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }
        finally
        {
            lock (_stateLock)
            {
                _servicesResolvedTcs = null;
            }
        }
    }

    public async Task DisconnectAsync()
    {
        string? devPath;
        bool wasConnected;
        List<string> notifyPaths;

        lock (_stateLock)
        {
            devPath = _devicePath;
            _devicePath = null;
            wasConnected = _connected;
            _connected = false;
            _servicesResolvedTcs?.TrySetCanceled();
            _servicesResolvedTcs = null;
            notifyPaths = _notifiedCharPathToUuid.Keys.ToList();
            _notifiedCharPathToUuid.Clear();
            _characteristicPaths.Clear();
        }

        foreach (string charPath in notifyPaths)
        {
            try { await _session.SetCharacteristicNotifyAsync(charPath, enable: false).ConfigureAwait(false); } catch { }
        }

        if (!string.IsNullOrEmpty(devPath))
        {
            await _session.DisconnectDeviceAsync(devPath).ConfigureAwait(false);
        }

        ConnectedAddress = null;
        ConnectedName = null;

        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }
    }

    public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid)
        => _characteristicPaths.ContainsKey((serviceUuid, characteristicUuid));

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

        if (!_characteristicPaths.TryGetValue((serviceUuid, characteristicUuid), out string? charPath))
            return BleWriteResult.Fail(BleWriteFailureReason.CharacteristicNotFound);

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

            bool ok = await _session.WriteCharacteristicCommandAsync(charPath, payload, ct).ConfigureAwait(false);
            return ok
                ? BleWriteResult.Ok
                : BleWriteResult.Fail(BleWriteFailureReason.RejectedByStack, "BlueZ WriteValue(command) failed.");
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
        if (!_connected || !_characteristicPaths.TryGetValue((serviceUuid, characteristicUuid), out string? charPath))
            return null;

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return null;

            return await _session.ReadCharacteristicAsync(charPath, ct).ConfigureAwait(false);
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
        if (!_connected || !_characteristicPaths.TryGetValue((serviceUuid, characteristicUuid), out string? charPath))
            return false;

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return false;

            _notifiedCharPathToUuid[charPath] = characteristicUuid;
            bool ok = await _session.SetCharacteristicNotifyAsync(charPath, enable: true, ct).ConfigureAwait(false);
            if (!ok)
                _notifiedCharPathToUuid.TryRemove(charPath, out _);
            return ok;
        }
        catch
        {
            _notifiedCharPathToUuid.TryRemove(charPath, out _);
            return false;
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    private void BuildCharacteristicMap(
        string devicePath,
        Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> objects)
    {
        _characteristicPaths.Clear();

        var servicePathToUuid = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var kvp in objects)
        {
            if (!kvp.Key.StartsWith(devicePath + "/", StringComparison.Ordinal))
                continue;

            if (kvp.Value.TryGetValue(BluezAdapterSession.GattServiceInterface, out var svcProps))
            {
                string svcUuidStr = BluezAdapterSession.TryGetString(svcProps, "UUID");
                if (Guid.TryParse(svcUuidStr, out Guid svcUuid))
                {
                    servicePathToUuid[kvp.Key] = svcUuid;
                }
            }
        }

        foreach (var kvp in objects)
        {
            if (!kvp.Key.StartsWith(devicePath + "/", StringComparison.Ordinal))
                continue;

            if (!kvp.Value.TryGetValue(BluezAdapterSession.GattCharacteristicInterface, out var charProps))
                continue;

            string charUuidStr = BluezAdapterSession.TryGetString(charProps, "UUID");
            if (!Guid.TryParse(charUuidStr, out Guid charUuid))
                continue;

            if (!charProps.TryGetValue("Service", out VariantValue svcPathVal) ||
                svcPathVal.Type != VariantValueType.ObjectPath)
            {
                continue;
            }

            string svcPath = svcPathVal.GetObjectPathAsString();
            if (servicePathToUuid.TryGetValue(svcPath, out Guid serviceUuid))
            {
                _characteristicPaths[(serviceUuid, charUuid)] = kvp.Key;
            }
        }
    }

    private void OnDevicePropertiesChanged(string objectPath, string interfaceName, Dictionary<string, VariantValue> changed)
    {
        if (!string.Equals(objectPath, _devicePath, StringComparison.Ordinal))
            return;

        if (changed.TryGetValue("ServicesResolved", out VariantValue resolvedVal) &&
            resolvedVal.Type == VariantValueType.Bool &&
            resolvedVal.GetBool())
        {
            _servicesResolvedTcs?.TrySetResult(true);
        }

        if (changed.TryGetValue("Connected", out VariantValue connVal) &&
            connVal.Type == VariantValueType.Bool &&
            !connVal.GetBool() &&
            _connected)
        {
            _connected = false;
            _notifiedCharPathToUuid.Clear();
            _characteristicPaths.Clear();
            ConnectionStateChanged?.Invoke(false);
        }
    }

    private void OnCharacteristicValueChanged(string charPath, byte[] value)
    {
        if (_notifiedCharPathToUuid.TryGetValue(charPath, out Guid charUuid))
        {
            CharacteristicNotificationReceived?.Invoke(charUuid, value);
        }
    }

    private void OnSessionError(string error) => TransportError?.Invoke(error);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { DisconnectAsync().GetAwaiter().GetResult(); } catch { }
        _session.DevicePropertiesChanged -= OnDevicePropertiesChanged;
        _session.CharacteristicValueChanged -= OnCharacteristicValueChanged;
        _session.SessionError -= OnSessionError;
        _gattOpLock.Dispose();
    }
}
