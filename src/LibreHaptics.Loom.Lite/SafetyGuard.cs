using System.Diagnostics;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Statystyki pracy Strażnika Bezpieczeństwa (do podglądu diagnostycznego w UI).
/// </summary>
public readonly record struct SafetyStats(
    int ClampedPulseCount,
    int AntiTetanusCutoffs,
    int WatchdogTimeouts,
    double PeakChargeUc,
    bool KillSwitchActive,
    bool AntiTetanusResting);

/// <summary>
/// Software safety guard implementing output limits inspired by IEC 60601-2-10 charge
/// thresholds (25 uC), an anti-tetanus duty-cycle guard, a 100 ms sustained-stream watchdog,
/// and an emergency kill-switch. Software limits do not certify or replace hardware electrical
/// safety or device calibration.
/// </summary>
public sealed class SafetyGuard
{
    public const float MaxChargeUc = 25.0f;
    public const float MaxSafeCurrentMa = 80.0f;
    public const float MinPulseWidthUs = 10.0f;
    public const float MaxPulseWidthUs = 450.0f;
    public const float MinEmsFreqHz = 1.0f;
    public const float MaxEmsFreqHz = 150.0f;

    public const double MaxContinuousEmsMs = 2500.0;
    public const double ForcedRelaxationMs = 1000.0;
    public const double RestResetThresholdMs = 200.0;
    public const double WatchdogTimeoutMs = 100.0;
    public const float EmsActivityThreshold = 0.05f;

    private readonly List<IHardwareBridge> _bridges = new();
    private readonly object _lock = new();

    private volatile bool _killSwitchActive;
    private double _msSinceLastPacket;
    private double _continuousEmsActiveMs;
    private double _emsIdleGapMs;
    private double _forcedRestRemainingMs;
    private bool _watchdogTriggered;
    private bool _blockEmsThisTick;

    private int _clampedPulseCount;
    private int _antiTetanusCutoffs;
    private int _watchdogTimeouts;
    private double _peakChargeUc;
    private float _userMaxCurrentMa = 50.0f;

    public bool IsKillSwitchActive => _killSwitchActive;
    public bool IsAntiTetanusResting => _forcedRestRemainingMs > 0.0;
    public bool IsWatchdogTimedOut => _watchdogTriggered;

    /// <summary>
    /// Maksymalny prąd EMS skalibrowany przez użytkownika (zawsze twardo ograniczony do 80 mA, odporny na NaN/Infinity).
    /// </summary>
    public float UserMaxCurrentMa
    {
        get => _userMaxCurrentMa;
        set => _userMaxCurrentMa = float.IsFinite(value) ? Math.Clamp(value, 0f, MaxSafeCurrentMa) : 0f;
    }

    public void RegisterBridge(IHardwareBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        lock (_lock)
        {
            if (!_bridges.Contains(bridge))
                _bridges.Add(bridge);
        }
    }

    public void UnregisterBridge(IHardwareBridge bridge)
    {
        lock (_lock)
        {
            _bridges.Remove(bridge);
        }
    }

    /// <summary>
    /// Resetuje licznik watchdoga przy odbiorze dowolnego pakietu z gry.
    /// </summary>
    public void NotifyPacketReceived()
    {
        lock (_lock)
        {
            _msSinceLastPacket = 0.0;
            _watchdogTriggered = false;
        }
    }

    /// <summary>
    /// Natychmiastowy Emergency Kill-Switch: zeruje (0x00) wszystkie mostki z pominięciem kolejek.
    /// </summary>
    public void TriggerEmergencyKillSwitch()
    {
        _killSwitchActive = true;
        IHardwareBridge[] snapshot;
        lock (_lock)
        {
            snapshot = _bridges.ToArray();
        }

        foreach (var bridge in snapshot)
        {
            try
            {
                bridge.EmergencyStop();
            }
            catch
            {
                // Ignorujemy wyjątki mostka, żeby zatrzymać pozostałe urządzenia
            }
        }
    }

    /// <summary>
    /// Rozbraja Kill-Switch po ręcznym potwierdzeniu przez użytkownika.
    /// </summary>
    public void ResetKillSwitch()
    {
        lock (_lock)
        {
            _killSwitchActive = false;
            _continuousEmsActiveMs = 0.0;
            _forcedRestRemainingMs = 0.0;
            _emsIdleGapMs = 0.0;
            _msSinceLastPacket = 0.0;
            _watchdogTriggered = false;
            _blockEmsThisTick = false;
        }
    }

    /// <summary>
    /// Przesuwa zegary bezpieczeństwa (100 ms Watchdog oraz maszynę stanów Anti-Tetanus) dokładnie RAZ na tick DSP,
    /// niezależnie od liczby podłączonych mostków sprzętowych.
    /// Zwraca <c>false</c>, jeśli wyjście ma być całkowicie zablokowane (Kill-Switch lub Watchdog).
    /// </summary>
    public bool AdvanceTick(
        double elapsedMs,
        bool hasActiveSustainedEffects,
        bool anyBridgeHasActiveEms)
    {
        if (_killSwitchActive)
        {
            return false;
        }

        double safeElapsed = Math.Max(0.0, elapsedMs);
        lock (_lock)
        {
            return AdvanceTickLocked(safeElapsed, hasActiveSustainedEffects, anyBridgeHasActiveEms);
        }
    }

    /// <summary>
    /// Waliduje i przycina pojedynczą ramkę mostka sprzętowego (bez przesuwania zegarów czasu —
    /// wywoływane per mostek po wcześniejszym <see cref="AdvanceTick"/>).
    /// Gdy aktywna jest przerwa Anti-Tetanus i podano <paramref name="topology"/>, zeruje kanały <c>IsEms</c>.
    /// </summary>
    public bool ValidateAndClampFrame(
        Span<float> actuatorGains,
        ref EmsFrameParameters? ems,
        IReadOnlyList<ActuatorDefinition>? topology = null)
    {
        if (_killSwitchActive)
        {
            actuatorGains.Clear();
            ems = EmsFrameParameters.Disabled;
            return false;
        }

        lock (_lock)
        {
            return ValidateAndClampFrameLocked(actuatorGains, ref ems, topology);
        }
    }

    /// <summary>
    /// Validates and clamps a manual EMS test pulse against Kill-Switch, Anti-Tetanus rest state,
    /// user current ceiling, and the 25 uC software charge cap, accounting for its duration in the
    /// continuous EMS activity timer.
    /// </summary>
    public bool TryValidateManualEmsTest(ref EmsFrameParameters ems, double pulseDurationMs = 200.0)
    {
        if (_killSwitchActive)
        {
            ems = EmsFrameParameters.Disabled;
            return false;
        }

        double safeDurationMs = double.IsFinite(pulseDurationMs)
            ? Math.Clamp(pulseDurationMs, 0.0, MaxContinuousEmsMs)
            : 200.0;

        lock (_lock)
        {
            if (_killSwitchActive || _forcedRestRemainingMs > 0.0)
            {
                ems = EmsFrameParameters.Disabled;
                return false;
            }

            float safeMaxCurrent = float.IsFinite(_userMaxCurrentMa)
                ? Math.Clamp(_userMaxCurrentMa, 0f, MaxSafeCurrentMa)
                : 0f;
            float pulseWidthUs = float.IsFinite(ems.PulseWidthUs)
                ? Math.Clamp(ems.PulseWidthUs, MinPulseWidthUs, MaxPulseWidthUs)
                : MinPulseWidthUs;
            float freqHz = float.IsFinite(ems.FrequencyHz)
                ? Math.Clamp(ems.FrequencyHz, MinEmsFreqHz, MaxEmsFreqHz)
                : MinEmsFreqHz;
            float currentMa = float.IsFinite(ems.MaxCurrentMa)
                ? Math.Clamp(ems.MaxCurrentMa, 0f, safeMaxCurrent)
                : 0f;

            // Software charge limit inspired by 25 uC reference: Q = I[mA] * t[us] / 1000 <= 25.0 uC
            double chargeUc = (double)currentMa * pulseWidthUs / 1000.0;
            if (!double.IsFinite(chargeUc) || chargeUc > MaxChargeUc)
            {
                currentMa = pulseWidthUs > 0f
                    ? (float)(MaxChargeUc * 1000.0 / pulseWidthUs)
                    : 0f;
                chargeUc = double.IsFinite(chargeUc) ? MaxChargeUc : 0.0;
                _clampedPulseCount++;
            }
            if (double.IsFinite(chargeUc) && chargeUc > _peakChargeUc)
                _peakChargeUc = chargeUc;

            if (!ems.Enabled || currentMa <= 0.1f)
            {
                ems = EmsFrameParameters.Disabled;
                return false;
            }

            _emsIdleGapMs = 0.0;
            _continuousEmsActiveMs += safeDurationMs;
            if (_continuousEmsActiveMs >= MaxContinuousEmsMs)
            {
                _continuousEmsActiveMs = 0.0;
                _forcedRestRemainingMs = ForcedRelaxationMs;
                _antiTetanusCutoffs++;
                _blockEmsThisTick = true;
            }

            ems = new EmsFrameParameters(currentMa, freqHz, pulseWidthUs, Enabled: true);
            return true;
        }
    }

    /// <summary>
    /// Przetwarza bufor wyjściowy aktuatorów oraz opcjonalne parametry EMS przez wszystkie reguły bezpieczeństwa
    /// (pojedynczy mostek — łączy <see cref="AdvanceTick"/> i <see cref="ValidateAndClampFrame"/> atomowo).
    /// Zwraca <c>false</c>, jeśli wyjście zostało całkowicie zablokowane (Kill-Switch lub Watchdog).
    /// </summary>
    public bool ProcessFrame(
        Span<float> actuatorGains,
        ref EmsFrameParameters? ems,
        double elapsedMs,
        bool hasActiveSustainedEffects = true)
    {
        if (_killSwitchActive)
        {
            actuatorGains.Clear();
            ems = EmsFrameParameters.Disabled;
            return false;
        }

        double safeElapsed = Math.Max(0.0, elapsedMs);
        lock (_lock)
        {
            float peakGain = ClampGainsAndFindPeak(actuatorGains);
            bool emsIsActive = false;
            if (ems is { Enabled: true } rawEms)
            {
                float currentMa = Math.Clamp(rawEms.MaxCurrentMa, 0f, Math.Min(MaxSafeCurrentMa, _userMaxCurrentMa));
                emsIsActive = peakGain > EmsActivityThreshold && currentMa > 0.1f;
            }

            if (!AdvanceTickLocked(safeElapsed, hasActiveSustainedEffects, emsIsActive))
            {
                actuatorGains.Clear();
                ems = EmsFrameParameters.Disabled;
                return false;
            }

            return ValidateAndClampFrameLocked(actuatorGains, ref ems, topology: null);
        }
    }

    private bool AdvanceTickLocked(double elapsedMs, bool hasActiveSustainedEffects, bool anyBridgeHasActiveEms)
    {
        // 1. 100 ms Timeout Watchdog
        _msSinceLastPacket += elapsedMs;
        if (!hasActiveSustainedEffects)
        {
            // Clear sticky watchdog state once no sustained effects remain active so new/remaining one-shots are not silenced.
            _watchdogTriggered = false;
        }
        else if (_msSinceLastPacket >= WatchdogTimeoutMs)
        {
            if (!_watchdogTriggered)
            {
                _watchdogTriggered = true;
                _watchdogTimeouts++;
            }
            _blockEmsThisTick = true;
            return false;
        }

        // 2. Maszyna stanów Anti-Tetanus (raz na tick niezależnie od liczby mostków)
        if (_forcedRestRemainingMs > 0.0)
        {
            _forcedRestRemainingMs = Math.Max(0.0, _forcedRestRemainingMs - elapsedMs);
            _blockEmsThisTick = true;
        }
        else if (anyBridgeHasActiveEms)
        {
            _emsIdleGapMs = 0.0;
            _continuousEmsActiveMs += elapsedMs;
            if (_continuousEmsActiveMs >= MaxContinuousEmsMs)
            {
                _continuousEmsActiveMs = 0.0;
                _forcedRestRemainingMs = ForcedRelaxationMs;
                _antiTetanusCutoffs++;
                _blockEmsThisTick = true;
            }
            else
            {
                _blockEmsThisTick = false;
            }
        }
        else
        {
            AdvanceEmsRest(elapsedMs);
            _blockEmsThisTick = false;
        }

        return true;
    }

    private bool ValidateAndClampFrameLocked(
        Span<float> actuatorGains,
        ref EmsFrameParameters? ems,
        IReadOnlyList<ActuatorDefinition>? topology)
    {
        if (_watchdogTriggered)
        {
            actuatorGains.Clear();
            ems = EmsFrameParameters.Disabled;
            return false;
        }

        float peakGain = ClampGainsAndFindPeak(actuatorGains);

        // Software EMS validation (25 uC charge cap + Anti-Tetanus state evaluated in AdvanceTick)
        if (ems is { Enabled: true } rawEms)
        {
            float safeMaxCurrent = float.IsFinite(_userMaxCurrentMa)
                ? Math.Clamp(_userMaxCurrentMa, 0f, MaxSafeCurrentMa)
                : 0f;
            float pulseWidthUs = float.IsFinite(rawEms.PulseWidthUs)
                ? Math.Clamp(rawEms.PulseWidthUs, MinPulseWidthUs, MaxPulseWidthUs)
                : MinPulseWidthUs;
            float freqHz = float.IsFinite(rawEms.FrequencyHz)
                ? Math.Clamp(rawEms.FrequencyHz, MinEmsFreqHz, MaxEmsFreqHz)
                : MinEmsFreqHz;
            float currentMa = float.IsFinite(rawEms.MaxCurrentMa)
                ? Math.Clamp(rawEms.MaxCurrentMa, 0f, safeMaxCurrent)
                : 0f;

            // Software charge cap inspired by 25 uC threshold: Q = I * t <= 25.0 uC (I[mA] * t[us] / 1000 <= 25.0)
            double chargeUc = (double)currentMa * pulseWidthUs / 1000.0;
            if (!double.IsFinite(chargeUc) || chargeUc > MaxChargeUc)
            {
                currentMa = pulseWidthUs > 0f
                    ? (float)(MaxChargeUc * 1000.0 / pulseWidthUs)
                    : 0f;
                chargeUc = double.IsFinite(chargeUc) ? MaxChargeUc : 0.0;
                _clampedPulseCount++;
            }
            if (double.IsFinite(chargeUc) && chargeUc > _peakChargeUc)
                _peakChargeUc = chargeUc;

            if (_blockEmsThisTick || _forcedRestRemainingMs > 0.0)
            {
                ems = EmsFrameParameters.Disabled;
                ZeroEmsChannelsIfAny(actuatorGains, topology);
            }
            else
            {
                bool emsIsActive = peakGain > EmsActivityThreshold && currentMa > 0.1f;
                ems = new EmsFrameParameters(currentMa, freqHz, pulseWidthUs, emsIsActive);
            }
        }
        else if (_blockEmsThisTick || _forcedRestRemainingMs > 0.0)
        {
            ZeroEmsChannelsIfAny(actuatorGains, topology);
        }

        return true;
    }

    private static float ClampGainsAndFindPeak(Span<float> actuatorGains)
    {
        float peakGain = 0f;
        for (int i = 0; i < actuatorGains.Length; i++)
        {
            float g = float.IsFinite(actuatorGains[i]) ? Math.Clamp(actuatorGains[i], 0f, 1f) : 0f;
            actuatorGains[i] = g;
            if (g > peakGain) peakGain = g;
        }
        return peakGain;
    }

    private void AdvanceEmsRest(double elapsedMs)
    {
        if (_forcedRestRemainingMs > 0.0)
        {
            _forcedRestRemainingMs = Math.Max(0.0, _forcedRestRemainingMs - elapsedMs);
            return;
        }

        _emsIdleGapMs += elapsedMs;
        if (_emsIdleGapMs >= RestResetThresholdMs)
        {
            _continuousEmsActiveMs = 0.0;
        }
    }

    private static void ZeroEmsChannelsIfAny(Span<float> actuatorGains, IReadOnlyList<ActuatorDefinition>? topology)
    {
        if (topology == null) return;
        int count = Math.Min(topology.Count, actuatorGains.Length);
        for (int i = 0; i < count; i++)
        {
            if (topology[i].IsEms)
            {
                actuatorGains[i] = 0f;
            }
        }
    }

    public SafetyStats GetStats()
    {
        lock (_lock)
        {
            return new SafetyStats(
                _clampedPulseCount,
                _antiTetanusCutoffs,
                _watchdogTimeouts,
                _peakChargeUc,
                _killSwitchActive,
                _forcedRestRemainingMs > 0.0);
        }
    }
}
