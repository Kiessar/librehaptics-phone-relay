using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LibreHaptics.Player.UI.ViewModels;

namespace LibreHaptics.Player.UI.Views;

public partial class DebugTabView : UserControl
{
    // Phone DEBUG diagnostics are two-column on wide screens and stack vertically in portrait.
    private const double CompactWidthThreshold = 640;
    private bool _compact;

    public DebugTabView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => ApplyLayout(e.NewSize.Width);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyLayout(Bounds.Width);
    }

    private void ApplyLayout(double width)
    {
        if (width <= 0) return;
        bool compact = width < CompactWidthThreshold;
        if (compact == _compact) return;
        _compact = compact;
        if (compact)
        {
            OverviewGrid.ColumnDefinitions = new ColumnDefinitions("*");
            OverviewGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            OverviewGrid.ColumnSpacing = 0;
            OverviewGrid.RowSpacing = 10;
            Grid.SetColumn(OverviewLeft, 0); Grid.SetRow(OverviewLeft, 0);
            Grid.SetColumn(OverviewRight, 0); Grid.SetRow(OverviewRight, 1);

            LogsGrid.ColumnDefinitions = new ColumnDefinitions("*");
            LogsGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            LogsGrid.ColumnSpacing = 0;
            LogsGrid.RowSpacing = 10;
            Grid.SetColumn(MatrixPanel, 0); Grid.SetRow(MatrixPanel, 0);
            Grid.SetColumn(PacketsPanel, 0); Grid.SetRow(PacketsPanel, 1);
        }
        else
        {
            OverviewGrid.ColumnDefinitions = new ColumnDefinitions("*,*");
            OverviewGrid.RowDefinitions = new RowDefinitions("Auto");
            OverviewGrid.ColumnSpacing = 10;
            OverviewGrid.RowSpacing = 0;
            Grid.SetColumn(OverviewLeft, 0); Grid.SetRow(OverviewLeft, 0);
            Grid.SetColumn(OverviewRight, 1); Grid.SetRow(OverviewRight, 0);

            LogsGrid.ColumnDefinitions = new ColumnDefinitions("Auto,*");
            LogsGrid.RowDefinitions = new RowDefinitions("Auto");
            LogsGrid.ColumnSpacing = 10;
            LogsGrid.RowSpacing = 0;
            Grid.SetColumn(MatrixPanel, 0); Grid.SetRow(MatrixPanel, 0);
            Grid.SetColumn(PacketsPanel, 1); Grid.SetRow(PacketsPanel, 0);
        }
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
