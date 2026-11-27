using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// Move assets (under Bridge in the burger menu): everything one account holds goes to another
/// account in the list or address book: tez and NFTs, on Tezos and, with Layer 2 on, on
/// Etherlink (fungible tokens and domains later). Choose the two accounts, accept that the
/// move may be one way (and, when Signet holds no key for the destination, that it is out of
/// reach from here), review what the plan found, then each layer goes out as one operation
/// group. Staked or unstaking tez, or a baker, stop it at the review (<c>PlanMoveAssets</c>).
/// Windows: Back is the dialog's secondary button and Cancel its close button.
/// </summary>
public sealed partial class MoveAssetsSheet : Sheet
{
    private enum Step { Choose, Warn, Review, Working, Done }

    private readonly WalletViewModel model;
    private Step step = Step.Choose;
    private string? sourceID;
    private string? destinationID;
    private bool understoodOneWay;
    private bool understoodNoKey;
    private WalletViewModel.MoveAssetsPlan? plan;
    private string? planError;
    private bool isPlanning;
    private string passphrase = "";
    private string? errorMessage;
    private readonly List<WalletViewModel.MoveAssetsStep> completed = [];
    private CancellationTokenSource? planning;

    public MoveAssetsSheet(WalletViewModel model) : base("Move assets", 560)
    {
        this.model = model;
        var selected = model.SelectedWallet;
        sourceID = model.MoveSources.Any(w => w.Id == selected?.Id) ? selected?.Id : model.MoveSources.FirstOrDefault()?.Id;
        Primary("Continue", Advance);
        SecondaryButtonClick += (_, args) => { args.Cancel = true; Back(); };
        // A move being signed and sent must not be abandoned with Esc.
        Closing += (_, args) => { if (step == Step.Working) args.Cancel = true; };
        Closed += (_, _) => planning?.Cancel();
        Render();
    }

    private Wallet? Source => plan?.Source ?? model.MoveSources.FirstOrDefault(w => w.Id == sourceID);
    private Wallet? Destination => plan?.Destination ?? model.MoveDestinations(Source).FirstOrDefault(w => w.Id == destinationID);
    private bool DestinationHoldsKey => Destination is not { } destination || WalletViewModel.HoldsKey(destination);
    private bool NeedsPassphrase => Source?.KeyKind == KeyKind.Encrypted;
    private bool SignsOnLedger => Source?.KeyKind == KeyKind.Ledger;

    // ---- Steps -----------------------------------------------------------------------------------

    private void Render()
    {
        Form.Children.Clear();
        switch (step)
        {
            case Step.Choose: BuildChooser(); break;
            case Step.Warn: BuildWarnings(); break;
            case Step.Review: BuildReview(); break;
            default: BuildProgress(); break;
        }
        ShowError(errorMessage);
        PrimaryButtonText = step switch { Step.Review => "Move", Step.Working => "Move", Step.Done => "Done", _ => "Continue" };
        PrimaryButtonStyle = step is Step.Review or Step.Working
            ? (Style)Application.Current.Resources["AccentButtonStyle"]
            : (Style)Application.Current.Resources["DefaultButtonStyle"];
        SecondaryButtonText = step == Step.Warn || (step == Step.Review && !isPlanning) ? "Back" : "";
        CloseButtonText = step is Step.Working or Step.Done ? "" : "Cancel";
        Validate();
    }

    protected override void Validate() => IsPrimaryButtonEnabled = step switch
    {
        Step.Choose => Source is not null && Destination is not null,
        Step.Warn => understoodOneWay && (DestinationHoldsKey || understoodNoKey),
        Step.Review => plan is not null && !isPlanning && !(NeedsPassphrase && passphrase.Length == 0),
        Step.Working => false,
        _ => true,
    };

    private void BuildChooser()
    {
        var from = new ComboBox { Header = "From", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var wallet in model.MoveSources)
        {
            from.Items.Add(new ComboBoxItem { Content = TitleOf(wallet), Tag = wallet.Id });
            if (wallet.Id == sourceID) from.SelectedIndex = from.Items.Count - 1;
        }
        from.SelectionChanged += (_, _) =>
        {
            sourceID = (from.SelectedItem as ComboBoxItem)?.Tag as string;
            if (destinationID == sourceID) destinationID = null;
            Render();
        };
        Form.Children.Add(from);

        var destinations = model.MoveDestinations(Source);
        var mine = destinations.Where(WalletViewModel.HoldsKey).ToList();
        var others = destinations.Where(w => !WalletViewModel.HoldsKey(w)).ToList();
        Form.Children.Add(new TextBlock { Text = "To" });
        var to = ChooseMenu(Destination is { } chosen ? TitleOf(chosen) : "Choose an account",
            ("My accounts", mine.Select(w => (TitleOf(w), (Action)(() => { destinationID = w.Id; Render(); }), true))),
            ("Address book", others.Select(w => (TitleOf(w), (Action)(() => { destinationID = w.Id; Render(); }), true))));
        to.HorizontalAlignment = HorizontalAlignment.Stretch;
        to.HorizontalContentAlignment = HorizontalAlignment.Left;
        Form.Children.Add(to);

        var network = model.Network;
        Form.Children.Add(Note($"Everything in the first account moves to the second: its tez, tokens and NFTs on {network.Name}{(network.HasL2 ? $" and on {network.L2Name}" : "")}{(network.TezosDomainsURL is not null ? ", and the Tezos Domains names it owns, pointed at the new account" : "")}."));
    }

    private void BuildWarnings()
    {
        Form.Children.Add(Pair());
        var oneWay = new StackPanel { Spacing = 6 };
        oneWay.Children.Add(Heading("Moving assets may be one way.", "", "SystemFillColorCautionBrush"));
        oneWay.Children.Add(Note($"Signet cannot undo the move. Getting anything back means sending it back from “{Destination?.Alias ?? ""}”, which only whoever holds that account's key can do, and costs fees again."));
        oneWay.Children.Add(Toggle("I understand that the move cannot be undone from here", understoodOneWay, value => understoodOneWay = value));
        Form.Children.Add(oneWay);
        if (!DestinationHoldsKey && Destination is { } destination)
        {
            var noKey = new StackPanel { Spacing = 6 };
            noKey.Children.Add(Heading($"Signet does not hold the key for “{destination.Alias}”.", "", "SystemFillColorCriticalBrush"));
            noKey.Children.Add(Note($"It is {(destination.KeyKind == KeyKind.None ? "an address book entry" : "an account Signet cannot sign for")}. Unless you hold its key somewhere else, everything moved there is out of your reach for good."));
            noKey.Children.Add(Toggle($"I hold the key to “{destination.Alias}” elsewhere, or I mean to give these assets away", understoodNoKey, value => understoodNoKey = value));
            Form.Children.Add(noKey);
        }
    }

    private void BuildReview()
    {
        Form.Children.Add(Pair());
        if (isPlanning)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new ProgressRing { Width = 14, Height = 14, IsActive = true });
            row.Children.Add(new TextBlock { Text = "Reading balances and NFTs, and estimating fees…", Foreground = Secondary });
            Form.Children.Add(row);
        }
        else if (planError is { } error)
        {
            Form.Children.Add(Label(error, "", "SystemFillColorCriticalBrush"));
        }
        else if (plan is { } p)
        {
            foreach (var layer in p.Layers)
            {
                var section = new StackPanel { Spacing = 6 };
                section.Children.Add(new TextBlock { Text = layer.Name, FontWeight = FontWeights.SemiBold });
                section.Children.Add(LabeledContent("Tez", new TextBlock { Text = AssetBalance.Format(layer.Tez, "tz") }));
                section.Children.Add(LabeledContent("Tokens", new TextBlock
                {
                    Text = layer.Tokens.Count == 0 ? "None" : layer.Tokens.Count <= 3 ? string.Join(", ", layer.Tokens.Select(t => t.FormattedAmount)) : $"{layer.Tokens.Count} tokens",
                    TextWrapping = TextWrapping.Wrap, MaxWidth = 340, TextAlignment = TextAlignment.Right,
                }));
                section.Children.Add(LabeledContent("NFTs", new TextBlock { Text = layer.Nfts.Count == 0 ? "None" : $"{layer.Nfts.Count} ({layer.Editions} edition{(layer.Editions == 1 ? "" : "s")})" }));
                if (layer.Domains.Count > 0 || layer.DomainsLeftBehind.Count > 0)
                {
                    var domains = LabeledContent("Domains", new TextBlock
                    {
                        Text = layer.Domains.Count == 0 ? "None" : layer.Domains.Count <= 3 ? string.Join(", ", layer.Domains.Select(d => d.Name)) : $"{layer.Domains.Count} names",
                        TextWrapping = TextWrapping.Wrap, MaxWidth = 340, TextAlignment = TextAlignment.Right,
                    });
                    ToolTipService.SetToolTip(domains, "Each name moves to the new account and is pointed at it.");
                    section.Children.Add(domains);
                }
                section.Children.Add(LabeledContent("Fees and storage", new TextBlock { Text = AssetBalance.Format(layer.Cost, "tz") }));
                if (layer.Batches.Count > 1)
                    section.Children.Add(Note($"{layer.Batches.Count} operations, one after another (at most {TokenTransferRequest.MaxTokens} tokens and NFTs each)."));
                if (layer.DomainsLeftBehind.Count > 0)
                    section.Children.Add(Note($"{layer.DomainsLeftBehind.Count} name{(layer.DomainsLeftBehind.Count == 1 ? "" : "s")} stay{(layer.DomainsLeftBehind.Count == 1 ? "s" : "")}: expired, or owned by someone else and only pointing here."));
                if (layer.TokensLeftBehind.Count > 0)
                    section.Children.Add(Caution($"{layer.TokensLeftBehind.Count} token{(layer.TokensLeftBehind.Count == 1 ? "'s" : "s'")} exact balance is unknown, so {(layer.TokensLeftBehind.Count == 1 ? "it stays" : "they stay")}."));
                if (layer.LeftBehind.Count > 0)
                    section.Children.Add(Caution($"{layer.LeftBehind.Count} NFT{(layer.LeftBehind.Count == 1 ? " is" : "s are")} marked as not transferable and stay{(layer.LeftBehind.Count == 1 ? "s" : "")}."));
                Form.Children.Add(Group(section));
            }
            foreach (var note in p.Notes) Form.Children.Add(Caution(note));
            if (NeedsPassphrase && Source is { } source)
            {
                Form.Children.Add(new TextBlock { Text = $"Password for “{source.Alias}”" });
                Form.Children.Add(BoundPasswordBox(() => passphrase, value => passphrase = value, Validate));
            }
            Form.Children.Add(Note($"“{p.Source.Alias}” is left empty, apart from a little tez the fee estimate may have kept back."));
        }
    }

    private void BuildProgress()
    {
        Form.Children.Add(Pair());
        foreach (var done in completed)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new FontIcon { Glyph = "", FontSize = 14, Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"] });
            row.Children.Add(new TextBlock { Text = $"{plan?.Layers.FirstOrDefault(l => l.LayerNumber == done.Layer)?.Name ?? ""} · block {done.Level.ToString("N0", CultureInfo.CurrentCulture)}", VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = done.Hash, Style = (Style)Application.Current.Resources["MonoText"], IsTextSelectionEnabled = true, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220, VerticalAlignment = VerticalAlignment.Center });
            if (done.ExplorerURL is { } url) row.Children.Add(new HyperlinkButton { Content = "Explorer", NavigateUri = url, Padding = new Thickness(4, 0, 4, 0) });
            Form.Children.Add(row);
        }
        if (step == Step.Working)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new ProgressRing { Width = 14, Height = 14, IsActive = true });
            row.Children.Add(new TextBlock { Text = $"Moving… operation {completed.Count + 1} of {plan?.BatchCount ?? 1}", Foreground = Secondary });
            Form.Children.Add(row);
            if (SignsOnLedger) Form.Children.Add(Label("Confirm the move on your Ledger…", ""));
        }
        else if (errorMessage is null && plan is { } p)
        {
            Form.Children.Add(Success($"Moved to “{p.Destination.Alias}”."));
        }
    }

    // ---- Pieces ----------------------------------------------------------------------------------

    private static string TitleOf(Wallet wallet) => $"{wallet.Alias}  {wallet.Address.Shortened()}";

    /// <summary>Both accounts, side by side.</summary>
    private StackPanel Pair()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        AddAccount(row, Source);
        row.Children.Add(new FontIcon { Glyph = "", FontSize = 14, Foreground = Secondary, VerticalAlignment = VerticalAlignment.Center });
        AddAccount(row, Destination);
        return row;
    }

    private static void AddAccount(StackPanel row, Wallet? wallet)
    {
        if (wallet is null) return;
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(new AccountAvatarView(wallet.Address, 28));
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = wallet.Alias, FontWeight = FontWeights.Medium });
        names.Children.Add(new TextBlock { Text = wallet.Address.Shortened(), Style = (Style)Application.Current.Resources["MonoText"], FontSize = 12, Foreground = Secondary });
        label.Children.Add(names);
        row.Children.Add(label);
    }

    private static Grid Heading(string text, string glyph, string brush)
    {
        var heading = Label(text, glyph, brush);
        foreach (var block in heading.Children.OfType<TextBlock>()) block.FontWeight = FontWeights.SemiBold;
        return heading;
    }

    private CheckBox Toggle(string text, bool value, Action<bool> set)
    {
        var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = value };
        box.Checked += (_, _) => { set(true); Validate(); };
        box.Unchecked += (_, _) => { set(false); Validate(); };
        return box;
    }

    private static Border Group(UIElement content) => new()
    {
        Child = content, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
        Background = (Brush)Application.Current.Resources["ControlAltFillColorTertiaryBrush"],
    };

    // ---- Actions ---------------------------------------------------------------------------------

    private async Task Advance()
    {
        KeepOpen = true;
        switch (step)
        {
            case Step.Choose:
                errorMessage = null;
                step = Step.Warn;
                Render();
                break;
            case Step.Warn:
                step = Step.Review;
                await MakePlan();
                break;
            case Step.Review:
                await Move();
                break;
            case Step.Done:
                KeepOpen = false;
                break;
        }
    }

    private void Back()
    {
        errorMessage = null;
        if (step == Step.Review) { planning?.Cancel(); plan = null; planError = null; step = Step.Warn; }
        else step = Step.Choose;
        Render();
    }

    private async Task MakePlan()
    {
        if (Source is not { } source || Destination is not { } destination) return;
        planning?.Cancel();
        var cancel = planning = new CancellationTokenSource();
        isPlanning = true;
        planError = null;
        Render();
        try
        {
            var made = await model.PlanMoveAssets(source, destination);
            if (!cancel.IsCancellationRequested) plan = made;
        }
        catch (Exception e)
        {
            if (!cancel.IsCancellationRequested) planError = e.Message;
        }
        if (cancel.IsCancellationRequested) return;
        isPlanning = false;
        Render();
    }

    private async Task Move()
    {
        if (plan is not { } p) return;
        errorMessage = null;
        completed.Clear();
        step = Step.Working;
        Render();
        try
        {
            await model.MoveAssets(p, NeedsPassphrase ? passphrase : null, done => { completed.Add(done); Render(); });
            step = Step.Done;
            Render();
        }
        catch (Exception e)
        {
            errorMessage = e.Message;
            if (completed.Count == 0)
            {
                // Nothing went out (a wrong password, a Ledger that was not ready…): plan again.
                plan = null;
                step = Step.Review;
                if (e is ChainError.WrongPassphrase) Render(); else await MakePlan();
            }
            else
            {
                errorMessage += " The operations listed above went through; the rest did not. Start Move assets again for what is left.";
                step = Step.Done;
                Render();
            }
        }
    }
}
