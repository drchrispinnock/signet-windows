using System.Globalization;

namespace Signet.Models;

/// <summary>
/// When to remind the user that a Tezos Domains name they own is about to expire: 2 months,
/// 1 month, 2 weeks and 1 week before, then every day for the last 6 days and on the day
/// itself, each at 9:00 local time. Pure and platform-free, so the Windows and GTK versions
/// can follow the same rules: at startup and once a day while running, <c>Plan</c> says which
/// reminder is due and not yet shown (only the latest, so a week away gives one notice, not a
/// backlog), and <c>IsDueSoon</c> which names the dashboard lists. Upstream's <c>Calendar</c> is a
/// time zone here (the local one by default).
/// </summary>
public static class DomainReminders
{
    public enum Unit { Month, Day }

    /// <summary>How far before the expiry a reminder comes, and how it is said.</summary>
    public sealed record Lead(string Id, Unit Component, int Value, string Phrase);

    public static readonly IReadOnlyList<Lead> Leads =
    [
        new("2mo", Unit.Month, 2, "in 2 months"),
        new("1mo", Unit.Month, 1, "in 1 month"),
        new("2w", Unit.Day, 14, "in 2 weeks"),
        new("1w", Unit.Day, 7, "in 1 week"),
        .. Enumerable.Range(2, 5).Reverse().Select(n => new Lead($"{n}d", Unit.Day, n, $"in {n} days")),
        new("1d", Unit.Day, 1, "tomorrow"),
        new("0d", Unit.Day, 0, "today"),
    ];

    /// <summary>One reminder: which name, which lead, when it is due and what it says.</summary>
    public sealed record Reminder(string Name, DateTimeOffset Expires, Lead Lead, DateTimeOffset Due)
    {
        /// <summary>Stable across scans while the expiry stays the same; a renewal gives new ones.</summary>
        public string Id => $"domain-expiry|{Name}|{Expires.ToUnixTimeSeconds()}|{Lead.Id}";
        public string Title => $"{Name} expires {Lead.Phrase}";

        public string Body(string owner) =>
            $"Your Tezos Domains name {Name}, held by {owner}, expires on {Expires.LocalDateTime.ToString("D", CultureInfo.CurrentCulture)}. Renew it on Tezos Domains to keep it.";
    }

    private static DateTimeOffset AtLocal(DateTime local, TimeZoneInfo zone) =>
        new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone.GetUtcOffset(local));

    private static DateTime LocalDay(DateTimeOffset moment, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(moment, zone).Date;

    /// <summary>Every reminder for a name expiring at <c>expires</c>, in date order.</summary>
    public static IReadOnlyList<Reminder> Reminders(string name, DateTimeOffset expires, TimeZoneInfo? zone = null, int hour = 9)
    {
        zone ??= TimeZoneInfo.Local;
        var day = LocalDay(expires, zone);
        return Leads.Select(lead =>
            {
                var date = lead.Component == Unit.Month ? day.AddMonths(-lead.Value) : day.AddDays(-lead.Value);
                var due = AtLocal(date.AddHours(hour), zone);
                // A name that expires before 9:00 on its last day is reminded at midnight that day.
                if (lead.Value == 0 && due > expires) due = AtLocal(day, zone);
                return new Reminder(name, expires, lead, due);
            })
            .OrderBy(r => r.Due)
            .ToList();
    }

    /// <summary>
    /// Whether <c>expires</c> is close enough to be mentioned: its first reminder (2 months before)
    /// has come and it has not expired.
    /// </summary>
    public static bool IsDueSoon(DateTimeOffset expires, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        expires > now && Reminders("", expires, zone).FirstOrDefault() is { } first && first.Due <= now;

    /// <summary>"in 12 days", "tomorrow", "today", counted in calendar days.</summary>
    public static string Phrase(DateTimeOffset expires, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var days = (LocalDay(expires, zone) - LocalDay(now, zone)).Days;
        return days switch
        {
            < 1 => "today",
            1 => "tomorrow",
            _ => $"in {days} days",
        };
    }

    /// <summary>
    /// What to do now for the names: the reminders still to come (earliest first, at most
    /// <c>limit</c>; Signet does not schedule them, but a platform that can might), and the latest
    /// one already due but not yet shown (to show at once, so a name first seen a few days before
    /// it expires is still mentioned). Expired names give nothing.
    /// </summary>
    public static (IReadOnlyList<Reminder> Upcoming, IReadOnlyList<Reminder> Overdue) Plan(
        IEnumerable<(string Name, DateTimeOffset Expires)> names, IReadOnlySet<string> shown, DateTimeOffset now, TimeZoneInfo? zone = null, int limit = 60)
    {
        var upcoming = new List<Reminder>();
        var overdue = new List<Reminder>();
        foreach (var (name, expires) in names)
        {
            if (expires <= now) continue;
            var all = Reminders(name, expires, zone);
            upcoming.AddRange(all.Where(r => r.Due > now));
            if (all.LastOrDefault(r => r.Due <= now) is { } latest && !shown.Contains(latest.Id)) overdue.Add(latest);
        }
        return (upcoming.OrderBy(r => r.Due).Take(limit).ToList(), overdue);
    }
}
