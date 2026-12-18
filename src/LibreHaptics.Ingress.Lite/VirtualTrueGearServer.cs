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
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Wirtualny serwer TrueGear WebSocket (domyślnie ws://127.0.0.1:18233/v1/tact/).
/// Przechwytuje komunikację z modów TrueGearSDK.dll oraz UE4SS Lua Socket:
/// - Method "play" (pliki .eff_asset z GeneralEffect/ lub Analizator Semantyczny),
/// - Method "play_effect_by_content" (Base64 JSON EffectObject: Shake 0..19/100..119 oraz Electrical 0/100).
/// </summary>
public sealed class VirtualTrueGearServer : IDisposable
{
    public const int DefaultPort = TrueGearProtocol.DefaultPort; // 18233
    public const string DefaultPath = TrueGearProtocol.DefaultPath; // /v1/tact/
    private const string WebSocketMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHttpHeaderBytes = 16 * 1024;
    private const int MaxWebSocketMessageBytes = 1024 * 1024;
    private static readonly TimeSpan HttpHeaderReadTimeout = TimeSpan.FromSeconds(5);

    private readonly LoomLiteEngine _engine;
    private readonly int _listenPort;
    private readonly IPAddress _bindAddress;
    private readonly string? _accessKey;
    private readonly IReadOnlyList<ActuatorDefinition> _trueGearTopology = DeviceTopologies.CreateTrueGearVest();
    private readonly ConcurrentDictionary<string, TrueGearEffectObject> _effAssets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private bool _disposed;

    public int BoundPort { get; private set; }
    public long ProcessedMessageCount { get; private set; }
    public long RejectedUnauthorizedCount { get; private set; }
    public int RegisteredEffAssetCount => _effAssets.Count;

    public VirtualTrueGearServer(LoomLiteEngine engine, int listenPort = DefaultPort, IPAddress? bindAddress = null, string? accessKey = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _listenPort = listenPort;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        _accessKey = accessKey?.Trim();
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cts != null) return;

        var cts = new CancellationTokenSource();
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(_bindAddress, _listenPort);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (_bindAddress.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // Dual-stack: accepts IPv4 (as ::ffff:a.b.c.d) and IPv6 on the same socket.
                try { listener.Server.DualMode = true; } catch { }
            }
            listener.Start();
            _listener = listener;
            _cts = cts;
            BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(() => AcceptLoopAsync(_listener, cts.Token));
        }
        catch
        {
            listener?.Stop();
            _listener = null;
            cts.Dispose();
            _cts = null;
            throw;
        }
    }

    /// <summary>
    /// Rejestruje pojedynczy pre-definiowany obiekt efektu TrueGear (np. wczytany z .eff_asset)
    /// pod nazwą zdarzenia, `Uuid` oraz `Name`.
    /// </summary>
    public void RegisterEffAsset(string eventName, TrueGearEffectObject effect)
    {
        if (effect == null) return;
        if (!string.IsNullOrWhiteSpace(eventName))
            _effAssets[eventName.Trim()] = effect;
        if (!string.IsNullOrWhiteSpace(effect.Uuid))
            _effAssets[effect.Uuid.Trim()] = effect;
        if (!string.IsNullOrWhiteSpace(effect.Name))
            _effAssets[effect.Name.Trim()] = effect;
    }

    /// <summary>
    /// Indeksuje pliki `.eff_asset` (JSON) z podanego katalogu (np. GeneralEffect/).
    /// </summary>
    public int LoadEffAssetsFromDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;

        int loaded = 0;
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive
        };

        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*.eff_asset", enumOpts))
            {
                try
                {
                    string raw = File.ReadAllText(file);
                    var effect = TrueGearProtocol.DecodeEffectBody(raw);
                    if (effect == null) continue;

                    string key = !string.IsNullOrWhiteSpace(effect.Name)
                        ? effect.Name
                        : Path.GetFileNameWithoutExtension(file);
                    RegisterEffAsset(key, effect);
                    loaded++;
                }
                catch
                {
                    // Uszkodzony plik nie zatrzymuje indeksowania
                }
            }
        }
        catch
        {
            // Błąd dostępu do katalogu nie przerywa pracy serwera
        }
        return loaded;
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
                // Izolacja pojedynczych błędów sieciowych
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
                string headers = await ReadHttpHeadersAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(headers)) return;

                // LAN (non-loopback) clients must present the shared access key; loopback clients
                // (phone TEST view, local mods) are always allowed.
                bool isLoopback = client.Client.RemoteEndPoint is IPEndPoint remoteEp
                                  && IsLoopbackAddress(remoteEp.Address);
                if (!IsAuthorizedRequest(headers, isLoopback))
                {
                    RejectedUnauthorizedCount++;
                    byte[] denied = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 401 Unauthorized\r\n" +
                        "Content-Type: text/plain\r\n" +
                        "Content-Length: 26\r\n" +
                        "Connection: close\r\n\r\n" +
                        "LAN key required for relay");
                    await stream.WriteAsync(denied, ct).ConfigureAwait(false);
                    return;
                }

                if (TryExtractWebSocketKey(headers, out string wsKey))
                {
                    string accept = ComputeWebSocketAccept(wsKey);
                    string handshake =
                        "HTTP/1.1 101 Switching Protocols\r\n" +
                        "Connection: Upgrade\r\n" +
                        "Upgrade: websocket\r\n" +
                        $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                    byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
                    await stream.WriteAsync(handshakeBytes, ct).ConfigureAwait(false);

                    using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, TimeSpan.FromSeconds(30));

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
                        string? reply = ProcessMessageJson(message);
                        if (!string.IsNullOrEmpty(reply))
                        {
                            byte[] replyBytes = Encoding.UTF8.GetBytes(reply);
                            await ws.SendAsync(replyBytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    string body = "{\"connected\":true,\"device\":\"TrueGear Vest (LH Virtual)\",\"status\":\"OK\"}";
                    string resp =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/json\r\n" +
                        $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                        "Connection: close\r\n\r\n" +
                        body;
                    byte[] bytes = Encoding.UTF8.GetBytes(resp);
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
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

    /// <summary>
    /// Przetwarza pojedynczą wiadomość JSON z protokołu TrueGear (`play`, `play_effect_by_content`, `stop`).
    /// </summary>
    public string? ProcessMessageJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string method = (TryGetString(root, "Method") ?? TryGetString(root, "method") ?? string.Empty)
                .Trim()
                .ToLowerInvariant();

            switch (method)
            {
                case "play_no_registered":
                case "play_effect_by_content":
                {
                    string? body = TryGetString(root, "Body")
                                ?? TryGetString(root, "body")
                                ?? TryGetString(root, "Result")
                                ?? TryGetString(root, "result");
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var effect = TrueGearProtocol.DecodeEffectBody(body);
                        if (effect != null)
                        {
                            EnqueueEffectObject(effect);
                        }
                    }
                    break;
                }

                case "play":
                case "play_effect":
                case "play_effect_by_uuid":
                {
                    string? eventName = TryGetString(root, "Uuid")
                                     ?? TryGetString(root, "uuid")
                                     ?? TryGetString(root, "EventName")
                                     ?? TryGetString(root, "eventName")
                                     ?? TryGetString(root, "Body")
                                     ?? TryGetString(root, "body")
                                     ?? TryGetString(root, "Result")
                                     ?? TryGetString(root, "result");
                    if (!string.IsNullOrWhiteSpace(eventName))
                    {
                        string key = eventName.Trim();
                        if (_effAssets.TryGetValue(key, out var registered))
                        {
                            EnqueueEffectObject(registered, key);
                        }
                        else
                        {
                            _engine.TriggerNamedEffect(key);
                        }
                    }
                    break;
                }

                case "seek_by_uuid":
                case "pre_seek_effect":
                {
                    string? uuid = TryGetString(root, "Uuid")
                                ?? TryGetString(root, "uuid")
                                ?? TryGetString(root, "EventName")
                                ?? TryGetString(root, "eventName")
                                ?? TryGetString(root, "Body")
                                ?? TryGetString(root, "body");
                    if (!string.IsNullOrWhiteSpace(uuid))
                    {
                        string key = uuid.Trim();
                        if (!_effAssets.TryGetValue(key, out var found))
                        {
                            found = SynthesizeFallbackEffectObject(key);
                        }
                        return TrueGearProtocol.EncodeSeekResponse(found);
                    }
                    return "{\"Method\":\"seek_by_uuid\",\"Result\":\"\"}";
                }

                case "register":
                {
                    string? body = TryGetString(root, "Body")
                                ?? TryGetString(root, "body")
                                ?? TryGetString(root, "Result")
                                ?? TryGetString(root, "result");
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var effect = TrueGearProtocol.DecodeEffectBody(body);
                        string? name = TryGetString(root, "EventName") ?? effect?.Uuid ?? effect?.Name;
                        if (effect != null && !string.IsNullOrWhiteSpace(name))
                        {
                            RegisterEffAsset(name, effect);
                        }
                    }
                    break;
                }

                case "ping":
                case "status":
                    return "{\"connected\":true,\"device\":\"TrueGear Vest (LH Virtual)\",\"status\":\"OK\"}";

                case "stop":
                case "stop_all":
                {
                    string? key = TryGetString(root, "Uuid")
                               ?? TryGetString(root, "uuid")
                               ?? TryGetString(root, "EventName")
                               ?? TryGetString(root, "eventName")
                               ?? TryGetString(root, "Body")
                               ?? TryGetString(root, "body");
                    if (method == "stop" && !string.IsNullOrWhiteSpace(key))
                    {
                        _engine.StopByKey(key);
                    }
                    else
                    {
                        _engine.StopAllVoices();
                    }
                    return "{\"status\":\"stopped\"}";
                }
            }
        }
        catch
        {
            // Pełna izolacja uszkodzonych pakietów JSON / Base64 od pętli DSP
        }
        finally
        {
            ProcessedMessageCount++;
        }

        return null;
    }

    private void EnqueueEffectObject(TrueGearEffectObject effect, string? sourceKeyOverride = null)
    {
        string? sourceKey = !string.IsNullOrWhiteSpace(sourceKeyOverride)
            ? sourceKeyOverride
            : (!string.IsNullOrWhiteSpace(effect.Uuid) ? effect.Uuid : effect.Name);

        var scheduled = ConvertEffectObjectToScheduledPackets(effect, _trueGearTopology);
        foreach (var (packet, ems, startDelayMs) in scheduled)
        {
            _engine.EnqueuePacket(in packet, ems, startDelayMs, sourceKey);
        }
    }

    /// <summary>
    /// Buduje minimalny syntetyczny <see cref="TrueGearEffectObject"/> z Analizatora Semantycznego
    /// jako fallback dla `seek_by_uuid`, gdy plik `.eff_asset` nie istnieje na dysku Questa.
    /// Pozwala modom wykonać `FindEffectByUuid` ➔ `PlayAngle` (rotacja 360°) ➔ `play_effect_by_content`.
    /// </summary>
    public static TrueGearEffectObject SynthesizeFallbackEffectObject(string uuid)
    {
        var pkt = SemanticAnalyzer.SynthesizePacket(uuid);
        int intensity = Math.Clamp((int)MathF.Round(pkt.energy * 100f), 15, 100);
        int durationMs = Math.Clamp((int)MathF.Round(pkt.decay_ms), 40, 600);
        bool isBack = pkt.entry_pos_z < 0f;
        var indices = isBack ? new List<int> { 105, 106 } : new List<int> { 5, 6 };

        return new TrueGearEffectObject
        {
            Name = uuid,
            Uuid = uuid,
            Keep = false,
            Priority = 0,
            Tracks = new List<TrueGearTrackObject>
            {
                new()
                {
                    ActionType = TrueGearActionType.Shake,
                    IntensityMode = TrueGearIntensityMode.Const,
                    StartTime = 0,
                    EndTime = durationMs,
                    StartIntensity = intensity,
                    EndIntensity = Math.Max(5, intensity / 2),
                    Once = false,
                    Interval = 0,
                    Index = indices
                }
            }
        };
    }

    /// <summary>
    /// Dekomponuje strukturę `EffectObject` / `.eff_asset` na listę pakietów <see cref="LH_EventPacket"/>
    /// i opcjonalnych parametrów EMS (wstecznie kompatybilne bez opóźnienia).
    /// </summary>
    public static List<(LH_EventPacket Packet, EmsFrameParameters? Ems)> ConvertEffectObjectToPackets(
        TrueGearEffectObject effect,
        IReadOnlyList<ActuatorDefinition>? trueGearTopology = null)
    {
        var scheduled = ConvertEffectObjectToScheduledPackets(effect, trueGearTopology);
        var list = new List<(LH_EventPacket, EmsFrameParameters?)>(scheduled.Count);
        foreach (var (packet, ems, _) in scheduled)
        {
            list.Add((packet, ems));
        }
        return list;
    }

    /// <summary>
    /// Dekomponuje strukturę `EffectObject` / `.eff_asset` na listę zaplanowanych pakietów
    /// wraz z opóźnieniem startu <c>StartDelayMs</c> z pola `track.StartTime`.
    /// </summary>
    public static List<(LH_EventPacket Packet, EmsFrameParameters? Ems, double StartDelayMs)> ConvertEffectObjectToScheduledPackets(
        TrueGearEffectObject effect,
        IReadOnlyList<ActuatorDefinition>? trueGearTopology = null)
    {
        ArgumentNullException.ThrowIfNull(effect);
        trueGearTopology ??= DeviceTopologies.CreateTrueGearVest();

        var results = new List<(LH_EventPacket, EmsFrameParameters?, double)>();
        var tracks = effect.EffectiveTracks;

        foreach (var track in tracks)
        {
            if (track.Index == null || track.Index.Count == 0) continue;

            int peakIntensity = Math.Max(track.StartIntensity, track.EndIntensity);
            if (peakIntensity <= 0) continue;

            double startDelayMs = Math.Max(0, track.StartTime);
            float energy = Math.Clamp(peakIntensity / 100.0f, 0f, 1.5f);
            float rawDuration = track.EndTime - track.StartTime;
            // W trybie EMS once == true SDK dopuszcza end_time == 0 (krótki pojedynczy impuls)
            float decayMs = track.ActionType == TrueGearActionType.Electrical && track.Once && rawDuration <= 0f
                ? 40.0f
                : Math.Max(1.0f, rawDuration);

            if (track.ActionType == TrueGearActionType.Electrical)
            {
                // dokumentacja TrueGear.md §1 i §4.2: index 0 = Opaska Lewa (ArmLeft), index 100 = Opaska Prawa (ArmRight)
                bool hasLeft = track.Index.Contains(TrueGearProtocol.EmsLeftArmCanonicalIndex);
                bool hasRight = track.Index.Contains(TrueGearProtocol.EmsRightArmCanonicalIndex);
                if (!hasLeft && !hasRight) hasLeft = true;

                var ems = new EmsFrameParameters(
                    MaxCurrentMa: Math.Clamp(energy * 60.0f, 0f, 80f),
                    FrequencyHz: track.Interval > 0 ? Math.Clamp(1000f / Math.Max(10, track.Interval), 5f, 120f) : 80.0f,
                    PulseWidthUs: 220.0f,
                    Enabled: energy > 0.01f);

                if (hasLeft)
                {
                    var leftPkt = LH_EventPacket.CreateKinetic(
                        new Vector3(-1.4f, 0.35f, 0.2f),
                        energy,
                        sharpness: 1.0f,
                        baseFreqHz: ems.FrequencyHz,
                        decayMs: decayMs,
                        spreadRadius: 0.35f,
                        bus: LH_BusID.CriticalImpact,
                        zone: LH_ZoneHint.ArmLeft,
                        flags: LH_Flags.ActiveBraking);
                    results.Add((leftPkt, ems, startDelayMs));
                }

                if (hasRight)
                {
                    var rightPkt = LH_EventPacket.CreateKinetic(
                        new Vector3(1.4f, 0.35f, 0.2f),
                        energy,
                        sharpness: 1.0f,
                        baseFreqHz: ems.FrequencyHz,
                        decayMs: decayMs,
                        spreadRadius: 0.35f,
                        bus: LH_BusID.CriticalImpact,
                        zone: LH_ZoneHint.ArmRight,
                        flags: LH_Flags.ActiveBraking);
                    results.Add((rightPkt, ems, startDelayMs));
                }
            }
            else
            {
                // Shake: Centroid Masowy na siatkach 5x4 (0..19 przód, 100..119 tył)
                var pkt = ComputeTrueGearShakeCentroidPacket(track, energy, decayMs, trueGearTopology);
                results.Add((pkt, null, startDelayMs));
            }
        }

        return results;
    }

    /// <summary>
    /// Algorytm Centroidu Masowego dla listy indeksów TrueGear (`0..19` przód, `100..119` tył) w układzie TCS.
    /// </summary>
    public static LH_EventPacket ComputeTrueGearShakeCentroidPacket(
        TrueGearTrackObject track,
        float energy,
        float decayMs,
        IReadOnlyList<ActuatorDefinition>? trueGearTopology = null)
    {
        trueGearTopology ??= DeviceTopologies.CreateTrueGearVest();

        double sumX = 0, sumY = 0, sumZ = 0;
        int validCount = 0;
        var resolvedPositions = new List<Vector3>(track.Index.Count);

        foreach (int canonicalIndex in track.Index)
        {
            int topoIdx = TrueGearProtocol.CanonicalMotorIndexToTopologyIndex(canonicalIndex);
            if (topoIdx < 0 || topoIdx >= trueGearTopology.Count) continue;

            var pos = trueGearTopology[topoIdx].PositionTcs;
            sumX += pos.X;
            sumY += pos.Y;
            sumZ += pos.Z;
            resolvedPositions.Add(pos);
            validCount++;
        }

        Vector3 centroid = validCount > 0
            ? new Vector3((float)(sumX / validCount), (float)(sumY / validCount), (float)(sumZ / validCount))
            : new Vector3(0f, 0f, 1f);

        float maxDist = 0f;
        foreach (var p in resolvedPositions)
        {
            float d = Vector3.Distance(centroid, p);
            if (d > maxDist) maxDist = d;
        }

        // Minimalny promień 0.38m pokrywa rozstaw siatki 5x4, a przy wielu silnikach rozszerza się proporcjonalnie
        float proportionalSpread = (validCount / 40.0f) * 0.8f;
        float spread = Math.Clamp(MathF.Max(0.38f, MathF.Max(proportionalSpread, maxDist + 0.22f)), 0.05f, 1.0f);

        float sharpness = track.IntensityMode switch
        {
            TrueGearIntensityMode.Fade => track.EndIntensity > track.StartIntensity ? 0.35f : 0.85f,
            TrueGearIntensityMode.FadeInAndOut => 0.55f,
            _ => 0.70f
        };

        return LH_EventPacket.CreateKinetic(
            centroid,
            energy,
            sharpness: sharpness,
            baseFreqHz: 140.0f,
            decayMs: decayMs,
            spreadRadius: spread,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.ActiveBraking);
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

    /// <summary>
    /// Loopback check for a dual-stack listener: IPv4 loopback arrives as ::ffff:127.0.0.1 on the
    /// IPv6 socket, so map v4-mapped addresses back before IsLoopback.
    /// </summary>
    private static bool IsLoopbackAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }

    /// <summary>
    /// True when the request may reach the emulator: loopback is always allowed; any other address
    /// requires a configured access key matching the X-LH-Key header or ?key= query parameter.
    /// </summary>
    private bool IsAuthorizedRequest(string headers, bool isLoopback)
    {
        if (isLoopback) return true;
        if (_accessKey is null) return true; // key gate disabled (non-phone builds: upstream behaviour)
        if (_accessKey.Length == 0) return false; // phone mode without a configured key: fail closed

        string? provided = null;
        var headerMatch = Regex.Match(headers, @"\r\nX-LH-Key:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        if (headerMatch.Success)
        {
            provided = headerMatch.Groups[1].Value.Trim();
        }
        else
        {
            var queryMatch = Regex.Match(headers, @"^[A-Z]+\s+\S*[?&]key=([^&\s]+)", RegexOptions.IgnoreCase);
            if (queryMatch.Success)
                provided = Uri.UnescapeDataString(queryMatch.Groups[1].Value);
        }
        if (string.IsNullOrEmpty(provided)) return false;

        byte[] a = Encoding.UTF8.GetBytes(provided);
        byte[] b = Encoding.UTF8.GetBytes(_accessKey);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string ComputeWebSocketAccept(string key)
    {
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(key + WebSocketMagicGuid));
        return Convert.ToBase64String(hash);
    }

    private static string? TryGetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    public void Stop()
    {
        _cts?.Cancel();
        _listener?.Stop();

        foreach (var client in _activeClients.Keys)
        {
            try { client.Dispose(); } catch { }
        }
        _activeClients.Clear();

        try { _acceptTask?.Wait(300); } catch { }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
