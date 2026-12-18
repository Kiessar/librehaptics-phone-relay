using Android.Content;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Android.Services;

/// <summary>
/// Meta Quest Android implementation of <see cref="IGamePlatformInstaller"/> wrapping SAF/FS mod deployment
/// and PackageInstaller session APK installs/uninstalls.
/// </summary>
public sealed class AndroidGamePlatformInstaller : IGamePlatformInstaller
{
    private readonly Context _appContext;

    public AndroidGamePlatformInstaller(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _appContext = context.ApplicationContext ?? context;
    }

    public bool SupportsApkWorkflow => true;

    public event Action<ApkOperationResult>? ApkInstallCompleted;
    public event Action<ApkOperationResult>? ApkUninstallCompleted;
    public event Action<string>? UnknownSourcesRequired;

    internal void RaiseApkInstallCompleted(ApkOperationResult result) => ApkInstallCompleted?.Invoke(result);
    internal void RaiseApkUninstallCompleted(ApkOperationResult result) => ApkUninstallCompleted?.Invoke(result);
    internal void RaiseUnknownSourcesRequired(string gameId) => UnknownSourcesRequired?.Invoke(gameId);

    public string? TryGetInstalledAppVersion(GameCatalogEntry entry)
    {
        return AndroidApkInstallerService.TryGetInstalledVersion(
            _appContext,
            entry.GetEffectiveAndroidPackageName(CatalogTargetPlatform.Standalone));
    }

    public GameInstallDetectionSnapshot InspectGameDetection(
        string packsStorageDir,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder,
        string? systemAppVersion)
    {
        return AndroidModStorageService.InspectGameDetection(
            _appContext,
            packsStorageDir,
            entry,
            meta,
            configuredFolder,
            systemAppVersion);
    }

    public Task<ModInstallResult> InstallModArtifactAsync(
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string localArtifactPath,
        string? configuredFolder,
        CancellationToken ct = default)
    {
        return Task.Run(
            () => AndroidModStorageService.InstallModArtifact(_appContext, entry, artifact, localArtifactPath, configuredFolder),
            ct);
    }

    public Task<ModUninstallResult> UninstallModArtifactsAsync(
        GameCatalogEntry entry,
        InstalledGameMeta? existingMeta,
        string? configuredFolder,
        CancellationToken ct = default)
    {
        return Task.Run(
            () => AndroidModStorageService.UninstallModArtifacts(_appContext, entry, existingMeta, configuredFolder),
            ct);
    }

    public bool TryLaunchGame(GameCatalogEntry entry, string? configuredFolder, out string? errorMessage)
    {
        string pkg = entry.GetEffectiveAndroidPackageName(CatalogTargetPlatform.Standalone);
        if (string.IsNullOrWhiteSpace(pkg))
        {
            errorMessage = $"Missing Android package name for {entry.Name}.";
            return false;
        }

        if (AndroidApkInstallerService.TryLaunchPackage(_appContext, pkg))
        {
            errorMessage = null;
            return true;
        }

        errorMessage = $"Failed to launch {pkg}. Verify that the app is installed.";
        return false;
    }

    public bool InstallApkWithConsent(string gameId, string tempApkPath)
    {
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return false;
        activity.InstallApkWithConsent(gameId, tempApkPath);
        return true;
    }

    public bool UninstallApkWithConsent(string gameId, string packageName)
    {
        var activity = MainActivity.CurrentInstance;
        return activity != null && activity.UninstallApkWithConsent(gameId, packageName);
    }

    public void OpenAllFilesAccessSettings()
    {
        var activity = MainActivity.CurrentInstance;
        if (activity != null)
        {
            AndroidModStorageService.OpenAllFilesAccessSettings(activity);
        }
    }
}
