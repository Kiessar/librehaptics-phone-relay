using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class TrueGearTests
{
    [Fact]
    public void TrueGearTopology_Has40VibroMotors_And2ArmEmsChannels()
    {
        var topology = DeviceTopologies.CreateTrueGearVest();
        Assert.Equal(42, topology.Count);

        // 0..19 przód Vibro, 20..39 tył Vibro
        Assert.Equal(20, topology.Take(20).Count(a => a.IsFront && !a.IsEms));
        Assert.Equal(20, topology.Skip(20).Take(20).Count(a => !a.IsFront && !a.IsEms));

        // 40..41 dwa kanały EMS na ramionach (dokumentacja TrueGear.md §1 i §4.2: 0 = Lewa, 100 = Prawa)
        Assert.True(topology[40].IsEms && topology[40].Zone == LH_ZoneHint.ArmLeft && topology[40].PositionTcs.X < -1.0f);
        Assert.True(topology[41].IsEms && topology[41].Zone == LH_ZoneHint.ArmRight && topology[41].PositionTcs.X > 1.0f);

        // Mapowanie kanoniczne 0..19 oraz 100..119
        Assert.Equal(0, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(0));
        Assert.Equal(19, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(19));
        Assert.Equal(100, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(20));
        Assert.Equal(119, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(39));
        Assert.Equal(20, TrueGearProtocol.CanonicalMotorIndexToTopologyIndex(100));
        Assert.Equal(39, TrueGearProtocol.CanonicalMotorIndexToTopologyIndex(119));
    }

    [Fact]
    public void TrueGearProtocol_ParsesOfficialSpecV21_LeftHandPickupItem_AndMindDeathWave()
    {
        // Dokładny Base64 z dokumentacja TrueGear.md §6.2 (linia 220)
        const string officialBase64 =
            "eyJuYW1lIjoiTGVmdEhhbmRQaWNrdXBJdGVtIiwidXVpZCI6IkxlZnRIYW5kUGlja3VwSXRlbSIsImtlZXAiOiJGYWxzZSIsInByaW9yaXR5IjowLCJ0cmFja3MiOlt7InN0YXJ0X3RpbWUiOjAsImVuZF90aW1lIjoxMDAsInN0b3BfbmFtZSI6IiIsInN0YXJ0X2ludGVuc2l0eSI6MzAsImVuZF9pbnRlbnNpdHkiOjUsImludGVuc2l0eV9tb2RlIjoiQ29uc3QiLCJhY3Rpb25fdHlwZSI6IlNoYWtlIiwib25jZSI6IkZhbHNlIiwiaW50ZXJ2YWwiOjAsImluZGV4IjpbMCw0XX0seyJzdGFydF90aW1lIjowLCJlbmRfdGltZSI6MjAwLCJzdG9wX25hbWUiOiIiLCJzdGFydF9pbnRlbnNpdHkiOjEwLCJlbmRfaW50ZW5zaXR5Ijo1LCJpbnRlbnNpdHlfbW9kZSI6IkNvbnN0IiwiYWN0aW9uX3R5cGUiOiJFbGVjdHJpY2FsIiwib25jZSI6IkZhbHNlIiwiaW50ZXJ2YWwiOjEwLCJpbmRleCI6WzAsMTAwXX1dfQ==";

        var effect = TrueGearProtocol.DecodeEffectBody(officialBase64);
        Assert.NotNull(effect);
        Assert.Equal("LeftHandPickupItem", effect!.Name);
        Assert.False(effect.Keep);
        Assert.Equal(2, effect.EffectiveTracks.Count);

        var shake = effect.EffectiveTracks[0];
        Assert.Equal(TrueGearActionType.Shake, shake.ActionType);
        Assert.Equal(TrueGearIntensityMode.Const, shake.IntensityMode);
        Assert.Equal(new[] { 0, 4 }, shake.Index);

        var ems = effect.EffectiveTracks[1];
        Assert.Equal(TrueGearActionType.Electrical, ems.ActionType);
        Assert.False(ems.Once);
        Assert.Equal(10, ems.Interval);
        Assert.Equal(new[] { 0, 100 }, ems.Index);

        // Konwersja na pakiety LH: 1 pakiet Shake + 2 pakiety EMS (ArmLeft + ArmRight)
        var packets = VirtualTrueGearServer.ConvertEffectObjectToPackets(effect);
        Assert.Equal(3, packets.Count);
        Assert.Contains(packets, p => p.Packet.zone_hint == LH_ZoneHint.ArmLeft && p.Packet.entry_pos_x < -1.0f && p.Ems is { Enabled: true });
        Assert.Contains(packets, p => p.Packet.zone_hint == LH_ZoneHint.ArmRight && p.Packet.entry_pos_x > 1.0f && p.Ems is { Enabled: true });

        // Test jednorazowego impulsu EMS z end_time == 0 i once == "True" (MindDeathWave z §6.3)
        const string mindDeathWaveJson = """
        {
          "name": "MindDeathWave",
          "uuid": "MindDeathWave",
          "keep": "False",
          "tracks": [
            {
              "start_time": 0, "end_time": 0, "stop_name": "",
              "start_intensity": 30, "end_intensity": 20,
              "intensity_mode": "Const", "action_type": "Electrical",
              "once": "True", "interval": 1,
              "index": [0, 100]
            }
          ]
        }
        """;
        var mindWave = TrueGearProtocol.DecodeEffectBody(mindDeathWaveJson);
        Assert.NotNull(mindWave);
        Assert.True(mindWave!.EffectiveTracks[0].Once);
        var mindPackets = VirtualTrueGearServer.ConvertEffectObjectToPackets(mindWave);
        Assert.Equal(2, mindPackets.Count);
        Assert.All(mindPackets, p => Assert.Equal(40.0f, p.Packet.decay_ms));
    }

    [Fact]
    public void TrueGearWebSocketBridge_LoopbackGuard_BlocksSamePortLoopback()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new TrueGearWebSocketBridge("ws://127.0.0.1:18233/v1/tact/", guardedLocalVirtualTrueGearPort: 18233));

        Assert.Throws<InvalidOperationException>(() =>
            new TrueGearWebSocketBridge("ws://localhost:18233/v1/tact/", guardedLocalVirtualTrueGearPort: 18233));

        using var remote = new TrueGearWebSocketBridge("ws://192.168.1.60:18233/v1/tact/", guardedLocalVirtualTrueGearPort: 18233);
        Assert.Equal("192.168.1.60", remote.TargetUri.Host);

        using var localPlayer = new TrueGearWebSocketBridge("ws://127.0.0.1:18233/v1/tact/", guardedLocalVirtualTrueGearPort: null);
        Assert.Equal(18233, localPlayer.TargetUri.Port);
    }

    [Fact]
    public void TrueGearWebSocketBridge_EncodesHybridShakeAndArmElectrical_AndZeroFrame()
    {
        float[] gains = new float[42];
        gains[3] = 0.90f;   // Przód prawy górny (kanoniczny 3)
        gains[20] = 0.50f;  // Tył lewy górny (kanoniczny 100)
        gains[40] = 0.80f;  // Opaska EMS Lewa (kanoniczny 0)
        gains[41] = 0.0f;   // Opaska EMS Prawa nieaktywna

        var emsEnabled = new EmsFrameParameters(MaxCurrentMa: 64f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true);
        string? wireJson = TrueGearWebSocketBridge.BuildFrameJson(gains, emsEnabled);

        Assert.NotNull(wireJson);
        using (var wireDoc = JsonDocument.Parse(wireJson!))
        {
            Assert.Equal("play_no_registered", wireDoc.RootElement.GetProperty("Method").GetString());
            string bodyBase64 = wireDoc.RootElement.GetProperty("Body").GetString()!;
            var decoded = TrueGearProtocol.DecodeEffectBody(bodyBase64);

            Assert.NotNull(decoded);
            Assert.Contains(decoded!.EffectiveTracks, t =>
                t.ActionType == TrueGearActionType.Shake && t.Index.Contains(3));
            Assert.Contains(decoded.EffectiveTracks, t =>
                t.ActionType == TrueGearActionType.Shake && t.Index.Contains(100));
            Assert.Contains(decoded.EffectiveTracks, t =>
                t.ActionType == TrueGearActionType.Electrical && t.Index.Contains(0) && !t.Index.Contains(100));
        }

        // Gdy SafetyGuard wyłączy EMS (Anti-Tetanus / Kill-Switch), ścieżka Electrical NIE może się pojawić
        string? vibroOnlyJson = TrueGearWebSocketBridge.BuildFrameJson(gains, EmsFrameParameters.Disabled);
        using (var wireDoc = JsonDocument.Parse(vibroOnlyJson!))
        {
            var decoded = TrueGearProtocol.DecodeEffectBody(wireDoc.RootElement.GetProperty("Body").GetString()!);
            Assert.DoesNotContain(decoded!.EffectiveTracks, t => t.ActionType == TrueGearActionType.Electrical);
        }

        // Ramka zerująca SafetyGuard (0..19, 100..119 oraz EMS [0, 100] z mocą 0)
        string zeroWire = TrueGearProtocol.EncodeZeroFrame();
        using (var zeroDoc = JsonDocument.Parse(zeroWire))
        {
            var decodedZero = TrueGearProtocol.DecodeEffectBody(zeroDoc.RootElement.GetProperty("Body").GetString()!);
            var shakeZero = decodedZero!.EffectiveTracks.Single(t => t.ActionType == TrueGearActionType.Shake);
            var emsZero = decodedZero.EffectiveTracks.Single(t => t.ActionType == TrueGearActionType.Electrical);
            Assert.Equal(40, shakeZero.Index.Count);
            Assert.Equal(0, shakeZero.StartIntensity);
            Assert.Equal(0, shakeZero.EndIntensity);
            Assert.Contains(0, emsZero.Index);
            Assert.Contains(100, emsZero.Index);
            Assert.Equal(0, emsZero.StartIntensity);
        }
    }

    [Fact]
    public async Task VirtualTrueGearServer_ReceivesOfficialPlayNoRegisteredOverWebSocket_AndRoutesToLoomEngine()
    {
        using var engine = new LoomLiteEngine();
        using var mockBridge = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mockBridge.Initialize();
        engine.RegisterBridge(mockBridge);

        using var server = new VirtualTrueGearServer(engine, listenPort: 0);
        server.Start();

        // Dokładny komunikat play_no_registered z dokumentacja TrueGear.md §6.2
        const string officialWireMsg = """
        {
          "Method": "play_no_registered",
          "Body": "eyJuYW1lIjoiTGVmdEhhbmRQaWNrdXBJdGVtIiwidXVpZCI6IkxlZnRIYW5kUGlja3VwSXRlbSIsImtlZXAiOiJGYWxzZSIsInByaW9yaXR5IjowLCJ0cmFja3MiOlt7InN0YXJ0X3RpbWUiOjAsImVuZF90aW1lIjoxMDAsInN0b3BfbmFtZSI6IiIsInN0YXJ0X2ludGVuc2l0eSI6MzAsImVuZF9pbnRlbnNpdHkiOjUsImludGVuc2l0eV9tb2RlIjoiQ29uc3QiLCJhY3Rpb25fdHlwZSI6IlNoYWtlIiwib25jZSI6IkZhbHNlIiwiaW50ZXJ2YWwiOjAsImluZGV4IjpbMCw0XX0seyJzdGFydF90aW1lIjowLCJlbmRfdGltZSI6MjAwLCJzdG9wX25hbWUiOiIiLCJzdGFydF9pbnRlbnNpdHkiOjEwLCJlbmRfaW50ZW5zaXR5Ijo1LCJpbnRlbnNpdHlfbW9kZSI6IkNvbnN0IiwiYWN0aW9uX3R5cGUiOiJFbGVjdHJpY2FsIiwib25jZSI6IkZhbHNlIiwiaW50ZXJ2YWwiOjEwLCJpbmRleCI6WzAsMTAwXX1dfQ=="
        }
        """;

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundPort}/v1/tact/"), CancellationToken.None);
        await ws.SendAsync(Encoding.UTF8.GetBytes(officialWireMsg), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        bool processed = SpinWait.SpinUntil(() => server.ProcessedMessageCount >= 1, 1500);
        Assert.True(processed);

        engine.ProcessTick(8.0);
        Assert.True(engine.ActiveVoiceCount >= 3);
        Assert.NotNull(mockBridge.LastFrame);
        // Przód lewa góra (silniki 0 i 4) oraz obie opaski EMS ramion (40 i 41) powinny być pobudzone
        Assert.True(mockBridge.LastFrame!.Gains[0] > 0.1f);
        Assert.True(mockBridge.LastFrame.Gains[4] > 0.1f);
        Assert.True(mockBridge.LastFrame.Gains[40] > 0.03f);
        Assert.True(mockBridge.LastFrame.Gains[41] > 0.03f);
        Assert.NotNull(mockBridge.LastFrame.Ems);
        Assert.True(mockBridge.LastFrame.Ems!.Value.Enabled);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public void TrueGearBlePacketEncoder_Encodes20ByteShakeFrameAndParses0x81Telemetry()
    {
        // Test Ramki A (0x01): indeksy 0 (G1 R1 Lewy Zewn = 0x8000), 19 (G4 R5 Prawy Zewn = 0x0040),
        // 100 (G2 R1 Lewy Zewn = 0x8000), 106 (G3 R2 Środek-Prawy = 0x4000)
        // Czas trwania 150 ms -> Big Endian [0x00, 0x96] (przykład z dokumentacja TrueGear.md §3.1)
        byte[] pkt = TrueGearBlePacketEncoder.EncodeShakeFrame(
            canonicalMotorIndices: [0, 19, 100, 106],
            startIntensity0To255: 200,
            endIntensity0To255: 100,
            startTimeMs: 0,
            endTimeMs: 150,
            keep: false);

        Assert.Equal(20, pkt.Length);
        Assert.Equal(0x68, pkt[0]);
        Assert.Equal(0x68, pkt[1]);
        Assert.Equal(0x01, pkt[2]);
        Assert.Equal(0x01, pkt[3]); // Shake
        Assert.Equal(0x00, pkt[7]);
        Assert.Equal(0x96, pkt[8]); // 150 ms BE
        Assert.Equal(200, pkt[9]);
        Assert.Equal(100, pkt[10]);

        // G1 (Przód-Lewo): 0x8000
        Assert.Equal(0x80, pkt[11]);
        Assert.Equal(0x00, pkt[12]);
        // G2 (Tył-Lewo): 0x8000
        Assert.Equal(0x80, pkt[13]);
        Assert.Equal(0x00, pkt[14]);
        // G3 (Tył-Prawo): 0x4000
        Assert.Equal(0x40, pkt[15]);
        Assert.Equal(0x00, pkt[16]);
        // G4 (Przód-Prawo): 0x0040
        Assert.Equal(0x00, pkt[17]);
        Assert.Equal(0x40, pkt[18]);
        // Tail
        Assert.Equal(0x16, pkt[19]);

        // Ramka EMS Fade-In (0x12) 1:1 ze specyfikacją TrueShifter V3.2 (main.cpp linie 489-539)
        // basePower=2 (base=200), slider=30 (100+14*30=520), strength=100 -> current = 200*520/1000 = 104
        ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength0To100: 100, slider0To100: 30, basePower: 2);
        Assert.Equal(104, current);

        byte[] emsLeftOnly = TrueGearBlePacketEncoder.EncodeArmEmsFrame(
            current,
            leftArm: true,
            rightArm: false,
            TrueGearBleEmsType.FadeIn,
            startMs: 0,
            endMs: 250,
            interval: 2,
            startPercent: 35);

        Assert.Equal(20, emsLeftOnly.Length);
        Assert.Equal(0x68, emsLeftOnly[0]);
        Assert.Equal(0x68, emsLeftOnly[1]);
        Assert.Equal(0x01, emsLeftOnly[2]);
        Assert.Equal(0x12, emsLeftOnly[3]); // FadeIn
        Assert.Equal(22, emsLeftOnly[4]);   // stała z ems_frame_template
        Assert.Equal(0x00, emsLeftOnly[7]);
        Assert.Equal(0xFA, emsLeftOnly[8]); // 250 ms BE
        Assert.Equal(2, emsLeftOnly[9]);    // interval
        // StartI = 104 * 35 / 100 = 36 (0x0024), EndI = 104 (0x0068)
        Assert.Equal(0x00, emsLeftOnly[11]);
        Assert.Equal(36, emsLeftOnly[12]);
        Assert.Equal(0x00, emsLeftOnly[13]);
        Assert.Equal(104, emsLeftOnly[14]);
        // bmp_a (ARM_L) = 0xF000, bmp_b (ARM_R) = 0x0000
        Assert.Equal(0xF0, emsLeftOnly[15]);
        Assert.Equal(0x00, emsLeftOnly[16]);
        Assert.Equal(0x00, emsLeftOnly[17]);
        Assert.Equal(0x00, emsLeftOnly[18]);
        Assert.Equal(0x16, emsLeftOnly[19]);

        // Test single 40-motor vibration frame (0..248 hardware scaling with ERM deadzone & gamma 0.82)
        float[] gains40 = new float[40];
        gains40[0] = 1.0f;  // G1 0x8000
        gains40[39] = 0.5f; // G3 0x0040 (>= 0.40 * 1.0 activation floor)
        byte[] singleVibro = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(gains40, vestIntensityPct: 50);
        Assert.Equal(20, singleVibro.Length);
        Assert.Equal(124, singleVibro[9]); // 248 * 0.50 = 124
        Assert.Equal(0x80, singleVibro[11]); // G1 high
        Assert.Equal(0x40, singleVibro[16]); // G3 low (0x0040)

        // Test parsera telemetrii 0x81 (przykład z dokumentacja TrueGear.md §5: 0x0E 0xB0 = 3760 mV -> 54%)
        byte[] telPacket = new byte[20];
        telPacket[0] = 0x68;
        telPacket[1] = 0x68;
        telPacket[3] = 0x81;
        telPacket[9] = 0x0E;  // 3760 mV Big Endian
        telPacket[10] = 0xB0;
        telPacket[11] = 0x01; // Lewa opaska EMS aktywna
        telPacket[13] = 0x10; // 4150 mV = 0x1036 -> 100%
        telPacket[14] = 0x36;
        telPacket[15] = 0x00; // Prawa opaska EMS niepodłączona
        telPacket[19] = 0x16;

        Assert.True(TrueGearBlePacketEncoder.TryParseTelemetry(telPacket, out var telemetry));
        Assert.Equal(3760, telemetry.MainVoltageMv);
        Assert.Equal(54, telemetry.MainBatteryPct);
        Assert.True(telemetry.LeftArmEmsConnected);
        Assert.Equal(100, telemetry.LeftArmBatteryPct);
        Assert.False(telemetry.RightArmEmsConnected);
    }

    [Fact]
    public void VirtualTrueGearServer_PlayMethod_ResolvesEffAssetFromDisk_AndFallsBackToSemanticAnalyzer()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lh_tg_eff_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var heartBeat = new TrueGearEffectObject
            {
                Name = "HeartBeat",
                Tracks = new List<TrueGearTrackObject>
                {
                    new()
                    {
                        ActionType = TrueGearActionType.Shake,
                        IntensityMode = TrueGearIntensityMode.Const,
                        StartTime = 0,
                        EndTime = 150,
                        StartIntensity = 80,
                        EndIntensity = 80,
                        Index = new List<int> { 5, 9 }
                    }
                }
            };
            File.WriteAllText(Path.Combine(tempDir, "HeartBeat.eff_asset"), JsonSerializer.Serialize(heartBeat));

            using var engine = new LoomLiteEngine();
            using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
            mock.Initialize();
            engine.RegisterBridge(mock);

            using var server = new VirtualTrueGearServer(engine, listenPort: 0);
            int loaded = server.LoadEffAssetsFromDirectory(tempDir);
            Assert.Equal(1, loaded);

            server.ProcessMessageJson("""{"Method":"play","EventName":"HeartBeat"}""");
            engine.ProcessTick(8.0);
            Assert.NotNull(mock.LastFrame);
            Assert.True(mock.LastFrame!.Gains.Take(20).Max() > 0.3f);

            server.ProcessMessageJson("""{"Method":"play","EventName":"Zombie_Bite_Head"}""");
            engine.ProcessTick(4.0);
            Assert.True(engine.ActiveVoiceCount >= 2);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task VirtualTrueGearServer_HandlesSeekByUuid_PlayEffectByUuid_ScheduledStartTime_AndStop()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var server = new VirtualTrueGearServer(engine, listenPort: 0);
        var stagedEffect = new TrueGearEffectObject
        {
            Name = "StagedBlast",
            Uuid = "uuid-staged-blast",
            Tracks = new List<TrueGearTrackObject>
            {
                new()
                {
                    ActionType = TrueGearActionType.Shake,
                    IntensityMode = TrueGearIntensityMode.Const,
                    StartTime = 0,
                    EndTime = 60,
                    StartIntensity = 90,
                    EndIntensity = 90,
                    Index = new List<int> { 5, 6 } // Przód środek
                },
                new()
                {
                    ActionType = TrueGearActionType.Shake,
                    IntensityMode = TrueGearIntensityMode.Const,
                    StartTime = 140,
                    EndTime = 220,
                    StartIntensity = 95,
                    EndIntensity = 95,
                    Index = new List<int> { 105, 106 } // Tył środek — opóźniony o 140 ms
                }
            }
        };
        server.RegisterEffAsset("StagedBlast", stagedEffect);
        server.Start();

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundPort}/v1/tact/"), CancellationToken.None);

        // 1. seek_by_uuid dla zarejestrowanego UUID -> zwraca zakodowany Base64 EffectObject
        string seekMsg = """{"Method":"seek_by_uuid","Uuid":"uuid-staged-blast"}""";
        await ws.SendAsync(Encoding.UTF8.GetBytes(seekMsg), WebSocketMessageType.Text, true, CancellationToken.None);

        var recvBuf = new byte[16 * 1024];
        var res = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
        string seekResp = Encoding.UTF8.GetString(recvBuf, 0, res.Count);
        using (var doc = JsonDocument.Parse(seekResp))
        {
            Assert.Equal("seek_by_uuid", doc.RootElement.GetProperty("Method").GetString());
            string b64 = doc.RootElement.GetProperty("Result").GetString()!;
            var decoded = TrueGearProtocol.DecodeEffectBody(b64);
            Assert.NotNull(decoded);
            Assert.Equal("uuid-staged-blast", decoded!.Uuid);
            Assert.Equal(2, decoded.EffectiveTracks.Count);
        }

        // 2. seek_by_uuid dla niezarejestrowanego UUID -> syntetyczny fallback (mod nie dostaje nulla dla PlayAngle)
        string? fallbackResp = server.ProcessMessageJson("""{"Method":"seek_by_uuid","Uuid":"Unknown_Shotgun_Hit"}""");
        Assert.NotNull(fallbackResp);
        using (var doc = JsonDocument.Parse(fallbackResp!))
        {
            var decodedFallback = TrueGearProtocol.DecodeEffectBody(doc.RootElement.GetProperty("Result").GetString()!);
            Assert.NotNull(decodedFallback);
            Assert.Equal("Unknown_Shotgun_Hit", decodedFallback!.Uuid);
            Assert.NotEmpty(decodedFallback.EffectiveTracks);
        }

        // 3. play_effect_by_uuid -> pierwszy track startuje w t=0 (przód), drugi dopiero po 140 ms (tył)
        server.ProcessMessageJson("""{"Method":"play_effect_by_uuid","Uuid":"uuid-staged-blast"}""");
        engine.ProcessTick(10.0);
        Assert.NotNull(mock.LastFrame);
        float frontAt10 = mock.LastFrame!.Gains.Take(20).Max();
        float backAt10 = mock.LastFrame.Gains.Skip(20).Take(20).Max();
        Assert.True(frontAt10 > 0.3f, $"Expected front active at t=10ms, got {frontAt10}");
        Assert.True(backAt10 < 0.05f, $"Expected back still delayed at t=10ms, got {backAt10}");

        // Przesuwamy zegar w krokach po 40 ms (40+40+40+25 = +145 ms ➔ t = 155 ms, po 140 ms opóźnienia)
        engine.ProcessTick(40.0); // t=50
        engine.ProcessTick(40.0); // t=90 (track 1 wygasł, track 2 nadal czeka)
        engine.ProcessTick(40.0); // t=130 (track 2 nadal czeka)
        engine.ProcessTick(25.0); // t=155 (track 2 właśnie aktywny na plecach!)

        float backAt155 = mock.LastFrame.Gains.Skip(20).Take(20).Max();
        Assert.True(backAt155 > 0.3f, $"Expected delayed back track active at t=155ms, got {backAt155}");
        Assert.False(engine.Safety.IsWatchdogTimedOut);

        // 4. stop anuluje oczekujący/aktywny efekt
        server.ProcessMessageJson("""{"Method":"play_effect_by_uuid","Uuid":"uuid-staged-blast"}""");
        engine.ProcessTick(5.0);
        Assert.True(engine.ActiveVoiceCount >= 2);
        server.ProcessMessageJson("""{"Method":"stop","Uuid":"uuid-staged-blast"}""");
        Assert.Equal(0, engine.ActiveVoiceCount);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public void BleWriterSchedule_TrueGear_SleepsIndefinitelyInIdle_AndHonors35msFlowControlAnd80msRefresh()
    {
        // 1. Rozłączony -> Timeout.Infinite
        Assert.Equal(Timeout.Infinite, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: false, hasPendingDataOrEms: true, hasActiveLastSentMotors: true, elapsedSinceSendMs: 0));

        // 2. Pełny Idle (brak oczekujących danych i wygaszone silniki) -> Timeout.Infinite (0 wybudzeń/s)
        Assert.Equal(Timeout.Infinite, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: false, elapsedSinceSendMs: 500));

        // 3. Nowe dane w oknie 35 ms Flow Control (minęło 12 ms) -> czeka dokładnie 23 ms
        Assert.Equal(23, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: true, hasActiveLastSentMotors: false, elapsedSinceSendMs: 12.0));

        // 4. Nowe dane po upływie >= 35 ms -> 0 ms (gotowe do natychmiastowej wysyłki)
        Assert.Equal(0, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: true, hasActiveLastSentMotors: true, elapsedSinceSendMs: 36.0));

        // 5. Brak nowych danych, ale silniki nadal aktywne -> budzi się po 80 ms pod refresh / zero-braking (minęło 35 ms -> 45 ms)
        Assert.Equal(45, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 35.0));

        // 6. Aktywne silniki i minęło >= 80 ms -> 0 ms (natychmiastowy refresh lub ramka zerująca)
        Assert.Equal(0, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 80.5));

        // 7. Odroczone wyciszenie po krótkim strzale (brak nowych danych, pozostały ERM Spin-Up Hold = 55 ms, od ramki minęło 10 ms):
        // Zamiast spać 70 ms do pełnego odświeżenia (80 ms), wątek budzi się po 55 ms dokładnie na zakończenie ERM Hold
        Assert.Equal(55, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 10.0, remainingErmHoldMs: 55.0));

        // 8. Odroczone wyciszenie, gdy remainingErmHoldMs = 15 ms, a okno 35 ms Flow Control ma jeszcze 20 ms -> wygrywa max(20, 15) = 20 ms
        Assert.Equal(20, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 15.0, remainingErmHoldMs: 15.0));

        // 9. Nowy strzał/EMS (hasPendingDataOrEms = true) NIE jest blokowany przez poprzedni ERM Hold (obowiązuje 35 ms Flow Control)
        Assert.Equal(0, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: true, hasActiveLastSentMotors: true, elapsedSinceSendMs: 40.0, remainingErmHoldMs: 55.0));
    }

    [Fact]
    public void TrueGearEncoder_VibroGammaCurve_BoostsMidRangeSignalsWhilePreservingPeakAndMaskThreshold()
    {
        // At maxGain = 0.50 and vestIntensityPct = 80 with VibroGamma = 0.82, MinKick = 48, MaxScale = 248:
        // effectiveMinStart = 43.33, effectiveMax = 198.4, norm = (0.50 - 0.05) / 0.95 = 0.4737,
        // shaped = 0.4737^0.82 = 0.5419 -> intensity ~ 127.
        float[] midGains = new float[40];
        midGains[0] = 0.50f; // row 0, col 0 -> G1 0x8000 (frame[11] = 0x80)
        midGains[1] = 0.10f; // row 0, col 1 -> 0.10 < 0.50 * 0.40 (0.20) -> excluded from G1 mask (0x0400)
        midGains[2] = 0.25f; // row 0, col 2 -> 0.25 >= 0.20 -> sets bit in G4 mask (0x8000 -> frame[17] = 0x80)
        midGains[4] = 0.30f; // row 1, col 0 -> 0.30 >= 0.20 -> sets bit in G1 mask (0x4000 -> frame[11] |= 0x40)

        byte[] frame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(midGains, vestIntensityPct: 80);
        Assert.Equal(20, frame.Length);
        Assert.True(frame[9] >= 123 && frame[9] <= 131, $"Expected deadzone+gamma intensity ~127, got {frame[9]}");

        // Sprawdzenie maski G1 (idx 0 = 0x8000, idx 1 wyłączony, idx 4 = 0x4000 -> 0xC0) oraz G4 (idx 2 = 0x8000 -> 0x80)
        Assert.Equal(0xC0, frame[11]); // 0x80 | 0x40 (bez 0x04 z idx 1!)
        Assert.Equal(0x00, frame[12]);
        Assert.Equal(0x80, frame[17]); // G4 high (idx 2)

        // Dla zera nadal zwraca ramkę zerującą (wszystkie maski = 0, intensity = 0)
        byte[] zeroFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(new float[40], vestIntensityPct: 100);
        Assert.Equal(0, zeroFrame[9]);
        Assert.Equal(0, zeroFrame[11]);
    }
}
