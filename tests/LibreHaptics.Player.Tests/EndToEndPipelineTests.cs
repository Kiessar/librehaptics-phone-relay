using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class EndToEndPipelineTests
{
    [Fact]
    public async Task LocalhostUdp64BytePacket_FlowsThroughLoomLiteAndSafetyGuard_ToMockHardwareBridge()
    {
        using var clock = new AdaptiveLoomClock(combatHoldMs: 80.0, idleTimeoutMs: 200.0);
        var safety = new SafetyGuard { UserMaxCurrentMa = 50.0f };
        using var engine = new LoomLiteEngine(clock, safety);

        using var mockBridge = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mockBridge.Initialize();
        engine.RegisterBridge(mockBridge);

        using var udpReceiver = new UdpEventReceiver(engine, listenPort: 0);
        udpReceiver.Start();
        engine.Start();

        // Przygotowanie 64-bajtowego pakietu LH_EventPacket dla uderzenia w środek klatki piersiowej
        var packet = LH_EventPacket.CreateKinetic(
            position: new Vector3(0.0f, 0.2f, 1.0f),
            energy: 0.9f,
            sharpness: 0.9f,
            baseFreqHz: 150f,
            decayMs: 90f,
            spreadRadius: 0.45f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso);

        byte[] raw64Bytes = new byte[LH_EventPacket.PacketSizeBytes];
        MemoryMarshal.Write(raw64Bytes, in packet);

        using var sender = new UdpClient();
        await sender.SendAsync(raw64Bytes, raw64Bytes.Length, new IPEndPoint(IPAddress.Loopback, udpReceiver.BoundPort));

        bool frameDelivered = SpinWait.SpinUntil(
            () => mockBridge.RecordedFrames.Any(f => f.Gains.Take(20).Max() > 0.20f),
            TimeSpan.FromSeconds(2));

        Assert.True(frameDelivered);
        Assert.Equal(1, udpReceiver.ReceivedPacketCount);

        var activeFrame = mockBridge.RecordedFrames
            .OrderByDescending(f => f.Gains.Take(20).Max())
            .First();
        // Przód kamizelki (indeksy 0..19) powinien być aktywny, tył (20..39) bliski zeru
        float frontPeak = activeFrame.Gains.Take(20).Max();
        float backPeak = activeFrame.Gains.Skip(20).Take(20).Max();
        Assert.True(frontPeak > 0.20f);
        Assert.True(frontPeak > backPeak);

        // Zegar powinien przyspieszyć do trybu walki, a po zakończeniu impulsu wrócić do Idle
        bool returnedToIdle = SpinWait.SpinUntil(() => clock.CurrentMode == LoomClockMode.Idle, TimeSpan.FromSeconds(3));
        Assert.True(returnedToIdle);

        engine.Stop();
        udpReceiver.Stop();
    }

    [Fact]
    public void SmallSpreadAndWeaponRecoilPackets_NeverDropIntoDeadZones_AndRecordPacketHistory()
    {
        using var engine = new LoomLiteEngine();
        using var mockBridge = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mockBridge.Initialize();
        engine.RegisterBridge(mockBridge);

        // 1. Pakiet z bardzo małym spread_radius (0.05 m) w środek klatki (0, 0.2, 1.0) — wcześniej wpadał w dziurę między silnikami (odległość 0.32 m)
        var tinySpreadHit = LH_EventPacket.CreateKinetic(
            position: new Vector3(0.0f, 0.2f, 1.0f),
            energy: 0.8f,
            sharpness: 0.7f,
            baseFreqHz: 150f,
            decayMs: 60f,
            spreadRadius: 0.05f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso);
        engine.EnqueuePacket(in tinySpreadHit);

        engine.ProcessTick(5.0);
        Assert.NotNull(mockBridge.LastFrame);
        Assert.True(mockBridge.LastFrame!.Gains.Take(20).Max() > 0.25f, "Tiny spread torso hit must excite nearest chest motors");

        // 2. Strzał z broni w prawej dłoni (HandRight, sharpness = 0.8f domyślne) -> musi pobudzić prawą opaskę EMS (index 41) + prawy bark torsu
        var weaponShot = LH_EventPacket.CreateKinetic(
            position: new Vector3(1.8f, 0.4f, 0.8f),
            energy: 0.85f,
            sharpness: 0.80f,
            baseFreqHz: 160f,
            decayMs: 45f,
            spreadRadius: 0.10f,
            bus: LH_BusID.WeaponRecoil,
            zone: LH_ZoneHint.HandRight);
        engine.EnqueuePacket(in weaponShot);

        engine.ProcessTick(4.0);
        Assert.True(mockBridge.LastFrame.Gains[41] > 0.40f, "Right hand weapon recoil must excite Right Arm EMS channel (41)");
        Assert.True(mockBridge.LastFrame.Gains.Take(20).Max() > 0.25f, "Right hand weapon recoil must also excite right shoulder torso motors");
        Assert.NotNull(mockBridge.LastFrame.Ems);
        Assert.True(mockBridge.LastFrame.Ems!.Value.Enabled, "Default sharpness=0.80f weapon recoil must trigger hybrid EMS");

        // 3. Historia pakietów musi zawierać oba pakiety
        var history = engine.GetRecentPacketHistory();
        Assert.Equal(2, history.Count);
        Assert.True(history[0].TriggeredEms);
        Assert.True(history[0].MatchedMotors >= 2);
        Assert.True(history[1].MatchedMotors >= 2);
    }

    [Fact]
    public void EmsFlags_SuppressEmsPreferEmsAndLegacyHeuristic_RespectHybridAndPureEmsRules()
    {
        // 1. SuppressEms na hybrydzie TrueGear (Vibration | EMS): nawet sharpness=0.95 i szeroki spread NIE wyzwalają EMS ani kanałów IsEms
        using (var engine = new LoomLiteEngine())
        using (var trueGear = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS))
        {
            trueGear.Initialize();
            engine.RegisterBridge(trueGear);

            var suppressedSharpHit = LH_EventPacket.CreateKinetic(
                position: new Vector3(-1.2f, 0.35f, 0.2f),
                energy: 0.95f,
                sharpness: 0.95f,
                baseFreqHz: 140f,
                decayMs: 80f,
                spreadRadius: 1.80f,
                bus: LH_BusID.CriticalImpact,
                zone: LH_ZoneHint.ArmLeft,
                flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);

            engine.EnqueuePacket(in suppressedSharpHit);
            engine.ProcessTick(5.0);

            Assert.NotNull(trueGear.LastFrame);
            Assert.Null(trueGear.LastFrame!.Ems);
            Assert.Equal(0f, trueGear.LastFrame.Gains[40], 4); // TG_EMS_Arm_Left
            Assert.Equal(0f, trueGear.LastFrame.Gains[41], 4); // TG_EMS_Arm_Right
            Assert.True(trueGear.LastFrame.Gains.Take(40).Max() > 0.20f, "Vibration channels must remain active when SuppressEms is set");
        }

        // 2. PreferEms na hybrydzie TrueGear: nawet łagodny pakiet sharpness=0.20 na torsie WYZWALA EMS
        using (var engine = new LoomLiteEngine())
        using (var trueGear = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS))
        {
            trueGear.Initialize();
            engine.RegisterBridge(trueGear);

            var preferredSoftHit = LH_EventPacket.CreateKinetic(
                position: new Vector3(0.4f, 0.2f, 1.0f),
                energy: 0.45f,
                sharpness: 0.20f,
                baseFreqHz: 90f,
                decayMs: 80f,
                spreadRadius: 0.55f,
                bus: LH_BusID.Environment,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.ActiveBraking | LH_Flags.PreferEms);

            engine.EnqueuePacket(in preferredSoftHit);
            engine.ProcessTick(8.0);

            Assert.NotNull(trueGear.LastFrame?.Ems);
            Assert.True(trueGear.LastFrame!.Ems!.Value.Enabled);
            Assert.True(trueGear.LastFrame.Gains[41] > 0.15f, "PreferEms right-side hit must route to Right Arm EMS");
        }

        // 3. Izolacja równoległych głosów: silna eksplozja (energy=1.0, SuppressEms) + słaby impuls (energy=0.25, PreferEms)
        // Eksplozja NIE może wyzerować kanału IsEms głosu PreferEms ani podbić prądu EMS ponad poziom głosu PreferEms!
        using (var engine = new LoomLiteEngine())
        using (var trueGear = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS))
        {
            engine.Safety.UserMaxCurrentMa = 60.0f;
            trueGear.Initialize();
            engine.RegisterBridge(trueGear);

            var weakEmsPulse = LH_EventPacket.CreateKinetic(
                position: new Vector3(0.5f, 0.2f, 1.0f),
                energy: 0.25f,
                sharpness: 0.80f,
                baseFreqHz: 80f,
                decayMs: 120f,
                spreadRadius: 0.55f,
                bus: LH_BusID.UiFeedback,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.BypassLimiter | LH_Flags.PreferEms);

            var loudSuppressedExplosion = LH_EventPacket.CreateKinetic(
                position: new Vector3(0.0f, 0.0f, 1.0f),
                energy: 1.00f,
                sharpness: 0.95f,
                baseFreqHz: 60f,
                decayMs: 120f,
                spreadRadius: 2.00f,
                bus: LH_BusID.CriticalImpact,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);

            engine.EnqueuePacket(in weakEmsPulse);
            engine.EnqueuePacket(in loudSuppressedExplosion);
            engine.ProcessTick(3.0);

            Assert.NotNull(trueGear.LastFrame?.Ems);
            Assert.True(trueGear.LastFrame!.Ems!.Value.Enabled);
            // Kanał EMS prawego ramienia z głosu PreferEms musi zostać zachowany
            Assert.True(trueGear.LastFrame.Gains[41] > 0.10f);
            // Prąd EMS nie może przekroczyć 0.25 * 60 mA = 15 mA (+ tolerancja), bo silna eksplozja miała SuppressEms
            Assert.InRange(trueGear.LastFrame.Ems!.Value.MaxCurrentMa, 5.0f, 16.0f);
        }

        // 4. Heurystyka wsteczna (brak bitów PreferEms/SuppressEms): sharpness=0.20 na torsie -> brak EMS; sharpness=0.80 -> EMS aktywne
        using (var engine = new LoomLiteEngine())
        using (var trueGear = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS))
        {
            trueGear.Initialize();
            engine.RegisterBridge(trueGear);

            var softLegacy = LH_EventPacket.CreateKinetic(
                new Vector3(0f, 0.2f, 1f), 0.6f, sharpness: 0.20f, 90f, 60f, 0.5f, LH_BusID.Environment, LH_ZoneHint.Torso, LH_Flags.ActiveBraking);
            engine.EnqueuePacket(in softLegacy);
            engine.ProcessTick(6.0);
            Assert.Null(trueGear.LastFrame!.Ems);

            engine.StopAllVoices();

            var sharpLegacy = LH_EventPacket.CreateKinetic(
                new Vector3(0f, 0.2f, 1f), 0.7f, sharpness: 0.80f, 140f, 60f, 0.5f, LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.ActiveBraking);
            engine.EnqueuePacket(in sharpLegacy);
            engine.ProcessTick(5.0);
            Assert.NotNull(trueGear.LastFrame.Ems);
            Assert.True(trueGear.LastFrame.Ems!.Value.Enabled);
        }

        // 5. Urządzenie czysto EMS (OWO Skin bez wibracji): SuppressEms zachowuje fallback kinetyczny na EMS
        using (var engine = new LoomLiteEngine())
        using (var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS))
        {
            owo.Initialize();
            engine.RegisterBridge(owo);

            var vibroOnlyPacket = LH_EventPacket.CreateKinetic(
                new Vector3(0.4f, 0.45f, 1.0f), 0.8f, sharpness: 0.4f, 100f, 80f, 0.6f,
                LH_BusID.Environment, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
            engine.EnqueuePacket(in vibroOnlyPacket);
            engine.ProcessTick(6.0);

            Assert.NotNull(owo.LastFrame?.Ems);
            Assert.True(owo.LastFrame!.Ems!.Value.Enabled);
            Assert.True(owo.LastFrame.Gains.Max() > 0.20f);
        }
    }

    [Fact]
    public void LateralFlankSpanning_SingleCylinderPacket_ExcitesFrontAndBackRightColumnsOnly()
    {
        // Weryfikacja na bHaptics X40 oraz TrueGear Vest (40 silników wibracyjnych 5x4 przód + 5x4 tył)
        var topologies = new[]
        {
            DeviceTopologies.CreateBhapticsX40(),
            DeviceTopologies.CreateTrueGearVest()
        };

        foreach (var topology in topologies)
        {
            using var engine = new LoomLiteEngine();
            using var mock = new MockHardwareBridge(topology);
            mock.Initialize();
            engine.RegisterBridge(mock);

            // Pojedynczy czysty pakiet boczny z prawej flanki: pos = (+1.0, 0.2, 0.0)
            var rightFlank = LH_EventPacket.CreateKinetic(
                position: new Vector3(1.0f, 0.2f, 0.0f),
                energy: 0.85f,
                sharpness: 0.50f,
                baseFreqHz: 120f,
                decayMs: 90f,
                spreadRadius: 0.45f,
                bus: LH_BusID.CriticalImpact,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);

            engine.EnqueuePacket(in rightFlank);
            engine.ProcessTick(6.0);

            Assert.NotNull(mock.LastFrame);
            var gains = mock.LastFrame!.Gains;

            float frontRightPeak = 0f;
            float backRightPeak = 0f;
            float leftSidePeak = 0f;
            for (int i = 0; i < 40; i++)
            {
                var act = topology[i];
                if (act.PositionTcs.X > 0.5f && act.IsFront)
                    frontRightPeak = MathF.Max(frontRightPeak, gains[i]);
                else if (act.PositionTcs.X > 0.5f && !act.IsFront)
                    backRightPeak = MathF.Max(backRightPeak, gains[i]);
                else if (act.PositionTcs.X < 0f)
                    leftSidePeak = MathF.Max(leftSidePeak, gains[i]);
            }

            Assert.True(frontRightPeak > 0.40f, $"Right front edge column must be strongly excited (got {frontRightPeak})");
            Assert.True(backRightPeak > 0.40f, $"Right back edge column must be strongly excited (got {backRightPeak})");
            Assert.True(leftSidePeak < 0.02f, $"Left side must stay silent for right-flank hit (got {leftSidePeak})");

            // Podgląd historii pakietów (RecordPacketHistory) musi odzwierciedlać obie krawędzie
            var history = engine.GetRecentPacketHistory();
            Assert.Single(history);
            Assert.True(history[0].MatchedMotors >= 4, $"Expected >= 4 matched motors across front+back flank, got {history[0].MatchedMotors}");
            Assert.True(history[0].PeakMotorGain > 0.40f);

            // Przesunięcie Z na +0.30 (skośny przód) musi dawać mocniejszy przód niż tył, a Z = -0.30 odwrotnie
            engine.StopAllVoices();
            var frontBiasedFlank = LH_EventPacket.CreateKinetic(
                new Vector3(0.95f, 0.2f, 0.30f), 0.85f, 0.50f, 120f, 90f, 0.45f,
                LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
            engine.EnqueuePacket(in frontBiasedFlank);
            engine.ProcessTick(6.0);

            float biasedFront = Enumerable.Range(0, 20).Where(i => topology[i].PositionTcs.X > 0.5f).Max(i => mock.LastFrame.Gains[i]);
            float biasedBack = Enumerable.Range(20, 20).Where(i => topology[i].PositionTcs.X > 0.5f).Max(i => mock.LastFrame.Gains[i]);
            Assert.True(biasedFront > biasedBack * 1.8f, $"Z=+0.30 flank must favor front ({biasedFront}) over back ({biasedBack})");

            engine.StopAllVoices();
            var backBiasedFlank = LH_EventPacket.CreateKinetic(
                new Vector3(0.95f, 0.2f, -0.30f), 0.85f, 0.50f, 120f, 90f, 0.45f,
                LH_BusID.CriticalImpact, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
            engine.EnqueuePacket(in backBiasedFlank);
            engine.ProcessTick(6.0);

            float backBiasedFront = Enumerable.Range(0, 20).Where(i => topology[i].PositionTcs.X > 0.5f).Max(i => mock.LastFrame.Gains[i]);
            float backBiasedBack = Enumerable.Range(20, 20).Where(i => topology[i].PositionTcs.X > 0.5f).Max(i => mock.LastFrame.Gains[i]);
            Assert.True(backBiasedBack > backBiasedFront * 1.8f, $"Z=-0.30 flank must favor back ({backBiasedBack}) over front ({backBiasedFront})");
        }
    }

    [Fact]
    public void OmnidirectionalAndWideExplosionPackets_ExciteBothFrontAndBack_WithoutBackErasure()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);

        // 1. ScreenShake / PlayerDeath w centrum (Z == 0.0): przód i tył muszą być symetrycznie pobudzone
        var screenShake = LH_EventPacket.CreateKinetic(
            position: new Vector3(0.0f, -0.10f, 0.0f),
            energy: 0.40f,
            sharpness: 0.25f,
            baseFreqHz: 36f,
            decayMs: 400f,
            spreadRadius: 1.25f,
            bus: LH_BusID.Environment,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.SuppressEms);

        engine.EnqueuePacket(in screenShake);
        // Advance past extended soft attack (~39.6 ms for sharpness = 0.25)
        engine.ProcessTick(40.0);

        Assert.NotNull(mock.LastFrame);
        float shakeFront = mock.LastFrame!.Gains.Take(20).Max();
        float shakeBack = mock.LastFrame.Gains.Skip(20).Take(20).Max();
        Assert.True(shakeFront > 0.25f, $"Expected front active on ScreenShake, got {shakeFront}");
        Assert.True(shakeBack > 0.25f, $"Expected back active on ScreenShake, got {shakeBack}");

        // 2. Wide front explosion (spread=1.15): stronger front, wraps noticeably onto back (> 40% floor)
        engine.StopAllVoices();
        var wideExplosion = LH_EventPacket.CreateKinetic(
            position: new Vector3(0.25f, 0.0f, 0.60f),
            energy: 1.05f,
            sharpness: 0.35f,
            baseFreqHz: 30f,
            decayMs: 320f,
            spreadRadius: 1.15f,
            bus: LH_BusID.Environment,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.SuppressEms | LH_Flags.BypassLimiter);

        engine.EnqueuePacket(in wideExplosion);
        // Advance past extended soft attack (~29.9 ms for sharpness = 0.35)
        engine.ProcessTick(30.0);

        float expFront = mock.LastFrame.Gains.Take(20).Max();
        float expBack = mock.LastFrame.Gains.Skip(20).Take(20).Max();
        Assert.True(expFront > 0.70f, $"Expected strong front explosion (unclamped before tanh), got {expFront}");
        Assert.True(expBack >= expFront * 0.40f, $"Expected back wraparound above 35% TrueGear floor (front={expFront}, back={expBack})");
    }

    [Fact]
    public void HeartbeatUpperChestAndFirearmShoulderBatch_PreserveExpectedTrueGearMotorClusters()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest());
        mock.Initialize();
        engine.RegisterBridge(mock);

        // 1. Bicie serca na górnej lewej piersi (Y=0.65) musi zapalać R0_C1 (idx 1) + R1_C1 (idx 5) i NIE zapalać R2_C1 (idx 9 = żebra)
        var heartbeat = LH_EventPacket.CreateKinetic(
            position: new Vector3(-0.30f, 0.65f, 0.95f),
            energy: 0.55f,
            sharpness: 0.30f,
            baseFreqHz: 54f,
            decayMs: 130f,
            spreadRadius: 0.26f,
            bus: LH_BusID.PlayerVitals,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.SuppressEms);

        engine.EnqueuePacket(in heartbeat);
        engine.ProcessTick(12.0);

        float r0c1 = mock.LastFrame!.Gains[1]; // Górna lewa klatka (Y=+0.80)
        float r1c1 = mock.LastFrame.Gains[5];  // Środkowa lewa klatka (Y=+0.40)
        float r2c1 = mock.LastFrame.Gains[9];  // Dolna krawędź żeber (Y=0.00)
        float hbMax = mock.LastFrame.Gains.Take(20).Max();
        Assert.True(r0c1 >= hbMax * 0.35f, $"Upper-left chest R0_C1 ({r0c1}) must pass TrueGear 35% floor (max={hbMax})");
        Assert.True(r1c1 >= hbMax * 0.35f, $"Mid-left chest R1_C1 ({r1c1}) must pass TrueGear 35% floor (max={hbMax})");
        Assert.True(r2c1 < hbMax * 0.35f, $"Lower ribcage R2_C1 ({r2c1}) must stay below TrueGear 35% floor (max={hbMax})");

        // 2. Strzał MP5 (ArmRight + Torso shoulder stock): odrzut na górnym prawym barku (R0_C2=idx 2, R0_C3=idx 3, R1_C2=idx 6)
        // NIE może zostać wycięty przez próg 35% względem bocznego spillu z ArmRight.
        engine.StopAllVoices();
        var armPacket = LH_EventPacket.CreateKinetic(
            new Vector3(1.40f, 0.35f, 0.20f), 0.58f, 0.86f, 135f, 40f, 0.18f,
            LH_BusID.WeaponRecoil, LH_ZoneHint.ArmRight, LH_Flags.ActiveBraking | LH_Flags.PreferEms);
        var shoulderPacket = LH_EventPacket.CreateKinetic(
            new Vector3(0.55f, 0.55f, 0.95f), 0.40f, 0.75f, 110f, 65f, 0.32f,
            LH_BusID.WeaponRecoil, LH_ZoneHint.Torso, LH_Flags.ActiveBraking | LH_Flags.SuppressEms);

        engine.EnqueuePacket(in armPacket);
        engine.EnqueuePacket(in shoulderPacket);
        engine.ProcessTick(6.0);

        float shotMax = mock.LastFrame.Gains.Take(20).Max();
        float upperShoulder = MathF.Max(mock.LastFrame.Gains[2], mock.LastFrame.Gains[3]); // R0_C2 / R0_C3
        Assert.True(upperShoulder >= shotMax * 0.35f, $"Upper-right shoulder ({upperShoulder}) must pass 35% floor (max={shotMax})");
        Assert.True(shotMax > 0.45f, $"Combined firearm vest kick must be strong (got {shotMax})");
    }
}
