using Avalonia.Controls;
using Avalonia.Interactivity;
using LibreHaptics.Player.UI.ViewModels;

namespace LibreHaptics.Player.UI.Views;

public partial class DebugTabView : UserControl
{
    public DebugTabView()
    {
        InitializeComponent();
    }

    private async void OnCopyDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            vm.DebugFeedbackText = "Clipboard unavailable on this platform";
            return;
        }
        try
        {
            await clipboard.SetTextAsync(vm.BuildDiagnosticsText());
            vm.MarkDiagnosticsCopied();
        }
        catch
        {
            vm.DebugFeedbackText = "Could not write to clipboard";
        }
    }
}
