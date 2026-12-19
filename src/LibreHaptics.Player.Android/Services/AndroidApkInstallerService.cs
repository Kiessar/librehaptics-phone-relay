using Android.App;
using Android.Content;
using Android.Content.PM;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Services;

namespace LibreHaptics.Player.Android.Services;

/// <summary>
/// Meta Quest APK installer/uninstaller backed by Android PackageInstaller.
/// </summary>
public static class AndroidApkInstallerService
{
    public const string ActionApkInstallResult = "org.librehaptics.action.APK_INSTALL_RESULT";
    public const string ActionApkUninstallResult = "org.librehaptics.action.APK_UNINSTALL_RESULT";
    public const string ExtraApkTempPath = "apk_temp_path";
    public const string ExtraGameId = "game_id";

    public static bool CanInstallPackages(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return true;
        return context.PackageManager?.CanRequestPackageInstalls() ?? false;
    }

    public static void OpenUnknownSourcesSettings(Activity activity, int requestCode)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;

        try
        {
            var intent = new Intent(global::Android.Provider.Settings.ActionManageUnknownAppSources);
            intent.SetData(global::Android.Net.Uri.Parse($"package:{activity.PackageName}"));
            activity.StartActivityForResult(intent, requestCode);
        }
        catch
        {
            // Niektóre warianty OS nie udostępniają ekranu Unknown Sources
        }
    }

    public static async Task StartSessionInstallAsync(
        Context context,
        string apkFilePath,
        string? gameId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(apkFilePath) || !File.Exists(apkFilePath))
            throw new FileNotFoundException("Downloaded APK file not found for installation.", apkFilePath);

        var fileInfo = new FileInfo(apkFilePath);
        var packageInstaller = context.PackageManager?.PackageInstaller
            ?? throw new InvalidOperationException("Android system PackageInstaller is unavailable.");

        var sessionParams = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
        sessionParams.SetSize(fileInfo.Length);

        int sessionId = packageInstaller.CreateSession(sessionParams);
        using var session = packageInstaller.OpenSession(sessionId);
        bool committed = false;
        try
        {
            await using (var fs = new FileStream(
                apkFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                useAsync: true))
            using (var sessionStream = session.OpenWrite("package.apk", 0, fileInfo.Length))
            {
                await fs.CopyToAsync(sessionStream, 65536, ct).ConfigureAwait(false);
                session.Fsync(sessionStream);
            }

            var resultIntent = new Intent(ActionApkInstallResult);
            resultIntent.SetPackage(context.PackageName);
            resultIntent.PutExtra(ExtraApkTempPath, apkFilePath);
            resultIntent.PutExtra(ExtraGameId, gameId ?? string.Empty);

            PendingIntentFlags piFlags = PendingIntentFlags.UpdateCurrent;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                piFlags |= PendingIntentFlags.Mutable;
            }

            var pendingIntent = PendingIntent.GetBroadcast(context, sessionId, resultIntent, piFlags)
                ?? throw new InvalidOperationException("Failed to create PendingIntent for APK installer session.");

            session.Commit(pendingIntent.IntentSender);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try { session.Abandon(); } catch { }
            }
        }
    }

    /// <summary>
    /// Uruchamia systemowe odinstalowanie pakietu APK (<c>PackageInstaller.Uninstall</c> z bezpiecznym fallbackiem <see cref="Intent.ActionDelete"/>).
    /// Wymaga uprawnienia <c>REQUEST_DELETE_PACKAGES</c> w manifeście.
    /// </summary>
    public static bool RequestUninstallPackage(Context context, string packageName, string? gameId)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(packageName)) return false;

        try
        {
            var packageInstaller = context.PackageManager?.PackageInstaller;
            if (packageInstaller != null)
            {
                var resultIntent = new Intent(ActionApkUninstallResult);
                resultIntent.SetPackage(context.PackageName);
                resultIntent.PutExtra(ExtraGameId, gameId ?? string.Empty);

                PendingIntentFlags piFlags = PendingIntentFlags.UpdateCurrent;
                if (OperatingSystem.IsAndroidVersionAtLeast(31))
                {
                    piFlags |= PendingIntentFlags.Mutable;
                }

                int rawHash = (packageName + "|" + (gameId ?? string.Empty)).GetHashCode();
                int reqCode = unchecked((int)((uint)rawHash % 50000u)) + 1000;
                var pendingIntent = PendingIntent.GetBroadcast(context, reqCode, resultIntent, piFlags);
                if (pendingIntent != null)
                {
                    packageInstaller.Uninstall(packageName, pendingIntent.IntentSender);
                    return true;
                }
            }
        }
        catch
        {
            // Fallback do systemowego Intent.ActionDelete poniżej
        }

        try
        {
            var deleteIntent = new Intent(Intent.ActionDelete);
            deleteIntent.SetData(global::Android.Net.Uri.Parse($"package:{packageName}"));
            deleteIntent.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(deleteIntent);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static BroadcastReceiver CreateInstallResultReceiver(Action<ApkOperationResult> onFinished)
    {
        return new ApkOperationResultReceiver(onFinished, isUninstall: false);
    }

    public static BroadcastReceiver CreateUninstallResultReceiver(Action<ApkOperationResult> onFinished)
    {
        return new ApkOperationResultReceiver(onFinished, isUninstall: true);
    }

    public static string? TryGetInstalledVersion(Context? context, string? packageName)
    {
        if (context == null || string.IsNullOrWhiteSpace(packageName))
            return null;

        try
        {
            var pm = context.PackageManager;
            if (pm == null) return null;

            PackageInfo? info = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? pm.GetPackageInfo(packageName, PackageManager.PackageInfoFlags.Of(0L))
                : pm.GetPackageInfo(packageName, (PackageInfoFlags)0);

            return info?.VersionName;
        }
        catch (PackageManager.NameNotFoundException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static bool TryLaunchPackage(Context? context, string? packageName)
    {
        if (context == null || string.IsNullOrWhiteSpace(packageName))
            return false;

        try
        {
            var launchIntent = context.PackageManager?.GetLaunchIntentForPackage(packageName);
            if (launchIntent == null) return false;

            launchIntent.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(launchIntent);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class ApkOperationResultReceiver(
        Action<ApkOperationResult> onFinished,
        bool isUninstall) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (context == null || intent == null) return;

            int rawStatus = intent.GetIntExtra(PackageInstaller.ExtraStatus, (int)PackageInstallStatus.Failure);
            var status = (PackageInstallStatus)rawStatus;
            string? gameId = intent.GetStringExtra(ExtraGameId);
            string? tempApkPath = isUninstall ? null : intent.GetStringExtra(ExtraApkTempPath);

            if (status == PackageInstallStatus.PendingUserAction)
            {
                Intent? confirmIntent = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? intent.GetParcelableExtra(Intent.ExtraIntent, Java.Lang.Class.FromType(typeof(Intent))) as Intent
                    : intent.GetParcelableExtra(Intent.ExtraIntent) as Intent;

                if (confirmIntent != null)
                {
                    try
                    {
                        confirmIntent.AddFlags(ActivityFlags.NewTask);
                        context.StartActivity(confirmIntent);
                        return;
                    }
                    catch (Exception ex)
                    {
                        DeleteTempFileSafely(tempApkPath);
                        onFinished(new ApkOperationResult(
                            gameId,
                            Success: false,
                            IsSignatureMismatch: false,
                            ErrorMessage: $"Could not open system confirmation dialog: {ex.Message}"));
                        return;
                    }
                }

                DeleteTempFileSafely(tempApkPath);
                onFinished(new ApkOperationResult(
                    gameId,
                    Success: false,
                    IsSignatureMismatch: false,
                    ErrorMessage: isUninstall
                        ? "Missing system confirmation dialog for APK uninstall."
                        : "Missing system confirmation dialog for APK install."));
                return;
            }

            DeleteTempFileSafely(tempApkPath);

            if (status == PackageInstallStatus.Success)
            {
                onFinished(new ApkOperationResult(gameId, Success: true, IsSignatureMismatch: false, ErrorMessage: null));
                return;
            }

            string? statusMessage = intent.GetStringExtra(PackageInstaller.ExtraStatusMessage);
            bool isSigMismatch = !isUninstall &&
                                 GameInstallEvaluator.IsApkSignatureMismatchError(rawStatus, statusMessage);

            if (status == PackageInstallStatus.FailureAborted)
            {
                onFinished(new ApkOperationResult(
                    gameId,
                    Success: false,
                    IsSignatureMismatch: false,
                    ErrorMessage: isUninstall
                        ? "APK uninstall was canceled."
                        : "APK install was canceled."));
                return;
            }

            string err = string.IsNullOrWhiteSpace(statusMessage)
                ? (isUninstall
                    ? $"APK uninstall failed (status: {status} / {rawStatus})."
                    : $"APK install failed (status: {status} / {rawStatus}).")
                : statusMessage;

            onFinished(new ApkOperationResult(gameId, Success: false, IsSignatureMismatch: isSigMismatch, ErrorMessage: err));
        }

        private static void DeleteTempFileSafely(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }
    }
}
