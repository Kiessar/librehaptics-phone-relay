using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace LibreHaptics.Player.Core;

/// <summary>
/// Shared constants + Diffie-Hellman key exchange for the LibreHaptics Phone Relay LAN
/// discovery / pairing protocol ("lhrelay1"). Mirrored in pc-relay/truegear_relay.py — any
/// change to the derivation strings or the group must be made on both sides.
///
/// Flow: phone broadcasts a UDP beacon (port <see cref="DiscoveryPort"/>) while the PC link is
/// enabled. The PC relay shows the phone, generates a 2-digit verification code + a fresh DH
/// key pair and sends pair_begin over TCP <see cref="ControlPort"/>. The phone shows the code;
/// when the user taps ACCEPT the phone generates its own DH pair and both sides derive the same
/// 16-byte access key, which then authenticates the TrueGear WS ingress via X-LH-Key.
/// </summary>
public static class LoomRelayProtocol
{
    public const string ProtocolName = "lhrelay1";
    public const int DiscoveryPort = 19877;   // UDP broadcast beacon port
    public const int ControlPort = 18234;     // TCP pairing channel, phone-side listener
    public const int UiDefaultPort = 18290;   // PC web UI (loopback only, python relay)
    public const int KeyBytes = 16;           // derived shared key length (32 hex chars)

    public const int PubHexLength = 512;      // 2048-bit group element as fixed hex
    public const string PhoneProofLabel = "lhrelay1-phone-accept";
    public const string KeyLabelPrefix = "lhrelay1-key|";

    /// <summary>RFC 3526 group 14 (2048-bit MODP) prime, generator 2.</summary>
    public const string PrimeHex =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
        "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3" +
        "BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051" +
        "015728E5A8AACAA68FFFFFFFFFFFFFFFF";

    private static readonly BigInteger P = BigInteger.Parse("0" + PrimeHex, NumberStyles.HexNumber);
    private static readonly BigInteger G = 2;

    /// <summary>Creates a fresh DH key pair; returns (private exponent hex, public value hex 512 chars).</summary>
    public static (string PrivateHex, string PublicHex) CreateKeyPair()
    {
        byte[] raw = RandomNumberGenerator.GetBytes(48);
        raw[0] &= 0x7F;
        var priv = new BigInteger(raw, isUnsigned: true, isBigEndian: true);
        if (priv.IsZero) priv = BigInteger.One;
        var pub = BigInteger.ModPow(G, priv, P);
        return (priv.ToString("x"), ToFixedHex(pub));
    }

    /// <summary>Public value g^private mod p as fixed 512 hex (used by tests / protocol debugging).</summary>
    public static string ComputePublicHex(string privateHex)
    {
        var priv = BigInteger.Parse("0" + privateHex.Trim(), NumberStyles.HexNumber);
        return ToFixedHex(BigInteger.ModPow(G, priv, P));
    }

    /// <summary>Shared secret g^(a*b) mod p from our private exponent and the peer public hex.</summary>
    public static string ComputeSharedHex(string privateHex, string peerPublicHex)
    {
        var priv = BigInteger.Parse("0" + privateHex.Trim(), NumberStyles.HexNumber);
        var peer = BigInteger.Parse("0" + peerPublicHex.Trim(), NumberStyles.HexNumber);
        return ToFixedHex(BigInteger.ModPow(peer, priv, P));
    }

    /// <summary>Derives the shared access key (32 lowercase hex chars). pcPubHex is always the PC's public value.</summary>
    public static string DeriveKeyHex(string sharedHex, string code, string pcPubHex, string phonePubHex)
    {
        byte[] sharedBytes = HexToFixedBytes(sharedHex, 256);
        byte[] pc = Encoding.ASCII.GetBytes(NormalizePubHex(pcPubHex));
        byte[] ph = Encoding.ASCII.GetBytes(NormalizePubHex(phonePubHex));
        using var ms = new MemoryStream(128 + sharedBytes.Length + pc.Length + ph.Length);
        byte[] prefix = Encoding.ASCII.GetBytes(KeyLabelPrefix);
        ms.Write(prefix);
        ms.Write(sharedBytes);
        byte[] sepCode = Encoding.ASCII.GetBytes("|" + code + "|");
        ms.Write(sepCode);
        ms.Write(pc);
        ms.WriteByte((byte)'|');
        ms.Write(ph);
        byte[] hash = SHA256.HashData(ms.ToArray());
        return Convert.ToHexString(hash.AsSpan(0, KeyBytes)).ToLowerInvariant();
    }

    /// <summary>HMAC proof the phone returns in pair_result so the PC can verify the shared key.</summary>
    public static string ComputePhoneProof(string keyHex)
    {
        byte[] mac = HMACSHA256.HashData(
            Encoding.ASCII.GetBytes(keyHex),
            Encoding.ASCII.GetBytes(PhoneProofLabel));
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    public static string ToFixedHex(BigInteger value)
    {
        // BigInteger.ToString("x") is two's-complement and prepends a '0' nibble when the top
        // bit is set (513 chars for half of all 2048-bit values), so trim any excess first.
        string hex = value.ToString("x");
        if (hex.Length > PubHexLength) hex = hex[^PubHexLength..];
        return hex.PadLeft(PubHexLength, '0');
    }

    /// <summary>Canonical 512-char lowercase hex for a public value (tolerates unpadded / 513-char forms).</summary>
    public static string NormalizePubHex(string? hex)
    {
        string h = (hex ?? string.Empty).Trim().ToLowerInvariant();
        int i = 0;
        while (i < h.Length - 1 && h[i] == '0') i++;
        h = h[i..];
        return h.Length > PubHexLength ? h[^PubHexLength..] : h.PadLeft(PubHexLength, '0');
    }

    private static byte[] HexToFixedBytes(string hex, int byteLength)
    {
        string h = hex.Trim().ToLowerInvariant();
        if (h.Length % 2 != 0) h = "0" + h;
        byte[] raw = Convert.FromHexString(h);
        if (raw.Length == byteLength) return raw;
        byte[] padded = new byte[byteLength];
        if (raw.Length > byteLength)
        {
            Buffer.BlockCopy(raw, raw.Length - byteLength, padded, 0, byteLength);
        }
        else
        {
            Buffer.BlockCopy(raw, 0, padded, byteLength - raw.Length, raw.Length);
        }
        return padded;
    }
}
