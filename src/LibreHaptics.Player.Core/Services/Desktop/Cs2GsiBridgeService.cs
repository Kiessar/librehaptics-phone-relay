using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Core.Services.Desktop;

/// <summary>
/// Built-in loopback-only Valve Counter-Strike 2 Game State Integration (GSI) HTTP receiver
/// and ABI v1.1 haptic synthesizer for LibreHaptics Player Desktop.
/// Automatically starts when Counter-Strike 2 is detected and stops when the game exits.
/// </summary>
public sealed class Cs2GsiBridgeService : IDisposable
{
    public const int DefaultPort = 3000;
    public const string DefaultAuthToken = "LIBREHAPTICS_CS2_TOKEN";
    public const string SourceKey = "CS2:GSI";
    public const int MaxBodyBytes = 256 * 1024;
    public const int MaxHeaderBytes = 16 * 1024;
    private const int ReadTimeoutMs = 5000;
    private const int MaxConcurrentConnections = 8;

    private readonly LoomLiteEngine _engine;
    private readonly Action<string>? _onWarning;
    private readonly object _lifecycleLock = new();
    private readonly object _processorLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private SemaphoreSlim? _connectionSlots;
    private Cs2RuntimeSettings _settings = new();
    private byte[] _expectedTokenSha256 = SHA256.HashData(Encoding.UTF8.GetBytes(DefaultAuthToken));
    private Cs2StateMachine? _processor;
    private int _boundPort;
    private int _disposed;
    private bool _running;
    private long _processedRequests;
    private long _emittedPackets;

    public bool IsRunning => _listener != null && _acceptTask is { IsCompleted: false };
    public int BoundPort => _boundPort;
    public long ProcessedRequests => Interlocked.Read(ref _processedRequests);
    public long EmittedPackets => Interlocked.Read(ref _emittedPackets);

    public Cs2GsiBridgeService(LoomLiteEngine engine, Action<string>? onWarning = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _onWarning = onWarning;
    }

    public static bool IsCs2GameId(string? gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return false;

        string trimmed = gameId.Trim();
        return trimmed.Equals("pc-CS2", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("mod-CS2", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Starts listening on <c>127.0.0.1</c> using optional user overrides from the standalone CS2 config file.
    /// Returns <see langword="false"/> without throwing if the port is already occupied by an external bridge.
    /// </summary>
    public bool Start(int? overridePort = null, string? overrideToken = null, bool? overrideRequireAuth = null, string? overrideConfigPath = null)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_listener != null)
                return true;

            _settings = LoadUserSettings(overrideConfigPath);
            if (overridePort is >= 0 and <= 65535)
                _settings.GsiPort = overridePort.Value;
            if (!string.IsNullOrWhiteSpace(overrideToken))
                _settings.AuthToken = overrideToken.Trim();
            if (overrideRequireAuth.HasValue)
                _settings.RequireAuthToken = overrideRequireAuth.Value;

            _expectedTokenSha256 = SHA256.HashData(Encoding.UTF8.GetBytes(_settings.AuthToken));
            Interlocked.Exchange(ref _emittedPackets, 0);

            try
            {
                var listener = new TcpListener(IPAddress.Loopback, _settings.GsiPort);
                listener.Start();
                lock (_processorLock)
                {
                    _processor?.Dispose();
                    _processor = new Cs2StateMachine(
                        _engine,
                        _settings,
                        enableBackgroundTimer: true,
                        onPacketDispatched: () => Interlocked.Increment(ref _emittedPackets));
                    _running = true;
                }
                _boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _listener = listener;
                _connectionSlots = new SemaphoreSlim(MaxConcurrentConnections);
                _cts = new CancellationTokenSource();
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _connectionSlots, _cts.Token));
                return true;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _onWarning?.Invoke($"CS2 GSI port {_settings.GsiPort} is already in use (standalone LibreHaptics.Cs2Gsi bridge running?).");
                CleanupLocked();
                return false;
            }
            catch (Exception ex)
            {
                _onWarning?.Invoke($"Failed to start built-in CS2 GSI bridge on 127.0.0.1:{_settings.GsiPort}: {ex.Message}");
                CleanupLocked();
                return false;
            }
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? acceptTask;
        TcpListener? listener;
        SemaphoreSlim? slots;
        Cs2StateMachine? processorToDispose;

        lock (_lifecycleLock)
        {
            cts = _cts;
            acceptTask = _acceptTask;
            listener = _listener;
            slots = _connectionSlots;
            _cts = null;
            _acceptTask = null;
            _listener = null;
            _connectionSlots = null;
            _boundPort = 0;

            lock (_processorLock)
            {
                _running = false;
                processorToDispose = _processor;
                _processor = null;
            }
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { acceptTask?.Wait(500); } catch { }
        processorToDispose?.Dispose();
        cts?.Dispose();
        slots?.Dispose();
    }

    private void CleanupLocked()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        _acceptTask = null;
        try { _connectionSlots?.Dispose(); } catch { }
        _connectionSlots = null;
        _boundPort = 0;

        Cs2StateMachine? processorToDispose;
        lock (_processorLock)
        {
            _running = false;
            processorToDispose = _processor;
            _processor = null;
        }
        processorToDispose?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, SemaphoreSlim slots, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                continue;
            }

            try
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { client.Dispose(); } catch { }
                break;
            }

            _ = HandleClientWithSlotReleaseAsync(client, slots, ct);
        }
    }

    private async Task HandleClientWithSlotReleaseAsync(TcpClient client, SemaphoreSlim slots, CancellationToken serverCt)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                await HandleClientAsync(client, serverCt).ConfigureAwait(false);
            }
        }
        catch
        {
            // Isolate individual client socket errors
        }
        finally
        {
            try { slots.Release(); } catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        reqCts.CancelAfter(ReadTimeoutMs);
        CancellationToken ct = reqCts.Token;

        using NetworkStream stream = client.GetStream();
        var reader = new BufferedLineReader(stream);

        HttpHeaderInfo hdr = await ReadHeadersAsync(reader, ct).ConfigureAwait(false);
        if (hdr.ErrorCode != 0)
        {
            await SendResponseAsync(stream, hdr.ErrorCode, hdr.ErrorReason, null, ct).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(hdr.Method, "POST", StringComparison.Ordinal))
        {
            await SendResponseAsync(stream, 405, "Method Not Allowed", "Allow: POST\r\n", ct).ConfigureAwait(false);
            return;
        }

        if (hdr.ExpectContinue)
        {
            byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        if (hdr.ContentLength > MaxBodyBytes)
        {
            await SendResponseAsync(stream, 413, "Payload Too Large", null, ct).ConfigureAwait(false);
            return;
        }

        (byte[] body, int bodyErr, string bodyReason) = hdr.IsChunked
            ? await ReadChunkedBodyAsync(reader, MaxBodyBytes, ct).ConfigureAwait(false)
            : hdr.HasContentLength
                ? await ReadFixedBodyAsync(reader, (int)hdr.ContentLength, ct).ConfigureAwait(false)
                : (Array.Empty<byte>(), 411, "Length Required");

        if (bodyErr != 0)
        {
            await SendResponseAsync(stream, bodyErr, bodyReason, null, ct).ConfigureAwait(false);
            return;
        }

        if (body.Length == 0)
        {
            await SendResponseAsync(stream, 400, "Bad Request", null, ct).ConfigureAwait(false);
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            await SendResponseAsync(stream, 400, "Bad Request", null, ct).ConfigureAwait(false);
            return;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                await SendResponseAsync(stream, 400, "Bad Request", null, ct).ConfigureAwait(false);
                return;
            }

            if (_settings.RequireAuthToken)
            {
                int authStatus = CheckAuthToken(doc.RootElement);
                if (authStatus == 401)
                {
                    await SendResponseAsync(stream, 401, "Unauthorized", null, ct).ConfigureAwait(false);
                    return;
                }
                if (authStatus == 403)
                {
                    await SendResponseAsync(stream, 403, "Forbidden", null, ct).ConfigureAwait(false);
                    return;
                }
            }

            lock (_processorLock)
            {
                if (!_running || _processor == null || serverCt.IsCancellationRequested)
                {
                    return;
                }
                _processor.ProcessGameState(doc.RootElement, Environment.TickCount64);
                Interlocked.Increment(ref _processedRequests);
            }
        }

        await SendResponseAsync(stream, 200, "OK", null, ct).ConfigureAwait(false);
    }

    private int CheckAuthToken(JsonElement root)
    {
        if (!root.TryGetProperty("auth", out JsonElement authObj) ||
            authObj.ValueKind != JsonValueKind.Object ||
            !authObj.TryGetProperty("token", out JsonElement tokenProp) ||
            tokenProp.ValueKind != JsonValueKind.String)
        {
            return 401;
        }

        string? token = tokenProp.GetString();
        if (string.IsNullOrEmpty(token))
            return 401;

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return CryptographicOperations.FixedTimeEquals(hash, _expectedTokenSha256) ? 200 : 403;
    }

    private static async Task<HttpHeaderInfo> ReadHeadersAsync(BufferedLineReader reader, CancellationToken ct)
    {
        int total = 0;
        string? reqLine = await reader.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false);
        if (reqLine == null) return HttpHeaderInfo.Fail(400, "Bad Request");

        total += reqLine.Length + 2;
        string[] parts = reqLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            return HttpHeaderInfo.Fail(400, "Bad Request");

        bool hasLen = false;
        long len = 0;
        bool chunked = false;
        bool expectContinue = false;

        while (true)
        {
            int rem = MaxHeaderBytes - total;
            if (rem <= 0) return HttpHeaderInfo.Fail(431, "Request Header Fields Too Large");

            string? line = await reader.ReadLineAsync(rem, ct).ConfigureAwait(false);
            if (line == null) return HttpHeaderInfo.Fail(400, "Bad Request");
            total += line.Length + 2;
            if (line.Length == 0) break;

            int colon = line.IndexOf(':');
            if (colon <= 0) return HttpHeaderInfo.Fail(400, "Bad Request");

            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) || parsed < 0)
                    return HttpHeaderInfo.Fail(400, "Bad Request");
                if (hasLen && len != parsed)
                    return HttpHeaderInfo.Fail(400, "Bad Request");
                hasLen = true;
                len = parsed;
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                     value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                chunked = true;
            }
            else if (name.Equals("Expect", StringComparison.OrdinalIgnoreCase) &&
                     value.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
            {
                expectContinue = true;
            }
        }

        return new HttpHeaderInfo(parts[0], hasLen, len, chunked, expectContinue, 0, string.Empty);
    }

    private static async Task<(byte[] Body, int Err, string Reason)> ReadFixedBodyAsync(BufferedLineReader reader, int len, CancellationToken ct)
    {
        if (len == 0) return (Array.Empty<byte>(), 0, string.Empty);
        byte[] buf = new byte[len];
        int off = 0;
        while (off < len)
        {
            int n = await reader.ReadBytesAsync(buf.AsMemory(off, len - off), ct).ConfigureAwait(false);
            if (n <= 0) return (Array.Empty<byte>(), 400, "Bad Request");
            off += n;
        }
        return (buf, 0, string.Empty);
    }

    private static async Task<(byte[] Body, int Err, string Reason)> ReadChunkedBodyAsync(BufferedLineReader reader, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] scratch = new byte[4096];
        while (true)
        {
            string? sizeLine = await reader.ReadLineAsync(128, ct).ConfigureAwait(false);
            if (sizeLine == null) return (Array.Empty<byte>(), 400, "Bad Request");
            int semi = sizeLine.IndexOf(';');
            string hex = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
                return (Array.Empty<byte>(), 400, "Bad Request");

            if (chunkSize == 0)
            {
                while (true)
                {
                    string? trailer = await reader.ReadLineAsync(1024, ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(trailer)) break;
                }
                break;
            }

            if (ms.Length + chunkSize > maxBytes)
                return (Array.Empty<byte>(), 413, "Payload Too Large");

            int rem = chunkSize;
            while (rem > 0)
            {
                int n = await reader.ReadBytesAsync(scratch.AsMemory(0, Math.Min(rem, scratch.Length)), ct).ConfigureAwait(false);
                if (n <= 0) return (Array.Empty<byte>(), 400, "Bad Request");
                ms.Write(scratch, 0, n);
                rem -= n;
            }

            string? crlf = await reader.ReadLineAsync(4, ct).ConfigureAwait(false);
            if (crlf == null || crlf.Length != 0)
                return (Array.Empty<byte>(), 400, "Bad Request");
        }
        return (ms.ToArray(), 0, string.Empty);
    }

    private static async Task SendResponseAsync(NetworkStream stream, int code, string reason, string? extraHeaders, CancellationToken ct)
    {
        byte[] bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\n{extraHeaders ?? string.Empty}Content-Length: 0\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            try { stream.Socket.Shutdown(SocketShutdown.Send); } catch { }
        }
        catch
        {
        }
    }

    private static Cs2RuntimeSettings LoadUserSettings(string? explicitConfigPath)
    {
        var settings = new Cs2RuntimeSettings();
        string path = !string.IsNullOrWhiteSpace(explicitConfigPath)
            ? explicitConfigPath
            : GetDefaultUserConfigPath();

        if (!File.Exists(path))
            return settings;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return settings;

            if (TryGetInt(root, "gsiPort", out int port) && port is > 0 and <= 65535)
                settings.GsiPort = port;
            if (TryGetString(root, "authToken", out string tok) && !string.IsNullOrWhiteSpace(tok))
                settings.AuthToken = tok.Trim();
            if (TryGetBool(root, "requireAuthToken", out bool reqAuth))
                settings.RequireAuthToken = reqAuth;
            if (TryGetFloat(root, "globalIntensity", out float gi))
                settings.GlobalIntensity = Math.Clamp(gi, 0f, 2f);
            if (TryGetBool(root, "preferEms", out bool ems))
                settings.PreferEms = ems;
            if (TryGetInt(root, "lowHealthThreshold", out int lht))
                settings.LowHealthThreshold = Math.Clamp(lht, 1, 99);

            if (TryGetObject(root, "effects", out JsonElement eff))
            {
                if (TryGetBool(eff, "recoil", out bool v)) settings.Recoil = v;
                if (TryGetBool(eff, "damage", out v)) settings.Damage = v;
                if (TryGetBool(eff, "flashbang", out v)) settings.Flashbang = v;
                if (TryGetBool(eff, "fire", out v)) settings.Fire = v;
                if (TryGetBool(eff, "smoke", out v)) settings.Smoke = v;
                if (TryGetBool(eff, "reload", out v)) settings.Reload = v;
                if (TryGetBool(eff, "bomb", out v)) settings.Bomb = v;
                if (TryGetBool(eff, "death", out v)) settings.Death = v;
                if (TryGetBool(eff, "roundPhase", out v)) settings.RoundPhase = v;
                if (TryGetBool(eff, "heartbeat", out v)) settings.Heartbeat = v;
                if (TryGetBool(eff, "killFeedback", out v)) settings.KillFeedback = v;
                if (TryGetBool(eff, "mvpFeedback", out v)) settings.MvpFeedback = v;
            }
        }
        catch
        {
            // Fall back to safe defaults if user config file is malformed
        }

        return settings;
    }

    private static string GetDefaultUserConfigPath()
    {
        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "LibreHaptics", "cs2-gsi", "config.json");
        }

        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string root = !string.IsNullOrWhiteSpace(xdg)
            ? xdg.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(root, "librehaptics-cs2", "config.json");
    }

    private static bool TryGetObject(JsonElement obj, string name, out JsonElement child)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
            {
                child = p.Value;
                return true;
            }
        }
        child = default;
        return false;
    }

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
            {
                value = p.Value.GetString() ?? string.Empty;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetInt(JsonElement obj, string name, out int value)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out value))
                return true;
        }
        value = 0;
        return false;
    }

    private static bool TryGetFloat(JsonElement obj, string name, out float value)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetSingle(out value) && float.IsFinite(value))
                return true;
        }
        value = 0f;
        return false;
    }

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.True) { value = true; return true; }
                if (p.Value.ValueKind == JsonValueKind.False) { value = false; return true; }
            }
        }
        value = false;
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
    }

    private readonly record struct HttpHeaderInfo(
        string Method,
        bool HasContentLength,
        long ContentLength,
        bool IsChunked,
        bool ExpectContinue,
        int ErrorCode,
        string ErrorReason)
    {
        public static HttpHeaderInfo Fail(int code, string reason) => new(string.Empty, false, 0, false, false, code, reason);
    }

    private sealed class BufferedLineReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buf = new byte[4096];
        private int _pos;
        private int _len;

        public BufferedLineReader(Stream stream) => _stream = stream;

        public async Task<string?> ReadLineAsync(int maxLen, CancellationToken ct)
        {
            var sb = new StringBuilder(64);
            while (true)
            {
                if (_pos >= _len)
                {
                    _len = await _stream.ReadAsync(_buf.AsMemory(), ct).ConfigureAwait(false);
                    _pos = 0;
                    if (_len == 0) return sb.Length > 0 ? sb.ToString().TrimEnd('\r') : null;
                }

                byte b = _buf[_pos++];
                if (b == (byte)'\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                    return sb.ToString();
                }

                if (sb.Length >= maxLen) return null;
                sb.Append((char)b);
            }
        }

        public async Task<int> ReadBytesAsync(Memory<byte> dest, CancellationToken ct)
        {
            int avail = _len - _pos;
            if (avail > 0)
            {
                int copy = Math.Min(avail, dest.Length);
                _buf.AsSpan(_pos, copy).CopyTo(dest.Span);
                _pos += copy;
                return copy;
            }
            return await _stream.ReadAsync(dest, ct).ConfigureAwait(false);
        }
    }

    private sealed class Cs2RuntimeSettings
    {
        public int GsiPort { get; set; } = DefaultPort;
        public string AuthToken { get; set; } = DefaultAuthToken;
        public bool RequireAuthToken { get; set; } = true;
        public float GlobalIntensity { get; set; } = 1.0f;
        public bool PreferEms { get; set; } = true;
        public int LowHealthThreshold { get; set; } = 25;
        public bool Recoil { get; set; } = true;
        public bool Damage { get; set; } = true;
        public bool Flashbang { get; set; } = true;
        public bool Fire { get; set; } = true;
        public bool Smoke { get; set; } = true;
        public bool Reload { get; set; } = true;
        public bool Bomb { get; set; } = true;
        public bool Death { get; set; } = true;
        public bool RoundPhase { get; set; } = true;
        public bool Heartbeat { get; set; } = true;
        public bool KillFeedback { get; set; } = true;
        public bool MvpFeedback { get; set; } = true;
    }

    /// <summary>
    /// Direct in-process CS2 GSI -> LoomLiteEngine haptic synthesizer (ABI v1.1).
    /// </summary>
    private sealed class Cs2StateMachine : IDisposable
    {
        private const long ReconnectResetMs = 4000;
        private const long HeartbeatIdleCutoffMs = 35_000;
        private const long FireRateLimitMs = 320;
        private const long SmokeRateLimitMs = 650;
        private const long BombActionRateLimitMs = 450;

        private const float HandRightX = 1.80f;
        private const float HandRightY = 0.20f;
        private const float HandRightZ = 0.50f;
        private const float ShoulderRightX = 0.68f;
        private const float ShoulderRightY = 0.60f;
        private const float ShoulderFrontZ = 0.92f;
        private const float HeadY = 1.35f;
        private const float HeartX = -0.30f;
        private const float HeartY = 0.65f;
        private const float HeartZ = 0.95f;
        private const float HeartSpread = 0.42f;

        private static readonly uint HashFire = Fnv1a("Cs2Fire");
        private static readonly uint HashSmoke = Fnv1a("Cs2Smoke");

        private readonly object _stateLock = new();
        private readonly LoomLiteEngine _engine;
        private readonly Cs2RuntimeSettings _cfg;
        private readonly bool _enableBackgroundTimer;
        private readonly Action? _onPacketDispatched;
        private Timer? _heartbeatTimer;
        private bool _heartbeatTimerRunning;
        private bool _disposed;
        private long _emittedPackets;

        private uint _sequence;
        private int _prevHealth = -1;
        private int _prevArmor = -1;
        private bool? _prevHelmet;
        private int _prevAmmo = -1;
        private int _prevFlashed = -1;
        private int _prevSmoke;
        private int _prevBurn;
        private int _prevRoundKills = -1;
        private int _prevRoundKillHs = -1;
        private int _prevMvps = -1;
        private int _prevMapRound = -1;
        private string _prevBombState = string.Empty;
        private string _prevRoundPhase = string.Empty;
        private string _prevMapPhase = string.Empty;
        private string _activeWeapon = string.Empty;
        private string _mySteamId = string.Empty;
        private bool _wasAlive = true;
        private bool _wasSpectating;
        private bool _inMenu;
        private bool _isReloading;
        private bool _isPlantingOrDefusing;
        private bool _c4EquippedForPlant;
        private bool _fireSustainedActive;
        private bool _smokeSustainedActive;
        private long _lastRequestMs;
        private long _lastFirePulseMs;
        private long _lastSmokePulseMs;
        private long _lastBombActionPulseMs;
        private long _nextHeartbeatMs;
        private long _pendingDubMs;

        public long EmittedPackets => Interlocked.Read(ref _emittedPackets);

        public Cs2StateMachine(
            LoomLiteEngine engine,
            Cs2RuntimeSettings cfg,
            bool enableBackgroundTimer = true,
            Action? onPacketDispatched = null)
        {
            _engine = engine;
            _cfg = cfg;
            _enableBackgroundTimer = enableBackgroundTimer;
            _onPacketDispatched = onPacketDispatched;
        }

        private void ResetTrackingLocked()
        {
            StopSustainedLocked();
            _prevHealth = -1;
            _prevArmor = -1;
            _prevHelmet = null;
            _prevAmmo = -1;
            _prevFlashed = -1;
            _prevSmoke = 0;
            _prevBurn = 0;
            _prevRoundKills = -1;
            _prevRoundKillHs = -1;
            _activeWeapon = string.Empty;
            _isReloading = false;
            _isPlantingOrDefusing = false;
            _c4EquippedForPlant = false;
            _lastFirePulseMs = 0;
            _lastSmokePulseMs = 0;
            _lastBombActionPulseMs = 0;
            StopHeartbeatLocked();
        }

        private void StopSustainedLocked()
        {
            if (_fireSustainedActive)
            {
                _engine.StopByHash(HashFire);
                _fireSustainedActive = false;
            }
            if (_smokeSustainedActive)
            {
                _engine.StopByHash(HashSmoke);
                _smokeSustainedActive = false;
            }
        }

        private void StopHeartbeatLocked()
        {
            _nextHeartbeatMs = 0;
            _pendingDubMs = 0;
            UpdateHeartbeatTimerLocked(shouldRun: false);
        }

        private void UpdateHeartbeatTimerLocked(bool shouldRun)
        {
            if (!_enableBackgroundTimer || _disposed)
            {
                if (_heartbeatTimerRunning && _heartbeatTimer != null)
                {
                    _heartbeatTimerRunning = false;
                    try { _heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }
                return;
            }

            if (shouldRun && !_heartbeatTimerRunning)
            {
                _heartbeatTimer ??= new Timer(static state => ((Cs2StateMachine)state!).OnHeartbeatTimerTick(),
                    this, Timeout.Infinite, Timeout.Infinite);
                _heartbeatTimerRunning = true;
                try { _heartbeatTimer.Change(180, 180); } catch { }
            }
            else if (!shouldRun && _heartbeatTimerRunning && _heartbeatTimer != null)
            {
                _heartbeatTimerRunning = false;
                try { _heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }
        }

        private void OnHeartbeatTimerTick()
        {
            long nowMs = Environment.TickCount64;
            lock (_stateLock)
            {
                if (_disposed || _inMenu || _wasSpectating || !_wasAlive || _prevHealth <= 0 || _prevHealth > _cfg.LowHealthThreshold)
                {
                    StopHeartbeatLocked();
                    return;
                }
                if (_lastRequestMs > 0 && (nowMs - _lastRequestMs) > HeartbeatIdleCutoffMs)
                {
                    StopHeartbeatLocked();
                    return;
                }
                ProcessHeartbeatTickLocked(nowMs);
            }
        }

        public void StopBackgroundTimer()
        {
            lock (_stateLock)
            {
                StopSustainedLocked();
                StopHeartbeatLocked();
            }
        }

        public void Dispose()
        {
            Timer? timer;
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                StopSustainedLocked();
                _nextHeartbeatMs = 0;
                _pendingDubMs = 0;
                _heartbeatTimerRunning = false;
                timer = _heartbeatTimer;
                _heartbeatTimer = null;
            }
            timer?.Dispose();
        }

        public void ProcessGameState(JsonElement root, long nowMs)
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                ProcessGameStateLocked(root, nowMs);
            }
        }

        private void ProcessGameStateLocked(JsonElement root, long nowMs)
        {
            if (_lastRequestMs > 0 && (nowMs - _lastRequestMs) > ReconnectResetMs)
            {
                ResetTrackingLocked();
                _prevBombState = string.Empty;
                _prevRoundPhase = string.Empty;
                _prevMapRound = -1;
                _prevMvps = -1;
                _wasAlive = true;
            }
            _lastRequestMs = nowMs;

            if (root.TryGetProperty("map", out JsonElement mapObj) && mapObj.ValueKind == JsonValueKind.Object)
            {
                string mapPhase = GetStr(mapObj, "phase");
                if (!string.IsNullOrEmpty(mapPhase))
                {
                    if (!string.IsNullOrEmpty(_prevMapPhase) && !string.Equals(mapPhase, _prevMapPhase, StringComparison.Ordinal))
                    {
                        ResetTrackingLocked();
                        _prevBombState = string.Empty;
                        _prevRoundPhase = string.Empty;
                        _prevMapRound = -1;
                        _prevMvps = -1;
                        _wasAlive = true;
                    }
                    _prevMapPhase = mapPhase;
                }

                int mapRound = GetInt(mapObj, "round", -1);
                if (mapRound >= 0)
                {
                    if (_prevMapRound >= 0 && mapRound != _prevMapRound)
                    {
                        ResetTrackingLocked();
                        _prevBombState = string.Empty;
                        _wasAlive = true;
                    }
                    _prevMapRound = mapRound;
                }
            }

            bool hasPlayer = root.TryGetProperty("player", out JsonElement playerObj) && playerObj.ValueKind == JsonValueKind.Object;
            if (hasPlayer)
            {
                string activity = GetStr(playerObj, "activity");
                if (string.Equals(activity, "menu", StringComparison.OrdinalIgnoreCase))
                {
                    if (!_inMenu)
                    {
                        _inMenu = true;
                        ResetTrackingLocked();
                        _prevBombState = string.Empty;
                        _prevRoundPhase = string.Empty;
                        _prevMapRound = -1;
                        _prevMvps = -1;
                        _wasAlive = true;
                    }
                    return;
                }
                if (_inMenu)
                {
                    _inMenu = false;
                    ResetTrackingLocked();
                }

                if (root.TryGetProperty("provider", out JsonElement prov) && prov.ValueKind == JsonValueKind.Object)
                {
                    string myId = GetIdStr(prov, "steamid");
                    if (!string.IsNullOrEmpty(myId))
                    {
                        _mySteamId = myId;
                    }
                    string obsId = GetIdStr(playerObj, "steamid");
                    if (!string.IsNullOrEmpty(myId) && !string.IsNullOrEmpty(obsId) && !string.Equals(myId, obsId, StringComparison.Ordinal))
                    {
                        if (!_wasSpectating)
                        {
                            _wasSpectating = true;
                            ResetTrackingLocked();
                        }
                        return;
                    }
                    if (_wasSpectating)
                    {
                        _wasSpectating = false;
                        ResetTrackingLocked();
                    }
                }
            }

            string currentRoundBomb = string.Empty;
            if (root.TryGetProperty("round", out JsonElement roundObj) && roundObj.ValueKind == JsonValueKind.Object)
            {
                string phase = GetStr(roundObj, "phase");
                if (!string.IsNullOrEmpty(phase) && !string.Equals(phase, _prevRoundPhase, StringComparison.Ordinal))
                {
                    if (phase.Equals("freezetime", StringComparison.OrdinalIgnoreCase))
                    {
                        ResetTrackingLocked();
                        _prevBombState = string.Empty;
                        _wasAlive = true;
                        EmitRoundPhase(phase);
                    }
                    else if (phase.Equals("live", StringComparison.OrdinalIgnoreCase) ||
                             phase.Equals("over", StringComparison.OrdinalIgnoreCase))
                    {
                        EmitRoundPhase(phase);
                    }
                    _prevRoundPhase = phase;
                }

                currentRoundBomb = GetStr(roundObj, "bomb");
                if (!string.IsNullOrEmpty(currentRoundBomb))
                {
                    bool transientAction =
                        string.Equals(currentRoundBomb, "planting", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(currentRoundBomb, "defusing", StringComparison.OrdinalIgnoreCase);
                    if (!transientAction && !string.Equals(currentRoundBomb, _prevBombState, StringComparison.OrdinalIgnoreCase))
                    {
                        EmitBombState(currentRoundBomb);
                        _prevBombState = currentRoundBomb;
                    }
                }
                else if (_prevRoundPhase.Equals("freezetime", StringComparison.OrdinalIgnoreCase))
                {
                    _prevBombState = string.Empty;
                }
            }

            string rootBombState = string.Empty;
            bool rootBombLocalPlayer = true;
            if (root.TryGetProperty("bomb", out JsonElement bombObj) && bombObj.ValueKind == JsonValueKind.Object)
            {
                rootBombState = GetStr(bombObj, "state");
                string bombPlayerId = GetIdStr(bombObj, "player");
                if (!string.IsNullOrEmpty(bombPlayerId) && !string.IsNullOrEmpty(_mySteamId))
                {
                    rootBombLocalPlayer = string.Equals(bombPlayerId, _mySteamId, StringComparison.Ordinal);
                }
            }

            JsonElement weapons = default;
            bool hasWeaponsObj = hasPlayer && playerObj.TryGetProperty("weapons", out weapons) && weapons.ValueKind == JsonValueKind.Object;
            WeaponScanResult weaponScan = hasWeaponsObj ? InspectWeapons(weapons) : default;

            if (hasPlayer && playerObj.TryGetProperty("state", out JsonElement st) && st.ValueKind == JsonValueKind.Object)
            {
                int hp = GetInt(st, "health", 100);
                int armor = GetInt(st, "armor", 0);
                bool? helmet = GetOptBool(st, "helmet");
                int flashed = GetInt(st, "flashed", 0);
                int burning = GetInt(st, "burning", 0);
                int smoked = GetInt(st, "smoked", 0);
                int kills = GetInt(st, "round_kills", -1);
                int killHs = GetInt(st, "round_killhs", -1);
                string act = GetStr(playerObj, "activity");

                bool actPlant = act.Equals("planting", StringComparison.OrdinalIgnoreCase);
                bool actDefuse = act.Equals("defusing", StringComparison.OrdinalIgnoreCase);
                bool rndPlant = currentRoundBomb.Equals("planting", StringComparison.OrdinalIgnoreCase);
                bool rndDefuse = currentRoundBomb.Equals("defusing", StringComparison.OrdinalIgnoreCase);
                bool objPlant = rootBombLocalPlayer && rootBombState.Equals("planting", StringComparison.OrdinalIgnoreCase);
                bool objDefuse = rootBombLocalPlayer && rootBombState.Equals("defusing", StringComparison.OrdinalIgnoreCase);
                bool c4PlantState = weaponScan.IsC4PlantingState;

                if (actPlant || actDefuse || rndPlant || rndDefuse || objPlant || objDefuse || c4PlantState)
                {
                    bool planting = actPlant || rndPlant || objPlant || c4PlantState;
                    _c4EquippedForPlant = true;
                    if (!_isPlantingOrDefusing)
                    {
                        _isPlantingOrDefusing = true;
                        _lastBombActionPulseMs = nowMs;
                        EmitBombAction(planting, true);
                    }
                    else if (nowMs - _lastBombActionPulseMs >= BombActionRateLimitMs)
                    {
                        _lastBombActionPulseMs = nowMs;
                        EmitBombAction(planting, false);
                    }
                }
                else
                {
                    _isPlantingOrDefusing = false;
                    if (weaponScan.IsC4Active &&
                        _prevRoundPhase.Equals("live", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrEmpty(currentRoundBomb))
                    {
                        if (!_c4EquippedForPlant)
                        {
                            _c4EquippedForPlant = true;
                            EmitBombAction(true, true);
                        }
                    }
                    else if (hasWeaponsObj && !weaponScan.IsC4Active)
                    {
                        _c4EquippedForPlant = false;
                    }
                }

                bool reloading = act.Equals("reloading", StringComparison.OrdinalIgnoreCase) || weaponScan.IsReloadingState;
                if (reloading && !_isReloading)
                {
                    _isReloading = true;
                    EmitReload(true, _prevAmmo == 0);
                }
                else if (!reloading && _isReloading)
                {
                    _isReloading = false;
                    EmitReload(false, false);
                }

                if (_wasAlive && hp == 0)
                {
                    _wasAlive = false;
                    StopSustainedLocked();
                    StopHeartbeatLocked();
                    EmitDeath();
                }
                else if (!_wasAlive && hp > 0)
                {
                    _wasAlive = true;
                }

                if (_prevHealth != -1 && hp < _prevHealth && hp > 0)
                {
                    int dmg = _prevHealth - hp;
                    bool armorHit = _prevArmor != -1 && armor < _prevArmor;
                    bool helmetBroken = _prevHelmet == true && helmet == false;
                    EmitDamage(dmg, armorHit, helmetBroken);
                }

                if (_prevFlashed != -1 && flashed > 50 && _prevFlashed <= 50)
                    EmitFlashbang(flashed);

                if (smoked > 0)
                {
                    if (_prevSmoke == 0 || (smoked >= 40 && (nowMs - _lastSmokePulseMs) >= SmokeRateLimitMs))
                    {
                        _lastSmokePulseMs = nowMs;
                        EmitSmoke(smoked);
                    }
                }
                else if (_smokeSustainedActive)
                {
                    _engine.StopByHash(HashSmoke);
                    _smokeSustainedActive = false;
                }

                if (burning > 0)
                {
                    if (_prevBurn == 0 || (nowMs - _lastFirePulseMs) >= FireRateLimitMs)
                    {
                        _lastFirePulseMs = nowMs;
                        EmitFire(burning, _prevBurn == 0);
                    }
                }
                else if (_fireSustainedActive)
                {
                    _engine.StopByHash(HashFire);
                    _fireSustainedActive = false;
                }

                if (kills >= 0)
                {
                    if (_prevRoundKills >= 0 && kills > _prevRoundKills)
                        EmitKill(killHs >= 0 && _prevRoundKillHs >= 0 && killHs > _prevRoundKillHs);
                    _prevRoundKills = kills;
                }
                if (killHs >= 0) _prevRoundKillHs = killHs;

                _prevHealth = hp;
                _prevArmor = armor;
                if (helmet.HasValue) _prevHelmet = helmet.Value;
                _prevFlashed = flashed;
                _prevSmoke = smoked;
                _prevBurn = burning;

                if (_wasAlive && hp > 0 && hp <= _cfg.LowHealthThreshold)
                {
                    ProcessHeartbeatTickLocked(nowMs);
                    UpdateHeartbeatTimerLocked(shouldRun: _cfg.Heartbeat);
                }
                else
                {
                    StopHeartbeatLocked();
                }
            }

            if (hasPlayer && playerObj.TryGetProperty("match_stats", out JsonElement stats) && stats.ValueKind == JsonValueKind.Object)
            {
                int mvps = GetInt(stats, "mvps", -1);
                if (mvps >= 0)
                {
                    if (_prevMvps >= 0 && mvps > _prevMvps) EmitMvp();
                    _prevMvps = mvps;
                }
            }

            if (hasWeaponsObj)
            {
                if (weaponScan.HasSelectedWeapon)
                {
                    if (!string.Equals(_activeWeapon, weaponScan.Name, StringComparison.Ordinal))
                    {
                        _activeWeapon = weaponScan.Name;
                        _prevAmmo = weaponScan.Ammo;
                    }
                    else
                    {
                        if (!weaponScan.IsReloadingState && !_isReloading &&
                            _prevAmmo != -1 && weaponScan.Ammo >= 0 && weaponScan.Ammo < _prevAmmo)
                        {
                            EmitWeaponFire(weaponScan.Name, weaponScan.Type);
                        }
                        if (weaponScan.Ammo >= 0)
                        {
                            _prevAmmo = weaponScan.Ammo;
                        }
                    }
                }
                else
                {
                    _activeWeapon = string.Empty;
                    _prevAmmo = -1;
                }
            }
        }

        private void ProcessHeartbeatTickLocked(long nowMs)
        {
            if (!_cfg.Heartbeat || _prevHealth <= 0 || _prevHealth > _cfg.LowHealthThreshold)
                return;

            float urgency = 1.0f - Math.Clamp(_prevHealth / (float)Math.Max(1, _cfg.LowHealthThreshold), 0f, 1f);
            float bpm = 68f + 56f * urgency;
            long cycleMs = (long)(60000f / bpm);
            long dubOffsetMs = Math.Clamp((long)(cycleMs * 0.24f), 180L, 260L);

            if (_nextHeartbeatMs == 0 || nowMs >= _nextHeartbeatMs)
            {
                EmitHeartbeat(_prevHealth, isPrimaryLub: true);
                _pendingDubMs = nowMs + dubOffsetMs;
                _nextHeartbeatMs = nowMs + cycleMs;
            }
            else if (_pendingDubMs > 0 && nowMs >= _pendingDubMs)
            {
                _pendingDubMs = 0;
                EmitHeartbeat(_prevHealth, isPrimaryLub: false);
            }
        }

        private readonly record struct WeaponScanResult(
            bool HasSelectedWeapon,
            string Name,
            string Type,
            int Ammo,
            bool IsReloadingState,
            bool IsC4Active,
            bool IsC4PlantingState);

        private static WeaponScanResult InspectWeapons(JsonElement weaponsObj)
        {
            bool found = false;
            string foundName = string.Empty;
            string foundType = string.Empty;
            int foundAmmo = -1;
            bool isReloadingState = false;
            bool isC4Active = false;
            bool isC4PlantingState = false;

            foreach (JsonProperty wp in weaponsObj.EnumerateObject())
            {
                JsonElement w = wp.Value;
                if (w.ValueKind != JsonValueKind.Object) continue;

                string name = GetStr(w, "name");
                string state = GetStr(w, "state");
                bool isActive = state.Equals("active", StringComparison.OrdinalIgnoreCase);
                bool isReload = state.Equals("reloading", StringComparison.OrdinalIgnoreCase);
                bool isPlanting = state.Equals("planting", StringComparison.OrdinalIgnoreCase);

                if (name.Equals("weapon_c4", StringComparison.OrdinalIgnoreCase))
                {
                    if (isActive) isC4Active = true;
                    if (isPlanting) isC4PlantingState = true;
                }

                if ((isActive || isReload) && !found)
                {
                    found = true;
                    foundName = name;
                    foundType = GetStr(w, "type");
                    foundAmmo = GetInt(w, "ammo_clip", -1);
                    isReloadingState = isReload;
                }
            }

            return new WeaponScanResult(found, foundName, foundType, foundAmmo, isReloadingState, isC4Active, isC4PlantingState);
        }

        private void EmitWeaponFire(string name, string type)
        {
            if (!_cfg.Recoil) return;
            string n = name.ToLowerInvariant();
            string t = type.ToLowerInvariant();
            float e, sharp, freq, glide, handDecay, torsoDecay, torsoSpread, shoulder;
            LH_WaveShape wave;
            string effectId;

            if (t.Contains("sniper") || n.Contains("awp") || n.Contains("ssg08") || n.Contains("scar20") || n.Contains("g3sg1"))
            {
                bool awp = n.Contains("awp");
                e = awp ? 1.30f : 1.00f; sharp = 0.96f; freq = awp ? 52f : 72f; glide = -24f;
                handDecay = awp ? 125f : 105f; torsoDecay = awp ? 145f : 125f; torsoSpread = 1.05f;
                wave = LH_WaveShape.Impulse; shoulder = awp ? 0.90f : 0.72f; effectId = "Cs2WeaponSniper";
            }
            else if (t.Contains("shotgun") || n.Contains("nova") || n.Contains("xm1014") || n.Contains("mag7") || n.Contains("sawedoff"))
            {
                e = 1.15f; sharp = 0.94f; freq = 58f; glide = -26f;
                handDecay = 110f; torsoDecay = 132f; torsoSpread = 0.95f;
                wave = LH_WaveShape.Square; shoulder = 0.85f; effectId = "Cs2WeaponShotgun";
            }
            else if (t.Contains("submachine") || t.Contains("smg"))
            {
                e = 0.56f; sharp = 0.87f; freq = 148f; glide = -45f;
                handDecay = 62f; torsoDecay = 80f; torsoSpread = 0.46f;
                wave = LH_WaveShape.Impulse; shoulder = 0.34f; effectId = "Cs2WeaponSmg";
            }
            else if (t.Contains("rifle") || t.Contains("machine gun"))
            {
                bool heavy = n.Contains("ak47") || n.Contains("negev") || n.Contains("m249") || n.Contains("sg556") || t.Contains("machine gun");
                e = heavy ? 0.86f : 0.74f; sharp = 0.91f; freq = heavy ? 96f : 118f; glide = -42f;
                handDecay = heavy ? 82f : 72f; torsoDecay = heavy ? 112f : 96f; torsoSpread = heavy ? 0.72f : 0.58f;
                wave = LH_WaveShape.Impulse; shoulder = heavy ? 0.65f : 0.52f; effectId = "Cs2WeaponRifle";
            }
            else
            {
                bool heavy = n.Contains("deagle") || n.Contains("revolver");
                e = heavy ? 0.94f : 0.50f; sharp = heavy ? 0.95f : 0.88f; freq = heavy ? 86f : 165f; glide = heavy ? -38f : -55f;
                handDecay = heavy ? 72f : 58f; torsoDecay = heavy ? 88f : 74f; torsoSpread = 0.34f;
                wave = LH_WaveShape.Impulse; shoulder = heavy ? 0.50f : 0.28f; effectId = "Cs2WeaponPistol";
            }

            uint hash = Fnv1a(effectId);
            var hand = MakePacket(LH_BusID.WeaponRecoil, LH_ZoneHint.HandRight,
                LH_Flags.ActiveBraking | (_cfg.PreferEms ? LH_Flags.PreferEms : LH_Flags.SuppressEms),
                HandRightX, HandRightY, HandRightZ, 0.22f, e, sharp, freq, glide, handDecay, wave, hash);

            var sh = MakePacket(LH_BusID.WeaponRecoil, LH_ZoneHint.Torso,
                LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
                ShoulderRightX, ShoulderRightY, ShoulderFrontZ, torsoSpread,
                e * shoulder, Math.Clamp(sharp * 0.80f, 0.35f, 0.85f),
                Math.Clamp(freq * 0.78f, 28f, 180f), glide * 0.6f, torsoDecay, LH_WaveShape.Sine, hash);
            DispatchPair(in hand, in sh);
        }

        private void EmitDamage(int dmg, bool armorHit, bool helmetHit)
        {
            if (!_cfg.Damage) return;
            float e = Math.Clamp(dmg / 35.0f, 0.32f, 1.35f);
            if (helmetHit)
            {
                uint hash = Fnv1a("Cs2DamageHelmet");
                var head = MakePacket(LH_BusID.CriticalImpact, LH_ZoneHint.Head, LH_Flags.ActiveBraking | LH_Flags.Headshot | LH_Flags.SuppressEms, 0f, HeadY, 0.82f, 0.65f, Math.Clamp(e * 1.05f, 0.40f, 1.45f), 0.88f, 260f, -95f, 95f, LH_WaveShape.Triangle, hash);
                var collar = MakePacket(LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.SuppressEms, 0f, 0.78f, 0.90f, 0.55f, Math.Clamp(e * 0.65f, 0.25f, 1.00f), 0.75f, 120f, -30f, 115f, LH_WaveShape.Triangle, hash);
                DispatchPair(in head, in collar);
                return;
            }

            LH_EventPacket pkt = armorHit
                ? MakePacket(LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.SuppressEms, 0f, 0.22f, 0.92f, 0.72f, e * 0.90f, 0.68f, 225f, -75f, 110f, LH_WaveShape.Triangle, Fnv1a("Cs2DamageArmor"))
                : MakePacket(LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.SuppressEms | (dmg >= 60 ? LH_Flags.BypassLimiter : LH_Flags.None), 0f, 0.18f, 0.95f, 0.48f, e, 0.92f, 135f, -60f, 125f, LH_WaveShape.Impulse, Fnv1a("Cs2DamageBody"));
            DispatchSingle(in pkt);
        }

        private void EmitFlashbang(int flashed)
        {
            if (!_cfg.Flashbang) return;
            float norm = Math.Clamp(flashed / 255.0f, 0.25f, 1.0f);
            float e = 0.45f + 0.55f * norm;
            uint hash = Fnv1a("Cs2Flashbang");
            var head = MakePacket(LH_BusID.CriticalImpact, LH_ZoneHint.Head, LH_Flags.Headshot | LH_Flags.SuppressEms, 0f, HeadY, 0.80f, 0.85f, e, 0.65f, 280f, -120f, 260f, LH_WaveShape.Triangle, hash);
            var chest = MakePacket(LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.SuppressEms, 0f, 0.35f, 0.85f, 1.15f, e * 0.55f, 0.30f, 95f, -35f, 240f, LH_WaveShape.Triangle, hash);
            DispatchPair(in head, in chest);
        }

        private void EmitFire(int burning, bool entered)
        {
            if (!_cfg.Fire) return;
            float norm = Math.Clamp(burning / 255.0f, 0.25f, 1.0f);
            var pkt = MakePacket(LH_BusID.Environment, LH_ZoneHint.Torso, LH_Flags.SuppressEms | LH_Flags.ReplaceByHash, 0f, -0.10f, 0.35f, 1.65f, (entered ? 0.55f : 0.30f) + 0.35f * norm, 0.20f, 155f, 20f, 380f, LH_WaveShape.Noise, HashFire);
            if (pkt.energy > 0.001f)
            {
                DispatchSingle(in pkt);
                _fireSustainedActive = true;
            }
        }

        private void EmitSmoke(int smoked)
        {
            if (!_cfg.Smoke) return;
            float norm = Math.Clamp(smoked / 255.0f, 0.15f, 1.0f);
            var pkt = MakePacket(LH_BusID.Environment, LH_ZoneHint.Torso, LH_Flags.SuppressEms | LH_Flags.ReplaceByHash, 0f, 0.15f, 0.45f, 1.85f, 0.14f + 0.16f * norm, 0.20f, 55f, -5f, 700f, LH_WaveShape.Triangle, HashSmoke);
            if (pkt.energy > 0.001f)
            {
                DispatchSingle(in pkt);
                _smokeSustainedActive = true;
            }
        }

        private void EmitBombState(string state)
        {
            if (!_cfg.Bomb) return;
            string s = state.ToLowerInvariant();
            LH_EventPacket pkt = s == "exploded"
                ? MakePacket(LH_BusID.Environment, LH_ZoneHint.Torso, LH_Flags.BypassLimiter | LH_Flags.SuppressEms, 0f, 0f, 0.25f, 2.25f, 1.45f, 0.42f, 28f, -10f, 420f, LH_WaveShape.Noise, Fnv1a("Cs2BombExploded"))
                : s == "defused"
                    ? MakePacket(LH_BusID.UiFeedback, LH_ZoneHint.Torso, LH_Flags.SuppressEms, 0f, 0.35f, 0.90f, 1.15f, 0.48f, 0.35f, 110f, 95f, 220f, LH_WaveShape.Sine, Fnv1a("Cs2BombDefused"))
                    : MakePacket(LH_BusID.UiFeedback, LH_ZoneHint.Torso, LH_Flags.SuppressEms, 0f, 0.30f, 0.90f, 1.05f, 0.55f, 0.55f, 190f, -40f, 130f, LH_WaveShape.Triangle, Fnv1a("Cs2BombPlanted"));
            DispatchSingle(in pkt);
        }

        private void EmitBombAction(bool planting, bool isStart)
        {
            if (!_cfg.Bomb) return;
            var pkt = MakePacket(LH_BusID.UiFeedback, LH_ZoneHint.HandRight, LH_Flags.ActiveBraking | LH_Flags.SuppressEms, HandRightX, HandRightY, HandRightZ, 0.25f, isStart ? 0.42f : 0.24f, 0.68f, planting ? 175f : 135f, planting ? 25f : -20f, isStart ? 52f : 38f, LH_WaveShape.Impulse, Fnv1a("Cs2BombAction"));
            DispatchSingle(in pkt);
        }

        private void EmitReload(bool isStart, bool emptyMag)
        {
            if (!_cfg.Reload) return;
            var pkt = MakePacket(LH_BusID.UiFeedback, LH_ZoneHint.HandRight, LH_Flags.ActiveBraking | LH_Flags.SuppressEms, HandRightX, HandRightY, HandRightZ, 0.22f, isStart ? (emptyMag ? 0.38f : 0.28f) : 0.36f, 0.72f, isStart ? 155f : 210f, isStart ? -30f : 35f, isStart ? 48f : 42f, LH_WaveShape.Impulse, Fnv1a("Cs2Reload"));
            DispatchSingle(in pkt);
        }

        private void EmitDeath()
        {
            if (!_cfg.Death) return;
            var pkt = MakePacket(LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.BypassLimiter | LH_Flags.SuppressEms, 0f, 0f, 0f, 2.30f, 1.30f, 0.55f, 36f, -16f, 550f, LH_WaveShape.Sine, Fnv1a("Cs2Death"));
            DispatchSingle(in pkt);
        }

        private void EmitRoundPhase(string phase)
        {
            if (!_cfg.RoundPhase) return;
            bool live = phase.Equals("live", StringComparison.OrdinalIgnoreCase);
            var pkt = MakePacket(LH_BusID.UiFeedback, LH_ZoneHint.Torso, LH_Flags.SuppressEms, 0f, 0.30f, 0.90f, 0.95f, 0.24f, 0.35f, live ? 130f : 85f, live ? 40f : -20f, 90f, LH_WaveShape.Sine, Fnv1a("Cs2RoundPhase"));
            DispatchSingle(in pkt);
        }

        private void EmitHeartbeat(int hp, bool isPrimaryLub)
        {
            if (!_cfg.Heartbeat) return;
            float urgency = 1.0f - Math.Clamp(hp / (float)Math.Max(1, _cfg.LowHealthThreshold), 0f, 1f);
            float lubBase = 0.28f + 0.18f * urgency;
            float energy = isPrimaryLub ? lubBase : lubBase * 0.68f;
            var pkt = MakePacket(LH_BusID.PlayerVitals, LH_ZoneHint.Torso, LH_Flags.SuppressEms, HeartX, HeartY, HeartZ, HeartSpread, energy, isPrimaryLub ? 0.40f : 0.30f, isPrimaryLub ? 54f : 44f, isPrimaryLub ? -10f : -8f, isPrimaryLub ? 85f : 95f, LH_WaveShape.Sine, Fnv1a("Cs2Heartbeat"));
            DispatchSingle(in pkt);
        }

        private void EmitKill(bool hs)
        {
            if (!_cfg.KillFeedback) return;
            var pkt = MakePacket(LH_BusID.UiFeedback, LH_ZoneHint.Torso, LH_Flags.SuppressEms, 0f, 0.35f, 0.90f, 0.65f, hs ? 0.34f : 0.24f, hs ? 0.72f : 0.50f, hs ? 235f : 165f, hs ? 55f : 25f, hs ? 95f : 78f, hs ? LH_WaveShape.Triangle : LH_WaveShape.Sine, Fnv1a(hs ? "Cs2KillHeadshot" : "Cs2Kill"));
            DispatchSingle(in pkt);
        }

        private void EmitMvp()
        {
            if (!_cfg.MvpFeedback) return;
            var pkt = MakePacket(LH_BusID.UiFeedback, LH_ZoneHint.Torso, LH_Flags.SuppressEms, 0f, 0.35f, 0.90f, 1.10f, 0.32f, 0.40f, 120f, 110f, 185f, LH_WaveShape.Sine, Fnv1a("Cs2Mvp"));
            DispatchSingle(in pkt);
        }

        private LH_EventPacket MakePacket(
            LH_BusID bus, LH_ZoneHint zone, LH_Flags flags,
            float x, float y, float z, float spread,
            float baseEnergy, float sharp, float freq, float glide, float decay,
            LH_WaveShape wave, uint hash)
        {
            float scaled = Math.Clamp(baseEnergy * _cfg.GlobalIntensity, 0f, 2.0f);
            var pkt = new LH_EventPacket
            {
                target_display_time_ns = 0,
                sequence_id = ++_sequence,
                bus_id = bus,
                payload_type = LH_PayloadType.Parametric,
                zone_hint = zone,
                flags = flags,
                entry_pos_x = x,
                entry_pos_y = y,
                entry_pos_z = z,
                spread_radius = Math.Clamp(spread, 0.01f, 2.50f)
            };
            pkt.ClearHapticUnion();
            pkt.energy = scaled;
            pkt.attack_sharpness = Math.Clamp(sharp, 0f, 1f);
            pkt.base_freq_hz = Math.Clamp(freq, 5f, 500f);
            pkt.freq_glide_hz = Math.Clamp(glide, -450f, 450f);
            pkt.decay_ms = Math.Clamp(decay, 1f, 2000f);
            pkt.wave_shape = wave;
            pkt.effect_hash = hash;
            return pkt;
        }

        private void DispatchSingle(in LH_EventPacket pkt)
        {
            if (pkt.energy <= 0.001f) return;
            _ = _engine.EnqueuePacketWithAssetOverride(in pkt, sourceKey: SourceKey);
            Interlocked.Increment(ref _emittedPackets);
            _onPacketDispatched?.Invoke();
        }

        private void DispatchPair(in LH_EventPacket primary, in LH_EventPacket secondary)
        {
            if (primary.energy <= 0.001f) return;
            bool overridden = _engine.EnqueuePacketWithAssetOverride(in primary, sourceKey: SourceKey);
            Interlocked.Increment(ref _emittedPackets);
            _onPacketDispatched?.Invoke();
            if (!overridden && secondary.energy > 0.001f)
            {
                _ = _engine.EnqueuePacketWithAssetOverride(in secondary, sourceKey: SourceKey);
                Interlocked.Increment(ref _emittedPackets);
                _onPacketDispatched?.Invoke();
            }
        }

        private static uint Fnv1a(string id)
        {
            uint h = 0x811C9DC5u;
            foreach (char c in id)
            {
                byte b = (byte)(c is >= 'A' and <= 'Z' ? c + 32 : c);
                h ^= b;
                h *= 0x01000193u;
            }
            return h;
        }

        private static string GetIdStr(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out JsonElement p)) return string.Empty;
            if (p.ValueKind == JsonValueKind.String) return p.GetString() ?? string.Empty;
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v)) return v.ToString(CultureInfo.InvariantCulture);
            return string.Empty;
        }

        private static string GetStr(JsonElement el, string name) =>
            el.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? string.Empty) : string.Empty;

        private static int GetInt(JsonElement el, string name, int fallback)
        {
            if (!el.TryGetProperty(name, out JsonElement p)) return fallback;
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)) return v;
            if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out int pv)) return pv;
            return fallback;
        }

        private static bool? GetOptBool(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out JsonElement p)) return null;
            if (p.ValueKind == JsonValueKind.True) return true;
            if (p.ValueKind == JsonValueKind.False) return false;
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int num)) return num != 0;
            if (p.ValueKind == JsonValueKind.String && bool.TryParse(p.GetString(), out bool b)) return b;
            return null;
        }
    }
}
