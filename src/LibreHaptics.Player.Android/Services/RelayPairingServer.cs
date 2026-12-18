using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LibreHaptics.Player.Core;

namespace LibreHaptics.Player.Android.Services;

/// <summary>
/// TCP pairing channel on port <see cref="LoomRelayProtocol.ControlPort"/> (LAN, phone side).
/// A PC relay sends pair_begin {code, pub, client}; the UI shows the 2-digit code; when the
/// user taps ACCEPT the phone answers with its DH public value + HMAC proof and both sides
/// derive the same access key, which the service persists as IngressAccessKey.
/// </summary>
public sealed class RelayPairingServer : IDisposable
{
    private readonly Action<string> _onKeyEstablished;
    private readonly Action _onPromptChanged;
    private readonly object _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private PendingPairing? _pending;
    private bool _disposed;

    private sealed class PendingPairing
    {
        public string Code = string.Empty;
        public string Client = string.Empty;
        public string RemoteIp = string.Empty;
        public string PcPublicHex = string.Empty;
        public TaskCompletionSource<bool?> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <param name="onKeyEstablished">Called with the derived access key after the user accepted (persist + reload).</param>
    /// <param name="onPromptChanged">Called when a prompt appears or disappears (broadcast status).</param>
    public RelayPairingServer(Action<string> onKeyEstablished, Action onPromptChanged)
    {
        _onKeyEstablished = onKeyEstablished;
        _onPromptChanged = onPromptChanged;
    }

    public bool TryGetPrompt(out string code, out string client, out string remoteIp)
    {
        lock (_lock)
        {
            if (_pending != null)
            {
                code = _pending.Code;
                client = _pending.Client;
                remoteIp = _pending.RemoteIp;
                return true;
            }
        }
        code = string.Empty;
        client = string.Empty;
        remoteIp = string.Empty;
        return false;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_listener != null || _disposed) return;
            _cts = new CancellationTokenSource();
            try
            {
                var listener = new TcpListener(IPAddress.Any, LoomRelayProtocol.ControlPort);
                listener.Start();
                _listener = listener;
            }
            catch
            {
                _cts.Dispose();
                _cts = null;
                return;
            }
        }

        CancellationToken ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                TcpListener? listener;
                lock (_lock) listener = _listener;
                if (listener == null) break;
                try
                {
                    TcpClient client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClient(client), CancellationToken.None);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch
                {
                    try { await Task.Delay(150, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        });
    }

    /// <summary>User decision from the phone UI: true = accept, false = decline. Null timeout is handled internally.</summary>
    public void ResolvePending(bool accept)
    {
        PendingPairing? p;
        lock (_lock) p = _pending;
        p?.Decision.TrySetResult(accept);
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        PendingPairing? pending;
        lock (_lock)
        {
            listener = _listener;
            _listener = null;
            cts = _cts;
            _cts = null;
            pending = _pending;
            _pending = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { listener?.Stop(); } catch { }
        pending?.Decision.TrySetResult(null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void HandleClient(TcpClient tcp)
    {
        try
        {
            tcp.NoDelay = true;
            using (tcp)
            {
                NetworkStream stream = tcp.GetStream();
                stream.ReadTimeout = 6000;
                string? line = ReadLine(stream, 4096);
                if (line == null) return;

                using var doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;

                string op = GetString(root, "op");
                if (op != "pair_begin" && op != "pair")
                {
                    SendLine(stream, "{\"op\":\"pair_result\",\"status\":\"unknown_op\"}");
                    return;
                }

                string code = GetString(root, "code").Trim();
                string pcPub = GetString(root, "pub").Trim().ToLowerInvariant();
                string client = GetString(root, "client").Trim();
                if (client.Length > 48) client = client[..48];
                if (code.Length != 2 || !code.All(char.IsAsciiDigit) ||
                    pcPub.Length < 64 || pcPub.Length > 1024 || pcPub.Length % 2 != 0 || !pcPub.All(char.IsAsciiHexDigit))
                {
                    SendLine(stream, "{\"op\":\"pair_result\",\"status\":\"bad_request\"}");
                    return;
                }

                string remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
                if (remoteIp.StartsWith("::ffff:", StringComparison.Ordinal)) remoteIp = remoteIp[7..];
                if (remoteIp.Contains(':')) remoteIp = "IPv6";

                var pending = new PendingPairing
                {
                    Code = code,
                    Client = client.Length == 0 ? "PC Relay" : client,
                    RemoteIp = remoteIp,
                    PcPublicHex = pcPub
                };

                lock (_lock)
                {
                    if (_pending != null)
                    {
                        SendLine(stream, "{\"op\":\"pair_result\",\"status\":\"busy\"}");
                        return;
                    }
                    _pending = pending;
                }

                SendLine(stream, "{\"op\":\"pair_ack\",\"status\":\"pending\"}");
                _onPromptChanged();

                bool? decision = null;
                try
                {
                    if (pending.Decision.Task.Wait(TimeSpan.FromSeconds(90)))
                        decision = pending.Decision.Task.Result;
                }
                catch { }

                lock (_lock)
                {
                    if (ReferenceEquals(_pending, pending)) _pending = null;
                }
                _onPromptChanged();

                if (decision == true)
                {
                    var (privHex, phonePub) = LoomRelayProtocol.CreateKeyPair();
                    string shared = LoomRelayProtocol.ComputeSharedHex(privHex, pcPub);
                    string key = LoomRelayProtocol.DeriveKeyHex(shared, code, pcPub, phonePub);
                    string proof = LoomRelayProtocol.ComputePhoneProof(key);
                    SendLine(stream, JsonResult("accept", phonePub, proof));
                    try { _onKeyEstablished(key); } catch { }
                }
                else if (decision == false)
                {
                    SendLine(stream, JsonResult("reject", string.Empty, string.Empty));
                }
                else
                {
                    SendLine(stream, JsonResult("timeout", string.Empty, string.Empty));
                }
            }
        }
        catch
        {
        }
    }

    private static string JsonResult(string status, string pub, string proof) =>
        "{\"op\":\"pair_result\",\"proto\":\"" + LoomRelayProtocol.ProtocolName +
        "\",\"status\":\"" + status + "\",\"pub\":\"" + pub + "\",\"proof\":\"" + proof + "\"}";

    private static string GetString(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String)
            return e.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static string? ReadLine(NetworkStream stream, int maxBytes)
    {
        byte[] buf = new byte[maxBytes];
        int n = 0;
        while (n < buf.Length)
        {
            int b;
            try { b = stream.ReadByte(); } catch { return null; }
            if (b < 0) break;
            if (b == '\n') break;
            if (b != '\r') buf[n++] = (byte)b;
        }
        return n == 0 ? null : Encoding.UTF8.GetString(buf, 0, n);
    }

    private static void SendLine(NetworkStream stream, string line)
    {
        byte[] data = Encoding.UTF8.GetBytes(line + "\n");
        stream.Write(data, 0, data.Length);
        stream.Flush();
    }
}
