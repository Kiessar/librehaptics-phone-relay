using System.Diagnostics;
using System.Numerics;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class LoomWave5OptimizationAndSemanticV2Tests
{
    // =========================================================================
    // 1. AdaptiveLoomClock — brak spin-loopa w Combat i clamping po Idle
    // =========================================================================

    [Fact]
    public void AdaptiveLoomClock_CombatMode_DoesNotSpinLoopWhenTickWorkExceedsHalfMs()
    {
        using var clock = new AdaptiveLoomClock(combatHoldMs: 300.0, idleTimeoutMs: 500.0);
        int tickCount = 0;

        clock.Start(_ =>
        {
            Interlocked.Increment(ref tickCount);
            // Symulacja 0.7 ms pracy DSP (w starej wersji remainingMs <= 1.5 wpadało w spin-loop > 2000 Hz!)
            long start = Stopwatch.GetTimestamp();
            long waitTicks = (long)(0.7 * Stopwatch.Frequency / 1000.0);
            while (Stopwatch.GetTimestamp() - start < waitTicks) { Thread.SpinWait(10); }
            return true;
        });

        clock.NotifyEvent(LH_BusID.CriticalImpact, 0.95f);
        Thread.Sleep(120);
        clock.Stop();

        // W 120 ms przy 500 Hz (2 ms/tick) cel to ~50-60 ticków; spin-loop wyprodukowałby > 150-500+
        Assert.InRange(tickCount, 15, 110);
    }

    [Fact]
    public void AdaptiveLoomClock_AfterIdleSleep_ClampsWakeupElapsedMsTo100ms()
    {
        using var clock = new AdaptiveLoomClock(combatHoldMs: 100.0, idleTimeoutMs: 50.0);
        double maxObservedElapsed = 0.0;
        var wokeUp = new ManualResetEventSlim(false);

        clock.Start(elapsed =>
        {
            if (elapsed > maxObservedElapsed) maxObservedElapsed = elapsed;
            wokeUp.Set();
            return false;
        });

        // Pozwalamy zegarowi spać w Idle przez > 160 ms
        Thread.Sleep(160);
        clock.NotifyEvent(LH_BusID.Environment, 0.4f);
        Assert.True(wokeUp.Wait(1000));
        clock.Stop();

        Assert.InRange(maxObservedElapsed, 0.1, 100.0);
    }

    // =========================================================================
    // 2. SafetyGuard — multi-device i zerowanie kanałów IsEms przy Anti-Tetanus
    // =========================================================================

    [Fact]
    public void SafetyGuard_MultiDevice_VibroAndEmsBridgesDoNotDoubleCountOrCorruptAntiTetanus()
    {
        using var engine = new LoomLiteEngine();
        engine.Safety.UserMaxCurrentMa = 40f;

        using var vibroBridge = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        using var emsBridge = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS);
        vibroBridge.Initialize();
        emsBridge.Initialize();
        engine.RegisterBridge(vibroBridge);
        engine.RegisterBridge(emsBridge);

        // 1. Test Watchdog (100 ms): przy 2 mostkach 60 ms bez pakietu NIE może wywołać timeoutu (dawniej 2*60=120 ms!)
        var sustained = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.2f, 1.0f),
            energy: 0.90f,
            sharpness: 0.70f,
            baseFreqHz: 80f,
            decayMs: 6000f,
            spreadRadius: 0.80f,
            bus: LH_BusID.CriticalImpact,
            flags: LH_Flags.PreferEms | LH_Flags.Sustained);
        engine.EnqueuePacket(in sustained, new EmsFrameParameters(35f, 80f, 200f, true));

        engine.ProcessTick(30.0);
        engine.ProcessTick(30.0); // łącznie 60 ms (< 100 ms)
        Assert.False(engine.Safety.IsWatchdogTimedOut);

        // 2. Test Anti-Tetanus (2500 ms): symulujemy 1300 ms ciągłego EMS — przy 2 mostkach NIE może wyzwolić się przedwcześnie,
        // ani też mostek wibracyjny (bez EMS) nie może zresetować licznika Anti-Tetanus!
        engine.Safety.ResetKillSwitch();
        for (int i = 0; i < 26; i++) // 26 * 50 ms = 1300 ms
        {
            engine.Safety.NotifyPacketReceived();
            engine.ProcessTick(50.0);
        }
        Assert.False(engine.Safety.IsAntiTetanusResting);

        // Kolejne 25 kroków po 50 ms (łącznie 2550 ms >= 2500 ms) MUSI wyzwolić Anti-Tetanus
        for (int i = 0; i < 25; i++)
        {
            engine.Safety.NotifyPacketReceived();
            engine.ProcessTick(50.0);
        }
        Assert.True(engine.Safety.IsAntiTetanusResting);
        Assert.Equal(1, engine.Safety.GetStats().AntiTetanusCutoffs);
    }

    [Fact]
    public void SafetyGuard_AntiTetanusRest_ZeroesIsEmsChannelsOnHybridTopologyWhilePreservingVibro()
    {
        var guard = new SafetyGuard { UserMaxCurrentMa = 40f };
        var trueGearTopology = DeviceTopologies.CreateTrueGearVest(); // 0..39 Vibro, 40..41 IsEms

        // Doprowadzamy do 2500 ms ciągłego EMS
        for (int i = 0; i < 50; i++)
        {
            guard.NotifyPacketReceived();
            guard.AdvanceTick(50.0, hasActiveSustainedEffects: true, anyBridgeHasActiveEms: true);
        }
        Assert.True(guard.IsAntiTetanusResting);

        // Walidacja klatki podczas przerwy Anti-Tetanus: kanały IsEms (40, 41) muszą być wyzerowane, a wibracja (5) zachowana!
        float[] gains = new float[42];
        gains[5] = 0.85f;
        gains[40] = 0.90f;
        gains[41] = 0.90f;
        EmsFrameParameters? ems = new EmsFrameParameters(35f, 80f, 200f, Enabled: true);

        bool ok = guard.ValidateAndClampFrame(gains, ref ems, trueGearTopology);

        Assert.True(ok);
        Assert.NotNull(ems);
        Assert.False(ems!.Value.Enabled);
        Assert.Equal(0.85f, gains[5], 3);
        Assert.Equal(0.0f, gains[40]);
        Assert.Equal(0.0f, gains[41]);
    }

    // =========================================================================
    // 3. LoomLiteEngine — cache H-VBAP per-voice, leniwa historia i pełny ADSR
    // =========================================================================

    [Fact]
    public void LoomLiteEngine_CachesStaticHvbapPerVoice_EvaluatesOnceAcross25Ticks()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        var pkt = LH_EventPacket.CreateKinetic(
            new Vector3(0.25f, 0.40f, 1.0f),
            energy: 0.95f,
            sharpness: 0.85f,
            baseFreqHz: 110f,
            decayMs: 120f,
            spreadRadius: 0.65f,
            bus: LH_BusID.WeaponRecoil);

        engine.EnqueuePacket(in pkt);

        for (int i = 0; i < 25; i++)
        {
            engine.ProcessTick(4.0);
        }

        Assert.Equal(1, engine.HvbapEvaluationCount);
        Assert.NotNull(mock.LastFrame);
    }

    [Fact]
    public void LoomLiteEngine_MultiDevice_CachesHvbapIndependentlyPerTopology()
    {
        using var engine = new LoomLiteEngine();
        using var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        using var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS);
        x40.Initialize();
        owo.Initialize();
        engine.RegisterBridge(x40);
        engine.RegisterBridge(owo);

        var pkt = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.2f, 1.0f), energy: 0.90f, decayMs: 80f, spreadRadius: 0.65f);
        engine.EnqueuePacket(in pkt);

        for (int i = 0; i < 10; i++)
        {
            engine.ProcessTick(4.0);
        }

        // Dokładnie 1 ewaluacja H-VBAP na każdą z 2 topologii (zamiast 20!)
        Assert.Equal(2, engine.HvbapEvaluationCount);
    }

    [Fact]
    public void LoomLiteEngine_LazyPacketHistory_FiresLightweightPacketEnqueuedAndLazilyMaterializesStats()
    {
        using var engine = new LoomLiteEngine();
        engine.EnableEagerPacketLogging = false;

        using var mock = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS);
        mock.Initialize();
        engine.RegisterBridge(mock);

        string? receivedKey = null;
        int loggedCallbackCount = 0;
        engine.PacketEnqueued += key => receivedKey = key;
        engine.PacketLogged += _ => loggedCallbackCount++;

        // Trafienie boczne w prawy bok torsu (flanka)
        var flank = LH_EventPacket.CreateKinetic(
            new Vector3(1.0f, 0.2f, 0.0f),
            energy: 0.90f,
            sharpness: 0.80f,
            baseFreqHz: 100f,
            decayMs: 90f,
            spreadRadius: 0.65f,
            zone: LH_ZoneHint.Torso);

        engine.EnqueuePacket(in flank, sourceKey: "QuestCraft:Flank");

        Assert.Equal("QuestCraft:Flank", receivedKey);
        Assert.Equal(0, loggedCallbackCount); // brak gorliwej materializacji gdy EnableEagerPacketLogging == false

        // Leniwa materializacja w GetRecentPacketHistory nadal wylicza dokładne MatchedMotors / PeakMotorGain i cache'uje obiekt
        var hist1 = engine.GetRecentPacketHistory();
        Assert.Single(hist1);
        Assert.True(hist1[0].MatchedMotors >= 4);
        Assert.True(hist1[0].PeakMotorGain > 0.40f);

        var hist2 = engine.GetRecentPacketHistory();
        Assert.Same(hist1[0], hist2[0]);
    }

    [Fact]
    public void LoomLiteEngine_FullAdsrEnvelope_SustainsAndReleasesAccuratelyForLhfxAsset()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        mock.Initialize();
        engine.RegisterBridge(mock);

        var asset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "adsr_test", Name = "adsr_test", TargetBus = "ENVIRONMENT" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.2f, 1.0f), SpreadRadius = 0.70f },
            Layers =
            [
                new LhfxLayer
                {
                    Id = "vibro_adsr",
                    Modality = "vibro",
                    Enabled = true,
                    Envelope = new LhfxEnvelope
                    {
                        AttackMs = 10f,
                        DecayMs = 20f,
                        SustainLevel = 0.65f,
                        ReleaseMs = 60f,
                        CurveType = "linear"
                    },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 1.0f,
                        ["sharpness"] = 0.5f,
                        ["base_freq_hz"] = 100f
                    }
                }
            ]
        };

        engine.Assets.RegisterGameAsset(asset);
        engine.TriggerNamedEffect("adsr_test");

        // End of Decay (t = 30 ms): continuous cell-center H-VBAP scaling (0.55) * sustain (0.65) = ~0.3575
        engine.ProcessTick(30.0);
        float peakAtSustain = mock.LastFrame!.Gains.Max();
        Assert.True(peakAtSustain > 0.32f, $"Expected sustain level > 0.32 at 4-motor cell center, got {peakAtSustain}");

        // Połowa Release (t = 60 ms): nadal aktywne, ale wyraźnie mniejsze niż Sustain
        engine.ProcessTick(30.0);
        float peakAtMidRelease = mock.LastFrame.Gains.Max();
        Assert.True(peakAtMidRelease > 0.15f && peakAtMidRelease < peakAtSustain,
            $"Expected mid-release between 0.15 and {peakAtSustain}, got {peakAtMidRelease}");

        // Po pełnym Release (t = 95 ms): głos wygaszony
        engine.ProcessTick(35.0);
        Assert.Equal(0, engine.ActiveVoiceCount);
    }

    [Fact]
    public void LhfxAssetRegistry_SpatialKeyframes_MovesStimulusFromLeftToRightOverTime()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        mock.Initialize();
        engine.RegisterBridge(mock);

        var pathAsset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "chest_sweep", Name = "chest_sweep", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial
            {
                Mode = "tcs_path",
                DefaultPosition = new LhfxPosition(0f, 0.2f, 1.0f),
                SpreadRadius = 0.55f,
                Keyframes =
                [
                    new LhfxKeyframe { TimeMs = 0f, Position = new LhfxPosition(-0.75f, 0.2f, 1.0f), EnergyMultiplier = 1.0f },
                    new LhfxKeyframe { TimeMs = 50f, Position = new LhfxPosition(0.0f, 0.2f, 1.0f), EnergyMultiplier = 1.0f },
                    new LhfxKeyframe { TimeMs = 100f, Position = new LhfxPosition(0.75f, 0.2f, 1.0f), EnergyMultiplier = 1.0f }
                ]
            },
            Layers =
            [
                new LhfxLayer
                {
                    Id = "sweep_layer",
                    Modality = "vibro",
                    Enabled = true,
                    Envelope = new LhfxEnvelope { AttackMs = 2f, DecayMs = 140f },
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.9f, ["base_freq_hz"] = 180f }
                }
            ]
        };

        engine.Assets.RegisterGameAsset(pathAsset);
        engine.TriggerNamedEffect("chest_sweep");

        var topo = mock.GetActuatorTopology();

        // t = 10 ms: lewa strona przodu (X < -0.2, Z > 0) dominuje nad prawą
        engine.ProcessTick(10.0);
        float leftAt10 = topo.Where(a => a.IsFront && a.PositionTcs.X < -0.2f).Max(a => mock.LastFrame!.Gains[a.Index]);
        float rightAt10 = topo.Where(a => a.IsFront && a.PositionTcs.X > 0.2f).Max(a => mock.LastFrame!.Gains[a.Index]);
        Assert.True(leftAt10 > rightAt10 + 0.15f, $"Expected left > right at t=10ms, got L={leftAt10}, R={rightAt10}");

        // Przesuwamy czas do t = 110 ms: prawa strona przodu dominuje
        for (int i = 0; i < 5; i++) engine.ProcessTick(20.0);
        float leftAt110 = topo.Where(a => a.IsFront && a.PositionTcs.X < -0.2f).Max(a => mock.LastFrame!.Gains[a.Index]);
        float rightAt110 = topo.Where(a => a.IsFront && a.PositionTcs.X > 0.2f).Max(a => mock.LastFrame!.Gains[a.Index]);
        Assert.True(rightAt110 > leftAt110 + 0.15f, $"Expected right > left at t=110ms, got L={leftAt110}, R={rightAt110}");
    }

    [Fact]
    public void LoomLiteEngine_TriggerNamedEffect_ForwardsDedicatedEmsLayerToHybridBridge()
    {
        using var engine = new LoomLiteEngine();
        using var hybrid = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS);
        hybrid.Initialize();
        engine.RegisterBridge(hybrid);

        engine.TriggerNamedEffect("ElectricShock");
        engine.ProcessTick(5.0);

        Assert.NotNull(hybrid.LastFrame);
        Assert.NotNull(hybrid.LastFrame!.Ems);
        Assert.True(hybrid.LastFrame.Ems!.Value.Enabled);
        Assert.Equal(220f, hybrid.LastFrame.Ems.Value.PulseWidthUs, 1);
    }

    // =========================================================================
    // 4. PeakHoldFrameLatch, DiyUdpBridge CRC-16 LUT, OwoUtf8 & TrueGearWS
    // =========================================================================

    [Fact]
    public void PeakHoldFrameLatch_RetainsPeakTransientWithinWindow_AndDeduplicatesZeroSettle()
    {
        var latch = new PeakHoldFrameLatch(channelCount: 4, minIntervalMs: 20.0, tickFrequency: 1000);
        Span<float> dest = stackalloc float[4];

        // t=0: pierwsza ramka przechodzi natychmiast
        latch.Latch([0.4f, 0f, 0f, 0f]);
        Assert.True(latch.TryConsumeReadyFrame(nowTicks: 0, dest, out _, out bool zero0));
        Assert.False(zero0);
        Assert.Equal(0.4f, dest[0], 3);

        // t=5 i t=12 (wewnątrz okna 20 ms): najpierw szczyt 0.95, potem spadek do 0.15
        latch.Latch([0.95f, 0.60f, 0f, 0f], new EmsFrameParameters(35f, 80f, 200f, true));
        Assert.False(latch.TryConsumeReadyFrame(nowTicks: 5, dest, out _, out _));

        latch.Latch([0.15f, 0.10f, 0f, 0f], new EmsFrameParameters(10f, 80f, 200f, true));
        Assert.False(latch.TryConsumeReadyFrame(nowTicks: 12, dest, out _, out _));
        Assert.Equal(8, latch.GetRemainingWaitMs(nowTicks: 12));

        // t=20: okno otwarte — MUSI wyjść zapamiętany szczyt 0.95 / 0.60 oraz silniejszy EMS (35 mA)!
        Assert.True(latch.TryConsumeReadyFrame(nowTicks: 20, dest, out var ems20, out bool zero20));
        Assert.False(zero20);
        Assert.Equal(0.95f, dest[0], 3);
        Assert.Equal(0.60f, dest[1], 3);
        Assert.Equal(35f, ems20!.Value.MaxCurrentMa, 1);

        // t=40: pierwsza cisza wysyła pojedynczą ramkę zerującą (zero-settle)
        latch.Latch([0f, 0f, 0f, 0f]);
        Assert.True(latch.TryConsumeReadyFrame(nowTicks: 40, dest, out _, out bool zero40));
        Assert.True(zero40);

        // t=60: kolejna cisza jest pomijana (brak spamu zerowymi pakietami)
        latch.Latch([0f, 0f, 0f, 0f]);
        Assert.False(latch.TryConsumeReadyFrame(nowTicks: 60, dest, out _, out _));
    }

    [Fact]
    public void DiyUdpBridge_Crc16CcittLut_MatchesCanonicalTestVector_AndDefaultThrottleIs50Hz()
    {
        // Kanoniczny wektor testowy CRC-16/CCITT-FALSE ("123456789" -> 0x29B1)
        byte[] standardInput = Encoding.ASCII.GetBytes("123456789");
        ushort crc = DiyUdpBridge.ComputeCrc16Ccitt(standardInput);
        Assert.Equal((ushort)0x29B1, crc);

        using var bridge = new DiyUdpBridge("192.168.1.100");
        Assert.Equal(20, bridge.MinFrameIntervalMs);
    }

    [Fact]
    public void OwoUdpBridge_FormatOwoFrameUtf8_MatchesBuildOwoFrameStringBitForBit()
    {
        int[] intensities = [100, 0, 55, 25, 0, 80, 12, 0, 99, 1];
        string expected = OwoUdpBridge.BuildOwoFrameString(intensities, frequencyHz: 90, pulseWidthUs: 180);

        Span<byte> utf8Buf = stackalloc byte[256];
        int len = OwoUdpBridge.FormatOwoFrameUtf8(intensities, frequencyHz: 90, pulseWidthUs: 180, utf8Buf);
        string actual = Encoding.UTF8.GetString(utf8Buf[..len]);

        Assert.Equal(expected, actual);
    }

    // =========================================================================
    // 5. SemanticAnalyzer v2 — testy oparte o korpus 200 realnych modów VR
    // =========================================================================

    [Fact]
    public void SemanticAnalyzerV2_TokenizesAcronymsDigitsCompoundsAndStems()
    {
        var headshot = SemanticAnalyzer.SynthesizePacket("Headshot");
        Assert.Equal(LH_ZoneHint.Head, headshot.zone_hint);
        Assert.True((headshot.flags & LH_Flags.Headshot) != 0);
        Assert.Equal(LH_BusID.CriticalImpact, headshot.bus_id);

        var leftHand = SemanticAnalyzer.SynthesizePacket("Left_Hand");
        Assert.Equal(LH_ZoneHint.HandLeft, leftHand.zone_hint);
        Assert.True(leftHand.entry_pos_x < -1.5f);

        var rpg = SemanticAnalyzer.SynthesizeFromName("RPGExplosion");
        Assert.Equal("CRITICAL_IMPACT", rpg.Metadata.TargetBus);
        Assert.Equal(2, rpg.Layers.Count);

        var blockL1 = SemanticAnalyzer.SynthesizePacket("Block_L1");
        Assert.Equal(LH_BusID.CriticalImpact, blockL1.bus_id);
        Assert.Equal(LH_ZoneHint.ArmLeft, blockL1.zone_hint);

        var footsteps = SemanticAnalyzer.SynthesizePacket("Footsteps");
        Assert.Equal(LH_ZoneHint.Feet, footsteps.zone_hint);
        Assert.Equal(LH_BusID.Environment, footsteps.bus_id);

        var reloading = SemanticAnalyzer.SynthesizeFromName("Reloading");
        Assert.Equal("WEAPON_RECOIL", reloading.Metadata.TargetBus);
        Assert.Equal(2, reloading.Layers.Count);
    }

    [Fact]
    public void SemanticAnalyzerV2_PrioritizesInventoryActionOverWeaponNoun()
    {
        foreach (string uiName in new[] { "StoreSword_R", "StoreGun_L", "GrabGun_L", "BackSlotInputItem", "LeftHipSlotOutputItem" })
        {
            var pkt = SemanticAnalyzer.SynthesizePacket(uiName);
            Assert.Equal(LH_BusID.UiFeedback, pkt.bus_id);
            Assert.True((pkt.flags & LH_Flags.SuppressEms) != 0, $"{uiName} must suppress EMS");
            Assert.True(pkt.energy <= 0.45f, $"{uiName} should be subtle UI click, got {pkt.energy}");
        }

        // Wyjątek: ZombieGrab to atak przeciwnika, NIE lekki klik ekwipunku!
        var zombieGrab = SemanticAnalyzer.SynthesizePacket("ZombieGrab_mrse");
        Assert.Equal(LH_BusID.CriticalImpact, zombieGrab.bus_id);
    }

    [Fact]
    public void SemanticAnalyzerV2_ResolvesConflicts_FireExplosion_AndContextualBite()
    {
        var fireExp = SemanticAnalyzer.SynthesizeFromName("FireExplosion");
        Assert.Equal("CRITICAL_IMPACT", fireExp.Metadata.TargetBus);
        Assert.Equal(2, fireExp.Layers.Count);

        // ZombieBiteChest -> Tors, BEZ fałszywego Headshot
        var biteChest = SemanticAnalyzer.SynthesizePacket("ZombieBiteChest");
        Assert.Equal(LH_BusID.CriticalImpact, biteChest.bus_id);
        Assert.Equal(LH_ZoneHint.Torso, biteChest.zone_hint);
        Assert.True((biteChest.flags & LH_Flags.Headshot) == 0);

        // BiteArm_L -> ArmLeft, BEZ fałszywego Headshot
        var biteArm = SemanticAnalyzer.SynthesizePacket("BiteArm_L");
        Assert.Equal(LH_ZoneHint.ArmLeft, biteArm.zone_hint);
        Assert.True((biteArm.flags & LH_Flags.Headshot) == 0);

        // Zombie_Bite_L (brak innej strefy) -> nadal Head + Headshot + lewa strona
        var zombieBiteL = SemanticAnalyzer.SynthesizePacket("Zombie_Bite_L");
        Assert.Equal(LH_ZoneHint.Head, zombieBiteL.zone_hint);
        Assert.True((zombieBiteL.flags & LH_Flags.Headshot) != 0);
        Assert.True(zombieBiteL.entry_pos_x < 0f);
    }

    [Fact]
    public void SemanticAnalyzerV2_SupportsTorsoVerticalY_FrontBackSuffixes_AndLateralFlanks()
    {
        var bellyExp = SemanticAnalyzer.SynthesizePacket("ExplosionBelly");
        Assert.True(bellyExp.entry_pos_y <= -0.35f, $"Expected belly Y <= -0.35, got {bellyExp.entry_pos_y}");
        Assert.True(bellyExp.entry_pos_z > 0f);

        var shoulderStore = SemanticAnalyzer.SynthesizePacket("StoreShoulder_R");
        Assert.True(shoulderStore.entry_pos_y >= 0.55f, $"Expected shoulder Y >= 0.55, got {shoulderStore.entry_pos_y}");
        Assert.True(shoulderStore.entry_pos_x > 0f);

        var hipSlot = SemanticAnalyzer.SynthesizePacket("LeftHipSlotOutputItem");
        Assert.True(hipSlot.entry_pos_y <= -0.65f, $"Expected hip Y <= -0.65, got {hipSlot.entry_pos_y}");
        Assert.True(hipSlot.entry_pos_x < 0f);

        var headshotBack = SemanticAnalyzer.SynthesizePacket("Headshot_B");
        var headshotFront = SemanticAnalyzer.SynthesizePacket("Headshot_F");
        Assert.True(headshotBack.entry_pos_z < 0f);
        Assert.True(headshotFront.entry_pos_z > 0f);

        var flankHit = SemanticAnalyzer.SynthesizePacket("RibHit_R");
        Assert.Equal(LH_ZoneHint.Torso, flankHit.zone_hint);
        Assert.True(flankHit.entry_pos_x > 0.70f && MathF.Abs(flankHit.entry_pos_z) < 0.25f);
    }

    [Fact]
    public void SemanticAnalyzerV2_DualWieldBoth_EmitsSymmetricLeftAndRightLayers()
    {
        var recoilBoth = SemanticAnalyzer.SynthesizeFromName("Recoil_both");
        Assert.Equal("WEAPON_RECOIL", recoilBoth.Metadata.TargetBus);
        Assert.Equal(2, recoilBoth.Layers.Count);

        var frames = LhfxAssetRegistry.EvaluateAssetToScheduledAdsrFrames(recoilBoth);
        Assert.Equal(2, frames.Count);
        Assert.True(frames[0].Packet.entry_pos_x < -1.0f);
        Assert.True(frames[1].Packet.entry_pos_x > 1.0f);
    }

    [Fact]
    public void SemanticAnalyzerV2_GeneratesMultiLayerPatterns_HeartBeatLubDub_AndSlashTrajectory()
    {
        var heartBeat = SemanticAnalyzer.SynthesizeFromName("HeartBeat");
        Assert.Equal("PLAYER_VITALS", heartBeat.Metadata.TargetBus);
        Assert.Equal(2, heartBeat.Layers.Count);
        Assert.Equal(0f, heartBeat.Layers[0].TimeOffsetMs);
        Assert.True(heartBeat.Layers[1].TimeOffsetMs >= 120f);

        var hbFrames = LhfxAssetRegistry.EvaluateAssetToScheduledAdsrFrames(heartBeat);
        Assert.All(hbFrames, f => Assert.True((f.Packet.flags & LH_Flags.SuppressEms) != 0));
        Assert.True(hbFrames[0].Packet.entry_pos_x < 0f); // lewa pierś

        var slash = SemanticAnalyzer.SynthesizeFromName("SwordSlash");
        Assert.Equal("CRITICAL_IMPACT", slash.Metadata.TargetBus);
        Assert.Equal(3, slash.Layers.Count);
        var slashFrames = LhfxAssetRegistry.EvaluateAssetToScheduledAdsrFrames(slash);
        Assert.True(slashFrames[0].StartDelayMs < slashFrames[1].StartDelayMs);
        Assert.True(slashFrames[1].StartDelayMs < slashFrames[2].StartDelayMs);
        Assert.NotEqual(slashFrames[0].Packet.entry_pos_x, slashFrames[2].Packet.entry_pos_x);
    }

    [Fact]
    public void SemanticAnalyzerV2_WeaponCalibersAndConsciousEmsFlags()
    {
        // Shotgun: ciężki kaliber + kopniak w bark + EMS dozwolony na warstwie głównej
        var shotgun = SemanticAnalyzer.SynthesizeFromName("RightHandShotgunShoot");
        Assert.Equal("WEAPON_RECOIL", shotgun.Metadata.TargetBus);
        Assert.True(shotgun.Layers.Count >= 2);
        var shotgunFrames = LhfxAssetRegistry.EvaluateAssetToScheduledAdsrFrames(shotgun);
        Assert.True((shotgunFrames[0].Packet.flags & LH_Flags.SuppressEms) == 0);
        Assert.Equal(LH_ZoneHint.HandRight, shotgunFrames[0].Packet.zone_hint);

        // SMG: krótki i zwinny odrzut (< 40 ms)
        var smg = SemanticAnalyzer.SynthesizePacket("LeftHandSMGShoot");
        Assert.Equal(LH_ZoneHint.HandLeft, smg.zone_hint);
        Assert.True(smg.decay_ms <= 40f);
        Assert.True((smg.flags & LH_Flags.SuppressEms) == 0);

        // ElectricShock: dedykowana warstwa EMS -> PreferEms
        var shockPkt = SemanticAnalyzer.SynthesizePacket("ElectricShock");
        Assert.True((shockPkt.flags & LH_Flags.PreferEms) != 0);

        // Eating / Healing: zawsze SuppressEms
        var eating = SemanticAnalyzer.SynthesizePacket("Eating");
        Assert.True((eating.flags & LH_Flags.SuppressEms) != 0);
    }

    [Fact]
    public void SemanticAnalyzerV2_CachesSynthesizedAssetsDeterministically()
    {
        SemanticAnalyzer.ClearCache();
        var a = SemanticAnalyzer.SynthesizeFromName("RightHandPistolShoot");
        var b = SemanticAnalyzer.SynthesizeFromName("  righthandpistolshoot  ");
        Assert.Same(a, b);
    }
}
