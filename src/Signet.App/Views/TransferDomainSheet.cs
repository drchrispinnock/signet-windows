using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Signet.Models;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// Hands a Tezos Domains name to another account (Domains tab, right-click). A second-level
/// name moves as its FA2 token, which changes the owner but not where the name points, so
/// "Point it at the new account" (on by default) first sets the record's address to the
/// recipient with <c>update_record</c>; both go in one operation group. A subdomain has no token and
/// changes owner through <c>update_record</c> alone. The record's data is kept. Goes through the
/// same approved-limits path as tokens (<c>TezosDomain.TransferParts</c>, S14, S31).
/// </summary>
public sealed partial class TransferDomainSheet : Sheet
{
    private enum Step { Compose, Working, Done }

    private readonly WalletViewModel model;
    private readonly TezosDomain domain;
    private readonly SendViewModel recipient;
    private bool pointAtRecipient = true;
    private WalletViewModel.TokenTransferApproval? estimate;
    private string? estimateError;
    private string passphrase = "";
    private Step step = Step.Compose;
    private WalletViewModel.TokenTransferApproval? submitted;
    private (string Hash, int Level)? done;
    private CancellationTokenSource? estimating;

    private readonly StackPanel compose = new() { Spacing = 10 };
    private readonly TextBox recipientText = new()
    {
        FontFamily = new FontFamily("Cascadia Mono, Consolas"), IsSpellCheckEnabled = false,
        PlaceholderText = "Address, name.tez, or an account from your list",
    };
    private readonly StackPanel recipientStatus = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel suggestionList = new();
    private readonly TextBlock pointNote = new() { Style = (Style)Application.Current.Resources["NoteText"] };
    private readonly TextBlock reverseNote = new() { Style = (Style)Application.Current.Resources["NoteText"], Text = "It is this account's primary name; that stops when it points elsewhere." };
    private readonly StackPanel costs = new() { Spacing = 8 };
    private readonly StackPanel result = new() { Spacing = 10 };

    public TransferDomainSheet(WalletViewModel model, TezosDomain domain) : base($"Transfer {domain.Name}", 520)
    {
        this.model = model;
        this.domain = domain;
        var sender = model.SelectedWallet ?? new Wallet("", new Address(""));
        recipient = new SendViewModel(sender, model.Wallets, model.ChainService, null, (_, _) => null, implicitAccountsOnly: false);

        if (Wallet is { } wallet) Form.Children.Add(Note($"From {wallet.Alias}  {wallet.Address.Shortened()}"));
        BuildCompose();
        Form.Children.Add(compose);
        Form.Children.Add(result);

        Primary("Transfer", Send);
        CloseButtonText = "Cancel";
        recipient.PropertyChanged += RecipientChanged;
        Closing += (_, args) => { if (step == Step.Working) args.Cancel = true; };
        Closed += (_, _) => { recipient.PropertyChanged -= RecipientChanged; estimating?.Cancel(); };
        Opened += (_, _) => recipientText.Focus(FocusState.Programmatic);
        model.PropertyChanged += ContextChanged;
        Closed += (_, _) => model.PropertyChanged -= ContextChanged;
        Render();
    }

    private Wallet? Wallet => submitted?.Context.Wallet ?? model.SelectedWallet;
    private bool NeedsPassphrase => Wallet?.KeyKind == KeyKind.Encrypted;
    private bool SignsOnLedger => Wallet?.KeyKind == KeyKind.Ledger;
    private bool IsSubdomain => domain.TokenId is null;

    private TokenTransferRequest? Request
    {
        get
        {
            if (submitted is not null) return submitted.Request;
            if (model.SelectedWallet?.Address is not { } owner || recipient.Recipient?.Address is not { } to ||
                domain.TransferParts(owner, to, pointAtRecipient) is not { } parts) return null;
            var request = new TokenTransferRequest(to, parts.Transfers) { Records = parts.Records };
            return request.IsValid ? request : null;
        }
    }

    private bool CanConfirm =>
        Request is { } request && estimate is { } approved && approved.Request == request && approved.Context == model.BridgeContext &&
        step == Step.Compose && model.CanTransferDomain(domain) && !(NeedsPassphrase && passphrase.Length == 0);

    // ---- Pieces ----------------------------------------------------------------------------------

    private void BuildCompose()
    {
        compose.Children.Add(new TextBlock { Text = "To" });
        recipientText.TextChanged += (_, _) => recipient.RecipientText = recipientText.Text;
        compose.Children.Add(recipientText);
        compose.Children.Add(recipientStatus);
        compose.Children.Add(suggestionList);
        var point = new ToggleSwitch { Header = "Point it at the new account", IsOn = pointAtRecipient };
        point.Toggled += (_, _) => { pointAtRecipient = point.IsOn; Reestimate(); };
        compose.Children.Add(point);
        compose.Children.Add(pointNote);
        if (IsSubdomain)
            compose.Children.Add(Note("A subdomain has no token of its own: its record is given to the new owner directly. Its parent's owner can still change it."));
        compose.Children.Add(reverseNote);
        compose.Children.Add(costs);
        if (NeedsPassphrase && Wallet is { } wallet)
        {
            compose.Children.Add(new TextBlock { Text = $"Password for “{wallet.Alias}”" });
            compose.Children.Add(BoundPasswordBox(() => passphrase, value => passphrase = value, Validate));
        }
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
            if (e.Burn > 0) costs.Children.Add(LabeledContent("Storage", new TextBlock { Text = AssetBalance.Format(e.Burn, "tz") }));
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
        result.Children.Add(Success($"Transferred {domain.Name} to {submitted?.Request.To.Shortened() ?? "the new owner"}"));
        result.Children.Add(Note($"Included in block {outcome.Level.ToString("N0", CultureInfo.CurrentCulture)}. Tezos Domains shows the change within a minute or so."));
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new TextBlock { Text = outcome.Hash, Style = (Style)Application.Current.Resources["MonoText"], IsTextSelectionEnabled = true, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center });
        if (model.Network.ExplorerURLForOperation(outcome.Hash) is { } url) line.Children.Add(new HyperlinkButton { Content = "View in explorer", NavigateUri = url });
        result.Children.Add(line);
    }

    private void Render()
    {
        compose.Visibility = step == Step.Compose ? Visibility.Visible : Visibility.Collapsed;
        var where = domain.Address is { } target ? target == model.SelectedWallet?.Address ? "at this account" : "where it does now" : "nowhere";
        pointNote.Text = pointAtRecipient
            ? $"{domain.Name} will resolve to the new account, so tez sent to the name go there."
            : $"{domain.Name} keeps pointing {where} until its new owner changes it.";
        reverseNote.Visibility = domain.IsReverseRecord && pointAtRecipient ? Visibility.Visible : Visibility.Collapsed;
        RenderRecipient();
        RenderCosts();
        RenderResult();
        ShowProgress(step == Step.Working ? SignsOnLedger ? "Confirm the transfer on your Ledger…" : $"Transferring {domain.Name}…" : null);
        PrimaryButtonText = step == Step.Done ? "Done" : "Transfer";
        CloseButtonText = step == Step.Compose ? "Cancel" : "";
        Validate();
    }

    protected override void Validate() => IsPrimaryButtonEnabled = step == Step.Done || CanConfirm;

    // ---- Actions ---------------------------------------------------------------------------------

    private async void Reestimate()
    {
        estimating?.Cancel();
        estimate = null;
        estimateError = null;
        Render();
        if (step != Step.Compose || Request is not { } request || !model.CanTransferDomain(domain)) return;
        var cancel = estimating = new CancellationTokenSource();
        try { await Task.Delay(300, cancel.Token); }
        catch (OperationCanceledException) { return; }
        try
        {
            var approved = await model.EstimateTokenTransfer(request, 1);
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
            done = await model.TransferTokens(request, 1, approved, NeedsPassphrase ? passphrase : null);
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
