using Avalonia;
using Avalonia.Controls;

namespace LibreHaptics.Player.UI.Views;

public partial class MainView : UserControl
{
    // Below this width (DIPs) the DEV workspace drops the 320 px hardware sidebar and exposes
    // HARDWARE as a tab so tabs + content use the full phone width.
    private const double CompactWidthThreshold = 640;
    private const int HardwareTabIndex = 5;
    private bool _compact;

    public MainView()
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
            DevGrid.ColumnDefinitions = new ColumnDefinitions("*");
            DevGrid.RowDefinitions = new RowDefinitions("*");
            DevGrid.ColumnSpacing = 0;
            SidebarHost.IsVisible = false;
            Grid.SetColumn(SidebarHost, 0);
            Grid.SetRow(SidebarHost, 0);
            Grid.SetColumn(TabsPanel, 0);
            Grid.SetRow(TabsPanel, 0);
            HardwareTab.IsVisible = true;
        }
        else
        {
            // selected HARDWARE tab has no place in landscape: fall back to MODS before hiding it
            if (WorkspaceTabs.SelectedIndex == HardwareTabIndex) WorkspaceTabs.SelectedIndex = 0;
            HardwareTab.IsVisible = false;
            DevGrid.ColumnDefinitions = new ColumnDefinitions("320,*");
            DevGrid.RowDefinitions = new RowDefinitions("*");
            DevGrid.ColumnSpacing = 10;
            SidebarHost.IsVisible = true;
            Grid.SetColumn(SidebarHost, 0);
            Grid.SetRow(SidebarHost, 0);
            Grid.SetColumn(TabsPanel, 1);
            Grid.SetRow(TabsPanel, 0);
        }
    }
}
