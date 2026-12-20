using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibreHaptics.Core.LHFX.Models
{
    /// <summary>
    /// Główny model dokumentu zasobu haptycznego w otwartym standardzie LHFX v1.1.
    /// </summary>
    public sealed class LhfxAsset
    {
        [JsonPropertyName("lhfx_version")]
        public string LhfxVersion { get; set; } = "1.1";

        [JsonPropertyName("metadata")]
        public LhfxMetadata Metadata { get; set; } = new();

        [JsonPropertyName("spatial")]
        public LhfxSpatial Spatial { get; set; } = new();

        [JsonPropertyName("telemetry_bindings")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? TelemetryBindings { get; set; } = new();

        [JsonPropertyName("layers")]
        public List<LhfxLayer> Layers { get; set; } = new();
    }

    public sealed class LhfxMetadata
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "new_effect";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "New Haptic Effect";

        [JsonPropertyName("author")]
        public string Author { get; set; } = "LH Author";

        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0.0";

        [JsonPropertyName("priority")]
        public int Priority { get; set; } = 8; // 0..10

        [JsonPropertyName("target_bus")]
        public string TargetBus { get; set; } = "CRITICAL_IMPACT"; // LH_BusID: CRITICAL_IMPACT, WEAPON_RECOIL, ENVIRONMENT, PLAYER_VITALS, UI_FEEDBACK oraz aliast UI_AND_BODY (legacy)

        [JsonPropertyName("tags")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Tags { get; set; } = new();
    }

    public sealed class LhfxPosition
    {
        [JsonPropertyName("x")]
        public float X { get; set; }

        [JsonPropertyName("y")]
        public float Y { get; set; }

        [JsonPropertyName("z")]
        public float Z { get; set; }

        public LhfxPosition() { }

        public LhfxPosition(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public sealed class LhfxKeyframe
    {
        [JsonPropertyName("time_ms")]
        public float TimeMs { get; set; }

        [JsonPropertyName("position")]
        public LhfxPosition Position { get; set; } = new();

        [JsonPropertyName("spread_radius")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? SpreadRadius { get; set; }

        [JsonPropertyName("energy_multiplier")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? EnergyMultiplier { get; set; }
    }

    public sealed class LhfxSpatial
    {
        /// <summary>
        /// Tryb pozycjonowania: "tcs_point", "tcs_path", "tcs_trajectory", "tcs_global".
        /// </summary>
        [JsonPropertyName("mode")]
        public string Mode { get; set; } = "tcs_point";

        [JsonPropertyName("default_position")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LhfxPosition? DefaultPosition { get; set; }

        [JsonPropertyName("spread_radius")]
        public float SpreadRadius { get; set; } = 0.08f; // metry [0.01 .. 2.50] (spec LHFX 1.1)

        [JsonPropertyName("attenuation_curve")]
        public string AttenuationCurve { get; set; } = "gaussian"; // "gaussian", "linear", "inverse_square"

        [JsonPropertyName("keyframes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<LhfxKeyframe>? Keyframes { get; set; }
    }

    public sealed class LhfxEnvelope
    {
        [JsonPropertyName("attack_ms")]
        public float AttackMs { get; set; } = 2.0f;

        [JsonPropertyName("decay_ms")]
        public float DecayMs { get; set; } = 45.0f;

        [JsonPropertyName("sustain_level")]
        public float SustainLevel { get; set; } = 0.0f;

        [JsonPropertyName("release_ms")]
        public float ReleaseMs { get; set; } = 0.0f;

        [JsonPropertyName("curve_type")]
        public string CurveType { get; set; } = "exponential_decay"; // linear, exponential_decay, exponential_rise, smoothstep, logarithmic
        /// <summary>Optional curve for the attack (rise) segment only. Null/empty = same as <see cref="CurveType"/>.</summary>
        [JsonPropertyName("attack_curve_type")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AttackCurveType { get; set; }
    }

    public sealed class LhfxLayer
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "layer_1";

        /// <summary>
        /// Identyfikator ścieżki roboczej (grupuje kolejne części/klipy jednego efektu na jednej linii czasu).
        /// Pomijane przy eksporcie produkcyjnym .lhfx (używane w edytorze i .lhfxproj).
        /// </summary>
        [JsonPropertyName("track_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TrackId { get; set; }

        /// <summary>
        /// Efektywny identyfikator ścieżki (TrackId jeśli ustawiony, w przeciwnym razie Id).
        /// </summary>
        [JsonIgnore]
        public string EffectiveTrackId => string.IsNullOrWhiteSpace(TrackId) ? Id : TrackId;

        /// <summary>
        /// Modalność fizyczna: "vibro", "ems", "thermal", "pressure".
        /// </summary>
        [JsonPropertyName("modality")]
        public string Modality { get; set; } = "vibro";

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("time_offset_ms")]
        public float TimeOffsetMs { get; set; } = 0.0f;

        [JsonPropertyName("is_muted")]
        public bool IsMuted { get; set; } = false;

        [JsonPropertyName("is_solo")]
        public bool IsSolo { get; set; } = false;

        [JsonPropertyName("device_filter")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? DeviceFilter { get; set; }

        /// <summary>
        /// Sugestia strefy anatomicznej (LH_ZoneHint): "Auto" (null, z TCS) lub
        /// Torso / Head / ArmLeft / ArmRight / HandLeft / HandRight / Feet.
        /// Puste / "Auto" pomijane w JSON (schemat .lhfx).
        /// </summary>
        [JsonPropertyName("zone_hint")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ZoneHint { get; set; }

        [JsonPropertyName("envelope")]
        public LhfxEnvelope Envelope { get; set; } = new();

        /// <summary>
        /// Parametry warstwy specyficzne dla modalności (wartości numeryczne, logiczne lub formuły $zmienna).
        /// </summary>
        [JsonPropertyName("parameters")]
        public Dictionary<string, object> Parameters { get; set; } = new();
    }

    /// <summary>
    /// Pojedynczy etap / klatka czasowa (step) wewnątrz jednego połączonego efektu z Trybu Prostego.
    /// Przechowuje czas startu względem początku klipu, czas trwania oraz indywidualną moc każdego silnika.
    /// </summary>
    public sealed class SimpleMotorFrame
    {
        [JsonPropertyName("start_ms")]
        public float StartMs { get; set; }

        [JsonPropertyName("duration_ms")]
        public float DurationMs { get; set; }

        [JsonPropertyName("motor_intensities")]
        public Dictionary<string, float> MotorIntensities { get; set; } = new();
    }

    /// <summary>
    /// Wspólne narzędzia odczytu, zapisu, łączenia i ewaluacji klatek wieloetapowych (motor_frames) w warstwach LHFX.
    /// </summary>
    public static class SimpleMotorFrameCodec
    {
        public const string TransitionStep = "step";
        public const string TransitionLinear = "linear";
        public const string TransitionSmoothStep = "smoothstep";
        public const float DefaultTransitionMs = 60.0f;

        public static string NormalizeTransitionMode(string? mode)
        {
            return (mode?.Trim().ToLowerInvariant()) switch
            {
                TransitionLinear => TransitionLinear,
                TransitionSmoothStep => TransitionSmoothStep,
                _ => TransitionStep
            };
        }

        public static (string Mode, float TransitionMs) GetTransitionSettings(LhfxLayer? layer)
        {
            if (layer?.Parameters == null) return (TransitionStep, DefaultTransitionMs);

            string mode = TransitionStep;
            if (layer.Parameters.TryGetValue("transition_mode", out var mObj) && mObj != null)
            {
                mode = NormalizeTransitionMode(mObj.ToString());
            }

            float transMs = DefaultTransitionMs;
            if (layer.Parameters.TryGetValue("transition_ms", out var tObj) && tObj != null)
            {
                if (tObj is JsonElement je && je.ValueKind == JsonValueKind.Number && je.TryGetSingle(out float jf))
                    transMs = Math.Clamp(jf, 0.0f, 500.0f);
                else if (float.TryParse(tObj.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float pf))
                    transMs = Math.Clamp(pf, 0.0f, 500.0f);
            }

            return (mode, transMs);
        }

        public static void SetTransitionSettings(LhfxLayer layer, string mode, float transitionMs)
        {
            ArgumentNullException.ThrowIfNull(layer);
            layer.Parameters ??= new Dictionary<string, object>();
            layer.Parameters["transition_mode"] = NormalizeTransitionMode(mode);
            layer.Parameters["transition_ms"] = MathF.Round(Math.Clamp(transitionMs, 0.0f, 500.0f), 1);
        }

        public static float ShapeTransitionAlpha(float u, string mode)
        {
            u = Math.Clamp(u, 0.0f, 1.0f);
            return NormalizeTransitionMode(mode) switch
            {
                TransitionSmoothStep => u * u * (3.0f - 2.0f * u),
                _ => u
            };
        }

        public static bool HasExplicitFrames(LhfxLayer? layer)
        {
            if (layer?.Parameters == null) return false;
            if (!layer.Parameters.TryGetValue("motor_frames", out var raw) || raw == null) return false;
            return ParseFramesList(raw).Count > 0;
        }

        public static bool TryGetExplicitFrames(LhfxLayer? layer, out List<SimpleMotorFrame> frames)
        {
            frames = new List<SimpleMotorFrame>();
            if (layer?.Parameters == null) return false;
            if (!layer.Parameters.TryGetValue("motor_frames", out var raw) || raw == null) return false;

            frames = ParseFramesList(raw);
            return frames.Count > 0;
        }

        public static List<SimpleMotorFrame> ParseFramesOrFallback(LhfxLayer? layer)
        {
            if (layer == null) return new List<SimpleMotorFrame>();
            if (TryGetExplicitFrames(layer, out var explicitFrames))
            {
                return explicitFrames;
            }

            var perMotor = ParseMotorIntensities(layer);
            if (perMotor.Count == 0) return new List<SimpleMotorFrame>();

            float duration = layer.Envelope != null
                ? Math.Max(30.0f, layer.Envelope.AttackMs + layer.Envelope.DecayMs + layer.Envelope.ReleaseMs)
                : 180.0f;

            var dict = new Dictionary<string, float>(perMotor.Count);
            foreach (var kv in perMotor)
            {
                dict[kv.Key.ToString(CultureInfo.InvariantCulture)] = Math.Clamp(kv.Value, 0.05f, 1.0f);
            }

            return new List<SimpleMotorFrame>
            {
                new SimpleMotorFrame
                {
                    StartMs = 0.0f,
                    DurationMs = duration,
                    MotorIntensities = dict
                }
            };
        }

        public static List<SimpleMotorFrame> CloneFrames(IEnumerable<SimpleMotorFrame> frames)
        {
            return frames
                .Select(f => new SimpleMotorFrame
                {
                    StartMs = Math.Max(0.0f, f.StartMs),
                    DurationMs = Math.Max(10.0f, f.DurationMs),
                    MotorIntensities = new Dictionary<string, float>(f.MotorIntensities)
                })
                .OrderBy(f => f.StartMs)
                .ToList();
        }

        public static float ComputeTotalDurationMs(IReadOnlyList<SimpleMotorFrame> frames)
        {
            if (frames == null || frames.Count == 0) return 0.0f;
            float maxEnd = 0.0f;
            for (int i = 0; i < frames.Count; i++)
            {
                float end = Math.Max(0.0f, frames[i].StartMs) + Math.Max(10.0f, frames[i].DurationMs);
                if (end > maxEnd) maxEnd = end;
            }
            return maxEnd;
        }

        public static float GetFramePeakIntensity(SimpleMotorFrame? frame)
        {
            if (frame?.MotorIntensities == null || frame.MotorIntensities.Count == 0) return 0.0f;
            float peak = 0.0f;
            foreach (var v in frame.MotorIntensities.Values)
            {
                float clamped = Math.Clamp(v, 0.0f, 1.5f);
                if (clamped > peak) peak = clamped;
            }
            return peak;
        }

        public static SimpleMotorFrame? FindFrameAtLocalTime(
            IReadOnlyList<SimpleMotorFrame> frames,
            float localTimeMs,
            out int frameIndex)
        {
            frameIndex = -1;
            if (frames == null || frames.Count == 0 || localTimeMs < 0.0f) return null;

            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                float start = Math.Max(0.0f, f.StartMs);
                float end = start + Math.Max(10.0f, f.DurationMs);
                bool isLast = i == frames.Count - 1;
                if (localTimeMs >= start && (isLast ? localTimeMs <= end + 0.01f : localTimeMs < end))
                {
                    frameIndex = i;
                    return f;
                }
            }

            return null;
        }

        /// <summary>
        /// Wylicza dokładną mapę aktywnych silników i ich mocy w danym lokalnym punkcie czasowym warstwy,
        /// uwzględniając wybrany tryb łagodnego łączenia (step / linear / smoothstep).
        /// </summary>
        public static bool EvaluateMotorsAtLocalTime(
            LhfxLayer? layer,
            float localTimeMs,
            out Dictionary<int, float> motors)
        {
            motors = new Dictionary<int, float>();
            if (!TryGetExplicitFrames(layer, out var frames) || frames.Count == 0) return false;

            float totalDuration = ComputeTotalDurationMs(frames);
            if (localTimeMs < 0.0f || localTimeMs > totalDuration + 0.01f)
            {
                return true;
            }

            var (mode, transitionMs) = GetTransitionSettings(layer);

            // Tryb schodkowy: natychmiastowe przejście na granicy etapów
            if (mode == TransitionStep || transitionMs <= 1.0f)
            {
                var stepFrame = FindFrameAtLocalTime(frames, localTimeMs, out _);
                if (stepFrame == null) return true;

                float attackGain = 1.0f;
                if (layer?.Envelope != null && layer.Envelope.AttackMs > 0.5f && localTimeMs < layer.Envelope.AttackMs)
                {
                    attackGain = Math.Clamp(localTimeMs / layer.Envelope.AttackMs, 0.05f, 1.0f);
                }
                AddScaledFrameMotors(stepFrame, attackGain, motors);
                return true;
            }

            // Tryb łagodnego łączenia (linear / smoothstep): sprawdzamy strefy przejść między kolejnymi etapami
            for (int i = 0; i < frames.Count - 1; i++)
            {
                var fA = frames[i];
                var fB = frames[i + 1];
                float endA = Math.Max(0.0f, fA.StartMs) + Math.Max(10.0f, fA.DurationMs);
                float startB = Math.Max(0.0f, fB.StartMs);
                float gap = startB - endA;

                if (gap <= 1.0f)
                {
                    float effWindow = Math.Min(transitionMs, Math.Min(fA.DurationMs, fB.DurationMs) * 0.9f);
                    float halfW = effWindow * 0.5f;
                    if (effWindow > 1.0f && localTimeMs >= startB - halfW && localTimeMs <= startB + halfW)
                    {
                        float u = Math.Clamp((localTimeMs - (startB - halfW)) / effWindow, 0.0f, 1.0f);
                        float alpha = ShapeTransitionAlpha(u, mode);
                        BlendTwoFrames(fA, fB, alpha, motors);
                        return true;
                    }
                }
            }

            // Poza strefą przejścia międzyetapowego: pojedynczy etap z łagodnym wejściem/wyjściem na brzegach
            var frame = FindFrameAtLocalTime(frames, localTimeMs, out int frameIdx);
            if (frame == null) return true;

            float fStart = Math.Max(0.0f, frame.StartMs);
            float fDur = Math.Max(10.0f, frame.DurationMs);
            float fEnd = fStart + fDur;

            bool hasPrevGap = frameIdx == 0 ||
                (fStart - (frames[frameIdx - 1].StartMs + frames[frameIdx - 1].DurationMs) > 1.0f);
            bool hasNextGap = frameIdx == frames.Count - 1 ||
                (frames[frameIdx + 1].StartMs - fEnd > 1.0f);

            float gain = 1.0f;
            float edgeMax = Math.Min(transitionMs * 0.5f, fDur * 0.45f);
            if (edgeMax > 1.0f)
            {
                if (hasPrevGap && localTimeMs - fStart < edgeMax)
                {
                    gain = Math.Min(gain, ShapeTransitionAlpha((localTimeMs - fStart) / edgeMax, mode));
                }
                if (hasNextGap && fEnd - localTimeMs < edgeMax)
                {
                    gain = Math.Min(gain, ShapeTransitionAlpha((fEnd - localTimeMs) / edgeMax, mode));
                }
            }

            AddScaledFrameMotors(frame, gain, motors);
            return true;
        }

        public static bool TryEvaluateFrameEnergy(LhfxLayer? layer, float localTimeMs, out float energy)
        {
            energy = 0.0f;
            if (!EvaluateMotorsAtLocalTime(layer, localTimeMs, out var motors)) return false;

            float peak = 0.0f;
            foreach (var v in motors.Values)
            {
                if (v > peak) peak = v;
            }
            energy = Math.Clamp(peak, 0.0f, 1.5f);
            return true;
        }

        private static void AddScaledFrameMotors(SimpleMotorFrame frame, float scale, Dictionary<int, float> target)
        {
            if (scale <= 0.005f) return;
            foreach (var kv in frame.MotorIntensities)
            {
                if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                {
                    float val = Math.Clamp(kv.Value * scale, 0.0f, 1.0f);
                    if (val > 0.005f)
                    {
                        if (!target.TryGetValue(idx, out float prev) || val > prev)
                            target[idx] = val;
                    }
                }
            }
        }

        private static void BlendTwoFrames(SimpleMotorFrame a, SimpleMotorFrame b, float alpha, Dictionary<int, float> target)
        {
            var mapA = new Dictionary<int, float>();
            var mapB = new Dictionary<int, float>();
            AddScaledFrameMotors(a, 1.0f, mapA);
            AddScaledFrameMotors(b, 1.0f, mapB);

            foreach (int idx in mapA.Keys.Union(mapB.Keys))
            {
                float va = mapA.TryGetValue(idx, out float aVal) ? aVal : 0.0f;
                float vb = mapB.TryGetValue(idx, out float bVal) ? bVal : 0.0f;
                float blended = va * (1.0f - alpha) + vb * alpha;
                if (blended > 0.005f)
                {
                    target[idx] = Math.Clamp(blended, 0.0f, 1.0f);
                }
            }
        }

        public static Dictionary<int, float> ParseMotorIntensities(LhfxLayer? layer)
        {
            var result = new Dictionary<int, float>();
            if (layer?.Parameters == null) return result;

            float fallbackIntensity = 1.0f;
            if (layer.Parameters.TryGetValue("intensity", out var rawInt) &&
                float.TryParse(rawInt?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedFallback))
            {
                fallbackIntensity = Math.Clamp(parsedFallback, 0.05f, 1.0f);
            }

            if (layer.Parameters.TryGetValue("motor_intensities", out var miObj) && miObj != null)
            {
                MergeIntensityObjectIntoMap(miObj, result);
            }

            if (result.Count == 0 && TryGetExplicitFrames(layer, out var frames))
            {
                foreach (var frame in frames)
                {
                    foreach (var kv in frame.MotorIntensities)
                    {
                        if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                        {
                            float val = Math.Clamp(kv.Value, 0.05f, 1.0f);
                            if (!result.TryGetValue(idx, out float prev) || val > prev)
                                result[idx] = val;
                        }
                    }
                }
            }

            if (result.Count == 0 &&
                layer.Parameters.TryGetValue("motor_indices", out var indicesObj) &&
                indicesObj != null)
            {
                string raw = indicesObj.ToString() ?? string.Empty;
                foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                    {
                        result[idx] = fallbackIntensity;
                    }
                }
            }

            return result;
        }

        public static void ApplyFramesToLayer(LhfxLayer layer, List<SimpleMotorFrame> frames)
        {
            ArgumentNullException.ThrowIfNull(layer);
            var cleanFrames = CloneFrames(frames);

            layer.Parameters ??= new Dictionary<string, object>();
            layer.Parameters["motor_frames"] = cleanFrames;

            var merged = new Dictionary<int, float>();
            foreach (var f in cleanFrames)
            {
                foreach (var kv in f.MotorIntensities)
                {
                    if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                    {
                        float val = Math.Clamp(kv.Value, 0.05f, 1.0f);
                        if (!merged.TryGetValue(idx, out float prev) || val > prev)
                            merged[idx] = val;
                    }
                }
            }

            var mergedStr = new Dictionary<string, float>(merged.Count);
            foreach (var kv in merged.OrderBy(k => k.Key))
            {
                mergedStr[kv.Key.ToString(CultureInfo.InvariantCulture)] = MathF.Round(kv.Value, 3);
            }

            layer.Parameters["motor_indices"] = string.Join(",", merged.Keys.OrderBy(k => k));
            layer.Parameters["motor_intensities"] = mergedStr;
            layer.Parameters["intensity"] = merged.Count > 0 ? MathF.Round(merged.Values.Max(), 3) : 1.0f;

            float totalDuration = Math.Max(30.0f, ComputeTotalDurationMs(cleanFrames));
            float attack = Math.Min(5.0f, totalDuration * 0.1f);
            float decay = Math.Max(15.0f, totalDuration - attack);

            layer.Envelope ??= new LhfxEnvelope();
            layer.Envelope.AttackMs = attack;
            layer.Envelope.DecayMs = decay;
            layer.Envelope.SustainLevel = 0.0f;
            layer.Envelope.ReleaseMs = 0.0f;
            layer.Envelope.CurveType = "exponential_decay";
        }

        private static List<SimpleMotorFrame> ParseFramesList(object raw)
        {
            var list = new List<SimpleMotorFrame>();

            if (raw is IEnumerable<SimpleMotorFrame> typed)
            {
                foreach (var f in typed)
                {
                    if (f != null && f.DurationMs > 0.0f)
                    {
                        list.Add(new SimpleMotorFrame
                        {
                            StartMs = Math.Max(0.0f, f.StartMs),
                            DurationMs = Math.Max(10.0f, f.DurationMs),
                            MotorIntensities = f.MotorIntensities != null
                                ? new Dictionary<string, float>(f.MotorIntensities)
                                : new Dictionary<string, float>()
                        });
                    }
                }
            }
            else if (raw is JsonElement je && je.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in je.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    float startMs = 0.0f;
                    float durationMs = 180.0f;
                    if (item.TryGetProperty("start_ms", out var sProp) && sProp.TryGetSingle(out float sVal))
                        startMs = Math.Max(0.0f, sVal);
                    if (item.TryGetProperty("duration_ms", out var dProp) && dProp.TryGetSingle(out float dVal))
                        durationMs = Math.Max(10.0f, dVal);

                    var motorMap = new Dictionary<string, float>();
                    if (item.TryGetProperty("motor_intensities", out var mProp) && mProp.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in mProp.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetSingle(out float val))
                                motorMap[prop.Name] = Math.Clamp(val, 0.05f, 1.0f);
                        }
                    }

                    list.Add(new SimpleMotorFrame
                    {
                        StartMs = startMs,
                        DurationMs = durationMs,
                        MotorIntensities = motorMap
                    });
                }
            }

            list.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
            return list;
        }

        private static void MergeIntensityObjectIntoMap(object miObj, Dictionary<int, float> target)
        {
            if (miObj is IDictionary<string, float> floatDict)
            {
                foreach (var kv in floatDict)
                {
                    if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                        target[idx] = Math.Clamp(kv.Value, 0.05f, 1.0f);
                }
            }
            else if (miObj is IDictionary<string, object> objDict)
            {
                foreach (var kv in objDict)
                {
                    if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                        float.TryParse(kv.Value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
                    {
                        target[idx] = Math.Clamp(val, 0.05f, 1.0f);
                    }
                }
            }
            else if (miObj is JsonElement je && je.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in je.EnumerateObject())
                {
                    if (int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                        prop.Value.ValueKind == JsonValueKind.Number &&
                        prop.Value.TryGetSingle(out float val))
                    {
                        target[idx] = Math.Clamp(val, 0.05f, 1.0f);
                    }
                }
            }
        }
    }
}
