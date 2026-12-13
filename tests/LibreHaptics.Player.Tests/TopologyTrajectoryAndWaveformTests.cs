using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Ballistics;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Loom.Waveforms;

namespace LibreHaptics.Player.Tests;

public sealed class TopologyTrajectoryAndWaveformTests
{
    [Fact]
    public void HardwareTopologies_DeviceTopologiesAndPresetsAreIdenticalSingleSourceOfTruth()
    {
        static void AssertTopologyMatches(
            IReadOnlyList<ActuatorDefinition> expected,
            IReadOnlyList<ActuatorDefinition> actual)
        {
            Assert.Equal(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Index, actual[i].Index);
                Assert.Equal(expected[i].HardwareId, actual[i].HardwareId);
                Assert.Equal(expected[i].Name, actual[i].Name);
                Assert.Equal(expected[i].PositionTcs.X, actual[i].PositionTcs.X, 4);
                Assert.Equal(expected[i].PositionTcs.Y, actual[i].PositionTcs.Y, 4);
                Assert.Equal(expected[i].PositionTcs.Z, actual[i].PositionTcs.Z, 4);
                Assert.Equal(expected[i].Zone, actual[i].Zone);
                Assert.Equal(expected[i].IsFront, actual[i].IsFront);
                Assert.Equal(expected[i].IsEms, actual[i].IsEms);
            }
        }

        AssertTopologyMatches(HardwareTopologyPresets.CreateBhapticsX40(), DeviceTopologies.CreateBhapticsX40());
        AssertTopologyMatches(HardwareTopologyPresets.CreateBhapticsX16(), DeviceTopologies.CreateBhapticsX16());
        AssertTopologyMatches(HardwareTopologyPresets.CreateOwoSkin(), DeviceTopologies.CreateOwoSkin10());
        AssertTopologyMatches(HardwareTopologyPresets.CreateTrueGearVest(), DeviceTopologies.CreateTrueGearVest());
        AssertTopologyMatches(HardwareTopologyPresets.CreateBhapticsTactal(), DeviceTopologies.CreateBhapticsTactal());
        AssertTopologyMatches(HardwareTopologyPresets.CreateBhapticsTactosyArm(true), DeviceTopologies.CreateBhapticsTactosyArm(true));
        AssertTopologyMatches(HardwareTopologyPresets.CreateBhapticsTactosyArm(false), DeviceTopologies.CreateBhapticsTactosyArm(false));
        AssertTopologyMatches(HardwareTopologyPresets.CreateBhapticsTactosy2Arm(true), DeviceTopologies.CreateBhapticsTactosy2Arm(true));
        AssertTopologyMatches(HardwareTopologyPresets.CreateBhapticsTactosy2Arm(false), DeviceTopologies.CreateBhapticsTactosy2Arm(false));

        // Check canonical ABI v1.1 §5/§6 coordinates
        var owo = HardwareTopologyPresets.CreateOwoSkin();
        for (int i = 0; i < 10; i++)
        {
            var (pos, zone) = TcsCoordinateSystem.GetOwoMuscleCoordinates(i);
            Assert.Equal(pos.ToSystemVector3(), owo[i].PositionTcs);
            Assert.Equal(zone, owo[i].Zone);
        }

        var tg = HardwareTopologyPresets.CreateTrueGearVest();
        Assert.Equal(new Vector3(-1.40f, 0.35f, 0.25f), tg[40].PositionTcs);
        Assert.Equal(new Vector3(1.40f, 0.35f, 0.25f), tg[41].PositionTcs);

        var tactal = HardwareTopologyPresets.CreateBhapticsTactal();
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal(HardwareTopologyPresets.TactalColsX[i], tactal[i].PositionTcs.X, 4);
            Assert.Equal(1.35f, tactal[i].PositionTcs.Y, 4);
            Assert.Equal(1.0f, tactal[i].PositionTcs.Z, 4);
        }

        // Legacy converters map 4x5 columns strictly onto canonical [-0.75, -0.25, 0.25, 0.75] (never +-0.90)
        for (int col = 0; col < 4; col++)
        {
            string tactJson = $$"""
            {
              "project": {
                "tracks": [
                  {
                    "name": "VestFront",
                    "effects": [
                      {
                        "modes": "DOT_MODE",
                        "layout": "VestFront",
                        "effects": [ { "index": {{col}}, "intensity": 100 } ]
                      }
                    ]
                  }
                ]
              }
            }
            """;
            var tactAsset = TactToLhfxConverter.Convert(tactJson, $"tact_c{col}");
            Assert.NotNull(tactAsset.Spatial.DefaultPosition);
            Assert.Equal(HardwareTopologyPresets.Torso4x5ColsX[col], tactAsset.Spatial.DefaultPosition!.X, 4);
            Assert.Equal(0.80f, tactAsset.Spatial.DefaultPosition.Y, 4);

            string tgJson = $$"""
            {
              "name": "tg_c{{col}}",
              "tracks": [
                {
                  "action_type": 0,
                  "start_time": 0,
                  "end_time": 100,
                  "start_intensity": 80,
                  "end_intensity": 80,
                  "intensity_mode": "Const",
                  "index": [{{col}}]
                }
              ]
            }
            """;
            var tgAsset = TrueGearEffAssetConverter.Convert(tgJson, $"tg_c{col}");
            Assert.NotNull(tgAsset.Spatial.DefaultPosition);
            Assert.Equal(HardwareTopologyPresets.Torso4x5ColsX[col], tgAsset.Spatial.DefaultPosition!.X, 4);
            Assert.Equal(0.80f, tgAsset.Spatial.DefaultPosition.Y, 4);
        }
    }

    [Fact]
    public void BallisticPenetration_CreatePenetrationAndLegacyC1RegressionSafety()
    {
        Assert.Equal(64, Marshal.SizeOf<LH_EventPacket>());

        var c2 = LH_EventPacket.CreatePenetration(
            entryPosition: new Vector3(0f, 0.20f, 1.0f),
            exitDirection: new Vector3(0f, 0f, -2.5f),
            penetrationDepth: 0.90f,
            exitEnergy: 0.80f,
            spreadRadius: 0.16f);

        Assert.True((c2.flags & LH_Flags.Penetration) != 0);
        Assert.Equal(LH_PayloadType.Parametric, c2.payload_type);
        Assert.True(BallisticTrajectorySolver.IsValidBallisticTrajectoryPacket(in c2));

        // Verify bytes 0x38..0x3F are zeroed strictly per ABI v1.1 C.2
        byte[] raw = new byte[LH_EventPacket.PacketSizeBytes];
        MemoryMarshal.Write(raw, in c2);
        for (int b = 0x38; b <= 0x3F; b++)
        {
            Assert.Equal((byte)0, raw[b]);
        }

        // Legacy C.1 packet that mistakenly sets LH_Flags.Penetration (e.g. older VR mods)
        var cleanC1 = LH_EventPacket.CreateKinetic(
            position: new Vector3(-0.25f, 0.40f, 1.0f),
            energy: 0.85f,
            sharpness: 0.80f,
            baseFreqHz: 120f,
            decayMs: 80f,
            spreadRadius: 0.35f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.ActiveBraking,
            effectHash: 0x12345678u);

        var legacyC1 = cleanC1;
        legacyC1.flags |= LH_Flags.Penetration;

        Assert.False(BallisticTrajectorySolver.IsValidBallisticTrajectoryPacket(in legacyC1));

        using var cleanEngine = new LoomLiteEngine();
        using var cleanMock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        cleanMock.Initialize();
        cleanEngine.RegisterBridge(cleanMock);

        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        mock.Initialize();
        engine.RegisterBridge(mock);

        cleanEngine.EnqueuePacket(in cleanC1);
        engine.EnqueuePacket(in legacyC1);
        cleanEngine.ProcessTick(3.5);
        engine.ProcessTick(3.5);
        Assert.Equal(1, engine.ActiveVoiceCount);

        float frontPeak = mock.LastFrame!.Gains.Take(20).Max();
        float backPeak = mock.LastFrame.Gains.Skip(20).Take(20).Max();
        Assert.True(frontPeak > 0.70f, $"Expected preserved C.1 front energy > 0.70, got {frontPeak}");
        Assert.Equal(0f, backPeak, 4);
        for (int i = 0; i < 40; i++)
        {
            Assert.Equal(cleanMock.LastFrame!.Gains[i], mock.LastFrame.Gains[i], 5);
        }

        // Advance past ballistic travel time (~50 ms): NO spurious second exit voice should appear
        for (int t = 0; t < 25; t++)
        {
            engine.ProcessTick(2.0);
            Assert.Equal(0f, mock.LastFrame.Gains.Skip(20).Take(20).Max(), 4);
        }
    }

    [Fact]
    public void BallisticPenetration_ThroughShotObliqueAndShallowPlayCorrectlyInEngine()
    {
        var x40 = DeviceTopologies.CreateBhapticsX40();

        // 1. Deep straight through-body penetration (entry front -> delayed wider cavitation exit on back)
        {
            using var engine = new LoomLiteEngine();
            using var mock = new MockHardwareBridge(x40, SupportedModalities.Vibration);
            mock.Initialize();
            engine.RegisterBridge(mock);

            var throughShot = LH_EventPacket.CreatePenetration(
                entryPosition: new Vector3(0f, 0.20f, 1.0f),
                exitDirection: new Vector3(0f, 0f, -1.0f),
                penetrationDepth: 0.90f,
                exitEnergy: 0.80f,
                spreadRadius: 0.16f);

            engine.EnqueuePacket(in throughShot);
            engine.ProcessTick(2.0);

            int entryActiveMotors = mock.LastFrame!.Gains.Count(g => g > 0.05f);
            float frontAtEntry = mock.LastFrame.Gains.Take(20).Max();
            float backAtEntry = mock.LastFrame.Gains.Skip(20).Take(20).Max();
            Assert.True(frontAtEntry > 0.35f, $"Entry impact must fire immediately on front, got {frontAtEntry}");
            Assert.Equal(0f, backAtEntry, 4);

            // Travel delay for depth 0.90 is 20 + 35*0.9 = 51.5 ms -> verify exit waits past 40 ms then hits ~52-56 ms
            float maxBackBeforeDelay = 0f;
            for (int step = 0; step < 19; step++) // up to t = 40 ms
            {
                engine.ProcessTick(2.0);
                maxBackBeforeDelay = MathF.Max(maxBackBeforeDelay, mock.LastFrame.Gains.Skip(20).Take(20).Max());
            }
            Assert.Equal(0f, maxBackBeforeDelay, 4);

            float maxBackAfterDelay = 0f;
            int maxExitBackActiveMotors = 0;
            for (int step = 0; step < 12; step++) // t = 42..64 ms
            {
                engine.ProcessTick(2.0);
                float back = mock.LastFrame.Gains.Skip(20).Take(20).Max();
                int activeBack = mock.LastFrame.Gains.Skip(20).Take(20).Count(g => g > 0.05f);
                if (back > maxBackAfterDelay) maxBackAfterDelay = back;
                if (activeBack > maxExitBackActiveMotors) maxExitBackActiveMotors = activeBack;
            }
            Assert.True(maxBackAfterDelay > 0.35f, $"Delayed exit wave must hit back strongly, got {maxBackAfterDelay}");
            Assert.True(maxExitBackActiveMotors >= entryActiveMotors,
                $"Wider cavitation exit ({maxExitBackActiveMotors}) should span >= entry ({entryActiveMotors})");
        }

        // 2. Oblique trajectory: negative exit_dir.Z must remain intact and shift exit point to right upper flank/back
        {
            Vector3 obliqueExit = BallisticTrajectorySolver.ComputeTorsoExitPoint(
                new Vector3(-0.25f, 0.0f, 1.0f),
                new Vector3(0.50f, 0.20f, -0.84f));
            Assert.True(obliqueExit.X > 0.50f && obliqueExit.Y > 0.15f && obliqueExit.Z < 0f,
                $"Expected oblique exit on right upper rear, got {obliqueExit}");

            using var engine = new LoomLiteEngine();
            using var mock = new MockHardwareBridge(x40, SupportedModalities.Vibration);
            mock.Initialize();
            engine.RegisterBridge(mock);

            var obliqueShot = LH_EventPacket.CreatePenetration(
                entryPosition: new Vector3(-0.25f, 0.0f, 1.0f),
                exitDirection: new Vector3(0.50f, 0.20f, -0.84f),
                penetrationDepth: 0.90f,
                exitEnergy: 0.85f,
                spreadRadius: 0.20f);
            engine.EnqueuePacket(in obliqueShot);

            // Step to t = 55 ms (exit peak)
            for (int i = 0; i < 11; i++) engine.ProcessTick(5.0);

            float rightExitMax = Enumerable.Range(0, 40)
                .Where(i => x40[i].PositionTcs.X >= 0.25f && !x40[i].IsFront)
                .Max(i => mock.LastFrame!.Gains[i]);
            float leftExitMax = Enumerable.Range(0, 40)
                .Where(i => x40[i].PositionTcs.X <= -0.25f && !x40[i].IsFront)
                .Max(i => mock.LastFrame!.Gains[i]);
            Assert.True(rightExitMax > leftExitMax + 0.15f,
                $"Oblique shot to (+0.50, +0.20, -0.84) must favor right rear ({rightExitMax}) over left rear ({leftExitMax})");
        }

        // 3. Shallow penetration (depth = 0.25 < 0.45): stops inside body armor, never triggers rear exit
        {
            using var engine = new LoomLiteEngine();
            using var mock = new MockHardwareBridge(x40, SupportedModalities.Vibration);
            mock.Initialize();
            engine.RegisterBridge(mock);

            var shallow = LH_EventPacket.CreatePenetration(
                entryPosition: new Vector3(0f, 0.20f, 1.0f),
                exitDirection: new Vector3(0f, 0f, -1.0f),
                penetrationDepth: 0.25f,
                exitEnergy: 0.80f,
                spreadRadius: 0.16f);
            engine.EnqueuePacket(in shallow);

            float maxBack = 0f;
            float maxFront = 0f;
            for (int step = 0; step < 35; step++) // 0..70 ms
            {
                engine.ProcessTick(2.0);
                maxFront = MathF.Max(maxFront, mock.LastFrame!.Gains.Take(20).Max());
                maxBack = MathF.Max(maxBack, mock.LastFrame.Gains.Skip(20).Take(20).Max());
            }
            Assert.True(maxFront > 0.35f);
            Assert.Equal(0f, maxBack, 4);
        }
    }

    [Fact]
    public void TargetDisplayTimeNs_SchedulesExactDelayAndIgnoresAlienEpochAndPcmStream()
    {
        ulong nowNs = 1_000_000_000_000UL;
        using var engine = new LoomLiteEngine(monotonicClockNsProvider: () => nowNs);
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        mock.Initialize();
        engine.RegisterBridge(mock);

        // 1. Scheduled +40 ms future packet waits 40 ms then plays
        var scheduled = LH_EventPacket.CreateKinetic(
            new Vector3(-0.25f, 0.40f, 1.0f),
            energy: 0.80f, sharpness: 1.0f, baseFreqHz: 150f, decayMs: 60f, spreadRadius: 0.25f);
        scheduled.target_display_time_ns = nowNs + 40_000_000UL;
        engine.EnqueuePacket(in scheduled);

        engine.ProcessTick(20.0);
        Assert.Equal(0f, mock.LastFrame!.Gains.Max(), 4);
        engine.ProcessTick(15.0); // 35 ms < 40 ms
        Assert.Equal(0f, mock.LastFrame.Gains.Max(), 4);
        engine.ProcessTick(6.0);  // 41 ms >= 40 ms
        Assert.True(mock.LastFrame.Gains.Max() > 0.50f);

        // 2. Foreign epoch (+5000 ms > MaxTargetDisplayHorizonMs) and past timestamps play immediately
        engine.StopAllVoices();
        var alienEpoch = LH_EventPacket.CreateKinetic(
            new Vector3(-0.25f, 0.40f, 1.0f),
            energy: 0.80f, sharpness: 1.0f, baseFreqHz: 150f, decayMs: 60f, spreadRadius: 0.25f);
        alienEpoch.target_display_time_ns = nowNs + 5_000_000_000UL;
        engine.EnqueuePacket(in alienEpoch);
        engine.ProcessTick(1.0);
        Assert.True(mock.LastFrame.Gains.Max() > 0.50f);

        engine.StopAllVoices();
        var pastTs = LH_EventPacket.CreateKinetic(
            new Vector3(-0.25f, 0.40f, 1.0f),
            energy: 0.80f, sharpness: 1.0f, baseFreqHz: 150f, decayMs: 60f, spreadRadius: 0.25f);
        pastTs.target_display_time_ns = nowNs - 10_000_000UL;
        engine.EnqueuePacket(in pastTs);
        engine.ProcessTick(1.0);
        Assert.True(mock.LastFrame.Gains.Max() > 0.50f);

        // 3. PcmStream packet with raw uint pcm_offset bytes must never spawn a bogus-energy voice
        engine.StopAllVoices();
        var pcm = new LH_EventPacket
        {
            payload_type = LH_PayloadType.PcmStream,
            bus_id = LH_BusID.CriticalImpact,
            zone_hint = LH_ZoneHint.Torso,
            entry_pos_z = 1.0f,
            spread_radius = 0.40f,
            pcm_offset = 0x7F001234u,
            sample_count = 512,
            sample_rate = 2000,
            bit_depth = 16,
            channels = 1
        };
        engine.EnqueuePacket(in pcm);
        engine.ProcessTick(2.0);
        Assert.Equal(0, engine.ActiveVoiceCount);
        Assert.Equal(0f, mock.LastFrame.Gains.Max(), 4);
    }

    [Fact]
    public void WaveTextureModulation_RespectsBridgeBandwidthChirpsAndNeverTouchesEms()
    {
        // 1. Concrete HAL bridges report Nyquist-safe MaxTextureModulationHz limits
        var dummyScanner = new V3FakeBleScanner();
        var dummyTransport = new V3FakeBleGattTransport();
        using var tgBle = new TrueGearBleBridge(dummyTransport, dummyScanner);
        using var bhBle = new BhapticsBleBridge(dummyTransport, dummyScanner, BhapticsDeviceModel.TactSuitX40);
        using var diyUdp = new DiyUdpBridge(IPAddress.Loopback.ToString(), 19901);
        Assert.Equal(0f, tgBle.MaxTextureModulationHz);
        Assert.Equal(14f, bhBle.MaxTextureModulationHz);
        Assert.Equal(12f, diyUdp.MaxTextureModulationHz);

        // Capability-aware default property on IHardwareBridge gives 250 Hz for SupportsBraking == true and 0 Hz for false
        IHardwareBridge brakingDefaultBridge = new V3DefaultCapabilitySpyBridge(DeviceTopologies.CreateBhapticsX40(), ActuatorLatencyProfile.Vcm);
        IHardwareBridge nonBrakingDefaultBridge = new V3DefaultCapabilitySpyBridge(DeviceTopologies.CreateBhapticsX40(), ActuatorLatencyProfile.Erm);
        Assert.Equal(250f, brakingDefaultBridge.MaxTextureModulationHz);
        Assert.Equal(0f, nonBrakingDefaultBridge.MaxTextureModulationHz);

        // 2. When maxModulationHz == 0 (e.g. TrueGear BLE), WaveTextureModulator returns 1.0f across all shapes
        foreach (LH_WaveShape shape in Enum.GetValues<LH_WaveShape>())
        {
            float m = WaveTextureModulator.EvaluateMultiplier(
                shape, baseFreqHz: 180f, freqGlideHz: -60f,
                ageMs: 90f, totalDurationMs: 250f, attackMs: 2f,
                maxModulationHz: 0f, voiceSeed: 42u);
            Assert.Equal(1.0f, m, 5);
        }

        // 3. On bHaptics-band bridge (14 Hz), Square and Noise (decay=200 ms) visibly modulate post-attack
        // while Sine stays flat (1.0f) and short impulses (decay=40 ms) stay unmodulated
        float SampleMinRatioAgainstSine(LH_WaveShape testedShape, float decayMs)
        {
            using var engSine = new LoomLiteEngine();
            using var engShape = new LoomLiteEngine();
            using var spySine = new V3TextureSpyBridge(DeviceTopologies.CreateBhapticsX40(), ActuatorLatencyProfile.Erm, maxModHz: 14f);
            using var spyShape = new V3TextureSpyBridge(DeviceTopologies.CreateBhapticsX40(), ActuatorLatencyProfile.Erm, maxModHz: 14f);
            spySine.Initialize();
            spyShape.Initialize();
            engSine.RegisterBridge(spySine);
            engShape.RegisterBridge(spyShape);

            var pSine = LH_EventPacket.CreateKinetic(new Vector3(-0.25f, 0.40f, 1.0f), 0.70f, 0.90f, 260f, decayMs, 0.25f);
            pSine.sequence_id = 7;
            pSine.wave_shape = LH_WaveShape.Sine;

            var pShape = pSine;
            pShape.wave_shape = testedShape;

            engSine.EnqueuePacket(in pSine);
            engShape.EnqueuePacket(in pShape);

            float minRatio = 1.0f;
            int ticks = (int)(decayMs / 5.0f);
            for (int t = 1; t <= ticks; t++)
            {
                engSine.ProcessTick(5.0);
                engShape.ProcessTick(5.0);
                double elapsed = t * 5.0;
                if (elapsed >= 15.0 && elapsed <= decayMs * 0.85)
                {
                    float gSine = spySine.LastGains[5];
                    float gShape = spyShape.LastGains[5];
                    if (gSine > 0.05f)
                    {
                        float ratio = gShape / gSine;
                        Assert.True(ratio <= 1.0001f, $"Texture modulation must stay <= 1.0 (got ratio {ratio})");
                        if (ratio < minRatio) minRatio = ratio;
                    }
                }
            }
            return minRatio;
        }

        float squareMinRatio = SampleMinRatioAgainstSine(LH_WaveShape.Square, 200f);
        float noiseMinRatio = SampleMinRatioAgainstSine(LH_WaveShape.Noise, 200f);
        float shortSquareMinRatio = SampleMinRatioAgainstSine(LH_WaveShape.Square, 40f);
        Assert.True(squareMinRatio < 0.80f, $"Square modulation on 14 Hz bridge should dip < 0.80, got {squareMinRatio}");
        Assert.True(noiseMinRatio < 0.85f, $"Noise modulation on 14 Hz bridge should visibly dip (< 0.85), got {noiseMinRatio}");
        Assert.Equal(1.0f, shortSquareMinRatio, 3);

        // 4. Positive freq_glide_hz increases Square cycle density in the second half of a voice
        int CountSquareTransitions(float glideHz)
        {
            int transitions = 0;
            bool prevHigh = true;
            for (int ms = 25; ms <= 380; ms += 5)
            {
                float m = WaveTextureModulator.EvaluateMultiplier(
                    LH_WaveShape.Square, baseFreqHz: 20f, freqGlideHz: glideHz,
                    ageMs: ms, totalDurationMs: 400f, attackMs: 2f,
                    maxModulationHz: 14f, voiceSeed: 1u);
                bool isHigh = m > 0.90f;
                if (isHigh != prevHigh)
                {
                    transitions++;
                    prevHigh = isHigh;
                }
            }
            return transitions;
        }

        int transitionsFlat = CountSquareTransitions(0f);
        int transitionsChirpUp = CountSquareTransitions(+280f);
        Assert.True(transitionsChirpUp > transitionsFlat,
            $"Positive freq_glide_hz (+280 Hz) must increase modulation cycles ({transitionsChirpUp} > {transitionsFlat})");

        // 5. VibroFrameHints carries DominantWaveShape and DominantFreqGlideHz (and through PeakHoldFrameLatch)
        using var vcmEngine = new LoomLiteEngine();
        using var vcmSpy = new V3TextureSpyBridge(DeviceTopologies.CreateBhapticsX40(), ActuatorLatencyProfile.Vcm);
        vcmSpy.Initialize();
        vcmEngine.RegisterBridge(vcmSpy);

        var vcmPacket = LH_EventPacket.CreateKinetic(new Vector3(-0.25f, 0.40f, 1.0f), 0.75f, 0.90f, 160f, 180f, 0.25f);
        vcmPacket.wave_shape = LH_WaveShape.Triangle;
        vcmPacket.freq_glide_hz = -45f;
        vcmEngine.EnqueuePacket(in vcmPacket);
        vcmEngine.ProcessTick(20.0);

        Assert.Equal(LH_WaveShape.Triangle, vcmSpy.LastHints.DominantWaveShape);
        Assert.Equal(-45f, vcmSpy.LastHints.DominantFreqGlideHz, 2);

        var latch = new PeakHoldFrameLatch(40, 12.0);
        latch.Latch(vcmSpy.LastGains, null, vcmSpy.LastHints);
        Assert.True(latch.TryConsumeReadyFrame(System.Diagnostics.Stopwatch.GetTimestamp(), new float[40], out _, out var latchedHints, out _));
        Assert.Equal(LH_WaveShape.Triangle, latchedHints.DominantWaveShape);
        Assert.Equal(-45f, latchedHints.DominantFreqGlideHz, 2);

        // 6. Texture modulation NEVER alters IsEms gains or EmsFrameParameters (even on SupportsBraking == true EMS spy)
        using var emsEngine = new LoomLiteEngine();
        using var owoSine = new V3TextureSpyBridge(DeviceTopologies.CreateOwoSkin10(), ActuatorLatencyProfile.Vcm, modalities: SupportedModalities.EMS, maxModHz: 250f);
        using var tgBrakingSquare = new V3TextureSpyBridge(DeviceTopologies.CreateTrueGearVest(), ActuatorLatencyProfile.Vcm, modalities: SupportedModalities.Vibration | SupportedModalities.EMS, maxModHz: 250f);
        owoSine.Initialize();
        tgBrakingSquare.Initialize();
        emsEngine.RegisterBridge(owoSine);
        emsEngine.RegisterBridge(tgBrakingSquare);

        using var emsBaselineEngine = new LoomLiteEngine();
        using var owoBaseline = new V3TextureSpyBridge(DeviceTopologies.CreateOwoSkin10(), ActuatorLatencyProfile.Vcm, modalities: SupportedModalities.EMS, maxModHz: 250f);
        using var tgBaseline = new V3TextureSpyBridge(DeviceTopologies.CreateTrueGearVest(), ActuatorLatencyProfile.Vcm, modalities: SupportedModalities.Vibration | SupportedModalities.EMS, maxModHz: 250f);
        owoBaseline.Initialize();
        tgBaseline.Initialize();
        emsBaselineEngine.RegisterBridge(owoBaseline);
        emsBaselineEngine.RegisterBridge(tgBaseline);

        var emsSinePkt = LH_EventPacket.CreateKinetic(
            new Vector3(1.40f, 0.35f, 0.25f), 0.70f, 0.90f, 120f, 200f, 0.25f,
            LH_BusID.WeaponRecoil, LH_ZoneHint.ArmRight, LH_Flags.PreferEms);
        emsSinePkt.wave_shape = LH_WaveShape.Sine;
        var emsSquarePkt = emsSinePkt;
        emsSquarePkt.wave_shape = LH_WaveShape.Square;

        emsBaselineEngine.EnqueuePacket(in emsSinePkt);
        emsEngine.EnqueuePacket(in emsSquarePkt);

        for (int t = 0; t < 15; t++)
        {
            emsBaselineEngine.ProcessTick(10.0);
            emsEngine.ProcessTick(10.0);
            for (int m = 0; m < 10; m++)
            {
                Assert.Equal(owoBaseline.LastGains[m], owoSine.LastGains[m], 4);
            }
            Assert.Equal(tgBaseline.LastGains[40], tgBrakingSquare.LastGains[40], 4);
            Assert.Equal(tgBaseline.LastGains[41], tgBrakingSquare.LastGains[41], 4);
            Assert.Equal(tgBaseline.LastEms?.MaxCurrentMa, tgBrakingSquare.LastEms?.MaxCurrentMa);
        }
    }

    private sealed class V3DefaultCapabilitySpyBridge : IHardwareBridge
    {
        private readonly IReadOnlyList<ActuatorDefinition> _topology;
        private readonly ActuatorLatencyProfile _profile;

        public V3DefaultCapabilitySpyBridge(IReadOnlyList<ActuatorDefinition> topology, ActuatorLatencyProfile profile)
        {
            _topology = topology;
            _profile = profile;
        }

        public string BridgeId => "v3.default.spy";
        public string DeviceName => "V3 Default Capability Spy";
        public SupportedModalities Modalities => SupportedModalities.Vibration;
        public bool IsConnected => true;
        public byte BatteryLevelPct => 100;
        public ActuatorLatencyProfile GetLatencyProfile() => _profile;
        public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;
        public bool Initialize() => true;
        public void Shutdown() { }
        public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null) { }
        public void EmergencyStop() { }
        public void Dispose() { }
    }

    private sealed class V3TextureSpyBridge : IHardwareBridge
    {
        private readonly IReadOnlyList<ActuatorDefinition> _topology;
        private readonly ActuatorLatencyProfile _profile;
        private readonly SupportedModalities _modalities;
        private readonly float? _maxModHzOverride;

        public V3TextureSpyBridge(
            IReadOnlyList<ActuatorDefinition> topology,
            ActuatorLatencyProfile profile,
            SupportedModalities modalities = SupportedModalities.Vibration,
            float? maxModHz = null)
        {
            _topology = topology;
            _profile = profile;
            _modalities = modalities;
            _maxModHzOverride = maxModHz;
            LastGains = new float[topology.Count];
        }

        public string BridgeId => "v3.spy";
        public string DeviceName => "V3 Texture Spy";
        public SupportedModalities Modalities => _modalities;
        public bool IsConnected { get; private set; }
        public byte BatteryLevelPct => 100;
        public float[] LastGains { get; }
        public EmsFrameParameters? LastEms { get; private set; }
        public VibroFrameHints LastHints { get; private set; }

        public float MaxTextureModulationHz => _maxModHzOverride ?? (_profile.SupportsBraking ? 250f : 0f);
        public ActuatorLatencyProfile GetLatencyProfile() => _profile;
        public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;
        public bool Initialize() { IsConnected = true; return true; }
        public void Shutdown() { IsConnected = false; }
        public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
            => SubmitFrame(actuatorGains, ems, VibroFrameHints.Default);
        public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems, in VibroFrameHints hints)
        {
            int n = Math.Min(LastGains.Length, actuatorGains.Length);
            actuatorGains[..n].CopyTo(LastGains);
            LastEms = ems;
            LastHints = hints;
        }
        public void EmergencyStop() { }
        public void Dispose() => Shutdown();
    }

    private sealed class V3FakeBleScanner : IBleScanner
    {
        public bool IsScanning { get; private set; }
#pragma warning disable CS0067
        public event Action<DiscoveredBleDevice>? DeviceDiscovered;
        public event Action<bool>? ScanningStateChanged;
#pragma warning restore CS0067
        public Task StartScanAsync(Func<string, bool> nameFilter, int timeoutMs = 12000, CancellationToken ct = default) { IsScanning = true; return Task.CompletedTask; }
        public Task StopScanAsync() { IsScanning = false; return Task.CompletedTask; }
        public IReadOnlyList<DiscoveredBleDevice> GetKnownSystemDevices(Func<string, bool> nameFilter) => [];
        public void Dispose() => IsScanning = false;
    }

    private sealed class V3FakeBleGattTransport : IBleGattTransport
    {
        public bool IsConnected => false;
        public string? ConnectedAddress => null;
        public string? ConnectedName => null;
#pragma warning disable CS0067
        public event Action<bool>? ConnectionStateChanged;
        public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
        public event Action<string>? TransportError;
#pragma warning restore CS0067
        public Task<bool> ConnectAsync(string address, CancellationToken ct = default) => Task.FromResult(false);
        public Task DisconnectAsync() => Task.CompletedTask;
        public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid) => false;
        public Task<bool> WriteWithoutResponseAsync(Guid serviceUuid, Guid characteristicUuid, ReadOnlyMemory<byte> payload, CancellationToken ct = default) => Task.FromResult(false);
        public Task<byte[]?> ReadCharacteristicAsync(Guid serviceUuid, Guid characteristicUuid, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> EnableNotificationsAsync(Guid serviceUuid, Guid characteristicUuid, CancellationToken ct = default) => Task.FromResult(false);
        public void Dispose() { }
    }
}
