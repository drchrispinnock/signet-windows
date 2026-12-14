using System.Text.Json.Nodes;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

/// <summary>
/// EVM calls from a tz account through Etherlink's gateway (EVM dApps): the dApp's request is
/// checked and converted exactly, the EVM-side hash is octez.js's, receipts parse, and the
/// call exists on Layer 2 services only.
/// </summary>
public class EVMCallTests
{
    [Fact]
    public void TakesADAppRequestAsItIsAndConvertsTheValueExactly()
    {
        var call = new EVMCall("0xA52e14cfd6b809da2ac1f0d4243fa590618d081a", "0xDEADBEEF" + string.Concat(Enumerable.Repeat("11", 36)), "0xde0b6b3a7640000");
        Assert.Equal("0xa52e14cfd6b809da2ac1f0d4243fa590618d081a", call.To);
        Assert.True(call.Data == "deadbeef" + string.Concat(Enumerable.Repeat("11", 36)) && call.Selector == "0xdeadbeef");
        Assert.True(call.Mutez == 1_000_000 && call.Tez == 1);
        var transfer = new EVMCall("0x96b715c56bf7209a26766cccb39867532ef6376b", null, "3000000000000000000");
        Assert.True(transfer.Data.Length == 0 && transfer.Selector is null && transfer.Mutez == 3_000_000);
        Assert.Equal(0, new EVMCall(transfer.To, "0x", "0x0").Mutez);
        Assert.Equal(0, EVMCall.MutezFromWei("0x" + new string('0', 63) + "0"));
        Assert.Equal(1, EVMCall.MutezFromWei("1000000000000"));
    }

    [Fact]
    public void RefusesWhatTezosCannotCarry()
    {
        const string to = "0xa52e14cfd6b809da2ac1f0d4243fa590618d081a";
        foreach (var bad in new[] { "", "0x1234", to[2..], to[..^1], "tz1P8tYig9tpCKvH9JwBwiDviAmAUX3gPKkr", "0x" + new string('g', 40) })
            Assert.Throws<EVMCall.Problem.Address>(() => new EVMCall(bad, null, null));
        foreach (var bad in new[] { "0xdead", "0xdeadbee", "0xzz112233" })
            Assert.Throws<EVMCall.Problem.CallData>(() => new EVMCall(to, bad, null));
        Assert.Throws<EVMCall.Problem.DataTooLong>(() => new EVMCall(to, "0x" + string.Concat(Enumerable.Repeat("aa", EVMCall.CalldataLimit + 1)), null));
        // 1 wei, half a mutez: never rounded.
        foreach (var bad in new[] { "1", "0x1", "1500000000000", "0x" + new string('f', 64) })
            Assert.ThrowsAny<EVMCall.Problem>(() => new EVMCall(to, null, bad));
        Assert.Throws<EVMCall.Problem.FinerThanMutez>(() => new EVMCall(to, null, "1500000000000"));
        Assert.Throws<EVMCall.Problem.ValueTooLarge>(() => new EVMCall(to, null, "1" + new string('0', 40)));
        foreach (var bad in new[] { "", "-1", "1.5", "0x", "0xg", "1e18" })
            Assert.Throws<EVMCall.Problem.Value>(() => new EVMCall(to, null, bad));
    }

    /// <summary>
    /// octez.js's documented vector, and an operation from the Previewnet spike whose receipt the
    /// EVM node served under this hash.
    /// </summary>
    [Fact]
    public void TheEVMSideHashIsOctezJsOwn()
    {
        Assert.Equal("0x9e3d2459fac9713cf0ad82b503e7d050167c942ee8ff4bf689a8986216066a50", EVMCall.TransactionHashForOperation("oneDGhZacw99EEFaYDTtWfz5QEhUW3PPVFsHa7GShnLPuDn7gSd"));
        Assert.Equal("0xaaae42170410e890a0d1af301c36e11ada873554221901a3c35755e62a732a7f", EVMCall.TransactionHashForOperation("opJ4jkrouJSo5hQurnufoBdLemo83teRexTLPbWj6TmireVtDHb"));
        Assert.Null(EVMCall.TransactionHashForOperation("tz1P8tYig9tpCKvH9JwBwiDviAmAUX3gPKkr"));
        Assert.Null(EVMCall.TransactionHashForOperation("not base58"));
    }

    [Fact]
    public void ReceiptsAndQuantitiesParse()
    {
        const string json = """{"transactionHash":"0xAAAE42170410e890a0d1af301c36e11ada873554221901a3c35755e62a732a7f","blockNumber":"0x1e0e68","from":"0xaf8b1b516d55d6289cdd535520e487b259fb7dff","status":"0x1","logs":[{"address":"0xA52e14cfd6b809da2ac1f0d4243fa590618d081a","topics":[],"data":"0x00ff"}]}""";
        var receipt = EVMNode.ReceiptFrom(JsonNode.Parse(json));
        Assert.True(receipt.Succeeded && receipt.BlockNumber == 0x1e0e68 && receipt.From == "0xaf8b1b516d55d6289cdd535520e487b259fb7dff");
        Assert.Equal([new EVMNode.Log("0xa52e14cfd6b809da2ac1f0d4243fa590618d081a", [], "0x00ff")], receipt.Logs);
        Assert.Throws<EVMNode.Failure.BadReply>(() => EVMNode.ReceiptFrom(new JsonObject { ["status"] = "0x1" }));
        Assert.Equal("3000000000000000000", EVMNode.DecimalFromQuantity("0x29a2241af62c0000"));
        Assert.Equal("0", EVMNode.DecimalFromQuantity("0x0"));
    }

    [Fact]
    public void EachEtherlinkNetworkNamesItsEVMSide()
    {
        Assert.True(Network.Mainnet.L2EVMChainID == 42793 && Network.Shadownet.L2EVMChainID == 127823 && Network.ShadownetPreviewnet.L2EVMChainID == 128064);
        var previewnet = Network.ShadownetPreviewnet.Layer2;
        Assert.NotNull(previewnet);
        Assert.True(previewnet.L2EVMRPCURL?.Host == "evm.previewnet.tezosx.nomadic-labs.com" && previewnet.L2EVMChainID == 128064);
        Assert.True(Network.Bakingnet.L2EVMChainID is null && Network.Custom.L2EVMRPCURL is null);
    }

    [Fact]
    public async Task OnlyALayer2ServiceMakesEVMCalls()
    {
        var wallet = new Wallet("a", new Address("tz1P8tYig9tpCKvH9JwBwiDviAmAUX3gPKkr"), AddressScheme.Tz1, "edpkuBknW28nW72KG6RoHtYW7p12T6GKc7nAbwYX5m8Wd9sDVC9yav", KeyKind.Unencrypted);
        var call = new EVMCall("0xa52e14cfd6b809da2ac1f0d4243fa590618d081a", "0xdeadbeef", null);
        await Assert.ThrowsAsync<ChainError.NotALayer2Service>(() => new TaquitoChainService(Network.Shadownet).EstimateEVMCall(wallet, call));
        var estimate = await new MockChainService().EstimateEVMCall(wallet, call);
        Assert.True(estimate.Limits is not null && estimate.Fee > 0);
    }
}

/// <summary>Send on Etherlink to a 0x address: EIP-55 checks, and the Send flow paying through the gateway.</summary>
public class SendToEVMAddressTests
{
    /// <summary>The vectors in EIP-55 itself.</summary>
    [Fact]
    public void ChecksumsAsEIP55Says()
    {
        foreach (var vector in new[] { "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed", "0xfB6916095ca1df60bB79Ce92cE3Ea74c37c5d359",
                                       "0xdbF03B407c01E7cD3CBea99509d93f8DDDC8C6FB", "0xD1220A0cf47c7B9Be7A2E6BA89F429762e7b9aDb" })
        {
            var address = new EVMAddress(vector);
            Assert.True(address.Checksummed == vector && address.Value == vector.ToLowerInvariant());
            Assert.Equal(address, new EVMAddress(vector.ToLowerInvariant()));
            Assert.Equal(address, new EVMAddress("0x" + vector[2..].ToUpperInvariant()));
        }
        Assert.Throws<EVMAddress.Problem.BadChecksum>(() => new EVMAddress("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAeD"));
        foreach (var bad in new[] { "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAe", "5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed", "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAeg" })
            Assert.Throws<EVMAddress.Problem.NotAnAddress>(() => new EVMAddress(bad));
    }

    private static readonly Wallet Sender = new("Mine", new Address("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb"), publicKey: "edpkV", keyKind: KeyKind.Unencrypted);
    private static readonly Wallet Other = new("Other", new Address("tz1P8tYig9tpCKvH9JwBwiDviAmAUX3gPKkr"), publicKey: "edpkO", keyKind: KeyKind.Unencrypted);

    private static SendViewModel Model(bool layer2) =>
        new(Sender, [Sender, Other], new MockChainService(), 10, (w, p) => new SigningKey.Secret("edskFAKE", p, w.Address),
            implicitAccountsOnly: layer2, acceptsEVMAddresses: layer2);

    [Fact]
    public async Task PaysA0xAddressThroughTheGateway()
    {
        var send = Model(layer2: true);
        send.RecipientText = "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed";
        Assert.True(send.EVMRecipient?.Address.Value == "0x5aaeb6053f3e94c9b9a09f33669435e7ef1beaed" && send.EVMRecipient?.Owner is null);
        Assert.True(send.Recipient is null && send.ErrorMessage is null);
        send.AmountText = "1.5";
        Assert.True(send.EVMCall?.Mutez == 1_500_000 && send.EVMCall?.Data == "");
        await send.ProceedToConfirm();
        Assert.IsType<SendViewModel.Step.Confirm>(send.CurrentStep);
        Assert.Equal(1.5013m, send.Estimate?.Total);   // the mock's fee plus the call's tez: the amount reached the call
        await send.Send();
        Assert.Equal(MockChainService.MockEVMCallHash, send.Sent?.Hash);
        Assert.Equal(EVMCall.TransactionHashForOperation(MockChainService.MockEVMCallHash), send.EVMTransactionHash);   // the mock's hash is a well-formed operation hash
    }

    [Fact]
    public async Task NamesOurOwnAccountsEVMAddressesAndRefusesTheSendersOwn()
    {
        var send = Model(layer2: true);
        send.RecipientText = EtherlinkAlias.AddressFor(Other.Address);
        Assert.Equal(Other, send.EVMRecipient?.Owner);
        send.RecipientText = EtherlinkAlias.AddressFor(Sender.Address);
        send.AmountText = "1";
        await send.ProceedToConfirm();
        Assert.IsType<SendViewModel.Step.Compose>(send.CurrentStep);
        Assert.Equal(new SendViewModel.SendError.SendingToSelf().Message, send.ErrorMessage);
    }

    [Fact]
    public async Task RefusesBadInputAndLayer1()
    {
        var send = Model(layer2: true);
        send.RecipientText = "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAeD";
        Assert.True(send.EVMRecipient is null && send.ErrorMessage == new SendViewModel.SendError.EVMChecksum().Message);
        send.RecipientText = "0x5aaeb6053f3e94c9b9a09f33669435e7ef1beaed";
        send.AmountText = "0.0000001";
        Assert.Null(send.EVMCall);
        await send.ProceedToConfirm();
        Assert.IsType<SendViewModel.Step.Compose>(send.CurrentStep);
        Assert.Equal(new SendViewModel.SendError.FinerThanMutez().Message, send.ErrorMessage);

        var layer1 = Model(layer2: false);
        layer1.RecipientText = "0x5aaeb6053f3e94c9b9a09f33669435e7ef1beaed";
        Assert.True(layer1.EVMRecipient is null && layer1.ErrorMessage == new SendViewModel.SendError.EVMOnLayer2Only().Message);
    }
}
