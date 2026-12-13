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

            ApplyOwoBridgeLocked(cfg);
            _engine.Start();

            ApplyIngressServersLocked(cfg);
        }
    }

    public void ReloadConfig(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        lock (_runtimeLock)
        {
            if (_engine == null)
            {
                Initialize(cfg);
                return;
            }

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

            ApplyOwoBridgeLocked(cfg);
            ApplyIngressServersLocked(cfg);
        }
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
                GlobalHotkeyStatus = hardware.GlobalHotkeyStatus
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
            float estLatencyMs = anyBle ? 18.0f : (_owoBridge?.IsConnected == true ? 6.0f : 0f);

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

    private void ApplyOwoBridgeLocked(PlayerConfig cfg)
    {
        if (_engine == null) return;

        if (_owoBridge != null)
        {
            _engine.UnregisterBridge(_owoBridge);
            _owoBridge.Dispose();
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
                _owoBridge?.Dispose();
                _owoBridge = null;
            }
        }
    }

    private void ApplyIngressServersLocked(PlayerConfig cfg)
    {
        if (_engine == null) return;
        _emulatorWarnings.Clear();

        // 1. UDP ABI ingress
        if (_udpReceiver == null || _udpPort != cfg.LocalUdpEventPort)
        {
            _udpReceiver?.Dispose();
            _udpReceiver = null;
            _udpPort = -1;
            try
            {
                _udpReceiver = new UdpEventReceiver(_engine, cfg.LocalUdpEventPort);
                _udpReceiver.ActiveGameAnnounced += id => ApplyActiveGameId(id);
                _udpReceiver.Start();
                _udpPort = cfg.LocalUdpEventPort;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _emulatorWarnings.Add($"UDP ingress port {cfg.LocalUdpEventPort} is already in use.");
                _udpReceiver?.Dispose();
                _udpReceiver = null;
            }
            catch (Exception ex)
            {
                _lastError = $"UDP Ingress ({cfg.LocalUdpEventPort}): {ex.Message}";
                _udpReceiver?.Dispose();
                _udpReceiver = null;
            }
        }

        // 1b. 128 KB Shared Memory ABI ingress (PC Desktop)
        if (!_capabilities.SupportsSharedMemoryIpc || !cfg.EnableSharedMemoryIpc)
        {
            _shmReceiver?.Dispose();
            _shmReceiver = null;
        }
        else if (_shmReceiver == null)
        {
            try
            {
                _shmReceiver = new ShmEventReceiver(_engine);
                _shmReceiver.ActiveGameAnnounced += id => ApplyActiveGameId(id);
                _shmReceiver.Start();
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"Shared Memory IPC unavailable: {ex.Message}");
                _shmReceiver?.Dispose();
                _shmReceiver = null;
            }
        }

        // 2. bHaptics emulator
        int wantBhaptics = cfg.EnableBhapticsEmulator ? 1 : 0;
        if (wantBhaptics == 0)
        {
            _bhapticsServer?.Dispose();
            _bhapticsServer = null;
            _bhapticsEnabledState = 0;
        }
        else if (_bhapticsServer == null || _bhapticsEnabledState != 1)
        {
            _bhapticsServer?.Dispose();
            _bhapticsServer = null;
            try
            {
                _bhapticsServer = new VirtualBhapticsServer(_engine);
                _bhapticsServer.Start();
                _bhapticsEnabledState = 1;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _emulatorWarnings.Add("bHaptics emulator port 15881 is busy (close official bHaptics Player?).");
                _bhapticsServer?.Dispose();
                _bhapticsServer = null;
                _bhapticsEnabledState = -1;
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"bHaptics emulator unavailable: {ex.Message}");
                _bhapticsServer?.Dispose();
                _bhapticsServer = null;
                _bhapticsEnabledState = -1;
            }
        }

        // 3. OWO emulator
        if (!cfg.EnableOwoEmulator)
        {
            _owoServer?.Dispose();
            _owoServer = null;
            _owoIngressPort = -1;
        }
        else if (_owoServer == null || _owoIngressPort != cfg.VirtualOwoListenPort)
        {
            _owoServer?.Dispose();
            _owoServer = null;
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
                _owoServer?.Dispose();
                _owoServer = null;
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"OWO emulator unavailable: {ex.Message}");
                _owoServer?.Dispose();
                _owoServer = null;
            }
        }

        // 4. TrueGear emulator
        if (!cfg.EnableTrueGearEmulator)
        {
            _trueGearServer?.Dispose();
            _trueGearServer = null;
            _trueGearPort = -1;
        }
        else if (_trueGearServer != null && _trueGearPort == cfg.VirtualTrueGearListenPort)
        {
            _trueGearServer.LoadEffAssetsFromDirectory(Path.Combine(cfg.PacksDirectory, "GeneralEffect"));
        }
        else
        {
            _trueGearServer?.Dispose();
            _trueGearServer = null;
            _trueGearPort = -1;
            try
            {
                _trueGearServer = new VirtualTrueGearServer(_engine, cfg.VirtualTrueGearListenPort);
                _trueGearServer.LoadEffAssetsFromDirectory(Path.Combine(cfg.PacksDirectory, "GeneralEffect"));
                _trueGearServer.Start();
                _trueGearPort = cfg.VirtualTrueGearListenPort;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _emulatorWarnings.Add($"TrueGear emulator port {cfg.VirtualTrueGearListenPort} is busy (close official TrueGear app?).");
                _trueGearServer?.Dispose();
                _trueGearServer = null;
            }
            catch (Exception ex)
            {
                _emulatorWarnings.Add($"TrueGear emulator unavailable: {ex.Message}");
                _trueGearServer?.Dispose();
                _trueGearServer = null;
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

        lock (_runtimeLock)
        {
            _shmReceiver?.Dispose();
            _udpReceiver?.Dispose();
            _bhapticsServer?.Dispose();
            _owoServer?.Dispose();
            _trueGearServer?.Dispose();
            _owoBridge?.Dispose();
            _engine?.Dispose();
            _shmReceiver = null;
            _udpReceiver = null;
            _bhapticsServer = null;
            _owoServer = null;
            _trueGearServer = null;
            _owoBridge = null;
            _engine = null;
        }
    }
}
