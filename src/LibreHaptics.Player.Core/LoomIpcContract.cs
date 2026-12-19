using System.Text.Json;
using LibreHaptics.HAL;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Core;

/// <summary>
/// Shared runtime command constants and status snapshot DTO used between UI and the Loom runtime
/// (Android Intent IPC on Quest, in-process or local control pipe on Desktop).
/// </summary>
public static class LoomIpcContract
{
    public const string BindAction = "org.librehaptics.player.quest.BIND_LOOM_SERVICE";

    // UI -> Runtime actions
    public const string ActionStartEngine = "org.librehaptics.action.START_ENGINE";
    public const string ActionStopService = "org.librehaptics.action.STOP_SERVICE";
    public const string ActionPairingAccept = "org.librehaptics.action.PAIRING_ACCEPT";
    public const string ActionPairingReject = "org.librehaptics.action.PAIRING_REJECT";
    public const string ActionKillSwitch = "org.librehaptics.action.KILL_SWITCH";
    public const string ActionResetKillSwitch = "org.librehaptics.action.RESET_KILL_SWITCH";
    public const string ActionReloadConfig = "org.librehaptics.action.RELOAD_CONFIG";
    public const string ActionScanBle = "org.librehaptics.action.SCAN_BLE";
    public const string ActionConnectBle = "org.librehaptics.action.CONNECT_BLE";
    public const string ActionUpdateBhapticsIntensity = "org.librehaptics.action.UPDATE_BHAPTICS_INTENSITY";
    public const string ActionConnectTactosyLeft = "org.librehaptics.action.CONNECT_TACTOSY_LEFT";
    public const string ActionConnectTactosyRight = "org.librehaptics.action.CONNECT_TACTOSY_RIGHT";
    public const string ActionTestTactosyArms = "org.librehaptics.action.TEST_TACTOSY_ARMS";
    public const string ActionScanTrueGearBle = "org.librehaptics.action.SCAN_TRUEGEAR_BLE";
    public const string ActionDisconnectTrueGearBle = "org.librehaptics.action.DISCONNECT_TRUEGEAR_BLE";
    public const string ActionUpdateTrueGearIntensity = "org.librehaptics.action.UPDATE_TRUEGEAR_INTENSITY";
    public const string ActionTestTrueGearVibro = "org.librehaptics.action.TEST_TRUEGEAR_VIBRO";
    public const string ActionTestTrueGearEms = "org.librehaptics.action.TEST_TRUEGEAR_EMS";
    public const string ActionTestPulse = "org.librehaptics.action.TEST_PULSE";
    public const string ActionClearPacketHistory = "org.librehaptics.action.CLEAR_PACKET_HISTORY";
    public const string ActionStartAudioCapture = "org.librehaptics.action.START_AUDIO_CAPTURE";
    public const string ActionStopAudioCapture = "org.librehaptics.action.STOP_AUDIO_CAPTURE";
    public const string ActionUpdateAudioSettings = "org.librehaptics.action.UPDATE_AUDIO_SETTINGS";
    public const string ActionRefreshAudioDevices = "org.librehaptics.action.REFRESH_AUDIO_DEVICES";
    public const string ActionUiAttached = "org.librehaptics.action.UI_ATTACHED";
    public const string ActionUiDetached = "org.librehaptics.action.UI_DETACHED";
    public const string ActionRequestStatus = "org.librehaptics.action.REQUEST_STATUS";
    public const string ActionSetActiveGame = "org.librehaptics.action.SET_ACTIVE_GAME";

    // Runtime -> UI broadcast action
    public const string ActionStatusBroadcast = "org.librehaptics.broadcast.STATUS_UPDATE";

    // Extra keys
    public const string ExtraBleAddress = "ble_address";
    public const string ExtraBhapticsModel = "bhaptics_model";
    public const string ExtraStatusJson = "status_json";
    public const string ExtraProjectionResultCode = "projection_result_code";
    public const string ExtraProjectionData = "projection_data";
    public const string ExtraGameId = "game_id";
    public const string ExtraPackageName = "package_name";
}

/// <summary>
/// Runtime status snapshot streamed from the Loom host to the Avalonia UI.
/// </summary>
public sealed class LoomServiceStatusDto
{
    public bool EngineRunning { get; set; }
    public bool KillSwitchActive { get; set; }
    public bool BleConnected { get; set; }
    public bool BleScanning { get; set; }
    public byte BleBatteryPct { get; set; }
    public bool BleHasBattery { get; set; }
    public BhapticsDeviceModel BhapticsModel { get; set; } = BhapticsDeviceModel.TactSuitX40;
    public bool TactosyLeftConnected { get; set; }
    public byte TactosyLeftBatteryPct { get; set; }
    public bool TactosyLeftHasBattery { get; set; }
    public bool TactosyRightConnected { get; set; }
    public byte TactosyRightBatteryPct { get; set; }
    public bool TactosyRightHasBattery { get; set; }
    public bool OwoConnected { get; set; }
    public bool TrueGearConnected { get; set; }
    public bool TrueGearScanning { get; set; }
    public byte TrueGearBatteryPct { get; set; }
    public byte TrueGearLastPower { get; set; }
    public bool TrueGearLeftArmEmsConnected { get; set; }
    public byte TrueGearLeftArmEmsBatteryPct { get; set; }
    public bool TrueGearRightArmEmsConnected { get; set; }
    public byte TrueGearRightArmEmsBatteryPct { get; set; }
    public bool AudioCaptureActive { get; set; }
    public bool AudioAutoPausedByMod { get; set; }
    public float AudioPeakLevel { get; set; }
    public float AudioFrontLevel { get; set; }
    public float AudioBackLevel { get; set; }
    public float AudioSubLevel { get; set; }
    public float AudioBassLevel { get; set; }
    public float AudioMidLevel { get; set; }
    public float AudioHiLevel { get; set; }
    public float AudioEffectiveGain { get; set; } = 1.0f;
    public bool AudioAutoGainControl { get; set; } = true;
    public int AudioPacketsPerSec { get; set; }
    public List<AudioCaptureDeviceInfo> AvailableAudioDevices { get; set; } = new();
    public string ClockMode { get; set; } = "Idle";
    public int ClockFrequencyHz { get; set; }
    public string ActiveGameId { get; set; } = "*";
    public int ActiveVoices { get; set; }
    public long ReceivedPackets { get; set; }
    public double PeakChargeUc { get; set; }
    public string? LastError { get; set; }
    public string PacketHistoryFilePath { get; set; } = string.Empty;
    public List<string> RecentPacketLogs { get; set; } = new();
    public List<DiscoveredBleDevice> DiscoveredBleDevices { get; set; } = new();

    /// <summary>Live 42-channel vest heatmap (0..19 Front 5x4, 20..39 Back 5x4, 40 Left EMS, 41 Right EMS) serialized as Base64.</summary>
    public string LiveVestPreviewBase64 { get; set; } = string.Empty;

    // Desktop / diagnostic fields
    public bool ShmReady { get; set; }
    public string ShmChannelName { get; set; } = string.Empty;
    public long ShmDroppedPackets { get; set; }
    public int UdpBoundPort { get; set; }
    public List<string> EmulatorPortWarnings { get; set; } = new();
    public int SafetyClampedCount { get; set; }
    public int SafetyAntiTetanusCount { get; set; }
    public int SafetyWatchdogCount { get; set; }
    public bool SafetyAntiTetanusResting { get; set; }
    public string TrackedGameProcessName { get; set; } = string.Empty;
    public string GlobalHotkeyStatus { get; set; } = string.Empty;

    // Phone relay: LAN pairing prompt (PC wants to pair -> phone shows 3 numbers, one matches the PC)
    public bool PairingPending { get; set; }
    public List<string> PairingOptions { get; set; } = new();
    public string PairingClient { get; set; } = string.Empty;
    public string PairingRemote { get; set; } = string.Empty;
    /// <summary>True when the vest was released to the PC (phone auto-connect disabled).</summary>
    public bool TrueGearReleased { get; set; }

    /// <summary>Phone build only: current access key from config (null = not reported). Lets the UI follow a key exchanged by pairing.</summary>
    public string? IngressAccessKey { get; set; }
    public long BleTotalWrites { get; set; }
    public long BleFailedWrites { get; set; }
    public long BleTimeoutWrites { get; set; }
    public double BleAverageWriteMs { get; set; }
    public string BleLastFailureSummary { get; set; } = string.Empty;
    public long LoomQueueDroppedEvents { get; set; }

    public string ToJson() => JsonSerializer.Serialize(this);
    public static LoomServiceStatusDto? FromJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<LoomServiceStatusDto>(json);
}
