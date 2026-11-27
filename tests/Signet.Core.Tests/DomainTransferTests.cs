using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

/// <summary>
/// Tezos Domains transfers: what hands a name over (its FA2 token, with <c>update_record</c> first to
/// point it at the recipient; a subdomain's record alone), the record data kept, the API's
/// token id and data read, the request the bridge is given, and Move assets taking names along.
/// </summary>
public class DomainTransferTests
{
    public static readonly Address Me = new("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb");
    private static readonly Address Them = new("tz1dCaMnnMJk76UodjewCK67ABiXWjcKj73N");
    private static readonly Address Other = new("tz3WXYtyDUNL91qfiCJtVUX746QpNv5i5ve5");
    private static readonly DateTimeOffset Later = DateTimeOffset.Now.AddDays(365);
    private static readonly Dictionary<string, string> Website = new() { ["openid:website"] = "2268" };

    public static TezosDomain Name(string name, Address? owner = null, Address? address = null, int? tokenId = 143032, DateTimeOffset? expires = null, bool noAddress = false, bool noExpiry = false) =>
        new(name, noAddress ? null : address ?? Me, owner ?? Me, noExpiry ? null : expires ?? Later, false) { TokenId = tokenId, Data = Website };

    [Fact]
    public void ASecondLevelNameMovesAsItsTokenAndIsPointedAtTheRecipientFirst()
    {
        var parts = Name("captstake.tez").TransferParts(Me, Them, pointAtRecipient: true)!.Value;
        Assert.Equal([new TokenTransfer(TezosDomain.Registry, "143032", "1")], parts.Transfers);
        Assert.Equal([new DomainRecordUpdate(TezosDomain.UpdateRecordProxy, "captstake.tez", Them.Value, Me.Value, Website)], parts.Records);
        var request = new TokenTransferRequest(Them, parts.Transfers) { Records = parts.Records };
        Assert.True(request.IsValid && request.OperationCount == 2 && request.ExtraBridgeArguments.Count == 2 && request.ExtraBridgeArguments[0] == "");
        // Left pointing where it was: the token alone.
        var plain = Name("captstake.tez").TransferParts(Me, Them, pointAtRecipient: false)!.Value;
        Assert.True(plain.Records.Count == 0 && plain.Transfers.Count == 1);
    }

    [Fact]
    public void ASubdomainIsHandedOverByItsRecord()
    {
        var sub = Name("shop.captstake.tez", address: Other, tokenId: null, noExpiry: true);
        var pointed = sub.TransferParts(Me, Them, pointAtRecipient: true)!.Value;
        Assert.True(pointed.Transfers.Count == 0 && pointed.Records[0].Owner == Them.Value && pointed.Records[0].Address == Them.Value);
        var kept = sub.TransferParts(Me, Them, pointAtRecipient: false)!.Value;
        Assert.Equal(Other.Value, kept.Records[0].Address);
        Assert.Equal(Website, kept.Records[0].Data);
        Assert.True(new TokenTransferRequest(Them, []) { Records = kept.Records }.IsValid);
    }

    [Fact]
    public void OnlyALiveNameTheAccountOwnsCanBeHandedOver()
    {
        Assert.Null(Name("x.tez", owner: Other).TransferParts(Me, Them, pointAtRecipient: true));
        Assert.Null(Name("x.tez", expires: DateTimeOffset.Now.AddMinutes(-1)).TransferParts(Me, Them, pointAtRecipient: true));
        Assert.Null(Name("x.tez").TransferParts(Me, Me, pointAtRecipient: true));
        // Records the bridge would refuse are refused here too.
        Assert.False(new DomainRecordUpdate(Me.Value, "x.tez", null, Me.Value).IsValid);
        Assert.False(new DomainRecordUpdate(TezosDomain.UpdateRecordProxy, "X.tez", null, Me.Value).IsValid);
        Assert.False(new DomainRecordUpdate(TezosDomain.UpdateRecordProxy, "x.tez", null, Me.Value, new Dictionary<string, string> { ["k"] = "zz" }).IsValid);
    }

    [Fact]
    public void TheAPIsTokenIdAndDataAreRead()
    {
        var reply = $$$"""
            {"data":{"owned":{"items":[{"name":"captstake.tez","address":"{{{Me.Value}}}","owner":"{{{Me.Value}}}","expiresAtUtc":"2029-06-22T19:27:05Z","tokenId":143032,
              "data":[{"key":"openid:website","rawValue":"2268"}]},
              {"name":"shop.captstake.tez","address":null,"owner":"{{{Me.Value}}}","expiresAtUtc":null,"tokenId":null,"data":[]}],
              "pageInfo":{"hasNextPage":false,"endCursor":null}},
              "pointing":{"items":[],"pageInfo":{"hasNextPage":false,"endCursor":null}},"reverseRecord":null}}
            """;
        var names = TezosDomainsService.ParseDomains(reply);
        var main = names.First(n => n.Name == "captstake.tez");
        Assert.True(main.TokenId == 143032);
        Assert.Equal(Website, main.Data);
        Assert.Null(names.First(n => n.Name == "shop.captstake.tez").TokenId);
    }

    [Fact]
    public void TheMenuIsOfferedForOwnedLiveNamesOnly()
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(new Wallet("Main", Me, keyKind: KeyKind.Unencrypted), "edskX");
        var model = new WalletViewModel(chain: new MockChainService(), walletStore: store, stateStore: new InMemoryAppStateStore());
        model.SwitchNetwork(Network.Mainnet);
        Assert.True(model.CanTransferDomain(Name("captstake.tez")));
        Assert.False(model.CanTransferDomain(Name("captstake.tez", owner: Other)));
        Assert.False(model.CanTransferDomain(Name("old.tez", expires: DateTimeOffset.Now.AddMinutes(-1))));
        model.SwitchNetwork(Network.Shadownet);
        Assert.False(model.CanTransferDomain(Name("captstake.tez")));   // no Tezos Domains there
    }
}

/// <summary>
/// A refresh reads the Domains tab's list again once it has been read, so a transfer shows up
/// when the indexer has caught up; a list never read is left to the tab.
/// </summary>
public class DomainListRefreshTests
{
    private sealed class Names : TestChainService
    {
        public IReadOnlyList<TezosDomain> List = [];
        public override Task<TezBalance> TezBalanceFor(Address address) => Task.FromResult(new TezBalance(1));
        public override Task<IReadOnlyList<TezosDomain>?> TezosDomainsFor(Address address) => Task.FromResult<IReadOnlyList<TezosDomain>?>(List);
    }

    [Fact]
    public async Task ARefreshPicksUpAChangedList()
    {
        var chain = new Names { List = [DomainTransferTests.Name("mytestdomain.tez", owner: WalletViewModel.SampleWallets[0].Address)] };
        var model = new WalletViewModel(WalletViewModel.SampleWallets, chain);
        await model.RefreshDomainList();
        Assert.Null(model.CurrentDomainList);                               // never read: nothing done
        await model.LoadDomainList();
        var before = Assert.IsType<WalletViewModel.DomainListState.Loaded>(model.CurrentDomainList);
        Assert.Single(before.Domains);
        chain.List = [];                                                    // the name has gone
        await model.RefreshDomainList();
        var after = Assert.IsType<WalletViewModel.DomainListState.Loaded>(model.CurrentDomainList);
        Assert.Empty(after.Domains);
    }
}
