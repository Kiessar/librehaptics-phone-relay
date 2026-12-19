using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using LibreHaptics.Player.UI.ViewModels;

namespace LibreHaptics.Player.UI.Views;

public partial class UserRelayView : UserControl
{
    // Below this width (DIPs) the three state cards stack vertically instead of side by side.
    private const double PortraitWidthThreshold = 640;
    private bool _isPortrait;

    private static readonly ColumnDefinitions LandscapeColumns = new("*,*,*");
    private static readonly ColumnDefinitions PortraitColumns = new("*");
    private static readonly RowDefinitions LandscapeRows = new("*");
    private static readonly RowDefinitions PortraitRows = new("Auto,Auto,Auto");

    public UserRelayView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyOrientation(e.NewSize.Width);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyOrientation(Bounds.Width);
    }

    private void ApplyOrientation(double width)
    {
        if (width <= 0) return;
        bool portrait = width < PortraitWidthThreshold;
        if (portrait == _isPortrait) return;
        _isPortrait = portrait;

        if (portrait)
        {
            // Vertical: EVENTS FROM PC / VEST / FROM YOUR PC stacked, full width.
            CardsGrid.ColumnDefinitions = PortraitColumns;
            CardsGrid.RowDefinitions = PortraitRows;
            CardsGrid.ColumnSpacing = 0;
            CardsGrid.RowSpacing = 10;
            Grid.SetColumn(EventsCard, 0);
            Grid.SetRow(EventsCard, 0);
            Grid.SetColumn(VestCard, 0);
            Grid.SetRow(VestCard, 1);
            Grid.SetColumn(PcCard, 0);
            Grid.SetRow(PcCard, 2);
            FooterPanel.Orientation = Orientation.Vertical;
            FooterPanel.Spacing = 6;
        }
        else
        {
            // Landscape: three equal columns side by side.
            CardsGrid.ColumnDefinitions = LandscapeColumns;
            CardsGrid.RowDefinitions = LandscapeRows;
            CardsGrid.ColumnSpacing = 10;
            CardsGrid.RowSpacing = 0;
            Grid.SetColumn(EventsCard, 0);
            Grid.SetRow(EventsCard, 0);
            Grid.SetColumn(VestCard, 1);
            Grid.SetRow(VestCard, 0);
            Grid.SetColumn(PcCard, 2);
            Grid.SetRow(PcCard, 0);
            FooterPanel.Orientation = Orientation.Horizontal;
            FooterPanel.Spacing = 10;
        }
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
