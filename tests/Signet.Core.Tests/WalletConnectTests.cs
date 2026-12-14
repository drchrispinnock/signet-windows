using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NSec.Cryptography;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

/// <summary>
/// WalletConnect as the host runs it. The protocol itself is the bridge's library and is tested
/// offline by upstream's <c>TaquitoBridge/test/walletconnect.cjs</c>; here the real bridge runs it,
/// behind a fake relay socket, and a dApp is played with NSec and .NET's ChaCha20-Poly1305
/// (upstream: CryptoKit), so keys and envelopes are checked by an implementation other than the
/// library's.
/// </summary>
public class WalletConnectHostTests
{
    public const string Uri = "wc:7f6e504bfad60b485450578e05678ed3e8e8c4751d3c6160be17160d63ec90f9@2?relay-protocol=irn&symKey=587d5484ce2a2a6ee3ba1962fdd7e8588e06200c46823bd18fbd67def96ad303";

    [Fact]
    public void KnowsAPairingCode()
    {
        Assert.True(WalletConnect.LooksLike(Uri));
        Assert.True(WalletConnect.LooksLike("https://example.org/wc?uri=" + System.Uri.EscapeDataString(Uri)));
        Assert.False(WalletConnect.LooksLike("signet://?type=tzip10&data=abc"));
        Assert.False(WalletConnect.LooksLike("wc:8a5e5bdc-a0e4-4702-ba63-8f1a5655744f@1?bridge=x&key=41"));
        Assert.Equal(new QRPayload.WalletConnectContent(Uri), QRPayload.Classify(Uri));
        Assert.Equal(new QRPayload.AddressContent(new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb")), QRPayload.Classify("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb"));
    }

    [Fact]
    public void OpensSocketsToTheRelayOnly()
    {
        Assert.True(WalletConnectSocketPolicy.Allows(new System.Uri("wss://relay.walletconnect.org?auth=x&projectId=y")));
        Assert.False(WalletConnectSocketPolicy.Allows(new System.Uri("ws://relay.walletconnect.org")));
        Assert.False(WalletConnectSocketPolicy.Allows(new System.Uri("wss://relay.walletconnect.org:8443")));
        Assert.False(WalletConnectSocketPolicy.Allows(new System.Uri("wss://relay.walletconnect.org.evil.example")));
        Assert.False(WalletConnectSocketPolicy.Allows(new System.Uri("wss://example.org")));
    }

    /// <summary>Windows: the file's owner-only ACL is <c>PrivateFile</c>'s, and the Mac's mode check is dropped (TestSupport).</summary>
    [Fact]
    public void KeepsTheStateInAPrivateFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        try
        {
            var storage = new WalletConnectStorage(directory);
            Assert.Null(storage.Get("state"));
            storage.Set("state", """{"version":1}""");
            Assert.Equal("""{"version":1}""", new WalletConnectStorage(directory).Get("state"));
            storage.Set("other", "kept in memory");
            Assert.Equal(["walletconnect.json"], Directory.GetFiles(directory).Select(Path.GetFileName));
        }
        finally { Directory.Delete(directory, true); }
    }
}

// ---- A dApp and a relay, for the bridge to talk to ----------------------------------------------

/// <summary>The dApp's half of the protocol.</summary>
internal static class DAppSide
{
    public static string Topic(byte[] key) => Convert.ToHexStringLower(SHA256.HashData(key));

    public static Key NewKey() => Key.Create(KeyAgreementAlgorithm.X25519);

    public static string PublicKeyHex(Key key) => Convert.ToHexStringLower(key.PublicKey.Export(KeyBlobFormat.RawPublicKey));

    public static byte[] SessionKey(Key privateKey, string peer)
    {
        var algorithm = KeyAgreementAlgorithm.X25519;
        var peerKey = NSec.Cryptography.PublicKey.Import(algorithm, Convert.FromHexString(peer), KeyBlobFormat.RawPublicKey);
        using var shared = algorithm.Agree(privateKey, peerKey) ?? throw new InvalidOperationException("no shared secret");
        return KeyDerivationAlgorithm.HkdfSha256.DeriveBytes(shared, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty, 32);
    }

    public static string Seal(string json, byte[] key)
    {
        var plain = Encoding.UTF8.GetBytes(json);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var box = new System.Security.Cryptography.ChaCha20Poly1305(key)) box.Encrypt(nonce, plain, cipher, tag);
        return Convert.ToBase64String([0, .. nonce, .. cipher, .. tag]);
    }

    public static JsonObject Open(string envelope, byte[] key)
    {
        var bytes = Convert.FromBase64String(envelope);
        Assert.Equal(0, bytes[0]);
        var nonce = bytes.AsSpan(1, 12);
        var cipher = bytes.AsSpan(13, bytes.Length - 13 - 16);
        var tag = bytes.AsSpan(bytes.Length - 16);
        var plain = new byte[cipher.Length];
        using (var box = new System.Security.Cryptography.ChaCha20Poly1305(key)) box.Decrypt(nonce, cipher, tag, plain);
        return (JsonObject)JsonNode.Parse(plain)!;
    }

    public static int? Int(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
    public static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>
/// Stands in for wss://relay.walletconnect.org: acknowledges every request, records what is
/// published, and delivers what a test puts on a topic.
/// </summary>
internal sealed partial class FakeRelay
{
    public sealed record Published(string Topic, string Message, int Tag);

    private readonly Lock gate = new();
    private Socket? socket;
    private readonly List<Uri> urls = [];
    private readonly List<Published> published = [];
    private readonly List<JsonObject> approvals = [];
    private readonly List<string> subscribed = [];
    private int deliveryID = 1;

    public IReadOnlyList<Uri> Urls { get { lock (gate) return [.. urls]; } }
    public IReadOnlyList<Published> PublishedMessages { get { lock (gate) return [.. published]; } }
    public IReadOnlyList<JsonObject> Approvals { get { lock (gate) return [.. approvals]; } }
    public IReadOnlyList<string> Subscribed { get { lock (gate) return [.. subscribed]; } }

    public sealed class Socket(FakeRelay relay, Action<BridgeWebSocketEvent> events) : IBridgeWebSocket
    {
        public Action<BridgeWebSocketEvent> Events { get; } = events;
        public void Send(string text) => relay.Received(text);
        public void Close() { }
    }

    public BridgeWebSocketFactory Factory => (url, events) =>
    {
        var made = new Socket(this, events);
        lock (gate)
        {
            socket = made;
            urls.Add(url);
        }
        _ = Task.Run(() => events(new BridgeWebSocketEvent.Open()));
        return made;
    };

    [GeneratedRegex("""(?<="id":)\d+""")]
    private static partial Regex IdPattern();

    public void Received(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject json || DAppSide.Str(json["method"]) is not { } method) return;
        var id = IdPattern().Match(text);
        if (!id.Success) return;
        var parameters = json["params"] as JsonObject ?? [];
        lock (gate)
        {
            switch (method)
            {
                case "irn_publish":
                    published.Add(new Published(DAppSide.Str(parameters["topic"]) ?? "", DAppSide.Str(parameters["message"]) ?? "", DAppSide.Int(parameters["tag"]) ?? 0));
                    break;
                case "wc_approveSession":
                    approvals.Add((JsonObject)parameters.DeepClone());
                    break;
                case "irn_subscribe":
                    subscribed.Add(DAppSide.Str(parameters["topic"]) ?? "");
                    break;
                case "irn_batchSubscribe":
                    if (parameters["topics"] is JsonArray topics) subscribed.AddRange(topics.Select(t => DAppSide.Str(t) ?? ""));
                    break;
            }
        }
        Reply($$"""{"id":{{id.Value}},"jsonrpc":"2.0","result":true}""");
    }

    public void Deliver(string topic, string message, int tag = 1100)
    {
        int id;
        lock (gate) id = ++deliveryID;
        Reply($$"""{"id":{{id}},"jsonrpc":"2.0","method":"irn_subscription","params":{"id":"s","data":{"topic":"{{topic}}","message":"{{message}}","tag":{{tag}} } } }""");
    }

    private void Reply(string text)
    {
        Socket? current;
        lock (gate) current = socket;
        current?.Events(new BridgeWebSocketEvent.Message(text));
    }
}

internal static class Eventually
{
    public static async Task Until(string what, Func<bool> condition, double timeout = 10)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed.TotalSeconds > timeout) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}

// ---- The whole path -----------------------------------------------------------------------------

/// <summary>Pairing, a proposal, the session and its requests, through the real bridge and the model.</summary>
public class WalletConnectSessionTests
{
    private readonly byte[] pairingKey = Enumerable.Repeat((byte)0x6b, 32).ToArray();
    private readonly Key dAppKey = DAppSide.NewKey();
    private static readonly Wallet Account = new("Alice", new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb"),
        publicKey: "edpkuBknW28nW72KG6RoHtYW7p12T6GKc7nAbwYX5m8Wd9sDVC9yav", keyKind: KeyKind.Unencrypted);
    private static string Alias => EtherlinkAlias.AddressFor(Account.Address);

    private static WalletViewModel Model(FakeRelay relay, bool materialized = true)
    {
        var store = new InMemoryWalletStore();
        store.Add(Account, "unencrypted:edsk3gUfUPyBSfrS9CCgmCiQsTCHGkviBDusMxDJstFtojtc1zcpsh");
        return new WalletViewModel(chain: new MockChainService(), walletStore: store,
            walletConnectFactory: _ => new WalletConnectManager(new WalletConnectStorage(null), "test-project", relay.Factory))
        {
            EVMCodeReader = (_, _) => Task.FromResult(materialized ? "0xef0100ff00000000000000000000000000000000ffff08" : "0x"),
        };
    }

    /// <summary>Pairs, proposes on Etherlink mainnet and approves; returns the session topic and key as the dApp has them.</summary>
    private async Task<(string Topic, byte[] Key)> Session(WalletViewModel model, FakeRelay relay, string[]? chains = null)
    {
        chains ??= ["eip155:42793"];
        var pairingTopic = DAppSide.Topic(pairingKey);
        await model.WalletConnect.Pair($"wc:{pairingTopic}@2?relay-protocol=irn&symKey={Convert.ToHexStringLower(pairingKey)}");
        Assert.Contains(pairingTopic, relay.Subscribed);
        Assert.All(relay.Urls, url => Assert.True(WalletConnectSocketPolicy.Allows(url)));
        var chainList = string.Join(",", chains.Select(c => $"\"{c}\""));
        relay.Deliver(pairingTopic, DAppSide.Seal($$"""{"id":77,"jsonrpc":"2.0","method":"wc_sessionPropose","params":{"proposer":{"publicKey":"{{DAppSide.PublicKeyHex(dAppKey)}}","metadata":{"name":"Lend","url":"https://lend.example","icons":[]} },"optionalNamespaces":{"eip155":{"chains":[{{chainList}}],"methods":["eth_sendTransaction"],"events":[]} } } }""", pairingKey));
        await Eventually.Until("the proposal", () => model.WalletConnect.Proposals.Count == 1);
        var proposal = Assert.IsType<WalletConnectManager.Item.ProposalItem>(model.WalletConnect.Current).Proposal;
        Assert.Equal("Lend", proposal.Metadata.Name);
        Assert.Equal("lend.example", proposal.Metadata.Host);
        Assert.Contains(model.WalletConnectChains, c => c.ChainID == 42793);
        Assert.Equal(["Alice"], model.WalletConnectAccounts.Select(w => w.Alias));
        await model.WalletConnect.Approve(proposal, Account.Address, 42793);
        var approval = relay.Approvals[^1];
        var answer = DAppSide.Open(DAppSide.Str(approval["sessionProposalResponse"])!, pairingKey);
        var ours = DAppSide.Str(answer["result"]?["responderPublicKey"])!;
        var key = DAppSide.SessionKey(dAppKey, ours);
        var topic = DAppSide.Str(approval["sessionTopic"])!;
        Assert.Equal(DAppSide.Topic(key), topic);
        var settle = DAppSide.Open(DAppSide.Str(approval["sessionSettlementRequest"])!, key);
        var accounts = settle["params"]?["namespaces"]?["eip155"]?["accounts"] as JsonArray;
        Assert.Equal([$"eip155:42793:{Alias}"], accounts!.Select(DAppSide.Str));
        await Eventually.Until("the session", () => model.WalletConnect.Sessions.Count == 1 && model.WalletConnect.Proposals.Count == 0);
        return (topic, key);
    }

    private static void Ask(FakeRelay relay, string topic, byte[] key, int id, string method, string parameters) =>
        relay.Deliver(topic, DAppSide.Seal($$"""{"id":{{id}},"jsonrpc":"2.0","method":"wc_sessionRequest","params":{"request":{"method":"{{method}}","params":{{parameters}} },"chainId":"eip155:42793"} }""", key), 1108);

    private static async Task<JsonObject> Answer(FakeRelay relay, string topic, byte[] key, int id)
    {
        JsonObject? found = null;
        await Eventually.Until($"the answer to {id}", () =>
        {
            found = relay.PublishedMessages.Where(p => p.Topic == topic)
                .Select(p => { try { return DAppSide.Open(p.Message, key); } catch (Exception) { return null; } })
                .LastOrDefault(m => m is not null && DAppSide.Int(m["id"]) == id);
            return found is not null;
        });
        return found!;
    }

    private static async Task<WalletConnect.Request> Waiting(WalletViewModel model)
    {
        await Eventually.Until("a request", () => model.WalletConnect.Requests.Count == 1);
        return Assert.IsType<WalletConnectManager.Item.RequestItem>(model.WalletConnect.Current).Request;
    }

    private static int? ErrorCode(JsonObject answer) => DAppSide.Int(answer["error"]?["code"]);

    [Fact]
    public async Task PairsAndAnswersWhatNeedsNoDecision()
    {
        var relay = new FakeRelay();
        var model = Model(relay);
        var (topic, key) = await Session(model, relay);
        Ask(relay, topic, key, 1, "eth_accounts", "[]");
        Assert.Equal([Alias], ((JsonArray)(await Answer(relay, topic, key, 1))["result"]!).Select(DAppSide.Str));
        Ask(relay, topic, key, 2, "eth_sign", $"[\"{Alias}\",\"0x00\"]");
        Assert.Equal(4200, ErrorCode(await Answer(relay, topic, key, 2)));
        Ask(relay, topic, key, 3, "personal_sign", $"[\"0x00\",\"0x{new string('2', 40)}\"]");
        Assert.Equal(4100, ErrorCode(await Answer(relay, topic, key, 3)));
        Assert.Empty(model.WalletConnect.Requests);

        var session = model.WalletConnect.Sessions[0];
        await model.WalletConnect.Disconnect(session);
        Assert.Empty(model.WalletConnect.Sessions);
        var delete = DAppSide.Open(relay.PublishedMessages[^1].Message, key);
        Assert.Equal("wc_sessionDelete", DAppSide.Str(delete["method"]));
    }

    [Fact]
    public async Task RefusesAProposalForAnotherChain()
    {
        var relay = new FakeRelay();
        var model = Model(relay);
        var pairingTopic = DAppSide.Topic(pairingKey);
        await model.WalletConnect.Pair($"wc:{pairingTopic}@2?relay-protocol=irn&symKey={Convert.ToHexStringLower(pairingKey)}");
        relay.Deliver(pairingTopic, DAppSide.Seal($$"""{"id":78,"jsonrpc":"2.0","method":"wc_sessionPropose","params":{"proposer":{"publicKey":"{{DAppSide.PublicKeyHex(dAppKey)}}","metadata":{"name":"Other"} },"requiredNamespaces":{"eip155":{"chains":["eip155:1"],"methods":[],"events":[]} } } }""", pairingKey));
        await Eventually.Until("the proposal", () => model.WalletConnect.Proposals.Count == 1);
        var proposal = model.WalletConnect.Proposals[0];
        await Assert.ThrowsAnyAsync<Exception>(() => model.WalletConnect.Approve(proposal, Account.Address, 42793));
        var refusal = DAppSide.Open(relay.PublishedMessages.Last(p => p.Topic == pairingTopic).Message, pairingKey);
        Assert.Equal(5100, ErrorCode(refusal));
        Assert.Equal(1120, relay.PublishedMessages[^1].Tag);
        await Eventually.Until("the proposal to go", () => model.WalletConnect.Proposals.Count == 0);
    }

    [Fact]
    public async Task SendsADAppTransactionAndAnswersTheEVMHash()
    {
        var relay = new FakeRelay();
        var model = Model(relay);
        var (topic, key) = await Session(model, relay);
        Ask(relay, topic, key, 4, "eth_sendTransaction",
            $$"""[{"from":"{{Alias}}","to":"0x{{new string('3', 40)}}","data":"0xa9059cbb{{new string('0', 128)}}","value":"0xe8d4a51000"}]""");
        var request = await Waiting(model);
        Assert.Equal(1, request.Call?.Mutez);
        Assert.Equal("0xa9059cbb", request.Call?.Selector);
        var estimate = await model.EstimateWalletConnect(request);
        var hash = await model.ApproveWalletConnect(request, estimate, null);
        Assert.Equal(EVMCall.TransactionHashForOperation(MockChainService.MockEVMCallHash), hash);
        Assert.Equal(hash, DAppSide.Str((await Answer(relay, topic, key, 4))["result"]));
        await Eventually.Until("the request to go", () => model.WalletConnect.Current is null);
    }

    [Fact]
    public async Task SignsPersonalMessagesForTheAliasVerifier()
    {
        var relay = new FakeRelay();
        var model = Model(relay);
        var (topic, key) = await Session(model, relay);
        Ask(relay, topic, key, 5, "personal_sign", $"[\"0x68656c6c6f20776f726c64\",\"{Alias}\"]");
        var request = await Waiting(model);
        Assert.Equal("hello world"u8.ToArray(), request.MessageBytes);
        Assert.Equal("d9eba16ed0ecae432b71fe008c98cc872bb4cc214d3220a36f365326cf807d68", Convert.ToHexStringLower(model.WalletConnectDigest(request)));
        var signature = await model.SignWalletConnect(request, null);
        // The mock signs a digest as the digest twice: 64 raw bytes, not wrapped once the alias has code.
        Assert.Equal("0x" + string.Concat(Enumerable.Repeat("d9eba16ed0ecae432b71fe008c98cc872bb4cc214d3220a36f365326cf807d68", 2)), signature);
        Assert.Equal(signature, DAppSide.Str((await Answer(relay, topic, key, 5))["result"]));
    }

    [Fact]
    public async Task WrapsSignaturesUntilTheAliasExistsAndRefusesTypedDataForAnotherChain()
    {
        var relay = new FakeRelay();
        var model = Model(relay, materialized: false);
        var (topic, key) = await Session(model, relay);
        Ask(relay, topic, key, 6, "personal_sign", $"[\"0x01\",\"{Alias}\"]");
        var signature = await model.SignWalletConnect(await Waiting(model), null);
        Assert.EndsWith(string.Concat(Enumerable.Repeat("6492", 16)), signature);
        Assert.Contains(Convert.ToHexStringLower("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb"u8), signature);

        // The library refuses typed data for another chain before it reaches the user.
        const string typed = """{\"types\":{\"EIP712Domain\":[{\"name\":\"chainId\",\"type\":\"uint256\"}],\"M\":[{\"name\":\"x\",\"type\":\"uint256\"}]},\"primaryType\":\"M\",\"domain\":{\"chainId\":1},\"message\":{\"x\":1}}""";
        Ask(relay, topic, key, 7, "eth_signTypedData_v4", $"[\"{Alias}\",\"{typed}\"]");
        Assert.Equal(-32602, ErrorCode(await Answer(relay, topic, key, 7)));

        var good = typed.Replace("""\"chainId\":1}""", """\"chainId\":42793}""", StringComparison.Ordinal);
        Ask(relay, topic, key, 8, "eth_signTypedData_v4", $"[\"{Alias}\",\"{good}\"]");
        var request = await Waiting(model);
        Assert.True(request.Kind == WalletConnect.RequestKind.SignTypedData && request.PrimaryType == "M" && request.DomainChainId == 42793);
        await model.RejectWalletConnect(request);
        Assert.Equal(4001, ErrorCode(await Answer(relay, topic, key, 8)));
    }
}

/// <summary>
/// The connection sheet's check of the account's alias, and its link, for an account and an
/// Etherlink that need not be the selected ones.
/// </summary>
public class WalletConnectAliasTests
{
    [Fact]
    public async Task ChecksAndLinksTheChosenAccountOnTheChosenEtherlink()
    {
        var other = new Wallet("Bob", new Address("tz1KqTpEZ7Yob7QbPE4Hy4Wo8fHG8LhKxZSx"), publicKey: null, keyKind: KeyKind.Unencrypted);
        var selected = new Wallet("Alice", new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb"), publicKey: null, keyKind: KeyKind.Unencrypted);
        var store = new InMemoryWalletStore();
        store.Add(selected, "unencrypted:edsk3gUfUPyBSfrS9CCgmCiQsTCHGkviBDusMxDJstFtojtc1zcpsh");
        store.Add(other, "unencrypted:edsk3gUfUPyBSfrS9CCgmCiQsTCHGkviBDusMxDJstFtojtc1zcpsh");
        lock (MockChainService.LinkedAliases) MockChainService.LinkedAliases.Remove(other.Address);
        var model = new WalletViewModel(chain: new MockChainService(), walletStore: store);
        var chain = model.WalletConnectChains.First(c => c.ChainID == 42793);
        var bob = model.WalletConnectAccounts.First(w => w.Alias == "Bob");

        Assert.Equal(new EtherlinkAliasStatus.Unlinked(EtherlinkAlias.AddressFor(other.Address)), await model.WalletConnectAliasStatusFor(bob, chain));
        var estimate = await model.EstimateWalletConnectLinkFor(bob, chain);
        Assert.Equal(0.001291m, estimate.Fee);
        await model.LinkForWalletConnect(bob, chain, estimate, null);
        Assert.True((await model.WalletConnectAliasStatusFor(bob, chain)).IsLinked);
    }
}
