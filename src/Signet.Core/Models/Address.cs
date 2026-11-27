namespace Signet.Models;

/// <summary>
/// A Tezos address with helpers for display. Validation of the base58 payload lives in the
/// chain service; this type only understands the textual shape.
/// </summary>
public readonly record struct Address(string Value)
{
    public AddressScheme? Scheme => AddressSchemeExtensions.FromAddress(Value);

    /// <summary>Prefixes that denote an account something can be sent to: implicit (tz1–tz6) or contract (KT1).</summary>
    public static readonly IReadOnlySet<string> AccountPrefixes =
        AddressSchemeExtensions.AllCases.Select(s => s.RawValue()).Append("KT1").ToHashSet();

    /// <summary>
    /// True when this is a well-formed Tezos account address: known prefix, 20-byte hash, valid checksum.
    /// Works for every scheme including tz5/tz6, which Taquito does not yet know.
    /// </summary>
    public bool IsValidAccount =>
        Value.Length == 36 && AccountPrefixes.Contains(Value[..3]) && Base58.CheckDecode(Value) is { Length: 3 + 20 };

    public bool IsContract => Value.StartsWith("KT1", StringComparison.Ordinal);

    /// <summary>
    /// Whether the Etherlink rollup accepts this key through its Tezos-style RPC: a scheme check
    /// only (tz1 to tz3 for now), not validity or anything about the account on chain.
    /// </summary>
    public bool IsUsableOnEtherlink => Scheme is AddressScheme.Tz1 or AddressScheme.Tz2 or AddressScheme.Tz3;

    /// <summary>
    /// Shortened form for headers, e.g. <c>tz1VSUr8wwN...Th8Cjcjb</c>. Keeps the full prefix so the
    /// scheme stays visible and enough of each end to tell similar addresses apart.
    /// </summary>
    public string Shortened(int prefix = 11, int suffix = 8) =>
        Value.Length > prefix + suffix + 3 ? $"{Value[..prefix]}...{Value[^suffix..]}" : Value;

    /// <summary>tz1 to tz5: an account a signer could hold a key for.</summary>
    public bool IsImplicitAccount =>
        Scheme is { } scheme && scheme != AddressScheme.Tz6 && IsValidAccount && Value.StartsWith(scheme.RawValue(), StringComparison.Ordinal);

    public override string ToString() => Value;
}

/// <summary>A Tezos Domains name tied to an account: one it owns, one that points at it, or both.</summary>
/// <param name="Address">Where the name points; <c>null</c> when it points nowhere.</param>
/// <param name="Expires"><c>null</c> for a subdomain, which lives as long as its parent.</param>
/// <param name="IsReverseRecord">The name this account publishes as its own (reverse record).</param>
public sealed record TezosDomain(string Name, Address? Address, Address? Owner, DateTimeOffset? Expires, bool IsReverseRecord)
{
    public string Id => Name;

    /// <summary>
    /// The name's FA2 token in the Tezos Domains registry: second-level names only (null for a
    /// subdomain, which changes hands through <c>update_record</c> instead).
    /// </summary>
    public int? TokenId { get; init; }
    /// <summary>
    /// The record's data (key to hex bytes), which <c>update_record</c> replaces as a whole, so a
    /// transfer sends it back unchanged.
    /// </summary>
    public IReadOnlyDictionary<string, string> Data { get; init; } = new Dictionary<string, string>();

    public bool IsExpired(DateTimeOffset? now = null) => Expires is { } expires && expires <= (now ?? DateTimeOffset.Now);

    /// <summary>
    /// Tezos Domains' mainnet contracts: the NameRegistry, whose FA2 <c>transfer</c> moves a
    /// second-level name's token (and with it the ownership), and the UpdateRecord proxy.
    /// </summary>
    public const string Registry = "KT1GBZmSxmnKJXGMdMLbugPfLyUPmuLSMwKS";
    public const string UpdateRecordProxy = "KT1H1MqmUM4aK9i1833EBmYCCEfkbt6ZdSBc";

    /// <summary>
    /// What hands this name from <c>owner</c> to <c>recipient</c>, or null when <c>owner</c> does not hold it
    /// or it has expired. A second-level name moves as its FA2 token, which changes the owner
    /// but not where the name points; with <c>pointAtRecipient</c> an <c>update_record</c> setting the
    /// address to the recipient goes first (only the owner may make it). A subdomain has no
    /// token and changes owner through <c>update_record</c> alone. The record's data is kept.
    /// </summary>
    public (IReadOnlyList<DomainRecordUpdate> Records, IReadOnlyList<TokenTransfer> Transfers)? TransferParts(
        Address owner, Address recipient, bool pointAtRecipient, DateTimeOffset? now = null)
    {
        if (!IsOwnedBy(owner) || IsExpired(now) || owner == recipient) return null;
        if (TokenId is { } tokenId)
        {
            var record = new DomainRecordUpdate(UpdateRecordProxy, Name, recipient.Value, owner.Value, Data);
            return (pointAtRecipient ? [record] : [], [new TokenTransfer(Registry, tokenId.ToString(System.Globalization.CultureInfo.InvariantCulture), "1")]);
        }
        var target = pointAtRecipient ? recipient.Value : Address?.Value;
        return ([new DomainRecordUpdate(UpdateRecordProxy, Name, target, recipient.Value, Data)], []);
    }

    // The data is part of the value.
    public bool Equals(TezosDomain? other) =>
        other is not null && Name == other.Name && Address == other.Address && Owner == other.Owner && Expires == other.Expires &&
        IsReverseRecord == other.IsReverseRecord && TokenId == other.TokenId &&
        Data.Count == other.Data.Count && Data.All(e => other.Data.TryGetValue(e.Key, out var v) && v == e.Value);
    public override int GetHashCode() => HashCode.Combine(Name, Address, Owner, Expires);

    public bool IsOwnedBy(Address account) => Owner == account;
    public bool PointsAt(Address account) => Address == account;

    /// <summary>The name's page on the Tezos Domains app (mainnet).</summary>
    public Uri? AppURL => Uri.TryCreate($"https://app.tezos.domains/domain/{Name}", UriKind.Absolute, out var url) ? url : null;
}
