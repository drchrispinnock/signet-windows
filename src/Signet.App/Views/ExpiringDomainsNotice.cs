using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Signet.Models;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// The user's Tezos Domains names that expire within two months, on the dashboard, soonest
/// first, each with a Renew link to Tezos Domains; dismissable for the session.
/// </summary>
public sealed partial class ExpiringDomainsNotice : UserControl
{
    public ExpiringDomainsNotice(WalletViewModel model)
    {
        var caution = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = "", FontSize = 18, Foreground = caution, VerticalAlignment = VerticalAlignment.Top });

        var lines = new StackPanel { Spacing = 4 };
        var now = DateTimeOffset.Now;
        foreach (var name in model.ExpiringDomains.Take(3))
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            line.Children.Add(new TextBlock { Text = $"{name.Name} expires {DomainReminders.Phrase(name.Expires, now)}", FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = $"· {name.Owner}", Foreground = secondary, VerticalAlignment = VerticalAlignment.Center });
            if (Uri.TryCreate($"https://app.tezos.domains/domain/{name.Name}", UriKind.Absolute, out var url))
                line.Children.Add(new HyperlinkButton { Content = "Renew", NavigateUri = url, Padding = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
            lines.Children.Add(line);
        }
        if (model.ExpiringDomains.Count > 3)
            lines.Children.Add(new TextBlock { Text = $"and {model.ExpiringDomains.Count - 3} more", FontSize = 12, Foreground = secondary });
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);

        var close = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Top,
        };
        ToolTipService.SetToolTip(close, "Hide until Signet starts again");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, "Hide until Signet starts again");
        close.Click += (_, _) => model.ExpiringDomainsDismissed = true;
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);

        Content = new Border
        {
            Child = grid, Padding = new Thickness(10), CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources["SystemFillColorCautionBackgroundBrush"],
        };
    }
}
