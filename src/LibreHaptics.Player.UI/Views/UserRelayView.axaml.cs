using Avalonia.Controls;
using Avalonia.Interactivity;
using LibreHaptics.Player.UI.ViewModels;

namespace LibreHaptics.Player.UI.Views;

public partial class UserRelayView : UserControl
{
    public UserRelayView()
    {
        InitializeComponent();
    }

    private async void OnCopyRelayCommandClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            vm.UserCopyFeedbackText = "clipboard unavailable";
            return;
        }
        try
        {
            await clipboard.SetTextAsync(vm.BuildRelayCommandText());
            vm.UserCopyFeedbackText = "Copied!";
        }
        catch
        {
            vm.UserCopyFeedbackText = "copy failed";
        }
    }
}
