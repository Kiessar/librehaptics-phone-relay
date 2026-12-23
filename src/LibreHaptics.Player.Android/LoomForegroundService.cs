using System.Diagnostics;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Projection;
using Android.OS;
using LibreHaptics.HAL;
using LibreHaptics.HAL.Android;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Runtime;
using LibreHaptics.Player.Android.Services;

namespace LibreHaptics.Player.Android;

/// <summary>
/// Android foreground service running in the isolated :loom_service process without loading UI/Skia.
/// Protected from OOM termination via TypeConnectedDevice / TypeSpecialUse (and TypeMediaProjection
/// once consented on Android 14), START_STICKY, and <see cref="LoomBindService"/>.
/// Delegates engine/ingress/asset/telemetry orchestration to <see cref="LoomRuntimeHost"/>.
/// </summary>
[Service(
    Name = "org.librehaptics.player.android.LoomForegroundService",
    Process = ":loom_service",
    Enabled = true,
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice | ForegroundService.TypeMediaProjection | ForegroundService.TypeSpecialUse)]
public sealed class LoomForegroundService : Service
{
    private static readonly object ExternalBindLock = new();
    private static LoomForegroundService? _currentInstance;
    private static bool _pendingExternalBind;
    private static string? _pendingExternalGameId;

    private const string NotificationChannelId = "librehaptics_loom_channel";
    private const int NotificationId = 1001;
    private const int UiStatusActiveIntervalMs = 160;
    private const int UiStatusIdleIntervalMs = 1000;
    private const long BleDiscoveryBroadcastMinIntervalMs = 250;

    private readonly object _athSync = new();
    private readonly object _statusBroadcastLock = new();
    private readonly List<DiscoveredBleDevice> _discoveredBle = new();
    private readonly IBinder _binder = new LoomServiceBinder();

    private AndroidAppPaths? _paths;

    /// <summary>Phone-relay build capability set (same as Quest standalone, flagged for the phone security profile).</summary>
    private static readonly PlatformCapabilities PhoneCapabilities = PlatformCapabilities.QuestStandalone with
    {
        IsPhoneRelay = true,
        PlatformSummaryName = "Android Phone Relay"
    };

    // LAN discovery beacon + pairing channel (phone build; active only while the PC link is on)
    private readonly object _relayFeaturesLock = new();
    private RelayPairingServer? _pairingServer;
    private RelayBeaconBroadcaster? _beacon;
    private string? _relayAccessKey;
    private bool _relayLanOn;
    private LoomRuntimeHost? _host;
    private AndroidBhapticsBleBridge? _bleBridge;
    private AndroidBhapticsBleBridge? _tactosyLeftBridge;
    private AndroidBhapticsBleBridge? _tactosyRightBridge;
    private AndroidTrueGearBleBridge? _trueGearBleBridge;
    private AndroidAudioPlaybackCapturer? _athCapturer;
    private MediaProjection? _mediaProjection;
    private MediaProjection.Callback? _projectionCallback;
    private System.Threading.Timer? _statusTimer;
    private System.Threading.Timer? _athTelemetryTimer;

    private BhapticsDeviceModel _configuredBhapticsModel = BhapticsDeviceModel.TactSuitX40;
    private string? _lastBroadcastJson;
    private long _lastStatusBroadcastTicks;
    private volatile int _currentStatusTimerIntervalMs = Timeout.Infinite;
    private long _lastDiscoveryBroadcastTickMs;
    private (byte Main, bool LeftConn, byte LeftBatt, bool RightConn, byte RightBatt)? _lastTrueGearTelemetryUiSig;
    private volatile bool _uiAttached;
    private volatile bool _isForegroundPromoted;
    private ForegroundService? _lastForegroundType;
    private string? _lastForegroundText;
    private volatile string _currentAudioModeName = "BeatPunch360";
    private volatile bool _currentAudioAutoGainControl = true;
    private volatile bool _hasActiveMediaProjection;
    private bool _isGameBound;
    private bool _hadUiDetachedSinceGameSet;
    private long _lastGamePacketTicks;

    // Idle auto-stop (battery saver): stop the service when no haptic input arrived for IdleStopMinutes while the UI is detached.
    private const int IdleCheckIntervalMs = 30000;
    private System.Threading.Timer? _idleTimer;
    private long _lastActivityUtcTicks = DateTime.UtcNow.Ticks;
    private int _idleStopInProgress;

    private sealed class LoomServiceBinder : Binder
    {
    }

    private sealed class AthProjectionCallback(LoomForegroundService service) : MediaProjection.Callback
    {
        public override void OnStop()
        {
            service.HandleProjectionStoppedBySystem();
        }
    }

    private object RuntimeLock => _host?.SyncRoot ?? _athSync;

    private PlayerConfig LoadConfig()
    {
        var paths = _paths ??= new AndroidAppPaths(this);
        return PlayerConfigStore.Load(paths.ConfigDirectory, PhoneCapabilities, paths.DefaultPacksDirectory);
    }

    private void SaveConfig(PlayerConfig cfg)
    {
        var paths = _paths ??= new AndroidAppPaths(this);
        PlayerConfigStore.Save(paths.ConfigDirectory, cfg);
    }

    private global::Android.Net.Wifi.WifiManager.WifiLock? _wifiLock;
    private bool _trueGearReleasedCached;

    /// <summary>
    /// Holds a WiFi lock while the foreground service runs so screen-off power saving does not
    /// throttle beacons or add latency spikes to relayed haptics. Uses low-latency mode on API 29+.
    /// </summary>
    private void AcquireWifiLock()
    {
        try
        {
            var wm = GetSystemService(global::Android.Content.Context.WifiService) as global::Android.Net.Wifi.WifiManager;
            if (wm == null) return;
            var mode = OperatingSystem.IsAndroidVersionAtLeast(29)
                ? global::Android.Net.WifiMode.FullLowLatency
                : global::Android.Net.WifiMode.FullHighPerf;
            _wifiLock ??= wm.CreateWifiLock(mode, "LibreHapticsRelay");
            _wifiLock.SetReferenceCounted(false);
            if (!_wifiLock.IsHeld) _wifiLock.Acquire();
        }
        catch
        {
        }
    }

    public override void OnCreate()
    {
        base.OnCreate();
        EnsureNotificationChannel();
        _paths = new AndroidAppPaths(this);
        AcquireWifiLock();
        _host = new LoomRuntimeHost(_paths, PhoneCapabilities);
        _host.ExternalPacketEnqueued += OnPacketEnqueued;
        _host.ActiveGameChanged += _ => BroadcastStatusIfUiAttached(force: true);

        PromoteToForeground("Initializing Loom.Lite...");
        InitializeRuntimeFromConfig();
        var bootCfg = LoadConfig();
        UpdateNotification(_hasActiveMediaProjection
            ? "Loom.Lite + Audio-to-Haptics active"
            : $"Loom.Lite active ({bootCfg.DspNormalFrequencyHz}/{bootCfg.DspCombatFrequencyHz} Hz)");
        _statusTimer = new System.Threading.Timer(_ => BroadcastStatusIfUiAttached(), null, Timeout.Infinite, Timeout.Infinite);
        _athTelemetryTimer = new System.Threading.Timer(_ => RecordAthTelemetrySample(), null, Timeout.Infinite, Timeout.Infinite);
        _idleTimer = new System.Threading.Timer(_ => CheckIdleAutoStop(), null, IdleCheckIntervalMs, IdleCheckIntervalMs);

        string? pendingGame;
        bool hasPendingBind;
        lock (ExternalBindLock)
        {
            _currentInstance = this;
            hasPendingBind = _pendingExternalBind;
            pendingGame = _pendingExternalGameId;
        }
        if (hasPendingBind)
        {
            lock (RuntimeLock)
            {
                _isGameBound = true;
                _hadUiDetachedSinceGameSet = false;
            }
            if (!string.IsNullOrWhiteSpace(pendingGame))
            {
                ApplyActiveGameId(pendingGame);
            }
        }
    }

    internal static void NotifyExternalGameBound(Intent? intent)
    {
        string? resolvedGame = ResolveGameIdFromIntent(intent);
        LoomForegroundService? instance;
        lock (ExternalBindLock)
        {
            _pendingExternalBind = true;
            _pendingExternalGameId = resolvedGame;
            instance = _currentInstance;
        }

        if (instance == null) return;
        lock (instance.RuntimeLock)
        {
            instance._isGameBound = true;
            instance._hadUiDetachedSinceGameSet = false;
        }
        if (!string.IsNullOrWhiteSpace(resolvedGame))
        {
            instance.ApplyActiveGameId(resolvedGame);
        }
    }

    internal static void NotifyExternalGameUnbound()
    {
        LoomForegroundService? instance;
        lock (ExternalBindLock)
        {
            _pendingExternalBind = false;
            _pendingExternalGameId = null;
            instance = _currentInstance;
        }

        if (instance == null) return;
        lock (instance.RuntimeLock)
        {
            instance._isGameBound = false;
            instance._hadUiDetachedSinceGameSet = false;
        }
        instance.ApplyActiveGameId("*");
    }

    public override IBinder? OnBind(Intent? intent)
    {
        TouchActivity();
        lock (RuntimeLock)
        {
            _isGameBound = true;
            _hadUiDetachedSinceGameSet = false;
        }
        string? resolvedGame = ResolveGameIdFromIntent(intent);
        if (!string.IsNullOrWhiteSpace(resolvedGame))
        {
            ApplyActiveGameId(resolvedGame);
        }
        return _binder;
    }

    public override bool OnUnbind(Intent? intent)
    {
        lock (RuntimeLock)
        {
            _isGameBound = false;
            _hadUiDetachedSinceGameSet = false;
        }
        ApplyActiveGameId("*");
        return true;
    }

    public override void OnRebind(Intent? intent)
    {
        base.OnRebind(intent);
        lock (RuntimeLock)
        {
            _isGameBound = true;
            _hadUiDetachedSinceGameSet = false;
        }
        string? resolvedGame = ResolveGameIdFromIntent(intent);
        if (!string.IsNullOrWhiteSpace(resolvedGame))
        {
            ApplyActiveGameId(resolvedGame);
        }
    }

    private static string? ResolveGameIdFromIntent(Intent? intent)
    {
        if (intent == null) return null;

        string? explicitGame = intent.GetStringExtra(LoomIpcContract.ExtraGameId)?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitGame))
            return explicitGame;

        string? pkg = intent.GetStringExtra(LoomIpcContract.ExtraPackageName)?.Trim();
        if (string.IsNullOrWhiteSpace(pkg))
            return null;

        return pkg.ToLowerInvariant() switch
        {
            "com.lvonasek.csvr" => "standalone-CSVR",
            "com.drbeef.lambda1vr" => "standalone-Lambda1VR",
            "com.drbeef.doom3quest" => "standalone-Doom3Quest",
            "com.drbeef.jkxr" => "standalone-JKXR",
            "com.drbeef.preyvr" => "standalone-PreyVR",
            "com.qcxr.qcxr" or "net.kdt.pojavlaunch.fire" => "standalone-QuestCraft",
            _ => pkg
        };
    }

    private void ApplyActiveGameId(string? gameId)
    {
        if (_host != null)
        {
            _host.ApplyActiveGameId(gameId, LoadConfig());
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        TouchActivity();
        if (!_isForegroundPromoted)
        {
            var bootCfg = LoadConfig();
            PromoteToForeground(_hasActiveMediaProjection
                ? "Loom.Lite + Audio-to-Haptics active"
                : $"Loom.Lite active ({bootCfg.DspNormalFrequencyHz}/{bootCfg.DspCombatFrequencyHz} Hz)");
        }

        string? action = intent?.Action;
        switch (action)
        {
            case LoomIpcContract.ActionKillSwitch:
                _host?.TriggerEmergencyKillSwitch();
                UpdateNotification("Haptics stopped");
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionPairingAccept:
                // The UI reuses the gameId extra to carry the number picked from the three options.
                _pairingServer?.ResolveChoice(intent?.GetStringExtra(LoomIpcContract.ExtraGameId));
                break;

            case LoomIpcContract.ActionPairingReject:
                _pairingServer?.ResolvePending(false);
                break;

            case LoomIpcContract.ActionResetKillSwitch:
                _host?.ResetKillSwitch();
                var resetCfg = LoadConfig();
                UpdateNotification(_hasActiveMediaProjection
                    ? "Loom.Lite + Audio-to-Haptics active"
                    : $"Loom.Lite active ({resetCfg.DspNormalFrequencyHz}/{resetCfg.DspCombatFrequencyHz} Hz)");
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionReloadConfig:
                ReloadConfigAndBridges();
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionUpdateTrueGearIntensity:
                lock (RuntimeLock)
                {
                    if (_trueGearBleBridge != null)
                    {
                        var cfg = LoadConfig();
                        _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                        _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                    }
                }
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionUpdateBhapticsIntensity:
                lock (RuntimeLock)
                {
                    var cfg = LoadConfig();
                    if (_bleBridge != null) _bleBridge.IntensityPct = cfg.BhapticsVestIntensityPct;
                    if (_tactosyLeftBridge != null) _tactosyLeftBridge.IntensityPct = cfg.BhapticsTactosyIntensityPct;
                    if (_tactosyRightBridge != null) _tactosyRightBridge.IntensityPct = cfg.BhapticsTactosyIntensityPct;
                }
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionScanBle:
                lock (RuntimeLock)
                {
                    StopAllBhapticsScansLocked();
                    _discoveredBle.Clear();
                    var scannerBridge = _bleBridge ?? _tactosyLeftBridge ?? _tactosyRightBridge;
                    if (scannerBridge == null)
                    {
                        var cfg = LoadConfig();
                        if (cfg.BhapticsTactosyEnabled)
                        {
                            _tactosyLeftBridge = CreateBhapticsBridge(string.Empty, BhapticsDeviceModel.TactosyArmLeft, cfg.BhapticsTactosyIntensityPct);
                            _host?.RegisterBridge(_tactosyLeftBridge);
                            scannerBridge = _tactosyLeftBridge;
                        }
                        else
                        {
                            _bleBridge = CreateBhapticsBridge(string.Empty, cfg.BhapticsModel, cfg.BhapticsVestIntensityPct);
                            _host?.RegisterBridge(_bleBridge);
                            scannerBridge = _bleBridge;
                        }
                    }
                    scannerBridge.StartScan();
                }
                WakeStatusTimerToActive();
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionConnectBle:
                string? addr = intent?.GetStringExtra(LoomIpcContract.ExtraBleAddress);
                string? discoveredName = null;
                lock (RuntimeLock)
                {
                    StopAllBhapticsScansLocked();
                    if (!string.IsNullOrWhiteSpace(addr))
                    {
                        discoveredName = _discoveredBle.FirstOrDefault(d =>
                            string.Equals(d.Address, addr, StringComparison.OrdinalIgnoreCase))?.Name;
                    }
                }
                if (!string.IsNullOrWhiteSpace(addr))
                {
                    var cfg = LoadConfig();
                    cfg.BhapticsBleAddress = addr;
                    cfg.BhapticsBleEnabled = true;

                    var detectedModel = BhapticsBlePacketEncoder.DetectModelFromDeviceName(discoveredName);
                    if (detectedModel is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16)
                    {
                        cfg.BhapticsModel = detectedModel.Value;
                    }
                    else
                    {
                        string? explicitModel = intent?.GetStringExtra(LoomIpcContract.ExtraBhapticsModel);
                        if (Enum.TryParse<BhapticsDeviceModel>(explicitModel, ignoreCase: true, out var parsed) &&
                            parsed is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16)
                        {
                            cfg.BhapticsModel = parsed;
                        }
                    }

                    SaveConfig(cfg);
                    ReloadConfigAndBridges();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionConnectTactosyLeft:
                lock (RuntimeLock) { StopAllBhapticsScansLocked(); }
                string? leftAddr = intent?.GetStringExtra(LoomIpcContract.ExtraBleAddress);
                if (!string.IsNullOrWhiteSpace(leftAddr))
                {
                    var cfg = LoadConfig();
                    cfg.BhapticsTactosyLeftAddress = leftAddr;
                    cfg.BhapticsTactosyEnabled = true;
                    SaveConfig(cfg);
                    ReloadConfigAndBridges();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionConnectTactosyRight:
                lock (RuntimeLock) { StopAllBhapticsScansLocked(); }
                string? rightAddr = intent?.GetStringExtra(LoomIpcContract.ExtraBleAddress);
                if (!string.IsNullOrWhiteSpace(rightAddr))
                {
                    var cfg = LoadConfig();
                    cfg.BhapticsTactosyRightAddress = rightAddr;
                    cfg.BhapticsTactosyEnabled = true;
                    SaveConfig(cfg);
                    ReloadConfigAndBridges();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionTestTactosyArms:
                _host?.TriggerTestTactosyArms();
                break;

            case LoomIpcContract.ActionScanTrueGearBle:
                lock (RuntimeLock)
                {
                    var cfg = LoadConfig();
                    if (!cfg.TrueGearBleAutoConnect)
                    {
                        cfg.TrueGearBleAutoConnect = true;
                        SaveConfig(cfg);
                    }
                    _trueGearReleasedCached = false;
                    if (_trueGearBleBridge == null)
                    {
                        _trueGearBleBridge = CreateTrueGearBleBridge(cfg);
                        _host?.RegisterBridge(_trueGearBleBridge);
                    }
                    _trueGearBleBridge.StartScan(autoConnect: true, forceRestart: true);
                }
                WakeStatusTimerToActive();
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionDisconnectTrueGearBle:
                lock (RuntimeLock)
                {
                    _trueGearBleBridge?.Disconnect();
                    _trueGearReleasedCached = true;
                }
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionTestTrueGearVibro:
                lock (RuntimeLock)
                {
                    if (_trueGearBleBridge != null && _host?.Engine?.Safety.IsKillSwitchActive != true)
                    {
                        var cfg = LoadConfig();
                        _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                        _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                        _trueGearBleBridge.SendTestVibration();
                    }
                }
                break;

            case LoomIpcContract.ActionTestTrueGearEms:
                bool shouldBroadcastEmsStatus = false;
                lock (RuntimeLock)
                {
                    var engine = _host?.Engine;
                    if (_trueGearBleBridge != null && engine != null && !engine.Safety.IsKillSwitchActive)
                    {
                        var cfg = LoadConfig();
                        _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                        _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                        ushort endMs = (ushort)Math.Clamp(120 + (cfg.TrueGearEmsIntensityPct * 130) / 100, 120, 250);
                        var requested = new EmsFrameParameters(cfg.EmsMaxCurrentMa, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true);
                        shouldBroadcastEmsStatus = true;
                        if (engine.Safety.TryValidateManualEmsTest(ref requested, endMs))
                        {
                            _trueGearBleBridge.SendTestEmsBothArms(requested);
                        }
                    }
                }
                if (shouldBroadcastEmsStatus)
                {
                    BroadcastStatusIfUiAttached();
                }
                break;

            case LoomIpcContract.ActionTestPulse:
                _host?.TriggerTestPulse();
                break;

            case LoomIpcContract.ActionClearPacketHistory:
                _host?.ClearPacketHistoryOnDisk();
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionStartAudioCapture:
                StartAudioCaptureFromIntent(intent);
                WakeStatusTimerToActive();
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionStopAudioCapture:
                StopAudioCaptureInternal(downgradeForeground: true);
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionUpdateAudioSettings:
                ApplyAudioSettingsLive();
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionStopService:
                return StopServiceNow("Background service stopped from the app");

            case LoomIpcContract.ActionUiAttached:
                _uiAttached = true;
                TouchActivity();
                _host?.SetLiveVestPreviewEnabled(true);
                lock (_statusBroadcastLock)
                {
                    _lastBroadcastJson = null;
                }
                SetStatusTimerInterval(UiStatusActiveIntervalMs, dueTimeMs: UiStatusActiveIntervalMs);
                bool shouldClearStaleUnboundGame = false;
                lock (RuntimeLock)
                {
                    TryAutoConnectTrueGearLocked();
                    TryConnectDisconnectedBhapticsFromSystemBluetoothLocked();
                    string currentActive = _host?.ActiveGameId ?? "*";
                    if (!_isGameBound && _hadUiDetachedSinceGameSet &&
                        !string.Equals(currentActive, "*", StringComparison.Ordinal))
                    {
                        long lastTicks = Volatile.Read(ref _lastGamePacketTicks);
                        double elapsedSincePacketMs = lastTicks == 0
                            ? double.MaxValue
                            : (Stopwatch.GetTimestamp() - lastTicks) * 1000.0 / Stopwatch.Frequency;
                        if (elapsedSincePacketMs >= 2500.0)
                        {
                            _hadUiDetachedSinceGameSet = false;
                            shouldClearStaleUnboundGame = true;
                        }
                    }
                }
                if (shouldClearStaleUnboundGame)
                {
                    ApplyActiveGameId("*");
                }
                BroadcastStatus(force: true);
                break;

            case LoomIpcContract.ActionUiDetached:
                _uiAttached = false;
                TouchActivity();
                _host?.SetLiveVestPreviewEnabled(false);
                SetStatusTimerInterval(Timeout.Infinite, dueTimeMs: Timeout.Infinite);
                lock (_statusBroadcastLock)
                {
                    _lastBroadcastJson = null;
                }
                lock (RuntimeLock)
                {
                    StopAllBhapticsScansLocked();
                    string currentActive = _host?.ActiveGameId ?? "*";
                    if (!_isGameBound && !string.Equals(currentActive, "*", StringComparison.Ordinal))
                    {
                        _hadUiDetachedSinceGameSet = true;
                    }
                }
                break;

            case LoomIpcContract.ActionSetActiveGame:
                lock (RuntimeLock)
                {
                    _hadUiDetachedSinceGameSet = false;
                }
                ApplyActiveGameId(intent?.GetStringExtra(LoomIpcContract.ExtraGameId));
                break;

            case LoomIpcContract.ActionRequestStatus:
            case LoomIpcContract.ActionStartEngine:
            default:
                lock (RuntimeLock)
                {
                    TryAutoConnectTrueGearLocked();
                    TryConnectDisconnectedBhapticsFromSystemBluetoothLocked();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;
        }

        return StartCommandResult.Sticky;
    }

    private void InitializeRuntimeFromConfig()
    {
        if (_host == null) return;
        var cfg = LoadConfig();
        _host.Initialize(cfg);
        lock (RuntimeLock)
        {
            ApplyBleBridgesLocked(cfg);
        }
        SyncRelayFeatures(cfg);
    }

    /// <summary>Starts/stops the LAN beacon + pairing channel depending on the configured PC-link state.</summary>
    private void SyncRelayFeatures(PlayerConfig cfg)
    {
        try
        {
            string bind = (cfg.IngressBindAddress ?? string.Empty).Trim();
            bool lanOn = cfg.PhoneRelayMode && (bind is "0.0.0.0" or "::");
            string key = cfg.IngressAccessKey?.Trim() ?? string.Empty;
            // The PC relay may only reach the pairing/control channel while the user opted into the PC link.
            lock (_relayFeaturesLock)
            {
                _relayAccessKey = cfg.PhoneRelayMode ? key : null;
                if (lanOn && !_relayLanOn)
                {
                    _pairingServer = new RelayPairingServer(OnRelayKeyEstablished, () => BroadcastStatusIfUiAttached(force: true),
                        TouchActivity, () => _relayAccessKey, OnRelayReleaseVest, BuildRelayTelemetry);
                    _pairingServer.Start();
                    _beacon = new RelayBeaconBroadcaster(ResolveBeaconId(), ResolveBeaconName());
                    _beacon.SetHasKey(key.Length > 0);
                    _beacon.Start();
                    _relayLanOn = true;
                }
                else if (!lanOn && _relayLanOn)
                {
                    _pairingServer?.Dispose();
                    _pairingServer = null;
                    _beacon?.Dispose();
                    _beacon = null;
                    _relayLanOn = false;
                }
                else if (lanOn)
                {
                    _beacon?.SetHasKey(key.Length > 0);
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>Pairing accepted on the phone: persist the exchanged key and rebind the LAN ingresses (TrueGear, bHaptics, LH UDP) with it.</summary>
    private void OnRelayKeyEstablished(string key)
    {
        try
        {
            PlayerConfig cfg;
            lock (RuntimeLock)
            {
                cfg = LoadConfig();
                cfg.PhoneRelayMode = true;
                cfg.IngressAccessKey = key;
                SaveConfig(cfg);
            }
            _host?.ReloadConfig(cfg);
            lock (_relayFeaturesLock)
            {
                _relayAccessKey = key;
                _beacon?.SetHasKey(true);
                _beacon?.SendNow();
            }
            BroadcastStatusIfUiAttached(force: true);
        }
        catch
        {
        }
    }

    private Dictionary<string, object?>? BuildRelayTelemetry()
    {
        try
        {
            bool connected, scanning, released;
            int battery, idle;
            lock (RuntimeLock)
            {
                var cfg = LoadConfig();
                connected = _trueGearBleBridge?.IsConnected ?? false;
                scanning = _trueGearBleBridge?.IsScanning ?? false;
                battery = _trueGearBleBridge?.BatteryLevelPct ?? 0;
                released = !cfg.TrueGearBleAutoConnect;
                idle = cfg.IdleStopMinutes;
            }
            string version = "?";
            try { version = PackageManager?.GetPackageInfo(PackageName, 0)?.VersionName ?? "?"; } catch { }
            return new Dictionary<string, object?>
            {
                ["phoneVersion"] = version,
                ["vestConnected"] = connected,
                ["vestScanning"] = scanning,
                ["batteryPct"] = battery,
                ["releasedToPc"] = released,
                ["idleStopMinutes"] = idle
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>PC relay asked (authenticated over the control channel) to take the vest: disconnect + disable auto-connect.</summary>
    private void OnRelayReleaseVest()
    {
        try
        {
            lock (RuntimeLock)
            {
                var cfg = LoadConfig();
                cfg.TrueGearBleAutoConnect = false;
                SaveConfig(cfg);
                _trueGearBleBridge?.Disconnect();
                _trueGearReleasedCached = true;
            }
            BroadcastStatusIfUiAttached(force: true);
        }
        catch
        {
        }
    }

    private string ResolveBeaconId()
    {
        try
        {
            string? androidId = global::Android.Provider.Settings.Secure.GetString(ContentResolver, global::Android.Provider.Settings.Secure.AndroidId);
            if (!string.IsNullOrWhiteSpace(androidId)) return androidId!.ToLowerInvariant();
        }
        catch
        {
        }
        return "lhphone-" + Guid.NewGuid().ToString("N")[..12];
    }

    private static string ResolveBeaconName()
    {
        try
        {
            string manufacturer = global::Android.OS.Build.Manufacturer ?? string.Empty;
            string model = global::Android.OS.Build.Model ?? "Android";
            return string.IsNullOrWhiteSpace(manufacturer) || model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase)
                ? model
                : $"{manufacturer} {model}";
        }
        catch
        {
            return "Android";
        }
    }

    private void StopRelayFeatures()
    {
        lock (_relayFeaturesLock)
        {
            _pairingServer?.Dispose();
            _pairingServer = null;
            _beacon?.Dispose();
            _beacon = null;
            _relayLanOn = false;
        }
    }

    private void ReloadConfigAndBridges()
    {
        if (_host == null) return;
        PlayerConfig cfg = LoadConfig();

        lock (RuntimeLock)
        {
            if (_host.Engine == null)
            {
                InitializeRuntimeFromConfig();
                return;
            }

            _currentAudioModeName = cfg.AudioToHapticsMode;
            _currentAudioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
            _host.ReloadConfig(cfg);
            if (!_host.Engine.Safety.GetStats().KillSwitchActive && !_hasActiveMediaProjection)
            {
                UpdateNotification($"Loom.Lite active ({_host.Engine.Clock.NormalFrequencyHz}/{_host.Engine.Clock.CombatFrequencyHz} Hz)");
            }

            ApplyBleBridgesLocked(cfg);
            SyncRelayFeatures(cfg);
        }

        lock (_athSync)
        {
            if (_athCapturer != null)
            {
                if (!cfg.AudioToHapticsEnabled)
                {
                    StopAudioCaptureInternal(downgradeForeground: true);
                }
                else
                {
                    _athCapturer.UpdateSettings(LoomRuntimeHost.BuildAthSettings(cfg));
                }
            }
        }
    }

    private void ApplyBleBridgesLocked(PlayerConfig cfg)
    {
        if (_host == null) return;

        _trueGearReleasedCached = !cfg.TrueGearBleAutoConnect;
        _configuredBhapticsModel = cfg.BhapticsModel;
        SyncBhapticsBridge(ref _bleBridge, cfg.BhapticsBleEnabled, cfg.BhapticsBleAddress, cfg.BhapticsModel, cfg.BhapticsVestIntensityPct);
        SyncBhapticsBridge(ref _tactosyLeftBridge, cfg.BhapticsTactosyEnabled, cfg.BhapticsTactosyLeftAddress, BhapticsDeviceModel.TactosyArmLeft, cfg.BhapticsTactosyIntensityPct);
        SyncBhapticsBridge(ref _tactosyRightBridge, cfg.BhapticsTactosyEnabled, cfg.BhapticsTactosyRightAddress, BhapticsDeviceModel.TactosyArmRight, cfg.BhapticsTactosyIntensityPct);

        if (cfg.TrueGearBleEnabled)
        {
            if (_trueGearBleBridge == null)
            {
                _trueGearBleBridge = CreateTrueGearBleBridge(cfg);
                _trueGearBleBridge.Initialize(autoConnect: cfg.TrueGearBleAutoConnect);
                _host.RegisterBridge(_trueGearBleBridge);
            }
            else
            {
                _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                if (cfg.TrueGearBleAutoConnect && !_trueGearBleBridge.IsConnected)
                {
                    _trueGearBleBridge.TryConnectFromSystemBluetooth();
                }
            }
        }
        else if (_trueGearBleBridge != null)
        {
            _host.UnregisterBridge(_trueGearBleBridge);
            _trueGearBleBridge.Dispose();
            _trueGearBleBridge = null;
        }
    }

    private void TryAutoConnectTrueGearLocked()
    {
        var cfg = LoadConfig();
        if (!cfg.TrueGearBleEnabled || !cfg.TrueGearBleAutoConnect) return;
        if (_trueGearBleBridge is { IsConnected: false, IsScanning: false })
        {
            _trueGearBleBridge.TryConnectFromSystemBluetooth();
        }
    }

    private void TryConnectDisconnectedBhapticsFromSystemBluetoothLocked()
    {
        if (_bleBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_bleBridge.TargetDeviceAddress))
            _bleBridge.TryConnectFromSystemBluetooth();
        if (_tactosyLeftBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_tactosyLeftBridge.TargetDeviceAddress))
            _tactosyLeftBridge.TryConnectFromSystemBluetooth();
        if (_tactosyRightBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_tactosyRightBridge.TargetDeviceAddress))
            _tactosyRightBridge.TryConnectFromSystemBluetooth();
    }

    private void SyncBhapticsBridge(
        ref AndroidBhapticsBleBridge? bridge,
        bool enabled,
        string address,
        BhapticsDeviceModel model,
        byte intensityPct)
    {
        if (_host == null) return;
        string normalizedAddr = address?.Trim() ?? string.Empty;

        if (!enabled)
        {
            if (bridge != null)
            {
                _host.UnregisterBridge(bridge);
                bridge.Dispose();
                bridge = null;
            }
            return;
        }

        if (bridge != null &&
            bridge.DeviceModel == model &&
            string.Equals(bridge.TargetDeviceAddress, normalizedAddr, StringComparison.OrdinalIgnoreCase))
        {
            bridge.IntensityPct = intensityPct;
            if (!bridge.IsConnected && !string.IsNullOrWhiteSpace(normalizedAddr))
            {
                if (!bridge.TryConnectFromSystemBluetooth())
                    bridge.Initialize();
            }
            return;
        }

        if (bridge != null)
        {
            _host.UnregisterBridge(bridge);
            bridge.Dispose();
            bridge = null;
        }

        bridge = CreateBhapticsBridge(normalizedAddr, model, intensityPct);
        if (!string.IsNullOrWhiteSpace(normalizedAddr))
        {
            if (!bridge.TryConnectFromSystemBluetooth())
                bridge.Initialize();
        }
        _host.RegisterBridge(bridge);
    }

    private void StopAllBhapticsScansLocked()
    {
        _bleBridge?.StopScan();
        _tactosyLeftBridge?.StopScan();
        _tactosyRightBridge?.StopScan();
    }

    private AndroidBhapticsBleBridge CreateBhapticsBridge(string address, BhapticsDeviceModel model, byte intensityPct)
    {
        var bridge = new AndroidBhapticsBleBridge(this, address, model)
        {
            IntensityPct = intensityPct
        };
        bridge.DeviceDiscovered += dev =>
        {
            bool shouldBroadcastNow = false;
            lock (RuntimeLock)
            {
                int existingIdx = _discoveredBle.FindIndex(d =>
                    string.Equals(d.Address, dev.Address, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    var prev = _discoveredBle[existingIdx];
                    bool nameChanged = !string.Equals(prev.Name, dev.Name, StringComparison.Ordinal);
                    bool rssiChanged = Math.Abs(prev.Rssi - dev.Rssi) >= 4;
                    if (nameChanged || rssiChanged)
                    {
                        _discoveredBle[existingIdx] = dev;
                        shouldBroadcastNow = nameChanged;
                    }
                }
                else
                {
                    _discoveredBle.Add(dev);
                    shouldBroadcastNow = true;
                }
            }

            if (shouldBroadcastNow && _uiAttached)
            {
                long nowMs = System.Environment.TickCount64;
                if (nowMs - Interlocked.Read(ref _lastDiscoveryBroadcastTickMs) >= BleDiscoveryBroadcastMinIntervalMs)
                {
                    Interlocked.Exchange(ref _lastDiscoveryBroadcastTickMs, nowMs);
                    BroadcastStatusIfUiAttached();
                }
            }
        };
        bridge.ConnectionStateChanged += _ => BroadcastStatusIfUiAttached();
        bridge.BatteryLevelChanged += _ => BroadcastStatusIfUiAttached();
        bridge.ScanStateChanged += _ => BroadcastStatusIfUiAttached();
        return bridge;
    }

    private AndroidTrueGearBleBridge CreateTrueGearBleBridge(PlayerConfig cfg)
    {
        var bridge = new AndroidTrueGearBleBridge(this)
        {
            VestIntensityPct = cfg.TrueGearVestIntensityPct,
            EmsIntensityPct = cfg.TrueGearEmsIntensityPct
        };
        bridge.ConnectionStateChanged += _ =>
        {
            _lastTrueGearTelemetryUiSig = null;
            BroadcastStatusIfUiAttached();
        };
        bridge.ScanStateChanged += _ => BroadcastStatusIfUiAttached();
        bridge.TelemetryReceived += tel =>
        {
            if (!_uiAttached) return;
            var sig = (tel.MainBatteryPct, tel.LeftArmEmsConnected, tel.LeftArmBatteryPct, tel.RightArmEmsConnected, tel.RightArmBatteryPct);
            if (_lastTrueGearTelemetryUiSig == sig) return;
            _lastTrueGearTelemetryUiSig = sig;
            BroadcastStatusIfUiAttached();
        };
        return bridge;
    }

    private void StartAudioCaptureFromIntent(Intent? intent)
    {
        if (intent == null || _host == null) return;

        LoomLiteEngine? engineSnapshot = _host.Engine;
        if (engineSnapshot == null) return;

        int resultCode = intent.GetIntExtra(LoomIpcContract.ExtraProjectionResultCode, (int)Result.Canceled);
        Intent? projectionData = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? intent.GetParcelableExtra(LoomIpcContract.ExtraProjectionData, Java.Lang.Class.FromType(typeof(Intent))) as Intent
            : intent.GetParcelableExtra(LoomIpcContract.ExtraProjectionData) as Intent;

        if (resultCode != (int)Result.Ok || projectionData == null)
        {
            _host.SetExternalError("Audio-to-Haptics: missing valid MediaProjection consent.");
            return;
        }

        lock (_athSync)
        {
            StopAudioCaptureInternal(downgradeForeground: false);

            try
            {
                _hasActiveMediaProjection = true;
                PromoteToForeground("Loom.Lite + Audio-to-Haptics active");

                var mpm = GetSystemService(MediaProjectionService) as MediaProjectionManager;
                var projection = mpm?.GetMediaProjection(resultCode, projectionData);
                if (projection == null)
                {
                    throw new InvalidOperationException("Android returned a null MediaProjection instance.");
                }

                var callback = new AthProjectionCallback(this);
                projection.RegisterCallback(callback, new Handler(Looper.MainLooper!));

                _mediaProjection = projection;
                _projectionCallback = callback;

                var cfg = LoadConfig();
                cfg.AudioToHapticsEnabled = true;
                _currentAudioModeName = cfg.AudioToHapticsMode;
                _currentAudioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
                _host.ResetAthPacketsPerSec();
                var settings = LoomRuntimeHost.BuildAthSettings(cfg);

                _athCapturer = new AndroidAudioPlaybackCapturer(engineSnapshot, projection, in settings);
                _host.ClearExternalError();
                _athTelemetryTimer?.Change(1000, 1000);
            }
            catch (Exception ex)
            {
                _host.SetExternalError($"Audio-to-Haptics: {ex.Message}");
                StopAudioCaptureInternal(downgradeForeground: true);
            }
        }
    }

    private void HandleProjectionStoppedBySystem()
    {
        StopAudioCaptureInternal(downgradeForeground: true);
        BroadcastStatusIfUiAttached();
    }

    private void StopAudioCaptureInternal(bool downgradeForeground)
    {
        _athTelemetryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        _host?.ResetAthPacketsPerSec();

        AndroidAudioPlaybackCapturer? capturer;
        MediaProjection? projection;
        MediaProjection.Callback? callback;

        lock (_athSync)
        {
            capturer = _athCapturer;
            projection = _mediaProjection;
            callback = _projectionCallback;

            _athCapturer = null;
            _mediaProjection = null;
            _projectionCallback = null;
            _hasActiveMediaProjection = false;
        }

        try { capturer?.Dispose(); } catch { }

        if (projection != null)
        {
            if (callback != null)
            {
                try { projection.UnregisterCallback(callback); } catch { }
                try { callback.Dispose(); } catch { }
            }
            try { projection.Stop(); } catch { }
            try { projection.Dispose(); } catch { }
        }

        if (downgradeForeground)
        {
            try
            {
                int normalHz = _host?.Engine?.Clock.NormalFrequencyHz ?? AdaptiveLoomClock.DefaultNormalFrequencyHz;
                int combatHz = _host?.Engine?.Clock.CombatFrequencyHz ?? AdaptiveLoomClock.DefaultCombatFrequencyHz;
                PromoteToForeground($"Loom.Lite active ({normalHz}/{combatHz} Hz)");
            }
            catch
            {
            }
        }
    }

    private void ApplyAudioSettingsLive()
    {
        var cfg = LoadConfig();
        _currentAudioModeName = cfg.AudioToHapticsMode;
        _currentAudioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
        lock (_athSync)
        {
            if (_athCapturer == null) return;
            if (!cfg.AudioToHapticsEnabled)
            {
                StopAudioCaptureInternal(downgradeForeground: true);
            }
            else
            {
                _athCapturer.UpdateSettings(LoomRuntimeHost.BuildAthSettings(cfg));
            }
        }
    }

    private void OnPacketEnqueued(string? sourceKey)
    {
        TouchActivity();
        if (!string.Equals(sourceKey, AudioToHapticsProcessor.AudioSourceKey, StringComparison.Ordinal))
        {
            Volatile.Write(ref _lastGamePacketTicks, Stopwatch.GetTimestamp());
            _athCapturer?.NotifyExternalTelemetry();
        }

        if (_uiAttached && _currentStatusTimerIntervalMs != UiStatusActiveIntervalMs)
        {
            WakeStatusTimerToActive();
        }
    }

    private void SetStatusTimerInterval(int periodMs, int? dueTimeMs = null)
    {
        lock (_statusBroadcastLock)
        {
            if (_currentStatusTimerIntervalMs == periodMs) return;
            _currentStatusTimerIntervalMs = periodMs;
            int due = dueTimeMs ?? periodMs;
            try { _statusTimer?.Change(due, periodMs); } catch { }
        }
    }

    private void WakeStatusTimerToActive()
    {
        if (!_uiAttached) return;
        SetStatusTimerInterval(UiStatusActiveIntervalMs, dueTimeMs: 40);
    }

    private void BroadcastStatusIfUiAttached(bool force = false)
    {
        if (!_uiAttached) return;
        BroadcastStatus(force);
    }

    private RuntimeAthSnapshot ReadAthSnapshot(out int total, out int front, out int back)
    {
        total = 0;
        front = 0;
        back = 0;
        lock (_athSync)
        {
            if (_athCapturer is not { IsCapturing: true } cap)
                return default;

            (total, front, back) = cap.ConsumeTelemetryCounters();
            return new RuntimeAthSnapshot(
                IsCapturing: true,
                IsAutoPausedByMod: cap.IsAutoPausedByMod,
                PeakLevel: cap.CurrentPeakLevel,
                FrontLevel: cap.CurrentFrontLevel,
                BackLevel: cap.CurrentBackLevel,
                SubLevel: cap.CurrentSubLevel,
                BassLevel: cap.CurrentBassLevel,
                MidLevel: cap.CurrentMidLevel,
                HiLevel: cap.CurrentHiLevel,
                EffectiveGain: cap.CurrentEffectiveGain,
                LastRmsLeft: cap.LastRmsLeft,
                LastRmsRight: cap.LastRmsRight);
        }
    }

    private void RecordAthTelemetrySample()
    {
        if (_host == null) return;
        var ath = ReadAthSnapshot(out int total, out int front, out int back);
        if (!ath.IsCapturing) return;

        bool tgConnected;
        byte tgPower;
        lock (RuntimeLock)
        {
            tgConnected = _trueGearBleBridge?.IsConnected ?? false;
            tgPower = _trueGearBleBridge?.LastSentVibroIntensity ?? 0;
        }

        _host.RecordAthTelemetrySample(
            in ath,
            total,
            front,
            back,
            _currentAudioModeName,
            _currentAudioAutoGainControl,
            tgConnected,
            tgPower);
    }

    private void BroadcastStatus(bool force = false)
    {
        if (!_uiAttached || _host == null) return;

        try
        {
            RuntimeAthSnapshot ath;
            lock (_athSync)
            {
                ath = new RuntimeAthSnapshot(
                    IsCapturing: _athCapturer?.IsCapturing ?? false,
                    IsAutoPausedByMod: _athCapturer?.IsAutoPausedByMod ?? false,
                    PeakLevel: _athCapturer?.CurrentPeakLevel ?? 0f,
                    FrontLevel: _athCapturer?.CurrentFrontLevel ?? 0f,
                    BackLevel: _athCapturer?.CurrentBackLevel ?? 0f,
                    SubLevel: _athCapturer?.CurrentSubLevel ?? 0f,
                    BassLevel: _athCapturer?.CurrentBassLevel ?? 0f,
                    MidLevel: _athCapturer?.CurrentMidLevel ?? 0f,
                    HiLevel: _athCapturer?.CurrentHiLevel ?? 0f,
                    EffectiveGain: _athCapturer?.CurrentEffectiveGain ?? 1.0f,
                    LastRmsLeft: _athCapturer?.LastRmsLeft ?? 0f,
                    LastRmsRight: _athCapturer?.LastRmsRight ?? 0f);
            }

            RuntimeHardwareStatusSnapshot hardware;
            lock (RuntimeLock)
            {
                bool bleScanning = (_bleBridge?.IsScanning ?? false)
                                || (_tactosyLeftBridge?.IsScanning ?? false)
                                || (_tactosyRightBridge?.IsScanning ?? false);
                bool trueGearScanning = _trueGearBleBridge?.IsScanning ?? false;

                hardware = new RuntimeHardwareStatusSnapshot
                {
                    BleConnected = _bleBridge?.IsConnected ?? false,
                    BleScanning = bleScanning,
                    BleBatteryPct = _bleBridge?.BatteryLevelPct ?? 0,
                    BleHasBattery = _bleBridge?.HasBatteryReading ?? false,
                    BhapticsModel = _bleBridge?.DeviceModel ?? _configuredBhapticsModel,
                    TactosyLeftConnected = _tactosyLeftBridge?.IsConnected ?? false,
                    TactosyLeftBatteryPct = _tactosyLeftBridge?.BatteryLevelPct ?? 0,
                    TactosyLeftHasBattery = _tactosyLeftBridge?.HasBatteryReading ?? false,
                    TactosyRightConnected = _tactosyRightBridge?.IsConnected ?? false,
                    TactosyRightBatteryPct = _tactosyRightBridge?.BatteryLevelPct ?? 0,
                    TactosyRightHasBattery = _tactosyRightBridge?.HasBatteryReading ?? false,
                    TrueGearConnected = _trueGearBleBridge?.IsConnected ?? false,
                    TrueGearScanning = trueGearScanning,
                    TrueGearBatteryPct = _trueGearBleBridge?.BatteryLevelPct ?? 0,
                    TrueGearLastPower = _trueGearBleBridge?.LastSentVibroIntensity ?? 0,
                    TrueGearLeftArmEmsConnected = _trueGearBleBridge?.LastTelemetry?.LeftArmEmsConnected ?? false,
                    TrueGearLeftArmEmsBatteryPct = _trueGearBleBridge?.LastTelemetry?.LeftArmBatteryPct ?? 0,
                    TrueGearRightArmEmsConnected = _trueGearBleBridge?.LastTelemetry?.RightArmEmsConnected ?? false,
                    TrueGearRightArmEmsBatteryPct = _trueGearBleBridge?.LastTelemetry?.RightArmBatteryPct ?? 0,
                    DiscoveredBleDevices = _discoveredBle.ToList()
                };
            }

            var dto = _host.BuildStatusDto(
                includeLivePreview: _uiAttached,
                in ath,
                _currentAudioAutoGainControl,
                hardware,
                out bool isLiveActive);

            RelayPairingServer? pairingServer = _pairingServer;
            if (pairingServer != null && pairingServer.TryGetPrompt(out string[] pairingOptions, out string pairingClient, out string pairingRemote))
            {
                dto.PairingPending = true;
                dto.PairingOptions = new List<string>(pairingOptions);
                dto.PairingClient = pairingClient;
                dto.PairingRemote = pairingRemote;
            }
            dto.IngressAccessKey = _relayAccessKey;
            dto.TrueGearReleased = _trueGearReleasedCached;

            if (_uiAttached)
            {
                SetStatusTimerInterval(isLiveActive ? UiStatusActiveIntervalMs : UiStatusIdleIntervalMs);
            }

            string json = dto.ToJson();
            lock (_statusBroadcastLock)
            {
                // Heartbeat: the UI marks the service offline after 2.5 s without a status
                // broadcast, so resend even an unchanged snapshot at least once per second.
                long nowTicks = Stopwatch.GetTimestamp();
                double sinceLastMs = _lastStatusBroadcastTicks == 0
                    ? double.MaxValue
                    : (nowTicks - _lastStatusBroadcastTicks) * 1000.0 / Stopwatch.Frequency;
                if (!force && string.Equals(json, _lastBroadcastJson, StringComparison.Ordinal) && sinceLastMs < 1000.0)
                {
                    return;
                }
                _lastBroadcastJson = json;
                _lastStatusBroadcastTicks = nowTicks;
            }

            var intent = new Intent(LoomIpcContract.ActionStatusBroadcast);
            intent.SetPackage(PackageName);
            intent.PutExtra(LoomIpcContract.ExtraStatusJson, json);
            SendBroadcast(intent);
        }
        catch
        {
        }
    }

    private void PromoteToForeground(string text)
    {
        bool hasProjection = _hasActiveMediaProjection;
        ForegroundService? desiredFgType = null;

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            bool hasBtConnect = CheckSelfPermission(global::Android.Manifest.Permission.BluetoothConnect) == Permission.Granted;
            desiredFgType = (hasBtConnect, hasProjection) switch
            {
                (true, true) => ForegroundService.TypeConnectedDevice | ForegroundService.TypeMediaProjection,
                (true, false) => ForegroundService.TypeConnectedDevice,
                (false, true) => ForegroundService.TypeMediaProjection,
                (false, false) => ForegroundService.TypeSpecialUse
            };
        }
        else if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            desiredFgType = hasProjection
                ? ForegroundService.TypeConnectedDevice | ForegroundService.TypeMediaProjection
                : ForegroundService.TypeConnectedDevice;
        }

        if (_isForegroundPromoted &&
            _lastForegroundType == desiredFgType &&
            string.Equals(_lastForegroundText, text, StringComparison.Ordinal))
        {
            return;
        }

        Notification notification;
        try
        {
            notification = BuildNotification(text);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("LoomService", "BuildNotification failed: " + ex);
            return;
        }

        if (desiredFgType.HasValue && OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            try
            {
                StartForeground(NotificationId, notification, desiredFgType.Value);
                _isForegroundPromoted = true;
                _lastForegroundType = desiredFgType;
                _lastForegroundText = text;
                return;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("LoomService", "StartForeground(" + desiredFgType + ") failed: " + ex);
                if (OperatingSystem.IsAndroidVersionAtLeast(34) && desiredFgType.Value != ForegroundService.TypeSpecialUse)
                {
                    try
                    {
                        StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
                        _isForegroundPromoted = true;
                        _lastForegroundType = ForegroundService.TypeSpecialUse;
                        _lastForegroundText = text;
                        return;
                    }
                    catch (Exception ex2)
                    {
                        global::Android.Util.Log.Warn("LoomService", "StartForeground(specialUse) failed: " + ex2);
                    }
                }
            }
        }

        try
        {
            StartForeground(NotificationId, notification);
            _isForegroundPromoted = true;
            _lastForegroundType = null;
            _lastForegroundText = text;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("LoomService", "StartForeground fallback failed: " + ex);
        }
    }

    private void UpdateNotification(string text)
    {
        _lastForegroundText = text;
        try
        {
            var nm = GetSystemService(NotificationService) as NotificationManager;
            nm?.Notify(NotificationId, BuildNotification(text));
        }
        catch
        {
        }
    }

    private Notification BuildNotification(string text)
    {
        var openUiIntent = new Intent(this, typeof(MainActivity));
        var pendingOpen = PendingIntent.GetActivity(
            this, 0, openUiIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var builder = new Notification.Builder(this, NotificationChannelId)
            .SetContentTitle("LibreHaptics Player Lite")
            .SetContentText(text)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDataBluetooth)
            .SetOngoing(true)
            .SetContentIntent(pendingOpen);

        return builder.Build();
    }

    private void EnsureNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var nm = GetSystemService(NotificationService) as NotificationManager;
        if (nm?.GetNotificationChannel(NotificationChannelId) == null)
        {
            var channel = new NotificationChannel(
                NotificationChannelId,
                "LibreHaptics Loom Engine",
                NotificationImportance.Low);
            nm?.CreateNotificationChannel(channel);
        }
    }

    private void TouchActivity() =>
        Volatile.Write(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);

    /// <summary>Stop the foreground service cleanly (removes the notification, releases BLE + projection in OnDestroy).</summary>
    private StartCommandResult StopServiceNow(string notificationText)
    {
        try { UpdateNotification(notificationText); } catch { }
        try { StopForeground(StopForegroundFlags.Remove); } catch { }
        StopSelf();
        return StartCommandResult.NotSticky;
    }

    /// <summary>
    /// Battery saver: runs every 30 s; when the UI is in the background and no haptic input arrived
    /// for IdleStopMinutes (0 = disabled), the service stops itself. The app reopens/resumes it.
    /// </summary>
    private void CheckIdleAutoStop()
    {
        try
        {
            if (_uiAttached) return;
            if (Volatile.Read(ref _idleStopInProgress) != 0) return;
            int minutes = LoadConfig().IdleStopMinutes;
            if (minutes <= 0) return;
            long lastTicks = Volatile.Read(ref _lastActivityUtcTicks);
            long nowTicks = DateTime.UtcNow.Ticks;
            if (lastTicks <= 0 || nowTicks - lastTicks < minutes * TimeSpan.TicksPerMinute) return;
            if (Interlocked.CompareExchange(ref _idleStopInProgress, 1, 0) != 0) return;
            StopServiceNow($"Idle {minutes} min - background service stopped (open the app to resume)");
        }
        catch
        {
            Volatile.Write(ref _idleStopInProgress, 0);
        }
    }

    public override void OnDestroy()
    {
        lock (ExternalBindLock)
        {
            if (ReferenceEquals(_currentInstance, this))
                _currentInstance = null;
        }
        _uiAttached = false;
        _statusTimer?.Dispose();
        _athTelemetryTimer?.Dispose();
        _idleTimer?.Dispose();
        try { _wifiLock?.Release(); } catch { }
        _wifiLock = null;
        StopRelayFeatures();
        StopAudioCaptureInternal(downgradeForeground: false);
        _isForegroundPromoted = false;

        lock (RuntimeLock)
        {
            _bleBridge?.Dispose();
            _tactosyLeftBridge?.Dispose();
            _tactosyRightBridge?.Dispose();
            _trueGearBleBridge?.Dispose();
            _bleBridge = null;
            _tactosyLeftBridge = null;
            _tactosyRightBridge = null;
            _trueGearBleBridge = null;
        }

        _host?.Dispose();
        _host = null;
        base.OnDestroy();
    }
}
