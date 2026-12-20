using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Pełna skompilowana klatka harmonogramu zasobu <see cref="LhfxAsset"/>
/// niosąca pakiet ABI v1.1, opcjonalny <see cref="EmsFrameParameters"/>, opóźnienie startu oraz pełną obwiednię ADSR.
/// </summary>
public readonly record struct LhfxScheduledFrame(
    LH_EventPacket Packet,
    EmsFrameParameters? EmsOverride,
    double StartDelayMs,
    VoiceEnvelopeOverride? EnvelopeOverride);

/// <summary>
/// Rejestr i ewaluator zasobów LHFX v1.1 z hierarchią rozstrzygania:
/// User Override ➔ Game Pack ➔ Global Pack ➔ Heurystyczny Analizator Semantyczny.
/// Prekompiluje warstwy przy ładowaniu z dysku, obsługuje <c>Spatial.Keyframes</c>, pozycje per warstwa oraz pełne ADSR.
/// </summary>
public sealed class LhfxAssetRegistry
{
    public const string DefaultAndroidBaseDirectory = "/sdcard/LibreHaptics";

    private static readonly FastFormulaCompiler FormulaCompiler = new();
    private static readonly ConcurrentDictionary<string, Func<TelemetryContext, float>?> CompiledFormulaCache = new(StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<LhfxAsset, CompiledLhfxAsset> CompiledAssetCache = new();
    private static readonly IReadOnlyList<ActuatorDefinition> DefaultX40Topology = DeviceTopologies.CreateBhapticsX40();
    private static readonly IReadOnlyList<ActuatorDefinition> DefaultX16Topology = DeviceTopologies.CreateBhapticsX16();
    private static readonly IReadOnlyList<ActuatorDefinition> DefaultTrueGearTopology = DeviceTopologies.CreateTrueGearVest();
    private static readonly IReadOnlyList<ActuatorDefinition> DefaultOwoTopology = DeviceTopologies.CreateOwoSkin10();

    private sealed class CompiledLhfxAsset
    {
        public required LH_BusID Bus;
        public required TcsVector3 DefaultPosition;
        public required float SpreadRadius;
        public required bool HasTelemetryBindings;
        public required LhfxKeyframe[]? SortedKeyframes;
        public required CompiledLhfxLayer[] Layers;
    }

    private sealed class CompiledLhfxLayer
    {
        public required LhfxLayer Source;
        public required string Id;
        public required string Modality;
        public required bool IsEmsModality;
        public required float TimeOffsetMs;
        public required float AttackMs;
        public required float DecayMs;
        public required float SustainLevel;
        public required float ReleaseMs;
        public required EnvelopeCurveType CurveType;
        public required EnvelopeCurveType AttackCurveType;
        public required float BaseIntensity;
        public required float BaseSharpness;
        public required float BaseFreqHz;
        public required float FreqGlideHz;
        public required float PulseWidthUs;
        public required LH_WaveShape WaveShape;
        public required bool ActiveBraking;
        public required bool AllowEms;
        public required LH_ZoneHint? ExplicitZoneHint;
        public required TcsVector3? LayerPositionOverride;
        public required float? LayerSpreadOverride;
        public required IReadOnlyList<SimpleMotorFrame>? ExplicitMotorFrames;
        public required IReadOnlyList<ActuatorDefinition> MotorTopology;
        public required bool HasStringFormulaParams;
    }

    private readonly Dictionary<uint, LhfxAsset> _userOverrides = new();
    private readonly Dictionary<uint, LhfxAsset> _gamePackAssets = new();
    private readonly Dictionary<uint, LhfxAsset> _globalPackAssets = new();
    private readonly Dictionary<string, uint> _nameToHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    public string BaseDirectory { get; }
    public string? FallbackBaseDirectory { get; }
    public string ActiveGameId { get; private set; } = "*";

    public LhfxAssetRegistry(string? baseDirectory = null, string? fallbackBaseDirectory = null)
    {
        BaseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? DefaultAndroidBaseDirectory
            : baseDirectory;
        FallbackBaseDirectory = string.IsNullOrWhiteSpace(fallbackBaseDirectory) ||
                                string.Equals(fallbackBaseDirectory, BaseDirectory, StringComparison.OrdinalIgnoreCase)
            ? null
            : fallbackBaseDirectory;
    }

    /// <summary>
    /// Sanityzuje identyfikator gry pod kątem ścieżek plikowych (odrzuca <c>..</c>, separatory katalogów i ścieżki absolutne).
    /// </summary>
    public static string SanitizeGameId(string? rawGameId)
    {
        if (string.IsNullOrWhiteSpace(rawGameId)) return "*";
        string trimmed = rawGameId.Trim();
        if (trimmed == "*") return "*";
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            Path.IsPathRooted(trimmed))
        {
            return "*";
        }

        Span<char> buf = stackalloc char[Math.Min(trimmed.Length, 128)];
        int n = 0;
        for (int i = 0; i < trimmed.Length && n < buf.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsLetterOrDigit(c) || c is '_' or '-' or '.')
            {
                buf[n++] = c;
            }
        }
        string cleaned = n > 0 ? new string(buf[..n]) : "*";
        return cleaned is "." or ".." ? "*" : cleaned;
    }

    /// <summary>
    /// Deterministyczny hash FNV-1a (32-bit, case-insensitive) nazwy zasobu LHFX.
    /// </summary>
    public static uint ComputeFnv1aHash(string effectName)
    {
        ArgumentNullException.ThrowIfNull(effectName);
        uint hash = 2166136261u;
        foreach (char c in effectName.ToLowerInvariant())
        {
            hash ^= (byte)c;
            hash *= 16777619u;
        }
        return hash;
    }

    /// <summary>
    /// Wczytuje hierarchię paczek z dysku: overrides/, packs/{gameId}/ oraz packs/_global/.
    /// </summary>
    public void LoadFromDisk(string? gameId = null)
    {
        lock (_sync)
        {
            ActiveGameId = SanitizeGameId(gameId);
            _userOverrides.Clear();
            _gamePackAssets.Clear();
            _globalPackAssets.Clear();

            // Najpierw fallback (wewnętrzny FilesDir), potem główny katalog (np. /sdcard/LibreHaptics), aby użytkownik miał pierwszeństwo
            if (!string.IsNullOrWhiteSpace(FallbackBaseDirectory))
            {
                LoadFromBaseDirectoryLocked(FallbackBaseDirectory);
            }
            LoadFromBaseDirectoryLocked(BaseDirectory);
        }
    }

    private void LoadFromBaseDirectoryLocked(string rootDir)
    {
        LoadLooseAndPacksInto(Path.Combine(rootDir, "overrides"), _userOverrides);
        LoadLooseAndPacksInto(Path.Combine(rootDir, "packs", "_global"), _globalPackAssets);

        string packsRoot = Path.Combine(rootDir, "packs");
        try
        {
            if (Directory.Exists(packsRoot))
            {
                foreach (var packFile in Directory.GetFiles(packsRoot, "*.lhfxpack", SearchOption.TopDirectoryOnly))
                {
                    LoadLhfxPackInto(packFile, _globalPackAssets);
                }
            }
        }
        catch
        {
            // Brak uprawnień Scoped Storage lub błąd I/O nie może zawiesić usługi
        }

        if (!string.Equals(ActiveGameId, "*", StringComparison.Ordinal))
        {
            string gameDir = Path.Combine(rootDir, "packs", ActiveGameId);
            LoadLooseAndPacksInto(gameDir, _gamePackAssets);
        }
    }

    /// <summary>
    /// Wczytuje konkretną paczkę .lhfxpack do wybranej warstwy (domyślnie GamePack).
    /// </summary>
    public int LoadPackFile(string packPath, bool asGlobal = false)
    {
        lock (_sync)
        {
            var target = asGlobal ? _globalPackAssets : _gamePackAssets;
            return LoadLhfxPackInto(packPath, target);
        }
    }

    public void RegisterUserOverride(LhfxAsset asset) => RegisterAsset(asset, _userOverrides);
    public void RegisterGameAsset(LhfxAsset asset) => RegisterAsset(asset, _gamePackAssets);
    public void RegisterGlobalAsset(LhfxAsset asset) => RegisterAsset(asset, _globalPackAssets);

    private void RegisterAsset(LhfxAsset asset, Dictionary<uint, LhfxAsset> target)
    {
        ArgumentNullException.ThrowIfNull(asset);
        // Prekompilacja warstw raz przy rejestracji zasobu
        _ = GetOrCompileAsset(asset);

        string id = !string.IsNullOrWhiteSpace(asset.Metadata.Id) ? asset.Metadata.Id : asset.Metadata.Name;
        uint hash = ComputeFnv1aHash(id);

        lock (_sync)
        {
            target[hash] = asset;
            _nameToHash[id] = hash;
            if (!string.IsNullOrWhiteSpace(asset.Metadata.Name))
            {
                uint nameHash = ComputeFnv1aHash(asset.Metadata.Name);
                target[nameHash] = asset;
                _nameToHash[asset.Metadata.Name] = nameHash;
            }
        }
    }

    private void LoadLooseAndPacksInto(string directory, Dictionary<uint, LhfxAsset> target)
    {
        try
        {
            if (!Directory.Exists(directory)) return;

            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            };

            foreach (var file in Directory.EnumerateFiles(directory, "*.lhfx", opts))
            {
                try
                {
                    var asset = LhfxSerializer.DeserializeFromFile(file);
                    RegisterAsset(asset, target);
                }
                catch
                {
                    // Uszkodzony pojedynczy plik nie może zablokować ładowania paczki
                }
            }

            foreach (var pack in Directory.EnumerateFiles(directory, "*.lhfxpack", opts))
            {
                LoadLhfxPackInto(pack, target);
            }
        }
        catch
        {
            // Brak uprawnień (Android Scoped Storage) lub błąd I/O nie może zawiesić usługi
        }
    }

    private int LoadLhfxPackInto(string packPath, Dictionary<uint, LhfxAsset> target)
    {
        if (!File.Exists(packPath)) return 0;

        int loaded = 0;
        try
        {
            using var archive = ZipFile.OpenRead(packPath);
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.EndsWith(".lhfx", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    using var stream = entry.Open();
                    using var reader = new StreamReader(stream);
                    string json = reader.ReadToEnd();
                    var asset = LhfxSerializer.Deserialize(json);
                    RegisterAsset(asset, target);
                    loaded++;
                }
                catch
                {
                    // Uszkodzony pojedynczy wpis wewnątrz .lhfxpack nie przerywa ładowania pozostałych efektów
                }
            }
        }
        catch
        {
            // Błędne archiwum nie wywala usługi w tle
        }

        return loaded;
    }

    /// <summary>
    /// Rozwiązuje nazwę efektu zgodnie z hierarchią:
    /// User Override ➔ Game Pack ➔ Global Pack ➔ Analizator Semantyczny.
    /// </summary>
    public LhfxAsset ResolveByName(string effectName, out string resolutionTier)
    {
        uint hash = ComputeFnv1aHash(effectName);
        lock (_sync)
        {
            if (_userOverrides.TryGetValue(hash, out var ov))
            {
                resolutionTier = "user_override";
                return ov;
            }
            if (_gamePackAssets.TryGetValue(hash, out var gp))
            {
                resolutionTier = "game_pack";
                return gp;
            }
            if (_globalPackAssets.TryGetValue(hash, out var gl))
            {
                resolutionTier = "global_pack";
                return gl;
            }
        }

        resolutionTier = "semantic_analyzer";
        return SemanticAnalyzer.SynthesizeFromName(effectName);
    }

    public LhfxAsset? TryResolveByHash(uint waveformHash)
    {
        lock (_sync)
        {
            if (_userOverrides.TryGetValue(waveformHash, out var ov)) return ov;
            if (_gamePackAssets.TryGetValue(waveformHash, out var gp)) return gp;
            if (_globalPackAssets.TryGetValue(waveformHash, out var gl)) return gl;
            return null;
        }
    }

    /// <summary>
    /// Konwertuje zasób LHFX na listę pakietów <see cref="LH_EventPacket"/> gotowych dla miksera Loom Lite.
    /// </summary>
    public List<LH_EventPacket> EvaluateToPackets(
        string effectName,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TcsVector3? overridePosition = null,
        TelemetryContext? telemetry = null)
    {
        var asset = ResolveByName(effectName, out _);
        return EvaluateAssetToPackets(asset, intensityScale, durationScale, overridePosition, telemetry);
    }

    /// <summary>
    /// Konwertuje zasób LHFX na listę zaplanowanych zdarzeń <c>(Packet, StartDelayMs)</c>,
    /// obsługując pełny standard LHFX v1.1: <c>spread_radius [0.01..2.50]</c>, flagi modalności
    /// (<c>PreferEms</c>/<c>SuppressEms</c>), <c>TelemetryBindings</c> (<see cref="FastFormulaCompiler"/>)
    /// oraz wieloklatkowy Tryb Prosty 2D (<see cref="SimpleMotorFrameCodec"/>).
    /// </summary>
    public List<(LH_EventPacket Packet, double StartDelayMs)> EvaluateToScheduledEvents(
        string effectName,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TcsVector3? overridePosition = null,
        TelemetryContext? telemetry = null)
    {
        var asset = ResolveByName(effectName, out _);
        return EvaluateAssetToScheduledEvents(asset, intensityScale, durationScale, overridePosition, telemetry);
    }

    public static List<LH_EventPacket> EvaluateAssetToPackets(
        LhfxAsset asset,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TcsVector3? overridePosition = null,
        TelemetryContext? telemetry = null)
    {
        var scheduled = EvaluateAssetToScheduledEvents(asset, intensityScale, durationScale, overridePosition, telemetry);
        var packets = new List<LH_EventPacket>(scheduled.Count);
        foreach (var (pkt, _) in scheduled)
        {
            packets.Add(pkt);
        }
        return packets;
    }

    /// <summary>
    /// Ewaluuje pojedynczy zasób <see cref="LhfxAsset"/> (v1.1) na listę pakietów z harmonogramem opóźnień startu.
    /// </summary>
    public static List<(LH_EventPacket Packet, double StartDelayMs)> EvaluateAssetToScheduledEvents(
        LhfxAsset asset,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TcsVector3? overridePosition = null,
        TelemetryContext? telemetry = null)
    {
        var frames = EvaluateAssetToScheduledFrames(asset, intensityScale, durationScale, overridePosition, telemetry);
        var results = new List<(LH_EventPacket Packet, double StartDelayMs)>(frames.Count);
        foreach (var (pkt, _, delay) in frames)
        {
            results.Add((pkt, delay));
        }
        return results;
    }

    /// <summary>
    /// Rozwiązuje nazwę efektu i zwraca pełne klatki harmonogramu z opcjonalnym EMS i pełną obwiednią ADSR.
    /// </summary>
    public List<LhfxScheduledFrame> EvaluateToScheduledAdsrFrames(
        string effectName,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TcsVector3? overridePosition = null,
        TelemetryContext? telemetry = null)
    {
        var asset = ResolveByName(effectName, out _);
        return EvaluateAssetToScheduledAdsrFrames(asset, intensityScale, durationScale, overridePosition, telemetry);
    }

    /// <summary>
    /// Ewaluuje pojedynczy zasób <see cref="LhfxAsset"/> (v1.1) na pełne klatki harmonogramu
    /// <c>(Packet, EmsOverride, StartDelayMs)</c> dla silnika <see cref="LoomLiteEngine"/>.
    /// Zwraca pustą listę, jeśli wszystkie warstwy są wyłączone lub wyciszone (celowe wyciszenie efektu).
    /// </summary>
    public static List<(LH_EventPacket Packet, EmsFrameParameters? EmsOverride, double StartDelayMs)> EvaluateAssetToScheduledFrames(
        LhfxAsset asset,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TcsVector3? overridePosition = null,
        TelemetryContext? telemetry = null)
    {
        var adsrFrames = EvaluateAssetToScheduledAdsrFrames(asset, intensityScale, durationScale, overridePosition, telemetry);
        var results = new List<(LH_EventPacket Packet, EmsFrameParameters? EmsOverride, double StartDelayMs)>(adsrFrames.Count);
        for (int i = 0; i < adsrFrames.Count; i++)
        {
            var f = adsrFrames[i];
            results.Add((f.Packet, f.EmsOverride, f.StartDelayMs));
        }
        return results;
    }

    /// <summary>
    /// Prekompilowany ewaluator zasobu <see cref="LhfxAsset"/> zwracający pełne klatki <see cref="LhfxScheduledFrame"/>
    /// (z <c>Spatial.Keyframes</c>, opcjonalną pozycją per warstwa, flagami EMS oraz pełnym ADSR).
    /// </summary>
    public static List<LhfxScheduledFrame> EvaluateAssetToScheduledAdsrFrames(
        LhfxAsset asset,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TcsVector3? overridePosition = null,
        TelemetryContext? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var compiled = GetOrCompileAsset(asset);
        var results = new List<LhfxScheduledFrame>(Math.Max(1, compiled.Layers.Length));

        var defaultPos = overridePosition ?? compiled.DefaultPosition;
        var bus = compiled.Bus;
        float baseSpread = compiled.SpreadRadius;
        float safeDurationScale = Math.Max(0.05f, durationScale);

        // Zero-alloc fast-path: jeśli zasób nie ma telemetry_bindings ani formuł stringowych w warstwach,
        // nie alokujemy TelemetryContext / Dictionary / HashSet!
        TelemetryContext? evalCtx = null;
        Dictionary<string, float>? evaluatedBindings = null;
        HashSet<string>? failedBindings = null;

        bool needsTelemetryEval = compiled.HasTelemetryBindings;
        if (!needsTelemetryEval)
        {
            for (int i = 0; i < compiled.Layers.Length; i++)
            {
                if (compiled.Layers[i].HasStringFormulaParams)
                {
                    needsTelemetryEval = true;
                    break;
                }
            }
        }

        if (needsTelemetryEval)
        {
            (evalCtx, evaluatedBindings, failedBindings) = EvaluateTelemetryBindings(asset, telemetry);
        }

        for (int l = 0; l < compiled.Layers.Length; l++)
        {
            var cLayer = compiled.Layers[l];
            var layer = cLayer.Source;
            if (!layer.Enabled || layer.IsMuted) continue;

            float baseIntensity = cLayer.HasStringFormulaParams && evalCtx != null && failedBindings != null
                ? ReadFloatParam(layer.Parameters, "intensity", cLayer.BaseIntensity, evalCtx, failedBindings)
                : cLayer.BaseIntensity;
            float effectiveIntensity = evaluatedBindings != null
                ? ResolveBoundParameter(cLayer.Id, "intensity", "energy", baseIntensity, evaluatedBindings)
                : baseIntensity;

            float baseSharpness = cLayer.HasStringFormulaParams && evalCtx != null && failedBindings != null
                ? ReadFloatParam(layer.Parameters, "sharpness", cLayer.BaseSharpness, evalCtx, failedBindings)
                : cLayer.BaseSharpness;
            float sharpness = evaluatedBindings != null
                ? ResolveBoundParameter(cLayer.Id, "sharpness", null, baseSharpness, evaluatedBindings)
                : baseSharpness;

            float baseFreqFallback = cLayer.HasStringFormulaParams && evalCtx != null && failedBindings != null
                ? (HasParameter(layer.Parameters, "base_freq_hz")
                    ? ReadFloatParam(layer.Parameters, "base_freq_hz", cLayer.BaseFreqHz, evalCtx, failedBindings)
                    : ReadFloatParam(layer.Parameters, "frequency_hz", cLayer.BaseFreqHz, evalCtx, failedBindings))
                : cLayer.BaseFreqHz;
            float baseFreq = evaluatedBindings != null
                ? ResolveBoundParameter(cLayer.Id, "base_freq_hz", "frequency_hz", baseFreqFallback, evaluatedBindings)
                : baseFreqFallback;

            float freqGlide = cLayer.HasStringFormulaParams && evalCtx != null && failedBindings != null
                ? ReadFloatParam(layer.Parameters, "freq_glide_hz", cLayer.FreqGlideHz, evalCtx, failedBindings)
                : cLayer.FreqGlideHz;

            double layerOffsetMs = Math.Max(0.0, cLayer.TimeOffsetMs);

            // 1. Wieloklatkowy Tryb Prosty 2D (SimpleMotorFrameCodec / motor_frames)
            if (cLayer.ExplicitMotorFrames is { Count: > 0 } frames)
            {
                float telemetryScale = baseIntensity > 0.01f
                    ? Math.Clamp(effectiveIntensity / baseIntensity, 0.0f, 3.0f)
                    : 1.0f;

                var frameEvents = new List<(LH_EventPacket Packet, double StartDelayMs)>(frames.Count);
                int addedFromFrames = EmitSimpleMotorFrameEvents(
                    layer,
                    cLayer.MotorTopology,
                    frames,
                    bus,
                    sharpness,
                    baseFreq,
                    intensityScale * telemetryScale,
                    safeDurationScale,
                    layerOffsetMs,
                    cLayer.ActiveBraking,
                    cLayer.AllowEms,
                    overridePosition,
                    frameEvents);

                if (addedFromFrames > 0)
                {
                    for (int fi = 0; fi < frameEvents.Count; fi++)
                    {
                        var (fp, fd) = frameEvents[fi];
                        fp.effect_hash = 0;
                        results.Add(new LhfxScheduledFrame(fp, null, fd, null));
                    }
                    continue;
                }
            }

            float layerSpread = cLayer.LayerSpreadOverride ?? baseSpread;
            float scaledAttackMs = Math.Max(0f, cLayer.AttackMs * safeDurationScale);
            float scaledDecayMs = Math.Max(1f, cLayer.DecayMs * safeDurationScale);
            float scaledReleaseMs = Math.Max(0f, cLayer.ReleaseMs * safeDurationScale);
            float totalDecayForPacket = Math.Max(5f, scaledAttackMs + scaledDecayMs + scaledReleaseMs);

            EmsFrameParameters? emsOverride = null;
            if (cLayer.IsEmsModality)
            {
                float pulseWidthUs = cLayer.HasStringFormulaParams && evalCtx != null && failedBindings != null
                    ? Math.Clamp(ReadFloatParam(layer.Parameters, "pulse_width_us", cLayer.PulseWidthUs, evalCtx, failedBindings), 20f, 500f)
                    : cLayer.PulseWidthUs;
                float emsFreqHz = Math.Clamp(baseFreq, 1f, 150f);
                float maxCurrentMa = Math.Clamp(effectiveIntensity * intensityScale * 40f, 1f, 80f);
                emsOverride = new EmsFrameParameters(maxCurrentMa, emsFreqHz, pulseWidthUs, Enabled: true);
            }

            // 2. Trajektoria Spatial.Keyframes (tcs_path / tcs_trajectory)
            if (!overridePosition.HasValue &&
                !cLayer.LayerPositionOverride.HasValue &&
                compiled.SortedKeyframes is { Length: > 1 } keyframes)
            {
                for (int k = 0; k < keyframes.Length; k++)
                {
                    var kf = keyframes[k];
                    var kfPos = new TcsVector3(kf.Position.X, kf.Position.Y, kf.Position.Z);
                    float kfSpread = Math.Clamp(kf.SpreadRadius ?? layerSpread, 0.01f, 2.50f);
                    float kfEnergy = effectiveIntensity * (kf.EnergyMultiplier ?? 1.0f) * intensityScale;
                    double kfStartDelayMs = Math.Max(0.0, (layerOffsetMs + Math.Max(0.0f, kf.TimeMs)) * safeDurationScale);

                    float stepDecayMs;
                    if (k + 1 < keyframes.Length)
                    {
                        float deltaMs = Math.Max(15f, (keyframes[k + 1].TimeMs - kf.TimeMs) * safeDurationScale);
                        stepDecayMs = Math.Clamp(deltaMs * 1.35f, 20f, 250f);
                    }
                    else
                    {
                        stepDecayMs = Math.Clamp(totalDecayForPacket * 0.45f, 25f, 250f);
                    }

                    var kfZone = ResolveCompiledZoneHint(cLayer.ExplicitZoneHint, kfPos, hasPositionOverride: false);
                    var kfFlags = BuildModalityFlags(cLayer.Modality, kfZone, cLayer.ActiveBraking, cLayer.AllowEms);

                    var kfPacket = LH_EventPacket.CreateKinetic(
                        kfPos.ToSystemVector3(),
                        kfEnergy,
                        sharpness,
                        baseFreq,
                        stepDecayMs,
                        kfSpread,
                        bus,
                        kfZone,
                        kfFlags);
                    kfPacket.freq_glide_hz = Math.Clamp(freqGlide, -300f, 300f);
                    kfPacket.wave_shape = cLayer.WaveShape;
                    kfPacket.effect_hash = 0;

                    results.Add(new LhfxScheduledFrame(kfPacket, emsOverride, kfStartDelayMs, null));
                }
                continue;
            }

            // 3. Standardowa warstwa punktowa / z opcjonalną pozycją per warstwa i pełnym ADSR
            var layerPos = overridePosition ?? cLayer.LayerPositionOverride ?? defaultPos;
            var zone = ResolveCompiledZoneHint(cLayer.ExplicitZoneHint, layerPos, overridePosition.HasValue);
            var flags = BuildModalityFlags(cLayer.Modality, zone, cLayer.ActiveBraking, cLayer.AllowEms);
            double startDelayMs = Math.Max(0.0, layerOffsetMs * safeDurationScale);

            var packet = LH_EventPacket.CreateKinetic(
                layerPos.ToSystemVector3(),
                effectiveIntensity * intensityScale,
                sharpness,
                baseFreq,
                totalDecayForPacket,
                layerSpread,
                bus,
                zone,
                flags);
            packet.freq_glide_hz = Math.Clamp(freqGlide, -300f, 300f);
            packet.wave_shape = cLayer.WaveShape;
            packet.effect_hash = 0;

            var envOverride = new VoiceEnvelopeOverride(
                scaledAttackMs,
                scaledDecayMs,
                cLayer.SustainLevel,
                scaledReleaseMs,
                cLayer.CurveType,
                cLayer.AttackCurveType);

            results.Add(new LhfxScheduledFrame(packet, emsOverride, startDelayMs, envOverride));
        }

        return results;
    }

    private static CompiledLhfxAsset GetOrCompileAsset(LhfxAsset asset)
    {
        if (CompiledAssetCache.TryGetValue(asset, out var cached) &&
            cached.Layers.Length == asset.Layers.Count &&
            (cached.SortedKeyframes?.Length ?? 0) == (asset.Spatial.Keyframes?.Count ?? 0) &&
            cached.HasTelemetryBindings == (asset.TelemetryBindings is { Count: > 0 }))
        {
            return cached;
        }

        var compiled = CompileAsset(asset);
        CompiledAssetCache.AddOrUpdate(asset, compiled);
        return compiled;
    }

    private static CompiledLhfxAsset CompileAsset(LhfxAsset asset)
    {
        var defaultPos = asset.Spatial.DefaultPosition != null
            ? new TcsVector3(asset.Spatial.DefaultPosition.X, asset.Spatial.DefaultPosition.Y, asset.Spatial.DefaultPosition.Z)
            : TcsVector3.ChestFront;

        LhfxKeyframe[]? sortedKeyframes = null;
        if (asset.Spatial.Keyframes is { Count: > 1 } rawKfs)
        {
            sortedKeyframes = rawKfs.OrderBy(k => k.TimeMs).ToArray();
        }

        var layers = new CompiledLhfxLayer[asset.Layers.Count];
        for (int i = 0; i < asset.Layers.Count; i++)
        {
            var layer = asset.Layers[i];
            var p = layer.Parameters;
            bool hasFormulaStrings = ContainsStringFormulaParam(p);

            float baseIntensity = ReadStaticFloatParam(p, "intensity", 0.75f);
            float baseSharpness = ReadStaticFloatParam(p, "sharpness", 0.6f);
            float baseFreq = HasParameter(p, "base_freq_hz")
                ? ReadStaticFloatParam(p, "base_freq_hz", 120f)
                : ReadStaticFloatParam(p, "frequency_hz", 120f);
            float freqGlide = ReadStaticFloatParam(p, "freq_glide_hz", 0f);
            float pulseWidthUs = Math.Clamp(ReadStaticFloatParam(p, "pulse_width_us", 180f), 20f, 500f);

            LH_ZoneHint? explicitZone = null;
            if (!string.IsNullOrWhiteSpace(layer.ZoneHint) &&
                !string.Equals(layer.ZoneHint, "Auto", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<LH_ZoneHint>(layer.ZoneHint, ignoreCase: true, out var parsedZone))
            {
                explicitZone = parsedZone;
            }

            TcsVector3? layerPosOverride = null;
            if (HasParameter(p, "pos_x") || HasParameter(p, "pos_y") || HasParameter(p, "pos_z"))
            {
                float lx = ReadStaticFloatParam(p, "pos_x", defaultPos.X);
                float ly = ReadStaticFloatParam(p, "pos_y", defaultPos.Y);
                float lz = ReadStaticFloatParam(p, "pos_z", defaultPos.Z);
                layerPosOverride = new TcsVector3(lx, ly, lz);
            }

            float? layerSpreadOverride = HasParameter(p, "spread_radius")
                ? Math.Clamp(ReadStaticFloatParam(p, "spread_radius", asset.Spatial.SpreadRadius), 0.01f, 2.50f)
                : null;

            IReadOnlyList<SimpleMotorFrame>? motorFrames = null;
            if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var parsedFrames) && parsedFrames.Count > 0)
            {
                motorFrames = parsedFrames;
            }

            string modality = layer.Modality ?? "vibro";
            layers[i] = new CompiledLhfxLayer
            {
                Source = layer,
                Id = layer.Id ?? string.Empty,
                Modality = modality,
                IsEmsModality = string.Equals(modality, "ems", StringComparison.OrdinalIgnoreCase),
                TimeOffsetMs = Math.Max(0f, layer.TimeOffsetMs),
                AttackMs = Math.Max(0f, layer.Envelope.AttackMs),
                DecayMs = Math.Max(1f, layer.Envelope.DecayMs),
                SustainLevel = Math.Clamp(layer.Envelope.SustainLevel, 0f, 1f),
                ReleaseMs = Math.Max(0f, layer.Envelope.ReleaseMs),
                CurveType = EnvelopeCalculator.ParseCurveType(layer.Envelope.CurveType),
                AttackCurveType = string.IsNullOrWhiteSpace(layer.Envelope.AttackCurveType)
                    ? EnvelopeCalculator.ParseCurveType(layer.Envelope.CurveType)
                    : EnvelopeCalculator.ParseCurveType(layer.Envelope.AttackCurveType),
                BaseIntensity = baseIntensity,
                BaseSharpness = baseSharpness,
                BaseFreqHz = baseFreq,
                FreqGlideHz = freqGlide,
                PulseWidthUs = pulseWidthUs,
                WaveShape = ParseWaveShapeParam(p),
                ActiveBraking = ReadBoolParam(p, "active_braking", fallback: true),
                AllowEms = ReadBoolParam(p, "allow_ems", fallback: false),
                ExplicitZoneHint = explicitZone,
                LayerPositionOverride = layerPosOverride,
                LayerSpreadOverride = layerSpreadOverride,
                ExplicitMotorFrames = motorFrames,
                MotorTopology = ResolveMotorTopologyForLayer(layer),
                HasStringFormulaParams = hasFormulaStrings
            };
        }

        return new CompiledLhfxAsset
        {
            Bus = SemanticAnalyzer.ParseBusId(asset.Metadata.TargetBus),
            DefaultPosition = defaultPos,
            SpreadRadius = Math.Clamp(asset.Spatial.SpreadRadius, 0.01f, 2.50f),
            HasTelemetryBindings = asset.TelemetryBindings is { Count: > 0 },
            SortedKeyframes = sortedKeyframes,
            Layers = layers
        };
    }

    private static bool ContainsStringFormulaParam(Dictionary<string, object>? parameters)
    {
        if (parameters == null || parameters.Count == 0) return false;
        ReadOnlySpan<string> numericKeys = ["intensity", "sharpness", "base_freq_hz", "frequency_hz", "freq_glide_hz", "pulse_width_us"];
        for (int i = 0; i < numericKeys.Length; i++)
        {
            if (!parameters.TryGetValue(numericKeys[i], out var val) || val == null) continue;
            string? str = val as string;
            if (str == null && val is JsonElement je && je.ValueKind == JsonValueKind.String)
                str = je.GetString();

            if (!string.IsNullOrWhiteSpace(str) &&
                !float.TryParse(str.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                return true;
            }
        }
        return false;
    }

    private static float ReadStaticFloatParam(Dictionary<string, object>? parameters, string key, float fallback)
    {
        if (parameters == null || !parameters.TryGetValue(key, out var val) || val == null)
            return fallback;

        if (val is float f) return float.IsFinite(f) ? f : fallback;
        if (val is double d) return double.IsFinite(d) ? (float)d : fallback;
        if (val is int iv) return iv;
        if (val is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Number && je.TryGetSingle(out float jf))
                return float.IsFinite(jf) ? jf : fallback;
            if (je.ValueKind == JsonValueKind.String &&
                float.TryParse(je.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedJe))
                return float.IsFinite(parsedJe) ? parsedJe : fallback;
            return fallback;
        }
        if (val is string s && float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedS))
            return float.IsFinite(parsedS) ? parsedS : fallback;

        try
        {
            float num = Convert.ToSingle(val, CultureInfo.InvariantCulture);
            return float.IsFinite(num) ? num : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static LH_ZoneHint ResolveCompiledZoneHint(LH_ZoneHint? explicitZone, TcsVector3 pos, bool hasPositionOverride)
    {
        if (!hasPositionOverride && explicitZone.HasValue)
            return explicitZone.Value;
        return pos.DetermineZoneHint();
    }

    private static LH_WaveShape ParseWaveShapeParam(Dictionary<string, object> parameters)
    {
        if (!parameters.TryGetValue("wave_shape", out var val) || val == null)
            return LH_WaveShape.Sine;

        string? raw = val is JsonElement je && je.ValueKind == JsonValueKind.String
            ? je.GetString()
            : val.ToString();

        return raw?.Trim().ToLowerInvariant() switch
        {
            "triangle" => LH_WaveShape.Triangle,
            "square" => LH_WaveShape.Square,
            "noise" => LH_WaveShape.Noise,
            "impulse" => LH_WaveShape.Impulse,
            _ => LH_WaveShape.Sine
        };
    }

    private static int EmitSimpleMotorFrameEvents(
        LhfxLayer layer,
        IReadOnlyList<ActuatorDefinition> topology,
        IReadOnlyList<SimpleMotorFrame> frames,
        LH_BusID bus,
        float sharpness,
        float baseFreq,
        float combinedIntensityScale,
        float durationScale,
        double layerOffsetMs,
        bool activeBraking,
        bool allowEms,
        TcsVector3? overridePosition,
        List<(LH_EventPacket Packet, double StartDelayMs)> output)
    {
        int emitted = 0;

        foreach (var frame in frames)
        {
            if (frame.MotorIntensities == null || frame.MotorIntensities.Count == 0)
                continue;

            // Grupujemy silniki w klastry (Strefa, Przód/Tył, EMS), aby przód i tył nie znosiły się do Z=0
            var clusters = new Dictionary<(LH_ZoneHint Zone, bool IsFront, bool IsEms), List<(ActuatorDefinition Actuator, float Intensity)>>();

            foreach (var kv in frame.MotorIntensities)
            {
                if (!int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawIdx))
                    continue;

                float motorIntensity = Math.Clamp(kv.Value, 0.0f, 1.5f);
                if (motorIntensity <= 0.005f)
                    continue;

                var act = ResolveActuatorByIndex(topology, rawIdx);
                if (act == null)
                    continue;

                var clusterKey = (act.Zone, act.IsFront, act.IsEms);
                if (!clusters.TryGetValue(clusterKey, out var list))
                {
                    list = new List<(ActuatorDefinition, float)>();
                    clusters[clusterKey] = list;
                }
                list.Add((act, motorIntensity));
            }

            if (clusters.Count == 0)
                continue;

            float decayMs = Math.Max(5f, frame.DurationMs * durationScale);
            double startDelayMs = Math.Max(0.0, (layerOffsetMs + Math.Max(0.0f, frame.StartMs)) * durationScale);

            foreach (var (clusterKey, entries) in clusters)
            {
                double sumX = 0.0;
                double sumY = 0.0;
                double sumZ = 0.0;
                double sumW = 0.0;
                float peakIntensity = 0.0f;

                foreach (var (act, w) in entries)
                {
                    sumX += act.PositionTcs.X * w;
                    sumY += act.PositionTcs.Y * w;
                    sumZ += act.PositionTcs.Z * w;
                    sumW += w;
                    if (w > peakIntensity) peakIntensity = w;
                }

                if (sumW <= 1e-6) continue;

                var centroid = overridePosition.HasValue
                    ? overridePosition.Value.ToSystemVector3()
                    : new Vector3((float)(sumX / sumW), (float)(sumY / sumW), (float)(sumZ / sumW));

                float maxDist = 0f;
                foreach (var (act, _) in entries)
                {
                    float d = Vector3.Distance(centroid, act.PositionTcs);
                    if (d > maxDist) maxDist = d;
                }

                float clusterSpread = Math.Clamp(maxDist + 0.25f, 0.15f, 2.50f);
                var zone = overridePosition.HasValue
                    ? overridePosition.Value.DetermineZoneHint()
                    : clusterKey.Zone;

                string effectiveModality = clusterKey.IsEms ? "ems" : layer.Modality;
                var flags = BuildModalityFlags(effectiveModality, zone, activeBraking, allowEms);

                var packet = LH_EventPacket.CreateKinetic(
                    centroid,
                    peakIntensity * combinedIntensityScale,
                    sharpness,
                    baseFreq,
                    decayMs,
                    clusterSpread,
                    bus,
                    zone,
                    flags);

                output.Add((packet, startDelayMs));
                emitted++;
            }
        }

        return emitted;
    }

    private static IReadOnlyList<ActuatorDefinition> ResolveMotorTopologyForLayer(LhfxLayer layer)
    {
        if (layer.DeviceFilter != null)
        {
            foreach (var dev in layer.DeviceFilter)
            {
                if (string.IsNullOrWhiteSpace(dev)) continue;
                string d = dev.Trim().ToLowerInvariant();
                if (d.Contains("x16") || d.Contains("diy")) return DefaultX16Topology;
                if (d.Contains("owo")) return DefaultOwoTopology;
                if (d.Contains("truegear")) return DefaultTrueGearTopology;
            }
        }
        return DefaultX40Topology;
    }

    private static ActuatorDefinition? ResolveActuatorByIndex(IReadOnlyList<ActuatorDefinition> topology, int rawIndex)
    {
        if (rawIndex >= 0 && rawIndex < topology.Count)
            return topology[rawIndex];

        // Kanoniczne indeksy pleców TrueGear (100..119) ➔ indeksy topologii 20..39
        if (rawIndex is >= 100 and < 120)
        {
            int mapped = rawIndex - 100 + 20;
            if (mapped < topology.Count)
                return topology[mapped];
        }

        return null;
    }

    private static LH_ZoneHint ResolveLayerZoneHint(LhfxLayer layer, TcsVector3 pos, bool hasPositionOverride)
    {
        if (!hasPositionOverride &&
            !string.IsNullOrWhiteSpace(layer.ZoneHint) &&
            !string.Equals(layer.ZoneHint, "Auto", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<LH_ZoneHint>(layer.ZoneHint, ignoreCase: true, out var parsedZone))
        {
            return parsedZone;
        }
        return pos.DetermineZoneHint();
    }

    private static LH_Flags BuildModalityFlags(string? modality, LH_ZoneHint zone, bool activeBraking, bool allowEms)
    {
        var flags = activeBraking ? LH_Flags.ActiveBraking : LH_Flags.None;
        if (zone == LH_ZoneHint.Head) flags |= LH_Flags.Headshot;

        if (string.Equals(modality, "ems", StringComparison.OrdinalIgnoreCase))
        {
            flags |= LH_Flags.PreferEms;
        }
        else if (string.Equals(modality, "vibro", StringComparison.OrdinalIgnoreCase) && !allowEms)
        {
            flags |= LH_Flags.SuppressEms;
        }

        return flags;
    }

    private static (TelemetryContext Context, Dictionary<string, float> Evaluated, HashSet<string> Failed) EvaluateTelemetryBindings(
        LhfxAsset asset,
        TelemetryContext? telemetry)
    {
        var evalCtx = new TelemetryContext();
        if (telemetry != null)
        {
            evalCtx.CopyFrom(telemetry);
        }

        var evaluated = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (asset.TelemetryBindings == null || asset.TelemetryBindings.Count == 0)
        {
            return (evalCtx, evaluated, failed);
        }

        foreach (var kv in asset.TelemetryBindings)
        {
            if (string.IsNullOrWhiteSpace(kv.Key)) continue;
            string cleanKey = kv.Key.Trim().TrimStart('$');

            if (TryEvaluateFormula(kv.Value, evalCtx, out float val))
            {
                evaluated[cleanKey] = val;
                evalCtx.SetVariable(cleanKey, val);
            }
            else
            {
                failed.Add(cleanKey);
            }
        }

        return (evalCtx, evaluated, failed);
    }

    private static float ResolveBoundParameter(
        string? layerId,
        string primaryParam,
        string? aliasParam,
        float baseValue,
        Dictionary<string, float> evaluatedBindings)
    {
        if (evaluatedBindings.Count == 0) return baseValue;

        if (!string.IsNullOrWhiteSpace(layerId))
        {
            if (evaluatedBindings.TryGetValue($"layers.{layerId}.{primaryParam}", out float layerPrimary))
                return layerPrimary;
            if (aliasParam != null && evaluatedBindings.TryGetValue($"layers.{layerId}.{aliasParam}", out float layerAlias))
                return layerAlias;
        }

        if (evaluatedBindings.TryGetValue(primaryParam, out float globalPrimary))
            return globalPrimary;
        if (aliasParam != null && evaluatedBindings.TryGetValue(aliasParam, out float globalAlias))
            return globalAlias;

        return baseValue;
    }

    private static bool TryEvaluateFormula(string? expression, TelemetryContext context, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(expression)) return false;

        var compiled = CompiledFormulaCache.GetOrAdd(expression, static expr =>
        {
            try
            {
                var formula = FormulaCompiler.Compile(expr);
                return formula.Evaluate;
            }
            catch
            {
                return null;
            }
        });

        if (compiled == null) return false;
        float result = compiled(context);
        if (float.IsNaN(result) || float.IsInfinity(result)) return false;

        value = result;
        return true;
    }

    private static bool HasParameter(Dictionary<string, object>? parameters, string key)
        => parameters != null && parameters.ContainsKey(key);

    private static float ReadFloatParam(
        Dictionary<string, object>? parameters,
        string key,
        float fallback,
        TelemetryContext evalCtx,
        HashSet<string> failedBindings)
    {
        if (parameters == null || !parameters.TryGetValue(key, out var val) || val == null)
            return fallback;

        if (val is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Number && je.TryGetSingle(out float f))
                return f;
            if (je.ValueKind == JsonValueKind.String)
                return ParseOrEvaluateStringParam(je.GetString(), fallback, evalCtx, failedBindings);
            return fallback;
        }

        if (val is string strVal)
        {
            return ParseOrEvaluateStringParam(strVal, fallback, evalCtx, failedBindings);
        }

        try
        {
            float num = Convert.ToSingle(val, CultureInfo.InvariantCulture);
            return float.IsNaN(num) || float.IsInfinity(num) ? fallback : num;
        }
        catch
        {
            return fallback;
        }
    }

    private static float ParseOrEvaluateStringParam(
        string? raw,
        float fallback,
        TelemetryContext evalCtx,
        HashSet<string> failedBindings)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string trimmed = raw.Trim();

        if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedNum))
            return parsedNum;

        // Jeśli formuła odwołuje się do zmiennej z telemetry_bindings, której kompilacja się nie powiodła -> degraduj do fallbacku
        if (failedBindings.Count > 0)
        {
            foreach (var bad in failedBindings)
            {
                if (trimmed.Contains(bad, StringComparison.OrdinalIgnoreCase))
                    return fallback;
            }
        }

        return TryEvaluateFormula(trimmed, evalCtx, out float evaluated) ? evaluated : fallback;
    }

    private static bool ReadBoolParam(Dictionary<string, object>? parameters, string key, bool fallback = false)
    {
        if (parameters == null || !parameters.TryGetValue(key, out var val) || val == null)
            return fallback;

        if (val is bool b) return b;
        if (val is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.True) return true;
            if (je.ValueKind == JsonValueKind.False) return false;
            if (je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out bool parsedJe))
                return parsedJe;
            return fallback;
        }

        return bool.TryParse(val.ToString(), out bool parsed) ? parsed : fallback;
    }
}
