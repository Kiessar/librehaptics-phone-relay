namespace LibreHaptics.HAL;

/// <summary>
/// Feedback telemetry parsed from a 20-byte TrueGear TX Notify packet (byte [3] == 0x81).
/// </summary>
public readonly record struct TrueGearTelemetry(
    ushort MainVoltageMv,
    byte MainBatteryPct,
    bool LeftArmEmsConnected,
    ushort LeftArmVoltageMv,
    byte LeftArmBatteryPct,
    bool RightArmEmsConnected,
    ushort RightArmVoltageMv,
    byte RightArmBatteryPct);

/// <summary>
/// Raw TrueGear BLE EMS pulse waveform type.
/// </summary>
public enum TrueGearBleEmsType : byte
{
    Once = 0x10,
    Const = 0x11,
    /// <summary>Soft fade-in ramp (StartI &lt; EndI) for deeper contraction without skin sting.</summary>
    FadeIn = 0x12
}

/// <summary>
/// Pure, testable 20-byte BLE packet encoder and 0x81 telemetry parser for TrueGear (ME02 / NUS).
/// Implements torso vibration frames (0x01, G1..G4 bitmasks, 120 ms window, 35 ms flow control,
/// 80 ms refresh, 0..235 hardware scaling), arm EMS frames (0x10/0x11/0x12), and TX Notify telemetry.
/// </summary>
public sealed class TrueGearBlePacketEncoder
{
    public const string DeviceNamePrefix = "Truegear";
    public const int PacketLength = 20;
    public const int MinFlowControlIntervalMs = 35;
    public const int VibroRefreshIntervalMs = 80;
    public const int MinErmHoldMs = 55;
    public const int ActiveBrakingMinErmHoldMs = 35;
    public const ushort DefaultVibroDurationMs = 120;
    public const int MaxVibroHardwareScale = 248;
    public const int MinKickHardwareScale = 48;
    public const float VibroGamma = 0.82f;
    public const float DefaultActivationFloorRatio = 0.40f;
    public const float MinActiveGainThreshold = 0.05f;

    public const byte HeaderByte = 0x68;
    public const byte TailByte = 0x16;
    public const byte ActionTypeShake = 0x01;
    public const byte TelemetryMarkerByte = 0x81;

    public const ushort EmsArmLeftMask = 0xF000;
    public const ushort EmsArmRightMask = 0xF000;

    public static Guid ServiceUuid { get; } = Guid.Parse("6e400001-b5a3-f393-e0a9-e50e24dcca9e");
    /// <summary>Vest RX characteristic (Write Without Response).</summary>
    public static Guid RxCharacteristicUuid { get; } = Guid.Parse("6e400002-b5a3-f393-e0a9-e50e24dcca9e");
    /// <summary>Vest TX characteristic (Notify for battery telemetry and EMS channel status).</summary>
    public static Guid TxCharacteristicUuid { get; } = Guid.Parse("6e400003-b5a3-f393-e0a9-e50e24dcca9e");
    public static Guid ClientCharacteristicConfigUuid { get; } = Guid.Parse("00002902-0000-1000-8000-00805f9b34fb");

    private const ushort FullGroupMask = 0xFFC0;

    /// <summary>
    /// Builds the optional vibration wake frame used ahead of EMS bursts.
    /// </summary>
    public static byte[] EncodeWakeFrame() =>
        [104, 104, 1, 2, 0, 0, 0, 1, 244, 0, 70, 255, 192, 255, 192, 255, 192, 255, 192, 22];

    /// <summary>
    /// Builds a 300 ms vibration test frame for the 4 outer upper front motors (0, 3, 4, 7),
    /// modulated by <paramref name="vestIntensityPct"/> (0-100%).
    /// </summary>
    public static byte[] EncodeTestVibrationFrame(byte vestIntensityPct = 70)
    {
        int clampedPct = Math.Clamp((int)vestIntensityPct, 0, 100);
        byte scaledPower = (byte)Math.Clamp((clampedPct * 180) / 100, 0, 255);
        if (clampedPct > 0 && scaledPower == 0) scaledPower = 1;

        return EncodeShakeFrame(
            canonicalMotorIndices: [0, 3, 4, 7],
            startIntensity0To255: scaledPower,
            endIntensity0To255: scaledPower,
            startTimeMs: 0,
            endTimeMs: 300,
            keep: false);
    }

    /// <summary>
    /// Sets the motor bit in Groups 1..4 for a canonical TrueGear motor index (0..19 front, 100..119 back).
    /// </summary>
    public static void ApplyMotorBitToGroups(
        int canonicalMotorIndex,
        ref ushort group1FrontLeft,
        ref ushort group2BackLeft,
        ref ushort group3BackRight,
        ref ushort group4FrontRight)
    {
        if (canonicalMotorIndex is >= 0 and <= 19)
        {
            int row = canonicalMotorIndex / 4;
            int col = canonicalMotorIndex % 4;
            if (col == 0) group1FrontLeft |= (ushort)(0x8000 >> row);
            else if (col == 1) group1FrontLeft |= (ushort)(0x0400 >> row);
            else if (col == 2) group4FrontRight |= (ushort)(0x8000 >> row);
            else group4FrontRight |= (ushort)(0x0400 >> row);
        }
        else if (canonicalMotorIndex is >= 100 and <= 119)
        {
            int local = canonicalMotorIndex - 100;
            int row = local / 4;
            int col = local % 4;
            if (col == 0) group2BackLeft |= (ushort)(0x8000 >> row);
            else if (col == 1) group2BackLeft |= (ushort)(0x0400 >> row);
            else if (col == 2) group3BackRight |= (ushort)(0x8000 >> row);
            else group3BackRight |= (ushort)(0x0400 >> row);
        }
    }

    /// <summary>
    /// Encodes a 20-byte torso vibration frame (ActionType = 0x01, intensity 0-255).
    /// </summary>
    public static byte[] EncodeShakeFrame(
        IEnumerable<int> canonicalMotorIndices,
        byte startIntensity0To255,
        byte endIntensity0To255,
        ushort startTimeMs = 0,
        ushort endTimeMs = DefaultVibroDurationMs,
        bool keep = false)
    {
        ushort g1 = 0, g2 = 0, g3 = 0, g4 = 0;
        foreach (int idx in canonicalMotorIndices)
        {
            ApplyMotorBitToGroups(idx, ref g1, ref g2, ref g3, ref g4);
        }

        return BuildShakePacket(g1, g2, g3, g4, startIntensity0To255, endIntensity0To255, startTimeMs, endTimeMs, keep);
    }

    /// <summary>
    /// Maps a normalized motor gain [0..1] and user vest slider (0-100%) to raw TrueGear PWM [0..255],
    /// compensating for ERM static friction deadzone while preserving linear-perceptual separation.
    /// </summary>
    public static byte MapGainToHardwareIntensity(float gain, byte vestIntensityPct)
    {
        if (vestIntensityPct == 0 || !float.IsFinite(gain) || gain <= MinActiveGainThreshold)
            return 0;

        float clampedGain = Math.Clamp(gain, 0f, 1f);
        float slider = Math.Clamp((int)vestIntensityPct, 0, 100) / 100.0f;
        float effectiveMax = MaxVibroHardwareScale * slider;
        float effectiveMinStart = slider >= 0.40f
            ? 34.0f + ((slider - 0.40f) / 0.60f) * (MinKickHardwareScale - 34.0f)
            : MathF.Max(1.0f, 34.0f * (slider / 0.40f));
        effectiveMinStart = MathF.Min(effectiveMinStart, effectiveMax);

        float norm = Math.Clamp((clampedGain - MinActiveGainThreshold) / (1.0f - MinActiveGainThreshold), 0f, 1f);
        float shaped = MathF.Pow(norm, VibroGamma);
        int intensity = (int)MathF.Round(effectiveMinStart + shaped * (effectiveMax - effectiveMinStart));
        return (byte)Math.Clamp(intensity, 1, 255);
    }

    /// <summary>
    /// Encodes all 40 torso motor gains [0..1] into a single 20-byte BLE frame using
    /// <see cref="DefaultActivationFloorRatio"/> so weak H-VBAP tails do not flood the 1-bit motor mask.
    /// </summary>
    public static byte[] EncodeSingleVibroFrame(
        ReadOnlySpan<float> actuatorGains,
        byte vestIntensityPct = 80,
        ushort durationMs = DefaultVibroDurationMs)
        => EncodeSingleVibroFrame(
            peakGains: actuatorGains,
            latestGains: actuatorGains,
            vestIntensityPct: vestIntensityPct,
            durationMsOverride: durationMs);

    /// <summary>
    /// Encodes a dual-buffered TrueGear BLE vibration frame (0x01) with hardware <c>startIntensity -&gt; endIntensity</c>
    /// ramping from window <paramref name="peakGains"/> to end-of-window <paramref name="latestGains"/>.
    /// Decaying transients emit a downward ramp and shortened packet duration (75-100 ms) for crisp ERM stop.
    /// </summary>
    public static byte[] EncodeSingleVibroFrame(
        ReadOnlySpan<float> peakGains,
        ReadOnlySpan<float> latestGains,
        byte vestIntensityPct = 80,
        ushort? durationMsOverride = null,
        float activationFloorRatio = DefaultActivationFloorRatio,
        bool activeBraking = false,
        float startGainOverride = -1f,
        float endGainOverride = -1f)
    {
        int motorCount = Math.Min(40, peakGains.Length);
        ushort g1 = 0, g2 = 0, g3 = 0, g4 = 0;
        float peakMax = 0f;

        for (int i = 0; i < motorCount; i++)
        {
            float g = float.IsFinite(peakGains[i]) ? Math.Clamp(peakGains[i], 0f, 1f) : 0f;
            if (g > peakMax) peakMax = g;
        }

        if (peakMax <= MinActiveGainThreshold || vestIntensityPct == 0)
        {
            return BuildShakePacket(0, 0, 0, 0, 0, 0, 0, durationMsOverride ?? DefaultVibroDurationMs, keep: false);
        }

        float clampedFloorRatio = float.IsFinite(activationFloorRatio) ? Math.Clamp(activationFloorRatio, 0.10f, 0.85f) : DefaultActivationFloorRatio;
        float activationFloor = MathF.Max(MinActiveGainThreshold, peakMax * clampedFloorRatio);
        float latestActiveMax = 0f;
        bool hasLatest = !latestGains.IsEmpty;

        for (int i = 0; i < motorCount; i++)
        {
            float gPeak = float.IsFinite(peakGains[i]) ? Math.Clamp(peakGains[i], 0f, 1f) : 0f;
            if (gPeak < activationFloor) continue;

            int canonical = TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(i);
            ApplyMotorBitToGroups(canonical, ref g1, ref g2, ref g3, ref g4);

            if (hasLatest)
            {
                float gLatest = i < latestGains.Length && float.IsFinite(latestGains[i])
                    ? Math.Clamp(latestGains[i], 0f, 1f)
                    : 0f;
                if (gLatest > latestActiveMax)
                    latestActiveMax = gLatest;
            }
        }

        if (!hasLatest)
            latestActiveMax = peakMax;

        bool anyMotorActive = (g1 | g2 | g3 | g4) != 0;
        if (!anyMotorActive)
        {
            return BuildShakePacket(0, 0, 0, 0, 0, 0, 0, durationMsOverride ?? DefaultVibroDurationMs, keep: false);
        }

        float effectiveStartGain = startGainOverride >= 0f ? Math.Clamp(startGainOverride, 0f, 1f) : peakMax;
        bool isDecaying = hasLatest && latestActiveMax < peakMax - 0.02f;
        bool isKickstartRamp = startGainOverride > peakMax + 0.01f;
        float effectiveEndGain = endGainOverride >= 0f
            ? Math.Clamp(endGainOverride, 0f, 1f)
            : (isDecaying ? latestActiveMax : peakMax);

        byte startIntensity = MapGainToHardwareIntensity(effectiveStartGain, vestIntensityPct);
        byte endIntensity = effectiveEndGain <= MinActiveGainThreshold
            ? (byte)0
            : MapGainToHardwareIntensity(effectiveEndGain, vestIntensityPct);

        if (!isDecaying && !isKickstartRamp && endGainOverride < 0f)
            endIntensity = startIntensity;

        ushort durationMs;
        if (durationMsOverride.HasValue)
        {
            durationMs = durationMsOverride.Value;
        }
        else if (isDecaying)
        {
            float dropRatio = Math.Clamp((peakMax - latestActiveMax) / MathF.Max(peakMax, 1e-4f), 0f, 1f);
            durationMs = activeBraking
                ? (ushort)Math.Clamp((int)MathF.Round(85f - 10f * dropRatio), 75, 85)
                : (ushort)Math.Clamp((int)MathF.Round(100f - 20f * dropRatio), 80, 100);
        }
        else if (isKickstartRamp)
        {
            durationMs = activeBraking ? (ushort)95 : (ushort)110;
        }
        else
        {
            durationMs = DefaultVibroDurationMs;
        }

        return BuildShakePacket(g1, g2, g3, g4, startIntensity, endIntensity, 0, durationMs, keep: false);
    }

    /// <summary>
    /// Generates a 20-byte zero vibration frame for all 40 torso motors (0xFFC0 in G1..G4, intensity 0).
    /// </summary>
    public static byte[] EncodeZeroShakeFrame() =>
        BuildShakePacket(FullGroupMask, FullGroupMask, FullGroupMask, FullGroupMask, 0, 0, 0, 20, keep: false);

    /// <summary>
    /// Computes EMS current value from normalized strength, slider percentage, and base power.
    /// </summary>
    public static ushort CalculateEmsCurrent(byte strength0To100, byte slider0To100, byte basePower = 2)
    {
        if (slider0To100 == 0 || strength0To100 == 0)
            return 0;

        uint baseVal = (uint)Math.Clamp((int)basePower, 1, 10) * 100u;
        uint clampedSlider = (uint)Math.Clamp((int)slider0To100, 0, 100);
        uint clampedStrength = (uint)Math.Clamp((int)strength0To100, 0, 100);

        uint current = (baseVal * (100u + 14u * clampedSlider)) / 1000u;
        current = (current * clampedStrength) / 100u;
        return (ushort)Math.Min(current, 0xFFFFu);
    }

    /// <summary>
    /// Builds a 20-byte arm EMS frame ([11..12]=startI BE, [13..14]=endI BE, [15..16]=bmpA, [17..18]=bmpB).
    /// </summary>
    public static byte[] EncodeArmEmsFrame(
        ushort current,
        bool leftArm,
        bool rightArm,
        TrueGearBleEmsType pulseType = TrueGearBleEmsType.FadeIn,
        ushort startMs = 0,
        ushort endMs = 180,
        byte interval = 2,
        byte startPercent = 35)
    {
        uint clampedStartPct = pulseType == TrueGearBleEmsType.FadeIn ? Math.Clamp((uint)startPercent, 10u, 100u) : 100u;
        ushort startI = (ushort)Math.Min(((uint)current * clampedStartPct) / 100u, 0xFFFFu);
        ushort endI = current;

        ushort bmpA = leftArm ? EmsArmLeftMask : (ushort)0x0000;
        ushort bmpB = rightArm ? EmsArmRightMask : (ushort)0x0000;

        var frame = new byte[PacketLength];
        frame[0] = HeaderByte;
        frame[1] = HeaderByte;
        frame[2] = 0x01;
        frame[3] = (byte)pulseType;
        frame[4] = 22;
        WriteUInt16BigEndian(frame, 5, startMs);
        WriteUInt16BigEndian(frame, 7, endMs);
        frame[9] = interval;
        frame[10] = 0x00;
        WriteUInt16BigEndian(frame, 11, startI);
        WriteUInt16BigEndian(frame, 13, endI);
        WriteUInt16BigEndian(frame, 15, bmpA);
        WriteUInt16BigEndian(frame, 17, bmpB);
        frame[19] = TailByte;
        return frame;
    }

    /// <summary>
    /// Generates a 20-byte emergency zero frame clearing EMS on both arm channels (current = 0).
    /// </summary>
    public static byte[] EncodeZeroEmsFrame() =>
        EncodeArmEmsFrame(0, leftArm: true, rightArm: true, TrueGearBleEmsType.Once, 0, 20, interval: 1, startPercent: 100);

    /// <summary>
    /// Parses a 20-byte TX Notify telemetry packet ([0..1] == 0x68 0x68, [3] == 0x81).
    /// </summary>
    public static bool TryParseTelemetry(ReadOnlySpan<byte> packet, out TrueGearTelemetry telemetry)
    {
        if (packet.Length < PacketLength ||
            packet[0] != HeaderByte ||
            packet[1] != HeaderByte ||
            packet[3] != TelemetryMarkerByte)
        {
            telemetry = default;
            return false;
        }

        ushort mainMv = ReadUInt16BigEndian(packet, 9);
        bool leftActive = packet[11] == 0x01;
        ushort leftMv = ReadUInt16BigEndian(packet, 13);
        bool rightActive = packet[15] == 0x01;
        ushort rightMv = ReadUInt16BigEndian(packet, 17);

        telemetry = new TrueGearTelemetry(
            MainVoltageMv: mainMv,
            MainBatteryPct: VoltageMvToBatteryPercent(mainMv),
            LeftArmEmsConnected: leftActive,
            LeftArmVoltageMv: leftMv,
            LeftArmBatteryPct: leftActive ? VoltageMvToBatteryPercent(leftMv) : (byte)0,
            RightArmEmsConnected: rightActive,
            RightArmVoltageMv: rightMv,
            RightArmBatteryPct: rightActive ? VoltageMvToBatteryPercent(rightMv) : (byte)0);

        return true;
    }

    /// <summary>
    /// Converts a 3.7V Li-Po cell voltage (3300 mV - 4150 mV) to battery percentage (0-100%).
    /// </summary>
    public static byte VoltageMvToBatteryPercent(ushort voltageMv)
    {
        if (voltageMv >= 4150) return 100;
        if (voltageMv <= 3300) return 0;
        int pct = ((voltageMv - 3300) * 100) / 850;
        return (byte)Math.Clamp(pct, 0, 100);
    }

    private static byte[] BuildShakePacket(
        ushort g1,
        ushort g2,
        ushort g3,
        ushort g4,
        byte startIntensity0To255,
        byte endIntensity0To255,
        ushort startTimeMs,
        ushort endTimeMs,
        bool keep)
    {
        var packet = new byte[PacketLength];
        packet[0] = HeaderByte;
        packet[1] = HeaderByte;
        packet[2] = 0x01;
        packet[3] = ActionTypeShake;
        packet[4] = keep ? (byte)0x01 : (byte)0x00;
        WriteUInt16BigEndian(packet, 5, startTimeMs);
        WriteUInt16BigEndian(packet, 7, endTimeMs);
        packet[9] = startIntensity0To255;
        packet[10] = endIntensity0To255;
        WriteUInt16BigEndian(packet, 11, g1);
        WriteUInt16BigEndian(packet, 13, g2);
        WriteUInt16BigEndian(packet, 15, g3);
        WriteUInt16BigEndian(packet, 17, g4);
        packet[19] = TailByte;
        return packet;
    }

    private static void WriteUInt16BigEndian(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)(value >> 8);
        buffer[offset + 1] = (byte)(value & 0xFF);
    }

    private static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> buffer, int offset) =>
        (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
}
