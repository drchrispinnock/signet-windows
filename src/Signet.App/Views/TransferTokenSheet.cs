using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Signet.Models;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// Transfers a fungible token from the Assets tab: an amount in the token's own units (or Max,
/// the exact balance), the recipient (an address, a <c>.tez</c> name or one of our accounts, as in
/// Send), the fee and storage burn from the estimate, then the result. FA2 and FA1.2 tokens go
/// through the same approved-limits path as NFTs (<c>TokenTransferRequest</c>, S14), bound to the
/// account, network and directory the estimate was made in (S31).
/// </summary>
public sealed partial class TransferTokenSheet : Sheet
{
    private enum Step { Compose, Working, Done }

    private readonly WalletViewModel model;
    private readonly AssetBalance token;
    /// <summary>Resolves the recipient as the Send sheet does (names, suggestions, Etherlink's tz1–tz3 rule).</summary>
    private readonly SendViewModel recipient;
    private WalletViewModel.TokenTransferApproval? estimate;
    private string? estimateError;
    private string passphrase = "";
    private Step step = Step.Compose;
    private WalletViewModel.TokenTransferApproval? submitted;
    private (string Hash, int Level)? done;
    private CancellationTokenSource? estimating;

    private readonly StackPanel compose = new() { Spacing = 10 };
    private readonly TextBox amountText = new() { PlaceholderText = "0", MinWidth = 160, TextAlignment = TextAlignment.Right };
    private readonly TextBlock amountProblem = new() { Style = (Style)Application.Current.Resources["CautionText"] };
    private readonly TextBox recipientText = new() { FontFamily = new FontFamily("Cascadia Mono, Consolas"), IsSpellCheckEnabled = false };
    private readonly StackPanel recipientStatus = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel suggestionList = new();
    private readonly StackPanel costs = new() { Spacing = 8 };
    private readonly StackPanel result = new() { Spacing = 10 };

    public TransferTokenSheet(WalletViewModel model, AssetBalance token) : base("", 520)
    {
        this.model = model;
        this.token = token;
        var sender = model.SelectedWallet ?? new Wallet("", new Address(""));
        var chain = token.Layer == 2 ? model.Layer2Chain ?? model.ChainService : model.ChainService;
        recipient = new SendViewModel(sender, model.Wallets, chain, null, (_, _) => null, implicitAccountsOnly: token.Layer == 2);
        Title = $"Transfer {Symbol}{(token.IsLayer2 ? $" on {Brand.L2}" : "")}";

        if (Wallet is { } wallet) Form.Children.Add(Note($"From {wallet.Alias}  {wallet.Address.Shortened()}"));
        Form.Children.Add(Note($"Balance {token.FormattedAmount}"));
        BuildCompose();
        Form.Children.Add(compose);
        Form.Children.Add(result);

        Primary("Transfer", Send);
        CloseButtonText = "Cancel";
        recipient.PropertyChanged += RecipientChanged;
        // A transfer being signed and sent must not be abandoned with Esc.
        Closing += (_, args) => { if (step == Step.Working) args.Cancel = true; };
        Closed += (_, _) => { recipient.PropertyChanged -= RecipientChanged; estimating?.Cancel(); };
        Opened += (_, _) => amountText.Focus(FocusState.Programmatic);
        model.PropertyChanged += ContextChanged;
        Closed += (_, _) => model.PropertyChanged -= ContextChanged;
        Render();
    }

    private Wallet? Wallet => submitted?.Context.Wallet ?? model.SelectedWallet;
    private Network TokenNetwork => model.TokenNetwork(token.Layer);
    private bool NeedsPassphrase => Wallet?.KeyKind == KeyKind.Encrypted;
    private bool SignsOnLedger => Wallet?.KeyKind == KeyKind.Ledger;
    private string Symbol => token.Symbol.Length == 0 ? token.Name : token.Symbol;

    /// <summary>The amount typed, in the token's smallest unit, when it is sound and within the balance.</summary>
    private string? RawAmount =>
        TokenTransfer.RawAmountFrom(amountText.Text, token.Decimals) is { } raw && token.RawAmount is { } balance && TokenTransfer.NatIsAtMost(raw, balance) ? raw : null;

    private bool ExceedsBalance =>
        TokenTransfer.RawAmountFrom(amountText.Text, token.Decimals) is { } raw && token.RawAmount is { } balance && !TokenTransfer.NatIsAtMost(raw, balance);

    /// <summary>The request as composed, once it is complete and sound.</summary>
    private TokenTransferRequest? Request
    {
        get
        {
            if (submitted is not null) return submitted.Request;
            if (recipient.Recipient?.Address is not { } to || RawAmount is not { } raw || TokenTransfer.FromToken(token, raw) is not { } transfer) return null;
            var request = new TokenTransferRequest(to, [transfer]);
            return request.IsValid ? request : null;
        }
    }

    private bool CanConfirm =>
        Request is { } request && estimate is { } approved && approved.Request == request && approved.Context == model.BridgeContext &&
        step == Step.Compose && model.CanTransferToken(token) && !(NeedsPassphrase && passphrase.Length == 0);

    // ---- Pieces ----------------------------------------------------------------------------------

    private void BuildCompose()
    {
        var amountRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        amountRow.Children.Add(amountText);
        amountRow.Children.Add(new TextBlock { Text = Symbol, Foreground = Secondary, VerticalAlignment = VerticalAlignment.Center });
        var max = new Button { Content = "Max", Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
        max.Click += (_, _) => amountText.Text = AssetBalance.PlainAmount(token.RawAmount ?? "0", token.Decimals);
        amountRow.Children.Add(max);
        amountText.TextChanged += (_, _) => Reestimate();
        compose.Children.Add(LabeledContent("Amount", amountRow));
        compose.Children.Add(amountProblem);

        compose.Children.Add(new TextBlock { Text = "To" });
        recipientText.PlaceholderText = recipient.ImplicitAccountsOnly
            ? "tz1, tz2 or tz3 address, name.tez, or an account from your list"
            : "Address, name.tez, or an account from your list";
        recipientText.TextChanged += (_, _) => recipient.RecipientText = recipientText.Text;
        compose.Children.Add(recipientText);
        compose.Children.Add(recipientStatus);
        compose.Children.Add(suggestionList);
        compose.Children.Add(costs);
        if (NeedsPassphrase && Wallet is { } wallet)
        {
            compose.Children.Add(new TextBlock { Text = $"Password for “{wallet.Alias}”" });
            compose.Children.Add(BoundPasswordBox(() => passphrase, value => passphrase = value, Validate));
        }
        if (!model.CanTransferToken(token))
            compose.Children.Add(Caution(token.Layer == 2
                ? $"Transfers on {Brand.L2} need Layer 2 on and a tz1, tz2 or tz3 account Signet can sign for."
                : "Signet cannot sign for this account."));
    }

    private void RecipientChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SendViewModel.Recipient)) Reestimate();
        Render();
    }

    private void ContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A change of account, network, node or wallet directory drops the old estimate and asks again (S31).
        if (e.PropertyName is nameof(WalletViewModel.SelectedWalletID) or nameof(WalletViewModel.Network) or nameof(WalletViewModel.WalletDirectory))
            Reestimate();
    }

    private void RenderRecipient()
    {
        recipientStatus.Children.Clear();
        if (recipient.Recipient is { } resolved)
        {
            recipientStatus.Children.Add(new AccountAvatarView(resolved.Address, 20));
            recipientStatus.Children.Add(new TextBlock { Text = resolved.DisplayName, VerticalAlignment = VerticalAlignment.Center });
        }
        else if (recipient.IsResolving)
        {
            recipientStatus.Children.Add(new ProgressRing { Width = 14, Height = 14, IsActive = true });
            recipientStatus.Children.Add(new TextBlock { Text = "Looking up name…", Foreground = Secondary });
        }
        else if (recipient.ErrorMessage is { } error)
        {
            recipientStatus.Children.Add(new TextBlock { Text = error, Style = (Style)Application.Current.Resources["ErrorText"] });
        }
        else if (recipient.RecipientText.Length > 0 && recipient.Suggestions.Count == 0)
        {
            recipientStatus.Children.Add(Label("Not a valid address or .tez name", ""));
        }
        if (recipientText.Text != recipient.RecipientText) recipientText.Text = recipient.RecipientText;

        suggestionList.Children.Clear();
        if (recipient.Recipient is not null) return;
        foreach (var candidate in recipient.Suggestions.Take(6))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(0, 4, 0, 4) };
            row.Children.Add(new AccountAvatarView(candidate.Address, 20));
            row.Children.Add(new TextBlock { Text = candidate.Alias, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = candidate.Address.Shortened(), Style = (Style)Application.Current.Resources["MonoText"], Foreground = Secondary, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(4, 0, 4, 0),
            };
            button.Click += (_, _) => recipient.Choose(candidate);
            suggestionList.Children.Add(button);
        }
    }

    private void RenderCosts()
    {
        costs.Children.Clear();
        if (estimate?.Estimate is { } e)
        {
            costs.Children.Add(LabeledContent("Fee", new TextBlock { Text = AssetBalance.Format(e.Fee, "tz") }));
            if (e.Burn > 0)
            {
                var storage = LabeledContent("Storage", new TextBlock { Text = AssetBalance.Format(e.Burn, "tz") });
                ToolTipService.SetToolTip(storage, "The token's ledger grows for a recipient that has not held it before; the chain charges for the space.");
                costs.Children.Add(storage);
            }
        }
        else if (Request is not null)
        {
            UIElement value = estimateError is { } error
                ? new TextBlock { Text = error, Style = (Style)Application.Current.Resources["CautionText"], TextWrapping = TextWrapping.Wrap, MaxWidth = 340, TextAlignment = TextAlignment.Right }
                : new ProgressRing { Width = 14, Height = 14, IsActive = true };
            costs.Children.Add(LabeledContent("Fee", value));
        }
    }

    private void RenderResult()
    {
        result.Children.Clear();
        if (done is not { } outcome) return;
        result.Children.Add(Success($"Transferred {amountText.Text} {Symbol} to {submitted?.Request.To.Shortened() ?? "the recipient"}"));
        result.Children.Add(Note($"Included in block {outcome.Level.ToString("N0", CultureInfo.CurrentCulture)}. The Assets tab updates on the next refresh."));
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new TextBlock { Text = outcome.Hash, Style = (Style)Application.Current.Resources["MonoText"], IsTextSelectionEnabled = true, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center });
        if (TokenNetwork.ExplorerURLForOperation(outcome.Hash) is { } url) line.Children.Add(new HyperlinkButton { Content = "View in explorer", NavigateUri = url });
        result.Children.Add(line);
    }

    private void Render()
    {
        compose.Visibility = step == Step.Compose ? Visibility.Visible : Visibility.Collapsed;
        amountProblem.Text = ExceedsBalance ? "More than the balance."
            : amountText.Text.Length > 0 && TokenTransfer.RawAmountFrom(amountText.Text, token.Decimals) is null
                ? token.Decimals == 0 ? "A whole number." : $"A number with at most {token.Decimals} decimal places."
                : "";
        amountProblem.Visibility = amountProblem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderRecipient();
        RenderCosts();
        RenderResult();
        ShowProgress(step == Step.Working ? SignsOnLedger ? "Confirm the transfer on your Ledger…" : $"Transferring {amountText.Text} {Symbol}…" : null);
        PrimaryButtonText = step == Step.Done ? "Done" : "Transfer";
        CloseButtonText = step == Step.Compose ? "Cancel" : "";
        Validate();
    }

    protected override void Validate() => IsPrimaryButtonEnabled = step == Step.Done || CanConfirm;

    // ---- Actions ---------------------------------------------------------------------------------

    /// <summary>
    /// Everything the estimate depends on: the request itself, and a change of account, network,
    /// node or wallet directory drops the old estimate and asks again (S31).
    /// </summary>
    private async void Reestimate()
    {
        estimating?.Cancel();
        estimate = null;
        estimateError = null;
        Render();
        if (step != Step.Compose || Request is not { } request || !model.CanTransferToken(token)) return;
        var cancel = estimating = new CancellationTokenSource();
        try { await Task.Delay(300, cancel.Token); }
        catch (OperationCanceledException) { return; }
        try
        {
            var approved = await model.EstimateTokenTransfer(request, token.Layer);
            if (cancel.IsCancellationRequested) return;
            estimate = approved;
        }
        catch (Exception e)
        {
            if (cancel.IsCancellationRequested) return;
            estimateError = e.Message;
        }
        Render();
    }

    private async Task Send()
    {
        if (step == Step.Done) return;   // "Done"
        if (Request is not { } request || estimate is not { } approved) { KeepOpen = true; return; }
        submitted = approved;
        step = Step.Working;
        Render();
        try
        {
            done = await model.TransferTokens(request, token.Layer, approved, NeedsPassphrase ? passphrase : null);
            step = Step.Done;
        }
        catch (Exception)
        {
            submitted = null;
            step = Step.Compose;
            throw;
        }
        finally
        {
            Render();
        }
        KeepOpen = true;
    }
}
