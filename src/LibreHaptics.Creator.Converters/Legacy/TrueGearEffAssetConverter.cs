using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Creator.Converters.Legacy
{
    /// <summary>
    /// Konwerter plików TrueGear (.eff_asset JSON) do otwartego, neutralnego sprzętowo standardu LHFX v1.1.
    /// Zgodny z TrueGear v2.1:
    /// - Shake (action_type = 0 / "Shake"): 0..19 = przód (5×4, Z = +1.0), 100..119 = tył (5×4, Z = -1.0) -> warstwa vibro.
    /// - Electrical (action_type = 1 / "Electrical"): 0 = lewe ramię (-1.40, 0.35, 0.25, zone_hint = "arm_left"),
    ///   100 = prawe ramię (+1.40, 0.35, 0.25, zone_hint = "arm_right"), [0, 100] = 2 osobne warstwy EMS.
    /// Warstwy pozostają neutralne sprzętowo (device_filter = null), aby działały również na bHaptics/OWO.
    /// </summary>
    public static class TrueGearEffAssetConverter
    {
        public const int SafeEmsPulseWidthUs = 240;

        public static readonly Vector3 LeftArmTcsPosition = new(-1.40f, 0.35f, 0.25f);
        public static readonly Vector3 RightArmTcsPosition = new(1.40f, 0.35f, 0.25f);

        public static LhfxAsset Convert(string effAssetJson, string? effectId = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(effAssetJson);

            string fallbackId = NormalizeId(string.IsNullOrWhiteSpace(effectId) ? "converted_truegear_effect" : effectId);
            string fallbackName = string.IsNullOrWhiteSpace(effectId) ? "Converted TrueGear Effect" : effectId.Trim();

            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata
                {
                    Id = fallbackId,
                    Name = fallbackName,
                    Author = "LH TrueGear Converter",
                    Priority = 8,
                    TargetBus = "CRITICAL_IMPACT",
                    Tags = new List<string> { "legacy", "truegear", "migrated" }
                },
                Spatial = new LhfxSpatial
                {
                    Mode = "tcs_point",
                    DefaultPosition = new LhfxPosition(0f, 0.35f, 1.0f),
                    SpreadRadius = 0.12f,
                    AttenuationCurve = "gaussian"
                }
            };

            try
            {
                using var doc = JsonDocument.Parse(effAssetJson);
                var root = doc.RootElement;

                string? jsonName = TryGetString(root, "name")
                                ?? TryGetString(root, "eventName")
                                ?? TryGetString(root, "uuid");
                if (!string.IsNullOrWhiteSpace(jsonName))
                {
                    asset.Metadata.Name = jsonName.Trim();
                    if (string.IsNullOrWhiteSpace(effectId))
                    {
                        asset.Metadata.Id = NormalizeId(jsonName);
                    }
                }

                if (TryGetTracksArray(root, out var tracksArray))
                {
                    ParseTracks(tracksArray, asset);
                }
            }
            catch (Exception)
            {
                AddFallbackVibroLayer(asset, "truegear_fallback_vibro");
            }

            if (asset.Layers.Count == 0)
            {
                AddFallbackVibroLayer(asset, "truegear_default_vibro");
            }

            return asset;
        }

        private static void ParseTracks(JsonElement tracksArray, LhfxAsset asset)
        {
            int vibroCounter = 0;
            int emsCounter = 0;
            Vector3 spatialSum = Vector3.Zero;
            float spatialWeightSum = 0f;
            float maxSpread = 0.08f;

            foreach (var track in tracksArray.EnumerateArray())
            {
                if (track.ValueKind != JsonValueKind.Object) continue;

                int actionType = ParseActionType(track);
                string intensityMode = ParseIntensityMode(track);
                bool once = ParseBool(track, "once");

                float startTime = Math.Max(0f, TryGetFloat(track, "start_time", 0f));
                float endTime = TryGetFloat(track, "end_time", 0f);
                float durationMs = endTime > startTime
                    ? endTime - startTime
                    : (actionType == 1 ? 60f : 100f);
                if (once && actionType == 1 && endTime <= startTime)
                {
                    durationMs = 60f;
                }

                float startInt = Math.Clamp(TryGetFloat(track, "start_intensity", 50f), 0f, 100f);
                float endInt = Math.Clamp(TryGetFloat(track, "end_intensity", startInt), 0f, 100f);
                float peakIntensity = Math.Clamp(Math.Max(startInt, endInt) / 100f, 0.05f, 1.0f);

                var indices = ParseIndexArray(track);

                if (actionType == 1)
                {
                    // Electrical / EMS (TrueGear v2.1: 0 = lewe ramię, 100 = prawe ramię)
                    var emsChannels = new List<int>(2);
                    foreach (int idx in indices)
                    {
                        if ((idx == 0 || idx == 100) && !emsChannels.Contains(idx))
                        {
                            emsChannels.Add(idx);
                        }
                    }

                    if (emsChannels.Count == 0)
                    {
                        // Defensywny domyślny kanał lewego ramienia przy pustej liście indeksów
                        emsChannels.Add(0);
                    }

                    foreach (int ch in emsChannels)
                    {
                        emsCounter++;
                        bool isLeft = ch == 0;
                        Vector3 armPos = isLeft ? LeftArmTcsPosition : RightArmTcsPosition;
                        string zoneHint = isLeft ? "arm_left" : "arm_right";
                        string layerId = isLeft
                            ? (emsCounter == 1 ? "truegear_ems_arm_left" : $"truegear_ems_arm_left_{emsCounter}")
                            : (emsCounter == 1 ? "truegear_ems_arm_right" : $"truegear_ems_arm_right_{emsCounter}");

                        var layer = new LhfxLayer
                        {
                            Id = layerId,
                            Modality = "ems",
                            Enabled = true,
                            TimeOffsetMs = startTime,
                            ZoneHint = zoneHint,
                            DeviceFilter = null,
                            Envelope = BuildEnvelope(intensityMode, durationMs, startInt, endInt, isEms: true),
                            Parameters = new Dictionary<string, object>
                            {
                                ["intensity"] = peakIntensity,
                                ["pulse_width_us"] = SafeEmsPulseWidthUs,
                                ["frequency_hz"] = 85.0f,
                                ["muscle_group_hint"] = zoneHint
                            }
                        };
                        asset.Layers.Add(layer);

                        spatialSum += armPos * peakIntensity;
                        spatialWeightSum += peakIntensity;
                        maxSpread = Math.Max(maxSpread, 0.14f);
                    }
                }
                else
                {
                    // Shake / Wibracja (0..19 przód Z=+1, 100..119 tył Z=-1)
                    vibroCounter++;
                    var validPositions = new List<Vector3>();
                    var normalizedIndices = new List<int>();

                    foreach (int idx in indices)
                    {
                        if (idx >= 0 && idx < 20)
                        {
                            int row = idx / 4;
                            int col = idx % 4;
                            float x = HardwareTopologyPresets.Torso4x5ColsX[col];
                            float y = HardwareTopologyPresets.Torso4x5RowsY[row];
                            validPositions.Add(new Vector3(x, y, 1.0f));
                            normalizedIndices.Add(idx);
                        }
                        else if (idx >= 100 && idx < 120)
                        {
                            int local = idx - 100;
                            int row = local / 4;
                            int col = local % 4;
                            float x = HardwareTopologyPresets.Torso4x5ColsX[col];
                            float y = HardwareTopologyPresets.Torso4x5RowsY[row];
                            validPositions.Add(new Vector3(x, y, -1.0f));
                            normalizedIndices.Add(20 + local);
                        }
                    }

                    Vector3 trackCentroid = new(0f, 0.35f, 1.0f);
                    float trackSpread = 0.12f;
                    if (validPositions.Count > 0)
                    {
                        Vector3 sum = Vector3.Zero;
                        foreach (var p in validPositions) sum += p;
                        trackCentroid = sum / validPositions.Count;
                        trackSpread = Math.Clamp(MathF.Sqrt(validPositions.Count / 20.0f) * 0.35f, 0.05f, 1.0f);
                    }

                    spatialSum += trackCentroid * peakIntensity;
                    spatialWeightSum += peakIntensity;
                    maxSpread = Math.Max(maxSpread, trackSpread);

                    string layerId = vibroCounter <= 1 ? "truegear_vibro_track" : $"truegear_vibro_track_{vibroCounter}";
                    var parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = peakIntensity,
                        ["sharpness"] = 0.8f,
                        ["base_freq_hz"] = 170.0f,
                        ["freq_glide_hz"] = 0.0f,
                        ["wave_shape"] = "sine",
                        ["active_braking"] = true
                    };
                    if (normalizedIndices.Count > 0)
                    {
                        parameters["motor_indices"] = normalizedIndices.Distinct().ToList();
                    }

                    var layer = new LhfxLayer
                    {
                        Id = layerId,
                        Modality = "vibro",
                        Enabled = true,
                        TimeOffsetMs = startTime,
                        ZoneHint = "torso",
                        DeviceFilter = null,
                        Envelope = BuildEnvelope(intensityMode, durationMs, startInt, endInt, isEms: false),
                        Parameters = parameters
                    };
                    asset.Layers.Add(layer);
                }
            }

            if (spatialWeightSum > 0f)
            {
                Vector3 centroid = spatialSum / spatialWeightSum;
                asset.Spatial.Mode = "tcs_point";
                asset.Spatial.DefaultPosition = new LhfxPosition(centroid.X, centroid.Y, centroid.Z);
                asset.Spatial.SpreadRadius = Math.Clamp(maxSpread, 0.05f, 2.50f);
            }
        }

        private static LhfxEnvelope BuildEnvelope(string intensityMode, float durationMs, float startInt, float endInt, bool isEms)
        {
            float safeDuration = Math.Max(10f, durationMs);
            return intensityMode switch
            {
                "FadeInAndOut" => new LhfxEnvelope
                {
                    AttackMs = safeDuration * 0.5f,
                    DecayMs = safeDuration * 0.5f,
                    SustainLevel = 0.0f,
                    ReleaseMs = 0.0f,
                    CurveType = "smoothstep"
                },
                "Fade" => endInt > startInt
                    ? new LhfxEnvelope
                    {
                        AttackMs = Math.Max(2f, safeDuration - 10f),
                        DecayMs = Math.Min(10f, safeDuration),
                        SustainLevel = 0.0f,
                        ReleaseMs = 0.0f,
                        CurveType = "linear"
                    }
                    : new LhfxEnvelope
                    {
                        AttackMs = isEms ? 1.0f : 2.0f,
                        DecayMs = safeDuration,
                        SustainLevel = 0.0f,
                        ReleaseMs = 0.0f,
                        CurveType = "linear"
                    },
                _ => new LhfxEnvelope
                {
                    AttackMs = isEms ? 1.0f : 2.0f,
                    DecayMs = safeDuration,
                    SustainLevel = 0.0f,
                    ReleaseMs = 0.0f,
                    CurveType = isEms ? "linear" : "exponential_decay"
                }
            };
        }

        private static bool TryGetTracksArray(JsonElement root, out JsonElement tracks)
        {
            if (root.TryGetProperty("tracks", out tracks) && tracks.ValueKind == JsonValueKind.Array)
                return true;
            if (root.TryGetProperty("trackList", out tracks) && tracks.ValueKind == JsonValueKind.Array)
                return true;
            tracks = default;
            return false;
        }

        private static int ParseActionType(JsonElement track)
        {
            if (!track.TryGetProperty("action_type", out var prop)) return 0;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num))
                return num == 1 ? 1 : 0;
            if (prop.ValueKind == JsonValueKind.String)
            {
                string s = prop.GetString()?.Trim() ?? string.Empty;
                if (s.Equals("Electrical", StringComparison.OrdinalIgnoreCase) || s == "1")
                    return 1;
            }
            return 0;
        }

        private static string ParseIntensityMode(JsonElement track)
        {
            if (!track.TryGetProperty("intensity_mode", out var prop)) return "Const";
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num))
            {
                return num switch
                {
                    1 => "Fade",
                    2 => "FadeInAndOut",
                    _ => "Const"
                };
            }
            if (prop.ValueKind == JsonValueKind.String)
            {
                string s = prop.GetString()?.Trim() ?? "Const";
                if (s.Equals("Fade", StringComparison.OrdinalIgnoreCase)) return "Fade";
                if (s.Equals("FadeInAndOut", StringComparison.OrdinalIgnoreCase)) return "FadeInAndOut";
            }
            return "Const";
        }

        private static bool ParseBool(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out var prop)) return false;
            if (prop.ValueKind == JsonValueKind.True) return true;
            if (prop.ValueKind == JsonValueKind.False) return false;
            if (prop.ValueKind == JsonValueKind.String)
                return bool.TryParse(prop.GetString(), out bool parsed) && parsed;
            return false;
        }

        private static List<int> ParseIndexArray(JsonElement track)
        {
            var result = new List<int>();
            if (!track.TryGetProperty("index", out var prop) || prop.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int idx))
                    result.Add(idx);
            }
            return result;
        }

        private static string? TryGetString(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
                return null;
            return prop.GetString();
        }

        private static float TryGetFloat(JsonElement el, string name, float fallback)
        {
            if (!el.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number)
                return fallback;
            return prop.TryGetDouble(out double d) ? (float)d : fallback;
        }

        private static string NormalizeId(string raw)
        {
            return raw.Trim().ToLowerInvariant().Replace(' ', '_');
        }

        private static void AddFallbackVibroLayer(LhfxAsset asset, string id)
        {
            asset.Layers.Add(new LhfxLayer
            {
                Id = id,
                Modality = "vibro",
                Enabled = true,
                TimeOffsetMs = 0f,
                ZoneHint = "torso",
                DeviceFilter = null,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 2f,
                    DecayMs = 80f,
                    SustainLevel = 0f,
                    ReleaseMs = 0f,
                    CurveType = "exponential_decay"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 0.8f,
                    ["sharpness"] = 0.8f,
                    ["base_freq_hz"] = 170f,
                    ["freq_glide_hz"] = 0f,
                    ["wave_shape"] = "sine",
                    ["active_braking"] = true
                }
            });
        }
    }
}
