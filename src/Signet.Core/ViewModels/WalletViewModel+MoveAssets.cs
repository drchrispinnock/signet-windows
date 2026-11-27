using Signet.Models;
using Signet.Services;

namespace Signet.ViewModels;

/// <summary>
/// Move assets: everything one of our accounts holds goes to another account in the list, tez,
/// fungible tokens, NFTs and (on mainnet) the Tezos Domains names it owns, pointed at the new
/// account, on Tezos and (with Layer 2 on) on Etherlink.
/// Each layer is one operation group, the token and NFT transfers first and the tez sweep last
/// (<c>TokenTransferRequest.TezMutez</c>), under one signature, with the approved limits (S14) and
/// bound to the context it was planned in (S31). A layer holding more than
/// <c>TokenTransferRequest.MaxTokens</c> NFTs takes several groups, the sweep riding on the last.
/// An account with staked or unstaking tez, or a registered baker, is refused: those tez
/// cannot be moved by a transfer, and a baker's account cannot be emptied.
/// </summary>
public sealed partial class WalletViewModel
{
    public abstract class MoveAssetsError(string message) : Exception(message), IEquatable<MoveAssetsError>
    {
        public sealed class SameAccount() : MoveAssetsError("Choose two different accounts.");
        public sealed class SourceCannotSign() : MoveAssetsError("Signet cannot sign for the account the assets would leave.");
        public sealed class NotInList() : MoveAssetsError("Both accounts must be in your list of accounts and address book.");
        public sealed class Contract() : MoveAssetsError("Assets can only move between accounts, not into or out of a contract.");
        public sealed class Staked(string alias, decimal staked, decimal unstaking) : MoveAssetsError(
            $"“{alias}” has " + string.Join(" and ", new[]
            {
                staked > 0 ? $"{AssetBalance.Format(staked, "tz")} staked" : null,
                unstaking > 0 ? $"{AssetBalance.Format(unstaking, "tz")} unstaking" : null,
            }.OfType<string>())
            + ". Staked tez cannot be moved by a transfer: unstake, wait for the tez to be finalizable, finalize them in Stake, then move the assets. Nothing was moved.");
        public sealed class Baker(string alias) : MoveAssetsError($"“{alias}” is a registered baker, and a baker's account cannot be emptied. Nothing was moved.");
        public sealed class NftsUnknown(string layer, string reason)
            : MoveAssetsError($"Signet could not list every NFT on {layer} ({reason}), so it will not empty the account and leave them without tez for fees. Nothing was moved.");
        public sealed class DomainsUnknown(string reason)
            : MoveAssetsError($"Signet could not list the account's Tezos Domains names ({reason}), so it will not empty the account and leave them with no tez to move them later. Nothing was moved.");
        public sealed class CannotPayFees(string layer) : MoveAssetsError($"There is not enough tez on {layer} to pay for moving its NFTs. Nothing was moved.");
        public sealed class NothingToMove() : MoveAssetsError("There is nothing to move: no tez, tokens or NFTs that can be transferred.");

        public bool Equals(MoveAssetsError? other) => other is not null && other.GetType() == GetType() && other.Message == Message;
        public override bool Equals(object? obj) => Equals(obj as MoveAssetsError);
        public override int GetHashCode() => HashCode.Combine(GetType(), Message);
    }

    /// <summary>What will move, layer by layer, and the context it was planned in.</summary>
    /// <param name="Notes">Things the plan leaves out, worded for the review (a layer the destination cannot use…).</param>
    public sealed record MoveAssetsPlan(Wallet Source, Wallet Destination, BridgeContextInfo Context, IReadOnlyList<MoveAssetsPlan.Layer> Layers, IReadOnlyList<string> Notes)
    {
        public sealed record Batch(TokenTransferRequest Request, TokenTransferEstimate Estimate);

        /// <param name="Balance">Spendable tez on this layer when planned.</param>
        /// <param name="Tez">Tez that arrives at the destination.</param>
        /// <param name="LeftBehind">NFTs whose metadata says they cannot be transferred; they stay behind.</param>
        /// <param name="Tokens">Fungible tokens moved, all of each.</param>
        /// <param name="TokensLeftBehind">Tokens whose exact balance the indexer did not give; they stay behind.</param>
        /// <param name="Domains">Tezos Domains names moved, each pointed at the destination.</param>
        /// <param name="DomainsLeftBehind">Names the account owns that have expired, and names that only point at it.</param>
        public sealed record Layer(int LayerNumber, string Name, Network Network, IChainService Chain, decimal Balance, decimal Tez,
                                   IReadOnlyList<NFT> Nfts, IReadOnlyList<NFT> LeftBehind, IReadOnlyList<AssetBalance> Tokens,
                                   IReadOnlyList<AssetBalance> TokensLeftBehind, IReadOnlyList<TezosDomain> Domains,
                                   IReadOnlyList<TezosDomain> DomainsLeftBehind, IReadOnlyList<Batch> Batches)
        {
            /// <summary>Fees and storage burn of every group on this layer.</summary>
            public decimal Cost => Batches.Sum(b => b.Estimate.Total);
            public int Editions => Nfts.Sum(n => (int)n.Balance);
        }

        public int BatchCount => Layers.Sum(l => l.Batches.Count);
    }

    /// <summary>One operation group carried out.</summary>
    public sealed record MoveAssetsStep(int Layer, int Index, string Hash, int Level, Uri? ExplorerURL)
    {
        public string Id => $"{Layer}:{Index}";
    }

    /// <summary>Accounts the assets can leave: implicit accounts Signet can sign for.</summary>
    public IReadOnlyList<Wallet> MoveSources => Wallets.Where(w => w.KeyKind.CanSign() && !w.Address.IsContract).ToList();

    /// <summary>Accounts the assets can go to: any other implicit account in the list or address book.</summary>
    public IReadOnlyList<Wallet> MoveDestinations(Wallet? source) =>
        Wallets.Where(w => !w.Address.IsContract && w.Address != source?.Address).ToList();

    /// <summary>The Move assets item: there is an account to move from and another to move to.</summary>
    public bool CanMoveAssets => MoveSources.Any(s => MoveDestinations(s).Count > 0);

    /// <summary>Whether the destination is one Signet signs for, so the move can be undone from here.</summary>
    public static bool HoldsKey(Wallet wallet) => wallet.KeyKind.CanSign();

    /// <summary>Reads both layers, refuses what cannot be moved and estimates every group. Nothing is signed.</summary>
    public async Task<MoveAssetsPlan> PlanMoveAssets(Wallet source, Wallet destination)
    {
        if (source.Address == destination.Address) throw new MoveAssetsError.SameAccount();
        if (!source.KeyKind.CanSign()) throw new MoveAssetsError.SourceCannotSign();
        if (source.Address.IsContract || destination.Address.IsContract) throw new MoveAssetsError.Contract();
        if (!IsListed(source) || !IsListed(destination)) throw new MoveAssetsError.NotInList();
        var context = OperationContextFor(source);
        var network = Network;
        var chain = ChainService;

        // Layer 1: stop on staked or unstaking tez, and on a baker.
        decimal spendable;
        try
        {
            var balance = await chain.TezBalanceFor(source.Address);
            var unstaking = balance.UnstakedFrozen + balance.UnstakedFinalizable;
            if (balance.Staked > 0 || unstaking > 0) throw new MoveAssetsError.Staked(source.Alias, balance.Staked, unstaking);
            spendable = balance.Spendable;
        }
        catch (ChainError.AccountNotOnChain)
        {
            spendable = 0;
        }
        if (spendable > 0 && (await chain.DelegateInfoFor(source.Address)).Baker is not null) throw new MoveAssetsError.Baker(source.Alias);
        var l1Holdings = Holdings(await chain.PortfolioFor(source.Address), network.Name);
        IReadOnlyList<TezosDomain> names = [];
        if (network.TezosDomainsURL is not null)
        {
            try { names = await chain.TezosDomainsFor(source.Address) ?? []; }
            catch (Exception e) { throw new MoveAssetsError.DomainsUnknown(e.Message); }
        }

        var layers = new List<MoveAssetsPlan.Layer>();
        var notes = new List<string>();
        if (await PlanLayer(1, network.Name, network, chain, source, destination.Address, spendable, l1Holdings.Nfts, l1Holdings.Tokens, names) is { } first) layers.Add(first);

        // Layer 2, while it is on and the source can use it.
        if (network.HasL2 && source.Address.IsUsableOnEtherlink && network.Layer2 is { } l2Network && Layer2Chain is { } l2Chain)
        {
            var name = network.L2Name;
            var l2Spendable = await chain.EtherlinkBalanceFor(source.Address);
            var portfolio = await l2Chain.PortfolioFor(source.Address);
            var l2 = Holdings(portfolio.OnLayer2(), name);
            if (l2Spendable > 0 || l2.Nfts.Count > 0 || l2.Tokens.Count > 0)
            {
                if (destination.Address.IsUsableOnEtherlink)
                {
                    if (await PlanLayer(2, name, l2Network, l2Chain, source, destination.Address, l2Spendable, l2.Nfts, l2.Tokens, []) is { } second) layers.Add(second);
                }
                else
                {
                    notes.Add($"Holdings on {name} stay where they are: {name} accepts only tz1, tz2 and tz3 accounts, and “{destination.Alias}” is a {destination.Address.Value[..3]}.");
                }
            }
        }
        if (layers.Count == 0) throw new MoveAssetsError.NothingToMove();
        // The account, network, node or directory may have changed while the nodes were asked.
        if (OperationContextFor(source) != context) throw new WalletError.ContextChanged();
        return new MoveAssetsPlan(source, destination, context, layers, notes);
    }

    /// <summary>
    /// Carries the plan out group by group, waiting for each block before the next (a pending
    /// operation blocks the account's next signing, S15). <c>progress</c> hears of each one done. A
    /// failure part way leaves what was done done; the error says nothing about the rest.
    /// </summary>
    public async Task MoveAssets(MoveAssetsPlan plan, string? passphrase, Action<MoveAssetsStep> progress)
    {
        foreach (var layer in plan.Layers)
        {
            for (var index = 0; index < layer.Batches.Count; index++)
            {
                var batch = layer.Batches[index];
                if (OperationContextFor(plan.Source) != plan.Context || !IsListed(plan.Source) || !IsListed(plan.Destination)) throw new WalletError.ContextChanged();
                if (!batch.Request.IsValid || batch.Request.To != plan.Destination.Address ||
                    batch.Estimate.Limits.Operations.Count != batch.Request.OperationCount) throw new ChainError.InvalidTokenTransfer();
                var signer = SigningKeyFor(plan.Source, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
                var sent = await layer.Chain.SendTokenTransfer(batch.Request, plan.Source, signer, batch.Estimate.Limits);
                int level;
                try { level = await layer.Chain.WaitForConfirmation(sent.Hash); }
                catch (Exception) when (!sent.Injected) { throw new WalletError.OutcomeUnknown(sent.Hash); }
                progress(new MoveAssetsStep(layer.LayerNumber, index, sent.Hash, level, layer.Network.ExplorerURLForOperation(sent.Hash)));
            }
        }
        await RefreshAfterOperation();
    }

    // ---- Planning ----

    private bool IsListed(Wallet wallet) => Wallets.Any(w => w.Id == wallet.Id && w.Address == wallet.Address);

    /// <summary>
    /// Every NFT and fungible token of a complete listing; an indexer that is off, unreachable
    /// or cut short is an error, since emptying the account would strand whatever was not listed.
    /// </summary>
    private static (IReadOnlyList<NFT> Nfts, IReadOnlyList<AssetBalance> Tokens) Holdings(Portfolio portfolio, string layer) => portfolio.State switch
    {
        Portfolio.PortfolioState.Complete => (portfolio.Nfts, portfolio.Tokens),
        Portfolio.PortfolioState.Partial partial => throw new MoveAssetsError.NftsUnknown(layer, $"the indexer holds more than the {partial.Fetched} read"),
        Portfolio.PortfolioState.Unavailable unavailable => throw new MoveAssetsError.NftsUnknown(layer, unavailable.Reason),
        _ => throw new MoveAssetsError.NftsUnknown(layer, "unknown"),
    };

    /// <summary>
    /// One layer's groups: NFTs in groups of at most <c>MaxTokens</c>, the tez sweep on the last.
    /// The sweep is priced with a 1 mutez placeholder (gas and storage do not depend on the
    /// amount), then the amount is the spendable tez less every group's fee and storage burn.
    /// null when the layer holds nothing to move.
    /// </summary>
    private static async Task<MoveAssetsPlan.Layer?> PlanLayer(int layer, string name, Network network, IChainService chain, Wallet source, Address destination, decimal spendable, IReadOnlyList<NFT> nfts, IReadOnlyList<AssetBalance> tokens, IReadOnlyList<TezosDomain> domains)
    {
        var movable = nfts.Where(n => n.IsTransferable && n.Balance >= 1).ToList();
        var leftBehind = nfts.Where(n => !n.IsTransferable).ToList();
        var tokenTransfers = tokens
            .Select(token => (Token: token, Transfer: token.RawAmount is { } raw && raw != "0" ? TokenTransfer.FromToken(token, raw) : null))
            .Where(pair => pair.Transfer is { IsValid: true })
            .ToList();
        var movedTokens = tokenTransfers.Select(pair => pair.Token).ToList();
        var tokensLeft = tokens.Where(token => token.RawAmount != "0" && !movedTokens.Contains(token)).ToList();
        // Names the account owns, each handed over and pointed at the destination: the record
        // updates must run while the account still owns them, so they all go in the first group.
        var domainParts = domains
            .Select(domain => (Domain: domain, Parts: domain.TransferParts(source.Address, destination, pointAtRecipient: true)))
            .Where(pair => pair.Parts is not null)
            .ToList();
        var movedDomains = domainParts.Select(pair => pair.Domain).ToList();
        var domainsLeft = domains.Where(d => !movedDomains.Contains(d)).ToList();
        var records = domainParts.SelectMany(pair => pair.Parts!.Value.Records).ToList();
        var transfers = tokenTransfers.Select(pair => pair.Transfer!)
            .Concat(domainParts.SelectMany(pair => pair.Parts!.Value.Transfers))
            .Concat(movable.Select(n => new TokenTransfer(n, (int)n.Balance)))
            .ToList();
        var chunks = transfers.Chunk(TokenTransferRequest.MaxTokens).Select(c => (IReadOnlyList<TokenTransfer>)c.ToList()).ToList();
        if (chunks.Count == 0) chunks.Add([]);
        var spendableMutez = long.TryParse(Mutez.FromTez(spendable), out var s) ? s : 0;
        if (spendableMutez <= 0 && transfers.Count == 0 && records.Count == 0) return null;
        TokenTransferRequest Request(int index, string? tez = null) =>
            new(destination, chunks[index], tez) { Records = index == 0 ? records : [] };

        var batches = new List<MoveAssetsPlan.Batch>();
        for (var index = 0; index < chunks.Count - 1; index++)
        {
            var request = Request(index);
            batches.Add(new(request, await chain.EstimateTokenTransfer(request, source)));
        }
        var lastIndex = chunks.Count - 1;
        decimal tez = 0;
        if (spendableMutez > 0)
        {
            var priced = await chain.EstimateTokenTransfer(Request(lastIndex, "1"), source);
            var cost = batches.Sum(b => b.Estimate.Total) + priced.Total;
            var amount = spendableMutez - (long.TryParse(Mutez.FromTez(cost), out var c) ? c : long.MaxValue);
            if (amount > 0)
            {
                batches.Add(new(Request(lastIndex, amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), priced));
                tez = amount / Mutez.PerTez;
            }
        }
        if (tez == 0 && (chunks[lastIndex].Count > 0 || (lastIndex == 0 && records.Count > 0)))
        {
            var request = Request(lastIndex);
            batches.Add(new(request, await chain.EstimateTokenTransfer(request, source)));
        }
        if (batches.Count == 0) return null;
        var plan = new MoveAssetsPlan.Layer(layer, name, network, chain, spendable, tez, movable, leftBehind, movedTokens, tokensLeft, movedDomains, domainsLeft, batches);
        if (plan.Cost + tez > spendable) throw new MoveAssetsError.CannotPayFees(name);
        return plan;
    }
}
