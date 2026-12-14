using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Signet.Models;

/// <summary>
/// WalletConnect v2 as Signet's host sees it. The protocol (pairing, keys, envelopes, relay,
/// sessions, EIP-191/EIP-712 hashing, the alias's ERC-1271 signature format) is the bridge's
/// host-independent library, upstream's <c>TaquitoBridge/src/walletconnect</c> (MIT, no Reown SDK
/// code), shared with the Mac and GTK apps. These are the values its snapshots carry.
/// </summary>
public static class WalletConnect
{
    /// <summary>
    /// Whether text is a WalletConnect pairing code (<c>wc:…@2?…symKey=…</c>), bare or inside a link's
    /// <c>uri</c> parameter. Only a shape check: the library parses it for real.
    /// </summary>
    public static bool LooksLike(string text)
    {
        var trimmed = text.Trim();
        string candidate;
        if (trimmed.StartsWith("wc:", StringComparison.OrdinalIgnoreCase))
            candidate = trimmed;
        else if (UriQueryItem(trimmed, "uri") is { } inner)
            candidate = inner;
        else
            return false;
        return candidate.StartsWith("wc:", StringComparison.OrdinalIgnoreCase) && candidate.Contains("@2", StringComparison.Ordinal)
            && candidate.Contains("symKey=", StringComparison.Ordinal);
    }

    /// <summary>The first <c>name</c> query item of a URL, decoded (upstream's <c>URLComponents.queryItems</c>).</summary>
    private static string? UriQueryItem(string text, string name)
    {
        var start = text.IndexOf('?');
        if (start < 0) return null;
        var end = text.IndexOf('#', start);
        var query = end < 0 ? text[(start + 1)..] : text[(start + 1)..end];
        foreach (var pair in query.Split('&'))
        {
            var equals = pair.IndexOf('=');
            var key = equals < 0 ? pair : pair[..equals];
            if (key != name) continue;
            try { return equals < 0 ? "" : Uri.UnescapeDataString(pair[(equals + 1)..]); }
            catch (UriFormatException) { return null; }
        }
        return null;
    }

    /// <summary>
    /// What a dApp says about itself: shown, trusted for nothing (the library has cut it to size
    /// and kept only https icons).
    /// </summary>
    public sealed record Metadata(string Name, string Description, string Url, IReadOnlyList<string> Icons)
    {
        public string? Host => Uri.TryCreate(Url, UriKind.Absolute, out var url) ? url.Host : null;

        public bool Equals(Metadata? other) =>
            other is not null && Name == other.Name && Description == other.Description && Url == other.Url && Icons.SequenceEqual(other.Icons);
        public override int GetHashCode() => HashCode.Combine(Name, Url);
    }

    /// <param name="RequestedChains">EVM chain ids the dApp asks for, required and optional.</param>
    public sealed record Proposal(string Id, string PairingTopic, Metadata Metadata, IReadOnlyList<int> RequestedChains, IReadOnlyList<int> RequiredChains)
    {
        public bool Equals(Proposal? other) =>
            other is not null && Id == other.Id && PairingTopic == other.PairingTopic && Metadata == other.Metadata
            && RequestedChains.SequenceEqual(other.RequestedChains) && RequiredChains.SequenceEqual(other.RequiredChains);
        public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>One approved session: one dApp, one tz account acting as its Etherlink alias.</summary>
    /// <param name="Account">The tz address the session acts for.</param>
    /// <param name="Alias">Its EVM alias (lowercase).</param>
    public sealed record Session(string Topic, string PairingTopic, Metadata Peer, string Account, string Alias, IReadOnlyList<int> Chains,
                                 int Chain, long Expiry, bool Acknowledged)
    {
        public string Id => Topic;

        public bool Equals(Session? other) =>
            other is not null && Topic == other.Topic && PairingTopic == other.PairingTopic && Peer == other.Peer && Account == other.Account
            && Alias == other.Alias && Chains.SequenceEqual(other.Chains) && Chain == other.Chain && Expiry == other.Expiry
            && Acknowledged == other.Acknowledged;
        public override int GetHashCode() => Topic.GetHashCode(StringComparison.Ordinal);
    }

    public enum RequestKind { SendTransaction, PersonalSign, SignTypedData }

    /// <summary>
    /// A request waiting for the user. The library has already checked the chain and the
    /// address and worked out the digest a signature covers. Upstream's <c>Request.Kind</c> is
    /// <see cref="RequestKind"/>.
    /// </summary>
    /// <param name="Message">personal_sign: the message bytes, hex.</param>
    /// <param name="Digest">Both signing kinds: the 32-byte digest, hex.</param>
    /// <param name="TypedData">eth_signTypedData_v4: the data as the dApp sent it; the domain fields are what the library read from it.</param>
    public sealed record Request(string Key, Metadata Peer, string Account, string Alias, int Chain, RequestKind Kind,
                                 string? To = null, string? Data = null, long? Mutez = null,
                                 string? Message = null, string? Digest = null,
                                 string? TypedData = null, string? DomainName = null, int? DomainChainId = null,
                                 string? VerifyingContract = null, string? PrimaryType = null)
    {
        public string Id => Key;

        /// <summary>The transaction as the gateway call Signet sends.</summary>
        public EVMCall? Call
        {
            get
            {
                if (Kind != RequestKind.SendTransaction || To is not { } to || Mutez is not { } mutez || mutez < 0) return null;
                try { return new EVMCall(to, Data, mutez == 0 ? "0" : mutez.ToString(CultureInfo.InvariantCulture) + EVMCall.WeiPerMutez[1..]); }
                catch (EVMCall.Problem) { return null; }
            }
        }

        /// <summary>personal_sign's message bytes.</summary>
        public byte[]? MessageBytes => Kind == RequestKind.PersonalSign && Message is { } hex ? BytesFromHex(hex) : null;
    }

    public sealed record Snapshot(bool Configured, IReadOnlyList<Proposal> Proposals, IReadOnlyList<Request> Requests, IReadOnlyList<Session> Sessions)
    {
        public static readonly Snapshot Empty = new(false, [], [], []);

        /// <summary>Item by item, so one the host cannot read does not hide the rest. Null for anything but an object.</summary>
        public static Snapshot? From(JsonNode? json)
        {
            if (json is not JsonObject value) return null;
            var configured = value["configured"] is JsonValue flag && flag.GetValueKind() is JsonValueKind.True;
            return new Snapshot(configured, Items<Proposal>(value["proposals"]), Items<Request>(value["requests"]), Items<Session>(value["sessions"]));
        }

        private static List<T> Items<T>(JsonNode? list) where T : class
        {
            var items = new List<T>();
            if (list is not JsonArray array) return items;
            foreach (var node in array)
            {
                try { if (node?.Deserialize<T>(Json) is { } item) items.Add(item); }
                catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException or FormatException) { }
            }
            return items;
        }

        public bool Equals(Snapshot? other) =>
            other is not null && Configured == other.Configured && Proposals.SequenceEqual(other.Proposals)
            && Requests.SequenceEqual(other.Requests) && Sessions.SequenceEqual(other.Sessions);
        public override int GetHashCode() => HashCode.Combine(Configured, Proposals.Count, Requests.Count, Sessions.Count);
    }

    /// <summary>The snapshot's JSON as Swift's <c>Decodable</c> reads it: every non-optional field present and of its type.</summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>A JSON-RPC error for the dApp.</summary>
    public sealed record ErrorReply(int Code, string Message)
    {
        public static readonly ErrorReply UserRejected = new(5000, "User rejected.");
        public static readonly ErrorReply UnsupportedChains = new(5100, "Unsupported chains.");
        public static readonly ErrorReply RequestRejected = new(4001, "User rejected the request.");
        public static ErrorReply InternalError(string why) => new(-32603, why);
    }

    /// <summary>
    /// The relay's project id, from the app's assembly metadata <c>SignetWalletConnectProjectID</c>
    /// (upstream: <c>Info.plist</c>); null when the build has none, and then WalletConnect is shown
    /// but cannot pair.
    /// </summary>
    public static string? ProjectID
    {
        get
        {
            var value = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "SignetWalletConnectProjectID")?.Value?.Trim() ?? "";
            return value.Length == 0 || value.StartsWith("$(", StringComparison.Ordinal) ? null : value;
        }
    }

    public static string AppVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version is { } version ? $"{version.Major}.{version.Minor}.{version.Build}" : "0";

    /// <summary>Signet as dApps see it.</summary>
    public static JsonObject AppMetadata() => new()
    {
        ["name"] = "Signet",
        ["description"] = "A Tezos wallet for Windows",
        ["url"] = "https://signetwallet.org",
        ["icons"] = new JsonArray("https://signetwallet.org/img/signet-256.png"),
    };

    /// <summary>Bytes from hex, with or without <c>0x</c>; null for anything else (upstream's <c>Data(hex:)</c>).</summary>
    public static byte[]? BytesFromHex(string hex)
    {
        var text = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
        if (text.Length % 2 != 0 || !text.All(char.IsAsciiHexDigit)) return null;
        return Convert.FromHexString(text);
    }
}
