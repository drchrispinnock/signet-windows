using Signet.Models;

namespace Signet.Tests;

public class DAppPairingLinkTests
{
    [Fact]
    public void ParsesTheBeaconDesktopLinkShape()
    {
        // What the dApp's wallet list opens: deepLink + "?type=tzip10&data=" + payload.
        Assert.Equal("3NDiBB3dPSCeiHnjoaHprF", DAppPairingLink.Code(new Uri("signet://?type=tzip10&data=3NDiBB3dPSCeiHnjoaHprF")));
        Assert.Equal("abc", DAppPairingLink.Code(new Uri("signet://pair?data=abc&type=TZIP10")));
        Assert.Equal("a+b=", DAppPairingLink.Code(new Uri("signet://?type=tzip10&data=a%2Bb%3D")));
        Assert.Null(DAppPairingLink.Code(new Uri("signet://?type=other&data=abc")));
        Assert.Null(DAppPairingLink.Code(new Uri("signet://?type=tzip10")));
        Assert.Null(DAppPairingLink.Code(new Uri("https://example.com/?type=tzip10&data=abc")));
        var roundTrip = DAppPairingLink.Url("xyz+1");
        Assert.Equal("signet", roundTrip.Scheme);
        Assert.Equal("xyz+1", DAppPairingLink.Code(roundTrip));
    }

    /// <summary>A browser link pairs straight away: no sheet opens, the dashboard shows the wait.</summary>
    [Fact]
    public async Task IncomingLinkPairsWithoutOpeningASheet()
    {
        var model = new Signet.ViewModels.WalletViewModel(Signet.ViewModels.WalletViewModel.SampleWallets, new Signet.Services.MockChainService());
        var paired = new PairedCodes();
        model.PairDAppOverride = code => { paired.Add(code); return Task.FromResult("Teia"); };
        model.HandleIncomingURL(new Uri("signet://?type=tzip10&data=CODE123"));
        Assert.Equal(["CODE123"], await paired.WaitFor(1));
        Assert.False(model.IsPresentingConnectDApp);
        for (var i = 0; i < 100 && model.DappConnecting?.Name is null; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal("Teia", model.DappConnecting?.Name);
        Assert.IsType<Signet.ViewModels.DAppConnecting.PhaseValue.Waiting>(model.DappConnecting?.Phase);
        model.DappConnecting = null;
        model.HandleIncomingURL(new Uri("signet://?nope=1"));
        Assert.Contains("understand", model.ErrorMessage);
    }
}

/// <summary>The codes a test's pairing seam was handed, in order.</summary>
public sealed class PairedCodes
{
    private readonly Lock gate = new();
    private readonly List<string> codes = [];

    public void Add(string code) { lock (gate) codes.Add(code); }

    public async Task<IReadOnlyList<string>> WaitFor(int count)
    {
        for (var i = 0; i < 200; i++)
        {
            lock (gate) if (codes.Count >= count) break;
            await Task.Delay(10);
        }
        lock (gate) return [.. codes];
    }
}
