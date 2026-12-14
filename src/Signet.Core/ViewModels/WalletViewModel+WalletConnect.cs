using Signet.Models;
using Signet.Services;
using WalletConnectRequest = Signet.Models.WalletConnect.Request;

namespace Signet.ViewModels;

/// <summary>
/// An Etherlink EVM chain a WalletConnect session can use: a network's Layer 2, turned on, with
/// a known EVM chain id.
/// </summary>
/// <param name="Network">The Layer 2 network (<c>Network.Layer2</c>), whose Michelson node carries out the calls.</param>
public sealed record WalletConnectChain(Network Network, int ChainID)
{
    public int Id => ChainID;
    public string Name => Network.Name;
}

public sealed partial class WalletViewModel
{
    /// <summary>EVM dApps on Etherlink over WalletConnect, acting as the account's alias.</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private WalletConnectManager walletConnect;
    /// <summary>Reads the EVM code at an address (is an alias materialized yet?); tests replace it.</summary>
    public Func<Uri, string, Task<string>> EVMCodeReader { get; set; } = (node, address) => new EVMNode(node).CodeAt(address);
    /// <summary>Builds the WalletConnect engine for a wallet directory (<c>null</c>: in memory).</summary>
    private readonly Func<string?, WalletConnectManager> walletConnectFactory;

    /// <summary>Starts an engine; a failure (no project id, no relay) leaves it stopped, as upstream's <c>try?</c>.</summary>
    private static async Task StartWalletConnect(WalletConnectManager manager)
    {
        try { await manager.Start(); } catch (Exception) { }
    }

    /// <summary>
    /// The Etherlink chains on offer now: every network shown whose Layer 2 is on and whose EVM
    /// chain id is known.
    /// </summary>
    public IReadOnlyList<WalletConnectChain> WalletConnectChains =>
        OfferedNetworks.Select(n => Resolved(n).Layer2).OfType<Network>()
            .Where(n => n.L2EVMChainID is not null)
            .Select(n => new WalletConnectChain(n, n.L2EVMChainID!.Value))
            .ToList();

    public bool CanUseWalletConnect => WalletConnectChains.Count > 0;

    /// <summary>Accounts that can act on Etherlink's EVM side: tz1–tz3 keys Signet signs with.</summary>
    public IReadOnlyList<Wallet> WalletConnectAccounts =>
        Wallets.Where(w => w.KeyKind.CanSign() && w.Address.IsUsableOnEtherlink && !w.Address.IsContract).ToList();

    /// <summary>
    /// Whether <c>wallet</c>'s EVM alias exists on <c>chain</c>'s Etherlink yet. dApps can sign in with
    /// an alias that does not exist (ERC-6492), but tez sent to it before then are stuck, so the
    /// connection sheet warns and offers the link.
    /// </summary>
    public Task<EtherlinkAliasStatus> WalletConnectAliasStatusFor(Wallet wallet, WalletConnectChain chain) =>
        ChainServiceFor(chain.Network).EtherlinkAliasStatusFor(wallet.Address);

    public Task<TransferEstimate> EstimateWalletConnectLinkFor(Wallet wallet, WalletConnectChain chain) =>
        EstimateEtherlinkLinkFor(wallet, ChainServiceFor(chain.Network));

    public async Task LinkForWalletConnect(Wallet wallet, WalletConnectChain chain, TransferEstimate estimate, string? passphrase) =>
        _ = await LinkToEtherlink(wallet, ChainServiceFor(chain.Network), estimate.Limits, passphrase);

    private (Wallet Wallet, WalletConnectChain Chain) ContextFor(WalletConnectRequest request)
    {
        var chain = WalletConnectChains.FirstOrDefault(c => c.ChainID == request.Chain) ?? throw new WalletConnectError.Layer2Off(request.Chain);
        var wallet = Wallets.FirstOrDefault(w => w.Address.Value == request.Account && w.KeyKind.CanSign()) ?? throw new WalletConnectError.NotOurAccount();
        return (wallet, chain);
    }

    /// <summary>
    /// The fee for a dApp's transaction, simulated on the session's Etherlink: a call that would
    /// revert fails here, before anything is signed.
    /// </summary>
    public Task<TransferEstimate> EstimateWalletConnect(WalletConnectRequest request)
    {
        if (request.Call is not { } call) throw new ChainError.NotALayer2Service();
        var (wallet, chain) = ContextFor(request);
        return ChainServiceFor(chain.Network).EstimateEVMCall(wallet, call);
    }

    /// <summary>
    /// Signs and sends the dApp's transaction with exactly the approved limits (S14), answers
    /// the dApp with the EVM transaction hash and watches the operation into a block, which
    /// clears its recovery record (S15). An operation still waiting from this account is waited
    /// for first, as for Octez Connect dApps.
    /// </summary>
    public async Task<string> ApproveWalletConnect(WalletConnectRequest request, TransferEstimate estimate, string? passphrase)
    {
        if (request.Call is not { } call) throw new ChainError.NotALayer2Service();
        var (wallet, chain) = ContextFor(request);
        if (estimate.Limits is not { } limits) throw new SendViewModel.SendError.NotEstimated();
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var service = ChainServiceFor(chain.Network);
        if (await service.PendingOperationFor(wallet.Address) is { } previous)
            await service.WaitForConfirmation(previous.Hash);
        var sent = await service.SendEVMCall(wallet, signer, call, limits);
        if (!sent.Injected)
        {
            // The reply was lost: the operation may or may not be in. Only a block can tell.
            try { await service.WaitForConfirmation(sent.Hash); }
            catch (Exception) { throw new WalletConnectError.UnknownOutcome(sent.Hash); }
        }
        else
        {
            _ = Watch();
        }
        return await WalletConnect.RespondTransaction(request, sent.Hash);

        async Task Watch()
        {
            try { await service.WaitForConfirmation(sent.Hash); }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// The 32-byte digest a signing request covers, once checked: the library has already refused
    /// other chains and other addresses; this checks the digest it worked out is there.
    /// </summary>
    public byte[] WalletConnectDigest(WalletConnectRequest request)
    {
        if (request.Kind == Models.WalletConnect.RequestKind.SendTransaction || request.Digest is not { } hex
            || Models.WalletConnect.BytesFromHex(hex) is not { Length: 32 } digest)
            throw new ChainError.NotALayer2Service();
        if (request.Kind == Models.WalletConnect.RequestKind.SignTypedData && request.DomainChainId is { } chainID && chainID != request.Chain)
            throw new WalletConnectError.WrongChain(chainID, request.Chain);
        return digest;
    }

    /// <summary>
    /// Signs a <c>personal_sign</c> or <c>eth_signTypedData_v4</c> request as the alias's ERC-1271
    /// verifier expects: the key signs the 32-byte digest with no watermark (the
    /// AliasForwarder checks it over <c>blake2b(digest)</c>, which is what a Tezos signer does), and
    /// the library answers with the raw signature, ERC-6492-wrapped while the alias has no code.
    /// </summary>
    public async Task<string> SignWalletConnect(WalletConnectRequest request, string? passphrase)
    {
        var (wallet, chain) = ContextFor(request);
        if (!wallet.KeyKind.SignsMessages()) throw new WalletConnectError.CannotSignMessages(wallet.Alias);
        var digest = WalletConnectDigest(request);
        var signer = SigningKeyFor(wallet, passphrase) ?? throw new SendViewModel.SendError.NoSecretKey();
        var signed = await ChainServiceFor(chain.Network).SignPayload(signer, Convert.ToHexStringLower(digest));
        var hasCode = true;
        if (chain.Network.L2EVMRPCURL is { } node) hasCode = await EVMCodeReader(node, request.Alias) != "0x";
        return await WalletConnect.RespondSignature(request, signed.Signature, wallet.PublicKey ?? signed.PublicKey, hasCode);
    }

    public Task RejectWalletConnect(WalletConnectRequest request) => WalletConnect.RespondError(request);

    /// <summary>The chain service for <c>network</c>: the one in use when it is the current network.</summary>
    public IChainService ChainServiceFor(Network network) => network == Network ? chain : chainFactory(network);

    /// <summary>
    /// WalletConnect sessions belong to a wallet directory too: the old engine is stopped and a
    /// new one reads the new directory's <c>walletconnect.json</c>.
    /// </summary>
    private void ReplaceWalletConnect(string directory)
    {
        var old = WalletConnect;
        var fresh = walletConnectFactory(directory);
        WalletConnect = fresh;
        var start = startsDApps;
        _ = Swap();

        async Task Swap()
        {
            await old.Stop();
            if (start && ReferenceEquals(WalletConnect, fresh))
            {
                try { await fresh.Start(); } catch (Exception) { }
            }
        }
    }
}
