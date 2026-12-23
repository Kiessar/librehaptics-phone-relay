using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Core.Runtime;

public readonly record struct RuntimeAthSnapshot(
    bool IsCapturing,
    bool IsAutoPausedByMod,
    float PeakLevel,
    float FrontLevel,
    float BackLevel,
    float SubLevel,
    float BassLevel,
    float MidLevel,
    float HiLevel,
    float EffectiveGain,
    float LastRmsLeft,
    float LastRmsRight);

public sealed record RuntimeHardwareStatusSnapshot
{
    public bool BleConnected { get; init; }
    public bool BleScanning { get; init; }
    public byte BleBatteryPct { get; init; }
    public bool BleHasBattery { get; init; }
    public BhapticsDeviceModel BhapticsModel { get; init; } = BhapticsDeviceModel.TactSuitX40;
    public bool TactosyLeftConnected { get; init; }
    public byte TactosyLeftBatteryPct { get; init; }
    public bool TactosyLeftHasBattery { get; init; }
    public BhapticsDeviceModel TactosyLeftModel { get; init; } = BhapticsDeviceModel.TactosyArmLeft;
    public bool TactosyRightConnected { get; init; }
    public byte TactosyRightBatteryPct { get; init; }
    public bool TactosyRightHasBattery { get; init; }
    public BhapticsDeviceModel TactosyRightModel { get; init; } = BhapticsDeviceModel.TactosyArmRight;
    public bool TrueGearConnected { get; init; }
    public bool TrueGearScanning { get; init; }
    public byte TrueGearBatteryPct { get; init; }
    public byte TrueGearLastPower { get; init; }
    public bool TrueGearLeftArmEmsConnected { get; init; }
    public byte TrueGearLeftArmEmsBatteryPct { get; init; }
    public bool TrueGearRightArmEmsConnected { get; init; }
    public byte TrueGearRightArmEmsBatteryPct { get; init; }
    public List<DiscoveredBleDevice> DiscoveredBleDevices { get; init; } = new();
    public List<AudioCaptureDeviceInfo> AvailableAudioDevices { get; init; } = new();
    public bool ShmReady { get; init; }
    public string ShmChannelName { get; init; } = string.Empty;
    public long ShmDroppedPackets { get; init; }
    public long ShmReceivedPackets { get; init; }
    public string TrackedGameProcessName { get; init; } = string.Empty;
    public string GlobalHotkeyStatus { get; init; } = string.Empty;
    public long BleTotalWrites { get; init; }
    public long BleFailedWrites { get; init; }
    public long BleTimeoutWrites { get; init; }
    public double BleAverageWriteMs { get; init; }
    public string BleLastFailureSummary { get; init; } = string.Empty;
}

/// <summary>
/// Platform-neutral core runtime host managing LoomLiteEngine, UDP/emulator ingress servers,
/// OWO UDP bridge, LHFX assets, async JSONL packet history, ATH telemetry recording, and status DTO assembly.
/// </summary>
public sealed class LoomRuntimeHost : IDisposable
{
    private const long MaxPacketLogBytes = 2L * 1024 * 1024;
    private const long MaxAthTelemetryBytes = 1L * 1024 * 1024;
    private static readonly string AllZeroVestPreviewBase64 = Convert.ToBase64String(new byte[42]);

    private readonly IAppPaths _paths;
    private readonly PlatformCapabilities _capabilities;
    private readonly object _runtimeLock = new();
    private readonly object _athTelemetryFileLock = new();
    private readonly byte[] _liveVestPreviewScratch = new byte[42];
    private readonly List<string> _emulatorWarnings = new();
    private readonly Channel<string> _packetLogChannel = Channel.CreateBounded<string>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private LoomLiteEngine? _engine;
    private UdpEventReceiver? _udpReceiver;
    private ShmEventReceiver? _shmReceiver;
    private VirtualBhapticsServer? _bhapticsServer;
    private VirtualOwoServer? _owoServer;
    private VirtualTrueGearServer? _trueGearServer;
    private OwoUdpBridge? _owoBridge;

    private CancellationTokenSource? _packetLogCts;
    private Task? _packetLogWriterTask;
    private long _cachedHistoryGeneration = -1;
    private List<string> _cachedRecentLogLines = new();
    private int _udpPort = -1;
    private int _bhapticsEnabledState = -1;
    private int _owoIngressPort = -1;
    private int _trueGearPort = -1;
    private string? _trueGearAccessKey = null;
    private string? _udpAccessKey = null;
    private string? _bhapticsAccessKey = null;
    private IPAddress? _udpBind;
    private IPAddress? _bhapticsBind;
    private IPAddress? _trueGearBind;
    private volatile int _lastAthPacketsPerSec;
    private volatile bool _debugLogPacketsToDisk;
    private volatile string _activeGameId = "*";
    private string? _lastError;
    private bool _disposed;

    public LoomRuntimeHost(IAppPaths paths, PlatformCapabilities capabilities)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
    }

    public object SyncRoot => _runtimeLock;
    public LoomLiteEngine? Engine => _engine;
    public string ActiveGameId => _activeGameId;
    public string? LastError => _lastError;
    public int LastAthPacketsPerSec => _lastAthPacketsPerSec;
    public bool IsShmReady => _shmReceiver?.IsReady ?? false;
    public string ShmChannelName => _shmReceiver?.ChannelName ?? string.Empty;
    public long ShmDroppedPackets => _shmReceiver?.DroppedPacketCount ?? 0;
    public long ShmReceivedPackets => _shmReceiver?.ReceivedPacketCount ?? 0;
    public string PacketHistoryFilePath => Path.Combine(_paths.LogsDirectory, "packet_history.jsonl");
    public string AthTelemetryFilePath => Path.Combine(_paths.LogsDirectory, "ath_telemetry.jsonl");

    public event Action<string?>? ExternalPacketEnqueued;
    public event Action<string>? ActiveGameChanged;

    public void Initialize(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        List<IDisposable>? toDispose = null;
        lock (_runtimeLock)
        {
            if (_engine != null || _disposed) return;

            _debugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
            _packetLogCts = new CancellationTokenSource();
            _packetLogWriterTask = Task.Run(() => PacketLogWriterLoopAsync(_packetLogCts.Token));

            var registry = new LhfxAssetRegistry(cfg.PacksDirectory, _paths.DefaultPacksDirectory);
            registry.LoadFromDisk(_activeGameId);
            if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
            {
                registry.LoadPackFile(cfg.ActivePackPath);
            }

            var clock = new AdaptiveLoomClock(
                normalFrequencyHz: cfg.DspNormalFrequencyHz,
                combatFrequencyHz: cfg.DspCombatFrequencyHz);
            _engine = new LoomLiteEngine(clock: clock, assets: registry);
            _engine.Safety.UserMaxCurrentMa = cfg.EmsMaxCurrentMa;
            ApplyBusGains(_engine, cfg);
            _engine.EnableEagerPacketLogging = _debugLogPacketsToDisk;
            _engine.PacketEnqueued += OnPacketEnqueuedInternal;
            _engine.PacketLogged += OnPacketLoggedInternal;

            toDispose = new List<IDisposable>();
            ApplyOwoBridgeLocked(cfg, toDispose);
            _engine.Start();

            ApplyIngressServersLocked(cfg, toDispose);
        }

        DisposeDetached(toDispose);
    }

    public void ReloadConfig(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        List<IDisposable>? toDispose = null;
        lock (_runtimeLock)
        {
            if (_engine == null)
            {
                // Initialize acquires _runtimeLock itself, so release before calling or do inline
            }
            else
            {
                _lastError = null;
                _debugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
                _engine.EnableEagerPacketLogging = _debugLogPacketsToDisk;
                _engine.Safety.UserMaxCurrentMa = cfg.EmsMaxCurrentMa;
                ApplyBusGains(_engine, cfg);
                _engine.Clock.SetFrequencies(cfg.DspNormalFrequencyHz, cfg.DspCombatFrequencyHz);
                _engine.Assets.LoadFromDisk(_activeGameId);
                if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
                {
                    _engine.Assets.LoadPackFile(cfg.ActivePackPath);
                }

                toDispose = new List<IDisposable>();
                ApplyOwoBridgeLocked(cfg, toDispose);
                ApplyIngressServersLocked(cfg, toDispose);
            }
        }

        if (toDispose == null)
        {
            Initialize(cfg);
            return;
        }

        DisposeDetached(toDispose);
    }

    public void RegisterBridge(IHardwareBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        lock (_runtimeLock)
        {
            _engine?.RegisterBridge(bridge);
        }
    }

    public void UnregisterBridge(IHardwareBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        lock (_runtimeLock)
        {
            _engine?.UnregisterBridge(bridge);
        }
    }

    public void SetLiveVestPreviewEnabled(bool enabled)
    {
        var engine = _engine;
        if (engine != null)
        {
            engine.EnableLiveVestPreview = enabled;
        }
    }

    public void TriggerEmergencyKillSwitch()
    {
        _engine?.Safety.TriggerEmergencyKillSwitch();
    }

    public void ResetKillSwitch()
    {
        _engine?.Safety.ResetKillSwitch();
    }

    public void ClearExternalError()
    {
        lock (_runtimeLock)
        {
            _lastError = null;
        }
    }

    public void SetExternalError(string? message)
    {
        lock (_runtimeLock)
        {
            _lastError = message;
        }
    }

    public bool ApplyActiveGameId(string? gameId, PlayerConfig? cfg = null)
    {
        string normalized = LhfxAssetRegistry.SanitizeGameId(gameId);
        bool changed = false;

        lock (_runtimeLock)
        {
            if (string.Equals(_activeGameId, normalized, StringComparison.OrdinalIgnoreCase))
                return false;

            _activeGameId = normalized;
            changed = true;

            if (_engine != null)
            {
                cfg ??= PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                _engine.Assets.LoadFromDisk(_activeGameId);
                if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
                {
                    _engine.Assets.LoadPackFile(cfg.ActivePackPath);
                }
            }
        }

        if (changed)
        {
            ActiveGameChanged?.Invoke(normalized);
        }
        return changed;
    }

    public void TriggerTestPulse()
    {
        var engine = _engine;
        if (engine == null) return;
        var pkt = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1.0f),
            energy: 0.75f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 120f,
            spreadRadius: 0.30f);
        engine.EnqueuePacket(in pkt);
    }

    public void TriggerTestTactosyArms()
    {
        var engine = _engine;
        if (engine == null) return;
        var leftPkt = LH_EventPacket.CreateKinetic(
            new Vector3(-1.40f, 0.35f, 0.25f),
            energy: 0.85f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 140f,
            spreadRadius: 0.35f,
            bus: LH_BusID.WeaponRecoil,
            zone: LH_ZoneHint.ArmLeft);
        var rightPkt = LH_EventPacket.CreateKinetic(
            new Vector3(1.40f, 0.35f, 0.25f),
            energy: 0.85f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 140f,
            spreadRadius: 0.35f,
            bus: LH_BusID.WeaponRecoil,
            zone: LH_ZoneHint.ArmRight);
        engine.EnqueuePacket(in leftPkt);
        engine.EnqueuePacket(in rightPkt);
    }

    public void ClearPacketHistoryOnDisk()
    {
        lock (_runtimeLock)
        {
            _engine?.ClearPacketHistory();
            _cachedHistoryGeneration = -1;
            _cachedRecentLogLines = new List<string>();
        }

        while (_packetLogChannel.Reader.TryRead(out _)) { }

        try
        {
            string filePath = PacketHistoryFilePath;
            if (File.Exists(filePath))
                File.Delete(filePath);

            string oldPath = filePath + ".old";
            if (File.Exists(oldPath))
                File.Delete(oldPath);
        }
        catch
        {
        }
    }

    public void RecordAthTelemetrySample(
        in RuntimeAthSnapshot ath,
        int packetCount,
        int frontPackets,
        int backPackets,
        string modeName,
        bool autoGainControl,
        bool trueGearConnected,
        byte trueGearPower)
    {
        try
        {
            if (!ath.IsCapturing) return;
            _lastAthPacketsPerSec = packetCount;

            var sample = new
            {
                ts = DateTime.UtcNow.ToString("O"),
                mode = modeName,
                autoAgc = autoGainControl,
                gain = MathF.Round(ath.EffectiveGain, 2),
                paused = ath.IsAutoPausedByMod,
                rmsL = MathF.Round(ath.LastRmsLeft, 4),
                rmsR = MathF.Round(ath.LastRmsRight, 4),
                sub = MathF.Round(ath.SubLevel, 3),
                bass = MathF.Round(ath.BassLevel, 3),
                mid = MathF.Round(ath.MidLevel, 3),
                hi = MathF.Round(ath.HiLevel, 3),
                front = MathF.Round(ath.FrontLevel, 3),
                back = MathF.Round(ath.BackLevel, 3),
                pkts = packetCount,
                pktsF = frontPackets,
                pktsB = backPackets,
                tgConn = trueGearConnected,
                tgPower = trueGearPower
            };

            string line = JsonSerializer.Serialize(sample) + "\n";
            string filePath = AthTelemetryFilePath;

            lock (_athTelemetryFileLock)
            {
                string? parent = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                if (File.Exists(filePath))
                {
                    var fi = new FileInfo(filePath);
                    if (fi.Length >= MaxAthTelemetryBytes)
                    {
                        File.Move(filePath, filePath + ".old", overwrite: true);
                    }
                }

                File.AppendAllText(filePath, line);
            }
        }
        catch
        {
        }
    }

    public void ResetAthPacketsPerSec() => _lastAthPacketsPerSec = 0;

    public LoomServiceStatusDto BuildStatusDto(
        bool includeLivePreview,
        in RuntimeAthSnapshot ath,
        bool audioAutoGainControl,
        RuntimeHardwareStatusSnapshot hardware,
        out bool isLiveActive)
    {
        lock (_runtimeLock)
        {
            var stats = _engine?.Safety.GetStats() ?? default;
            long historyGen = _engine?.PacketHistoryGeneration ?? 0;
            if (historyGen != _cachedHistoryGeneration)
            {
                _cachedRecentLogLines = _engine?.GetRecentPacketHistory(25)
                    .Select(e => e.ToSummaryLine())
                    .ToList() ?? new List<string>();
                _cachedHistoryGeneration = historyGen;
            }

            bool hasNonZeroPreview = false;
            string previewBase64 = string.Empty;
            if (includeLivePreview && _engine != null)
            {
                hasNonZeroPreview = _engine.TryConsumeLiveVestPreview42(_liveVestPreviewScratch);
                previewBase64 = hasNonZeroPreview
                    ? Convert.ToBase64String(_liveVestPreviewScratch)
                    : AllZeroVestPreviewBase64;
            }

            int activeVoices = _engine?.ActiveVoiceCount ?? 0;
            isLiveActive = ath.IsCapturing ||
                           activeVoices > 0 ||
                           hasNonZeroPreview ||
                           hardware.BleScanning ||
                           hardware.TrueGearScanning;

            bool shmReady = _shmReceiver?.IsReady ?? hardware.ShmReady;
            string shmChannel = _shmReceiver != null ? _shmReceiver.ChannelName : hardware.ShmChannelName;
            long shmDropped = _shmReceiver?.DroppedPacketCount ?? hardware.ShmDroppedPackets;
            long shmReceived = _shmReceiver?.ReceivedPacketCount ?? hardware.ShmReceivedPackets;

            return new LoomServiceStatusDto
            {
                EngineRunning = _engine != null,
                KillSwitchActive = stats.KillSwitchActive,
                BleConnected = hardware.BleConnected,
                BleScanning = hardware.BleScanning,
                BleBatteryPct = hardware.BleBatteryPct,
                BleHasBattery = hardware.BleHasBattery,
                BhapticsModel = hardware.BhapticsModel,
                TactosyLeftConnected = hardware.TactosyLeftConnected,
                TactosyLeftBatteryPct = hardware.TactosyLeftBatteryPct,
                TactosyLeftHasBattery = hardware.TactosyLeftHasBattery,
                TactosyRightConnected = hardware.TactosyRightConnected,
                TactosyRightBatteryPct = hardware.TactosyRightBatteryPct,
                TactosyRightHasBattery = hardware.TactosyRightHasBattery,
                OwoConnected = _owoBridge?.IsConnected ?? false,
                TrueGearConnected = hardware.TrueGearConnected,
                TrueGearScanning = hardware.TrueGearScanning,
                TrueGearBatteryPct = hardware.TrueGearBatteryPct,
                TrueGearLastPower = hardware.TrueGearLastPower,
                TrueGearLeftArmEmsConnected = hardware.TrueGearLeftArmEmsConnected,
                TrueGearLeftArmEmsBatteryPct = hardware.TrueGearLeftArmEmsBatteryPct,
                TrueGearRightArmEmsConnected = hardware.TrueGearRightArmEmsConnected,
                TrueGearRightArmEmsBatteryPct = hardware.TrueGearRightArmEmsBatteryPct,
                AudioCaptureActive = ath.IsCapturing,
                AudioAutoPausedByMod = ath.IsAutoPausedByMod,
                AudioPeakLevel = ath.PeakLevel,
                AudioFrontLevel = ath.FrontLevel,
                AudioBackLevel = ath.BackLevel,
                AudioSubLevel = ath.SubLevel,
                AudioBassLevel = ath.BassLevel,
                AudioMidLevel = ath.MidLevel,
                AudioHiLevel = ath.HiLevel,
                AudioEffectiveGain = ath.EffectiveGain,
                AudioAutoGainControl = audioAutoGainControl,
                AudioPacketsPerSec = ath.IsCapturing ? _lastAthPacketsPerSec : 0,
                AvailableAudioDevices = hardware.AvailableAudioDevices,
                ClockMode = _engine?.Clock.CurrentMode.ToString() ?? "Idle",
                ClockFrequencyHz = _engine?.Clock.CurrentFrequencyHz ?? 0,
                ActiveGameId = _activeGameId,
                ActiveVoices = activeVoices,
                ReceivedPackets = (_udpReceiver?.ReceivedPacketCount ?? 0)
                                + shmReceived
                                + (_bhapticsServer?.ProcessedMessageCount ?? 0)
                                + (_owoServer?.ReceivedMessageCount ?? 0)
                                + (_trueGearServer?.ProcessedMessageCount ?? 0),
                PeakChargeUc = stats.PeakChargeUc,
                LastError = _lastError,
                PacketHistoryFilePath = PacketHistoryFilePath,
                RecentPacketLogs = _cachedRecentLogLines,
                DiscoveredBleDevices = hardware.DiscoveredBleDevices,
                LiveVestPreviewBase64 = previewBase64,
                ShmReady = shmReady,
                ShmChannelName = shmChannel,
                ShmDroppedPackets = shmDropped,
                UdpBoundPort = _udpReceiver?.BoundPort ?? 0,
                EmulatorPortWarnings = _emulatorWarnings.ToList(),
                SafetyClampedCount = stats.ClampedPulseCount,
                SafetyAntiTetanusCount = stats.AntiTetanusCutoffs,
                SafetyWatchdogCount = stats.WatchdogTimeouts,
                SafetyAntiTetanusResting = stats.AntiTetanusResting,
                TrackedGameProcessName = hardware.TrackedGameProcessName,
                GlobalHotkeyStatus = hardware.GlobalHotkeyStatus,
                BleTotalWrites = hardware.BleTotalWrites,
                BleFailedWrites = hardware.BleFailedWrites,
                BleTimeoutWrites = hardware.BleTimeoutWrites,
                BleAverageWriteMs = hardware.BleAverageWriteMs,
                BleLastFailureSummary = hardware.BleLastFailureSummary,
                LoomQueueDroppedEvents = _engine?.DroppedPendingEventCount ?? 0
            };
        }
    }

    /// <summary>
    /// Publishes back-channel compositor telemetry into the 128 KB Shared Memory segment (offset 0x1FF00).
    /// </summary>
    public void WriteShmTelemetry(in RuntimeHardwareStatusSnapshot hardware, float measuredIpcLatencyUs = 0f)
    {
        lock (_runtimeLock)
        {
            if (_shmReceiver == null || !_shmReceiver.IsReady || _engine == null)
                return;

            uint hwMask = 0;
            int activeActuators = 0;
            byte minBattery = byte.MaxValue;

            if (hardware.BleConnected)
            {
                hwMask |= 0x01;
                activeActuators += BhapticsBlePacketEncoder.GetMotorCount(hardware.BhapticsModel);
                if (hardware.BleHasBattery && hardware.BleBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.BleBatteryPct);
            }

            if (hardware.TactosyLeftConnected)
            {
                hwMask |= 0x01;
                activeActuators += BhapticsBlePacketEncoder.GetMotorCount(hardware.TactosyLeftModel);
                if (hardware.TactosyLeftHasBattery && hardware.TactosyLeftBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TactosyLeftBatteryPct);
            }

            if (hardware.TactosyRightConnected)
            {
                hwMask |= 0x01;
                activeActuators += BhapticsBlePacketEncoder.GetMotorCount(hardware.TactosyRightModel);
                if (hardware.TactosyRightHasBattery && hardware.TactosyRightBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TactosyRightBatteryPct);
            }

            if (_owoBridge?.IsConnected == true)
            {
                hwMask |= 0x02;
                activeActuators += 10;
            }

            if (hardware.TrueGearConnected)
            {
                hwMask |= 0x04;
                activeActuators += 40;
                if (hardware.TrueGearBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TrueGearBatteryPct);
            }

            if (hardware.TrueGearLeftArmEmsConnected)
            {
                hwMask |= 0x04;
                activeActuators += 1;
                if (hardware.TrueGearLeftArmEmsBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TrueGearLeftArmEmsBatteryPct);
            }

            if (hardware.TrueGearRightArmEmsConnected)
            {
                hwMask |= 0x04;
                activeActuators += 1;
                if (hardware.TrueGearRightArmEmsBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TrueGearRightArmEmsBatteryPct);
            }

            var stats = _engine.Safety.GetStats();
            byte saturationPct = (byte)Math.Clamp(
                Math.Max(
                    _engine.ActiveVoiceCount * 12,
                    (int)Math.Round((stats.PeakChargeUc / SafetyGuard.MaxChargeUc) * 100.0)),
                0,
                100);

            bool anyBle = hardware.BleConnected || hardware.TactosyLeftConnected || hardware.TactosyRightConnected || hardware.TrueGearConnected;
            float estLatencyMs = anyBle
                ? (hardware.BleTotalWrites > 0 && hardware.BleAverageWriteMs > 0.0
                    ? (float)Math.Clamp(hardware.BleAverageWriteMs, 0.5, 250.0)
                    : 18.0f)
                : (_owoBridge?.IsConnected == true ? 6.0f : 0f);

            var telemetry = new LH_DeviceTelemetry
            {
                compositor_version = LH_IpcConstants.ProtocolVersion,
                active_hardware_mask = hwMask,
                mixer_saturation_pct = saturationPct,
                thermal_throttle_pct = 0,
                battery_charge_pct = minBattery == byte.MaxValue ? (byte)0 : minBattery,
                active_actuator_count = (byte)Math.Clamp(activeActuators, 0, byte.MaxValue),
                measured_ipc_latency_us = measuredIpcLatencyUs,
                estimated_output_latency_ms = estLatencyMs
            };

            _shmReceiver.WriteTelemetry(in telemetry);
        }
    }

    public static void ApplyBusGains(LoomLiteEngine engine, PlayerConfig cfg)
    {
        engine.Mixer.SetBusGain(LH_BusID.CriticalImpact, Math.Clamp(cfg.BusGainCriticalPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.WeaponRecoil, Math.Clamp(cfg.BusGainRecoilPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.Environment, Math.Clamp(cfg.BusGainEnvPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.PlayerVitals, Math.Clamp(cfg.BusGainVitalsPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.UiFeedback, Math.Clamp(cfg.BusGainUiPct / 100f, 0f, 2f));
    }

    public static AudioToHapticsSettings BuildAthSettings(PlayerConfig cfg)
    {
        AudioToHapticsMode mode = (cfg.AudioToHapticsMode?.Trim()) switch
        {
            "FrequencyWave" => AudioToHapticsMode.FrequencyWave,
            "Bass" or "SubBassClub" => AudioToHapticsMode.Bass,
            "SurroundMidSide" => AudioToHapticsMode.SurroundMidSide,
            "Impact" => AudioToHapticsMode.Impact,
            "Full" => AudioToHapticsMode.Full,
            _ => AudioToHapticsMode.BeatPunch360
        };

        return new AudioToHapticsSettings(
            Enabled: cfg.AudioToHapticsEnabled,
            Mode: mode,
            Sensitivity: Math.Clamp(cfg.AudioToHapticsSensitivityPct / 100f, 0f, 1f),
            BassGain: Math.Clamp(cfg.AudioToHapticsBassGainPct / 50f, 0f, 2f),
            AllowImpactEms: cfg.AudioToHapticsAllowEms,
            AutoPauseOnMod: cfg.AudioToHapticsAutoPauseOnMod,
            BackIntensity: Math.Clamp(cfg.AudioToHapticsBackPct / 100f, 0f, 1f),
            AutoGainControl: cfg.AudioToHapticsAutoGainControl,
            ManualGain: Math.Clamp(cfg.AudioToHapticsManualGainPct / 100f, 0.5f, 4.0f),
            ManualGate: Math.Clamp(cfg.AudioToHapticsManualGatePct / 100f, 0f, 0.45f),
            PulseHoldScale: Math.Clamp(cfg.AudioToHapticsPulseHoldPct / 100f, 0.5f, 2.0f),
            SubBandGain: Math.Clamp(cfg.AudioToHapticsSubEqPct / 100f, 0f, 2.0f),
            BassBandGain: Math.Clamp(cfg.AudioToHapticsBassEqPct / 100f, 0f, 2.0f),
            MidBandGain: Math.Clamp(cfg.AudioToHapticsMidEqPct / 100f, 0f, 2.0f),
            HiBandGain: Math.Clamp(cfg.AudioToHapticsHiEqPct / 100f, 0f, 2.0f));
    }

    private void QueueActiveGameIdChange(string gameId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(gameId))
            return;

        ThreadPool.QueueUserWorkItem(static state =>
        {
            var (host, id) = ((LoomRuntimeHost Host, string GameId))state!;
            if (host._disposed)
                return;

            try
            {
                host.ApplyActiveGameId(id);
            }
            catch
            {
            }
        }, (this, gameId));
    }

    private static void DisposeDetached(List<IDisposable>? items)
    {
        if (items == null || items.Count == 0)
            return;

        foreach (var item in items)
        {
            try { item.Dispose(); } catch { }
        }
    }

    private void ApplyOwoBridgeLocked(PlayerConfig cfg, List<IDisposable> toDispose)
    {
        if (_engine == null) return;

        if (_owoBridge != null)
        {
            _engine.UnregisterBridge(_owoBridge);
            toDispose.Add(_owoBridge);
            _owoBridge = null;
        }

        if (cfg.OwoEnabled && !string.IsNullOrWhiteSpace(cfg.OwoTargetIp))
        {
            try
            {
                _owoBridge = new OwoUdpBridge(
                    cfg.OwoTargetIp,
                    cfg.OwoTargetPort,
                    OwoUdpBridge.DefaultDiscoveryPort,
                    cfg.VirtualOwoListenPort);
                _owoBridge.Initialize();
                _engine.RegisterBridge(_owoBridge);
            }
            catch (Exception ex)
            {
                _lastError = $"OWO Bridge: {ex.Message}";
                if (_owoBridge != null)
                {
                    toDispose.Add(_owoBridge);
                    _owoBridge = null;
                }
            }
        }
    }

    private static IPAddress ResolveIngressBindAddress(PlayerConfig cfg)
    {
        if (!IPAddress.TryParse(cfg.IngressBindAddress?.Trim(), out var ip))
            return IPAddress.Loopback;
        // Phone relay LAN exposure: any wildcard means all IPv4 interfaces. Discovery is IPv4
        // broadcast only, so the ingress listener stays IPv4 (no dual-stack wildcard on Android).
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return IPAddress.Any;
        return ip;
    }

    private void ApplyIngressServersLocked(PlayerConfig cfg, List<IDisposable> toDispose)
    {
        if (_engine == null) return;
        _emulatorWarnings.Clear();
        // Phone relay security profile only (PlatformCapabilities.IsPhoneRelay -> PlayerConfig.PhoneRelayMode).
        // Everywhere else the TrueGear emulator keeps the upstream loopback bind with no key gate.
        bool phoneRelay = cfg.PhoneRelayMode;
        IPAddress ingressBind = phoneRelay ? ResolveIngressBindAddress(cfg) : IPAddress.Loopback;
        string? accessKey = phoneRelay ? (cfg.IngressAccessKey?.Trim() ?? string.Empty) : null;

        // 1. UDP ABI ingress — 64-byte LH packets. Upstream builds stay loopback-only (plain packets).
        //    Phone relay: LAN bind + LHK1 keyed datagrams (IngressSecurity), so the PC relay can forward
        //    native LibreHaptics events without re-encoding them through another protocol.
        IPAddress udpBind = phoneRelay ? ingressBind : IPAddress.Loopback;
        string? udpAccessKey = phoneRelay ? accessKey : null;
        if (_udpReceiver == null || _udpPort != cfg.LocalUdpEventPort || _udpBind != udpBind
            || !string.Equals(_udpAccessKey, udpAccessKey, StringComparison.Ordinal))
        {
            if (_udpReceiver != null)
            {
                // Dispose before rebinding: the port is reused on a bind/key change.
                try { _udpReceiver.Dispose(); } catch { }
                _udpReceiver = null;
            }
            _udpPort = -1;
            try
            {
                _udpReceiver = new UdpEventReceiver(_engine, cfg.LocalUdpEventPort, udpBind, udpAccessKey);
                _udpReceiver.ActiveGameAnnounced += QueueActiveGameIdChange;
                _udpReceiver.Start();
                _udpPort = cfg.LocalUdpEventPort;
                _udpBind = udpBind;
                _udpAccessKey = udpAccessKey;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _emulatorWarnings.Add($"UDP ingress port {cfg.LocalUdpEventPort} is already in use.");
                if (_udpReceiver != null)
                {
                    toDispose.Add(_udpReceiver);
                    _udpReceiver = null;
                }
            }
            catch (Exception ex)
            {
                _lastError = $"UDP Ingress ({cfg.LocalUdpEventPort}): {ex.Message}";
                if (_udpReceiver != null)
                {
                    toDispose.Add(_udpReceiver);
                    _udpReceiver = null;
                }
            }
        }

        // 1b. 128 KB Shared Memory ABI ingress (PC Desktop)
        if (!_capabilities.SupportsSharedMemoryIpc || !cfg.EnableSharedMemoryIpc)
        {
            if (_shmReceiver != null)
            {
                toDispose.Add(_shmReceiver);
                _shmReceiver = null;
            }
        }
        else if (_shmReceiver == null)
        {
            try
            {
                _shmReceiver = new ShmEventReceiver(_engine);
                _shmReceiver.ActiveGameAnnounced += QueueActiveGameIdChange;
                _shmReceiver.Start();
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"Shared Memory IPC unavailable: {ex.Message}");
                if (_shmReceiver != null)
                {
                    toDispose.Add(_shmReceiver);
                    _shmReceiver = null;
                }
            }
        }

        // 2. bHaptics emulator
        int wantBhaptics = cfg.EnableBhapticsEmulator ? 1 : 0;
        if (wantBhaptics == 0)
        {
            if (_bhapticsServer != null)
            {
                toDispose.Add(_bhapticsServer);
                _bhapticsServer = null;
            }
            _bhapticsEnabledState = 0;
        }
        else if (_bhapticsServer == null || _bhapticsEnabledState != 1 || _bhapticsBind != ingressBind
                 || !string.Equals(_bhapticsAccessKey, accessKey, StringComparison.Ordinal))
        {
            if (_bhapticsServer != null)
            {
                // Dispose before rebinding: ports 15881/15882/14801 are reused on a bind/key change.
                try { _bhapticsServer.Dispose(); } catch { }
                _bhapticsServer = null;
            }
            try
            {
                _bhapticsServer = new VirtualBhapticsServer(_engine, bindAddress: ingressBind, accessKey: accessKey);
                _bhapticsServer.Start();
                _bhapticsEnabledState = 1;
                _bhapticsBind = ingressBind;
                _bhapticsAccessKey = accessKey;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _emulatorWarnings.Add("bHaptics emulator port 15881 is busy (close official bHaptics Player?).");
                if (_bhapticsServer != null)
                {
                    toDispose.Add(_bhapticsServer);
                    _bhapticsServer = null;
                }
                _bhapticsEnabledState = -1;
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"bHaptics emulator unavailable: {ex.Message}");
                if (_bhapticsServer != null)
                {
                    toDispose.Add(_bhapticsServer);
                    _bhapticsServer = null;
                }
                _bhapticsEnabledState = -1;
            }
        }

        // 3. OWO emulator
        if (!cfg.EnableOwoEmulator)
        {
            if (_owoServer != null)
            {
                toDispose.Add(_owoServer);
                _owoServer = null;
            }
            _owoIngressPort = -1;
        }
        else if (_owoServer == null || _owoIngressPort != cfg.VirtualOwoListenPort)
        {
            if (_owoServer != null)
            {
                toDispose.Add(_owoServer);
                _owoServer = null;
            }
            _owoIngressPort = -1;
            try
            {
                _owoServer = new VirtualOwoServer(_engine, cfg.VirtualOwoListenPort, OwoUdpBridge.DefaultDiscoveryPort);
                _owoServer.Start();
                _owoIngressPort = cfg.VirtualOwoListenPort;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _emulatorWarnings.Add($"OWO emulator port {cfg.VirtualOwoListenPort} is busy (close official OWO app?).");
                if (_owoServer != null)
                {
                    toDispose.Add(_owoServer);
                    _owoServer = null;
                }
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"OWO emulator unavailable: {ex.Message}");
                if (_owoServer != null)
                {
                    toDispose.Add(_owoServer);
                    _owoServer = null;
                }
            }
        }

        // 4. TrueGear emulator
        if (!cfg.EnableTrueGearEmulator)
        {
            if (_trueGearServer != null)
            {
                toDispose.Add(_trueGearServer);
                _trueGearServer = null;
            }
            _trueGearPort = -1;
        }
        else if (_trueGearServer != null && _trueGearPort == cfg.VirtualTrueGearListenPort && _trueGearBind == ingressBind
                 && string.Equals(_trueGearAccessKey, accessKey, StringComparison.Ordinal))
        {
            _trueGearServer.LoadEffAssetsFromDirectory(Path.Combine(cfg.PacksDirectory, "GeneralEffect"));
        }
        else
        {
            // Dispose the old listener BEFORE rebinding: on a bind/key change (PC link on, or a
            // pairing key exchange) the port is the same, and deferring disposal to toDispose
            // made Start() fail with AddressAlreadyInUse -> no WS listener at all.
            if (_trueGearServer != null)
            {
                try { _trueGearServer.Dispose(); } catch { }
                _trueGearServer = null;
            }
            _trueGearPort = -1;
            try
            {
                _trueGearServer = new VirtualTrueGearServer(_engine, cfg.VirtualTrueGearListenPort, ingressBind, accessKey);
                _trueGearServer.LoadEffAssetsFromDirectory(Path.Combine(cfg.PacksDirectory, "GeneralEffect"));
                _trueGearServer.Start();
                _trueGearPort = cfg.VirtualTrueGearListenPort;
                _trueGearBind = ingressBind;
                _trueGearAccessKey = accessKey;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _emulatorWarnings.Add($"TrueGear emulator port {cfg.VirtualTrueGearListenPort} is busy (close official TrueGear app?).");
                if (_trueGearServer != null)
                {
                    toDispose.Add(_trueGearServer);
                    _trueGearServer = null;
                }
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"TrueGear emulator unavailable: {ex.Message}");
                if (_trueGearServer != null)
                {
                    toDispose.Add(_trueGearServer);
                    _trueGearServer = null;
                }
            }
        }
    }

    private void OnPacketEnqueuedInternal(string? sourceKey)
    {
        ExternalPacketEnqueued?.Invoke(sourceKey);
    }

    private void OnPacketLoggedInternal(PacketHistoryEntry entry)
    {
        try
        {
            if (!_debugLogPacketsToDisk)
                return;

            string jsonLine = JsonSerializer.Serialize(entry);
            _packetLogChannel.Writer.TryWrite(jsonLine);
        }
        catch
        {
        }
    }

    private async Task PacketLogWriterLoopAsync(CancellationToken ct)
    {
        var reader = _packetLogChannel.Reader;
        var batch = new StringBuilder(4096);

        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Length < 16384 && reader.TryRead(out string? line))
                {
                    batch.AppendLine(line);
                }

                if (batch.Length == 0 || !_debugLogPacketsToDisk)
                    continue;

                string filePath = PacketHistoryFilePath;
                string? parent = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                if (File.Exists(filePath))
                {
                    var fi = new FileInfo(filePath);
                    if (fi.Length >= MaxPacketLogBytes)
                    {
                        File.Move(filePath, filePath + ".old", overwrite: true);
                    }
                }

                await File.AppendAllTextAsync(filePath, batch.ToString(), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _packetLogChannel.Writer.TryComplete();
            _packetLogCts?.Cancel();
            _packetLogCts?.Dispose();
        }
        catch
        {
        }

        var toDispose = new List<IDisposable>(7);
        lock (_runtimeLock)
        {
            if (_shmReceiver != null) { toDispose.Add(_shmReceiver); _shmReceiver = null; }
            if (_udpReceiver != null) { toDispose.Add(_udpReceiver); _udpReceiver = null; }
            if (_bhapticsServer != null) { toDispose.Add(_bhapticsServer); _bhapticsServer = null; }
            if (_owoServer != null) { toDispose.Add(_owoServer); _owoServer = null; }
            if (_trueGearServer != null) { toDispose.Add(_trueGearServer); _trueGearServer = null; }
            if (_owoBridge != null) { toDispose.Add(_owoBridge); _owoBridge = null; }
            if (_engine != null) { toDispose.Add(_engine); _engine = null; }
        }

        DisposeDetached(toDispose);
    }
}
