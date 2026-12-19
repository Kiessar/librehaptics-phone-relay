using Avalonia;
using Avalonia.Controls;

namespace LibreHaptics.Player.UI.Views;

public partial class SettingsTabView : UserControl
{
    // Wide: title | support | revert | save on one row. Portrait: title full width, support
    // stretched on row 1, REVERT + SAVE side by side on row 2 so the header stays readable.
    private const double CompactWidthThreshold = 640;
    private bool _compact;

    public SettingsTabView()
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
            HeaderGrid.ColumnDefinitions = new ColumnDefinitions("*,*");
            HeaderGrid.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
            HeaderGrid.ColumnSpacing = 8;
            HeaderGrid.RowSpacing = 8;
            Grid.SetColumn(HeaderTitle, 0); Grid.SetRow(HeaderTitle, 0);
            Grid.SetColumnSpan(HeaderTitle, 2);
            Grid.SetColumn(SupportButton, 0); Grid.SetRow(SupportButton, 1);
            Grid.SetColumnSpan(SupportButton, 2);
            SupportButton.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            Grid.SetColumn(RevertButton, 0); Grid.SetRow(RevertButton, 2);
            Grid.SetColumnSpan(RevertButton, 1);
            RevertButton.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            Grid.SetColumn(SaveButton, 1); Grid.SetRow(SaveButton, 2);
            Grid.SetColumnSpan(SaveButton, 1);
            SaveButton.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        }
        else
        {
            HeaderGrid.ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto");
            HeaderGrid.RowDefinitions = new RowDefinitions("Auto");
            HeaderGrid.ColumnSpacing = 10;
            HeaderGrid.RowSpacing = 0;
            Grid.SetColumn(HeaderTitle, 0); Grid.SetRow(HeaderTitle, 0); Grid.SetColumnSpan(HeaderTitle, 1);
            Grid.SetColumn(SupportButton, 1); Grid.SetRow(SupportButton, 0); Grid.SetColumnSpan(SupportButton, 1);
            SupportButton.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            Grid.SetColumn(RevertButton, 2); Grid.SetRow(RevertButton, 0); Grid.SetColumnSpan(RevertButton, 1);
            RevertButton.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            Grid.SetColumn(SaveButton, 3); Grid.SetRow(SaveButton, 0); Grid.SetColumnSpan(SaveButton, 1);
            SaveButton.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        }
    }
}
