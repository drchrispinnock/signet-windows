using System.Globalization;

namespace Signet.Models;

/// <summary>A fungible balance shown in the asset list: tez, Etherlink, or any other token.</summary>
public sealed record AssetBalance(string Id, AssetBalance.AssetKind Kind, string Name, string Symbol, decimal Amount)
{
    public abstract record AssetKind
    {
        public sealed record Tez : AssetKind;
        public sealed record Etherlink : AssetKind;
        /// <summary>The account's shielded tez on the TzEL rollup (shown while shielded transactions are on).</summary>
        public sealed record Shielded : AssetKind;
        public sealed record Token(string Contract, string TokenId) : AssetKind;
    }

    /// <summary>One line of a balance breakdown, e.g. "Staked 21,315.69 tz".</summary>
    /// <param name="Unavailable">Why the amount could not be read; the line shows "unavailable" instead of a figure.</param>
    public sealed record Detail(string Id, string Label, decimal Amount, string? Unavailable = null);

    // Amount: in whole units (already divided by the token's decimals). For tez this is the full balance.

    /// <summary>How <c>Amount</c> splits up, if there is anything to show.</summary>
    public IReadOnlyList<Detail> Details { get; init; } = [];
    /// <summary>The token's logo, one URL per gateway to try (tokens only).</summary>
    public IReadOnlyList<Uri> IconURLs { get; init; } = [];
    /// <summary><c>fa1.2</c> / <c>fa2</c> for tokens.</summary>
    public string? Standard { get; init; }
    /// <summary>
    /// A token's balance in its smallest unit, exactly as the indexer gave it, and its decimal
    /// places: what a transfer is made of (<c>Amount</c> is only for display).
    /// </summary>
    public string? RawAmount { get; init; }
    public int Decimals { get; init; }
    public bool IsFA12 => string.Equals(Standard, "fa1.2", StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// Why the amount could not be read (the Etherlink node unreachable); the row shows this
    /// instead of a figure.
    /// </summary>
    public string? Unavailable { get; init; }

    public string FormattedAmount => Format(Amount, Symbol);

    /// <summary>
    /// Where the token lives: 1 on Tezos, 2 on Etherlink's Michelson interface (read from
    /// Etherlink's TzKT). The dashboard's own rows (tez, Etherlink, Shielded) are layer 1.
    /// </summary>
    public int Layer { get; init; } = 1;
    public bool IsLayer2 => Layer == 2;

    /// <summary>
    /// The same token tagged as Etherlink's, its id prefixed so it cannot collide with a
    /// layer 1 token of the same contract and token id.
    /// </summary>
    public AssetBalance OnLayer2() => this with { Layer = 2, Id = "l2:" + Id };

    // The breakdown and logos are part of the value: an unchanged refresh must compare equal (no redraw).
    public bool Equals(AssetBalance? other) =>
        other is not null && Id == other.Id && Layer == other.Layer && Kind == other.Kind && Name == other.Name && Symbol == other.Symbol && Amount == other.Amount &&
        Standard == other.Standard && RawAmount == other.RawAmount && Decimals == other.Decimals && Unavailable == other.Unavailable && Details.SequenceEqual(other.Details) && IconURLs.SequenceEqual(other.IconURLs);
    public override int GetHashCode() => HashCode.Combine(Id, Kind, Amount);

    /// <summary>
    /// Experimental "Consolidated balances": the tez, Layer 2 and Shielded rows become one tez
    /// row whose amount is everything the account holds in tez, and whose breakdown is the tez
    /// lines (spendable, staked, unstaking) followed by one line per other row. A row that could
    /// not be read adds nothing to the total and its line says so. Token rows are left as they
    /// are; without a tez row (an account not on chain) nothing is folded.
    /// </summary>
    public static IReadOnlyList<AssetBalance> Consolidated(IReadOnlyList<AssetBalance> assets)
    {
        if (assets.FirstOrDefault(a => a.Kind is AssetKind.Tez) is not { Unavailable: null } tez) return assets;
        var folded = assets.Where(a => a.Kind is AssetKind.Etherlink or AssetKind.Shielded).ToList();
        if (folded.Count == 0) return assets;
        var details = tez.Details.Count == 0 ? [new Detail("spendable", "Spendable", tez.Amount)] : tez.Details.ToList();
        var total = tez.Amount;
        foreach (var row in folded)
        {
            details.Add(new Detail(row.Id, row.Name, row.Unavailable is null ? row.Amount : 0, row.Unavailable));
            if (row.Unavailable is null) total += row.Amount;
        }
        var merged = new AssetBalance(tez.Id, new AssetKind.Tez(), tez.Name, tez.Symbol, total) { Details = details, Layer = tez.Layer };
        return [merged, .. assets.Where(a => a.Kind is not (AssetKind.Tez or AssetKind.Etherlink or AssetKind.Shielded))];
    }

    /// <summary>The Shielded row before the TzEL wallet exists: always 0 tz.</summary>
    public static readonly AssetBalance ShieldedPlaceholder = new("shielded", new AssetKind.Shielded(), "Shielded", "tz", 0);

    /// <summary>
    /// A smallest-unit amount as plain decimal text in whole units, every digit kept and no
    /// grouping (<c>"1500000"</c> with 6 decimals is <c>"1.5"</c>), for an amount field.
    /// </summary>
    public static string PlainAmount(string raw, int decimals)
    {
        if (decimals <= 0) return raw;
        var padded = new string('0', Math.Max(0, decimals + 1 - raw.Length)) + raw;
        var whole = padded[..^decimals];
        var fraction = padded[^decimals..].TrimEnd('0');
        return fraction.Length == 0 ? whole : $"{whole}.{fraction}";
    }

    public static string Format(decimal amount, string symbol) =>
        $"{amount.ToString("#,0.######", CultureInfo.CurrentCulture)} {symbol}";
}
