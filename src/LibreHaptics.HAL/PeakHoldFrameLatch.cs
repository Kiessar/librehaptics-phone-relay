using System.Diagnostics;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.HAL;

/// <summary>
/// Bezalokacyjny zatrzask szczytowy (Peak-Hold Latch) z throttlingiem okna transmisji
/// oraz deduplikacją klatek zerowych dla mostków BLE / UDP / WebSocket.
/// Zapobiega gubieniu krótkich transjentów pomiędzy kolejnymi oknami wysyłki.
/// </summary>
public sealed class PeakHoldFrameLatch
{
    private readonly float[] _latchedGains;
    private readonly long _tickFrequency;
    private readonly long _minIntervalTicks;
    private readonly object _lock = new();

    private EmsFrameParameters? _latchedEms;
    private bool _hasLatchedHints;
    private bool _latchedActiveBraking;
    private float _latchedPeakSharpness = 0.5f;
    private float _latchedDominantFreqHz;
    private LH_WaveShape _latchedDominantWaveShape = LH_WaveShape.Sine;
    private float _latchedDominantFreqGlideHz;
    private float _latchedDominantPeakGain;
    private bool _hasPendingData;
    private bool _lastDispatchedNonZero;
    private long _lastDispatchTicks;
    private bool _hasDispatchedOnce;

    /// <summary>Liczba obsługiwanych kanałów w zatrzasku.</summary>
    public int ChannelCount => _latchedGains.Length;

    /// <summary>Minimalny odstęp czasu pomiędzy wysyłanymi klatkami (w ms).</summary>
    public double MinIntervalMs { get; }

    /// <summary>Wskazuje, czy w zatrzasku oczekuje co najmniej jedna niezmaterializowana klatka.</summary>
    public bool HasPendingData
    {
        get
        {
            lock (_lock) return _hasPendingData;
        }
    }

    /// <summary>
    /// Tworzy zatrzask szczytowy dla zadanej liczby kanałów i minimalnego interwału transmisji.
    /// </summary>
    public PeakHoldFrameLatch(int channelCount, double minIntervalMs, long? tickFrequency = null)
    {
        if (channelCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(channelCount));

        _latchedGains = new float[channelCount];
        MinIntervalMs = Math.Max(0.0, minIntervalMs);
        _tickFrequency = tickFrequency is > 0 ? tickFrequency.Value : Stopwatch.Frequency;
        _minIntervalTicks = (long)Math.Round(MinIntervalMs * _tickFrequency / 1000.0);
    }

    /// <summary>
    /// Latches a DSP frame retaining per-channel peak amplitude (Peak-Hold) and the strongest active EMS parameters
    /// until the next transmission window opens.
    /// </summary>
    public void Latch(ReadOnlySpan<float> gains, EmsFrameParameters? ems = null)
        => Latch(gains, ems, VibroFrameHints.Default);

    /// <summary>
    /// Latches a DSP frame alongside <see cref="VibroFrameHints"/> (OR for <c>ActiveBraking</c>, max for
    /// <c>PeakSharpness</c>, and <c>DominantFreqHz</c> from the highest-amplitude active frame in the window).
    /// </summary>
    public void Latch(ReadOnlySpan<float> gains, EmsFrameParameters? ems, in VibroFrameHints hints)
    {
        lock (_lock)
        {
            int count = Math.Min(_latchedGains.Length, gains.Length);
            float frameMaxGain = 0f;
            for (int i = 0; i < count; i++)
            {
                float v = float.IsFinite(gains[i]) ? Math.Clamp(gains[i], 0f, 1f) : 0f;
                if (v > frameMaxGain)
                    frameMaxGain = v;
                if (v > _latchedGains[i])
                    _latchedGains[i] = v;
            }

            if (frameMaxGain > 0.004f)
            {
                float safeSharpness = float.IsFinite(hints.PeakSharpness)
                    ? Math.Clamp(hints.PeakSharpness, 0f, 1f)
                    : 0.5f;
                float safeFreq = float.IsFinite(hints.DominantFreqHz)
                    ? Math.Max(0f, hints.DominantFreqHz)
                    : 0f;
                float safeGlide = float.IsFinite(hints.DominantFreqGlideHz)
                    ? hints.DominantFreqGlideHz
                    : 0f;

                if (!_hasLatchedHints)
                {
                    _hasLatchedHints = true;
                    _latchedActiveBraking = hints.ActiveBraking;
                    _latchedPeakSharpness = safeSharpness;
                    _latchedDominantFreqHz = safeFreq;
                    _latchedDominantWaveShape = hints.DominantWaveShape;
                    _latchedDominantFreqGlideHz = safeGlide;
                    _latchedDominantPeakGain = frameMaxGain;
                }
                else
                {
                    _latchedActiveBraking |= hints.ActiveBraking;
                    if (safeSharpness > _latchedPeakSharpness)
                        _latchedPeakSharpness = safeSharpness;
                    if (frameMaxGain >= _latchedDominantPeakGain)
                    {
                        _latchedDominantPeakGain = frameMaxGain;
                        _latchedDominantFreqHz = safeFreq;
                        _latchedDominantWaveShape = hints.DominantWaveShape;
                        _latchedDominantFreqGlideHz = safeGlide;
                    }
                }
            }

            if (ems is { Enabled: true } incomingEms)
            {
                if (_latchedEms is not { Enabled: true } currentEms ||
                    incomingEms.MaxCurrentMa >= currentEms.MaxCurrentMa)
                {
                    _latchedEms = incomingEms;
                }
            }
            else if (_latchedEms == null && ems.HasValue)
            {
                _latchedEms = ems;
            }

            _hasPendingData = true;
        }
    }

    /// <summary>
    /// Attempts to consume the accumulated peak-hold frame if the throttling window is open.
    /// Guarantees a single zero-settle frame after activity ceases and suppresses repeated empty frames while idle.
    /// </summary>
    public bool TryConsumeReadyFrame(
        long nowTicks,
        Span<float> destinationGains,
        out EmsFrameParameters? ems,
        out bool isAllZero)
        => TryConsumeReadyFrame(nowTicks, destinationGains, out ems, out _, out isAllZero);

    /// <summary>
    /// Attempts to consume the accumulated peak-hold frame and its aggregated <see cref="VibroFrameHints"/>
    /// if the throttling window is open.
    /// </summary>
    public bool TryConsumeReadyFrame(
        long nowTicks,
        Span<float> destinationGains,
        out EmsFrameParameters? ems,
        out VibroFrameHints hints,
        out bool isAllZero)
    {
        lock (_lock)
        {
            if (!_hasPendingData)
            {
                ems = null;
                hints = VibroFrameHints.Default;
                isAllZero = true;
                return false;
            }

            if (_hasDispatchedOnce && _minIntervalTicks > 0 && (nowTicks - _lastDispatchTicks) < _minIntervalTicks)
            {
                ems = null;
                hints = VibroFrameHints.Default;
                isAllZero = false;
                return false;
            }

            int copyCount = Math.Min(_latchedGains.Length, destinationGains.Length);
            float maxGain = 0f;
            for (int i = 0; i < copyCount; i++)
            {
                float v = _latchedGains[i];
                destinationGains[i] = v;
                if (v > maxGain) maxGain = v;
            }
            if (destinationGains.Length > copyCount)
            {
                destinationGains[copyCount..].Clear();
            }

            ems = _latchedEms;
            hints = _hasLatchedHints
                ? new VibroFrameHints(
                    _latchedActiveBraking,
                    _latchedPeakSharpness,
                    _latchedDominantFreqHz,
                    _latchedDominantWaveShape,
                    _latchedDominantFreqGlideHz)
                : VibroFrameHints.Default;
            bool hasActiveEms = ems is { Enabled: true, MaxCurrentMa: > 0.1f };
            isAllZero = maxGain <= 0.004f && !hasActiveEms;

            Array.Clear(_latchedGains);
            _latchedEms = null;
            ResetLatchedHintsLocked();
            _hasPendingData = false;

            if (isAllZero && !_lastDispatchedNonZero)
            {
                return false;
            }

            _lastDispatchedNonZero = !isAllZero;
            _lastDispatchTicks = nowTicks;
            _hasDispatchedOnce = true;
            return true;
        }
    }

    /// <summary>
    /// Zwraca liczbę milisekund pozostałych do otwarcia kolejnego okna wysyłki,
    /// lub <see cref="Timeout.Infinite"/> gdy brak oczekujących danych.
    /// </summary>
    public int GetRemainingWaitMs(long nowTicks)
    {
        lock (_lock)
        {
            if (!_hasPendingData) return Timeout.Infinite;
            if (!_hasDispatchedOnce || _minIntervalTicks <= 0) return 0;

            long remainingTicks = _minIntervalTicks - (nowTicks - _lastDispatchTicks);
            if (remainingTicks <= 0) return 0;

            double remMs = remainingTicks * 1000.0 / _tickFrequency;
            return Math.Max(1, (int)Math.Ceiling(remMs));
        }
    }

    /// <summary>
    /// Clears latched state (e.g., on EmergencyStop or Shutdown).
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_latchedGains);
            _latchedEms = null;
            ResetLatchedHintsLocked();
            _hasPendingData = false;
            _lastDispatchedNonZero = false;
            _lastDispatchTicks = 0;
            _hasDispatchedOnce = false;
        }
    }

    private void ResetLatchedHintsLocked()
    {
        _hasLatchedHints = false;
        _latchedActiveBraking = false;
        _latchedPeakSharpness = 0.5f;
        _latchedDominantFreqHz = 0f;
        _latchedDominantWaveShape = LH_WaveShape.Sine;
        _latchedDominantFreqGlideHz = 0f;
        _latchedDominantPeakGain = 0f;
    }
}
