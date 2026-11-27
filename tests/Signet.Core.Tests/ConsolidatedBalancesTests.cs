using Signet.Models;

namespace Signet.Tests;

/// <summary>
/// Experimental "Consolidated balances": tez, Layer 2 and Shielded fold into one tez row that
/// expands into its parts; unreadable rows add nothing and say so; tokens are untouched.
/// </summary>
public class ConsolidatedBalancesTests
{
    private static readonly AssetBalance Tez = new("tez", new AssetBalance.AssetKind.Tez(), "Tezos", "tz", 100) { Details = new TezBalance(40, Staked: 60).Breakdown };
    private static readonly AssetBalance Etherlink = new("etherlink", new AssetBalance.AssetKind.Etherlink(), "Etherlink", "tz", 5);
    private static readonly AssetBalance Shielded = new("shielded", new AssetBalance.AssetKind.Shielded(), "Shielded", "tz", 2.5m);
    private static readonly AssetBalance Token = new("KT1:0", new AssetBalance.AssetKind.Token("KT1", "0"), "Token", "TOK", 7);

    [Fact]
    public void EverythingInTezBecomesOneRow()
    {
        var rows = AssetBalance.Consolidated([Tez, Etherlink, Shielded, Token]);
        Assert.Equal(["tez", "KT1:0"], rows.Select(r => r.Id));
        var merged = rows[0];
        Assert.True(merged.Kind is AssetBalance.AssetKind.Tez && merged.Amount == 107.5m);
        Assert.Equal(["Spendable", "Staked", "Etherlink", "Shielded"], merged.Details.Select(d => d.Label));
        Assert.Equal([40m, 60m, 5m, 2.5m], merged.Details.Select(d => d.Amount));
    }

    [Fact]
    public void AnUnreadableLayerAddsNothingAndSaysSo()
    {
        var down = new AssetBalance("etherlink", new AssetBalance.AssetKind.Etherlink(), "Etherlink", "tz", 0) { Unavailable = "node unreachable" };
        var merged = AssetBalance.Consolidated([Tez, down])[0];
        Assert.Equal(100m, merged.Amount);
        Assert.Equal("node unreachable", merged.Details[^1].Unavailable);
    }

    [Fact]
    public void NothingToFoldLeavesTheListAlone()
    {
        Assert.Equal([Tez, Token], AssetBalance.Consolidated([Tez, Token]));
        Assert.Equal([Etherlink], AssetBalance.Consolidated([Etherlink]));          // no tez row (account not on chain)
        Assert.Empty(AssetBalance.Consolidated([]));
    }
}
