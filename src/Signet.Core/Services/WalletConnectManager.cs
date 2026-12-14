using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using Signet.Models;

namespace Signet.Services;

/// <summary>
/// The WalletConnect library's state for one wallet directory: <c>walletconnect.json</c>, a private
/// file (S10) holding the relay client key and the session keys. Like the Octez Connect state it
/// is not backed up: a lost session is paired again. The library keeps everything under one key,
/// <c>state</c>; nothing else is written.
/// </summary>
public sealed class WalletConnectStorage : IBridgeStorage
{
    public const string Key = "state";
    public const string FileName = "walletconnect.json";
    private readonly string? path;
    private readonly Lock gate = new();
    private readonly Dictionary<string, string> memory = [];

    /// <param name="directory">The wallet directory; null keeps the state in memory (tests).</param>
    public WalletConnectStorage(string? directory) => path = directory is null ? null : Path.Combine(directory, FileName);

    public string? Get(string key)
    {
        lock (gate)
        {
            if (key != Key || path is null) return memory.TryGetValue(key, out var value) ? value : null;
            try { return PrivateFile.Read(path, 4 << 20) is { } data ? Encoding.UTF8.GetString(data) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }
    }

    public void Set(string key, string value)
    {
        lock (gate)
        {
            if (key != Key || path is null) { memory[key] = value; return; }
            try { PrivateFile.Write(path, Encoding.UTF8.GetBytes(value)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Delete(string key)
    {
        lock (gate)
        {
            if (key != Key || path is null) { memory.Remove(key); return; }
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// Drives the WalletConnect library (upstream's <c>TaquitoBridge/src/walletconnect</c>) in a bridge
/// instance of its own, so a read timing out on the shared bridge cannot drop a session, and
/// mirrors what it holds for the sheets: proposals and requests waiting for the user, and
/// sessions. It decides nothing about money: <c>WalletViewModel</c> estimates, signs and sends,
/// then hands the operation hash or signature back through <c>RespondTransaction</c> /
/// <c>RespondSignature</c>. Touched on the UI thread only; bridge events are posted to the
/// <see cref="SynchronizationContext"/> it was made on.
/// </summary>
public sealed partial class WalletConnectManager : ObservableObject
{
    /// <summary>What waits for the user, proposals first: one sheet at a time.</summary>
    public abstract record Item
    {
        public sealed record ProposalItem(WalletConnect.Proposal Proposal) : Item;
        public sealed record RequestItem(WalletConnect.Request Request) : Item;

        public string Id => this switch
        {
            ProposalItem p => $"proposal-{p.Proposal.Id}",
            RequestItem r => $"request-{r.Request.Key}",
            _ => "",
        };
    }

    public Item? Current =>
        Proposals.Count > 0 ? new Item.ProposalItem(Proposals[0]) : Requests.Count > 0 ? new Item.RequestItem(Requests[0]) : null;

    [ObservableProperty] private IReadOnlyList<WalletConnect.Session> sessions = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Current))] private IReadOnlyList<WalletConnect.Proposal> proposals = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Current))] private IReadOnlyList<WalletConnect.Request> requests = [];
    [ObservableProperty] private bool isPairing;
    /// <summary>The relay socket is up.</summary>
    [ObservableProperty] private bool isConnected;
    /// <summary>No project id in this build: nothing can be paired.</summary>
    public bool IsConfigured { get; }

    private readonly TaquitoBridge bridge;
    private readonly string? projectID;
    private readonly SynchronizationContext? ui = SynchronizationContext.Current;
    private Task? starting;

    /// <param name="storage">Where the library keeps its state (<see cref="WalletConnectStorage"/>).</param>
    /// <param name="projectID">The relay's project id; null loads sessions but opens no socket.</param>
    /// <param name="webSocketFactory">The sockets the bridge may open (<see cref="WalletConnectSocketPolicy.Factory"/>).</param>
    public WalletConnectManager(IBridgeStorage storage, string? projectID, BridgeWebSocketFactory? webSocketFactory, TaquitoBridge? bridge = null)
    {
        this.bridge = bridge ?? new TaquitoBridge();
        this.projectID = projectID;
        IsConfigured = projectID is not null;
        this.bridge.Storage = storage;
        this.bridge.WebSocketFactory = webSocketFactory;
        this.bridge.EventHandler = json =>
        {
            if (ui is null) Handle(json);
            else ui.Post(_ => Handle(json), null);
        };
    }

    /// <summary>
    /// Loads the sessions and, with a project id, listens on the relay (only once there is
    /// anything to listen for, so a wallet that never pairs never opens the socket).
    /// </summary>
    public Task Start()
    {
        if (starting is { } running) return running;
        var task = StartNow();
        starting = task;
        return Watch(task);

        async Task Watch(Task inner)
        {
            try { await inner; }
            catch
            {
                if (starting == inner) starting = null;
                throw;
            }
        }
    }

    private async Task StartNow()
    {
        var options = new JsonObject
        {
            ["metadata"] = WalletConnect.AppMetadata(),
            ["userAgent"] = $"wc-2/js-signet-{WalletConnect.AppVersion}/windows/signet",
        };
        if (projectID is not null) options["projectId"] = projectID;
        Apply(await bridge.Call("wcStart", options));
    }

    public async Task Stop()
    {
        starting = null;
        try { await bridge.Call("wcStop"); } catch (Exception) { }
        bridge.EventHandler = null;
        bridge.WebSocketFactory = null;
    }

    /// <summary>Pairs with the dApp's <c>wc:</c> code; its proposal then arrives and waits in <c>Proposals</c>.</summary>
    public async Task Pair(string text)
    {
        await Start();
        IsPairing = true;
        try { Apply(await bridge.Call("wcPair", text.Trim())); }
        finally { IsPairing = false; }
    }

    /// <summary>
    /// Approves <c>proposal</c> for <c>account</c> (a tz1–tz3 address), acting as its Etherlink alias, on
    /// the EVM chain <c>chainID</c>.
    /// </summary>
    public async Task Approve(WalletConnect.Proposal proposal, Address account, int chainID)
    {
        await bridge.Call("wcApprove", proposal.Id, account.Value, EtherlinkAlias.AddressFor(account), chainID);
        await Refresh();
    }

    public async Task Reject(WalletConnect.Proposal proposal, WalletConnect.ErrorReply? reply = null)
    {
        reply ??= WalletConnect.ErrorReply.UserRejected;
        try { await bridge.Call("wcReject", proposal.Id, reply.Code, reply.Message); } catch (Exception) { }
        await Refresh();
    }

    public async Task RespondError(WalletConnect.Request request, WalletConnect.ErrorReply? reply = null)
    {
        reply ??= WalletConnect.ErrorReply.RequestRejected;
        try { await bridge.Call("wcRespondError", request.Key, reply.Code, reply.Message); } catch (Exception) { }
        await Refresh();
    }

    /// <summary>Answers a transaction with the EVM hash of the operation that carried it; returns that hash.</summary>
    public async Task<string> RespondTransaction(WalletConnect.Request request, string operationHash)
    {
        try
        {
            return (await bridge.Call("wcRespondTransaction", request.Key, operationHash)).StringValue
                ?? throw new WalletConnectError.BadSignature();
        }
        finally { _ = Refresh(); }
    }

    /// <summary>
    /// Answers a signature request; the library sends the raw 64 bytes, ERC-6492-wrapped while
    /// the alias has no code. Returns what was sent.
    /// </summary>
    public async Task<string> RespondSignature(WalletConnect.Request request, string signature, string publicKey, bool aliasHasCode)
    {
        try
        {
            return (await bridge.Call("wcRespondSignature", request.Key, signature, publicKey, aliasHasCode)).StringValue
                ?? throw new WalletConnectError.BadSignature();
        }
        finally { _ = Refresh(); }
    }

    public async Task Disconnect(WalletConnect.Session session)
    {
        try { await bridge.Call("wcDisconnect", session.Topic); } catch (Exception) { }
        await Refresh();
    }

    public async Task Refresh()
    {
        try { Apply(await bridge.Call("wcSnapshot")); }
        catch (Exception) { }
    }

    // ---- Events ----------------------------------------------------------------------------------

    public void Handle(string json)
    {
        JsonObject? value;
        try { value = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return; }
        if (value?["kind"] is not JsonValue kindValue || kindValue.GetValueKind() != JsonValueKind.String) return;
        switch (kindValue.GetValue<string>())
        {
            case "changed":
                Apply(value);
                break;
            case "status":
                IsConnected = value["status"] is JsonValue status && status.GetValueKind() == JsonValueKind.String && status.GetValue<string>() == "connected";
                break;
            case "stopped":
                // The bridge discarded its context (a read timed out): the state is on disk, so
                // start again; what was waiting in memory is gone, and the dApps time out.
                starting = null;
                IsConnected = false;
                Proposals = [];
                Requests = [];
                _ = Restart();
                break;
        }

        async Task Restart()
        {
            try { await Start(); } catch (Exception) { }
        }
    }

    private void Apply(JSONValue value)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(value.JsonText); }
        catch (JsonException) { return; }
        Apply(node);
    }

    private void Apply(JsonNode? node)
    {
        if (WalletConnect.Snapshot.From(node) is not { } snapshot) return;
        if (!Sessions.SequenceEqual(snapshot.Sessions)) Sessions = snapshot.Sessions;
        if (!Proposals.SequenceEqual(snapshot.Proposals)) Proposals = snapshot.Proposals;
        if (!Requests.SequenceEqual(snapshot.Requests)) Requests = snapshot.Requests;
    }
}

/// <summary>Why a WalletConnect request could not be carried out (upstream's <c>WalletConnectError</c>).</summary>
public abstract class WalletConnectError(string message) : Exception(message), IEquatable<WalletConnectError>
{
    public sealed class Layer2Off(int chain)
        : WalletConnectError($"This request is for EVM chain {chain}, which is not on in Networks. Turn Layer 2 on for that network and try again.");
    public sealed class NotOurAccount() : WalletConnectError("The account this session acts for is no longer in this wallet.");
    public sealed class CannotSignMessages(string alias) : WalletConnectError($"{alias} cannot sign messages for a dApp (AirGap Vault signs operations only).");
    public sealed class WrongChain(int asked, int expected)
        : WalletConnectError($"The data to sign is for chain {asked}, but this session is on chain {expected}. Signet refuses it.");
    public sealed class UnknownOutcome(string hash)
        : WalletConnectError($"Operation {hash[..Math.Min(12, hash.Length)]}… was signed but the node's answer was lost. It may still be included; the dApp was told it failed.");
    public sealed class BadSignature() : WalletConnectError("The signer returned a signature Signet could not read.");

    public bool Equals(WalletConnectError? other) => other is not null && other.GetType() == GetType() && other.Message == Message;
    public override bool Equals(object? obj) => Equals(obj as WalletConnectError);
    public override int GetHashCode() => HashCode.Combine(GetType(), Message);
}
