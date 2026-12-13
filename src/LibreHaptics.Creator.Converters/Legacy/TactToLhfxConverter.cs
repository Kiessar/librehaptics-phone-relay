using System;
using System.Collections.Generic;
using System.Text.Json;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Creator.Converters.Legacy
{
    /// <summary>
    /// Konwerter formatu bHaptics (.tact / Tactot JSON) do otwartego standardu LHFX v1.1.
    /// Zapewnia bezpieczną konwersję z obsługą obu trybów bHaptics: PATH_MODE oraz DOT_MODE.
    /// </summary>
    public static class TactToLhfxConverter
    {
        public static LhfxAsset Convert(string tactJsonContent, string effectId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tactJsonContent);

            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata
                {
                    Id = string.IsNullOrWhiteSpace(effectId) ? "converted_tact_effect" : effectId.ToLowerInvariant().Replace(' ', '_'),
                    Name = string.IsNullOrWhiteSpace(effectId) ? "Converted bHaptics Effect" : effectId,
                    Author = "LH Legacy Converter",
                    Priority = 8,
                    TargetBus = "CRITICAL_IMPACT",
                    Tags = new List<string> { "legacy", "bhaptics", "migrated" }
                },
                Spatial = new LhfxSpatial
                {
                    Mode = "tcs_point",
                    DefaultPosition = new LhfxPosition(0f, 0.4f, 1f),
                    SpreadRadius = 0.08f,
                    AttenuationCurve = "gaussian"
                }
            };

            try
            {
                using var doc = JsonDocument.Parse(tactJsonContent);
                var root = doc.RootElement;

                if (root.TryGetProperty("project", out var projectElement))
                {
                    ParseProjectTracks(projectElement, asset);
                }
                else
                {
                    ParseGenericPattern(root, asset);
                }
            }
            catch (Exception)
            {
                AddDefaultVibroLayer(asset, "tact_fallback_layer", 180f, 60f);
            }

            if (asset.Layers.Count == 0)
            {
                AddDefaultVibroLayer(asset, "tact_default_layer", 180f, 60f);
            }

            return asset;
        }

        private static string? TryGetStringOrNull(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out var prop)) return null;
            if (prop.ValueKind != JsonValueKind.String) return null;
            return prop.GetString();
        }

        private static bool TryGetNumber(JsonElement el, string name, out double value)
        {
            value = 0;
            if (!el.TryGetProperty(name, out var prop)) return false;
            return prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value);
        }

        private static bool IsPathEffect(JsonElement effect)
        {
            string? modes = TryGetStringOrNull(effect, "modes");
            return modes == "PATH_MODE" || effect.TryGetProperty("pathPoints", out _);
        }

        private static bool IsDotEffect(JsonElement effect)
        {
            string? modes = TryGetStringOrNull(effect, "modes");
            return modes == "DOT_MODE" || effect.TryGetProperty("dotPoints", out _);
        }

        private static void ParseProjectTracks(JsonElement projectElement, LhfxAsset asset)
        {
            if (!projectElement.TryGetProperty("tracks", out var tracksElement) || tracksElement.ValueKind != JsonValueKind.Array)
            {
                AddDefaultVibroLayer(asset, "tact_vibro_track", 180f, 80f);
                return;
            }

            int trackIndex = 0;
            var keyframes = new List<LhfxKeyframe>();
            int pathLayerCounter = 0;
            int dotLayerCounter = 0;

            foreach (var track in tracksElement.EnumerateArray())
            {
                trackIndex++;
                string? trackName = TryGetStringOrNull(track, "name");
                if (track.TryGetProperty("effects", out var effectsElement) && effectsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var effect in effectsElement.EnumerateArray())
                    {
                        if (IsPathEffect(effect))
                        {
                            pathLayerCounter++;
                            ParsePathEffect(effect, asset, keyframes, pathLayerCounter, trackName);
                        }
                        else if (IsDotEffect(effect))
                        {
                            dotLayerCounter++;
                            ParseDotEffect(effect, asset, dotLayerCounter, trackName);
                        }
                    }
                }
            }

            if (keyframes.Count > 0)
            {
                keyframes.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
                asset.Spatial.Mode = "tcs_path";
                asset.Spatial.Keyframes = keyframes;
            }

            if (asset.Layers.Count == 0)
            {
                AddDefaultVibroLayer(asset, "vibro_migrated", 180f, 100f);
            }
        }

        private static bool IsBackLayout(JsonElement effect, string? trackName)
        {
            string? hint = TryGetStringOrNull(effect, "layout")
                        ?? TryGetStringOrNull(effect, "position")
                        ?? trackName;
            return hint != null && hint.Contains("back", StringComparison.OrdinalIgnoreCase);
        }

        private static void ParsePathEffect(JsonElement effect, LhfxAsset asset, List<LhfxKeyframe> keyframes, int layerIndex, string? trackName)
        {
            JsonElement pointsArray = default;
            if (effect.TryGetProperty("pointList", out var p1)) pointsArray = p1;
            else if (effect.TryGetProperty("pathPoints", out var p2)) pointsArray = p2;

            bool isBack = IsBackLayout(effect, trackName);

            if (pointsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var pt in pointsArray.EnumerateArray())
                {
                    float x = 0.5f, y = 0.5f, timeMs = 0f;
                    if (TryGetNumber(pt, "x", out double dx)) x = (float)dx;
                    if (TryGetNumber(pt, "y", out double dy)) y = (float)dy;
                    // Tactot przechowuje offsetTime w ms; time w sekundach traktujemy jako ms*1000
                    if (TryGetNumber(pt, "time", out double dt))
                    {
                        // Jeśli wartość przypomina sekundy (0..60s), przeliczamy; większe (>60) traktujemy jako ms
                        timeMs = dt <= 60.0 ? (float)(dt * 1000.0) : (float)dt;
                    }
                    else if (TryGetNumber(pt, "offsetTime", out double dto))
                    {
                        timeMs = dto <= 60.0 ? (float)(dto * 1000.0) : (float)dto;
                    }

                    var tcs = TcsCoordinateSystem.FromBhapticsPath2D(x, y, isBack);

                    keyframes.Add(new LhfxKeyframe
                    {
                        TimeMs = timeMs,
                        Position = new LhfxPosition(tcs.X, tcs.Y, tcs.Z),
                        SpreadRadius = 0.08f,
                        EnergyMultiplier = 1.0f
                    });
                }
            }

            string id = layerIndex <= 1 ? "vibro_path_layer" : $"vibro_path_layer_{layerIndex}";
            AddDefaultVibroLayer(asset, id, 200f, 120f);
        }

        private static void ParseDotEffect(JsonElement effect, LhfxAsset asset, int layerIndex, string? trackName)
        {
            // DOT_MODE: centroid aktywnych silników 4x5=20 i spread_radius = Clamp(sqrt(N/20)*0.35, 0.05, 0.8)
            bool isBack = IsBackLayout(effect, trackName);
            float z = isBack ? -1.0f : 1.0f;

            var motors = new List<(int Index, float Intensity)>();
            if (effect.TryGetProperty("effects", out var effectsArr) && effectsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var motor in effectsArr.EnumerateArray())
                {
                    int idx = 0;
                    float intensity = 0f;
                    bool hasIdx = TryGetNumber(motor, "index", out double di) && (idx = (int)di) >= 0 && idx < 20;
                    bool hasInt = TryGetNumber(motor, "intensity", out double dInt) && (intensity = (float)dInt) > 0f;
                    if (hasIdx && hasInt)
                        motors.Add((idx, intensity));
                }
            }
            else if (TryGetNumber(effect, "index", out double di2) && TryGetNumber(effect, "intensity", out double dInt2))
            {
                int idx = (int)di2;
                float intensity = (float)dInt2;
                if (idx >= 0 && idx < 20 && intensity > 0f)
                    motors.Add((idx, intensity));
            }

            if (motors.Count > 0)
            {
                // Centroid masowy w TCS (siatka 4x5; przód Z=+1, plecy Z=-1; wiersz 0 = góra +Y, wiersz 4 = dół -Y)
                float cx = 0f, cy = 0f, sum = 0f;
                foreach (var (idx, inten) in motors)
                {
                    int col = idx % 4;       // 0..3
                    int row = idx / 4;       // 0..4 (0 = góra klatki/pleców, 4 = dół pasa)
                    float x = HardwareTopologyPresets.Torso4x5ColsX[col];
                    float y = HardwareTopologyPresets.Torso4x5RowsY[row];
                    float w = inten / 100f;
                    cx += x * w;
                    cy += y * w;
                    sum += w;
                }
                float zx = cx / sum, zy = cy / sum;
                float n = motors.Count;
                float spread = Math.Clamp(MathF.Sqrt(n / 20.0f) * 0.35f, 0.05f, 0.8f);

                // Nadpisujemy domyślny Spatial dla tego efektu
                asset.Spatial.Mode = "tcs_point";
                asset.Spatial.DefaultPosition = new LhfxPosition(zx, zy, z);
                asset.Spatial.SpreadRadius = spread;
            }

            string id = layerIndex <= 1 ? "vibro_dot_layer" : $"vibro_dot_layer_{layerIndex}";
            AddDefaultVibroLayer(asset, id, 160f, 80f);
        }

        private static void ParseGenericPattern(JsonElement root, LhfxAsset asset)
        {
            AddDefaultVibroLayer(asset, "generic_tact_layer", 180f, 100f);
        }

        private static void AddDefaultVibroLayer(LhfxAsset asset, string id, float freqHz, float decayMs)
        {
            var layer = new LhfxLayer
            {
                Id = id,
                Modality = "vibro",
                Enabled = true,
                TimeOffsetMs = 0.0f,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 2.0f,
                    DecayMs = decayMs,
                    SustainLevel = 0.0f,
                    ReleaseMs = 0.0f,
                    CurveType = "exponential_decay"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 1.0f,
                    ["sharpness"] = 0.8f,
                    ["base_freq_hz"] = freqHz,
                    ["freq_glide_hz"] = 0.0f,
                    ["wave_shape"] = "sine",
                    ["active_braking"] = true
                }
            };
            asset.Layers.Add(layer);
        }
    }
}
