using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class HapticsQualityV2Tests
{
    [Fact]
    public void EnvelopeCalculator_ExponentialDecayK3_HasExactConvexShapeAndContinuity()
    {
        // Decay with sustain = 0 and curve = ExponentialDecay (k = 3.0)
        // u = 0.00 -> 1.000, 0.25 -> ~0.445, 0.50 -> ~0.182, 0.75 -> ~0.059, 1.00 -> 0.000
        const float attackMs = 0f;
        const float decayMs = 100f;
        const float sustain = 0f;
        const float releaseMs = 0f;

        float g00 = EnvelopeCalculator.CalculateAdsrGain(0f, attackMs, decayMs, sustain, releaseMs, EnvelopeCurveType.ExponentialDecay);
        float g25 = EnvelopeCalculator.CalculateAdsrGain(25f, attackMs, decayMs, sustain, releaseMs, EnvelopeCurveType.ExponentialDecay);
        float g50 = EnvelopeCalculator.CalculateAdsrGain(50f, attackMs, decayMs, sustain, releaseMs, EnvelopeCurveType.ExponentialDecay);
        float g75 = EnvelopeCalculator.CalculateAdsrGain(75f, attackMs, decayMs, sustain, releaseMs, EnvelopeCurveType.ExponentialDecay);
        float g100 = EnvelopeCalculator.CalculateAdsrGain(100f, attackMs, decayMs, sustain, releaseMs, EnvelopeCurveType.ExponentialDecay);

        Assert.Equal(1.000f, g00, 3);
        Assert.InRange(g25, 0.440f, 0.450f);
        Assert.InRange(g50, 0.177f, 0.187f);
        Assert.InRange(g75, 0.054f, 0.064f);
        Assert.Equal(0.000f, g100, 3);

        // Downward-convex: strictly decreasing and successive drops shrink
        Assert.True(g00 > g25 && g25 > g50 && g50 > g75 && g75 > g100);
        Assert.True((g00 - g25) > (g25 - g50) && (g25 - g50) > (g50 - g75));

        // Continuous Attack (0 -> 1) and Release (sustain -> 0)
        float a0 = EnvelopeCalculator.CalculateAdsrGain(0f, 40f, 60f, 0.50f, 40f, EnvelopeCurveType.ExponentialDecay);
        float aMid = EnvelopeCalculator.CalculateAdsrGain(20f, 40f, 60f, 0.50f, 40f, EnvelopeCurveType.ExponentialDecay);
        float aEnd = EnvelopeCalculator.CalculateAdsrGain(40f, 40f, 60f, 0.50f, 40f, EnvelopeCurveType.ExponentialDecay);
        float rStart = EnvelopeCalculator.CalculateAdsrGain(100f, 40f, 60f, 0.50f, 40f, EnvelopeCurveType.ExponentialDecay);
        float rMid = EnvelopeCalculator.CalculateAdsrGain(120f, 40f, 60f, 0.50f, 40f, EnvelopeCurveType.ExponentialDecay);
        float rEnd = EnvelopeCalculator.CalculateAdsrGain(140f, 40f, 60f, 0.50f, 40f, EnvelopeCurveType.ExponentialDecay);

        Assert.Equal(0.0f, a0, 3);
        Assert.InRange(aMid, 0.70f, 0.90f);
        Assert.Equal(1.0f, aEnd, 3);
        Assert.Equal(0.50f, rStart, 3);
        Assert.InRange(rMid, 0.05f, 0.15f);
        Assert.Equal(0.0f, rEnd, 3);
    }

    [Fact]
    public void EnvelopeCalculator_ExponentialRise_IsMirrorOfDecayAndParsesFromAsset()
    {
        // ExponentialRise progress = (exp(3u) - 1) / (exp(3) - 1): slow start, steep finish.
        // Attack 100 ms: u = 0.25 -> ~0.0585, 0.50 -> ~0.1824, 0.75 -> ~0.4447, 1.00 -> 1.0
        const float attackMs = 100f;
        float a00 = EnvelopeCalculator.CalculateAdsrGain(0f, attackMs, 1f, 1f, 0f, EnvelopeCurveType.ExponentialRise);
        float a25 = EnvelopeCalculator.CalculateAdsrGain(25f, attackMs, 1f, 1f, 0f, EnvelopeCurveType.ExponentialRise);
        float a50 = EnvelopeCalculator.CalculateAdsrGain(50f, attackMs, 1f, 1f, 0f, EnvelopeCurveType.ExponentialRise);
        float a75 = EnvelopeCalculator.CalculateAdsrGain(75f, attackMs, 1f, 1f, 0f, EnvelopeCurveType.ExponentialRise);
        float a100 = EnvelopeCalculator.CalculateAdsrGain(100f, attackMs, 1f, 1f, 0f, EnvelopeCurveType.ExponentialRise);

        Assert.Equal(0.0f, a00, 3);
        Assert.InRange(a25, 0.053f, 0.064f);
        Assert.InRange(a50, 0.177f, 0.188f);
        Assert.InRange(a75, 0.439f, 0.450f);
        Assert.Equal(1.0f, a100, 3);
        // Upward-convex: strictly increasing and successive gains grow
        Assert.True(a00 < a25 && a25 < a50 && a50 < a75 && a75 < a100);
        Assert.True((a25 - a00) < (a50 - a25) && (a50 - a25) < (a75 - a50));

        // Decay with sustain 0 falls slowly first, then abruptly (mirror of convex decay tail)
        float d25 = EnvelopeCalculator.CalculateAdsrGain(25f, 0f, 100f, 0f, 0f, EnvelopeCurveType.ExponentialRise);
        float d50 = EnvelopeCalculator.CalculateAdsrGain(50f, 0f, 100f, 0f, 0f, EnvelopeCurveType.ExponentialRise);
        float d100 = EnvelopeCalculator.CalculateAdsrGain(100f, 0f, 100f, 0f, 0f, EnvelopeCurveType.ExponentialRise);
        Assert.InRange(d25, 0.935f, 0.947f);
        Assert.InRange(d50, 0.812f, 0.823f);
        Assert.Equal(0.0f, d100, 3);

        // The .lhfx string round-trips through the parser (unknown names still fall back to decay)
        Assert.Equal(EnvelopeCurveType.ExponentialRise, EnvelopeCalculator.ParseCurveType("exponential_rise"));
        Assert.Equal(EnvelopeCurveType.ExponentialDecay, EnvelopeCalculator.ParseCurveType("exponential_decay"));
        Assert.Equal(EnvelopeCurveType.ExponentialDecay, EnvelopeCalculator.ParseCurveType("nonsense"));
    }

    [Fact]
    public void EnvelopeCalculator_AttackCurveIsIndependentFromFallCurve()
    {
        // linear rise + exponential decay fall
        float rise25 = EnvelopeCalculator.CalculateAdsrGain(25f, 100f, 100f, 0f, 0f, EnvelopeCurveType.ExponentialDecay, EnvelopeCurveType.Linear);
        float rise50 = EnvelopeCalculator.CalculateAdsrGain(50f, 100f, 100f, 0f, 0f, EnvelopeCurveType.ExponentialDecay, EnvelopeCurveType.Linear);
        Assert.Equal(0.25f, rise25, 3);
        Assert.Equal(0.50f, rise50, 3);

        // fall still follows curve_type (exponential decay), not the attack curve
        float fall50 = EnvelopeCalculator.CalculateAdsrGain(150f, 100f, 100f, 0f, 0f, EnvelopeCurveType.ExponentialDecay, EnvelopeCurveType.Linear);
        Assert.InRange(fall50, 0.177f, 0.187f);

        // exponential_rise attack + exponential_decay fall: rise is convex, fall is the punch
        float swell25 = EnvelopeCalculator.CalculateAdsrGain(25f, 100f, 100f, 0f, 0f, EnvelopeCurveType.ExponentialDecay, EnvelopeCurveType.ExponentialRise);
        Assert.InRange(swell25, 0.053f, 0.064f);

        // omitted attack curve keeps the old single-curve behaviour
        float same = EnvelopeCalculator.CalculateAdsrGain(25f, 100f, 100f, 0f, 0f, EnvelopeCurveType.Linear);
        Assert.Equal(rise25, same, 5);
    }

    [Fact]
    public void LoomMixer_KneeSoftClip_IsLinearBelowKneeC1ContinuousAndSaturates()
    {
        Assert.Equal(0f, LoomMixer.SoftClip(-0.5f));
        Assert.Equal(0f, LoomMixer.SoftClip(float.NaN));
        Assert.Equal(0.25f, LoomMixer.SoftClip(0.25f), 5);
        Assert.Equal(0.50f, LoomMixer.SoftClip(0.50f), 5);
        Assert.Equal(0.80f, LoomMixer.SoftClip(0.80f), 5);

        // C1 continuity at SoftClipKnee (0.80): derivative from left and right equals ~1.0
        const float eps = 1e-4f;
        float leftSlope = (LoomMixer.SoftClip(0.80f) - LoomMixer.SoftClip(0.80f - eps)) / eps;
        float rightSlope = (LoomMixer.SoftClip(0.80f + eps) - LoomMixer.SoftClip(0.80f)) / eps;
        Assert.InRange(leftSlope, 0.99f, 1.01f);
        Assert.InRange(rightSlope, 0.98f, 1.01f);

        // Single full-scale voice preserves > 0.90 headroom; multi-voice sums smoothly saturate <= 1.0
        float atUnit = LoomMixer.SoftClip(1.0f);
        Assert.True(atUnit > 0.90f && atUnit < 1.0f, $"Expected SoftClip(1.0) in (0.90, 1.0), got {atUnit}");
        Assert.True(LoomMixer.SoftClip(1.5f) > atUnit && LoomMixer.SoftClip(1.5f) < 1.0f);
        Assert.InRange(LoomMixer.SoftClip(5.0f), 0.9999f, 1.0f);
    }

    [Fact]
    public void LoomLiteEngine_MutedCriticalImpactBus_DoesNotDuckEnvironmentOrResetDucking()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration);
        mock.Initialize();
        engine.RegisterBridge(mock);

        // Mute CriticalImpact bus before triggering heavy critical impact
        engine.Mixer.SetBusGain(LH_BusID.CriticalImpact, 0f);

        var critical = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.20f, 1.0f),
            energy: 1.0f, sharpness: 0.95f, baseFreqHz: 150f, decayMs: 80f, spreadRadius: 0.60f,
            bus: LH_BusID.CriticalImpact, zone: LH_ZoneHint.Torso);
        var env = LH_EventPacket.CreateKinetic(
            new Vector3(-0.25f, 0.40f, 1.0f),
            energy: 0.70f, sharpness: 0.85f, baseFreqHz: 60f, decayMs: 120f, spreadRadius: 0.60f,
            bus: LH_BusID.Environment, zone: LH_ZoneHint.Torso);

        engine.EnqueuePacket(in critical);
        engine.EnqueuePacket(in env);
        engine.ProcessTick(5.0);

        Assert.Equal(1.0f, engine.Mixer.GetEffectiveBusMultiplier(LH_BusID.Environment), 4);
        Assert.True(mock.LastFrame!.Gains.Max() > 0.55f);

        // Unmute CriticalImpact, verify ducking triggers, then verify ResetDucking restores full gain
        engine.Mixer.SetBusGain(LH_BusID.CriticalImpact, 1.0f);
        engine.EnqueuePacket(in critical);
        engine.ProcessTick(4.0);
        Assert.True(engine.Mixer.GetEffectiveBusMultiplier(LH_BusID.Environment) < 0.20f);

        engine.Mixer.ResetDucking();
        Assert.Equal(1.0f, engine.Mixer.GetEffectiveBusMultiplier(LH_BusID.Environment), 4);
    }

    [Fact]
    public void LoomLiteEngine_ParametricAttackSharpness_Spans05To70MsNonlinearlyAndCapsShortPulses()
    {
        // Long decay allows full 0.5 .. 70.0 ms range
        float a100 = LoomLiteEngine.ComputeParametricAttackMs(1.00f, 400f);
        float a085 = LoomLiteEngine.ComputeParametricAttackMs(0.85f, 400f);
        float a070 = LoomLiteEngine.ComputeParametricAttackMs(0.70f, 400f);
        float a050 = LoomLiteEngine.ComputeParametricAttackMs(0.50f, 400f);
        float a000 = LoomLiteEngine.ComputeParametricAttackMs(0.00f, 400f);

        Assert.Equal(0.5f, a100, 2);
        Assert.InRange(a085, 1.8f, 2.5f);
        Assert.InRange(a070, 6.0f, 7.5f);
        Assert.InRange(a050, 16.5f, 19.5f);
        Assert.InRange(a000, 60.0f, 80.0f);
        Assert.Equal(70.0f, a000, 2);

        // Quadratic progression is strictly concave-up vs inv = (1 - sharpness)
        Assert.True(a100 < a085 && a085 < a070 && a070 < a050 && a050 < a000);

        // Hard cap <= 0.35 * decayMs for short impulses so peaks are never starved
        foreach (float decayMs in new[] { 20f, 40f, 60f })
        {
            float softAttack = LoomLiteEngine.ComputeParametricAttackMs(0.0f, decayMs);
            Assert.True(softAttack <= decayMs * 0.35f + 1e-4f,
                $"Expected attack <= 0.35 * {decayMs}, got {softAttack}");
        }
    }

    [Fact]
    public void LoomLiteEngine_HvbapSpatialDistribution_PreservesSymmetrySpreadBoundsAndZones()
    {
        var x40 = DeviceTopologies.CreateBhapticsX40();
        using var engine = new LoomLiteEngine();
        using var mockX40 = new MockHardwareBridge(x40, SupportedModalities.Vibration);
        mockX40.Initialize();
        engine.RegisterBridge(mockX40);

        // 1. Exact L/R symmetry at chest center (0, 0, 1.0) and cell center (0, 0.2, 1.0)
        foreach (var centerPos in new[] { new Vector3(0f, 0f, 1.0f), new Vector3(0f, 0.20f, 1.0f) })
        {
            engine.StopAllVoices();
            var centerHit = LH_EventPacket.CreateKinetic(
                centerPos, energy: 0.90f, sharpness: 1.0f, baseFreqHz: 150f, decayMs: 120f,
                spreadRadius: 0.15f, bus: LH_BusID.Environment, zone: LH_ZoneHint.Torso);
            engine.EnqueuePacket(in centerHit);
            engine.ProcessTick(1.0);

            float[] gains = mockX40.LastFrame!.Gains;
            for (int r = 0; r < 5; r++)
            {
                int rowBase = r * 4;
                Assert.Equal(gains[rowBase + 0], gains[rowBase + 3], 4);
                Assert.Equal(gains[rowBase + 1], gains[rowBase + 2], 4);
            }
        }

        // 2. Distinct active motor counts across spread = 0.15 vs 0.60 vs 1.10 on 4x5 grid
        int CountActive(float spread)
        {
            engine.StopAllVoices();
            // Hit directly on motor (-0.25, +0.40, +1.0)
            var p = LH_EventPacket.CreateKinetic(
                new Vector3(-0.25f, 0.40f, 1.0f),
                energy: 0.90f, sharpness: 1.0f, baseFreqHz: 140f, decayMs: 100f,
                spreadRadius: spread, bus: LH_BusID.Environment, zone: LH_ZoneHint.Torso);
            engine.EnqueuePacket(in p);
            engine.ProcessTick(1.0);
            return mockX40.LastFrame!.Gains.Count(g => g > 0.05f);
        }

        int activeTight = CountActive(0.15f);
        int activeMed = CountActive(0.60f);
        int activeWide = CountActive(1.10f);
        Assert.Equal(1, activeTight);
        Assert.True(activeMed > activeTight && activeMed <= 8, $"Expected 2..8 motors at spread 0.60, got {activeMed}");
        Assert.True(activeWide > activeMed, $"Expected spread 1.10 ({activeWide}) > spread 0.60 ({activeMed})");

        // 3. Torso bounds safety guard (|X| <= 0.85 && |Y| <= 0.85): far outside Torso points are NOT boosted to 0.85
        foreach (var outsidePos in new[] { new Vector3(1.40f, 0f, 1.0f), new Vector3(0f, 1.40f, 1.0f) })
        {
            engine.StopAllVoices();
            var outside = LH_EventPacket.CreateKinetic(
                outsidePos, energy: 0.90f, sharpness: 1.0f, baseFreqHz: 120f, decayMs: 100f,
                spreadRadius: 0.25f, bus: LH_BusID.Environment, zone: LH_ZoneHint.Torso);
            engine.EnqueuePacket(in outside);
            engine.ProcessTick(1.0);
            float outsidePeak = mockX40.LastFrame!.Gains.Max();
            Assert.True(outsidePeak < 0.20f,
                $"Out-of-bounds torso point {outsidePos} must not be artificially boosted, got {outsidePeak}");
        }

        // 4. X16 sparse grid equator (0, 0, 1.0) has no dead zone; Tactal isolates Head-only events
        using var accessoryEngine = new LoomLiteEngine();
        using var mockX16 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX16(), SupportedModalities.Vibration, bridgeId: "x16");
        using var mockTactal = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactal(), SupportedModalities.Vibration, bridgeId: "tactal");
        using var mockOwo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "owo");
        mockX16.Initialize();
        mockTactal.Initialize();
        mockOwo.Initialize();
        accessoryEngine.RegisterBridge(mockX16);
        accessoryEngine.RegisterBridge(mockTactal);
        accessoryEngine.RegisterBridge(mockOwo);

        var chestCenter = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, 1.0f),
            energy: 0.85f, sharpness: 1.0f, baseFreqHz: 120f, decayMs: 100f,
            spreadRadius: 0.15f, bus: LH_BusID.Environment, zone: LH_ZoneHint.Torso);
        accessoryEngine.EnqueuePacket(in chestCenter);
        accessoryEngine.ProcessTick(1.0);

        Assert.True(mockX16.LastFrame!.Gains.Max() > 0.35f, "X16 equator center must not have a dead zone");
        Assert.True(mockOwo.LastFrame!.Gains.Max() > 0.35f, "Pure-EMS OWO equator center must receive fallback energy");
        Assert.Equal(0f, mockTactal.LastFrame!.Gains.Max(), 4);

        // Also ensure Feet and ArmRight do not trigger Tactal, while Head does
        foreach (var nonHeadZone in new[] { LH_ZoneHint.Feet, LH_ZoneHint.ArmRight })
        {
            accessoryEngine.StopAllVoices();
            var p = LH_EventPacket.CreateKinetic(
                new Vector3(0f, 0.5f, 1.0f),
                energy: 0.90f, sharpness: 1.0f, baseFreqHz: 120f, decayMs: 100f,
                spreadRadius: 0.30f, bus: LH_BusID.Environment, zone: nonHeadZone);
            accessoryEngine.EnqueuePacket(in p);
            accessoryEngine.ProcessTick(1.0);
            Assert.Equal(0f, mockTactal.LastFrame!.Gains.Max(), 4);
        }

        accessoryEngine.StopAllVoices();
        var headShot = LH_EventPacket.CreateKinetic(
            new Vector3(0.12f, 1.35f, 1.0f),
            energy: 0.85f, sharpness: 1.0f, baseFreqHz: 180f, decayMs: 80f,
            spreadRadius: 0.25f, bus: LH_BusID.Environment, zone: LH_ZoneHint.Head);
        accessoryEngine.EnqueuePacket(in headShot);
        accessoryEngine.ProcessTick(1.0);
        // FleshEqualizerLite attenuates Head zone by 0.50 -> 0.85 * ~1.0 * 0.50 = ~0.42
        Assert.True(mockTactal.LastFrame!.Gains.Max() > 0.35f,
            $"Tactal must respond cleanly to Head zone events, got {mockTactal.LastFrame!.Gains.Max()}");
    }

    [Fact]
    public void VibroFrameHints_InterfaceDefaultForwardsAndLoomAggregatesEvenForNonBrakingBridges()
    {
        // 1. Default interface method forwarding on existing 2-arg MockHardwareBridge
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX16(), SupportedModalities.Vibration);
        mock.Initialize();
        float[] testGains = new float[16];
        testGains[0] = 0.72f;
        var hints = new VibroFrameHints(ActiveBraking: true, PeakSharpness: 0.92f, DominantFreqHz: 195f);
        ((IHardwareBridge)mock).SubmitFrame(testGains, null, in hints);
        Assert.NotNull(mock.LastFrame);
        Assert.Equal(0.72f, mock.LastFrame!.Gains[0], 4);

        // 2. LoomLiteEngine aggregates hints across active vibration voices and preserves ActiveBraking
        // even when bridge reports SupportsBraking == false (so ERM bridges can shorten MinErmHoldMs)
        using var engine = new LoomLiteEngine();
        using var spy = new VibroHintsSpyBridge(DeviceTopologies.CreateBhapticsX40(), ActuatorLatencyProfile.Erm);
        spy.Initialize();
        engine.RegisterBridge(spy);

        Assert.True(engine.TryGetBridgeLatencyProfile(spy, out var cachedProfile));
        Assert.False(cachedProfile.SupportsBraking);

        var lowPowerCrisp = LH_EventPacket.CreateKinetic(
            new Vector3(-0.25f, 0.40f, 1.0f),
            energy: 0.30f, sharpness: 0.95f, baseFreqHz: 240f, decayMs: 120f,
            spreadRadius: 0.30f, bus: LH_BusID.Environment, zone: LH_ZoneHint.Torso,
            flags: LH_Flags.ActiveBraking);
        var highPowerSoft = LH_EventPacket.CreateKinetic(
            new Vector3(0.25f, -0.40f, 1.0f),
            energy: 0.90f, sharpness: 0.40f, baseFreqHz: 95f, decayMs: 120f,
            spreadRadius: 0.30f, bus: LH_BusID.Environment, zone: LH_ZoneHint.Torso,
            flags: LH_Flags.None);

        engine.EnqueuePacket(in lowPowerCrisp);
        engine.EnqueuePacket(in highPowerSoft);
        engine.ProcessTick(20.0);

        Assert.True(spy.LastHints.ActiveBraking, "ActiveBraking hint must reach ERM bridges with SupportsBraking == false");
        Assert.Equal(0.95f, spy.LastHints.PeakSharpness, 3);
        Assert.Equal(95f, spy.LastHints.DominantFreqHz, 2);
    }

    [Fact]
    public async Task VibroFrameHints_ActiveBrakingShortensErmHoldAndPeakSharpnessModulatesKickstart()
    {
        // Unit check on ErmKickstartHelper
        float softGain = ErmKickstartHelper.ApplyColdStartBoost(0.50f, isColdStart: true, peakSharpness: 0.15f);
        float sharpGain = ErmKickstartHelper.ApplyColdStartBoost(0.50f, isColdStart: true, peakSharpness: 0.95f);
        Assert.Equal(0.50f, softGain, 4);
        Assert.True(sharpGain > 0.62f, $"Expected sharp cold-start boost > 0.62, got {sharpGain}");

        // Live BhapticsBleBridge: ActiveBraking = true vs false shortens MinErmHoldMs + PeakSharpness boosts nibble
        async Task<byte> EncodeFirstNibbleForSharpnessAsync(float sharpness)
        {
            var t = new V2FakeBleGattTransport();
            t.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
            using var b = new BhapticsBleBridge(
                t, new V2FakeBleScanner(), BhapticsDeviceModel.TactSuitX16, initialIntensityPct: 100,
                options: new BhapticsBridgeOptions
                {
                    MinIntervalMs = 5.0,
                    MinErmHoldMs = 150.0,
                    ActiveBrakingMinErmHoldMs = 25.0,
                    KickstartMaxBoost = 0.28f,
                    ReconnectDelaysMs = []
                });
            Assert.True(await b.ConnectAsync("AA:BB:CC:11:22:33"));
            float[] g = new float[16];
            g[0] = 0.50f;
            b.SubmitFrame(g, null, new VibroFrameHints(false, sharpness, 140f));
            Assert.True(SpinWait.SpinUntil(() => t.Writes.Count >= 1, 800));
            // Motor 0 occupies high nibble (bits 4..7) of byte[0]
            return (byte)((t.Writes.First().Payload[0] >> 4) & 0x0F);
        }

        byte softNibble = await EncodeFirstNibbleForSharpnessAsync(0.10f);
        byte sharpNibble = await EncodeFirstNibbleForSharpnessAsync(0.95f);
        Assert.True(sharpNibble > softNibble,
            $"Sharp cold start nibble ({sharpNibble}) must exceed soft cold start nibble ({softNibble})");

        // Live TrueGearBleBridge: PeakSharpness modulates cold-start PWM intensity in byte[9]
        async Task<byte> EncodeTrueGearStartIntensityAsync(float sharpness)
        {
            var t = new V2FakeBleGattTransport();
            t.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
            using var tg = new TrueGearBleBridge(
                t, new V2FakeBleScanner(),
                options: new TrueGearBridgeOptions
                {
                    FlowControlMs = 15.0,
                    KickstartMaxBoost = 0.28f,
                    ReconnectDelaysMs = []
                });
            Assert.True(await tg.ConnectAsync("TT:KK:11:22:33:44"));
            float[] g = new float[42];
            g[0] = 0.50f;
            tg.SubmitFrame(g, null, new VibroFrameHints(false, sharpness, 140f));
            Assert.True(SpinWait.SpinUntil(() => t.Writes.Count >= 1, 800));
            return t.Writes.First().Payload[9];
        }

        byte softTgPwm = await EncodeTrueGearStartIntensityAsync(0.10f);
        byte sharpTgPwm = await EncodeTrueGearStartIntensityAsync(0.95f);
        Assert.True(sharpTgPwm > softTgPwm + 15,
            $"Sharp cold-start TrueGear PWM ({sharpTgPwm}) must clearly exceed soft cold start ({softTgPwm})");

        // ActiveBraking hold shortening on BhapticsBleBridge
        {
            var tBrake = new V2FakeBleGattTransport();
            tBrake.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
            using var bBrake = new BhapticsBleBridge(
                tBrake, new V2FakeBleScanner(), BhapticsDeviceModel.TactSuitX16, initialIntensityPct: 100,
                options: new BhapticsBridgeOptions
                {
                    MinIntervalMs = 5.0,
                    MinErmHoldMs = 180.0,
                    ActiveBrakingMinErmHoldMs = 25.0,
                    ReconnectDelaysMs = []
                });
            Assert.True(await bBrake.ConnectAsync("AA:BB:CC:11:22:34"));
            float[] g = new float[16];
            g[0] = 0.80f;
            bBrake.SubmitFrame(g, null, new VibroFrameHints(ActiveBraking: true, PeakSharpness: 0.90f, DominantFreqHz: 150f));
            Assert.True(SpinWait.SpinUntil(() => tBrake.Writes.Count >= 1, 800));
            bBrake.SubmitFrame(new float[16], null, VibroFrameHints.Default);
            Assert.True(SpinWait.SpinUntil(() => tBrake.Writes.Skip(1).Any(w => w.Payload.All(x => x == 0)), 120),
                "ActiveBraking == true must release ERM hold quickly (~25 ms) instead of 180 ms");
        }

        // ActiveBraking hold shortening on TrueGearBleBridge
        {
            var tTg = new V2FakeBleGattTransport();
            tTg.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
            using var tg = new TrueGearBleBridge(
                tTg, new V2FakeBleScanner(),
                options: new TrueGearBridgeOptions
                {
                    FlowControlMs = 15.0,
                    RefreshIntervalMs = 250.0,
                    MinErmHoldMs = 220.0,
                    ActiveBrakingMinErmHoldMs = 25.0,
                    ReconnectDelaysMs = []
                });
            Assert.True(await tg.ConnectAsync("TT:BB:CC:11:22:35"));
            float[] g = new float[42];
            g[0] = 0.80f;
            tg.SubmitFrame(g, null, new VibroFrameHints(ActiveBraking: true, PeakSharpness: 0.90f, DominantFreqHz: 150f));
            Assert.True(SpinWait.SpinUntil(() => tTg.Writes.Count >= 1, 800));
            tg.SubmitFrame(new float[42], null, VibroFrameHints.Default);
            Assert.True(SpinWait.SpinUntil(
                () => tTg.Writes.Skip(1).Any(w => w.Payload[3] == TrueGearBlePacketEncoder.ActionTypeShake && w.Payload[9] == 0),
                120),
                "ActiveBraking == true must shorten TrueGear MinErmHoldMs to ~25 ms instead of 220 ms");
        }
    }

    [Fact]
    public async Task TrueGearBleBridge_DualBufferRamps_NoFrozenBufferAndNoPhantomPulse()
    {
        // 1. Encoder dual-buffer decaying transient produces startIntensity > endIntensity & shortened duration (75..100 ms)
        float[] peak = new float[40];
        float[] latest = new float[40];
        peak[0] = 0.85f;
        latest[0] = 0.25f;

        byte[] decayFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(peak, latest, vestIntensityPct: 80, activeBraking: false);
        byte[] brakeDecayFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(peak, latest, vestIntensityPct: 80, activeBraking: true);

        Assert.Equal(TrueGearBlePacketEncoder.PacketLength, decayFrame.Length);
        Assert.Equal(TrueGearBlePacketEncoder.HeaderByte, decayFrame[0]);
        Assert.Equal(TrueGearBlePacketEncoder.HeaderByte, decayFrame[1]);
        Assert.Equal(TrueGearBlePacketEncoder.TailByte, decayFrame[19]);
        Assert.True(decayFrame[9] > decayFrame[10], $"Expected startIntensity ({decayFrame[9]}) > endIntensity ({decayFrame[10]})");
        ushort decayDur = BinaryPrimitives.ReadUInt16BigEndian(decayFrame.AsSpan(7, 2));
        ushort brakeDur = BinaryPrimitives.ReadUInt16BigEndian(brakeDecayFrame.AsSpan(7, 2));
        Assert.InRange(decayDur, (ushort)75, (ushort)100);
        Assert.InRange(brakeDur, (ushort)75, (ushort)85);

        // 2. Live bridge clears peak/latest buffers cleanly and emits zero phantom pulses after idle
        var transport = new V2FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        using var bridge = new TrueGearBleBridge(
            transport, new V2FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 15.0,
                RefreshIntervalMs = 40.0,
                MinErmHoldMs = 30.0,
                KickstartColdIdleMs = 60.0,
                ReconnectDelaysMs = []
            });
        Assert.True(await bridge.ConnectAsync("TT:00:11:22:33:44"));

        float[] high = new float[42];
        float[] low = new float[42];
        high[0] = 0.90f;
        low[0] = 0.20f;
        bridge.SubmitFrame(high, null, new VibroFrameHints(true, 0.90f, 150f));
        bridge.SubmitFrame(low, null, new VibroFrameHints(true, 0.90f, 150f));
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 800));

        byte[] firstFrame = transport.Writes.First().Payload;
        Assert.True(firstFrame[9] > firstFrame[10], $"Live bridge dual-buffer ramp must decay ({firstFrame[9]} -> {firstFrame[10]})");
        Assert.True(BinaryPrimitives.ReadUInt16BigEndian(firstFrame.AsSpan(7, 2)) < 120);

        // Drop signal to zero; after MinErmHoldMs expires, a zero shake frame is emitted and NO phantom pulse follows after RefreshIntervalMs
        bridge.SubmitFrame(new float[42]);
        Assert.True(SpinWait.SpinUntil(
            () => transport.Writes.Skip(1).Any(w => w.Payload[3] == TrueGearBlePacketEncoder.ActionTypeShake && w.Payload[9] == 0),
            800));
        int countAtZero = transport.Writes.Count;
        await Task.Delay(120);
        bridge.SubmitFrame(new float[42]);
        await Task.Delay(60);
        Assert.Equal(countAtZero, transport.Writes.Count);

        // 3. Static friction deadzone curve gives separated PWM values across E = 0.25..1.00 and 0 at <= 0.05
        Assert.Equal((byte)0, TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.05f, 80));
        Assert.Equal((byte)0, TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.90f, 0));
        byte p25 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.25f, 80);
        byte p35 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.35f, 80);
        byte p50 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.50f, 80);
        byte p80 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.80f, 80);
        byte p100 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(1.00f, 80);
        Assert.True(p25 >= 35 && p25 < p35 && p35 < p50 && p50 < p80 && p80 < p100 && p100 <= 248);
    }

    [Fact]
    public async Task TrueGearEms_ScalesLinearlyWithEnergyAndOverwritesPendingAttackPeak()
    {
        // 1. Verify LoomLiteEngine -> TrueGearBleBridge produces linear EMS current across E = 0.40, 0.80, 1.00
        async Task<ushort> MeasureEndCurrentForEnergy(float energy)
        {
            var t = new V2FakeBleGattTransport();
            t.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
            using var bridge = new TrueGearBleBridge(
                t, new V2FakeBleScanner(),
                options: new TrueGearBridgeOptions { FlowControlMs = 15.0, ReconnectDelaysMs = [] })
            {
                VestIntensityPct = 80,
                EmsIntensityPct = 30,
                EmsBasePower = 2
            };
            Assert.True(await bridge.ConnectAsync("TT:EM:01:02:03:04"));

            using var engine = new LoomLiteEngine();
            engine.Safety.UserMaxCurrentMa = 45.0f;
            engine.RegisterBridge(bridge);

            var armHit = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: energy, sharpness: 1.0f, baseFreqHz: 100f, decayMs: 100f,
                spreadRadius: 0.20f, bus: LH_BusID.CriticalImpact, zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.PreferEms | LH_Flags.SuppressVibro);
            engine.EnqueuePacket(in armHit);
            // Tick at exact attack peak (0.5 ms for sharpness = 1.0) so ADSR gain == 1.000
            engine.ProcessTick(0.5);

            Assert.True(SpinWait.SpinUntil(() => t.Writes.Any(w => w.Payload[3] == (byte)TrueGearBleEmsType.FadeIn), 800));
            byte[] emsPacket = t.Writes.First(w => w.Payload[3] == (byte)TrueGearBleEmsType.FadeIn).Payload;
            return BinaryPrimitives.ReadUInt16BigEndian(emsPacket.AsSpan(13, 2));
        }

        ushort cur40 = await MeasureEndCurrentForEnergy(0.40f);
        ushort cur80 = await MeasureEndCurrentForEnergy(0.80f);
        ushort cur100 = await MeasureEndCurrentForEnergy(1.00f);
        Assert.Equal((ushort)22, cur40);
        Assert.Equal((ushort)46, cur80);
        Assert.Equal((ushort)58, cur100);

        // 2. Attack-peak overwrite while _pendingEmsFrame waits inside Flow Control window
        var tPeak = new V2FakeBleGattTransport();
        tPeak.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        using var peakBridge = new TrueGearBleBridge(
            tPeak, new V2FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 110.0,
                RefreshIntervalMs = 200.0,
                MinEmsRetriggerMs = 95.0,
                ReconnectDelaysMs = []
            })
        {
            EmsIntensityPct = 30,
            EmsBasePower = 2
        };
        Assert.True(await peakBridge.ConnectAsync("TT:EM:99:88:77:66"));

        // Occupy the flow-control window with a torso vibration write first
        float[] vibroOnly = new float[42];
        vibroOnly[0] = 0.60f;
        peakBridge.SubmitFrame(vibroOnly, null);
        Assert.True(SpinWait.SpinUntil(() => tPeak.Writes.Count >= 1, 800));

        // First attack tick (low) queues _pendingEmsFrame, followed immediately by peak attack tick inside cooldown
        float[] attackLow = new float[42];
        attackLow[41] = 0.15f;
        peakBridge.SubmitFrame(attackLow, new EmsFrameParameters(MaxCurrentMa: 15f, FrequencyHz: 80f, PulseWidthUs: 150f, Enabled: true));

        float[] attackHigh = new float[42];
        attackHigh[41] = 0.90f;
        peakBridge.SubmitFrame(attackHigh, new EmsFrameParameters(MaxCurrentMa: 45f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));

        Assert.True(SpinWait.SpinUntil(() => tPeak.Writes.Any(w => w.Payload[3] == (byte)TrueGearBleEmsType.FadeIn), 1000));
        byte[] peakEmsFrame = tPeak.Writes.First(w => w.Payload[3] == (byte)TrueGearBleEmsType.FadeIn).Payload;
        ushort peakSentEndCurrent = BinaryPrimitives.ReadUInt16BigEndian(peakEmsFrame.AsSpan(13, 2));
        Assert.Equal((ushort)58, peakSentEndCurrent);

        // 3. TrueGearWebSocketBridge linear EMS scaling
        float[] wsGains = new float[42];
        wsGains[40] = 0.40f;
        string? json = TrueGearWebSocketBridge.BuildFrameJson(
            wsGains,
            new EmsFrameParameters(MaxCurrentMa: 40f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));
        Assert.NotNull(json);
        using var wireDoc = JsonDocument.Parse(json!);
        var decoded = TrueGearProtocol.DecodeEffectBody(wireDoc.RootElement.GetProperty("Body").GetString()!);
        Assert.NotNull(decoded);
        var emsTrack = Assert.Single(decoded!.EffectiveTracks, t => t.ActionType == TrueGearActionType.Electrical);
        Assert.Equal(50, emsTrack.StartIntensity);
    }

    [Fact]
    public async Task BhapticsBleBridge_DeduplicatesIdenticalFrames_And_SupportsTactosy2Arm()
    {
        // 1. Frame deduplication inside KeepaliveIntervalMs
        var transport = new V2FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
        using var bridge = new BhapticsBleBridge(
            transport, new V2FakeBleScanner(), BhapticsDeviceModel.TactSuitX16, initialIntensityPct: 80,
            options: new BhapticsBridgeOptions
            {
                MinIntervalMs = 10.0,
                MinErmHoldMs = 45.0,
                KeepaliveIntervalMs = 350.0,
                ReconnectDelaysMs = []
            });
        Assert.True(await bridge.ConnectAsync("BH:DD:11:22:33:44"));

        float[] steady = new float[16];
        steady[0] = 0.70f;
        steady[1] = 0.70f;
        for (int i = 0; i < 6; i++)
        {
            bridge.SubmitFrame(steady);
            await Task.Delay(20);
        }

        // Initial cold-start write (+ at most 1 post-kickstart steady settle write), NOT 6 identical floods
        Assert.True(transport.Writes.Count <= 2,
            $"Expected deduplication to suppress identical 83 Hz floods, got {transport.Writes.Count} writes");

        // Waiting past KeepaliveIntervalMs triggers a single keepalive refresh
        int countBeforeKeepalive = transport.Writes.Count;
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= countBeforeKeepalive + 1, 900));

        // 2. Tactosy2Arm topology & 3-byte packet encoding
        var t2Left = DeviceTopologies.CreateBhapticsTactosy2Arm(isLeft: true);
        var t2Right = DeviceTopologies.CreateBhapticsTactosy2Arm(isLeft: false);
        Assert.Equal(6, t2Left.Count);
        Assert.Equal(6, t2Right.Count);

        var encoder = new BhapticsBlePacketEncoder(BhapticsDeviceModel.Tactosy2ArmLeft);
        byte[] packet = new byte[encoder.PacketByteLength];
        int writtenBytes = encoder.EncodeFrameTo([0.2f, 0.4f, 0.6f, 0.8f, 0.9f, 1.0f], packet, intensityPct: 80, gamma: BhapticsBlePacketEncoder.DefaultVibroGamma);
        Assert.Equal(3, writtenBytes);
        Assert.Equal(3, packet.Length);
        Assert.Contains(packet, b => b > 0);
        List<byte[]> compatFrames = encoder.EncodeFrame([0.2f, 0.4f, 0.6f, 0.8f, 0.9f, 1.0f]);
        Assert.Single(compatFrames);
        Assert.Equal(3, compatFrames[0].Length);
    }

    [Fact]
    public void SafetyGuard_PreservesMedicalLimits_And_ClearsStickyWatchdogAfterSustainedEnds()
    {
        Assert.Equal(25.0f, SafetyGuard.MaxChargeUc);
        Assert.Equal(80.0f, SafetyGuard.MaxSafeCurrentMa);
        Assert.Equal(2500.0, SafetyGuard.MaxContinuousEmsMs);
        Assert.Equal(1000.0, SafetyGuard.ForcedRelaxationMs);
        Assert.Equal(200.0, SafetyGuard.RestResetThresholdMs);

        var guard = new SafetyGuard();
        float[] gains = [0.60f, 0f, 0f, 0f];
        EmsFrameParameters? ems = new EmsFrameParameters(40f, 80f, 200f, true);

        // Sustained timeout triggers watchdog (>= 100 ms)
        bool allowedAfterTimeout = guard.ProcessFrame(gains, ref ems, elapsedMs: 120.0, hasActiveSustainedEffects: true);
        Assert.False(allowedAfterTimeout);
        Assert.True(guard.IsWatchdogTimedOut);

        // Once sustained effects end, sticky _watchdogTriggered clears so remaining one-shots are not silenced
        gains = [0.60f, 0f, 0f, 0f];
        ems = new EmsFrameParameters(40f, 80f, 200f, true);
        bool oneShotAllowed = guard.ProcessFrame(gains, ref ems, elapsedMs: 10.0, hasActiveSustainedEffects: false);
        Assert.True(oneShotAllowed);
        Assert.False(guard.IsWatchdogTimedOut);
        Assert.True(gains[0] > 0.50f);
    }

    private sealed class VibroHintsSpyBridge : IHardwareBridge
    {
        private readonly IReadOnlyList<ActuatorDefinition> _topology;
        private readonly ActuatorLatencyProfile _profile;

        public VibroHintsSpyBridge(IReadOnlyList<ActuatorDefinition> topology, ActuatorLatencyProfile profile)
        {
            _topology = topology;
            _profile = profile;
        }

        public string BridgeId => "spy.hints";
        public string DeviceName => "Hints Spy";
        public SupportedModalities Modalities => SupportedModalities.Vibration;
        public bool IsConnected { get; private set; }
        public byte BatteryLevelPct => 100;
        public VibroFrameHints LastHints { get; private set; }

        public ActuatorLatencyProfile GetLatencyProfile() => _profile;
        public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;
        public bool Initialize() { IsConnected = true; return true; }
        public void Shutdown() { IsConnected = false; }
        public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null) => LastHints = VibroFrameHints.Default;
        public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems, in VibroFrameHints hints) => LastHints = hints;
        public void EmergencyStop() { }
        public void Dispose() => Shutdown();
    }

    private sealed class V2FakeBleScanner : IBleScanner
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

    private sealed class V2FakeBleGattTransport : IBleGattTransport
    {
        private readonly HashSet<(Guid Service, Guid Char)> _chars = new();
        private volatile bool _connected;

        public ConcurrentQueue<(Guid CharUuid, byte[] Payload)> Writes { get; } = new();
        public bool IsConnected => _connected;
        public string? ConnectedAddress { get; private set; }
        public string? ConnectedName { get; private set; }

        public event Action<bool>? ConnectionStateChanged;
#pragma warning disable CS0067
        public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
        public event Action<string>? TransportError;
#pragma warning restore CS0067

        public void AddCharacteristic(Guid serviceUuid, Guid charUuid) => _chars.Add((serviceUuid, charUuid));

        public Task<bool> ConnectAsync(string address, CancellationToken ct = default)
        {
            ConnectedAddress = address;
            ConnectedName = "V2FakeBle";
            _connected = true;
            ConnectionStateChanged?.Invoke(true);
            return Task.FromResult(true);
        }

        public Task DisconnectAsync() { _connected = false; ConnectionStateChanged?.Invoke(false); return Task.CompletedTask; }
        public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid) => _chars.Contains((serviceUuid, characteristicUuid));

        public Task<bool> WriteWithoutResponseAsync(Guid serviceUuid, Guid characteristicUuid, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            if (!_connected) return Task.FromResult(false);
            Writes.Enqueue((characteristicUuid, payload.ToArray()));
            return Task.FromResult(true);
        }

        public Task<byte[]?> ReadCharacteristicAsync(Guid serviceUuid, Guid characteristicUuid, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> EnableNotificationsAsync(Guid serviceUuid, Guid characteristicUuid, CancellationToken ct = default) => Task.FromResult(true);
        public void Dispose() => _connected = false;
    }
}
