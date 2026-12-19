using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Wirtualny serwer bHaptics WebSocket (domyślnie ws://127.0.0.1:15881, :15882 oraz legacy :14801).
/// Zapewnia Device Presence Spoofing, rejestrację wzorców .tact, obsługę SDK2 Play,
/// śledzenie aktywnych kluczy (`ActiveKeys` / `IsPlaying`), zatrzymywanie (`turnOff`/`Stop`)
/// oraz rekonstrukcję Dot-Mode przez algorytm Centroidu Masowego do przestrzeni TCS.
/// </summary>
public sealed class VirtualBhapticsServer : IDisposable
{
    public const int DefaultPrimaryPort = 15881;
    public const int DefaultSecondaryPort = 15882;
    public const int DefaultLegacyPort = 14801;
    private const string WebSocketMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHttpHeaderBytes = 16 * 1024;
    private const int MaxWebSocketMessageBytes = 1024 * 1024;
    private static readonly TimeSpan HttpHeaderReadTimeout = TimeSpan.FromSeconds(5);

    private readonly LoomLiteEngine _engine;
    private readonly int _primaryPort;
    private readonly IPAddress _bindAddress;
    private readonly int _secondaryPort;
    private readonly int? _legacyPort;
    private readonly ConcurrentDictionary<string, LhfxAsset> _registeredEffects = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();
    private readonly IReadOnlyList<ActuatorDefinition> _vestTopology = DeviceTopologies.CreateBhapticsX40();

    private TcpListener? _primaryListener;
    private TcpListener? _secondaryListener;
    private TcpListener? _legacyListener;
    private CancellationTokenSource? _cts;
    private Task? _acceptPrimaryTask;
    private Task? _acceptSecondaryTask;
    private Task? _acceptLegacyTask;
    private bool _disposed;

    public int BoundPrimaryPort { get; private set; }
    public int BoundSecondaryPort { get; private set; }
    public int? BoundLegacyPort { get; private set; }
    public long ProcessedMessageCount { get; private set; }

    public VirtualBhapticsServer(
        LoomLiteEngine engine,
        int primaryPort = DefaultPrimaryPort,
        int secondaryPort = DefaultSecondaryPort,
        int? legacyPort = DefaultLegacyPort,
        IPAddress? bindAddress = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _primaryPort = primaryPort;
        _secondaryPort = secondaryPort;
        _legacyPort = legacyPort;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cts != null) return;

        var cts = new CancellationTokenSource();
        try
        {
            _primaryListener = CreateAndStartListener(_primaryPort);
            BoundPrimaryPort = ((IPEndPoint)_primaryListener.LocalEndpoint).Port;
            _cts = cts;
            _acceptPrimaryTask = Task.Run(() => AcceptLoopAsync(_primaryListener, cts.Token));
        }
        catch
        {
            _primaryListener?.Stop();
            _primaryListener = null;
            cts.Dispose();
            _cts = null;
            throw;
        }

        try
        {
            _secondaryListener = CreateAndStartListener(_secondaryPort);
            BoundSecondaryPort = ((IPEndPoint)_secondaryListener.LocalEndpoint).Port;
            _acceptSecondaryTask = Task.Run(() => AcceptLoopAsync(_secondaryListener, cts.Token));
        }
        catch (SocketException)
        {
            _secondaryListener = null;
        }

        if (_legacyPort.HasValue)
        {
            try
            {
                _legacyListener = CreateAndStartListener(_legacyPort.Value);
                BoundLegacyPort = ((IPEndPoint)_legacyListener.LocalEndpoint).Port;
                _acceptLegacyTask = Task.Run(() => AcceptLoopAsync(_legacyListener, cts.Token));
            }
            catch (SocketException)
            {
                _legacyListener = null;
                BoundLegacyPort = null;
            }
        }
    }

    private TcpListener CreateAndStartListener(int port)
    {
        var listener = new TcpListener(_bindAddress, port);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        return listener;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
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
                // Ignorujemy pojedyncze błędy akceptacji połączenia
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        _activeClients.TryAdd(client, 0);
        try
        {
            using (client)
            {
                using var stream = client.GetStream();
                string httpRequest = await ReadHttpHeadersAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(httpRequest)) return;

                if (TryExtractWebSocketKey(httpRequest, out string wsKey))
                {
                    string acceptKey = ComputeWebSocketAccept(wsKey);
                    string handshake =
                        "HTTP/1.1 101 Switching Protocols\r\n" +
                        "Connection: Upgrade\r\n" +
                        "Upgrade: websocket\r\n" +
                        $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
                    byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
                    await stream.WriteAsync(handshakeBytes, ct).ConfigureAwait(false);

                    using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, TimeSpan.FromSeconds(30));

                    // Device Presence Spoofing zaraz po połączeniu
                    await SendTextAsync(ws, BuildLiveDeviceStatusJson(), ct).ConfigureAwait(false);

                    var buffer = new byte[64 * 1024];
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        using var ms = new MemoryStream();
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct).ConfigureAwait(false);
                                return;
                            }
                            if (ms.Length + result.Count > MaxWebSocketMessageBytes)
                            {
                                await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", ct).ConfigureAwait(false);
                                return;
                            }
                            ms.Write(buffer, 0, result.Count);
                        } while (!result.EndOfMessage);

                        string message = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                        string? response = ProcessMessageJson(message);
                        if (!string.IsNullOrEmpty(response))
                        {
                            await SendTextAsync(ws, response, ct).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    // Obsługa ewentualnych zapytań HTTP handshake (SDK2 port 15882)
                    string body = BuildLiveDeviceStatusJson();
                    string response =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/json\r\n" +
                        $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                        "Connection: close\r\n\r\n" +
                        body;
                    byte[] respBytes = Encoding.UTF8.GetBytes(response);
                    await stream.WriteAsync(respBytes, ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Zamknięcie połączenia lub anulowanie przy Stop()
        }
        finally
        {
            _activeClients.TryRemove(client, out _);
        }
    }

    private static async Task SendTextAsync(WebSocket ws, string json, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Buduje sfałszowaną odpowiedź obecności urządzeń (Device Presence Spoofing),
    /// gwarantującą że mody VR nie wyłączą haptyki, wraz z opcjonalną listą aktywnych kluczy.
    /// </summary>
    public static string BuildSpoofedDeviceStatusJson(IEnumerable<string>? activeKeys = null)
    {
        string[] keysArray = activeKeys?.ToArray() ?? Array.Empty<string>();
        var payload = new
        {
            connected = true,
            status = "Success",
            message = "LH Virtual bHaptics Server Ready",
            version = "2.4.0",
            ActiveKeys = keysArray,
            ConnectedDeviceCount = 8,
            DeviceList = new[]
            {
                new { DeviceName = "TactSuit X40", Address = "LH:SPOOF:01", Position = "Vest", IsConnected = true, IsPaired = true, Battery = 100 },
                new { DeviceName = "Tactal", Address = "LH:SPOOF:02", Position = "Head", IsConnected = true, IsPaired = true, Battery = 100 },
                new { DeviceName = "Tactosy_Left", Address = "LH:SPOOF:03", Position = "ForearmL", IsConnected = true, IsPaired = true, Battery = 100 },
                new { DeviceName = "Tactosy_Right", Address = "LH:SPOOF:04", Position = "ForearmR", IsConnected = true, IsPaired = true, Battery = 100 },
                new { DeviceName = "TactGlove_Left", Address = "LH:SPOOF:05", Position = "HandL", IsConnected = true, IsPaired = true, Battery = 100 },
                new { DeviceName = "TactGlove_Right", Address = "LH:SPOOF:06", Position = "HandR", IsConnected = true, IsPaired = true, Battery = 100 },
                new { DeviceName = "TactFoot_Left", Address = "LH:SPOOF:07", Position = "FootL", IsConnected = true, IsPaired = true, Battery = 100 },
                new { DeviceName = "TactFoot_Right", Address = "LH:SPOOF:08", Position = "FootR", IsConnected = true, IsPaired = true, Battery = 100 }
            }
        };
        return JsonSerializer.Serialize(payload);
    }

    private string BuildLiveDeviceStatusJson() => BuildSpoofedDeviceStatusJson(_engine.GetActiveKeys());

    /// <summary>
    /// Parsuje i wykonuje pojedynczy komunikat JSON bHaptics SDK1/SDK2.
    /// Zwraca opcjonalną odpowiedź JSON (np. dla zapytań o listę urządzeń lub `IsPlaying`).
    /// </summary>
    public string? ProcessMessageJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("Register", out var registerArr) && registerArr.ValueKind == JsonValueKind.Array)
            {
                HandleRegisterArray(registerArr);
            }

            if (root.TryGetProperty("Submit", out var submitArr) && submitArr.ValueKind == JsonValueKind.Array)
            {
                HandleSubmitArray(submitArr);
            }

            // SDK2 Play: {"Play": {"eventName": "...", "intensity": 1.0, "duration": 1.0, "angleX": 0, "offsetY": 0}}
            if (root.TryGetProperty("Play", out var playObj) && playObj.ValueKind == JsonValueKind.Object)
            {
                HandleSdk2Play(playObj);
            }

            // SDK2 Stop / StopByEvent / StopAll
            if (root.TryGetProperty("StopAll", out _))
            {
                _engine.StopAllVoices();
                return BuildLiveDeviceStatusJson();
            }

            if (TryExtractKeyProperty(root, "Stop", out string? stopKey) ||
                TryExtractKeyProperty(root, "StopByEvent", out stopKey))
            {
                if (!string.IsNullOrWhiteSpace(stopKey))
                    _engine.StopByKey(stopKey);
                else
                    _engine.StopAllVoices();
                return BuildLiveDeviceStatusJson();
            }

            // Zapytanie IsPlaying / IsPlayingByEvent
            if (TryExtractKeyProperty(root, "IsPlaying", out string? checkKey) ||
                TryExtractKeyProperty(root, "IsPlayingByEvent", out checkKey))
            {
                var activeKeys = _engine.GetActiveKeys();
                bool isPlaying = string.IsNullOrWhiteSpace(checkKey)
                    ? activeKeys.Count > 0
                    : _engine.IsKeyActive(checkKey);
                return JsonSerializer.Serialize(new
                {
                    isPlaying,
                    key = checkKey ?? string.Empty,
                    ActiveKeys = activeKeys
                });
            }

            // Zapytanie o status / listę urządzeń / IsPlaying przez Command
            if (root.TryGetProperty("Command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
            {
                string cmd = cmdProp.GetString() ?? string.Empty;
                if (cmd.Contains("Device", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Contains("Ping", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Contains("Status", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Contains("IsPlaying", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildLiveDeviceStatusJson();
                }

                if (cmd.Equals("StopAll", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("TurnOffAll", StringComparison.OrdinalIgnoreCase))
                {
                    _engine.StopAllVoices();
                    return BuildLiveDeviceStatusJson();
                }
            }

            if (root.TryGetProperty("GetDeviceList", out _))
            {
                return BuildLiveDeviceStatusJson();
            }
        }
        catch
        {
            // Izolacja uszkodzonych pakietów JSON od pętli DSP
        }
        finally
        {
            ProcessedMessageCount++;
        }

        return null;
    }

    private void HandleRegisterArray(JsonElement registerArr)
    {
        foreach (var item in registerArr.EnumerateArray())
        {
            string? key = TryGetString(item, "Key") ?? TryGetString(item, "key");
            if (string.IsNullOrWhiteSpace(key)) continue;

            string projectJson = item.TryGetProperty("Project", out var proj)
                ? proj.GetRawText()
                : item.GetRawText();

            var asset = TactToLhfxConverter.Convert(projectJson, key);
            _registeredEffects[key] = asset;
            _engine.Assets.RegisterGameAsset(asset);
        }
    }

    private void HandleSubmitArray(JsonElement submitArr)
    {
        foreach (var item in submitArr.EnumerateArray())
        {
            string type = (TryGetString(item, "Type") ?? TryGetString(item, "type") ?? "key").ToLowerInvariant();
            string key = TryGetString(item, "Key") ?? TryGetString(item, "key") ?? "bhaptics_event";

            if (type is "key" or "submitregistered")
            {
                float intensity = 1.0f;
                float duration = 1.0f;
                float angleX = 0f;
                float offsetY = 0f;
                bool hasAngleOverride = false;

                if (item.TryGetProperty("Parameters", out var p) && p.ValueKind == JsonValueKind.Object)
                {
                    intensity = TryGetFloat(p, "intensity", 1.0f);
                    duration = TryGetFloat(p, "duration", 1.0f);
                    if (TryHasNumber(p, "offsetAngleX") || TryHasNumber(p, "offsetY"))
                    {
                        angleX = TryGetFloat(p, "offsetAngleX", 0f);
                        offsetY = TryGetFloat(p, "offsetY", 0f);
                        hasAngleOverride = true;
                    }
                }

                EmitRegisteredOrNamed(key, intensity, duration, hasAngleOverride ? TcsCoordinateSystem.FromBhapticsAngles(angleX, offsetY) : null);
            }
            else if (type is "dot")
            {
                string position = TryGetString(item, "Position") ?? TryGetString(item, "position") ?? "VestFront";
                var dots = new List<(int Index, float Intensity)>();

                if (item.TryGetProperty("DotPoints", out var dotArr) && dotArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in dotArr.EnumerateArray())
                    {
                        int idx = (int)TryGetFloat(d, "Index", TryGetFloat(d, "index", 0));
                        float val = TryGetFloat(d, "Intensity", TryGetFloat(d, "intensity", 0));
                        dots.Add((idx, val));
                    }
                }
                else if (item.TryGetProperty("motorValues", out var mvArr) && mvArr.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var mv in mvArr.EnumerateArray())
                    {
                        if (mv.ValueKind == JsonValueKind.Number && mv.TryGetSingle(out float mvVal) && float.IsFinite(mvVal))
                            dots.Add((idx, mvVal));
                        idx++;
                    }
                }

                if (dots.Count > 0)
                {
                    var packet = ComputeDotModeCentroidPacket(position, dots, _vestTopology);
                    _engine.EnqueuePacket(in packet, sourceKey: key);
                }
            }
            else if (type is "turnoff" or "stop")
            {
                if (!string.IsNullOrWhiteSpace(key))
                    _engine.StopByKey(key);
            }
            else if (type is "turnoffall" or "stopall")
            {
                _engine.StopAllVoices();
            }
            else if (type is "path")
            {
                string position = TryGetString(item, "Position") ?? "VestFront";
                bool isBack = position.Contains("Back", StringComparison.OrdinalIgnoreCase);

                if (item.TryGetProperty("PathPoints", out var pathArr) && pathArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pt in pathArr.EnumerateArray())
                    {
                        float x = TryGetFloat(pt, "X", TryGetFloat(pt, "x", 0.5f));
                        float y = TryGetFloat(pt, "Y", TryGetFloat(pt, "y", 0.5f));
                        float val = TryGetFloat(pt, "Intensity", TryGetFloat(pt, "intensity", 100f));
                        var tcs = TcsCoordinateSystem.FromBhapticsPath2D(x, y, isBack);
                        var pkt = LH_EventPacket.CreateKinetic(
                            tcs.ToSystemVector3(),
                            Math.Clamp(val / 100f, 0f, 1.5f),
                            sharpness: 0.7f,
                            baseFreqHz: 140f,
                            decayMs: 60f,
                            spreadRadius: 0.15f);
                        _engine.EnqueuePacket(in pkt, sourceKey: key);
                    }
                }
            }
        }
    }

    private void HandleSdk2Play(JsonElement playObj)
    {
        string eventName = TryGetString(playObj, "eventName") ?? TryGetString(playObj, "EventName") ?? "sdk2_event";
        float intensity = TryGetFloat(playObj, "intensity", 1.0f);
        float duration = TryGetFloat(playObj, "duration", 1.0f);
        float angleX = TryGetFloat(playObj, "angleX", TryGetFloat(playObj, "offsetAngleX", 0f));
        float offsetY = TryGetFloat(playObj, "offsetY", 0f);
        bool hasSpatial = TryHasNumber(playObj, "angleX") || TryHasNumber(playObj, "offsetAngleX") || TryHasNumber(playObj, "offsetY");

        EmitRegisteredOrNamed(eventName, intensity, duration, hasSpatial ? TcsCoordinateSystem.FromBhapticsAngles(angleX, offsetY) : null);
    }

    private void EmitRegisteredOrNamed(string key, float intensity, float duration, TcsVector3? overridePos)
    {
        float safeIntensity = float.IsFinite(intensity) ? Math.Clamp(intensity, 0f, 3.0f) : 1.0f;
        float safeDuration = float.IsFinite(duration) ? Math.Clamp(duration, 0.05f, 20.0f) : 1.0f;

        if (_registeredEffects.TryGetValue(key, out var asset))
        {
            var scheduled = LhfxAssetRegistry.EvaluateAssetToScheduledAdsrFrames(asset, safeIntensity, safeDuration, overridePos);
            for (int i = 0; i < scheduled.Count; i++)
            {
                var f = scheduled[i];
                var p = f.Packet;
                _engine.EnqueuePacket(in p, f.EmsOverride, startDelayMs: f.StartDelayMs, sourceKey: key, envelopeOverride: f.EnvelopeOverride);
            }
            return;
        }

        var scheduledNamed = _engine.Assets.EvaluateToScheduledAdsrFrames(key, safeIntensity, safeDuration, overridePos);
        for (int i = 0; i < scheduledNamed.Count; i++)
        {
            var f = scheduledNamed[i];
            var p = f.Packet;
            _engine.EnqueuePacket(in p, f.EmsOverride, startDelayMs: f.StartDelayMs, sourceKey: key, envelopeOverride: f.EnvelopeOverride);
        }
    }

    /// <summary>
    /// Algorytm Centroidu Masowego (Dot-Mode ➔ TCS):
    /// Oblicza środek ciężkości aktywnych punktów wibrujących ważony ich intensywnością [0..100].
    /// </summary>
    public static LH_EventPacket ComputeDotModeCentroidPacket(
        string devicePosition,
        IReadOnlyList<(int Index, float Intensity)> dotPoints,
        IReadOnlyList<ActuatorDefinition>? vestTopology = null)
    {
        vestTopology ??= DeviceTopologies.CreateBhapticsX40();

        bool isBack = devicePosition.Contains("Back", StringComparison.OrdinalIgnoreCase);
        bool isHead = devicePosition.Contains("Head", StringComparison.OrdinalIgnoreCase);
        bool isArmL = devicePosition.Contains("ForearmL", StringComparison.OrdinalIgnoreCase) || devicePosition.Contains("ArmL", StringComparison.OrdinalIgnoreCase);
        bool isArmR = devicePosition.Contains("ForearmR", StringComparison.OrdinalIgnoreCase) || devicePosition.Contains("ArmR", StringComparison.OrdinalIgnoreCase);
        bool isHandL = devicePosition.Contains("HandL", StringComparison.OrdinalIgnoreCase);
        bool isHandR = devicePosition.Contains("HandR", StringComparison.OrdinalIgnoreCase);
        bool isFoot = devicePosition.Contains("Foot", StringComparison.OrdinalIgnoreCase);

        if (isHead)
            return LH_EventPacket.CreateKinetic(new Vector3(0f, 1.4f, 0.8f), MaxNorm(dotPoints), 0.7f, 160f, 70f, 0.25f, LH_BusID.CriticalImpact, LH_ZoneHint.Head, LH_Flags.Headshot);
        if (isHandL)
            return LH_EventPacket.CreateKinetic(new Vector3(-1.8f, 0.4f, 0.8f), MaxNorm(dotPoints), 0.8f, 180f, 50f, 0.15f, LH_BusID.UiFeedback, LH_ZoneHint.HandLeft);
        if (isHandR)
            return LH_EventPacket.CreateKinetic(new Vector3(1.8f, 0.4f, 0.8f), MaxNorm(dotPoints), 0.8f, 180f, 50f, 0.15f, LH_BusID.UiFeedback, LH_ZoneHint.HandRight);
        if (isArmL)
            return LH_EventPacket.CreateKinetic(new Vector3(-1.5f, 0.5f, 0.6f), MaxNorm(dotPoints), 0.7f, 150f, 65f, 0.2f, LH_BusID.CriticalImpact, LH_ZoneHint.ArmLeft);
        if (isArmR)
            return LH_EventPacket.CreateKinetic(new Vector3(1.5f, 0.5f, 0.6f), MaxNorm(dotPoints), 0.7f, 150f, 65f, 0.2f, LH_BusID.CriticalImpact, LH_ZoneHint.ArmRight);
        if (isFoot)
            return LH_EventPacket.CreateKinetic(new Vector3(0f, -1.5f, 0.3f), MaxNorm(dotPoints), 0.6f, 90f, 80f, 0.3f, LH_BusID.Environment, LH_ZoneHint.Feet);

        double weightedSumX = 0;
        double weightedSumY = 0;
        double weightedSumZ = 0;
        double totalWeight = 0;
        float maxIntensity = 0f;
        int activeCount = 0;

        foreach (var (rawIndex, rawIntensity) in dotPoints)
        {
            if (rawIntensity <= 0.01f) continue;

            int topologyIdx = isBack && rawIndex < 20 ? rawIndex + 20 : rawIndex;
            Vector3 pos = topologyIdx >= 0 && topologyIdx < vestTopology.Count
                ? vestTopology[topologyIdx].PositionTcs
                : new Vector3(0f, 0f, isBack ? -1f : 1f);

            float weight = Math.Clamp(rawIntensity, 0f, 100f);
            weightedSumX += pos.X * weight;
            weightedSumY += pos.Y * weight;
            weightedSumZ += pos.Z * weight;
            totalWeight += weight;
            if (weight > maxIntensity) maxIntensity = weight;
            activeCount++;
        }

        Vector3 centroid = totalWeight > 1e-4
            ? new Vector3((float)(weightedSumX / totalWeight), (float)(weightedSumY / totalWeight), (float)(weightedSumZ / totalWeight))
            : new Vector3(0f, 0f, isBack ? -1f : 1f);

        float maxDistFromCentroid = 0f;
        foreach (var (rawIndex, rawIntensity) in dotPoints)
        {
            if (rawIntensity <= 0.01f) continue;
            int topologyIdx = isBack && rawIndex < 20 ? rawIndex + 20 : rawIndex;
            if (topologyIdx >= 0 && topologyIdx < vestTopology.Count)
            {
                float d = Vector3.Distance(centroid, vestTopology[topologyIdx].PositionTcs);
                if (d > maxDistFromCentroid) maxDistFromCentroid = d;
            }
        }

        float energy = Math.Clamp(maxIntensity / 100f, 0f, 1.0f);
        // Minimalny promień 0.38m gwarantuje trafienie sąsiednich silników siatki 4x5 (krok siatki ~0.40-0.50m)
        float spread = Math.Clamp(MathF.Max(0.38f, maxDistFromCentroid + 0.25f), 0.38f, 1.0f);

        return LH_EventPacket.CreateKinetic(
            centroid,
            energy,
            sharpness: 0.75f,
            baseFreqHz: 150f,
            decayMs: 70f,
            spreadRadius: spread,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso);
    }

    private static float MaxNorm(IReadOnlyList<(int Index, float Intensity)> pts)
    {
        float max = 0f;
        foreach (var (_, i) in pts)
        {
            if (i > max) max = i;
        }
        return Math.Clamp(max / 100f, 0f, 1f);
    }

    private static async Task<string> ReadHttpHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HttpHeaderReadTimeout);

        var sb = new StringBuilder();
        var buf = new byte[1024];
        int totalRead = 0;
        while (!timeoutCts.IsCancellationRequested)
        {
            int read = await stream.ReadAsync(buf, timeoutCts.Token).ConfigureAwait(false);
            if (read == 0) break;
            totalRead += read;
            if (totalRead > MaxHttpHeaderBytes)
                return string.Empty;

            sb.Append(Encoding.ASCII.GetString(buf, 0, read));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                break;
        }
        return sb.ToString();
    }

    private static bool TryExtractWebSocketKey(string headers, out string key)
    {
        var match = Regex.Match(headers, @"Sec-WebSocket-Key:\s*(.+)", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            key = match.Groups[1].Value.Trim();
            return true;
        }
        key = string.Empty;
        return false;
    }

    private static string ComputeWebSocketAccept(string key)
    {
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(key + WebSocketMagicGuid));
        return Convert.ToBase64String(hash);
    }

    private static string? TryGetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static float TryGetFloat(JsonElement el, string name, float fallback) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetSingle(out float v) && float.IsFinite(v)
            ? v
            : fallback;

    private static bool TryHasNumber(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number;

    private static bool TryExtractKeyProperty(JsonElement root, string propName, out string? key)
    {
        key = null;
        if (!root.TryGetProperty(propName, out var prop)) return false;

        if (prop.ValueKind == JsonValueKind.String)
        {
            key = prop.GetString();
            return true;
        }

        if (prop.ValueKind == JsonValueKind.Object)
        {
            key = TryGetString(prop, "eventName")
               ?? TryGetString(prop, "EventName")
               ?? TryGetString(prop, "key")
               ?? TryGetString(prop, "Key");
            return true;
        }

        return prop.ValueKind == JsonValueKind.True;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _primaryListener?.Stop();
        _secondaryListener?.Stop();
        _legacyListener?.Stop();

        foreach (var client in _activeClients.Keys)
        {
            try { client.Dispose(); } catch { }
        }
        _activeClients.Clear();

        try { _acceptPrimaryTask?.Wait(300); } catch { }
        try { _acceptSecondaryTask?.Wait(300); } catch { }
        try { _acceptLegacyTask?.Wait(300); } catch { }
        _cts?.Dispose();
        _cts = null;
        _primaryListener = null;
        _secondaryListener = null;
        _legacyListener = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
