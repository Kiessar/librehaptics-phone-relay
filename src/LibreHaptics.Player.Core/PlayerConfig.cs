using System.Text.Json;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Core;

/// <summary>
/// Persistent LibreHaptics Player configuration stored atomically on disk and shared across UI and runtime.
/// </summary>
public sealed class PlayerConfig
{
    public bool OwoEnabled { get; set; } = false;
    public string OwoTargetIp { get; set; } = "192.168.1.50";
    public int OwoTargetPort { get; set; } = OwoUdpBridge.DefaultPort;

    public bool BhapticsBleEnabled { get; set; } = false;
    public string BhapticsBleAddress { get; set; } = string.Empty;
    public BhapticsDeviceModel BhapticsModel { get; set; } = BhapticsDeviceModel.TactSuitX40;
    public byte BhapticsVestIntensityPct { get; set; } = 80;

    public bool BhapticsTactosyEnabled { get; set; } = false;
    public string BhapticsTactosyLeftAddress { get; set; } = string.Empty;
    public string BhapticsTactosyRightAddress { get; set; } = string.Empty;
    public byte BhapticsTactosyIntensityPct { get; set; } = 80;

    public int DspNormalFrequencyHz { get; set; } = 250;
    public int DspCombatFrequencyHz { get; set; } = 500;

    public bool TrueGearBleEnabled { get; set; } = true;
    /// <summary>
    /// Phone relay fork: when false the phone will not auto-connect/reconnect the vest on start,
    /// config reload, UI attach or idle reconnect. Used to release the vest so the PC can bind
    /// it over BLE directly (release button sets this false and disconnects immediately).
    /// </summary>
    public bool TrueGearBleAutoConnect { get; set; } = true;
    public byte TrueGearVestIntensityPct { get; set; } = 80;
    public byte TrueGearEmsIntensityPct { get; set; } = 30;
    public int VirtualTrueGearListenPort { get; set; } = VirtualTrueGearServer.DefaultPort;

    /// <summary>
    /// Phone relay fork: enables the phone-build security profile (loopback-only ingress by
    /// default, access-key gate on the TrueGear WS ingress, UDP ABI / bHaptics pinned to
    /// loopback, idle auto-stop). Forced on by PlayerConfig.Load when the hosting build reports
    /// <c>PlatformCapabilities.IsPhoneRelay</c>; false everywhere else (Quest standalone and
    /// desktop keep the upstream behaviour).
    /// </summary>
    public bool PhoneRelayMode { get; set; } = false;

    /// <summary>
    /// Phone relay fork: bind address for the TrueGear WS ingress. Default "0.0.0.0" matches the
    /// upstream standalone behaviour; the phone build's CreateDefault sets "127.0.0.1" and the
    /// user opts into LAN exposure in SETTINGS. Non-loopback clients must present
    /// <see cref="IngressAccessKey"/> when phone mode is active.
    /// </summary>
    public string IngressBindAddress { get; set; } = "0.0.0.0";

    /// <summary>
    /// Shared access key required from LAN (non-loopback) clients of the TrueGear WS ingress.
    /// Empty = LAN clients are rejected; loopback clients (phone TEST view, local mods) are always allowed.
    /// </summary>
    public string IngressAccessKey { get; set; } = string.Empty;

    /// <summary>Installed hardware cards displayed in the left device sidebar.</summary>
    public List<string> InstalledDeviceModules { get; set; } = new() { "TrueGearBle" };

    /// <summary>GitHub raw JSON URL for the game catalog (LibreHaptics-Catalog).</summary>
    public string GameCatalogUrl { get; set; } = PlayerConfigStore.DefaultStandaloneCatalogUrl;

    /// <summary>Audio-to-Haptics v3 settings.</summary>
    public bool AudioToHapticsEnabled { get; set; } = false;
    public string AudioToHapticsMode { get; set; } = "BeatPunch360";
    public byte AudioToHapticsSensitivityPct { get; set; } = 65;
    public byte AudioToHapticsBassGainPct { get; set; } = 75;
    public byte AudioToHapticsBackPct { get; set; } = 90;
    public bool AudioToHapticsAllowEms { get; set; } = false;
    public bool AudioToHapticsAutoPauseOnMod { get; set; } = true;
    public bool AudioToHapticsAutoGainControl { get; set; } = true;
    public int AudioToHapticsManualGainPct { get; set; } = 150;
    public byte AudioToHapticsManualGatePct { get; set; } = 8;
    public int AudioToHapticsPulseHoldPct { get; set; } = 100;
    public int AudioToHapticsSubEqPct { get; set; } = 100;
    public int AudioToHapticsBassEqPct { get; set; } = 100;
    public int AudioToHapticsMidEqPct { get; set; } = 100;
    public int AudioToHapticsHiEqPct { get; set; } = 100;
    public string SelectedAudioDeviceId { get; set; } = string.Empty;

    /// <summary>Optional async diagnostic JSONL packet logging to disk (off by default).</summary>
    public bool DebugLogPacketsToDisk { get; set; } = false;

    /// <summary>
    /// Phone relay battery saver: stop the Android background service when no haptic input
    /// (WS/UDP/ATH packets or UI commands) has arrived for this many minutes while the app UI
    /// is in the background. 0 disables the timeout. Ignored on desktop.
    /// </summary>
    public int IdleStopMinutes { get; set; } = 10;

    /// <summary>Persistent per-game target mod folder overrides (filesystem path or Android SAF content:// URI).</summary>
    public Dictionary<string, string> GameTargetFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public float EmsMaxCurrentMa { get; set; } = 45.0f;
    public int BusGainCriticalPct { get; set; } = 100;
    public int BusGainRecoilPct { get; set; } = 100;
    public int BusGainEnvPct { get; set; } = 100;
    public int BusGainVitalsPct { get; set; } = 100;
    public int BusGainUiPct { get; set; } = 100;
    public string PacksDirectory { get; set; } = "/sdcard/LibreHaptics";
    public string ActivePackPath { get; set; } = string.Empty;

    public int LocalUdpEventPort { get; set; } = UdpEventReceiver.DefaultPort;
    public int VirtualOwoListenPort { get; set; } = VirtualOwoServer.DefaultPort;

    // Desktop behavior and ingress toggles
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool AutostartWithOs { get; set; } = false;
    public bool EnableSharedMemoryIpc { get; set; } = true;
    public bool EnableBhapticsEmulator { get; set; } = true;
    public bool EnableTrueGearEmulator { get; set; } = true;
    public bool EnableOwoEmulator { get; set; } = true;
    public bool EnableCs2GsiBridge { get; set; } = true;
    public int Cs2GsiListenPort { get; set; } = 3000;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 760;
}

/// <summary>
/// Atomic JSON configuration persistence store backed by a platform config directory.
/// </summary>
public static class PlayerConfigStore
{
    public const string ConfigFileName = "librehaptics_player_config.json";

    private const string LegacyDefaultCatalogUrl =
        "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-GameCatalog/main/quest-games.json";

    public const string DefaultStandaloneCatalogUrl =
        "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/standalone-games.json";

    public const string DefaultPcCatalogUrl =
        "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/pc-games.json";

    // Backward-compatible alias for Quest defaults
    public const string DefaultCatalogUrl = DefaultStandaloneCatalogUrl;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string GetConfigFilePath(string configDirectory)
    {
        string dir = string.IsNullOrWhiteSpace(configDirectory)
            ? Path.GetTempPath()
            : configDirectory.Trim();
        return Path.Combine(dir, ConfigFileName);
    }

    public static PlayerConfig CreateDefault(PlatformCapabilities? capabilities = null, string? defaultPacksDirectory = null)
    {
        var cfg = new PlayerConfig();
        if (capabilities != null)
        {
            cfg.GameCatalogUrl = capabilities.DefaultCatalogUrl;
            if (capabilities.IsPhoneRelay)
            {
                // Phone relay build: secure-by-default profile (see PhoneRelayMode).
                cfg.PhoneRelayMode = true;
                cfg.IngressBindAddress = "127.0.0.1";
            }
        }
        if (!string.IsNullOrWhiteSpace(defaultPacksDirectory))
        {
            cfg.PacksDirectory = defaultPacksDirectory.Trim();
        }
        return cfg;
    }

    public static PlayerConfig Load(
        string configDirectory,
        PlatformCapabilities? capabilities = null,
        string? defaultPacksDirectory = null)
    {
        string path = GetConfigFilePath(configDirectory);
        try
        {
            if (!File.Exists(path))
                return CreateDefault(capabilities, defaultPacksDirectory);

            string json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<PlayerConfig>(json, JsonOptions)
                      ?? CreateDefault(capabilities, defaultPacksDirectory);
            if (capabilities?.IsPhoneRelay == true)
            {
                // Existing config files from older builds lack the flag: force it on for the phone build.
                cfg.PhoneRelayMode = true;
            }

            if (string.Equals(cfg.GameCatalogUrl?.Trim(), LegacyDefaultCatalogUrl, StringComparison.OrdinalIgnoreCase))
            {
                cfg.GameCatalogUrl = capabilities?.DefaultCatalogUrl ?? DefaultStandaloneCatalogUrl;
            }
            else if (capabilities?.IsDesktop == true &&
                     string.IsNullOrWhiteSpace(cfg.GameCatalogUrl))
            {
                cfg.GameCatalogUrl = capabilities.DefaultCatalogUrl;
            }

            if (capabilities?.IsDesktop == true &&
                string.Equals(cfg.PacksDirectory?.Trim(), "/sdcard/LibreHaptics", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(defaultPacksDirectory))
            {
                cfg.PacksDirectory = defaultPacksDirectory.Trim();
            }

            return cfg;
        }
        catch (JsonException)
        {
            try
            {
                if (File.Exists(path))
                    File.Copy(path, path + ".corrupt", overwrite: true);
            }
            catch
            {
            }
            return CreateDefault(capabilities, defaultPacksDirectory);
        }
        catch
        {
            return CreateDefault(capabilities, defaultPacksDirectory);
        }
    }

    public static void Save(string configDirectory, PlayerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string path = GetConfigFilePath(configDirectory);
        string tmpPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
            }
        }
    }
}
