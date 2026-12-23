using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services;
using LibreHaptics.Player.Core.Services.Desktop;

namespace LibreHaptics.Player.UI.ViewModels;

public sealed record PackSelectionOption(string DisplayName, string FilePath)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Root ViewModel driving the top status bar, fixed left hardware sidebar,
/// browser-tabbed right workspace (MODS, ATH, DEBUG, SETTINGS), and Add Device modal.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IPlatformHost? _platformHost;
    private readonly IAppPaths? _appPaths;
    private readonly ILoomRuntimeController? _runtime;
    private readonly IGamePlatformInstaller? _installer;
    private readonly GitHubGameCatalogService _catalogService;
    private readonly CatalogTargetPlatform _targetPlatform;

    private readonly List<GameItemViewModel> _allGames = new();
    private readonly HashSet<string> _pendingApkGames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InstalledGameMeta> _pendingApkMeta = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (GameCatalogEntry Entry, bool RemoveLocalPack, string LocalPackBefore, string? ConfiguredFolder, InstalledGameMeta? ExistingMeta)> _pendingApkUninstalls = new(StringComparer.OrdinalIgnoreCase);

    private bool _isLoadingConfig;
    private bool _isRefreshingInstallStates;
    private bool _pendingRefreshInstallStates;
    private bool _pendingCatalogRefresh;
    private long _lastResumeRefreshTickMs;
    private string _lastSavedCatalogUrl = string.Empty;
    private string? _lastServiceError;
    private bool _disposed;

    // --- Browser-style top workspace tabs ---
    // 0 = MODS, 1 = ATH, 2 = DEBUG, 3 = SETTINGS
    [ObservableProperty] private int _selectedWorkspaceTabIndex;

    // --- Runtime status, safety & Live Vest Grid 2D ---
    [ObservableProperty] private string _serviceBadgeText = "STARTING...";
    [ObservableProperty] private IBrush _serviceStatusBrush = UiPalette.StatusDisconnected;
    [ObservableProperty] private bool _killSwitchActive;
    [ObservableProperty] private string _clockMode = "Idle";
    [ObservableProperty] private int _clockFrequencyHz;
    [ObservableProperty] private string _activeGameId = "*";
    [ObservableProperty] private int _activeVoices;
    [ObservableProperty] private long _receivedPackets;
    [ObservableProperty] private double _peakChargeUc;
    [ObservableProperty] private string _errorBanner = string.Empty;
    [ObservableProperty] private string _packetHistoryFilePath = string.Empty;
    [ObservableProperty] private byte[] _liveVestLevels = new byte[42];
    [ObservableProperty] private string _activeVestChannelsText = "ACTIVE: 0/40";
    [ObservableProperty] private string _appVersionText = "v0.5.26";

    // --- Debug tab diagnostics ---
    [ObservableProperty] private string _shmStatusText = "SHM: inactive";
    [ObservableProperty] private string _udpStatusText = "UDP :19800 listening";
    [ObservableProperty] private string _clockStatusText = "Idle (0 Hz)";
    [ObservableProperty] private string _safetySummaryText = "Clamped: 0 · Anti-tetanus: 0 · Watchdog: 0";
    [ObservableProperty] private string _bleDiagnosticsText = "BLE TX: idle";
    [ObservableProperty] private string _trackedGameProcessText = "Process monitor: idle";
    [ObservableProperty] private string _globalHotkeyStatusText = string.Empty;

    // --- Modal Add Device overlay ---
    [ObservableProperty] private bool _isAddDeviceOpen;

    // --- Global & Desktop settings ---
    [ObservableProperty] private float _emsMaxCurrentMa = 45.0f;
    [ObservableProperty] private int _busGainCriticalPct = 100;
    [ObservableProperty] private int _busGainRecoilPct = 100;
    [ObservableProperty] private int _busGainEnvPct = 100;
    [ObservableProperty] private int _busGainVitalsPct = 100;
    [ObservableProperty] private int _busGainUiPct = 100;
    [ObservableProperty] private string _gameCatalogUrl = PlayerConfigStore.DefaultStandaloneCatalogUrl;
    [ObservableProperty] private string _packsDirectory = string.Empty;
    [ObservableProperty] private string _activePackPath = string.Empty;
    [ObservableProperty] private PackSelectionOption? _selectedPackOption;
    [ObservableProperty] private bool _debugLogPacketsToDisk;
    [ObservableProperty] private int _selectedNormalClockIndex = 3; // 250 Hz
    [ObservableProperty] private int _selectedCombatClockIndex = 4; // 500 Hz
    [ObservableProperty] private string _settingsFeedbackText = string.Empty;

    // --- Phone relay: user/developer view split + live link indicators ---
    private DispatcherTimer? _relayPulseTimer;
    private long _lastObservedPacketCount;
    private DateTime _lastPacketUtc = DateTime.MinValue;
    private int _cfgTrueGearPort = 18233;
    private int _cfgUdpPort = 19800;

    [ObservableProperty] private bool _isDeveloperView;
    [ObservableProperty] private bool _isReceivingEvents;
    [ObservableProperty] private string _eventLinkStatusText = "WAITING FOR PC";
    [ObservableProperty] private IBrush _eventLinkBrush = UiPalette.StatusDisconnected;
    [ObservableProperty] private string _lastEventText = "no events yet";
    [ObservableProperty] private bool _isVestConnected;
    [ObservableProperty] private string _vestLinkStatusText = "VEST NOT CONNECTED";
    [ObservableProperty] private IBrush _vestLinkBrush = UiPalette.StatusDisconnected;
    [ObservableProperty] private string _vestBatteryText = "Battery: --";
    [ObservableProperty] private TrueGearDeviceViewModel? _primaryVest;
    [ObservableProperty] private string _networkStatusText = "Network: unknown";
    [ObservableProperty] private string _userEndpointText = "ws://<phone-ip>:18233";
    [ObservableProperty] private string _userRelayHintText = "PC relay: python truegear_relay.py <this phone's IP>";
    [ObservableProperty] private string _ingressBindAddress = "127.0.0.1";
    [ObservableProperty] private bool _exposeIngressOnLan;
    [ObservableProperty] private string _ingressAccessKey = string.Empty;
    [ObservableProperty] private string _userCopyFeedbackText = string.Empty;
    [ObservableProperty] private string _idleStopMinutesText = "10";
    [ObservableProperty] private string _idleStopLabel = "Idle auto-stop: stop the background service after 10 min with no haptics input while the app is in the background. 0 = off.";
    [ObservableProperty] private bool _isPairingPending;
    [ObservableProperty] private string _pairingOption1 = string.Empty;
    [ObservableProperty] private string _pairingOption2 = string.Empty;
    [ObservableProperty] private string _pairingOption3 = string.Empty;
    [ObservableProperty] private string _pairingClientText = string.Empty;
    private string? _lastDtoAccessKey;

    // --- UX round: at-a-glance headline (USER) + extra diagnostics (DEV) ---
    private bool _serviceOnline;
    private DateTime _lastServiceStatusUtc = DateTime.MinValue;
    private bool _killSwitchEngaged;
    private bool _trueGearReleased;
    private DateTime _rateWindowUtc = DateTime.MinValue;
    private DateTime _lastNetRefreshUtc = DateTime.MinValue;
    private long _rateWindowPackets;

    [ObservableProperty] private string _userHeadlineText = "Starting up…";
    [ObservableProperty] private IBrush _userHeadlineBrush = UiPalette.StatusDisconnected;
    [ObservableProperty] private string _userStatusHintText = string.Empty;
    [ObservableProperty] private string _eventRateText = "0 evt/min";
    [ObservableProperty] private string _pcLinkDebugText = "PC link: WAITING";
    [ObservableProperty] private string _emulatorSummaryText = string.Empty;
    [ObservableProperty] private string _debugFeedbackText = string.Empty;

    // --- Desktop behavior settings ---
    [ObservableProperty] private bool _minimizeToTrayOnClose = true;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _autostartWithOs;
    [ObservableProperty] private bool _enableSharedMemoryIpc = true;
    [ObservableProperty] private bool _enableBhapticsEmulator = true;
    [ObservableProperty] private bool _enableTrueGearEmulator = true;
    [ObservableProperty] private bool _enableOwoEmulator = true;
    [ObservableProperty] private bool _enableCs2GsiBridge = true;

    private static readonly int[] NormalClockHzValues = [100, 125, 200, 250, 350, 500];
    private static readonly int[] CombatClockHzValues = [125, 200, 250, 350, 500, 750, 1000];

    public IReadOnlyList<string> NormalClockOptions { get; } =
    [
        "100 Hz", "125 Hz", "200 Hz", "250 Hz (default)", "350 Hz", "500 Hz"
    ];

    public IReadOnlyList<string> CombatClockOptions { get; } =
    [
        "125 Hz", "200 Hz", "250 Hz", "350 Hz", "500 Hz (default)", "750 Hz", "1000 Hz"
    ];

    // --- MODS tab filter, sort & search ---
    [ObservableProperty] private int _selectedFilterIndex;
    [ObservableProperty] private int _selectedSortIndex;
    [ObservableProperty] private int _selectedDesktopTargetFilterIndex;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private bool _isCatalogLoading;
    [ObservableProperty] private string _catalogSourceText = "Syncing catalog...";
    [ObservableProperty] private string _catalogErrorDetail = string.Empty;

    public IReadOnlyList<string> FilterOptions { get; } =
    [
        "All",
        "Installed",
        "Not Installed",
        "Update Available"
    ];

    public IReadOnlyList<string> SortOptions { get; } =
    [
        "Sort: A - Z",
        "Sort: Z - A",
        "Sort: Status"
    ];

    public IReadOnlyList<string> DesktopTargetFilterOptions { get; } =
    [
        "All PC",
        "PCVR",
        "Flat PC"
    ];

    public AudioToHapticsViewModel AudioToHaptics { get; }

    public ObservableCollection<DeviceModuleViewModel> InstalledDevices { get; } = new();
    public ObservableCollection<AvailableDeviceOption> AvailableDevicesToAdd { get; } = new();
    public ObservableCollection<GameItemViewModel> FilteredGames { get; } = new();
    public ObservableCollection<string> RecentPacketLogs { get; } = new();
    public ObservableCollection<PackSelectionOption> AvailablePackOptions { get; } = new();
    public ObservableCollection<string> EmulatorPortWarnings { get; } = new();

    public PlatformCapabilities Capabilities => _platformHost?.Capabilities ?? PlatformCapabilities.QuestStandalone;
    public string PlatformBadgeText => Capabilities.BadgeLabel;
    public bool ShowBatteryExemption => Capabilities.SupportsBatteryExemption;
    public bool ShowDesktopSettings => Capabilities.SupportsDesktopSettings;
    public bool ShowSharedMemoryStatus => Capabilities.SupportsSharedMemoryIpc;
    public bool ShowAudioDeviceSelector => Capabilities.SupportsAudioDeviceSelection;
    public bool IsDesktopPlatform => Capabilities.IsDesktop;
    public string CatalogUrlWatermark => Capabilities.CatalogUrlWatermark;
    public string PacksDirectoryWatermark => Capabilities.DefaultPacksWatermark;
    public string GlobalHotkeySummary => _platformHost?.GlobalHotkeySummary ?? "Ctrl+Alt+Shift+Escape";

    public bool HasNoAvailableDevicesToAdd => AvailableDevicesToAdd.Count == 0;
    public bool IsCatalogUnavailable => _allGames.Count == 0 && !IsCatalogLoading;
    public bool HasNoMatchingFilteredGames => _allGames.Count > 0 && FilteredGames.Count == 0 && !IsCatalogLoading;
    public bool HasNoPacketLogs => RecentPacketLogs.Count == 0;
    public bool HasEmulatorPortWarnings => EmulatorPortWarnings.Count > 0;
    public bool HasSettingsFeedback => !string.IsNullOrWhiteSpace(SettingsFeedbackText);

    public bool HasActiveGame => !string.IsNullOrWhiteSpace(ActiveGameId) && !string.Equals(ActiveGameId, "*", StringComparison.Ordinal);

    public bool IsUserView => IsPhoneRelayBuild && !IsDeveloperView;
    public bool IsPhoneRelayBuild => Capabilities.IsPhoneRelay;
    public TestEventsViewModel Test { get; }
    public bool IsMobilePlatform => !IsDesktopPlatform;
    public string ViewModeBadgeText => IsDeveloperView ? "DEV VIEW" : "USER VIEW";
    public string ExposeIngressLabel => $"Accept the PC relay on this WiFi (TrueGear WS + bHaptics WS + LH UDP ABI, key required) · bind: {IngressBindAddress}";
    public bool IsLanRelayReady => ExposeIngressOnLan && !string.IsNullOrWhiteSpace(IngressAccessKey);
    public bool IsLanRelayOff => !ExposeIngressOnLan;
    public bool IsLanRelayMissingKey => ExposeIngressOnLan && string.IsNullOrWhiteSpace(IngressAccessKey);
    public bool IsServiceOnline => _serviceOnline;
    public bool IsServiceStopped => !_serviceOnline;
    public int ParsedIdleStopMinutes => int.TryParse(IdleStopMinutesText?.Trim(), out int m) ? Math.Clamp(m, 0, 1440) : -1;
    public string IdleStopShortLabel => ParsedIdleStopMinutes switch
    {
        < 0 => string.Empty,
        0 => "Idle auto-stop: OFF",
        var m => $"Auto-sleep: {m} min idle"
    };

    public string ActiveGameBadgeText
    {
        get
        {
            if (!HasActiveGame) return string.Empty;
            string clean = ActiveGameId.StartsWith("standalone-", StringComparison.OrdinalIgnoreCase)
                ? ActiveGameId["standalone-".Length..]
                : ActiveGameId;
            return $"GAME: {clean.ToUpperInvariant()}";
        }
    }

    public string ActiveGameSettingsLabel => HasActiveGame
        ? $"Detected game: {ActiveGameId}"
        : (IsDesktopPlatform
            ? "Detected game: none (waiting for SHM / UDP SetActiveGame or process)"
            : "Detected game: none (waiting for game launch / BindService)");

    public bool HasEmsCapableDevice =>
        KillSwitchActive ||
        InstalledDevices.Any(d => d.Kind is DeviceModuleKind.TrueGearBle or DeviceModuleKind.OwoUdp);

    public string KillSwitchButtonText => IsDeveloperView
        ? (KillSwitchActive ? "START" : "STOP")
        : (KillSwitchActive ? "RESUME" : "STOP HAPTICS");

    private static readonly IReadOnlyList<(DeviceModuleKind Kind, string Name, string Subtitle, string Badge, bool IsComingSoon)> AllDeviceCatalog =
    [
        (DeviceModuleKind.TrueGearBle, "TrueGear Vest", "40 motors + 2 arm EMS", "BLE", false),
        (DeviceModuleKind.BhapticsBle, "bHaptics TactSuit", "TactSuit X40 / X16", "BLE", false),
        (DeviceModuleKind.BhapticsTactosyBle, "bHaptics Tactosy", "Arms L / R (Tactosy / TactSleeve)", "BLE", false),
        (DeviceModuleKind.OwoUdp, "OWO Skin", "EMS support requires real hardware testing before release. Support on BMAC helps fund a vest.", "UNVERIFIED · SOON", true)
    ];

    /// <summary>
    /// Parameterless constructor preserved for XAML design-time previewer.
    /// </summary>
    public MainViewModel()
    {
        _catalogService = new GitHubGameCatalogService();
        _targetPlatform = CatalogTargetPlatform.Standalone;
        AudioToHaptics = new AudioToHapticsViewModel(
            () => { },
            cb => cb(false),
            () => { },
            err => ErrorBanner = err);
        RebuildAvailableDevices();
        IsDeveloperView = true; // design-time preview shows the full console
        UpdateNetworkStatus();
        Test = new TestEventsViewModel(this);
    }

    public MainViewModel(
        IPlatformHost platformHost,
        IAppPaths appPaths,
        ILoomRuntimeController runtime,
        IGamePlatformInstaller installer)
    {
        _platformHost = platformHost ?? throw new ArgumentNullException(nameof(platformHost));
        _appPaths = appPaths ?? throw new ArgumentNullException(nameof(appPaths));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _installer = installer ?? throw new ArgumentNullException(nameof(installer));

        _targetPlatform = platformHost.Capabilities.IsDesktop
            ? CatalogTargetPlatform.DesktopAny
            : CatalogTargetPlatform.Standalone;
        _catalogService = new GitHubGameCatalogService($"{platformHost.UserAgentProduct}/{platformHost.GetAppVersionDisplay()}");

        _gameCatalogUrl = platformHost.Capabilities.DefaultCatalogUrl;
        _packsDirectory = appPaths.DefaultPacksDirectory;
        _packetHistoryFilePath = Path.Combine(appPaths.LogsDirectory, "packet_history.jsonl");
        _appVersionText = platformHost.GetAppVersionDisplay();

        AudioToHaptics = new AudioToHapticsViewModel(
            SaveAudioSettingsLive,
            cb => _platformHost.RequestAudioCaptureConsent(cb),
            () => _runtime.SendCommand(LoomIpcContract.ActionStopAudioCapture),
            err => ErrorBanner = err,
            requestStartCapture: !_platformHost.Capabilities.SupportsApkWorkflow
                ? () => _runtime.SendCommand(LoomIpcContract.ActionStartAudioCapture)
                : null,
            requestRefreshAudioDevices: _platformHost.Capabilities.SupportsAudioDeviceSelection
                ? () => _runtime.SendCommand(LoomIpcContract.ActionRefreshAudioDevices)
                : null);

        _installer.ApkInstallCompleted += OnApkInstallCompleted;
        _installer.ApkUninstallCompleted += OnApkUninstallCompleted;
        _installer.UnknownSourcesRequired += NotifyUnknownSourcesRequired;

        RebuildAvailableDevices();

        // Phone build (Standalone) opens in the simple USER view; desktop keeps the full DEV console.
        // USER view is phone-relay only; desktop and Quest builds open in the upstream DEV console.
        InitializeRelayMonitor(developerDefault: platformHost.Capabilities.IsDesktop || !platformHost.Capabilities.IsPhoneRelay);
        Test = new TestEventsViewModel(this);
    }

    private void InitializeRelayMonitor(bool developerDefault)
    {
        IsDeveloperView = developerDefault;
        _relayPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _relayPulseTimer.Tick += (_, _) => UpdateRelayIndicators();
        _relayPulseTimer.Start();
        UpdateNetworkStatus();
    }

    partial void OnIsDeveloperViewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsUserView));
        OnPropertyChanged(nameof(ViewModeBadgeText));
        OnPropertyChanged(nameof(KillSwitchButtonText));
        UpdateUserHeadline();
    }

    [RelayCommand]
    private void ShowUserView() => IsDeveloperView = false;

    [RelayCommand]
    private void ShowDeveloperView() => IsDeveloperView = true;

    partial void OnExposeIngressOnLanChanged(bool value)
    {
        if (_isLoadingConfig) return;
        IngressBindAddress = value ? "0.0.0.0" : "127.0.0.1";
        NotifyLanRelayStateChanged();
        UpdateNetworkStatus();
        UpdateUserHeadline();
    }

    partial void OnIngressBindAddressChanged(string value)
    {
        NotifyLanRelayStateChanged();
        UpdateNetworkStatus();
    }

    partial void OnIngressAccessKeyChanged(string value)
    {
        NotifyLanRelayStateChanged();
        UpdateNetworkStatus();
        UpdateUserHeadline();
    }

    private void NotifyLanRelayStateChanged()
    {
        OnPropertyChanged(nameof(ExposeIngressLabel));
        OnPropertyChanged(nameof(IsLanRelayReady));
        OnPropertyChanged(nameof(IsLanRelayOff));
        OnPropertyChanged(nameof(IsLanRelayMissingKey));
    }

    /// <summary>
    /// One-tap secure opt-in for the USER view: turns the LAN relay on and, if needed, creates
    /// a fresh access key before saving + reloading the runtime config.
    /// </summary>
    [RelayCommand]
    private void EnableLanRelay()
    {
        if (string.IsNullOrWhiteSpace(IngressAccessKey))
            IngressAccessKey = GenerateAccessKey();
        ExposeIngressOnLan = true;
        UpdateNetworkStatus();
        UpdateUserHeadline();
        SaveConfigAndReload();
    }

    [RelayCommand]
    private void RegenerateAccessKey()
    {
        IngressAccessKey = GenerateAccessKey();
        SettingsFeedbackText = "New access key generated — press SAVE & APPLY to activate it.";
    }

    private static string GenerateAccessKey() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();

    partial void OnIdleStopMinutesTextChanged(string value)
    {
        RebuildIdleStopSummary();
    }

    private void RebuildIdleStopSummary()
    {
        int m = ParsedIdleStopMinutes;
        IdleStopLabel = m < 0
            ? "Enter whole minutes (0 = never auto-stop)."
            : m == 0
                ? "Idle auto-stop OFF — the background service runs until you stop it."
                : $"Idle auto-stop: stop the background service after {m} min with no haptics input while the app is in the background (0 = off). Reopen the app to restart it.";
        OnPropertyChanged(nameof(IdleStopShortLabel));
    }

    /// <summary>Turn the WiFi relay off again: back to loopback-only and save.</summary>
    [RelayCommand]
    private void DisableLanRelay()
    {
        ExposeIngressOnLan = false;
        UpdateNetworkStatus();
        UpdateUserHeadline();
        SaveConfigAndReload();
    }

    /// <summary>Immediately stop the Android background service (disconnects BLE, saves battery).</summary>
    [RelayCommand]
    private void StopBackgroundService()
    {
        if (_runtime == null) return;
        _runtime.SendCommand(LoomIpcContract.ActionStopService);
        DebugFeedbackText = "Stop requested — background service stops now";
    }

    /// <summary>Phone UI: one of the three pairing numbers was tapped; only the one matching the PC pairs.</summary>
    [RelayCommand]
    private void ChoosePairingOption(string? choice)
    {
        if (string.IsNullOrWhiteSpace(choice)) return;
        _runtime?.SendCommand(LoomIpcContract.ActionPairingAccept, gameId: choice.Trim());
    }

    /// <summary>Phone UI: decline the PC pairing request.</summary>
    [RelayCommand]
    private void DeclinePairing()
    {
        _runtime?.SendCommand(LoomIpcContract.ActionPairingReject);
    }

    /// <summary>Restart the background service after a manual or idle auto-stop.</summary>
    [RelayCommand]
    private void StartBackgroundService()
    {
        if (_runtime == null) return;
        // One startForegroundService() call carrying UI_ATTACHED: the service's OnCreate promotes
        // it and OnStartCommand then marks the UI attached and broadcasts status. Avoids sending
        // two start requests back to back for the same restart.
        _runtime.SendCommand(LoomIpcContract.ActionUiAttached);
        ServiceBadgeText = "STARTING...";
        ServiceStatusBrush = UiPalette.StatusWarning;
        DebugFeedbackText = "Start requested — background service starting";
    }

    /// <summary>Called every 250 ms: drives the "events received" pulse and last-event age on both views.</summary>
    private void UpdateRelayIndicators()
    {
        if (_disposed) return;
        DateTime now = DateTime.UtcNow;
        // No status broadcast for 2.5 s while the UI is attached -> the service stopped/died.
        if (_serviceOnline && _lastServiceStatusUtc != DateTime.MinValue &&
            (now - _lastServiceStatusUtc).TotalSeconds > 2.5)
        {
            _serviceOnline = false;
            ServiceBadgeText = "OFFLINE";
            ServiceStatusBrush = UiPalette.StatusDisconnected;
            OnPropertyChanged(nameof(IsServiceOnline));
            OnPropertyChanged(nameof(IsServiceStopped));
        }
        bool receiving = _lastPacketUtc != DateTime.MinValue
                         && (now - _lastPacketUtc).TotalMilliseconds < 1500;
        if (IsReceivingEvents != receiving)
        {
            IsReceivingEvents = receiving;
            EventLinkBrush = receiving ? UiPalette.StatusConnected : UiPalette.StatusDisconnected;
            EventLinkStatusText = receiving
                ? "RECEIVING EVENTS"
                : (_lastPacketUtc == DateTime.MinValue ? "WAITING FOR PC" : "IDLE (NO EVENTS)");
        }
        LastEventText = _lastPacketUtc == DateTime.MinValue
            ? "no events yet"
            : $"last event {(now - _lastPacketUtc).TotalSeconds:0.0} s ago";

        // Events-per-minute over a 3 s window (DEV diagnostics).
        if (_rateWindowUtc == DateTime.MinValue)
        {
            _rateWindowUtc = now;
            _rateWindowPackets = ReceivedPackets;
        }
        else if ((now - _rateWindowUtc).TotalSeconds >= 3.0)
        {
            double elapsed = (now - _rateWindowUtc).TotalSeconds;
            double perMin = (ReceivedPackets - _rateWindowPackets) * 60.0 / elapsed;
            EventRateText = perMin < 0.05 ? "0 evt/min" : $"{perMin:0.#} evt/min";
            _rateWindowUtc = now;
            _rateWindowPackets = ReceivedPackets;
        }
        if ((now - _lastNetRefreshUtc).TotalSeconds >= 3.0)
        {
            // Keep the LAN IP / relay line fresh when WiFi comes up or the address changes.
            _lastNetRefreshUtc = now;
            UpdateNetworkStatus();
        }
        PcLinkDebugText = $"PC link: {EventLinkStatusText} · {EventRateText} · {LastEventText}";
        UpdateUserHeadline();
    }

    /// <summary>One glanceable sentence + next step for the simple USER view.</summary>
    private void UpdateUserHeadline()
    {
        (string text, string hint, IBrush brush) = _killSwitchEngaged
            ? ("Haptics stopped", "Kill switch is on — press RESUME in the top bar to allow output.", UiPalette.StatusWarning)
            : !_serviceOnline
                ? ("Engine offline", "The haptics engine is not running — open DEV view or check SETTINGS.", UiPalette.StatusDisconnected)
                : IsPairingPending
                    ? ("PC wants to pair — pick the matching number", "Tap the number in FROM YOUR PC that matches the code shown in the PC app. A wrong pick cancels.", UiPalette.StatusWarning)
                    : _trueGearReleased
                    ? ("Vest released to PC", "Phone auto-connect is OFF so the PC can connect to the vest directly over Bluetooth. Tap RECONNECT VEST to take it back.", UiPalette.StatusWarning)
                    : IsReceivingEvents && IsVestConnected
                    ? ("Live — haptics are going to the vest", "Events are arriving from the PC and the vest is connected.", UiPalette.StatusConnected)
                    : IsReceivingEvents
                        ? ("Events arriving — vest not connected", "Connect the vest with the button in the VEST card.", UiPalette.StatusWarning)
                        : !IsLanRelayReady
                            ? ("PC link is off", "Enable the PC link in FROM YOUR PC so this phone can receive the relay from your PC.", UiPalette.StatusWarning)
                            : IsVestConnected
                                ? ("Vest connected — waiting for the PC", "Start a game or mod on the PC and run the relay command shown in FROM YOUR PC.", UiPalette.StatusConnected)
                                : ("Idle — nothing connected yet", "Connect the vest, then start the PC relay (or run TEST in DEV view).", UiPalette.StatusDisconnected);
        UserHeadlineText = text;
        UserStatusHintText = hint;
        UserHeadlineBrush = brush;
    }

    private void UpdateNetworkStatus()
    {
        string bind = string.IsNullOrWhiteSpace(IngressBindAddress) ? "127.0.0.1" : IngressBindAddress.Trim();
        bool lan = bind is "0.0.0.0" or "::";
        bool keySet = !string.IsNullOrWhiteSpace(IngressAccessKey);
        (string? ip, string iface) = GetLanEndpoint();
        string? ip6 = GetLanIpv6Endpoint();
        string ipText = ip is null
            ? "no LAN IPv4 found (WiFi off?)"
            : $"{ip}{(iface.Length > 0 ? $" ({iface})" : "")}";
        string ip6Text = ip6 is null ? string.Empty : $" · IPv6 [{ip6}]";
        if (lan && keySet)
        {
            NetworkStatusText =
                $"LAN relay ON: {ipText}{ip6Text} · ws :{_cfgTrueGearPort} + bHaptics WS :15881/15882/14801 + LH UDP :19800 · bind {bind} · access key required · OWO/GSI: loopback only";
            UserEndpointText = ip is not null
                ? $"ws://{ip}:{_cfgTrueGearPort}"
                : ip6 is not null ? $"ws://[{ip6}]:{_cfgTrueGearPort}" : "ws://<phone-ip>:18233";
            UserRelayHintText = $"Run on the PC: {BuildRelayCommandText(ip)}";
        }
        else if (lan)
        {
            NetworkStatusText =
                $"LAN relay ON but NO access key: bind {bind} — every LAN client is rejected until a key exists (SETTINGS → NEW KEY) · IP: {ipText}{ip6Text}";
            UserEndpointText = "LAN on, but no access key yet";
            UserRelayHintText = "Tap CREATE KEY to generate one and restart the relay.";
        }
        else
        {
            NetworkStatusText =
                $"PC link OFF (loopback {bind} only) — enable the LAN relay in SETTINGS or in the USER view · LAN IP: {ipText}{ip6Text}";
            UserEndpointText = "PC link is off";
            UserRelayHintText = "Enable it to accept haptics events from the PC relay on this WiFi. Protected by an access key.";
        }
    }

    /// <summary>The exact command line to run on the PC (includes the access key when set).</summary>
    public string BuildRelayCommandText(string? ip = null)
    {
        ip ??= GetLanEndpoint().Ip;
        string keyPart = string.IsNullOrWhiteSpace(IngressAccessKey) ? string.Empty : $" --key {IngressAccessKey.Trim()}";
        return $"python truegear_relay.py {ip ?? "<phone-ip>"}{keyPart}";
    }

    private string BuildEmulatorSummary()
    {
        return $"Emulators: TrueGear {(EnableTrueGearEmulator ? "ON" : "OFF")} ws :{_cfgTrueGearPort}" +
               $" · UDP ABI :{_cfgUdpPort}" +
               $" · bHaptics {(EnableBhapticsEmulator ? "ON" : "OFF")}" +
               $" · OWO {(EnableOwoEmulator ? "ON" : "OFF")}" +
               $" · CS2 GSI {(EnableCs2GsiBridge ? "ON" : "OFF")}" +
               $" · LAN relay {(ExposeIngressOnLan ? (string.IsNullOrWhiteSpace(IngressAccessKey) ? "ON (NO KEY)" : "ON (key required)") : "OFF")} ({IngressBindAddress})";
    }

    /// <summary>Multi-line snapshot for copy/paste into a bug report (DEV -> DEBUG -> COPY DIAGNOSTICS).</summary>
    public string BuildDiagnosticsText()
    {
        var sb = new System.Text.StringBuilder(640);
        sb.AppendLine($"LibreHaptics Phone Relay {AppVersionText} · {PlatformBadgeText} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Service: {ServiceBadgeText} · Kill switch: {(KillSwitchActive ? "ENGAGED" : "off")}");
        sb.AppendLine($"Idle auto-stop: {(ParsedIdleStopMinutes < 0 ? "invalid input" : ParsedIdleStopMinutes == 0 ? "OFF" : ParsedIdleStopMinutes + " min")} (background service; phone build)");
        sb.AppendLine($"LAN pairing: {(IsPairingPending ? $"PENDING options {PairingOption1} {PairingOption2} {PairingOption3} ({PairingClientText})" : "idle")}");
        sb.AppendLine($"Clock: {ClockStatusText} · Voices: {ActiveVoices}");
        sb.AppendLine(UdpStatusText);
        sb.AppendLine(BleDiagnosticsText);
        sb.AppendLine(NetworkStatusText);
        sb.AppendLine(PcLinkDebugText);
        sb.AppendLine($"Vest release to PC: {(_trueGearReleased ? "ON (auto-connect off)" : "off (phone auto-connect on)")}");
        sb.AppendLine($"{VestLinkStatusText} · {VestBatteryText}");
        sb.AppendLine(EmulatorSummaryText);
        sb.AppendLine($"Safety: {SafetySummaryText} · Peak EMS Q: {PeakChargeUc:F2} µC");
        sb.AppendLine(string.IsNullOrWhiteSpace(ErrorBanner) ? "Errors: (none)" : $"Errors: {ErrorBanner}");
        foreach (var w in EmulatorPortWarnings) sb.AppendLine($"Port warning: {w}");
        return sb.ToString().TrimEnd();
    }

    public void MarkDiagnosticsCopied() => DebugFeedbackText = $"Diagnostics copied {DateTime.Now:HH:mm:ss}";

    private static (string? Ip, string Iface) GetLanEndpoint()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    string s = ua.Address.ToString();
                    if (s.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    return (s, ni.Name);
                }
            }
        }
        catch
        {
            // network enumeration can throw on restricted Android builds; the UI just shows "no LAN IPv4"
        }
        return (null, string.Empty);
    }

    private static string? GetLanIpv6Endpoint()
    {
        try
        {
            string? linkLocal = null;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) continue;
                    var a = ua.Address;
                    if (System.Net.IPAddress.IsLoopback(a)) continue;
                    if (a.IsIPv6LinkLocal) { linkLocal ??= a.ToString(); continue; }
                    return a.ToString();
                }
            }
            return linkLocal;
        }
        catch
        {
            return null;
        }
    }

    partial void OnSelectedFilterIndexChanged(int value) => RebuildFilteredGames();
    partial void OnSelectedSortIndexChanged(int value) => RebuildFilteredGames();

    partial void OnSelectedDesktopTargetFilterIndexChanged(int value)
    {
        var effectivePlatform = GetEffectiveCatalogPlatform();
        foreach (var game in _allGames)
        {
            game.SetTargetPlatform(effectivePlatform);
        }

        RebuildFilteredGames();
        if (_allGames.Count > 0)
        {
            _ = RefreshAllGameInstallStatesAsync();
        }
    }

    partial void OnSearchQueryChanged(string value) => RebuildFilteredGames();

    private CatalogTargetPlatform GetEffectiveCatalogPlatform()
    {
        if (!IsDesktopPlatform)
            return CatalogTargetPlatform.Standalone;

        return SelectedDesktopTargetFilterIndex switch
        {
            1 => CatalogTargetPlatform.Pcvr,
            2 => CatalogTargetPlatform.Pc,
            _ => _targetPlatform
        };
    }
    partial void OnSettingsFeedbackTextChanged(string value) => OnPropertyChanged(nameof(HasSettingsFeedback));

    partial void OnKillSwitchActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(KillSwitchButtonText));
        OnPropertyChanged(nameof(HasEmsCapableDevice));
    }

    partial void OnActiveGameIdChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveGame));
        OnPropertyChanged(nameof(ActiveGameBadgeText));
        OnPropertyChanged(nameof(ActiveGameSettingsLabel));
    }

    partial void OnSelectedPackOptionChanged(PackSelectionOption? value)
    {
        if (_isLoadingConfig || value == null) return;
        ActivePackPath = value.FilePath;
    }

    partial void OnSelectedNormalClockIndexChanged(int value)
    {
        if (_isLoadingConfig) return;
        int normalHz = NormalClockHzValues[Math.Clamp(value, 0, NormalClockHzValues.Length - 1)];
        int combatIdx = Math.Clamp(SelectedCombatClockIndex, 0, CombatClockHzValues.Length - 1);
        if (CombatClockHzValues[combatIdx] < normalHz)
        {
            int match = Array.FindIndex(CombatClockHzValues, hz => hz >= normalHz);
            if (match >= 0) SelectedCombatClockIndex = match;
        }
    }

    partial void OnSelectedCombatClockIndexChanged(int value)
    {
        if (_isLoadingConfig) return;
        int combatHz = CombatClockHzValues[Math.Clamp(value, 0, CombatClockHzValues.Length - 1)];
        int normalIdx = Math.Clamp(SelectedNormalClockIndex, 0, NormalClockHzValues.Length - 1);
        if (NormalClockHzValues[normalIdx] > combatHz)
        {
            int match = Array.FindLastIndex(NormalClockHzValues, hz => hz <= combatHz);
            if (match >= 0) SelectedNormalClockIndex = match;
        }
    }

    private static int FindClosestIndex(int[] options, int targetHz)
    {
        int bestIdx = 0;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < options.Length; i++)
        {
            int diff = Math.Abs(options[i] - targetHz);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    public void LoadFromDisk()
    {
        if (_platformHost == null || _appPaths == null) return;

        AppVersionText = _platformHost.GetAppVersionDisplay();
        _isLoadingConfig = true;
        try
        {
            var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
            ApplyConfigToProperties(cfg);
            _lastSavedCatalogUrl = cfg.GameCatalogUrl;
            _ = RefreshAvailablePacksAsync();
            AudioToHaptics.LoadFromConfig(cfg);

            InstalledDevices.Clear();
            var moduleNames = cfg.InstalledDeviceModules is { Count: > 0 }
                ? cfg.InstalledDeviceModules
                : InferLegacyModules(cfg);

            foreach (string rawKind in moduleNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<DeviceModuleKind>(rawKind, ignoreCase: true, out var kind) &&
                    kind != DeviceModuleKind.OwoUdp)
                {
                    var vm = CreateModuleViewModel(kind);
                    vm.LoadFromConfig(cfg);
                    InstalledDevices.Add(vm);
                }
            }

            if (InstalledDevices.Count == 0)
            {
                var fallback = CreateModuleViewModel(DeviceModuleKind.TrueGearBle);
                fallback.LoadFromConfig(cfg);
                InstalledDevices.Add(fallback);
            }

            RebuildAvailableDevices();
            OnPropertyChanged(nameof(HasEmsCapableDevice));
        }
        finally
        {
            _isLoadingConfig = false;
        }

        _ = RefreshCatalogAsync();
    }

    private void ApplyConfigToProperties(PlayerConfig cfg)
    {
        EmsMaxCurrentMa = cfg.EmsMaxCurrentMa;
        BusGainCriticalPct = Math.Clamp(cfg.BusGainCriticalPct, 0, 150);
        BusGainRecoilPct = Math.Clamp(cfg.BusGainRecoilPct, 0, 150);
        BusGainEnvPct = Math.Clamp(cfg.BusGainEnvPct, 0, 150);
        BusGainVitalsPct = Math.Clamp(cfg.BusGainVitalsPct, 0, 150);
        BusGainUiPct = Math.Clamp(cfg.BusGainUiPct, 0, 150);
        GameCatalogUrl = cfg.GameCatalogUrl;
        PacksDirectory = cfg.PacksDirectory;
        ActivePackPath = cfg.ActivePackPath;
        DebugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
        SelectedNormalClockIndex = FindClosestIndex(NormalClockHzValues, cfg.DspNormalFrequencyHz);
        SelectedCombatClockIndex = FindClosestIndex(CombatClockHzValues, cfg.DspCombatFrequencyHz);
        MinimizeToTrayOnClose = cfg.MinimizeToTrayOnClose;
        StartMinimized = cfg.StartMinimized;
        AutostartWithOs = cfg.AutostartWithOs;
        EnableSharedMemoryIpc = cfg.EnableSharedMemoryIpc;
        EnableBhapticsEmulator = cfg.EnableBhapticsEmulator;
        EnableTrueGearEmulator = cfg.EnableTrueGearEmulator;
        EnableOwoEmulator = cfg.EnableOwoEmulator;
        EnableCs2GsiBridge = cfg.EnableCs2GsiBridge;
        IngressBindAddress = string.IsNullOrWhiteSpace(cfg.IngressBindAddress) ? "127.0.0.1" : cfg.IngressBindAddress.Trim();
        IngressAccessKey = cfg.IngressAccessKey ?? string.Empty;
        ExposeIngressOnLan = IngressBindAddress is "0.0.0.0" or "::";
        IdleStopMinutesText = Math.Clamp(cfg.IdleStopMinutes, 0, 1440).ToString();
        RebuildIdleStopSummary();
        _cfgTrueGearPort = cfg.VirtualTrueGearListenPort > 0 ? cfg.VirtualTrueGearListenPort : 18233;
        _cfgUdpPort = cfg.LocalUdpEventPort > 0 ? cfg.LocalUdpEventPort : 19800;
        UpdateNetworkStatus();
        EmulatorSummaryText = BuildEmulatorSummary();
    }

    private static List<string> InferLegacyModules(PlayerConfig cfg)
    {
        var list = new List<string>();
        if (cfg.TrueGearBleEnabled) list.Add(nameof(DeviceModuleKind.TrueGearBle));
        if (cfg.BhapticsBleEnabled) list.Add(nameof(DeviceModuleKind.BhapticsBle));
        if (cfg.BhapticsTactosyEnabled) list.Add(nameof(DeviceModuleKind.BhapticsTactosyBle));
        if (list.Count == 0) list.Add(nameof(DeviceModuleKind.TrueGearBle));
        return list;
    }

    private void SendCommandToRuntime(string action, string? bleAddress)
        => _runtime?.SendCommand(action, bleAddress: bleAddress);

    private DeviceModuleViewModel CreateModuleViewModel(DeviceModuleKind kind) => kind switch
    {
        DeviceModuleKind.TrueGearBle => new TrueGearDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload, SendCommandToRuntime, SaveTrueGearIntensityLive, Capabilities.IsPhoneRelay),
        DeviceModuleKind.BhapticsBle => new BhapticsDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload, SendCommandToRuntime, SaveBhapticsIntensityLive),
        DeviceModuleKind.BhapticsTactosyBle => new BhapticsTactosyDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload, SendCommandToRuntime, SaveBhapticsIntensityLive),
        DeviceModuleKind.OwoUdp => new OwoDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload, SendCommandToRuntime),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        ClockMode = dto.ClockMode;
        ClockFrequencyHz = dto.ClockFrequencyHz;
        ActiveGameId = string.IsNullOrWhiteSpace(dto.ActiveGameId) ? "*" : dto.ActiveGameId;
        ActiveVoices = dto.ActiveVoices;
        if (dto.ReceivedPackets > _lastObservedPacketCount && dto.ReceivedPackets > 0)
        {
            _lastPacketUtc = DateTime.UtcNow; // fresh events from the PC -> "receiving" pulse
        }
        _lastObservedPacketCount = dto.ReceivedPackets;
        ReceivedPackets = dto.ReceivedPackets;
        PeakChargeUc = dto.PeakChargeUc;
        KillSwitchActive = dto.KillSwitchActive;
        _serviceOnline = dto.EngineRunning;
        _lastServiceStatusUtc = DateTime.UtcNow;
        OnPropertyChanged(nameof(IsServiceOnline));
        OnPropertyChanged(nameof(IsServiceStopped));

        // LAN pairing prompt forwarded from the service (PC relay wants to pair -> code shown in USER view)
        if (IsPairingPending != dto.PairingPending)
        {
            IsPairingPending = dto.PairingPending;
            UpdateUserHeadline();
        }
        if (_trueGearReleased != dto.TrueGearReleased)
        {
            _trueGearReleased = dto.TrueGearReleased;
            UpdateUserHeadline();
        }
        List<string> pairingOptions = dto.PairingPending ? (dto.PairingOptions ?? new List<string>()) : new List<string>();
        PairingOption1 = pairingOptions.Count > 0 ? pairingOptions[0] : string.Empty;
        PairingOption2 = pairingOptions.Count > 1 ? pairingOptions[1] : string.Empty;
        PairingOption3 = pairingOptions.Count > 2 ? pairingOptions[2] : string.Empty;
        PairingClientText = dto.PairingPending
            ? (string.IsNullOrWhiteSpace(dto.PairingRemote) ? dto.PairingClient : $"{dto.PairingClient} · {dto.PairingRemote}")
            : string.Empty;

        // Access key exchanged by the pairing flow arrives via the status snapshot; follow it unless empty (manual edits stay untouched).
        if (dto.IngressAccessKey is not null && !string.Equals(dto.IngressAccessKey, _lastDtoAccessKey, StringComparison.Ordinal))
        {
            _lastDtoAccessKey = dto.IngressAccessKey;
            if (!string.Equals(IngressAccessKey, dto.IngressAccessKey, StringComparison.Ordinal))
                IngressAccessKey = dto.IngressAccessKey;
        }
        _killSwitchEngaged = dto.KillSwitchActive;

        ClockStatusText = $"{dto.ClockMode} ({dto.ClockFrequencyHz} Hz)";
        ShmStatusText = dto.ShmReady
            ? $"SHM READY: {dto.ShmChannelName} (dropped: {dto.ShmDroppedPackets})"
            : "SHM: off / unavailable";
        UdpStatusText = dto.UdpBoundPort > 0
            ? $"UDP :{dto.UdpBoundPort} listening"
            : "UDP ingress inactive";
        SafetySummaryText = $"Clamped: {dto.SafetyClampedCount} · Anti-tetanus: {dto.SafetyAntiTetanusCount} · Watchdog: {dto.SafetyWatchdogCount}" +
                            (dto.SafetyAntiTetanusResting ? " [RESTING]" : string.Empty);
        string bleBase = dto.BleTotalWrites > 0
            ? $"BLE TX: {dto.BleTotalWrites - dto.BleFailedWrites} ok · {dto.BleFailedWrites} fail ({dto.BleTimeoutWrites} timeout) · {dto.BleAverageWriteMs:F1} ms avg"
            : "BLE TX: idle";
        if (!string.IsNullOrWhiteSpace(dto.BleLastFailureSummary))
            bleBase += $" · Last: {dto.BleLastFailureSummary}";
        if (dto.LoomQueueDroppedEvents > 0)
            bleBase += $" · Queue drops: {dto.LoomQueueDroppedEvents}";
        BleDiagnosticsText = bleBase;
        TrackedGameProcessText = !string.IsNullOrWhiteSpace(dto.TrackedGameProcessName)
            ? $"Tracked process: {dto.TrackedGameProcessName}"
            : "Tracked process: none";
        GlobalHotkeyStatusText = string.IsNullOrWhiteSpace(dto.GlobalHotkeyStatus)
            ? GlobalHotkeySummary
            : dto.GlobalHotkeyStatus;

        SyncStringList(EmulatorPortWarnings, dto.EmulatorPortWarnings, () => OnPropertyChanged(nameof(HasEmulatorPortWarnings)));

        if (!string.Equals(_lastServiceError, dto.LastError, StringComparison.Ordinal))
        {
            _lastServiceError = dto.LastError;
            if (!string.IsNullOrWhiteSpace(dto.LastError))
            {
                ErrorBanner = dto.LastError;
            }
        }

        if (dto.KillSwitchActive)
        {
            ServiceBadgeText = "STOPPED";
            ServiceStatusBrush = UiPalette.StatusDanger;
        }
        else if (dto.EngineRunning)
        {
            ServiceBadgeText = $"ONLINE · {dto.ClockMode}";
            ServiceStatusBrush = UiPalette.StatusConnected;
        }
        else
        {
            ServiceBadgeText = "OFFLINE";
            ServiceStatusBrush = UiPalette.StatusDisconnected;
        }

        if (!string.IsNullOrWhiteSpace(dto.LiveVestPreviewBase64))
        {
            try
            {
                byte[] decoded = Convert.FromBase64String(dto.LiveVestPreviewBase64);
                if (decoded.Length == 42 && !decoded.AsSpan().SequenceEqual(LiveVestLevels))
                {
                    LiveVestLevels = decoded;
                    int activeMotors = 0;
                    for (int i = 0; i < 40; i++)
                    {
                        if (decoded[i] > 8) activeMotors++;
                    }
                    ActiveVestChannelsText = $"ACTIVE: {activeMotors}/40";
                }
            }
            catch
            {
            }
        }

        foreach (var device in InstalledDevices)
        {
            device.ApplyServiceStatus(dto);
        }

        // Phone relay USER view: reflect the TrueGear vest link directly from the device module.
        var vest = InstalledDevices.OfType<TrueGearDeviceViewModel>().FirstOrDefault();
        if (!ReferenceEquals(PrimaryVest, vest)) PrimaryVest = vest;
        bool vestConnected = vest?.IsConnected == true;
        if (IsVestConnected != vestConnected)
        {
            IsVestConnected = vestConnected;
            VestLinkStatusText = vestConnected ? "VEST CONNECTED" : "VEST NOT CONNECTED";
            VestLinkBrush = vestConnected ? UiPalette.StatusConnected : UiPalette.StatusDisconnected;
        }
        VestBatteryText = vest?.BatteryText ?? "Battery: --";

        AudioToHaptics.ApplyServiceStatus(dto);

        if (!string.IsNullOrWhiteSpace(dto.PacketHistoryFilePath))
        {
            PacketHistoryFilePath = dto.PacketHistoryFilePath;
        }

        SyncStringList(RecentPacketLogs, dto.RecentPacketLogs, () => OnPropertyChanged(nameof(HasNoPacketLogs)));
    }

    private static void SyncStringList(ObservableCollection<string> target, List<string>? incoming, Action onEmptinessChanged)
    {
        int incomingCount = incoming?.Count ?? 0;
        if (incomingCount == target.Count)
        {
            bool identical = true;
            for (int i = 0; i < incomingCount; i++)
            {
                if (!string.Equals(target[i], incoming![i], StringComparison.Ordinal))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return;
        }

        bool hadEmpty = target.Count == 0;
        target.Clear();
        if (incoming != null)
        {
            foreach (string line in incoming)
            {
                target.Add(line);
            }
        }

        if (hadEmpty != (target.Count == 0))
        {
            onEmptinessChanged();
        }
    }

    [RelayCommand]
    private void ToggleKillSwitch()
    {
        if (_runtime == null) return;

        if (KillSwitchActive)
        {
            _runtime.SendCommand(LoomIpcContract.ActionResetKillSwitch);
        }
        else
        {
            _runtime.SendCommand(LoomIpcContract.ActionKillSwitch);
        }
    }

    [RelayCommand]
    private void SendTestPulse()
    {
        _runtime?.SendCommand(LoomIpcContract.ActionTestPulse);
    }

    [RelayCommand]
    private void ClearPacketHistory()
    {
        RecentPacketLogs.Clear();
        OnPropertyChanged(nameof(HasNoPacketLogs));
        _runtime?.SendCommand(LoomIpcContract.ActionClearPacketHistory);
    }

    [RelayCommand]
    private void DismissErrorBanner()
    {
        ErrorBanner = string.Empty;
    }

    // --- Navigation & Modals ---

    [RelayCommand]
    private void OpenSettings()
    {
        _ = RefreshAvailablePacksAsync();
        IsAddDeviceOpen = false;
        SettingsFeedbackText = string.Empty;
        SelectedWorkspaceTabIndex = IsPhoneRelayBuild ? 4 : 3; // SETTINGS tab (phone has TEST at 3)
    }

    [RelayCommand]
    private void ResetMixerBuses()
    {
        BusGainCriticalPct = 100;
        BusGainRecoilPct = 100;
        BusGainEnvPct = 100;
        BusGainVitalsPct = 100;
        BusGainUiPct = 100;
    }

    private async Task RefreshAvailablePacksAsync()
    {
        string packsDir = PacksDirectory;
        string currentPath = ActivePackPath?.Trim() ?? string.Empty;
        string? fallbackBaseDir = _appPaths?.ConfigDirectory;

        var foundPaths = await Task.Run(() =>
        {
            var paths = new List<string>();
            var candidateRoots = new List<string>();
            if (!string.IsNullOrWhiteSpace(packsDir))
            {
                candidateRoots.Add(packsDir.Trim());
                candidateRoots.Add(Path.Combine(packsDir.Trim(), "packs"));
            }

            if (!string.IsNullOrWhiteSpace(fallbackBaseDir))
            {
                string storageDir = GitHubGameCatalogService.GetPacksStorageDir(fallbackBaseDir, packsDir);
                if (!string.IsNullOrWhiteSpace(storageDir))
                {
                    candidateRoots.Add(storageDir);
                }
            }

            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in candidateRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string file in Directory.EnumerateFiles(root, "*.lhfxpack", enumOpts))
                    {
                        if (seen.Add(file))
                        {
                            paths.Add(file);
                        }
                    }
                }
                catch
                {
                }
            }

            paths.Sort(StringComparer.OrdinalIgnoreCase);
            return paths;
        }).ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var prevLoading = _isLoadingConfig;
            _isLoadingConfig = true;
            try
            {
                AvailablePackOptions.Clear();
                var autoOption = new PackSelectionOption("Auto (follow active game)", string.Empty);
                AvailablePackOptions.Add(autoOption);

                PackSelectionOption? matched = string.IsNullOrEmpty(currentPath) ? autoOption : null;
                foreach (string path in foundPaths)
                {
                    string fileName = Path.GetFileName(path);
                    string? parentName = Path.GetFileName(Path.GetDirectoryName(path));
                    string label = !string.IsNullOrWhiteSpace(parentName) && !string.Equals(parentName, "packs", StringComparison.OrdinalIgnoreCase)
                        ? $"{fileName} ({parentName})"
                        : fileName;
                    var opt = new PackSelectionOption(label, path);
                    AvailablePackOptions.Add(opt);
                    if (matched == null && string.Equals(path, currentPath, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = opt;
                    }
                }

                if (matched == null && !string.IsNullOrEmpty(currentPath))
                {
                    var customOpt = new PackSelectionOption($"{Path.GetFileName(currentPath)} (custom)", currentPath);
                    AvailablePackOptions.Add(customOpt);
                    matched = customOpt;
                }

                SelectedPackOption = matched ?? autoOption;
            }
            finally
            {
                _isLoadingConfig = prevLoading;
            }
        });
    }

    [RelayCommand]
    private void OpenAddDevice()
    {
        RebuildAvailableDevices();
        IsAddDeviceOpen = true;
    }

    [RelayCommand]
    private void CloseOverlays()
    {
        IsAddDeviceOpen = false;
    }

    [RelayCommand]
    private void RevertSettings()
    {
        RevertUnsavedSettingsFromDisk();
        SettingsFeedbackText = "Reverted to saved configuration.";
    }

    private void RevertUnsavedSettingsFromDisk()
    {
        if (_appPaths == null || _platformHost == null) return;

        bool prev = _isLoadingConfig;
        _isLoadingConfig = true;
        try
        {
            var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
            ApplyConfigToProperties(cfg);
        }
        finally
        {
            _isLoadingConfig = prev;
        }
    }

    // --- Hardware modules ---

    [RelayCommand]
    private void AddDeviceModule(DeviceModuleKind kind)
    {
        if (kind == DeviceModuleKind.OwoUdp || InstalledDevices.Any(d => d.Kind == kind))
        {
            IsAddDeviceOpen = false;
            return;
        }

        var vm = CreateModuleViewModel(kind);
        if (_appPaths != null && _platformHost != null)
        {
            vm.LoadFromConfig(PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory));
        }

        InstalledDevices.Add(vm);
        RebuildAvailableDevices();
        OnPropertyChanged(nameof(HasEmsCapableDevice));
        IsAddDeviceOpen = false;
        SaveConfigAndReload();
    }

    private void RemoveDeviceModule(DeviceModuleViewModel module)
    {
        if (InstalledDevices.Remove(module))
        {
            RebuildAvailableDevices();
            OnPropertyChanged(nameof(HasEmsCapableDevice));
            SaveConfigAndReload();
        }
    }

    private void RebuildAvailableDevices()
    {
        AvailableDevicesToAdd.Clear();
        foreach (var opt in AllDeviceCatalog)
        {
            if (InstalledDevices.All(d => d.Kind != opt.Kind))
            {
                AvailableDevicesToAdd.Add(new AvailableDeviceOption(
                    opt.Kind,
                    opt.Name,
                    opt.Subtitle,
                    opt.Badge,
                    AddDeviceModule,
                    opt.IsComingSoon));
            }
        }
        OnPropertyChanged(nameof(HasNoAvailableDevicesToAdd));
    }

    // --- Settings persistence & Catalog tools ---

    [RelayCommand]
    private void SaveSettings()
    {
        bool urlChanged = !string.Equals(_lastSavedCatalogUrl, GameCatalogUrl?.Trim(), StringComparison.OrdinalIgnoreCase);

        if (_platformHost?.Capabilities.IsDesktop == true)
        {
            if (!_platformHost.SetAutostartEnabled(AutostartWithOs, StartMinimized, out string? autostartError) &&
                !string.IsNullOrWhiteSpace(autostartError))
            {
                ErrorBanner = autostartError;
            }
        }

        SaveConfigAndReload();
        SettingsFeedbackText = "Settings saved and applied.";

        if (urlChanged)
        {
            _ = RefreshCatalogAsync();
        }
    }

    [RelayCommand]
    private void ResetDefaultCatalogUrl()
    {
        GameCatalogUrl = Capabilities.DefaultCatalogUrl;
        SaveConfigAndReload();
        SettingsFeedbackText = "Default catalog URL restored.";
        _ = RefreshCatalogAsync();
    }

    [RelayCommand]
    private void ClearCatalogCache()
    {
        if (_appPaths != null)
        {
            GitHubGameCatalogService.ClearCache(_appPaths.ConfigDirectory);
        }
        SettingsFeedbackText = "Catalog cache cleared.";
        _ = RefreshCatalogAsync();
    }

    private void SaveConfigAndReload()
    {
        if (_isLoadingConfig || _appPaths == null || _platformHost == null) return;

        var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);

        cfg.TrueGearBleEnabled = false;
        cfg.BhapticsBleEnabled = false;
        cfg.BhapticsTactosyEnabled = false;
        cfg.OwoEnabled = false;
        cfg.InstalledDeviceModules = InstalledDevices.Select(d => d.ConfigKey).ToList();

        foreach (var device in InstalledDevices)
        {
            device.WriteToConfig(cfg);
        }

        cfg.EmsMaxCurrentMa = Math.Clamp(EmsMaxCurrentMa, 0f, 80f);
        cfg.BusGainCriticalPct = Math.Clamp(BusGainCriticalPct, 0, 150);
        cfg.BusGainRecoilPct = Math.Clamp(BusGainRecoilPct, 0, 150);
        cfg.BusGainEnvPct = Math.Clamp(BusGainEnvPct, 0, 150);
        cfg.BusGainVitalsPct = Math.Clamp(BusGainVitalsPct, 0, 150);
        cfg.BusGainUiPct = Math.Clamp(BusGainUiPct, 0, 150);
        cfg.DspNormalFrequencyHz = NormalClockHzValues[Math.Clamp(SelectedNormalClockIndex, 0, NormalClockHzValues.Length - 1)];
        cfg.DspCombatFrequencyHz = Math.Max(
            cfg.DspNormalFrequencyHz,
            CombatClockHzValues[Math.Clamp(SelectedCombatClockIndex, 0, CombatClockHzValues.Length - 1)]);
        cfg.GameCatalogUrl = GameCatalogUrl?.Trim() ?? string.Empty;
        _lastSavedCatalogUrl = cfg.GameCatalogUrl;
        cfg.PacksDirectory = string.IsNullOrWhiteSpace(PacksDirectory)
            ? _appPaths.DefaultPacksDirectory
            : PacksDirectory.Trim();
        cfg.ActivePackPath = ActivePackPath?.Trim() ?? string.Empty;
        cfg.DebugLogPacketsToDisk = DebugLogPacketsToDisk;

        cfg.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        cfg.StartMinimized = StartMinimized;
        cfg.AutostartWithOs = AutostartWithOs;
        cfg.EnableSharedMemoryIpc = EnableSharedMemoryIpc;
        cfg.EnableBhapticsEmulator = EnableBhapticsEmulator;
        cfg.EnableTrueGearEmulator = EnableTrueGearEmulator;
        cfg.EnableOwoEmulator = EnableOwoEmulator;
        cfg.EnableCs2GsiBridge = EnableCs2GsiBridge;
        cfg.IngressBindAddress = ExposeIngressOnLan ? "0.0.0.0" : "127.0.0.1";
        cfg.IngressAccessKey = IngressAccessKey?.Trim() ?? string.Empty;
        cfg.IdleStopMinutes = ParsedIdleStopMinutes < 0 ? 10 : ParsedIdleStopMinutes;
        IdleStopMinutesText = cfg.IdleStopMinutes.ToString();
        EmulatorSummaryText = BuildEmulatorSummary();

        AudioToHaptics.WriteToConfig(cfg);

        PlayerConfigStore.Save(_appPaths.ConfigDirectory, cfg);
        _runtime?.SendCommand(LoomIpcContract.ActionReloadConfig);
    }

    private void SaveAudioSettingsLive()
    {
        if (_isLoadingConfig || _appPaths == null || _platformHost == null) return;

        var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
        AudioToHaptics.WriteToConfig(cfg);
        PlayerConfigStore.Save(_appPaths.ConfigDirectory, cfg);
        _runtime?.SendCommand(LoomIpcContract.ActionUpdateAudioSettings);
    }

    private void SaveTrueGearIntensityLive()
    {
        if (_isLoadingConfig || _appPaths == null || _platformHost == null) return;

        var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
        foreach (var tg in InstalledDevices.OfType<TrueGearDeviceViewModel>())
        {
            tg.WriteToConfig(cfg);
        }
        PlayerConfigStore.Save(_appPaths.ConfigDirectory, cfg);
        _runtime?.SendCommand(LoomIpcContract.ActionUpdateTrueGearIntensity);
    }

    private void SaveBhapticsIntensityLive()
    {
        if (_isLoadingConfig || _appPaths == null || _platformHost == null) return;

        var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
        foreach (var bh in InstalledDevices.OfType<BhapticsDeviceViewModel>())
        {
            cfg.BhapticsVestIntensityPct = (byte)Math.Clamp((int)Math.Round(bh.VestIntensityPct), 0, 100);
        }
        foreach (var tac in InstalledDevices.OfType<BhapticsTactosyDeviceViewModel>())
        {
            cfg.BhapticsTactosyIntensityPct = (byte)Math.Clamp((int)Math.Round(tac.ArmsIntensityPct), 0, 100);
        }
        PlayerConfigStore.Save(_appPaths.ConfigDirectory, cfg);
        _runtime?.SendCommand(LoomIpcContract.ActionUpdateBhapticsIntensity);
    }

    [RelayCommand]
    private void RequestBatteryExemption()
    {
        _platformHost?.OpenBatteryOptimizationSettings();
    }

    [RelayCommand]
    private void OpenSupportLink()
    {
        _platformHost?.OpenExternalUrl("https://buymeacoffee.com/WeaVR");
    }

    // --- Game Catalog & Installer ---

    public void OnHostActivated()
    {
        if (IsCatalogLoading || _isRefreshingInstallStates || _allGames.Count == 0)
            return;

        long nowMs = Environment.TickCount64;
        if (nowMs - _lastResumeRefreshTickMs < 1500)
            return;

        _lastResumeRefreshTickMs = nowMs;
        _ = RefreshAllGameInstallStatesAsync();
    }

    [RelayCommand]
    private async Task RefreshCatalogAsync()
    {
        if (_appPaths == null || _platformHost == null || _installer == null) return;

        if (IsCatalogLoading)
        {
            _pendingCatalogRefresh = true;
            return;
        }

        if (_allGames.Any(g => g.IsBusy) || _pendingApkGames.Count > 0)
        {
            ErrorBanner = "Wait for the active game install/uninstall to finish before syncing catalog.";
            return;
        }

        IsCatalogLoading = true;
        _pendingCatalogRefresh = false;
        string requestedUrl = GameCatalogUrl?.Trim() ?? string.Empty;
        CatalogSourceText = "Syncing with GitHub...";
        CatalogErrorDetail = string.Empty;
        NotifyCatalogEmptyStates();

        try
        {
            string packsDir = PacksDirectory;
            string activePack = ActivePackPath;
            CatalogTargetPlatform effectivePlatform = GetEffectiveCatalogPlatform();
            var result = await _catalogService.LoadCatalogAsync(_appPaths.ConfigDirectory, requestedUrl, _targetPlatform).ConfigureAwait(false);
            var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);

            if (IsDesktopPlatform && _runtime != null)
            {
                var watchedExes = DesktopKnownGameHints.BuildWatchedExecutablesMap(result.Entries, effectivePlatform);
                _runtime.UpdateWatchedExecutables(watchedExes);
            }

            var evaluatedItems = await Task.Run(() =>
            {
                var list = new List<(
                    GameCatalogEntry Entry,
                    InstalledGameMeta? Meta,
                    string? AppVersion,
                    string? TargetFolder,
                    GameInstallEvaluation Evaluation)>(result.Entries.Count);

                foreach (var entry in result.Entries)
                {
                    cfg.GameTargetFolders.TryGetValue(entry.Id, out string? targetFolder);
                    var (meta, appVer, evaluation) = GitHubGameCatalogService.InspectAndEvaluateGame(
                        _installer,
                        _appPaths.ConfigDirectory,
                        packsDir,
                        entry,
                        targetFolder,
                        effectivePlatform);
                    list.Add((entry, meta, appVer, targetFolder, evaluation));
                }
                return list;
            }).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_allGames.Any(g => g.IsBusy) || _pendingApkGames.Count > 0)
                    return;

                _allGames.Clear();
                foreach (var (entry, meta, appVer, targetFolder, evaluation) in evaluatedItems)
                {
                    _allGames.Add(new GameItemViewModel(
                        entry,
                        meta,
                        evaluation,
                        activePack,
                        appVer,
                        targetFolder,
                        DownloadOrUpdateGameAsync,
                        ActivateGamePack,
                        UninstallGameAsync,
                        PickGameTargetFolderAsync,
                        LaunchGame,
                        effectivePlatform,
                        ResetGameTargetFolderAsync,
                        OpenGameReleases));
                }

                _lastResumeRefreshTickMs = Environment.TickCount64;
                CatalogSourceText = result.SourceInfo;
                CatalogErrorDetail = result.Entries.Count == 0
                    ? (result.ErrorDetail ?? $"Repository returned no games for {Capabilities.PlatformSummaryName}.")
                    : string.Empty;
                RebuildFilteredGames();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _allGames.Clear();
                FilteredGames.Clear();
                CatalogSourceText = $"Catalog error: {ex.Message}";
                CatalogErrorDetail = ex.Message;
            });
        }
        finally
        {
            bool shouldResync = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsCatalogLoading = false;
                NotifyCatalogEmptyStates();
                string currentUrl = GameCatalogUrl?.Trim() ?? string.Empty;
                shouldResync = _pendingCatalogRefresh || !string.Equals(requestedUrl, currentUrl, StringComparison.OrdinalIgnoreCase);
                _pendingCatalogRefresh = false;
            });

            if (shouldResync)
            {
                _ = RefreshCatalogAsync();
            }
        }
    }

    private async Task DownloadOrUpdateGameAsync(GameItemViewModel item)
    {
        if (item.IsExternalInstall || _appPaths == null || _platformHost == null || _installer == null) return;
        if (_pendingApkGames.Contains(item.Id))
        {
            item.ProgressStepText = "Waiting for Android APK install confirmation...";
            return;
        }

        try
        {
            ErrorBanner = string.Empty;
            var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
            var itemPlatform = item.TargetPlatform;
            var artifacts = item.Entry.GetEffectiveArtifacts(itemPlatform);
            string packsStorage = GitHubGameCatalogService.GetPacksStorageDir(_appPaths.ConfigDirectory, PacksDirectory);
            string tempDir = GitHubGameCatalogService.GetTempDownloadDir(_appPaths.CacheDirectory);
            string effectivePkg = item.Entry.GetEffectiveAndroidPackageName(itemPlatform);

            var existingMeta = GitHubGameCatalogService.ReadInstalledMeta(_appPaths.ConfigDirectory, PacksDirectory, item.Entry, itemPlatform);
            string installedPackPath = existingMeta?.LocalPackPath ?? string.Empty;
            string installedTargetFolder = existingMeta?.InstalledTargetFolder ?? string.Empty;
            var installedFiles = new List<string>();
            bool triggeredApkInstaller = false;
            bool installedNonApkSteps = false;
            bool shouldAutoActivatePack = false;
            int executedRemoteSteps = 0;

            int totalArtifacts = Math.Max(1, artifacts.Count);
            for (int idx = 0; idx < artifacts.Count; idx++)
            {
                var artifact = artifacts[idx];
                var kind = artifact.GetParsedKind();
                string artifactFile = GameCatalogEntry.SanitizeSingleFileName(
                    artifact.FileName,
                    $"{GameCatalogEntry.SanitizeFileName(item.Id)}_{idx}");

                bool hasRemoteUrl = !string.IsNullOrWhiteSpace(artifact.DownloadUrl) &&
                                    Uri.TryCreate(artifact.DownloadUrl, UriKind.Absolute, out _);

                if (!hasRemoteUrl)
                {
                    throw new InvalidOperationException(
                        $"Missing GitHub Releases downloadUrl for artifact '{artifactFile}'.");
                }

                IProgress<double> progress = new Progress<double>(pct =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        double overall = ((idx + pct / 100.0) / totalArtifacts) * 100.0;
                        item.DownloadProgressPct = overall;
                        item.ProgressStepText = pct >= 99.9 && !string.IsNullOrWhiteSpace(artifact.Sha256)
                            ? $"Verifying SHA-256: {artifactFile}..."
                            : $"Downloading {artifactFile} ({pct:F0}%)...";
                    });
                });

                if (kind == GameArtifactKind.LhfxPack)
                {
                    string targetPack = Path.Combine(packsStorage, artifactFile);
                    await _catalogService.DownloadFileStreamingAsync(artifact.DownloadUrl, targetPack, artifact.Sha256, progress);
                    installedPackPath = targetPack;
                    installedNonApkSteps = true;
                    executedRemoteSteps++;
                    if (artifact.AutoActivate)
                    {
                        shouldAutoActivatePack = true;
                    }
                }
                else if (kind is GameArtifactKind.ModFile or GameArtifactKind.ModZip)
                {
                    string tempModPath = Path.Combine(tempDir, $"{GameCatalogEntry.SanitizeFileName(item.Id)}_{artifactFile}");
                    await _catalogService.DownloadFileStreamingAsync(artifact.DownloadUrl, tempModPath, artifact.Sha256, progress);

                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            item.ProgressStepText = $"Installing mod {artifactFile}...";
                        });

                        cfg.GameTargetFolders.TryGetValue(item.Id, out string? configuredFolder);
                        var modResult = await _installer.InstallModArtifactAsync(
                            item.Entry,
                            artifact,
                            tempModPath,
                            configuredFolder,
                            itemPlatform);

                        if (!modResult.Success && modResult.NeedsSafFolderSelection)
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                item.ProgressStepText = Capabilities.IsDesktop
                                    ? "Select the target game folder..."
                                    : "Select the target game/mods folder (SAF)...";
                            });

                            string? pickedUri = await _platformHost.PickFolderAsync(item.Id, effectivePkg, configuredFolder);
                            if (string.IsNullOrWhiteSpace(pickedUri))
                            {
                                throw new OperationCanceledException("Target folder selection was canceled.");
                            }

                            cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
                            cfg.GameTargetFolders[item.Id] = pickedUri;
                            PlayerConfigStore.Save(_appPaths.ConfigDirectory, cfg);

                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                item.ProgressStepText = "Writing mod files to selected folder...";
                            });

                            modResult = await _installer.InstallModArtifactAsync(
                                item.Entry,
                                artifact,
                                tempModPath,
                                pickedUri,
                                itemPlatform);
                        }
                        else if (!modResult.Success && modResult.NeedsAllFilesPermission)
                        {
                            _installer.OpenAllFilesAccessSettings();
                            throw new InvalidOperationException("Grant All Files Access permission or pick the folder.");
                        }

                        if (!modResult.Success)
                        {
                            throw new InvalidOperationException(modResult.ErrorMessage ?? "Failed to copy mod files.");
                        }

                        installedTargetFolder = modResult.TargetFolderDisplay;
                        installedFiles.AddRange(modResult.InstalledFiles);
                        installedNonApkSteps = true;
                        executedRemoteSteps++;
                    }
                    finally
                    {
                        try { if (File.Exists(tempModPath)) File.Delete(tempModPath); } catch { }
                    }
                }
                else if (kind == GameArtifactKind.Apk && _installer.SupportsApkWorkflow)
                {
                    string tempApkPath = Path.Combine(tempDir, $"{GameCatalogEntry.SanitizeFileName(item.Id)}_{artifactFile}");
                    await _catalogService.DownloadFileStreamingAsync(artifact.DownloadUrl, tempApkPath, artifact.Sha256, progress);

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        item.ProgressStepText = $"Installing APK ({artifactFile})...";
                    });

                    _pendingApkGames.Add(item.Id);
                    triggeredApkInstaller = true;
                    executedRemoteSteps++;
                    _installer.InstallApkWithConsent(item.Id, tempApkPath);
                }
            }

            if (executedRemoteSteps == 0)
            {
                throw new InvalidOperationException($"No install steps defined in catalog for {item.Name}.");
            }

            string? detectedAppVer = _installer.TryGetInstalledAppVersion(item.Entry);
            string persistedVersion = triggeredApkInstaller
                ? (!string.IsNullOrWhiteSpace(existingMeta?.Version) ? existingMeta.Version : (detectedAppVer ?? string.Empty))
                : item.Entry.Version;

            var meta = new InstalledGameMeta
            {
                Id = item.Id,
                Version = persistedVersion,
                LocalPackPath = installedPackPath,
                InstalledTargetFolder = installedTargetFolder,
                InstalledArtifactFiles = installedFiles,
                InstalledApkVersion = detectedAppVer ?? string.Empty,
                InstalledUtc = DateTime.UtcNow
            };

            if (triggeredApkInstaller)
            {
                _pendingApkMeta[item.Id] = meta;
                if (installedNonApkSteps)
                {
                    await GitHubGameCatalogService.SaveInstalledMetaAsync(_appPaths.ConfigDirectory, PacksDirectory, meta);
                }
            }
            else
            {
                await GitHubGameCatalogService.SaveInstalledMetaAsync(_appPaths.ConfigDirectory, PacksDirectory, meta);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (shouldAutoActivatePack && !string.IsNullOrWhiteSpace(meta.LocalPackPath))
                {
                    ActivePackPath = meta.LocalPackPath;
                }
                item.DownloadProgressPct = 100.0;
                item.ProgressStepText = triggeredApkInstaller
                    ? "Waiting for Android APK install confirmation..."
                    : "Installed successfully.";
                SaveConfigAndReload();
            });

            await RefreshAllGameInstallStatesAsync();
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = string.Empty;
                ErrorBanner = $"Installation of {item.Name} was canceled.";
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = string.Empty;
                ErrorBanner = $"Install {item.Name}: {ex.Message}";
            });
        }
    }

    private async Task UninstallGameAsync(GameItemViewModel item)
    {
        if (item.IsExternalInstall || _appPaths == null || _platformHost == null || _installer == null) return;

        try
        {
            ErrorBanner = string.Empty;
            var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
            cfg.GameTargetFolders.TryGetValue(item.Id, out string? configuredFolder);

            var itemPlatform = item.TargetPlatform;
            var existingMeta = GitHubGameCatalogService.ReadInstalledMeta(_appPaths.ConfigDirectory, PacksDirectory, item.Entry, itemPlatform);
            var uninstallSpec = item.Entry.GetEffectiveUninstallSpec(itemPlatform);
            string effectivePkg = item.Entry.GetEffectiveAndroidPackageName(itemPlatform);
            string localPackBefore = item.LocalPackPath;

            bool shouldUninstallApk = _installer.SupportsApkWorkflow &&
                                      (uninstallSpec.UninstallApk ?? false) &&
                                      !string.IsNullOrWhiteSpace(effectivePkg) &&
                                      !string.IsNullOrWhiteSpace(_installer.TryGetInstalledAppVersion(item.Entry));

            if (shouldUninstallApk)
            {
                _pendingApkUninstalls[item.Id] = (item.Entry, uninstallSpec.RemoveLocalPack, localPackBefore, configuredFolder, existingMeta);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    item.ProgressStepText = "Waiting for Android APK uninstall confirmation...";
                    if (!_installer.UninstallApkWithConsent(item.Id, effectivePkg))
                    {
                        _pendingApkUninstalls.Remove(item.Id);
                        item.ProgressStepText = string.Empty;
                        ErrorBanner = $"Failed to launch system uninstall for package {effectivePkg}.";
                    }
                });
                return;
            }

            var modUninstall = await _installer.UninstallModArtifactsAsync(item.Entry, existingMeta, configuredFolder, itemPlatform).ConfigureAwait(false);
            GitHubGameCatalogService.RemoveLocalPackAndMeta(_appPaths.ConfigDirectory, PacksDirectory, item.Entry, uninstallSpec.RemoveLocalPack, itemPlatform);

            bool activePackCleared = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (uninstallSpec.RemoveLocalPack &&
                    !string.IsNullOrWhiteSpace(localPackBefore) &&
                    string.Equals(ActivePackPath, localPackBefore, StringComparison.OrdinalIgnoreCase))
                {
                    ActivePackPath = string.Empty;
                    activePackCleared = true;
                }

                if (!string.IsNullOrWhiteSpace(modUninstall.WarningMessage))
                {
                    ErrorBanner = modUninstall.WarningMessage;
                    item.ProgressStepText = modUninstall.DeletedFilesCount > 0
                        ? $"Uninstalled with warnings ({modUninstall.DeletedFilesCount} files removed)."
                        : "Uninstalled with warnings.";
                }
                else
                {
                    item.ProgressStepText = modUninstall.DeletedFilesCount > 0
                        ? $"Uninstalled ({modUninstall.DeletedFilesCount} files removed)."
                        : "Uninstalled.";
                }

                if (activePackCleared)
                {
                    SaveConfigAndReload();
                }
            });

            await RefreshAllGameInstallStatesAsync();
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = string.Empty;
                ErrorBanner = $"Uninstall {item.Name}: {ex.Message}";
            });
        }
    }

    private void NotifyUnknownSourcesRequired(string gameId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var item = _allGames.FirstOrDefault(g => string.Equals(g.Id, gameId, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                item.ProgressStepText = "Enable 'Allow from this source' in Quest settings...";
            }
            ErrorBanner = "Enable 'Allow from this source' for LibreHaptics Player Lite; APK installation will resume automatically.";
        });
    }

    private void OnApkInstallCompleted(ApkOperationResult result)
    {
        _ = HandleApkInstallCompletedAsync(result);
    }

    private async Task HandleApkInstallCompletedAsync(ApkOperationResult result)
    {
        if (_appPaths == null || _installer == null) return;

        string? gameId = result.GameId;
        bool wasPending = !string.IsNullOrWhiteSpace(gameId) && _pendingApkGames.Remove(gameId);
        InstalledGameMeta? pendingMeta = null;
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            _pendingApkMeta.Remove(gameId, out pendingMeta);
        }

        var item = !string.IsNullOrWhiteSpace(gameId)
            ? _allGames.FirstOrDefault(g => string.Equals(g.Id, gameId, StringComparison.OrdinalIgnoreCase))
            : null;

        if (result.Success && item != null)
        {
            string? ver = _installer.TryGetInstalledAppVersion(item.Entry);
            var existingMeta = pendingMeta
                ?? GitHubGameCatalogService.ReadInstalledMeta(_appPaths.ConfigDirectory, PacksDirectory, item.Entry, _targetPlatform)
                ?? new InstalledGameMeta { Id = item.Id, Version = item.Entry.Version };
            existingMeta.Version = item.Entry.Version;
            existingMeta.InstalledApkVersion = ver ?? item.Entry.Version;
            await GitHubGameCatalogService.SaveInstalledMetaAsync(_appPaths.ConfigDirectory, PacksDirectory, existingMeta);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = "APK installed successfully.";
                ErrorBanner = string.Empty;
            });

            await RefreshAllGameInstallStatesAsync();

            if (wasPending && item.Entry.GetEffectiveLaunchAfterInstall(_targetPlatform))
            {
                _installer.TryLaunchGame(item.Entry, null, out _);
            }
        }
        else if (!result.Success)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                string displayError = result.ErrorMessage ?? "APK installation failed.";
                if (result.IsSignatureMismatch && item != null)
                {
                    displayError = GameInstallEvaluator.BuildSignatureMismatchMessage(item.Entry, _targetPlatform);
                    item.ProgressStepText = "APK signature mismatch - click Uninstall, then Install.";
                }
                else if (item != null)
                {
                    item.ProgressStepText = string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(displayError))
                {
                    ErrorBanner = displayError;
                }
            });
            await RefreshAllGameInstallStatesAsync();
        }
    }

    private void OnApkUninstallCompleted(ApkOperationResult result)
    {
        _ = HandleApkUninstallCompletedAsync(result);
    }

    private async Task HandleApkUninstallCompletedAsync(ApkOperationResult result)
    {
        if (_appPaths == null || _installer == null) return;

        var item = !string.IsNullOrWhiteSpace(result.GameId)
            ? _allGames.FirstOrDefault(g => string.Equals(g.Id, result.GameId, StringComparison.OrdinalIgnoreCase))
            : null;

        (GameCatalogEntry Entry, bool RemoveLocalPack, string LocalPackBefore, string? ConfiguredFolder, InstalledGameMeta? ExistingMeta) cleanup = default;
        bool hasPendingCleanup = !string.IsNullOrWhiteSpace(result.GameId) &&
                                 _pendingApkUninstalls.Remove(result.GameId, out cleanup);

        if (result.Success)
        {
            if (hasPendingCleanup && cleanup.Entry != null)
            {
                var cleanupEntry = cleanup.Entry;
                string packsDir = PacksDirectory;
                await _installer.UninstallModArtifactsAsync(cleanupEntry, cleanup.ExistingMeta, cleanup.ConfiguredFolder).ConfigureAwait(false);
                GitHubGameCatalogService.RemoveLocalPackAndMeta(_appPaths.ConfigDirectory, packsDir, cleanupEntry, cleanup.RemoveLocalPack, _targetPlatform);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (cleanup.RemoveLocalPack &&
                        !string.IsNullOrWhiteSpace(cleanup.LocalPackBefore) &&
                        string.Equals(ActivePackPath, cleanup.LocalPackBefore, StringComparison.OrdinalIgnoreCase))
                    {
                        ActivePackPath = string.Empty;
                        SaveConfigAndReload();
                    }
                });
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (item != null)
                {
                    item.ProgressStepText = "Uninstalled successfully.";
                }
                ErrorBanner = string.Empty;
            });
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (item != null)
                {
                    item.ProgressStepText = string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                {
                    ErrorBanner = result.ErrorMessage;
                }
            });
        }

        await RefreshAllGameInstallStatesAsync();
    }

    private async Task PickGameTargetFolderAsync(GameItemViewModel item)
    {
        if (_platformHost == null || _appPaths == null) return;

        string? currentFolder = string.IsNullOrWhiteSpace(item.TargetFolderPath) ? null : item.TargetFolderPath;
        string? pickedUri = await _platformHost.PickFolderAsync(item.Id, item.Entry.GetEffectiveAndroidPackageName(item.TargetPlatform), currentFolder);
        if (string.IsNullOrWhiteSpace(pickedUri)) return;

        var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
        cfg.GameTargetFolders[item.Id] = pickedUri;
        PlayerConfigStore.Save(_appPaths.ConfigDirectory, cfg);

        var meta = GitHubGameCatalogService.ReadInstalledMeta(_appPaths.ConfigDirectory, PacksDirectory, item.Entry, item.TargetPlatform);
        if (meta != null)
        {
            meta.InstalledTargetFolder = pickedUri;
            await GitHubGameCatalogService.SaveInstalledMetaAsync(_appPaths.ConfigDirectory, PacksDirectory, meta);
        }

        await RefreshAllGameInstallStatesAsync();
    }

    private async Task ResetGameTargetFolderAsync(GameItemViewModel item)
    {
        if (_platformHost == null || _appPaths == null) return;

        var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
        bool removed = cfg.GameTargetFolders.Remove(item.Id);
        if (removed)
        {
            PlayerConfigStore.Save(_appPaths.ConfigDirectory, cfg);
        }

        var meta = GitHubGameCatalogService.ReadInstalledMeta(_appPaths.ConfigDirectory, PacksDirectory, item.Entry, item.TargetPlatform);
        if (meta != null && !string.IsNullOrWhiteSpace(meta.InstalledTargetFolder))
        {
            meta.InstalledTargetFolder = string.Empty;
            await GitHubGameCatalogService.SaveInstalledMetaAsync(_appPaths.ConfigDirectory, PacksDirectory, meta);
        }

        await Dispatcher.UIThread.InvokeAsync(() => item.ProgressStepText = string.Empty);
        await RefreshAllGameInstallStatesAsync();
    }

    private void OpenGameReleases(GameItemViewModel item)
    {
        if (_platformHost == null || string.IsNullOrWhiteSpace(item.ReleasesUrl))
            return;

        _platformHost.OpenExternalUrl(item.ReleasesUrl);
    }

    private void LaunchGame(GameItemViewModel item)
    {
        if (_installer == null) return;

        _runtime?.SendCommand(LoomIpcContract.ActionSetActiveGame, gameId: item.Id);

        if (!_installer.TryLaunchGame(item.Entry, item.TargetFolderPath, item.TargetPlatform, out string? error))
        {
            ErrorBanner = error ?? $"Failed to launch {item.Name}.";
        }
    }

    private void ActivateGamePack(GameItemViewModel item)
    {
        if (string.IsNullOrWhiteSpace(item.LocalPackPath)) return;
        ActivePackPath = item.LocalPackPath;
        _ = RefreshAvailablePacksAsync();
        SaveConfigAndReload();
        _ = RefreshAllGameInstallStatesAsync();
    }

    private async Task RefreshAllGameInstallStatesAsync()
    {
        if (_isRefreshingInstallStates)
        {
            _pendingRefreshInstallStates = true;
            return;
        }

        if (_appPaths == null || _platformHost == null || _installer == null || _allGames.Count == 0) return;

        _isRefreshingInstallStates = true;
        try
        {
            do
            {
                _pendingRefreshInstallStates = false;
                if (_allGames.Count == 0) break;

                string packsDir = PacksDirectory;
                string activePack = ActivePackPath;
                var gamesSnapshot = _allGames.ToList();

                var updates = await Task.Run(() =>
                {
                    var cfg = PlayerConfigStore.Load(_appPaths.ConfigDirectory, _platformHost.Capabilities, _appPaths.DefaultPacksDirectory);
                    var results = new List<(
                        GameItemViewModel Item,
                        InstalledGameMeta? Meta,
                        string? AppVer,
                        string? TargetFolder,
                        GameInstallEvaluation Evaluation)>(gamesSnapshot.Count);

                    foreach (var game in gamesSnapshot)
                    {
                        cfg.GameTargetFolders.TryGetValue(game.Id, out string? targetFolder);
                        var (meta, appVer, evaluation) = GitHubGameCatalogService.InspectAndEvaluateGame(
                            _installer,
                            _appPaths.ConfigDirectory,
                            packsDir,
                            game.Entry,
                            targetFolder,
                            game.TargetPlatform);
                        results.Add((game, meta, appVer, targetFolder, evaluation));
                    }
                    return results;
                }).ConfigureAwait(false);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var (game, meta, appVer, targetFolder, evaluation) in updates)
                    {
                        game.ApplyInstallState(meta, evaluation, activePack, appVer, targetFolder);
                    }
                    RebuildFilteredGames();
                });
            }
            while (_pendingRefreshInstallStates);
        }
        finally
        {
            _isRefreshingInstallStates = false;
        }
    }

    private void RebuildFilteredGames()
    {
        var filter = (GameCatalogFilter)Math.Clamp(SelectedFilterIndex, 0, 3);
        var sort = (GameCatalogSort)Math.Clamp(SelectedSortIndex, 0, 2);
        string query = SearchQuery?.Trim() ?? string.Empty;

        IEnumerable<GameItemViewModel> seq = _allGames;

        if (IsDesktopPlatform)
        {
            if (SelectedDesktopTargetFilterIndex == 1)
                seq = seq.Where(g => g.Entry.IsApplicableTo(CatalogTargetPlatform.Pcvr));
            else if (SelectedDesktopTargetFilterIndex == 2)
                seq = seq.Where(g => g.Entry.IsApplicableTo(CatalogTargetPlatform.Pc));
        }

        if (filter != GameCatalogFilter.All)
        {
            seq = filter switch
            {
                GameCatalogFilter.Downloaded => seq.Where(g =>
                    g.Status == GameDownloadStatus.Downloaded ||
                    (g.IsExternalInstall && g.CanLaunchGame)),
                GameCatalogFilter.NotDownloaded => seq.Where(g =>
                    g.Status == GameDownloadStatus.NotDownloaded &&
                    !(g.IsExternalInstall && g.CanLaunchGame)),
                GameCatalogFilter.UpdateAvailable => seq.Where(g => g.Status == GameDownloadStatus.UpdateAvailable),
                _ => seq
            };
        }

        if (!string.IsNullOrEmpty(query))
        {
            seq = seq.Where(g =>
                g.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                g.ProtocolsLabel.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        seq = sort switch
        {
            GameCatalogSort.NameDesc => seq.OrderByDescending(g => g.Name, StringComparer.OrdinalIgnoreCase),
            GameCatalogSort.StatusPriority => seq
                .OrderByDescending(g => (g.IsExternalInstall && g.CanLaunchGame) ? (int)GameDownloadStatus.Downloaded : (int)g.Status)
                .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase),
            _ => seq.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
        };

        FilteredGames.Clear();
        foreach (var g in seq)
        {
            FilteredGames.Add(g);
        }

        NotifyCatalogEmptyStates();
    }

    private void NotifyCatalogEmptyStates()
    {
        OnPropertyChanged(nameof(IsCatalogUnavailable));
        OnPropertyChanged(nameof(HasNoMatchingFilteredGames));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _relayPulseTimer?.Stop();
        if (_installer != null)
        {
            _installer.ApkInstallCompleted -= OnApkInstallCompleted;
            _installer.ApkUninstallCompleted -= OnApkUninstallCompleted;
            _installer.UnknownSourcesRequired -= NotifyUnknownSourcesRequired;
        }
    }
}
