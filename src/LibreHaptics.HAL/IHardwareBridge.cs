using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

/// <summary>
/// Flagi modalności fizycznych wspieranych przez sterownik urządzenia haptycznego.
/// </summary>
[Flags]
public enum SupportedModalities : byte
{
    None = 0,
    Vibration = 1 << 0,
    EMS = 1 << 1,
    Thermal = 1 << 2,
    Pressure = 1 << 3,
    DirectPCM = 1 << 4
}

/// <summary>
/// Profil latencji fizycznej aktuatorów (Pre-Roll / czasy narastania i opadania).
/// </summary>
public readonly record struct ActuatorLatencyProfile(
    float RiseTimeMs,
    float FallTimeMs,
    bool SupportsBraking)
{
    public static ActuatorLatencyProfile Erm => new(26.0f, 45.0f, false);
    public static ActuatorLatencyProfile Lra => new(11.0f, 18.0f, true);
    public static ActuatorLatencyProfile Ems => new(0.05f, 0.05f, false);
    public static ActuatorLatencyProfile Vcm => new(0.8f, 1.5f, true);
}

/// <summary>
/// Per-frame vibration synthesis metadata forwarded from Loom to hardware bridges
/// (enables hardware braking / overdrive on capable actuators and ERM tuning in HAL bridges).
/// </summary>
public readonly record struct VibroFrameHints(
    bool ActiveBraking,
    float PeakSharpness,
    float DominantFreqHz,
    LH_WaveShape DominantWaveShape = LH_WaveShape.Sine,
    float DominantFreqGlideHz = 0f)
{
    public static VibroFrameHints Default => new(false, 0.5f, 0f, LH_WaveShape.Sine, 0f);
}

/// <summary>
/// Parametry klatki elektrostymulacji mięśni (EMS) poddane kontroli SafetyGuard.
/// </summary>
public readonly record struct EmsFrameParameters(
    float MaxCurrentMa,
    float FrequencyHz,
    float PulseWidthUs,
    bool Enabled = true)
{
    public static EmsFrameParameters Disabled => new(0f, 0f, 0f, false);
}

/// <summary>
/// Kontrakt warstwy abstrakcji sprzętowej (HAL) dla urządzeń haptycznych w LibreHaptics Player Lite.
/// </summary>
public interface IHardwareBridge : IDisposable
{
    /// <summary>Unikalny identyfikator mostka (np. "lh.bridge.bhaptics.ble").</summary>
    string BridgeId { get; }

    /// <summary>Nazwa wyświetlana w panelu UI.</summary>
    string DeviceName { get; }

    /// <summary>Wspierane modalności fizyczne urządzenia.</summary>
    SupportedModalities Modalities { get; }

    /// <summary>Czy mostek jest aktualnie połączony i gotowy do odbioru ramek.</summary>
    bool IsConnected { get; }

    /// <summary>Szacowany poziom baterii urządzenia (0..100%).</summary>
    byte BatteryLevelPct { get; }

    /// <summary>Zwraca profil latencji Pre-Roll urządzenia.</summary>
    ActuatorLatencyProfile GetLatencyProfile();

    /// <summary>
    /// Maximum safe envelope texture modulation frequency (Hz) supported by this bridge's
    /// actuator and transport cadence without aliasing (0 disables Loom texture modulation).
    /// </summary>
    float MaxTextureModulationHz => GetLatencyProfile().SupportsBraking ? 250f : 0f;

    /// <summary>Zwraca topologię aktuatorów zmapowaną do układu współrzędnych TCS.</summary>
    IReadOnlyList<ActuatorDefinition> GetActuatorTopology();

    /// <summary>Inicjalizuje mostek i nawiązuje połączenie.</summary>
    bool Initialize();

    /// <summary>Zamyka połączenie i zwalnia zasoby transportowe.</summary>
    void Shutdown();

    /// <summary>
    /// Przekazuje znormalizowaną klatkę wzmocnień [0..1] w kolejności topologii z <see cref="GetActuatorTopology"/>
    /// oraz opcjonalne parametry EMS.
    /// </summary>
    void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null);

    /// <summary>
    /// Submits a normalized actuator gain frame [0..1], optional EMS parameters, and per-frame
    /// vibration synthesis hints. Existing bridges that only implement the two-parameter overload
    /// automatically receive the default delegation.
    /// </summary>
    void SubmitFrame(
        ReadOnlySpan<float> actuatorGains,
        EmsFrameParameters? ems,
        in VibroFrameHints hints) => SubmitFrame(actuatorGains, ems);

    /// <summary>
    /// Natychmiastowe zerowanie wyjść sprzętowych (0x00) z pominięciem kolejek i throttlingu.
    /// </summary>
    void EmergencyStop();
}
