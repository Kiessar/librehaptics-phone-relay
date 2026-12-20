using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Ballistics;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Waveforms;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Pojedynczy wpis diagnostyczny w historii odebranych pakietów haptycznych.
/// </summary>
public sealed record PacketHistoryEntry(
    DateTime TimestampUtc,
    long PacketIndex,
    string SourceKey,
    LH_BusID Bus,
    LH_ZoneHint Zone,
    float PosX,
    float PosY,
    float PosZ,
    float SpreadRadius,
    float Energy,
    float Sharpness,
    float BaseFreqHz,
    float DecayMs,
    double StartDelayMs,
    int MatchedMotors,
    float PeakMotorGain,
    bool TriggeredEms)
{
    public string ToSummaryLine() =>
        string.Create(CultureInfo.InvariantCulture,
            $"[{TimestampUtc:HH:mm:ss.fff}] #{PacketIndex} {SourceKey} | {Bus}/{Zone} pos=({PosX:F2},{PosY:F2},{PosZ:F2}) r={SpreadRadius:F2} E={Energy:F2} sh={Sharpness:F2} dur={DecayMs:F0}ms -> motors:{MatchedMotors} peak:{PeakMotorGain:F2} EMS:{(TriggeredEms ? "YES" : "-")}");
}

/// <summary>
/// Parametry pełnej obwiedni ADSR dla głosów pochodzących z zasobów <c>.lhfx</c>
/// (bez modyfikacji 64-bajtowego kontraktu binarnego <see cref="LH_EventPacket"/>).
/// </summary>
public readonly record struct VoiceEnvelopeOverride(
    float AttackMs,
    float DecayMs,
    float SustainLevel,
    float ReleaseMs,
    EnvelopeCurveType CurveType,
    EnvelopeCurveType AttackCurveType = EnvelopeCurveType.ExponentialDecay);

/// <summary>
/// Główny lekki silnik kompozytora haptycznego Loom Lite (DSP Pipeline:
/// Mixer ➔ H-VBAP ➔ Flesh EQ ➔ Soft-Limiter ➔ SafetyGuard ➔ HAL).
/// </summary>
public sealed class LoomLiteEngine : IDisposable
{
    public const int MaxPolyphonyPerBus = 16;
    public const int DefaultMaxPendingEvents = 512;
    public const int MaxPacketHistoryEntries = 200;
    public const float MinEffectiveGridSpreadRadius = 0.55f;
    public const double MaxTargetDisplayHorizonMs = 500.0;

    private sealed class ActiveVoice
    {
        public LH_EventPacket Packet;
        public string? SourceKey;
        public double DelayRemainingMs;
        public double AgeMs;
        public double TotalDurationMs;
        public float AttackMs;
        public float DecayMs;
        public float SustainLevel;
        public float ReleaseMs;
        public EnvelopeCurveType CurveType;
        public EnvelopeCurveType AttackCurveType;
        public bool IsSustained;
        public uint VoiceSeed;
        public EmsFrameParameters? EmsOverride;

        // Cache H-VBAP per (głos, topologia) — eliminuje przeliczanie statycznej geometrii co tick
        public IReadOnlyList<ActuatorDefinition>? CachedTopology0;
        public bool CachedIsHybrid0;
        public float[]? CachedGains0;
        public int CachedCount0;
        public List<(IReadOnlyList<ActuatorDefinition> Topology, bool IsHybrid, float[] Gains, int Count)>? ExtraCachedTopologies;
    }

    private struct RawHistorySlot
    {
        public DateTime TimestampUtc;
        public long PacketIndex;
        public string SourceKey;
        public LH_EventPacket Packet;
        public EmsFrameParameters? EmsOverride;
        public double StartDelayMs;
        public PacketHistoryEntry? Materialized;
    }

    private sealed class BridgeSubmissionSlot
    {
        public IHardwareBridge? Bridge;
        public IReadOnlyList<ActuatorDefinition>? Topology;
        public float[] Gains = new float[64];
        public int Count;
        public EmsFrameParameters? Ems;
        public VibroFrameHints VibroHints;
        public bool HasActiveEmsCandidate;
    }

    private readonly List<ActiveVoice> _voices = new(32);
    private readonly ConcurrentQueue<(LH_EventPacket Packet, EmsFrameParameters? Ems, double StartDelayMs, string? SourceKey, VoiceEnvelopeOverride? Envelope)> _pendingEvents = new();
    private readonly int _maxPendingEvents;
    private int _pendingEventCount;
    private long _droppedPendingEventCount;
    private readonly List<IHardwareBridge> _bridges = new();
    private readonly ConcurrentDictionary<IHardwareBridge, ActuatorLatencyProfile> _bridgeLatencyProfiles = new();
    private readonly ConcurrentDictionary<IHardwareBridge, float> _bridgeMaxModulationHz = new();
    private readonly Func<ulong> _monotonicClockNsProvider;
    private uint _voiceSeedCounter;
    private volatile IHardwareBridge[] _bridgesSnapshot = Array.Empty<IHardwareBridge>();
    private readonly RawHistorySlot[] _historyRing = new RawHistorySlot[MaxPacketHistoryEntries];
    private int _historyWriteIndex;
    private int _historyCount;
    private readonly object _historyLock = new();
    private readonly object _bridgeLock = new();
    private readonly object _dspLock = new();
    private readonly object _submitLock = new();
    private readonly object _livePreviewLock = new();

    private long _totalEnqueuedCount;
    private long _historyGeneration;
    private float[] _tempFlankHvbapGains = new float[64];
    private float[] _historyPreviewGains = new float[64];
    private float[] _historyPreviewSecondary = new float[64];
    private readonly Stack<float[]> _gainBufferPool = new(64);
    private readonly List<BridgeSubmissionSlot> _submissionSlots = new(4);
    private readonly float[] _liveVestPreviewPeaks = new float[42];
    private volatile bool _enableLiveVestPreview;
    private volatile bool _enableEagerPacketLogging = true;
    private bool _disposed;

    /// <summary>
    /// Włącza/wyłącza natychmiastową materializację wpisów dla zdarzenia <see cref="PacketLogged"/> w ścieżce enqueue.
    /// Gdy <c>false</c> (lub gdy nikt nie subskrybuje <see cref="PacketLogged"/>), historia jest materializowana leniwie dopiero w <see cref="GetRecentPacketHistory"/>.
    /// </summary>
    public bool EnableEagerPacketLogging
    {
        get => _enableEagerPacketLogging;
        set => _enableEagerPacketLogging = value;
    }

    public bool EnableLiveVestPreview
    {
        get => _enableLiveVestPreview;
        set
        {
            _enableLiveVestPreview = value;
            if (!value)
            {
                lock (_livePreviewLock)
                {
                    Array.Clear(_liveVestPreviewPeaks);
                }
            }
        }
    }

    /// <summary>
    /// Monotoniczny licznik generacji historii pakietów (inkrementowany przy każdym nowym pakiecie i przy czyszczeniu).
    /// Pozwala warstwie UI/IPC pominąć ponowną materializację listy logów w stanie spoczynku.
    /// </summary>
    public long PacketHistoryGeneration => Interlocked.Read(ref _historyGeneration);

    public byte[] ConsumeLiveVestPreview42()
    {
        var output = new byte[42];
        TryConsumeLiveVestPreview42(output);
        return output;
    }

    /// <summary>
    /// Bezalokacyjnie odczytuje 42-kanałową migawkę heatmapy kamizelki do podanego bufora.
    /// Zwraca <c>true</c>, gdy co najmniej jeden kanał jest niezerowy (aktywny/wygasający), lub <c>false</c> w całkowitej ciszy.
    /// </summary>
    public bool TryConsumeLiveVestPreview42(Span<byte> destination)
    {
        if (destination.Length < 42)
            throw new ArgumentException("Destination buffer must be at least 42 bytes.", nameof(destination));

        bool hasNonZero = false;
        lock (_livePreviewLock)
        {
            for (int i = 0; i < 42; i++)
            {
                float v = Math.Clamp(_liveVestPreviewPeaks[i], 0f, 1f);
                byte level = (byte)MathF.Round(v * 255f);
                destination[i] = level;
                if (level > 0) hasNonZero = true;
                _liveVestPreviewPeaks[i] = v < 0.02f ? 0f : v * 0.42f;
            }
        }
        return hasNonZero;
    }

    /// <summary>
    /// Lekkie, bezalokacyjne powiadomienie o zakolejkowaniu pakietu (przekazuje klucz źródłowy — np. dla Auto-Pause modułu ATH).
    /// </summary>
    public event Action<string?>? PacketEnqueued;

    public event Action<PacketHistoryEntry>? PacketLogged;

    public AdaptiveLoomClock Clock { get; }
    public LoomMixer Mixer { get; } = new();
    public SafetyGuard Safety { get; }
    public LhfxAssetRegistry Assets { get; }

    public int ActiveVoiceCount
    {
        get
        {
            lock (_dspLock) return _voices.Count;
        }
    }

    public int CulledWaveCount { get; private set; }
    public int HvbapEvaluationCount { get; private set; }
    public long DroppedPendingEventCount => Interlocked.Read(ref _droppedPendingEventCount);

    public LoomLiteEngine(
        AdaptiveLoomClock? clock = null,
        SafetyGuard? safety = null,
        LhfxAssetRegistry? assets = null,
        Func<ulong>? monotonicClockNsProvider = null,
        int maxPendingEvents = DefaultMaxPendingEvents)
    {
        Clock = clock ?? new AdaptiveLoomClock();
        Safety = safety ?? new SafetyGuard();
        Assets = assets ?? new LhfxAssetRegistry();
        _monotonicClockNsProvider = monotonicClockNsProvider ?? DefaultMonotonicClockNs;
        _maxPendingEvents = Math.Clamp(maxPendingEvents, 32, 8192);
    }

    private static ulong DefaultMonotonicClockNs()
    {
        long ts = Math.Max(0L, Stopwatch.GetTimestamp());
        long freq = Math.Max(1L, Stopwatch.Frequency);
        return (ulong)((UInt128)ts * (UInt128)1_000_000_000UL / (UInt128)freq);
    }

    private static float SanitizeMaxTextureModulationHz(float maxHz)
        => float.IsFinite(maxHz) && maxHz > 0f ? Math.Clamp(maxHz, 0f, 1000f) : 0f;

    public void RegisterBridge(IHardwareBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridgeLatencyProfiles[bridge] = bridge.GetLatencyProfile();
        _bridgeMaxModulationHz[bridge] = SanitizeMaxTextureModulationHz(bridge.MaxTextureModulationHz);
        lock (_bridgeLock)
        {
            if (!_bridges.Contains(bridge))
            {
                _bridges.Add(bridge);
                _bridgesSnapshot = _bridges.ToArray();
            }
        }
        Safety.RegisterBridge(bridge);
    }

    public void UnregisterBridge(IHardwareBridge bridge)
    {
        _bridgeLatencyProfiles.TryRemove(bridge, out _);
        _bridgeMaxModulationHz.TryRemove(bridge, out _);
        lock (_bridgeLock)
        {
            if (_bridges.Remove(bridge))
            {
                _bridgesSnapshot = _bridges.ToArray();
            }
        }
        Safety.UnregisterBridge(bridge);
    }

    /// <summary>
    /// Returns the cached <see cref="ActuatorLatencyProfile"/> queried during bridge registration
    /// for runtime capability inspection and telemetry without coupling Loom DSP to hardware specifics.
    /// </summary>
    public bool TryGetBridgeLatencyProfile(IHardwareBridge bridge, out ActuatorLatencyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        return _bridgeLatencyProfiles.TryGetValue(bridge, out profile);
    }

    /// <summary>
    /// Kolejkuje surowy 64-bajtowy pakiet <see cref="LH_EventPacket"/> do przetworzenia przez silnik DSP,
    /// z opcjonalnym opóźnieniem startu (<paramref name="startDelayMs"/>) oraz kluczem źródłowym (<paramref name="sourceKey"/>).
    /// Jeśli pakiet parametryczny niesie niezerowy <see cref="LH_EventPacket.effect_hash"/>, a rejestr <see cref="Assets"/>
    /// zawiera pasujący plik <c>.lhfx</c> (User Override ➔ Game Pack ➔ Global Pack), odtwarza warstwy z pliku <c>.lhfx</c>
    /// zamiast domyślnego pakietu parametrycznego (lub wycisza efekt, jeśli wszystkie warstwy <c>.lhfx</c> są wyłączone).
    /// </summary>
    public void EnqueuePacket(
        in LH_EventPacket packet,
        EmsFrameParameters? emsOverride = null,
        double startDelayMs = 0.0,
        string? sourceKey = null,
        VoiceEnvelopeOverride? envelopeOverride = null)
    {
        _ = EnqueuePacketWithAssetOverride(in packet, emsOverride, startDelayMs, sourceKey, envelopeOverride);
    }

    /// <summary>
    /// Kolejkuje pakiet z rozwiązaniem nadpisania <c>.lhfx</c> po <see cref="LH_EventPacket.effect_hash"/>.
    /// Zwraca <c>true</c>, jeśli efekt został przechwycony przez dopasowany zasób <c>.lhfx</c> (w tym celowo wyciszony),
    /// lub <c>false</c>, gdy zakolejkowano oryginalny pakiet parametryczny.
    /// </summary>
    public bool EnqueuePacketWithAssetOverride(
        in LH_EventPacket packet,
        EmsFrameParameters? emsOverride = null,
        double startDelayMs = 0.0,
        string? sourceKey = null,
        VoiceEnvelopeOverride? envelopeOverride = null)
    {
        if (_disposed) return false;

        // Player Lite executes Parametric and Legacy payloads only; PcmStream (Track B PCM) is safely ignored
        // so raw uint pcm_offset bytes are never misinterpreted as float energy.
        if (packet.payload_type is not (LH_PayloadType.Parametric or LH_PayloadType.Legacy))
        {
            return false;
        }

        // ABI v1.1+: StopByHash stops existing voices for this effect_hash without spawning a new voice or .lhfx asset.
        if ((packet.flags & LH_Flags.StopByHash) != 0)
        {
            if (packet.effect_hash != 0u)
            {
                StopByHash(packet.effect_hash);
            }
            return false;
        }

        double safeStartDelayMs = double.IsFinite(startDelayMs) ? Math.Max(0.0, startDelayMs) : 0.0;
        double targetDelayMs = ComputeTargetDisplayDelayMs(packet.target_display_time_ns);
        double totalDelayMs = safeStartDelayMs + targetDelayMs;

        // Inspect C.2 Trajectory BEFORE .lhfx lookup and SanitizePacket so negative exit_dir components remain intact.
        if ((packet.flags & LH_Flags.Penetration) != 0)
        {
            if (BallisticTrajectorySolver.IsValidBallisticTrajectoryPacket(in packet))
            {
                var trajectory = BallisticTrajectorySolver.SynthesizeTrajectory(in packet);
                var entryPacket = trajectory.Entry.Packet;
                var secondaryPacket = trajectory.Secondary.Packet;
                EnqueueRawPacket(
                    in entryPacket,
                    emsOverride,
                    totalDelayMs + trajectory.Entry.StartDelayMs,
                    sourceKey,
                    envelopeOverride);
                EnqueueRawPacket(
                    in secondaryPacket,
                    emsOverride,
                    totalDelayMs + trajectory.Secondary.StartDelayMs,
                    sourceKey,
                    envelopeOverride);
                return false;
            }

            // Backward compatibility: strip Penetration on legacy C.1 packets and continue standard C.1 playback.
            LH_EventPacket legacyPacket = packet;
            legacyPacket.flags &= ~LH_Flags.Penetration;
            return EnqueueParametricOrLegacyCore(in legacyPacket, emsOverride, totalDelayMs, sourceKey, envelopeOverride);
        }

        return EnqueueParametricOrLegacyCore(in packet, emsOverride, totalDelayMs, sourceKey, envelopeOverride);
    }

    private double ComputeTargetDisplayDelayMs(ulong targetDisplayTimeNs)
    {
        if (targetDisplayTimeNs == 0)
            return 0.0;

        ulong nowNs = _monotonicClockNsProvider();
        if (targetDisplayTimeNs <= nowNs)
            return 0.0;

        double deltaMs = (targetDisplayTimeNs - nowNs) / 1_000_000.0;
        return double.IsFinite(deltaMs) && deltaMs <= MaxTargetDisplayHorizonMs
            ? deltaMs
            : 0.0;
    }

    private bool EnqueueParametricOrLegacyCore(
        in LH_EventPacket packet,
        EmsFrameParameters? emsOverride,
        double clampedDelay,
        string? sourceKey,
        VoiceEnvelopeOverride? envelopeOverride)
    {
        if (packet.payload_type == LH_PayloadType.Parametric && packet.effect_hash != 0u)
        {
            var overrideAsset = Assets.TryResolveByHash(packet.effect_hash);
            if (overrideAsset != null)
            {
                bool inheritIncomingPos = overrideAsset.Spatial.DefaultPosition == null &&
                                          string.Equals(overrideAsset.Spatial.Mode, "tcs_point", StringComparison.OrdinalIgnoreCase);
                LibreHaptics.Common.Coordinates.TcsVector3? inheritedPos = inheritIncomingPos
                    ? new LibreHaptics.Common.Coordinates.TcsVector3(packet.entry_pos_x, packet.entry_pos_y, packet.entry_pos_z)
                    : null;

                var frames = LhfxAssetRegistry.EvaluateAssetToScheduledAdsrFrames(
                    overrideAsset,
                    intensityScale: 1.0f,
                    durationScale: 1.0f,
                    overridePosition: inheritedPos);

                string assetId = !string.IsNullOrWhiteSpace(overrideAsset.Metadata.Id)
                    ? overrideAsset.Metadata.Id
                    : overrideAsset.Metadata.Name;
                string overrideSourceKey = string.IsNullOrWhiteSpace(assetId)
                    ? $"LHFX:0x{packet.effect_hash:x8}"
                    : $"LHFX:{assetId}";

                bool replaceByHash = (packet.flags & LH_Flags.ReplaceByHash) != 0;
                if (replaceByHash)
                {
                    StopByHash(packet.effect_hash);
                }

                for (int i = 0; i < frames.Count; i++)
                {
                    var f = frames[i];
                    var layerPacket = f.Packet;
                    layerPacket.effect_hash = packet.effect_hash;
                    EnqueueRawPacket(
                        in layerPacket,
                        f.EmsOverride ?? emsOverride,
                        clampedDelay + f.StartDelayMs,
                        overrideSourceKey,
                        f.EnvelopeOverride);
                }

                return true;
            }
        }

        EnqueueRawPacket(in packet, emsOverride, clampedDelay, sourceKey, envelopeOverride);
        return false;
    }

    internal void EnqueueRawPacket(
        in LH_EventPacket packet,
        EmsFrameParameters? emsOverride,
        double clampedDelay,
        string? sourceKey,
        VoiceEnvelopeOverride? envelopeOverride = null)
    {
        if (_disposed) return;

        LH_EventPacket sanitized = SanitizePacket(in packet);
        double safeDelay = double.IsFinite(clampedDelay) ? Math.Clamp(clampedDelay, 0.0, 30_000.0) : 0.0;

        string? normalizedKey = string.IsNullOrWhiteSpace(sourceKey) ? null : sourceKey.Trim();
        Safety.NotifyPacketReceived();
        if (safeDelay <= 0.0 && Mixer.GetBusGain(sanitized.bus_id) > 0f)
        {
            Mixer.NotifyPacket(sanitized.bus_id, sanitized.energy);
        }
        Clock.NotifyEvent(sanitized.bus_id, sanitized.energy);
        _pendingEvents.Enqueue((sanitized, emsOverride, safeDelay, normalizedKey, envelopeOverride));
        Interlocked.Increment(ref _pendingEventCount);
        while (Volatile.Read(ref _pendingEventCount) > _maxPendingEvents)
        {
            if (_pendingEvents.TryDequeue(out _))
            {
                DecrementPendingCount();
                Interlocked.Increment(ref _droppedPendingEventCount);
            }
            else
            {
                break;
            }
        }
        RecordPacketHistory(in sanitized, emsOverride, safeDelay, normalizedKey);
    }

    private void DecrementPendingCount()
    {
        while (true)
        {
            int current = Volatile.Read(ref _pendingEventCount);
            if (current <= 0)
                return;
            if (Interlocked.CompareExchange(ref _pendingEventCount, current - 1, current) == current)
                return;
        }
    }

    private static LH_EventPacket SanitizePacket(in LH_EventPacket raw)
    {
        LH_EventPacket p = raw;
        p.entry_pos_x = float.IsFinite(p.entry_pos_x) ? Math.Clamp(p.entry_pos_x, -4.0f, 4.0f) : 0f;
        p.entry_pos_y = float.IsFinite(p.entry_pos_y) ? Math.Clamp(p.entry_pos_y, -4.0f, 4.0f) : 0f;
        p.entry_pos_z = float.IsFinite(p.entry_pos_z) ? Math.Clamp(p.entry_pos_z, -4.0f, 4.0f) : 1.0f;
        p.spread_radius = float.IsFinite(p.spread_radius) ? Math.Clamp(p.spread_radius, 0.01f, 2.50f) : 0.35f;

        if (p.payload_type == LH_PayloadType.Parametric)
        {
            p.energy = float.IsFinite(p.energy) ? Math.Clamp(p.energy, 0f, 10.0f) : 0f;
            p.attack_sharpness = float.IsFinite(p.attack_sharpness) ? Math.Clamp(p.attack_sharpness, 0f, 1.0f) : 0.5f;
            p.base_freq_hz = float.IsFinite(p.base_freq_hz) ? Math.Clamp(p.base_freq_hz, 0f, 1000.0f) : 120f;
            p.freq_glide_hz = float.IsFinite(p.freq_glide_hz) ? Math.Clamp(p.freq_glide_hz, -1000.0f, 1000.0f) : 0f;
            p.decay_ms = float.IsFinite(p.decay_ms) ? Math.Clamp(p.decay_ms, 0f, 10_000.0f) : 60f;
        }
        else if (p.payload_type == LH_PayloadType.Legacy)
        {
            p.energy = float.IsFinite(p.energy) ? Math.Clamp(p.energy, 0f, 10.0f) : 0f;
            p.decay_ms = float.IsFinite(p.decay_ms) ? Math.Clamp(p.decay_ms, 0f, 10_000.0f) : 60f;
        }

        return p;
    }

    /// <summary>
    /// Zwraca ostatnie wpisy historii pakietów (od najnowszego do najstarszego),
    /// leniwie wyliczając i cache'ując metryki H-VBAP (<c>MatchedMotors</c>, <c>PeakMotorGain</c>).
    /// </summary>
    public IReadOnlyList<PacketHistoryEntry> GetRecentPacketHistory(int maxCount = 30)
    {
        lock (_historyLock)
        {
            if (_historyCount == 0 || maxCount <= 0) return Array.Empty<PacketHistoryEntry>();
            int take = Math.Min(maxCount, _historyCount);
            var list = new List<PacketHistoryEntry>(take);

            var (sampleTopology, sampleIsHybrid) = GetHistorySampleTopology();

            for (int offset = 0; offset < take; offset++)
            {
                int slotIdx = (_historyWriteIndex - 1 - offset + MaxPacketHistoryEntries) % MaxPacketHistoryEntries;
                ref var slot = ref _historyRing[slotIdx];
                slot.Materialized ??= MaterializeHistoryEntryLocked(in slot, sampleTopology, sampleIsHybrid);
                list.Add(slot.Materialized);
            }

            return list;
        }
    }

    public void ClearPacketHistory()
    {
        lock (_historyLock)
        {
            Array.Clear(_historyRing);
            _historyWriteIndex = 0;
            _historyCount = 0;
        }
        Interlocked.Increment(ref _historyGeneration);
    }

    private (IReadOnlyList<ActuatorDefinition> Topology, bool IsHybrid) GetHistorySampleTopology()
    {
        var snapshot = _bridgesSnapshot;
        if (snapshot.Length > 0)
        {
            var firstBridge = snapshot[0];
            bool isHybrid = (firstBridge.Modalities & SupportedModalities.Vibration) != 0 &&
                            (firstBridge.Modalities & SupportedModalities.EMS) != 0;
            return (firstBridge.GetActuatorTopology(), isHybrid);
        }

        return (DeviceTopologies.CreateTrueGearVest(), true);
    }

    private PacketHistoryEntry MaterializeHistoryEntryLocked(
        in RawHistorySlot slot,
        IReadOnlyList<ActuatorDefinition> sampleTopology,
        bool sampleIsHybridVibroEms)
    {
        int count = sampleTopology.Count;
        if (_historyPreviewGains.Length < count)
        {
            _historyPreviewGains = new float[count];
            _historyPreviewSecondary = new float[count];
        }

        EvaluateSpatialGains(in slot.Packet, sampleTopology, _historyPreviewGains, _historyPreviewSecondary, sampleIsHybridVibroEms);

        bool topologyHasVibro = false;
        for (int i = 0; i < count; i++)
        {
            if (!sampleTopology[i].IsEms)
            {
                topologyHasVibro = true;
                break;
            }
        }

        int matchedMotors = 0;
        float peakMotor = 0f;
        for (int i = 0; i < count; i++)
        {
            if (topologyHasVibro && sampleTopology[i].IsEms) continue;
            float g = _historyPreviewGains[i] * slot.Packet.energy;
            if (g > 0.03f) matchedMotors++;
            if (g > peakMotor) peakMotor = g;
        }

        bool suppressEms = (slot.Packet.flags & LH_Flags.SuppressEms) != 0;
        bool triggersEms = (slot.EmsOverride is { Enabled: true } && (!sampleIsHybridVibroEms || !suppressEms)) ||
                           ShouldTriggerHybridEms(in slot.Packet);

        return new PacketHistoryEntry(
            TimestampUtc: slot.TimestampUtc,
            PacketIndex: slot.PacketIndex,
            SourceKey: slot.SourceKey,
            Bus: slot.Packet.bus_id,
            Zone: slot.Packet.zone_hint,
            PosX: slot.Packet.entry_pos_x,
            PosY: slot.Packet.entry_pos_y,
            PosZ: slot.Packet.entry_pos_z,
            SpreadRadius: slot.Packet.spread_radius,
            Energy: slot.Packet.energy,
            Sharpness: slot.Packet.attack_sharpness,
            BaseFreqHz: slot.Packet.base_freq_hz,
            DecayMs: slot.Packet.decay_ms,
            StartDelayMs: slot.StartDelayMs,
            MatchedMotors: matchedMotors,
            PeakMotorGain: peakMotor,
            TriggeredEms: triggersEms);
    }

    private void RecordPacketHistory(
        in LH_EventPacket packet,
        EmsFrameParameters? emsOverride,
        double startDelayMs,
        string? sourceKey)
    {
        long idx = Interlocked.Increment(ref _totalEnqueuedCount);
        string resolvedKey = sourceKey ?? "UDP:19800";

        // Lekkie powiadomienie bez alokacji i bez H-VBAP (np. Auto-Pause modułu ATH)
        var enqueuedHandler = PacketEnqueued;
        if (enqueuedHandler != null)
        {
            try
            {
                enqueuedHandler(resolvedKey);
            }
            catch
            {
            }
        }

        var loggedHandler = PacketLogged;
        bool materializeNow = _enableEagerPacketLogging && loggedHandler != null;
        PacketHistoryEntry? eagerEntry = null;

        lock (_historyLock)
        {
            ref var slot = ref _historyRing[_historyWriteIndex];
            slot.TimestampUtc = DateTime.UtcNow;
            slot.PacketIndex = idx;
            slot.SourceKey = resolvedKey;
            slot.Packet = packet;
            slot.EmsOverride = emsOverride;
            slot.StartDelayMs = startDelayMs;
            slot.Materialized = null;

            if (materializeNow)
            {
                var (sampleTopology, sampleIsHybrid) = GetHistorySampleTopology();
                eagerEntry = MaterializeHistoryEntryLocked(in slot, sampleTopology, sampleIsHybrid);
                slot.Materialized = eagerEntry;
            }

            _historyWriteIndex = (_historyWriteIndex + 1) % MaxPacketHistoryEntries;
            if (_historyCount < MaxPacketHistoryEntries)
                _historyCount++;
        }
        Interlocked.Increment(ref _historyGeneration);

        if (eagerEntry != null && loggedHandler != null)
        {
            try
            {
                loggedHandler(eagerEntry);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Rozwiązuje nazwę efektu przez <see cref="LhfxAssetRegistry"/> (lub Analizator Semantyczny)
    /// i kolejkuje pełne zaplanowane klatki wraz z opcjonalnym EMS, pełnym ADSR i opóźnieniami <c>StartDelayMs</c>.
    /// </summary>
    public void TriggerNamedEffect(
        string effectName,
        float intensityScale = 1.0f,
        float durationScale = 1.0f,
        TelemetryContext? telemetry = null)
    {
        if (_disposed) return;

        var frames = Assets.EvaluateToScheduledAdsrFrames(effectName, intensityScale, durationScale, telemetry: telemetry);
        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            var pkt = f.Packet;
            EnqueueRawPacket(in pkt, f.EmsOverride, Math.Max(0.0, f.StartDelayMs), effectName, f.EnvelopeOverride);
        }
    }

    /// <summary>
    /// Natychmiast zatrzymuje wszystkie aktywne oraz oczekujące głosy powiązane z podanym kluczem efektu.
    /// </summary>
    public int StopByKey(string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)) return 0;
        string target = sourceKey.Trim();
        int removed = 0;

        lock (_dspLock)
        {
            // Przenieś bieżącą kolejkę, odfiltrowując dopasowane zdarzenia
            var kept = new List<(LH_EventPacket Packet, EmsFrameParameters? Ems, double StartDelayMs, string? SourceKey, VoiceEnvelopeOverride? Envelope)>();
            while (_pendingEvents.TryDequeue(out var pending))
            {
                DecrementPendingCount();
                if (string.Equals(pending.SourceKey, target, StringComparison.OrdinalIgnoreCase))
                {
                    removed++;
                }
                else
                {
                    kept.Add(pending);
                }
            }
            foreach (var item in kept)
            {
                _pendingEvents.Enqueue(item);
                Interlocked.Increment(ref _pendingEventCount);
            }

            for (int i = _voices.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_voices[i].SourceKey, target, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseVoiceBuffers(_voices[i]);
                    _voices.RemoveAt(i);
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// Natychmiast zatrzymuje wszystkie aktywne oraz oczekujące głosy o podanym 32-bitowym <see cref="LH_EventPacket.effect_hash"/>.
    /// </summary>
    public int StopByHash(uint effectHash)
    {
        if (effectHash == 0u) return 0;
        int removed = 0;

        lock (_dspLock)
        {
            var kept = new List<(LH_EventPacket Packet, EmsFrameParameters? Ems, double StartDelayMs, string? SourceKey, VoiceEnvelopeOverride? Envelope)>();
            while (_pendingEvents.TryDequeue(out var pending))
            {
                DecrementPendingCount();
                if (pending.Packet.effect_hash == effectHash)
                {
                    removed++;
                }
                else
                {
                    kept.Add(pending);
                }
            }
            foreach (var item in kept)
            {
                _pendingEvents.Enqueue(item);
                Interlocked.Increment(ref _pendingEventCount);
            }

            for (int i = _voices.Count - 1; i >= 0; i--)
            {
                if (_voices[i].Packet.effect_hash == effectHash)
                {
                    ReleaseVoiceBuffers(_voices[i]);
                    _voices.RemoveAt(i);
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// Zatrzymuje wszystkie aktywne i zaplanowane głosy (bez aktywacji Emergency Kill-Switch).
    /// </summary>
    public int StopAllVoices()
    {
        int removed = 0;
        lock (_dspLock)
        {
            while (_pendingEvents.TryDequeue(out _))
            {
                DecrementPendingCount();
                removed++;
            }
            removed += _voices.Count;
            for (int i = 0; i < _voices.Count; i++)
            {
                ReleaseVoiceBuffers(_voices[i]);
            }
            _voices.Clear();
        }
        return removed;
    }

    /// <summary>
    /// Zwraca <c>true</c>, jeśli istnieje aktywny lub zaplanowany głos o podanym kluczu.
    /// </summary>
    public bool IsKeyActive(string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)) return false;
        string target = sourceKey.Trim();

        lock (_dspLock)
        {
            for (int i = 0; i < _voices.Count; i++)
            {
                if (string.Equals(_voices[i].SourceKey, target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Zwraca listę unikalnych kluczy aktualnie odtwarzanych/oczekujących efektów (np. dla bHaptics `ActiveKeys`).
    /// </summary>
    public IReadOnlyList<string> GetActiveKeys()
    {
        lock (_dspLock)
        {
            if (_voices.Count == 0) return Array.Empty<string>();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _voices.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(_voices[i].SourceKey))
                {
                    keys.Add(_voices[i].SourceKey!);
                }
            }
            return keys.Count == 0 ? Array.Empty<string>() : keys.ToArray();
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Clock.Start(ProcessTick);
    }

    public void Stop()
    {
        Clock.Stop();
    }

    /// <summary>
    /// Wykonuje pojedynczy krok potoku DSP:
    /// Drain kolejki ➔ Mixer &amp; Ducking (odrzucenie wyciszonych fal) ➔ H-VBAP ➔ Flesh EQ ➔ SoftClip ➔ SafetyGuard ➔ HAL.
    /// Zwraca true, jeśli pozostały aktywne głosy.
    /// </summary>
    public bool ProcessTick(double elapsedMs)
    {
        if (_disposed) return false;

        IHardwareBridge[] bridgesSnapshot = _bridgesSnapshot;

        lock (_submitLock)
        {
            bool hasAnyVoices;
            int submissionCount = 0;

            lock (_dspLock)
            {
                // Jeśli aktywny Emergency Kill-Switch, natychmiast anulujemy bieżące i zaplanowane głosy
                if (Safety.IsKillSwitchActive)
                {
                    while (_pendingEvents.TryDequeue(out _))
                    {
                        DecrementPendingCount();
                    }
                    for (int i = 0; i < _voices.Count; i++)
                    {
                        ReleaseVoiceBuffers(_voices[i]);
                    }
                    _voices.Clear();
                }
                else
                {
                    // Drain up to _maxPendingEvents per tick so an ingress flood cannot starve _dspLock
                    int drained = 0;
                    while (drained < _maxPendingEvents && _pendingEvents.TryDequeue(out var item))
                    {
                        DecrementPendingCount();
                        drained++;
                        AddVoiceWithPolyphonyCap(item.Packet, item.Ems, item.StartDelayMs, item.SourceKey, item.Envelope);
                    }
                }

                // 2. Aktualizacja czasu obwiedni, harmonogramu opóźnień i sidechain duckingu
                Mixer.UpdateDucking(elapsedMs);

                bool hasSustainedVoices = false;
                for (int i = _voices.Count - 1; i >= 0; i--)
                {
                    var voice = _voices[i];
                    if (voice.DelayRemainingMs > 0.0)
                    {
                        voice.DelayRemainingMs -= elapsedMs;
                        if (voice.DelayRemainingMs > 0.0)
                        {
                            continue; // Nadal oczekuje na swój czas startu
                        }

                        // Voice just entered active phase: refresh watchdog and sidechain ducking
                        voice.AgeMs = -voice.DelayRemainingMs;
                        voice.DelayRemainingMs = 0.0;
                        Safety.NotifyPacketReceived();
                        if (Mixer.GetBusGain(voice.Packet.bus_id) > 0f)
                        {
                            Mixer.NotifyPacket(voice.Packet.bus_id, voice.Packet.energy);
                        }
                    }
                    else
                    {
                        voice.AgeMs += elapsedMs;
                    }

                    if (voice.AgeMs >= voice.TotalDurationMs)
                    {
                        ReleaseVoiceBuffers(voice);
                        _voices.RemoveAt(i);
                    }
                    else if (voice.IsSustained)
                    {
                        hasSustainedVoices = true;
                    }
                }

                hasAnyVoices = _voices.Count > 0;

                // 3. Renderowanie na każdy podłączony mostek HAL (z cache H-VBAP per głos i topologia)
                bool anyBridgeHasActiveEms = false;
                float effectiveUserMaxMa = Math.Min(SafetyGuard.MaxSafeCurrentMa, Safety.UserMaxCurrentMa);

                for (int b = 0; b < bridgesSnapshot.Length; b++)
                {
                    var bridge = bridgesSnapshot[b];
                    if (!bridge.IsConnected) continue;

                    var topology = bridge.GetActuatorTopology();
                    int actuatorCount = topology.Count;
                    if (actuatorCount == 0) continue;

                    EnsureBufferCapacity(actuatorCount);
                    var slot = GetSubmissionSlot(submissionCount++, actuatorCount);
                    slot.Bridge = bridge;
                    slot.Topology = topology;
                    slot.Count = actuatorCount;

                    Span<float> gains = slot.Gains.AsSpan(0, actuatorCount);
                    gains.Clear();

                    EmsFrameParameters? frameEms = null;
                    float maxEmsVoiceEnergy = 0f;
                    bool hasExplicitEmsOverride = false;
                    bool bridgeSupportsEms = (bridge.Modalities & SupportedModalities.EMS) != 0;
                    bool isHybridVibroEms = bridgeSupportsEms && (bridge.Modalities & SupportedModalities.Vibration) != 0;
                    float bridgeMaxModHz = _bridgeMaxModulationHz.TryGetValue(bridge, out float cachedModHz)
                        ? cachedModHz
                        : SanitizeMaxTextureModulationHz(bridge.MaxTextureModulationHz);

                    // Aggregate vibration metadata across all non-zero vibration voices active on this bridge.
                    // Rule: ActiveBraking is true if any active vibration voice requests it; PeakSharpness is the max
                    // sharpness across active voices; DominantFreqHz, DominantWaveShape, and DominantFreqGlideHz
                    // come from the highest-energy vibration voice.
                    bool anyVibroVoice = false;
                    bool hintActiveBraking = false;
                    float hintPeakSharpness = 0f;
                    float hintDominantFreqHz = 0f;
                    LH_WaveShape hintDominantWaveShape = LH_WaveShape.Sine;
                    float hintDominantFreqGlideHz = 0f;
                    float maxVoiceVibroEnergy = 0f;

                    for (int v = 0; v < _voices.Count; v++)
                    {
                        var voice = _voices[v];
                        if (voice.DelayRemainingMs > 0.0) continue;

                        float adsr = EnvelopeCalculator.CalculateAdsrGain(
                            (float)voice.AgeMs,
                            voice.AttackMs,
                            voice.DecayMs,
                            voice.SustainLevel,
                            voice.ReleaseMs,
                            voice.CurveType,
                            voice.AttackCurveType);

                        float effectiveEnergy = Mixer.ComputeEffectiveEnergy(
                            voice.Packet.bus_id,
                            voice.Packet.energy * adsr,
                            voice.Packet.flags);

                        // Cull silent waves BEFORE H-VBAP / cache lookup
                        if (effectiveEnergy < LoomMixer.CullThreshold)
                        {
                            CulledWaveCount++;
                            continue;
                        }

                        // Cache H-VBAP weights per (voice, topology) — static geometry evaluated once
                        ReadOnlySpan<float> voiceGains = GetOrEvaluateVoiceSpatialGains(
                            voice,
                            topology,
                            actuatorCount,
                            isHybridVibroEms);

                        float textureMul = bridgeMaxModHz > 0f
                            ? WaveTextureModulator.EvaluateMultiplier(
                                voice.Packet.wave_shape,
                                voice.Packet.base_freq_hz,
                                voice.Packet.freq_glide_hz,
                                (float)voice.AgeMs,
                                (float)voice.TotalDurationMs,
                                voice.AttackMs,
                                bridgeMaxModHz,
                                voice.VoiceSeed)
                            : 1.0f;

                        float voiceVibroPeak = 0f;
                        for (int a = 0; a < actuatorCount; a++)
                        {
                            bool isEms = topology[a].IsEms;
                            float channelMul = isEms ? 1.0f : textureMul;
                            float contribution = voiceGains[a] * effectiveEnergy * channelMul;
                            gains[a] += contribution;
                            if (!isEms && voiceGains[a] > voiceVibroPeak)
                            {
                                voiceVibroPeak = voiceGains[a];
                            }
                        }

                        if (voiceVibroPeak > 0f)
                        {
                            anyVibroVoice = true;
                            if ((voice.Packet.flags & LH_Flags.ActiveBraking) != 0)
                                hintActiveBraking = true;

                            float safeSharpness = float.IsFinite(voice.Packet.attack_sharpness)
                                ? Math.Clamp(voice.Packet.attack_sharpness, 0f, 1f)
                                : 0.5f;
                            if (safeSharpness > hintPeakSharpness)
                                hintPeakSharpness = safeSharpness;

                            float weightedVibroEnergy = effectiveEnergy * voiceVibroPeak;
                            if (weightedVibroEnergy > maxVoiceVibroEnergy)
                            {
                                maxVoiceVibroEnergy = weightedVibroEnergy;
                                hintDominantFreqHz = float.IsFinite(voice.Packet.base_freq_hz)
                                    ? Math.Clamp(voice.Packet.base_freq_hz, 0f, 1000f)
                                    : 0f;
                                hintDominantWaveShape = voice.Packet.wave_shape;
                                hintDominantFreqGlideHz = float.IsFinite(voice.Packet.freq_glide_hz)
                                    ? Math.Clamp(voice.Packet.freq_glide_hz, -1000f, 1000f)
                                    : 0f;
                            }
                        }

                        if (bridgeSupportsEms)
                        {
                            bool suppressEms = (voice.Packet.flags & LH_Flags.SuppressEms) != 0;
                            if (voice.EmsOverride is { Enabled: true } && (!isHybridVibroEms || !suppressEms))
                            {
                                frameEms = voice.EmsOverride;
                                hasExplicitEmsOverride = true;
                            }
                            else if (!isHybridVibroEms || ShouldTriggerHybridEms(in voice.Packet))
                            {
                                if (effectiveEnergy > maxEmsVoiceEnergy)
                                {
                                    maxEmsVoiceEnergy = effectiveEnergy;
                                    if (!hasExplicitEmsOverride)
                                    {
                                        frameEms = DeriveEmsFromPacket(voice.Packet, maxEmsVoiceEnergy);
                                    }
                                }
                            }
                        }
                    }

                    // 4. Flesh EQ (without premature clamping to 1.0 — soft-clipper handles saturation)
                    FleshEqualizerLite.ApplyFleshEq(topology, gains, clampToUnit: false);

                    // 5. C1 knee soft-clipper (linear up to 0.80, smooth saturation below 1.0 above knee)
                    LoomMixer.ApplySoftClip(gains);

                    slot.VibroHints = anyVibroVoice
                        ? new VibroFrameHints(
                            hintActiveBraking,
                            hintPeakSharpness,
                            hintDominantFreqHz,
                            hintDominantWaveShape,
                            hintDominantFreqGlideHz)
                        : VibroFrameHints.Default;
                    slot.Ems = frameEms;
                    bool bridgeActiveEms = false;
                    if (frameEms is { Enabled: true } candidateEms)
                    {
                        float peak = 0f;
                        for (int a = 0; a < actuatorCount; a++)
                        {
                            if (gains[a] > peak) peak = gains[a];
                        }
                        float clampedMa = Math.Clamp(candidateEms.MaxCurrentMa, 0f, effectiveUserMaxMa);
                        bridgeActiveEms = peak > SafetyGuard.EmsActivityThreshold && clampedMa > 0.1f;
                    }
                    slot.HasActiveEmsCandidate = bridgeActiveEms;
                    if (bridgeActiveEms)
                        anyBridgeHasActiveEms = true;
                }

                // 6. SafetyGuard — advance time clocks (Watchdog + Anti-Tetanus) exactly ONCE per tick
                bool tickSafe = Safety.AdvanceTick(elapsedMs, hasSustainedVoices, anyBridgeHasActiveEms);

                for (int s = 0; s < submissionCount; s++)
                {
                    var slot = _submissionSlots[s];
                    Span<float> gainsSpan = slot.Gains.AsSpan(0, slot.Count);
                    if (!tickSafe)
                    {
                        gainsSpan.Clear();
                        slot.Ems = EmsFrameParameters.Disabled;
                        slot.VibroHints = VibroFrameHints.Default;
                    }
                    else
                    {
                        var frameEms = slot.Ems;
                        bool safeToSend = Safety.ValidateAndClampFrame(gainsSpan, ref frameEms, slot.Topology);
                        slot.Ems = frameEms;
                        if (!safeToSend)
                        {
                            gainsSpan.Clear();
                            slot.VibroHints = VibroFrameHints.Default;
                        }
                    }

                    if (_enableLiveVestPreview && slot.Topology != null)
                    {
                        CaptureLiveVestPreview(slot.Topology, gainsSpan, slot.Ems);
                    }
                }
            }

            // 7. Submit frames to HAL bridges OUTSIDE lock (_dspLock) so transport I/O never blocks engine API
            for (int s = 0; s < submissionCount; s++)
            {
                var slot = _submissionSlots[s];
                slot.Bridge?.SubmitFrame(slot.Gains.AsSpan(0, slot.Count), slot.Ems, in slot.VibroHints);
                slot.Bridge = null;
                slot.Topology = null;
            }

            return hasAnyVoices;
        }
    }

    private BridgeSubmissionSlot GetSubmissionSlot(int index, int requiredCount)
    {
        while (_submissionSlots.Count <= index)
        {
            _submissionSlots.Add(new BridgeSubmissionSlot());
        }

        var slot = _submissionSlots[index];
        if (slot.Gains.Length < requiredCount)
        {
            slot.Gains = new float[Math.Max(64, requiredCount)];
        }
        return slot;
    }

    private ReadOnlySpan<float> GetOrEvaluateVoiceSpatialGains(
        ActiveVoice voice,
        IReadOnlyList<ActuatorDefinition> topology,
        int actuatorCount,
        bool isHybridVibroEms)
    {
        if (ReferenceEquals(voice.CachedTopology0, topology) &&
            voice.CachedIsHybrid0 == isHybridVibroEms &&
            voice.CachedGains0 != null &&
            voice.CachedCount0 == actuatorCount)
        {
            return voice.CachedGains0.AsSpan(0, actuatorCount);
        }

        if (voice.ExtraCachedTopologies != null)
        {
            for (int i = 0; i < voice.ExtraCachedTopologies.Count; i++)
            {
                var entry = voice.ExtraCachedTopologies[i];
                if (ReferenceEquals(entry.Topology, topology) &&
                    entry.IsHybrid == isHybridVibroEms &&
                    entry.Count == actuatorCount)
                {
                    return entry.Gains.AsSpan(0, actuatorCount);
                }
            }
        }

        float[] rented = RentGainBuffer(actuatorCount);
        EvaluateSpatialGains(
            in voice.Packet,
            topology,
            rented,
            _tempFlankHvbapGains,
            isHybridVibroEms);

        HvbapEvaluationCount++;

        if (voice.CachedTopology0 == null)
        {
            voice.CachedTopology0 = topology;
            voice.CachedIsHybrid0 = isHybridVibroEms;
            voice.CachedGains0 = rented;
            voice.CachedCount0 = actuatorCount;
        }
        else
        {
            voice.ExtraCachedTopologies ??= new List<(IReadOnlyList<ActuatorDefinition>, bool, float[], int)>(2);
            voice.ExtraCachedTopologies.Add((topology, isHybridVibroEms, rented, actuatorCount));
        }

        return rented.AsSpan(0, actuatorCount);
    }

    private float[] RentGainBuffer(int minLength)
    {
        while (_gainBufferPool.Count > 0)
        {
            var buf = _gainBufferPool.Pop();
            if (buf.Length >= minLength)
                return buf;
        }
        return new float[Math.Max(64, minLength)];
    }

    private void ReleaseVoiceBuffers(ActiveVoice voice)
    {
        if (voice.CachedGains0 != null)
        {
            if (_gainBufferPool.Count < 64)
                _gainBufferPool.Push(voice.CachedGains0);
            voice.CachedGains0 = null;
            voice.CachedTopology0 = null;
            voice.CachedCount0 = 0;
        }

        if (voice.ExtraCachedTopologies != null)
        {
            for (int i = 0; i < voice.ExtraCachedTopologies.Count; i++)
            {
                var buf = voice.ExtraCachedTopologies[i].Gains;
                if (_gainBufferPool.Count < 64)
                    _gainBufferPool.Push(buf);
            }
            voice.ExtraCachedTopologies.Clear();
        }
    }

    private void CaptureLiveVestPreview(
        IReadOnlyList<ActuatorDefinition> topology,
        ReadOnlySpan<float> gains,
        EmsFrameParameters? frameEms)
    {
        int count = Math.Min(topology.Count, gains.Length);
        if (count == 0) return;

        bool emsEnabled = frameEms is { Enabled: true, MaxCurrentMa: > 0.01f };
        float emsNorm = emsEnabled ? Math.Clamp(frameEms!.Value.MaxCurrentMa / 45.0f, 0.25f, 1.0f) : 0f;

        lock (_livePreviewLock)
        {
            // Direct 1:1 mapping for canonical 40/42-actuator vests (TrueGear / bHaptics X40)
            if (count >= 40 && topology[0].IsFront && !topology[20].IsFront)
            {
                int vibroCount = Math.Min(40, count);
                for (int i = 0; i < vibroCount; i++)
                {
                    float g = gains[i];
                    if (g > _liveVestPreviewPeaks[i]) _liveVestPreviewPeaks[i] = g;
                }

                if (count >= 42 && emsEnabled)
                {
                    float l = gains[40] > 0.02f ? MathF.Max(gains[40], emsNorm) : 0f;
                    float r = gains[41] > 0.02f ? MathF.Max(gains[41], emsNorm) : 0f;
                    if (l > _liveVestPreviewPeaks[40]) _liveVestPreviewPeaks[40] = l;
                    if (r > _liveVestPreviewPeaks[41]) _liveVestPreviewPeaks[41] = r;
                }
                return;
            }

            // Spatial projection onto canonical 5x4 front/back grid for other devices (OWO / TactSuit X16 / DIY)
            for (int i = 0; i < count; i++)
            {
                float g = gains[i];
                if (g <= 0.02f) continue;

                var act = topology[i];
                if (act.Zone is LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft)
                {
                    if (g > _liveVestPreviewPeaks[40]) _liveVestPreviewPeaks[40] = g;
                    continue;
                }
                if (act.Zone is LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight)
                {
                    if (g > _liveVestPreviewPeaks[41]) _liveVestPreviewPeaks[41] = g;
                    continue;
                }

                int col = Math.Clamp((int)MathF.Round((act.PositionTcs.X + 0.75f) / 0.50f), 0, 3);
                int row = Math.Clamp((int)MathF.Round((0.80f - act.PositionTcs.Y) / 0.40f), 0, 4);
                int baseIdx = act.IsFront ? 0 : 20;
                int cell = baseIdx + row * 4 + col;
                if (g > _liveVestPreviewPeaks[cell]) _liveVestPreviewPeaks[cell] = g;
            }
        }
    }

    private static bool ShouldTriggerHybridEms(in LH_EventPacket pkt)
    {
        if ((pkt.flags & LH_Flags.SuppressEms) != 0)
            return false;
        if ((pkt.flags & LH_Flags.PreferEms) != 0)
            return true;

        // Kompatybilność wsteczna dla starszych pakietów bez bitów PreferEms/SuppressEms:
        if (pkt.zone_hint is LH_ZoneHint.ArmLeft or LH_ZoneHint.ArmRight or LH_ZoneHint.HandLeft or LH_ZoneHint.HandRight)
            return true;
        if (pkt.bus_id == LH_BusID.WeaponRecoil && pkt.energy >= 0.20f)
            return true;
        return pkt.attack_sharpness >= 0.65f && pkt.energy >= 0.25f;
    }

    /// <summary>
    /// Computes an adaptive minimum H-VBAP spread radius tailored to the actuator grid geometry
    /// so dense 4x5 vests retain crisp spatial selectivity while sparser grids (2x4, OWO) avoid equator dead zones.
    /// </summary>
    public static float ComputeMinSpreadForTopology(IReadOnlyList<ActuatorDefinition> topology)
    {
        if (topology == null || topology.Count == 0)
            return MinEffectiveGridSpreadRadius;

        int frontTorsoCount = 0;
        int backTorsoCount = 0;
        int headCount = 0;
        int armCount = 0;
        bool hasAnyVibro = false;

        for (int i = 0; i < topology.Count; i++)
        {
            var act = topology[i];
            if (!act.IsEms) hasAnyVibro = true;
            switch (act.Zone)
            {
                case LH_ZoneHint.Torso:
                    if (act.IsFront) frontTorsoCount++;
                    else backTorsoCount++;
                    break;
                case LH_ZoneHint.Head:
                    headCount++;
                    break;
                case LH_ZoneHint.ArmLeft:
                case LH_ZoneHint.ArmRight:
                case LH_ZoneHint.HandLeft:
                case LH_ZoneHint.HandRight:
                    armCount++;
                    break;
            }
        }

        int torsoCount = frontTorsoCount + backTorsoCount;

        // Head-only accessory (e.g. bHaptics Tactal: 6 motors, dx = 0.24)
        if (torsoCount == 0 && headCount > 0 && armCount == 0)
            return 0.28f;

        // Arm-only accessory (e.g. bHaptics Tactosy / Tactosy2: dy = 0.10)
        if (torsoCount == 0 && armCount > 0 && headCount == 0)
            return 0.16f;

        // Dense 4x5 torso grid (e.g. TrueGear / bHaptics X40: dx = 0.50, dy = 0.40)
        if (frontTorsoCount >= 16)
            return 0.42f;

        // Sparse 2x4 torso grid (e.g. TactSuit X16 / DIY16: dx = 0.50, dy = 0.90) or pure-EMS torso (OWO Skin 10)
        if ((frontTorsoCount is >= 6 and <= 12) || (!hasAnyVibro && frontTorsoCount is >= 2 and <= 6))
            return 0.62f;

        return MinEffectiveGridSpreadRadius;
    }

    /// <summary>
    /// Computes spatial H-VBAP distribution for a single voice buffer with:
    /// 1) Lateral Flank Spanning for torso side hits (<c>|X| &gt; 0.70 &amp;&amp; |Z| &lt; 0.45</c>),
    /// 2) Cylinder-to-plane projection (<c>0.45 &lt;= |Z| &lt; 0.90</c>) onto flat torso planes <c>Z = +/-1.0</c>,
    /// 3) Zone-aware EMS routing and symmetric nearest-actuator fallback (<see cref="ApplyZoneAndNearestFallback"/>).
    /// </summary>
    private static void EvaluateSpatialGains(
        in LH_EventPacket pkt,
        IReadOnlyList<ActuatorDefinition> topology,
        float[] primaryBuffer,
        float[] secondaryBuffer,
        bool isHybridVibroEms)
    {
        int count = Math.Min(topology.Count, primaryBuffer.Length);
        if (count == 0) return;

        float minSpread = ComputeMinSpreadForTopology(topology);
        float effectiveSpread = Math.Clamp(MathF.Max(pkt.spread_radius, minSpread), minSpread, 2.50f);
        Vector3 pos = pkt.EntryPosition;
        bool hasFlatTorsoPlanes = HasFlatTorsoPlanes(topology);

        bool isLateralFlank = pkt.zone_hint == LH_ZoneHint.Torso &&
                              MathF.Abs(pos.X) > 0.70f &&
                              MathF.Abs(pos.Z) < 0.45f;

        bool isCenterOmni = !isLateralFlank &&
                            MathF.Abs(pos.Z) < 0.25f &&
                            pkt.zone_hint is LH_ZoneHint.Torso or LH_ZoneHint.Head or LH_ZoneHint.Feet;

        bool isWideTorsoShockwave = !isLateralFlank &&
                                    !isCenterOmni &&
                                    pkt.zone_hint == LH_ZoneHint.Torso &&
                                    effectiveSpread >= 1.00f;

        if (isLateralFlank && hasFlatTorsoPlanes)
        {
            float sideSign = MathF.Sign(pos.X);
            float clampedY = Math.Clamp(pos.Y, -0.80f, 0.80f);
            float wFront = Math.Clamp(0.5f + pos.Z, 0.20f, 0.80f);
            float wBack = 1.0f - wFront;

            var frontEdge = new Vector3(sideSign * 0.75f, clampedY, 1.0f);
            var backEdge = new Vector3(sideSign * 0.75f, clampedY, -1.0f);

            HVBAPCalculator.CalculateGains(frontEdge, effectiveSpread, topology, primaryBuffer, alpha: 1.0f, normalizeEnergy: false);
            HVBAPCalculator.CalculateGains(backEdge, effectiveSpread, topology, secondaryBuffer, alpha: 1.0f, normalizeEnergy: false);

            CombineFrontBackPlanes(topology, primaryBuffer, secondaryBuffer, count, wFront, wBack, targetPeak: 0.90f, maxCompensation: 3.0f);
        }
        else if (isCenterOmni && hasFlatTorsoPlanes)
        {
            // Efekty dookolne / centralne (Z ≈ 0: ScreenShake, PlayerDeath, Fall, Teleport):
            // symetryczna projekcja na płaszczyzny Przód (+1.0) i Tył (-1.0), aby plecy nigdy nie były wygaszane.
            float clampedX = Math.Clamp(pos.X, -0.75f, 0.75f);
            float clampedY = Math.Clamp(pos.Y, -0.80f, 0.80f);
            float wFront = Math.Clamp(0.5f + pos.Z * 1.5f, 0.25f, 0.75f);
            float wBack = 1.0f - wFront;

            var frontPoint = new Vector3(clampedX, clampedY, 1.0f);
            var backPoint = new Vector3(clampedX, clampedY, -1.0f);

            HVBAPCalculator.CalculateGains(frontPoint, effectiveSpread, topology, primaryBuffer, alpha: 1.0f, normalizeEnergy: false);
            HVBAPCalculator.CalculateGains(backPoint, effectiveSpread, topology, secondaryBuffer, alpha: 1.0f, normalizeEnergy: false);

            CombineFrontBackPlanes(topology, primaryBuffer, secondaryBuffer, count, wFront, wBack, targetPeak: 0.90f, maxCompensation: 2.5f);
        }
        else if (isWideTorsoShockwave && hasFlatTorsoPlanes)
        {
            // Szeroka fala uderzeniowa (eksplozje r >= 1.0 m): główna strona na pełnej mocy + owinięcie na przeciwną stronę kamizelki.
            float primarySign = pos.Z >= 0f ? 1.0f : -1.0f;
            float clampedX = Math.Clamp(pos.X, -0.85f, 0.85f);
            float clampedY = Math.Clamp(pos.Y, -0.85f, 0.85f);
            float wrapWeight = Math.Clamp(0.42f + (effectiveSpread - 1.0f) * 0.40f, 0.42f, 0.65f);

            var primaryPoint = new Vector3(clampedX, clampedY, primarySign);
            var oppositePoint = new Vector3(clampedX, clampedY, -primarySign);

            HVBAPCalculator.CalculateGains(primaryPoint, effectiveSpread, topology, primaryBuffer, alpha: 1.0f, normalizeEnergy: false);
            HVBAPCalculator.CalculateGains(oppositePoint, effectiveSpread, topology, secondaryBuffer, alpha: 1.0f, normalizeEnergy: false);

            for (int i = 0; i < count; i++)
            {
                primaryBuffer[i] = MathF.Min(1.0f, primaryBuffer[i] + secondaryBuffer[i] * wrapWeight);
            }
        }
        else
        {
            Vector3 evalPos = pos;
            // Czysty punkt z cylindra TCS (np. (0.5, 0.2, 0.86)): łagodne rzutowanie Z na płaską matrycę ±1.0
            if (pkt.zone_hint == LH_ZoneHint.Torso &&
                hasFlatTorsoPlanes &&
                MathF.Abs(pos.Z) >= 0.25f &&
                MathF.Abs(pos.Z) < 0.90f)
            {
                evalPos = new Vector3(pos.X, pos.Y, MathF.Sign(pos.Z) * 1.0f);
            }

            HVBAPCalculator.CalculateGains(evalPos, effectiveSpread, topology, primaryBuffer, alpha: 1.0f, normalizeEnergy: false);
        }

        ApplyZoneAndNearestFallback(in pkt, topology, primaryBuffer.AsSpan(0, count), isHybridVibroEms);
    }

    private static void CombineFrontBackPlanes(
        IReadOnlyList<ActuatorDefinition> topology,
        float[] primaryBuffer,
        float[] secondaryBuffer,
        int count,
        float wFront,
        float wBack,
        float targetPeak,
        float maxCompensation)
    {
        bool hasVibro = false;
        for (int i = 0; i < count; i++)
        {
            if (!topology[i].IsEms)
            {
                hasVibro = true;
                break;
            }
        }

        float rawPeak = 0f;
        for (int i = 0; i < count; i++)
        {
            float combined = primaryBuffer[i] * wFront + secondaryBuffer[i] * wBack;
            primaryBuffer[i] = combined;
            if ((!hasVibro || !topology[i].IsEms) && combined > rawPeak)
            {
                rawPeak = combined;
            }
        }

        if (rawPeak > 0.001f)
        {
            float compensation = Math.Clamp(targetPeak / rawPeak, 1.0f, maxCompensation);
            for (int i = 0; i < count; i++)
            {
                primaryBuffer[i] = MathF.Min(1.0f, primaryBuffer[i] * compensation);
            }
        }
    }

    private static bool HasFlatTorsoPlanes(IReadOnlyList<ActuatorDefinition> topology)
    {
        bool hasFrontPlane = false;
        bool hasBackPlane = false;
        for (int i = 0; i < topology.Count; i++)
        {
            if (topology[i].Zone != LH_ZoneHint.Torso) continue;
            float z = topology[i].PositionTcs.Z;
            if (z >= 0.90f) hasFrontPlane = true;
            else if (z <= -0.90f) hasBackPlane = true;
            if (hasFrontPlane && hasBackPlane) return true;
        }
        return false;
    }

    /// <summary>
    /// Mapuje strefy dłoni/ramion/odrzutu broni bezpośrednio na kanały EMS ramion + barki torsu
    /// oraz gwarantuje pobudzenie min. 2 najbliższych silników torsu (Nearest-Actuator Fallback),
    /// gdy wektor zdarzenia wypadnie poza siatką lub w martwej strefie H-VBAP.
    /// Operuje wyłącznie na buforze tymczasowym pojedynczego głosu (<paramref name="gains"/>).
    /// </summary>
    private static void ApplyZoneAndNearestFallback(
        in LH_EventPacket pkt,
        IReadOnlyList<ActuatorDefinition> topology,
        Span<float> gains,
        bool isHybridVibroEms = true)
    {
        int count = Math.Min(topology.Count, gains.Length);
        if (count == 0) return;

        bool suppressEms = (pkt.flags & LH_Flags.SuppressEms) != 0;
        bool suppressVibro = (pkt.flags & LH_Flags.SuppressVibro) != 0;

        // Na sprzęcie hybrydowym Vibro+EMS flaga SuppressEms bezwzględnie blokuje kanały IsEms
        // w buforze tego pojedynczego głosu (również zyski z szerokiego H-VBAP),
        // nie naruszając równoległych głosów z PreferEms w głównym buforze ramki.
        if (suppressEms && isHybridVibroEms)
        {
            for (int i = 0; i < count; i++)
            {
                if (topology[i].IsEms)
                {
                    gains[i] = 0f;
                }
            }
        }
        else
        {
            bool isLeftArmOrHand = pkt.zone_hint is LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft ||
                                   (pkt.bus_id == LH_BusID.WeaponRecoil && pkt.entry_pos_x < -0.15f);
            bool isRightArmOrHand = pkt.zone_hint is LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight ||
                                    (pkt.bus_id == LH_BusID.WeaponRecoil && pkt.entry_pos_x >= -0.15f);

            // 1. Bezpośrednie przekierowanie na opaski EMS ramion (oraz twarde uderzenia torsu >= 0.65 / PreferEms na bliższe ramię)
            bool routeToLeftEms = !suppressEms && (isLeftArmOrHand || (ShouldTriggerHybridEms(in pkt) && pkt.entry_pos_x <= 0.15f));
            bool routeToRightEms = !suppressEms && (isRightArmOrHand || (ShouldTriggerHybridEms(in pkt) && pkt.entry_pos_x >= -0.15f));

            for (int i = 0; i < count; i++)
            {
                if (!topology[i].IsEms) continue;
                if (topology[i].Zone == LH_ZoneHint.ArmLeft && routeToLeftEms)
                {
                    gains[i] = MathF.Max(gains[i], 0.90f);
                }
                else if (topology[i].Zone == LH_ZoneHint.ArmRight && routeToRightEms)
                {
                    gains[i] = MathF.Max(gains[i], 0.90f);
                }
            }
        }

        // ABI v1.1+: SuppressVibro (tryb "tylko EMS" na urządzeniach hybrydowych) zeruje silniki wibracyjne torsu
        // i pomija fallback na najbliższe silniki wibracyjne.
        if (suppressVibro && isHybridVibroEms)
        {
            for (int i = 0; i < count; i++)
            {
                if (!topology[i].IsEms)
                {
                    gains[i] = 0f;
                }
            }
            return;
        }

        // 2. For arm/hand/head/feet events or weak H-VBAP response (< 0.55), boost or symmetrically scale
        // nearest actuators. Dedicated head-only (Tactal) and arm-only (Tactosy) accessories filter out
        // packets targeting other body zones so torso/foot/opposite-arm hits never bleed onto them.
        bool hasTorsoActuators = false;
        bool hasHeadVibro = false;
        bool hasLeftArmVibro = false;
        bool hasRightArmVibro = false;
        bool hasAnyVibro = false;
        for (int i = 0; i < count; i++)
        {
            if (topology[i].Zone == LH_ZoneHint.Torso) hasTorsoActuators = true;
            if (!topology[i].IsEms)
            {
                hasAnyVibro = true;
                if (topology[i].Zone == LH_ZoneHint.Head) hasHeadVibro = true;
                else if (topology[i].Zone is LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft) hasLeftArmVibro = true;
                else if (topology[i].Zone is LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight) hasRightArmVibro = true;
            }
        }

        bool includeEmsInFallback = !hasAnyVibro;
        float peakTargetGain = 0f;
        for (int i = 0; i < count; i++)
        {
            if (includeEmsInFallback || !topology[i].IsEms)
            {
                if (gains[i] > peakTargetGain)
                    peakTargetGain = gains[i];
            }
        }

        if (!hasTorsoActuators && hasHeadVibro && !hasLeftArmVibro && !hasRightArmVibro)
        {
            if (pkt.zone_hint != LH_ZoneHint.Head)
            {
                gains.Clear();
                return;
            }

            if (peakTargetGain < 0.55f)
            {
                Vector3 clampedHeadPos = new Vector3(Math.Clamp(pkt.EntryPosition.X, -0.60f, 0.60f), 1.35f, 1.0f);
                BoostNearestActuators(topology, gains, count, clampedHeadPos, primaryBoost: 0.85f, secondaryBoost: 0.60f, includeEms: false);
            }
            return;
        }

        if (!hasTorsoActuators && (hasLeftArmVibro || hasRightArmVibro))
        {
            bool pktForLeft = pkt.zone_hint is LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft ||
                              (pkt.bus_id == LH_BusID.WeaponRecoil && pkt.zone_hint != LH_ZoneHint.Torso && pkt.entry_pos_x < -0.15f);
            bool pktForRight = pkt.zone_hint is LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight ||
                               (pkt.bus_id == LH_BusID.WeaponRecoil && pkt.zone_hint != LH_ZoneHint.Torso && pkt.entry_pos_x >= -0.15f);

            bool matchesThisArm = (hasLeftArmVibro && pktForLeft) || (hasRightArmVibro && pktForRight);
            if (!matchesThisArm)
            {
                gains.Clear();
                return;
            }

            if (peakTargetGain < 0.70f)
            {
                for (int i = 0; i < count; i++)
                {
                    if (!topology[i].IsEms)
                    {
                        gains[i] = MathF.Max(gains[i], 0.85f);
                    }
                }
            }
            return;
        }

        if (peakTargetGain >= 0.55f) return;

        Vector3 targetPos = pkt.EntryPosition;
        bool isArmOrHandPacket = pkt.zone_hint is LH_ZoneHint.ArmLeft or LH_ZoneHint.ArmRight or LH_ZoneHint.HandLeft or LH_ZoneHint.HandRight;
        bool isOtherAnatomicalZone = isArmOrHandPacket || pkt.zone_hint is LH_ZoneHint.Head or LH_ZoneHint.Feet;
        bool isInsideTorsoBounds = MathF.Abs(targetPos.X) <= 0.85f && MathF.Abs(targetPos.Y) <= 0.85f;

        // Torso bounds safety guard: never artificially boost distant out-of-bounds torso points
        if (!isOtherAnatomicalZone && !isInsideTorsoBounds)
            return;

        // Smooth interior peak scaling avoids a discontinuous step jump and preserves L/R symmetry
        if (!isOtherAnatomicalZone && isInsideTorsoBounds && peakTargetGain >= 0.15f)
        {
            float scale = MathF.Min(0.55f / peakTargetGain, 3.7f);
            for (int i = 0; i < count; i++)
            {
                if ((includeEmsInFallback || !topology[i].IsEms) && gains[i] > 0f)
                {
                    gains[i] = MathF.Min(1.0f, gains[i] * scale);
                }
            }
            return;
        }

        float clampedX = Math.Clamp(targetPos.X, -0.85f, 0.85f);
        float clampedY = isArmOrHandPacket && pkt.bus_id == LH_BusID.WeaponRecoil
            ? Math.Clamp(targetPos.Y, 0.40f, 0.85f)
            : Math.Clamp(targetPos.Y, -0.85f, 0.85f);

        // Use a gentler shoulder spill for arm/hand packets on hybrid Vibro+EMS vests so the activation
        // floor does not cut off a simultaneous shoulder-stock recoil packet on the torso.
        float primaryBoost = !isOtherAnatomicalZone
            ? 0.55f
            : ((isArmOrHandPacket && isHybridVibroEms) ? 0.62f : 0.85f);
        float secondaryBoost = !isOtherAnatomicalZone
            ? 0.40f
            : ((isArmOrHandPacket && isHybridVibroEms) ? 0.42f : 0.60f);

        bool isCenterZ = !isArmOrHandPacket && MathF.Abs(targetPos.Z) < 0.20f && HasFlatTorsoPlanes(topology);
        if (isCenterZ)
        {
            BoostNearestActuators(topology, gains, count, new Vector3(clampedX, clampedY, 1.0f), primaryBoost, secondaryBoost, includeEmsInFallback);
            BoostNearestActuators(topology, gains, count, new Vector3(clampedX, clampedY, -1.0f), primaryBoost, secondaryBoost, includeEmsInFallback);
        }
        else
        {
            var clampedTorsoPos = new Vector3(clampedX, clampedY, targetPos.Z < -0.1f ? -1.0f : 1.0f);
            BoostNearestActuators(topology, gains, count, clampedTorsoPos, primaryBoost, secondaryBoost, includeEmsInFallback);
        }
    }

    private static void BoostNearestActuators(
        IReadOnlyList<ActuatorDefinition> topology,
        Span<float> gains,
        int count,
        Vector3 clampedTargetPos,
        float primaryBoost,
        float secondaryBoost,
        bool includeEms)
    {
        const float tieTolerance = 1e-3f;
        float bestDist1 = float.MaxValue;

        for (int i = 0; i < count; i++)
        {
            if (!includeEms && topology[i].IsEms) continue;
            float d = Vector3.Distance(clampedTargetPos, topology[i].PositionTcs);
            if (d < bestDist1)
                bestDist1 = d;
        }

        if (bestDist1 >= float.MaxValue) return;

        int primaryCount = 0;
        float bestDist2 = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            if (!includeEms && topology[i].IsEms) continue;
            float d = Vector3.Distance(clampedTargetPos, topology[i].PositionTcs);
            if (MathF.Abs(d - bestDist1) <= tieTolerance)
            {
                gains[i] = MathF.Max(gains[i], primaryBoost);
                primaryCount++;
            }
            else if (d < bestDist2)
            {
                bestDist2 = d;
            }
        }

        if (primaryCount == 1 && bestDist2 < float.MaxValue)
        {
            for (int i = 0; i < count; i++)
            {
                if (!includeEms && topology[i].IsEms) continue;
                float d = Vector3.Distance(clampedTargetPos, topology[i].PositionTcs);
                if (MathF.Abs(d - bestDist2) <= tieTolerance)
                {
                    gains[i] = MathF.Max(gains[i], secondaryBoost);
                }
            }
        }
    }

    private EmsFrameParameters DeriveEmsFromPacket(in LH_EventPacket pkt, float effectiveEnergy)
    {
        float safeSharpness = float.IsFinite(pkt.attack_sharpness) ? Math.Clamp(pkt.attack_sharpness, 0f, 1f) : 0.5f;
        float safeFreq = float.IsFinite(pkt.base_freq_hz) && pkt.base_freq_hz > 0f ? pkt.base_freq_hz : 80f;
        float safeEnergy = float.IsFinite(effectiveEnergy) ? Math.Max(0f, effectiveEnergy) : 0f;

        float pulseWidth = Math.Clamp(80f + safeSharpness * 160f, 50f, 240f);
        float freq = Math.Clamp(safeFreq, 5f, 150f);
        float currentMa = Math.Clamp(safeEnergy * Safety.UserMaxCurrentMa, 0f, SafetyGuard.MaxSafeCurrentMa);
        return new EmsFrameParameters(currentMa, freq, pulseWidth, safeEnergy > 0.01f);
    }

    /// <summary>
    /// Maps parametric <c>attack_sharpness</c> [0..1] nonlinearly to attack time in ms
    /// (0.5 ms crisp transient at 1.0 up to 70.0 ms soft swell at 0.0), capped at 35% of decay time
    /// so short impulses never lose their peak.
    /// </summary>
    public static float ComputeParametricAttackMs(float attackSharpness, float decayMs)
    {
        float safeSharpness = float.IsFinite(attackSharpness) ? Math.Clamp(attackSharpness, 0f, 1f) : 0.5f;
        float safeDecay = float.IsFinite(decayMs) && decayMs > 1f ? Math.Clamp(decayMs, 1f, 10_000f) : 60f;
        float inv = 1.0f - safeSharpness;
        float rawAttackMs = 0.5f + 69.5f * inv * inv;
        float clamped = MathF.Min(rawAttackMs, safeDecay * 0.35f);
        return safeDecay >= 2.0f ? MathF.Max(0.5f, clamped) : MathF.Max(0.0f, clamped);
    }

    private void AddVoiceWithPolyphonyCap(
        in LH_EventPacket packet,
        EmsFrameParameters? ems,
        double startDelayMs,
        string? sourceKey,
        VoiceEnvelopeOverride? envelopeOverride)
    {
        // ABI v1.1+: ReplaceByHash zastępuje poprzednie głosy o tym samym effect_hash na tej samej strefie
        if ((packet.flags & LH_Flags.ReplaceByHash) != 0 && packet.effect_hash != 0u)
        {
            for (int i = _voices.Count - 1; i >= 0; i--)
            {
                if (_voices[i].Packet.effect_hash == packet.effect_hash &&
                    _voices[i].Packet.zone_hint == packet.zone_hint)
                {
                    ReleaseVoiceBuffers(_voices[i]);
                    _voices.RemoveAt(i);
                }
            }
        }

        int onBus = 0;
        int oldestIdx = -1;
        double maxAge = -1.0;

        for (int i = 0; i < _voices.Count; i++)
        {
            if (_voices[i].Packet.bus_id == packet.bus_id)
            {
                onBus++;
                if (_voices[i].AgeMs > maxAge)
                {
                    maxAge = _voices[i].AgeMs;
                    oldestIdx = i;
                }
            }
        }

        if (onBus >= MaxPolyphonyPerBus && oldestIdx >= 0)
        {
            ReleaseVoiceBuffers(_voices[oldestIdx]);
            _voices.RemoveAt(oldestIdx);
        }

        float attack;
        float decay;
        float sustainLevel;
        float release;
        EnvelopeCurveType curveType;
        EnvelopeCurveType attackCurveType;

        if (envelopeOverride is { } env)
        {
            attack = float.IsFinite(env.AttackMs) ? Math.Clamp(env.AttackMs, 0f, 10_000f) : 0f;
            decay = float.IsFinite(env.DecayMs) ? Math.Clamp(env.DecayMs, 1f, 10_000f) : 60f;
            sustainLevel = float.IsFinite(env.SustainLevel) ? Math.Clamp(env.SustainLevel, 0f, 1f) : 0f;
            release = float.IsFinite(env.ReleaseMs) ? Math.Clamp(env.ReleaseMs, 0f, 10_000f) : 0f;
            curveType = env.CurveType;
            attackCurveType = env.AttackCurveType;
        }
        else
        {
            float safeDecay = float.IsFinite(packet.decay_ms) && packet.decay_ms > 1f
                ? Math.Clamp(packet.decay_ms, 1f, 10_000f)
                : 60f;
            float safeSharpness = float.IsFinite(packet.attack_sharpness)
                ? Math.Clamp(packet.attack_sharpness, 0f, 1f)
                : 0.5f;
            decay = safeDecay;
            attack = ComputeParametricAttackMs(safeSharpness, safeDecay);
            sustainLevel = 0f;
            release = 0f;
            curveType = EnvelopeCurveType.ExponentialDecay;
            attackCurveType = EnvelopeCurveType.ExponentialDecay;
        }

        bool isSustained = packet.payload_type == LH_PayloadType.PcmStream ||
                           (packet.flags & LH_Flags.Sustained) != 0;
        uint nextSeq = unchecked(++_voiceSeedCounter);
        uint voiceSeed = unchecked(packet.sequence_id ^ packet.effect_hash ^ (nextSeq * 0x9E3779B9u));

        _voices.Add(new ActiveVoice
        {
            Packet = packet,
            SourceKey = sourceKey,
            DelayRemainingMs = Math.Max(0.0, startDelayMs),
            AgeMs = 0.0,
            AttackMs = attack,
            DecayMs = decay,
            SustainLevel = sustainLevel,
            ReleaseMs = release,
            CurveType = curveType,
            AttackCurveType = attackCurveType,
            TotalDurationMs = Math.Max(5.0, attack + decay + release),
            IsSustained = isSustained,
            VoiceSeed = voiceSeed,
            EmsOverride = ems
        });
    }

    private void EnsureBufferCapacity(int required)
    {
        if (_tempFlankHvbapGains.Length < required)
        {
            _tempFlankHvbapGains = new float[required];
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        Clock.Dispose();
    }
}
