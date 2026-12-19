using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Signet.Models;
using Signet.Services;

namespace Signet.ViewModels;

/// <summary>A dApp connection under way outside the dApps sheet, as the dashboard shows it.</summary>
/// <param name="Name">The dApp's name once Octez Connect has read it from the code; WalletConnect codes carry none.</param>
/// <param name="Attempt">Tells one attempt from the next, so an old attempt's watcher cannot touch a newer one.</param>
public sealed record DAppConnecting(string? Name, DAppConnecting.PhaseValue Phase, Guid Attempt)
{
    public abstract record PhaseValue
    {
        /// <summary>Paired; waiting for the dApp's first request over the relay.</summary>
        public sealed record Waiting : PhaseValue;
        /// <summary>Pairing failed, or the dApp never asked for anything.</summary>
        public sealed record Failed(string Reason) : PhaseValue;
    }

    public string Text => Phase switch
    {
        PhaseValue.Failed failed => failed.Reason,
        _ => $"Connecting to {Name ?? "the dApp"}… its request will open here.",
    };
}

/// <summary>
/// What kind of dApp a pairing code is for. The two protocols' codes cannot be mistaken for
/// each other: WalletConnect's are <c>wc:</c> URIs, Octez Connect's base58check over JSON.
/// </summary>
public enum DAppCodeKind { OctezConnect, WalletConnect }

public static class DAppCodeKindExtensions
{
    /// <summary>Upstream's <c>DAppCodeKind(_:)</c>.</summary>
    public static DAppCodeKind From(string code) =>
        Models.WalletConnect.LooksLike(code.Trim()) ? DAppCodeKind.WalletConnect : DAppCodeKind.OctezConnect;
}

/// <summary>Why a pairing code was refused before anything was sent.</summary>
public abstract class DAppPairingError(string message) : Exception(message), IEquatable<DAppPairingError>
{
    public sealed class NoAccount(string why) : DAppPairingError(why);
    public sealed class Unavailable(string why) : DAppPairingError(why);

    public bool Equals(DAppPairingError? other) => other is not null && other.GetType() == GetType() && other.Message == Message;
    public override bool Equals(object? obj) => Equals(obj as DAppPairingError);
    public override int GetHashCode() => HashCode.Combine(GetType(), Message);
}

public sealed partial class WalletViewModel
{
    /// <summary>
    /// A dApp being connected from outside the dApps sheet (a browser link, a scan, or a code
    /// the sheet handed over), shown on the dashboard until its first request opens its sheet.
    /// </summary>
    [ObservableProperty] private DAppConnecting? dappConnecting;
    /// <summary>Test seam: pairs a code instead of the Octez Connect or WalletConnect manager.</summary>
    public Func<string, Task<string>>? PairDAppOverride { get; set; }

    /// <summary>How long the dashboard waits for a paired dApp's first request before saying so.</summary>
    public static TimeSpan DappFirstRequestWait { get; set; } = TimeSpan.FromSeconds(90);
    /// <summary>Shortens <c>DappFirstRequestWait</c> in tests.</summary>
    public TimeSpan? DappFirstRequestWaitOverride { get; set; }

    /// <summary>
    /// Starts pairing with whichever kind of dApp <c>code</c> is for. Problems known at once (no
    /// account that could answer it, WalletConnect unavailable, a malformed code, the relay
    /// refusing) are thrown; afterwards the dashboard shows the wait (<c>DAppConnecting</c>) until the
    /// dApp's first request opens its sheet.
    /// </summary>
    public async Task StartPairing(string code)
    {
        code = code.Trim();
        if (code.Length == 0) return;
        var kind = DAppCodeKindExtensions.From(code);
        CheckCanPair(kind);
        var attempt = Guid.NewGuid();
        DappConnecting = new DAppConnecting(null, new DAppConnecting.PhaseValue.Waiting(), attempt);
        try
        {
            var name = await Pair(code, kind);
            if (DappConnecting?.Attempt != attempt) return;
            DappConnecting = DappConnecting with { Name = name };
        }
        catch
        {
            if (DappConnecting?.Attempt == attempt) DappConnecting = null;
            throw;
        }
        _ = WatchFirstRequest(attempt, kind);
    }

    /// <summary>Pairs from a browser link or a scan: no sheet, any failure shown on the dashboard.</summary>
    public async void ConnectDApp(string code)
    {
        try { await StartPairing(code); }
        catch (Exception e) { DappConnecting = new DAppConnecting(null, new DAppConnecting.PhaseValue.Failed(e.Message), Guid.NewGuid()); }
    }

    /// <summary>Whether a code of this kind could be answered at all.</summary>
    public void CheckCanPair(DAppCodeKind kind)
    {
        switch (kind)
        {
            case DAppCodeKind.OctezConnect:
                if (!Wallets.Any(w => w.KeyKind.CanSign()))
                    throw new DAppPairingError.NoAccount("A dApp asked to connect, but Signet has no account that can sign. Create or import one first.");
                break;
            case DAppCodeKind.WalletConnect:
                if (PairDAppOverride is null && !WalletConnect.IsConfigured)
                    throw new DAppPairingError.Unavailable("This build of Signet has no WalletConnect project id, so it cannot reach the WalletConnect relay.");
                if (!CanUseWalletConnect)
                    throw new DAppPairingError.Unavailable($"That is an EVM dApp on {Brand.L2}. Turn on Layer 2 for Mainnet or Shadownet in Networks, then connect again.");
                if (WalletConnectAccounts.Count == 0)
                    throw new DAppPairingError.NoAccount("An EVM dApp needs a tz1, tz2 or tz3 account Signet can sign for. Create or import one first.");
                break;
        }
    }

    private async Task<string?> Pair(string code, DAppCodeKind kind)
    {
        if (PairDAppOverride is { } pairOverride) return await pairOverride(code);
        switch (kind)
        {
            case DAppCodeKind.OctezConnect:
                return await Dapps.Pair(code);
            default:
                await WalletConnect.Pair(code);
                return null;
        }
    }

    /// <summary>Clears the dashboard's note when the dApp's first request arrives, or says what went wrong.</summary>
    private async Task WatchFirstRequest(Guid attempt, DAppCodeKind kind)
    {
        var clock = Stopwatch.StartNew();
        var wait = DappFirstRequestWaitOverride ?? DappFirstRequestWait;
        // A request the bridge refuses (or a relay error) only shows as a new LastError: say it
        // here rather than leave the dashboard waiting for a request that will never open.
        var errorBefore = Dapps.LastError;
        while (clock.Elapsed < wait)
        {
            if (DappConnecting?.Attempt != attempt) return;
            switch (kind)
            {
                case DAppCodeKind.OctezConnect:
                    if (Dapps.Current is not null) { DappConnecting = null; return; }
                    if (Dapps.Pairing is DAppConnectionManager.PairingState.Failed failed)
                    {
                        DappConnecting = DappConnecting with { Phase = new DAppConnecting.PhaseValue.Failed(failed.Reason) };
                        return;
                    }
                    if (Dapps.LastError is { } error && error != errorBefore)
                    {
                        DappConnecting = DappConnecting with { Phase = new DAppConnecting.PhaseValue.Failed(error) };
                        return;
                    }
                    break;
                case DAppCodeKind.WalletConnect:
                    if (WalletConnect.Current is not null) { DappConnecting = null; return; }
                    break;
            }
            await Task.Delay(250);
        }
        if (DappConnecting?.Attempt != attempt) return;
        DappConnecting = DappConnecting with
        {
            Phase = new DAppConnecting.PhaseValue.Failed($"{DappConnecting.Name ?? "The dApp"} has not asked for anything yet. Connect again from the dApp if it is still waiting."),
        };
    }
}
