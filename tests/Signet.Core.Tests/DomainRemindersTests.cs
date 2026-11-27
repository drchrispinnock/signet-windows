using System.Globalization;
using Signet.Models;
using Signet.Services;

namespace Signet.Tests;

/// <summary>
/// Domain expiry reminders: 2 months, 1 month, 2 weeks, 1 week, then daily for the last six
/// days and on the day, at 9:00; the latest one already due is shown once (as an alert in the
/// app), expired names give nothing.
/// </summary>
public class DomainRemindersTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static DateTimeOffset Date(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset Expires = Date("2027-11-26T22:33:52Z");
    private static DateTime Local(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, London).DateTime;

    [Fact]
    public void TheScheduleIsTheAgreedOne()
    {
        var all = DomainReminders.Reminders("mytestdomain.tez", Expires, London);
        var days = all.Select(r => Local(r.Due)).ToList();
        Assert.Equal(["2mo", "1mo", "2w", "1w", "6d", "5d", "4d", "3d", "2d", "1d", "0d"], all.Select(r => r.Lead.Id));
        Assert.Equal([26, 26, 12, 19, 20, 21, 22, 23, 24, 25, 26], days.Select(d => d.Day));
        Assert.Equal([9, 10, 11, 11, 11, 11, 11, 11, 11, 11, 11], days.Select(d => d.Month));
        Assert.All(days, d => Assert.Equal(9, d.Hour));
        Assert.True(all[2].Title == "mytestdomain.tez expires in 2 weeks" && all[9].Title == "mytestdomain.tez expires tomorrow");
        Assert.Equal("mytestdomain.tez expires today", all[^1].Title);
        // A name that runs out before 9:00 on its last day is reminded at midnight that day.
        var early = DomainReminders.Reminders("x.tez", Date("2027-11-26T06:00:00Z"), London);
        Assert.Equal(0, Local(early[^1].Due).Hour);
    }

    [Fact]
    public void ThePlanSchedulesWhatIsComingAndShowsWhatIsDueOnce()
    {
        (string, DateTimeOffset)[] names = [("mytestdomain.tez", Expires)];
        // Five days before: the 6-day reminder is due, 5d and the rest are still to come.
        var now = Date("2027-11-21T12:00:00Z");
        var plan = DomainReminders.Plan(names, new HashSet<string>(), now, London);
        Assert.Equal(["5d"], plan.Overdue.Select(r => r.Lead.Id));
        Assert.Equal(["4d", "3d", "2d", "1d", "0d"], plan.Upcoming.Select(r => r.Lead.Id));
        // Once shown, it is not shown again.
        Assert.Empty(DomainReminders.Plan(names, new HashSet<string> { plan.Overdue[0].Id }, now, London).Overdue);
        // A renewal gives new reminders (the id carries the expiry).
        var renewed = DomainReminders.Reminders("mytestdomain.tez", Date("2028-11-26T22:33:52Z"), London);
        Assert.DoesNotContain(plan.Overdue[0].Id, renewed.Select(r => r.Id));
        // Expired: nothing. Far off: nothing due yet, everything to come.
        var expired = DomainReminders.Plan(names, new HashSet<string>(), Date("2027-12-01T00:00:00Z"), London);
        Assert.True(expired.Upcoming.Count == 0 && expired.Overdue.Count == 0);
        var early = DomainReminders.Plan(names, new HashSet<string>(), Date("2027-01-01T00:00:00Z"), London);
        Assert.True(early.Overdue.Count == 0 && early.Upcoming.Count == 11);
    }

    [Fact]
    public void TheDashboardListsNamesWithinTwoMonths()
    {
        Assert.False(DomainReminders.IsDueSoon(Expires, Date("2027-09-25T12:00:00Z"), London));
        Assert.True(DomainReminders.IsDueSoon(Expires, Date("2027-09-26T10:00:00Z"), London));
        Assert.False(DomainReminders.IsDueSoon(Expires, Date("2027-11-27T00:00:00Z"), London));
        Assert.Equal("in 12 days", DomainReminders.Phrase(Expires, Date("2027-11-14T08:00:00Z"), London));
        Assert.Equal("tomorrow", DomainReminders.Phrase(Expires, Date("2027-11-25T23:00:00Z"), London));
        Assert.Equal("today", DomainReminders.Phrase(Expires, Date("2027-11-26T08:00:00Z"), London));
    }

    [Fact]
    public void AtMostTheLimitIsScheduledEarliestFirst()
    {
        var names = Enumerable.Range(0, 10).Select(i => ($"n{i}.tez", Date("2027-11-26T22:33:52Z").AddDays(i)));
        var plan = DomainReminders.Plan(names, new HashSet<string>(), Date("2027-01-01T00:00:00Z"), London, limit: 60);
        Assert.Equal(60, plan.Upcoming.Count);
        Assert.True(plan.Upcoming.Zip(plan.Upcoming.Skip(1)).All(pair => pair.First.Due <= pair.Second.Due));
    }

    /// <summary>
    /// The service hands back what is due once; after it is marked shown, nothing until the next
    /// reminder, and names no longer owned drop out of the record. Off means nothing at all.
    /// </summary>
    [Fact]
    public void DueRemindersAreShownOnce()
    {
        var defaults = UserDefaults.Temporary();
        var service = new DomainReminderService(defaults);
        DomainReminderService.OwnedName[] names =
        [
            new("a.tez", Expires, "Main"),
            new("b.tez", Expires.AddDays(400), "Main"),
        ];
        var now = Date("2027-11-21T12:00:00Z");
        var due = service.Due(names, now, London);
        Assert.Equal(["a.tez"], due.Select(r => r.Name));
        service.MarkShown(due, names);
        Assert.Empty(service.Due(names, now, London));
        Assert.Single(service.Due(names, now.AddDays(1), London));
        service.MarkShown(due, [names[1]]);
        Assert.Equal([], defaults.StringArray(DomainReminderSettings.ShownKey));
        defaults.Set(DomainReminderSettings.Key, false);
        Assert.Empty(service.Due(names, now.AddDays(1), London));
    }
}

/// <summary>
/// Tezos Domains refuses tz5 and tz6 addresses outright; Signet does not ask about them, so one
/// such account never breaks the reminders, the Domains tab or the dashboard's name.
/// </summary>
public class TezosDomainsAddressTests
{
    [Fact]
    public async Task OnlyAddressesTezosDomainsKnowsAreAsked()
    {
        Assert.True(TezosDomainsService.Supports(new Address("tz1dCaMnnMJk76UodjewCK67ABiXWjcKj73N")));
        Assert.True(TezosDomainsService.Supports(new Address("tz4E128TU3t1TdLCJEY4oHg8gZzZNoNBknwh")));
        Assert.True(TezosDomainsService.Supports(new Address("KT1RJ6PbjHpwc3M5rw5s2Nbmefwbuwbdxton")));
        var tz5 = new Address("tz5gPthTHipBCx3PBp1asAzdCEJfDFLRPeBS");
        Assert.False(TezosDomainsService.Supports(tz5));
        // Answered without a request (the endpoint does not exist).
        var service = new TezosDomainsService(new Uri("https://offline.invalid/graphql"));
        Assert.Empty(await service.Domains(tz5));
        Assert.Null(await service.ReverseName(tz5));
    }
}
