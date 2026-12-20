using System;

namespace LibreHaptics.Loom.Envelopes
{
    public enum EnvelopeCurveType : byte
    {
        Linear = 0,
        ExponentialDecay = 1,
        SmoothStep = 2,
        Logarithmic = 3,
        ExponentialRise = 4
    }

    /// <summary>
    /// Time-domain ADSR envelope generator for haptic synthesis layers.
    /// </summary>
    public static class EnvelopeCalculator
    {
        private const float ExpDecayRate = 3.0f;
        private static readonly float ExpDecayNorm = 1.0f - MathF.Exp(-ExpDecayRate);
        private static readonly float ExpRiseNorm = MathF.Exp(ExpDecayRate) - 1.0f;

        /// <summary>
        /// Computes the normalized segment curve progress (0.0 .. 1.0) at elapsed time <paramref name="t"/>
        /// within a segment of length <paramref name="duration"/>.
        /// For <see cref="EnvelopeCurveType.ExponentialDecay"/>, uses the normalized fast exponential
        /// progress <c>(1 - exp(-3 * u)) / (1 - exp(-3))</c> (exact endpoints: 0.0 at u=0, 1.0 at u=1).
        /// <see cref="EnvelopeCurveType.ExponentialRise"/> is its mirror image:
        /// <c>(exp(3 * u) - 1) / (exp(3) - 1)</c> (slow start, steep finish).
        /// </summary>
        public static float CalculateSegmentCurve(float t, float duration, EnvelopeCurveType curve)
        {
            if (duration <= 1e-5f) return 1.0f;
            float u = Math.Clamp(t / duration, 0.0f, 1.0f);

            return curve switch
            {
                EnvelopeCurveType.Linear => u,
                EnvelopeCurveType.ExponentialDecay => (1.0f - MathF.Exp(-ExpDecayRate * u)) / ExpDecayNorm,
                EnvelopeCurveType.SmoothStep => u * u * (3.0f - 2.0f * u),
                EnvelopeCurveType.Logarithmic => MathF.Log(1.0f + 9.0f * u) / MathF.Log(10.0f),
                EnvelopeCurveType.ExponentialRise => (MathF.Exp(ExpDecayRate * u) - 1.0f) / ExpRiseNorm,
                _ => u
            };
        }

        /// <summary>
        /// Computes total ADSR envelope amplitude at <paramref name="timeMs"/>.
        /// Decay and Release consume normalized curve progress (0 to 1) via
        /// <c>1 - (1 - sustain) * progress</c> and <c>sustain * (1 - progress)</c>, yielding a brisk,
        /// downward-convex exponential decay (u=0 -> 1.000, u=0.25 -> ~0.445, u=0.50 -> ~0.182,
        /// u=0.75 -> ~0.059, u=1.00 -> 0.000 when sustain=0).
        /// Attack uses the segment curve directly as a springy concave rise from 0.0 to 1.0;
        /// pass <paramref name="attackCurve"/> to give the rise its own shape (e.g. linear rise,
        /// exponential decay fall). <paramref name="curve"/> drives decay and release.
        /// </summary>
        public static float CalculateAdsrGain(
            float timeMs,
            float attackMs,
            float decayMs,
            float sustainLevel,
            float releaseMs,
            EnvelopeCurveType curve = EnvelopeCurveType.ExponentialDecay,
            EnvelopeCurveType? attackCurve = null)
        {
            if (timeMs < 0.0f) return 0.0f;
            sustainLevel = Math.Clamp(sustainLevel, 0.0f, 1.0f);

            // 1. Attack phase: 0.0 -> 1.0 (own curve when provided, so a rise can differ from the fall)
            if (timeMs <= attackMs)
            {
                if (attackMs <= 1e-4f) return 1.0f;
                return CalculateSegmentCurve(timeMs, attackMs, attackCurve ?? curve);
            }

            // 2. Decay phase: 1.0 -> sustainLevel
            float tDecay = timeMs - attackMs;
            if (tDecay <= decayMs)
            {
                if (decayMs <= 1e-4f) return sustainLevel;
                float progress = CalculateSegmentCurve(tDecay, decayMs, curve);
                return 1.0f - (1.0f - sustainLevel) * progress;
            }

            // 3. Release phase: sustainLevel -> 0.0
            float tRelease = tDecay - decayMs;
            if (tRelease <= releaseMs)
            {
                if (releaseMs <= 1e-4f) return 0.0f;
                float progress = CalculateSegmentCurve(tRelease, releaseMs, curve);
                return sustainLevel * (1.0f - progress);
            }

            return 0.0f;
        }

        /// <summary>
        /// Parsuje nazwę krzywej tekstowej do typu enum.
        /// </summary>
        public static EnvelopeCurveType ParseCurveType(string? curve) => (curve?.ToLowerInvariant()) switch
        {
            "linear" => EnvelopeCurveType.Linear,
            "smoothstep" => EnvelopeCurveType.SmoothStep,
            "logarithmic" => EnvelopeCurveType.Logarithmic,
            "exponential_rise" or "exponentialrise" => EnvelopeCurveType.ExponentialRise,
            _ => EnvelopeCurveType.ExponentialDecay
        };
    }
}
