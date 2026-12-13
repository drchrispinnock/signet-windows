using System.Text;
using System.Text.Json;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

/// <summary>
/// Fungible token transfers: exact smallest-unit amounts, FA1.2 beside FA2 in one request with
/// the bridge's call order, the raw balance kept from TzKT, the model's rule for the menu,
/// and Move assets taking tokens along.
/// </summary>
public class TokenTransferTests
{
    public const string Fa2 = "KT1FfjhvJZppBFQuUzNAdFPR1Z2jpD4XiXrF";
    public const string Fa12 = "KT1BPGyFqmGQqsU4oEL8NUXQpHQGwuFdyjd1";
    private static readonly Address Them = new("tz1dCaMnnMJk76UodjewCK67ABiXWjcKj73N");

    [Fact]
    public void AmountsAreExactSmallestUnits()
    {
        Assert.Equal("1500000", TokenTransfer.RawAmountFrom("1.5", 6));
        Assert.Equal("1", TokenTransfer.RawAmountFrom("0,000001", 6));
        Assert.Equal("5", TokenTransfer.RawAmountFrom(".5", 1));
        Assert.Equal("12", TokenTransfer.RawAmountFrom("12", 0));
        Assert.Equal("1047540545999871429", TokenTransfer.RawAmountFrom("1.047540545999871429", 18));
        foreach (var bad in new[] { "", "0", "0.0", "1.2345678", "-1", "1e3", "1.2.3", "abc", " . " })
            Assert.True(TokenTransfer.RawAmountFrom(bad, 6) is null, bad);
        Assert.True(TokenTransfer.NatIsAtMost("999", "1000") && TokenTransfer.NatIsAtMost("1000", "1000") && !TokenTransfer.NatIsAtMost("1001", "1000"));
        Assert.Equal("1.5", AssetBalance.PlainAmount("1500000", 6));
        Assert.Equal("0.000001", AssetBalance.PlainAmount("1", 6));
        Assert.Equal("30000", AssetBalance.PlainAmount("30000000000", 6));
        Assert.Equal("42", AssetBalance.PlainAmount("42", 0));
    }

    [Fact]
    public void Fa12TransfersAreCallsOfTheirOwn()
    {
        var request = new TokenTransferRequest(Them, [
            new TokenTransfer(Fa2, "0", "5"),
            new TokenTransfer(Fa12, "0", "10", "fa1.2"),
            new TokenTransfer(Fa2, "1", "1"),
        ], "7");
        Assert.True(request.IsValid && request.Contracts.SequenceEqual([Fa2, Fa12]) && request.OperationCount == 3);
        var rows = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(request.TransfersJSON)!;
        Assert.True(rows[1]["standard"] == "fa1.2" && !rows[0].ContainsKey("standard"));
        // An FA1.2 token has no id; one contract cannot be both standards.
        Assert.False(new TokenTransfer(Fa12, "1", "1", "fa1.2").IsValid);
        Assert.False(new TokenTransferRequest(Them, [new TokenTransfer(Fa12, "0", "1", "fa1.2"), new TokenTransfer(Fa12, "0", "1")]).IsValid);
    }

    [Fact]
    public void TheIndexersExactBalanceIsKept()
    {
        var tokens = TzKTService.FungibleTokens(TzKTService.Decode(Encoding.UTF8.GetBytes(FungibleTokenTests.Fixture)));
        var rice = tokens.First(t => t.Symbol == "RICE");
        Assert.True(rice.RawAmount == "10" && rice.Decimals == 1 && rice.IsFA12);
        var key = tokens.First(t => t.Symbol == "TKEY");
        Assert.True(key.RawAmount == "1047540545999871429" && key.Decimals == 18);
        var all = TokenTransfer.FromToken(key, key.RawAmount!);
        Assert.Equal(new TokenTransfer("KT1VaEsVNiBoA56eToEK6n6BcPgh1tdx9eXi", "0", "1047540545999871429"), all);
        Assert.Equal("fa1.2", TokenTransfer.FromToken(rice, "10")?.Standard);
    }

    [Fact]
    public void OnlyTokensWithAnExactBalanceOnASigningAccountOfferTransfer()
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(WalletViewModel.SampleWallets[0], "edskX");
        var model = new WalletViewModel([WalletViewModel.SampleWallets[0]], new MockChainService(), walletStore: store).Layer2Off();
        var token = new AssetBalance($"{Fa2}:0", new AssetBalance.AssetKind.Token(Fa2, "0"), "GINE", "GINE", 1) { Standard = "fa2" };
        Assert.False(model.CanTransferToken(token));
        token = token with { RawAmount = "1000000", Decimals = 6 };
        Assert.True(model.CanTransferToken(token));
        Assert.False(model.CanTransferToken(token.OnLayer2()));       // Layer 2 is off
        Assert.False(model.CanTransferToken(token with { RawAmount = "0" }));
    }
}
