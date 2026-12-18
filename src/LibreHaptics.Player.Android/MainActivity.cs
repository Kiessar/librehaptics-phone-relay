using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Projection;
using Android.OS;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibreHaptics.HAL;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Android.Services;
using LibreHaptics.Player.UI.ViewModels;
using AndroidNet = Android.Net;
using AndroidProvider = Android.Provider;

namespace LibreHaptics.Player.Android;

/// <summary>
/// Main Meta Horizon OS Avalonia UI Activity.
/// Manages Android 12-14 runtime permissions, MediaProjection Audio-to-Haptics consent,
/// persistable SAF folder picks, PackageInstaller APK sessions, and :loom_service IPC.
/// </summary>
[Activity(
    Name = "org.librehaptics.player.android.MainActivity",
    Label = "LibreHaptics Phone Relay",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ResizeableActivity = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : AvaloniaMainActivity<App>, IPlatformHost, ILoomRuntimeController
{
    private const int PermissionRequestCode = 7001;
    private const int RecordAudioPermissionRequestCode = 7002;
    private const int MediaProjectionRequestCode = 7003;
    private const int SafFolderPickerRequestCode = 7004;
    private const int UnknownSourcesRequestCode = 7005;

    private StatusBroadcastReceiver? _statusReceiver;
    private BroadcastReceiver? _apkInstallReceiver;
    private BroadcastReceiver? _apkUninstallReceiver;

    private Action<bool>? _pendingAudioCaptureCallback;
    private Action<string?>? _pendingSafCallback;
    private (string GameId, string ApkTempPath)? _pendingApkInstall;

    // Meta Quest Touch controller thumbstick / scroll wheel support
    private const float StickDeadzone = 0.18f;
    private const double StickPixelsPerTick = 22.0;
    private const double WheelPixelsPerUnit = 72.0;
    private DispatcherTimer? _stickScrollTimer;
    private float _stickAxisY;
    private float _stickAxisX;
    private float _lastPointerRawX = -1f;
    private float _lastPointerRawY = -1f;

    internal static MainActivity? CurrentInstance { get; private set; }
    internal MainViewModel? ViewModel { get; set; }
    internal AndroidGamePlatformInstaller? Installer { get; set; }
    internal Visual? RootVisual { get; set; }

    public PlatformCapabilities Capabilities => PlatformCapabilities.QuestStandalone with
    {
        IsPhoneRelay = true,
        PlatformSummaryName = "Android Phone Relay"
    };
    public string UserAgentProduct => "LibreHapticsPlayerLite-Phone";
    public LoomServiceStatusDto? LastStatus { get; private set; }
    public event Action<LoomServiceStatusDto>? StatusUpdated;

    void ILoomRuntimeController.Start() => EnsureLoomServiceStarted();
    void ILoomRuntimeController.Stop() { }
    void ILoomRuntimeController.SendCommand(string action, string? bleAddress, string? gameId, BhapticsDeviceModel? bhapticsModel)
        => SendCommandToService(action, bleAddress, gameId, bhapticsModel);

    string IPlatformHost.GetAppVersionDisplay() => GetAppVersionDisplay();
    void IPlatformHost.OpenExternalUrl(string url) => OpenExternalUrl(url);
    void IPlatformHost.OpenBatteryOptimizationSettings() => OpenBatteryOptimizationSettings();
    Task<string?> IPlatformHost.PickFolderAsync(string gameId, string? packageNameOrHint, string? initialPath, CancellationToken ct)
        => RequestSafFolderForGameAsync(gameId, packageNameOrHint);
    void IPlatformHost.RequestAudioCaptureConsent(Action<bool> callback) => RequestAudioPlaybackCapture(callback);
    bool IPlatformHost.SetAutostartEnabled(bool enabled, bool startMinimized, out string? errorMessage)
    {
        errorMessage = "Autostart toggle is only available on Desktop.";
        return false;
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        CurrentInstance = this;
        base.OnCreate(savedInstanceState);

        if (ViewModel == null && App.SharedViewModel != null)
        {
            ViewModel = App.SharedViewModel;
        }
        if (Installer == null && App.SharedInstaller != null)
        {
            Installer = App.SharedInstaller;
        }
        if (RootVisual == null && App.SharedMainView != null)
        {
            RootVisual = App.SharedMainView;
        }

        RegisterApkReceivers();
        RequestQuestRuntimePermissions();
        EnsureLoomServiceStarted();
    }

    protected override void OnResume()
    {
        base.OnResume();
        RegisterStatusReceiver();
        SendCommandToService(LoomIpcContract.ActionUiAttached);
        ResumePendingApkInstallIfAllowed();
        ViewModel?.OnHostActivated();
    }

    protected override void OnPause()
    {
        StopThumbstickScroll();
        UnregisterStatusReceiver();
        try
        {
            var detachIntent = new Intent(this, typeof(LoomForegroundService));
            detachIntent.SetAction(LoomIpcContract.ActionUiDetached);
            StartService(detachIntent);
        }
        catch
        {
        }
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        StopThumbstickScroll();
        if (_stickScrollTimer != null)
        {
            _stickScrollTimer.Tick -= OnThumbstickScrollTick;
            _stickScrollTimer = null;
        }
        UnregisterStatusReceiver();
        UnregisterApkReceivers();
        if (ReferenceEquals(CurrentInstance, this))
            CurrentInstance = null;
        base.OnDestroy();
    }

    public override bool DispatchTouchEvent(MotionEvent? ev)
    {
        if (ev != null)
        {
            _lastPointerRawX = ev.GetX();
            _lastPointerRawY = ev.GetY();
        }
        return base.DispatchTouchEvent(ev);
    }

    public override bool DispatchGenericMotionEvent(MotionEvent? ev)
    {
        if (ev != null)
        {
            // 1. Track VR laser / mouse hover coordinates so we scroll the exact panel under the ray
            if (ev.ActionMasked is MotionEventActions.HoverMove or MotionEventActions.HoverEnter or MotionEventActions.Scroll)
            {
                _lastPointerRawX = ev.GetX();
                _lastPointerRawY = ev.GetY();
            }

            // 2. Meta Horizon OS synthesized scroll from Touch controller thumbstick (AxisVscroll / AxisHscroll)
            if (ev.ActionMasked == MotionEventActions.Scroll)
            {
                float vScroll = ev.GetAxisValue(Axis.Vscroll);
                float hScroll = ev.GetAxisValue(Axis.Hscroll);
                if (MathF.Abs(vScroll) > 0.001f || MathF.Abs(hScroll) > 0.001f)
                {
                    double dy = -vScroll * WheelPixelsPerUnit;
                    double dx = hScroll * WheelPixelsPerUnit;
                    Dispatcher.UIThread.Post(() => ScrollTargetUnderPointer(dx, dy));
                    return true;
                }
            }

            // 3. Raw Android Joystick / Gamepad thumbstick axes (Left Stick Y, Right Stick RZ, Hat Y)
            bool isJoystickOrGamepad =
                ((ev.Source & InputSourceType.Joystick) == InputSourceType.Joystick) ||
                ((ev.Source & InputSourceType.Gamepad) == InputSourceType.Gamepad);
            if (isJoystickOrGamepad && ev.ActionMasked == MotionEventActions.Move)
            {
                float y = PickDominantAxis(
                    ev.GetAxisValue(Axis.Y),
                    ev.GetAxisValue(Axis.Rz),
                    ev.GetAxisValue(Axis.HatY));
                float x = PickDominantAxis(
                    ev.GetAxisValue(Axis.X),
                    ev.GetAxisValue(Axis.Z),
                    ev.GetAxisValue(Axis.HatX));

                _stickAxisY = MathF.Abs(y) >= StickDeadzone ? y : 0f;
                _stickAxisX = MathF.Abs(x) >= StickDeadzone ? x : 0f;

                if (_stickAxisY != 0f || _stickAxisX != 0f)
                {
                    EnsureThumbstickScrollTimerRunning();
                    return true;
                }
                else
                {
                    StopThumbstickScroll();
                }
            }
        }

        return base.DispatchGenericMotionEvent(ev);
    }

    private static float PickDominantAxis(float a, float b, float c)
    {
        float best = a;
        if (MathF.Abs(b) > MathF.Abs(best)) best = b;
        if (MathF.Abs(c) > MathF.Abs(best)) best = c;
        return best;
    }

    private void EnsureThumbstickScrollTimerRunning()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_stickScrollTimer == null)
            {
                _stickScrollTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(16)
                };
                _stickScrollTimer.Tick += OnThumbstickScrollTick;
            }
            if (!_stickScrollTimer.IsEnabled)
            {
                _stickScrollTimer.Start();
            }
        });
    }

    private void StopThumbstickScroll()
    {
        _stickAxisY = 0f;
        _stickAxisX = 0f;
        Dispatcher.UIThread.Post(() =>
        {
            _stickScrollTimer?.Stop();
        });
    }

    private void OnThumbstickScrollTick(object? sender, EventArgs e)
    {
        float sy = _stickAxisY;
        float sx = _stickAxisX;
        if (sy == 0f && sx == 0f)
        {
            _stickScrollTimer?.Stop();
            return;
        }

        // Quadratic response: fine control at small tilt, fast glide at full tilt
        double dy = Math.Sign(sy) * sy * sy * StickPixelsPerTick;
        double dx = Math.Sign(sx) * sx * sx * StickPixelsPerTick;
        ScrollTargetUnderPointer(dx, dy);
    }

    private void ScrollTargetUnderPointer(double deltaX, double deltaY)
    {
        var root = RootVisual;
        if (root == null) return;
        var topLevel = TopLevel.GetTopLevel(root);
        if (topLevel == null) return;

        double scaling = topLevel.RenderScaling > 0.01 ? topLevel.RenderScaling : 1.0;
        ScrollViewer? target = null;

        if (_lastPointerRawX >= 0f && _lastPointerRawY >= 0f)
        {
            var pt = new Point(_lastPointerRawX / scaling, _lastPointerRawY / scaling);
            foreach (var visual in topLevel.GetVisualsAt(pt))
            {
                foreach (var sv in visual.GetSelfAndVisualAncestors().OfType<ScrollViewer>())
                {
                    if (sv.IsVisible && CanScroll(sv, deltaX, deltaY))
                    {
                        target = sv;
                        break;
                    }
                }
                if (target != null) break;
            }
        }

        // Fallback: pick visible ScrollViewer in active overlay (Settings) or main workspace
        if (target == null)
        {
            foreach (var sv in topLevel.GetVisualDescendants().OfType<ScrollViewer>().Reverse())
            {
                if (sv.IsVisible && sv.IsEffectivelyVisible && CanScroll(sv, deltaX, deltaY))
                {
                    target = sv;
                    break;
                }
            }
        }

        if (target == null) return;

        double maxX = Math.Max(0.0, target.Extent.Width - target.Viewport.Width);
        double maxY = Math.Max(0.0, target.Extent.Height - target.Viewport.Height);
        double nextX = Math.Clamp(target.Offset.X + deltaX, 0.0, maxX);
        double nextY = Math.Clamp(target.Offset.Y + deltaY, 0.0, maxY);
        target.Offset = new Vector(nextX, nextY);
    }

    private static bool CanScroll(ScrollViewer sv, double deltaX, double deltaY)
    {
        bool canV = Math.Abs(deltaY) > 0.01 && sv.Extent.Height > sv.Viewport.Height + 1.0;
        bool canH = Math.Abs(deltaX) > 0.01 && sv.Extent.Width > sv.Viewport.Width + 1.0;
        return canV || canH;
    }

    internal void SendCommandToService(string action, string? bleAddress = null, string? gameId = null, BhapticsDeviceModel? bhapticsModel = null)
    {
        try
        {
            var intent = new Intent(this, typeof(LoomForegroundService));
            intent.SetAction(action);
            if (!string.IsNullOrWhiteSpace(bleAddress))
            {
                intent.PutExtra(LoomIpcContract.ExtraBleAddress, bleAddress);
            }
            if (!string.IsNullOrWhiteSpace(gameId))
            {
                intent.PutExtra(LoomIpcContract.ExtraGameId, gameId);
            }
            if (bhapticsModel.HasValue)
            {
                intent.PutExtra(LoomIpcContract.ExtraBhapticsModel, bhapticsModel.Value.ToString());
            }

            StartLoomServiceIntentSafe(intent);
        }
        catch
        {
            // Protect UI from ForegroundServiceStartNotAllowedException when backgrounded
        }
    }

    private void StartLoomServiceIntentSafe(Intent intent)
    {
        Exception? firstError = null;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            try
            {
                StartForegroundService(intent);
                return;
            }
            catch (Exception ex)
            {
                firstError = ex;
                global::Android.Util.Log.Warn("LHService", "StartForegroundService(" + intent.Action + ") failed: " + ex);
            }
        }

        try
        {
            StartService(intent);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("LHService", "StartService(" + intent.Action + ") failed: " + ex);
            try
            {
                string message = "Service start failed: " + (firstError ?? ex).Message;
                RunOnUiThread(() => global::Android.Widget.Toast.MakeText(this, message, global::Android.Widget.ToastLength.Long)?.Show());
            }
            catch
            {
            }
        }
    }

    internal void RequestAudioPlaybackCapture(Action<bool> onCompleted)
    {
        _pendingAudioCaptureCallback?.Invoke(false);
        _pendingAudioCaptureCallback = onCompleted;

        if (CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            RequestPermissions([Manifest.Permission.RecordAudio], RecordAudioPermissionRequestCode);
            return;
        }

        LaunchMediaProjectionConsentIntent();
    }

    private void LaunchMediaProjectionConsentIntent()
    {
        try
        {
            var mpm = GetSystemService(MediaProjectionService) as MediaProjectionManager;
            if (mpm == null)
            {
                var cb = _pendingAudioCaptureCallback;
                _pendingAudioCaptureCallback = null;
                cb?.Invoke(false);
                return;
            }

            StartActivityForResult(mpm.CreateScreenCaptureIntent(), MediaProjectionRequestCode);
        }
        catch
        {
            var cb = _pendingAudioCaptureCallback;
            _pendingAudioCaptureCallback = null;
            cb?.Invoke(false);
        }
    }

    internal Task<string?> RequestSafFolderForGameAsync(string gameId, string? initialAndroidPackage)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestSafFolderForGame(gameId, initialAndroidPackage, uri => tcs.TrySetResult(uri));
        return tcs.Task;
    }

    internal void RequestSafFolderForGame(string gameId, string? initialAndroidPackage, Action<string?> onFolderPicked)
    {
        _pendingSafCallback?.Invoke(null);
        _pendingSafCallback = onFolderPicked;

        try
        {
            var intent = new Intent(Intent.ActionOpenDocumentTree);
            intent.AddFlags(
                ActivityFlags.GrantReadUriPermission |
                ActivityFlags.GrantWriteUriPermission |
                ActivityFlags.GrantPersistableUriPermission |
                ActivityFlags.GrantPrefixUriPermission);

            if (OperatingSystem.IsAndroidVersionAtLeast(26) &&
                !string.IsNullOrWhiteSpace(initialAndroidPackage))
            {
                var hintUri = AndroidProvider.DocumentsContract.BuildDocumentUri(
                    "com.android.externalstorage.documents",
                    $"primary:Android/data/{initialAndroidPackage}/files");
                if (hintUri != null)
                {
                    intent.PutExtra(AndroidProvider.DocumentsContract.ExtraInitialUri, hintUri);
                }
            }

            StartActivityForResult(intent, SafFolderPickerRequestCode);
        }
        catch
        {
            var cb = _pendingSafCallback;
            _pendingSafCallback = null;
            cb?.Invoke(null);
        }
    }

    internal void InstallApkWithConsent(string gameId, string apkTempPath)
    {
        if (!AndroidApkInstallerService.CanInstallPackages(this))
        {
            if (_pendingApkInstall is { } previous &&
                !string.Equals(previous.ApkTempPath, apkTempPath, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(previous.ApkTempPath))
                        File.Delete(previous.ApkTempPath);
                }
                catch
                {
                }
            }

            _pendingApkInstall = (gameId, apkTempPath);
            AndroidApkInstallerService.OpenUnknownSourcesSettings(this, UnknownSourcesRequestCode);
            Dispatcher.UIThread.Post(() =>
            {
                Installer?.RaiseUnknownSourcesRequired(gameId);
            });
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await AndroidApkInstallerService.StartSessionInstallAsync(this, apkTempPath, gameId);
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(apkTempPath))
                        File.Delete(apkTempPath);
                }
                catch
                {
                }

                Dispatcher.UIThread.Post(() =>
                {
                    Installer?.RaiseApkInstallCompleted(new ApkOperationResult(gameId, Success: false, IsSignatureMismatch: false, ErrorMessage: ex.Message));
                });
            }
        });
    }

    internal bool UninstallApkWithConsent(string gameId, string packageName)
    {
        return AndroidApkInstallerService.RequestUninstallPackage(this, packageName, gameId);
    }

    private void ResumePendingApkInstallIfAllowed()
    {
        if (_pendingApkInstall is not { } pending) return;
        if (!AndroidApkInstallerService.CanInstallPackages(this)) return;

        _pendingApkInstall = null;
        InstallApkWithConsent(pending.GameId, pending.ApkTempPath);
    }

    internal void OpenBatteryOptimizationSettings()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(23)) return;
        try
        {
            var pm = GetSystemService(PowerService) as PowerManager;
            if (pm != null && !pm.IsIgnoringBatteryOptimizations(PackageName))
            {
                var intent = new Intent(AndroidProvider.Settings.ActionRequestIgnoreBatteryOptimizations);
                intent.SetData(AndroidNet.Uri.Parse($"package:{PackageName}"));
                StartActivity(intent);
            }
        }
        catch
        {
            // Niektóre warianty OS nie udostępniają tego ekranu ustawień
        }
    }

    internal void OpenBluetoothSettings()
    {
        try
        {
            var intent = new Intent(AndroidProvider.Settings.ActionBluetoothSettings);
            StartActivity(intent);
        }
        catch
        {
        }
    }

    internal void OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var intent = new Intent(Intent.ActionView, AndroidNet.Uri.Parse(url));
            intent.AddFlags(ActivityFlags.NewTask);
            StartActivity(intent);
        }
        catch
        {
        }
    }

    internal string GetAppVersionDisplay()
    {
        try
        {
            PackageInfo? pkg;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                pkg = PackageManager?.GetPackageInfo(PackageName!, PackageManager.PackageInfoFlags.Of(0L));
            }
            else
            {
#pragma warning disable CA1422
                pkg = PackageManager?.GetPackageInfo(PackageName!, 0);
#pragma warning restore CA1422
            }

            if (!string.IsNullOrWhiteSpace(pkg?.VersionName))
            {
                return $"v{pkg.VersionName}";
            }
        }
        catch
        {
        }
        return "v0.5.23";
    }

    private void EnsureLoomServiceStarted()
    {
        SendCommandToService(LoomIpcContract.ActionStartEngine);
    }

    private void RequestQuestRuntimePermissions()
    {
        var required = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            if (CheckSelfPermission(Manifest.Permission.BluetoothScan) != Permission.Granted)
                required.Add(Manifest.Permission.BluetoothScan);
            if (CheckSelfPermission(Manifest.Permission.BluetoothConnect) != Permission.Granted)
                required.Add(Manifest.Permission.BluetoothConnect);
        }
        else if (CheckSelfPermission(Manifest.Permission.AccessFineLocation) != Permission.Granted)
        {
            required.Add(Manifest.Permission.AccessFineLocation);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
                required.Add(Manifest.Permission.PostNotifications);
        }

        if (required.Count > 0)
        {
            RequestPermissions(required.ToArray(), PermissionRequestCode);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == PermissionRequestCode)
        {
            EnsureLoomServiceStarted();
        }
        else if (requestCode == RecordAudioPermissionRequestCode)
        {
            bool granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
            if (granted)
            {
                LaunchMediaProjectionConsentIntent();
            }
            else
            {
                var cb = _pendingAudioCaptureCallback;
                _pendingAudioCaptureCallback = null;
                cb?.Invoke(false);
            }
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);

        if (requestCode == MediaProjectionRequestCode)
        {
            var cb = _pendingAudioCaptureCallback;
            _pendingAudioCaptureCallback = null;

            if (resultCode == Result.Ok && data != null)
            {
                var serviceIntent = new Intent(this, typeof(LoomForegroundService));
                serviceIntent.SetAction(LoomIpcContract.ActionStartAudioCapture);
                serviceIntent.PutExtra(LoomIpcContract.ExtraProjectionResultCode, (int)resultCode);
                serviceIntent.PutExtra(LoomIpcContract.ExtraProjectionData, data);

                StartLoomServiceIntentSafe(serviceIntent);

                cb?.Invoke(true);
            }
            else
            {
                cb?.Invoke(false);
            }
        }
        else if (requestCode == SafFolderPickerRequestCode)
        {
            var cb = _pendingSafCallback;
            _pendingSafCallback = null;

            if (resultCode == Result.Ok && data?.Data != null)
            {
                var treeUri = data.Data;
                try
                {
                    ContentResolver?.TakePersistableUriPermission(
                        treeUri,
                        ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
                }
                catch
                {
                }

                cb?.Invoke(treeUri.ToString());
            }
            else
            {
                cb?.Invoke(null);
            }
        }
        else if (requestCode == UnknownSourcesRequestCode)
        {
            if (_pendingApkInstall is { } pending)
            {
                if (AndroidApkInstallerService.CanInstallPackages(this))
                {
                    _pendingApkInstall = null;
                    InstallApkWithConsent(pending.GameId, pending.ApkTempPath);
                }
                else
                {
                    _pendingApkInstall = null;
                    try
                    {
                        if (File.Exists(pending.ApkTempPath))
                            File.Delete(pending.ApkTempPath);
                    }
                    catch
                    {
                    }
                    Dispatcher.UIThread.Post(() =>
                    {
                        Installer?.RaiseApkInstallCompleted(new ApkOperationResult(
                            pending.GameId,
                            Success: false,
                            IsSignatureMismatch: false,
                            ErrorMessage: "Permission to install apps from this source was not granted."));
                    });
                }
            }
        }
    }

    private void RegisterApkReceivers()
    {
        if (_apkInstallReceiver == null)
        {
            _apkInstallReceiver = AndroidApkInstallerService.CreateInstallResultReceiver(result =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    Installer?.RaiseApkInstallCompleted(result);
                });
            });

            var installFilter = new IntentFilter(AndroidApkInstallerService.ActionApkInstallResult);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RegisterReceiver(_apkInstallReceiver, installFilter, ReceiverFlags.NotExported);
            else
                RegisterReceiver(_apkInstallReceiver, installFilter);
        }

        if (_apkUninstallReceiver == null)
        {
            _apkUninstallReceiver = AndroidApkInstallerService.CreateUninstallResultReceiver(result =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    Installer?.RaiseApkUninstallCompleted(result);
                });
            });

            var uninstallFilter = new IntentFilter(AndroidApkInstallerService.ActionApkUninstallResult);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RegisterReceiver(_apkUninstallReceiver, uninstallFilter, ReceiverFlags.NotExported);
            else
                RegisterReceiver(_apkUninstallReceiver, uninstallFilter);
        }
    }

    private void UnregisterApkReceivers()
    {
        if (_apkInstallReceiver != null)
        {
            try { UnregisterReceiver(_apkInstallReceiver); } catch { }
            try { _apkInstallReceiver.Dispose(); } catch { }
            _apkInstallReceiver = null;
        }

        if (_apkUninstallReceiver != null)
        {
            try { UnregisterReceiver(_apkUninstallReceiver); } catch { }
            try { _apkUninstallReceiver.Dispose(); } catch { }
            _apkUninstallReceiver = null;
        }
    }

    private void RegisterStatusReceiver()
    {
        if (_statusReceiver != null) return;
        _statusReceiver = new StatusBroadcastReceiver(this);
        var filter = new IntentFilter(LoomIpcContract.ActionStatusBroadcast);

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            RegisterReceiver(_statusReceiver, filter, ReceiverFlags.NotExported);
        else
            RegisterReceiver(_statusReceiver, filter);
    }

    private void UnregisterStatusReceiver()
    {
        if (_statusReceiver == null) return;
        try { UnregisterReceiver(_statusReceiver); } catch { }
        try { _statusReceiver.Dispose(); } catch { }
        _statusReceiver = null;
    }

    private sealed class StatusBroadcastReceiver(MainActivity activity) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            try
            {
                string? json = intent?.GetStringExtra(LoomIpcContract.ExtraStatusJson);
                var dto = LoomServiceStatusDto.FromJson(json);
                if (dto != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        activity.LastStatus = dto;
                        activity.StatusUpdated?.Invoke(dto);
                        activity.ViewModel?.ApplyServiceStatus(dto);
                    });
                }
            }
            catch
            {
                // Izolacja uszkodzonego komunikatu IPC przed zabiciem głównego wątku UI
            }
        }
    }
}
