using System.Diagnostics;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Runtime;
using LibreHaptics.Player.Core.Services.Desktop;
#if WINDOWS_DESKTOP
using LibreHaptics.HAL.Windows;
using LibreHaptics.HAL.Windows.Audio;
using LibreHaptics.HAL.Windows.Ble;
#else
using LibreHaptics.HAL.Linux;
using LibreHaptics.HAL.Linux.Audio;
using LibreHaptics.HAL.Linux.Bluez;
#endif

namespace LibreHaptics.Player.Desktop.Services;

/// <summary>
/// In-process desktop <see cref="ILoomRuntimeController"/> driving <see cref="LoomRuntimeHost"/>,
/// native BLE bridges (BlueZ D-Bus on Linux, WinRT on Windows), live OS audio loopback capture
/// for Audio-to-Haptics v3, platform process watcher, global Emergency Stop hotkey, 20 Hz SHM
/// back-channel telemetry, and periodic Avalonia UI status broadcasts.
/// </summary>
public sealed class InProcessLoomController : ILoomRuntimeController
{
    private const int FastStatusIntervalMs = 50;
    private const int IdleStatusIntervalMs = 200;
    private const int AthTelemetrySampleIntervalMs = 1000;
    private const long BleDiscoveryBroadcastMinIntervalMs = 250;

    private static readonly AudioCaptureDeviceInfo SystemDefaultAudioDevice =
        new(string.Empty, "System Default", true);

    private readonly IAppPaths _paths;
    private readonly PlatformCapabilities _capabilities;
    private readonly LoomRuntimeHost _host;
    private readonly IProcessWatcher _processWatcher;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly object _lifecycleLock = new();
    private readonly object _bleLock = new();
    private readonly object _audioDeviceLock = new();
    private readonly List<DiscoveredBleDevice> _discoveredBle = new();
    private readonly List<AudioCaptureDeviceInfo> _availableAudioDevices = [SystemDefaultAudioDevice];

#if WINDOWS_DESKTOP
    private WinMmTimerScope? _winMmScope;
#else
    private BluezAdapterSession? _bluezSession;
#endif

    private BhapticsBleBridge? _bleBridge;
    private BhapticsBleBridge? _tactosyLeftBridge;
    private BhapticsBleBridge? _tactosyRightBridge;
    private TrueGearBleBridge? _trueGearBridge;
    private BhapticsDeviceModel _configuredBhapticsModel = BhapticsDeviceModel.TactSuitX40;
    private long _lastDiscoveryBroadcastTickMs;
    private (byte MainBat, bool LeftConn, byte LeftBat, bool RightConn, byte RightBat)? _lastTrueGearTelemetrySig;

    private IAudioLoopbackCapturer? _audioCapturer;
    private DesktopAudioToHapticsRunner? _athRunner;
    private Cs2GsiBridgeService? _cs2GsiBridge;
    private readonly object _cs2BridgeLock = new();
    private volatile bool _enableCs2GsiBridge = true;
    private int _cs2GsiPort = Cs2GsiBridgeService.DefaultPort;
    private string _audioModeName = "BeatPunch360";
    private int _audioDeviceRefreshInFlight;
    private int _resetAthRateFlag;

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private volatile bool _uiAttached;
    private volatile bool _stopped;
    private bool _disposed;
    private volatile bool _audioAutoGainControl = true;
    private volatile bool _hasPendingCommandError;

    public LoomServiceStatusDto? LastStatus { get; private set; }
    public event Action<LoomServiceStatusDto>? StatusUpdated;

    public InProcessLoomController(IAppPaths paths, PlatformCapabilities capabilities)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        _host = new LoomRuntimeHost(_paths, _capabilities);

#if WINDOWS_DESKTOP
        _processWatcher = new WindowsProcessWatcher();
        _hotkeyService = new WindowsGlobalHotkeyService();
#else
        _processWatcher = new LinuxProcessWatcher();
        _hotkeyService = new LinuxGlobalHotkeyService();
#endif

        _hotkeyService.EmergencyStopTriggered += OnHotkeyEmergencyStop;
        _processWatcher.TrackedGameDetected += OnTrackedGameDetected;
        _processWatcher.TrackedGameExited += OnTrackedGameExited;
        _host.ExternalPacketEnqueued += OnExternalPacketEnqueued;
        _host.ActiveGameChanged += _ => BroadcastImmediateStatus();
    }

    public void Start()
    {
        PlayerConfig cfg;
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loopTask != null)
                return;

            _stopped = false;
            cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
            _audioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
            _audioModeName = string.IsNullOrWhiteSpace(cfg.AudioToHapticsMode) ? "BeatPunch360" : cfg.AudioToHapticsMode.Trim();
            _configuredBhapticsModel = cfg.BhapticsModel;
            _enableCs2GsiBridge = cfg.EnableCs2GsiBridge;
            _cs2GsiPort = cfg.Cs2GsiListenPort is > 0 and <= 65535 ? cfg.Cs2GsiListenPort : Cs2GsiBridgeService.DefaultPort;

#if WINDOWS_DESKTOP
            _winMmScope ??= new WinMmTimerScope(1);
#else
            _bluezSession ??= new BluezAdapterSession();
#endif

            _host.Initialize(cfg);

            if (_host.Engine != null && _athRunner == null)
            {
#if WINDOWS_DESKTOP
                _audioCapturer = new WasapiAudioLoopbackCapturer();
#else
                _audioCapturer = new PulseAudioLoopbackCapturer();
#endif
                _athRunner = new DesktopAudioToHapticsRunner(_host.Engine, _audioCapturer, ownsCapturer: false);
                _athRunner.Faulted += OnAthRunnerFaulted;
            }

            _processWatcher.SetWatchedExecutables(DesktopKnownGameHints.BuildDefaultWatchedExecutablesMap());
            _processWatcher.Start();
            _hotkeyService.Start();

            _loopCts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RuntimeLoopAsync(_loopCts.Token));
        }

        // ATH intentionally starts disabled on Desktop startup regardless of persisted config.
        SyncBleBridges(cfg);
        _ = TriggerRefreshAudioDevicesAsync();
        BroadcastImmediateStatus();
    }

    public void UpdateWatchedExecutables(IReadOnlyDictionary<string, IReadOnlyList<string>> gameExecutables)
    {
        if (gameExecutables == null)
            return;

        _processWatcher.SetWatchedExecutables(gameExecutables);
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        DesktopAudioToHapticsRunner? athRunner;
        IAudioLoopbackCapturer? audioCapturer;

        lock (_lifecycleLock)
        {
            if (_stopped)
                return;
            _stopped = true;
            _uiAttached = false;
            cts = _loopCts;
            loopTask = _loopTask;
            _loopCts = null;
            _loopTask = null;

            athRunner = _athRunner;
            audioCapturer = _audioCapturer;
            _athRunner = null;
            _audioCapturer = null;
        }

        if (athRunner != null)
        {
            athRunner.Faulted -= OnAthRunnerFaulted;
            try { athRunner.Stop(); } catch { }
            try { athRunner.Dispose(); } catch { }
        }

        if (audioCapturer != null)
        {
            try { audioCapturer.Dispose(); } catch { }
        }

        try { _host.ResetAthPacketsPerSec(); } catch { }
        try { _host.TriggerEmergencyKillSwitch(); } catch { }
        try { cts?.Cancel(); } catch { }
        try { loopTask?.Wait(500); } catch { }
        cts?.Dispose();

        DisposeAllBleBridges();

#if !WINDOWS_DESKTOP
        BluezAdapterSession? bluez;
        lock (_bleLock)
        {
            bluez = _bluezSession;
            _bluezSession = null;
        }
        try { bluez?.Dispose(); } catch { }
#endif

        try { _hotkeyService.Dispose(); } catch { }
        try { _processWatcher.Dispose(); } catch { }
        StopCs2GsiBridge();
        try { _host.Dispose(); } catch { }

#if WINDOWS_DESKTOP
        try { _winMmScope?.Dispose(); _winMmScope = null; } catch { }
#endif
    }

    public void SendCommand(
        string action,
        string? bleAddress = null,
        string? gameId = null,
        BhapticsDeviceModel? bhapticsModel = null)
    {
        if (string.IsNullOrWhiteSpace(action))
            return;

        switch (action)
        {
            case LoomIpcContract.ActionStartEngine:
                Start();
                return;

            case LoomIpcContract.ActionUiAttached:
                _uiAttached = true;
                _host.SetLiveVestPreviewEnabled(true);
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionUiDetached:
                _uiAttached = false;
                _host.SetLiveVestPreviewEnabled(false);
                StopAllBleScans();
                return;

            case LoomIpcContract.ActionRequestStatus:
                TryReconnectKnownBleInBackground();
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionKillSwitch:
                _host.TriggerEmergencyKillSwitch();
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionResetKillSwitch:
                _host.ResetKillSwitch();
                ClearPendingCommandNotice();
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionReloadConfig:
            {
                var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                _audioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
                _audioModeName = string.IsNullOrWhiteSpace(cfg.AudioToHapticsMode) ? "BeatPunch360" : cfg.AudioToHapticsMode.Trim();
                _enableCs2GsiBridge = cfg.EnableCs2GsiBridge;
                _cs2GsiPort = cfg.Cs2GsiListenPort is > 0 and <= 65535 ? cfg.Cs2GsiListenPort : Cs2GsiBridgeService.DefaultPort;
                _host.ReloadConfig(cfg);
                SyncBleBridges(cfg);
                SyncCs2GsiBridgeWithActiveGame();
                _athRunner?.UpdateSettings(LoomRuntimeHost.BuildAthSettings(cfg));
                ClearPendingCommandNotice();
                BroadcastImmediateStatus();
                return;
            }

            case LoomIpcContract.ActionUpdateBhapticsIntensity:
            {
                var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                lock (_bleLock)
                {
                    if (_bleBridge != null)
                        _bleBridge.IntensityPct = cfg.BhapticsVestIntensityPct;
                    if (_tactosyLeftBridge != null)
                        _tactosyLeftBridge.IntensityPct = cfg.BhapticsTactosyIntensityPct;
                    if (_tactosyRightBridge != null)
                        _tactosyRightBridge.IntensityPct = cfg.BhapticsTactosyIntensityPct;
                }
                BroadcastImmediateStatus();
                return;
            }

            case LoomIpcContract.ActionUpdateTrueGearIntensity:
            {
                var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                lock (_bleLock)
                {
                    if (_trueGearBridge != null)
                    {
                        _trueGearBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                        _trueGearBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                    }
                }
                BroadcastImmediateStatus();
                return;
            }

            case LoomIpcContract.ActionUpdateAudioSettings:
            {
                var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                _audioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
                _audioModeName = string.IsNullOrWhiteSpace(cfg.AudioToHapticsMode) ? "BeatPunch360" : cfg.AudioToHapticsMode.Trim();

                var runner = _athRunner;
                if (runner != null)
                {
                    runner.UpdateSettings(LoomRuntimeHost.BuildAthSettings(cfg));
                    if (runner.IsCapturing)
                    {
                        string desiredId = cfg.SelectedAudioDeviceId?.Trim() ?? string.Empty;
                        string activeId = runner.ActiveDeviceId?.Trim() ?? string.Empty;
                        if (!string.Equals(desiredId, activeId, StringComparison.Ordinal))
                        {
                            StartAudioCaptureAsync(cfg);
                        }
                    }
                }

                BroadcastImmediateStatus();
                return;
            }

            case LoomIpcContract.ActionRefreshAudioDevices:
                _ = TriggerRefreshAudioDevicesAsync();
                return;

            case LoomIpcContract.ActionStartAudioCapture:
            {
                var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                StartAudioCaptureAsync(cfg);
                return;
            }

            case LoomIpcContract.ActionStopAudioCapture:
                _athRunner?.Stop();
                _host.ResetAthPacketsPerSec();
                ClearPendingCommandNotice();
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionScanBle:
                HandleScanBhapticsBle();
                return;

            case LoomIpcContract.ActionConnectBle:
                HandleConnectBhapticsVest(bleAddress, bhapticsModel);
                return;

            case LoomIpcContract.ActionConnectTactosyLeft:
                HandleConnectTactosy(bleAddress, isLeft: true);
                return;

            case LoomIpcContract.ActionConnectTactosyRight:
                HandleConnectTactosy(bleAddress, isLeft: false);
                return;

            case LoomIpcContract.ActionScanTrueGearBle:
                HandleScanTrueGearBle();
                return;

            case LoomIpcContract.ActionTestTrueGearVibro:
                HandleTestTrueGear(ems: false);
                return;

            case LoomIpcContract.ActionTestTrueGearEms:
                HandleTestTrueGear(ems: true);
                return;

            case LoomIpcContract.ActionTestPulse:
                _host.TriggerTestPulse();
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionTestTactosyArms:
                _host.TriggerTestTactosyArms();
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionClearPacketHistory:
                _host.ClearPacketHistoryOnDisk();
                BroadcastImmediateStatus();
                return;

            case LoomIpcContract.ActionSetActiveGame:
                _host.ApplyActiveGameId(gameId);
                BroadcastImmediateStatus();
                return;
        }
    }

    private void HandleScanBhapticsBle()
    {
        BhapticsBleBridge? scannerBridge;
        BhapticsBleBridge? newlyCreated = null;

        lock (_bleLock)
        {
            scannerBridge = _bleBridge ?? _tactosyLeftBridge ?? _tactosyRightBridge;
            if (scannerBridge == null)
            {
                var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                if (cfg.BhapticsTactosyEnabled)
                {
                    newlyCreated = CreateBhapticsBridgeLocked(string.Empty, BhapticsDeviceModel.TactosyArmLeft, cfg.BhapticsTactosyIntensityPct);
                    _tactosyLeftBridge = newlyCreated;
                }
                else
                {
                    newlyCreated = CreateBhapticsBridgeLocked(string.Empty, cfg.BhapticsModel, cfg.BhapticsVestIntensityPct);
                    _bleBridge = newlyCreated;
                }
                scannerBridge = newlyCreated;
            }
        }

        if (newlyCreated != null)
        {
            _host.RegisterBridge(newlyCreated);
        }

        ClearPendingCommandNotice();
        _ = Task.Run(async () =>
        {
            if (_stopped || _disposed) return;
            await scannerBridge.StartScanAsync().ConfigureAwait(false);
            BroadcastImmediateStatus();
        });
        BroadcastImmediateStatus();
    }

    private void HandleConnectBhapticsVest(string? bleAddress, BhapticsDeviceModel? bhapticsModel)
    {
        StopAllBhapticsScans();
        string normalized = bleAddress?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            BroadcastImmediateStatus();
            return;
        }

        string? discoveredName;
        lock (_bleLock)
        {
            discoveredName = _discoveredBle.FirstOrDefault(d =>
                string.Equals(d.Address, normalized, StringComparison.OrdinalIgnoreCase))?.Name;
        }

        var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
        cfg.BhapticsBleAddress = normalized;
        cfg.BhapticsBleEnabled = true;

        var detectedModel = BhapticsBlePacketEncoder.DetectModelFromDeviceName(discoveredName);
        if (detectedModel is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16 or BhapticsDeviceModel.TactalHead)
        {
            cfg.BhapticsModel = detectedModel.Value;
        }
        else if (bhapticsModel is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16 or BhapticsDeviceModel.TactalHead)
        {
            cfg.BhapticsModel = bhapticsModel.Value;
        }

        PlayerConfigStore.Save(_paths.ConfigDirectory, cfg);
        ClearPendingCommandNotice();
        SyncBleBridges(cfg);
        BroadcastImmediateStatus();
    }

    private void HandleConnectTactosy(string? bleAddress, bool isLeft)
    {
        StopAllBhapticsScans();
        string normalized = bleAddress?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            BroadcastImmediateStatus();
            return;
        }

        var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
        if (isLeft)
            cfg.BhapticsTactosyLeftAddress = normalized;
        else
            cfg.BhapticsTactosyRightAddress = normalized;
        cfg.BhapticsTactosyEnabled = true;

        PlayerConfigStore.Save(_paths.ConfigDirectory, cfg);
        ClearPendingCommandNotice();
        SyncBleBridges(cfg);
        BroadcastImmediateStatus();
    }

    private void HandleScanTrueGearBle()
    {
        TrueGearBleBridge? tg;
        TrueGearBleBridge? newlyCreated = null;
        var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);

        lock (_bleLock)
        {
            if (_trueGearBridge == null)
            {
                newlyCreated = CreateTrueGearBridgeLocked(cfg);
                _trueGearBridge = newlyCreated;
            }
            tg = _trueGearBridge;
        }

        if (newlyCreated != null)
        {
            _host.RegisterBridge(newlyCreated);
        }

        ClearPendingCommandNotice();
        _ = Task.Run(async () =>
        {
            if (_stopped || _disposed) return;
            await tg.StartScanAsync(autoConnect: true, forceRestart: true).ConfigureAwait(false);
            BroadcastImmediateStatus();
        });
        BroadcastImmediateStatus();
    }

    private void HandleTestTrueGear(bool ems)
    {
        TrueGearBleBridge? tg;
        lock (_bleLock)
        {
            tg = _trueGearBridge;
        }

        var engine = _host.Engine;
        if (tg == null || engine == null || engine.Safety.IsKillSwitchActive)
            return;

        var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
        tg.VestIntensityPct = cfg.TrueGearVestIntensityPct;
        tg.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
        if (ems)
        {
            ushort endMs = (ushort)Math.Clamp(120 + (cfg.TrueGearEmsIntensityPct * 130) / 100, 120, 250);
            var requested = new EmsFrameParameters(cfg.EmsMaxCurrentMa, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true);
            if (!engine.Safety.TryValidateManualEmsTest(ref requested, endMs))
            {
                BroadcastImmediateStatus();
                return;
            }

            tg.SendTestEmsBothArms(requested);
            BroadcastImmediateStatus();
        }
        else
        {
            tg.SendTestVibration();
        }
    }

    private void SyncBleBridges(PlayerConfig cfg)
    {
        List<IHardwareBridge> toDispose = new();
        List<IHardwareBridge> toRegister = new();
        List<Action> postRegisterInit = new();

        lock (_bleLock)
        {
            _configuredBhapticsModel = cfg.BhapticsModel;

            SyncBhapticsBridgeLocked(
                ref _bleBridge,
                cfg.BhapticsBleEnabled,
                cfg.BhapticsBleAddress,
                cfg.BhapticsModel,
                cfg.BhapticsVestIntensityPct,
                toDispose,
                toRegister,
                postRegisterInit);

            SyncBhapticsBridgeLocked(
                ref _tactosyLeftBridge,
                cfg.BhapticsTactosyEnabled,
                cfg.BhapticsTactosyLeftAddress,
                BhapticsDeviceModel.TactosyArmLeft,
                cfg.BhapticsTactosyIntensityPct,
                toDispose,
                toRegister,
                postRegisterInit);

            SyncBhapticsBridgeLocked(
                ref _tactosyRightBridge,
                cfg.BhapticsTactosyEnabled,
                cfg.BhapticsTactosyRightAddress,
                BhapticsDeviceModel.TactosyArmRight,
                cfg.BhapticsTactosyIntensityPct,
                toDispose,
                toRegister,
                postRegisterInit);

            if (cfg.TrueGearBleEnabled)
            {
                if (_trueGearBridge == null)
                {
                    var created = CreateTrueGearBridgeLocked(cfg);
                    _trueGearBridge = created;
                    toRegister.Add(created);
                    postRegisterInit.Add(() => created.Initialize());
                }
                else
                {
                    var existing = _trueGearBridge;
                    existing.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                    existing.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                    if (!existing.IsConnected)
                    {
                        postRegisterInit.Add(() => existing.TryConnectFromSystemBluetooth());
                    }
                }
            }
            else if (_trueGearBridge != null)
            {
                toDispose.Add(_trueGearBridge);
                _trueGearBridge = null;
            }
        }

        foreach (var oldBridge in toDispose)
        {
            try { _host.UnregisterBridge(oldBridge); } catch { }
            try { oldBridge.Dispose(); } catch { }
        }

        foreach (var newBridge in toRegister)
        {
            _host.RegisterBridge(newBridge);
        }

        if (postRegisterInit.Count > 0)
        {
            _ = Task.Run(() =>
            {
                if (_stopped || _disposed) return;
                foreach (var init in postRegisterInit)
                {
                    try { init(); } catch { }
                }
            });
        }
    }

    private void SyncBhapticsBridgeLocked(
        ref BhapticsBleBridge? field,
        bool enabled,
        string address,
        BhapticsDeviceModel model,
        byte intensityPct,
        List<IHardwareBridge> toDispose,
        List<IHardwareBridge> toRegister,
        List<Action> postRegisterInit)
    {
        string normalizedAddr = address?.Trim() ?? string.Empty;

        if (!enabled)
        {
            if (field != null)
            {
                toDispose.Add(field);
                field = null;
            }
            return;
        }

        if (field != null &&
            field.DeviceModel == model &&
            string.Equals(field.TargetDeviceAddress ?? string.Empty, normalizedAddr, StringComparison.OrdinalIgnoreCase))
        {
            var existing = field;
            existing.IntensityPct = intensityPct;
            if (!existing.IsConnected && !string.IsNullOrWhiteSpace(normalizedAddr))
            {
                postRegisterInit.Add(() => existing.TryConnectFromSystemBluetooth());
            }
            return;
        }

        if (field != null)
        {
            toDispose.Add(field);
            field = null;
        }

        var created = CreateBhapticsBridgeLocked(normalizedAddr, model, intensityPct);
        field = created;
        toRegister.Add(created);
        postRegisterInit.Add(() =>
        {
            if (!string.IsNullOrWhiteSpace(normalizedAddr))
            {
                if (!created.TryConnectFromSystemBluetooth())
                    created.Initialize();
            }
            else
            {
                created.Initialize();
            }
        });
    }

    private BhapticsBleBridge CreateBhapticsBridgeLocked(string address, BhapticsDeviceModel model, byte intensityPct)
    {
#if WINDOWS_DESKTOP
        var scanner = new WinRtBleScanner();
        var transport = new WinRtGattTransport();
#else
        var session = _bluezSession ??= new BluezAdapterSession();
        var scanner = new BluezBleScanner(session, ownsSession: false);
        var transport = new BluezGattTransport(session);
#endif
        var bridge = new BhapticsBleBridge(
            transport,
            scanner,
            model,
            address,
            intensityPct,
            ownsScanner: true,
            ownsTransport: true);

        bridge.DeviceDiscovered += OnBleDeviceDiscovered;
        bridge.ConnectionStateChanged += _ => BroadcastImmediateStatus();
        bridge.BatteryLevelChanged += _ => BroadcastImmediateStatus();
        bridge.ScanningStateChanged += _ => BroadcastImmediateStatus();
        bridge.BridgeError += OnBleBridgeError;
        return bridge;
    }

    private TrueGearBleBridge CreateTrueGearBridgeLocked(PlayerConfig cfg)
    {
#if WINDOWS_DESKTOP
        var scanner = new WinRtBleScanner();
        var transport = new WinRtGattTransport();
#else
        var session = _bluezSession ??= new BluezAdapterSession();
        var scanner = new BluezBleScanner(session, ownsSession: false);
        var transport = new BluezGattTransport(session);
#endif
        var bridge = new TrueGearBleBridge(
            transport,
            scanner,
            ownsScanner: true,
            ownsTransport: true)
        {
            VestIntensityPct = cfg.TrueGearVestIntensityPct,
            EmsIntensityPct = cfg.TrueGearEmsIntensityPct
        };

        bridge.DeviceDiscovered += OnBleDeviceDiscovered;
        bridge.ConnectionStateChanged += _ =>
        {
            _lastTrueGearTelemetrySig = null;
            BroadcastImmediateStatus();
        };
        bridge.ScanningStateChanged += _ => BroadcastImmediateStatus();
        bridge.BridgeError += OnBleBridgeError;
        bridge.TelemetryReceived += tel =>
        {
            var sig = (tel.MainBatteryPct, tel.LeftArmEmsConnected, tel.LeftArmBatteryPct, tel.RightArmEmsConnected, tel.RightArmBatteryPct);
            if (_lastTrueGearTelemetrySig == sig) return;
            _lastTrueGearTelemetrySig = sig;
            BroadcastImmediateStatus();
        };
        return bridge;
    }

    private void OnBleDeviceDiscovered(DiscoveredBleDevice dev)
    {
        bool shouldBroadcastNow = false;
        lock (_bleLock)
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
            long nowMs = Environment.TickCount64;
            if (nowMs - Interlocked.Read(ref _lastDiscoveryBroadcastTickMs) >= BleDiscoveryBroadcastMinIntervalMs)
            {
                Interlocked.Exchange(ref _lastDiscoveryBroadcastTickMs, nowMs);
                BroadcastImmediateStatus();
            }
        }
    }

    private void OnBleBridgeError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        _hasPendingCommandError = true;
        _host.SetExternalError(message);
        BroadcastImmediateStatus();
    }

    private void StopAllBhapticsScans()
    {
        BhapticsBleBridge? bVest;
        BhapticsBleBridge? bLeft;
        BhapticsBleBridge? bRight;
        lock (_bleLock)
        {
            bVest = _bleBridge;
            bLeft = _tactosyLeftBridge;
            bRight = _tactosyRightBridge;
        }

        if (bVest != null) _ = bVest.StopScanAsync();
        if (bLeft != null) _ = bLeft.StopScanAsync();
        if (bRight != null) _ = bRight.StopScanAsync();
    }

    private void StopAllBleScans()
    {
        StopAllBhapticsScans();
        TrueGearBleBridge? tg;
        lock (_bleLock)
        {
            tg = _trueGearBridge;
        }
        if (tg != null) _ = tg.StopScanAsync();
    }

    private void TryReconnectKnownBleInBackground()
    {
        BhapticsBleBridge? bVest;
        BhapticsBleBridge? bLeft;
        BhapticsBleBridge? bRight;
        TrueGearBleBridge? tg;

        lock (_bleLock)
        {
            bVest = _bleBridge;
            bLeft = _tactosyLeftBridge;
            bRight = _tactosyRightBridge;
            tg = _trueGearBridge;
        }

        if (bVest is { IsConnected: false } && !string.IsNullOrWhiteSpace(bVest.TargetDeviceAddress))
            _ = Task.Run(() => bVest.TryConnectFromSystemBluetooth());
        if (bLeft is { IsConnected: false } && !string.IsNullOrWhiteSpace(bLeft.TargetDeviceAddress))
            _ = Task.Run(() => bLeft.TryConnectFromSystemBluetooth());
        if (bRight is { IsConnected: false } && !string.IsNullOrWhiteSpace(bRight.TargetDeviceAddress))
            _ = Task.Run(() => bRight.TryConnectFromSystemBluetooth());
        if (tg is { IsConnected: false })
            _ = Task.Run(() => tg.TryConnectFromSystemBluetooth());
    }

    private void DisposeAllBleBridges()
    {
        List<IHardwareBridge> all = new();
        lock (_bleLock)
        {
            if (_bleBridge != null) { all.Add(_bleBridge); _bleBridge = null; }
            if (_tactosyLeftBridge != null) { all.Add(_tactosyLeftBridge); _tactosyLeftBridge = null; }
            if (_tactosyRightBridge != null) { all.Add(_tactosyRightBridge); _tactosyRightBridge = null; }
            if (_trueGearBridge != null) { all.Add(_trueGearBridge); _trueGearBridge = null; }
            _discoveredBle.Clear();
        }

        foreach (var bridge in all)
        {
            try { _host.UnregisterBridge(bridge); } catch { }
            try { bridge.Dispose(); } catch { }
        }
    }

    private void StartAudioCaptureAsync(PlayerConfig cfg)
    {
        var runner = _athRunner;
        if (runner == null || _stopped || _disposed)
            return;

        string? deviceId = cfg.SelectedAudioDeviceId?.Trim();
        var athSettings = LoomRuntimeHost.BuildAthSettings(cfg);
        _audioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
        _audioModeName = string.IsNullOrWhiteSpace(cfg.AudioToHapticsMode) ? "BeatPunch360" : cfg.AudioToHapticsMode.Trim();

        _ = Task.Run(() =>
        {
            if (_stopped || _disposed)
                return;

            if (!runner.Start(deviceId, in athSettings, out string? errorMessage))
            {
                _hasPendingCommandError = true;
                _host.SetExternalError(errorMessage ?? "Failed to start system audio loopback capture.");
                _host.ResetAthPacketsPerSec();
            }
            else
            {
                Interlocked.Exchange(ref _resetAthRateFlag, 1);
                ClearPendingCommandNotice();
            }

            BroadcastImmediateStatus();
        });
    }

    private Task TriggerRefreshAudioDevicesAsync()
    {
        if (Interlocked.Exchange(ref _audioDeviceRefreshInFlight, 1) != 0)
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            try
            {
                var runner = _athRunner;
                if (runner == null || _stopped || _disposed)
                    return;

                var enumerated = runner.EnumerateDevices();
                var list = new List<AudioCaptureDeviceInfo>(enumerated.Count + 1)
                {
                    SystemDefaultAudioDevice
                };
                var seenIds = new HashSet<string>(StringComparer.Ordinal) { string.Empty };

                foreach (var dev in enumerated)
                {
                    string id = dev.Id?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(id) || !seenIds.Add(id))
                        continue;

                    string display = string.IsNullOrWhiteSpace(dev.DisplayName) ? id : dev.DisplayName.Trim();
                    list.Add(new AudioCaptureDeviceInfo(id, display, dev.IsDefault));
                }

                lock (_audioDeviceLock)
                {
                    _availableAudioDevices.Clear();
                    _availableAudioDevices.AddRange(list);
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _audioDeviceRefreshInFlight, 0);
                BroadcastImmediateStatus();
            }
        });
    }

    private void OnAthRunnerFaulted(string message)
    {
        _hasPendingCommandError = true;
        _host.SetExternalError(message);
        _host.ResetAthPacketsPerSec();
        BroadcastImmediateStatus();
    }

    private void OnExternalPacketEnqueued(string? sourceKey)
    {
        if (!string.Equals(sourceKey, AudioToHapticsProcessor.AudioSourceKey, StringComparison.Ordinal))
        {
            _athRunner?.NotifyExternalTelemetry(Environment.TickCount64);
        }
    }

    private void ClearPendingCommandNotice()
    {
        if (_hasPendingCommandError)
        {
            _hasPendingCommandError = false;
            _host.ClearExternalError();
        }
    }

    private void OnHotkeyEmergencyStop()
    {
        _host.TriggerEmergencyKillSwitch();
        BroadcastImmediateStatus();
    }

    private void OnTrackedGameDetected(string gameId)
    {
        _host.ApplyActiveGameId(gameId);
        if (Cs2GsiBridgeService.IsCs2GameId(gameId) && _enableCs2GsiBridge)
        {
            StartCs2GsiBridgeIfNeeded();
        }
        BroadcastImmediateStatus();
    }

    private void OnTrackedGameExited(string gameId)
    {
        if (Cs2GsiBridgeService.IsCs2GameId(gameId))
        {
            StopCs2GsiBridge();
        }

        bool manualKillSwitchLocked = _host.Engine?.Safety.IsKillSwitchActive ?? false;
        if (!manualKillSwitchLocked && (_host.Engine?.ActiveVoiceCount ?? 0) > 0)
        {
            _host.TriggerEmergencyKillSwitch();
            Thread.Sleep(20);
            _host.ResetKillSwitch();
        }

        if (string.Equals(_host.ActiveGameId, gameId, StringComparison.OrdinalIgnoreCase))
        {
            _host.ApplyActiveGameId("*");
        }

        BroadcastImmediateStatus();
    }

    private void SyncCs2GsiBridgeWithActiveGame()
    {
        if (!_enableCs2GsiBridge)
        {
            StopCs2GsiBridge();
            return;
        }

        if (Cs2GsiBridgeService.IsCs2GameId(_processWatcher.ActiveGameId))
        {
            StartCs2GsiBridgeIfNeeded();
        }
    }

    private void StartCs2GsiBridgeIfNeeded()
    {
        var engine = _host.Engine;
        if (engine == null || _stopped || _disposed)
            return;

        lock (_cs2BridgeLock)
        {
            if (_cs2GsiBridge != null && _cs2GsiBridge.IsRunning)
                return;

            _cs2GsiBridge?.Dispose();
            var bridge = new Cs2GsiBridgeService(engine);
            int? portOverride = _cs2GsiPort != Cs2GsiBridgeService.DefaultPort ? _cs2GsiPort : null;
            if (bridge.Start(overridePort: portOverride))
            {
                _cs2GsiBridge = bridge;
            }
            else
            {
                bridge.Dispose();
                _cs2GsiBridge = null;
            }
        }
    }

    private void StopCs2GsiBridge()
    {
        Cs2GsiBridgeService? bridge;
        lock (_cs2BridgeLock)
        {
            bridge = _cs2GsiBridge;
            _cs2GsiBridge = null;
        }

        try { bridge?.Dispose(); } catch { }
    }

    private async Task RuntimeLoopAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        long lastUiEmitMs = 0;
        long lastAthTelemetryEmitMs = 0;
        bool wasCapturing = false;

        while (!ct.IsCancellationRequested && !_stopped)
        {
            try
            {
                var hwSnapshot = BuildHardwareSnapshot();
                if (_host.IsShmReady)
                {
                    _host.WriteShmTelemetry(in hwSnapshot);
                }

                long nowMs = stopwatch.ElapsedMilliseconds;
                var runner = _athRunner;
                RuntimeAthSnapshot ath = runner?.GetSnapshot() ?? default;

                if (Interlocked.Exchange(ref _resetAthRateFlag, 0) == 1)
                {
                    lastAthTelemetryEmitMs = nowMs;
                    runner?.ConsumeTelemetryCounters();
                    _host.ResetAthPacketsPerSec();
                }

                if (ath.IsCapturing && runner != null)
                {
                    if (!wasCapturing)
                    {
                        wasCapturing = true;
                        lastAthTelemetryEmitMs = nowMs;
                    }
                    else if (nowMs - lastAthTelemetryEmitMs >= AthTelemetrySampleIntervalMs)
                    {
                        lastAthTelemetryEmitMs = nowMs;
                        var (total, front, back) = runner.ConsumeTelemetryCounters();
                        _host.RecordAthTelemetrySample(
                            in ath,
                            total,
                            front,
                            back,
                            _audioModeName,
                            _audioAutoGainControl,
                            hwSnapshot.TrueGearConnected,
                            hwSnapshot.TrueGearLastPower);
                    }
                }
                else if (wasCapturing)
                {
                    wasCapturing = false;
                    _host.ResetAthPacketsPerSec();
                }

                if (_uiAttached)
                {
                    var dto = _host.BuildStatusDto(
                        includeLivePreview: true,
                        in ath,
                        audioAutoGainControl: _audioAutoGainControl,
                        hardware: hwSnapshot,
                        out bool isLiveActive);

                    int intervalMs = isLiveActive ? FastStatusIntervalMs : IdleStatusIntervalMs;
                    if (nowMs - lastUiEmitMs >= intervalMs)
                    {
                        lastUiEmitMs = nowMs;
                        PublishStatus(dto);
                    }
                }
            }
            catch
            {
                // Transient telemetry/loop errors must never kill the runtime loop
            }

            try
            {
                await Task.Delay(FastStatusIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void BroadcastImmediateStatus()
    {
        try
        {
            var hwSnapshot = BuildHardwareSnapshot();
            RuntimeAthSnapshot ath = _athRunner?.GetSnapshot() ?? default;
            var dto = _host.BuildStatusDto(
                includeLivePreview: _uiAttached,
                in ath,
                audioAutoGainControl: _audioAutoGainControl,
                hardware: hwSnapshot,
                out _);

            if (_host.IsShmReady)
            {
                _host.WriteShmTelemetry(in hwSnapshot);
            }

            PublishStatus(dto);
        }
        catch
        {
        }
    }

    private void PublishStatus(LoomServiceStatusDto dto)
    {
        LastStatus = dto;
        StatusUpdated?.Invoke(dto);
    }

    private RuntimeHardwareStatusSnapshot BuildHardwareSnapshot()
    {
        string procName = _processWatcher.ActiveProcessName ?? string.Empty;
        string trackedSummary = string.IsNullOrWhiteSpace(procName)
            ? (_processWatcher.IsRunning ? "Process monitor: idle" : "Process monitor: stopped")
            : $"Process monitor: {procName}";

        bool bleConnected;
        bool bleScanning;
        byte bleBat;
        bool bleHasBat;
        BhapticsDeviceModel bhModel;
        bool tactLeftConn;
        byte tactLeftBat;
        bool tactLeftHasBat;
        BhapticsDeviceModel tactLeftModel;
        bool tactRightConn;
        byte tactRightBat;
        bool tactRightHasBat;
        BhapticsDeviceModel tactRightModel;
        bool tgConn;
        bool tgScanning;
        byte tgBat;
        byte tgLastPower;
        bool tgLeftConn;
        byte tgLeftBat;
        bool tgRightConn;
        byte tgRightBat;
        List<DiscoveredBleDevice> discoveredCopy;

        long totalBleWrites = 0;
        long failedBleWrites = 0;
        long timeoutBleWrites = 0;
        double weightedAvgWriteMs = 0.0;
        string lastBleFailure = string.Empty;

        lock (_bleLock)
        {
            bleConnected = _bleBridge?.IsConnected ?? false;
            bleScanning = (_bleBridge?.IsScanning ?? false) ||
                          (_tactosyLeftBridge?.IsScanning ?? false) ||
                          (_tactosyRightBridge?.IsScanning ?? false);
            bleBat = _bleBridge?.BatteryLevelPct ?? 0;
            bleHasBat = _bleBridge?.HasBatteryReading ?? false;
            bhModel = _bleBridge?.DeviceModel ?? _configuredBhapticsModel;

            tactLeftConn = _tactosyLeftBridge?.IsConnected ?? false;
            tactLeftBat = _tactosyLeftBridge?.BatteryLevelPct ?? 0;
            tactLeftHasBat = _tactosyLeftBridge?.HasBatteryReading ?? false;
            tactLeftModel = _tactosyLeftBridge?.DeviceModel ?? BhapticsDeviceModel.TactosyArmLeft;

            tactRightConn = _tactosyRightBridge?.IsConnected ?? false;
            tactRightBat = _tactosyRightBridge?.BatteryLevelPct ?? 0;
            tactRightHasBat = _tactosyRightBridge?.HasBatteryReading ?? false;
            tactRightModel = _tactosyRightBridge?.DeviceModel ?? BhapticsDeviceModel.TactosyArmRight;

            tgConn = _trueGearBridge?.IsConnected ?? false;
            tgScanning = _trueGearBridge?.IsScanning ?? false;
            tgBat = _trueGearBridge?.BatteryLevelPct ?? 0;
            tgLastPower = _trueGearBridge?.LastSentVibroIntensity ?? 0;
            tgLeftConn = _trueGearBridge?.LeftArmEmsConnected ?? false;
            tgLeftBat = _trueGearBridge?.LeftArmBatteryPct ?? 0;
            tgRightConn = _trueGearBridge?.RightArmEmsConnected ?? false;
            tgRightBat = _trueGearBridge?.RightArmBatteryPct ?? 0;

            discoveredCopy = new List<DiscoveredBleDevice>(_discoveredBle);

            AccumulateBleDiagnostics(_bleBridge?.GetDiagnostics(), ref totalBleWrites, ref failedBleWrites, ref timeoutBleWrites, ref weightedAvgWriteMs, ref lastBleFailure);
            AccumulateBleDiagnostics(_tactosyLeftBridge?.GetDiagnostics(), ref totalBleWrites, ref failedBleWrites, ref timeoutBleWrites, ref weightedAvgWriteMs, ref lastBleFailure);
            AccumulateBleDiagnostics(_tactosyRightBridge?.GetDiagnostics(), ref totalBleWrites, ref failedBleWrites, ref timeoutBleWrites, ref weightedAvgWriteMs, ref lastBleFailure);
            AccumulateBleDiagnostics(_trueGearBridge?.GetDiagnostics(), ref totalBleWrites, ref failedBleWrites, ref timeoutBleWrites, ref weightedAvgWriteMs, ref lastBleFailure);
        }

        List<AudioCaptureDeviceInfo> audioDevicesCopy;
        lock (_audioDeviceLock)
        {
            audioDevicesCopy = new List<AudioCaptureDeviceInfo>(_availableAudioDevices);
        }

        return new RuntimeHardwareStatusSnapshot
        {
            BleConnected = bleConnected,
            BleScanning = bleScanning,
            BleBatteryPct = bleBat,
            BleHasBattery = bleHasBat,
            BhapticsModel = bhModel,
            TactosyLeftConnected = tactLeftConn,
            TactosyLeftBatteryPct = tactLeftBat,
            TactosyLeftHasBattery = tactLeftHasBat,
            TactosyLeftModel = tactLeftModel,
            TactosyRightConnected = tactRightConn,
            TactosyRightBatteryPct = tactRightBat,
            TactosyRightHasBattery = tactRightHasBat,
            TactosyRightModel = tactRightModel,
            TrueGearConnected = tgConn,
            TrueGearScanning = tgScanning,
            TrueGearBatteryPct = tgBat,
            TrueGearLastPower = tgLastPower,
            TrueGearLeftArmEmsConnected = tgLeftConn,
            TrueGearLeftArmEmsBatteryPct = tgLeftBat,
            TrueGearRightArmEmsConnected = tgRightConn,
            TrueGearRightArmEmsBatteryPct = tgRightBat,
            DiscoveredBleDevices = discoveredCopy,
            AvailableAudioDevices = audioDevicesCopy,
            ShmReady = _host.IsShmReady,
            ShmChannelName = _host.ShmChannelName,
            ShmDroppedPackets = _host.ShmDroppedPackets,
            ShmReceivedPackets = _host.ShmReceivedPackets,
            TrackedGameProcessName = trackedSummary,
            GlobalHotkeyStatus = _hotkeyService.StatusText,
            BleTotalWrites = totalBleWrites,
            BleFailedWrites = failedBleWrites,
            BleTimeoutWrites = timeoutBleWrites,
            BleAverageWriteMs = totalBleWrites > 0 ? weightedAvgWriteMs / totalBleWrites : 0.0,
            BleLastFailureSummary = lastBleFailure
        };
    }

    private static void AccumulateBleDiagnostics(
        BleTransportDiagnostics? diag,
        ref long totalWrites,
        ref long failedWrites,
        ref long timeoutWrites,
        ref double weightedAvgMs,
        ref string lastFailure)
    {
        if (!diag.HasValue)
            return;

        var d = diag.Value;
        totalWrites += d.TotalWrites;
        failedWrites += d.FailedWrites;
        timeoutWrites += d.TimeoutWrites;
        if (d.TotalWrites > 0 && d.AverageWriteDurationMs > 0.0)
        {
            weightedAvgMs += d.AverageWriteDurationMs * d.TotalWrites;
        }
        if (d.LastFailureReason != BleWriteFailureReason.None)
        {
            lastFailure = string.IsNullOrWhiteSpace(d.LastFailureDetail)
                ? d.LastFailureReason.ToString()
                : $"{d.LastFailureReason}: {d.LastFailureDetail}";
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}
