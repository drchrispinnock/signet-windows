using System.Globalization;
using System.Numerics;
using System.Text;
using Signet.Services;

namespace Signet.Models;

/// <summary>
/// One EVM call made by a tz account through Etherlink's gateway (EVM dApps): the transaction
/// a dApp asks for (<c>to</c>, <c>data</c>, <c>value</c>), carried out as the gateway's generic <c>%call</c> on the
/// Michelson interface, signed by the tz key. On the EVM side it runs from the account's alias
/// (<c>EtherlinkAlias.AddressFor</c>), which is both <c>msg.sender</c> and <c>tx.origin</c>, with <c>value</c>
/// as <c>msg.value</c>; any calldata goes through as it is (checked live on Previewnet, 28 November
/// 2026; see upstream's <c>docs/spec/EVMdapps.md</c>). The bridge's <c>evmCallParams</c> builds the parameter and
/// checks the same rules again.
/// </summary>
public sealed record EVMCall
{
    /// <summary>Destination, lowercase <c>0x</c> and 40 hex digits.</summary>
    public string To { get; }
    /// <summary>Calldata, lowercase hex without <c>0x</c>; empty for a plain transfer of tez.</summary>
    public string Data { get; }
    /// <summary>What goes with the call, in mutez (1 mutez is 10¹² wei on the EVM side).</summary>
    public long Mutez { get; }

    /// <summary>The bridge's limit on calldata, in bytes (<c>EVM_CALLDATA_LIMIT</c>).</summary>
    public const int CalldataLimit = 64 * 1024;
    /// <summary>Wei in one mutez.</summary>
    public const string WeiPerMutez = "1000000000000";

    public abstract class Problem(string message) : Exception(message), IEquatable<Problem>
    {
        public sealed class Address() : Problem("The destination is not an EVM address.");
        public sealed class CallData() : Problem("The call data is not hex bytes starting with a function selector.");
        public sealed class DataTooLong() : Problem($"The call data is longer than {CalldataLimit / 1024} KB.");
        public sealed class Value() : Problem("The amount is not a whole number of wei.");
        public sealed class FinerThanMutez() : Problem("The amount is finer than a mutez (0.000001 tez), which Tezos cannot send.");
        public sealed class ValueTooLarge() : Problem("The amount is larger than any tez balance.");

        public bool Equals(Problem? other) => other is not null && other.GetType() == GetType();
        public override bool Equals(object? obj) => Equals(obj as Problem);
        public override int GetHashCode() => GetType().GetHashCode();
    }

    /// <summary>
    /// From a dApp's request: <c>value</c> in wei as a JSON-RPC quantity (<c>0x…</c>) or decimal,
    /// null meaning 0; <c>data</c> as <c>0x</c> hex, null or <c>0x</c> meaning none. Throws a <see cref="Problem"/>.
    /// </summary>
    public EVMCall(string to, string? data, string? value)
    {
        var target = to.ToLowerInvariant();
        if (target.Length != 42 || !target.StartsWith("0x", StringComparison.Ordinal) || !target[2..].All(IsHex)) throw new Problem.Address();
        var calldata = (data ?? "").ToLowerInvariant();
        if (calldata.StartsWith("0x", StringComparison.Ordinal)) calldata = calldata[2..];
        if (calldata.Length % 2 != 0 || !calldata.All(IsHex) || (calldata.Length != 0 && calldata.Length < 8)) throw new Problem.CallData();
        if (calldata.Length / 2 > CalldataLimit) throw new Problem.DataTooLong();
        To = target;
        Data = calldata;
        Mutez = MutezFromWei(value ?? "0");
    }

    private EVMCall(string to, string data, long mutez)
    {
        To = to;
        Data = data;
        Mutez = mutez;
    }

    /// <summary>
    /// A plain transfer of <c>mutez</c> to an EVM address: no calldata, so the gateway's <c>%call</c>
    /// credits the tez to <c>to</c> (Send on Etherlink to a 0x address). Upstream's <c>init(transferTo:mutez:)</c>.
    /// </summary>
    public static EVMCall TransferTo(EVMAddress to, long mutez) => new(to.Value, "", mutez);

    public decimal Tez => Mutez / 1_000_000m;
    /// <summary>The 4-byte function selector, <c>0x</c> and 8 hex digits, or null for a plain transfer.</summary>
    public string? Selector => Data.Length == 0 ? null : "0x" + Data[..8];

    /// <summary>
    /// Wei (hex quantity or decimal) to mutez, exactly: a value that is not a whole number of
    /// mutez, or larger than 2⁵³ mutez, is refused rather than rounded.
    /// </summary>
    public static long MutezFromWei(string text)
    {
        var trimmed = text.Trim(' ', '\t').ToLowerInvariant();
        BigInteger wei;
        if (trimmed.StartsWith("0x", StringComparison.Ordinal))
        {
            var hex = trimmed[2..];
            if (hex.Length == 0 || hex.Length > 64 || !hex.All(IsHex)) throw new Problem.Value();
            wei = BigInteger.Parse("0" + hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        }
        else
        {
            if (trimmed.Length == 0 || trimmed.Length > 78 || !trimmed.All(char.IsAsciiDigit)) throw new Problem.Value();
            wei = BigInteger.Parse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture);
        }
        if (wei.IsZero) return 0;
        var mutez = BigInteger.DivRem(wei, BigInteger.Parse(WeiPerMutez, CultureInfo.InvariantCulture), out var rest);
        if (!rest.IsZero) throw new Problem.FinerThanMutez();
        if (mutez > (BigInteger)(1L << 53)) throw new Problem.ValueTooLarge();
        return (long)mutez;
    }

    /// <summary>
    /// The hash under which the EVM side reports the call: Keccak-256 of "evm" followed by
    /// the 32 bytes of the operation hash (octez.js's <c>getEthereumTransactionHash</c>). dApps
    /// poll <c>eth_getTransactionReceipt</c> with it. Null for anything but an <c>o…</c> hash.
    /// </summary>
    public static string? TransactionHashForOperation(string hash)
    {
        if (Base58.CheckDecode(hash) is not { Length: 34 } decoded || decoded[0] != 5 || decoded[1] != 116) return null;
        var digest = Keccak.Hash256([.. "evm"u8, .. decoded.AsSpan(2)]);
        return "0x" + Convert.ToHexStringLower(digest);
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);
}

/// <summary>
/// An EVM account address (<c>0x</c> and 40 hex digits), as typed into Send on Etherlink. Mixed case
/// must be a correct EIP-55 checksum, so a mistyped character is caught; all lower or all upper
/// case carries no checksum and is taken as it is.
/// </summary>
public sealed record EVMAddress
{
    /// <summary>Lowercase <c>0x</c> and 40 hex digits.</summary>
    public string Value { get; }

    public abstract class Problem(string message) : Exception(message), IEquatable<Problem>
    {
        public sealed class NotAnAddress() : Problem("Not an EVM address.");
        public sealed class BadChecksum() : Problem("The EVM address's checksum does not match.");

        public bool Equals(Problem? other) => other is not null && other.GetType() == GetType();
        public override bool Equals(object? obj) => Equals(obj as Problem);
        public override int GetHashCode() => GetType().GetHashCode();
    }

    /// <summary>Throws <see cref="Problem.NotAnAddress"/> or <see cref="Problem.BadChecksum"/>.</summary>
    public EVMAddress(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length != 42 || !(trimmed.StartsWith("0x", StringComparison.Ordinal) || trimmed.StartsWith("0X", StringComparison.Ordinal)))
            throw new Problem.NotAnAddress();
        var digits = trimmed[2..];
        if (!digits.All(char.IsAsciiHexDigit)) throw new Problem.NotAnAddress();
        var lower = "0x" + digits.ToLowerInvariant();
        var isMixed = digits.Any(char.IsAsciiLetterLower) && digits.Any(char.IsAsciiLetterUpper);
        if (isMixed && EIP55(lower) != "0x" + digits) throw new Problem.BadChecksum();
        Value = lower;
    }

    /// <summary>Looks like an attempt at an EVM address: starts with <c>0x</c>.</summary>
    public static bool LooksLike(string text)
    {
        var trimmed = text.Trim();
        return trimmed.StartsWith("0x", StringComparison.Ordinal) || trimmed.StartsWith("0X", StringComparison.Ordinal);
    }

    /// <summary>The EIP-55 form, for display.</summary>
    public string Checksummed => EIP55(Value);

    public string Shortened => Checksummed[..8] + "…" + Checksummed[^6..];

    private static string EIP55(string lower)
    {
        var hex = lower[2..];
        var hash = Keccak.Hash256(Encoding.ASCII.GetBytes(hex));
        var output = new StringBuilder("0x", 42);
        for (var index = 0; index < hex.Length; index++)
        {
            var b = hash[index / 2];
            var nibble = index % 2 == 0 ? b >> 4 : b & 0x0f;
            var character = hex[index];
            output.Append(char.IsAsciiLetter(character) && nibble >= 8 ? char.ToUpperInvariant(character) : character);
        }
        return output.ToString();
    }
}
