using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Signet.Services;

/// <summary>
/// Reads from a Layer 2's EVM JSON-RPC node (<c>Network.L2EVMRPCURL</c>): what a dApp sees of a call
/// Signet made through the gateway. Signet never sends EVM transactions here; it only checks
/// receipts and the chain id, through <c>BoundedHTTP</c> like every other native read (S19).
/// </summary>
public sealed record EVMNode(Uri Url)
{
    public HttpClient Session { get; init; } = Http.Shared;

    public sealed record Log(string Address, IReadOnlyList<string> Topics, string Data)
    {
        public bool Equals(Log? other) => other is not null && Address == other.Address && Topics.SequenceEqual(other.Topics) && Data == other.Data;
        public override int GetHashCode() => HashCode.Combine(Address, Data);
    }

    public sealed record Receipt(string TransactionHash, bool Succeeded, string From, long BlockNumber, IReadOnlyList<Log> Logs)
    {
        public bool Equals(Receipt? other) =>
            other is not null && TransactionHash == other.TransactionHash && Succeeded == other.Succeeded && From == other.From
            && BlockNumber == other.BlockNumber && Logs.SequenceEqual(other.Logs);
        public override int GetHashCode() => HashCode.Combine(TransactionHash, BlockNumber);
    }

    public abstract class Failure(string message) : Exception(message), IEquatable<Failure>
    {
        public sealed class BadReply() : Failure("The EVM node's reply could not be read.");
        public sealed class Node(string message) : Failure(message);

        public bool Equals(Failure? other) => other is not null && other.GetType() == GetType() && other.Message == Message;
        public override bool Equals(object? obj) => Equals(obj as Failure);
        public override int GetHashCode() => HashCode.Combine(GetType(), Message);
    }

    /// <summary>The receipt for <c>hash</c>, or null while the node does not know it.</summary>
    public async Task<Receipt?> ReceiptFor(string hash)
    {
        var result = await Call("eth_getTransactionReceipt", hash);
        return result is null ? null : ReceiptFrom(result);
    }

    /// <summary>Native balance in wei, as a decimal string (it may exceed 64 bits).</summary>
    public async Task<string> BalanceOf(string address)
    {
        if (Text(await Call("eth_getBalance", address, "latest")) is not { } text || !text.StartsWith("0x", StringComparison.Ordinal)) throw new Failure.BadReply();
        return DecimalFromQuantity(text);
    }

    /// <summary>The code at <c>address</c>, lowercase <c>0x</c> hex (<c>0x</c> for none).</summary>
    public async Task<string> CodeAt(string address)
    {
        if (Text(await Call("eth_getCode", address, "latest")) is not { } text || !text.StartsWith("0x", StringComparison.Ordinal)) throw new Failure.BadReply();
        return text.ToLowerInvariant();
    }

    /// <summary>The EVM chain id the node serves.</summary>
    public async Task<int> ChainID()
    {
        if (Text(await Call("eth_chainId")) is not { } text || Quantity(text) is not { } id || id > int.MaxValue) throw new Failure.BadReply();
        return (int)id;
    }

    public static Receipt ReceiptFrom(JsonNode? json)
    {
        if (json is not JsonObject record
            || Text(record["transactionHash"]) is not { } hash
            || (Text(record["status"]) is { } statusText ? Quantity(statusText) : null) is not { } status
            || Text(record["from"]) is not { } from
            || (Text(record["blockNumber"]) is { } blockText ? Quantity(blockText) : null) is not { } block
            || record["logs"] is not JsonArray logs)
            throw new Failure.BadReply();
        return new Receipt(hash.ToLowerInvariant(), status == 1, from.ToLowerInvariant(), block,
            logs.Select(log =>
            {
                if (log is not JsonObject entry || Text(entry["address"]) is not { } address || entry["topics"] is not JsonArray topics
                    || Text(entry["data"]) is not { } data)
                    throw new Failure.BadReply();
                return new Log(address.ToLowerInvariant(),
                    topics.Select(t => Text(t)?.ToLowerInvariant() ?? throw new Failure.BadReply()).ToList(),
                    data.ToLowerInvariant());
            }).ToList());
    }

    public static string DecimalFromQuantity(string text)
    {
        var hex = text[2..];
        if (!hex.All(char.IsAsciiHexDigit)) throw new Failure.BadReply();
        return hex.Length == 0 ? "0" : BigInteger.Parse("0" + hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
    }

    public static long? Quantity(string text)
    {
        if (!text.StartsWith("0x", StringComparison.Ordinal) || text.Length <= 2 || text.Length > 15) return null;
        return long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private async Task<JsonNode?> Call(string method, params string[] parameters)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = new JsonArray(parameters.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
        };
        var reply = await Http.PostJSON(Session, Url, body.ToJsonString(), TimeSpan.FromSeconds(20), 4 << 20, BoundedHTTP.JSONLimits.Page);
        JsonObject? json;
        try { json = reply.IsSuccess ? JsonNode.Parse(reply.Body) as JsonObject : null; }
        catch (JsonException) { json = null; }
        if (json is null) throw new Failure.BadReply();
        if (json["error"] is JsonObject error) throw new Failure.Node(Text(error["message"]) ?? "error");
        return json["result"];
    }
}
