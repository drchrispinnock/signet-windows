using System.Globalization;
using Signet.Services;

namespace Signet.Models;

/// <summary>
/// A chain the wallet can talk to and the node it uses for it. RPC URLs come from
/// https://teztnets.com/teztnets.json; Ghostnet was retired, so Shadownet is the long-running
/// public testnet. <c>RpcURL</c> is the node in use; <c>DefaultRPCURL</c> is the one we ship, which the
/// user can override per network in the Networks sheet.
///
/// Not ported: shielded transactions (<c>shielded…</c>, <c>CanShield</c>).
/// </summary>
public sealed record Network
{
    public enum FaucetKindValue
    {
        /// <summary>tacoinfra/tezos-faucet: <c>/info</c>, <c>/challenge</c> (proof of work), <c>/verify</c>.</summary>
        Teztnets,
        /// <summary>Nomadic Labs' PQPark faucet: <c>/info</c>, then <c>POST /send {to, amount}</c>.</summary>
        Pqpark,
    }

    public Network(string name, string chain, Uri rpcURL, Uri? tezosDomainsURL, Uri? tzktURL, Uri? faucetURL = null,
                   FaucetKindValue faucetKind = FaucetKindValue.Teztnets, Uri? explorerURL = null, string? expectedChainID = null,
                   Uri? l2RPCURL = null, string? l2DAppType = null, string? expectedL2ChainID = null, string? l2BridgeHelper = null, string? l2Rollup = null,
                   Uri? l2TzKTURL = null, Uri? l2ExplorerURL = null, Uri? l2EVMRPCURL = null, int? l2EVMChainID = null,
                   IReadOnlyDictionary<EtherlinkGovernance.Process, string>? etherlinkGovernance = null,
                   string? etherlinkVotingContract = null,
                   string l2Name = "Etherlink", string? l2Chain = null, bool l2EnabledByDefault = false,
                   bool shieldedAvailable = false, ShieldedConfig? shielded = null)
    {
        Name = name;
        L2BaseName = l2Name;
        L2Chain = l2Chain;
        L2EnabledByDefault = l2EnabledByDefault;
        ShieldedAvailable = shieldedAvailable;
        Shielded = shielded;
        ShieldedDefault = shielded;
        DefaultEtherlinkGovernance = new EtherlinkGovernance.Contracts(
            (etherlinkGovernance ?? new Dictionary<EtherlinkGovernance.Process, string>()).ToDictionary(p => p.Key, p => new Address(p.Value)));
        EtherlinkGovernanceContracts = DefaultEtherlinkGovernance;
        DefaultEtherlinkVotingContract = etherlinkVotingContract is null ? null : new Address(etherlinkVotingContract);
        EtherlinkVotingContract = DefaultEtherlinkVotingContract;
        Chain = chain;
        DappType = chain == "custom" ? null : chain;
        L2DAppType = l2DAppType;
        RpcURL = rpcURL;
        DefaultRPCURL = rpcURL;
        TezosDomainsURL = tezosDomainsURL;
        TzktURL = tzktURL;
        DefaultTzKTURL = tzktURL;
        FaucetURL = chain == "mainnet" ? null : faucetURL;
        DefaultFaucetURL = FaucetURL;
        FaucetKind = faucetKind;
        ExplorerURL = explorerURL;
        DefaultExplorerURL = explorerURL;
        ExpectedChainID = expectedChainID;
        L2DefaultRPCURL = l2RPCURL;
        L2RPCURL = l2RPCURL;
        L2Enabled = l2EnabledByDefault;   // on for Mainnet, Shadownet and Previewnet; elsewhere off until the user turns Layer 2 on in the Networks sheet
        ExpectedL2ChainID = expectedL2ChainID;
        L2BridgeHelper = l2BridgeHelper is null ? null : new Address(l2BridgeHelper);
        L2Rollup = l2Rollup;
        L2TzKTURL = l2TzKTURL;
        L2ExplorerURL = l2ExplorerURL;
        L2EVMRPCURL = l2EVMRPCURL;
        L2EVMChainID = l2EVMChainID;
    }

    public string Id => Name;

    public string Name { get; }
    /// <summary>Which chain this node serves, e.g. "mainnet" or "shadownet".</summary>
    public string Chain { get; }
    /// <summary>The node in use. Defaults to <c>DefaultRPCURL</c>.</summary>
    public Uri RpcURL { get; init; }
    /// <summary>The node we ship for this network.</summary>
    public Uri DefaultRPCURL { get; }
    /// <summary>Tezos Domains GraphQL endpoint, or <c>null</c> where the service does not run.</summary>
    public Uri? TezosDomainsURL { get; }
    /// <summary>
    /// TzKT indexer base URL (tokens, NFTs, history), or <c>null</c> where none is available.
    /// <c>TzktURL</c> is the one in use, <c>DefaultTzKTURL</c> the one we ship (the Networks sheet lets
    /// the user replace or clear each of the TzKT, explorer and faucet links per network).
    /// </summary>
    public Uri? TzktURL { get; init; }
    public Uri? DefaultTzKTURL { get; }
    /// <summary>Testnet faucet, or <c>null</c> on mainnet (from teztnets.json). Mainnet never has one.</summary>
    public Uri? FaucetURL { get; init; }
    public Uri? DefaultFaucetURL { get; }
    /// <summary>Which faucet protocol <c>FaucetURL</c> speaks.</summary>
    public FaucetKindValue FaucetKind { get; init; }
    /// <summary>Block explorer for this network, used to link operations; <c>null</c> when there is none.</summary>
    public Uri? ExplorerURL { get; init; }
    public Uri? DefaultExplorerURL { get; }
    /// <summary>
    /// The chain id a node for this network must report (<c>/chains/main/chain_id</c>), when the
    /// network is long-lived enough to pin one (S12). The node monitor shows a node serving
    /// another chain in red, and nothing is estimated or signed through it.
    /// </summary>
    public string? ExpectedChainID { get; init; }
    /// <summary>
    /// Etherlink, the layer 2 rollup, through its Tezos-style ("michelson") RPC, where tz1 to
    /// tz3 keys are used directly. <c>L2DefaultRPCURL</c> is the endpoint we ship (mainnet and
    /// Shadownet), <c>L2RPCURL</c> the one in use, and <c>L2Enabled</c> whether Layer 2 features (the
    /// Etherlink balance, Bridge, Receive and Send on Etherlink) are on at all; see <c>L2EnabledByDefault</c>.
    /// </summary>
    public Uri? L2DefaultRPCURL { get; init; }
    public Uri? L2RPCURL { get; init; }
    public bool L2Enabled { get; init; }
    /// <summary>
    /// Whether Layer 2 starts on: on for Mainnet, Shadownet and Shadownet (Previewnet) (0.9.23),
    /// off elsewhere. Saved state records only a choice that differs.
    /// </summary>
    public bool L2EnabledByDefault { get; }
    /// <summary>
    /// What the Layer 2 is called on screen: the shipped name, except that Etherlink follows
    /// the Layer 2 branding setting (<c>Brand.L2</c>); a rollup with a name of its own (Previewnet) keeps it.
    /// </summary>
    public string L2Name => L2NameFor(Layer2BrandingExtensions.Current());
    public string L2NameFor(Layer2Branding branding) => L2BaseName == "Etherlink" ? branding.Name() : L2BaseName;
    /// <summary>"Etherlink", or "Previewnet" for Tezos X Previewnet: the name the network ships with.</summary>
    public string L2BaseName { get; init; }
    /// <summary>
    /// The <c>Chain</c> of <c>Layer2</c>; <c>etherlink-&lt;chain&gt;</c> unless the rollup has a name of its own,
    /// so two rollups on one layer 1 are never taken for the same chain.
    /// </summary>
    public string? L2Chain { get; init; }
    /// <summary>
    /// The names dApps use for this network in a TZIP-10 request's <c>network.type</c>
    /// (Octez Connect's <c>NetworkType</c>): <c>DappType</c> for the network itself, <c>null</c> when it
    /// has no such name (Custom, which dApps identify by endpoint), and <c>L2DAppType</c> for its
    /// Layer 2 (<c>tezosx-mainnet</c>, <c>tezosx-shadownet</c>), which becomes the <c>DappType</c> of
    /// <c>Layer2</c>. <c>DAppRequest.NetworkFor</c> finds a request's network by these and nothing
    /// else, so a network that gains a Layer 2 needs only its identifier here.
    /// </summary>
    public string? DappType { get; init; }
    public string? L2DAppType { get; init; }
    /// <summary>The chain id the Etherlink RPC must report (<c>/chains/main/chain_id</c>), when pinned (S12).</summary>
    public string? ExpectedL2ChainID { get; init; }
    /// <summary>
    /// Etherlink's bridge helper contract on layer 1 (<c>deposit %evm_address %l2_address</c>) and the
    /// Smart Rollup it feeds, for depositing tez to a Michelson-interface account. Shipped for
    /// mainnet and Shadownet; a user-supplied Layer 2 node does not come with a bridge.
    /// </summary>
    public Address? L2BridgeHelper { get; init; }
    public string? L2Rollup { get; init; }
    /// <summary>TzKT for the Michelson interface and its explorer, where TzKT indexes it.</summary>
    public Uri? L2TzKTURL { get; init; }
    public Uri? L2ExplorerURL { get; init; }
    /// <summary>
    /// The Layer 2's EVM side: its JSON-RPC node and EIP-155 chain id, what EVM dApps talk to.
    /// Signet only reads receipts there; its EVM calls go through the gateway on the Michelson
    /// interface (<c>EVMCall</c>).
    /// </summary>
    public Uri? L2EVMRPCURL { get; init; }
    public int? L2EVMChainID { get; init; }
    /// <summary>
    /// Etherlink's governance contracts on layer 1 (slow and fast kernel upgrades), in use and
    /// as shipped: mainnet's, nothing on the testnets. Each is replaceable or clearable in the
    /// Networks sheet under Layer 2; a process without a contract is not offered.
    /// (Upstream <c>etherlinkGovernance</c>; the name <c>EtherlinkGovernance</c> is the model's.)
    /// </summary>
    public EtherlinkGovernance.Contracts EtherlinkGovernanceContracts { get; init; }
    public EtherlinkGovernance.Contracts DefaultEtherlinkGovernance { get; }
    /// <summary>
    /// The contract recording which key votes for which baker in Etherlink governance (its
    /// <c>voting_delegations</c> big map; bakers <c>propose_voting_key</c>, keys
    /// <c>claim_voting_rights</c>). <c>null</c> uses the one each governance contract names in its storage.
    /// </summary>
    public Address? EtherlinkVotingContract { get; init; }
    public Address? DefaultEtherlinkVotingContract { get; }

    /// <summary>Shielded transactions (TzEL) on or off for this network; off by default, switched in Shielded settings.</summary>
    public bool ShieldedEnabled { get; init; }
    /// <summary>Whether the network has shielded transactions at all (Shadownet and Quantumnet, October 2026).</summary>
    public bool ShieldedAvailable { get; }
    /// <summary>
    /// Where the network's TzEL rollup, operator and proving service are (<c>ShieldedConfig</c>).
    /// Shipped for Shadownet; null where Signet cannot shield yet. <c>Shielded</c> is the
    /// deployment in use (each item replaceable in Shielded settings), <c>ShieldedDefault</c> the one we ship.
    /// </summary>
    public ShieldedConfig? Shielded { get; init; }
    public ShieldedConfig? ShieldedDefault { get; }

    /// <summary>Shielded transactions are on and Signet knows the network's TzEL services.</summary>
    public bool CanShield => ShieldedEnabled && Shielded is not null;

    /// <summary>The same network with shielded transactions switched on or off.</summary>
    public Network UsingShielded(bool enabled) => this with { ShieldedEnabled = enabled };

    /// <summary>The same network with its TzEL services at <c>config</c> (null: not known).</summary>
    public Network UsingShielded(ShieldedConfig? config) => this with { Shielded = config };

    /// <summary>Etherlink governance can be shown here: Layer 2 is on and at least one process has a contract.</summary>
    public bool CanGovernEtherlink => HasL2 && !EtherlinkGovernanceContracts.IsEmpty;
    /// <summary>The processes with a contract, in display order.</summary>
    public IReadOnlyList<EtherlinkGovernance.Process> EtherlinkGovernanceProcesses =>
        EtherlinkGovernance.AllProcesses.Where(EtherlinkGovernanceContracts.ContainsKey).ToList();
    public bool IsUsingDefaultEtherlinkGovernance(EtherlinkGovernance.Process process) =>
        EtherlinkGovernanceContracts.Get(process) == DefaultEtherlinkGovernance.Get(process);

    public bool IsUsingDefaultEtherlinkVotingContract => EtherlinkVotingContract == DefaultEtherlinkVotingContract;

    /// <summary>The same network reading voting keys from <c>contract</c> (<c>null</c>: the one each governance contract names).</summary>
    public Network UsingEtherlinkVotingContract(Address? contract) => this with { EtherlinkVotingContract = contract };

    /// <summary>The same network with <c>process</c> governed through <c>contract</c> (null turns the process off).</summary>
    public Network UsingEtherlinkGovernance(Address? contract, EtherlinkGovernance.Process process) =>
        this with { EtherlinkGovernanceContracts = EtherlinkGovernanceContracts.With(process, contract) };

    /// <summary>
    /// Etherlink's Michelson interface as a network of its own, for operations between tz
    /// accounts on the rollup: the Layer 2 node is its node, its chain id is pinned, and its
    /// TzKT and explorer are Etherlink's. <c>null</c> unless Layer 2 is on with a node.
    /// </summary>
    public Network? Layer2 => HasL2 && L2RPCURL is { } node
        ? new Network($"{Name} · {L2Name}", L2Chain ?? $"etherlink-{Chain}", node, tezosDomainsURL: null, tzktURL: L2TzKTURL,
                      explorerURL: L2ExplorerURL, expectedChainID: ExpectedL2ChainID) { LayerNumber = 2, DappType = L2DAppType, L2EVMRPCURL = L2EVMRPCURL, L2EVMChainID = L2EVMChainID, L2BaseName = L2BaseName }
        : null;

    /// <summary>1 for a Tezos network, 2 for its <c>Layer2</c> counterpart.</summary>
    public int LayerNumber { get; init; } = 1;

    /// <summary>Etherlink is on and has a node to ask.</summary>
    public bool HasL2 => L2Enabled && L2RPCURL is not null;
    /// <summary>Tez can be moved from layer 1 to Etherlink here: Layer 2 is on and the bridge is known.</summary>
    public bool CanDepositToL2 => HasL2 && L2BridgeHelper is not null && L2Rollup is not null;

    /// <summary>
    /// Etherlink's Michelson gateway (the same address on every Etherlink network): the
    /// contract a tz account calls to reach the EVM runtime, and whose <c>resolveAddress</c> view
    /// says whether the account's EVM alias exists yet.
    /// </summary>
    public static readonly Address EtherlinkGateway = new("KT18oDJJKXMKhfE1bSuAPGp92pYcwVDiqsPw");
    public bool IsUsingDefaultL2Node => L2RPCURL == L2DefaultRPCURL;

    /// <summary>The same network with Etherlink switched on or off and pointed at <c>node</c>.</summary>
    public Network UsingL2(bool enabled, Uri? node) => this with { L2Enabled = enabled, L2RPCURL = node };

    /// <summary>
    /// The links a network uses besides its node: the TzKT API, the block explorer and the
    /// faucet. Each can be replaced or cleared per network in the Networks sheet.
    /// </summary>
    public enum Service { Tzkt, Explorer, Faucet }

    /// <summary>Whether <c>service</c> can be set on this network at all: mainnet has no faucet.</summary>
    public bool Offers(Service service) => service != Service.Faucet || !IsMainnet;

    public Uri? UrlFor(Service service) => service switch
    {
        Service.Tzkt => TzktURL,
        Service.Explorer => ExplorerURL,
        _ => FaucetURL,
    };

    public Uri? DefaultURLFor(Service service) => service switch
    {
        Service.Tzkt => DefaultTzKTURL,
        Service.Explorer => DefaultExplorerURL,
        _ => DefaultFaucetURL,
    };

    public bool IsUsingDefault(Service service) => UrlFor(service) == DefaultURLFor(service);

    /// <summary>
    /// The same network with <c>service</c> pointed at <c>url</c> (<c>null</c> turns it off). A faucet on
    /// mainnet is ignored.
    /// </summary>
    public Network Using(Uri? url, Service service) => service switch
    {
        Service.Tzkt => this with { TzktURL = url },
        Service.Explorer => this with { ExplorerURL = url },
        _ => this with { FaucetURL = Offers(Service.Faucet) ? url : null },
    };

    /// <summary>Where to look an operation up, if this network has an explorer.</summary>
    public Uri? ExplorerURLForOperation(string hash) => ExplorerLink(hash, "op");

    /// <summary>Where to look a contract up, if this network has an explorer.</summary>
    public Uri? ExplorerURLForContract(string address) => ExplorerLink(address, "contract");

    /// <summary>
    /// Where to look a token up, if this network has an explorer: tzkt.io front ends have a
    /// token page; others get the contract. (Upstream <c>explorerURL(token:id:)</c>.)
    /// </summary>
    public Uri? ExplorerURLForToken(string contract, string id)
    {
        if (ExplorerURL is null) return null;
        if (!IsTzKTFrontEnd(ExplorerURL)) return ExplorerURLForContract(contract);
        return ExplorerURL.AppendingPathComponent(contract).AppendingPathComponent("tokens").AppendingPathComponent(id);
    }

    /// <summary>
    /// The token's page on objkt.com, the marketplace that lists every mainnet token; null
    /// elsewhere (testnets have no marketplace, and Etherlink's Michelson side is not indexed there).
    /// </summary>
    public Uri? ObjktURL(string contract, string id) =>
        IsMainnet && LayerNumber == 1 ? new Uri($"https://objkt.com/tokens/{contract}/{id}") : null;

    // tzkt.io front ends (mainnet and the testnets) take the hash as a path; self-hosted TzKT
    // front ends use the hash route.
    private Uri? ExplorerLink(string item, string route)
    {
        if (ExplorerURL is null) return null;
        return IsTzKTFrontEnd(ExplorerURL) ? ExplorerURL.AppendingPathComponent(item) : new Uri($"{ExplorerURL.AbsoluteString()}/#{route}/{item}");
    }

    private static bool IsTzKTFrontEnd(Uri url)
    {
        var host = url.Host.ToLowerInvariant();
        return host == "tzkt.io" || host.EndsWith(".tzkt.io", StringComparison.Ordinal);
    }

    public bool IsMainnet => Chain == "mainnet";
    public bool IsUsingDefaultNode => RpcURL == DefaultRPCURL;

    /// <summary>The same network talking to <c>url</c> instead of its current node.</summary>
    public Network UsingNode(Uri url) => this with { RpcURL = url };

    /// <summary>
    /// Parses what the user typed for a node: an absolute URL with a host, trailing slashes dropped
    /// so paths append cleanly, or <c>null</c> when it is not one. A bare host such as <c>rpc.tzbeta.net</c>
    /// (optionally with a port or path) is taken as HTTPS. Plain <c>http://</c> is accepted only for
    /// this machine and the local network, where there is nothing to intercept (a node you run
    /// yourself); anything further away must be HTTPS. Credentials in the URL are refused (S12).
    /// </summary>
    public static Uri? NodeURL(string text)
    {
        var trimmed = text.Trim().TrimEnd('/');
        if (trimmed.Length == 0 || trimmed.Contains(' ')) return null;
        var lower = trimmed.ToLowerInvariant();
        if (!lower.StartsWith("http://", StringComparison.Ordinal) && !lower.StartsWith("https://", StringComparison.Ordinal))
        {
            if (trimmed.Contains("://")) return null;   // some other scheme
            trimmed = "https://" + trimmed;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var url)) return null;
        var host = url.IdnHost;
        if (host.Length == 0 || url.UserInfo.Length > 0) return null;
        var local = EndpointPolicy.IsLocalOrPrivateHost(host);
        if (!local && !host.Contains('.')) return null;
        if (url.Scheme == "http" && !local) return null;
        return url;
    }

    /// <summary>Why <c>NodeURL</c> refused <c>text</c>, for the Networks sheet.</summary>
    public static string NodeURLProblem(string text)
    {
        var trimmed = text.Trim().ToLowerInvariant();
        if (trimmed.StartsWith("http://", StringComparison.Ordinal)) return "Plain http is only allowed for a node on this machine or your local network; use https for anything else.";
        if (trimmed.Contains('@')) return "Leave credentials out of the node URL.";
        return "Enter a host name such as rpc.tzbeta.net.";
    }

    /// <summary>The node as shown to the user: the full URL, e.g. <c>https://rpc.tzbeta.net</c>.</summary>
    public string NodeDisplayText => NodeDisplayTextStandalone(RpcURL);

    public static string NodeDisplayTextStandalone(Uri url) => url.AbsoluteString();

    public static readonly Network Mainnet = new(
        name: "Mainnet",
        chain: "mainnet",
        rpcURL: new Uri("https://rpc.tzbeta.net"),
        tezosDomainsURL: new Uri("https://api.tezos.domains/graphql"),
        tzktURL: new Uri("https://api.tzkt.io"),
        explorerURL: new Uri("https://tzkt.io"),
        expectedChainID: "NetXdQprcVkpaWU",
        l2RPCURL: new Uri("https://michelson.etherlink.mainnet.octez.io"),
        l2DAppType: "tezosx-mainnet",
        expectedL2ChainID: "NetXohUVN5QWR4f",
        l2BridgeHelper: "KT1Wj8SUGmnEPFqyahHAcjcNQwe6YGhEXJb5",
        l2Rollup: "sr1Ghq66tYK9y3r8CC1Tf8i8m5nxh8nTvZEf",
        l2TzKTURL: new Uri("https://api.etherlink.tzkt.io"),
        l2ExplorerURL: new Uri("https://etherlink.tzkt.io"),
        l2EVMRPCURL: new Uri("https://node.mainnet.etherlink.com"),
        l2EVMChainID: 42793,
        // The contracts of the Ganesha update (May 2026); the earlier ones still answer but count for nothing.
        etherlinkGovernance: new Dictionary<EtherlinkGovernance.Process, string>
        {
            [EtherlinkGovernance.Process.Slow] = "KT1AXRU3wLc87WNhLhVGrgqDGubLACUMUgPb",
            [EtherlinkGovernance.Process.Fast] = "KT19oUVQPnVLuUBYXrBVd46WJnNAMpqkKSwo",
        },
        // What both governance contracts name as their delegation_contract (November 2026).
        etherlinkVotingContract: "KT1Ut6kfrTV9tK967tDYgQPMvy9t578iN7iH",
        l2EnabledByDefault: true);

    public static readonly Network Shadownet = new(
        name: "Shadownet",
        chain: "shadownet",
        rpcURL: new Uri("https://rpc.shadownet.teztnets.com"),
        tezosDomainsURL: null,
        tzktURL: new Uri("https://api.shadownet.tzkt.io"),
        faucetURL: new Uri("https://faucet.shadownet.teztnets.com"),
        explorerURL: new Uri("https://shadownet.tzkt.io"),
        expectedChainID: "NetXsqzbfFenSTS",
        l2RPCURL: new Uri("https://michelson.etherlink.shadownet.octez.io"),
        l2DAppType: "tezosx-shadownet",
        expectedL2ChainID: "NetXtLrzvQDobza",
        l2BridgeHelper: "KT19aBsSWvWtvEkbiqReJnD8UzQMWcD8SHUD",
        l2Rollup: "sr19fMYrr5C4qqvQqQrDSjtP31GcrWjodzvg",
        l2TzKTURL: new Uri("https://api.shadownet.etherlink.tzkt.io"),
        l2ExplorerURL: new Uri("https://shadownet.etherlink.tzkt.io"),
        l2EVMRPCURL: new Uri("https://node.shadownet.etherlink.com"),
        l2EVMChainID: 127823,
        l2EnabledByDefault: true,
        shieldedAvailable: true,
        shielded: ShieldedConfig.Shadownet);

    /// <summary>
    /// Tezos X Previewnet: a second Etherlink-style rollup on Shadownet, where Tezos X features
    /// arrive before they reach Etherlink (github.com/trilitech/tezos-x-previewnet). Layer 1 is
    /// Shadownet itself, so its accounts, faucet, shielded wallet and pending operations are
    /// Shadownet's; the Layer 2 is the Previewnet rollup instead of Etherlink's, and is on from
    /// the start. Offered only while Shadownet has Layer 2 on (<c>WalletViewModel.OfferedNetworks</c>).
    /// Octez Connect has no network type for Previewnet, so dApps reach it only by naming its
    /// node as a custom network, and a dApp asking for "shadownet" gets the Shadownet entry
    /// (this one carries no <c>DappType</c>). The rollup is reset now and then, and this entry with it.
    /// </summary>
    public static readonly Network ShadownetPreviewnet = new Network(
        name: "Shadownet (Previewnet)",
        chain: "shadownet",
        rpcURL: new Uri("https://rpc.shadownet.teztnets.com"),
        tezosDomainsURL: null,
        tzktURL: new Uri("https://api.shadownet.tzkt.io"),
        faucetURL: new Uri("https://faucet.shadownet.teztnets.com"),
        explorerURL: new Uri("https://shadownet.tzkt.io"),
        expectedChainID: "NetXsqzbfFenSTS",
        l2RPCURL: new Uri("https://michelson.previewnet.tezosx.nomadic-labs.com"),
        expectedL2ChainID: "NetXY2oPPzkxUW1",
        l2BridgeHelper: "KT1DUaf49SNALJRSB8R45TvEtgVi2xZnCh8B",
        l2Rollup: "sr1BvTT7tVNneG2TeP18sixq57TxsZELebLu",
        l2TzKTURL: new Uri("https://api.previewnet.tezosx.tzkt.io"),
        l2ExplorerURL: new Uri("https://previewnet.tezosx.tzkt.io"),
        l2EVMRPCURL: new Uri("https://evm.previewnet.tezosx.nomadic-labs.com"),
        l2EVMChainID: 128064,
        l2Name: "Previewnet",
        l2Chain: "previewnet",
        l2EnabledByDefault: true,
        shieldedAvailable: true,
        shielded: ShieldedConfig.Shadownet) { DappType = null };

    public static readonly Network Bakingnet = new(
        name: "Bakingnet",
        chain: "bakingnet",
        rpcURL: new Uri("https://rpc.bakingnet.teztnets.com"),
        tezosDomainsURL: null,
        tzktURL: new Uri("https://api.bakingnet.tzkt.io"),
        faucetURL: new Uri("https://faucet.bakingnet.teztnets.com"),
        explorerURL: new Uri("https://bakingnet.tzkt.io"),
        expectedChainID: "NetXvNVUNbWHxGt");

    /// <summary>
    /// The Ushuaia protocol's testnet (October 2026). teztnets.com also aliases protocol networks
    /// ("currentnet", "proposednet"), but TzKT names its instances after the protocol, so each
    /// entry is the protocol's own: remove this one when Ushuaianet is retired.
    /// </summary>
    public static readonly Network Ushuaianet = new(
        name: "Ushuaianet",
        chain: "ushuaianet",
        rpcURL: new Uri("https://rpc.ushuaianet.teztnets.com"),
        tezosDomainsURL: null,
        tzktURL: new Uri("https://api.ushuaianet.tzkt.io"),
        faucetURL: new Uri("https://faucet.ushuaianet.teztnets.com"),
        explorerURL: new Uri("https://ushuaianet.tzkt.io"),
        expectedChainID: "NetXpX8WSZkAZZA");

    /// <summary>The testnet for the Vienna protocol proposal, launched 17 December 2026.</summary>
    public static readonly Network Viennanet = new(
        name: "Viennanet",
        chain: "viennanet",
        rpcURL: new Uri("https://rpc.viennanet.teztnets.com"),
        tezosDomainsURL: null,
        tzktURL: new Uri("https://api.viennanet.tzkt.io"),
        faucetURL: new Uri("https://faucet.viennanet.teztnets.com"),
        explorerURL: new Uri("https://viennanet.tzkt.io"),
        expectedChainID: "NetXXGRzjzGYBK5");

    /// <summary>
    /// Weeklynet restarts every Wednesday from tezos/tezos master and its hosts carry the launch
    /// date (<c>rpc.weeklynet-YYYY-MM-DD.teztnets.com</c>); there is no dated-free alias, so the URL
    /// is built from the most recent Wednesday (UTC). Set a node in Networks to pin another.
    /// </summary>
    public static Network Weeklynet => WeeklynetOn(DateTimeOffset.UtcNow);

    public static Network WeeklynetOn(DateTimeOffset date)
    {
        var day = date.UtcDateTime.Date;
        var daysSinceWednesday = ((int)day.DayOfWeek - (int)DayOfWeek.Wednesday + 7) % 7;
        var stamp = day.AddDays(-daysSinceWednesday).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new Network(
            name: "Weeklynet",
            chain: "weeklynet",
            rpcURL: new Uri($"https://rpc.weeklynet-{stamp}.teztnets.com"),
            tezosDomainsURL: null,
            tzktURL: null,
            faucetURL: new Uri($"https://faucet.weeklynet-{stamp}.teztnets.com"));
    }

    /// <summary>
    /// Nomadic Labs' post-quantum testnet (tz5 enabled, 6 s blocks). Not on teztnets.com: its node,
    /// TzKT and faucet live under pqpark.dal.nomadic-labs.com, and the faucet is PQPark's own.
    /// </summary>
    public static readonly Network Quantumnet = new(
        name: "Quantumnet",
        chain: "quantumnet",
        rpcURL: new Uri("https://quantumnet.pqpark.dal.nomadic-labs.com/rpc"),
        tezosDomainsURL: null,
        tzktURL: new Uri("https://quantumnet-tzkt.pqpark.dal.nomadic-labs.com"),
        faucetURL: new Uri("https://quantumnet-faucet.pqpark.dal.nomadic-labs.com/api"),
        faucetKind: FaucetKindValue.Pqpark,
        explorerURL: new Uri("https://quantumnet-tzkt.pqpark.dal.nomadic-labs.com"),
        shieldedAvailable: true);

    /// <summary>A network of the user's own: any node they point it at. Defaults to a local node.</summary>
    public static readonly Network Custom = new(
        name: "Custom",
        chain: "custom",
        rpcURL: new Uri("http://localhost:8732"),
        tezosDomainsURL: null,
        tzktURL: null);

    /// <summary>Networks offered in the Networks sheet and the badge, in display order, each with its default node.</summary>
    public static IReadOnlyList<Network> All => [Mainnet, Shadownet, ShadownetPreviewnet, Bakingnet, Ushuaianet, Viennanet, Weeklynet, Quantumnet, Custom];

    public static Network? Named(string? name) => All.FirstOrDefault(n => n.Name == name);
}
