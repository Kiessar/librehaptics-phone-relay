namespace LibreHaptics.HAL;

/// <summary>
/// Shared BLE advertisement name filters. Both bHaptics and TrueGear expose the same
/// Nordic UART GATT service UUID (6e400001-b5a3-f393-e0a9-e50e24dcca9e), so device
/// discovery MUST distinguish them by advertised name.
/// </summary>
public static class BleDeviceNameFilters
{
    public static bool IsBhapticsName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return name.Contains("Tact", StringComparison.OrdinalIgnoreCase)
            || name.Contains("bHaptics", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTrueGearName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return name.Contains(TrueGearBlePacketEncoder.DeviceNamePrefix, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Platform-neutral BLE adapter scanner boundary (Linux BlueZ D-Bus, Windows WinRT).
/// </summary>
public interface IBleScanner : IDisposable
{
    bool IsScanning { get; }

    event Action<DiscoveredBleDevice>? DeviceDiscovered;
    event Action<bool>? ScanningStateChanged;

    Task StartScanAsync(Func<string, bool> nameFilter, int timeoutMs = 12000, CancellationToken ct = default);
    Task StopScanAsync();
    IReadOnlyList<DiscoveredBleDevice> GetKnownSystemDevices(Func<string, bool> nameFilter);
}

/// <summary>
/// Categorized failure reason for a BLE GATT characteristic write attempt.
/// </summary>
public enum BleWriteFailureReason : byte
{
    None = 0,
    NotConnected = 1,
    CharacteristicNotFound = 2,
    Timeout = 3,
    Cancelled = 4,
    RejectedByStack = 5,
    TransportException = 6
}

/// <summary>
/// Detailed outcome of a BLE GATT write attempt.
/// </summary>
public readonly record struct BleWriteResult(
    bool Success,
    BleWriteFailureReason FailureReason = BleWriteFailureReason.None,
    string? ErrorDetail = null)
{
    public static BleWriteResult Ok => new(true, BleWriteFailureReason.None, null);

    public static BleWriteResult Fail(BleWriteFailureReason reason, string? detail = null)
        => new(false, reason, detail);
}

/// <summary>
/// Runtime TX diagnostics snapshot exposed by BLE hardware bridges.
/// </summary>
public readonly record struct BleTransportDiagnostics(
    long TotalWrites,
    long FailedWrites,
    long TimeoutWrites,
    double AverageWriteDurationMs,
    BleWriteFailureReason LastFailureReason,
    string? LastFailureDetail,
    bool LastEmergencyStopDelivered);

/// <summary>
/// Platform-neutral BLE GATT client boundary separating TX state machines in <c>LibreHaptics.HAL</c>
/// from native Linux BlueZ D-Bus and Windows WinRT transports.
/// </summary>
public interface IBleGattTransport : IDisposable
{
    bool IsConnected { get; }
    string? ConnectedAddress { get; }
    string? ConnectedName { get; }

    event Action<bool>? ConnectionStateChanged;
    event Action<Guid, byte[]>? CharacteristicNotificationReceived;
    event Action<string>? TransportError;

    Task<bool> ConnectAsync(string address, CancellationToken ct = default);
    Task DisconnectAsync();

    bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid);

    Task<bool> WriteWithoutResponseAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default);

    async Task<BleWriteResult> WriteWithoutResponseDetailedAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        if (!IsConnected)
            return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

        if (!HasCharacteristic(serviceUuid, characteristicUuid))
            return BleWriteResult.Fail(BleWriteFailureReason.CharacteristicNotFound);

        try
        {
            bool ok = await WriteWithoutResponseAsync(serviceUuid, characteristicUuid, payload, ct).ConfigureAwait(false);
            return ok ? BleWriteResult.Ok : BleWriteResult.Fail(BleWriteFailureReason.RejectedByStack);
        }
        catch (OperationCanceledException)
        {
            return BleWriteResult.Fail(BleWriteFailureReason.Cancelled);
        }
        catch (Exception ex)
        {
            return BleWriteResult.Fail(BleWriteFailureReason.TransportException, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    Task<byte[]?> ReadCharacteristicAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default);

    Task<bool> EnableNotificationsAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default);
}
