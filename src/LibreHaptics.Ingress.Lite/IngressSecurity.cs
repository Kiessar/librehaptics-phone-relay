using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Shared LAN access-control and WebSocket handshake helpers for the virtual ingress servers
/// (TrueGear WS, bHaptics WS, LH UDP ABI).
///
/// Security profile:
/// - loopback clients are always allowed (phone TEST view, local mods),
/// - non-loopback clients must present the phone-relay access key,
/// - <c>accessKey == null</c> disables the gate (upstream desktop builds),
/// - an empty access key (phone relay mode before pairing) fails closed.
///
/// UDP ABI frames from the LAN are wrapped as <c>"LHK1" (4B) + HMAC-SHA256(key, payload)[0..4] + payload</c>,
/// so the 64-byte packet layout stays unchanged and loopback mods keep sending plain packets.
/// </summary>
public static class IngressSecurity
{
    private const string WebSocketMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHttpHeaderBytes = 16 * 1024;
    private static readonly TimeSpan HttpHeaderReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly byte[] UdpKeyMagic = "LHK1"u8.ToArray();

    /// <summary>LHK1 magic (4 B) + truncated HMAC-SHA256 tag (4 B).</summary>
    public const int UdpKeyPrefixBytes = 8;

    /// <summary>
    /// Loopback check for a dual-stack listener: IPv4 loopback arrives as ::ffff:127.0.0.1 on the
    /// IPv6 socket, so map v4-mapped addresses back before IsLoopback.
    /// </summary>
    public static bool IsLoopback(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }

    /// <summary>
    /// True when an HTTP request may reach an ingress server: loopback is always allowed; any other
    /// address requires a configured access key matching the X-LH-Key header or ?key= query parameter.
    /// </summary>
    public static bool IsAuthorizedHttp(string headers, bool isLoopback, string? accessKey)
    {
        if (isLoopback) return true;
        if (accessKey is null) return true; // key gate disabled (non-phone builds: upstream behaviour)
        if (accessKey.Length == 0) return false; // phone mode without a configured key: fail closed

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
        byte[] b = Encoding.UTF8.GetBytes(accessKey);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static byte[] UnauthorizedHttpResponseBytes() =>
        Encoding.ASCII.GetBytes(
            "HTTP/1.1 401 Unauthorized\r\n" +
            "Content-Type: text/plain\r\n" +
            "Content-Length: 26\r\n" +
            "Connection: close\r\n\r\n" +
            "LAN key required for relay");

    public static async Task<string> ReadHttpHeadersAsync(NetworkStream stream, CancellationToken ct)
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

    public static bool TryExtractWebSocketKey(string headers, out string key)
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

    public static string ComputeWebSocketAccept(string key)
    {
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(key + WebSocketMagicGuid));
        return Convert.ToBase64String(hash);
    }

    /// <summary>Wraps a plain LH ABI datagram (one or more 64-byte packets) for LAN transport.</summary>
    public static byte[] BuildKeyedUdpDatagram(string accessKey, ReadOnlySpan<byte> payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessKey);
        if (payload.Length == 0) throw new ArgumentException("Empty LH UDP payload.", nameof(payload));

        var wrapped = new byte[UdpKeyPrefixBytes + payload.Length];
        UdpKeyMagic.CopyTo(wrapped, 0);
        byte[] tag = ComputeUdpTag(accessKey, payload);
        Array.Copy(tag, 0, wrapped, 4, 4);
        payload.CopyTo(wrapped.AsSpan(UdpKeyPrefixBytes));
        return wrapped;
    }

    /// <summary>
    /// Validates a received UDP datagram and returns the plain LH payload span.
    /// Loopback sources may send plain packets; LAN sources need a valid LHK1 frame (or an
    /// un-gated upstream receiver). A malformed/forged LHK1 frame is always rejected.
    /// </summary>
    public static bool TryUnwrapUdpDatagram(
        ReadOnlySpan<byte> datagram,
        bool isLoopback,
        string? accessKey,
        out ReadOnlySpan<byte> payload)
    {
        payload = datagram;
        bool keyed = datagram.Length >= UdpKeyPrefixBytes && datagram[..4].SequenceEqual(UdpKeyMagic);
        if (keyed)
        {
            if (string.IsNullOrEmpty(accessKey)) return false;
            byte[] expected = ComputeUdpTag(accessKey, datagram[UdpKeyPrefixBytes..]);
            if (!CryptographicOperations.FixedTimeEquals(expected.AsSpan(0, 4), datagram.Slice(4, 4))) return false;
            payload = datagram[UdpKeyPrefixBytes..];
            return payload.Length > 0;
        }
        if (isLoopback) return true;
        return accessKey is null; // key gate disabled (upstream); phone mode rejects plain LAN packets
    }

    private static byte[] ComputeUdpTag(string accessKey, ReadOnlySpan<byte> payload)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(accessKey);
        return HMACSHA256.HashData(keyBytes, payload);
    }
}
