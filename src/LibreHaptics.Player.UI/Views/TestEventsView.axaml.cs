using Avalonia;
using Avalonia.Controls;

namespace LibreHaptics.Player.UI.Views;

public partial class TestEventsView : UserControl
{
    // Motor picker (254 px) + parameters are side by side on wide screens; in portrait the
    // picker stacks above the parameters at full width so both stay usable.
    private const double CompactWidthThreshold = 640;
    private const double PickerWidth = 254;
    private bool _compact;

    public TestEventsView()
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
            LayoutGrid.ColumnDefinitions = new ColumnDefinitions("*");
            LayoutGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            LayoutGrid.ColumnSpacing = 0;
            LayoutGrid.RowSpacing = 14;
            LeftPanel.Width = double.NaN;
            Grid.SetColumn(LeftPanel, 0); Grid.SetRow(LeftPanel, 0);
            Grid.SetColumn(RightPanel, 0); Grid.SetRow(RightPanel, 1);
        }
        else
        {
            LayoutGrid.ColumnDefinitions = new ColumnDefinitions("Auto,*");
            LayoutGrid.RowDefinitions = new RowDefinitions("*");
            LayoutGrid.ColumnSpacing = 14;
            LayoutGrid.RowSpacing = 0;
            LeftPanel.Width = PickerWidth;
            Grid.SetColumn(LeftPanel, 0); Grid.SetRow(LeftPanel, 0);
            Grid.SetColumn(RightPanel, 1); Grid.SetRow(RightPanel, 0);
        }
    }
}
