using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class AudioToHapticsProcessorTests
{
    private const int SampleRate = 48000;
    private const int HopSamplesInterleaved = AudioToHapticsProcessor.HopFrames * 2;

    private static short[] CreateStereoTone(
        int frameCount,
        float freqHz,
        float leftAmplitude,
        float rightAmplitude,
        float secondaryFreqHz = 0f,
        float secondaryRatio = 0f)
    {
        var buffer = new short[frameCount * 2];
        for (int i = 0; i < frameCount; i++)
        {
            double t = (double)i / SampleRate;
            double s = Math.Sin(2.0 * Math.PI * freqHz * t);
            if (secondaryFreqHz > 0f && secondaryRatio > 0f)
            {
                s = (s + secondaryRatio * Math.Sin(2.0 * Math.PI * secondaryFreqHz * t)) / (1.0 + secondaryRatio);
            }

            float sampleL = Math.Clamp((float)(s * leftAmplitude), -1f, 1f);
            float sampleR = Math.Clamp((float)(s * rightAmplitude), -1f, 1f);
            buffer[i * 2] = (short)MathF.Round(sampleL * 32767f);
            buffer[i * 2 + 1] = (short)MathF.Round(sampleR * 32767f);
        }
        return buffer;
    }

    private static void FeedSilence(AudioToHapticsProcessor processor, long startMs, int steps, int stepMs = 10)
    {
        var silence = new short[HopSamplesInterleaved];
        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[4];
        for (int s = 0; s < steps; s++)
        {
            processor.ProcessPcm16Stereo(silence, startMs + (long)s * stepMs, packets);
        }
    }

    [Fact]
    public void Silence_ProducesZeroPackets_AndZeroPeakLevel()
    {
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Full,
            Sensitivity: 0.90f,
            BassGain: 1.50f,
            AllowImpactEms: true,
            AutoPauseOnMod: true));

        var silence = new short[HopSamplesInterleaved * 4];
        Span<LH_EventPacket> output = stackalloc LH_EventPacket[8];

        int count = processor.ProcessPcm16Stereo(silence, nowTickMs: 0, output);
        Assert.Equal(0, count);
        Assert.Equal(0.0f, processor.CurrentPeakLevel, 5);
    }

    [Fact]
    public void ImpactBurst_WithAllowImpactEmsFalse_AlwaysSetsSuppressEms()
    {
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Impact,
            Sensitivity: 0.75f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: true));

        var impact = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 130f, 0.90f, 0.90f, 600f, 0.9f);
        Span<LH_EventPacket> output = stackalloc LH_EventPacket[4];

        int count = processor.ProcessPcm16Stereo(impact, nowTickMs: 100, output);
        Assert.True(count >= 1);
        Assert.True((output[0].flags & LH_Flags.SuppressEms) != 0);
        Assert.True((output[0].flags & LH_Flags.PreferEms) == 0);
        Assert.True(processor.CurrentPeakLevel > 0.50f);
    }

    [Fact]
    public void ImpactBurst_WithAllowImpactEmsTrue_Enforces180msEmsCooldown()
    {
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Impact,
            Sensitivity: 0.85f,
            BassGain: 1.0f,
            AllowImpactEms: true,
            AutoPauseOnMod: false));

        var strongBurst = CreateStereoTone(AudioToHapticsProcessor.HopFrames, 130f, 0.95f, 0.95f, 600f, 0.9f);
        Span<LH_EventPacket> output = stackalloc LH_EventPacket[4];

        // Uderzenie #1 w t=0 ms -> silny transjent (energy >= 0.72) z PreferEms
        int c1 = processor.ProcessPcm16Stereo(strongBurst, nowTickMs: 0, output);
        Assert.Equal(1, c1);
        Assert.True(output[0].energy >= 0.72f);
        Assert.True((output[0].flags & LH_Flags.PreferEms) != 0);
        Assert.True((output[0].flags & LH_Flags.SuppressEms) == 0);

        // Chwilowa cisza między uderzeniami, aby obwiednia mogła ponownie narosnąć
        FeedSilence(processor, startMs: 10, steps: 4, stepMs: 10);

        // Uderzenie #2 w t=60 ms (< 180 ms cooldownu EMS) -> wibracja zostaje, ale EMS musi być zablokowany (SuppressEms)
        int c2 = processor.ProcessPcm16Stereo(strongBurst, nowTickMs: 60, output);
        Assert.Equal(1, c2);
        Assert.True((output[0].flags & LH_Flags.SuppressEms) != 0);
        Assert.True((output[0].flags & LH_Flags.PreferEms) == 0);

        FeedSilence(processor, startMs: 70, steps: 11, stepMs: 10);

        // Uderzenie #3 w t=200 ms (>= 180 ms od pierwszego uderzenia z EMS) -> PreferEms ponownie aktywne
        int c3 = processor.ProcessPcm16Stereo(strongBurst, nowTickMs: 200, output);
        Assert.Equal(1, c3);
        Assert.True((output[0].flags & LH_Flags.PreferEms) != 0);
        Assert.True((output[0].flags & LH_Flags.SuppressEms) == 0);
    }

    [Fact]
    public void BassMode_SubBass40Hz_EmitsEnvironmentWithSuppressEmsEvenWhenAllowEmsTrue()
    {
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Bass,
            Sensitivity: 0.80f,
            BassGain: 1.50f,
            AllowImpactEms: true,
            AutoPauseOnMod: false));

        var subBass = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 40f, 0.85f, 0.85f);
        Span<LH_EventPacket> output = stackalloc LH_EventPacket[4];

        int count = processor.ProcessPcm16Stereo(subBass, nowTickMs: 0, output);
        Assert.True(count >= 1);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(LH_BusID.Environment, output[i].bus_id);
            Assert.True((output[i].flags & LH_Flags.SuppressEms) != 0);
            Assert.True((output[i].flags & LH_Flags.PreferEms) == 0);
        }
    }

    [Fact]
    public void StereoPanning_LeftAndRightChannelsMapToTcsXAxis()
    {
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Impact,
            Sensitivity: 0.85f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false));

        Span<LH_EventPacket> output = stackalloc LH_EventPacket[4];

        var leftOnly = CreateStereoTone(AudioToHapticsProcessor.HopFrames, 130f, 0.90f, 0.0f, 600f, 0.9f);
        int leftCount = processor.ProcessPcm16Stereo(leftOnly, nowTickMs: 0, output);
        Assert.Equal(1, leftCount);
        Assert.True(output[0].entry_pos_x < -0.50f, $"Left channel must pan to negative X (got {output[0].entry_pos_x})");

        processor.Reset();

        var rightOnly = CreateStereoTone(AudioToHapticsProcessor.HopFrames, 130f, 0.0f, 0.90f, 600f, 0.9f);
        int rightCount = processor.ProcessPcm16Stereo(rightOnly, nowTickMs: 0, output);
        Assert.Equal(1, rightCount);
        Assert.True(output[0].entry_pos_x > 0.50f, $"Right channel must pan to positive X (got {output[0].entry_pos_x})");
    }

    [Fact]
    public void AutoPauseOnMod_SuppressesEmissionFor1500MsThenResumesAutomatically()
    {
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Full,
            Sensitivity: 0.85f,
            BassGain: 1.25f,
            AllowImpactEms: false,
            AutoPauseOnMod: true));

        var burst = CreateStereoTone(AudioToHapticsProcessor.HopFrames, 130f, 0.90f, 0.90f, 600f, 0.8f);
        Span<LH_EventPacket> output = stackalloc LH_EventPacket[4];

        processor.NotifyExternalTelemetry(nowTickMs: 1000);

        int suppressedCount = processor.ProcessPcm16Stereo(burst, nowTickMs: 1500, output);
        Assert.Equal(0, suppressedCount);
        Assert.True(processor.IsAutoPausedByMod);

        int stillSuppressedCount = processor.ProcessPcm16Stereo(burst, nowTickMs: 2420, output);
        Assert.Equal(0, stillSuppressedCount);
        Assert.True(processor.IsAutoPausedByMod);

        // Cisza w oknie < 1500 ms pozwala filtrom opaść przed granicą 2500 ms
        FeedSilence(processor, startMs: 2430, steps: 10, stepMs: 6);
        Assert.True(processor.IsAutoPausedByMod);

        // Dokładnie na granicy >= 1500 ms (2500 - 1000 == 1500) emisja wraca automatycznie
        int resumedCount = processor.ProcessPcm16Stereo(burst, nowTickMs: 2500, output);
        Assert.True(resumedCount >= 1);
        Assert.False(processor.IsAutoPausedByMod);
    }

    [Fact]
    public void BeatPunch360_And_SubBassClub_ExciteBothFrontAndBackVestMotors_AndRespectBackIntensityZero()
    {
        var topology = DeviceTopologies.CreateTrueGearVest();
        var kickAndSnare = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 55f, 0.85f, 0.85f, 220f, 0.6f);
        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[8];

        foreach (var mode in new[] { AudioToHapticsMode.BeatPunch360, AudioToHapticsMode.Bass })
        {
            var processor = new AudioToHapticsProcessor(SampleRate);
            processor.UpdateSettings(new AudioToHapticsSettings(
                Enabled: true,
                Mode: mode,
                Sensitivity: 0.80f,
                BassGain: 1.30f,
                AllowImpactEms: false,
                AutoPauseOnMod: false,
                BackIntensity: 0.90f));

            using var engine = new LoomLiteEngine();
            using var mock = new MockHardwareBridge(topology);
            mock.Initialize();
            engine.RegisterBridge(mock);

            int count = processor.ProcessPcm16Stereo(kickAndSnare, nowTickMs: 100, packets);
            Assert.True(count >= 2, $"Mode {mode} must emit both Front and Back packets (got {count})");

            for (int i = 0; i < count; i++)
            {
                engine.EnqueuePacket(in packets[i], sourceKey: AudioToHapticsProcessor.AudioSourceKey);
            }

            engine.ProcessTick(6.0);
            Assert.NotNull(mock.LastFrame);
            float frontPeak = mock.LastFrame!.Gains.Take(20).Max();
            float backPeak = mock.LastFrame.Gains.Skip(20).Take(20).Max();
            Assert.True(frontPeak > 0.25f, $"Mode {mode} must excite Front motors (got {frontPeak})");
            Assert.True(backPeak > 0.25f, $"Mode {mode} must excite Back motors (got {backPeak})");

            // Przy BackIntensity = 0 tył kamizelki pozostaje cichy
            processor.Reset();
            processor.UpdateSettings(new AudioToHapticsSettings(
                Enabled: true,
                Mode: mode,
                Sensitivity: 0.80f,
                BassGain: 1.30f,
                AllowImpactEms: false,
                AutoPauseOnMod: false,
                BackIntensity: 0.0f));

            using var engineFrontOnly = new LoomLiteEngine();
            using var mockFrontOnly = new MockHardwareBridge(topology);
            mockFrontOnly.Initialize();
            engineFrontOnly.RegisterBridge(mockFrontOnly);

            int frontCount = processor.ProcessPcm16Stereo(kickAndSnare, nowTickMs: 100, packets);
            Assert.True(frontCount >= 1);
            for (int i = 0; i < frontCount; i++)
            {
                engineFrontOnly.EnqueuePacket(in packets[i], sourceKey: AudioToHapticsProcessor.AudioSourceKey);
            }

            engineFrontOnly.ProcessTick(6.0);
            Assert.True(mockFrontOnly.LastFrame!.Gains.Take(20).Max() > 0.25f);
            Assert.Equal(0.0f, mockFrontOnly.LastFrame.Gains.Skip(20).Take(20).Max(), 4);
        }
    }

    [Fact]
    public void FrequencyWave_MapsLowBassToLowerTorsoAndCrispHighsToUpperShoulders()
    {
        var topology = DeviceTopologies.CreateBhapticsX40();
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.FrequencyWave,
            Sensitivity: 0.80f,
            BassGain: 1.25f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.90f));

        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[16];

        // 1. Niski sub-bas 45 Hz -> dolne rzędy torsu (Y < -0.2) z przodu i z tyłu
        var subTone = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 45f, 0.85f, 0.85f);
        int subCount = processor.ProcessPcm16Stereo(subTone, nowTickMs: 0, packets);
        Assert.True(subCount >= 2);
        Assert.Contains(packets[..subCount].ToArray(), p => p.entry_pos_y < -0.2f && p.entry_pos_z > 0.8f);
        Assert.Contains(packets[..subCount].ToArray(), p => p.entry_pos_y < -0.2f && p.entry_pos_z < -0.8f);

        using (var engineLow = new LoomLiteEngine())
        using (var mockLow = new MockHardwareBridge(topology))
        {
            mockLow.Initialize();
            engineLow.RegisterBridge(mockLow);
            for (int i = 0; i < subCount; i++) engineLow.EnqueuePacket(in packets[i]);
            engineLow.ProcessTick(6.0);

            float lowerMotors = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.Y <= -0.40f).Max(i => mockLow.LastFrame!.Gains[i]);
            float upperMotors = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.Y >= 0.40f).Max(i => mockLow.LastFrame!.Gains[i]);
            Assert.True(lowerMotors > upperMotors + 0.15f, $"Low bass must favor lower row ({lowerMotors}) over upper ({upperMotors})");
        }

        // 2. Wysoki transjent hi-hat 2500 Hz -> górne rzędy barków (Y > +0.4)
        processor.Reset();
        var crispTone = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 2500f, 0.85f, 0.85f);
        int crispCount = processor.ProcessPcm16Stereo(crispTone, nowTickMs: 100, packets);
        Assert.True(crispCount >= 2);
        Assert.Contains(packets[..crispCount].ToArray(), p => p.entry_pos_y > 0.40f && p.entry_pos_z > 0.8f);
        Assert.Contains(packets[..crispCount].ToArray(), p => p.entry_pos_y > 0.40f && p.entry_pos_z < -0.8f);

        using (var engineHi = new LoomLiteEngine())
        using (var mockHi = new MockHardwareBridge(topology))
        {
            mockHi.Initialize();
            engineHi.RegisterBridge(mockHi);
            for (int i = 0; i < crispCount; i++) engineHi.EnqueuePacket(in packets[i]);
            // Sample at 2.0 ms to capture the crisp hi-hat transient peak before convex exponential decay
            engineHi.ProcessTick(2.0);

            float upperMotors = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.Y >= 0.40f).Max(i => mockHi.LastFrame!.Gains[i]);
            float lowerMotors = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.Y <= -0.40f).Max(i => mockHi.LastFrame!.Gains[i]);
            Assert.True(upperMotors > lowerMotors + 0.15f, $"Hi-hat must favor upper shoulders ({upperMotors}) over lower ({lowerMotors})");
        }
    }

    [Fact]
    public void SurroundMidSide_RoutesInPhaseMidToFront_AndOutOfPhaseSideToBack()
    {
        var topology = DeviceTopologies.CreateBhapticsX40();
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.SurroundMidSide,
            Sensitivity: 0.80f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.95f));

        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[8];

        // 1. Sygnał w fazie Mid (L == +R, 220 Hz) -> przód kamizelki
        var midBurst = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 220f, 0.85f, 0.85f);
        int midCount = processor.ProcessPcm16Stereo(midBurst, nowTickMs: 0, packets);
        Assert.True(midCount >= 1);

        using (var engineMid = new LoomLiteEngine())
        using (var mockMid = new MockHardwareBridge(topology))
        {
            mockMid.Initialize();
            engineMid.RegisterBridge(mockMid);
            for (int i = 0; i < midCount; i++) engineMid.EnqueuePacket(in packets[i]);
            engineMid.ProcessTick(6.0);

            float frontPeak = mockMid.LastFrame!.Gains.Take(20).Max();
            float backPeak = mockMid.LastFrame.Gains.Skip(20).Take(20).Max();
            Assert.True(frontPeak > 0.20f);
            Assert.True(frontPeak > backPeak * 2.0f, $"In-phase Mid must favor Front ({frontPeak}) over Back ({backPeak})");
        }

        // 2. Sygnał przeciwfazowy Side (L == -R, 220 Hz) -> plecy kamizelki
        processor.Reset();
        var sideBurst = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 220f, 0.85f, -0.85f);
        int sideCount = processor.ProcessPcm16Stereo(sideBurst, nowTickMs: 100, packets);
        Assert.True(sideCount >= 1);

        using (var engineSide = new LoomLiteEngine())
        using (var mockSide = new MockHardwareBridge(topology))
        {
            mockSide.Initialize();
            engineSide.RegisterBridge(mockSide);
            for (int i = 0; i < sideCount; i++) engineSide.EnqueuePacket(in packets[i]);
            engineSide.ProcessTick(6.0);

            float frontPeak = mockSide.LastFrame!.Gains.Take(20).Max();
            float backPeak = mockSide.LastFrame.Gains.Skip(20).Take(20).Max();
            Assert.True(backPeak > 0.20f);
            Assert.True(backPeak > frontPeak * 2.0f, $"Out-of-phase Side must favor Back ({backPeak}) over Front ({frontPeak})");
        }
    }

    [Fact]
    public void BeatPunch360_SuppressesContinuousVocalTone_WhilePassingRhythmicBeats()
    {
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.BeatPunch360,
            Sensitivity: 0.75f,
            BassGain: 1.15f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.90f));

        // 1. Ciągły (spójny fazowo) ton wokalny 480 Hz w centrum (L == R) — po początkowej adaptacji Vocal Guard wycisza emisję do 0
        int totalVocalFrames = AudioToHapticsProcessor.HopFrames * 120;
        var continuousVocal = CreateStereoTone(totalVocalFrames, 480f, 0.55f, 0.55f);
        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[8];

        int steadyPackets = 0;
        int hopShorts = AudioToHapticsProcessor.HopFrames * 2;
        for (int h = 0; h < 120; h++)
        {
            long tMs = (long)Math.Round(h * (AudioToHapticsProcessor.HopFrames * 1000.0 / SampleRate));
            int c = processor.ProcessPcm16Stereo(continuousVocal.AsSpan(h * hopShorts, hopShorts), tMs, packets);
            if (h >= 60) // druga połowa (> 320 ms) po adaptacji obwiedni wolnej
            {
                steadyPackets += c;
            }
        }
        Assert.Equal(0, steadyPackets);

        // 2. Po krótkiej przerwie rytmiczne uderzenia stopy (60 Hz) co 120 ms muszą wyzwalać pakiety bitu
        FeedSilence(processor, startMs: 700, steps: 6, stepMs: 6);
        var kick = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 60f, 0.85f, 0.85f);

        int beat1 = processor.ProcessPcm16Stereo(kick, nowTickMs: 760, packets);
        Assert.True(beat1 >= 2, "First kick beat must excite Front and Back");

        FeedSilence(processor, startMs: 780, steps: 8, stepMs: 10);
        int beat2 = processor.ProcessPcm16Stereo(kick, nowTickMs: 880, packets);
        Assert.True(beat2 >= 2, "Second kick beat after 120ms must excite Front and Back");
    }

    [Fact]
    public void TrueGearBlePacketEncoder_RelativeThreshold_RejectsLowHvbapSkirtMotors()
    {
        float[] gains = new float[40];
        gains[5] = 0.85f;  // Rząd 1, Kolumna 1 (Grupa G1, bit 0x0200)
        gains[6] = 0.85f;  // Rząd 1, Kolumna 2 (Grupa G4, bit 0x4000)
        gains[0] = 0.15f;  // Ogonek < 35% z 0.85 (0.2975) -> musi zostać odrzucony (G1 nie dostaje 0x8000)
        gains[19] = 0.15f; // Ogonek -> odrzucony (G4 nie dostaje 0x0040)
        gains[39] = 0.15f; // Ogonek tyłu -> odrzucony (G3 == 0x0000)

        byte[] frame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(gains, vestIntensityPct: 80);

        Assert.Equal(20, frame.Length);
        // G1 = 0x0200 (tylko silnik 5, bez silnika 0)
        Assert.Equal(0x02, frame[11]);
        Assert.Equal(0x00, frame[12]);
        // G2 = 0x0000
        Assert.Equal(0x00, frame[13]);
        Assert.Equal(0x00, frame[14]);
        // G3 = 0x0000 (bez ogona z silnika 39)
        Assert.Equal(0x00, frame[15]);
        Assert.Equal(0x00, frame[16]);
        // G4 = 0x4000 (tylko silnik 6, bez silnika 19)
        Assert.Equal(0x40, frame[17]);
        Assert.Equal(0x00, frame[18]);
    }

    [Fact]
    public void AllModes_NeverEmitCriticalImpact_AvoidingSelfDucking()
    {
        var complexMusic = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 55f, 0.85f, 0.45f, 450f, 0.7f);
        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[16];

        foreach (var mode in Enum.GetValues<AudioToHapticsMode>())
        {
            var processor = new AudioToHapticsProcessor(SampleRate);
            processor.UpdateSettings(new AudioToHapticsSettings(
                Enabled: true,
                Mode: mode,
                Sensitivity: 0.90f,
                BassGain: 1.50f,
                AllowImpactEms: true,
                AutoPauseOnMod: false,
                BackIntensity: 0.95f));

            int count = processor.ProcessPcm16Stereo(complexMusic, nowTickMs: 100, packets);
            Assert.True(count >= 1, $"Mode {mode} must emit packets for multi-band signal");
            for (int i = 0; i < count; i++)
            {
                Assert.NotEqual(LH_BusID.CriticalImpact, packets[i].bus_id);
            }
        }
    }

    [Fact]
    public void ClubSubwoofer360_WithRealisticMusicLevel_ProducesStrongFrontAndBackOutput()
    {
        var topology = DeviceTopologies.CreateTrueGearVest();
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Bass,
            Sensitivity: 0.80f,
            BassGain: 1.30f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.90f));

        var realisticMusic = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 55f, 0.22f, 0.22f);
        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[8];

        int count = processor.ProcessPcm16Stereo(realisticMusic, nowTickMs: 100, packets);
        Assert.True(count >= 2);

        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(topology);
        mock.Initialize();
        engine.RegisterBridge(mock);

        for (int i = 0; i < count; i++)
            engine.EnqueuePacket(in packets[i], sourceKey: AudioToHapticsProcessor.AudioSourceKey);

        engine.ProcessTick(8.0);
        Assert.NotNull(mock.LastFrame);
        float frontPeak = mock.LastFrame!.Gains.Take(20).Max();
        float backPeak = mock.LastFrame.Gains.Skip(20).Take(20).Max();
        Assert.True(frontPeak > 0.55f, $"Expected strong front output (>0.55), got {frontPeak}");
        Assert.True(backPeak > 0.55f, $"Expected strong back output (>0.55), got {backPeak}");
    }

    [Fact]
    public void ManualGainMode_BypassesAgc_AndRespectsGainGateAndBandEq()
    {
        // Pełny okres 45 Hz (~22 ms) o niskiej amplitudzie 0.07 (pod poziomem AGC)
        var weakSub = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 4, 45f, 0.07f, 0.07f);
        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[16];

        // 1. Wysoka bramka ManualGate przy ManualGain = 1.0 wycisza słaby sygnał do zera
        var gatedProcessor = new AudioToHapticsProcessor(SampleRate);
        gatedProcessor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.FrequencyWave,
            Sensitivity: 0.80f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.90f,
            AutoGainControl: false,
            ManualGain: 1.0f,
            ManualGate: 0.25f));

        int gatedCount = gatedProcessor.ProcessPcm16Stereo(weakSub, nowTickMs: 100, packets);
        Assert.Equal(0, gatedCount);

        // 2. Niski próg bramki + wysokie wzmocnienie ManualGain odblokowuje mocne pakiety
        var boostedProcessor = new AudioToHapticsProcessor(SampleRate);
        boostedProcessor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.FrequencyWave,
            Sensitivity: 0.80f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.90f,
            AutoGainControl: false,
            ManualGain: 3.8f,
            ManualGate: 0.02f,
            SubBandGain: 1.6f));

        int boostedCount = boostedProcessor.ProcessPcm16Stereo(weakSub, nowTickMs: 100, packets);
        Assert.True(boostedCount >= 2);
        Assert.Contains(packets[..boostedCount].ToArray(), p => p.entry_pos_y < -0.50f && p.energy > 0.35f);

        // 3. Wyzerowanie SubBandGain tłumi dolny pas w FrequencyWave dla tonu 45 Hz
        var mutedSubEqProcessor = new AudioToHapticsProcessor(SampleRate);
        mutedSubEqProcessor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.FrequencyWave,
            Sensitivity: 0.80f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.90f,
            AutoGainControl: false,
            ManualGain: 3.8f,
            ManualGate: 0.02f,
            SubBandGain: 0.0f));

        int mutedSubCount = mutedSubEqProcessor.ProcessPcm16Stereo(weakSub, nowTickMs: 100, packets);
        Assert.DoesNotContain(packets[..mutedSubCount].ToArray(), p => p.entry_pos_y < -0.50f);
    }

    [Fact]
    public void PulseHoldScale_ModulatesEmittedDecayDuration()
    {
        var tone = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 55f, 0.80f, 0.80f);
        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[16];

        var shortProc = new AudioToHapticsProcessor(SampleRate);
        shortProc.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Bass,
            Sensitivity: 0.80f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            PulseHoldScale: 0.60f));
        int shortCount = shortProc.ProcessPcm16Stereo(tone, nowTickMs: 100, packets);
        Assert.True(shortCount >= 1);
        float shortDecay = packets[0].decay_ms;

        var longProc = new AudioToHapticsProcessor(SampleRate);
        longProc.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.Bass,
            Sensitivity: 0.80f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            PulseHoldScale: 1.80f));
        int longCount = longProc.ProcessPcm16Stereo(tone, nowTickMs: 100, packets);
        Assert.True(longCount >= 1);
        float longDecay = packets[0].decay_ms;

        Assert.True(longDecay > shortDecay * 1.8f, $"Expected longDecay ({longDecay}) > 1.8x shortDecay ({shortDecay})");
    }

    [Fact]
    public void SurroundMidSide_ModerateLeftRightPan_SeparatesLeftAndRightVestColumns()
    {
        var topology = DeviceTopologies.CreateTrueGearVest();
        var processor = new AudioToHapticsProcessor(SampleRate);
        processor.UpdateSettings(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.SurroundMidSide,
            Sensitivity: 0.85f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: false,
            BackIntensity: 0.90f));

        Span<LH_EventPacket> packets = stackalloc LH_EventPacket[8];

        // Umiarkowana panorama 70/30 w lewo
        var leftLeaning = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 220f, 0.70f, 0.30f);
        int leftCount = processor.ProcessPcm16Stereo(leftLeaning, nowTickMs: 100, packets);
        Assert.True(leftCount >= 1);

        using var engineLeft = new LoomLiteEngine();
        using var mockLeft = new MockHardwareBridge(topology);
        mockLeft.Initialize();
        engineLeft.RegisterBridge(mockLeft);
        for (int i = 0; i < leftCount; i++) engineLeft.EnqueuePacket(in packets[i]);
        engineLeft.ProcessTick(6.0);

        float leftColPeak = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.X < -0.10f).Max(i => mockLeft.LastFrame!.Gains[i]);
        float rightColPeak = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.X > 0.10f).Max(i => mockLeft.LastFrame!.Gains[i]);
        Assert.True(leftColPeak > rightColPeak * 1.5f, $"Left 70/30 pan must favor left columns ({leftColPeak}) over right ({rightColPeak})");

        // Umiarkowana panorama 30/70 w prawo
        processor.Reset();
        var rightLeaning = CreateStereoTone(AudioToHapticsProcessor.HopFrames * 2, 220f, 0.30f, 0.70f);
        int rightCount = processor.ProcessPcm16Stereo(rightLeaning, nowTickMs: 200, packets);
        Assert.True(rightCount >= 1);

        using var engineRight = new LoomLiteEngine();
        using var mockRight = new MockHardwareBridge(topology);
        mockRight.Initialize();
        engineRight.RegisterBridge(mockRight);
        for (int i = 0; i < rightCount; i++) engineRight.EnqueuePacket(in packets[i]);
        engineRight.ProcessTick(6.0);

        float leftColPeak2 = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.X < -0.10f).Max(i => mockRight.LastFrame!.Gains[i]);
        float rightColPeak2 = Enumerable.Range(0, 40).Where(i => topology[i].PositionTcs.X > 0.10f).Max(i => mockRight.LastFrame!.Gains[i]);
        Assert.True(rightColPeak2 > leftColPeak2 * 1.5f, $"Right 30/70 pan must favor right columns ({rightColPeak2}) over left ({leftColPeak2})");
    }
}
