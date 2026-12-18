using Android.App;
using Android.Content;
using Android.OS;

namespace LibreHaptics.Player.Android;

/// <summary>
/// Publiczny, wyłącznie wiązany (BindService-only) punkt wejścia dla modów VR (np. Lambda1VR / Doom3Quest).
/// Działa w procesie <c>:loom_service</c>, dzięki czemu <c>BindService(..., Bind.AutoCreate | Bind.Important)</c>
/// podnosi priorytet OOM całego procesu silnika DSP bez wystawiania komend <c>startService</c> z <see cref="LoomForegroundService"/>.
/// </summary>
[Service(
    Name = "org.librehaptics.player.android.LoomBindService",
    Process = ":loom_service",
    Enabled = true,
    Exported = true)]
public sealed class LoomBindService : Service
{
    private readonly IBinder _binder = new ExternalGameBinder();

    private sealed class ExternalGameBinder : Binder
    {
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        // Usługa służy wyłącznie do BindService — odrzucamy bezpośrednie startService z zewnątrz.
        StopSelf(startId);
        return StartCommandResult.NotSticky;
    }

    public override IBinder? OnBind(Intent? intent)
    {
        LoomForegroundService.NotifyExternalGameBound(intent);
        return _binder;
    }

    public override void OnRebind(Intent? intent)
    {
        base.OnRebind(intent);
        LoomForegroundService.NotifyExternalGameBound(intent);
    }

    public override bool OnUnbind(Intent? intent)
    {
        LoomForegroundService.NotifyExternalGameUnbound();
        return true;
    }
}
