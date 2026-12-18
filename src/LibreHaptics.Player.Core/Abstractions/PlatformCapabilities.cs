namespace LibreHaptics.Player.Core.Abstractions;

public enum PlatformTargetKind
{
    Standalone = 0,
    DesktopLinux = 1,
    DesktopWindows = 2
}

/// <summary>
/// Immutable feature flags and defaults describing the current host OS environment.
/// </summary>
public sealed record PlatformCapabilities(
    PlatformTargetKind TargetKind,
    string BadgeLabel,
    bool SupportsBatteryExemption,
    bool SupportsApkWorkflow,
    bool SupportsSystemTray,
    bool SupportsGlobalHotkey,
    bool SupportsSharedMemoryIpc,
    bool SupportsAudioDeviceSelection,
    bool SupportsDesktopSettings,
    string DefaultCatalogUrl,
    string DefaultPacksWatermark,
    string CatalogUrlWatermark,
    string PlatformSummaryName,
    bool IsPhoneRelay = false)
{
    public bool IsDesktop => TargetKind != PlatformTargetKind.Standalone;

    public static PlatformCapabilities QuestStandalone { get; } = new(
        TargetKind: PlatformTargetKind.Standalone,
        BadgeLabel: "LITE",
        SupportsBatteryExemption: true,
        SupportsApkWorkflow: true,
        SupportsSystemTray: false,
        SupportsGlobalHotkey: false,
        SupportsSharedMemoryIpc: false,
        SupportsAudioDeviceSelection: false,
        SupportsDesktopSettings: false,
        DefaultCatalogUrl: "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/standalone-games.json",
        DefaultPacksWatermark: "/sdcard/LibreHaptics",
        CatalogUrlWatermark: "https://raw.githubusercontent.com/.../standalone-games.json",
        PlatformSummaryName: "Meta Quest Standalone");

    public static PlatformCapabilities CreateDesktop(bool isWindows, string defaultPacksDir) => new(
        TargetKind: isWindows ? PlatformTargetKind.DesktopWindows : PlatformTargetKind.DesktopLinux,
        BadgeLabel: "PC",
        SupportsBatteryExemption: false,
        SupportsApkWorkflow: false,
        SupportsSystemTray: true,
        SupportsGlobalHotkey: true,
        SupportsSharedMemoryIpc: true,
        SupportsAudioDeviceSelection: true,
        SupportsDesktopSettings: true,
        DefaultCatalogUrl: "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/pc-games.json",
        DefaultPacksWatermark: defaultPacksDir,
        CatalogUrlWatermark: "https://raw.githubusercontent.com/.../pc-games.json",
        PlatformSummaryName: isWindows ? "Windows PC / PCVR" : "Linux PC / PCVR");
}
