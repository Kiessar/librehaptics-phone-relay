using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

/// <summary>
/// Otwarty mostek binarny UDP dla urządzeń DIY (ESP32 / Arduino po Wi-Fi),
/// implementujący oficjalny kanoniczny protokół <b>LibreHaptics DIY v1</b> (domyślny port UDP <c>19900</c>).
/// <para>
/// Kanoniczny układ ramki LibreHaptics DIY v1 (6 B nagłówka + N B PWM + 2 B CRC):
/// <c>[0x4C, 0x48]</c> (<c>"LH"</c>), <c>[ver=0x01]</c>, <c>[seq uint8]</c>, <c>[flags uint8]</c>,
/// <c>[count uint8]</c>, <c>[pwm[0..count-1] uint8]</c>, <c>[crc16_hi, crc16_lo]</c>
/// (big-endian <b>CRC-16 CCITT</b>, wielomian <c>0x1021</c>, wartość początkowa <c>0xFFFF</c>).
/// </para>
/// <para>
/// Wykorzystuje nieblokujący mailbox wysyłkowy, Peak-Hold Latch, throttling (domyślnie <c>50 Hz</c> / <c>20 ms</c>
/// bezpieczny dla stosu Wi-Fi ESP32/Pico W) oraz 256-elementową tablicę LUT dla CRC-16 CCITT.
/// </para>
/// </summary>
public sealed class DiyUdpBridge : IHardwareBridge
{
    public const int DefaultPort = 19900;
    public const byte ProtocolVersion = 0x01;
    public const int HeaderLength = 6;
    public const byte FlagEmergencyStop = 1 << 0;
    public const int DefaultMinFrameIntervalMs = 20; // 50 Hz — bezpieczny limit dla ESP32 / Pico W

    private static readonly ushort[] Crc16CcittTable = BuildCrc16CcittTable();

    private readonly IReadOnlyList<ActuatorDefinition> _topology;
    private readonly PeakHoldFrameLatch _latch;
    private readonly byte[] _frameBuffer;
    private readonly byte[] _eStopBuffer;
    private readonly float[] _senderGainsScratch;
    private readonly AutoResetEvent _wakeSignal = new(false);
    private readonly object _sync = new();

    private UdpClient? _udpClient;
    private IPEndPoint? _remoteEndPoint;
    private CancellationTokenSource? _senderCts;
    private Task? _senderTask;
    private byte _sequence;
    private bool _disposed;

    public string TargetHost { get; }
    public int TargetPort { get; }
    public int MinFrameIntervalMs { get; }

    public string BridgeId => "lh.bridge.diy.udp";
    public string DeviceName => $"DIY ESP32 UDP ({TargetHost}:{TargetPort})";
    public SupportedModalities Modalities => SupportedModalities.Vibration;
    public bool IsConnected { get; private set; }
    public byte BatteryLevelPct => 100;

    public DiyUdpBridge(
        string targetHost = "192.168.1.100",
        int targetPort = DefaultPort,
        IReadOnlyList<ActuatorDefinition>? customTopology = null,
        int minFrameIntervalMs = DefaultMinFrameIntervalMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        if (targetPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(targetPort));

        TargetHost = targetHost;
        TargetPort = targetPort;
        MinFrameIntervalMs = Math.Max(1, minFrameIntervalMs);
        _topology = customTopology ?? DeviceTopologies.CreateDiy16();
        if (_topology.Count > 254)
            throw new ArgumentException("Maksymalna liczba kanałów protokołu DIY UDP to 254.");

        _latch = new PeakHoldFrameLatch(_topology.Count, MinFrameIntervalMs);
        _frameBuffer = new byte[HeaderLength + _topology.Count + 2];
        _eStopBuffer = new byte[HeaderLength + _topology.Count + 2];
        _senderGainsScratch = new float[_topology.Count];
    }

    public ActuatorLatencyProfile GetLatencyProfile() => new(5.0f, 12.0f, false);
    public float MaxTextureModulationHz => 12f;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    public bool Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StopSenderLoop();
        lock (_sync)
        {
            _udpClient?.Dispose();
            IPAddress ip;
            if (IPAddress.TryParse(TargetHost, out var parsed))
            {
                ip = parsed;
            }
            else
            {
                var candidates = Dns.GetHostAddresses(TargetHost);
                ip = candidates.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? candidates.FirstOrDefault()
                    ?? throw new InvalidOperationException($"Nie można rozwiązać adresu IP dla '{TargetHost}'.");
            }
            _remoteEndPoint = new IPEndPoint(ip, TargetPort);
            _udpClient = new UdpClient(ip.AddressFamily);
            _latch.Reset();
            IsConnected = true;
            StartSenderLoopLocked();
            return true;
        }
    }

    public void Shutdown()
    {
        lock (_sync)
        {
            IsConnected = false;
            _latch.Reset();
        }

        StopSenderLoop();

        lock (_sync)
        {
            _udpClient?.Dispose();
            _udpClient = null;
            _remoteEndPoint = null;
        }
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
    {
        if (!IsConnected || _disposed) return;

        _latch.Latch(actuatorGains, ems);
        try { _wakeSignal.Set(); } catch { }
    }

    private void StartSenderLoopLocked()
    {
        _senderCts = new CancellationTokenSource();
        var ct = _senderCts.Token;
        _senderTask = Task.Run(() => SenderLoop(ct), ct);
    }

    private void StopSenderLoop()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_sync)
        {
            cts = _senderCts;
            task = _senderTask;
            _senderCts = null;
            _senderTask = null;
        }

        if (cts == null) return;
        cts.Cancel();
        try { _wakeSignal.Set(); } catch { }
        try { task?.Wait(250); } catch { }
        cts.Dispose();
    }

    private void SenderLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            long now = Stopwatch.GetTimestamp();
            if (_latch.TryConsumeReadyFrame(now, _senderGainsScratch, out _, out _))
            {
                lock (_sync)
                {
                    if (_udpClient == null || _remoteEndPoint == null || !IsConnected)
                        continue;

                    try
                    {
                        int length = EncodeFrame(_senderGainsScratch, flags: 0, _sequence++, _frameBuffer);
                        _udpClient.Send(_frameBuffer, length, _remoteEndPoint);
                    }
                    catch
                    {
                        // Błąd gniazda UDP nie może przerwać pętli nadawczej
                    }
                }
                continue;
            }

            int waitMs = _latch.GetRemainingWaitMs(now);
            try
            {
                _wakeSignal.WaitOne(waitMs);
            }
            catch
            {
                break;
            }
        }
    }

    public void EmergencyStop()
    {
        _latch.Reset();
        lock (_sync)
        {
            if (_udpClient == null || _remoteEndPoint == null) return;
            try
            {
                int length = EncodeFrame(ReadOnlySpan<float>.Empty, FlagEmergencyStop, _sequence++, _eStopBuffer);
                _udpClient.Send(_eStopBuffer, length, _remoteEndPoint);
            }
            catch
            {
                // Ignorujemy błędy sieci przy E-Stop
            }
        }
    }

    /// <summary>
    /// Koduje kanoniczną ramkę binarną <b>LibreHaptics DIY v1</b> wraz z big-endian sumą kontrolną CRC-16 CCITT (<c>0x1021</c>, init <c>0xFFFF</c>):
    /// <c>[0x4C, 0x48, 0x01, seq, flags, count, pwm[0..count-1], crcHi, crcLo]</c>.
    /// </summary>
    public int EncodeFrame(ReadOnlySpan<float> actuatorGains, byte flags, byte sequence, Span<byte> destination)
    {
        int channelCount = _topology.Count;
        int totalLength = HeaderLength + channelCount + 2;
        if (destination.Length < totalLength)
            throw new ArgumentException("Docelowy bufor jest za mały dla ramki DIY UDP.");

        destination[0] = 0x4C; // 'L'
        destination[1] = 0x48; // 'H'
        destination[2] = ProtocolVersion; // 0x01 (LibreHaptics DIY v1)
        destination[3] = sequence;
        destination[4] = flags;
        destination[5] = (byte)channelCount;

        for (int i = 0; i < channelCount; i++)
        {
            float val = (flags & FlagEmergencyStop) == 0 && i < actuatorGains.Length
                ? Math.Clamp(actuatorGains[i], 0f, 1f)
                : 0f;
            destination[HeaderLength + i] = (byte)MathF.Round(val * 255f);
        }

        ushort crc = ComputeCrc16Ccitt(destination[..(HeaderLength + channelCount)]);
        destination[HeaderLength + channelCount] = (byte)(crc >> 8);
        destination[HeaderLength + channelCount + 1] = (byte)(crc & 0xFF);
        return totalLength;
    }

    public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        for (int i = 0; i < data.Length; i++)
        {
            int tableIndex = ((crc >> 8) ^ data[i]) & 0xFF;
            crc = (ushort)((crc << 8) ^ Crc16CcittTable[tableIndex]);
        }
        return crc;
    }

    private static ushort[] BuildCrc16CcittTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort crc = (ushort)(i << 8);
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
            }
            table[i] = crc;
        }
        return table;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyStop();
        Shutdown();
        _wakeSignal.Dispose();
    }
}
