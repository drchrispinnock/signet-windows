using System.Text.Json;
using System.Text.Json.Serialization;
using Signet.Services;

namespace Signet.Models;

/// <summary>
/// One token movement: <c>Amount</c> (in the token's smallest unit, or editions of an NFT) of
/// <c>TokenId</c> at <c>Contract</c>, both as the decimal text of a nat, as the bridge's
/// <c>tokenTransferParams</c> reads them. <c>Standard</c> is null for FA2 and <c>"fa1.2"</c> for an FA1.2
/// token, which has a <c>transfer</c> of its own and no token ids (its id is 0).
/// </summary>
public sealed record TokenTransfer(
    [property: JsonPropertyName("contract")] string Contract,
    [property: JsonPropertyName("tokenId")] string TokenId,
    [property: JsonPropertyName("amount")] string Amount,
    [property: JsonPropertyName("standard"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Standard = null)
{
    public TokenTransfer(NFT nft, int amount) : this(nft.Contract, nft.TokenId, Math.Max(0, amount).ToString(System.Globalization.CultureInfo.InvariantCulture)) { }

    /// <summary><c>rawAmount</c> of a fungible token from the Assets tab (<c>AssetBalance.RawAmount</c> for all of it).</summary>
    public static TokenTransfer? FromToken(AssetBalance token, string rawAmount) =>
        token.Kind is AssetBalance.AssetKind.Token(var contract, var tokenId)
            ? new TokenTransfer(contract, tokenId, rawAmount, token.IsFA12 ? "fa1.2" : null)
            : null;

    [JsonIgnore]
    public bool IsFA12 => Standard == "fa1.2";

    public static bool IsNat(string text) =>
        text.Length is > 0 and <= 40 && text.All(char.IsAsciiDigit) && (text == "0" || !text.StartsWith('0'));

    [JsonIgnore]
    public bool IsValid =>
        new Address(Contract) is { IsContract: true, IsValidAccount: true } && IsNat(TokenId) && IsNat(Amount) && Amount != "0"
        && (Standard is null || (Standard == "fa1.2" && TokenId == "0"));

    /// <summary>
    /// The smallest-unit amount for <c>text</c> typed in whole units of a token with <c>decimals</c>
    /// places (<c>"1.5"</c> with 6 decimals is <c>"1500000"</c>): digits only, no more decimal places
    /// than the token has, not zero. null otherwise. Exact: no floating point.
    /// </summary>
    public static string? RawAmountFrom(string text, int decimals)
    {
        var parts = text.Trim().Replace(',', '.').Split('.');
        if (parts.Length is < 1 or > 2 || decimals < 0) return null;
        var whole = parts[0];
        var fraction = parts.Length == 2 ? parts[1] : "";
        if ((whole.Length == 0 && fraction.Length == 0) || !whole.All(char.IsAsciiDigit) || !fraction.All(char.IsAsciiDigit) || fraction.Length > decimals) return null;
        var digits = (whole + fraction + new string('0', decimals - fraction.Length)).TrimStart('0');
        return digits.Length is 0 or > 40 ? null : digits;
    }

    /// <summary>Whether the nat <c>a</c> is at most the nat <c>b</c> (both canonical decimal text).</summary>
    public static bool NatIsAtMost(string a, string b) =>
        a.Length != b.Length ? a.Length < b.Length : string.CompareOrdinal(a, b) <= 0;
}

/// <summary>
/// Tokens going from the selected account to one recipient in one operation group: the bridge
/// makes one FA2 <c>transfer</c> call per contract (<c>Contracts</c>, in order of first appearance).
/// A burn is the same request to <c>BurnAddress</c>.
/// </summary>
/// <param name="TezMutez">
/// Move Assets: a tez transfer of this many mutez to <c>To</c>, sent last in the same group, so
/// the tokens and the account's tez go under one signature. null for a plain token transfer.
/// </param>
public sealed record TokenTransferRequest(Address To, IReadOnlyList<TokenTransfer> Transfers, string? TezMutez = null)
{
    /// <summary>The address marketplaces burn to: no key hashes to it, so tokens sent there never move again.</summary>
    public static readonly Address BurnAddress = new("tz1burnburnburnburnburnburnburjAYjjX");
    /// <summary>At most this many tokens in one transfer (the bridge refuses more).</summary>
    public const int MaxTokens = 100;

    /// <summary>Tezos Domains <c>update_record</c> calls, sent first (only the current owner may make them).</summary>
    public IReadOnlyList<DomainRecordUpdate> Records { get; init; } = [];

    /// <summary>As the bridge's <c>tokenTransferParams</c> reads the records (keys sorted).</summary>
    public string RecordsJSON => "[" + string.Join(",", Records.Select(r => r.Json)) + "]";

    /// <summary>
    /// The arguments after the transfers that the bridge's estimate and send take: the tez (""
    /// for none) and the records, each only when needed.
    /// </summary>
    public IReadOnlyList<string> ExtraBridgeArguments =>
        Records.Count == 0 ? (TezMutez is { } tez ? [tez] : []) : [TezMutez ?? "", RecordsJSON];

    public bool IsBurn => To == BurnAddress;
    /// <summary>
    /// Operations in the group, as the approved limits must list them: one per FA2 contract and
    /// one per FA1.2 transfer, in the order they first appear, then the tez.
    /// </summary>
    public int OperationCount => Records.Count + Contracts.Count + (TezMutez is null ? 0 : 1);
    public int Count => Transfers.Count;
    /// <summary>
    /// The contract of each token call, as the bridge builds them: an FA2 contract once, at its
    /// first transfer; an FA1.2 contract once per transfer (its <c>transfer</c> moves one amount).
    /// </summary>
    public IReadOnlyList<string> Contracts
    {
        get
        {
            var calls = new List<string>();
            foreach (var transfer in Transfers)
                if (transfer.IsFA12 || !calls.Contains(transfer.Contract)) calls.Add(transfer.Contract);
            return calls;
        }
    }
    /// <summary>A contract named both as FA2 and as FA1.2 in one request cannot be right.</summary>
    private bool StandardsAgree => Transfers.GroupBy(t => t.Contract).All(g => g.Select(t => t.IsFA12).Distinct().Count() == 1);
    public bool IsValid
    {
        get
        {
            if (!StandardsAgree) return false;
            if (TezMutez is { } tez && !(Mutez.IsValid(tez) && tez != "0" && !tez.StartsWith('0') &&
                                         (long.TryParse(tez, out var v) ? v : long.MaxValue) <= 9_007_199_254_740_991)) return false;
            if (TezMutez is not null && IsBurn) return false;
            return To.IsValidAccount && (Transfers.Count > 0 || TezMutez is not null || Records.Count > 0) && Transfers.Count <= MaxTokens
                && Transfers.All(t => t.IsValid) && Records.All(r => r.IsValid);
        }
    }

    /// <summary>The bridge's trailing <c>tezMutez</c> argument, when there is one.</summary>
    internal object?[] BridgeArguments(params object?[] leading) => [.. leading, .. ExtraBridgeArguments];

    /// <summary>As the bridge's <c>tokenTransferParams</c> reads the transfers (keys sorted).</summary>
    public string TransfersJSON => JsonSerializer.Serialize(Transfers.Select(t =>
    {
        var row = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["amount"] = t.Amount, ["contract"] = t.Contract, ["tokenId"] = t.TokenId };
        if (t.Standard is { } standard) row["standard"] = standard;
        return row;
    }));

    public bool Equals(TokenTransferRequest? other) => other is not null && To == other.To && Transfers.SequenceEqual(other.Transfers) && TezMutez == other.TezMutez && Records.SequenceEqual(other.Records);
    public override int GetHashCode() => HashCode.Combine(To, Transfers.Count);
}

/// <summary>
/// A Tezos Domains record change: <c>update_record</c> on the UpdateRecord proxy, as the bridge's
/// <c>domainRecordCall</c> builds it. <c>Data</c> (key to hex bytes) replaces the record's data as a
/// whole, so it carries the existing entries.
/// </summary>
public sealed record DomainRecordUpdate(string Proxy, string Name, string? Address, string Owner, IReadOnlyDictionary<string, string> Data)
{
    /// <summary>A record with no data.</summary>
    public DomainRecordUpdate(string proxy, string name, string? address, string owner)
        : this(proxy, name, address, owner, new Dictionary<string, string>()) { }

    public bool IsValid =>
        new Address(Proxy).IsContract && Name.Length is > 0 and <= 255 && Name == Name.ToLowerInvariant()
        && new Address(Owner).IsValidAccount && (Address is null || new Address(Address).IsValidAccount)
        && Data.Values.All(v => v.Length % 2 == 0 && v.All(char.IsAsciiHexDigitLower));

    /// <summary>As Swift's <c>JSONEncoder</c> with sorted keys writes it: an absent address is left out.</summary>
    public string Json
    {
        get
        {
            var members = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                ["data"] = new SortedDictionary<string, string>(Data.ToDictionary(e => e.Key, e => e.Value), StringComparer.Ordinal),
                ["name"] = Name, ["owner"] = Owner, ["proxy"] = Proxy,
            };
            if (Address is not null) members["address"] = Address;
            return JsonSerializer.Serialize(members);
        }
    }

    public bool Equals(DomainRecordUpdate? other) =>
        other is not null && Proxy == other.Proxy && Name == other.Name && Address == other.Address && Owner == other.Owner &&
        Data.Count == other.Data.Count && Data.All(e => other.Data.TryGetValue(e.Key, out var v) && v == e.Value);
    public override int GetHashCode() => HashCode.Combine(Proxy, Name, Address, Owner);
}

/// <summary>
/// The fee, gas and storage each operation of a batch was approved with, in order, plus the
/// reveal the node will prepend for an unrevealed account: <c>OperationLimits</c> for an operation
/// group (S14). The bridge's <c>parseBatchLimits</c> / <c>checkApprovedBatch</c> enforce them.
/// </summary>
public sealed record BatchLimits(IReadOnlyList<BatchLimits.Operation> Operations,
                                 string? RevealFeeMutez = null, int? RevealGasLimit = null, int? RevealStorageLimit = null)
{
    public sealed record Operation(string FeeMutez, int GasLimit, int StorageLimit);

    /// <summary>As the bridge's <c>parseBatchLimits</c> reads them: camelCase keys, sorted, absent reveal fields left out.</summary>
    public string Json
    {
        get
        {
            var members = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                ["operations"] = Operations.Select(o => new SortedDictionary<string, object>(StringComparer.Ordinal)
                {
                    ["feeMutez"] = o.FeeMutez, ["gasLimit"] = o.GasLimit, ["storageLimit"] = o.StorageLimit,
                }).ToList(),
            };
            if (RevealFeeMutez is not null) members["revealFeeMutez"] = RevealFeeMutez;
            if (RevealGasLimit is not null) members["revealGasLimit"] = RevealGasLimit;
            if (RevealStorageLimit is not null) members["revealStorageLimit"] = RevealStorageLimit;
            return JsonSerializer.Serialize(members);
        }
    }

    /// <summary>From a bridge estimate's <c>limits</c> object; null when any figure is missing or malformed.</summary>
    public static BatchLimits? From(JSONValue? value)
    {
        if (value?["operations"]?.ArrayValue is not { Count: > 0 } rows) return null;
        var operations = new List<Operation>();
        foreach (var row in rows)
        {
            if (row["feeMutez"]?.StringValue is not { } fee || !Mutez.IsValid(fee) ||
                row["gasLimit"]?.IntValue is not { } gas || row["storageLimit"]?.IntValue is not { } storage) return null;
            operations.Add(new Operation(fee, gas, storage));
        }
        var reveal = value["revealFeeMutez"]?.StringValue;
        if (reveal is not null && !Mutez.IsValid(reveal)) return null;
        return new BatchLimits(operations, reveal, value["revealGasLimit"]?.IntValue, value["revealStorageLimit"]?.IntValue);
    }

    public bool Equals(BatchLimits? other) =>
        other is not null && Operations.SequenceEqual(other.Operations) && RevealFeeMutez == other.RevealFeeMutez &&
        RevealGasLimit == other.RevealGasLimit && RevealStorageLimit == other.RevealStorageLimit;
    public override int GetHashCode() => HashCode.Combine(Operations.Count, RevealFeeMutez);
}

/// <summary>What a token transfer will cost, in tez, and the exact limits it must be sent with.</summary>
/// <param name="Fee">The whole fee, the reveal included when the account needs one.</param>
/// <param name="Burn">Storage burn: the contract's ledger grows when the recipient has never held the token.</param>
public sealed record TokenTransferEstimate(decimal Fee, decimal Burn, BatchLimits Limits)
{
    public decimal Total => Fee + Burn;
}

/// <summary>An operation the NFT grid's context menu starts on one or more tokens; what the sheet opens with.</summary>
public sealed record NFTOperation(NFTOperation.OperationKind Kind, IReadOnlyList<NFT> Nfts)
{
    public enum OperationKind { Transfer, Burn }

    public string Id => $"{(Kind == OperationKind.Transfer ? "transfer" : "burn")}:" + string.Join(",", Nfts.Select(n => n.Id));
    /// <summary>Every token sits on the same layer (the menu refuses a selection spanning both).</summary>
    public int Layer => Nfts.FirstOrDefault()?.Layer ?? 1;

    public bool Equals(NFTOperation? other) => other is not null && Kind == other.Kind && Nfts.SequenceEqual(other.Nfts);
    public override int GetHashCode() => HashCode.Combine(Kind, Nfts.Count);
}
