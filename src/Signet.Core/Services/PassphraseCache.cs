using System.Security.Cryptography;
using System.Text;
using Signet.Models;

namespace Signet.Services;

/// <summary>
/// Settings › Passwords: how many minutes (0 to 60) a wallet password, once typed and found to
/// open the key, is remembered. 0 (the default) remembers nothing, as before. In UserDefaults;
/// the test host shares the app's preferences, so under it the stored value is ignored.
/// </summary>
public static class PasswordCacheSettings
{
    public const string Key = "passwordCacheMinutes";
    public const int MinMinutes = 0;
    public const int MaxMinutes = 60;

    public static int Minutes(UserDefaults? defaults = null)
    {
        if (defaults is null && UserDefaults.IsTestHost) return 0;
        return Math.Clamp((defaults ?? UserDefaults.Standard).Integer(Key), MinMinutes, MaxMinutes);
    }
}

/// <summary>
/// Wallet passwords remembered for a few minutes so they need not be typed for every
/// operation. Memory only: each password sits in a pinned buffer (<c>SessionSecret</c>) that is
/// wiped when it expires, is forgotten, or the cache goes away; nothing is written anywhere. An
/// entry belongs to one account and to the exact encrypted key it opened (a SHA-256 of it), so
/// a key changed on disk is never handed a password that was right for the old one. The time
/// is fixed from when the password was typed: using it does not extend it.
/// </summary>
public sealed class PassphraseCache
{
    private sealed record Entry(SessionSecret Secret, string KeyDigest, DateTimeOffset Expires);

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = [];
    /// <summary>Called whenever an entry appears or goes, so views can redraw their password fields.</summary>
    public Action? OnChange { get; set; }

    public static string Digest(string encryptedKey) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(encryptedKey)));

    /// <summary>When the account's remembered password expires, or null when there is none.</summary>
    public DateTimeOffset? ExpiryFor(Address address, DateTimeOffset? now = null)
    {
        Entry? entry;
        lock (gate) entries.TryGetValue(address.Value, out entry);
        if (entry is null) return null;
        if (entry.Expires <= (now ?? DateTimeOffset.Now)) { Forget(address); return null; }
        return entry.Expires;
    }

    /// <summary>
    /// The remembered password, only for the encrypted key it was found to open. A different
    /// key drops the entry and answers null.
    /// </summary>
    public string? PassphraseFor(Address address, string encryptedKey, DateTimeOffset? now = null)
    {
        Entry? entry;
        lock (gate) entries.TryGetValue(address.Value, out entry);
        if (entry is null) return null;
        if (entry.Expires <= (now ?? DateTimeOffset.Now) || entry.KeyDigest != Digest(encryptedKey)) { Forget(address); return null; }
        return entry.Secret.Value;
    }

    /// <summary>Remembers <c>passphrase</c> for <c>minutes</c> from now (nothing for 0) and wipes it when they are up.</summary>
    public void Store(string passphrase, Address address, string encryptedKey, int minutes, DateTimeOffset? now = null)
    {
        if (minutes <= 0 || passphrase.Length == 0) return;
        var expires = (now ?? DateTimeOffset.Now).AddMinutes(minutes);
        lock (gate)
        {
            if (entries.TryGetValue(address.Value, out var old)) old.Secret.Wipe();
            entries[address.Value] = new Entry(new SessionSecret(passphrase), Digest(encryptedKey), expires);
        }
        OnChange?.Invoke();
        var wait = expires - DateTimeOffset.Now + TimeSpan.FromSeconds(0.5);
        var context = SynchronizationContext.Current;
        _ = Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero).ContinueWith(_ =>
        {
            if (context is null) PurgeExpired();
            else context.Post(_ => PurgeExpired(), null);
        }, TaskScheduler.Default);
    }

    public void Forget(Address address)
    {
        Entry? entry;
        lock (gate)
        {
            if (!entries.Remove(address.Value, out entry)) return;
        }
        entry.Secret.Wipe();
        OnChange?.Invoke();
    }

    public void ForgetAll()
    {
        List<Entry> wiped;
        lock (gate)
        {
            if (entries.Count == 0) return;
            wiped = [.. entries.Values];
            entries.Clear();
        }
        foreach (var entry in wiped) entry.Secret.Wipe();
        OnChange?.Invoke();
    }

    public void PurgeExpired(DateTimeOffset? now = null)
    {
        List<string> expired;
        lock (gate) expired = entries.Where(e => e.Value.Expires <= (now ?? DateTimeOffset.Now)).Select(e => e.Key).ToList();
        foreach (var address in expired) Forget(new Address(address));
    }

    public bool IsEmpty
    {
        get { lock (gate) return entries.Count == 0; }
    }
}
