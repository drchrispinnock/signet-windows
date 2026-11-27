using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Signet.App.Services;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// Bottom section of the dashboard: activity, assets, NFTs or Tezos Domains names, chosen with a
/// segmented control.
/// </summary>
public sealed partial class ActivityTabsView : UserControl
{
    private readonly WalletViewModel model;
    private readonly SelectorBar tabs = new() { MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly LayerToggles toggles;
    private readonly NFTGridView nftGrid;
    private bool syncingTabs;
    /// <summary>The account and network whose Domains list was last asked for (upstream's <c>.task(id: domainListKey)</c>).</summary>
    private string? requestedDomainKey;

    public ActivityTabsView(WalletViewModel model)
    {
        this.model = model;
        nftGrid = new NFTGridView(new NFTActions(model.TokenNetwork, model.CanTransferTokens, operation => model.NftOperation = operation, download => model.NftDownload = download));
        SyncTabs();
        tabs.SelectionChanged += (_, _) =>
        {
            if (!syncingTabs && tabs.SelectedItem?.Tag is WalletViewModel.ActivityTab tab) model.ActivityTabSelection = tab;
        };
        toggles = new LayerToggles(model) { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(toggles, 1);
        header.Children.Add(tabs);
        header.Children.Add(toggles);
        var grid = new Grid { RowSpacing = 10 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(body, 1);
        grid.Children.Add(header);
        grid.Children.Add(body);
        Content = grid;
        model.PropertyChanged += Changed;
        // Replaced when an experimental setting redraws the dashboard: let go of the model then.
        Unloaded += (_, _) => model.PropertyChanged -= Changed;
        Loaded += (_, _) => { model.PropertyChanged -= Changed; model.PropertyChanged += Changed; };
        Update();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WalletViewModel.IsLoading))
        {
            // Loading only changes the empty note ("Loading…"). Over rows already shown, a refresh
            // (one per block) just brings their times up to date: rebuilding would blank every
            // avatar and picture while it reloads, which is the flicker this avoids.
            if (CurrentListIsEmpty) Update();
            else foreach (var row in transactionRows) row.RefreshTime();
            return;
        }
        if (e.PropertyName is nameof(WalletViewModel.Network))
        {
            // The Domains tab comes and goes with the network.
            SyncTabs();
            Update();
            return;
        }
        if (e.PropertyName is nameof(WalletViewModel.ActivityTabSelection) or nameof(WalletViewModel.Transactions) or nameof(WalletViewModel.Tokens)
            or nameof(WalletViewModel.Nfts) or nameof(WalletViewModel.PortfolioState) or nameof(WalletViewModel.Wallets)
            or nameof(WalletViewModel.ShownLayers) or nameof(WalletViewModel.FiltersLayers)
            or nameof(WalletViewModel.SelectedWallet) or nameof(WalletViewModel.DomainList))
            Update();
    }

    /// <summary>The picker's tabs: the ones the network offers, the shown one selected.</summary>
    private void SyncTabs()
    {
        syncingTabs = true;
        var offered = model.ActivityTabs;
        if (!tabs.Items.Select(i => (WalletViewModel.ActivityTab)i.Tag).SequenceEqual(offered))
        {
            tabs.Items.Clear();
            foreach (var tab in offered) tabs.Items.Add(new SelectorBarItem { Text = tab.RawValue(), Tag = tab });
        }
        foreach (var item in tabs.Items) item.IsSelected = (WalletViewModel.ActivityTab)item.Tag == model.ShownActivityTab;
        syncingTabs = false;
    }

    private bool CurrentListIsEmpty => model.ShownActivityTab switch
    {
        WalletViewModel.ActivityTab.Transactions => model.VisibleTransactions.Count == 0,
        WalletViewModel.ActivityTab.Assets => model.VisibleTokens.Count == 0,
        WalletViewModel.ActivityTab.Domains => true,
        _ => model.VisibleNFTs.Count == 0,
    };

    private readonly List<TransactionRowView> transactionRows = [];

    private void Update()
    {
        toggles.Visibility = model.FiltersLayers ? Visibility.Visible : Visibility.Collapsed;
        toggles.Sync();
        body.Content = model.ShownActivityTab switch
        {
            WalletViewModel.ActivityTab.Transactions => TransactionList(),
            WalletViewModel.ActivityTab.Assets => TokenList(),
            WalletViewModel.ActivityTab.Domains => DomainList(),
            _ => NFTGrid(),
        };
    }

    /// <summary>The Domains tab, asking for the list once per account and network.</summary>
    private UIElement DomainList()
    {
        if (model.DomainListKey is { } key && key != requestedDomainKey)
        {
            requestedDomainKey = key;
            _ = model.LoadDomainList();
        }
        return DomainListView.Build(model);
    }

    internal static TextBlock EmptyNote(string text) => new()
    {
        Text = text, Style = (Style)Application.Current.Resources["SecondaryText"],
        HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 24, 0, 0),
    };

    // ---- Transactions ----------------------------------------------------------------------------

    /// <summary>The last few operations, each with the counterparty's avatar and best-known name.</summary>
    private UIElement TransactionList()
    {
        transactionRows.Clear();
        if (model.VisibleTransactions.Count == 0) return EmptyNote(model.IsLoading ? "Loading…" : model.LayerEmptyText("transactions") ?? "No transactions yet.");
        var list = new StackPanel();
        foreach (var tx in model.VisibleTransactions)
        {
            var row = new TransactionRowView(model, tx);
            transactionRows.Add(row);
            list.Children.Add(row);
            list.Children.Add(Divider(56));
        }
        return new ScrollViewer { Content = list };
    }

    internal static Border Divider(double leading) => new()
    {
        Height = 1, Margin = new Thickness(leading, 0, 0, 0),
        Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
    };

    // ---- Tokens ----------------------------------------------------------------------------------

    /// <summary>The Assets tab: fungible (DeFi) token balances with their logos.</summary>
    private UIElement TokenList()
    {
        var state = model.PortfolioState;
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (model.VisibleTokens.Count == 0)
        {
            grid.Children.Add(EmptyNote(model.IsLoading ? "Loading…" : state is Portfolio.PortfolioState.Unavailable ? "Token data is unavailable." : model.LayerEmptyText("tokens") ?? "No tokens in this account."));
        }
        else
        {
            var list = new StackPanel();
            foreach (var token in model.VisibleTokens)
            {
                list.Children.Add(TokenRow(token));
                list.Children.Add(Divider(56));
            }
            grid.Children.Add(new ScrollViewer { Content = list });
        }
        if (PortfolioStateNote(state) is { } note)
        {
            Grid.SetRow(note, 1);
            grid.Children.Add(note);
        }
        return grid;
    }

    /// <summary>A line under the Assets and NFTs tabs when the list is not the whole story (S26).</summary>
    internal static FrameworkElement? PortfolioStateNote(Portfolio.PortfolioState state)
    {
        var text = state switch
        {
            Portfolio.PortfolioState.Partial p => $"Showing the {p.Fetched} most recently changed tokens; older holdings may be missing.",
            Portfolio.PortfolioState.Unavailable u => $"The indexer could not be read ({u.Reason}). Showing the last known list.",
            _ => null,
        };
        if (text is null) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 6) };
        row.Children.Add(new FontIcon { Glyph = "", FontSize = 12, Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"] });
        row.Children.Add(new TextBlock { Text = text, FontSize = 12, MaxLines = 2, Style = (Style)Application.Current.Resources["CautionText"] });
        return row;
    }

    private UIElement TokenRow(AssetBalance token)
    {
        var contract = token.Kind is AssetBalance.AssetKind.Token t ? t.Contract : null;
        var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 8, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var logo = new Grid { Width = 40, Height = 40 };
        logo.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Fill = (Brush)Application.Current.Resources["ControlAltFillColorTertiaryBrush"] });
        logo.Children.Add(new TextBlock
        {
            Text = token.Symbol.Length > 3 ? token.Symbol[..3] : token.Symbol, FontSize = 11, FontWeight = FontWeights.Bold,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });
        if (token.IconURLs.Count > 0)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            logo.Children.Add(new Border { CornerRadius = new CornerRadius(20), Child = image });
            ArtworkImages.Load(image, token.IconURLs, 80);
        }
        logo.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Stroke = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"], StrokeThickness = 1 });
        row.Children.Add(logo);

        var names = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = token.Name, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        var detail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (contract is not null)
            detail.Children.Add(new TextBlock { Text = new Address(contract).Shortened(), Style = (Style)Application.Current.Resources["MonoText"], Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        if (token.Standard is { } standard)
            detail.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["TagBorder"],
                Child = new TextBlock { Text = standard.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] },
            });
        names.Children.Add(detail);
        Grid.SetColumn(names, 1);
        row.Children.Add(names);

        var amount = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (token.IsLayer2) amount.Children.Add(EtherlinkMark());
        amount.Children.Add(new TextBlock { Text = token.FormattedAmount, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(amount, 2);
        row.Children.Add(amount);

        // The explorer the token's contract is on: Etherlink's for a layer 2 token.
        var explorer = token.IsLayer2 ? model.Network.Layer2 : model.Network;
        ToolTipService.SetToolTip(row, (token.IsLayer2 ? $"On {Brand.L2}\n" : "") + (contract is null ? token.Name : $"{token.Name}\n{contract}"));
        if (contract is not null)
        {
            var menu = new MenuFlyout();
            // Transfer… when the account can sign for the token's layer (upstream's TokenActions).
            if (model.CanTransferToken(token))
            {
                var transfer = new MenuFlyoutItem { Text = "Transfer…" };
                transfer.Click += (_, _) => model.TokenOperation = token;
                menu.Items.Add(transfer);
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            var copy = new MenuFlyoutItem { Text = "Copy contract address" };
            copy.Click += (_, _) => Pasteboard.SetString(contract);
            menu.Items.Add(copy);
            if (explorer?.ExplorerURLForContract(contract) is { } url)
            {
                var view = new MenuFlyoutItem { Text = "View in explorer" };
                view.Click += async (_, _) => await Windows.System.Launcher.LaunchUriAsync(url);
                menu.Items.Add(view);
            }
            row.ContextFlyout = menu;
        }
        return row;
    }

    // ---- NFTs ------------------------------------------------------------------------------------

    /// <summary>The NFTs tab: kept across refreshes so its selection survives them.</summary>
    private UIElement NFTGrid()
    {
        nftGrid.Update(model.VisibleNFTs, model.IsLoading, model.PortfolioState, model.LayerEmptyText("NFTs"));
        return nftGrid;
    }

    /// <summary>
    /// The mark beside a layer 2 row's figure or on its tile, so a list reads "on Etherlink": the
    /// Layer 2's small logo, or an L2 capsule, as Settings' "Layer marks" says (<c>LayerMarks</c>).
    /// </summary>
    internal static FrameworkElement EtherlinkMark(double size = 14)
    {
        FrameworkElement mark = LayerMarksExtensions.Current() == LayerMarks.Labels
            ? new Border
            {
                Child = new TextBlock
                {
                    Text = "L2", FontSize = size * 0.62, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), VerticalAlignment = VerticalAlignment.Center,
                },
                Height = size, Padding = new Thickness(size * 0.28, 0, size * 0.28, 0), CornerRadius = new CornerRadius(size / 2),
                Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            }
            : ChainSideExtensions.SmallLogo($"Assets/{Brand.L2MiniLogo}.svg", size);
        mark.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(mark, $"On {Brand.L2}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(mark, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return mark;
    }
}

/// <summary>
/// Two buttons, Tezos and Etherlink, each lit while that layer's holdings and operations are
/// shown. Beside the activity picker while Layer 2 is on, so every tab can be cut to one chain.
/// Each shows the layer's mark (<c>LayerMarks</c>: a small logo, or L1 / L2).
/// </summary>
public sealed partial class LayerToggles : UserControl
{
    private readonly WalletViewModel model;
    private readonly ToggleButton tezos;
    private readonly ToggleButton etherlink;
    private bool syncing;

    public LayerToggles(WalletViewModel model)
    {
        this.model = model;
        tezos = Toggle(1, "Tezos");
        etherlink = Toggle(2, Brand.L2);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(tezos);
        row.Children.Add(etherlink);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, "Chains shown");
        Content = row;
        Sync();
    }

    private ToggleButton Toggle(int layer, string name)
    {
        FrameworkElement mark = LayerMarksExtensions.Current() == LayerMarks.Labels
            ? new TextBlock { Text = $"L{layer}", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }
            : ChainSideExtensions.SmallLogo(layer == 1 ? "Assets/TezosToken.svg" : $"Assets/{Brand.L2MiniLogo}.svg", 16);
        var button = new ToggleButton { Content = mark, Padding = new Thickness(6, 3, 6, 3), MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) =>
        {
            if (syncing) return;
            var shown = new HashSet<int>(model.ShownLayers);
            if (button.IsChecked == true) shown.Add(layer); else shown.Remove(layer);
            model.ShownLayers = shown;
        };
        return button;
    }

    /// <summary>Lights each button for the layers the model shows.</summary>
    public void Sync()
    {
        syncing = true;
        foreach (var (button, layer, name) in new[] { (tezos, 1, "Tezos"), (etherlink, 2, model.Network.L2Name) })
        {
            var on = model.ShownLayers.Contains(layer);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
            button.IsChecked = on;
            ((FrameworkElement)button.Content).Opacity = on ? 1 : 0.45;
            ToolTipService.SetToolTip(button, on ? $"Showing {name}. Click to hide its transactions, tokens and NFTs." : $"Show {name}");
        }
        syncing = false;
    }
}

/// <summary>One line of history: the counterparty's avatar and name, what happened, and the amount.</summary>
public sealed partial class TransactionRowView : UserControl
{
    private readonly WalletViewModel model;
    private readonly TezosTransaction transaction;
    private readonly TextBlock subtitle;

    /// <summary>Recomputes "3 min. ago" in place: the row itself is kept while the history is unchanged.</summary>
    public void RefreshTime() => subtitle.Text = Subtitle;

    public TransactionRowView(WalletViewModel model, TezosTransaction transaction)
    {
        this.model = model;
        this.transaction = transaction;
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var tertiary = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        var party = Party;

        var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(4, 8, 4, 8), CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = new Grid { Width = 44, Height = 44 };
        avatar.Children.Add(transaction.Counterparty is { } address
            ? new AccountAvatarView(address, 40) { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top }
            : new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 40, Height = 40, Fill = (Brush)Application.Current.Resources["ControlAltFillColorTertiaryBrush"], HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
        avatar.Children.Add(DirectionBadge());
        row.Children.Add(avatar);

        var middle = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        line.Children.Add(new TextBlock { Text = Headline, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        if (party.IsOurs)
        {
            var seal = new FontIcon { Glyph = "", FontSize = 12, Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"] };
            ToolTipService.SetToolTip(seal, "One of your accounts or address-book entries");
            line.Children.Add(seal);
        }
        if (!transaction.IsApplied)
            line.Children.Add(new Border
            {
                Padding = new Thickness(5, 1, 5, 1), CornerRadius = new CornerRadius(7),
                Background = (Brush)Application.Current.Resources["SystemFillColorCriticalBackgroundBrush"],
                Child = new TextBlock { Text = "Failed", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] },
            });
        middle.Children.Add(line);
        subtitle = new TextBlock { Text = Subtitle, Style = (Style)Application.Current.Resources["CaptionSecondaryText"], TextTrimming = TextTrimming.CharacterEllipsis };
        middle.Children.Add(subtitle);
        Grid.SetColumn(middle, 1);
        row.Children.Add(middle);

        var right = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        // The amount, the delegator's balance, or the kind of call; a layer 2 row wears the Etherlink mark.
        var figure = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right };
        if (transaction.IsLayer2) figure.Children.Add(ActivityTabsView.EtherlinkMark());
        right.Children.Add(figure);
        if (transaction.Amount > 0)
        {
            figure.Children.Add(new TextBlock
            {
                Text = SignedAmount, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = transaction.Direction == TezosTransaction.TransactionDirection.Incoming
                    ? (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"] : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            });
        }
        else if (transaction.Kind == TezosTransaction.TransactionKind.Delegation && transaction.DelegatedBalance is > 0 and var balance)
        {
            figure.Children.Add(new TextBlock { Text = AssetBalance.Format(balance, "tz"), Foreground = secondary, HorizontalAlignment = HorizontalAlignment.Right });
            right.Children.Add(new TextBlock { Text = "delegated balance", FontSize = 10, Foreground = tertiary, HorizontalAlignment = HorizontalAlignment.Right });
        }
        else
        {
            figure.Children.Add(new TextBlock { Text = transaction.Kind == TezosTransaction.TransactionKind.Delegation ? "Delegation" : "Call", Foreground = secondary, HorizontalAlignment = HorizontalAlignment.Right });
        }
        if (transaction.Direction != TezosTransaction.TransactionDirection.Incoming && transaction.Fee > 0)
            right.Children.Add(new TextBlock { Text = $"fee {AssetBalance.Format(transaction.Fee, "tz")}", FontSize = 10, Foreground = tertiary, HorizontalAlignment = HorizontalAlignment.Right });
        Grid.SetColumn(right, 2);
        row.Children.Add(right);

        var hover = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        row.PointerEntered += (_, _) => row.Background = hover;
        row.PointerExited += (_, _) => row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        row.Tapped += async (_, _) =>
        {
            if (ExplorerNetwork?.ExplorerURLForOperation(transaction.Hash) is { } url) await Windows.System.Launcher.LaunchUriAsync(url);
        };
        ToolTipService.SetToolTip(row, HelpText);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, $"{Headline}, {Subtitle}, {(transaction.Amount > 0 ? SignedAmount : "")}{(transaction.IsLayer2 ? ", on Etherlink" : "")}");
        Content = row;
    }

    /// <summary>
    /// The network the row's explorer link belongs to: Etherlink's for a layer 2 row (none if
    /// Layer 2 has since been turned off), else the one in use.
    /// </summary>
    private Network? ExplorerNetwork => transaction.IsLayer2 ? model.Network.Layer2 : model.Network;

    private (string Name, bool IsOurs) Party =>
        transaction.Counterparty is { } address ? model.DisplayName(address, transaction.CounterpartyAlias) : ("Unknown", false);

    private TezosTransaction.DelegationRoleKind? Role =>
        model.SelectedWallet is { } wallet ? transaction.DelegationRole(wallet.Address) : null;

    private Border DirectionBadge()
    {
        var (glyph, color) = (Role, transaction.Direction) switch
        {
            (TezosTransaction.DelegationRoleKind.DelegatorJoined, _) => ("", "SystemFillColorSuccessBrush"),
            (TezosTransaction.DelegationRoleKind.DelegatorLeft or TezosTransaction.DelegationRoleKind.DelegatorMoved, _) => ("", "SystemFillColorCautionBrush"),
            (TezosTransaction.DelegationRoleKind.WeDelegated or TezosTransaction.DelegationRoleKind.WeUndelegated, _) => ("", "AccentFillColorDefaultBrush"),
            (_, TezosTransaction.TransactionDirection.Incoming) => ("", "SystemFillColorSuccessBrush"),
            (_, TezosTransaction.TransactionDirection.Outgoing) => ("", "AccentFillColorDefaultBrush"),
            _ => ("", "SystemFillColorNeutralBrush"),
        };
        return new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(9), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Background = (Brush)Application.Current.Resources[color],
            BorderBrush = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"], BorderThickness = new Thickness(1.5),
            Child = new FontIcon { Glyph = glyph, FontSize = 9, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
        };
    }

    private string Headline
    {
        get
        {
            var name = Party.Name;
            if (Role is { } role)
                return role switch
                {
                    TezosTransaction.DelegationRoleKind.WeDelegated => $"Delegated to {name}",
                    TezosTransaction.DelegationRoleKind.WeUndelegated => "Undelegated",
                    TezosTransaction.DelegationRoleKind.DelegatorJoined => $"{name} delegated",
                    TezosTransaction.DelegationRoleKind.DelegatorLeft => $"{name} undelegated",
                    _ => $"{name} moved their delegation",
                };
            if (transaction.Kind == TezosTransaction.TransactionKind.Origination) return $"Originated {name}";
            return transaction.Direction switch
            {
                TezosTransaction.TransactionDirection.Incoming => $"From {name}",
                TezosTransaction.TransactionDirection.SelfTransfer => "To yourself",
                _ => $"To {name}",
            };
        }
    }

    private string Subtitle
    {
        get
        {
            var parts = new List<string> { Relative(transaction.Timestamp) };
            if (transaction.Entrypoint is { } entrypoint) parts.Add($"entrypoint {entrypoint}");
            else if (transaction.IsContractCall) parts.Add("contract");
            if (transaction.Via is { } via) parts.Add($"via {model.DisplayName(via, null).Name}");
            if (!Party.IsOurs && transaction.CounterpartyAlias is not null) parts.Add("name from TzKT");
            return string.Join(" · ", parts);
        }
    }

    private string SignedAmount
    {
        get
        {
            var sign = transaction.Direction switch
            {
                TezosTransaction.TransactionDirection.Incoming => "+",
                TezosTransaction.TransactionDirection.Outgoing => "−",
                _ => "",
            };
            return sign + AssetBalance.Format(transaction.Amount, "tz");
        }
    }

    private string HelpText
    {
        get
        {
            var lines = new List<string> { transaction.Hash, $"Block {transaction.Level.ToString("N0", CultureInfo.CurrentCulture)}", transaction.Timestamp.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) };
            if (transaction.IsLayer2) lines.Insert(0, $"On {Brand.L2}");
            if (transaction.Counterparty is { } address) lines.Add(address.Value);
            if (ExplorerNetwork?.ExplorerURLForOperation(transaction.Hash) is not null) lines.Add("Click to view in the explorer");
            return string.Join("\n", lines);
        }
    }

    /// <summary>Abbreviated relative time, like <c>RelativeDateTimeFormatter</c>'s <c>.abbreviated</c> style ("3 hr. ago").</summary>
    private static string Relative(DateTimeOffset date)
    {
        var seconds = (DateTimeOffset.Now - date).TotalSeconds;
        if (seconds < 60) return seconds < 5 ? "now" : $"{(int)seconds} sec. ago";
        if (seconds < 3600) return $"{(int)(seconds / 60)} min. ago";
        if (seconds < 86400) return $"{(int)(seconds / 3600)} hr. ago";
        if (seconds < 7 * 86400) return $"{(int)(seconds / 86400)} day{((int)(seconds / 86400) == 1 ? "" : "s")} ago";
        if (seconds < 30 * 86400) return $"{(int)(seconds / (7 * 86400))} wk. ago";
        if (seconds < 365 * 86400) return $"{(int)(seconds / (30 * 86400))} mo. ago";
        return $"{(int)(seconds / (365 * 86400))} yr. ago";
    }
}
