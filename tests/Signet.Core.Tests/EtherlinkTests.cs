using System.Text;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

// Etherlink (0.9): per-network Etherlink settings and the dashboard's Etherlink balance row.
// Upstream's ShieldedSwitchTests and ShieldedRowTests, and the shielded lines of the AppState
// tests, are left out with TzEL.

internal static class EtherlinkTestSupport
{
    /// <summary>The network with Layer 2 switched on at its shipped node, as a user would in Settings.</summary>
    public static Network L2On(this Network network) => network.UsingL2(true, network.L2RPCURL);

    /// <summary>Upstream compares the saved maps with dictionary literals; <c>null</c> expects an absent map.</summary>
    public static void AssertMap<T>(IReadOnlyDictionary<string, T>? actual, params (string Key, T Value)[] expected)
    {
        if (expected.Length == 0)
        {
            Assert.Null(actual);
            return;
        }
        Assert.NotNull(actual);
        Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => KeyValuePair.Create(e.Key, e.Value)),
                     actual.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    /// <summary>A fresh tz1 on Shadownet funded with 10 tez from the faucet (proof of work), or a failed assertion.</summary>
    public static async Task<(Wallet Wallet, KeyMaterial Material)> FundedShadownetTz1(string alias, TaquitoChainService layer1)
    {
        var material = await new KeyGenerator().Generate(AddressScheme.Tz1);
        var wallet = new Wallet(alias, new Address(material.Address), AddressScheme.Tz1, material.PublicKey, KeyKind.Unencrypted);
        await FaucetService.For(Network.Shadownet)!.RequestTez(wallet.Address, 10);
        var funded = false;
        for (var i = 0; i < 40 && !funded; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
            try { funded = (await layer1.TezBalanceFor(wallet.Address)).Spendable >= 10; }
            catch (Exception) { }   // not on chain yet
        }
        Assert.True(funded, "the faucet transfer never showed up");
        return (wallet, material);
    }

    /// <summary>Waits for the rollup to credit a deposit; true once the Etherlink balance reaches <c>amount</c>.</summary>
    public static async Task<bool> WaitForEtherlinkBalance(TaquitoChainService layer1, Address address, decimal amount)
    {
        for (var i = 0; i < 45; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
            try { if (await layer1.EtherlinkBalanceFor(address) >= amount) return true; }
            catch (Exception) { }
        }
        return false;
    }
}

public class EtherlinkNetworkTests
{
    [Fact]
    public void LayerTwoIsOnByDefaultAndShippedForMainnetAndShadownet()
    {
        Assert.True(Network.Mainnet.HasL2 && Network.Mainnet.L2RPCURL?.Host == "michelson.etherlink.mainnet.octez.io");
        Assert.True(Network.Shadownet.HasL2 && Network.Shadownet.L2RPCURL?.Host == "michelson.etherlink.shadownet.octez.io");
        Assert.True(Network.Mainnet.L2On().HasL2 && Network.Mainnet.L2On().IsUsingDefaultL2Node && Network.Mainnet.L2On() == Network.Mainnet);
        Assert.True(Network.Mainnet.ExpectedL2ChainID == "NetXohUVN5QWR4f" && Network.Shadownet.ExpectedL2ChainID == "NetXtLrzvQDobza");
        foreach (var network in new[] { Network.Bakingnet, Network.Ushuaianet, Network.Viennanet, Network.Quantumnet, Network.Custom })
            Assert.True(!network.L2Enabled && network.L2RPCURL is null && !network.HasL2, network.Name);
        // Switched on without a node is not usable yet; off with a node keeps the node for later.
        var on = Network.Bakingnet.UsingL2(true, null);
        Assert.True(on.L2Enabled && !on.HasL2);
        var off = Network.Mainnet.UsingL2(false, Network.Mainnet.L2RPCURL);
        Assert.True(!off.HasL2 && off.IsUsingDefaultL2Node && off != Network.Mainnet);
    }

    [Fact]
    public void TheLayer2NetworkIsTheMichelsonInterfaceWithItsOwnIndexer()
    {
        Assert.Null(Network.Shadownet.UsingL2(false, Network.Shadownet.L2RPCURL).Layer2);
        var l2 = Network.Shadownet.Layer2;   // on by default
        Assert.NotNull(l2);
        Assert.True(l2.RpcURL == Network.Shadownet.L2RPCURL && l2.ExpectedChainID == "NetXtLrzvQDobza" && l2.LayerNumber == 2);
        Assert.Equal("api.shadownet.etherlink.tzkt.io", l2.TzktURL?.Host);
        Assert.Equal("https://shadownet.etherlink.tzkt.io/ooX", l2.ExplorerURLForOperation("ooX")?.AbsoluteString());
        Assert.True(l2.Layer2 is null && !l2.HasL2 && !l2.IsMainnet);
        Assert.Equal("api.etherlink.tzkt.io", Network.Mainnet.L2On().Layer2?.TzktURL?.Host);
        Assert.Null(Network.Bakingnet.L2On().Layer2);
    }

    [Fact]
    public void OnlyTz1ToTz3KeysAreUsableOnTheRollup()
    {
        Assert.True(new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb").IsUsableOnEtherlink);
        Assert.True(new Address("tz2BFTyPeYRzxd5aiBchbXN3WCZhx7BqbMBq").IsUsableOnEtherlink);
        Assert.True(new Address("tz3WXYtyDUNL91qfiCJtVUX746QpNv5i5ve5").IsUsableOnEtherlink);
        Assert.False(new Address("tz4HVR6aty9KwsQFHh81C1G7gBdhxT8kuytm").IsUsableOnEtherlink);
        Assert.False(new Address("KT1Mkqf6TnMVmhAAuBJCizkzAu4Nhg6DTPmM").IsUsableOnEtherlink);
        // A scheme check only: a malformed tz1 passes it and is caught by validity elsewhere.
        Assert.True(new Address("tz1nonsense").IsUsableOnEtherlink && !new Address("tz1nonsense").IsValidAccount && !new Address("").IsUsableOnEtherlink);
    }
}

public class EtherlinkLinkErrorTests
{
    /// <summary>
    /// The node's refusal to simulate for an account with nothing to pay (a fresh account on
    /// Etherlink, or one with too little) is a typed error, so Receive can say "bridge some tez
    /// first" instead of showing the node's text.
    /// </summary>
    [Fact]
    public void AnEmptyOrPoorSourceIsCannotPayFee()
    {
        Assert.Equal(new ChainError.CannotPayFee(), ChainError.FromBridgeMessage("(permanent) proto.023-PtSeouLo.implicit.empty_implicit_contract: Empty implicit contract (tz1abc)"));
        Assert.Equal(new ChainError.CannotPayFee(), ChainError.FromBridgeMessage("proto.023-PtSeouLo.contract.balance_too_low"));
        Assert.Equal(new ChainError.CannotPayFee(), ChainError.FromBridgeMessage("tez.subtraction_underflow"));
        Assert.Null(ChainError.FromBridgeMessage("Http error (502)"));
        Assert.Contains("no tez", new ChainError.CannotPayFee().Message);
    }
}

public class EtherlinkSettingsTests
{
    [Fact]
    public void EtherlinkChoicesAreKeptPerNetworkAndSurviveNodeChanges()
    {
        var state = new InMemoryAppStateStore();
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), stateStore: state);
        Assert.True(model.Network.Name == "Mainnet" && model.IsL2Enabled(Network.Mainnet) && model.Network.HasL2);

        // Off, on the network in use: applied at once and saved because it differs from the default.
        model.SetL2Enabled(false, Network.Mainnet);
        Assert.True(!model.Network.HasL2 && !model.IsL2Enabled(Network.Mainnet));
        EtherlinkTestSupport.AssertMap(state.Load().L2Enabled, ("Mainnet", false));
        EtherlinkTestSupport.AssertMap<string>(state.Load().L2NodeURLs);
        model.SetL2Enabled(true, Network.Mainnet);
        Assert.True(model.Network.HasL2 && model.Network.IsUsingDefaultL2Node);
        EtherlinkTestSupport.AssertMap<bool>(state.Load().L2Enabled);
        // Changing the layer 1 node keeps the Etherlink choice.
        Assert.True(model.SetNode("rpc.example.org"));
        Assert.True(model.Network.HasL2 && model.Network.RpcURL.Host == "rpc.example.org");
        model.UseDefaultNode();
        Assert.True(model.Network.HasL2);

        // Another network, without switching: on needs a node before it counts.
        model.SetL2Enabled(true, Network.Bakingnet);
        Assert.True(model.IsL2Enabled(Network.Bakingnet) && model.L2NodeURL(Network.Bakingnet) is null);
        Assert.False(model.SetL2Node("not a url", Network.Bakingnet));
        Assert.True(model.SetL2Node("l2.example.org", Network.Bakingnet));
        EtherlinkTestSupport.AssertMap(state.Load().L2NodeURLs, ("Bakingnet", "https://l2.example.org"));
        EtherlinkTestSupport.AssertMap(state.Load().L2Enabled, ("Bakingnet", true));
        model.SwitchNetwork(Network.Bakingnet);
        Assert.True(model.Network.HasL2 && model.Network.L2RPCURL?.Host == "l2.example.org");
        model.UseDefaultL2Node(Network.Bakingnet);
        Assert.True(model.Network.L2Enabled && !model.Network.HasL2);
        EtherlinkTestSupport.AssertMap<string>(state.Load().L2NodeURLs);

        // A fresh model over the same state resolves the same choices; Mainnet turned off stays off.
        model.SetL2Enabled(false, Network.Mainnet);
        var again = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), stateStore: state);
        Assert.True(again.Network.Name == "Bakingnet" && again.IsL2Enabled(Network.Bakingnet) && !again.IsL2Enabled(Network.Mainnet));
        Assert.True(again.L2NodeURL(Network.Mainnet) == Network.Mainnet.L2DefaultRPCURL && again.IsL2Enabled(Network.Shadownet));
    }

    [Fact]
    public void Layer2IsTurnedOnOnceForMainnetAndShadownet()
    {
        // A user who turned Layer 2 off under 0.9 or 0.9.1 has "off" saved for it.
        var old = new AppState { L2Enabled = new Dictionary<string, bool> { ["Mainnet"] = false, ["Shadownet"] = false, ["Bakingnet"] = true, ["Shadownet (Previewnet)"] = false } };
        var state = new InMemoryAppStateStore(old);
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), stateStore: state);
        Assert.True(model.IsL2Enabled(Network.Mainnet) && model.IsL2Enabled(Network.Shadownet) && model.Network.HasL2);
        Assert.True(model.IsL2Enabled(Network.Bakingnet) && !model.IsL2Enabled(Network.ShadownetPreviewnet), "other networks keep their choice");
        EtherlinkTestSupport.AssertMap(state.Load().L2Enabled, ("Bakingnet", true), ("Shadownet (Previewnet)", false));
        Assert.True(state.Load().Layer2TurnedOnByDefault);

        // Once only: turned off again, it stays off on the next launch.
        model.SetL2Enabled(false, Network.Mainnet);
        var again = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), stateStore: state);
        Assert.True(!again.IsL2Enabled(Network.Mainnet) && again.IsL2Enabled(Network.Shadownet));
        var marked = new AppState { Layer2TurnedOnByDefault = true, L2Enabled = new Dictionary<string, bool> { ["Shadownet"] = false } };
        Assert.Null(marked.TurnLayer2OnOnce());
        EtherlinkTestSupport.AssertMap(marked.L2Enabled, ("Shadownet", false));
    }
}

public class EtherlinkRowTests
{
    internal static readonly Wallet Tz4 = new("bls", new Address("tz4HVR6aty9KwsQFHh81C1G7gBdhxT8kuytm"), keyKind: KeyKind.Unencrypted);

    private static AssetBalance? EtherlinkRow(WalletViewModel model) => model.Assets.FirstOrDefault(a => a.Kind is AssetBalance.AssetKind.Etherlink);

    [Fact]
    public async Task RowFollowsTheNetworkSettingAndTheKeyKind()
    {
        var model = new WalletViewModel([.. WalletViewModel.SampleWallets, Tz4], new MockChainService()).Layer2Off();
        await model.Refresh();
        Assert.Equal(["tez"], model.Assets.Select(a => a.Id));   // Layer 2 off
        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.Equal(["tez", "etherlink"], model.Assets.Select(a => a.Id));
        Assert.True(EtherlinkRow(model)?.Amount == 5432.1m && EtherlinkRow(model)?.Unavailable is null);

        model.SetL2Enabled(false, Network.Mainnet);
        await model.Refresh();
        Assert.Equal(["tez"], model.Assets.Select(a => a.Id));

        model.SetL2Enabled(true, Network.Mainnet);
        model.Select(Tz4);
        await model.Refresh();
        Assert.Equal(["tez"], model.Assets.Select(a => a.Id));

        model.Select(WalletViewModel.SampleWallets[0]);
        model.SwitchNetwork(Network.Bakingnet);
        await model.Refresh();
        Assert.Equal(["tez"], model.Assets.Select(a => a.Id));
    }

    internal sealed class FailingEtherlink(bool notOnChain) : TestChainService
    {
        public override Task<TezBalance> TezBalanceFor(Address address) =>
            notOnChain ? throw new ChainError.AccountNotOnChain(address) : Task.FromResult(new TezBalance(Spendable: 12));
        public override Task<decimal> EtherlinkBalanceFor(Address address) => throw new HttpRequestException("Could not connect to the server.");
    }

    [Fact]
    public async Task AnUnreachableEtherlinkNodeBlanksOnlyThatRow()
    {
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new FailingEtherlink(notOnChain: false));
        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.True(model.ErrorMessage is null);
        Assert.Equal(["tez", "etherlink"], model.Assets.Select(a => a.Id));
        Assert.Contains("Etherlink balance unavailable", EtherlinkRow(model)?.Unavailable);
    }

    [Fact]
    public async Task AnAccountNotOnLayer1ShowsNoEtherlinkRow()
    {
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new FailingEtherlink(notOnChain: true));
        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.True(model.AccountNotOnChain && model.Assets.Count == 0);
    }
}

/// <summary>Live: the Shadownet Etherlink endpoint answers as a Tezos node and refuses a wrong chain id.</summary>
public class EtherlinkLiveTests
{
    /// <summary>
    /// A transfer between two tz accounts on the Michelson interface, through the ordinary
    /// Taquito path against the Layer 2 node: fund on layer 1, deposit through the bridge, then
    /// send on Etherlink and watch both balances move.
    /// </summary>
    [Fact, Trait(Category.Name, Category.Network)]
    public async Task SendsTezBetweenAccountsOnEtherlink()
    {
        var layer1 = new TaquitoChainService(Network.Shadownet.L2On());
        var layer2 = new TaquitoChainService(Network.Shadownet.L2On().Layer2!);
        var (wallet, payer) = await EtherlinkTestSupport.FundedShadownetTz1("l2-payer", layer1);
        var payee = await new KeyGenerator().Generate(AddressScheme.Tz2);
        var signer = new SigningKey.Secret(payer.SecretKey, null, wallet.Address);

        var deposit = await layer1.EstimateEtherlinkDeposit(wallet, 3);
        var sent = await layer1.SendEtherlinkDeposit(wallet, signer, 3, deposit.Limits!);
        await layer1.WaitForConfirmation(sent.Hash);
        Assert.True(await EtherlinkTestSupport.WaitForEtherlinkBalance(layer1, wallet.Address, 3));

        // Now the account is on Etherlink: an ordinary transfer there, fee and all.
        var before = await layer2.TezBalanceFor(wallet.Address);
        Assert.Equal(3, before.Spendable);
        var estimate = await layer2.EstimateTransfer(wallet, new Address(payee.Address), 1);
        Assert.NotNull(estimate.Limits);
        var transfer = await layer2.SendTransfer(wallet, signer, new Address(payee.Address), 1, estimate.Limits!);
        TestContext.Current.SendDiagnosticMessage($"etherlink transfer {transfer.Hash}");
        Assert.True(await layer2.WaitForConfirmation(transfer.Hash) > 0);
        Assert.Equal(1, (await layer2.TezBalanceFor(new Address(payee.Address))).Spendable);
        Assert.True((await layer2.TezBalanceFor(wallet.Address)).Spendable < 2);
    }

    [Fact, Trait(Category.Name, Category.Network)]
    public async Task ReadsABalanceFromShadownetEtherlink()
    {
        var someone = new Address("tz1KqTpEZ7Yob7QbPE4Hy4Wo8fHG8LhKxZSx");
        var balance = await new TaquitoChainService(Network.Shadownet.L2On()).EtherlinkBalanceFor(someone);
        Assert.True(balance >= 0);
        // Shadownet has Layer 2 on by default since 0.9.23, so turn it off to see the refusal.
        var l2Off = Network.Shadownet.UsingL2(false, Network.Shadownet.L2RPCURL);
        await Assert.ThrowsAsync<ChainError.NoEtherlinkNode>(() => new TaquitoChainService(l2Off).EtherlinkBalanceFor(someone));
        var wrongChain = Network.Shadownet.L2On() with { ExpectedL2ChainID = Network.Mainnet.ExpectedL2ChainID };
        var error = await Assert.ThrowsAsync<ChainError.WrongChain>(() => new TaquitoChainService(wrongChain).EtherlinkBalanceFor(someone));
        Assert.Equal(new ChainError.WrongChain(Network.Mainnet.ExpectedL2ChainID!, Network.Shadownet.ExpectedL2ChainID!), error);
    }

    /// <summary>
    /// A fresh account deposits from Shadownet to Previewnet (Etherlink 8.0), then withdraws
    /// back through the gateway; the Etherlink balance drops by the amount and the fee. The
    /// tez reach layer 1 only after the challenge window (about 14 days), so that is not waited
    /// for. Shadownet's own Etherlink (a 7.x kernel) behaved the same on 26 November 2026.
    /// </summary>
    [Fact, Trait(Category.Name, Category.Network)]
    public async Task WithdrawsFromPreviewnetToTezos()
    {
        var layer1 = new TaquitoChainService(Network.ShadownetPreviewnet);
        var layer2 = new TaquitoChainService(Network.ShadownetPreviewnet.Layer2!);
        var (wallet, material) = await EtherlinkTestSupport.FundedShadownetTz1("withdraw-test", layer1);
        var signer = new SigningKey.Secret(material.SecretKey, null, wallet.Address);
        var deposit = await layer1.EstimateEtherlinkDeposit(wallet, 3);
        var sent = await layer1.SendEtherlinkDeposit(wallet, signer, 3, deposit.Limits!);
        await layer1.WaitForConfirmation(sent.Hash);
        Assert.True(await EtherlinkTestSupport.WaitForEtherlinkBalance(layer1, wallet.Address, 3));

        var before = await layer1.EtherlinkBalanceFor(wallet.Address);
        var estimate = await layer2.EstimateEtherlinkWithdrawal(wallet, 1);
        var withdrawal = await layer2.SendEtherlinkWithdrawal(wallet, signer, 1, estimate.Limits!);
        TestContext.Current.SendDiagnosticMessage($"etherlink withdrawal {withdrawal.Hash}");
        Assert.True(await layer2.WaitForConfirmation(withdrawal.Hash) > 0);
        var after = await layer1.EtherlinkBalanceFor(wallet.Address);
        // The amount and at most the approved fee: Etherlink 8.0 refunds unused gas.
        Assert.True(before - after > 1 && before - after <= 1 + estimate.Fee);
    }

    /// <summary>Previewnet runs Etherlink 8.0: its gateway answers the new derivation for every scheme.</summary>
    [Fact, Trait(Category.Name, Category.Network)]
    public async Task PreviewnetAnswersTheEtherlink8Alias()
    {
        var layer2 = new TaquitoChainService(Network.ShadownetPreviewnet.Layer2!);
        foreach (var tz in new[] { "tz1aAdmy1MiGhnRkw8RWS6xbUpTuSRh3ZB4y", "tz2BFTyPeYRzxd5aiBchbXN3WCZhx7BqbMBq", "tz3WXYtyDUNL91qfiCJtVUX746QpNv5i5ve5" })
        {
            var status = await layer2.EtherlinkAliasStatusFor(new Address(tz));
            Assert.Equal(EtherlinkAlias.AddressFor(new Address(tz)), status.EvmAddress);
        }
    }

    /// <summary>
    /// A fresh account is only derived on Etherlink until it links itself; after the gateway
    /// no-op the view records it. The account needs tez on Etherlink first (bridge deposit).
    /// Run on Previewnet, which has Etherlink 8.0 (layer 1 is Shadownet's).
    /// </summary>
    [Fact, Trait(Category.Name, Category.Network)]
    public async Task LinksAFreshAccountToItsEtherlinkAlias()
    {
        var layer1 = new TaquitoChainService(Network.ShadownetPreviewnet);
        var layer2 = new TaquitoChainService(Network.ShadownetPreviewnet.Layer2!);
        var (wallet, material) = await EtherlinkTestSupport.FundedShadownetTz1("link-test", layer1);
        var signer = new SigningKey.Secret(material.SecretKey, null, wallet.Address);
        var alias = EtherlinkAlias.AddressFor(wallet.Address);
        Assert.Equal(new EtherlinkAliasStatus.Unlinked(alias), await layer2.EtherlinkAliasStatusFor(wallet.Address));

        var deposit = await layer1.EstimateEtherlinkDeposit(wallet, 2);
        var sent = await layer1.SendEtherlinkDeposit(wallet, signer, 2, deposit.Limits!);
        await layer1.WaitForConfirmation(sent.Hash);
        Assert.True(await EtherlinkTestSupport.WaitForEtherlinkBalance(layer1, wallet.Address, 2));
        // Money on the Michelson side does not link the EVM side.
        Assert.Equal(new EtherlinkAliasStatus.Unlinked(alias), await layer2.EtherlinkAliasStatusFor(wallet.Address));

        var estimate = await layer2.EstimateEtherlinkLink(wallet);
        Assert.True(estimate.Fee > 0 && estimate.Limits is not null);
        var link = await layer2.SendEtherlinkLink(wallet, signer, estimate.Limits!);
        TestContext.Current.SendDiagnosticMessage($"etherlink link {link.Hash}");
        Assert.True(await layer2.WaitForConfirmation(link.Hash) > 0);
        Assert.Equal(new EtherlinkAliasStatus.Linked(alias), await layer2.EtherlinkAliasStatusFor(wallet.Address));
    }

    private static string FreshEVMAddress() => "0x" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));

    /// <summary>Polls the EVM node for the receipt under the EVM-side <c>hash</c> (about 30 s).</summary>
    private static async Task<EVMNode.Receipt?> EVMReceipt(EVMNode node, string hash)
    {
        for (var attempt = 0; attempt < 15; attempt++)
        {
            if (await node.ReceiptFor(hash) is { } receipt) return receipt;
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        return null;
    }

    /// <summary>
    /// EVM dApps: calls from a fresh tz1 through the gateway's <c>%call</c>, read back on the EVM
    /// side. A plain transfer to a fresh EVM address arrives; raw calldata reaches a logging
    /// contract with the alias as <c>msg.sender</c> and <c>tx.origin</c>; a call that reverts is refused
    /// at the estimate. The two contracts were deployed on Previewnet for the spike of 28
    /// November 2026 (upstream's <c>docs/spec/EVMdapps.md</c>); after a Previewnet reset those parts are
    /// skipped with a note until they are deployed again.
    /// </summary>
    [Fact, Trait(Category.Name, Category.Network)]
    public async Task CallsTheEVMSideOfPreviewnetFromATezosAccount()
    {
        var layer1 = new TaquitoChainService(Network.ShadownetPreviewnet);
        var layer2Network = Network.ShadownetPreviewnet.Layer2!;
        var layer2 = new TaquitoChainService(layer2Network);
        var node = new EVMNode(layer2Network.L2EVMRPCURL!);
        Assert.Equal(128064, await node.ChainID());
        var (wallet, material) = await EtherlinkTestSupport.FundedShadownetTz1("evm-test", layer1);
        var signer = new SigningKey.Secret(material.SecretKey, null, wallet.Address);
        var alias = EtherlinkAlias.AddressFor(wallet.Address);
        var deposit = await layer1.EstimateEtherlinkDeposit(wallet, 5);
        await layer1.WaitForConfirmation((await layer1.SendEtherlinkDeposit(wallet, signer, 5, deposit.Limits!)).Hash);
        Assert.True(await EtherlinkTestSupport.WaitForEtherlinkBalance(layer1, wallet.Address, 5));

        async Task<EVMNode.Receipt> Run(EVMCall call)
        {
            var estimate = await layer2.EstimateEVMCall(wallet, call);
            Assert.True(estimate.Burn == 0 && estimate.Fee < 0.01m);
            var sent = await layer2.SendEVMCall(wallet, signer, call, estimate.Limits!);
            TestContext.Current.SendDiagnosticMessage($"evm call {sent.Hash}");
            Assert.True(await layer2.WaitForConfirmation(sent.Hash) > 0);
            var hash = EVMCall.TransactionHashForOperation(sent.Hash)!;
            return await EVMReceipt(node, hash) ?? throw new EVMNode.Failure.BadReply();
        }

        // A plain transfer of 1 tez to an address nobody has used.
        var fresh = FreshEVMAddress();
        var transfer = await Run(new EVMCall(fresh, null, "1000000000000000000"));
        Assert.True(transfer.Succeeded && transfer.From == alias);
        Assert.Equal("1000000000000000000", await node.BalanceOf(fresh));

        const string logger = "0xa52e14cfd6b809da2ac1f0d4243fa590618d081a", reverter = "0xba717ce7c6e16b3bb9069c0fb77ae32afd1d0ac8";
        if ((await node.CodeAt(logger)).Length <= 2 || (await node.CodeAt(reverter)).Length <= 2)
        {
            TestContext.Current.SendDiagnosticMessage("Previewnet has been reset: deploy the logger and reverter again (upstream docs/spec/EVMdapps.md) to run the rest");
            return;
        }
        // Raw calldata with an unknown selector and 0.5 tez reaches the logger as it is.
        var calldata = "c0ffee00" + string.Concat(Enumerable.Repeat("42", 40));
        var logged = await Run(new EVMCall(logger, "0x" + calldata, "500000000000000000"));
        var entry = logged.Logs.First(l => l.Address == logger);
        string Word(int index) => entry.Data.Substring(2 + 64 * index, 64);
        Assert.True(logged.Succeeded && logged.From == alias);
        Assert.True(Word(0).EndsWith(alias[2..], StringComparison.Ordinal) && Word(1).EndsWith(alias[2..], StringComparison.Ordinal), "msg.sender and tx.origin are the alias");
        Assert.Equal(500_000_000_000_000_000UL.ToString("x64", System.Globalization.CultureInfo.InvariantCulture), Word(2));
        Assert.Equal(calldata, entry.Data[(2 + 64 * 3)..]);
        // A reverting call is refused before anything is signed.
        await Assert.ThrowsAnyAsync<Exception>(() => layer2.EstimateEVMCall(wallet, new EVMCall(reverter, "0xdeadbeef", null)));
    }

    /// <summary>
    /// Send to a 0x address on Shadownet's Etherlink, the testnet people use: a fresh tz1 is
    /// funded, deposits to Etherlink, and the Send sheet's model pays a fresh EVM address
    /// through the gateway; the EVM node then shows the tez there, sent from the alias.
    /// </summary>
    [Fact, Trait(Category.Name, Category.Network)]
    public async Task SendsTezToAnEVMAddressOnShadownetEtherlink()
    {
        var layer1 = new TaquitoChainService(Network.Shadownet);
        var layer2Network = Network.Shadownet.Layer2!;
        var layer2 = new TaquitoChainService(layer2Network);
        var node = new EVMNode(layer2Network.L2EVMRPCURL!);
        Assert.Equal(127823, await node.ChainID());
        var (wallet, material) = await EtherlinkTestSupport.FundedShadownetTz1("evm-send-test", layer1);
        var signer = new SigningKey.Secret(material.SecretKey, null, wallet.Address);
        var deposit = await layer1.EstimateEtherlinkDeposit(wallet, 3);
        await layer1.WaitForConfirmation((await layer1.SendEtherlinkDeposit(wallet, signer, 3, deposit.Limits!)).Hash);
        Assert.True(await EtherlinkTestSupport.WaitForEtherlinkBalance(layer1, wallet.Address, 3));
        var credited = await layer1.EtherlinkBalanceFor(wallet.Address);

        var fresh = FreshEVMAddress();
        var send = new SendViewModel(wallet, [wallet], layer2, credited, (_, _) => signer, implicitAccountsOnly: true, acceptsEVMAddresses: true)
        {
            RecipientText = fresh,
            AmountText = "1.25",
        };
        Assert.NotNull(send.EVMRecipient);
        await send.ProceedToConfirm();
        Assert.True(send.CurrentStep is SendViewModel.Step.Confirm, send.ErrorMessage);
        await send.Send();
        Assert.True(send.CurrentStep is SendViewModel.Step.Confirmed, $"not confirmed: {send.ErrorMessage}");
        var receipt = await EVMReceipt(node, send.EVMTransactionHash!);
        Assert.True(receipt?.Succeeded == true && receipt.From == EtherlinkAlias.AddressFor(wallet.Address));
        Assert.Equal("1250000000000000000", await node.BalanceOf(fresh));
    }
}

/// <summary>
/// The EVM-side address is shown only once it exists on chain; before that the account links
/// itself with a gateway no-op on the Layer 2 node.
/// </summary>
public class EtherlinkAliasTests
{
    [Fact]
    public async Task StatusAndLinkGoThroughTheLayer2Service()
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(WalletViewModel.SampleWallets[0], "edskSAMPLE");
        store.AddWithSecretKey(WalletViewModel.SampleWallets[1], "edeskSAMPLE");
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), walletStore: store).Layer2Off();
        var me = WalletViewModel.SampleWallets[0];
        lock (MockChainService.LinkedAliases) MockChainService.LinkedAliases.Remove(me.Address);
        var alias = EtherlinkAlias.AddressFor(me.Address);

        Assert.Null(await model.EtherlinkAliasStatusForSelected());   // Layer 2 off
        model.SetL2Enabled(true, Network.Mainnet);
        Assert.Equal(new EtherlinkAliasStatus.Unlinked(alias), await model.EtherlinkAliasStatusForSelected());
        await Assert.ThrowsAsync<WalletViewModel.WalletError.NotEstimated>(() => model.LinkToEtherlink(null, null));
        var estimate = await model.EstimateEtherlinkLink();
        Assert.True(estimate.Fee > 0 && estimate.Limits is not null);
        var (hash, level) = await model.LinkToEtherlink(estimate.Limits, null);
        Assert.True(hash == "ooMockLink" && level > 0);
        Assert.Equal(new EtherlinkAliasStatus.Linked(alias), await model.EtherlinkAliasStatusForSelected());

        // An encrypted key needs its password; a watch-only or tz4 account cannot link at all.
        model.Select(WalletViewModel.SampleWallets[1]);
        var again = await model.EstimateEtherlinkLink();
        await Assert.ThrowsAsync<ChainError.WrongPassphrase>(() => model.LinkToEtherlink(again.Limits, "wrong"));
        var watch = new Wallet("watch", new Address("tz3WXYtyDUNL91qfiCJtVUX746QpNv5i5ve5"));
        var tz4 = new Wallet("bls", new Address("tz4HVR6aty9KwsQFHh81C1G7gBdhxT8kuytm"), publicKey: "BLpk", keyKind: KeyKind.Unencrypted);
        var others = new WalletViewModel([watch, tz4], new MockChainService());
        others.SetL2Enabled(true, Network.Mainnet);
        await Assert.ThrowsAnyAsync<SendViewModel.SendError>(() => others.EstimateEtherlinkLink());
        others.Select(tz4);
        Assert.Null(await others.EtherlinkAliasStatusForSelected());
    }

    [Fact]
    public void ViewRepliesAreParsedAndCheckedAgainstTheDerivedAddress()
    {
        var me = new Address("tz1VSVEv2mCtMYczcTDyeVg4DRUvy57ENN8E");
        const string alias = "0xfc6caaaee1482a2243dcbebfeccaa10e495d985a";     // Etherlink 8.0
        const string legacy = "0x68767b38768e554a31735268b2d356d5cc75d96c";    // before 8.0
        static byte[] Reply(string kind, string named) =>
            Encoding.UTF8.GetBytes($$$"""{"data":{"prim":"Some","args":[{"prim":"Pair","args":[{"int":"{{{kind}}}"},{"string":"{{{named}}}"}]}]}}""");
        Assert.Equal(new EtherlinkAliasStatus.Linked(alias), TaquitoChainService.AliasStatus(Reply("0", "0xFC6caaAEe1482a2243DCbebfECCaa10E495D985a"), me));
        Assert.Equal(new EtherlinkAliasStatus.Unlinked(alias), TaquitoChainService.AliasStatus(Reply("1", alias), me));
        // A node before Etherlink 8.0, as the Shadownet gateway answered (checksum-cased): no alias yet.
        Assert.Equal(new EtherlinkAliasStatus.AwaitingUpgrade(), TaquitoChainService.AliasStatus(Reply("0", "0x68767b38768E554A31735268b2d356d5Cc75D96c"), me));
        Assert.Equal(new EtherlinkAliasStatus.AwaitingUpgrade(), TaquitoChainService.AliasStatus(Reply("1", legacy), me));
        Assert.ThrowsAny<Exception>(() => TaquitoChainService.AliasStatus(Reply("2", legacy), me));
        Assert.ThrowsAny<Exception>(() => TaquitoChainService.AliasStatus(Reply("0", "0x16142132dd616dd8f61b8972ae4b9fcf8a22a450"), me));
        Assert.ThrowsAny<Exception>(() => TaquitoChainService.AliasStatus(Reply("2", alias), me));
        Assert.ThrowsAny<Exception>(() => TaquitoChainService.AliasStatus(Encoding.UTF8.GetBytes("""{"data":{"prim":"None"}}"""), me));
    }

    /// <summary>
    /// A Layer 2 node still on the old kernel: linking would make the alias that stops being the
    /// account's at the upgrade, so it is refused before anything is signed.
    /// </summary>
    [Fact]
    public async Task LinkingWaitsForEtherlink8()
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(WalletViewModel.SampleWallets[0], "edskSAMPLE");
        var model = new WalletViewModel([WalletViewModel.SampleWallets[0]], new OldKernel(), walletStore: store);
        model.SetL2Enabled(true, Network.Mainnet);
        Assert.Equal(new EtherlinkAliasStatus.AwaitingUpgrade(), await model.EtherlinkAliasStatusForSelected());
        await Assert.ThrowsAsync<ChainError.EtherlinkAliasNotUpgraded>(() => model.LinkToEtherlink(new OperationLimits("1", 1, 0), null));
    }

    private sealed class OldKernel : TestChainService
    {
        public override Task<TezBalance> TezBalanceFor(Address address) => Task.FromResult(new TezBalance(1));
        public override Task<EtherlinkAliasStatus> EtherlinkAliasStatusFor(Address address) => Task.FromResult<EtherlinkAliasStatus>(new EtherlinkAliasStatus.AwaitingUpgrade());
        public override Task<SentOperation> SendEtherlinkLink(Wallet wallet, SigningKey signer, OperationLimits limits) =>
            throw new InvalidOperationException("signed on an old kernel");
    }

    [Fact]
    public async Task Layer1ServicesRefuseAliasCalls()
    {
        var layer1 = new TaquitoChainService(Network.Shadownet.L2On());
        await Assert.ThrowsAsync<ChainError.NotALayer2Service>(() => layer1.EtherlinkAliasStatusFor(new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb")));
        await Assert.ThrowsAsync<ChainError.NotALayer2Service>(() => layer1.EstimateEtherlinkLink(WalletViewModel.SampleWallets[0]));
        // Upstream also checks TaquitoBridge.kind(of: "sendEtherlinkLink") == .signing; the call policy (S30) is not ported.
    }
}

/// <summary>F20: the saved-state encoding of a network's node, Layer 2 and links is a pure value round trip.</summary>
public class AppStateNetworkTests
{
    [Fact]
    public void RememberingDefaultsSavesNothingAndResolvingGivesThemBack()
    {
        var state = new AppState().Remember(Network.Shadownet);
        Assert.Equal(new AppState(), state);   // a network on its defaults leaves every map null
        Assert.True(state.Resolved(Network.Shadownet) == Network.Shadownet && state.Resolved(Network.Mainnet).L2Enabled);
    }

    [Fact]
    public void CustomChoicesRoundTripSparsely()
    {
        var node = new Uri("https://node.example.org");
        var l2 = new Uri("https://l2.example.org");
        var explorer = new Uri("https://explorer.example.org");
        var custom = Network.Shadownet.UsingNode(node).UsingL2(false, l2).Using(explorer, Network.Service.Explorer).Using(null, Network.Service.Faucet);
        var state = new AppState().Remember(custom);
        EtherlinkTestSupport.AssertMap(state.NodeURLs, ("Shadownet", node.AbsoluteString()));
        EtherlinkTestSupport.AssertMap(state.L2NodeURLs, ("Shadownet", l2.AbsoluteString()));
        EtherlinkTestSupport.AssertMap(state.L2Enabled, ("Shadownet", false));
        // Only what differs, and "" for off.
        Assert.NotNull(state.ServiceURLs);
        Assert.Equal(["Shadownet"], state.ServiceURLs.Keys);
        EtherlinkTestSupport.AssertMap(state.ServiceURLs["Shadownet"], ("explorer", explorer.AbsoluteString()), ("faucet", ""));
        var back = state.Resolved(Network.Shadownet);
        Assert.Equal(custom, back);
        Assert.True(back.RpcURL == node && !back.HasL2 && back.L2RPCURL == l2 && back.ExplorerURL == explorer && back.FaucetURL is null);
        Assert.Equal(Network.Mainnet, state.Resolved(Network.Mainnet));   // another network is untouched
        // Back to the defaults: the maps empty out to null again.
        Assert.Equal(new AppState(), state.Remember(Network.Shadownet));
    }

    [Fact]
    public void SavedTextThatIsNotAURLIsIgnoredAndLayer2StaysAsShipped()
    {
        var state = new AppState
        {
            NodeURLs = new Dictionary<string, string> { ["Shadownet"] = "not a url" },
            L2NodeURLs = new Dictionary<string, string> { ["Shadownet"] = "::nope::" },
            ServiceURLs = new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["Shadownet"] = new Dictionary<string, string> { ["tzkt"] = "nor this", ["explorer"] = "" },
            },
        };
        var back = state.Resolved(Network.Shadownet);
        Assert.True(back.RpcURL == Network.Shadownet.DefaultRPCURL && back.L2Enabled && back.L2RPCURL == Network.Shadownet.L2DefaultRPCURL);
        Assert.True(back.TzktURL == Network.Shadownet.DefaultTzKTURL && back.ExplorerURL is null);
    }
}

public class NetworkLinkSettingsTests
{
    [Fact]
    public void InactiveNodeEditsPreserveUnrelatedSavedOverrides()
    {
        var services = new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["Shadownet"] = new Dictionary<string, string> { ["tzkt"] = "invalid saved service text", ["explorer"] = "", ["future-service"] = "preserve me" },
        };
        var original = new AppState
        {
            L2Enabled = new Dictionary<string, bool> { ["Shadownet"] = false },
            Layer2TurnedOnByDefault = true,
            L2NodeURLs = new Dictionary<string, string> { ["Shadownet"] = "invalid saved L2 text" },
            ServiceURLs = services,
        };
        var store = new InMemoryAppStateStore(original);
        var model = new WalletViewModel([], new MockChainService(), stateStore: store);
        Assert.True(model.SetNode("https://node.example.org", Network.Shadownet));
        EtherlinkTestSupport.AssertMap(store.Load().NodeURLs, ("Shadownet", "https://node.example.org"));
        var custom = store.Load();
        model.UseDefaultNode(Network.Shadownet);
        foreach (var saved in new[] { custom, store.Load() })
        {
            EtherlinkTestSupport.AssertMap(saved.L2Enabled, ("Shadownet", false));
            EtherlinkTestSupport.AssertMap(saved.L2NodeURLs, ("Shadownet", "invalid saved L2 text"));
            EtherlinkTestSupport.AssertMap(saved.ServiceURLs!["Shadownet"],
                ("tzkt", "invalid saved service text"), ("explorer", ""), ("future-service", "preserve me"));
        }
        Assert.True(store.Load().NodeURLs is null && model.Network == Network.Mainnet);
    }

    [Fact]
    public void LinksAreKeptPerNetworkAndSurviveRelaunch()
    {
        var state = new InMemoryAppStateStore();
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), stateStore: state);
        Assert.Equal("Mainnet", model.Network.Name);

        // Another network, without switching: saved only where it differs from the default.
        Assert.False(model.SetServiceURL("not a url", Network.Service.Explorer, Network.Shadownet));
        Assert.True(model.SetServiceURL("explorer.example.org", Network.Service.Explorer, Network.Shadownet));
        Assert.Equal("explorer.example.org", model.ServiceURL(Network.Service.Explorer, Network.Shadownet)?.Host);
        EtherlinkTestSupport.AssertMap(state.Load().ServiceURLs!["Shadownet"], ("explorer", "https://explorer.example.org"));
        Assert.Equal(Network.Mainnet.ExplorerURL, model.Network.ExplorerURL);

        // Empty text turns a link off; it is saved as "" so the default does not come back.
        Assert.True(model.SetServiceURL("", Network.Service.Faucet, Network.Shadownet));
        Assert.Null(model.ServiceURL(Network.Service.Faucet, Network.Shadownet));
        Assert.Equal("", state.Load().ServiceURLs?["Shadownet"]["faucet"]);

        // The network in use: applied at once, and the chain service sees the new TzKT.
        Assert.True(model.SetServiceURL("https://tzkt.example.org/", Network.Service.Tzkt, Network.Mainnet));
        Assert.Equal(new Uri("https://tzkt.example.org"), model.Network.TzktURL);
        Assert.Equal(new Uri("https://tzkt.example.org"), model.Resolved(Network.Mainnet).TzktURL);

        // Relaunch over the same state: everything comes back, and Use Default clears it.
        var second = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), stateStore: state);
        Assert.Equal(new Uri("https://tzkt.example.org"), second.Network.TzktURL);
        second.SwitchNetwork(Network.Shadownet);
        Assert.Equal(new Uri("https://explorer.example.org/#op/ooX"), second.Network.ExplorerURLForOperation("ooX"));
        Assert.Null(second.Network.FaucetURL);
        second.UseDefaultServiceURL(Network.Service.Explorer, Network.Shadownet);
        second.UseDefaultServiceURL(Network.Service.Faucet, Network.Shadownet);
        Assert.True(second.Network.ExplorerURL == Network.Shadownet.ExplorerURL && second.Network.FaucetURL == Network.Shadownet.FaucetURL);
        Assert.False(state.Load().ServiceURLs?.ContainsKey("Shadownet") ?? false);
        second.UseDefaultServiceURL(Network.Service.Tzkt, Network.Mainnet);
        Assert.Null(state.Load().ServiceURLs);
    }

    [Fact]
    public void MainnetNeverGetsAFaucet()
    {
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService(), stateStore: new InMemoryAppStateStore());
        Assert.False(Network.Mainnet.Offers(Network.Service.Faucet));
        Assert.False(model.SetServiceURL("faucet.example.org", Network.Service.Faucet, Network.Mainnet));
        Assert.Null(model.Network.FaucetURL);
        Assert.Null(Network.Mainnet.Using(new Uri("https://faucet.example.org"), Network.Service.Faucet).FaucetURL);
        Assert.True(Network.Shadownet.Offers(Network.Service.Faucet) && Network.Custom.Offers(Network.Service.Faucet));
    }
}

/// <summary>
/// Etherlink's operations join the Recent transactions list, tagged as layer 2, while Layer 2
/// is on and the key is usable there; the layer 1 list stands alone otherwise.
/// </summary>
public class EtherlinkHistoryTests
{
    private static readonly Wallet Me = WalletViewModel.SampleWallets[0];
    private static readonly Wallet Tz4 = new("bls", new Address("tz4HVR6aty9KwsQFHh81C1G7gBdhxT8kuytm"), keyKind: KeyKind.Unencrypted);
    private static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeSeconds(1_790_000_000);

    private static TezosTransaction Row(string hash, string id, int minutesAgo) =>
        new(id, hash, 100, Epoch.AddMinutes(-minutesAgo), TezosTransaction.TransactionKind.Transaction, TezosTransaction.TransactionDirection.Incoming,
            MockChainService.CaptainStake, null, 1, 0, null, true);

    /// <summary>Answers each layer with its own rows; TzKT ids are per indexer, so both use "1".</summary>
    private sealed class TwoLayers(Network network, bool layer2Fails = false) : TestChainService
    {
        public override Task<TezBalance> TezBalanceFor(Address address) => Task.FromResult(new TezBalance(12));
        public override Task<decimal> EtherlinkBalanceFor(Address address) => Task.FromResult(3m);
        public override Task<IReadOnlyList<AssetBalance>> TokenBalancesFor(Address address)
        {
            if (network.LayerNumber == 2)
            {
                if (layer2Fails) throw new HttpRequestException("cannot connect to host");
                return Task.FromResult<IReadOnlyList<AssetBalance>>([new AssetBalance("KT1l2:0", new AssetBalance.AssetKind.Token("KT1l2", "0"), "Rollup Coin", "ROLL", 2)]);
            }
            return Task.FromResult<IReadOnlyList<AssetBalance>>([new AssetBalance("KT1l1:0", new AssetBalance.AssetKind.Token("KT1l1", "0"), "Base Coin", "BASE", 1)]);
        }
        public override Task<IReadOnlyList<NFT>> NftsFor(Address address)
        {
            if (network.LayerNumber == 2)
            {
                if (layer2Fails) throw new HttpRequestException("cannot connect to host");
                return Task.FromResult<IReadOnlyList<NFT>>([new NFT("KT1l2:1", "KT1l2", "1", "Rollup Art", 1, thumbnailURL: null)]);
            }
            return Task.FromResult<IReadOnlyList<NFT>>([new NFT("KT1l1:1", "KT1l1", "1", "Base Art", 1, thumbnailURL: null)]);
        }
        public override Task<IReadOnlyList<TezosTransaction>> RecentTransactionsFor(Address address, int limit)
        {
            if (network.LayerNumber == 2)
            {
                if (layer2Fails) throw new HttpRequestException("cannot connect to host");
                return Task.FromResult<IReadOnlyList<TezosTransaction>>([Row("ooL2new", "1", 5), Row("ooL2old", "2", 60)]);
            }
            return Task.FromResult<IReadOnlyList<TezosTransaction>>([Row("ooL1", "1", 30)]);
        }
    }

    private static WalletViewModel Model(IReadOnlyList<Wallet> wallets, bool layer2Fails = false) =>
        new(wallets, chainFactory: n => new TwoLayers(n, layer2Fails), stateStore: new InMemoryAppStateStore());

    [Fact]
    public void TaggingKeepsTheRowAndMakesTheIdDistinct()
    {
        var tagged = Row("ooX", "7", 1).OnLayer2();
        Assert.True(tagged.IsLayer2 && tagged.Layer == 2 && tagged.Id == "l2:7" && tagged.Hash == "ooX");
        Assert.False(Row("ooX", "7", 1).IsLayer2);
    }

    [Fact]
    public void MergedHistoryIsNewestFirstAndCut()
    {
        var merged = WalletViewModel.MergedHistory(2, [Row("a", "1", 30)], [Row("b", "1", 5).OnLayer2(), Row("c", "2", 60).OnLayer2()]);
        Assert.Equal(["b", "a"], merged.Select(t => t.Hash));
        Assert.Equal(2, merged.Select(t => t.Id).Distinct().Count());
    }

    [Fact]
    public async Task EtherlinkRowsJoinTheListOnlyWhileLayer2IsOn()
    {
        var model = Model([Me, Tz4]).Layer2Off();
        await model.Refresh();
        Assert.Equal(["ooL1"], model.Transactions.Select(t => t.Hash));

        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.Equal(["ooL2new", "ooL1", "ooL2old"], model.Transactions.Select(t => t.Hash));
        Assert.Equal([true, false, true], model.Transactions.Select(t => t.IsLayer2));
        Assert.Equal(3, model.Transactions.Select(t => t.Id).Distinct().Count());

        // A key the rollup refuses has no Etherlink history.
        model.Select(Tz4);
        await model.Refresh();
        Assert.Equal(["ooL1"], model.Transactions.Select(t => t.Hash));

        model.Select(Me);
        model.SetL2Enabled(false, Network.Mainnet);
        await model.Refresh();
        Assert.Equal(["ooL1"], model.Transactions.Select(t => t.Hash));
    }

    [Fact]
    public async Task TheLayerTogglesCutTheListOnlyWhileLayer2IsOn()
    {
        var model = Model([Me]);
        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.True(model.FiltersLayers && model.ShownLayers.SetEquals([1, 2]));
        Assert.Equal(["ooL2new", "ooL1", "ooL2old"], model.VisibleTransactions.Select(t => t.Hash));
        Assert.Equal(["BASE", "ROLL"], model.VisibleTokens.Select(t => t.Symbol));
        Assert.Equal(["Base Art", "Rollup Art"], model.VisibleNFTs.Select(n => n.Name));
        Assert.Null(model.LayerEmptyText("tokens"));
        model.ShownLayers = new HashSet<int> { 2 };
        Assert.Equal(["ooL2new", "ooL2old"], model.VisibleTransactions.Select(t => t.Hash));
        Assert.True(model.VisibleTokens.Select(t => t.Symbol).SequenceEqual(["ROLL"]) && model.VisibleNFTs.Select(n => n.Name).SequenceEqual(["Rollup Art"]));
        Assert.Equal("No tokens on Etherlink in this account.", model.LayerEmptyText("tokens"));
        model.ShownLayers = new HashSet<int> { 1 };
        Assert.Equal(["ooL1"], model.VisibleTransactions.Select(t => t.Hash));
        Assert.True(model.VisibleTokens.Select(t => t.Symbol).SequenceEqual(["BASE"]) && model.VisibleNFTs.Select(n => n.Name).SequenceEqual(["Base Art"]));
        model.ShownLayers = new HashSet<int>();
        Assert.True(model.VisibleTransactions.Count == 0 && model.Transactions.Count == 3);
        Assert.True(model.VisibleTokens.Count == 0 && model.VisibleNFTs.Count == 0 && model.Tokens.Count == 2 && model.Nfts.Count == 2);
        Assert.Equal("Select Tezos or Etherlink to show NFTs.", model.LayerEmptyText("NFTs"));

        // Without Layer 2 the toggles are gone and the choice does not apply.
        model.SetL2Enabled(false, Network.Mainnet);
        await model.Refresh();
        Assert.True(!model.FiltersLayers && model.VisibleTransactions.Select(t => t.Hash).SequenceEqual(["ooL1"]));
        Assert.True(model.VisibleTokens.Select(t => t.Symbol).SequenceEqual(["BASE"]) && model.VisibleNFTs.Select(n => n.Name).SequenceEqual(["Base Art"]));
        Assert.Null(model.LayerEmptyText("tokens"));
    }

    [Fact]
    public async Task EtherlinkHoldingsJoinTheTabsTaggedAndDistinct()
    {
        var model = Model([Me, Tz4]);
        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.True(model.Tokens.Select(t => t.Id).SequenceEqual(["KT1l1:0", "l2:KT1l2:0"]) && model.Tokens.Select(t => t.IsLayer2).SequenceEqual([false, true]));
        Assert.True(model.Nfts.Select(n => n.Id).SequenceEqual(["KT1l1:1", "l2:KT1l2:1"]) && model.Nfts.Select(n => n.IsLayer2).SequenceEqual([false, true]));
        Assert.IsType<Portfolio.PortfolioState.Complete>(model.PortfolioState);

        // A key the rollup refuses has nothing on Etherlink.
        model.Select(Tz4);
        await model.Refresh();
        Assert.True(model.Tokens.Select(t => t.Id).SequenceEqual(["KT1l1:0"]) && model.Nfts.Select(n => n.Id).SequenceEqual(["KT1l1:1"]));
    }

    [Fact]
    public async Task AnUnreachableEtherlinkIndexerLeavesTheLayer1List()
    {
        var model = Model([Me], layer2Fails: true);
        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.True(model.Transactions.Select(t => t.Hash).SequenceEqual(["ooL1"]) && model.ErrorMessage is null);
        Assert.True(model.Tokens.Select(t => t.Id).SequenceEqual(["KT1l1:0"]) && model.Nfts.Select(n => n.Id).SequenceEqual(["KT1l1:1"]));
        Assert.IsType<Portfolio.PortfolioState.Complete>(model.PortfolioState);
    }

    // MARK: Shadownet (Previewnet)

    [Fact]
    public void PreviewnetIsShadownetWithAnotherRollup()
    {
        var previewnet = Network.ShadownetPreviewnet;
        // Layer 1 is Shadownet itself.
        Assert.Equal(Network.Shadownet.Chain, previewnet.Chain);
        Assert.Equal(Network.Shadownet.ExpectedChainID, previewnet.ExpectedChainID);
        Assert.Equal(Network.Shadownet.DefaultRPCURL, previewnet.DefaultRPCURL);
        Assert.Equal(Network.Shadownet.FaucetURL, previewnet.FaucetURL);
        // Layer 2 is Previewnet, on from the start, pinned to its own chain and bridge.
        Assert.True(previewnet.L2Enabled && previewnet.HasL2 && previewnet.CanDepositToL2);
        Assert.Equal("sr1BvTT7tVNneG2TeP18sixq57TxsZELebLu", previewnet.L2Rollup);
        Assert.NotEqual(Network.Shadownet.L2Rollup, previewnet.L2Rollup);
        var layer2 = Assert.IsType<Network>(previewnet.Layer2);
        Assert.Equal("Shadownet (Previewnet) · Previewnet", layer2.Name);
        Assert.Equal("previewnet", layer2.Chain);
        Assert.NotEqual(Network.Shadownet.UsingL2(true, Network.Shadownet.L2DefaultRPCURL).Layer2?.Chain, layer2.Chain);
        Assert.Equal("NetXY2oPPzkxUW1", layer2.ExpectedChainID);
        Assert.True(layer2.DappType is null && previewnet.DappType is null);
        Assert.Equal("Previewnet", layer2.L2Name);
        // Etherlink keeps its own name.
        Assert.True(Network.Shadownet.L2Name == "Etherlink" && Network.Shadownet.L2Enabled);
    }

    [Fact]
    public void PreviewnetsLayer2IsSavedOnlyWhenTurnedOff()
    {
        var state = new AppState();
        Assert.True(state.Resolved(Network.ShadownetPreviewnet).L2Enabled);
        state = state.Remember(Network.ShadownetPreviewnet);
        Assert.Null(state.L2Enabled);
        state = state.Remember(Network.ShadownetPreviewnet.UsingL2(false, Network.ShadownetPreviewnet.L2DefaultRPCURL));
        Assert.Equal(new Dictionary<string, bool> { ["Shadownet (Previewnet)"] = false }, state.L2Enabled);
        Assert.False(state.Resolved(Network.ShadownetPreviewnet).L2Enabled);
        // Shadownet's own switch is unchanged: on, saved only when off.
        Assert.True(state.Resolved(Network.Shadownet).L2Enabled);
    }

    [Fact]
    public void PreviewnetIsOfferedOnlyWithShadownetsLayer2On()
    {
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService());
        var name = Network.ShadownetPreviewnet.Name;
        Assert.Contains(model.OfferedNetworks, n => n.Name == name);   // Shadownet's Layer 2 is on by default
        model.SetL2Enabled(false, Network.Shadownet);
        Assert.DoesNotContain(model.OfferedNetworks, n => n.Name == name);
        model.SetL2Enabled(true, Network.Shadownet);
        Assert.Contains(model.OfferedNetworks, n => n.Name == name);
        model.SetL2Enabled(false, Network.Shadownet);
        Assert.DoesNotContain(model.OfferedNetworks, n => n.Name == name);
        // While it is the network in use it stays listed, so the badge can show and leave it.
        model.SwitchNetwork(Network.ShadownetPreviewnet);
        Assert.True(model.Network.Name == name && model.Network.HasL2);
        Assert.Contains(model.OfferedNetworks, n => n.Name == name);
    }

    [Fact]
    public void DAppsNamingShadownetStillReachShadownet()
    {
        Network[] layer2 = [Network.ShadownetPreviewnet.Layer2!];
        Assert.Equal("Shadownet", DAppRequest.NetworkFor("shadownet", null, layer2)?.Name);
        Assert.Equal("Shadownet", DAppRequest.NetworkFor("custom", Network.Shadownet.DefaultRPCURL, layer2)?.Name);
        // Previewnet's rollup is reached by naming its node, and only while it is offered.
        var node = new Uri("https://michelson.previewnet.tezosx.nomadic-labs.com");
        Assert.Equal("NetXY2oPPzkxUW1", DAppRequest.NetworkFor("custom", node, layer2)?.ExpectedChainID);
    }

    [Fact]
    public void BackupListsTheShadownetShieldedFileOnce()
    {
        Assert.Equal(WalletBackup.ShieldedFiles.Count, WalletBackup.ShieldedFiles.Distinct().Count());
    }
}

/// <summary>
/// Etherlink → Tezos: estimated and sent through the Layer 2 service, and an estimate is good
/// only for its own direction and context (S31).
/// </summary>
public class EtherlinkWithdrawalTests
{
    private static WalletViewModel Model(IChainService chain)
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(WalletViewModel.SampleWallets[0], "edskSAMPLE");
        var model = new WalletViewModel([WalletViewModel.SampleWallets[0]], chain, walletStore: store);
        model.SetL2Enabled(true, Network.Mainnet);
        return model;
    }

    [Fact]
    public async Task WithdrawalsGoThroughTheLayer2ServiceInTheirOwnContext()
    {
        var model = Model(new MockChainService());
        Assert.True(model.CanBridge);
        Assert.True(model.CanWithdrawFromEtherlink);
        var approved = await model.EstimateBridgeWithdrawal(2);
        Assert.True(approved.IsWithdrawal && approved.Amount == 2 && approved.Estimate.Limits is not null);
        // A deposit's estimate cannot send a withdrawal, nor the other way round, nor another amount.
        var deposit = await model.EstimateBridgeDeposit(2);
        await Assert.ThrowsAsync<WalletViewModel.WalletError.NotEstimated>(() => model.BridgeToTezos(2, deposit, null));
        await Assert.ThrowsAsync<WalletViewModel.WalletError.ContextChanged>(() => model.BridgeToEtherlink(2, approved, null));
        await Assert.ThrowsAsync<WalletViewModel.WalletError.ContextChanged>(() => model.BridgeToTezos(3, approved, null));
        var (hash, level) = await model.BridgeToTezos(2, approved, null);
        Assert.True(hash == "ooMockWithdraw" && level > 0);
    }

    [Fact]
    public async Task WithdrawalsNeedLayer2AndASigningKey()
    {
        var model = Model(new MockChainService());
        model.SetL2Enabled(false, Network.Mainnet);
        Assert.False(model.CanWithdrawFromEtherlink);
        await Assert.ThrowsAsync<ChainError.NoEtherlinkBridge>(() => model.EstimateBridgeWithdrawal(1));
        Assert.Equal(TaquitoBridge.CallKind.Signing, TaquitoBridge.KindOf("sendEtherlinkWithdrawal"));
    }
}

public class ShieldedSwitchTests
{
    [Fact]
    public void TheSwitchIsPerNetworkAndSavedSparsely()
    {
        var state = new InMemoryAppStateStore();
        var model = new WalletViewModel(wallets: WalletViewModel.SampleWallets, chain: new MockChainService(), stateStore: state);
        Assert.True(model.Network == Network.Mainnet && !model.IsShieldedEnabled(Network.Mainnet) && !model.IsShieldedEnabled(Network.Shadownet));
        Assert.Null(state.Load().ShieldedEnabled);

        // Another network, without switching to it.
        model.SetShieldedEnabled(true, Network.Shadownet);
        Assert.True(model.IsShieldedEnabled(Network.Shadownet) && !model.Network.ShieldedEnabled);
        Assert.Equal(new Dictionary<string, bool> { ["Shadownet"] = true }, state.Load().ShieldedEnabled);
        Assert.Equal(Network.Mainnet, model.Network);

        // The network in use: applied at once, and the saved node, Layer 2 and links are untouched.
        model.SetShieldedEnabled(true, Network.Mainnet);
        Assert.True(model.Network.ShieldedEnabled && model.Network.RpcURL == Network.Mainnet.DefaultRPCURL && model.Network.L2Enabled);
        Assert.Equal(new Dictionary<string, bool> { ["Shadownet"] = true, ["Mainnet"] = true }, state.Load().ShieldedEnabled);
        Assert.True(state.Load().NodeURLs is null && state.Load().L2Enabled is null);

        // Relaunch over the same state: the choice comes back; off clears it.
        var again = new WalletViewModel(wallets: [], chain: new MockChainService(), stateStore: state);
        Assert.True(again.Network.ShieldedEnabled && again.IsShieldedEnabled(Network.Shadownet));
        again.SetShieldedEnabled(false, Network.Shadownet);
        again.SetShieldedEnabled(false, Network.Mainnet);
        Assert.True(state.Load().ShieldedEnabled is null && !again.Network.ShieldedEnabled);
    }

    [Fact]
    public void OnlyShadownetAndQuantumnetHaveShieldedTransactionsToday()
    {
        // Shadownet (Previewnet) is Shadownet's layer 1, so it has Shadownet's shielded pool.
        Assert.Equal(["Shadownet", "Shadownet (Previewnet)", "Quantumnet"], Network.All.Where(n => n.ShieldedAvailable).Select(n => n.Name));
        Assert.True(!Network.Mainnet.ShieldedAvailable && !Network.Custom.ShieldedAvailable && !Network.Weeklynet.ShieldedAvailable);
    }

    [Fact]
    public void SwitchingNetworksKeepsEachChoice()
    {
        var model = new WalletViewModel(wallets: [], chain: new MockChainService());
        model.SetShieldedEnabled(true, Network.Shadownet);
        model.SwitchNetwork(Network.Shadownet);
        Assert.True(model.Network.ShieldedEnabled);
        model.SwitchNetwork(Network.Mainnet);
        Assert.True(!model.Network.ShieldedEnabled && model.IsShieldedEnabled(Network.Shadownet));
    }
}

/// <summary>
/// The Shielded row: under Etherlink when that is shown, else under tez, only while the
/// network's shielded transactions are on, and 0 tz until the TzEL scan exists.
/// </summary>
public class ShieldedRowTests
{
    [Fact]
    public async Task RowFollowsTheSwitchAndSitsUnderEtherlink()
    {
        var model = new WalletViewModel(wallets: WalletViewModel.SampleWallets, chain: new MockChainService()).Layer2Off();
        await model.Refresh();
        Assert.Equal(["tez"], model.Assets.Select(a => a.Id));

        model.SetShieldedEnabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.Equal(["tez", "shielded"], model.Assets.Select(a => a.Id));
        var row = model.Assets.First(a => a.Kind is AssetBalance.AssetKind.Shielded);
        Assert.True(row.Amount == 0 && row.Symbol == "tz" && row.Name == "Shielded" && row.Unavailable is null);
        Assert.Equal("0 tz", row.FormattedAmount);

        model.SetL2Enabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.Equal(["tez", "etherlink", "shielded"], model.Assets.Select(a => a.Id));

        model.SetShieldedEnabled(false, Network.Mainnet);
        await model.Refresh();
        Assert.Equal(["tez", "etherlink"], model.Assets.Select(a => a.Id));

        // Another network's switch does not show it here.
        model.SetShieldedEnabled(true, Network.Shadownet);
        await model.Refresh();
        Assert.Equal(["tez", "etherlink"], model.Assets.Select(a => a.Id));
    }

    [Fact]
    public async Task NoRowsAtAllWhenTheAccountIsNotOnChain()
    {
        var model = new WalletViewModel(wallets: WalletViewModel.SampleWallets, chain: new EtherlinkRowTests.FailingEtherlink(notOnChain: true));
        model.SetShieldedEnabled(true, Network.Mainnet);
        await model.Refresh();
        Assert.True(model.AccountNotOnChain && model.Assets.Count == 0);
    }
}
