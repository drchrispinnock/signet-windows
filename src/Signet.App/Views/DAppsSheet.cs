using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// The one place for dApps: paste a pairing code of either kind and see every connection.
/// Octez Connect (Tezos) and WalletConnect (EVM dApps on the Layer 2) codes look nothing alike,
/// so Signet tells them apart itself (<c>DAppCodeKind</c>) and nobody has to know which a dApp uses.
/// Pairing hands over to the dashboard, which shows the wait until the dApp's request opens.
/// </summary>
public sealed partial class DAppsSheet : Sheet
{
    private readonly WalletViewModel model;
    private readonly DAppConnectionManager dapps;
    private readonly WalletConnectManager walletConnect;
    private readonly Ellipse statusLight = new() { Width = 8, Height = 8 };
    private readonly TextBlock statusText = new() { Style = (Style)Application.Current.Resources["CaptionSecondaryText"], VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel startFailure = new() { Spacing = 8 };
    // Masked like a password: whoever holds the code can pair their own wallet
    // with that dApp session, so it should not sit readable on screen.
    private readonly PasswordBox code = new() { PlaceholderText = "Paste the code from the dApp" };
    private readonly Button connectButton = new() { Content = "Connect", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
    private readonly ProgressRing pairing = new() { Width = 16, Height = 16, IsActive = true, Visibility = Visibility.Collapsed };
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly StackPanel connected = new() { Spacing = 10 };
    private bool isPairing;

    /// <summary>One connection in the list, whichever protocol it came through.</summary>
    private sealed record Connection(string Id, string Name, Uri? Icon, string Layer, string Detail, Func<Task> Disconnect);

    public DAppsSheet(WalletViewModel model) : base("dApps", 540)
    {
        this.model = model;
        dapps = model.Dapps;
        walletConnect = model.WalletConnect;

        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        statusLight.VerticalAlignment = VerticalAlignment.Center;
        status.Children.Add(statusLight);
        status.Children.Add(statusText);
        Form.Children.Add(status);
        Form.Children.Add(startFailure);

        Form.Children.Add(new TextBlock { Text = "Pairing code" });
        Form.Children.Add(code);
        Form.Children.Add(Note("In the dApp, choose Signet, Octez Connect, Beacon or WalletConnect, and copy the pairing code (for Octez Connect, under “Pair wallet on another device”). Signet works out which kind it is. A link from the dApp in your browser connects without this window."));
        var pairRow = new Grid { ColumnSpacing = 8 };
        pairRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pairRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pairRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pairRow.Children.Add(pairing);
        error.Style = (Style)Application.Current.Resources["ErrorText"];
        error.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(error, 1);
        pairRow.Children.Add(error);
        Grid.SetColumn(connectButton, 2);
        pairRow.Children.Add(connectButton);
        Form.Children.Add(pairRow);

        Form.Children.Add(new TextBlock { Text = "Connected dApps", Style = (Style)Application.Current.Resources["SheetTitle"], Margin = new Thickness(0, 8, 0, 0) });
        Form.Children.Add(connected);

        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;
        connectButton.Click += (_, _) => Connect();
        code.PasswordChanged += (_, _) => Validate();
        code.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            Connect();
        };
        dapps.PropertyChanged += Changed;
        walletConnect.PropertyChanged += Changed;
        Closed += (_, _) =>
        {
            dapps.PropertyChanged -= Changed;
            walletConnect.PropertyChanged -= Changed;
        };
        Opened += async (_, _) =>
        {
            await dapps.ReloadPermissions();
            await walletConnect.Refresh();
        };
        UpdateStatus();
        UpdateConnected();
        Validate();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DAppConnectionManager.IsStarted) or nameof(DAppConnectionManager.LastError):
                UpdateStatus();
                break;
            case nameof(DAppConnectionManager.Permissions) or nameof(WalletConnectManager.Sessions):
                UpdateConnected();
                break;
        }
    }

    protected override void Validate() =>
        connectButton.IsEnabled = !isPairing && code.Password.Trim().Length > 0;

    private void UpdateStatus()
    {
        var failed = dapps.LastError is not null;
        statusLight.Fill = new SolidColorBrush(dapps.IsStarted ? Microsoft.UI.Colors.Green : failed ? Microsoft.UI.Colors.Red : Microsoft.UI.Colors.Gray);
        statusText.Text = dapps.IsStarted ? "Connected to the relay" : failed ? "Octez Connect failed" : "Starting…";
        ToolTipService.SetToolTip(statusText, dapps.LastError ?? "Signet is listening for Tezos dApps");
        startFailure.Children.Clear();
        if (dapps.LastError is { } failure && !dapps.IsStarted)
        {
            startFailure.Children.Add(new TextBlock { Text = failure, Style = (Style)Application.Current.Resources["ErrorText"] });
            var retry = new Button { Content = "Try again" };
            retry.Click += async (_, _) => await dapps.Restart();
            startFailure.Children.Add(retry);
        }
    }

    private IReadOnlyList<Connection> Connections()
    {
        var tezos = dapps.Permissions.Select(permission => new Connection(
            $"oc-{permission.Id}", permission.AppName, permission.AppIcon,
            permission.NetworkType.StartsWith("tezosx", StringComparison.Ordinal) ? Brand.L2 : "Tezos",
            $"{WalletName(permission.Address)} · {permission.NetworkType} · {string.Join(", ", permission.Scopes)}",
            () => dapps.Disconnect(permission)));
        var evm = walletConnect.Sessions.Select(session => new Connection(
            $"wc-{session.Id}", session.Peer.Name,
            session.Peer.Icons.FirstOrDefault() is { } icon && Uri.TryCreate(icon, UriKind.Absolute, out var url) ? url : null,
            $"{Brand.L2} EVM", SessionDetail(session),
            () => walletConnect.Disconnect(session)));
        return [.. tezos, .. evm];
    }

    private void UpdateConnected()
    {
        connected.Children.Clear();
        var rows = Connections();
        if (rows.Count == 0)
        {
            connected.Children.Add(new TextBlock { Text = "None yet.", Style = (Style)Application.Current.Resources["SecondaryText"] });
            return;
        }
        foreach (var item in rows)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new DAppIconView(item.Icon, 28));
            var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            title.Children.Add(new TextBlock { Text = item.Name, VerticalAlignment = VerticalAlignment.Center });
            title.Children.Add(new Border
            {
                Child = new TextBlock { Text = item.Layer, FontSize = 11 },
                Padding = new Thickness(6, 1, 6, 1), CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center,
                Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"],
            });
            text.Children.Add(title);
            text.Children.Add(new TextBlock
            {
                Text = item.Detail,
                Style = (Style)Application.Current.Resources["CaptionSecondaryText"], TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            var disconnect = new Button { Content = "Disconnect", VerticalAlignment = VerticalAlignment.Center };
            disconnect.Click += async (_, _) => await item.Disconnect();
            Grid.SetColumn(disconnect, 2);
            row.Children.Add(disconnect);
            connected.Children.Add(row);
        }
        var all = new Button { Content = "Disconnect all", Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] };
        all.Click += async (_, _) => await DisconnectAll();
        connected.Children.Add(all);
    }

    private string WalletName(string address) =>
        model.Wallets.FirstOrDefault(w => w.Address.Value == address)?.Alias ?? new Address(address).Shortened();

    private string SessionDetail(WalletConnect.Session session)
    {
        var account = model.Wallets.FirstOrDefault(w => w.Address.Value == session.Account)?.Alias ?? session.Account;
        var chain = model.WalletConnectChains.FirstOrDefault(c => c.ChainID == session.Chain)?.Name ?? $"chain {session.Chain}";
        var host = session.Peer.Host is { } h ? $"{h} · " : "";
        string alias;
        try { alias = new EVMAddress(session.Alias).Shortened; }
        catch (EVMAddress.Problem) { alias = session.Alias; }
        return $"{host}{account} as {alias} · {chain}";
    }

    /// <summary>
    /// Pairs, then steps aside: the dashboard shows the wait, and the dApp's request is the next
    /// sheet. A code refused at once keeps the sheet up with the reason.
    /// </summary>
    private async void Connect()
    {
        if (isPairing || code.Password.Trim().Length == 0) return;
        isPairing = true;
        pairing.Visibility = Visibility.Visible;
        error.Visibility = Visibility.Collapsed;
        Validate();
        try
        {
            await model.StartPairing(code.Password);
            code.Password = "";
            Hide();
        }
        catch (Exception e)
        {
            error.Text = e.Message;
            error.Visibility = Visibility.Visible;
        }
        finally
        {
            isPairing = false;
            pairing.Visibility = Visibility.Collapsed;
            Validate();
        }
    }

    private async Task DisconnectAll()
    {
        await dapps.DisconnectAll();
        foreach (var session in walletConnect.Sessions.ToList()) await walletConnect.Disconnect(session);
    }
}

/// <summary>
/// dApp icon or a generic placeholder. The icon's URL is the dApp's choice, so it is fetched like
/// upstream's artwork: public HTTPS only, through <c>PublicHTTPClient</c>, at most 1 MB.
/// </summary>
public sealed partial class DAppIconView : Grid
{
    private const int MaxBytes = 1024 * 1024;

    public DAppIconView(Uri? url, double size = 44)
    {
        Width = Height = size;
        CornerRadius = new CornerRadius(size * 0.22);
        Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"];
        Children.Add(new FontIcon { Glyph = "", FontSize = size * 0.5, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        if (url is not null && EndpointPolicy.IsPublicHTTPS(url)) _ = Load(url, size);
    }

    private async Task Load(Uri url, double size)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var response = await PublicHTTPClient.Shared.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxBytes) return;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > MaxBytes) return;
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = (int)(size * 2) };
            await bitmap.SetSourceAsync(buffer.AsRandomAccessStream());
            Children.Clear();
            Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform });
        }
        catch (Exception)
        {
            // The placeholder stays.
        }
    }
}
