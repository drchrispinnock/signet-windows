using Signet.Models;

namespace Signet.Services;

/// <summary>
/// Everything the UI needs from the chain and indexers, behind one interface so views can be
/// driven by mock data. Swift's <c>x(for: address)</c> becomes <c>XFor(address)</c> here (a member may
/// not share its name with the type it returns, e.g. <c>TezBalance</c>).
/// </summary>
public interface IChainService
{
    Task<TezBalance> TezBalanceFor(Address address);
    Task<decimal> EtherlinkBalanceFor(Address address);
    Task<IReadOnlyList<AssetBalance>> TokenBalancesFor(Address address);
    Task<IReadOnlyList<string>> DomainsFor(Address address);
    /// <summary>
    /// Every Tezos Domains name the account owns or that points at it (the Domains tab);
    /// <c>null</c> when the network has no Tezos Domains.
    /// </summary>
    Task<IReadOnlyList<TezosDomain>?> TezosDomainsFor(Address address) => Task.FromResult<IReadOnlyList<TezosDomain>?>(null);
    Task<IReadOnlyList<NFT>> NftsFor(Address address);
    /// <summary>Tokens and NFTs from one indexer snapshot, with whether it is complete (S26).</summary>
    Task<Portfolio> PortfolioFor(Address address);
    /// <summary>Most recent operations touching the address, newest first.</summary>
    Task<IReadOnlyList<TezosTransaction>> RecentTransactionsFor(Address address, int limit);

    /// <summary>Forward Tezos Domains lookup: <c>name.tez</c> → address, or <c>null</c> if unregistered.</summary>
    Task<Address?> ResolveDomain(string name);
    /// <summary>Indexer-known identity for an address (TzProfiles via TzKT), or <c>null</c>.</summary>
    Task<AccountProfile?> AccountProfileFor(Address address);

    /// <summary>Cost of a transfer, computed without any secret key, with the limits to send it under.</summary>
    Task<TransferEstimate> EstimateTransfer(Wallet wallet, Address destination, decimal amount);
    /// <summary>Signs and injects a transfer with exactly the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> SendTransfer(Wallet wallet, SigningKey signer, Address destination, decimal amount, OperationLimits limits);
    /// <summary>Sends the same signed bytes again after an unknown outcome; the hash cannot change (S15).</summary>
    Task<SentOperation?> PendingOperationFor(Address address);
    Task<SentOperation> Rebroadcast(SentOperation sent);
    /// <summary>Waits for the operation to be included. Returns the block level.</summary>
    Task<int> WaitForConfirmation(string operationHash);

    // Delegation, staking and baking.
    Task<DelegateInfo> DelegateInfoFor(Address address);
    /// <summary>Bakers to offer in the picker, most popular first.</summary>
    Task<IReadOnlyList<BakerCandidate>> Bakers(int limit);
    Task<TransferEstimate> EstimateStaking(StakingOperation operation, Wallet wallet);
    /// <summary>Signs and injects a staking-family operation with exactly the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> PerformStaking(StakingOperation operation, Wallet wallet, SigningKey signer, OperationLimits limits);
    /// <summary>BLS proof of possession for one of our tz4 keys.</summary>
    Task<string> ProofOfPossession(SigningKey signer);

    // Etherlink bridge (0.9.1): a layer 1 deposit to the wallet's own account on the rollup.
    Task<TransferEstimate> EstimateEtherlinkDeposit(Wallet wallet, decimal amount);
    /// <summary>Signs and injects the deposit with exactly the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> SendEtherlinkDeposit(Wallet wallet, SigningKey signer, decimal amount, OperationLimits limits);

    // Shielded tez (TzEL): the layer 1 deposit into a pool, and executing an unshield's outbox message.
    Task<TransferEstimate> EstimateShieldDeposit(Wallet wallet, ShieldDeposit deposit);
    /// <summary>Signs and injects the deposit with exactly the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> SendShieldDeposit(Wallet wallet, SigningKey signer, ShieldDeposit deposit, OperationLimits limits);
    Task<TransferEstimate> EstimateOutboxExecution(Wallet wallet, OutboxExecution execution);
    /// <summary>Signs and injects the outbox execution with exactly the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> SendOutboxExecution(Wallet wallet, SigningKey signer, OutboxExecution execution, OperationLimits limits);

    // Etherlink alias (0.9.3), on a Layer 2 (Michelson interface) service only: whether the
    // account's EVM-side address exists on chain yet, and the gateway call that creates it.
    Task<EtherlinkAliasStatus> EtherlinkAliasStatusFor(Address address);
    Task<TransferEstimate> EstimateEtherlinkLink(Wallet wallet);
    /// <summary>Signs and injects the link call with exactly the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> SendEtherlinkLink(Wallet wallet, SigningKey signer, OperationLimits limits);
    /// <summary>
    /// Withdrawals from the Michelson interface to Tezos: the approved-limits estimate and send.
    /// Layer 2 services only (a default interface member, upstream's protocol extension).
    /// </summary>
    Task<TransferEstimate> EstimateEtherlinkWithdrawal(Wallet wallet, decimal amount) => throw new ChainError.NotALayer2Service();
    /// <summary>A signing call: pays <c>amount</c> out to the same account on layer 1 after the rollup's challenge window.</summary>
    Task<SentOperation> SendEtherlinkWithdrawal(Wallet wallet, SigningKey signer, decimal amount, OperationLimits limits) => throw new ChainError.NotALayer2Service();
    /// <summary>
    /// An EVM call from the account's alias through the gateway's <c>%call</c> (EVM dApps), on a
    /// Layer 2 service only. The estimate fails for a call that would revert.
    /// </summary>
    Task<TransferEstimate> EstimateEVMCall(Wallet wallet, EVMCall call) => throw new ChainError.NotALayer2Service();
    /// <summary>A signing call: runs <c>call</c> on the EVM side with the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> SendEVMCall(Wallet wallet, SigningKey signer, EVMCall call, OperationLimits limits) => throw new ChainError.NotALayer2Service();

    /// <summary>
    /// Signs raw bytes (hex) with no watermark, e.g. a packed "Tezos Signed Message". Returns the
    /// signer's public key and the prefixed signature (edsig/spsig/p2sig…).
    /// </summary>
    Task<SignedPayload> SignPayload(SigningKey signer, string payloadHex);

    // Governance.
    Task<GovernanceInfo> GovernanceInfoFor(Address address);
    /// <summary>Injects an upvote or ballot. Returns the operation hash.</summary>
    Task<string> PerformGovernance(GovernanceOperation operation, Wallet wallet, SigningKey signer);

    // Etherlink governance: layer 1 contracts, called with an ordinary fee.
    /// <summary>
    /// The bakers <c>address</c> votes for on governance <c>contract</c>, from <c>votingContract</c>
    /// (the voting-rights contract set in Networks) or, when <c>null</c>, the one <c>contract</c> names.
    /// </summary>
    Task<IReadOnlyList<Address>> EtherlinkVotingRightsFor(Address address, Address contract, Address? votingContract);
    Task<EtherlinkGovernance.State> EtherlinkGovernanceState(Address contract, Address address);
    Task<TransferEstimate> EstimateEtherlinkGovernance(EtherlinkGovernance.Operation operation, Address contract, Wallet wallet);
    /// <summary>Signs and injects the call with exactly the approved <c>limits</c> (S14).</summary>
    Task<SentOperation> SendEtherlinkGovernance(EtherlinkGovernance.Operation operation, Address contract, Wallet wallet, SigningKey signer, OperationLimits limits);

    // FA2 tokens (NFT Transfer and Burn, 0.9.13): one `transfer` call per contract in one
    // operation group, estimated with a read-only signer and sent with exactly the approved
    // per-operation limits (S14).
    Task<TokenTransferEstimate> EstimateTokenTransfer(TokenTransferRequest request, Wallet wallet);
    Task<SentOperation> SendTokenTransfer(TokenTransferRequest request, Wallet wallet, SigningKey signer, BatchLimits limits);
}

/// <summary>
/// Everything the indexer knows the account holds, and how much of it was fetched (S26): a
/// partial page or an unavailable indexer is said so, never shown as "no tokens".
/// </summary>
public sealed record Portfolio(IReadOnlyList<AssetBalance> Tokens, IReadOnlyList<NFT> Nfts, Portfolio.PortfolioState State)
{
    public abstract record PortfolioState
    {
        public sealed record Complete : PortfolioState;
        /// <summary>The indexer has more than was fetched; older holdings may be missing.</summary>
        public sealed record Partial(int Fetched) : PortfolioState;
        public sealed record Unavailable(string Reason) : PortfolioState;
    }

    public static readonly Portfolio Empty = new([], [], new PortfolioState.Complete());

    /// <summary>Every holding tagged as Etherlink's.</summary>
    public Portfolio OnLayer2() => new(Tokens.Select(t => t.OnLayer2()).ToList(), Nfts.Select(n => n.OnLayer2()).ToList(), State);

    /// <summary>
    /// This (layer 1) portfolio with Etherlink's holdings added: tokens appended, NFTs of both
    /// layers newest first so they intermingle. The state stays layer 1's: an unavailable
    /// layer 1 indexer keeps the last known lists, Etherlink's included.
    /// </summary>
    public Portfolio Adding(Portfolio other) => new([.. Tokens, .. other.Tokens], NewestFirst([.. Nfts, .. other.Nfts]), State);

    /// <summary><c>nfts</c> by date, newest first; undated ones keep their place after the dated (the sort is stable).</summary>
    public static IReadOnlyList<NFT> NewestFirst(IReadOnlyList<NFT> nfts) =>
        nfts.OrderBy(n => n.Date is null ? 1 : 0).ThenByDescending(n => n.Date ?? DateTimeOffset.MinValue).ToList();

    public bool Equals(Portfolio? other) =>
        other is not null && Tokens.SequenceEqual(other.Tokens) && Nfts.SequenceEqual(other.Nfts) && State == other.State;
    public override int GetHashCode() => HashCode.Combine(Tokens.Count, Nfts.Count, State);
}

public sealed record SignedPayload(string PublicKey, string Signature);

/// <summary>
/// A layer 1 deposit into a TzEL deposit pool: the ticketer to call, the rollup it feeds, the
/// pool (<c>pubkey_hash</c>, hex) and the tez to attach.
/// </summary>
public sealed record ShieldDeposit(Address Ticketer, string Rollup, string PubkeyHash, decimal Amount);

/// <summary>
/// A rollup outbox message to execute on layer 1: the rollup, the cemented commitment the
/// rollup node proved it against and that proof (hex).
/// </summary>
public sealed record OutboxExecution(string Rollup, string CementedCommitment, string OutputProof);

/// <summary>
/// Whether a tz account's address on Etherlink's EVM side exists on chain. The address itself
/// is a pure function of the tz address (<c>EtherlinkAlias</c>), but the rollup only creates the
/// account behind it, with the forwarder that passes tez on to the tz account, when the
/// account makes its first cross-interface call. Before that, the gateway's <c>resolveAddress</c>
/// view reports the address as derived (1) rather than recorded (0), and tez sent to it sit at
/// an address nobody controls.
/// </summary>
public abstract record EtherlinkAliasStatus(string? EvmAddress)
{
    /// <summary>Recorded on chain: tez sent to the alias reach the account.</summary>
    public sealed record Linked(string EvmAddress) : EtherlinkAliasStatus(EvmAddress);
    /// <summary>Only derived so far: the account must link itself first.</summary>
    public sealed record Unlinked(string EvmAddress) : EtherlinkAliasStatus(EvmAddress);
    /// <summary>
    /// The node still answers the alias from before Etherlink 8.0 (<c>EtherlinkAlias.LegacyAddressFor</c>):
    /// the network has not upgraded, so no alias is shown or linked until it does.
    /// </summary>
    public sealed record AwaitingUpgrade() : EtherlinkAliasStatus((string?)null);

    public bool IsLinked => this is Linked;
}

/// <summary>Errors the UI distinguishes from generic failures. Equal when kind and payload match, like the Swift enum.</summary>
public abstract class ChainError(string message) : Exception(message), IEquatable<ChainError>
{
    /// <summary>The node has no record of this account: it has never received tez on this network.</summary>
    public sealed class AccountNotOnChain(Address address) : ChainError("Key not found on chain")
    {
        public Address Address { get; } = address;
    }
    /// <summary>The password did not decrypt the wallet's key.</summary>
    public sealed class WrongPassphrase() : ChainError("Incorrect password for this account.");
    /// <summary>The user declined on the Ledger.</summary>
    public sealed class LedgerDeclined() : ChainError("Declined on the Ledger.");
    /// <summary>The Ledger is showing the dashboard or another app.</summary>
    public sealed class LedgerAppNotOpen() : ChainError("Open the Tezos app on your Ledger and try again.");
    /// <summary>The Ledger is locked (PIN screen).</summary>
    public sealed class LedgerLocked() : ChainError("Unlock your Ledger and try again.");
    /// <summary>No Ledger on USB.</summary>
    public sealed class LedgerNotConnected() : ChainError("No Ledger is connected. Plug it in, unlock it and open the Tezos app.");
    /// <summary>The connected Ledger derives a different key at this path (wrong device or seed).</summary>
    public sealed class LedgerWrongDevice(string detail) : ChainError(detail);
    /// <summary>The secret key on disk does not derive the account's address (edited or swapped directory).</summary>
    public sealed class KeyAddressMismatch(string detail) : ChainError(detail);
    /// <summary>The network has Etherlink off or no Etherlink node to ask.</summary>
    public sealed class NoEtherlinkNode() : ChainError($"{Brand.L2} is not enabled for this network.");
    /// <summary>The network has no known bridge contract for depositing to Etherlink.</summary>
    public sealed class NoEtherlinkBridge() : ChainError($"Signet knows no {Brand.L2} bridge for this network.");
    /// <summary>Asked of a layer 1 service: alias status and linking live on the Layer 2 node.</summary>
    public sealed class NotALayer2Service() : ChainError("This needs the Layer 2 node.");
    /// <summary>The Layer 2 node still derives EVM aliases as before Etherlink 8.0.</summary>
    public sealed class EtherlinkAliasNotUpgraded()
        : ChainError($"This network has not upgraded to {Brand.L2} 8.0 yet, which changes the account's address on the EVM side. Linking waits for the upgrade.");
    /// <summary>A token transfer with no tokens, a bad contract, token id or amount, or an amount of 0.</summary>
    public sealed class InvalidTokenTransfer()
        : ChainError($"Choose at least one token and a whole number of editions, up to {TokenTransferRequest.MaxTokens} tokens at once.");
    /// <summary>A node answered with another chain's id than the one pinned for it (S12).</summary>
    public sealed class WrongChain(string expected, string found) : ChainError($"The node serves chain {found}, not {expected}.");
    /// <summary>
    /// Estimating an unrevealed tz4 account's operation: the reveal needs the key's BLS proof of
    /// possession, which only the secret key can make (<c>ChainService.ProofOfPossession</c>).
    /// </summary>
    public sealed class ProofOfPossessionRequired() : ChainError("This account's first operation reveals its key with a proof of possession, which needs the secret key.");
    /// <summary>
    /// The node refused to simulate because the source cannot pay: it holds no tez on this
    /// network (<c>empty_implicit_contract</c>) or too little for the fee (<c>balance_too_low</c>).
    /// </summary>
    public sealed class CannotPayFee() : ChainError("This account holds no tez on this network, or too little to pay the fee.");

    public bool Equals(ChainError? other) =>
        other is not null && other.GetType() == GetType() && other.Message == Message &&
        (this as AccountNotOnChain)?.Address == (other as AccountNotOnChain)?.Address;
    public override bool Equals(object? obj) => Equals(obj as ChainError);
    public override int GetHashCode() => HashCode.Combine(GetType(), Message);

    /// <summary>
    /// Recognises the bridge's error text for the cases above, so every signing path maps them
    /// the same way (<c>TaquitoBridge.BridgeError.Typed</c> is the one place that applies it).
    /// </summary>
    public static ChainError? FromBridgeMessage(string message)
    {
        var lower = message.ToLowerInvariant();
        bool Has(params string[] parts) => parts.Any(lower.Contains);
        if (Has("decrypt", "passphrase")) return new WrongPassphrase();
        if (Has("0x6985", "denied by the user", "conditions_of_use_not_satisfied")) return new LedgerDeclined();
        if (Has("0x5515", "locked_device", "locked device")) return new LedgerLocked();
        if (Has("0x6e00", "0x6d00", "0x6511", "0x6e01", "0x6d02", "cla_not_supported", "ins_not_supported")) return new LedgerAppNotOpen();
        if (Has("no ledger is connected", "was unplugged")) return new LedgerNotConnected();
        if (Has("does not hold this key")) return new LedgerWrongDevice(message);
        if (Has("does not derive the account's address")) return new KeyAddressMismatch(message);
        if (Has("proof of possession required")) return new ProofOfPossessionRequired();
        if (Has("empty_implicit_contract", "empty implicit contract", "balance_too_low", "subtraction_underflow")) return new CannotPayFee();
        return null;
    }
}
