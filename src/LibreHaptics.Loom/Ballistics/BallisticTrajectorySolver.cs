using System;
using System.Numerics;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.Ballistics;

/// <summary>
/// A synthesized parametric packet produced by ballistic trajectory expansion with its physical time offset.
/// </summary>
public readonly record struct SynthesizedBallisticVoice(LH_EventPacket Packet, double StartDelayMs);

/// <summary>
/// Deterministic dual-wave ballistic synthesis result (immediate entry + delayed exit or secondary arrest wave).
/// </summary>
public readonly record struct BallisticSynthesisResult(
    SynthesizedBallisticVoice Entry,
    SynthesizedBallisticVoice Secondary);

/// <summary>
/// Pure hardware-agnostic C.2 ballistic trajectory validator and solver for <see cref="LH_Flags.Penetration"/>.
/// Operates solely in physical TCS coordinates and physical travel delays without any ERM/BLE assumptions.
/// </summary>
public static class BallisticTrajectorySolver
{
    public const float ShallowPenetrationThreshold = 0.45f;
    public const float FullExitDepthThreshold = 0.70f;
    public const float TorsoBoxHalfX = 0.85f;
    public const float TorsoBoxHalfY = 0.85f;
    public const float TorsoBoxHalfZ = 1.00f;

    /// <summary>
    /// Validates whether an incoming packet conforms strictly to ABI v1.1 C.2 Trajectory layout.
    /// Legacy C.1 Parametric packets that mistakenly set <see cref="LH_Flags.Penetration"/> fail this
    /// check (e.g., due to C.1 <c>base_freq_hz &gt;= 5</c> at offset 0x2C, <c>decay_ms &gt;= 20</c> at 0x34,
    /// or non-zero <c>0x38..0x3F</c>) and fall back safely to standard C.1 synthesis.
    /// </summary>
    public static bool IsValidBallisticTrajectoryPacket(in LH_EventPacket pkt)
    {
        if (pkt.payload_type != LH_PayloadType.Parametric || (pkt.flags & LH_Flags.Penetration) == 0)
            return false;

        if (!float.IsFinite(pkt.exit_dir_x) || !float.IsFinite(pkt.exit_dir_y) || !float.IsFinite(pkt.exit_dir_z))
            return false;

        float dirLen = MathF.Sqrt(
            pkt.exit_dir_x * pkt.exit_dir_x +
            pkt.exit_dir_y * pkt.exit_dir_y +
            pkt.exit_dir_z * pkt.exit_dir_z);
        if (dirLen < 0.05f || dirLen > 1.50f)
            return false;

        if (!float.IsFinite(pkt.penetration_depth) || pkt.penetration_depth <= 0.0f || pkt.penetration_depth > 2.5f)
            return false;

        if (!float.IsFinite(pkt.exit_energy) || pkt.exit_energy <= 0.0f || pkt.exit_energy > 2.5f)
            return false;

        if (pkt.wave_shape != LH_WaveShape.Sine ||
            pkt.reserved_internal_0 != 0 ||
            pkt.reserved_internal_1 != 0 ||
            pkt.reserved_internal_2 != 0 ||
            pkt.effect_hash != 0u)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Intersects ray <c>P(s) = entryPos + s * normalize(exitDirection)</c> against the canonical torso bounding box
    /// (<c>X in [-0.85, 0.85]</c>, <c>Y in [-0.85, 0.85]</c>, <c>Z in [-1.0, 1.0]</c>) with safe opposite-plane fallback.
    /// </summary>
    public static Vector3 ComputeTorsoExitPoint(Vector3 entryPos, Vector3 exitDirection)
    {
        float startX = float.IsFinite(entryPos.X) ? Math.Clamp(entryPos.X, -TorsoBoxHalfX, TorsoBoxHalfX) : 0f;
        float startY = float.IsFinite(entryPos.Y) ? Math.Clamp(entryPos.Y, -TorsoBoxHalfY, TorsoBoxHalfY) : 0f;
        float startZ = float.IsFinite(entryPos.Z) ? Math.Clamp(entryPos.Z, -TorsoBoxHalfZ, TorsoBoxHalfZ) : TorsoBoxHalfZ;
        var start = new Vector3(startX, startY, startZ);

        bool dirFinite = float.IsFinite(exitDirection.X) &&
                         float.IsFinite(exitDirection.Y) &&
                         float.IsFinite(exitDirection.Z);
        Vector3 dir = dirFinite && exitDirection.LengthSquared() > 1e-6f
            ? Vector3.Normalize(exitDirection)
            : new Vector3(0f, 0f, start.Z < 0f ? 1.0f : -1.0f);

        float tMin = float.NegativeInfinity;
        float tMax = float.PositiveInfinity;

        if (!ClipAxis(start.X, dir.X, -TorsoBoxHalfX, TorsoBoxHalfX, ref tMin, ref tMax) ||
            !ClipAxis(start.Y, dir.Y, -TorsoBoxHalfY, TorsoBoxHalfY, ref tMin, ref tMax) ||
            !ClipAxis(start.Z, dir.Z, -TorsoBoxHalfZ, TorsoBoxHalfZ, ref tMin, ref tMax) ||
            tMax <= 0.05f ||
            tMin > tMax)
        {
            return new Vector3(
                Math.Clamp(start.X + dir.X * 0.5f, -TorsoBoxHalfX, TorsoBoxHalfX),
                Math.Clamp(start.Y + dir.Y * 0.5f, -TorsoBoxHalfY, TorsoBoxHalfY),
                start.Z < 0f ? TorsoBoxHalfZ : -TorsoBoxHalfZ);
        }

        Vector3 hit = start + dir * tMax;
        return new Vector3(
            Math.Clamp(hit.X, -TorsoBoxHalfX, TorsoBoxHalfX),
            Math.Clamp(hit.Y, -TorsoBoxHalfY, TorsoBoxHalfY),
            Math.Clamp(hit.Z, -TorsoBoxHalfZ, TorsoBoxHalfZ));
    }

    /// <summary>
    /// Expands a validated C.2 trajectory packet into an immediate tight entry impulse and either
    /// a delayed through-body cavitation exit wave (<c>depth &gt;= 0.45</c>) or an attenuated
    /// same-side arrest wave (<c>depth &lt; 0.45</c>).
    /// </summary>
    public static BallisticSynthesisResult SynthesizeTrajectory(in LH_EventPacket pkt)
    {
        LH_Flags childFlags = pkt.flags & ~LH_Flags.Penetration;
        float depth = float.IsFinite(pkt.penetration_depth) ? Math.Clamp(pkt.penetration_depth, 0f, 1f) : 0f;
        float exitEnergy = float.IsFinite(pkt.exit_energy) ? Math.Clamp(pkt.exit_energy, 0.01f, 2.0f) : 0.25f;
        float baseSpread = float.IsFinite(pkt.spread_radius) ? Math.Clamp(pkt.spread_radius, 0.01f, 2.50f) : 0.16f;

        Vector3 entryPos = new(
            float.IsFinite(pkt.entry_pos_x) ? pkt.entry_pos_x : 0f,
            float.IsFinite(pkt.entry_pos_y) ? pkt.entry_pos_y : 0f,
            float.IsFinite(pkt.entry_pos_z) ? pkt.entry_pos_z : 1.0f);

        bool dirFinite = float.IsFinite(pkt.exit_dir_x) &&
                         float.IsFinite(pkt.exit_dir_y) &&
                         float.IsFinite(pkt.exit_dir_z);
        Vector3 rawDir = new(pkt.exit_dir_x, pkt.exit_dir_y, pkt.exit_dir_z);
        Vector3 dir = dirFinite && rawDir.LengthSquared() > 1e-6f
            ? Vector3.Normalize(rawDir)
            : new Vector3(0f, 0f, entryPos.Z < 0f ? 1.0f : -1.0f);

        // 1. Immediate sharp entry pulse (energy always >= exitEnergy)
        float entryEnergy = Math.Clamp(
            MathF.Max(exitEnergy, exitEnergy * (1.0f + 0.35f * (1.0f - depth))),
            0.25f,
            1.80f);
        var entryPacket = CreateChildParametric(
            sequenceId: pkt.sequence_id,
            bus: pkt.bus_id,
            zone: pkt.zone_hint,
            flags: childFlags,
            position: entryPos,
            spreadRadius: MathF.Max(0.10f, baseSpread),
            energy: entryEnergy,
            sharpness: 0.95f,
            baseFreqHz: 175f,
            freqGlideHz: 0f,
            decayMs: 65f,
            waveShape: LH_WaveShape.Impulse);

        // 2. Secondary wave: full exit cavitation vs shallow arrest
        if (depth >= ShallowPenetrationThreshold)
        {
            double travelDelayMs = 20.0 + 35.0 * depth;
            Vector3 exitPos = ComputeTorsoExitPoint(entryPos, dir);
            float exitSpread = Math.Clamp(baseSpread * 1.75f, 0.45f, 1.35f);
            float depthGainScale = depth < FullExitDepthThreshold
                ? 0.55f + (depth - ShallowPenetrationThreshold) / (FullExitDepthThreshold - ShallowPenetrationThreshold) * 0.45f
                : 1.0f;
            float scaledExitEnergy = Math.Clamp(exitEnergy * depthGainScale, 0.05f, 2.0f);
            float exitDecayMs = Math.Clamp(90f + scaledExitEnergy * 35f, 90f, 140f);

            var exitPacket = CreateChildParametric(
                sequenceId: pkt.sequence_id,
                bus: pkt.bus_id,
                zone: pkt.zone_hint,
                flags: childFlags,
                position: exitPos,
                spreadRadius: exitSpread,
                energy: scaledExitEnergy,
                sharpness: 0.80f,
                baseFreqHz: 85f,
                freqGlideHz: -35f,
                decayMs: exitDecayMs,
                waveShape: LH_WaveShape.Noise);

            return new BallisticSynthesisResult(
                new SynthesizedBallisticVoice(entryPacket, 0.0),
                new SynthesizedBallisticVoice(exitPacket, travelDelayMs));
        }
        else
        {
            // Shallow impact absorbed inside armor/tissue: keep secondary wave anchored on the entry side
            float entrySideSign = entryPos.Z < 0f ? -1.0f : 1.0f;
            Vector3 shifted = entryPos + dir * (depth * 0.35f);
            float clampedZ = entrySideSign >= 0f
                ? Math.Clamp(shifted.Z, 0.55f, 1.0f)
                : Math.Clamp(shifted.Z, -1.0f, -0.55f);
            Vector3 shallowPos = new(
                Math.Clamp(shifted.X, -TorsoBoxHalfX, TorsoBoxHalfX),
                Math.Clamp(shifted.Y, -TorsoBoxHalfY, TorsoBoxHalfY),
                clampedZ);

            var arrestPacket = CreateChildParametric(
                sequenceId: pkt.sequence_id,
                bus: pkt.bus_id,
                zone: pkt.zone_hint,
                flags: childFlags,
                position: shallowPos,
                spreadRadius: Math.Clamp(baseSpread * 1.40f, 0.35f, 0.90f),
                energy: Math.Clamp(exitEnergy * 0.45f, 0.05f, 2.0f),
                sharpness: 0.65f,
                baseFreqHz: 95f,
                freqGlideHz: -25f,
                decayMs: 80f,
                waveShape: LH_WaveShape.Noise);

            return new BallisticSynthesisResult(
                new SynthesizedBallisticVoice(entryPacket, 0.0),
                new SynthesizedBallisticVoice(arrestPacket, 18.0));
        }
    }

    private static LH_EventPacket CreateChildParametric(
        uint sequenceId,
        LH_BusID bus,
        LH_ZoneHint zone,
        LH_Flags flags,
        Vector3 position,
        float spreadRadius,
        float energy,
        float sharpness,
        float baseFreqHz,
        float freqGlideHz,
        float decayMs,
        LH_WaveShape waveShape)
    {
        var packet = new LH_EventPacket
        {
            target_display_time_ns = 0,
            sequence_id = sequenceId,
            bus_id = bus,
            payload_type = LH_PayloadType.Parametric,
            zone_hint = zone,
            flags = flags,
            entry_pos_x = position.X,
            entry_pos_y = position.Y,
            entry_pos_z = position.Z,
            spread_radius = Math.Clamp(spreadRadius, 0.01f, 2.50f)
        };
        packet.ClearHapticUnion();
        packet.energy = energy;
        packet.attack_sharpness = sharpness;
        packet.base_freq_hz = baseFreqHz;
        packet.freq_glide_hz = freqGlideHz;
        packet.decay_ms = decayMs;
        packet.wave_shape = waveShape;
        return packet;
    }

    private static bool ClipAxis(float origin, float dir, float minBound, float maxBound, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(dir) < 1e-6f)
        {
            return origin >= minBound && origin <= maxBound;
        }

        float invD = 1.0f / dir;
        float t1 = (minBound - origin) * invD;
        float t2 = (maxBound - origin) * invD;
        if (t1 > t2) (t1, t2) = (t2, t1);

        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax;
    }
}
