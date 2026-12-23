using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class PhoneRelayIngressSecurityTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";

    private static readonly IPAddress LanAddress = IPAddress.Parse("192.168.1.50");

    private static byte[] Serialize(LH_EventPacket packet)
    {
        var bytes = new byte[LH_EventPacket.PacketSizeBytes];
        MemoryMarshal.Write(bytes, in packet);
        return bytes;
    }

    private static LH_EventPacket Kinetic()
    {
        var p = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1f),
            energy: 0.5f,
            sharpness: 0.7f,
            baseFreqHz: 150f,
            decayMs: 60f,
            spreadRadius: 0.25f,
            bus: LH_BusID.UiFeedback,
            zone: LH_ZoneHint.Torso);
        p.effect_hash = 0u;
        return p;
    }

    [Fact]
    public void HttpGate_LoopbackAlwaysAllowed_LanNeedsMatchingKey()
    {
        string plain = "GET / HTTP/1.1\r\nHost: x\r\n\r\n";
        string withHeader = "GET / HTTP/1.1\r\nHost: x\r\nX-LH-Key: " + Key + "\r\n\r\n";
        string withBadHeader = "GET / HTTP/1.1\r\nHost: x\r\nX-LH-Key: nope\r\n\r\n";
        string withQuery = "GET /v1/tact/?key=" + Key + " HTTP/1.1\r\nHost: x\r\n\r\n";
        string withBadQuery = "GET /v1/tact/?key=nope HTTP/1.1\r\nHost: x\r\n\r\n";

        Assert.True(IngressSecurity.IsAuthorizedHttp(plain, isLoopback: true, accessKey: ""));
        Assert.True(IngressSecurity.IsAuthorizedHttp(plain, isLoopback: true, accessKey: Key));

        Assert.True(IngressSecurity.IsAuthorizedHttp(plain, isLoopback: false, accessKey: null)); // upstream: gate disabled
        Assert.False(IngressSecurity.IsAuthorizedHttp(plain, isLoopback: false, accessKey: "")); // phone before pairing: fail closed
        Assert.False(IngressSecurity.IsAuthorizedHttp(plain, isLoopback: false, accessKey: Key));
        Assert.True(IngressSecurity.IsAuthorizedHttp(withHeader, isLoopback: false, accessKey: Key));
        Assert.False(IngressSecurity.IsAuthorizedHttp(withBadHeader, isLoopback: false, accessKey: Key));
        Assert.True(IngressSecurity.IsAuthorizedHttp(withQuery, isLoopback: false, accessKey: Key));
        Assert.False(IngressSecurity.IsAuthorizedHttp(withBadQuery, isLoopback: false, accessKey: Key));
    }

    [Fact]
    public void UdpGate_LanNeedsValidKeyedFrame_LoopbackAllowsPlain()
    {
        byte[] payload = Serialize(Kinetic());
        byte[] keyed = UdpEventReceiver.BuildKeyedDatagram(Key, payload);

        Assert.Equal(IngressSecurity.UdpKeyPrefixBytes + payload.Length, keyed.Length);
        Assert.Equal((byte)'L', keyed[0]);
        Assert.Equal((byte)'K', keyed[2]);

        Assert.True(IngressSecurity.TryUnwrapUdpDatagram(keyed, false, Key, out var unwrapped));
        Assert.Equal(payload, unwrapped.ToArray());

        // Wrong key / missing key / truncated frame are rejected
        Assert.False(IngressSecurity.TryUnwrapUdpDatagram(keyed, false, "ffffffffffffffffffffffffffffffff", out _));
        Assert.False(IngressSecurity.TryUnwrapUdpDatagram(keyed, false, "", out _));
        Assert.False(IngressSecurity.TryUnwrapUdpDatagram(keyed.AsSpan(0, 6), false, Key, out _));

        // Plain packets: loopback ok, LAN only when the gate is disabled (upstream), never in phone mode
        Assert.True(IngressSecurity.TryUnwrapUdpDatagram(payload, true, Key, out var loopbackPayload));
        Assert.Equal(payload, loopbackPayload.ToArray());
        Assert.False(IngressSecurity.TryUnwrapUdpDatagram(payload, false, Key, out _));
        Assert.False(IngressSecurity.TryUnwrapUdpDatagram(payload, false, "", out _));
        Assert.True(IngressSecurity.TryUnwrapUdpDatagram(payload, false, null, out var upstreamPayload));
        Assert.Equal(payload, upstreamPayload.ToArray());

        // Tampered payload fails the tag check even when the magic matches
        byte[] tampered = (byte[])keyed.Clone();
        tampered[^1] ^= 0xFF;
        Assert.False(IngressSecurity.TryUnwrapUdpDatagram(tampered, false, Key, out _));
    }

    [Fact]
    public async Task KeyedUdpEventReceiver_AcceptsKeyedFramesOverLoopback_AndRejectsForged()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new LibreHaptics.HAL.MockHardwareBridge(LibreHaptics.HAL.DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var receiver = new UdpEventReceiver(engine, listenPort: 0, bindAddress: IPAddress.Loopback, accessKey: Key);
        receiver.Start();

        byte[] payload = Serialize(Kinetic());
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var target = new IPEndPoint(IPAddress.Loopback, receiver.BoundPort);

        // Forged tag must be dropped
        byte[] forged = (byte[])UdpEventReceiver.BuildKeyedDatagram(Key, payload).Clone();
        forged[5] ^= 0xFF;
        await sender.SendAsync(forged, forged.Length, target);

        // Valid keyed frame must be played
        byte[] valid = UdpEventReceiver.BuildKeyedDatagram(Key, payload);
        await sender.SendAsync(valid, valid.Length, target);

        Assert.True(SpinWait.SpinUntil(() => receiver.ReceivedPacketCount >= 1 && receiver.RejectedUnauthorizedCount >= 1, 2000));
        Assert.Equal(1, receiver.ReceivedPacketCount);
        Assert.Equal(1, receiver.RejectedUnauthorizedCount);
    }

    [Fact]
    public async Task KeyedBhapticsServer_StillServesLoopbackClients()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new LibreHaptics.HAL.MockHardwareBridge(LibreHaptics.HAL.DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var server = new VirtualBhapticsServer(engine, primaryPort: 0, secondaryPort: 0, legacyPort: 0,
            bindAddress: IPAddress.Loopback, accessKey: Key);
        server.Start();

        using var ws = new System.Net.WebSockets.ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundPrimaryPort}/"), CancellationToken.None);
        var buffer = new byte[16 * 1024];
        var res = await ws.ReceiveAsync(buffer, CancellationToken.None);
        string spoof = Encoding.UTF8.GetString(buffer, 0, res.Count);
        Assert.Contains("\"connected\":true", spoof.Replace(" ", ""));
        Assert.Equal(0, server.RejectedUnauthorizedCount);
        await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public void IngressSecurity_LoopbackDetectionMapsV4MappedAddresses()
    {
        Assert.True(IngressSecurity.IsLoopback(IPAddress.Loopback));
        Assert.True(IngressSecurity.IsLoopback(IPAddress.IPv6Loopback));
        Assert.True(IngressSecurity.IsLoopback(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.False(IngressSecurity.IsLoopback(LanAddress));
        Assert.False(IngressSecurity.IsLoopback(IPAddress.IPv6Any));
    }
}
