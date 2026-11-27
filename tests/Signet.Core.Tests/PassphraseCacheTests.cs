using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.Tests;

/// <summary>
/// Remembered wallet passwords (Settings › Passwords): only a password found to open the key is
/// kept, only for that key and only until its time is up; an operation then signs without one
/// being typed; zero minutes, Forget and a wrong password leave nothing behind.
/// </summary>
public class PassphraseCacheTests
{
    private static readonly Address Account = new("tz1VSUr8wwNhLAzempoch5d6hLRiTh8Cjcjb");

    [Fact]
    public void EntriesBelongToOneKeyAndExpire()
    {
        var cache = new PassphraseCache();
        var now = DateTimeOffset.Now;
        cache.Store("pw", Account, "edeskA", 5, now);
        Assert.Equal("pw", cache.PassphraseFor(Account, "edeskA", now));
        Assert.Equal(now.AddSeconds(300), cache.ExpiryFor(Account, now));
        // Five minutes on, it is gone.
        Assert.Null(cache.PassphraseFor(Account, "edeskA", now.AddSeconds(301)));
        Assert.True(cache.IsEmpty);
        // Another key under the same account drops the entry rather than answering with it.
        cache.Store("pw", Account, "edeskA", 5, now);
        Assert.True(cache.PassphraseFor(Account, "edeskB", now) is null && cache.IsEmpty);
        // Zero minutes or an empty password: nothing kept.
        cache.Store("pw", Account, "edeskA", 0, now);
        cache.Store("", Account, "edeskA", 5, now);
        Assert.True(cache.IsEmpty);
        cache.Store("pw", Account, "edeskA", 5, now);
        cache.ForgetAll();
        Assert.True(cache.IsEmpty);
    }

    private static (WalletViewModel Model, Wallet Wallet) MakeModel(int minutes)
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(new Wallet("Vault", Account, keyKind: KeyKind.Encrypted), "edeskSAMPLE");
        var model = new WalletViewModel(chain: new MockChainService(), walletStore: store, stateStore: new InMemoryAppStateStore(), passwordCacheMinutes: () => minutes);
        return (model, model.Wallets[0]);
    }

    /// <summary>The check runs in the background (the bridge decrypts); wait for it a little.</summary>
    private static async Task Settle(WalletViewModel model, Wallet wallet)
    {
        for (var i = 0; i < 100 && model.NeedsPassphraseFor(wallet); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ARightPasswordIsRememberedAndUsedByTheNextOperation()
    {
        var (model, wallet) = MakeModel(10);
        Assert.True(model.NeedsPassphraseFor(wallet));
        _ = model.SigningKeyFor(wallet, "correct horse");
        await Settle(model, wallet);
        Assert.True(!model.NeedsPassphraseFor(wallet) && model.RememberedPassphraseExpiryFor(wallet) is not null);
        var used = Assert.IsType<SigningKey.Secret>(model.SigningKeyFor(wallet, null));
        Assert.Equal("correct horse", used.Passphrase);
        // A real operation with no password typed (the mock refuses any other password).
        var request = new TokenTransferRequest(new Address("tz1dCaMnnMJk76UodjewCK67ABiXWjcKj73N"), [new TokenTransfer("KT1RJ6PbjHpwc3M5rw5s2Nbmefwbuwbdxton", "1", "1")]);
        var approved = await model.EstimateTokenTransfer(request, 1);
        await model.TransferTokens(request, 1, approved, null);
        // Forget brings the question back.
        model.ForgetRememberedPassphrases();
        Assert.True(model.NeedsPassphraseFor(wallet));
    }

    [Fact]
    public async Task AWrongPasswordOrZeroMinutesKeepsNothing()
    {
        var (model, wallet) = MakeModel(10);
        _ = model.SigningKeyFor(wallet, "wrong");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.True(model.NeedsPassphraseFor(wallet));
        var (off, offWallet) = MakeModel(0);
        _ = off.SigningKeyFor(offWallet, "correct horse");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.True(off.NeedsPassphraseFor(offWallet));
        // A clear key never needs one.
        Assert.False(model.NeedsPassphraseFor(new Wallet("c", Account, keyKind: KeyKind.Unencrypted)));
    }
}
