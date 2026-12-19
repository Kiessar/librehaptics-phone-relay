using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LibreHaptics.Player.Android.Services;
using LibreHaptics.Player.UI.ViewModels;
using LibreHaptics.Player.UI.Views;

namespace LibreHaptics.Player.Android;

public sealed class App : Avalonia.Application
{
    internal static MainViewModel? SharedViewModel { get; private set; }
    internal static MainView? SharedMainView { get; private set; }
    internal static AndroidAppPaths? SharedPaths { get; private set; }
    internal static AndroidGamePlatformInstaller? SharedInstaller { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var activity = MainActivity.CurrentInstance;
        MainViewModel vm;

        if (SharedViewModel != null)
        {
            vm = SharedViewModel;
        }
        else if (activity != null)
        {
            var paths = new AndroidAppPaths(activity);
            var installer = new AndroidGamePlatformInstaller(activity);
            SharedPaths = paths;
            SharedInstaller = installer;
            vm = new MainViewModel(activity, paths, activity, installer);
            SharedViewModel = vm;
            activity.ViewModel = vm;
            activity.Installer = installer;
            vm.LoadFromDisk();
        }
        else
        {
            vm = new MainViewModel();
            SharedViewModel = vm;
        }

        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            var mainView = new MainView { DataContext = vm };
            SharedMainView = mainView;
            singleView.MainView = mainView;
            if (activity != null)
            {
                activity.RootVisual = mainView;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
