using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Signet.Models;
using Signet.Services;

namespace Signet.ViewModels;

/// <summary>
/// Drives the default screen. Owns the list of wallets, the selected one and everything loaded for it.
/// Touched on the UI thread only: awaits resume there, so property changes reach bindings where they expect them.
///
/// Not ported: shielded transactions (<c>WalletViewModel+Shielded.swift</c>) and the per-network
/// shielded settings.
/// </summary>
public sealed partial class WalletViewModel : ObservableObject
{
    public abstract class WalletError(string message) : Exception(message), IEquatable<WalletError>
    {
        public sealed class EmptyAlias() : WalletError("Give the account a name.");
        public sealed class AliasExists(string alias) : WalletError($"An account named “{alias}” already exists.");
        public sealed class AddressExists(string alias) : WalletError($"That address is already in the list as “{alias}”.");
        public sealed class InvalidAddress() : WalletError("That is not a valid Tezos address.");
        public sealed class UnsupportedScheme(AddressScheme scheme)
            : WalletError(scheme.UnavailableReason() ?? $"{scheme.RawValue()} is not supported yet.");
        public sealed class PassphraseTooShort() : WalletError($"Use a password of at least {MinimumPassphraseLength} characters.");
        public sealed class DirectoryChanged() : WalletError("The wallet directory changed while this was being confirmed. Nothing was done; please try again.");
        public sealed class NotEstimated() : WalletError("The fee has not been estimated yet; wait for the estimate and try again.");
        public sealed class ContextChanged()
            : WalletError("The account, network or node changed since the fee was estimated. Nothing was sent; the estimate will be made again.");
        public sealed class OutcomeUnknown(string hash)
            : WalletError($"The node did not confirm receiving operation {hash[..Math.Min(12, hash.Length)]}… and it has not appeared in a block yet. Check the explorer before trying again; do not repeat it blindly.");
        public sealed class InvalidKernelHash() : WalletError("A kernel hash is 0x followed by 66 hexadecimal digits.");

        public bool Equals(WalletError? other) => other is not null && other.GetType() == GetType() && other.Message == Message;
        public override bool Equals(object? obj) => Equals(obj as WalletError);
        public override int GetHashCode() => HashCode.Combine(GetType(), Message);
    }

    /// <summary>
    /// Every account: those from the wallet directory (accounts, address book, contracts), then
    /// the keys held for this session only. Assigning replaces the stored part.
    /// </summary>
    public IReadOnlyList<Wallet> Wallets
    {
        get => [.. storedWallets, .. SessionWallets];
        private set
        {
            storedWallets = value.Where(w => !w.IsSessionOnly).ToList();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedWallet));
            OnPropertyChanged(nameof(MultisigContracts));
        }
    }
    private IReadOnlyList<Wallet> storedWallets;

    /// <summary>Paper keys imported for this run only: in memory, never in the directory or a backup.</summary>
    public IReadOnlyList<Wallet> SessionWallets
    {
        get => sessionWallets;
        private set
        {
            sessionWallets = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Wallets));
            OnPropertyChanged(nameof(SelectedWallet));
            OnPropertyChanged(nameof(CanRememberSelectedKey));
        }
    }
    private IReadOnlyList<Wallet> sessionWallets = [];
    private readonly SessionKeyStore sessionKeys = new();
    /// <summary>Wallet passwords remembered for a few minutes (Settings › Passwords), memory only.</summary>
    private readonly PassphraseCache passphraseCache = new();
    /// <summary>Bumped whenever a remembered password appears or goes, so password fields redraw.</summary>
    [ObservableProperty] private int passphraseCacheRevision;
    /// <summary>Minutes a typed password is remembered (<c>PasswordCacheSettings</c>); tests pass their own.</summary>
    private readonly Func<int> passwordCacheMinutes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedWallet), nameof(CanExportSelectedKey), nameof(CanProveSelectedKey), nameof(CanRememberSelectedKey), nameof(CanGovern), nameof(CanGovernEtherlink), nameof(CanShield), nameof(EtherlinkVotesFor))]
    private string? selectedWalletID;

    [ObservableProperty] private bool isPresentingCreateWallet;
    [ObservableProperty] private bool isPresentingRenameWallet;
    [ObservableProperty] private bool isPresentingReceive;
    [ObservableProperty] private bool isPresentingAddAddress;
    [ObservableProperty] private bool isPresentingSend;
    [ObservableProperty] private bool isPresentingFaucet;
    [ObservableProperty] private bool isPresentingStaking;
    [ObservableProperty] private bool isPresentingBaking;
    [ObservableProperty] private bool isPresentingConnectLedger;
    [ObservableProperty] private bool isPresentingConnectRemoteSigner;
    /// <summary>How Connect Remote Signer reaches a signer; tests put a mock here.</summary>
    public IRemoteSignerService RemoteSigners { get; set; } = Services.RemoteSigners.Service;
    [ObservableProperty] private bool isPresentingImportAccount;
    [ObservableProperty] private bool isPresentingExportKey;
    [ObservableProperty] private bool isPresentingProofOfPossession;
    [ObservableProperty] private bool isPresentingForget;
    [ObservableProperty] private bool isPresentingRememberKey;
    [ObservableProperty] private bool isPresentingGovernance;
    [ObservableProperty] private bool isPresentingNetworks;
    [ObservableProperty] private bool isPresentingBuy;
    [ObservableProperty] private bool isPresentingConnectDApp;
    [ObservableProperty] private bool isPresentingBridge;
    [ObservableProperty] private bool isPresentingMoveAssets;
    [ObservableProperty] private bool isPresentingCreateMultisig;
    [ObservableProperty] private bool isPresentingAddMultisig;
    [ObservableProperty] private bool isPresentingSignMultisig;
    /// <summary>What the Sign multisig sheet opens on when something else (the delegate row) asks for it.</summary>
    [ObservableProperty] private MultisigSheetPreset? signMultisigPreset;
    [ObservableProperty] private bool isPresentingSubmitMultisig;

    /// <summary>
    /// Named multisig contracts: the KT1 entries of the address book (octez-client's <c>contracts</c>),
    /// which is where created and added multisigs go.
    /// </summary>
    public IReadOnlyList<MultisigContract> MultisigContracts =>
        Wallets.Where(w => w.Address.IsContract).Select(w => new MultisigContract(w.Alias, w.Address)).ToList();

    /// <summary>Multisig actions proposed here, with the signatures gathered so far (all networks).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentMultisigProposals))]
    private IReadOnlyList<MultisigProposal> multisigProposals = [];

    /// <summary>
    /// Handles a <c>signet://</c> link: an Octez Connect (TZIP-10) or WalletConnect pairing link.
    /// Nothing opens for it: Signet pairs straight away, the dashboard says it is connecting,
    /// and the dApp's own request (permission or proposal) is the first sheet the user sees.
    /// </summary>
    public void HandleIncomingURL(Uri url)
    {
        if (Models.WalletConnect.LooksLike(url.AbsoluteString()))
        {
            ConnectDApp(url.AbsoluteString());
            return;
        }
        if (DAppPairingLink.Code(url) is not { } code)
        {
            ErrorMessage = "Signet does not understand that link.";
            return;
        }
        ConnectDApp(code);
    }

    /// <summary>dApp connections over Octez Connect (TZIP-10).</summary>
    [ObservableProperty] private DAppConnectionManager dapps;

    // MARK: Scan QR code

    /// <summary>
    /// Whether this PC has a camera right now; the app's <c>CameraWatcher</c> keeps it current.
    /// The Scan QR code items show only while it is true.
    /// </summary>
    [ObservableProperty] private bool hasCamera;
    [ObservableProperty] private bool isPresentingScanQR;
    /// <summary>
    /// What the scan sheet found, routed to the sheet that deals with it once the scan sheet has
    /// gone (only one sheet can be up at a time).
    /// </summary>
    [ObservableProperty] private ScanHandoff? pendingScan;
    /// <summary>
    /// What the Import account, Add address and Send sheets open on after a scan. Each sheet
    /// takes its value when it appears and clears it.
    /// </summary>
    [ObservableProperty] private ImportPrefill? importPrefill;
    [ObservableProperty] private Address? addAddressPrefill;
    [ObservableProperty] private Address? sendPrefill;

    /// <summary>Where a scanned code goes next.</summary>
    public abstract record ScanHandoff
    {
        public sealed record Pair(string Code) : ScanHandoff;
        public sealed record WalletConnect(string Uri) : ScanHandoff;
        public sealed record ImportKey(ImportPrefill Prefill) : ScanHandoff;
        public sealed record AddAddress(Address Address) : ScanHandoff;
        public sealed record Send(Address Address) : ScanHandoff;
        public sealed record AirGap(IReadOnlyList<Models.AirGap.Account> Accounts) : ScanHandoff;
    }

    /// <summary>The accounts an AirGap Vault shared, while the Add AirGap account sheet is up.</summary>
    [ObservableProperty] private IReadOnlyList<AirGap.Account>? airGapImport;

    /// <summary>Opens the sheet for what was scanned. Called when the scan sheet has been dismissed.</summary>
    public void RoutePendingScan()
    {
        if (PendingScan is not { } handoff) return;
        PendingScan = null;
        switch (handoff)
        {
            case ScanHandoff.Pair pair:
                ConnectDApp(pair.Code);
                break;
            case ScanHandoff.WalletConnect walletConnect:
                ConnectDApp(walletConnect.Uri);
                break;
            case ScanHandoff.ImportKey import:
                ImportPrefill = import.Prefill;
                IsPresentingImportAccount = true;
                break;
            case ScanHandoff.AddAddress add:
                AddAddressPrefill = add.Address;
                IsPresentingAddAddress = true;
                break;
            case ScanHandoff.Send send:
                if (SelectedWallet is null) return;
                SendPrefill = send.Address;
                IsPresentingSend = true;
                break;
            case ScanHandoff.AirGap airGap:
                AirGapImport = airGap.Accounts;
                break;
        }
    }

    /// <summary>The address a scanned public key belongs to, derived locally.</summary>
    public async Task<Address> AddressForScannedPublicKey(string key)
    {
        var address = await multisigService.AddressForPublicKey(key);
        if (!address.IsValidAccount) throw new WalletError.InvalidAddress();
        return address;
    }

    /// <summary>Whether Send can be offered for a scanned address: the same rule as the Send button.</summary>
    public bool CanSendFromSelected =>
        SelectedWallet is { } wallet && wallet.KeyKind.CanSign() && !wallet.Address.IsContract && !AccountNotOnChain;

    /// <summary>Export shows keys Signet holds on disk; Ledger and watch-only entries have nothing to show.</summary>
    public bool CanExportSelectedKey => SelectedWallet?.KeyKind is KeyKind.Unencrypted or KeyKind.Encrypted;
    /// <summary>
    /// Create proof of possession is for a tz4 (BLS) account whose secret key Signet holds or a
    /// remote signer holds (octez-signer makes it on request): the proof is the key's signature
    /// over its own public key, and Taquito's Ledger signer cannot make one.
    /// </summary>
    public bool CanProveSelectedKey => SelectedWallet?.Scheme == AddressScheme.Tz4 && (CanExportSelectedKey || SelectedWallet?.RemoteSigner is not null);

    /// <summary>
    /// Governance is for bakers whose key we can sign with, and, with Layer 2 on, for an
    /// account that is some baker's Etherlink voting key.
    /// </summary>
    public bool CanGovern => SelectedWallet?.KeyKind.CanSign() == true && (DelegateInfo?.IsBaker == true || CanGovernEtherlink);

    /// <summary>
    /// The Etherlink tab of Governance: Layer 2 on with a governance contract, a key we can sign
    /// with, and either a baker or an account the delegation contract lists as a voting key.
    /// </summary>
    public bool CanGovernEtherlink =>
        Network.CanGovernEtherlink && SelectedWallet?.KeyKind.CanSign() == true && (DelegateInfo?.IsBaker == true || EtherlinkVotesFor.Count > 0);

    [ObservableProperty] private IReadOnlyList<string> domains = [];
    [ObservableProperty] private IReadOnlyList<AssetBalance> assets = [];
    /// <summary>Fungible (DeFi) tokens, shown on the Assets tab rather than in the balance list.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleTokens))] private IReadOnlyList<AssetBalance> tokens = [];
    [ObservableProperty] private TezBalance? tezBalance;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleNFTs))] private IReadOnlyList<NFT> nfts = [];
    /// <summary>Whether <c>Tokens</c> and <c>Nfts</c> are the whole story (S26).</summary>
    [ObservableProperty] private Portfolio.PortfolioState portfolioState = new Portfolio.PortfolioState.Complete();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleTransactions))] private IReadOnlyList<TezosTransaction> transactions = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanGovern), nameof(CanGovernEtherlink))] private DelegateInfo? delegateInfo;
    /// <summary>
    /// Bakers each of our signing accounts votes for in Etherlink governance (its voting key),
    /// checked for every account at launch and whenever the network, its Layer 2 and governance
    /// settings or the account list change (<c>CheckEtherlinkVotingKeys</c>); only accounts with
    /// rights are listed.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EtherlinkVotesFor), nameof(CanGovern), nameof(CanGovernEtherlink))]
    private IReadOnlyDictionary<Address, IReadOnlyList<Address>> etherlinkVotingKeys = new Dictionary<Address, IReadOnlyList<Address>>();
    /// <summary>What <c>EtherlinkVotingKeys</c> was checked for; a different value means check again.</summary>
    private string? etherlinkVotingKeysContext;

    /// <summary>
    /// Bakers the selected account votes for in Etherlink governance; empty when Layer 2 is off or
    /// the account votes for nobody.
    /// </summary>
    public IReadOnlyList<Address> EtherlinkVotesFor =>
        SelectedWallet is { } wallet && EtherlinkVotingKeys.TryGetValue(wallet.Address, out var bakers) ? bakers : [];
    public const int RecentTransactionLimit = 25;

    public enum ActivityTab { Transactions, Assets, Nfts, Domains }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShownActivityTab))] private ActivityTab activityTabSelection = ActivityTab.Transactions;

    /// <summary>The Domains tab's list, read when the tab is shown, for the account and network in <c>Key</c>.</summary>
    public abstract record DomainListState
    {
        public sealed record Loading : DomainListState;
        public sealed record Loaded(IReadOnlyList<TezosDomain> Domains) : DomainListState;
        /// <summary>The network has no Tezos Domains (only mainnet does).</summary>
        public sealed record Unavailable : DomainListState;
        public sealed record Failed(string Reason) : DomainListState;
    }
    public sealed record DomainListEntry(string Key, DomainListState State);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentDomainList))] private DomainListEntry? domainList;

    /// <summary>
    /// Which layers the activity tabs show while Layer 2 is on: the Tezos and Etherlink
    /// toggles beside the activity picker, both on to begin with. Ignored without Layer 2,
    /// when everything loaded is layer 1's anyway.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleTransactions), nameof(VisibleTokens), nameof(VisibleNFTs))]
    private IReadOnlySet<int> shownLayers = new HashSet<int> { 1, 2 };

    /// <summary>Whether the layer toggles apply: Layer 2 is on for the network in use.</summary>
    public bool FiltersLayers => Network.HasL2;

    /// <summary>The rows the Activity list shows: everything loaded, cut to the chosen layers while Layer 2 is on.</summary>
    public IReadOnlyList<TezosTransaction> VisibleTransactions => Visible(Transactions, t => t.Layer);
    /// <summary>The Assets tab's tokens, cut the same way.</summary>
    public IReadOnlyList<AssetBalance> VisibleTokens => Visible(Tokens, t => t.Layer);
    /// <summary>The NFTs tab's tokens, cut the same way.</summary>
    public IReadOnlyList<NFT> VisibleNFTs => Visible(Nfts, n => n.Layer);

    private IReadOnlyList<T> Visible<T>(IReadOnlyList<T> items, Func<T, int> layer) =>
        FiltersLayers ? items.Where(item => ShownLayers.Contains(layer(item))).ToList() : items;

    /// <summary>
    /// What an activity tab says when the toggles leave it empty: nothing on the chosen chain,
    /// or no chain chosen. null when the toggles are off or both are on, so the tab's own
    /// wording stands.
    /// </summary>
    public string? LayerEmptyText(string noun)
    {
        if (!FiltersLayers) return null;
        if (ShownLayers.Count == 0) return $"Select Tezos or {Brand.L2} to show {noun}.";
        if (ShownLayers.Count == 1 && ShownLayers.Contains(1)) return $"No {noun} on Tezos in this account.";
        if (ShownLayers.Count == 1 && ShownLayers.Contains(2)) return $"No {noun} on {Brand.L2} in this account.";
        return null;
    }

    /// <summary>
    /// Etherlink's side of the account's history, for the Activity list: the same
    /// TzKT shape read from Etherlink's indexer through the Layer 2 service, each row tagged as
    /// layer 2. Nothing without Layer 2 on, for a key the rollup refuses, or when Etherlink's
    /// indexer cannot be read, in which case the layer 1 list stands alone.
    /// </summary>
    private static async Task<IReadOnlyList<TezosTransaction>> EtherlinkHistory(Address address, Network network, IChainService? chain, int limit)
    {
        if (!network.HasL2 || !address.IsUsableOnEtherlink || chain is null) return [];
        try { return (await chain.RecentTransactionsFor(address, limit)).Select(t => t.OnLayer2()).ToList(); }
        catch (Exception) { return []; }
    }

    /// <summary>
    /// Etherlink's side of the account's holdings, for the Assets and NFTs tabs: the same TzKT
    /// token listing read from Etherlink's indexer through the Layer 2 service, each tagged as
    /// layer 2. Empty without Layer 2 on, for a key the rollup refuses, or when Etherlink's
    /// indexer cannot be read, in which case layer 1's holdings stand alone.
    /// </summary>
    private static async Task<Portfolio> EtherlinkPortfolio(Address address, Network network, IChainService? chain)
    {
        if (!network.HasL2 || !address.IsUsableOnEtherlink || chain is null) return Portfolio.Empty;
        try
        {
            var portfolio = await chain.PortfolioFor(address);
            return portfolio.State is Portfolio.PortfolioState.Unavailable ? Portfolio.Empty : portfolio.OnLayer2();
        }
        catch (Exception) { return Portfolio.Empty; }
    }

    /// <summary>
    /// Both layers' histories as one list, newest first, cut to <c>limit</c>. Rows of the same moment
    /// keep their order, layer 1 before layer 2.
    /// </summary>
    public static IReadOnlyList<TezosTransaction> MergedHistory(int limit, params IReadOnlyList<TezosTransaction>[] lists) =>
        lists.SelectMany(l => l).OrderByDescending(t => t.Timestamp).Take(limit).ToList();
    [ObservableProperty] private bool isLoading;
    /// <summary>True when the node has no record of the selected address (never funded on this network).</summary>
    [ObservableProperty] private bool accountNotOnChain;

    public abstract record FaucetStatus
    {
        public sealed record Idle : FaucetStatus;
        public sealed record Solving(int Done, int Total) : FaucetStatus;
        public sealed record Sent(string Hash) : FaucetStatus;
        public sealed record Received(string Hash) : FaucetStatus;
        public sealed record Failed(string Message) : FaucetStatus;
    }
    [ObservableProperty] private FaucetStatus faucet = new FaucetStatus.Idle();
    /// <summary>The faucet request in flight, so switching accounts (or the user) can cancel the proof of work.</summary>
    private CancellationTokenSource? faucetTask;
    public const double FaucetAmountTez = 100;
    [ObservableProperty] private bool isCreatingWallet;
    [ObservableProperty] private bool isConnectingLedger;
    [ObservableProperty] private string? errorMessage;

    /// <summary>Watches the configured node for the status bar.</summary>
    public NodeMonitor NodeMonitor { get; }
    /// <summary>Watches the Layer 2 Michelson node while the network has Layer 2 on; grey and idle otherwise.</summary>
    public NodeMonitor L2Monitor { get; }

    /// <summary>
    /// The network and node the app talks to. Changing either swaps the chain service and
    /// reloads the dashboard. Assign a <c>Network</c> straight from <c>Network.All</c> to use its default
    /// node; <c>SwitchNetwork</c> applies the custom node saved for it, if any.
    /// </summary>
    public Network Network
    {
        get => network;
        set
        {
            if (value == network) return;
            network = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentMultisigProposals));
            OnPropertyChanged(nameof(CanGovern));
            OnPropertyChanged(nameof(CanGovernEtherlink));
            OnPropertyChanged(nameof(CanShield));
            OnPropertyChanged(nameof(FiltersLayers));
            OnPropertyChanged(nameof(VisibleTransactions));
            OnPropertyChanged(nameof(VisibleTokens));
            OnPropertyChanged(nameof(VisibleNFTs));
            NodeMonitor.Network = value;
            L2Monitor.Network = value;
            chain = chainFactory(value);
            state = state.Remember(value) with { NetworkName = value.Name };
            PersistState();
            ClearChainData();
            _ = Refresh();
        }
    }
    private Network network;

    /// <summary>Everything on the dashboard that came from the chain for the previous context (S16).</summary>
    private void ClearChainData()
    {
        operationGeneration = Guid.NewGuid();
        refreshGeneration++;
        IsLoading = false;
        Assets = [];
        Tokens = [];
        Domains = [];
        Nfts = [];
        Transactions = [];
        DelegateInfo = null;
        ShieldedWallet = null;
        ShieldedPools = [];
        ShieldedWithdrawals = [];
        ShieldedTransfers = [];
        TezBalance = null;
        AccountNotOnChain = false;
        PortfolioState = new Portfolio.PortfolioState.Complete();
        Faucet = new FaucetStatus.Idle();
    }

    /// <summary>
    /// Which load is current. Every refresh captures the generation, the account, the network and
    /// the directory it started under and publishes nothing unless all four still hold (S16).
    /// </summary>
    private Guid operationGeneration = Guid.NewGuid();
    private int refreshGeneration;
    private sealed record RefreshContext(int Generation, Address Address, Network Network, Guid Revision);
    private RefreshContext? CurrentContext =>
        SelectedWallet is { } wallet ? new RefreshContext(refreshGeneration, wallet.Address, Network, walletDirectoryRevision) : null;

    /// <summary><c>base</c> with the node, Layer 2 settings and links the user saved for it (<c>AppState.Resolved</c>).</summary>
    public Network Resolved(Network @base) => state.Resolved(@base);

    /// <summary>The link in use (saved or default) for <c>service</c> on <c>base</c>, without switching to it.</summary>
    public Uri? ServiceURL(Network.Service service, Network @base) => Resolved(Network.Named(@base.Name) ?? @base).UrlFor(service);

    /// <summary>
    /// Points <c>service</c> on <c>base</c> at what the user typed, or turns it off for empty text.
    /// False (and no change) when the text is not a URL, or for a faucet on mainnet.
    /// </summary>
    public bool SetServiceURL(string text, Network.Service service, Network @base)
    {
        if (!@base.Offers(service)) return false;
        var trimmed = text.Trim();
        Uri? url = null;
        if (trimmed.Length > 0)
        {
            if (Network.NodeURL(trimmed) is not { } parsed) return false;
            url = parsed;
        }
        Change(@base, n => n.Using(url, service));
        return true;
    }

    /// <summary>Goes back to the link we ship for <c>service</c> on <c>base</c>.</summary>
    public void UseDefaultServiceURL(Network.Service service, Network @base) => Change(@base, n => n.Using(n.DefaultURLFor(service), service));

    /// <summary>
    /// The networks the badge, Networks and Shielded settings offer: every one, except that
    /// Shadownet (Previewnet) appears only while Shadownet has Layer 2 on (or it is in use).
    /// </summary>
    public IReadOnlyList<Network> OfferedNetworks
    {
        get
        {
            var previewnet = Network.ShadownetPreviewnet.Name;
            return Network.All.Where(n => n.Name != previewnet || Network.Name == previewnet || IsL2Enabled(Network.Shadownet)).ToList();
        }
    }

    /// <summary>Whether the Etherlink balance is shown for <c>base</c> (saved or default), without switching.</summary>
    public bool IsL2Enabled(Network @base) => Resolved(Network.Named(@base.Name) ?? @base).L2Enabled;

    /// <summary>The Etherlink governance contract in use for <c>process</c> on <c>base</c> ("" when the process is off).</summary>
    public string EtherlinkGovernanceContract(EtherlinkGovernance.Process process, Network @base) =>
        Resolved(Network.Named(@base.Name) ?? @base).EtherlinkGovernanceContracts.Get(process)?.Value ?? "";

    /// <summary>
    /// Points <c>process</c> on <c>base</c> at the contract typed in Networks, or turns the process off for
    /// empty text. False (and no change) when the text is not a contract address.
    /// </summary>
    public bool SetEtherlinkGovernanceContract(string text, EtherlinkGovernance.Process process, Network @base)
    {
        var trimmed = text.Trim();
        Address? contract = null;
        if (trimmed.Length > 0)
        {
            if (EtherlinkGovernance.ContractAddress(trimmed) is not { } parsed) return false;
            contract = parsed;
        }
        Change(@base, n => n.UsingEtherlinkGovernance(contract, process));
        return true;
    }

    public void UseDefaultEtherlinkGovernanceContract(EtherlinkGovernance.Process process, Network @base) =>
        Change(@base, n => n.UsingEtherlinkGovernance(n.DefaultEtherlinkGovernance.Get(process), process));

    /// <summary>The voting-rights contract in use on <c>base</c> ("" when the governance contracts' own is used).</summary>
    public string EtherlinkVotingContract(Network @base) =>
        Resolved(Network.Named(@base.Name) ?? @base).EtherlinkVotingContract?.Value ?? "";

    /// <summary>
    /// Reads voting keys from the contract typed in Networks, or from the governance contracts'
    /// own for empty text. False (and no change) when the text is not a contract address.
    /// </summary>
    public bool SetEtherlinkVotingContract(string text, Network @base)
    {
        var trimmed = text.Trim();
        Address? contract = null;
        if (trimmed.Length > 0)
        {
            if (EtherlinkGovernance.ContractAddress(trimmed) is not { } parsed) return false;
            contract = parsed;
        }
        Change(@base, n => n.UsingEtherlinkVotingContract(contract));
        return true;
    }

    public void UseDefaultEtherlinkVotingContract(Network @base) =>
        Change(@base, n => n.UsingEtherlinkVotingContract(n.DefaultEtherlinkVotingContract));

    /// <summary>The Etherlink node in use for <c>base</c>, if it has one.</summary>
    public Uri? L2NodeURL(Network @base) => Resolved(Network.Named(@base.Name) ?? @base).L2RPCURL;

    public void SetL2Enabled(bool enabled, Network @base) => Change(@base, n => n.UsingL2(enabled, n.L2RPCURL));

    /// <summary>Points <c>base</c>'s Etherlink at the node typed in Networks; false when it is not a URL.</summary>
    public bool SetL2Node(string text, Network @base)
    {
        if (Network.NodeURL(text) is not { } url) return false;
        Change(@base, n => n.UsingL2(n.L2Enabled, url));
        return true;
    }

    public void UseDefaultL2Node(Network @base) => Change(@base, n => n.UsingL2(n.L2Enabled, n.L2DefaultRPCURL));

    /// <summary>
    /// Applies a per-network change: through <c>Network</c> (which persists and reloads) when
    /// <c>base</c> is in use, else straight into the saved state.
    /// </summary>
    private void Change(Network @base, Func<Network, Network> change)
    {
        if (@base.Name == Network.Name)
        {
            Network = change(Network);
        }
        else
        {
            var changed = change(Resolved(Network.Named(@base.Name) ?? @base));
            state = state.RememberL2(changed).RememberServices(changed).RememberEtherlinkGovernance(changed);
            PersistState();
        }
    }

    /// <summary>Switches to another network, talking to whatever node was last set for it.</summary>
    public void SwitchNetwork(Network @base) => Network = Resolved(@base);

    /// <summary>Points the current network at the node typed in Networks. False (and no change) when the text is not a host or http(s) URL.</summary>
    public bool SetNode(string text) => SetNode(text, Network);

    /// <summary>Goes back to the node we ship for the current network.</summary>
    public void UseDefaultNode() => UseDefaultNode(Network);

    /// <summary>How the node monitor reaches a node; injectable for tests.</summary>
    private readonly NodeMonitor.Probe? nodeProbe;

    /// <summary>
    /// Asks the node typed in Networks which chain it serves before it is adopted, so a node for
    /// the wrong network is warned about as it is entered, not only by the red status bar
    /// afterwards. Networks that pin no chain id (Weeklynet, Quantumnet, Custom) are <c>Unpinned</c>;
    /// <c>layer: Two</c> compares with the Etherlink chain. Nothing is changed by asking.
    /// </summary>
    public async Task<NodeIdentity> CheckNode(string text, Network @base, NodeMonitor.LayerValue layer = NodeMonitor.LayerValue.One)
    {
        if (Network.NodeURL(text) is not { } url) return new NodeIdentity.Unchecked(Network.NodeURLProblem(text));
        var template = Network.Named(@base.Name) ?? @base;
        var expected = layer == NodeMonitor.LayerValue.One ? template.ExpectedChainID : template.ExpectedL2ChainID;
        return await NodeMonitor.Identity(url, expected, nodeProbe ?? NodeMonitor.HttpProbe);
    }

    /// <summary>The node in use (saved or default) for any network, without switching to it.</summary>
    public Uri NodeURL(Network @base) => Resolved(Network.Named(@base.Name) ?? @base).RpcURL;

    /// <summary>Saves the node for <c>base</c>. Applies immediately if <c>base</c> is the network in use.</summary>
    public bool SetNode(string text, Network @base)
    {
        if (Network.NodeURL(text) is not { } url) return false;
        if (@base.Name == Network.Name)
        {
            Network = Network.UsingNode(url);
        }
        else
        {
            var template = Network.Named(@base.Name) ?? @base;
            state = state.RememberNode(template.UsingNode(url));
            PersistState();
        }
        return true;
    }

    /// <summary>Goes back to the shipped node for <c>base</c>.</summary>
    public void UseDefaultNode(Network @base)
    {
        var template = Network.Named(@base.Name) ?? @base;
        if (@base.Name == Network.Name)
        {
            Network = Network.UsingNode(template.DefaultRPCURL);
        }
        else
        {
            state = state.RememberNode(template);
            PersistState();
        }
    }

    private IChainService chain;
    private readonly Func<Network, IChainService> chainFactory;

    /// <summary>The directory the wallet files live in, when the stores are file-backed.</summary>
    [ObservableProperty] private string? walletDirectory;
    private Guid walletDirectoryRevision = Guid.NewGuid();
    private readonly WalletDirectorySettings? directorySettings;
    private readonly BackupSettings? backupSettings;

    /// <summary>Result of the most recent backup attempt, for Settings.</summary>
    [ObservableProperty] private (DateTimeOffset Date, WalletBackup.Outcome Outcome)? lastBackup;
    [ObservableProperty] private string? lastBackupError;
    public string? BackupDirectory => backupSettings?.Directory;
    public int BackupGenerations => backupSettings?.Generations ?? BackupSettings.DefaultGenerations;
    public bool IsUsingDefaultBackupDirectory =>
        backupSettings is null || PathUtility.SamePath(backupSettings.Directory, backupSettings.DefaultDirectory);
    public string? DefaultBackupDirectory => backupSettings?.DefaultDirectory;
    private readonly Func<string, (IWalletStore Wallets, IAppStateStore State)>? storeFactory;
    private readonly KeyGenerator keyGenerator;
    /// <summary>Pasted secret keys and recovery phrases.</summary>
    public IKeyImporter KeyImporter { get; }
    private IWalletStore walletStore;
    private IAppStateStore stateStore;
    private AppState state;
    /// <summary>An octez-client directory to offer for import, or <c>null</c> to never offer.</summary>
    private readonly string? importSource;

    /// <summary>Number of octez-client aliases available to import, or 0 when there is nothing to offer.</summary>
    [ObservableProperty] private int importableWalletCount;

    /// <param name="chain">A fixed chain service (tests and previews). Ignored when <c>chainFactory</c> is given.</param>
    /// <param name="chainFactory">Builds the chain service for a network; the app passes <c>TaquitoChainService</c>.</param>
    public WalletViewModel(
        IReadOnlyList<Wallet>? wallets = null,
        IChainService? chain = null,
        Func<Network, IChainService>? chainFactory = null,
        KeyGenerator? keyGenerator = null,
        IKeyImporter? keyImporter = null,
        IWalletStore? walletStore = null,
        string? importSource = null,
        IAppStateStore? stateStore = null,
        WalletDirectorySettings? directorySettings = null,
        Func<string, (IWalletStore Wallets, IAppStateStore State)>? storeFactory = null,
        BackupSettings? backupSettings = null,
        NodeMonitor.Probe? nodeProbe = null,
        IBridgeStorage? dappStorage = null,
        Func<string, IBridgeStorage>? dappStorageFactory = null,
        bool startDApps = false,
        IMultisigService? multisig = null,
        IMultisigProposalStore? proposalStore = null,
        ILedgerService? ledger = null,
        bool dappDiagnostics = false,
        Func<int>? passwordCacheMinutes = null,
        Func<string?, WalletConnectManager>? walletConnectFactory = null)
    {
        this.walletConnectFactory = walletConnectFactory ?? (_ => new WalletConnectManager(new WalletConnectStorage(null), null, null));
        this.passwordCacheMinutes = passwordCacheMinutes ?? (() => PasswordCacheSettings.Minutes());
        passphraseCache.OnChange = () => PassphraseCacheRevision++;
        this.backupSettings = backupSettings;
        var factory = chainFactory ?? (_ => chain ?? new MockChainService());
        // File-backed mode: build both stores for the configured directory.
        walletStore ??= new InMemoryWalletStore();
        stateStore ??= new InMemoryAppStateStore();
        string? directory = null;
        if (directorySettings is not null && storeFactory is not null)
        {
            directory = directorySettings.Current;
            (walletStore, stateStore) = storeFactory(directory);
        }
        this.walletDirectory = directory;
        this.directorySettings = directorySettings;
        this.storeFactory = storeFactory;
        state = stateStore.Load();
        if (state.TurnLayer2OnOnce() is { } turnedOn)
        {
            state = turnedOn;
            try { stateStore.Save(state); }
            catch (Exception e) { Trace.WriteLine($"Signet: could not save state: {e.Message}"); }
        }
        this.stateStore = stateStore;
        network = state.Resolved(Network.Named(state.NetworkName) ?? Network.Mainnet);
        this.nodeProbe = nodeProbe;
        NodeMonitor = new NodeMonitor(network, probe: nodeProbe);
        L2Monitor = new NodeMonitor(network, NodeMonitor.LayerValue.Two, nodeProbe);
        this.chainFactory = factory;
        this.chain = factory(network);
        this.keyGenerator = keyGenerator ?? new KeyGenerator();
        KeyImporter = keyImporter ?? new MockKeyImporter();
        this.walletStore = walletStore;
        this.importSource = importSource;
        multisigService = multisig ?? new MockMultisigService();
        Ledger = ledger ?? new MockLedgerService();
        this.proposalStore = proposalStore ?? (directory is not null ? new FileMultisigProposalStore(directory) : new InMemoryMultisigProposalStore());
        multisigProposals = this.proposalStore.Load();

        string? loadError = null;
        IReadOnlyList<Wallet> loaded;
        if (wallets is not null)
        {
            loaded = wallets;
        }
        else
        {
            try { loaded = walletStore.Load(); }
            catch (Exception e)
            {
                loaded = [];
                loadError = $"Could not load accounts: {e.Message}";
            }
        }
        storedWallets = loaded;
        // Restore the wallet that was showing last time, if it still exists.
        var remembered = state.SelectedWalletAlias;
        selectedWalletID = loaded.FirstOrDefault(w => w.Alias == remembered)?.Id ?? loaded.FirstOrDefault()?.Id;
        errorMessage = loadError;
        importableWalletCount = CountImportable(importSource, loaded);

        // Startup backup of the key files.
        _ = BackUp();

        this.dappStorageFactory = dappStorageFactory;
        this.dappDiagnostics = dappDiagnostics;
        startsDApps = startDApps;
        dapps = MakeDApps(dappStorage ?? (directory is not null ? dappStorageFactory?.Invoke(directory) : null) ?? new InMemoryBridgeStorage());
        if (startDApps && Wallets.Count > 0) _ = dapps.Start();
        this.walletConnect = this.walletConnectFactory(directory);
        if (startDApps) _ = StartWalletConnect(this.walletConnect);

        // A new head means balances or history may have moved; refresh (not while one is running).
        NodeMonitor.OnNewHead = level =>
        {
            if (IsLoading || SelectedWallet is null) return;
            _ = Refresh();
        };
    }

    /// <summary>
    /// Copies the wallet files to the backup directory, keeping the configured number of generations.
    /// Runs off the UI thread; results land in <c>LastBackup</c> / <c>LastBackupError</c>.
    /// </summary>
    public async Task BackUp(bool force = false)
    {
        if (backupSettings is null || WalletDirectory is not { } walletDirectory) return;
        var job = new WalletBackup(walletDirectory, backupSettings.Directory, backupSettings.Generations);
        try
        {
            var outcome = await Task.Run(() => job.Run(force: force));
            LastBackup = (DateTimeOffset.Now, outcome);
            LastBackupError = null;
        }
        catch (Exception e)
        {
            LastBackupError = e.Message;
            Trace.WriteLine($"Signet: backup failed: {e.Message}");
        }
    }

    public void SetBackupDirectory(string path)
    {
        backupSettings?.SetDirectory(path);
        OnPropertyChanged(nameof(BackupDirectory));
        OnPropertyChanged(nameof(IsUsingDefaultBackupDirectory));
        _ = BackUp();
    }

    public void SetBackupGenerations(int count)
    {
        backupSettings?.SetGenerations(count);
        OnPropertyChanged(nameof(BackupGenerations));
        _ = BackUp();
    }

    public Wallet? SelectedWallet => Wallets.FirstOrDefault(w => w.Id == SelectedWalletID) ?? Wallets.FirstOrDefault();

    /// <summary>
    /// Builds the Octez Connect storage for a wallet directory: each directory is its own dApp
    /// session (S08).
    /// </summary>
    private readonly Func<string, IBridgeStorage>? dappStorageFactory;
    private readonly bool startsDApps;
    /// <summary>Verbose dApp SDK logging for this run (<c>DeveloperSettings.DAppDiagnostics</c>, S11).</summary>
    private readonly bool dappDiagnostics;

    private DAppConnectionManager MakeDApps(IBridgeStorage storage)
    {
        // Its own bridge, reaching public endpoints only (S12), sharing the operation journal.
        var bridge = new TaquitoBridge(requirePublicEndpoints: true) { OperationJournal = TaquitoBridge.Shared.OperationJournal };
        return new DAppConnectionManager(storage, () => Wallets, SigningKeyFor, bridge, diagnostics: dappDiagnostics,
            // The block watcher runs on the chain service (the shared bridge, whose journal the
            // dApp bridge shares), never on the dApp bridge: a read that times out discards its
            // context, which must not take the Octez Connect session with it.
            confirmation: (hash, network) =>
            {
                var service = network == Network ? chain : chainFactory(network);
                return service.WaitForConfirmation(hash);
            },
            // Only a Layer 2 the user turned on in Networks is served, on the node in use there.
            layer2: () => OfferedNetworks.Select(n => Resolved(n).Layer2).OfType<Network>().ToList());
    }

    /// <summary>
    /// A directory change ends the dApp session: the old client is stopped (its waiting requests
    /// aborted) and a new manager is built on the new directory's storage, so sessions paired
    /// under one wallet can never ask about another's accounts (S08).
    /// </summary>
    private void ReplaceDApps(string directory)
    {
        var old = Dapps;
        old.Invalidate();
        var fresh = MakeDApps(dappStorageFactory?.Invoke(directory) ?? new InMemoryBridgeStorage());
        Dapps = fresh;
        var start = startsDApps && Wallets.Count > 0;
        _ = Swap();

        async Task Swap()
        {
            await old.Stop();
            if (start && ReferenceEquals(Dapps, fresh)) await fresh.Start();
        }
    }

    /// <summary>
    /// Points the app at a different wallet directory: rebuilds the stores, reloads the wallets and
    /// restores whatever that directory remembers. The choice is kept in preferences.
    /// </summary>
    public void ChangeWalletDirectory(string path)
    {
        if (storeFactory is null || directorySettings is null) return;
        var directory = PathUtility.Standardized(path);
        if (WalletDirectory is { } current && PathUtility.SamePath(directory, current)) return;
        walletDirectoryRevision = Guid.NewGuid();
        passphraseCache.ForgetAll();
        directorySettings.Set(directory);
        (walletStore, stateStore) = storeFactory(directory);
        WalletDirectory = directory;
        state = stateStore.Load();
        if (state.TurnLayer2OnOnce() is { } turnedOn) { state = turnedOn; PersistState(); }
        proposalStore = new FileMultisigProposalStore(directory);
        MultisigProposals = proposalStore.Load();

        try
        {
            Wallets = walletStore.Load();
            ErrorMessage = null;
        }
        catch (Exception e)
        {
            Wallets = [];
            ErrorMessage = $"Could not load accounts: {e.Message}";
        }
        SelectedWalletID = Wallets.FirstOrDefault(w => w.Alias == state.SelectedWalletAlias)?.Id ?? Wallets.FirstOrDefault()?.Id;
        if (Network.Named(state.NetworkName) is { } remembered) SwitchNetwork(remembered);
        ImportableWalletCount = CountImportable(importSource, Wallets);
        OnPropertyChanged(nameof(IsUsingDefaultWalletDirectory));
        ReplaceDApps(directory);
        ReplaceWalletConnect(directory);
        ClearChainData();
        _ = Refresh();
        _ = BackUp();
    }

    public bool IsUsingDefaultWalletDirectory =>
        directorySettings is null || WalletDirectory is null || PathUtility.SamePath(WalletDirectory, directorySettings.DefaultDirectory);

    public string? DefaultWalletDirectory => directorySettings?.DefaultDirectory;

    private sealed class Snapshot
    {
        public TezBalance? TezBalance;
        public List<AssetBalance> Assets = [];
        public Portfolio Portfolio = Portfolio.Empty;
        public IReadOnlyList<string> Domains = [];
        public IReadOnlyList<TezosTransaction> Transactions = [];
        public DelegateInfo? DelegateInfo;
        public ShieldedSnapshot? Shielded;
        public bool NotOnChain;
        public string? Error;
    }

    /// <summary>
    /// Loads the dashboard for the selected account. Everything is fetched into a local snapshot
    /// through the chain service captured at the start, and published in one step only if the
    /// account, network, directory and refresh generation are still the ones it was started for;
    /// a slow reply from a previous context can never land on the screen (S16). Two refreshes of
    /// the same context may both publish: both describe the same account on the same chain.
    /// </summary>
    public async Task Refresh()
    {
        if (CurrentContext is not { } mine)
        {
            ClearChainData();
            return;
        }
        _ = RefreshDomainList();
        var chain = this.chain;
        var address = mine.Address;
        if (mine.Network.CanShield) await AdoptLegacyShieldedWallet();
        if (CurrentContext != mine) return;
        var shieldedStore = mine.Network.CanShield ? ShieldedStoreFor(mine.Network.Chain) : null;
        var shieldedRollup = mine.Network.Shielded is { } shieldedConfig ? shieldedRollupFactory(shieldedConfig) : null;
        IsLoading = true;
        ErrorMessage = null;
        // Which accounts are Etherlink voting keys is checked beside this account's load and
        // apart from it, so a failing balance or history read cannot hide Governance.
        var votingKeys = CheckEtherlinkVotingKeys();
        var evmAlias = RefreshLinkedEVMAddress();

        var snapshot = new Snapshot();
        // Every load starts at once, as upstream's `async let`s do; one that throws before it
        // returns a task fails like one that throws later.
        static Task<T> Start<T>(Func<Task<T>> load)
        {
            try { return load(); }
            catch (Exception e) { return Task.FromException<T>(e); }
        }
        var tez = Start(() => chain.TezBalanceFor(address));
        var holdings = Start(() => chain.PortfolioFor(address));
        var names = Start(() => chain.DomainsFor(address));
        var history = Start(() => chain.RecentTransactionsFor(address, RecentTransactionLimit));
        var delegation = Start(() => chain.DelegateInfoFor(address));
        var etherlink = EtherlinkRow(address, mine.Network, chain);
        var layer2 = Layer2Chain;
        var etherlinkHistory = EtherlinkHistory(address, mine.Network, layer2, RecentTransactionLimit);
        var etherlinkHoldings = EtherlinkPortfolio(address, mine.Network, layer2);
        var shielded = ShieldedSnapshotFor(address, mine.Network, shieldedStore, shieldedRollup, shieldedBridge);
        try
        {
            var tezBalance = await tez;
            snapshot.TezBalance = tezBalance;
            snapshot.Assets = [new AssetBalance("tez", new AssetBalance.AssetKind.Tez(), "Tezos", "tz", tezBalance.Total) { Details = tezBalance.Breakdown }];
            if (await etherlink is { } row) snapshot.Assets.Add(row);
            if (await shielded is { } shieldedSnapshot)
            {
                snapshot.Assets.Add(shieldedSnapshot.Row);
                snapshot.Shielded = shieldedSnapshot;
            }
            try { snapshot.Portfolio = await holdings; }
            catch (Exception) { snapshot.Portfolio = new Portfolio([], [], new Portfolio.PortfolioState.Unavailable("Could not read the account's tokens.")); }
            snapshot.Portfolio = snapshot.Portfolio.Adding(await etherlinkHoldings);
            snapshot.Domains = await names;
            snapshot.Transactions = MergedHistory(RecentTransactionLimit, await history, await etherlinkHistory);
            try { snapshot.DelegateInfo = await delegation; } catch (Exception) { }
        }
        catch (ChainError.AccountNotOnChain)
        {
            // Not on layer 1: no balance rows at all, the Etherlink one included.
            snapshot.NotOnChain = true;
            try { snapshot.Portfolio = await holdings; } catch (Exception) { }
            try { snapshot.Domains = await names; } catch (Exception) { }
        }
        catch (Exception e)
        {
            snapshot.Error = e.Message;
        }
        Observe(holdings, names, history, delegation, etherlink, etherlinkHistory, etherlinkHoldings, shielded);
        await votingKeys;
        await evmAlias;

        // Publish only into the context the load was started for.
        if (CurrentContext != mine) return;
        IsLoading = false;
        if (snapshot.Error is { } error)
        {
            ErrorMessage = error;
            return;
        }
        // Windows-only: publish a list only when its contents changed. SwiftUI diffs what it is
        // given, so upstream assigns freely; here every change notification rebuilds rows and
        // reloads their pictures, and a refresh runs on every new block (the dashboard flickered).
        // Records compare by content (NFT, AssetBalance and BakerRecord include their lists).
        TezBalance = snapshot.TezBalance;
        if (!Assets.SequenceEqual(snapshot.Assets)) Assets = snapshot.Assets;
        if (snapshot.Shielded is { } shieldedNow)
        {
            ShieldedWallet = shieldedNow.Wallet;
            ShieldedPools = shieldedNow.Pools;
            ShieldedWithdrawals = shieldedNow.Withdrawals;
            ShieldedTransfers = shieldedNow.Transfers;
        }
        PortfolioState = snapshot.Portfolio.State;
        // An unavailable indexer keeps the last known lists (they are from this same context).
        if (snapshot.Portfolio.State is not Portfolio.PortfolioState.Unavailable)
        {
            if (!Tokens.SequenceEqual(snapshot.Portfolio.Tokens)) Tokens = snapshot.Portfolio.Tokens;
            if (!Nfts.SequenceEqual(snapshot.Portfolio.Nfts)) Nfts = snapshot.Portfolio.Nfts;
        }
        if (!Domains.SequenceEqual(snapshot.Domains)) Domains = snapshot.Domains;
        if (!Transactions.SequenceEqual(snapshot.Transactions)) Transactions = snapshot.Transactions;
        DelegateInfo = snapshot.DelegateInfo;
        AccountNotOnChain = snapshot.NotOnChain;
    }

    /// <summary>
    /// Finds which of our signing accounts are some baker's Etherlink voting key, unless that was
    /// already found for this network, these settings and these accounts. Off with Layer 2 off.
    /// A lookup that fails leaves the context unchecked, so the next refresh tries again.
    /// </summary>
    public async Task CheckEtherlinkVotingKeys()
    {
        var network = Network;
        var candidates = Wallets.Where(w => w.KeyKind.CanSign() && w.Address.IsValidAccount && !w.Address.IsContract).Select(w => w.Address).Distinct().ToList();
        var contracts = network.EtherlinkGovernanceProcesses.Select(p => network.EtherlinkGovernanceContracts.Get(p)).OfType<Address>().ToList();
        var context = string.Join("|", new[] { network.Name, network.RpcURL.AbsoluteString(), network.CanGovernEtherlink.ToString(), network.EtherlinkVotingContract?.Value ?? "-" }
            .Concat(contracts.Select(c => c.Value)).Concat(candidates.Select(a => a.Value).Order(StringComparer.Ordinal)));
        if (context == etherlinkVotingKeysContext) return;
        if (!network.CanGovernEtherlink || candidates.Count == 0)
        {
            EtherlinkVotingKeys = new Dictionary<Address, IReadOnlyList<Address>>();
            etherlinkVotingKeysContext = context;
            return;
        }
        etherlinkVotingKeysContext = context;  // one check at a time for this context
        var chain = this.chain;
        var voting = network.EtherlinkVotingContract;
        async Task<(Address Address, IReadOnlyList<Address>? Bakers)> Lookup(Address address)
        {
            var bakers = new List<Address>();
            foreach (var contract in contracts)
            {
                IReadOnlyList<Address> list;
                try { list = await chain.EtherlinkVotingRightsFor(address, contract, voting); }
                catch (Exception) { return (address, null); }
                foreach (var baker in list) if (!bakers.Contains(baker)) bakers.Add(baker);
            }
            return (address, bakers);
        }
        var found = await Task.WhenAll(candidates.Select(Lookup));
        if (etherlinkVotingKeysContext != context) return;
        EtherlinkVotingKeys = found.Where(f => f.Bakers is { Count: > 0 }).ToDictionary(f => f.Address, f => f.Bakers!);
        // Try again on the next refresh if any account could not be looked up.
        if (found.Any(f => f.Bakers is null)) etherlinkVotingKeysContext = null;
    }

    /// <summary>
    /// The Etherlink row of the dashboard: only on networks with Etherlink on and for keys the
    /// rollup accepts. An unreachable Etherlink node blanks this row alone, never the dashboard.
    /// </summary>
    private static async Task<AssetBalance?> EtherlinkRow(Address address, Network network, IChainService chain)
    {
        if (!network.HasL2 || !address.IsUsableOnEtherlink) return null;
        try
        {
            return new AssetBalance("etherlink", new AssetBalance.AssetKind.Etherlink(), network.L2Name, "tz", await chain.EtherlinkBalanceFor(address));
        }
        catch (Exception e)
        {
            return new AssetBalance("etherlink", new AssetBalance.AssetKind.Etherlink(), network.L2Name, "tz", 0) { Unavailable = $"{network.L2Name} balance unavailable: {e.Message}" };
        }
    }

    /// <summary>Marks the loads a refresh gave up on as observed, so their failures never surface as unobserved exceptions.</summary>
    private static void Observe(params Task[] tasks)
    {
        foreach (var task in tasks) _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    public void Select(Wallet wallet)
    {
        if (wallet.Id == SelectedWalletID) return;
        SelectedWalletID = wallet.Id;
        RememberSelection();
        CancelFaucetRequest();
        ClearChainData();
        _ = Refresh();
    }

    public const int MinimumPassphraseLength = 8;

    /// <summary>A default alias that is not already taken: "My Account", then "My Account 2", "My Account 3", …</summary>
    public string SuggestedAlias(string @base = "My Account")
    {
        var taken = Wallets.Select(w => w.Alias.ToLowerInvariant()).ToHashSet();
        if (!taken.Contains(@base.ToLowerInvariant())) return @base;
        var n = 2;
        while (taken.Contains($"{@base} {n}".ToLowerInvariant())) n++;
        return $"{@base} {n}";
    }

    /// <summary>
    /// Generates a key for <c>scheme</c>, writes it to the store (encrypted with <c>passphrase</c> when given),
    /// and adds and selects the new wallet.
    /// </summary>
    public async Task CreateWallet(string alias, AddressScheme scheme, string? passphrase = null)
    {
        var name = alias.Trim();
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);
        if (!scheme.IsSupported()) throw new WalletError.UnsupportedScheme(scheme);

        IsCreatingWallet = true;
        try
        {
            if (passphrase is not null && passphrase.Length < MinimumPassphraseLength) throw new WalletError.PassphraseTooShort();
            var material = await keyGenerator.Generate(scheme);
            var secretKey = material.SecretKey;
            var kind = KeyKind.Unencrypted;
            if (passphrase is not null)
            {
                secretKey = await keyGenerator.Encrypt(material.SecretKey, passphrase);
                kind = KeyKind.Encrypted;
            }
            var wallet = new Wallet(name, new Address(material.Address), scheme, material.PublicKey, kind);
            walletStore.AddWithSecretKey(wallet, secretKey);
            Wallets = TryLoad() ?? [.. Wallets, wallet];
            Select(wallet);
            await BackUp();
        }
        finally
        {
            IsCreatingWallet = false;
        }
    }

    private IReadOnlyList<Wallet>? TryLoad()
    {
        try { return walletStore.Load(); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Removes the selected account from the key store (secret key included). Encrypted keys must
    /// be unlocked with <c>passphrase</c> first, so a key cannot be thrown away by someone who does not
    /// know its password. Earlier backups keep their copies.
    /// </summary>
    public async Task ForgetSelectedWallet(string? passphrase)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        if (wallet.IsSessionOnly)
        {
            await ForgetSessionWallet(wallet, passphrase);
            return;
        }
        var revision = walletDirectoryRevision;
        var store = walletStore;
        var snapshot = store.RemovalSnapshot(wallet);
        if (wallet.KeyKind == KeyKind.Encrypted)
        {
            if (string.IsNullOrEmpty(passphrase)) throw new SendViewModel.SendError.PassphraseRequired();
            if (snapshot.SecretKey is not { } stored) throw new SendViewModel.SendError.NoSecretKey();
            await KeyImporter.Decrypt(stored, passphrase);
        }
        // Even switching away and back invalidates approval. The captured store checks all account
        // entries against the password-verified snapshot under the same lock as deletion.
        if (walletDirectoryRevision != revision) throw new WalletError.DirectoryChanged();
        store.Remove(wallet, snapshot);
        passphraseCache.Forget(wallet.Address);
        try { Wallets = store.Load(); }
        catch (Exception) { Wallets = Wallets.Where(w => w.Id != wallet.Id).ToList(); }
        SelectAfterRemoval();
        await BackUp();
    }

    /// <summary>
    /// Drops a session-only key: wiped from memory now (it was never on disk). An encrypted one
    /// is opened first, as for a stored key, so the password proves the owner is asking. The
    /// entry is pinned before the password check and only that exact entry is removed after it
    /// (S07): a rename, replacement or re-import under the same alias in the meantime means
    /// nothing is removed.
    /// </summary>
    private async Task ForgetSessionWallet(Wallet wallet, string? passphrase)
    {
        var snapshot = sessionKeys.RemovalSnapshotFor(wallet) ?? throw new SendViewModel.SendError.NoSecretKey();
        if (wallet.KeyKind == KeyKind.Encrypted)
        {
            if (string.IsNullOrEmpty(passphrase)) throw new SendViewModel.SendError.PassphraseRequired();
            await KeyImporter.Decrypt(snapshot.SecretKey, passphrase);
        }
        sessionKeys.Remove(snapshot);
        passphraseCache.Forget(snapshot.Wallet.Address);
        SessionWallets = sessionKeys.Wallets;
        SelectAfterRemoval();
    }

    private void SelectAfterRemoval()
    {
        if (Wallets.FirstOrDefault() is { } next)
        {
            Select(next);
        }
        else
        {
            SelectedWalletID = null;
            RememberSelection();
            Domains = []; Assets = []; Tokens = []; Nfts = []; Transactions = []; DelegateInfo = null; TezBalance = null;
        }
    }

    /// <summary>What Export puts on screen: the clear key, and the encrypted form when that is how it is stored.</summary>
    public sealed record ExportedKey(string Clear, string? Encrypted)
    {
        private bool PrintMembers(System.Text.StringBuilder builder) => false;
    }

    /// <summary>
    /// The selected account's secret key. Encrypted keys are opened with <c>passphrase</c>; a wrong one
    /// surfaces as <c>ChainError.WrongPassphrase</c>.
    /// </summary>
    public async Task<ExportedKey> ExportSecretKey(string? passphrase)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        if (SoftwareSecret(wallet) is not { } stored) throw new SendViewModel.SendError.NoSecretKey();
        switch (wallet.KeyKind)
        {
            case KeyKind.Unencrypted:
                return new ExportedKey(stored, null);
            case KeyKind.Encrypted:
                if (string.IsNullOrEmpty(passphrase)) throw new SendViewModel.SendError.PassphraseRequired();
                return new ExportedKey(await KeyImporter.Decrypt(stored, passphrase), stored);
            default:
                throw new SendViewModel.SendError.NoSecretKey();
        }
    }

    /// <summary>
    /// Adds an account from key material obtained elsewhere (a pasted key or a recovery phrase).
    /// Stores it clear, or encrypted with <c>storePassphrase</c>; an already-encrypted key is kept as is.
    /// With <c>keepForSession</c> the key is a paper key for this run only: held in memory (encrypted
    /// there too when a password is given), never written to the directory or a backup, and gone
    /// when Signet quits.
    /// </summary>
    public async Task ImportAccount(string alias, KeyMaterial material, bool alreadyEncrypted = false, string? storePassphrase = null, bool keepForSession = false)
    {
        var name = alias.Trim();
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        RequireFree(name, material.Address);

        var secretKey = material.SecretKey;
        var kind = alreadyEncrypted ? KeyKind.Encrypted : KeyKind.Unencrypted;
        if (!alreadyEncrypted && storePassphrase is not null)
        {
            if (storePassphrase.Length < MinimumPassphraseLength) throw new WalletError.PassphraseTooShort();
            secretKey = await keyGenerator.Encrypt(material.SecretKey, storePassphrase);
            kind = KeyKind.Encrypted;
        }
        // Another import or a rename may have taken the name or address during the encryption.
        RequireFree(name, material.Address);
        var wallet = new Wallet(name, new Address(material.Address), material.Scheme, material.PublicKey, kind);
        if (keepForSession)
        {
            wallet = wallet with { IsSessionOnly = true };
            sessionKeys.Add(wallet, secretKey);
            SessionWallets = sessionKeys.Wallets;
            Select(wallet);
            return;
        }
        walletStore.AddWithSecretKey(wallet, secretKey);
        Wallets = TryLoad() ?? [.. Wallets, wallet];
        Select(wallet);
        await BackUp();
    }

    /// <summary>Remember key is for the selected account only while its key would be forgotten at quit.</summary>
    public bool CanRememberSelectedKey => SelectedWallet?.IsSessionOnly == true;

    /// <summary>
    /// Moves the selected session-only key into the wallet directory, so it is kept like any
    /// other account (and backed up). An encrypted key is written as it is held; a clear one
    /// can be encrypted with <c>storePassphrase</c> on the way. The entry is pinned first and
    /// removed from memory only if it is unchanged after the encryption wait (S07); if the
    /// directory then refuses it, the key goes back into memory and nothing is lost.
    /// </summary>
    public async Task RememberSelectedWallet(string? storePassphrase = null)
    {
        if (SelectedWallet is not { IsSessionOnly: true } wallet) throw new WalletError.EmptyAlias();
        var snapshot = sessionKeys.RemovalSnapshotFor(wallet) ?? throw new SendViewModel.SendError.NoSecretKey();
        var revision = walletDirectoryRevision;
        var secretKey = snapshot.SecretKey;
        var stored = snapshot.Wallet with { IsSessionOnly = false };
        if (stored.KeyKind == KeyKind.Unencrypted && !string.IsNullOrEmpty(storePassphrase))
        {
            if (storePassphrase.Length < MinimumPassphraseLength) throw new WalletError.PassphraseTooShort();
            secretKey = await keyGenerator.Encrypt(secretKey, storePassphrase);
            stored = stored with { KeyKind = KeyKind.Encrypted };
        }
        if (walletDirectoryRevision != revision) throw new WalletError.DirectoryChanged();
        // Against the directory as it is now, not the list loaded earlier: another program may
        // have written to it since.
        var onDisk = walletStore.Load();
        if (onDisk.Any(w => w.Alias == stored.Alias)) throw new WalletError.AliasExists(stored.Alias);
        if (onDisk.FirstOrDefault(w => w.Address == stored.Address) is { } taken) throw new WalletError.AddressExists(taken.Alias);
        sessionKeys.Remove(snapshot);
        try
        {
            walletStore.AddWithSecretKey(stored, secretKey);
        }
        catch
        {
            try { sessionKeys.Add(snapshot.Wallet, snapshot.SecretKey); } catch (SessionKeyStore.StoreError) { }
            SessionWallets = sessionKeys.Wallets;
            throw;
        }
        SessionWallets = sessionKeys.Wallets;
        Wallets = TryLoad() ?? [.. Wallets, stored];
        Select(Wallets.FirstOrDefault(w => w.Alias == stored.Alias) ?? stored);
        await BackUp();
    }

    /// <summary>Aliases and addresses are unique across stored, session-only and watch-only accounts.</summary>
    private void RequireFree(string alias, string address)
    {
        if (Wallets.Any(w => w.Alias == alias)) throw new WalletError.AliasExists(alias);
        if (Wallets.FirstOrDefault(w => w.Address.Value == address) is { } existing) throw new WalletError.AddressExists(existing.Alias);
    }

    /// <summary>Copies wallets from the octez-client directory into Signet's own. Returns how many were added.</summary>
    public int ImportFromOctezClient()
    {
        if (importSource is null) return 0;
        var added = walletStore.ImportWallets(importSource);
        Wallets = walletStore.Load();
        if (SelectedWallet is null) SelectedWalletID = Wallets.FirstOrDefault()?.Id;
        else OnPropertyChanged(nameof(SelectedWallet));
        ImportableWalletCount = CountImportable(importSource, Wallets);
        _ = Refresh();
        return added;
    }

    /// <summary>Aliases in <c>source</c> that are not already in <c>existing</c>.</summary>
    private static int CountImportable(string? source, IReadOnlyList<Wallet> existing)
    {
        if (source is null) return 0;
        var store = new TezosClientStore(source);
        if (!store.HasWallets) return 0;
        IReadOnlyList<Wallet> candidates;
        try { candidates = store.Load(); }
        catch (Exception) { return 0; }
        var known = existing.Select(w => w.Alias).ToHashSet();
        return candidates.Count(c => !known.Contains(c.Alias));
    }

    /// <summary>Adds an address book entry: an alias for an address we hold no key for.</summary>
    public async Task AddWatchOnlyWallet(string alias, string rawAddress)
    {
        var name = alias.Trim();
        var address = new Address(rawAddress.Trim());
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        if (!address.IsValidAccount) throw new WalletError.InvalidAddress();
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);
        if (Wallets.FirstOrDefault(w => w.Address == address) is { } existing) throw new WalletError.AddressExists(existing.Alias);

        var wallet = new Wallet(name, address, keyKind: KeyKind.None);
        walletStore.AddWatchOnly(wallet);
        Wallets = TryLoad() ?? [.. Wallets, wallet];
        Select(wallet);
        await BackUp();
    }

    /// <summary>
    /// Asks the current testnet's faucet to fund the selected address, then polls until the
    /// account appears on chain. The work runs in a cancellable task (S21): selecting another
    /// account or calling <c>CancelFaucetRequest</c> stops the proof of work.
    /// </summary>
    public async Task RequestTestTez(double amount = FaucetAmountTez)
    {
        if (SelectedWallet is not { } wallet || FaucetService.For(Network) is not { } service) return;
        faucetTask?.Cancel();
        var cancel = new CancellationTokenSource();
        faucetTask = cancel;
        var address = wallet.Address;
        Faucet = new FaucetStatus.Solving(0, 1);
        var ui = SynchronizationContext.Current;
        try
        {
            // Solving runs off the UI thread; cancelling stops the requests and the proof of work
            // itself, not just the wait for them (S21).
            var worker = Task.Run(() => service.RequestTez(address, amount, (done, total) =>
            {
                void Report() { if (!cancel.IsCancellationRequested && Faucet is FaucetStatus.Solving) Faucet = new FaucetStatus.Solving(done, total); }
                if (ui is null) Report(); else ui.Post(_ => Report(), null);
            }, cancel.Token), cancel.Token);
            var hash = await worker.WaitAsync(cancel.Token);
            if (cancel.IsCancellationRequested) return;
            Faucet = new FaucetStatus.Sent(hash);
            // The faucet's transfer needs a block; refresh until the balance moves (or give up quietly).
            var before = TezBalance?.Spendable ?? 0;
            for (var i = 0; i < 12 && SelectedWallet?.Address == address && !cancel.IsCancellationRequested; i++)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), cancel.Token); } catch (TaskCanceledException) { return; }
                await Refresh();
                if (!AccountNotOnChain && (TezBalance?.Spendable ?? 0) > before) { Faucet = new FaucetStatus.Received(hash); break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!cancel.IsCancellationRequested) Faucet = new FaucetStatus.Failed(e.Message);
        }
        finally
        {
            if (faucetTask == cancel) faucetTask = null;
        }
    }

    /// <summary>Stops a faucet request in flight and clears its status.</summary>
    public void CancelFaucetRequest()
    {
        faucetTask?.Cancel();
        faucetTask = null;
        Faucet = new FaucetStatus.Idle();
    }

    /// <summary>
    /// Runs a staking-family operation for the selected wallet with the limits of the estimate
    /// the user approved (S14) and waits one block on the chain service the operation went
    /// through (S16). Returns the operation hash and the block it landed in, then refreshes.
    /// </summary>
    public async Task<(string Hash, int Level)> PerformStaking(StakingOperation operation, OperationLimits? limits, string? passphrase)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        if (limits is null) throw new WalletError.NotEstimated();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var chain = this.chain;
        var sent = await chain.PerformStaking(operation, wallet, signer, limits);
        int level;
        try { level = await chain.WaitForConfirmation(sent.Hash); }
        catch (Exception) when (!sent.Injected) { throw new WalletError.OutcomeUnknown(sent.Hash); }
        await RefreshAfterOperation();
        return (sent.Hash, level);
    }

    /// <summary>
    /// Refreshes now and again a little later: the node confirms a block before the indexer has it,
    /// so history fetched immediately after an operation often misses it.
    /// </summary>
    public async Task RefreshAfterOperation()
    {
        await Refresh();
        _ = Later();
        async Task Later()
        {
            foreach (var delay in new[] { 6, 15 })
            {
                await Task.Delay(TimeSpan.FromSeconds(delay));
                await Refresh();
            }
        }
    }

    // Etherlink bridge (0.9.1)

    /// <summary>The Bridge item: Layer 2 on with a known bridge, and a tz1 to tz3 account we can sign for.</summary>
    public bool CanBridge => Network.CanDepositToL2 && SelectedWallet is { } wallet && wallet.Address.IsUsableOnEtherlink && wallet.KeyKind.CanSign();

    /// <summary>
    /// What a deposit estimate was made for (S31): the account, the whole network (node and
    /// Layer 2 settings included) and the directory the key comes from. The estimate is only
    /// good for carrying out a deposit in exactly this context.
    /// </summary>
    public sealed record BridgeContextInfo(Wallet Wallet, Network Network, Guid DirectoryRevision, Guid Generation);

    /// <summary>The context a deposit would run in right now; <c>null</c> when nothing is selected.</summary>
    public BridgeContextInfo? BridgeContext =>
        SelectedWallet is { } wallet ? new BridgeContextInfo(wallet, Network, walletDirectoryRevision, operationGeneration) : null;

    /// <summary>
    /// The context an operation from <c>wallet</c> would run in right now, for sheets whose source
    /// account need not be the selected one (Move assets).
    /// </summary>
    public BridgeContextInfo OperationContextFor(Wallet wallet) => new(wallet, Network, walletDirectoryRevision, operationGeneration);

    /// <summary>A deposit estimate together with the context it is valid for.</summary>
    /// <param name="IsWithdrawal">Etherlink → Tezos; a deposit's estimate is never good for a withdrawal or the other way round.</param>
    public sealed record BridgeEstimate(TransferEstimate Estimate, BridgeContextInfo Context, decimal Amount, bool IsWithdrawal = false);

    public async Task<BridgeEstimate> EstimateBridgeDeposit(decimal amount)
    {
        if (SelectedWallet is not { } wallet || BridgeContext is not { } context) throw new WalletError.EmptyAlias();
        if (amount <= 0 || !Mutez.IsValid(Mutez.FromTez(amount))) throw new SendViewModel.SendError.InvalidAmount();
        var chain = this.chain;
        var estimate = await chain.EstimateEtherlinkDeposit(wallet, amount);
        // The account, network, node or directory may have changed while the node was asked.
        if (BridgeContext != context) throw new WalletError.ContextChanged();
        return new BridgeEstimate(estimate, context, amount);
    }

    /// <summary>
    /// Moves <c>amount</c> tez from the selected account on layer 1 to the same account on Etherlink,
    /// with the approved limits (S14), and waits for the layer 1 block. The rollup credits the
    /// account on its own shortly after. The estimate must have been made in the context the
    /// deposit runs in now (S31): a different account, network, node or directory refuses it.
    /// </summary>
    public async Task<(string Hash, int Level)> BridgeToEtherlink(decimal amount, BridgeEstimate? approved, string? passphrase)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        if (approved?.Estimate.Limits is not { } limits) throw new WalletError.NotEstimated();
        if (approved.Context != BridgeContext || approved.IsWithdrawal) throw new WalletError.ContextChanged();
        if (!CanBridge) throw new ChainError.NoEtherlinkBridge();
        if (amount <= 0 || !Mutez.IsValid(Mutez.FromTez(amount))) throw new SendViewModel.SendError.InvalidAmount();
        if (amount != approved.Amount) throw new WalletError.ContextChanged();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var chain = this.chain;
        var sent = await chain.SendEtherlinkDeposit(wallet, signer, amount, limits);
        int level;
        try { level = await chain.WaitForConfirmation(sent.Hash); }
        catch (Exception) when (!sent.Injected) { throw new WalletError.OutcomeUnknown(sent.Hash); }
        await RefreshAfterOperation();
        return (sent.Hash, level);
    }

    // Etherlink withdrawals

    /// <summary>Whether the selected account can withdraw from Etherlink to Tezos: the Bridge rules and a Layer 2 service.</summary>
    public bool CanWithdrawFromEtherlink => CanBridge && Layer2Chain is not null;

    public async Task<BridgeEstimate> EstimateBridgeWithdrawal(decimal amount)
    {
        if (SelectedWallet is not { } wallet || BridgeContext is not { } context) throw new WalletError.EmptyAlias();
        if (!CanBridge || Layer2Chain is not { } chain) throw new ChainError.NoEtherlinkBridge();
        if (amount <= 0 || !Mutez.IsValid(Mutez.FromTez(amount))) throw new SendViewModel.SendError.InvalidAmount();
        var estimate = await chain.EstimateEtherlinkWithdrawal(wallet, amount);
        if (BridgeContext != context) throw new WalletError.ContextChanged();
        return new BridgeEstimate(estimate, context, amount, IsWithdrawal: true);
    }

    /// <summary>
    /// Withdraws <c>amount</c> tez from the selected account on Etherlink to the same account on
    /// Tezos with the approved limits (S14), and waits for the Etherlink block. The tez reach
    /// layer 1 when the rollup's commitment is cemented (about two weeks) and its outbox message
    /// is executed. Bound to the context the estimate was made in (S31).
    /// </summary>
    public async Task<(string Hash, int Level)> BridgeToTezos(decimal amount, BridgeEstimate? approved, string? passphrase)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        if (approved is not { IsWithdrawal: true, Estimate.Limits: { } limits }) throw new WalletError.NotEstimated();
        if (approved.Context != BridgeContext) throw new WalletError.ContextChanged();
        if (!CanBridge || Layer2Chain is not { } chain) throw new ChainError.NoEtherlinkBridge();
        if (amount <= 0 || !Mutez.IsValid(Mutez.FromTez(amount)) || amount != approved.Amount) throw new WalletError.ContextChanged();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var sent = await chain.SendEtherlinkWithdrawal(wallet, signer, amount, limits);
        int level;
        try { level = await chain.WaitForConfirmation(sent.Hash); }
        catch (Exception) when (!sent.Injected) { throw new WalletError.OutcomeUnknown(sent.Hash); }
        await RefreshAfterOperation();
        return (sent.Hash, level);
    }

    // Etherlink alias (0.9.3)

    /// <summary>
    /// Whether the selected account's EVM-side address exists on Etherlink yet, asked of the
    /// Layer 2 node; <c>null</c> when Layer 2 is off or the key is not usable on the rollup.
    /// </summary>
    public async Task<EtherlinkAliasStatus?> EtherlinkAliasStatusForSelected()
    {
        if (SelectedWallet is not { } wallet || !wallet.Address.IsUsableOnEtherlink || Layer2Chain is not { } chain) return null;
        return await chain.EtherlinkAliasStatusFor(wallet.Address);
    }

    /// <summary>
    /// The fee for linking the selected account to its EVM alias (a no-op gateway call on the
    /// Michelson interface, S14: the estimate's limits are what the link is sent with).
    /// </summary>
    public Task<TransferEstimate> EstimateEtherlinkLink()
    {
        if (SelectedWallet is not { } wallet || Layer2Chain is not { } chain) throw new ChainError.NoEtherlinkNode();
        return EstimateEtherlinkLinkFor(wallet, chain);
    }

    /// <summary>The same for any account of ours on any Layer 2 service (WalletConnect sessions pick both).</summary>
    public Task<TransferEstimate> EstimateEtherlinkLinkFor(Wallet wallet, IChainService chain)
    {
        if (!wallet.Address.IsUsableOnEtherlink || !wallet.KeyKind.CanSign()) throw new SendViewModel.SendError.NoSecretKey();
        return chain.EstimateEtherlinkLink(wallet);
    }

    /// <summary>
    /// Links the selected account to its EVM alias: sends the gateway no-op from the account on
    /// the Layer 2 node with the approved <c>limits</c> and waits for the rollup block, after which
    /// <c>EtherlinkAliasStatusForSelected</c> reports it linked. The account pays the fee on Etherlink, so it
    /// needs a little tez there first (the Bridge sheet moves some).
    /// </summary>
    public Task<(string Hash, int Level)> LinkToEtherlink(OperationLimits? limits, string? passphrase)
    {
        if (SelectedWallet is not { } wallet || Layer2Chain is not { } chain) throw new ChainError.NoEtherlinkNode();
        return LinkToEtherlink(wallet, chain, limits, passphrase);
    }

    /// <summary>The same for any account of ours on any Layer 2 service.</summary>
    public async Task<(string Hash, int Level)> LinkToEtherlink(Wallet wallet, IChainService chain, OperationLimits? limits, string? passphrase)
    {
        if (limits is null) throw new WalletError.NotEstimated();
        if (!wallet.Address.IsUsableOnEtherlink) throw new SendViewModel.SendError.NoSecretKey();
        // Never link on a kernel older than Etherlink 8.0: it would make the old alias, which
        // stops being the account's at the upgrade.
        if (await chain.EtherlinkAliasStatusFor(wallet.Address) is EtherlinkAliasStatus.AwaitingUpgrade) throw new ChainError.EtherlinkAliasNotUpgraded();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var sent = await chain.SendEtherlinkLink(wallet, signer, limits);
        int level;
        try { level = await chain.WaitForConfirmation(sent.Hash); }
        catch (Exception) when (!sent.Injected) { throw new WalletError.OutcomeUnknown(sent.Hash); }
        await RefreshAfterOperation();
        return (sent.Hash, level);
    }

    /// <summary>Fee estimate for a staking-family operation from the selected wallet.</summary>
    public Task<TransferEstimate> EstimateStaking(StakingOperation operation) =>
        SelectedWallet is { } wallet ? chain.EstimateStaking(operation, wallet) : throw new WalletError.EmptyAlias();

    /// <summary>
    /// The buy widget for the selected account at <c>provider</c>. With a key we can sign for, the
    /// address is pre-validated (a signed per-provider message) so the user has nothing to prove in
    /// the widget; otherwise the address is only pre-filled.
    /// </summary>
    public async Task<Uri> BuyURL(BuyProvider provider, string fiat, string? passphrase, bool embedded = true, bool dark = false)
    {
        var wallet = SelectedWallet ?? throw new WalletError.EmptyAlias();
        var code = MtPelerin.RandomCode();
        SignedPayload? proof = null;
        // Windows ahead of upstream: a key that cannot sign messages (AirGap Vault) leaves the check to the widget, as the sheet says.
        if (provider.OwnershipPayload(code) is { } payload && wallet.KeyKind.SignsMessages() && SigningKeyFor(wallet, passphrase) is { } signer)
            proof = await chain.SignPayload(signer, payload);
        return provider.BuyURL(wallet.Address, fiat, code, proof, embedded, dark);
    }

    public Task<GovernanceInfo> GovernanceInfoForSelected() =>
        SelectedWallet is { } wallet ? chain.GovernanceInfoFor(wallet.Address) : throw new WalletError.EmptyAlias();

    // ---- Etherlink governance --------------------------------------------------------------------

    /// <summary>The contract governing <c>process</c> on the current network, if Layer 2 is on and one is set.</summary>
    public Address? EtherlinkGovernanceContract(EtherlinkGovernance.Process process) =>
        Network.CanGovernEtherlink ? Network.EtherlinkGovernanceContracts.Get(process) : null;

    /// <summary>The current period of <c>process</c> and where the selected account stands in it.</summary>
    public async Task<EtherlinkGovernance.State> EtherlinkGovernanceState(EtherlinkGovernance.Process process)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        if (EtherlinkGovernanceContract(process) is not { } contract) throw new ChainError.NoEtherlinkNode();
        return await chain.EtherlinkGovernanceState(contract, wallet.Address);
    }

    /// <summary>
    /// A governance call's estimate together with the context it was made in (S31): the exact
    /// contract and operation, the account, network and directory.
    /// </summary>
    public sealed record EtherlinkGovernanceEstimate(TransferEstimate Estimate, Address Contract, EtherlinkGovernance.Operation Operation, BridgeContextInfo Context);

    public async Task<EtherlinkGovernanceEstimate> EstimateEtherlinkGovernance(EtherlinkGovernance.Operation operation, EtherlinkGovernance.Process process)
    {
        if (SelectedWallet is not { } wallet || BridgeContext is not { } context) throw new WalletError.EmptyAlias();
        if (EtherlinkGovernanceContract(process) is not { } contract) throw new ChainError.NoEtherlinkNode();
        if (operation.KernelHash is { } hash && !EtherlinkGovernance.IsKernelHash(hash)) throw new WalletError.InvalidKernelHash();
        var chain = this.chain;
        var estimate = await chain.EstimateEtherlinkGovernance(operation, contract, wallet);
        if (BridgeContext != context) throw new WalletError.ContextChanged();
        return new EtherlinkGovernanceEstimate(estimate, contract, operation, context);
    }

    /// <summary>
    /// Sends the approved governance call with its approved limits (S14) and waits for its block.
    /// The estimate must have been made for this operation in the context it runs in now (S31).
    /// </summary>
    public async Task<(string Hash, int Level)> PerformEtherlinkGovernance(EtherlinkGovernance.Operation operation, EtherlinkGovernance.Process process,
                                                                          EtherlinkGovernanceEstimate? approved, string? passphrase)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        if (approved?.Estimate.Limits is not { } limits) throw new WalletError.NotEstimated();
        if (EtherlinkGovernanceContract(process) is not { } contract || approved.Contract != contract || approved.Operation != operation || approved.Context != BridgeContext)
            throw new WalletError.ContextChanged();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var chain = this.chain;
        var sent = await chain.SendEtherlinkGovernance(operation, contract, wallet, signer, limits);
        int level;
        try { level = await chain.WaitForConfirmation(sent.Hash); }
        catch (Exception) when (!sent.Injected) { throw new WalletError.OutcomeUnknown(sent.Hash); }
        await RefreshAfterOperation();
        return (sent.Hash, level);
    }

    /// <summary>Upvotes or casts a ballot for the selected baker and waits one block.</summary>
    public async Task<(string Hash, int Level)> PerformGovernance(GovernanceOperation operation, string? passphrase)
    {
        if (SelectedWallet is not { } wallet) throw new WalletError.EmptyAlias();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var chain = this.chain;
        var hash = await chain.PerformGovernance(operation, wallet, signer);
        var level = await chain.WaitForConfirmation(hash);
        await RefreshAfterOperation();
        return (hash, level);
    }

    public async Task<IReadOnlyList<BakerCandidate>> Bakers()
    {
        try { return await chain.Bakers(60); }
        catch (Exception) { return []; }
    }

    /// <summary>Proof of possession for one of our tz4 wallets (needed to make it a consensus or companion key).</summary>
    public async Task<string> ProofOfPossession(Wallet wallet, string? passphrase)
    {
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        return await chain.ProofOfPossession(signer);
    }

    /// <summary>The live chain service, for flows that run their own lookups (Send).</summary>
    public IChainService ChainService => chain;

    /// <summary>
    /// A chain service for Etherlink's Michelson interface (<c>Network.Layer2</c>), for operations
    /// between tz accounts on the rollup; <c>null</c> unless Layer 2 is on with a node.
    /// </summary>
    public IChainService? Layer2Chain => Network.Layer2 is { } layer2 ? chainFactory(layer2) : null;

    /// <summary>
    /// The selected account's EVM alias, only once it is linked on this network's Etherlink and
    /// only while the experimental "Show EVM address" is on (<c>ShowEVMAddress</c>): the header shows
    /// it under the Tezos address. <c>null</c> otherwise, and while unknown.
    /// </summary>
    [ObservableProperty] private string? linkedEVMAddress;
    private string? linkedEVMAddressKey;

    public async Task RefreshLinkedEVMAddress()
    {
        if (!ShowEVMAddress.IsOn || SelectedWallet is not { } wallet || !wallet.Address.IsUsableOnEtherlink || Layer2Chain is not { } chain)
        {
            LinkedEVMAddress = null;
            linkedEVMAddressKey = null;
            return;
        }
        string Key(Address address) => $"{Network.Name}|{Network.L2RPCURL?.AbsoluteString() ?? ""}|{address.Value}";
        var key = Key(wallet.Address);
        if (linkedEVMAddressKey != key) LinkedEVMAddress = null;
        EtherlinkAliasStatus? status;
        try { status = await chain.EtherlinkAliasStatusFor(wallet.Address); }
        catch (Exception) { status = null; }
        // The account or network may have changed while the node was asked.
        if (SelectedWallet?.Address != wallet.Address || Key(wallet.Address) != key) return;
        linkedEVMAddressKey = key;
        if (status is not null) LinkedEVMAddress = status.IsLinked ? status.EvmAddress : null;
    }

    /// <summary>The selected account's tez on Etherlink as last loaded, or <c>null</c> when unknown.</summary>
    public decimal? EtherlinkSpendable =>
        Assets.FirstOrDefault(a => a.Kind is AssetBalance.AssetKind.Etherlink && a.Unavailable is null)?.Amount;

    /// <summary>
    /// A software key's secret (clear or octez-encrypted) from the directory, or from memory for
    /// a session-only key; both check the alias still maps to the wallet's address.
    /// </summary>
    private string? SoftwareSecret(Wallet wallet) => wallet.IsSessionOnly ? sessionKeys.SecretKey(wallet) : walletStore.SecretKey(wallet);

    /// <summary>
    /// What signs for one of our wallets: its secret key from the store (with <c>passphrase</c> if
    /// encrypted) or its Ledger key. <c>null</c> for watch-only and remote-signer aliases.
    /// </summary>
    /// <summary>Ledger discovery and key derivation.</summary>
    public ILedgerService Ledger { get; }

    /// <summary>
    /// Adds the key at <c>curve</c>/<c>account</c> on the Ledger: derives it with a prompt, so the user
    /// approves the address on the device before anything is written; the entry is an octez-client
    /// <c>ledger://</c> alias, so octez-client can use it too.
    /// </summary>
    public async Task ConnectLedger(string alias, string deviceID, LedgerCurve curve, int account)
    {
        var name = alias.Trim();
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);
        IsConnectingLedger = true;
        try
        {
            var key = new LedgerKey("", curve, account);
            var derived = await Ledger.AddressFor(deviceID, key, prompt: true);
            if (Wallets.FirstOrDefault(w => w.Address == derived.Address) is { } existing) throw new WalletError.AddressExists(existing.Alias);
            // octez names the device by its root key; fall back to the key's own address if the app refuses that path.
            Address root;
            try { root = await Ledger.RootAddress(deviceID); }
            catch (Exception) { root = derived.Address; }
            key = new LedgerKey(root.Value, key.Curve, key.RelativePath);

            var wallet = new Wallet(name, derived.Address, curve.Scheme(), derived.PublicKey, KeyKind.Ledger, key);
            walletStore.Add(wallet, key.Locator);
            try { Wallets = walletStore.Load(); }
            catch (Exception) { Wallets = [.. Wallets, wallet]; }
            Select(Wallets.FirstOrDefault(w => w.Alias == name) ?? wallet);
            await BackUp();
        }
        finally
        {
            IsConnectingLedger = false;
        }
    }

    public SigningKey? SigningKeyFor(Wallet wallet, string? passphrase) => wallet.KeyKind switch
    {
        KeyKind.Unencrypted => SoftwareSecret(wallet) is { } secretKey ? new SigningKey.Secret(secretKey, null, wallet.Address) : null,
        KeyKind.Encrypted => SoftwareSecret(wallet) is { } encrypted ? EncryptedSigningKey(wallet, encrypted, passphrase) : null,
        KeyKind.Ledger => wallet.LedgerKey is { } key ? new SigningKey.Ledger(key, wallet.Address) : null,
        KeyKind.Airgap => wallet.PublicKey is { } publicKey && publicKey.StartsWith("edpk", StringComparison.Ordinal)
            ? new SigningKey.Airgap(publicKey, wallet.Address)
            : null,
        KeyKind.Remote => wallet.RemoteSigner is { } signer && signer.Address == wallet.Address && wallet.PublicKey is { } remoteKey
            ? new SigningKey.Remote(signer, remoteKey)
            : null,
        _ => null,
    };

    /// <summary>
    /// A typed password wins and, once found to open this key, is remembered; none typed falls
    /// back to a remembered one, for this exact key only.
    /// </summary>
    private SigningKey.Secret EncryptedSigningKey(Wallet wallet, string encryptedKey, string? passphrase)
    {
        if (passphrase is { Length: > 0 } typed)
        {
            RememberIfCorrect(typed, wallet, encryptedKey);
            return new SigningKey.Secret(encryptedKey, typed, wallet.Address);
        }
        return new SigningKey.Secret(encryptedKey, passphraseCache.PassphraseFor(wallet.Address, encryptedKey) ?? passphrase, wallet.Address);
    }

    // Remembered passwords (Settings › Passwords)

    /// <summary>
    /// Whether an operation from <c>wallet</c> must ask for its password: an encrypted key with no
    /// password remembered for it.
    /// </summary>
    public bool NeedsPassphraseFor(Wallet? wallet) =>
        wallet is { KeyKind: KeyKind.Encrypted } && RememberedPassphraseExpiryFor(wallet) is null;

    /// <summary>When the password remembered for <c>wallet</c> expires, or null when none is.</summary>
    public DateTimeOffset? RememberedPassphraseExpiryFor(Wallet wallet) =>
        wallet.KeyKind == KeyKind.Encrypted ? passphraseCache.ExpiryFor(wallet.Address) : null;

    public void ForgetRememberedPassphrase(Wallet wallet) => passphraseCache.Forget(wallet.Address);

    /// <summary>
    /// Wipes every remembered password: the setting changed, Windows slept or locked, or the
    /// user asked.
    /// </summary>
    public void ForgetRememberedPassphrases() => passphraseCache.ForgetAll();

    /// <summary>
    /// Remembers <c>passphrase</c> once it is found to open <c>encryptedKey</c> (a wrong one is never
    /// kept), for as long as the setting says when it was typed.
    /// </summary>
    private void RememberIfCorrect(string passphrase, Wallet wallet, string encryptedKey)
    {
        var minutes = passwordCacheMinutes();
        if (minutes <= 0 || passphraseCache.PassphraseFor(wallet.Address, encryptedKey) == passphrase) return;
        var importer = KeyImporter;
        var typedAt = DateTimeOffset.Now;
        _ = Check();

        async Task Check()
        {
            try { await importer.Decrypt(encryptedKey, passphrase); }
            catch (Exception) { return; }
            passphraseCache.Store(passphrase, wallet.Address, encryptedKey, minutes, typedAt);
        }
    }

    /// <summary>
    /// Adds an account whose key is in AirGap Vault: its address and public key, with an
    /// <c>airgap://</c> locator in <c>secret_keys</c> (octez-client lists it as "airgap sk known"
    /// and cannot sign with it). The address is derived from the public key here, never taken
    /// from the code.
    /// </summary>
    public async Task AddAirGapAccount(string alias, AirGap.Account account)
    {
        var name = alias.Trim();
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);
        var address = await AddressForScannedPublicKey(account.PublicKey);
        if (address.Scheme != AddressScheme.Tz1) throw new WalletError.InvalidAddress();
        if (Wallets.FirstOrDefault(w => w.Address == address) is { } existing) throw new WalletError.AddressExists(existing.Alias);
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);
        var wallet = new Wallet(name, address, AddressScheme.Tz1, account.PublicKey, KeyKind.Airgap);
        walletStore.Add(wallet, account.Locator);
        try { Wallets = walletStore.Load(); }
        catch (Exception) { Wallets = [.. Wallets, wallet]; }
        Select(Wallets.FirstOrDefault(w => w.Alias == name) ?? wallet);
        await BackUp();
    }

    /// <summary>
    /// How to label an address in lists: our own alias (verified), else the indexer's name, else the
    /// shortened address. The flag says whether the name came from our records.
    /// </summary>
    public (string Name, bool IsOurs) DisplayName(Address address, string? indexerAlias)
    {
        if (Wallets.FirstOrDefault(w => w.Address == address) is { } mine) return (mine.Alias, true);
        if (!string.IsNullOrEmpty(indexerAlias)) return (indexerAlias, false);
        return (address.Shortened(), false);
    }

    /// <summary>The TzProfiles name (via TzKT, always mainnet) for any address, or <c>null</c> if it has none.</summary>
    public async Task<string?> ProfileName(Address address)
    {
        try
        {
            var name = (await chain.AccountProfileFor(address))?.Name?.Trim();
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Tezos Domains names for any address, for previews while typing.</summary>
    public async Task<IReadOnlyList<string>> DomainNames(Address address)
    {
        try { return await chain.DomainsFor(address); }
        catch (Exception) { return []; }
    }

    /// <summary>Renames the selected wallet's alias in the store and keeps it selected.</summary>
    public void RenameSelectedWallet(string newAlias)
    {
        if (SelectedWallet is not { } wallet) return;
        var name = newAlias.Trim();
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        if (name == wallet.Alias) return;
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);

        if (wallet.IsSessionOnly)
        {
            sessionKeys.Rename(wallet.Alias, name);
            SessionWallets = sessionKeys.Wallets;
        }
        else
        {
            walletStore.Rename(wallet.Alias, name);
            Wallets = walletStore.Load();
        }
        SelectedWalletID = name;
        RememberSelection();
        if (!wallet.IsSessionOnly) _ = BackUp();
    }

    private void RememberSelection()
    {
        state = state with { SelectedWalletAlias = SelectedWalletID };
        PersistState();
    }

    private void PersistState()
    {
        try { stateStore.Save(state); }
        catch (Exception e) { Trace.WriteLine($"Signet: could not save state: {e.Message}"); }
    }

    // ---- Multisig --------------------------------------------------------------------------------

    private readonly IMultisigService multisigService;
    public IMultisigService Multisig => multisigService.ForNetwork(Network);
    private IMultisigProposalStore proposalStore;

    /// <summary>Where the Sign multisig sheet should start.</summary>
    public sealed record MultisigSheetPreset(MultisigContract Contract, bool Delegating = false);

    public abstract class MultisigError(string message) : Exception(message)
    {
        public sealed class InvalidAddress() : MultisigError("That is not a contract address (KT1…).");
        public sealed class NotAMultisig(string hash)
            : MultisigError($"That contract is not an octez-client multisig (its script hash is {hash[..Math.Min(16, hash.Length)]}…), so Signet cannot sign for it.");
        public sealed class NotAMember() : MultisigError("None of your accounts is a signer of that multisig.");
        public sealed class InvalidKey(string key) : MultisigError($"“{key[..Math.Min(16, key.Length)]}…” is not a public key (edpk, sppk, p2pk, BLpk or mdpk).");
        public sealed class ThresholdOutOfRange(int threshold, int keys)
            : MultisigError($"The threshold must be between 1 and the number of keys ({keys}), not {threshold}.");
        public sealed class CannotSign(string alias) : MultisigError($"Signet cannot sign with “{alias}”.");
        public sealed class AlreadySigned(string alias) : MultisigError($"“{alias}” has already signed this proposal.");
        public sealed class Stale() : MultisigError("The multisig has moved on since this was proposed; the signatures no longer apply.");
        public sealed class NotRevealed(Address address)
            : MultisigError($"{address.Shortened()} has not revealed its public key on this network yet (it has never sent an operation). Ask its owner for the public key instead.")
        {
            public Address Address { get; } = address;
        }
        public sealed class NotASignerCandidate(string text) : MultisigError($"“{text[..Math.Min(20, text.Length)]}…” is neither a public key nor a tz address.");
        public sealed class KeyAddressMismatch(Address wanted, Address got)
            : MultisigError($"The node answered with a key for {got.Shortened()}, not {wanted.Shortened()}. Nothing was added; check the node or paste the public key.");
        public sealed class WrongNetwork(string name) : MultisigError($"This proposal was made on {name}; switch to that network to sign it.");
        public sealed class Tampered()
            : MultisigError("This proposal does not match what the multisig would sign for it now. Nothing was signed; discard it and propose it again.");
        public sealed class AwaitingConfirmation(string hash, Address address)
            : MultisigError($"Operation {hash} has not been confirmed. Its contract address is {address.Value}. Open Send from the paying account to recover this operation; do not create another contract.");
        public sealed class InvalidAmount() : MultisigError("The initial balance must be a number of tez, zero or more.");
        public sealed class ContextChanged(Address address)
            : MultisigError($"The wallet directory or network changed while the multisig {address.Shortened()} was being set up. It exists on chain but was not recorded here; add it with Add multisig… where it belongs.");
    }

    /// <summary>Proposals for the network in use, newest first.</summary>
    public IReadOnlyList<MultisigProposal> CurrentMultisigProposals =>
        MultisigProposals.Where(p => p.NetworkName == Network.Name).OrderByDescending(p => p.Created).ToList();

    /// <summary>Accounts whose public key we know, so they can be put on a multisig.</summary>
    public IReadOnlyList<Wallet> MultisigKeyCandidates => Wallets.Where(w => w.PublicKey is not null).ToList();

    public static bool IsPublicKey(string key) =>
        // The node checks the key properly at origination; this only keeps obvious garbage out of the list.
        new[] { "edpk", "sppk", "p2pk", "BLpk", "mdpk" }.Any(p => key.StartsWith(p, StringComparison.Ordinal)) && key.Length > 6 && key.All(char.IsLetterOrDigit);

    /// <summary>What a field that takes "a public key or a tz address" holds.</summary>
    public abstract record KeyFieldContent
    {
        public sealed record Empty : KeyFieldContent;
        public sealed record PublicKey(string Key) : KeyFieldContent;
        /// <summary>A well-formed implicit account address (tz1 to tz6), whose key may have to be looked up.</summary>
        public sealed record AddressContent(Address Address) : KeyFieldContent;
        /// <summary>Neither; the text is passed on untouched and the chain or bridge will refuse it.</summary>
        public sealed record Other(string Text) : KeyFieldContent;
    }

    public static KeyFieldContent KeyFieldContentOf(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return new KeyFieldContent.Empty();
        if (IsPublicKey(trimmed)) return new KeyFieldContent.PublicKey(trimmed);
        var address = new Address(trimmed);
        if (address.IsValidAccount && !address.IsContract) return new KeyFieldContent.AddressContent(address);
        return new KeyFieldContent.Other(trimmed);
    }

    /// <summary>Where a resolved public key came from, for the sheet to say so.</summary>
    public abstract record ResolvedKeySource
    {
        public sealed record Pasted : ResolvedKeySource;
        public sealed record OwnAccount(string Alias) : ResolvedKeySource;
        public sealed record RevealedOnChain : ResolvedKeySource;
    }

    /// <summary>
    /// The public key behind what the user gave: a public key as is, or a tz address (pasted, from
    /// the address book or one of ours) resolved to our record of it or to the key it has revealed
    /// on chain. An address that has never sent an operation has revealed nothing and fails with
    /// <c>MultisigError.NotRevealed</c>, so the caller can ask for the public key instead.
    /// </summary>
    public async Task<(string Key, ResolvedKeySource Source)> PublicKeyForKeyOrAddress(string text)
    {
        switch (KeyFieldContentOf(text))
        {
            case KeyFieldContent.PublicKey(var pasted): return (pasted, new ResolvedKeySource.Pasted());
            case KeyFieldContent.AddressContent(var address):
                if (Wallets.FirstOrDefault(w => w.Address == address) is { PublicKey: { } mine } wallet) return (mine, new ResolvedKeySource.OwnAccount(wallet.Alias));
                var key = await Multisig.RevealedPublicKey(Network.RpcURL, address) ?? throw new MultisigError.NotRevealed(address);
                // The node is not trusted to say whose key that is: it must hash to the address asked for.
                if (!IsPublicKey(key)) throw new MultisigError.InvalidKey(key);
                var derived = await Multisig.AddressForPublicKey(key);
                if (derived != address) throw new MultisigError.KeyAddressMismatch(address, derived);
                return (key, new ResolvedKeySource.RevealedOnChain());
            default: throw new MultisigError.NotASignerCandidate(text.Trim());
        }
    }

    /// <summary>A signer for a new multisig from what the user gave (see <see cref="PublicKeyForKeyOrAddress"/>).</summary>
    public async Task<string> MultisigSignerKey(string text) => (await PublicKeyForKeyOrAddress(text)).Key;

    public Task<MultisigInfo> MultisigInfo(MultisigContract contract) => Multisig.Info(Network.RpcURL, contract.Address);

    /// <summary>Fee and burn for deploying the multisig, with <c>amount</c> tez moved into it on creation.</summary>
    public async Task<TransferEstimate> EstimateCreateMultisig(int threshold, IReadOnlyList<string> keys, decimal amount = 0)
    {
        var wallet = SelectedWallet ?? throw new WalletError.EmptyAlias();
        CheckMultisig(threshold, keys, amount);
        return await Multisig.EstimateOriginate(Network.RpcURL, wallet, threshold, keys, amount);
    }

    private static void CheckMultisig(int threshold, IReadOnlyList<string> keys, decimal amount)
    {
        if (keys.FirstOrDefault(k => !IsPublicKey(k)) is { } bad) throw new MultisigError.InvalidKey(bad);
        if (threshold < 1 || threshold > keys.Count) throw new MultisigError.ThresholdOutOfRange(threshold, keys.Count);
        if (amount < 0 || !Mutez.IsValid(Mutez.FromTez(amount))) throw new MultisigError.InvalidAmount();
    }

    /// <summary>
    /// Deploys a multisig from the selected account with the approved estimate's limits (S14),
    /// waits for its block and records it under <c>alias</c>.
    /// </summary>
    public async Task<MultisigContract> CreateMultisig(string alias, int threshold, IReadOnlyList<string> keys, decimal amount, OperationLimits? limits, string? passphrase)
    {
        if (limits is null) throw new WalletError.NotEstimated();
        var wallet = SelectedWallet ?? throw new WalletError.EmptyAlias();
        var name = alias.Trim();
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);
        CheckMultisig(threshold, keys, amount);
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new MultisigError.CannotSign(wallet.Alias);
        var chain = this.chain;
        var context = (walletDirectoryRevision, Network, operationGeneration);
        var (hash, address) = await Multisig.Originate(Network.RpcURL, signer, threshold, keys, amount, limits);
        try { await chain.WaitForConfirmation(hash); }
        catch (Exception) { throw new MultisigError.AwaitingConfirmation(hash, address); }
        return await RecordContract(new MultisigContract(name, address), context);
    }

    /// <summary>
    /// Writes the contract alias, puts it in the address book and shows it. The alias goes to the
    /// directory the operation started in: after a directory or network switch it is refused,
    /// and the address is reported so the user can add it where it belongs (S16).
    /// </summary>
    private async Task<MultisigContract> RecordContract(MultisigContract contract, (Guid Revision, Network Network, Guid Generation) context)
    {
        if (walletDirectoryRevision != context.Revision || Network != context.Network || operationGeneration != context.Generation)
            throw new MultisigError.ContextChanged(contract.Address);
        walletStore.AddContract(contract);
        var entry = new Wallet(contract.Alias, contract.Address, keyKind: KeyKind.None);
        try { Wallets = walletStore.Load(); }
        catch (Exception) { Wallets = [.. Wallets, entry]; }
        Select(Wallets.FirstOrDefault(w => w.Alias == contract.Alias) ?? entry);
        await BackUp();
        return contract;
    }

    /// <summary>
    /// Records an existing multisig under <c>alias</c>, after checking it is the generic multisig and
    /// one of our accounts is among its keys.
    /// </summary>
    public async Task<MultisigContract> AddMultisig(string alias, string rawAddress)
    {
        var name = alias.Trim();
        var address = new Address(rawAddress.Trim());
        if (name.Length == 0) throw new WalletError.EmptyAlias();
        if (!address.IsContract || !address.IsValidAccount) throw new MultisigError.InvalidAddress();
        if (Wallets.Any(w => w.Alias == name)) throw new WalletError.AliasExists(name);
        if (Wallets.FirstOrDefault(w => w.Address == address) is { } existing) throw new WalletError.AddressExists(existing.Alias);
        var context = (walletDirectoryRevision, Network, operationGeneration);
        var info = await Multisig.Info(Network.RpcURL, address);
        if (!info.IsGenericMultisig) throw new MultisigError.NotAMultisig(info.ScriptHash);
        if (info.Members(Wallets).Count == 0) throw new MultisigError.NotAMember();
        return await RecordContract(new MultisigContract(name, address), context);
    }

    /// <summary>Fetches the contract's state and makes an unsigned proposal for this transfer at its current counter.</summary>
    public Task<MultisigProposal> ProposeMultisigTransfer(MultisigContract contract, decimal amount, Address destination) =>
        ProposeMultisig(new MultisigAction.Transfer(Mutez.FromTez(amount), destination.Value), contract);

    /// <summary>Fetches the contract's state and makes an unsigned proposal for this action at its current counter.</summary>
    public async Task<MultisigProposal> ProposeMultisig(MultisigAction action, MultisigContract contract)
    {
        var context = (walletDirectoryRevision, Network, operationGeneration);
        var (info, chainID, bytes) = await Multisig.Prepare(Network.RpcURL, contract.Address, action);
        if (walletDirectoryRevision != context.walletDirectoryRevision || Network != context.Network || operationGeneration != context.operationGeneration)
            throw new WalletError.DirectoryChanged();
        if (!info.IsGenericMultisig) throw new MultisigError.NotAMultisig(info.ScriptHash);
        // The same action proposed twice is the same proposal: reuse it so signatures accumulate.
        if (MultisigProposals.FirstOrDefault(p => p.ContractAddress == contract.Address.Value && p.NetworkName == Network.Name && p.Bytes == bytes) is { } existing)
            return existing;
        var proposal = new MultisigProposal(contract.Alias, contract.Address.Value, Network.Name, chainID, info.Counter, info.Threshold, info.Keys, action, bytes);
        bool Same(MultisigProposal p) => p.ContractAddress == proposal.ContractAddress && p.NetworkName == proposal.NetworkName && p.Bytes == proposal.Bytes;
        MultisigProposals = proposalStore.Update(stored => { if (!stored.Any(Same)) stored.Add(proposal); });
        return MultisigProposals.FirstOrDefault(Same) ?? proposal;
    }

    /// <summary>
    /// Signs a proposal with one of our accounts (a key of the multisig) and keeps the signature with it.
    ///
    /// The proposal file is not trusted. What gets signed is rebuilt by the bridge from the
    /// proposal's chain, contract, counter and action (the fields the sheet displays), never its
    /// stored bytes, and the chain must agree: the contract is the generic multisig, at that
    /// counter, with those keys, and packs those same bytes. Any difference means nothing is signed.
    /// </summary>
    public async Task<MultisigSignature> SignMultisigProposal(MultisigProposal proposal, Wallet wallet, string? passphrase)
    {
        if (wallet.PublicKey is not { } publicKey || !proposal.Keys.Contains(publicKey)) throw new MultisigError.NotAMember();
        if (proposal.HasSignature(publicKey)) throw new MultisigError.AlreadySigned(wallet.Alias);
        if (proposal.NetworkName != Network.Name) throw new MultisigError.WrongNetwork(proposal.NetworkName);
        var revision = walletDirectoryRevision;
        var rpcURL = Network.RpcURL;
        var generation = operationGeneration;
        var service = Multisig;

        var live = await service.Prepare(rpcURL, proposal.Contract.Address, proposal.Action);
        if (!live.Info.IsGenericMultisig) throw new MultisigError.NotAMultisig(live.Info.ScriptHash);
        if (live.ChainID != proposal.ChainID || live.Info.Counter != proposal.Counter) throw new MultisigError.Stale();
        if (!live.Info.Keys.SequenceEqual(proposal.Keys) || live.Info.Threshold != proposal.Threshold || !live.Info.Keys.Contains(publicKey)) throw new MultisigError.Stale();
        if (live.Bytes != proposal.Bytes) throw new MultisigError.Tampered();

        if (walletDirectoryRevision != revision || operationGeneration != generation) throw new WalletError.DirectoryChanged();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new MultisigError.CannotSign(wallet.Alias);
        var signed = await service.Sign(signer, proposal);
        if (signed.Bytes != proposal.Bytes) throw new MultisigError.Tampered();
        if (walletDirectoryRevision != revision || operationGeneration != generation || Network.RpcURL != rpcURL) throw new WalletError.DirectoryChanged();

        var signature = new MultisigSignature(publicKey, signed.Signature);
        UpdateProposal(proposal.Id, p => p with { Signatures = [.. p.Signatures, signature] });
        return signature;
    }

    /// <summary>Keeps a signature another signer sent us (verified against the keys when submitting).</summary>
    public void AddMultisigSignature(string signature, MultisigProposal proposal)
    {
        var trimmed = signature.Trim();
        if (trimmed.Length == 0) return;
        // Check against what is stored, not the caller's copy, so repeated pastes do not pile up.
        UpdateProposal(proposal.Id, stored => stored.Signatures.Any(s => s.Signature == trimmed)
            ? stored
            : stored with { Signatures = [.. stored.Signatures, new MultisigSignature(null, trimmed)] });
    }

    public void RemoveMultisigProposal(MultisigProposal proposal) =>
        MultisigProposals = proposalStore.Update(stored => stored.RemoveAll(p => p.Id == proposal.Id));

    /// <summary>Changes one stored proposal; the change is applied to the copy on disk, not the one in memory.</summary>
    private void UpdateProposal(Guid id, Func<MultisigProposal, MultisigProposal> change) =>
        MultisigProposals = proposalStore.Update(stored =>
        {
            var index = stored.FindIndex(p => p.Id == id);
            if (index >= 0) stored[index] = change(stored[index]);
        });

    public Task<TransferEstimate> EstimateSubmitMultisig(MultisigProposal proposal, Wallet wallet) =>
        Multisig.EstimateSubmit(Network.RpcURL, wallet, proposal, proposal.Signatures.Select(s => s.Signature).ToList());

    /// <summary>
    /// Submits the proposal with its signatures from <c>wallet</c> (which pays the fee), waits one block
    /// and forgets the proposal. Returns the operation hash.
    /// </summary>
    public async Task<string> SubmitMultisig(MultisigProposal proposal, Wallet wallet, OperationLimits? limits, string? passphrase)
    {
        if (limits is null) throw new WalletError.NotEstimated();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new MultisigError.CannotSign(wallet.Alias);
        var chain = this.chain;
        var revision = walletDirectoryRevision;
        var generation = operationGeneration;
        var hash = await Multisig.Submit(Network.RpcURL, signer, proposal, proposal.Signatures.Select(s => s.Signature).ToList(), limits);
        await chain.WaitForConfirmation(hash);
        // The proposal file belongs to the directory the submission started in.
        if (walletDirectoryRevision == revision && operationGeneration == generation) RemoveMultisigProposal(proposal);
        await RefreshAfterOperation();
        return hash;
    }

    public static readonly IReadOnlyList<Wallet> SampleWallets =
    [
        new("My Account", new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb"), keyKind: KeyKind.Unencrypted),
        new("Savings", new Address("tz2BFTyPeYRzxd5aiBchbXN3WCZhx7BqbMBq"), keyKind: KeyKind.Encrypted),
    ];

    public static WalletViewModel Preview() => new(SampleWallets, new MockChainService());
}
