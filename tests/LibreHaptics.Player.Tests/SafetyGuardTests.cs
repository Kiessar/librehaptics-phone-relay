using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class SafetyGuardTests
{
    [Fact]
    public void EmsChargeLimiter_ClampsCurrentToIec60601_25MicroCoulombs()
    {
        var guard = new SafetyGuard { UserMaxCurrentMa = 80.0f };
        Span<float> gains = stackalloc float[] { 1.0f, 0.8f };

        // 80 mA * 400 us / 1000 = 32 uC > 25 uC -> prąd musi zostać przycięty do 25000 / 400 = 62.5 mA
        EmsFrameParameters? ems = new EmsFrameParameters(80.0f, 80.0f, 400.0f, Enabled: true);
        guard.NotifyPacketReceived();

        bool ok = guard.ProcessFrame(gains, ref ems, elapsedMs: 4.0, hasActiveSustainedEffects: true);

        Assert.True(ok);
        Assert.NotNull(ems);
        Assert.True(ems.Value.Enabled);
        Assert.Equal(62.5f, ems.Value.MaxCurrentMa, 2);
        Assert.True(ems.Value.MaxCurrentMa * ems.Value.PulseWidthUs / 1000.0 <= 25.0001);
        Assert.Equal(1, guard.GetStats().ClampedPulseCount);
    }

    [Fact]
    public void AntiTetanus_Forces1000msRestAfter2500msContinuousContraction()
    {
        var guard = new SafetyGuard { UserMaxCurrentMa = 40.0f };
        Span<float> gains = stackalloc float[] { 0.9f };

        // Symulujemy 2500 ms ciągłego skurczu w krokach po 50 ms
        for (int i = 0; i < 50; i++)
        {
            guard.NotifyPacketReceived();
            EmsFrameParameters? ems = new EmsFrameParameters(35.0f, 70.0f, 200.0f, Enabled: true);
            guard.ProcessFrame(gains, ref ems, elapsedMs: 50.0, hasActiveSustainedEffects: true);
        }

        Assert.True(guard.IsAntiTetanusResting);
        Assert.Equal(1, guard.GetStats().AntiTetanusCutoffs);

        // Podczas wymuszonej przerwy 1000 ms EMS musi być zablokowane (kroki po 50 ms < 100 ms watchdog)
        for (int i = 0; i < 10; i++)
        {
            guard.NotifyPacketReceived();
            EmsFrameParameters? blockedEms = new EmsFrameParameters(35.0f, 70.0f, 200.0f, Enabled: true);
            guard.ProcessFrame(gains, ref blockedEms, elapsedMs: 50.0, hasActiveSustainedEffects: true);
            Assert.False(blockedEms!.Value.Enabled);
            Assert.True(guard.IsAntiTetanusResting);
        }

        // Kolejne 550 ms w krokach po 50 ms kończy przymusową przerwę (łącznie > 1000 ms)
        for (int i = 0; i < 11; i++)
        {
            guard.NotifyPacketReceived();
            EmsFrameParameters? resumedEms = new EmsFrameParameters(35.0f, 70.0f, 200.0f, Enabled: true);
            guard.ProcessFrame(gains, ref resumedEms, elapsedMs: 50.0, hasActiveSustainedEffects: true);
        }
        Assert.False(guard.IsAntiTetanusResting);

        guard.NotifyPacketReceived();
        EmsFrameParameters? activeAgain = new EmsFrameParameters(35.0f, 70.0f, 200.0f, Enabled: true);
        guard.ProcessFrame(gains, ref activeAgain, elapsedMs: 10.0, hasActiveSustainedEffects: true);
        Assert.True(activeAgain!.Value.Enabled);
    }

    [Fact]
    public void TimeoutWatchdog_CutsOutputAfter100msSilence()
    {
        var guard = new SafetyGuard();
        guard.NotifyPacketReceived();

        Span<float> gains = stackalloc float[] { 0.8f, 0.6f };
        EmsFrameParameters? ems = null;

        // Przed 100 ms sygnał przechodzi
        Assert.True(guard.ProcessFrame(gains, ref ems, elapsedMs: 50.0, hasActiveSustainedEffects: true));
        Assert.Equal(0.8f, gains[0], 3);

        // Po przekroczeniu 100 ms bez pakietu Watchdog zeruje wyjście
        Assert.False(guard.ProcessFrame(gains, ref ems, elapsedMs: 55.0, hasActiveSustainedEffects: true));
        Assert.Equal(0.0f, gains[0]);
        Assert.Equal(0.0f, gains[1]);
        Assert.True(guard.IsWatchdogTimedOut);
        Assert.Equal(1, guard.GetStats().WatchdogTimeouts);
    }

    [Fact]
    public void EmergencyKillSwitch_ZeroesAllBridgesImmediatelyAndBlocksFramesUntilReset()
    {
        var guard = new SafetyGuard();
        using var mockBridge = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX16());
        mockBridge.Initialize();
        guard.RegisterBridge(mockBridge);

        guard.TriggerEmergencyKillSwitch();

        Assert.True(guard.IsKillSwitchActive);
        Assert.Equal(1, mockBridge.EmergencyStopCount);
        Assert.NotNull(mockBridge.LastFrame);
        Assert.True(mockBridge.LastFrame!.IsEmergencyStop);
        Assert.All(mockBridge.LastFrame.Gains, g => Assert.Equal(0f, g));

        // Kolejna klatka musi być odrzucona aż do ResetKillSwitch()
        Span<float> gains = stackalloc float[] { 1.0f, 1.0f };
        EmsFrameParameters? ems = new EmsFrameParameters(40f, 80f, 200f, true);
        guard.NotifyPacketReceived();
        Assert.False(guard.ProcessFrame(gains, ref ems, elapsedMs: 4.0, hasActiveSustainedEffects: true));
        Assert.Equal(0f, gains[0]);
        Assert.False(ems!.Value.Enabled);

        guard.ResetKillSwitch();
        Assert.False(guard.IsKillSwitchActive);
        gains[0] = 0.7f;
        Assert.True(guard.ProcessFrame(gains, ref ems, elapsedMs: 4.0, hasActiveSustainedEffects: true));
    }

    [Fact]
    public void OneShotLongDecayVoice_IsNotCutOffAt100msByWatchdog_WhileSustainedPcmStreamIsCutOff()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        // 1. Jednorazowy efekt o długim wygaszaniu (decayMs = 450 ms, np. eksplozja/piorun w QuestCraft)
        var longExplosion = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.2f, 1.0f),
            energy: 0.95f,
            sharpness: 0.85f,
            baseFreqHz: 120f,
            decayMs: 450f,
            spreadRadius: 0.45f);
        engine.EnqueuePacket(in longExplosion);

        // Przesuwamy zegar o 220 ms (> 100 ms Watchdog) bez nowych pakietów
        for (int i = 0; i < 11; i++)
            engine.ProcessTick(20.0);

        Assert.False(engine.Safety.IsWatchdogTimedOut);
        Assert.NotNull(mock.LastFrame);
        Assert.True(mock.LastFrame!.Gains.Max() > 0.08f, "Long one-shot decay tail must not be cut off by 100ms Watchdog");

        // Po 500 ms głos sam naturalnie wygasa
        for (int i = 0; i < 15; i++)
            engine.ProcessTick(20.0);
        Assert.Equal(0, engine.ActiveVoiceCount);

        // 2. Sustained stream (LH_Flags.Sustained) MUST be cut off after 100 ms without refresh
        var sustainedStream = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.2f, 1.0f),
            energy: 0.90f,
            sharpness: 0.50f,
            baseFreqHz: 100f,
            decayMs: 1000f,
            spreadRadius: 0.40f,
            flags: LH_Flags.Sustained);
        engine.EnqueuePacket(in sustainedStream);

        engine.ProcessTick(40.0);
        Assert.False(engine.Safety.IsWatchdogTimedOut);
        Assert.True(mock.LastFrame.Gains.Max() > 0.1f);

        engine.ProcessTick(70.0); // 40 + 70 = 110 ms >= 100 ms Watchdog
        Assert.True(engine.Safety.IsWatchdogTimedOut);
        Assert.Equal(0f, mock.LastFrame.Gains.Max());
    }

    [Fact]
    public void ManualEmsTest_RespectsUserMaxCurrent_ChargeCap_KillSwitch_And_AntiTetanus()
    {
        var guard = new SafetyGuard { UserMaxCurrentMa = 25.0f };

        // 1. Clamped to UserMaxCurrentMa (25 mA) and 25 uC software charge cap
        var requested = new EmsFrameParameters(MaxCurrentMa: 80.0f, FrequencyHz: 80.0f, PulseWidthUs: 200.0f, Enabled: true);
        Assert.True(guard.TryValidateManualEmsTest(ref requested, pulseDurationMs: 200.0));
        Assert.True(requested.Enabled);
        Assert.Equal(25.0f, requested.MaxCurrentMa, 2);

        // 2. High pulse width exceeds 25 uC -> clamped to <= 25 uC
        guard.UserMaxCurrentMa = 80.0f;
        var highCharge = new EmsFrameParameters(MaxCurrentMa: 80.0f, FrequencyHz: 80.0f, PulseWidthUs: 400.0f, Enabled: true);
        Assert.True(guard.TryValidateManualEmsTest(ref highCharge, pulseDurationMs: 200.0));
        Assert.True(highCharge.MaxCurrentMa * highCharge.PulseWidthUs / 1000.0 <= 25.0001);

        // 3. Repeated manual clicks accumulate continuous EMS duration and trigger Anti-Tetanus rest
        for (int i = 0; i < 15; i++)
        {
            var pulse = new EmsFrameParameters(MaxCurrentMa: 30.0f, FrequencyHz: 80.0f, PulseWidthUs: 200.0f, Enabled: true);
            guard.TryValidateManualEmsTest(ref pulse, pulseDurationMs: 250.0);
            if (guard.IsAntiTetanusResting)
                break;
        }
        Assert.True(guard.IsAntiTetanusResting);

        var blockedDuringRest = new EmsFrameParameters(MaxCurrentMa: 30.0f, FrequencyHz: 80.0f, PulseWidthUs: 200.0f, Enabled: true);
        Assert.False(guard.TryValidateManualEmsTest(ref blockedDuringRest, pulseDurationMs: 200.0));
        Assert.False(blockedDuringRest.Enabled);

        // 4. Kill-switch blocks manual EMS test until reset
        guard.ResetKillSwitch();
        guard.TriggerEmergencyKillSwitch();
        var blockedByKillSwitch = new EmsFrameParameters(MaxCurrentMa: 30.0f, FrequencyHz: 80.0f, PulseWidthUs: 200.0f, Enabled: true);
        Assert.False(guard.TryValidateManualEmsTest(ref blockedByKillSwitch, pulseDurationMs: 200.0));
        Assert.False(blockedByKillSwitch.Enabled);
    }
}
