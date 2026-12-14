using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Signet.Models;
using Signet.Services;

namespace Signet.ViewModels;

/// <summary>
/// Drives the Send sheet: pick a recipient, enter an amount, confirm, send, watch for inclusion.
/// Touched on the UI thread only.
/// </summary>
public sealed partial class SendViewModel : ObservableObject
{
    public abstract record Step
    {
        public sealed record Compose : Step;
        public sealed record Confirm : Step;
        public sealed record Sending : Step;
        public sealed record Sent(string Hash) : Step;
        /// <summary>The node's answer to the injection was lost: the operation may be on its way (S15).</summary>
        public sealed record Unknown(string Hash) : Step;
        public sealed record Confirmed(string Hash, int Level) : Step;
    }

    public abstract class SendError(string message) : Exception(message), IEquatable<SendError>
    {
        public sealed class NoRecipient() : SendError("Enter a valid address or pick one from your list.");
        public sealed class InvalidAmount() : SendError("Enter an amount in tez.");
        public sealed class InsufficientFunds(decimal available) : SendError($"Not enough spendable tez. Available: {AssetBalance.Format(available, "tz")}.");
        public sealed class NoSecretKey() : SendError("Signet has no usable secret key for this account.");
        public sealed class SendingToSelf() : SendError("That is this account's own address.");
        public sealed class PassphraseRequired() : SendError("Enter the password for this account's key.");
        public sealed class ProofNeedsPassphrase() : SendError("This account's first operation reveals its key with a proof of possession, which the key must sign. Enter the account's password to continue.");
        public sealed class NotEstimated() : SendError("The fee has not been estimated yet; go back and try again.");
        public sealed class NotSeenYet(string hash)
            : SendError($"Operation {hash[..Math.Min(12, hash.Length)]}… has not appeared in a block yet. The node may still have it; wait, or send the same signed operation again. It cannot be paid twice.");
        public sealed class EVMOnLayer2Only() : SendError($"A 0x address is on {Brand.L2}'s EVM side: switch to {Brand.L2} at the top left to send to it.");
        public sealed class EVMAddress() : SendError("Not a valid 0x address: it needs 40 hexadecimal digits.");
        public sealed class EVMChecksum() : SendError("This 0x address has a mistake in it: its capital letters do not match its checksum (EIP-55). Check it against the original.");
        public sealed class FinerThanMutez() : SendError("Enter at most six decimal places: a mutez (0.000001 tez) is the smallest amount.");

        public bool Equals(SendError? other) => other is not null && other.GetType() == GetType() && other.Message == Message;
        public override bool Equals(object? obj) => Equals(obj as SendError);
        public override int GetHashCode() => HashCode.Combine(GetType(), Message);
    }

    /// <summary>Who the recipient is, once resolved.</summary>
    /// <param name="Wallet">Set when the address is one of our wallets or address-book entries.</param>
    public sealed record RecipientInfo(Address Address, Wallet? Wallet)
    {
        public AccountProfile? Profile { get; init; }
        public IReadOnlyList<string> Domains { get; init; } = [];

        public bool IsVerified => Wallet is not null;
        /// <summary>Best display name: our alias, else the TzProfiles name, else the <c>.tez</c> name, else the short address.</summary>
        public string DisplayName => Wallet?.Alias ?? Profile?.Name ?? Domains.FirstOrDefault() ?? Address.Shortened();

        public bool Equals(RecipientInfo? other) =>
            other is not null && Address == other.Address && Wallet == other.Wallet && Profile == other.Profile && Domains.SequenceEqual(other.Domains);
        public override int GetHashCode() => HashCode.Combine(Address, Wallet);
    }

    /// <summary>
    /// A recipient on Etherlink's EVM side (Send on Etherlink only). The tez go through the
    /// gateway's <c>%call</c> to the address (<c>EVMCall</c>), sent from the sender's alias.
    /// Upstream's <c>EVMRecipient</c>; the name is the property's here.
    /// </summary>
    /// <param name="Owner">
    /// One of our accounts whose Etherlink EVM address (<c>EtherlinkAlias</c>) this is: tez sent
    /// there are passed on to that account.
    /// </param>
    public sealed record EVMRecipientInfo(EVMAddress Address, Wallet? Owner)
    {
        public bool IsVerified => Owner is not null;
        public string DisplayName => Owner is { } owner ? $"{owner.Alias} (EVM)" : Address.Shortened;
    }

    /// <summary>The sender as given, plus its BLS proof of possession once one had to be made (tz4).</summary>
    public Wallet Sender { get; private set; }
    private readonly IReadOnlyList<Wallet> wallets;
    private readonly IChainService chain;
    /// <summary>Etherlink's Michelson interface: only tz1, tz2 and tz3 accounts can be sent to there.</summary>
    public bool ImplicitAccountsOnly { get; }
    /// <summary>The Layer 2 side: a 0x address is accepted too and paid through the gateway.</summary>
    public bool AcceptsEVMAddresses { get; }
    private readonly Func<Wallet, string?, SigningKey?> signerProvider;
    /// <summary>
    /// Makes the sender's BLS proof of possession from its key (<c>WalletViewModel.ProofOfPossession</c>),
    /// needed to estimate the first operation of a tz4 account; null where none can be made.
    /// </summary>
    private readonly Func<Wallet, string?, Task<string>>? proofProvider;
    public decimal? Spendable { get; }

    public string RecipientText
    {
        get => recipientText;
        set
        {
            if (value == recipientText) return;
            recipientText = value;
            OnPropertyChanged();
            RecipientChanged();
        }
    }
    private string recipientText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Amount), nameof(CanProceed), nameof(EVMCall))] private string amountText = "";
    /// <summary>Password for an encrypted sender key; asked for on the confirm step.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanProceed))] private string passphrase = "";
    public bool NeedsPassphrase => Sender.KeyKind == KeyKind.Encrypted && RememberedPassphraseExpiry(Sender) is null;
    /// <summary>Until when a password is remembered for an account (Settings › Passwords), if it is; the model's answer.</summary>
    public Func<Wallet, DateTimeOffset?> RememberedPassphraseExpiry { get; set; } = _ => null;
    /// <summary>
    /// The estimate needs the sender's proof of possession (an unrevealed tz4 account) and the
    /// key is encrypted, so the password is asked for on the compose step already.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanProceed))] private bool needsPassphraseForProof;
    /// <summary>The sender's key is on a Ledger: the user approves on the device while we wait.</summary>
    public bool SignsOnLedger => Sender.KeyKind == KeyKind.Ledger;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanProceed), nameof(HasRecipient))] private RecipientInfo? recipient;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanProceed), nameof(HasRecipient), nameof(EVMCall))] private EVMRecipientInfo? eVMRecipient;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanProceed))] private bool isResolving;
    [ObservableProperty] private IReadOnlyList<Wallet> suggestions = [];
    [ObservableProperty] private TransferEstimate? estimate;
    [ObservableProperty] private Step currentStep = new Step.Compose();
    [ObservableProperty] private string? errorMessage;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanProceed))] private bool isBusy;
    /// <summary>What was signed and handed to the node; kept so an unknown outcome can be watched or resent, never redone.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EVMTransactionHash))] private SentOperation? sent;

    private CancellationTokenSource? resolveTask;

    public SendViewModel(Wallet sender, IReadOnlyList<Wallet> wallets, IChainService chain, decimal? spendable,
                         Func<Wallet, string?, SigningKey?> signerProvider, bool implicitAccountsOnly = false,
                         bool acceptsEVMAddresses = false,
                         Func<Wallet, string?, Task<string>>? proofProvider = null)
    {
        Sender = sender;
        this.wallets = wallets;
        this.chain = chain;
        Spendable = spendable;
        ImplicitAccountsOnly = implicitAccountsOnly;
        AcceptsEVMAddresses = acceptsEVMAddresses;
        this.signerProvider = signerProvider;
        this.proofProvider = proofProvider;
        suggestions = Candidates("");
    }

    /// <summary>Whether <c>address</c> can receive here: anything on Tezos, tz1 to tz3 on Etherlink.</summary>
    public bool Accepts(Address address) => address.IsValidAccount && (!ImplicitAccountsOnly || address.IsUsableOnEtherlink);

    /// <summary>Recovery is checked before composing a replacement, including after restarting the app.</summary>
    public async Task RecoverPending()
    {
        if (CurrentStep is not Step.Compose) return;
        IsBusy = true;
        try
        {
            if (await chain.PendingOperationFor(Sender.Address) is { } recovered)
            {
                Sent = recovered;
                await Follow(recovered);
            }
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }

    // ---- Compose ---------------------------------------------------------------------------------

    public decimal? Amount
    {
        get
        {
            var text = AmountText.Trim().Replace(",", ".");
            return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
        }
    }

    public bool HasRecipient => Recipient is not null || EVMRecipient is not null;

    public bool CanProceed => HasRecipient && Amount is not null && !IsBusy && !IsResolving && !(NeedsPassphraseForProof && Passphrase.Length == 0);

    /// <summary>Everything except a small reserve for the fee.</summary>
    public void UseMaximum()
    {
        if (Spendable is not > 0 || Spendable is not { } spendable) return;
        var value = Math.Max(0, spendable - 0.001m);
        AmountText = value.ToString(CultureInfo.InvariantCulture);
    }

    public void Choose(Wallet wallet) => RecipientText = wallet.Address.Value;

    private IReadOnlyList<Wallet> Candidates(string text)
    {
        var needle = text.Trim().ToLowerInvariant();
        return wallets
            .Where(w => w.Address != Sender.Address && Accepts(w.Address))
            .Where(w => needle.Length == 0 || w.Alias.ToLowerInvariant().Contains(needle) || w.Address.Value.ToLowerInvariant().StartsWith(needle, StringComparison.Ordinal))
            .ToList();
    }

    private async void RecipientChanged()
    {
        resolveTask?.Cancel();
        Recipient = null;
        EVMRecipient = null;
        ErrorMessage = null;
        var text = RecipientText.Trim();
        Suggestions = Candidates(text);

        var typed = new Address(text);
        if (Models.EVMAddress.LooksLike(text))
        {
            IsResolving = false;
            if (!AcceptsEVMAddresses)
            {
                if (text.Length >= 42) ErrorMessage = new SendError.EVMOnLayer2Only().Message;
                return;
            }
            if (text.Length < 42) return;
            try
            {
                var address = new Models.EVMAddress(text);
                EVMRecipient = new EVMRecipientInfo(address, wallets.FirstOrDefault(w => w.Address.IsUsableOnEtherlink && EtherlinkAlias.AddressFor(w.Address) == address.Value));
            }
            catch (Models.EVMAddress.Problem.BadChecksum) { ErrorMessage = new SendError.EVMChecksum().Message; }
            catch (Models.EVMAddress.Problem) { ErrorMessage = new SendError.EVMAddress().Message; }
        }
        else if (typed.IsValidAccount && !Accepts(typed))
        {
            ErrorMessage = $"On {Brand.L2}, send only to tz1, tz2 or tz3 accounts.";
        }
        else if (typed.IsValidAccount)
        {
            Resolve(typed);
        }
        else if (text.ToLowerInvariant().EndsWith(".tez", StringComparison.Ordinal) && text.Length > 4)
        {
            IsResolving = true;
            var cancel = resolveTask = new CancellationTokenSource();
            try { await Task.Delay(350, cancel.Token); }
            catch (TaskCanceledException) { return; }
            Address? address = null;
            try { address = await chain.ResolveDomain(text); } catch (Exception) { }
            if (cancel.IsCancellationRequested) return;
            if (address is { } found && Accepts(found)) Resolve(found, text);
            else IsResolving = false;
        }
        else
        {
            IsResolving = false;
        }
    }

    private async void Resolve(Address address, string? domain = null)
    {
        var known = wallets.FirstOrDefault(w => w.Address == address);
        Recipient = new RecipientInfo(address, known) { Domains = domain is null ? [] : [domain.ToLowerInvariant()] };
        IsResolving = false;
        resolveTask?.Cancel();
        var cancel = resolveTask = new CancellationTokenSource();
        var profileTask = Try(() => chain.AccountProfileFor(address));
        var domainsTask = Try(() => chain.DomainsFor(address));
        var (profile, domains) = (await profileTask, await domainsTask);
        if (cancel.IsCancellationRequested || Recipient?.Address != address) return;
        Recipient = Recipient with { Profile = profile };
        if (domains is { Count: > 0 }) Recipient = Recipient with { Domains = domains };

        static async Task<T?> Try<T>(Func<Task<T>> load)
        {
            try { return await load(); }
            catch (Exception) { return default; }
        }
    }

    // ---- Confirm ---------------------------------------------------------------------------------

    public async Task ProceedToConfirm()
    {
        await RecoverPending();
        if (CurrentStep is not Step.Compose) return;
        ErrorMessage = null;
        if (EVMRecipient is { } evmRecipient) { await ProceedToConfirm(evmRecipient); return; }
        if (Recipient is not { } recipient) { ErrorMessage = new SendError.NoRecipient().Message; return; }
        if (Amount is not { } amount) { ErrorMessage = new SendError.InvalidAmount().Message; return; }
        if (recipient.Address == Sender.Address) { ErrorMessage = new SendError.SendingToSelf().Message; return; }
        if (Spendable is { } spendable && amount > spendable) { ErrorMessage = new SendError.InsufficientFunds(spendable).Message; return; }

        IsBusy = true;
        try
        {
            var estimate = await EstimateTransfer(recipient.Address, amount);
            if (Spendable is { } available && estimate.Total > available)
            {
                ErrorMessage = new SendError.InsufficientFunds(available).Message;
                return;
            }
            Estimate = estimate;
            CurrentStep = new Step.Confirm();
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// The call that pays <c>EVMRecipient</c>: the amount in whole mutez, or null when it has more
    /// than six decimal places.
    /// </summary>
    public EVMCall? EVMCall
    {
        get
        {
            if (EVMRecipient is not { } evmRecipient || Amount is not { } amount) return null;
            var mutez = amount * 1_000_000;
            if (decimal.Truncate(mutez) != mutez || mutez <= 0 || mutez > 1L << 53) return null;
            return Models.EVMCall.TransferTo(evmRecipient.Address, (long)mutez);
        }
    }

    private async Task ProceedToConfirm(EVMRecipientInfo evm)
    {
        if (Amount is not { } amount) { ErrorMessage = new SendError.InvalidAmount().Message; return; }
        if (evm.Owner?.Address == Sender.Address) { ErrorMessage = new SendError.SendingToSelf().Message; return; }
        if (EVMCall is not { } call) { ErrorMessage = new SendError.FinerThanMutez().Message; return; }
        if (Spendable is { } spendable && amount > spendable) { ErrorMessage = new SendError.InsufficientFunds(spendable).Message; return; }
        IsBusy = true;
        try
        {
            var estimate = await chain.EstimateEVMCall(Sender, call);
            if (Spendable is { } available && estimate.Total > available)
            {
                ErrorMessage = new SendError.InsufficientFunds(available).Message;
                return;
            }
            Estimate = estimate;
            CurrentStep = new Step.Confirm();
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>The hash under which Etherlink's EVM side lists a payment to a 0x address, once sent.</summary>
    public string? EVMTransactionHash =>
        EVMRecipient is not null && Sent is { } sent ? Models.EVMCall.TransactionHashForOperation(sent.Hash) : null;

    /// <summary>
    /// The estimate, made again with the sender's proof of possession when the node needs one:
    /// an unrevealed tz4 account's reveal carries a BLS proof only its key can sign, so the key is
    /// used once here, with the password for an encrypted key, which the compose step then asks for.
    /// </summary>
    private async Task<TransferEstimate> EstimateTransfer(Address destination, decimal amount)
    {
        try
        {
            return await chain.EstimateTransfer(Sender, destination, amount);
        }
        catch (ChainError.ProofOfPossessionRequired)
        {
            if (proofProvider is null) throw;
            if (NeedsPassphrase && Passphrase.Length == 0)
            {
                NeedsPassphraseForProof = true;
                throw new SendError.ProofNeedsPassphrase();
            }
            Sender = Sender with { ProofOfPossession = await proofProvider(Sender, NeedsPassphrase ? Passphrase : null) };
            NeedsPassphraseForProof = false;
            return await chain.EstimateTransfer(Sender, destination, amount);
        }
    }

    public void BackToCompose()
    {
        CurrentStep = new Step.Compose();
        Estimate = null;
        ErrorMessage = null;
    }

    // ---- Send ------------------------------------------------------------------------------------

    /// <summary>
    /// Signs and sends exactly what the confirm step showed: the approved estimate's limits are
    /// the operation's limits (S14). A lost reply leaves the sheet on the unknown-outcome step,
    /// where only watching the chain or resending the same bytes is possible (S15).
    /// </summary>
    public async Task Send()
    {
        if (CurrentStep is not Step.Confirm || !HasRecipient || Amount is not { } amount) return;
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            if (NeedsPassphrase && Passphrase.Length == 0) throw new SendError.PassphraseRequired();
            if (Estimate?.Limits is not { } limits) throw new SendError.NotEstimated();
            var signer = signerProvider(Sender, NeedsPassphrase ? Passphrase : null) ?? throw new SendError.NoSecretKey();
            CurrentStep = new Step.Sending();
            SentOperation sent;
            if (EVMRecipient is not null)
            {
                if (EVMCall is not { } call) throw new SendError.FinerThanMutez();
                sent = await chain.SendEVMCall(Sender, signer, call, limits);
            }
            else if (Recipient is { } recipient)
            {
                sent = await chain.SendTransfer(Sender, signer, recipient.Address, amount, limits);
            }
            else
            {
                throw new SendError.NoRecipient();
            }
            Sent = sent;
            await Follow(sent);
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
            if (CurrentStep is Step.Sending) CurrentStep = new Step.Confirm();
        }
        finally { IsBusy = false; }
    }

    /// <summary>Watches the chain for the sent operation; an unknown outcome stays visible until it is seen.</summary>
    private async Task Follow(SentOperation sent)
    {
        CurrentStep = sent.Injected ? new Step.Sent(sent.Hash) : new Step.Unknown(sent.Hash);
        try
        {
            var level = await chain.WaitForConfirmation(sent.Hash);
            CurrentStep = new Step.Confirmed(sent.Hash, level);
        }
        catch (Exception e)
        {
            ErrorMessage = sent.Injected ? e.Message : new SendError.NotSeenYet(sent.Hash).Message;
        }
    }

    /// <summary>Sends the same signed bytes again after an unknown outcome. Nothing new is signed.</summary>
    public async Task Rebroadcast()
    {
        if (CurrentStep is not Step.Unknown || Sent is not { } sent || IsBusy) return;
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            var again = await chain.Rebroadcast(sent);
            Sent = again;
            await Follow(again);
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }
}
