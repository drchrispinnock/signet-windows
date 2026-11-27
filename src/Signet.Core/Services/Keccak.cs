using System.Text;
using Signet.Models;

namespace Signet.Services;

/// <summary>
/// Keccak-256 as Ethereum uses it (the original Keccak padding, not FIPS SHA3-256), for the
/// account's alias on Etherlink's EVM side: the first 20 bytes of the hash of the base58 address
/// string (<c>EtherlinkAlias</c>). .NET's SHA3_256 is the FIPS variant, and the alias should be shown
/// without a round trip through the bridge.
/// </summary>
public static class Keccak
{
    private static readonly ulong[] RoundConstants =
    [
        0x0000000000000001, 0x0000000000008082, 0x800000000000808a, 0x8000000080008000,
        0x000000000000808b, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
        0x000000000000008a, 0x0000000000000088, 0x0000000080008009, 0x000000008000000a,
        0x000000008000808b, 0x800000000000008b, 0x8000000000008089, 0x8000000000008003,
        0x8000000000008002, 0x8000000000000080, 0x000000000000800a, 0x800000008000000a,
        0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008,
    ];
    private static readonly int[] Rotations = [1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14, 27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44];
    private static readonly int[] PiLanes = [10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4, 15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1];

    /// <summary>Keccak-256 digest (32 bytes) of <c>message</c>.</summary>
    public static byte[] Hash256(ReadOnlySpan<byte> message)
    {
        const int rate = 136;
        var state = new ulong[25];
        var paddedLength = (message.Length / rate + 1) * rate;
        var padded = new byte[paddedLength];
        message.CopyTo(padded);
        padded[message.Length] = 0x01;
        padded[^1] |= 0x80;
        for (var block = 0; block < padded.Length; block += rate)
        {
            for (var lane = 0; lane < rate / 8; lane++)
            {
                ulong word = 0;
                for (var b = 0; b < 8; b++) word |= (ulong)padded[block + lane * 8 + b] << (8 * b);
                state[lane] ^= word;
            }
            Permute(state);
        }
        var output = new byte[32];
        for (var lane = 0; lane < 4; lane++)
            for (var b = 0; b < 8; b++) output[lane * 8 + b] = (byte)(state[lane] >> (8 * b));
        return output;
    }

    private static void Permute(ulong[] a)
    {
        var b = new ulong[5];
        for (var round = 0; round < 24; round++)
        {
            // θ
            for (var x = 0; x < 5; x++) b[x] = a[x] ^ a[x + 5] ^ a[x + 10] ^ a[x + 15] ^ a[x + 20];
            for (var x = 0; x < 5; x++)
            {
                var t = b[(x + 4) % 5] ^ ulong.RotateLeft(b[(x + 1) % 5], 1);
                for (var y = 0; y < 25; y += 5) a[x + y] ^= t;
            }
            // ρ and π
            var current = a[1];
            for (var i = 0; i < 24; i++)
            {
                var j = PiLanes[i];
                var next = a[j];
                a[j] = ulong.RotateLeft(current, Rotations[i]);
                current = next;
            }
            // χ
            for (var y = 0; y < 25; y += 5)
            {
                for (var x = 0; x < 5; x++) b[x] = a[y + x];
                for (var x = 0; x < 5; x++) a[y + x] = b[x] ^ (~b[(x + 1) % 5] & b[(x + 2) % 5]);
            }
            // ι
            a[0] ^= RoundConstants[round];
        }
    }
}

/// <summary>
/// The account's address on Etherlink's EVM side, derived from its Tezos address (Tezos X
/// "accounts and aliases"), as the EVM node's <c>tez_getTezosEthereumAddress</c> and the gateway's
/// <c>resolveAddress</c> view answer. Tez sent to it on the EVM side are forwarded to the account on
/// the Michelson interface.
///
/// <b>Etherlink 8.0 (RFC-26051, "rescue accounts v1")</b> made the alias of a tz1, tz2 or tz3
/// account recoverable: it is the CREATE2 address, through the Safe singleton factory (at the
/// same address on every EVM chain), of an EIP-1167 minimal proxy to the account type's
/// rescue implementation with the 20-byte public key hash appended, so tez or tokens sent to it
/// by mistake on another EVM chain can be recovered with the Tezos key:
/// <c>keccak256(0xff ‖ factory ‖ salt ‖ keccak256(initcode))[12...]</c>. Other addresses (tz4, tz5,
/// KT1) keep the first 20 bytes of Keccak-256 over the base58 address string, which was the
/// alias of every address before 8.0 (<c>LegacyAddressFor</c>). The constants are octez.js's
/// (<c>@tezos-x/octez.js-utils</c> <c>alias.js</c>, 25.1.0-rc.1), and the results match what Previewnet's
/// gateway answered for tz1, tz2, tz3 and tz4 (<c>KeccakTests</c>).
/// </summary>
public static class EtherlinkAlias
{
    /// <summary>
    /// Whether Receive offers the EVM-side address and "Link to Etherlink". On: the derivation
    /// below is Etherlink 8.0's, and a network still on the old kernel reports
    /// <c>EtherlinkAliasStatus.AwaitingUpgrade</c> rather than an address, so Receive shows a note
    /// there and linking is refused; nothing stale can be shown or linked.
    /// </summary>
    public const bool IsOffered = true;

    /// <summary>Safe singleton factory.</summary>
    public static readonly byte[] Factory = Convert.FromHexString("914d7fec6aac8cd542e72bca78b30650d45643d7");
    /// <summary><c>keccak256("tezosx.rescue.v1")</c>.</summary>
    public static readonly byte[] Salt = Convert.FromHexString("9b8bb449a3d23b110d8c46424ba9b40748ac28bc7b99b7422a272950e17bb1d8");
    /// <summary>Refuses to deploy where the guard address has code (Etherlink itself), then copies out the runtime.</summary>
    public static readonly byte[] ClonePrefix = Convert.FromHexString("733822d2fe3dce6ce4f4c7f274e2415fa3fae66c3e3b15601e57600080fd5b604180602a6000396000f3");
    public static readonly byte[] CloneRuntimeHead = Convert.FromHexString("363d3d373d3d3d363d73");
    public static readonly byte[] CloneRuntimeTail = Convert.FromHexString("5af43d82803e903d91602b57fd5bf3");

    /// <summary>The rescue implementation for each account type.</summary>
    public static byte[]? ImplementationFor(AddressScheme scheme) => scheme switch
    {
        AddressScheme.Tz1 => Convert.FromHexString("fee60e905d91905df9cd6bf8153976e9d77d5051"),
        AddressScheme.Tz2 => Convert.FromHexString("47c81e55f51344d80a8e85c2add86257b51ea3d2"),
        AddressScheme.Tz3 => Convert.FromHexString("894b62c61b208184b80fd72803811ba35d818112"),
        _ => null,
    };

    /// <summary>The alias as Etherlink 8.0 derives it, lowercase <c>0x</c> hex.</summary>
    public static string AddressFor(Address account)
    {
        if (account.Scheme is not { } scheme || ImplementationFor(scheme) is not { } implementation ||
            Base58.CheckDecode(account.Value) is not { Length: 23 } decoded) return LegacyAddressFor(account);
        byte[] initcode = [.. ClonePrefix, .. CloneRuntimeHead, .. implementation, .. CloneRuntimeTail, .. decoded[^20..]];
        byte[] preimage = [0xff, .. Factory, .. Salt, .. Keccak.Hash256(initcode)];
        return "0x" + Convert.ToHexStringLower(Keccak.Hash256(preimage)[^20..]);
    }

    /// <summary>
    /// The alias before Etherlink 8.0 (and still for tz4, tz5 and KT1): the first 20 bytes of
    /// Keccak-256 over the base58 address. Kept to recognise a node that has not upgraded.
    /// </summary>
    public static string LegacyAddressFor(Address account) =>
        "0x" + Convert.ToHexStringLower(Keccak.Hash256(Encoding.UTF8.GetBytes(account.Value))[..20]);
}
