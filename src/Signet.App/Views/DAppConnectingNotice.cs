using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// A dApp being connected from a browser link, a scan or the dApps sheet: the wait for its first
/// request, or why it did not come. Its request's own sheet replaces it.
/// </summary>
public sealed partial class DAppConnectingNotice : UserControl
{
    public DAppConnectingNotice(WalletViewModel model, DAppConnecting connecting)
    {
        var failed = connecting.Phase is DAppConnecting.PhaseValue.Failed;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(failed
            ? new FontIcon { Glyph = "", FontSize = 16, Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"], VerticalAlignment = VerticalAlignment.Center }
            : new ProgressRing { Width = 16, Height = 16, IsActive = true, VerticalAlignment = VerticalAlignment.Center });
        var text = new TextBlock { Text = connecting.Text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var close = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(close, "Hide");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, "Hide");
        close.Click += (_, _) => model.DappConnecting = null;
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);

        Content = new Border
        {
            Child = grid, Padding = new Thickness(10), CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources[failed ? "SystemFillColorCautionBackgroundBrush" : "SystemFillColorAttentionBackgroundBrush"],
        };
    }
}
