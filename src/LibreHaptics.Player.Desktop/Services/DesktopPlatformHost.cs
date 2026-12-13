using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Desktop.Services;

/// <summary>
/// Desktop implementation of <see cref="IPlatformHost"/> delegating external URLs,
/// Avalonia folder pickers, and OS login autostart management.
/// </summary>
public sealed class DesktopPlatformHost : IPlatformHost
{
    public const string CurrentAppVersion = "0.5.5";

    private readonly Func<Window?> _windowProvider;

    public PlatformCapabilities Capabilities { get; }
    public string UserAgentProduct => OperatingSystem.IsWindows()
        ? "LibreHapticsPlayer-Windows"
        : "LibreHapticsPlayer-Linux";
    public string GlobalHotkeySummary => "Ctrl+Alt+Shift+Escape";

    public DesktopPlatformHost(IAppPaths paths, Func<Window?>? windowProvider = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Capabilities = PlatformCapabilities.CreateDesktop(OperatingSystem.IsWindows(), paths.DefaultPacksDirectory);
        _windowProvider = windowProvider ?? (() => null);
    }

    public string GetAppVersionDisplay() => CurrentAppVersion;

    public void OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch when (OperatingSystem.IsLinux())
        {
            try
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(uri.AbsoluteUri);
                Process.Start(psi);
            }
            catch
            {
            }
        }
        catch
        {
        }
    }

    public void OpenBatteryOptimizationSettings()
    {
        // Not applicable on desktop targets (Capabilities.SupportsBatteryExemption == false)
    }

    public async Task<string?> PickFolderAsync(
        string gameId,
        string? packageNameOrHint = null,
        string? initialPath = null,
        CancellationToken ct = default)
    {
        Window? owner = _windowProvider();
        TopLevel? topLevel = owner != null ? TopLevel.GetTopLevel(owner) : null;
        if (topLevel?.StorageProvider == null || !topLevel.StorageProvider.CanPickFolder)
            return null;

        IStorageFolder? suggestedStart = null;
        if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
        {
            suggestedStart = await topLevel.StorageProvider.TryGetFolderFromPathAsync(initialPath);
        }

        IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = $"Select folder for {gameId}",
                AllowMultiple = false,
                SuggestedStartLocation = suggestedStart
            });

        IStorageFolder? picked = folders.FirstOrDefault();
        return picked?.TryGetLocalPath();
    }

    public void RequestAudioCaptureConsent(Action<bool> callback)
    {
        callback?.Invoke(true);
    }

    public bool SetAutostartEnabled(bool enabled, bool startMinimized, out string? errorMessage)
    {
        return DesktopAutostartService.SetAutostartEnabled(enabled, startMinimized, out errorMessage);
    }
}
