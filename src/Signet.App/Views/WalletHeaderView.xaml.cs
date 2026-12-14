using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Signet.App.Services;
using Signet.Models;
using Signet.ViewModels;
using Windows.System;

namespace Signet.App.Views;

/// <summary>
/// Left side of the header: alias (a dropdown that switches wallets), shortened address with a
/// copy button, then any Tezos Domains names.
/// </summary>
public sealed partial class WalletIdentityView : UserControl
{
    private WalletViewModel? model;

    public WalletIdentityView()
    {
        InitializeComponent();
    }

    public WalletViewModel Model
    {
        get => model!;
        set
        {
            model = value;
            model.PropertyChanged += Changed;
            Update();
        }
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WalletViewModel.SelectedWallet) or nameof(WalletViewModel.Wallets) or nameof(WalletViewModel.Domains)
            or nameof(WalletViewModel.SessionWallets) or nameof(WalletViewModel.LinkedEVMAddress))
            Update();
    }

    private void Update()
    {
        if (model?.SelectedWallet is not { } wallet) return;
        Avatar.Address = wallet.Address;
        AliasText.Text = wallet.Alias;
        AutomationProperties.SetName(Picker, $"Account {wallet.Alias}. Switch account");
        AddressText.Text = wallet.Address.Shortened();
        ToolTipService.SetToolTip(AddressText, wallet.Address.Value);

        // The tags sit on the address line, not beside the alias: a long alias left them no room.
        Tags.Children.Clear();
        if (wallet.Address.IsContract) Tags.Children.Add(TagView("Contract", ""));
        else if (wallet.KeyKind == KeyKind.None) Tags.Children.Add(TagView("Watch only", "", "Signet has no key for this address; you can watch it and send to it."));
        if (wallet.KeyKind == KeyKind.Ledger)
            Tags.Children.Add(TagView("Ledger", "", $"This key lives on a Ledger{(wallet.LedgerKey is { } key ? $" ({key.FullPath})" : "")}. Operations are approved on the device."));
        if (wallet.KeyKind == KeyKind.Airgap)
            Tags.Children.Add(TagView("AirGap", "", "This key lives in AirGap Vault on a phone. Signet holds only the address and public key."));
        if (wallet.KeyKind == KeyKind.Remote)
            Tags.Children.Add(TagView("Remote signer", "", $"This key is held by a remote signer{(wallet.RemoteSigner is { } signer ? $" at {signer.Endpoint}" : "")}. Signet sends it what is to be signed and checks every signature against the account's key."));
        if (wallet.IsSessionOnly) Tags.Children.Add(SessionTag());

        DomainList.Children.Clear();
        if (ShowEVMAddress.IsOn && EVM(model.LinkedEVMAddress) is { } evm) DomainList.Children.Add(EVMLine(evm));
        foreach (var domain in model.Domains)
        {
            // One line, cut with an ellipsis (WinUI has no middle truncation), the whole name as the tooltip.
            var text = new TextBlock { Text = domain, Style = (Style)Application.Current.Resources["SecondaryText"],
                                       TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(text, domain);
            DomainList.Children.Add(text);
        }

        BuildPicker(wallet);
    }

    private void BuildPicker(Wallet current)
    {
        PickerMenu.Items.Clear();
        var mine = model!.Wallets.Where(w => w.KeyKind != KeyKind.None).ToList();
        var book = model.Wallets.Where(w => w.KeyKind == KeyKind.None && !w.Address.IsContract).ToList();
        var contracts = model.Wallets.Where(w => w.Address.IsContract).ToList();
        Section("My accounts", mine);
        Section("Address book", book);
        Section("Contracts", contracts);

        void Section(string title, List<Wallet> wallets)
        {
            if (wallets.Count == 0) return;
            if (PickerMenu.Items.Count > 0) PickerMenu.Items.Add(new MenuFlyoutSeparator());
            PickerMenu.Items.Add(new MenuFlyoutItem { Text = title, IsEnabled = false });
            foreach (var wallet in wallets)
            {
                var item = new ToggleMenuFlyoutItem { Text = $"{wallet.Alias}  {wallet.Address.Shortened()}", IsChecked = wallet.Id == current.Id };
                item.Click += (_, _) => model.Select(wallet);
                PickerMenu.Items.Add(item);
            }
        }
    }

    private static Border TagView(string text, string glyph, string? help = null)
    {
        var border = new Border { Style = (Style)Application.Current.Resources["TagBorder"] };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 10, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        row.Children.Add(new TextBlock { Text = text, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        border.Child = row;
        if (help is not null) ToolTipService.SetToolTip(border, help);
        return border;
    }

    /// <summary>Orange, unlike the other tags: this key is lost at quit unless Remember key is used.</summary>
    private static Border SessionTag()
    {
        var orange = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        var border = new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 1, 7, 2), VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.Resources["SystemFillColorCautionBackgroundBrush"], BorderBrush = orange, BorderThickness = new Thickness(1),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(new FontIcon { Glyph = "", FontSize = 10, Foreground = orange });
        row.Children.Add(new TextBlock { Text = "Session only", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = orange });
        border.Child = row;
        ToolTipService.SetToolTip(border, "A paper key held in memory only. It is not in the wallet directory or any backup and is forgotten when Signet quits. Use Remember key… in the menu to keep it.");
        return border;
    }

    private static EVMAddress? EVM(string? text)
    {
        if (text is null) return null;
        try { return new EVMAddress(text); }
        catch (EVMAddress.Problem) { return null; }
    }

    /// <summary>
    /// The account's EVM address (experimental "Show EVM address"), only once it is linked,
    /// shortened and set like the Tezos address.
    /// </summary>
    private static StackPanel EVMLine(EVMAddress evm)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var full = evm.Checksummed;
        // Cut and set exactly like the Tezos address above it.
        var text = new TextBlock
        {
            Text = $"{full[..11]}...{full[^8..]}", Style = (Style)Application.Current.Resources["MonoText"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true,
        };
        ToolTipService.SetToolTip(text, $"{full}, this account on {Brand.L2}'s EVM side");
        line.Children.Add(text);
        var icon = new FontIcon { Glyph = "\uE8C8", FontSize = 14 };
        var copy = new Button { Content = icon, Padding = new Thickness(6, 4, 6, 4), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(copy, "Copy EVM address");
        AutomationProperties.SetName(copy, "Copy EVM address");
        copy.Click += async (_, _) =>
        {
            Pasteboard.SetString(full);
            icon.Glyph = "\uE73E";
            await Task.Delay(1500);
            icon.Glyph = "\uE8C8";
        };
        line.Children.Add(copy);
        return line;
    }

    private async void CopyAddress(object sender, RoutedEventArgs e)
    {
        if (model?.SelectedWallet is not { } wallet) return;
        Pasteboard.SetString(wallet.Address.Value);
        CopyIcon.Glyph = "";
        await Task.Delay(1500);
        CopyIcon.Glyph = "";
    }
}

/// <summary>
/// The one list of account actions for the burger menu (upstream also puts it in the menu bar's
/// Operations menu; a Windows app has no menu bar, so the shortcuts live here). Items whose
/// screens are not ported yet are shown disabled so the menu matches the Mac's.
/// </summary>
public static class OperationsMenuItems
{

    /// <param name="openSettings">Upstream opens the Settings scene with <c>SettingsLink</c>; here the home view shows the dialog.</param>
    public static void Fill(MenuFlyout menu, WalletViewModel model, Action openSettings, Action checkForUpdates)
    {
        menu.Items.Clear();
        var hasWallet = model.SelectedWallet is not null;
        menu.Items.Add(Item("Create account…", () => model.IsPresentingCreateWallet = true, VirtualKey.N, VirtualKeyModifiers.Control));
        menu.Items.Add(Item("Import account…", () => model.IsPresentingImportAccount = true, VirtualKey.I, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift));
        menu.Items.Add(Item("Connect Ledger…", () => model.IsPresentingConnectLedger = true, VirtualKey.L, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift));
        menu.Items.Add(Item("Connect Remote Signer…", () => model.IsPresentingConnectRemoteSigner = true));
        if (model.HasCamera) menu.Items.Add(Item("Scan QR code…", () => model.IsPresentingScanQR = true));
        menu.Items.Add(Item("Rename account…", () => model.IsPresentingRenameWallet = true, enabled: hasWallet));
        menu.Items.Add(Item("Export secret key…", () => model.IsPresentingExportKey = true, enabled: model.CanExportSelectedKey));
        if (model.CanProveSelectedKey) menu.Items.Add(Item("Create proof of possession…", () => model.IsPresentingProofOfPossession = true));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Add address…", () => model.IsPresentingAddAddress = true, VirtualKey.N, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift));
        if (model.CanRememberSelectedKey) menu.Items.Add(Item("Remember key…", () => model.IsPresentingRememberKey = true));
        menu.Items.Add(Item("Forget account…", () => model.IsPresentingForget = true, enabled: hasWallet));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("dApps…", () => model.IsPresentingConnectDApp = true, VirtualKey.D, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift));
        if (model.CanBridge) menu.Items.Add(Item("Bridge…", () => model.IsPresentingBridge = true));
        menu.Items.Add(Item("Move assets…", () => model.IsPresentingMoveAssets = true, enabled: model.CanMoveAssets));
        if (model.CanShield)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Item("Shield tez…", () => model.IsPresentingShield = true));
            menu.Items.Add(Item("Unshield tez…", () => model.IsPresentingUnshield = true));
            menu.Items.Add(Item("Send shielded…", () => model.IsPresentingSendShielded = true));
            menu.Items.Add(Item("Shielded address…", () => model.IsPresentingShieldedAddress = true));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Create multisig…", () => model.IsPresentingCreateMultisig = true));
        menu.Items.Add(Item("Add multisig…", () => model.IsPresentingAddMultisig = true));
        menu.Items.Add(Item("Sign multisig transaction…", () => model.IsPresentingSignMultisig = true));
        menu.Items.Add(Item("Submit multisig transaction…", () => model.IsPresentingSubmitMultisig = true));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Baking…", () => model.IsPresentingBaking = true, enabled: hasWallet));
        if (model.CanGovern) menu.Items.Add(Item("Governance…", () => model.IsPresentingGovernance = true));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Networks…", () => model.IsPresentingNetworks = true));
        menu.Items.Add(Item("Shielded settings…", () => model.IsPresentingShieldSettings = true));
        var settings = Item("Settings…", openSettings);
        settings.KeyboardAcceleratorTextOverride = "Ctrl+,";
        menu.Items.Add(settings);
        // Upstream has "Check for Updates…" in the app menu; Windows has none, so it sits here.
        menu.Items.Add(Item("Check for Updates…", checkForUpdates));
        menu.Items.Add(Item("Refresh", () => _ = model.Refresh(), VirtualKey.R, VirtualKeyModifiers.Control, hasWallet));
        // Upstream's Help menu (Windows has no menu bar).
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Getting Started", () => GettingStartedWindow.Show(menu.XamlRoot?.RasterizationScale ?? 1)));
        menu.Items.Add(Item("Signet Website", () => _ = Windows.System.Launcher.LaunchUriAsync(GettingStartedWindow.WebsiteURL)));
    }

    private static MenuFlyoutItem Item(string text, Action? action, VirtualKey key = VirtualKey.None, VirtualKeyModifiers modifiers = VirtualKeyModifiers.None,
                                       bool enabled = true, string? help = null)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled && action is not null };
        if (action is not null) item.Click += (_, _) => action();
        // The shortcut itself is installed on the window (InstallShortcuts); the item only shows it.
        if (key != VirtualKey.None)
            item.KeyboardAcceleratorTextOverride = (modifiers.HasFlag(VirtualKeyModifiers.Control) ? "Ctrl+" : "") +
                                                   (modifiers.HasFlag(VirtualKeyModifiers.Shift) ? "Shift+" : "") + key;
        if (help is not null) ToolTipService.SetToolTip(item, help);
        return item;
    }

    /// <summary>
    /// The burger menu's shortcuts, live while the window is open even when the menu is closed
    /// (the Mac's menu bar keeps them reachable the same way).
    /// </summary>
    public static void InstallShortcuts(UIElement root, WalletViewModel model, Action openSettings)
    {
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action, Func<bool>? enabled = null)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                args.Handled = true;
                if (enabled?.Invoke() ?? true) action();
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
        Add(VirtualKey.N, VirtualKeyModifiers.Control, () => model.IsPresentingCreateWallet = true);
        Add(VirtualKey.I, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => model.IsPresentingImportAccount = true);
        Add(VirtualKey.N, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => model.IsPresentingAddAddress = true);
        Add(VirtualKey.D, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => model.IsPresentingConnectDApp = true);
        Add(VirtualKey.L, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => model.IsPresentingConnectLedger = true);
        Add(VirtualKey.R, VirtualKeyModifiers.Control, () => _ = model.Refresh(), () => model.SelectedWallet is not null);
        Add((VirtualKey)188, VirtualKeyModifiers.Control, openSettings);  // Ctrl+, (VK_OEM_COMMA), as on the Mac
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }
}
