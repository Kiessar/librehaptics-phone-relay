using System;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.Waveforms;

/// <summary>
/// Allocation-free waveform texture and chirp frequency-glide modulator for <c>LibreHaptics.Loom</c>.
/// Evaluates a bounded downward amplitude multiplier [0..1] constrained by the target bridge's
/// Nyquist-safe modulation ceiling (<c>maxModulationHz</c>), remaining strictly hardware-agnostic.
/// </summary>
public static class WaveTextureModulator
{
    public const float MinDurationForPeriodicTextureMs = 80.0f;
    public const float PostAttackRampInMs = 10.0f;
    public const float TriangleDepth = 0.18f;
    public const float SquareDepth = 0.32f;
    public const float NoiseDepth = 0.26f;

    /// <summary>
    /// Evaluates the texture modulation multiplier [0.0..1.0] at elapsed voice time <paramref name="ageMs"/>.
    /// Returns <c>1.0</c> whenever <paramref name="maxModulationHz"/> &lt;= 0, <paramref name="shape"/> is
    /// <see cref="LH_WaveShape.Sine"/>, or the voice is still inside its attack transient.
    /// </summary>
    public static float EvaluateMultiplier(
        LH_WaveShape shape,
        float baseFreqHz,
        float freqGlideHz,
        float ageMs,
        float totalDurationMs,
        float attackMs,
        float maxModulationHz,
        uint voiceSeed)
    {
        if (!float.IsFinite(maxModulationHz) || maxModulationHz <= 0f || shape == LH_WaveShape.Sine)
            return 1.0f;

        if (!float.IsFinite(ageMs) || !float.IsFinite(totalDurationMs) || !float.IsFinite(attackMs) ||
            ageMs < 0f || totalDurationMs <= 0f)
        {
            return 1.0f;
        }

        float safeAttack = Math.Max(0f, attackMs);

        if (shape == LH_WaveShape.Impulse)
        {
            if (ageMs <= safeAttack)
                return 1.0f;

            float impulsePostDur = MathF.Max(1.0f, totalDurationMs - safeAttack);
            float impulseProgress = Math.Clamp((ageMs - safeAttack) / impulsePostDur, 0f, 1f);
            return Math.Clamp(MathF.Exp(-1.5f * impulseProgress), 0f, 1f);
        }

        if (shape is not (LH_WaveShape.Triangle or LH_WaveShape.Square or LH_WaveShape.Noise))
            return 1.0f;

        // Protect crisp short impulses and attack transients from premature envelope slicing
        if (totalDurationMs < MinDurationForPeriodicTextureMs || ageMs <= safeAttack)
            return 1.0f;

        float postElapsedMs = ageMs - safeAttack;
        float postDurMs = MathF.Max(1.0f, totalDurationMs - safeAttack);
        float rampIn = Math.Clamp(postElapsedMs / PostAttackRampInMs, 0f, 1f);

        float safeBase = float.IsFinite(baseFreqHz) ? Math.Clamp(baseFreqHz, 5.0f, 500.0f) : 120.0f;
        float safeGlide = float.IsFinite(freqGlideHz) ? Math.Clamp(freqGlideHz, -450.0f, 450.0f) : 0f;
        float endRawHz = Math.Clamp(safeBase + safeGlide, 5.0f, 500.0f);

        float f0;
        float f1;
        if (maxModulationHz <= 40.0f)
        {
            // Compress carrier frequency + chirp cleanly into the bridge's alias-free modulation band
            float minBandHz = MathF.Min(6.0f, maxModulationHz);
            float spanHz = MathF.Max(0f, maxModulationHz - minBandHz);
            f0 = minBandHz + spanHz * Math.Clamp((safeBase - 20.0f) / 280.0f, 0f, 1f);
            f1 = minBandHz + spanHz * Math.Clamp((endRawHz - 20.0f) / 280.0f, 0f, 1f);
        }
        else
        {
            f0 = Math.Clamp(safeBase, 5.0f, maxModulationHz);
            f1 = Math.Clamp(endRawHz, 5.0f, maxModulationHz);
        }

        // Analytical phase integration of linear frequency chirp: phase(t) = f0*t + 0.5*(f1-f0)*t^2/dur
        float tSec = postElapsedMs * 0.001f;
        float durSec = MathF.Max(0.001f, postDurMs * 0.001f);
        float phase = f0 * tSec + 0.5f * (f1 - f0) * (tSec * tSec) / durSec;
        float phaseFrac = phase - MathF.Floor(phase);

        return shape switch
        {
            LH_WaveShape.Triangle => Math.Clamp(
                1.0f - TriangleDepth * rampIn * (1.0f - MathF.Abs(2.0f * phaseFrac - 1.0f)),
                0f, 1f),

            LH_WaveShape.Square => Math.Clamp(
                phaseFrac < 0.5f ? 1.0f : 1.0f - SquareDepth * rampIn,
                0f, 1f),

            LH_WaveShape.Noise => EvaluateQuantizedNoise(voiceSeed, phase, rampIn),

            _ => 1.0f
        };
    }

    private static float EvaluateQuantizedNoise(uint voiceSeed, float phase, float rampIn)
    {
        uint stepIndex = (uint)Math.Max(0, (int)MathF.Floor(phase * 2.0f));
        uint h = voiceSeed ^ unchecked(stepIndex * 0x9E3779B9u);
        h ^= h >> 16;
        h = unchecked(h * 0x85EBCA6Bu);
        h ^= h >> 13;
        h = unchecked(h * 0xC2B2AE35u);
        h ^= h >> 16;

        float hash01 = (h & 0x00FFFFFFu) / 16777215.0f;
        return Math.Clamp(1.0f - NoiseDepth * rampIn * hash01, 0f, 1f);
    }
}
