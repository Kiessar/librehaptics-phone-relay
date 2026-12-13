namespace LibreHaptics.HAL;

/// <summary>
/// bHaptics device model for the BLE GATT packet encoder.
/// </summary>
public enum BhapticsDeviceModel
{
    TactSuitX40 = 0,
    TactSuitX16 = 1,
    TactosyArm = 2,
    TactalHead = 3,
    TactosyArmLeft = 4,
    TactosyArmRight = 5,
    Tactosy2ArmLeft = 6,
    Tactosy2ArmRight = 7
}

/// <summary>
/// Nordic UART GATT service and characteristic UUID configuration for bHaptics devices.
/// </summary>
public sealed record BhapticsGattProfile(
    Guid ServiceUuid,
    Guid TxCharacteristicUuid,
    Guid RxCharacteristicUuid,
    byte FrontCommandByte = 0x10,
    byte BackCommandByte = 0x11,
    int MaxPacketSize = 20)
{
    public static BhapticsGattProfile DefaultNordicUart { get; } = new(
        ServiceUuid: Guid.Parse("6e400001-b5a3-f393-e0a9-e50e24dcca9e"),
        TxCharacteristicUuid: Guid.Parse("6e400002-b5a3-f393-e0a9-e50e24dcca9e"),
        RxCharacteristicUuid: Guid.Parse("6e400003-b5a3-f393-e0a9-e50e24dcca9e"));

    /// <summary>Native bHaptics battery characteristic (0x0008 on service 6e400001, uint16 LE 0..100%).</summary>
    public static Guid BhapticsBatteryCharacteristicUuid { get; } = Guid.Parse("6e400008-b5a3-f393-e0a9-e50e24dcca9e");

    /// <summary>Standard BLE Battery Service (0x180F) and Battery Level characteristic (0x2A19, 1B 0..100%).</summary>
    public static Guid StandardBatteryServiceUuid { get; } = Guid.Parse("0000180f-0000-1000-8000-00805f9b34fb");
    public static Guid StandardBatteryLevelCharacteristicUuid { get; } = Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb");
    public static Guid ClientCharacteristicConfigUuid { get; } = Guid.Parse("00002902-0000-1000-8000-00805f9b34fb");
}

/// <summary>
/// Pure, testable PWM (0-100) / 4-bit nibble (0-15) BLE GATT frame encoder
/// for bHaptics TactSuit X40/X16 (and Air), Tactal, and Tactosy devices.
/// Platform-independent for reuse across Android, Linux, Windows, and unit tests.
/// </summary>
public sealed class BhapticsBlePacketEncoder
{
    /// <summary>Default perceptual ERM gamma curve (relaxed for knee soft-clipper).</summary>
    public const float DefaultVibroGamma = 0.86f;
    /// <summary>Minimum ERM motor spin-up hold duration before sending a zero frame (ms).</summary>
    public const int MinErmHoldMs = 45;
    /// <summary>Shortened ERM hold duration used when <see cref="VibroFrameHints.ActiveBraking"/> is set (ms).</summary>
    public const int ActiveBrakingMinErmHoldMs = 28;
    /// <summary>Minimum normalized gain required to light up a 4-bit ERM nibble in gamma mode.</summary>
    public const float MinGammaActiveGain = 0.06f;

    public BhapticsDeviceModel Model { get; }
    public BhapticsGattProfile Profile { get; }
    /// <summary>Physical motor count for the selected model.</summary>
    public int MotorCount { get; }
    /// <summary>BLE GATT payload byte length (2 nibbles per byte).</summary>
    public int PacketByteLength => (MotorCount + 1) / 2;

    public BhapticsBlePacketEncoder(
        BhapticsDeviceModel model = BhapticsDeviceModel.TactSuitX40,
        BhapticsGattProfile? profile = null)
    {
        Model = model;
        Profile = profile ?? BhapticsGattProfile.DefaultNordicUart;
        MotorCount = GetMotorCount(model);
    }

    /// <summary>
    /// Returns the motor count for a known bHaptics device model.
    /// </summary>
    public static int GetMotorCount(BhapticsDeviceModel model) => model switch
    {
        BhapticsDeviceModel.TactSuitX40 => 40,
        BhapticsDeviceModel.TactSuitX16 => 16,
        BhapticsDeviceModel.TactalHead => 6,
        BhapticsDeviceModel.TactosyArm => 3,
        BhapticsDeviceModel.TactosyArmLeft => 3,
        BhapticsDeviceModel.TactosyArmRight => 3,
        BhapticsDeviceModel.Tactosy2ArmLeft => 6,
        BhapticsDeviceModel.Tactosy2ArmRight => 6,
        _ => 40
    };

    /// <summary>
    /// Infers the bHaptics device model from its advertised BLE name.
    /// Returns <see langword="null"/> when the name does not uniquely identify a model.
    /// </summary>
    public static BhapticsDeviceModel? DetectModelFromDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        if (name.Contains("X16", StringComparison.OrdinalIgnoreCase))
            return BhapticsDeviceModel.TactSuitX16;

        if (name.Contains("X40", StringComparison.OrdinalIgnoreCase))
            return BhapticsDeviceModel.TactSuitX40;

        if ((name.Contains("TactSuit", StringComparison.OrdinalIgnoreCase) &&
             name.Contains("Air", StringComparison.OrdinalIgnoreCase)) ||
            ContainsWord(name, "Air"))
        {
            return BhapticsDeviceModel.TactSuitX16;
        }

        if (name.Contains("Tactal", StringComparison.OrdinalIgnoreCase))
            return BhapticsDeviceModel.TactalHead;

        if (name.Contains("Tactosy", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("TactSleeve", StringComparison.OrdinalIgnoreCase))
        {
            return BhapticsDeviceModel.TactosyArm;
        }

        return null;
    }

    private static bool ContainsWord(string text, string word)
    {
        int start = 0;
        while (start <= text.Length - word.Length)
        {
            int idx = text.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return false;

            bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int end = idx + word.Length;
            bool rightOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
                return true;

            start = idx + 1;
        }
        return false;
    }

    /// <summary>
    /// Encodes normalized actuator gains [0..1] into native bHaptics BLE GATT nibble packets:
    /// 4-bit nibbles (0..15) packed 2 motors per byte:
    /// - TactSuit X40 (40 motors): 20 bytes,
    /// - TactSuit X16 / Air (16 motors): 8 bytes,
    /// - Tactal (6 motors): 3 bytes,
    /// - Tactosy / TactSleeve L/R (3 motors): 2 bytes ([m0|m1, m2|0]).
    /// Uses linear encoding (100%, gamma = 1.0) for backward compatibility.
    /// </summary>
    public List<byte[]> EncodeFrame(ReadOnlySpan<float> actuatorGains)
    {
        int motorCount = Model switch
        {
            BhapticsDeviceModel.TactSuitX40 => 40,
            BhapticsDeviceModel.TactSuitX16 => 16,
            BhapticsDeviceModel.TactalHead => 6,
            BhapticsDeviceModel.TactosyArm or
            BhapticsDeviceModel.TactosyArmLeft or
            BhapticsDeviceModel.TactosyArmRight => 3,
            BhapticsDeviceModel.Tactosy2ArmLeft or
            BhapticsDeviceModel.Tactosy2ArmRight => 6,
            _ => Math.Clamp(actuatorGains.Length, 1, 40)
        };

        int byteCount = (motorCount + 1) / 2;
        var packet = new byte[byteCount];
        EncodeNibblePackedTo(actuatorGains, packet, motorCount, intensityPct: 100, gamma: 1.0f);
        return new List<byte[]>(1) { packet };
    }

    /// <summary>
    /// Zero-allocation encoding of normalized gains [0..1] into a pre-allocated <paramref name="destination"/> span
    /// with global intensity scaling (<paramref name="intensityPct"/>) and perceptual gamma (<paramref name="gamma"/>).
    /// Returns the number of bytes written (<see cref="PacketByteLength"/>).
    /// </summary>
    public int EncodeFrameTo(
        ReadOnlySpan<float> actuatorGains,
        Span<byte> destination,
        byte intensityPct = 100,
        float gamma = 1.0f)
    {
        int byteCount = PacketByteLength;
        if (destination.Length < byteCount)
            throw new ArgumentException($"Destination buffer must be at least {byteCount} bytes.", nameof(destination));

        EncodeNibblePackedTo(actuatorGains, destination, MotorCount, intensityPct, gamma);
        return byteCount;
    }

    /// <summary>
    /// Zero-allocation encoding of an all-zero frame into <paramref name="destination"/>.
    /// Returns the number of bytes written (<see cref="PacketByteLength"/>).
    /// </summary>
    public int EncodeZeroFrameTo(Span<byte> destination)
    {
        int byteCount = PacketByteLength;
        if (destination.Length < byteCount)
            throw new ArgumentException($"Destination buffer must be at least {byteCount} bytes.", nameof(destination));

        destination[..byteCount].Clear();
        return byteCount;
    }

    /// <summary>
    /// Generates an emergency zero frame clearing all channels (all nibbles = 0x0).
    /// </summary>
    public List<byte[]> EncodeZeroFrame()
    {
        return EncodeFrame(ReadOnlySpan<float>.Empty);
    }

    private static void EncodeNibblePackedTo(
        ReadOnlySpan<float> gains,
        Span<byte> destination,
        int motorCount,
        byte intensityPct,
        float gamma)
    {
        for (int i = 0; i < motorCount; i += 2)
        {
            byte hi = i < gains.Length ? QuantizeNibble0To15(gains[i], intensityPct, gamma) : (byte)0;
            byte lo = (i + 1 < motorCount && i + 1 < gains.Length)
                ? QuantizeNibble0To15(gains[i + 1], intensityPct, gamma)
                : (byte)0;
            destination[i / 2] = (byte)((hi << 4) | lo);
        }
    }

    public static byte QuantizeNibble0To15(float normalizedGain)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f) return 0;
        return (byte)Math.Clamp((int)MathF.Round(normalizedGain * 15f), 0, 15);
    }

    /// <summary>
    /// Quantizes normalized gain [0..1] to a 4-bit nibble [0..15] with percentage scaling and optional gamma.
    /// When gamma != 1.0, suppresses sub-ERM noise below <see cref="MinGammaActiveGain"/> (0.06) and guarantees
    /// nibble &gt;= 1 for active signals above threshold when intensityPct &gt; 0.
    /// </summary>
    public static byte QuantizeNibble0To15(float normalizedGain, byte intensityPct, float gamma)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f || intensityPct == 0)
            return 0;

        float clampedGain = Math.Clamp(normalizedGain, 0f, 1f);
        float scale = Math.Clamp((int)intensityPct, 0, 100) / 100f;

        if (!float.IsFinite(gamma) || gamma <= 0f || MathF.Abs(gamma - 1.0f) < 1e-4f)
            return (byte)Math.Clamp((int)MathF.Round(clampedGain * scale * 15f), 0, 15);

        if (clampedGain < MinGammaActiveGain)
            return 0;

        float shaped = MathF.Pow(clampedGain, gamma) * scale;
        int nibble = Math.Clamp((int)MathF.Round(shaped * 15f), 0, 15);
        if (nibble == 0)
            nibble = 1;

        return (byte)nibble;
    }

    public static byte QuantizePwm0To100(float normalizedGain)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f) return 0;
        return (byte)Math.Clamp((int)MathF.Round(normalizedGain * 100f), 0, 100);
    }
}
