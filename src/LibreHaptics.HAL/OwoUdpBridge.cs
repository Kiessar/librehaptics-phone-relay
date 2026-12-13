using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

/// <summary>
/// Mostek UDP dla kamizelki EMS OWO Skin (Wi-Fi UDP).
/// Domyślny port docelowy: 54020 (z blokadą pętli zwrotnej na adresy loopback, Peak-Hold Latch
/// oraz nieblokującym wątkiem wysyłki z bezalokacyjnym formatowaniem UTF-8).
/// </summary>
public sealed class OwoUdpBridge : IHardwareBridge
{
    public const int DefaultPort = 54020;
    public const int DefaultDiscoveryPort = 54010;
    public const double DefaultMinFrameIntervalMs = 10.0; // maks. 100 Hz

    private static readonly byte[] StopCommandBytes = Encoding.UTF8.GetBytes("STOP");

    private readonly IReadOnlyList<ActuatorDefinition> _topology = DeviceTopologies.CreateOwoSkin10();
    private readonly PeakHoldFrameLatch _latch = new(10, DefaultMinFrameIntervalMs);
    private readonly int[] _lastSentIntensities = new int[10];
    private readonly float[] _senderGainsScratch = new float[10];
    private readonly byte[] _utf8FrameBuffer = new byte[256];
    private readonly byte[] _eStopFrameBuffer = new byte[256];
    private readonly AutoResetEvent _wakeSignal = new(false);
    private readonly object _sync = new();

    private UdpClient? _udpClient;
    private IPEndPoint? _remoteEndPoint;
    private CancellationTokenSource? _senderCts;
    private Task? _senderTask;
    private int _lastSentFreqHz = -1;
    private int _lastSentPulseWidthUs = -1;
    private bool _disposed;

    public string TargetHost { get; private set; }
    public int TargetPort { get; private set; }
    public int DiscoveryPort { get; private set; }
    public int? GuardedLocalOwoServerPort { get; private set; }

    public string BridgeId => "lh.bridge.owo.udp";
    public string DeviceName => $"OWO Skin ({TargetHost}:{TargetPort})";
    public SupportedModalities Modalities => SupportedModalities.EMS;
    public bool IsConnected { get; private set; }
    public byte BatteryLevelPct { get; private set; } = 100;

    /// <summary>
    /// Tworzy mostek UDP dla OWO Skin z walidacją pętli zwrotnej (Loopback Guard).
    /// </summary>
    /// <param name="targetHost">Adres IP kamizelki OWO w sieci lokalnej (nie może być adresem loopback).</param>
    /// <param name="targetPort">Port UDP docelowy (domyślnie 54020).</param>
    /// <param name="discoveryPort">Opcjonalny port rozgłaszania/discovery (domyślnie 54010).</param>
    /// <param name="virtualOwoServerPort">Opcjonalny port lokalnego wirtualnego serwera OWO do dodatkowej ochrony przed kolizją.</param>
    public OwoUdpBridge(
        string targetHost = "192.168.1.50",
        int targetPort = DefaultPort,
        int discoveryPort = DefaultDiscoveryPort,
        int? virtualOwoServerPort = DefaultPort)
    {
        ValidateTargetEndpoint(targetHost, targetPort, virtualOwoServerPort);
        TargetHost = targetHost;
        TargetPort = targetPort;
        DiscoveryPort = discoveryPort;
        GuardedLocalOwoServerPort = virtualOwoServerPort;
    }

    /// <summary>
    /// Sprawdza, czy docelowy host/port nie tworzy pętli zwrotnej (Loopback Guard).
    /// </summary>
    public static void ValidateTargetEndpoint(string targetHost, int targetPort, int? localVirtualOwoPort = DefaultPort)
    {
        if (string.IsNullOrWhiteSpace(targetHost))
            throw new ArgumentException("Docelowy adres IP OWO nie może być pusty.", nameof(targetHost));

        if (targetPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(targetPort), "Port UDP musi być w zakresie 1..65535.");

        string trimmed = targetHost.Trim();
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Loopback Guard: adres 'localhost' jest zablokowany dla OwoUdpBridge, aby zapobiec zapętleniu z VirtualOwoServer.");

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
                throw new InvalidOperationException($"Loopback Guard: adres '{trimmed}' jest adresem lokalnym/loopback i jest zablokowany dla OwoUdpBridge.");
        }
        else
        {
            try
            {
                var addresses = Dns.GetHostAddresses(trimmed);
                if (addresses.Any(IPAddress.IsLoopback))
                    throw new InvalidOperationException($"Loopback Guard: host '{trimmed}' rozwiązuje się na adres loopback.");
            }
            catch (SocketException)
            {
                // Host poza DNS w trybie offline może zostać zweryfikowany przy Initialize()
            }
        }

        if (localVirtualOwoPort.HasValue && targetPort == localVirtualOwoPort.Value && IsLocalMachineAddress(trimmed))
        {
            throw new InvalidOperationException($"Loopback Guard: docelowy endpoint {trimmed}:{targetPort} koliduje z lokalnym VirtualOwoServer.");
        }
    }

    private static bool IsLocalMachineAddress(string host)
    {
        if (!IPAddress.TryParse(host, out var ip))
            return false;
        if (IPAddress.IsLoopback(ip))
            return true;

        try
        {
            string hostName = Dns.GetHostName();
            return Dns.GetHostAddresses(hostName).Any(localIp => localIp.Equals(ip));
        }
        catch
        {
            return false;
        }
    }

    public void UpdateEndpoint(string targetHost, int targetPort, int? virtualOwoServerPort = null)
    {
        int? guardedPort = virtualOwoServerPort ?? GuardedLocalOwoServerPort;
        ValidateTargetEndpoint(targetHost, targetPort, guardedPort);

        bool wasConnected = IsConnected;
        if (wasConnected) Shutdown();
        lock (_sync)
        {
            TargetHost = targetHost;
            TargetPort = targetPort;
            GuardedLocalOwoServerPort = guardedPort;
        }
        if (wasConnected) Initialize();
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Ems;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    public bool Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateTargetEndpoint(TargetHost, TargetPort, GuardedLocalOwoServerPort);

        StopSenderLoop();

        lock (_sync)
        {
            _udpClient?.Dispose();
            if (!IPAddress.TryParse(TargetHost, out var ip))
            {
                var candidates = Dns.GetHostAddresses(TargetHost).Where(a => !IPAddress.IsLoopback(a)).ToArray();
                var resolved = candidates.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? candidates.FirstOrDefault()
                    ?? throw new InvalidOperationException($"Nie można rozwiązać bezpiecznego adresu IP dla '{TargetHost}'.");
                ip = resolved;
            }

            if (IPAddress.IsLoopback(ip))
                throw new InvalidOperationException($"Loopback Guard: odmowa otwarcia gniazda na adres loopback {ip}.");

            _remoteEndPoint = new IPEndPoint(ip, TargetPort);
            _udpClient = new UdpClient(ip.AddressFamily);
            Array.Fill(_lastSentIntensities, -1);
            _lastSentFreqHz = -1;
            _lastSentPulseWidthUs = -1;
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
        Span<int> quantized = stackalloc int[10];

        while (!ct.IsCancellationRequested)
        {
            long now = Stopwatch.GetTimestamp();
            if (_latch.TryConsumeReadyFrame(now, _senderGainsScratch, out var ems, out _))
            {
                int freqHz = ems is { Enabled: true } && float.IsFinite(ems.Value.FrequencyHz)
                    ? Math.Clamp((int)MathF.Round(ems.Value.FrequencyHz), 1, 150)
                    : 100;
                int pulseWidthUs = ems is { Enabled: true } && float.IsFinite(ems.Value.PulseWidthUs)
                    ? Math.Clamp((int)MathF.Round(ems.Value.PulseWidthUs), 10, 250)
                    : 200;

                float currentScale = ComputeEffectiveCurrentScale(ems);

                // Normalize spatial gains by frame peak so currentScale is applied linearly without quadratic E^2 loss
                float maxGain = 0f;
                for (int i = 0; i < 10; i++)
                {
                    float g = float.IsFinite(_senderGainsScratch[i]) ? Math.Clamp(_senderGainsScratch[i], 0f, 1f) : 0f;
                    _senderGainsScratch[i] = g;
                    if (g > maxGain) maxGain = g;
                }

                bool changed = freqHz != _lastSentFreqHz || pulseWidthUs != _lastSentPulseWidthUs;
                for (int i = 0; i < 10; i++)
                {
                    float spatialRatio = maxGain > 0.01f ? _senderGainsScratch[i] / maxGain : 0f;
                    int val = Math.Clamp((int)MathF.Round(spatialRatio * currentScale * 100f), 0, 100);
                    quantized[i] = val;
                    if (val != _lastSentIntensities[i]) changed = true;
                }

                if (!changed) continue;

                int byteCount = FormatOwoFrameUtf8(quantized, freqHz, pulseWidthUs, _utf8FrameBuffer);
                lock (_sync)
                {
                    if (_udpClient == null || _remoteEndPoint == null || !IsConnected) continue;
                    try
                    {
                        _udpClient.Send(_utf8FrameBuffer, byteCount, _remoteEndPoint);
                        for (int i = 0; i < 10; i++)
                            _lastSentIntensities[i] = quantized[i];
                        _lastSentFreqHz = freqHz;
                        _lastSentPulseWidthUs = pulseWidthUs;
                    }
                    catch
                    {
                        // UDP socket error must not break the sender loop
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

    /// <summary>
    /// Oblicza bezpieczny współczynnik skalowania prądu EMS [0..1].
    /// Gdy EMS jest wyłączony lub brakuje parametrów EMS, zwraca 0.0 (nigdy 1.0).
    /// </summary>
    public static float ComputeEffectiveCurrentScale(EmsFrameParameters? ems)
        => ems is { Enabled: true } && float.IsFinite(ems.Value.MaxCurrentMa)
            ? Math.Clamp(ems.Value.MaxCurrentMa / 80.0f, 0f, 1f)
            : 0.0f;

    /// <summary>
    /// Bezalokacyjnie formatuje ramkę OWO (<c>{muscleId}:{intensity}:{freq}:{pulseWidth};</c>) bezpośrednio do bufora UTF-8.
    /// </summary>
    public static int FormatOwoFrameUtf8(
        ReadOnlySpan<int> intensities0To100,
        int frequencyHz,
        int pulseWidthUs,
        Span<byte> destination)
    {
        int pos = 0;
        int count = Math.Min(10, intensities0To100.Length);
        for (int i = 0; i < count; i++)
        {
            if (!Utf8Formatter.TryFormat(i, destination[pos..], out int w)) break;
            pos += w;
            destination[pos++] = (byte)':';

            if (!Utf8Formatter.TryFormat(intensities0To100[i], destination[pos..], out w)) break;
            pos += w;
            destination[pos++] = (byte)':';

            if (!Utf8Formatter.TryFormat(frequencyHz, destination[pos..], out w)) break;
            pos += w;
            destination[pos++] = (byte)':';

            if (!Utf8Formatter.TryFormat(pulseWidthUs, destination[pos..], out w)) break;
            pos += w;
            destination[pos++] = (byte)';';
        }
        return pos;
    }

    /// <summary>
    /// Buduje ciąg tekstowy komendy dla OWO Skin w formacie {muscleId}:{intensity}:{freq}:{pulseWidth};.
    /// </summary>
    public static string BuildOwoFrameString(ReadOnlySpan<int> intensities0To100, int frequencyHz, int pulseWidthUs)
    {
        Span<byte> buf = stackalloc byte[256];
        int len = FormatOwoFrameUtf8(intensities0To100, frequencyHz, pulseWidthUs, buf);
        return Encoding.UTF8.GetString(buf[..len]);
    }

    /// <summary>
    /// Wysyła opcjonalną ramkę discovery na port 54010 w celu odnalezienia kamizelki OWO w sieci LAN.
    /// </summary>
    public void SendDiscoveryBroadcast()
    {
        using var client = new UdpClient { EnableBroadcast = true };
        byte[] probe = Encoding.UTF8.GetBytes("DISCOVER_OWO");
        client.Send(probe, probe.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
    }

    public void EmergencyStop()
    {
        _latch.Reset();
        lock (_sync)
        {
            Array.Clear(_lastSentIntensities);
            _lastSentFreqHz = -1;
            _lastSentPulseWidthUs = -1;
            if (_udpClient == null || _remoteEndPoint == null) return;
            try
            {
                _udpClient.Send(StopCommandBytes, StopCommandBytes.Length, _remoteEndPoint);
                Span<int> zeros = stackalloc int[10];
                int len = FormatOwoFrameUtf8(zeros, 0, 0, _eStopFrameBuffer);
                _udpClient.Send(_eStopFrameBuffer, len, _remoteEndPoint);
            }
            catch
            {
                // Kill-switch nie może rzucić wyjątku podczas awaryjnego zatrzymania
            }
        }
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
