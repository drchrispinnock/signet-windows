using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

/// <summary>
/// The single dApps entry point: one code field for both protocols, pairing from links and scans
/// without a sheet, and the refusals known before anything is sent to a relay.
/// </summary>
public class DAppsSheetTests
{
    [Fact]
    public void TellsTheTwoKindsOfCodeApart()
    {
        Assert.Equal(DAppCodeKind.WalletConnect, DAppCodeKindExtensions.From("wc:7f6e5d@2?relay-protocol=irn&symKey=00"));
        Assert.Equal(DAppCodeKind.WalletConnect, DAppCodeKindExtensions.From("  wc:7f6e5d@2?relay-protocol=irn&symKey=00\n"));
        Assert.Equal(DAppCodeKind.WalletConnect, DAppCodeKindExtensions.From("signet://wc?uri=wc%3A7f6e5d%402%3Frelay-protocol%3Dirn%26symKey%3D00"));
        Assert.Equal(DAppCodeKind.OctezConnect, DAppCodeKindExtensions.From("3NiNnKTd1o2bSFk5Lmd4Pg5mRtSd"));
    }

    [Fact]
    public async Task PairsEitherKindFromTheSameField()
    {
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService());
        var paired = new PairedCodes();
        model.PairDAppOverride = code => { paired.Add(code); return Task.FromResult("dApp"); };
        await model.StartPairing("  OCTEZ-CODE  ");
        Assert.IsType<DAppConnecting.PhaseValue.Waiting>(model.DappConnecting?.Phase);
        if (model.CanUseWalletConnect && model.WalletConnectAccounts.Count > 0)
        {
            await model.StartPairing("wc:abc@2?relay-protocol=irn&symKey=00");
            Assert.Equal(["OCTEZ-CODE", "wc:abc@2?relay-protocol=irn&symKey=00"], await paired.WaitFor(2));
        }
        else
        {
            Assert.Equal(["OCTEZ-CODE"], await paired.WaitFor(1));
        }
        model.DappConnecting = null;
    }

    [Fact]
    public async Task RefusesACodeNoAccountCouldAnswer()
    {
        var model = new WalletViewModel([], new MockChainService());
        model.PairDAppOverride = _ => { Assert.Fail("nothing should be paired"); return Task.FromResult(""); };
        await Assert.ThrowsAnyAsync<DAppPairingError>(() => model.StartPairing("OCTEZ-CODE"));
        await Assert.ThrowsAnyAsync<DAppPairingError>(() => model.StartPairing("wc:abc@2?relay-protocol=irn&symKey=00"));
        Assert.Null(model.DappConnecting);
    }

    /// <summary>From a link, a refusal lands on the dashboard rather than in a sheet.</summary>
    [Fact]
    public async Task ALinkThatCannotPairSaysSoOnTheDashboard()
    {
        var model = new WalletViewModel([], new MockChainService());
        model.HandleIncomingURL(new Uri("signet://?type=tzip10&data=CODE123"));
        for (var i = 0; i < 200 && model.DappConnecting is null; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        var failed = Assert.IsType<DAppConnecting.PhaseValue.Failed>(model.DappConnecting?.Phase);
        Assert.Contains("no account that can sign", failed.Reason);
        Assert.False(model.IsPresentingConnectDApp);
    }

    private sealed class Refused : Exception;

    [Fact]
    public async Task ARelayRefusalKeepsNothingOnTheDashboard()
    {
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService());
        model.PairDAppOverride = _ => throw new Refused();
        await Assert.ThrowsAsync<Refused>(() => model.StartPairing("OCTEZ-CODE"));
        Assert.Null(model.DappConnecting);
    }

    /// <summary>
    /// Giving up on a silent dApp names it and does not crash: the line that says so once read
    /// <c>dappConnecting</c> while writing it, which the Swift runtime aborts on.
    /// </summary>
    [Fact]
    public async Task ASilentDAppIsReportedByName()
    {
        var model = new WalletViewModel(WalletViewModel.SampleWallets, new MockChainService());
        model.PairDAppOverride = _ => Task.FromResult("Quiet dApp");
        model.DappFirstRequestWaitOverride = TimeSpan.FromMilliseconds(50);
        model.ConnectDApp("OCTEZ-CODE");
        for (var i = 0; i < 500 && model.DappConnecting?.Phase is not DAppConnecting.PhaseValue.Failed; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        var failed = Assert.IsType<DAppConnecting.PhaseValue.Failed>(model.DappConnecting?.Phase);
        Assert.StartsWith("Quiet dApp has not asked for anything yet", failed.Reason);
    }
}
