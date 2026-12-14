using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// A dApp asks to connect: which account it gets, on which Etherlink chain.
///
/// Windows: as with <c>DAppRequestSheet</c>, the sheet closes when the proposal leaves the queue;
/// Reject (the close button) and Esc reject it.
/// </summary>
public sealed partial class WalletConnectProposalSheet : Sheet
{
    private readonly WalletViewModel model;
    private readonly WalletConnectManager manager;
    private readonly WalletConnect.Proposal proposal;
    private readonly IReadOnlyList<WalletConnectChain> chains;
    private readonly IReadOnlyList<Wallet> accounts;
    private readonly ComboBox accountPicker = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox chainPicker = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock seenAs = new() { Style = (Style)Application.Current.Resources["MonoText"], IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel aliasNote = new() { Spacing = 8 };
    private AliasState aliasState = new AliasState.Checking();
    private TransferEstimate? linkEstimate;
    private string passphrase = "";
    private bool isWorking;
    private bool isGone;
    private int checkGeneration;
    private Button? linkButton;
    private decimal? linkFee;

    /// <summary>Whether the account's EVM alias exists on the chosen Etherlink yet.</summary>
    private abstract record AliasState
    {
        public sealed record Checking : AliasState;
        public sealed record Linked : AliasState;
        public sealed record Unlinked(decimal? Fee, bool Unfunded, string? Problem) : AliasState;
        public sealed record Linking : AliasState;
        public sealed record AwaitingUpgrade : AliasState;
        public sealed record Unknown(string Message) : AliasState;
    }

    private Wallet? Account => accountPicker.SelectedIndex >= 0 && accountPicker.SelectedIndex < accounts.Count ? accounts[accountPicker.SelectedIndex] : null;
    private WalletConnectChain? Chain => chainPicker.SelectedIndex >= 0 && chainPicker.SelectedIndex < chains.Count ? chains[chainPicker.SelectedIndex] : chains.FirstOrDefault();

    public WalletConnectProposalSheet(WalletViewModel model, WalletConnect.Proposal proposal) : base($"Connect to {proposal.Metadata.Name}", 520)
    {
        this.model = model;
        manager = model.WalletConnect;
        this.proposal = proposal;
        chains = model.WalletConnectChains.Where(c => proposal.RequestedChains.Contains(c.ChainID)).ToList();
        accounts = model.WalletConnectAccounts;

        Form.Children.Add(WalletConnectHeader.Make(proposal.Metadata));
        if (chains.Count == 0)
        {
            Form.Children.Add(Note(NoChainText()));
        }
        else if (accounts.Count == 0)
        {
            Form.Children.Add(Note("Signet has no tz1, tz2 or tz3 account it can sign for. Create or import one first."));
        }
        else
        {
            foreach (var wallet in accounts) accountPicker.Items.Add(wallet.Alias);
            accountPicker.SelectedIndex = Math.Max(0, accounts.ToList().FindIndex(w => w.Id == model.SelectedWallet?.Id));
            foreach (var chain in chains) chainPicker.Items.Add(chain.Name);
            var preferred = chains.ToList().FindIndex(c => c.Network.L2BaseName == model.Network.Name || c.Network.Name.StartsWith(model.Network.Name, StringComparison.Ordinal));
            chainPicker.SelectedIndex = Math.Max(0, preferred);

            Form.Children.Add(LabeledContent("Account", accountPicker));
            if (chains.Count > 1) Form.Children.Add(LabeledContent("Network", chainPicker));
            else Form.Children.Add(LabeledContent("Network", new TextBlock { Text = chains[0].Name }));
            Form.Children.Add(LabeledContent("Seen as", seenAs));
            Form.Children.Add(aliasNote);
            Form.Children.Add(Note($"The dApp will see this account's {Brand.L2} EVM address. It can ask you to send transactions and sign messages; each one waits for your approval here. Transactions are paid in tez from the account on {Brand.L2}."));
            accountPicker.SelectionChanged += (_, _) => _ = CheckAlias();
            chainPicker.SelectionChanged += (_, _) => _ = CheckAlias();
            Primary("Connect", Connect);
        }
        CloseButtonText = "Reject";

        manager.PropertyChanged += Changed;
        Closing += async (_, args) =>
        {
            if (isWorking) { args.Cancel = true; return; }
            if (args.Result == ContentDialogResult.Primary || isGone || !manager.Proposals.Contains(proposal)) return;
            var deferral = args.GetDeferral();
            try { await manager.Reject(proposal, chains.Count == 0 ? WalletConnect.ErrorReply.UnsupportedChains : WalletConnect.ErrorReply.UserRejected); }
            finally { deferral.Complete(); }
        };
        Closed += (_, _) => manager.PropertyChanged -= Changed;
        Opened += (_, _) => _ = CheckAlias();
        Validate();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WalletConnectManager.Current) && !manager.Proposals.Contains(proposal) && !isWorking)
        {
            isGone = true;
            Hide();
        }
    }

    protected override void Validate() =>
        IsPrimaryButtonEnabled = !isWorking && Account is not null && aliasState is not (AliasState.AwaitingUpgrade or AliasState.Linking);

    private string NoChainText()
    {
        if (model.WalletConnectChains.Count == 0) return "Layer 2 is off for every network. Turn it on in Networks, then connect again.";
        var offered = string.Join(" or ", model.WalletConnectChains.Select(c => c.Name));
        return $"{proposal.Metadata.Name} does not offer {offered}. Choose {Brand.L2} in the dApp's network list and connect again.";
    }

    /// <summary>
    /// An alias that does not exist on chain yet can sign in (the dApp checks an ERC-6492
    /// signature), but tez sent to it before it exists are stuck: say so, and offer the link.
    /// </summary>
    private void RenderAlias()
    {
        if (Account is { } account)
        {
            try { seenAs.Text = new EVMAddress(EtherlinkAlias.AddressFor(account.Address)).Checksummed; }
            catch (EVMAddress.Problem) { seenAs.Text = ""; }
        }
        aliasNote.Children.Clear();
        linkButton = null;
        var name = Chain?.Name ?? Brand.L2;
        switch (aliasState)
        {
            case AliasState.Checking:
                aliasNote.Children.Add(Working($"Checking this address on {name}…"));
                break;
            case AliasState.Linked:
                aliasNote.Children.Add(Label($"This address exists on {name}: tez sent to it reach the account.", "", "SystemFillColorSuccessBrush"));
                break;
            case AliasState.Unlinked unlinked:
                aliasNote.Children.Add(Label($"This address does not exist on {name} yet. The dApp can sign you in with it, but do not receive anything at it until it is linked: tez sent there before then would be stuck.", "", "SystemFillColorCautionBrush"));
                if (unlinked.Unfunded)
                {
                    aliasNote.Children.Add(Note($"Linking costs a small fee in tez on {name}, and this account has none there. Use Bridge… to move a little across, then link it here or in Receive."));
                }
                else if (Account is { } signer && signer.KeyKind.CanSign())
                {
                    if (model.NeedsPassphraseFor(signer))
                        aliasNote.Children.Add(PasswordField(model, signer, () => passphrase, value => passphrase = value, UpdateLinkButton));
                    linkFee = unlinked.Fee;
                    linkButton = new Button { Content = unlinked.Fee is { } amount ? $"Link to {name} (fee {AssetBalance.Format(amount, "tz")})" : $"Link to {name}" };
                    linkButton.Click += (_, _) => Link();
                    aliasNote.Children.Add(linkButton);
                    UpdateLinkButton();
                }
                if (unlinked.Problem is { } problem) aliasNote.Children.Add(new TextBlock { Text = problem, Style = (Style)Application.Current.Resources["ErrorText"] });
                break;
            case AliasState.Linking:
                aliasNote.Children.Add(Working($"Linking to {name}…"));
                if (Account?.KeyKind == KeyKind.Ledger) aliasNote.Children.Add(Note("Confirm the link on your Ledger…"));
                break;
            case AliasState.AwaitingUpgrade:
                aliasNote.Children.Add(Label($"{name} has not upgraded to Etherlink 8.0 yet, and the upgrade changes this account's EVM address. Connect once it has.", "", "SystemFillColorCriticalBrush"));
                break;
            case AliasState.Unknown unknown:
                aliasNote.Children.Add(Note($"Could not check this address on {name}: {unknown.Message}"));
                break;
        }
        Validate();
    }

    private void UpdateLinkButton()
    {
        if (linkButton is null || Account is not { } signer) return;
        linkButton.IsEnabled = linkFee is not null && !(model.NeedsPassphraseFor(signer) && passphrase.Length == 0) && !isWorking;
    }

    private static StackPanel Working(string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new ProgressRing { Width = 12, Height = 12, IsActive = true });
        row.Children.Add(new TextBlock { Text = text, Style = (Style)Application.Current.Resources["SecondaryText"] });
        return row;
    }

    private void SetAlias(AliasState state)
    {
        aliasState = state;
        RenderAlias();
    }

    private async Task CheckAlias()
    {
        if (Account is not { } account || Chain is not { } chain) return;
        var generation = ++checkGeneration;
        SetAlias(new AliasState.Checking());
        linkEstimate = null;
        AliasState next;
        try
        {
            switch (await model.WalletConnectAliasStatusFor(account, chain))
            {
                case EtherlinkAliasStatus.Linked:
                    next = new AliasState.Linked();
                    break;
                case EtherlinkAliasStatus.AwaitingUpgrade:
                    next = new AliasState.AwaitingUpgrade();
                    break;
                default:
                    try
                    {
                        var estimate = await model.EstimateWalletConnectLinkFor(account, chain);
                        if (generation == checkGeneration) linkEstimate = estimate;
                        next = new AliasState.Unlinked(estimate.Fee, false, null);
                    }
                    catch (ChainError.CannotPayFee) { next = new AliasState.Unlinked(null, true, null); }
                    catch (Exception e) { next = new AliasState.Unlinked(null, false, $"The link cannot be estimated: {e.Message}"); }
                    break;
            }
        }
        catch (Exception e) { next = new AliasState.Unknown(e.Message); }
        // The account or chain may have changed while the node was asked.
        if (generation == checkGeneration) SetAlias(next);
    }

    private async void Link()
    {
        if (Account is not { } account || Chain is not { } chain || linkEstimate is not { } estimate) return;
        var fee = estimate.Fee;
        isWorking = true;
        SetAlias(new AliasState.Linking());
        try
        {
            await model.LinkForWalletConnect(account, chain, estimate, model.NeedsPassphraseFor(account) ? passphrase : null);
            passphrase = "";
            isWorking = false;
            await CheckAlias();
        }
        catch (ChainError.CannotPayFee) { SetAlias(new AliasState.Unlinked(null, true, null)); }
        catch (Exception e) { SetAlias(new AliasState.Unlinked(fee, false, e.Message)); }
        finally
        {
            isWorking = false;
            Validate();
        }
    }

    private async Task Connect()
    {
        if (Account is not { } account || Chain is not { } chain) return;
        isWorking = true;
        try { await manager.Approve(proposal, account.Address, chain.ChainID); }
        finally { isWorking = false; }
    }
}

/// <summary>
/// A dApp's transaction or signing request, for approval. Windows: Reject (the close button)
/// and Esc reject it; the sheet closes when the request leaves the queue.
/// </summary>
public sealed partial class WalletConnectRequestSheet : Sheet
{
    private readonly WalletViewModel model;
    private readonly WalletConnectManager manager;
    private readonly WalletConnect.Request request;
    private readonly Wallet? wallet;
    private readonly WalletConnectChain? chain;
    private readonly StackPanel details = new() { Spacing = 8 };
    private TransferEstimate? estimate;
    private string? estimateError;
    private string passphrase = "";
    private bool isWorking;
    private bool isGone;

    public WalletConnectRequestSheet(WalletViewModel model, WalletConnect.Request request) : base(TitleFor(request), 540)
    {
        this.model = model;
        manager = model.WalletConnect;
        this.request = request;
        wallet = model.Wallets.FirstOrDefault(w => w.Address.Value == request.Account);
        chain = model.WalletConnectChains.FirstOrDefault(c => c.ChainID == request.Chain);

        Form.Children.Add(WalletConnectHeader.Make(request.Peer));
        var account = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        account.Children.Add(new TextBlock { Text = wallet?.Alias ?? request.Account });
        account.Children.Add(new TextBlock { Text = ShortEVM(request.Alias), Style = (Style)Application.Current.Resources["MonoText"], Foreground = Secondary });
        Form.Children.Add(LabeledContent("Account", account));
        Form.Children.Add(LabeledContent("Network", new TextBlock { Text = chain?.Name ?? $"EVM chain {request.Chain} (Layer 2 off)" }));
        Form.Children.Add(details);
        if (wallet is not null && model.NeedsPassphraseFor(wallet))
            Form.Children.Add(PasswordField(model, wallet, () => passphrase, value => passphrase = value, Validate));

        Primary(request.Kind == WalletConnect.RequestKind.SendTransaction ? "Approve and Send" : "Sign", Approve);
        CloseButtonText = "Reject";
        manager.PropertyChanged += Changed;
        Closing += async (_, args) =>
        {
            if (isWorking) { args.Cancel = true; return; }
            if (args.Result == ContentDialogResult.Primary || isGone || !manager.Requests.Contains(request)) return;
            var deferral = args.GetDeferral();
            try { await model.RejectWalletConnect(request); }
            finally { deferral.Complete(); }
        };
        Closed += (_, _) => manager.PropertyChanged -= Changed;
        Opened += async (_, _) => await Estimate();
        RenderDetails();
        Validate();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WalletConnectManager.Current) && !manager.Requests.Contains(request) && !isWorking)
        {
            isGone = true;
            Hide();
        }
    }

    private static string TitleFor(WalletConnect.Request request) => request.Kind switch
    {
        WalletConnect.RequestKind.SendTransaction => string.IsNullOrEmpty(request.Data) ? "Send tez" : "Contract call",
        WalletConnect.RequestKind.PersonalSign => "Sign a message",
        _ => "Sign typed data",
    };

    private static string ShortEVM(string address)
    {
        try { return new EVMAddress(address).Shortened; }
        catch (EVMAddress.Problem) { return address; }
    }

    private static string ChecksummedEVM(string address)
    {
        try { return new EVMAddress(address).Checksummed; }
        catch (EVMAddress.Problem) { return address; }
    }

    protected override void Validate()
    {
        var can = !isWorking && wallet is not null && chain is not null && !(wallet is not null && model.NeedsPassphraseFor(wallet) && passphrase.Length == 0);
        if (can)
        {
            can = request.Kind == WalletConnect.RequestKind.SendTransaction ? estimate is not null : DigestProblem() is null;
        }
        IsPrimaryButtonEnabled = can;
    }

    private async Task Estimate()
    {
        if (request.Kind != WalletConnect.RequestKind.SendTransaction) return;
        estimate = null;
        estimateError = null;
        RenderDetails();
        try { estimate = await model.EstimateWalletConnect(request); }
        catch (Exception e) { estimateError = e.Message; }
        RenderDetails();
        Validate();
    }

    private string? DigestProblem()
    {
        try { _ = model.WalletConnectDigest(request); return null; }
        catch (Exception e) { return e.Message; }
    }

    private static TextBlock Mono(string text, double size = 14) => new()
    {
        Text = text, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = size, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
    };

    private void RenderDetails()
    {
        details.Children.Clear();
        switch (request.Kind)
        {
            case WalletConnect.RequestKind.SendTransaction:
                if (request.Call is { } call) TransactionDetails(call);
                else details.Children.Add(new TextBlock { Text = "Signet cannot read this transaction.", Style = (Style)Application.Current.Resources["ErrorText"] });
                break;
            case WalletConnect.RequestKind.PersonalSign:
                details.Children.Add(Mono(Readable(request.MessageBytes ?? [])));
                details.Children.Add(Note("A sign-in or message signature. It moves no tez, but a dApp may treat it as your agreement."));
                break;
            default:
                if (request.DomainName is { } domain) details.Children.Add(LabeledContent("For", new TextBlock { Text = domain }));
                if (request.VerifyingContract is { } contract) details.Children.Add(LabeledContent("Contract", Mono(contract)));
                if (request.PrimaryType is { } type) details.Children.Add(LabeledContent("Type", new TextBlock { Text = type }));
                details.Children.Add(Mono(Pretty(request.TypedData ?? ""), 12));
                details.Children.Add(Caution("Typed data can authorise spending (a permit or an order). Read it before signing."));
                if (DigestProblem() is { } reason) details.Children.Add(new TextBlock { Text = reason, Style = (Style)Application.Current.Resources["ErrorText"] });
                break;
        }
    }

    private void TransactionDetails(EVMCall call)
    {
        details.Children.Add(LabeledContent("To", Mono(ChecksummedEVM(call.To))));
        details.Children.Add(LabeledContent("Amount", new TextBlock { Text = AssetBalance.Format(call.Tez, "tz") }));
        if (call.Selector is { } selector)
        {
            details.Children.Add(LabeledContent("Function", Mono(selector)));
            details.Children.Add(new Expander
            {
                Header = $"Call data ({call.Data.Length / 2} bytes)",
                Content = Mono(call.Data[..Math.Min(4096, call.Data.Length)] + (call.Data.Length > 4096 ? "…" : ""), 12),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            });
            details.Children.Add(Note("Signet cannot read what this call does. Approve it only if you trust the dApp."));
        }
        if (estimate is { } known)
        {
            details.Children.Add(LabeledContent("Fee", new TextBlock { Text = AssetBalance.Format(known.Fee, "tz") }));
            var total = LabeledContent("Total", new TextBlock { Text = AssetBalance.Format(known.Total, "tz"), FontWeight = FontWeights.SemiBold });
            ((TextBlock)total.Children[0]).FontWeight = FontWeights.SemiBold;
            details.Children.Add(total);
        }
        else if (estimateError is { } problem)
        {
            details.Children.Add(new TextBlock { Text = problem, Style = (Style)Application.Current.Resources["ErrorText"] });
        }
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new ProgressRing { Width = 12, Height = 12, IsActive = true });
            row.Children.Add(new TextBlock { Text = $"Simulating on {Brand.L2}…", Style = (Style)Application.Current.Resources["SecondaryText"] });
            details.Children.Add(row);
        }
    }

    /// <summary>The message as text when it is text, else its hex.</summary>
    public static string Readable(byte[] message)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(message);
            if (!text.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\r'))) return text;
        }
        catch (DecoderFallbackException) { }
        return "0x" + Convert.ToHexStringLower(message);
    }

    /// <summary>The typed data's message, pretty-printed for reading.</summary>
    public static string Pretty(string typedData)
    {
        try
        {
            if (JsonNode.Parse(typedData) is not JsonObject json || json["message"] is not { } message) return "";
            return Sorted(message)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException) { return ""; }

        static JsonNode? Sorted(JsonNode? node) => node switch
        {
            JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
            JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
            _ => node?.DeepClone(),
        };
    }

    private async Task Approve()
    {
        isWorking = true;
        ShowProgress(wallet?.KeyKind == KeyKind.Ledger ? "Confirm on your Ledger…" : request.Kind == WalletConnect.RequestKind.SendTransaction ? "Signing and sending…" : "Signing…");
        try
        {
            if (request.Kind == WalletConnect.RequestKind.SendTransaction)
            {
                if (estimate is not { } approved) return;
                await model.ApproveWalletConnect(request, approved, passphrase.Length == 0 ? null : passphrase);
            }
            else
            {
                await model.SignWalletConnect(request, passphrase.Length == 0 ? null : passphrase);
            }
        }
        catch (WalletConnectError.UnknownOutcome unknown)
        {
            // Signed and maybe included: never offer to sign it again.
            await manager.RespondError(request, WalletConnect.ErrorReply.InternalError(unknown.Message));
        }
        finally
        {
            isWorking = false;
            ShowProgress(null);
        }
    }
}

/// <summary>The dApp's icon, its claimed name and host, and that neither is verified.</summary>
public static class WalletConnectHeader
{
    public static StackPanel Make(WalletConnect.Metadata metadata)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.Add(new DAppIconView(metadata.Icons.FirstOrDefault() is { } icon && Uri.TryCreate(icon, UriKind.Absolute, out var url) ? url : null, 44));
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = metadata.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (metadata.Host is { } host) line.Children.Add(new TextBlock { Text = host });
        var unverified = new TextBlock { Text = "Not verified", Style = (Style)Application.Current.Resources["CaptionSecondaryText"], VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(unverified, "WalletConnect does not prove which site is asking: any dApp can claim any name.");
        line.Children.Add(unverified);
        text.Children.Add(line);
        row.Children.Add(text);
        return row;
    }
}
