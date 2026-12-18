using Avalonia;
using Avalonia.Controls;

namespace LibreHaptics.Player.UI.Views;

public partial class TopBarView : UserControl
{
    // Compact mode (< 640 DIPs): brand + STOP on row 0, USER/DEV on row 1, telemetry strip
    // (DEV only) wraps on row 2 across the full width instead of squeezing the title/buttons.
    private const double CompactWidthThreshold = 640;
    private bool _compact;

    public TopBarView()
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
            BarGrid.ColumnDefinitions = new ColumnDefinitions("*,Auto");
            BarGrid.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
            BarGrid.ColumnSpacing = 8;
            BarGrid.RowSpacing = 6;
            Grid.SetColumn(BrandHost, 0);
            Grid.SetRow(BrandHost, 0);
            Grid.SetColumn(KillButton, 1);
            Grid.SetRow(KillButton, 0);
            KillButton.MinWidth = 88;
            Grid.SetColumn(ModeHost, 0);
            Grid.SetRow(ModeHost, 1);
            Grid.SetColumnSpan(ModeHost, 2);
            ModeHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            ModeHost.Margin = new Thickness(0);
            Grid.SetColumn(TelemetryHost, 0);
            Grid.SetRow(TelemetryHost, 2);
            Grid.SetColumnSpan(TelemetryHost, 2);
            TelemetryHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            TelemetryHost.Margin = new Thickness(0, 2, 0, 0);
        }
        else
        {
            BarGrid.ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto");
            BarGrid.RowDefinitions = new RowDefinitions("Auto");
            BarGrid.ColumnSpacing = 10;
            BarGrid.RowSpacing = 0;
            Grid.SetColumn(BrandHost, 0);
            Grid.SetRow(BrandHost, 0);
            Grid.SetColumn(ModeHost, 1);
            Grid.SetRow(ModeHost, 0);
            Grid.SetColumnSpan(ModeHost, 1);
            ModeHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            ModeHost.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(TelemetryHost, 2);
            Grid.SetRow(TelemetryHost, 0);
            Grid.SetColumnSpan(TelemetryHost, 1);
            TelemetryHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            TelemetryHost.Margin = new Thickness(0);
            Grid.SetColumn(KillButton, 3);
            Grid.SetRow(KillButton, 0);
            KillButton.MinWidth = 104;
        }
    }
}
