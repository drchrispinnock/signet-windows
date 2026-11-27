using System.Globalization;
using Signet.Models;

namespace Signet.Services;

/// <summary>
/// Settings › Notifications: whether Signet reminds the user before a Tezos Domains name one
/// of their accounts owns expires. On by default; in UserDefaults.
/// </summary>
public static class DomainReminderSettings
{
    public const string Key = "domainExpiryReminders";
    public const string ShownKey = "domainExpiryRemindersShown";

    public static bool IsOn(UserDefaults? defaults = null)
    {
        defaults ??= UserDefaults.Standard;
        return defaults.Object(Key) is null || defaults.Bool(Key);
    }
}

/// <summary>
/// Shows <c>DomainReminders</c> inside Signet. Signet checks at launch and once a day while it runs
/// (the app); a reminder that is due for a name and has not been shown yet goes up as an alert
/// on the main window, once, with Renew (opens the name on Tezos Domains) and OK. Nothing is
/// scheduled and no system notification is used, so every platform behaves the same and no
/// permission is asked for. The dashboard lists the names due soon besides.
/// Windows: the rules, the shown-ids store and the alert's wording are here in Core; the app's
/// <c>DomainReminderAlerts</c> puts the alert up once no other dialog is open.
/// </summary>
public sealed class DomainReminderService(UserDefaults? defaults = null)
{
    /// <summary>One name to remind about: what it is called, when it expires, and whose it is.</summary>
    public sealed record OwnedName(string Name, DateTimeOffset Expires, string Owner)
    {
        public string Id => Name;
    }

    /// <summary>What an alert says: its title, its text, its first button and where that button goes.</summary>
    public sealed record AlertContent(string Title, string Message, string ActionTitle, Uri? Url);

    private UserDefaults Defaults => defaults ?? UserDefaults.Standard;

    /// <summary>The reminders now due for <c>names</c> and not shown before (the latest one per name).</summary>
    public IReadOnlyList<DomainReminders.Reminder> Due(IReadOnlyList<OwnedName> names, DateTimeOffset? now = null, TimeZoneInfo? zone = null)
    {
        if (!DomainReminderSettings.IsOn(Defaults) || names.Count == 0) return [];
        var shown = (Defaults.StringArray(DomainReminderSettings.ShownKey) ?? []).ToHashSet(StringComparer.Ordinal);
        return DomainReminders.Plan(names.Select(n => (n.Name, n.Expires)), shown, now ?? DateTimeOffset.Now, zone).Overdue;
    }

    /// <summary>Records <c>reminders</c> as shown, keeping the record to names still owned.</summary>
    public void MarkShown(IReadOnlyList<DomainReminders.Reminder> reminders, IReadOnlyList<OwnedName> owned)
    {
        var shown = (Defaults.StringArray(DomainReminderSettings.ShownKey) ?? []).ToHashSet(StringComparer.Ordinal);
        shown.UnionWith(reminders.Select(r => r.Id));
        var live = owned.Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
        var kept = shown.Where(id => live.Any(name => id.StartsWith($"domain-expiry|{name}|", StringComparison.Ordinal)))
                        .Order(StringComparer.Ordinal).ToList();
        Defaults.Set(DomainReminderSettings.ShownKey, kept.Skip(Math.Max(0, kept.Count - 500)));
    }

    /// <summary>The reminder a test shows: the next one for the soonest-expiring name, or null with no live name.</summary>
    public static (DomainReminders.Reminder Reminder, OwnedName Name)? TestReminder(IReadOnlyList<OwnedName> names, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        if (names.Where(n => n.Expires > at).MinBy(n => n.Expires) is not { } soonest) return null;
        var all = DomainReminders.Reminders(soonest.Name, soonest.Expires);
        var reminder = all.FirstOrDefault(r => r.Due > at) ?? all.LastOrDefault();
        return reminder is null ? null : (reminder, soonest);
    }

    /// <summary>The alert for <c>reminders</c>: one name with Renew…, or several with Open Tezos Domains.</summary>
    public static AlertContent Alert(IReadOnlyList<DomainReminders.Reminder> reminders, IReadOnlyList<OwnedName> names)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names) owners.TryAdd(name.Name, name.Owner);
        if (reminders.Count == 1)
        {
            var reminder = reminders[0];
            return new AlertContent(reminder.Title, reminder.Body(owners.GetValueOrDefault(reminder.Name, "")), "Renew…",
                                    Uri.TryCreate($"https://app.tezos.domains/domain/{reminder.Name}", UriKind.Absolute, out var url) ? url : null);
        }
        var sorted = reminders.OrderBy(r => r.Expires).ToList();
        var lines = sorted.Select(r =>
            $"{r.Name} expires {r.Lead.Phrase} ({r.Expires.LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentCulture)}, {owners.GetValueOrDefault(r.Name, "")})");
        return new AlertContent($"{sorted.Count} of your Tezos Domains names expire soon",
                                string.Join("\n", lines) + "\n\nRenew them on Tezos Domains to keep them.",
                                "Open Tezos Domains", new Uri("https://app.tezos.domains/"));
    }
}
