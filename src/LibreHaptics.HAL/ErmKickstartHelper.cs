namespace LibreHaptics.HAL;

/// <summary>
/// Pure helper computing cold-start ERM rotor overdrive kickstart scaled by <c>PeakSharpness</c>.
/// Kept strictly in <c>LibreHaptics.HAL</c> so <c>Loom</c> remains completely hardware-agnostic.
/// </summary>
public static class ErmKickstartHelper
{
    public const double DefaultColdIdleMs = 60.0;
    public const float DefaultMinGainForKickstart = 0.15f;
    public const float DefaultMaxBoostFraction = 0.28f;
    public const float SoftSharpnessThreshold = 0.25f;
    public const float SharpSharpnessThreshold = 0.70f;

    /// <summary>
    /// Computes the fractional overdrive boost (0.0 for soft swells &lt;= 0.25 up to
    /// <paramref name="maxBoostFraction"/> for crisp transients &gt;= 0.70).
    /// </summary>
    public static float ComputeSharpnessBoostFactor(
        float peakSharpness,
        float maxBoostFraction = DefaultMaxBoostFraction)
    {
        if (!float.IsFinite(peakSharpness) || !float.IsFinite(maxBoostFraction) || maxBoostFraction <= 0f)
            return 0f;

        float safeSharpness = Math.Clamp(peakSharpness, 0f, 1f);
        if (safeSharpness <= SoftSharpnessThreshold)
            return 0f;

        if (safeSharpness >= SharpSharpnessThreshold)
            return maxBoostFraction;

        float t = (safeSharpness - SoftSharpnessThreshold) / (SharpSharpnessThreshold - SoftSharpnessThreshold);
        return t * maxBoostFraction;
    }

    /// <summary>
    /// Applies cold-start ERM overdrive to a normalized motor gain [0..1] when the rotor was idle
    /// and the requested gain meets <see cref="DefaultMinGainForKickstart"/>.
    /// </summary>
    public static float ApplyColdStartBoost(
        float gain,
        bool isColdStart,
        float peakSharpness,
        float maxBoostFraction = DefaultMaxBoostFraction)
    {
        if (!float.IsFinite(gain) || gain <= 0f)
            return 0f;

        float clamped = Math.Clamp(gain, 0f, 1f);
        if (!isColdStart || clamped < DefaultMinGainForKickstart)
            return clamped;

        float boost = ComputeSharpnessBoostFactor(peakSharpness, maxBoostFraction);
        if (boost <= 0f)
            return clamped;

        return Math.Clamp(clamped * (1.0f + boost), 0f, 1f);
    }
}
