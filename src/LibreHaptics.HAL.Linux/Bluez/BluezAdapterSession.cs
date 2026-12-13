using System.Runtime.InteropServices;
using Tmds.DBus.Protocol;

namespace LibreHaptics.HAL.Linux.Bluez;

public sealed record BluezDeviceSnapshot(
    string ObjectPath,
    string Address,
    string Name,
    short Rssi,
    bool Connected,
    bool Paired,
    bool ServicesResolved);

internal sealed record BluezPropertiesChangedEvent(
    string ObjectPath,
    string InterfaceName,
    Dictionary<string, VariantValue> Changed);

/// <summary>
/// Manages a shared D-Bus system-bus session with <c>org.bluez</c>, ref-counted LE discovery,
/// ObjectManager queries, and GATT characteristic read/write/notify calls.
/// </summary>
public sealed class BluezAdapterSession : IDisposable
{
    public const string BluezService = "org.bluez";
    public const string ObjectManagerInterface = "org.freedesktop.DBus.ObjectManager";
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    public const string AdapterInterface = "org.bluez.Adapter1";
    public const string DeviceInterface = "org.bluez.Device1";
    public const string GattServiceInterface = "org.bluez.GattService1";
    public const string GattCharacteristicInterface = "org.bluez.GattCharacteristic1";

    private static readonly Dictionary<string, VariantValue> WriteCommandOptions = new()
    {
        ["type"] = VariantValue.String("command")
    };

    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);
    private readonly object _lock = new();

    private Connection? _connection;
    private IDisposable? _interfacesAddedSub;
    private IDisposable? _interfacesRemovedSub;
    private IDisposable? _propertiesChangedSub;
    private string? _adapterPath;
    private int _discoveryRefCount;
    private bool _disposed;

    public event Action<BluezDeviceSnapshot>? DeviceDiscoveredOrUpdated;
    public event Action<string, string, Dictionary<string, VariantValue>>? DevicePropertiesChanged;
    public event Action<string, byte[]>? CharacteristicValueChanged;
    public event Action<string>? SessionError;

    public async Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connection != null && _adapterPath != null)
            return true;

        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return false;

            if (_connection != null && _adapterPath != null)
                return true;

            string? systemAddr = Address.System;
            if (string.IsNullOrWhiteSpace(systemAddr))
            {
                ReportError("D-Bus system bus address is unavailable.");
                return false;
            }

            var conn = new Connection(systemAddr);
            try
            {
                await conn.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(2500), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                conn.Dispose();
                ReportError($"Unable to connect to Linux system D-Bus (is bluetoothd running?): {ex.Message}");
                return false;
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    conn.Dispose();
                    return false;
                }
                _connection = conn;
            }

            await SubscribeSignalsAsync(conn).ConfigureAwait(false);

            string? adapter = await ResolveAdapterPathAsync(conn, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(adapter))
                return false;

            _adapterPath = adapter;
            return true;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task<Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>> GetManagedObjectsAsync(
        CancellationToken ct = default)
    {
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false) || _connection == null)
            return new Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>();

        MessageBuffer msg = BuildGetManagedObjectsMessage(_connection);
        return await _connection.CallMethodAsync(
            msg,
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                return ReadInterfacesAndProperties(ref reader);
            },
            null).WaitAsync(TimeSpan.FromMilliseconds(3000), ct).ConfigureAwait(false);
    }

    public async Task<bool> AcquireDiscoveryAsync(CancellationToken ct = default)
    {
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false) || _connection == null || string.IsNullOrEmpty(_adapterPath))
            return false;

        await _discoveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_discoveryRefCount == 0)
            {
                try
                {
                    await _connection.CallMethodAsync(BuildSetDiscoveryFilterMessage(_connection, _adapterPath))
                        .WaitAsync(TimeSpan.FromMilliseconds(2000), ct)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Non-fatal: some older adapters reject optional discovery filters
                }

                try
                {
                    await _connection.CallMethodAsync(BuildSimpleMethodMessage(_connection, _adapterPath, AdapterInterface, "StartDiscovery"))
                        .WaitAsync(TimeSpan.FromMilliseconds(2500), ct)
                        .ConfigureAwait(false);
                }
                catch (DBusException ex) when (ex.ErrorName == "org.bluez.Error.InProgress")
                {
                    // Discovery is already active on this adapter; continue safely
                }
                catch (Exception ex)
                {
                    ReportError($"BlueZ StartDiscovery failed: {ex.Message}");
                    return false;
                }
            }

            _discoveryRefCount++;
            return true;
        }
        finally
        {
            _discoveryGate.Release();
        }
    }

    public async Task ReleaseDiscoveryAsync()
    {
        await _discoveryGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_discoveryRefCount <= 0)
                return;

            _discoveryRefCount--;
            if (_discoveryRefCount == 0 && _connection != null && !string.IsNullOrEmpty(_adapterPath))
            {
                try
                {
                    await _connection.CallMethodAsync(BuildSimpleMethodMessage(_connection, _adapterPath, AdapterInterface, "StopDiscovery"))
                        .WaitAsync(TimeSpan.FromMilliseconds(1500))
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
        finally
        {
            _discoveryGate.Release();
        }
    }

    public async Task<bool> ConnectDeviceAsync(string devicePath, CancellationToken ct = default)
    {
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false) || _connection == null)
            return false;

        await _connection.CallMethodAsync(BuildSimpleMethodMessage(_connection, devicePath, DeviceInterface, "Connect"))
            .WaitAsync(TimeSpan.FromMilliseconds(10_000), ct)
            .ConfigureAwait(false);
        return true;
    }

    public async Task DisconnectDeviceAsync(string devicePath)
    {
        Connection? conn = _connection;
        if (conn == null || string.IsNullOrEmpty(devicePath))
            return;

        try
        {
            await conn.CallMethodAsync(BuildSimpleMethodMessage(conn, devicePath, DeviceInterface, "Disconnect"))
                .WaitAsync(TimeSpan.FromMilliseconds(2000))
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task<bool> WriteCharacteristicCommandAsync(string charPath, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        Connection? conn = _connection;
        if (conn == null || string.IsNullOrEmpty(charPath))
            return false;

        MessageBuffer msg = BuildCharWriteMessage(conn, charPath, payload);
        await conn.CallMethodAsync(msg)
            .WaitAsync(TimeSpan.FromMilliseconds(1500), ct)
            .ConfigureAwait(false);
        return true;
    }

    public async Task<byte[]?> ReadCharacteristicAsync(string charPath, CancellationToken ct = default)
    {
        Connection? conn = _connection;
        if (conn == null || string.IsNullOrEmpty(charPath))
            return null;

        MessageBuffer msg = BuildCharReadMessage(conn, charPath);
        return await conn.CallMethodAsync(
            msg,
            static (Message message, object? _) => message.GetBodyReader().ReadArrayOfByte(),
            null).WaitAsync(TimeSpan.FromMilliseconds(2000), ct).ConfigureAwait(false);
    }

    public async Task<bool> SetCharacteristicNotifyAsync(string charPath, bool enable, CancellationToken ct = default)
    {
        Connection? conn = _connection;
        if (conn == null || string.IsNullOrEmpty(charPath))
            return false;

        string method = enable ? "StartNotify" : "StopNotify";
        await conn.CallMethodAsync(BuildSimpleMethodMessage(conn, charPath, GattCharacteristicInterface, method))
            .WaitAsync(TimeSpan.FromMilliseconds(2500), ct)
            .ConfigureAwait(false);
        return true;
    }

    public static bool TryExtractDeviceSnapshot(
        string objectPath,
        IReadOnlyDictionary<string, VariantValue> props,
        out BluezDeviceSnapshot snapshot)
    {
        string addr = TryGetString(props, "Address");
        if (string.IsNullOrWhiteSpace(addr))
        {
            snapshot = default!;
            return false;
        }

        string name = TryGetString(props, "Name");
        if (string.IsNullOrWhiteSpace(name))
            name = TryGetString(props, "Alias");

        short rssi = TryGetRssi(props);
        bool connected = TryGetBool(props, "Connected");
        bool paired = TryGetBool(props, "Paired");
        bool servicesResolved = TryGetBool(props, "ServicesResolved");

        snapshot = new BluezDeviceSnapshot(objectPath, addr, name, rssi, connected, paired, servicesResolved);
        return true;
    }

    private async Task SubscribeSignalsAsync(Connection conn)
    {
        _interfacesAddedSub = await conn.AddMatchAsync<(string ObjectPath, Dictionary<string, Dictionary<string, VariantValue>> Interfaces)>(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = BluezService,
                Path = "/",
                Interface = ObjectManagerInterface,
                Member = "InterfacesAdded"
            },
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                string objPath = reader.ReadObjectPathAsString();
                var ifaces = ReadInterfacePropertiesMap(ref reader);
                return (objPath, ifaces);
            },
            (Exception? ex, (string ObjectPath, Dictionary<string, Dictionary<string, VariantValue>> Interfaces) value, object? _, object? _) =>
            {
                if (ex != null)
                    return;
                var (objPath, ifaces) = value;
                if (ifaces.TryGetValue(DeviceInterface, out var props) &&
                    TryExtractDeviceSnapshot(objPath, props, out var snapshot))
                {
                    DeviceDiscoveredOrUpdated?.Invoke(snapshot);
                }
            },
            ObserverFlags.None,
            null,
            null,
            false).ConfigureAwait(false);

        _interfacesRemovedSub = await conn.AddMatchAsync<(string ObjectPath, string[] Interfaces)>(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = BluezService,
                Path = "/",
                Interface = ObjectManagerInterface,
                Member = "InterfacesRemoved"
            },
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                string objPath = reader.ReadObjectPathAsString();
                string[] removed = reader.ReadArrayOfString();
                return (objPath, removed);
            },
            static (Exception? _, (string ObjectPath, string[] Interfaces) _, object? _, object? _) => { },
            ObserverFlags.None,
            null,
            null,
            false).ConfigureAwait(false);

        _propertiesChangedSub = await conn.AddMatchAsync<BluezPropertiesChangedEvent>(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = BluezService,
                Interface = PropertiesInterface,
                Member = "PropertiesChanged"
            },
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                string ifaceName = reader.ReadString();
                Dictionary<string, VariantValue> changed = reader.ReadDictionaryOfStringToVariantValue();
                _ = reader.ReadArrayOfString(); // invalidated
                return new BluezPropertiesChangedEvent(message.PathAsString ?? string.Empty, ifaceName, changed);
            },
            OnPropertiesChangedNotification,
            ObserverFlags.None,
            null,
            null,
            false).ConfigureAwait(false);
    }

    private void OnPropertiesChangedNotification(
        Exception? ex,
        BluezPropertiesChangedEvent evt,
        object? readerState,
        object? handlerState)
    {
        if (ex != null || evt is null)
            return;
        if (string.Equals(evt.InterfaceName, DeviceInterface, StringComparison.Ordinal))
        {
            DevicePropertiesChanged?.Invoke(evt.ObjectPath, evt.InterfaceName, evt.Changed);
            if (evt.Changed.ContainsKey("Name") || evt.Changed.ContainsKey("Alias") || evt.Changed.ContainsKey("RSSI"))
            {
                // Partial device property updates are re-synced by active scanners using object path
                string name = TryGetString(evt.Changed, "Name");
                if (string.IsNullOrWhiteSpace(name))
                    name = TryGetString(evt.Changed, "Alias");

                short rssi = TryGetRssi(evt.Changed);
                string addr = ExtractAddressFromDevicePath(evt.ObjectPath);
                if (!string.IsNullOrEmpty(addr))
                {
                    DeviceDiscoveredOrUpdated?.Invoke(new BluezDeviceSnapshot(
                        evt.ObjectPath,
                        addr,
                        name,
                        rssi,
                        TryGetBool(evt.Changed, "Connected"),
                        TryGetBool(evt.Changed, "Paired"),
                        TryGetBool(evt.Changed, "ServicesResolved")));
                }
            }
        }
        else if (string.Equals(evt.InterfaceName, GattCharacteristicInterface, StringComparison.Ordinal))
        {
            if (evt.Changed.TryGetValue("Value", out VariantValue val) &&
                val.Type == VariantValueType.Array)
            {
                try
                {
                    byte[] bytes = val.GetArray<byte>();
                    CharacteristicValueChanged?.Invoke(evt.ObjectPath, bytes);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<string?> ResolveAdapterPathAsync(Connection conn, CancellationToken ct)
    {
        try
        {
            MessageBuffer msg = BuildGetManagedObjectsMessage(conn);
            var objects = await conn.CallMethodAsync(
                msg,
                static (Message message, object? _) =>
                {
                    var reader = message.GetBodyReader();
                    return ReadInterfacesAndProperties(ref reader);
                },
                null).WaitAsync(TimeSpan.FromMilliseconds(2500), ct).ConfigureAwait(false);

            string? fallbackAdapter = null;
            foreach (var kvp in objects)
            {
                if (!kvp.Value.TryGetValue(AdapterInterface, out var props))
                    continue;

                fallbackAdapter ??= kvp.Key;
                if (TryGetBool(props, "Powered"))
                    return kvp.Key;
            }

            if (fallbackAdapter == null)
            {
                ReportError("No Bluetooth adapter was found in BlueZ.");
                return null;
            }

            ReportError("Bluetooth adapter is powered off. Enable Bluetooth in system settings.");
            return null;
        }
        catch (Exception ex)
        {
            ReportError($"Failed to query BlueZ adapters: {ex.Message}");
            return null;
        }
    }

    private static string ExtractAddressFromDevicePath(string objectPath)
    {
        // /org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF -> AA:BB:CC:DD:EE:FF
        int idx = objectPath.LastIndexOf("/dev_", StringComparison.Ordinal);
        if (idx < 0 || idx + 22 > objectPath.Length)
            return string.Empty;

        string raw = objectPath.Substring(idx + 5);
        return raw.Length == 17 ? raw.Replace('_', ':') : string.Empty;
    }

    private void ReportError(string msg) => SessionError?.Invoke(msg);

    public static string TryGetString(IReadOnlyDictionary<string, VariantValue> dict, string key)
    {
        if (dict.TryGetValue(key, out VariantValue val) && val.Type == VariantValueType.String)
            return val.GetString();
        return string.Empty;
    }

    public static bool TryGetBool(IReadOnlyDictionary<string, VariantValue> dict, string key)
    {
        if (dict.TryGetValue(key, out VariantValue val) && val.Type == VariantValueType.Bool)
            return val.GetBool();
        return false;
    }

    public static short TryGetRssi(IReadOnlyDictionary<string, VariantValue> dict)
    {
        if (!dict.TryGetValue("RSSI", out VariantValue val))
            return -99;

        return val.Type switch
        {
            VariantValueType.Int16 => val.GetInt16(),
            VariantValueType.Int32 => (short)Math.Clamp(val.GetInt32(), short.MinValue, short.MaxValue),
            _ => -99
        };
    }

    private static Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> ReadInterfacesAndProperties(ref Reader reader)
    {
        var result = new Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>(StringComparer.Ordinal);
        ArrayEnd objEnd = reader.ReadDictionaryStart();
        while (reader.HasNext(objEnd))
        {
            string objPath = reader.ReadObjectPathAsString();
            result[objPath] = ReadInterfacePropertiesMap(ref reader);
        }
        return result;
    }

    private static Dictionary<string, Dictionary<string, VariantValue>> ReadInterfacePropertiesMap(ref Reader reader)
    {
        var ifaces = new Dictionary<string, Dictionary<string, VariantValue>>(StringComparer.Ordinal);
        ArrayEnd ifEnd = reader.ReadDictionaryStart();
        while (reader.HasNext(ifEnd))
        {
            string iface = reader.ReadString();
            ifaces[iface] = reader.ReadDictionaryOfStringToVariantValue();
        }
        return ifaces;
    }

    private static MessageBuffer BuildGetManagedObjectsMessage(Connection conn)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: "/",
            @interface: ObjectManagerInterface,
            member: "GetManagedObjects",
            signature: string.Empty,
            flags: MessageFlags.None);
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildSimpleMethodMessage(Connection conn, string path, string @interface, string member)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: path,
            @interface: @interface,
            member: member,
            signature: string.Empty,
            flags: MessageFlags.None);
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildSetDiscoveryFilterMessage(Connection conn, string adapterPath)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: adapterPath,
            @interface: AdapterInterface,
            member: "SetDiscoveryFilter",
            signature: "a{sv}",
            flags: MessageFlags.None);
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["Transport"] = VariantValue.String("le")
        });
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildCharWriteMessage(Connection conn, string charPath, ReadOnlyMemory<byte> payload)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: charPath,
            @interface: GattCharacteristicInterface,
            member: "WriteValue",
            signature: "aya{sv}",
            flags: MessageFlags.None);
        if (MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment) &&
            segment.Array != null &&
            segment.Offset == 0 &&
            segment.Count == segment.Array.Length)
        {
            writer.WriteArray(segment.Array);
        }
        else
        {
            ReadOnlySpan<byte> span = payload.Span;
            ArrayStart arrayStart = writer.WriteArrayStart(DBusType.Byte);
            for (int i = 0; i < span.Length; i++)
            {
                writer.WriteByte(span[i]);
            }
            writer.WriteArrayEnd(arrayStart);
        }
        writer.WriteDictionary(WriteCommandOptions);
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildCharReadMessage(Connection conn, string charPath)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: charPath,
            @interface: GattCharacteristicInterface,
            member: "ReadValue",
            signature: "a{sv}",
            flags: MessageFlags.None);
        writer.WriteDictionary(new Dictionary<string, VariantValue>());
        return writer.CreateMessage();
    }

    public void Dispose()
    {
        Connection? conn;
        IDisposable? sub1;
        IDisposable? sub2;
        IDisposable? sub3;

        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;

            conn = _connection;
            sub1 = _interfacesAddedSub;
            sub2 = _interfacesRemovedSub;
            sub3 = _propertiesChangedSub;
            _connection = null;
            _interfacesAddedSub = null;
            _interfacesRemovedSub = null;
            _propertiesChangedSub = null;
        }

        try { sub1?.Dispose(); } catch { }
        try { sub2?.Dispose(); } catch { }
        try { sub3?.Dispose(); } catch { }
        try { conn?.Dispose(); } catch { }
        _connectGate.Dispose();
        _discoveryGate.Dispose();
    }
}
