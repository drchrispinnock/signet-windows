using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

/// <summary>
/// Move assets: which accounts are offered, the refusals (staked, baker, an incomplete NFT
/// listing), the plan's groups with the tez sweep last, and the run bound to its context.
/// </summary>
public class MoveAssetsTests
{
    private const string Contract = "KT1RJ6PbjHpwc3M5rw5s2Nbmefwbuwbdxton";
    private static readonly Wallet Main = new("Main", new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb"), keyKind: KeyKind.Unencrypted);
    private static readonly Wallet Book = new("Friend", new Address("tz1dCaMnnMJk76UodjewCK67ABiXWjcKj73N"), keyKind: KeyKind.None);

    /// <summary>A chain whose balance, NFTs and baker state the test sets; sends are recorded.</summary>
    private sealed class Chain : TestChainService
    {
        private readonly Lock gate = new();
        private readonly List<TokenTransferRequest> sent = [];
        public TezBalance Balance = new(10);
        public List<NFT> NftList = [];
        public List<AssetBalance> TokenList = [];
        public List<TezosDomain> DomainList = [];
        public bool DomainsFail;
        public override Task<IReadOnlyList<TezosDomain>?> TezosDomainsFor(Address address) =>
            DomainsFail ? throw new HttpRequestException("cannot connect to host") : Task.FromResult<IReadOnlyList<TezosDomain>?>(DomainList);
        public Portfolio.PortfolioState State = new Portfolio.PortfolioState.Complete();
        public bool IsBaker;
        public IReadOnlyList<TokenTransferRequest> Sent { get { lock (gate) return sent.ToList(); } }

        public override Task<TezBalance> TezBalanceFor(Address address) => Task.FromResult(Balance);
        public override Task<Portfolio> PortfolioFor(Address address) => Task.FromResult(new Portfolio(TokenList, NftList, State));
        public override Task<DelegateInfo> DelegateInfoFor(Address address) => Task.FromResult(IsBaker
            ? new DelegateInfo(address, new DelegateInfo.BakerRecord(false, null, null, [], null, []), null)
            : new DelegateInfo(null, null, null));
        public override Task<SentOperation> SendTokenTransfer(TokenTransferRequest request, Wallet wallet, SigningKey signer, BatchLimits limits)
        {
            int count;
            lock (gate) { sent.Add(request); count = sent.Count; }
            return Task.FromResult(new SentOperation($"ooMove{count}"));
        }
    }

    [Fact]
    public async Task TokensMoveWithTheNFTsAndTheTezIsSweptLast()
    {
        var gine = new AssetBalance($"{TokenTransferTests.Fa2}:0", new AssetBalance.AssetKind.Token(TokenTransferTests.Fa2, "0"), "Aubergine", "GINE", 30_000) { Standard = "fa2", RawAmount = "30000000000", Decimals = 6 };
        var rice = new AssetBalance($"{TokenTransferTests.Fa12}:0", new AssetBalance.AssetKind.Token(TokenTransferTests.Fa12, "0"), "RICE", "RICE", 1) { Standard = "fa1.2", RawAmount = "10", Decimals = 1 };
        var unknown = new AssetBalance("KT1MZg99PxMDEENwB4Fi64xkqAVh5d1rv8Z9:0", new AssetBalance.AssetKind.Token("KT1MZg99PxMDEENwB4Fi64xkqAVh5d1rv8Z9", "0"), "PEPE", "PEPE", 5) { Standard = "fa2" };
        var chain = new Chain { NftList = [Nft(1)], TokenList = [gine, rice, unknown] };
        var model = MakeModel(chain);
        var plan = await model.PlanMoveAssets(Main, Book);
        var layer = plan.Layers[0];
        Assert.True(layer.Tokens.Select(t => t.Symbol).SequenceEqual(["GINE", "RICE"]) && layer.TokensLeftBehind.Select(t => t.Symbol).SequenceEqual(["PEPE"]));
        var request = layer.Batches[^1].Request;
        Assert.Equal(["30000000000", "10", "1"], request.Transfers.Select(t => t.Amount));
        Assert.True(request.Transfers[1].IsFA12 && request.TezMutez is not null);
        Assert.Equal([TokenTransferTests.Fa2, TokenTransferTests.Fa12, Contract], request.Contracts);
    }

    [Fact]
    public async Task OwnedNamesMoveInTheFirstGroupPointedAtTheDestination()
    {
        var chain = new Chain
        {
            DomainList =
            [
                DomainTransferTests.Name("main.tez", owner: Main.Address, address: Main.Address),
                DomainTransferTests.Name("theirs.tez", owner: Book.Address, address: Main.Address),
                DomainTransferTests.Name("old.tez", owner: Main.Address, expires: DateTimeOffset.Now.AddMinutes(-1)),
            ],
            NftList = Enumerable.Range(1, 150).Select(i => Nft(i)).ToList(),
        };
        var model = MakeModel(chain);
        model.SwitchNetwork(Network.Mainnet);
        var plan = await model.PlanMoveAssets(Main, Book);
        var layer = plan.Layers[0];
        Assert.Equal(["main.tez"], layer.Domains.Select(d => d.Name));
        Assert.Equal(new HashSet<string> { "theirs.tez", "old.tez" }, layer.DomainsLeftBehind.Select(d => d.Name).ToHashSet());
        Assert.Equal(2, layer.Batches.Count);
        Assert.Equal([Book.Address.Value], layer.Batches[0].Request.Records.Select(r => r.Address));
        Assert.Equal(TezosDomain.Registry, layer.Batches[0].Request.Transfers[0].Contract);
        Assert.True(layer.Batches[1].Request.Records.Count == 0 && layer.Batches[1].Request.TezMutez is not null);
        await model.MoveAssets(plan, null, _ => { });
        Assert.Single(chain.Sent[0].Records);
    }

    [Fact]
    public async Task AnUnreadableNameListStopsTheMoveOnMainnet()
    {
        var chain = new Chain { DomainsFail = true };
        var model = MakeModel(chain);
        model.SwitchNetwork(Network.Mainnet);
        await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.DomainsUnknown>(() => model.PlanMoveAssets(Main, Book));
        Assert.Empty(chain.Sent);
    }

    private static NFT Nft(int id, decimal editions = 1, bool transferable = true) =>
        new NFT($"{Contract}:{id}", Contract, $"{id}", $"NFT {id}", editions, thumbnailURL: null) { IsTransferable = transferable };

    private static WalletViewModel MakeModel(Chain chain)
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(Main, "edskX");
        store.AddWatchOnly(Book);
        store.AddContract(new MultisigContract("Vault", new Address(Contract)));
        return new WalletViewModel(chain: chain, walletStore: store, stateStore: new InMemoryAppStateStore()).Layer2Off();
    }

    [Fact]
    public void TheSweepIsPartOfTheTokenRequest()
    {
        var to = Book.Address;
        Assert.True(new TokenTransferRequest(to, [], "5").IsValid);
        Assert.Equal(1, new TokenTransferRequest(to, [], "5").OperationCount);
        Assert.Equal(2, new TokenTransferRequest(to, [new TokenTransfer(Contract, "1", "1")], "5").OperationCount);
        foreach (var bad in new[] { "0", "05", "-1", "1.5", "", "9007199254740993" })
            Assert.False(new TokenTransferRequest(to, [], bad).IsValid, bad);
        Assert.False(new TokenTransferRequest(TokenTransferRequest.BurnAddress, [], "5").IsValid);
        Assert.False(new TokenTransferRequest(to, []).IsValid);
    }

    [Fact]
    public void AccountsOnOfferAreOursToMoveFromAndAnyAccountToMoveTo()
    {
        var model = MakeModel(new Chain());
        Assert.Equal(["Main"], model.MoveSources.Select(w => w.Alias));
        Assert.Equal(["Friend"], model.MoveDestinations(Main).Select(w => w.Alias));
        Assert.True(model.CanMoveAssets);
        Assert.True(WalletViewModel.HoldsKey(Main) && !WalletViewModel.HoldsKey(Book));
    }

    [Fact]
    public async Task StakedTezABakerOrAnIncompleteListingStopTheMove()
    {
        var chain = new Chain();
        var model = MakeModel(chain);
        chain.Balance = new TezBalance(10, Staked: 5);
        Assert.Equal(new WalletViewModel.MoveAssetsError.Staked("Main", 5, 0), await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.Staked>(() => model.PlanMoveAssets(Main, Book)));
        chain.Balance = new TezBalance(10, UnstakedFinalizable: 2);
        Assert.Equal(new WalletViewModel.MoveAssetsError.Staked("Main", 0, 2), await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.Staked>(() => model.PlanMoveAssets(Main, Book)));
        chain.Balance = new TezBalance(10);
        chain.IsBaker = true;
        await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.Baker>(() => model.PlanMoveAssets(Main, Book));
        chain.IsBaker = false;
        chain.State = new Portfolio.PortfolioState.Partial(500);
        await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.NftsUnknown>(() => model.PlanMoveAssets(Main, Book));
        chain.State = new Portfolio.PortfolioState.Complete();
        // Wrong way round, or into a contract: refused before the chain is asked.
        await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.SourceCannotSign>(() => model.PlanMoveAssets(Book, Main));
        await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.SameAccount>(() => model.PlanMoveAssets(Main, Main));
        chain.Balance = new TezBalance(0);
        await Assert.ThrowsAsync<WalletViewModel.MoveAssetsError.NothingToMove>(() => model.PlanMoveAssets(Main, Book));
        Assert.Empty(chain.Sent);
    }

    [Fact]
    public async Task ThePlanSweepsTheTezLastAndLeavesSoulboundTokens()
    {
        var chain = new Chain { NftList = [Nft(1), Nft(2, editions: 3), Nft(3, transferable: false)] };
        var model = MakeModel(chain);
        var plan = await model.PlanMoveAssets(Main, Book);
        var layer = Assert.Single(plan.Layers);
        Assert.Single(layer.Batches);
        Assert.True(layer.Nfts.Count == 2 && layer.Editions == 4);
        Assert.Equal(["3"], layer.LeftBehind.Select(n => n.TokenId));
        var request = layer.Batches[0].Request;
        Assert.Equal([new TokenTransfer(Contract, "1", "1"), new TokenTransfer(Contract, "2", "3")], request.Transfers);
        // 10 tez less the estimate's 0.001 tez.
        Assert.True(request.TezMutez == "9999000" && layer.Tez == 9.999m);
        Assert.Equal(request.OperationCount, layer.Batches[0].Estimate.Limits.Operations.Count);
    }

    [Fact]
    public async Task ManyNFTsTakeSeveralGroupsWithTheSweepOnTheLast()
    {
        var chain = new Chain { NftList = Enumerable.Range(1, 150).Select(i => Nft(i)).ToList() };
        var model = MakeModel(chain);
        var plan = await model.PlanMoveAssets(Main, Book);
        var batches = Assert.Single(plan.Layers).Batches;
        Assert.Equal([100, 50], batches.Select(b => b.Request.Count));
        Assert.True(batches[0].Request.TezMutez is null && batches[1].Request.TezMutez == "9998000");
        await model.MoveAssets(plan, null, _ => { });
        Assert.Equal(batches.Select(b => b.Request), chain.Sent);
    }

    [Fact]
    public async Task TheMoveRunsInItsOwnContextOnly()
    {
        var chain = new Chain { NftList = [Nft(1)] };
        var model = MakeModel(chain);
        var plan = await model.PlanMoveAssets(Main, Book);
        var steps = new List<WalletViewModel.MoveAssetsStep>();
        await model.MoveAssets(plan, null, steps.Add);
        Assert.True(steps.Select(s => s.Hash).SequenceEqual(["ooMove1"]) && chain.Sent.Count == 1);
        // Another network since planning: nothing more is sent.
        var again = await model.PlanMoveAssets(Main, Book);
        model.SwitchNetwork(model.Network.Name == Network.Shadownet.Name ? Network.Mainnet : Network.Shadownet);
        await Assert.ThrowsAsync<WalletViewModel.WalletError.ContextChanged>(() => model.MoveAssets(again, null, _ => { }));
        Assert.Single(chain.Sent);
    }
}
