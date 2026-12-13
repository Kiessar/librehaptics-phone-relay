using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

/// <summary>
/// Mostek WebSocket dla hybrydowej kamizelki TrueGear Vest (40 silników wibracyjnych [0..19, 100..119] + 2 kanały EMS [0, 100]).
/// Łączy się z serwerem Truegear_player (domyślnie /v1/tact/ na porcie 18233) i wspiera Loopback Guard.
/// </summary>
public sealed class TrueGearWebSocketBridge : IHardwareBridge
{
    public const double DefaultMinFrameIntervalMs = 10.0; // max 100 Hz
    public const double DefaultRefreshIntervalMs = 30.0;  // keep sustained vibrations alive within 40 ms WS window

    private readonly IReadOnlyList<ActuatorDefinition> _topology = DeviceTopologies.CreateTrueGearVest();
    private readonly PeakHoldFrameLatch _latch = new(42, DefaultMinFrameIntervalMs);
    private readonly int[] _lastSentMotorPwm = new int[40];
    private readonly int[] _lastSentEmsPwm = new int[2];
    private readonly float[] _senderGainsScratch = new float[42];
    private readonly SemaphoreSlim _sendSemaphore = new(1, 1);
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _sync = new();

    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _senderCts;
    private Task? _senderTask;
    private long _lastSendTicks;
    private bool _hasActiveLastSent;
    private bool _disposed;

    public Uri TargetUri { get; private set; }
    public int? GuardedLocalVirtualTrueGearPort { get; private set; }
    public string? LastEncodedFrameJson { get; private set; }

    public string BridgeId => "lh.bridge.truegear.ws";
    public string DeviceName => $"TrueGear Vest ({TargetUri.Host}:{TargetUri.Port})";
    public SupportedModalities Modalities => SupportedModalities.Vibration | SupportedModalities.EMS;
    public bool IsConnected => _webSocket is { State: WebSocketState.Open };
    public byte BatteryLevelPct { get; private set; } = 100;

    /// <summary>
    /// Tworzy mostek WebSocket dla TrueGear Vest z opcjonalną blokadą pętli zwrotnej (Loopback Guard).
    /// </summary>
    /// <param name="targetUrl">Adres WebSocket serwera Truegear_player (np. ws://192.168.1.60:18233/v1/tact/).</param>
    /// <param name="guardedLocalVirtualTrueGearPort">
    /// Port lokalnego VirtualTrueGearServer (domyślnie 18233). Jeśli podany, połączenie z loopback na ten sam port zostanie zablokowane.
    /// Ustaw <c>null</c>, gdy lokalny emulator TrueGear jest wyłączony i chcesz łączyć się z lokalnym Truegear_player.
    /// </param>
    public TrueGearWebSocketBridge(
        string targetUrl = "ws://192.168.1.60:18233/v1/tact/",
        int? guardedLocalVirtualTrueGearPort = TrueGearProtocol.DefaultPort)
    {
        var uri = ParseAndValidateUri(targetUrl, guardedLocalVirtualTrueGearPort);
        TargetUri = uri;
        GuardedLocalVirtualTrueGearPort = guardedLocalVirtualTrueGearPort;
    }

    public static Uri ParseAndValidateUri(string targetUrl, int? guardedLocalVirtualTrueGearPort = TrueGearProtocol.DefaultPort)
    {
        if (string.IsNullOrWhiteSpace(targetUrl))
            throw new ArgumentException("Docelowy adres URL TrueGear nie może być pusty.", nameof(targetUrl));

        if (!Uri.TryCreate(targetUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            throw new ArgumentException($"Niepoprawny adres WebSocket TrueGear: '{targetUrl}'. Wymagany schemat ws:// lub wss://.", nameof(targetUrl));
        }

        if (guardedLocalVirtualTrueGearPort.HasValue && uri.Port == guardedLocalVirtualTrueGearPort.Value)
        {
            bool isLoopback = string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip));

            if (isLoopback)
            {
                throw new InvalidOperationException(
                    $"Loopback Guard: docelowy endpoint '{uri}' koliduje z lokalnym VirtualTrueGearServer na porcie {guardedLocalVirtualTrueGearPort.Value}.");
            }
        }

        return uri;
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Erm;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    public bool Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ParseAndValidateUri(TargetUri.ToString(), GuardedLocalVirtualTrueGearPort);

        StopSenderLoop();

        lock (_sync)
        {
            ShutdownInternal();
            var ws = new ClientWebSocket();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                ws.ConnectAsync(TargetUri, cts.Token).GetAwaiter().GetResult();
                _webSocket = ws;
                Array.Fill(_lastSentMotorPwm, -1);
                Array.Fill(_lastSentEmsPwm, -1);
                _lastSendTicks = 0;
                _hasActiveLastSent = false;
                _latch.Reset();
                StartSenderLoopLocked();
                return true;
            }
            catch
            {
                ws.Dispose();
                return false;
            }
        }
    }

    public void Shutdown()
    {
        StopSenderLoop();
        lock (_sync)
        {
            _latch.Reset();
            ShutdownInternal();
        }
    }

    private void ShutdownInternal()
    {
        if (_webSocket != null)
        {
            try
            {
                if (_webSocket.State == WebSocketState.Open)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                    _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Shutdown", cts.Token).GetAwaiter().GetResult();
                }
            }
            catch { }
            _webSocket.Dispose();
            _webSocket = null;
        }
    }

    /// <summary>
    /// Koduje bieżącą klatkę aktuatorów (0..39 Vibro + 40..41 EMS przód/tył) w ramkę JSON `play_effect_by_content`.
    /// Zwraca <c>null</c>, gdy żaden kanał nie jest aktywny.
    /// </summary>
    public static string? BuildFrameJson(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems, int durationMs = 40)
    {
        var tracks = new List<TrueGearTrackObject>(8);

        // 1. Grupowanie silników Vibro (0..19 -> 0..19, 20..39 -> 100..119) wg poziomu mocy [0..100] (skok co 5% redukuje rozmiar JSON)
        var motorBuckets = new Dictionary<int, List<int>>();
        int motorCount = Math.Min(40, actuatorGains.Length);

        for (int i = 0; i < motorCount; i++)
        {
            int pwm = Math.Clamp((int)MathF.Round(actuatorGains[i] * 100f), 0, 100);
            if (pwm <= 0) continue;

            int bucket = Math.Clamp((int)(MathF.Round(pwm / 5f) * 5f), 5, 100);
            if (!motorBuckets.TryGetValue(bucket, out var list))
            {
                list = new List<int>();
                motorBuckets[bucket] = list;
            }
            list.Add(TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(i));
        }

        foreach (var (intensity, indices) in motorBuckets)
        {
            tracks.Add(new TrueGearTrackObject
            {
                ActionType = TrueGearActionType.Shake,
                IntensityMode = TrueGearIntensityMode.Fade,
                StartTime = 0,
                EndTime = Math.Max(15, durationMs),
                StartIntensity = intensity,
                EndIntensity = Math.Max(0, intensity / 2),
                Once = false,
                Interval = 0,
                Index = indices
            });
        }

        // 2. Arm EMS channels (action_type = "Electrical"): index 0 = Left Arm, index 100 = Right Arm.
        // Sent ONLY when SafetyGuard allows EMS (ems.Enabled == true); normalize L/R arm gain by peak arm
        // so EMS scales linearly with MaxCurrentMa without quadratic E^2 attenuation.
        if (ems is { Enabled: true } validEms)
        {
            float emsScale = Math.Clamp(validEms.MaxCurrentMa / 80.0f, 0f, 1f);
            float leftArmGain = actuatorGains.Length > 40 ? actuatorGains[40] : MaxLeftSide(actuatorGains);
            float rightArmGain = actuatorGains.Length > 41 ? actuatorGains[41] : MaxRightSide(actuatorGains);
            float maxArmGain = MathF.Max(leftArmGain, rightArmGain);
            float leftNorm = maxArmGain > 0.01f ? leftArmGain / maxArmGain : 0f;
            float rightNorm = maxArmGain > 0.01f ? rightArmGain / maxArmGain : 0f;

            int leftEms = Math.Clamp((int)MathF.Round(leftNorm * emsScale * 100f), 0, 100);
            int rightEms = Math.Clamp((int)MathF.Round(rightNorm * emsScale * 100f), 0, 100);

            if (leftEms > 0 && rightEms > 0 && Math.Abs(leftEms - rightEms) <= 10)
            {
                int avg = (leftEms + rightEms) / 2;
                tracks.Add(new TrueGearTrackObject
                {
                    ActionType = TrueGearActionType.Electrical,
                    IntensityMode = TrueGearIntensityMode.Const,
                    StartTime = 0,
                    EndTime = Math.Max(15, durationMs),
                    StartIntensity = avg,
                    EndIntensity = avg,
                    Once = false,
                    Interval = 10,
                    Index = new List<int> { TrueGearProtocol.EmsLeftArmCanonicalIndex, TrueGearProtocol.EmsRightArmCanonicalIndex }
                });
            }
            else
            {
                if (leftEms > 0)
                {
                    tracks.Add(new TrueGearTrackObject
                    {
                        ActionType = TrueGearActionType.Electrical,
                        IntensityMode = TrueGearIntensityMode.Const,
                        StartTime = 0,
                        EndTime = Math.Max(15, durationMs),
                        StartIntensity = leftEms,
                        EndIntensity = leftEms,
                        Once = false,
                        Interval = 10,
                        Index = new List<int> { TrueGearProtocol.EmsLeftArmCanonicalIndex }
                    });
                }

                if (rightEms > 0)
                {
                    tracks.Add(new TrueGearTrackObject
                    {
                        ActionType = TrueGearActionType.Electrical,
                        IntensityMode = TrueGearIntensityMode.Const,
                        StartTime = 0,
                        EndTime = Math.Max(15, durationMs),
                        StartIntensity = rightEms,
                        EndIntensity = rightEms,
                        Once = false,
                        Interval = 10,
                        Index = new List<int> { TrueGearProtocol.EmsRightArmCanonicalIndex }
                    });
                }
            }
        }

        if (tracks.Count == 0) return null;

        var effect = new TrueGearEffectObject
        {
            Name = "LH_LiveFrame",
            Uuid = "lh_live_frame",
            Keep = false,
            Priority = 0,
            Tracks = tracks
        };

        return TrueGearProtocol.EncodePlayNoRegistered(effect);
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
    {
        if (!IsConnected || _disposed) return;

        _latch.Latch(actuatorGains, ems);
        TrySignalSender();
    }

    private void TrySignalSender()
    {
        try
        {
            if (_wakeSignal.CurrentCount == 0)
                _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void StartSenderLoopLocked()
    {
        _senderCts = new CancellationTokenSource();
        var ct = _senderCts.Token;
        _senderTask = Task.Run(() => SenderLoopAsync(ct), ct);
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
        TrySignalSender();
        try { task?.Wait(250); } catch { }
        cts.Dispose();
    }

    private async Task SenderLoopAsync(CancellationToken ct)
    {
        int[] currentMotors = new int[40];

        while (!ct.IsCancellationRequested)
        {
            long now = Stopwatch.GetTimestamp();
            if (_latch.TryConsumeReadyFrame(now, _senderGainsScratch, out var ems, out _))
            {
                bool changed = false;
                bool anyActive = false;
                for (int i = 0; i < 40; i++)
                {
                    int pwm = Math.Clamp((int)MathF.Round(_senderGainsScratch[i] * 100f), 0, 100);
                    currentMotors[i] = pwm;
                    if (pwm > 0) anyActive = true;
                    if (pwm != _lastSentMotorPwm[i]) changed = true;
                }

                float emsScale = ems is { Enabled: true } e ? Math.Clamp(e.MaxCurrentMa / 80.0f, 0f, 1f) : 0f;
                float leftGain = _senderGainsScratch[40];
                float rightGain = _senderGainsScratch[41];
                float maxArmGain = MathF.Max(leftGain, rightGain);
                float leftNorm = maxArmGain > 0.01f ? leftGain / maxArmGain : 0f;
                float rightNorm = maxArmGain > 0.01f ? rightGain / maxArmGain : 0f;
                int curEmsF = Math.Clamp((int)MathF.Round(leftNorm * emsScale * 100f), 0, 100);
                int curEmsB = Math.Clamp((int)MathF.Round(rightNorm * emsScale * 100f), 0, 100);
                if (curEmsF > 0 || curEmsB > 0) anyActive = true;
                if (curEmsF != _lastSentEmsPwm[0] || curEmsB != _lastSentEmsPwm[1]) changed = true;

                double sinceSendMs = _lastSendTicks == 0
                    ? DefaultRefreshIntervalMs
                    : (now - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                bool needsRefresh = anyActive && _hasActiveLastSent && sinceSendMs >= DefaultRefreshIntervalMs;

                if (!changed && !needsRefresh) continue;

                string json = BuildFrameJson(_senderGainsScratch, ems) ?? TrueGearProtocol.EncodeZeroFrame();
                await SendTextAsync(json, ct).ConfigureAwait(false);
                _lastSendTicks = Stopwatch.GetTimestamp();
                _hasActiveLastSent = anyActive;

                for (int i = 0; i < 40; i++) _lastSentMotorPwm[i] = currentMotors[i];
                _lastSentEmsPwm[0] = curEmsF;
                _lastSentEmsPwm[1] = curEmsB;
                continue;
            }

            int waitMs = _latch.GetRemainingWaitMs(now);
            try
            {
                await _wakeSignal.WaitAsync(waitMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    public void EmergencyStop()
    {
        _latch.Reset();
        string zeroJson = TrueGearProtocol.EncodeZeroFrame();
        ClientWebSocket? ws;
        lock (_sync)
        {
            Array.Clear(_lastSentMotorPwm);
            Array.Clear(_lastSentEmsPwm);
            _lastSendTicks = 0;
            _hasActiveLastSent = false;
            LastEncodedFrameJson = zeroJson;
            ws = _webSocket;
        }

        if (ws is not { State: WebSocketState.Open }) return;

        bool acquired = false;
        try
        {
            acquired = _sendSemaphore.Wait(150);
            if (!acquired || ws.State != WebSocketState.Open) return;
            byte[] payload = Encoding.UTF8.GetBytes(zeroJson);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            ws.SendAsync(payload, WebSocketMessageType.Text, true, cts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            // Kill-switch nie może rzucić wyjątku
        }
        finally
        {
            if (acquired)
            {
                try { _sendSemaphore.Release(); } catch { }
            }
        }
    }

    private async Task SendTextAsync(string json, CancellationToken ct)
    {
        ClientWebSocket? ws;
        lock (_sync)
        {
            LastEncodedFrameJson = json;
            ws = _webSocket;
        }

        if (ws is not { State: WebSocketState.Open }) return;

        bool acquired = false;
        try
        {
            await _sendSemaphore.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (ws.State != WebSocketState.Open) return;
            byte[] payload = Encoding.UTF8.GetBytes(json);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(150));
            await ws.SendAsync(payload, WebSocketMessageType.Text, true, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Błąd sieciowy nie może zablokować pętli DSP
        }
        finally
        {
            if (acquired)
            {
                try { _sendSemaphore.Release(); } catch { }
            }
        }
    }

    private static float MaxLeftSide(ReadOnlySpan<float> span)
    {
        float max = 0f;
        int count = Math.Min(40, span.Length);
        for (int i = 0; i < count; i++)
        {
            // Kolumny 0 i 1 w siatce 5x4 to lewa strona torsu
            if ((i % 4) < 2 && span[i] > max) max = span[i];
        }
        return max;
    }

    private static float MaxRightSide(ReadOnlySpan<float> span)
    {
        float max = 0f;
        int count = Math.Min(40, span.Length);
        for (int i = 0; i < count; i++)
        {
            // Kolumny 2 i 3 w siatce 5x4 to prawa strona torsu
            if ((i % 4) >= 2 && span[i] > max) max = span[i];
        }
        return max;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyStop();
        Shutdown();
        _wakeSignal.Dispose();
        _sendSemaphore.Dispose();
    }
}
