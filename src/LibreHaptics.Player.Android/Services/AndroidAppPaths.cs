using Android.Content;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Android.Services;

/// <summary>
/// Resolves Meta Quest Android storage paths implementing <see cref="IAppPaths"/>.
/// </summary>
public sealed class AndroidAppPaths : IAppPaths
{
    public AndroidAppPaths(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context appContext = context.ApplicationContext ?? context;

        ConfigDirectory = appContext.FilesDir?.AbsolutePath
                       ?? appContext.CacheDir?.AbsolutePath
                       ?? Path.GetTempPath();
        CacheDirectory = appContext.CacheDir?.AbsolutePath ?? Path.GetTempPath();
        LogsDirectory = appContext.GetExternalFilesDir(null)?.AbsolutePath ?? ConfigDirectory;
        DefaultPacksDirectory = "/sdcard/LibreHaptics";
        UserOverridesDirectory = Path.Combine(ConfigDirectory, "user_overrides");
        RuntimeDirectory = CacheDirectory;
    }

    public string ConfigDirectory { get; }
    public string CacheDirectory { get; }
    public string LogsDirectory { get; }
    public string DefaultPacksDirectory { get; }
    public string UserOverridesDirectory { get; }
    public string RuntimeDirectory { get; }
}
