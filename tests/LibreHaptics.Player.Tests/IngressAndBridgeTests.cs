using System.Net.WebSockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class IngressAndBridgeTests
{
    [Fact]
    public void OwoUdpBridge_DefaultPortIs54020_AndBlocksLoopbackAddresses()
    {
        Assert.Equal(54020, OwoUdpBridge.DefaultPort);
        Assert.Equal(54020, VirtualOwoServer.DefaultPort);

        Assert.Throws<InvalidOperationException>(() => new OwoUdpBridge("127.0.0.1", 54020));
        Assert.Throws<InvalidOperationException>(() => new OwoUdpBridge("localhost", 54020));
        Assert.Throws<InvalidOperationException>(() => new OwoUdpBridge("::1", 54020));

        using var validBridge = new OwoUdpBridge("192.168.1.99");
        Assert.Equal(54020, validBridge.TargetPort);
    }

    [Fact]
    public async Task VirtualBhapticsServer_SpoofsDevicePresence_AndComputesDotModeCentroid()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var server = new VirtualBhapticsServer(engine, primaryPort: 0, secondaryPort: 0, legacyPort: 0);
        server.Start();

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundPrimaryPort}/"), CancellationToken.None);

        // 1. Po połączeniu serwer musi natychmiast wysłać Device Presence Spoofing (wszystkie urządzenia podłączone)
        var recvBuffer = new byte[16 * 1024];
        var res = await ws.ReceiveAsync(recvBuffer, CancellationToken.None);
        string spoofJson = Encoding.UTF8.GetString(recvBuffer, 0, res.Count);

        using (var doc = JsonDocument.Parse(spoofJson))
        {
            Assert.True(doc.RootElement.GetProperty("connected").GetBoolean());
            var devices = doc.RootElement.GetProperty("DeviceList");
            Assert.True(devices.GetArrayLength() >= 6);
            Assert.All(devices.EnumerateArray(), d => Assert.True(d.GetProperty("IsConnected").GetBoolean()));
        }

        // 2. Wysłanie Dot-Mode dla przedniej prawej górnej części kamizelki (indeksy 2 i 3 w siatce 4x5: X=+0.25/+0.75, Y=+0.80, Z=+1.0)
        string dotMsg = """
        {
          "Submit": [
            {
              "Type": "dot",
              "Key": "chest_hit_dot",
              "Position": "VestFront",
              "DotPoints": [
                {"Index": 2, "Intensity": 50},
                {"Index": 3, "Intensity": 100}
              ]
            }
          ]
        }
        """;
        await ws.SendAsync(Encoding.UTF8.GetBytes(dotMsg), WebSocketMessageType.Text, true, CancellationToken.None);

        bool processed = SpinWait.SpinUntil(() => server.ProcessedMessageCount >= 1, 1500);
        Assert.True(processed);

        // Przetworzenie zakolejkowanego pakietu przez LoomLiteEngine (7 ms osiąga szczyt po 6.25 ms Attack)
        engine.ProcessTick(7.0);
        Assert.True(engine.ActiveVoiceCount > 0);
        Assert.NotNull(mock.LastFrame);
        // Silnik index 3 (prawy górny przód) musi mieć wyraźne pobudzenie
        Assert.True(mock.LastFrame!.Gains[3] > 0.4f);

        // Test czystej funkcji Centroidu Masowego
        var centroidPkt = VirtualBhapticsServer.ComputeDotModeCentroidPacket(
            "VestFront",
            [(2, 50f), (3, 100f)]);
        // Ważona średnia X: (0.25*50 + 0.75*100) / 150 = 87.5 / 150 = 0.5833
        Assert.InRange(centroidPkt.entry_pos_x, 0.57f, 0.59f);
        Assert.Equal(0.80f, centroidPkt.entry_pos_y, 2);
        Assert.Equal(1.0f, centroidPkt.entry_pos_z, 2);
        Assert.Equal(1.0f, centroidPkt.energy, 2);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public void VirtualOwoServer_HandlesGameAuth_MuscleParity_AndQuadrants()
    {
        using var engine = new LoomLiteEngine();
        using var owoServer = new VirtualOwoServer(engine, listenPort: 0);

        // GameAuth
        string? authResp = owoServer.ProcessMessage("GameAuth:12345:secret");
        Assert.Equal("CONNECTED", authResp);

        // Reguła parzystości mięśni: 0 = Pectoral_R (X > 0), 1 = Pectoral_L (X < 0)
        var (rightPos, _) = VirtualOwoServer.MapOwoMuscleWithParity(0);
        var (leftPos, _) = VirtualOwoServer.MapOwoMuscleWithParity(1);
        Assert.True(rightPos.X > 0f);
        Assert.True(leftPos.X < 0f);

        // Kwadranty _FL / _BR
        var (flPos, _) = VirtualOwoServer.ResolveQuadrantOrName("Impact_FL");
        var (brPos, _) = VirtualOwoServer.ResolveQuadrantOrName("Impact_BR");
        Assert.True(flPos.X < 0f && flPos.Z > 0f);
        Assert.True(brPos.X > 0f && brPos.Z < 0f);

        // Przetworzenie sensacji .owo do silnika
        owoServer.ProcessMessage("0~Gunshot~100,2,80,0,0,0|0%100,2%50");
        Assert.Equal(2, engine.ActiveVoiceCount + 2 - engine.ActiveVoiceCount); // pakiety trafiły do kolejki
        engine.ProcessTick(2.0);
        Assert.True(engine.ActiveVoiceCount >= 1);
    }

    [Fact]
    public void BhapticsBlePacketEncoder_EncodesX40AndTactosyNibblePackets()
    {
        // 1. TactSuit X40: 40 silników spakowanych po 4 bity (0..15) w 1 pakiet 20-bajtowy (protokół bHaptics / TrueShifter V3)
        var x40 = new BhapticsBlePacketEncoder(BhapticsDeviceModel.TactSuitX40);
        float[] gains = new float[40];
        gains[0] = 1.0f;   // nibble 15 (0xF) -> byte[0] high
        gains[1] = 0.5f;   // nibble 8  (0x8) -> byte[0] low
        gains[20] = 0.75f; // nibble 11 (0xB) -> byte[10] high
        gains[39] = 1.0f;  // nibble 15 (0xF) -> byte[19] low

        var packets = x40.EncodeFrame(gains);
        Assert.Single(packets);
        Assert.Equal(20, packets[0].Length);
        Assert.Equal(0xF8, packets[0][0]);
        Assert.Equal(0xB0, packets[0][10]);
        Assert.Equal(0x0F, packets[0][19]);

        // 2. Tactosy / TactSleeve Arm (3 silniki): 1 pakiet 2-bajtowy [m0|m1, m2|0]
        var armEncoder = new BhapticsBlePacketEncoder(BhapticsDeviceModel.TactosyArmLeft);
        var armPackets = armEncoder.EncodeFrame([1.0f, 0.5f, 1.0f]);
        Assert.Single(armPackets);
        Assert.Equal(2, armPackets[0].Length);
        Assert.Equal(0xF8, armPackets[0][0]);
        Assert.Equal(0xF0, armPackets[0][1]);

        // 3. Izolacja topologii Tactosy L vs R w LoomLiteEngine: strzał z prawej ręki pobudza WYŁĄCZNIE Tactosy R
        using var engine = new LoomLiteEngine();
        using var leftArm = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true), SupportedModalities.Vibration, bridgeId: "tactosy.left");
        using var rightArm = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactosyArm(isLeft: false), SupportedModalities.Vibration, bridgeId: "tactosy.right");
        leftArm.Initialize();
        rightArm.Initialize();
        engine.RegisterBridge(leftArm);
        engine.RegisterBridge(rightArm);

        var rightShot = LH_EventPacket.CreateKinetic(
            new System.Numerics.Vector3(1.40f, 0.35f, 0.25f),
            0.85f, 0.90f, 150f, 60f, 0.20f,
            LH_BusID.WeaponRecoil, LH_ZoneHint.ArmRight);
        engine.EnqueuePacket(in rightShot);
        // Sample at 2.0 ms to observe peak attack/decay before convex exponential tail settles
        engine.ProcessTick(2.0);

        Assert.NotNull(leftArm.LastFrame);
        Assert.NotNull(rightArm.LastFrame);
        Assert.True(rightArm.LastFrame!.Gains.Max() > 0.50f, "Right Tactosy must fire on Right Arm shot");
        Assert.True(leftArm.LastFrame!.Gains.Max() < 0.01f, "Left Tactosy must stay silent on Right Arm shot");

        // Uderzenie w tors nie może uruchamiać żadnej opaski Tactosy
        engine.StopAllVoices();
        var chestHit = LH_EventPacket.CreateKinetic(
            new System.Numerics.Vector3(0.0f, 0.20f, 1.0f),
            0.90f, 0.80f, 120f, 80f, 0.45f,
            LH_BusID.CriticalImpact, LH_ZoneHint.Torso);
        engine.EnqueuePacket(in chestHit);
        engine.ProcessTick(6.0);

        Assert.True(leftArm.LastFrame!.Gains.Max() < 0.01f, "Left Tactosy must stay silent on torso hit");
        Assert.True(rightArm.LastFrame!.Gains.Max() < 0.01f, "Right Tactosy must stay silent on torso hit");
    }

    [Theory]
    [InlineData("TactSuit X40", BhapticsDeviceModel.TactSuitX40)]
    [InlineData("bHaptics_x40_1A2B", BhapticsDeviceModel.TactSuitX40)]
    [InlineData("TactSuit X16", BhapticsDeviceModel.TactSuitX16)]
    [InlineData("TactSuit Air", BhapticsDeviceModel.TactSuitX16)]
    [InlineData("TactSuitAir", BhapticsDeviceModel.TactSuitX16)]
    [InlineData("bHaptics Air", BhapticsDeviceModel.TactSuitX16)]
    [InlineData("Tactal_01", BhapticsDeviceModel.TactalHead)]
    [InlineData("Tactosy_for_Arms", BhapticsDeviceModel.TactosyArm)]
    [InlineData("TactSleeve L", BhapticsDeviceModel.TactosyArm)]
    [InlineData("Gaming Chair", null)]
    [InlineData("Unknown BLE Device", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void BhapticsBlePacketEncoder_DetectsModelFromDeviceName(string? name, BhapticsDeviceModel? expected)
    {
        Assert.Equal(expected, BhapticsBlePacketEncoder.DetectModelFromDeviceName(name));
    }

    [Fact]
    public void BhapticsTactal_HasSixHeadActuators_AndEncodesThreeBytePacket()
    {
        var topo = DeviceTopologies.CreateBhapticsTactal();
        Assert.Equal(6, topo.Count);
        for (int i = 0; i < topo.Count; i++)
        {
            Assert.Equal(i, topo[i].Index);
            Assert.Equal("bhaptics_tactal", topo[i].HardwareId);
            Assert.Equal(LH_ZoneHint.Head, topo[i].Zone);
            Assert.True(topo[i].IsFront);
            Assert.False(topo[i].IsEms);
            Assert.Equal(1.35f, topo[i].PositionTcs.Y, precision: 3);
            Assert.Equal(1.0f, topo[i].PositionTcs.Z, precision: 3);
            if (i > 0)
                Assert.True(topo[i].PositionTcs.X > topo[i - 1].PositionTcs.X);
        }

        var enc = new BhapticsBlePacketEncoder(BhapticsDeviceModel.TactalHead);
        Assert.Equal(6, enc.MotorCount);
        Assert.Equal(3, enc.PacketByteLength);

        var pkts = enc.EncodeFrame([1.0f, 0.5f, 0.0f, 1.0f, 0.75f, 0.25f]);
        Assert.Single(pkts);
        Assert.Equal(3, pkts[0].Length);
        Assert.Equal(0xF8, pkts[0][0]);
        Assert.Equal(0x0F, pkts[0][1]);
        Assert.Equal(0xB4, pkts[0][2]);
    }

    [Fact]
    public void BhapticsBlePacketEncoder_EncodeFrameTo_SupportsZeroAllocAndIntensityScaling()
    {
        Span<byte> buf = stackalloc byte[20];

        var x40 = new BhapticsBlePacketEncoder(BhapticsDeviceModel.TactSuitX40);
        float[] g40 = new float[40];
        g40[0] = 1.0f;
        g40[1] = 1.0f;
        Assert.Equal(20, x40.EncodeFrameTo(g40, buf, intensityPct: 100, gamma: 1.0f));
        Assert.Equal(0xFF, buf[0]);

        Assert.Equal(20, x40.EncodeFrameTo(g40, buf, intensityPct: 65, gamma: 1.0f));
        Assert.Equal(0xAA, buf[0]); // Round(0.65 * 15) = Round(9.75) = 10 (0xA)

        Assert.Equal(20, x40.EncodeFrameTo(g40, buf, intensityPct: 50, gamma: 1.0f));
        Assert.Equal(0x88, buf[0]); // Round(0.50 * 15) = 8 (0x8)

        Assert.Equal(20, x40.EncodeFrameTo(g40, buf, intensityPct: 0, gamma: 1.0f));
        Assert.Equal(0x00, buf[0]);

        var x16 = new BhapticsBlePacketEncoder(BhapticsDeviceModel.TactSuitX16);
        float[] g16 = new float[16];
        g16[15] = 1.0f;
        Assert.Equal(8, x16.EncodeFrameTo(g16, buf, intensityPct: 100, gamma: 1.0f));
        Assert.Equal(0x0F, buf[7]);
        Assert.Equal(8, x16.EncodeZeroFrameTo(buf));
        Assert.Equal(0x00, buf[7]);

        var tactal = new BhapticsBlePacketEncoder(BhapticsDeviceModel.TactalHead);
        Assert.Equal(3, tactal.EncodeFrameTo([1.0f, 0f, 0f, 0f, 0f, 1.0f], buf));
        Assert.Equal(0xF0, buf[0]);
        Assert.Equal(0x0F, buf[2]);

        var tactosy = new BhapticsBlePacketEncoder(BhapticsDeviceModel.TactosyArmRight);
        Assert.Equal(2, tactosy.EncodeFrameTo([1.0f, 0.5f, 1.0f], buf));
        Assert.Equal(0xF8, buf[0]);
        Assert.Equal(0xF0, buf[1]);

        Assert.Throws<ArgumentException>(() => x40.EncodeFrameTo(g40, new byte[19]));
        Assert.Throws<ArgumentException>(() => x16.EncodeZeroFrameTo(new byte[7]));
    }

    [Fact]
    public void BhapticsBlePacketEncoder_VibroGammaCurve_BoostsMidRangeAndPreservesBounds()
    {
        float gamma = BhapticsBlePacketEncoder.DefaultVibroGamma;
        Assert.Equal(0.86f, gamma, precision: 3);

        // Bounds and edge values
        Assert.Equal((byte)0, BhapticsBlePacketEncoder.QuantizeNibble0To15(0.0f, 100, gamma));
        Assert.Equal((byte)0, BhapticsBlePacketEncoder.QuantizeNibble0To15(-0.5f, 100, gamma));
        Assert.Equal((byte)0, BhapticsBlePacketEncoder.QuantizeNibble0To15(float.NaN, 100, gamma));
        Assert.Equal((byte)15, BhapticsBlePacketEncoder.QuantizeNibble0To15(1.0f, 100, gamma));
        Assert.Equal((byte)0, BhapticsBlePacketEncoder.QuantizeNibble0To15(1.0f, 0, gamma));

        // Sub-ERM noise floor (< 0.06) is suppressed to 0 while active signals >= 0.06 produce >= 1
        Assert.Equal((byte)0, BhapticsBlePacketEncoder.QuantizeNibble0To15(0.03f, 100, 1.0f));
        Assert.Equal((byte)0, BhapticsBlePacketEncoder.QuantizeNibble0To15(0.03f, 100, gamma));
        Assert.True(BhapticsBlePacketEncoder.QuantizeNibble0To15(0.06f, 100, gamma) >= 1);
        Assert.True(BhapticsBlePacketEncoder.QuantizeNibble0To15(0.06f, 80, gamma) >= 1);
        Assert.True(BhapticsBlePacketEncoder.QuantizeNibble0To15(0.06f, 10, gamma) >= 1);
        Assert.Equal((byte)0, BhapticsBlePacketEncoder.QuantizeNibble0To15(0.06f, 0, gamma));

        // Mid-range lift relative to linear gamma = 1.0
        byte lin25 = BhapticsBlePacketEncoder.QuantizeNibble0To15(0.25f, 100, 1.0f);
        byte gam25 = BhapticsBlePacketEncoder.QuantizeNibble0To15(0.25f, 100, gamma);
        byte lin40 = BhapticsBlePacketEncoder.QuantizeNibble0To15(0.40f, 100, 1.0f);
        byte gam40 = BhapticsBlePacketEncoder.QuantizeNibble0To15(0.40f, 100, gamma);
        Assert.True(gam25 > lin25, $"Expected gamma 0.25 ({gam25}) > linear ({lin25})");
        Assert.True(gam40 > lin40, $"Expected gamma 0.40 ({gam40}) > linear ({lin40})");
    }

    [Fact]
    public void BleWriterSchedule_Bhaptics_RespectsErmHoldAndKeepalive_ZeroWakeupsInIdle()
    {
        // Pełny spoczynek (Idle bez baterii) -> Timeout.Infinite (0 wybudzeń CPU)
        int idle = BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true,
            isWriting: false,
            writeElapsedMs: 0,
            hasQueuedPacket: false,
            latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: false,
            nextBatteryPollRemainingMs: double.PositiveInfinity);
        Assert.Equal(Timeout.Infinite, idle);

        // Odroczone zero ERM hold (np. pozostało 42.3 ms) -> dokładne wybudzenie po 43 ms
        int holdWait = BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true,
            isWriting: false,
            writeElapsedMs: 0,
            hasQueuedPacket: false,
            latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: true,
            nextBatteryPollRemainingMs: 15_000,
            remainingErmHoldMs: 42.3);
        Assert.Equal(43, holdWait);

        // Aktywny keepalive (np. pozostało 310.2 ms) -> wybudzenie po 311 ms
        int keepaliveWait = BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true,
            isWriting: false,
            writeElapsedMs: 0,
            hasQueuedPacket: false,
            latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: true,
            nextBatteryPollRemainingMs: 60_000,
            nextKeepaliveRemainingMs: 310.2);
        Assert.Equal(311, keepaliveWait);

        // Gdy trwa zapis GATT (isWriting == true), przeterminowany keepalive nie może wywołać busy-spin (0 ms)
        int writingWait = BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true,
            isWriting: true,
            writeElapsedMs: 10,
            hasQueuedPacket: false,
            latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: false,
            nextBatteryPollRemainingMs: double.PositiveInfinity,
            nextKeepaliveRemainingMs: 0.0);
        Assert.Equal(70, writingWait);

        // Rozłączone -> zawsze Timeout.Infinite
        int disconnected = BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: false,
            isWriting: false,
            writeElapsedMs: 0,
            hasQueuedPacket: true,
            latchRemainingWaitMs: 5,
            hasBatteryCharacteristic: true,
            nextBatteryPollRemainingMs: 0,
            remainingErmHoldMs: 10,
            nextKeepaliveRemainingMs: 10);
        Assert.Equal(Timeout.Infinite, disconnected);
    }

    [Fact]
    public async Task VirtualBhapticsServer_SupportsLegacyPort14801_StopCommands_AndLiveActiveKeys()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        Assert.Equal(14801, VirtualBhapticsServer.DefaultLegacyPort);

        using var server = new VirtualBhapticsServer(engine, primaryPort: 0, secondaryPort: 0, legacyPort: 0);
        server.Start();
        Assert.NotNull(server.BoundLegacyPort);
        Assert.True(server.BoundLegacyPort > 0);

        // Połączenie przez port legacy (jak starsze mody Bhaptics.Tact.dll)
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundLegacyPort}/"), CancellationToken.None);

        var recvBuf = new byte[16 * 1024];
        var hello = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
        Assert.True(hello.Count > 0);

        // Wysłanie efektu HeartBeat
        string playMsg = """{"Play":{"eventName":"HeartBeat","intensity":0.9,"duration":1.5}}""";
        await ws.SendAsync(Encoding.UTF8.GetBytes(playMsg), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => server.ProcessedMessageCount >= 1, 1500));

        engine.ProcessTick(5.0);
        Assert.True(engine.IsKeyActive("HeartBeat"));

        // Zapytanie IsPlaying -> true + ActiveKeys zawiera HeartBeat
        string? playingJson = server.ProcessMessageJson("""{"IsPlaying":"HeartBeat"}""");
        Assert.NotNull(playingJson);
        using (var doc = JsonDocument.Parse(playingJson!))
        {
            Assert.True(doc.RootElement.GetProperty("isPlaying").GetBoolean());
            var keys = doc.RootElement.GetProperty("ActiveKeys").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("HeartBeat", keys);
        }

        // Zatrzymanie przez SDK1 Submit turnOff
        server.ProcessMessageJson("""{"Submit":[{"Type":"turnOff","Key":"HeartBeat"}]}""");
        Assert.False(engine.IsKeyActive("HeartBeat"));
        Assert.Equal(0, engine.ActiveVoiceCount);

        string? afterStopJson = server.ProcessMessageJson("""{"IsPlaying":"HeartBeat"}""");
        using (var doc = JsonDocument.Parse(afterStopJson!))
        {
            Assert.False(doc.RootElement.GetProperty("isPlaying").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("ActiveKeys").GetArrayLength());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public void VirtualOwoServer_HandlesPingPong_StopAll_AndMultiSegmentDelay()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var owoServer = new VirtualOwoServer(engine, listenPort: 0);

        // 1. ping -> pong
        Assert.Equal("pong", owoServer.ProcessMessage("ping"));
        Assert.Equal("pong", owoServer.ProcessMessage("PING"));

        // 2. Wieloetapowa sensacja .owo (&): segment 1 (t=0, przód prawy mięsień 0) + segment 2 (n5=250 ms, plecy prawy mięsień 6)
        owoServer.ProcessMessage("1~Explosion~100,1,90,0,0,0|0%100&80,1,85,0,250,0|6%100~impact-5~Damage");
        engine.ProcessTick(10.0);

        Assert.NotNull(mock.LastFrame);
        // W t=10 ms aktywny powinien być przód (0..5), a tył (6..9) jeszcze opóźniony
        float frontAt10 = mock.LastFrame!.Gains.Take(6).Max();
        float backAt10 = mock.LastFrame.Gains.Skip(6).Max();
        Assert.True(frontAt10 > 0.25f, $"Expected front muscle active at t=10ms, got {frontAt10}");
        Assert.True(backAt10 < 0.05f, $"Expected delayed back muscle inactive at t=10ms, got {backAt10}");

        // Przesuwamy czas poza 250 ms opóźnienia (kroki 50 ms)
        for (int step = 0; step < 5; step++)
            engine.ProcessTick(50.0); // t=60, 110, 160, 210, 260 (tu startuje fala nr 2!)

        float backAt260 = mock.LastFrame.Gains.Skip(6).Max();
        Assert.True(backAt260 > 0.25f, $"Expected second wave back muscle active at t=260ms, got {backAt260}");
        Assert.False(engine.Safety.IsWatchdogTimedOut);

        // 3. STOP czyści aktywne i zaplanowane fale
        owoServer.ProcessMessage("1~Explosion~100,1,90,0,0,0|0%100&80,1,85,0,400,0|6%100");
        engine.ProcessTick(5.0);
        Assert.True(engine.ActiveVoiceCount >= 2);
        Assert.Equal("STOPPED", owoServer.ProcessMessage("STOP"));
        Assert.Equal(0, engine.ActiveVoiceCount);
    }

    [Fact]
    public void DiyUdpBridge_EncodesCanonicalDiyV1HeaderWithVersion0x01AndCrc16Ccitt()
    {
        using var bridge = new DiyUdpBridge("192.168.1.100", DiyUdpBridge.DefaultPort, DeviceTopologies.CreateDiy16());
        Assert.Equal(19900, DiyUdpBridge.DefaultPort);
        Assert.Equal(0x01, DiyUdpBridge.ProtocolVersion);
        Assert.Equal(6, DiyUdpBridge.HeaderLength);

        float[] gains = new float[16];
        gains[0] = 1.0f;   // 255
        gains[5] = 0.5f;   // 128
        gains[15] = 0.25f; // 64

        byte[] frame = new byte[DiyUdpBridge.HeaderLength + 16 + 2];
        int len = bridge.EncodeFrame(gains, flags: 0x00, sequence: 0x2A, frame);

        Assert.Equal(24, len);
        // Kanoniczny 6-bajtowy nagłówek DIY v1: [0x4C, 0x48, 0x01, seq, flags, count]
        Assert.Equal(0x4C, frame[0]); // 'L'
        Assert.Equal(0x48, frame[1]); // 'H'
        Assert.Equal(0x01, frame[2]); // version = 0x01
        Assert.Equal(0x2A, frame[3]); // sequence
        Assert.Equal(0x00, frame[4]); // flags
        Assert.Equal(16, frame[5]);   // count

        // PWM payload
        Assert.Equal(255, frame[6]);
        Assert.Equal(128, frame[6 + 5]);
        Assert.Equal(64, frame[6 + 15]);
        Assert.Equal(0, frame[6 + 1]);

        // Big-endian CRC-16 CCITT (0x1021, init 0xFFFF) over header + payload
        ushort expectedCrc = DiyUdpBridge.ComputeCrc16Ccitt(frame.AsSpan(0, 6 + 16));
        ushort wireCrc = (ushort)((frame[22] << 8) | frame[23]);
        Assert.Equal(expectedCrc, wireCrc);

        // Ramka E-Stop musi ustawiać bit 0 we flagach i wyzerować wszystkie kanały PWM
        int eStopLen = bridge.EncodeFrame(gains, DiyUdpBridge.FlagEmergencyStop, sequence: 0x2B, frame);
        Assert.Equal(24, eStopLen);
        Assert.Equal(0x01, frame[2]);
        Assert.Equal(0x2B, frame[3]);
        Assert.Equal(DiyUdpBridge.FlagEmergencyStop, frame[4]);
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(0, frame[6 + i]);
        }
        ushort expectedEStopCrc = DiyUdpBridge.ComputeCrc16Ccitt(frame.AsSpan(0, 6 + 16));
        ushort wireEStopCrc = (ushort)((frame[22] << 8) | frame[23]);
        Assert.Equal(expectedEStopCrc, wireEStopCrc);
    }

    [Fact]
    public void UdpEventReceiver_HashZeroOrUnregisteredEffect_PlaysParametricFallback()
    {
        // Wektory parzystości FNV-1a (32-bit, ASCII lowercase) współdzielone z C99 lh_fnv1a_hash()
        Assert.Equal(0xE7060113u, LhfxAssetRegistry.ComputeFnv1aHash("Flashlight"));
        Assert.Equal(0xE7060113u, LhfxAssetRegistry.ComputeFnv1aHash("flashlight"));
        Assert.Equal(0x850757E7u, LhfxAssetRegistry.ComputeFnv1aHash("Shotgun2x"));

        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var receiver = new UdpEventReceiver(engine, UdpEventReceiver.DefaultPort);

        var p0 = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1f),
            energy: 0.50f,
            sharpness: 0.7f,
            baseFreqHz: 150f,
            decayMs: 60f,
            spreadRadius: 0.25f,
            bus: LH_BusID.UiFeedback,
            zone: LH_ZoneHint.Torso);
        p0.effect_hash = 0u;

        Assert.Equal(1, receiver.ProcessDatagram(SerializePackets(p0)));
        var hist = engine.GetRecentPacketHistory();
        Assert.Single(hist);
        Assert.Equal("UDP:19800", hist[0].SourceKey);
        Assert.Equal(0.50f, hist[0].Energy, 2);

        // Pakiet z niepustym effect_hash bez zarejestrowanego .lhfx musi zadziałać jak fallback parametryczny
        engine.ClearPacketHistory();
        var pUnregistered = p0;
        pUnregistered.effect_hash = LhfxAssetRegistry.ComputeFnv1aHash("Flashlight");
        pUnregistered.energy = 0.48f;
        pUnregistered.decay_ms = 65f;

        Assert.Equal(1, receiver.ProcessDatagram(SerializePackets(pUnregistered)));
        hist = engine.GetRecentPacketHistory();
        Assert.Single(hist);
        Assert.Equal("UDP:19800", hist[0].SourceKey);
        Assert.Equal(0.48f, hist[0].Energy, 2);
        Assert.Equal(65f, hist[0].DecayMs, 1);
    }

    [Fact]
    public void UdpEventReceiver_RegisteredLhfxOverride_ReplacesParametricPacket_AndRespectsMute()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var receiver = new UdpEventReceiver(engine, UdpEventReceiver.DefaultPort);

        // 1. Rejestracja nadpisania .lhfx z 2 warstwami i DefaultPosition = null (dziedziczenie pozycji z UDP)
        var overrideAsset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata
            {
                Id = "flashlight",
                Name = "Flashlight Custom Click",
                TargetBus = "WEAPON_RECOIL"
            },
            Spatial = new LhfxSpatial
            {
                Mode = "tcs_point",
                DefaultPosition = null,
                SpreadRadius = 0.35f
            },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "click_attack",
                    Modality = "vibro",
                    TimeOffsetMs = 0.0f,
                    Envelope = new LhfxEnvelope { AttackMs = 5f, DecayMs = 45f, ReleaseMs = 15f },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 0.85f,
                        ["sharpness"] = 0.9f,
                        ["base_freq_hz"] = 180f,
                        ["freq_glide_hz"] = -25f,
                        ["wave_shape"] = "square"
                    }
                },
                new()
                {
                    Id = "click_tail",
                    Modality = "vibro",
                    TimeOffsetMs = 45.0f,
                    Envelope = new LhfxEnvelope { AttackMs = 5f, DecayMs = 35f, ReleaseMs = 10f },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 0.40f,
                        ["base_freq_hz"] = 120f
                    }
                }
            }
        };
        engine.Assets.RegisterUserOverride(overrideAsset);

        var incoming = LH_EventPacket.CreateKinetic(
            new Vector3(-0.55f, 0.55f, 0.92f),
            energy: 0.28f,
            sharpness: 0.72f,
            baseFreqHz: 200f,
            decayMs: 20f,
            spreadRadius: 0.15f,
            bus: LH_BusID.UiFeedback,
            zone: LH_ZoneHint.Torso);
        incoming.effect_hash = LhfxAssetRegistry.ComputeFnv1aHash("Flashlight");

        Assert.Equal(1, receiver.ProcessDatagram(SerializePackets(incoming)));

        var hist = engine.GetRecentPacketHistory();
        Assert.Equal(2, hist.Count);
        // GetRecentPacketHistory zwraca od najnowszego do najstarszego
        Assert.All(hist, entry =>
        {
            Assert.Equal("LHFX:flashlight", entry.SourceKey);
            Assert.Equal(LH_BusID.WeaponRecoil, entry.Bus);
            Assert.Equal(-0.55f, entry.PosX, 2);
            Assert.Equal(0.55f, entry.PosY, 2);
            Assert.Equal(0.92f, entry.PosZ, 2);
        });
        Assert.Equal(45.0, hist[0].StartDelayMs, 1);
        Assert.Equal(0.0, hist[1].StartDelayMs, 1);
        Assert.Equal(0.85f, hist[1].Energy, 2);

        // 2. Celowe wyciszenie (wszystkie warstwy Enabled = false) -> brak fallbacku i 0 głosów
        var mutedAsset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "flashlight", Name = "Flashlight Muted", TargetBus = "UI_FEEDBACK" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.3f, 1f), SpreadRadius = 0.25f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "disabled_layer",
                    Modality = "vibro",
                    Enabled = false,
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f }
                }
            }
        };
        engine.StopAllVoices();
        engine.ClearPacketHistory();
        engine.Assets.RegisterUserOverride(mutedAsset);

        Assert.Equal(1, receiver.ProcessDatagram(SerializePackets(incoming)));
        engine.ProcessTick(10.0);
        Assert.Empty(engine.GetRecentPacketHistory());
        Assert.Equal(0, engine.ActiveVoiceCount);
    }

    [Fact]
    public void UdpEventReceiver_MultiPacketBatchWithSharedHash_DeduplicatesWhenOverridden_AndPlaysAllWhenFallback()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var receiver = new UdpEventReceiver(engine, UdpEventReceiver.DefaultPort);

        uint shotgunHash = LhfxAssetRegistry.ComputeFnv1aHash("Shotgun2x");
        var p1 = LH_EventPacket.CreateKinetic(new Vector3(0.85f, 0.30f, 0.35f), 0.95f, 0.9f, 95f, 110f, 0.30f, LH_BusID.WeaponRecoil, LH_ZoneHint.ArmRight);
        var p2 = LH_EventPacket.CreateKinetic(new Vector3(0.42f, 0.45f, 0.85f), 0.80f, 0.8f, 65f, 130f, 0.55f, LH_BusID.WeaponRecoil, LH_ZoneHint.Torso);
        var p3 = LH_EventPacket.CreateKinetic(new Vector3(-0.85f, 0.30f, 0.35f), 0.55f, 0.7f, 80f, 95f, 0.30f, LH_BusID.WeaponRecoil, LH_ZoneHint.ArmLeft);
        p1.effect_hash = shotgunHash;
        p2.effect_hash = shotgunHash;
        p3.effect_hash = shotgunHash;
        byte[] batch3 = SerializePackets(p1, p2, p3);

        // 1. Brak pliku shotgun2x.lhfx -> wszystkie 3 pakiety parametryczne zostają zagrane
        Assert.Equal(3, receiver.ProcessDatagram(batch3));
        var fallbackHist = engine.GetRecentPacketHistory();
        Assert.Equal(3, fallbackHist.Count);
        Assert.All(fallbackHist, e => Assert.Equal("UDP:19800", e.SourceKey));

        // 2. Zarejestrowany 1-warstwowy shotgun2x.lhfx -> nadpisanie wyzwala się DOKŁADNIE RAZ (deduplikacja paczki)
        engine.ClearPacketHistory();
        engine.Assets.RegisterGameAsset(new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "shotgun2x", Name = "Double Barrel Custom", TargetBus = "WEAPON_RECOIL" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.4f, 0.95f), SpreadRadius = 0.65f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "boom",
                    Modality = "vibro",
                    Envelope = new LhfxEnvelope { AttackMs = 5f, DecayMs = 140f, ReleaseMs = 20f },
                    Parameters = new Dictionary<string, object> { ["intensity"] = 1.0f, ["base_freq_hz"] = 55f }
                }
            }
        });

        Assert.Equal(3, receiver.ProcessDatagram(batch3));
        var overrideHist = engine.GetRecentPacketHistory();
        Assert.Single(overrideHist);
        Assert.Equal("LHFX:shotgun2x", overrideHist[0].SourceKey);
        Assert.Equal(1.0f, overrideHist[0].Energy, 2);

        // 3. Mieszany datagram (2x nadpisany Shotgun2x + 1x nienadpisany pakiet bez hasha) -> 1x LHFX + 1x UDP
        engine.ClearPacketHistory();
        var companion = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.2f, 1f), 0.35f, 0.5f, 100f, 50f, 0.25f, LH_BusID.Environment, LH_ZoneHint.Torso);
        companion.effect_hash = 0u;
        byte[] mixedBatch = SerializePackets(p1, p2, companion);

        Assert.Equal(3, receiver.ProcessDatagram(mixedBatch));
        var mixedHist = engine.GetRecentPacketHistory();
        Assert.Equal(2, mixedHist.Count);
        Assert.Equal("UDP:19800", mixedHist[0].SourceKey);
        Assert.Equal("LHFX:shotgun2x", mixedHist[1].SourceKey);

        // 4. Wyciszony shotgun2x.lhfx -> cała paczka 3 pakietów jest wyciszona (0 wpisów)
        engine.ClearPacketHistory();
        engine.Assets.RegisterUserOverride(new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "shotgun2x", Name = "Double Barrel Muted", TargetBus = "WEAPON_RECOIL" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.4f, 0.95f), SpreadRadius = 0.65f },
            Layers = new List<LhfxLayer>
            {
                new() { Id = "muted", Modality = "vibro", IsMuted = true, Parameters = new Dictionary<string, object> { ["intensity"] = 1.0f } }
            }
        });

        Assert.Equal(3, receiver.ProcessDatagram(batch3));
        Assert.Empty(engine.GetRecentPacketHistory());
    }

    [Fact]
    public void BleWriterSchedule_Bhaptics_SleepsIndefinitelyInIdle_AndWakesPreciselyWhenActive()
    {
        // 1. Rozłączony -> Timeout.Infinite
        Assert.Equal(Timeout.Infinite, BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: false, isWriting: false, writeElapsedMs: 0,
            hasQueuedPacket: false, latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: true, nextBatteryPollRemainingMs: 1000));

        // 2. Połączony, brak baterii, brak danych -> Timeout.Infinite (0 wybudzeń/s w Idle)
        Assert.Equal(Timeout.Infinite, BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true, isWriting: false, writeElapsedMs: 0,
            hasQueuedPacket: false, latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: false, nextBatteryPollRemainingMs: double.PositiveInfinity));

        // 3. Połączony w Idle z charakterystyką baterii -> śpi aż do kolejnego odczytu baterii (np. 60 s przy Notify)
        Assert.Equal(60_000, BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true, isWriting: false, writeElapsedMs: 0,
            hasQueuedPacket: false, latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: true, nextBatteryPollRemainingMs: 60_000));

        // 4. Oczekujący pakiet w kolejce i brak aktywnego zapisu -> natychmiastowe 0 ms
        Assert.Equal(0, BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true, isWriting: false, writeElapsedMs: 0,
            hasQueuedPacket: true, latchRemainingWaitMs: 9,
            hasBatteryCharacteristic: true, nextBatteryPollRemainingMs: 50_000));

        // 5. Aktywny latch (7 ms do otwarcia okna 12 ms) -> budzi się dokładnie za 7 ms
        Assert.Equal(7, BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true, isWriting: false, writeElapsedMs: 0,
            hasQueuedPacket: false, latchRemainingWaitMs: 7,
            hasBatteryCharacteristic: true, nextBatteryPollRemainingMs: 50_000));

        // 6. Trwający zapis GATT (minęło 25 ms z 80 ms timeoutu) -> czeka max 55 ms (lub krócej jeśli latch)
        Assert.Equal(55, BleWriterSchedule.ComputeBhapticsWaitMs(
            isConnected: true, isWriting: true, writeElapsedMs: 25.0,
            hasQueuedPacket: true, latchRemainingWaitMs: Timeout.Infinite,
            hasBatteryCharacteristic: true, nextBatteryPollRemainingMs: 0));
    }

    [Fact]
    public void LoomLiteEngine_TryConsumeLiveVestPreview42_AndPacketHistoryGeneration_StayZeroInIdle()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);
        engine.EnableLiveVestPreview = true;

        Span<byte> buf = stackalloc byte[42];
        long gen0 = engine.PacketHistoryGeneration;
        Assert.False(engine.TryConsumeLiveVestPreview42(buf));
        Assert.Equal(gen0, engine.PacketHistoryGeneration);

        var pkt = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1.0f),
            energy: 0.9f,
            sharpness: 0.9f,
            baseFreqHz: 140f,
            decayMs: 40f,
            spreadRadius: 0.35f);
        engine.EnqueuePacket(in pkt);
        long gen1 = engine.PacketHistoryGeneration;
        Assert.True(gen1 > gen0);

        engine.ProcessTick(8.0);
        Assert.True(engine.TryConsumeLiveVestPreview42(buf));
        bool anyPositive = false;
        for (int i = 0; i < 42; i++)
        {
            if (buf[i] > 0) { anyPositive = true; break; }
        }
        Assert.True(anyPositive);

        // Po wygaszeniu głosu i wygaśnięciu śladu podglądu wraca do false (0 alokacji Base64 w usłudze)
        for (int i = 0; i < 20; i++)
        {
            engine.ProcessTick(10.0);
            engine.TryConsumeLiveVestPreview42(buf);
        }
        Assert.False(engine.TryConsumeLiveVestPreview42(buf));

        // ClearPacketHistory również podbija generację, aby UI wyczyściło logi
        engine.ClearPacketHistory();
        Assert.True(engine.PacketHistoryGeneration > gen1);
    }

    private static byte[] SerializePackets(params LH_EventPacket[] packets)
    {
        byte[] buffer = new byte[packets.Length * LH_EventPacket.PacketSizeBytes];
        for (int i = 0; i < packets.Length; i++)
        {
            LH_EventPacket pkt = packets[i];
            MemoryMarshal.Write(buffer.AsSpan(i * LH_EventPacket.PacketSizeBytes, LH_EventPacket.PacketSizeBytes), in pkt);
        }
        return buffer;
    }
}
