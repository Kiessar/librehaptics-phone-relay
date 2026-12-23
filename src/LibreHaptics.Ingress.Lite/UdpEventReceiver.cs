using System.Net;
using System.Net.Sockets;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Lokalny odbiornik UDP (domyślnie 127.0.0.1:19800) dla surowych 64-bajtowych pakietów <see cref="LH_EventPacket"/>
/// wysyłanych przez mody VR (LemonLoader / natywne biblioteki .so).
/// W trybie phone relay (bindAddress + accessKey) przyjmuje z LAN wyłącznie ramki opakowane
/// <c>LHK1 + HMAC-SHA256(key, payload)[0..4]</c>; loopback nadal wysyła zwykłe pakiety.
/// </summary>
public sealed class UdpEventReceiver : IDisposable
{
    public const int DefaultPort = 19800;

    private readonly LoomLiteEngine _engine;
    private readonly int _listenPort;
    private readonly IPAddress _bindAddress;
    private readonly string? _accessKey;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private bool _disposed;

    public int BoundPort { get; private set; }
    public long ReceivedPacketCount { get; private set; }
    public long RejectedUnauthorizedCount { get; private set; }
    public bool IsRunning => _receiveTask is { IsCompleted: false };

    /// <summary>
    /// Zdarzenie wywoływane przy odbiorze ramki kontrolnej <see cref="LH_ControlOp.SetActiveGame"/> z identyfikatorem gry.
    /// </summary>
    public event Action<string>? ActiveGameAnnounced;

    public UdpEventReceiver(
        LoomLiteEngine engine,
        int listenPort = DefaultPort,
        IPAddress? bindAddress = null,
        string? accessKey = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _listenPort = listenPort;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        _accessKey = accessKey?.Trim();
    }

    /// <summary>
    /// Wraps a plain LH ABI datagram for LAN transport to a phone-relay receiver:
    /// "LHK1" + HMAC-SHA256(accessKey, payload)[0..4] + payload.
    /// Loopback senders (mods, desktop Player) keep sending unwrapped 64-byte packets.
    /// </summary>
    public static byte[] BuildKeyedDatagram(string accessKey, ReadOnlySpan<byte> payload) =>
        IngressSecurity.BuildKeyedUdpDatagram(accessKey, payload);

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_receiveTask != null) return;

        UdpClient? client = null;
        try
        {
            client = new UdpClient(_bindAddress.AddressFamily);
            PacketBatchDispatcher.DisableWindowsUdpConnReset(client.Client);
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(_bindAddress, _listenPort));

            _udpClient = client;
            BoundPort = ((IPEndPoint)_udpClient.Client.LocalEndPoint!).Port;
            _cts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        }
        catch
        {
            client?.Dispose();
            _udpClient = null;
            _cts?.Dispose();
            _cts = null;
            _receiveTask = null;
            throw;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        if (_udpClient == null) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udpClient.ReceiveAsync(ct).ConfigureAwait(false);
                HandleDatagram(result.Buffer, result.RemoteEndPoint);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Izolacja błędów sieciowych — nigdy nie przerywa pracy silnika DSP
            }
        }
    }

    private void HandleDatagram(byte[] buffer, IPEndPoint remote)
    {
        bool isLoopback = IngressSecurity.IsLoopback(remote.Address);
        if (!IngressSecurity.TryUnwrapUdpDatagram(buffer, isLoopback, _accessKey, out var payload))
        {
            RejectedUnauthorizedCount++;
            return;
        }
        ProcessDatagram(payload);
    }

    /// <summary>
    /// Przetwarza datagram zawierający jeden lub wiele 64-bajtowych pakietów LH_EventPacket.
    /// Jeśli wielopakietowa paczka (batch) współdzieli niezerowy <see cref="LH_EventPacket.effect_hash"/>
    /// i pierwszy pakiet został nadpisany przez plik <c>.lhfx</c>, pozostałe pakiety z tym samym hashem
    /// w obrębie tego datagramu są pomijane (zapobiega wielokrotnemu wyzwoleniu jednego zasobu <c>.lhfx</c>).
    /// </summary>
    public int ProcessDatagram(ReadOnlySpan<byte> data)
    {
        int packetSize = LH_EventPacket.PacketSizeBytes;
        int count = data.Length / packetSize;
        HashSet<uint>? overriddenHashesInDatagram = null;

        for (int i = 0; i < count; i++)
        {
            var slice = data.Slice(i * packetSize, packetSize);
            PacketBatchDispatcher.DispatchPacket(_engine, slice, ref overriddenHashesInDatagram, ActiveGameAnnounced);
            ReceivedPacketCount++;
        }
        return count;
    }

    /// <summary>
    /// Buduje 64-bajtową ramkę kontrolną <see cref="LH_ControlOp.SetActiveGame"/> (przydatne w testach i narzędziach).
    /// </summary>
    public static byte[] BuildSetActiveGameControlPacket(string gameId)
    {
        var buffer = new byte[LH_EventPacket.PacketSizeBytes];
        buffer[13] = (byte)LH_PayloadType.Control; // offset 0x0D
        buffer[36] = (byte)LH_ControlOp.SetActiveGame; // offset 0x24
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(gameId.Trim());
            int len = Math.Min(utf8.Length, 24);
            Buffer.BlockCopy(utf8, 0, buffer, 40, len);
        }
        return buffer;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _udpClient?.Dispose();
        _udpClient = null;
        try
        {
            _receiveTask?.Wait(300);
        }
        catch
        {
            // Ignorujemy anulowanie zadania
        }
        _receiveTask = null;
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
