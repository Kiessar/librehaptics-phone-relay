using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class LoomMixerTests
{
    [Fact]
    public void SidechainDucking_CriticalImpactDucksEnvironmentBy24dB_ThenReleases()
    {
        var mixer = new LoomMixer();

        // Przed uderzeniem szyna Environment ma pełne wzmocnienie 1.0
        Assert.Equal(1.0f, mixer.GetEffectiveBusMultiplier(LH_BusID.Environment), 4);

        // Uderzenie na szynie 0 tłumi szyny 2 i 3 do -24 dB (~0.0631)
        mixer.NotifyPacket(LH_BusID.CriticalImpact, 0.85f);
        Assert.Equal(LoomMixer.DuckFloorGain, mixer.GetEffectiveBusMultiplier(LH_BusID.Environment), 4);
        Assert.Equal(LoomMixer.DuckFloorGain, mixer.GetEffectiveBusMultiplier(LH_BusID.PlayerVitals), 4);
        Assert.Equal(1.0f, mixer.GetEffectiveBusMultiplier(LH_BusID.WeaponRecoil), 4);

        // W trakcie 80 ms Hold tłumienie utrzymuje się na poziomie -24 dB
        mixer.UpdateDucking(50.0);
        Assert.Equal(LoomMixer.DuckFloorGain, mixer.GetEffectiveBusMultiplier(LH_BusID.Environment), 4);

        // Po Hold (pozostałe 30 ms) + połowie Release (75 ms) szyna wraca do ok. połowy
        mixer.UpdateDucking(30.0 + 75.0);
        float midRelease = mixer.GetEffectiveBusMultiplier(LH_BusID.Environment);
        Assert.InRange(midRelease, 0.45f, 0.60f);

        // Po pełnym Release (kolejne 75 ms) szyna wraca do 1.0
        mixer.UpdateDucking(80.0);
        Assert.Equal(1.0f, mixer.GetEffectiveBusMultiplier(LH_BusID.Environment), 4);
    }

    [Fact]
    public void DuckedQuietEnvironmentWave_IsCulledBeforeHvbap()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        // Cicha fala tła (energy = 0.05) przy -24 dB duckingu spada do ~0.0031 < CullThreshold (0.005)
        var envPacket = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, 1f),
            energy: 0.05f,
            sharpness: 0.2f,
            baseFreqHz: 50f,
            decayMs: 200f,
            spreadRadius: 0.5f,
            bus: LH_BusID.Environment);

        var impactPacket = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.4f, 1f),
            energy: 1.0f,
            sharpness: 1.0f,
            baseFreqHz: 160f,
            decayMs: 20f,
            spreadRadius: 0.2f,
            bus: LH_BusID.CriticalImpact);

        engine.EnqueuePacket(in envPacket);
        engine.EnqueuePacket(in impactPacket);
        engine.ProcessTick(2.0);

        // Głos krytyczny przeszedł przez H-VBAP (1 wywołanie), a ciche środowisko zostało odrzucone przed H-VBAP
        Assert.True(engine.CulledWaveCount >= 1);
        Assert.Equal(1, engine.HvbapEvaluationCount);
    }

    [Fact]
    public void SoftClip_KneeLimiterIsLinearBelowKneeAndSaturatesSmoothlyBelowOne()
    {
        Span<float> values = stackalloc float[] { 0.0f, 0.5f, 0.8f, 1.0f, 2.0f, 10.0f };
        LoomMixer.ApplySoftClip(values);

        Assert.Equal(0.0f, values[0], 4);
        Assert.Equal(0.5f, values[1], 4);
        Assert.Equal(0.8f, values[2], 4);
        Assert.InRange(values[3], 0.94f, 0.96f);
        Assert.True(values[4] <= 1.0f && values[4] > 0.99f);
        Assert.True(values[5] <= 1.0f && values[5] > 0.99f);
    }

    [Fact]
    public void UnknownBusId_FallsBackToEnvironmentBusAndObeysDucking()
    {
        var mixer = new LoomMixer();
        mixer.SetBusGain(LH_BusID.Environment, 0.75f);

        var futureBus = (LH_BusID)99;

        // Nieznane bus_id dziedziczy wzmocnienie szyny Environment (0.75) zamiast sztywnego 1.0
        Assert.Equal(0.75f, mixer.GetBusGain(futureBus), 4);
        Assert.Equal(0.75f, mixer.GetEffectiveBusMultiplier(futureBus), 4);

        // Po uderzeniu CriticalImpact nieznane bus_id jest bezpiecznie tłumione (-24 dB) jak Environment
        mixer.NotifyPacket(LH_BusID.CriticalImpact, 0.9f);
        Assert.Equal(0.75f * LoomMixer.DuckFloorGain, mixer.GetEffectiveBusMultiplier(futureBus), 4);
    }
}
