using System.Text.Json;
using Xunit;

public class StatsViewTests
{
    // a fixed zone (UTC+1), so the tests do not depend on the machine they run on
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+1", TimeSpan.FromHours(1), "test+1", "test+1");
    private static readonly DateOnly Today = new(2026, 12, 19);   // a Saturday; its week starts Monday 2026-12-14 (ISO week 51)

    private static MailRow Add(TempDb t, string id, string utc, string direction = "received") =>
        t.Add(id, "c-" + id, direction, direction == "sent" ? TestData.JaneFrom : "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "S", "B", utc);

    private static void CountedDays(TempDb t, params (string Day, string Group, int N)[] rows) =>
        t.Db.ReplaceMailCounts(rows.Select(r => new MailCountDay(DateOnly.Parse(r.Day), r.Group, r.N)),
            new MailCountsMeta { At = "2026-12-19T20:00:00Z", Groups = MailGroups.All(inboxRead: true, sentRead: true, archiveRead: true) });

    // ---- per day: what VERA stored

    [Fact]
    public void ADayIsALocalDay_NotAUtcDay()
    {
        using var t = new TempDb();
        Add(t, "a", "2026-12-18T22:30:00Z");   // 23:30 local on the 18th
        Add(t, "b", "2026-12-18T23:30:00Z");   // 00:30 local on the 19th: belongs to the 19th although UTC says the 18th
        Add(t, "c", "2026-12-19T09:00:00Z");

        var days = StatsView.Build(t.Db, Today, 3, Zone, false).Days;
        Assert.Equal(["2026-12-17", "2026-12-18", "2026-12-19"], days.Select(d => d.Day));
        Assert.Equal([0, 1, 2], days.Select(d => d.Total));
    }

    [Fact]
    public void EachDayShowsWhatCameAndWhatWasSent_AndWhatBecameOfIt()
    {
        using var t = new TempDb();
        var model = Add(t, "m1", "2026-12-19T08:00:00Z");
        var rule = Add(t, "m2", "2026-12-19T08:05:00Z");
        Add(t, "m3", "2026-12-19T08:10:00Z");                 // not analyzed yet
        var mine = Add(t, "m4", "2026-12-19T08:15:00Z", "sent");
        foreach (var m in new[] { model, mine }) t.Db.SaveAnalysis(m, TestData.Analysis(), "t1", []);
        t.Db.SaveAnalysis(rule, TestData.Analysis(), "t1", []);
        t.Db.MarkRule(rule.Id, 1);

        var today = StatsView.Build(t.Db, Today, 1, Zone, false).Days.Single();
        Assert.Equal((3, 1, 4), (today.Received, today.Sent, today.Total));
        Assert.Equal((2, 1, 1), (today.ByModel, today.ByRule, today.Open));   // two by the model, one by a fast rule, one still waiting
    }

    [Fact]
    public void DaysWithoutMailAreThereWithZero_AndMailsOutsideTheWindowAreLeftOut()
    {
        using var t = new TempDb();
        Add(t, "old", "2026-12-01T09:00:00Z");
        var view = StatsView.Build(t.Db, Today, 5, Zone, false);
        Assert.Equal(5, view.Days.Count);
        Assert.All(view.Days, d => Assert.Equal(0, d.Total));
    }

    // ---- per week: what Outlook holds

    [Fact]
    public void TheWeeksRunMondayToSunday_TheCurrentOneIsPartial()
    {
        using var t = new TempDb();
        CountedDays(t,
            ("2026-12-13", MailGroups.Inbox, 4),    // Sunday of the week before
            ("2026-12-14", MailGroups.Inbox, 10),   // Monday: the current week
            ("2026-12-19", MailGroups.Sent, 3));    // Saturday (today)

        var weeks = StatsView.Build(t.Db, Today, 1, Zone, false).Weeks;
        Assert.Equal(MailStatsService.Weeks, weeks.Count);
        Assert.Equal("2026-12-14", weeks[^1].Start);
        Assert.Equal((51, 2026, true), (weeks[^1].Week, weeks[^1].Year, weeks[^1].Partial));
        Assert.Equal((10, 3, 13), (weeks[^1].ByGroup[MailGroups.Inbox], weeks[^1].ByGroup[MailGroups.Sent], weeks[^1].Total));
        Assert.Equal(4, weeks[^2].Total);                    // the Sunday belongs to the week before
        Assert.False(weeks[^2].Partial);
        Assert.Equal(weeks.Select(w => w.Start).OrderBy(x => x), weeks.Select(w => w.Start));   // oldest first
        Assert.Equal(26, weeks.Select(w => w.Start).Distinct().Count());
    }

    [Fact]
    public void AMailInTheArchiveStillCounts_ItDoesNotVanishFromItsWeek()
    {
        using var t = new TempDb();
        // the same week, the same mails: some still in the Inbox, some moved to the Archive, some to the Online Archive
        CountedDays(t,
            ("2026-10-06", MailGroups.Inbox, 2), ("2026-10-06", MailGroups.Archive, 30), ("2026-10-07", MailGroups.OnlineArchive, 15), ("2026-10-08", MailGroups.Other, 4));

        var week = StatsView.Build(t.Db, Today, 1, Zone, false).Weeks.Single(w => w.Start == "2026-10-05");
        Assert.Equal(51, week.Total);                       // everything, wherever it lies now
        Assert.Equal(32, week.ReadByVera);                  // Inbox + Archive: what VERA reads
        Assert.Equal(15, week.ByGroup[MailGroups.OnlineArchive]);
    }

    [Fact]
    public void WhatOutlookHoldsOnADayCountsOnlyTheFoldersVeraReads()
    {
        using var t = new TempDb();
        CountedDays(t, ("2026-12-19", MailGroups.Inbox, 6), ("2026-12-19", MailGroups.Sent, 2), ("2026-12-19", MailGroups.OnlineArchive, 9), ("2026-12-19", MailGroups.Other, 5));
        Assert.Equal(8, StatsView.Build(t.Db, Today, 1, Zone, false).Days.Single().InOutlook);   // 6 + 2, not the Online Archive or the other folders
    }

    [Fact]
    public void BeforeTheFirstCountThereAreNoNumbersAndNoOutlookColumn()
    {
        using var t = new TempDb();
        var view = StatsView.Build(t.Db, Today, 3, Zone, false);
        Assert.False(view.HasCounts);
        Assert.All(view.Days, d => Assert.Null(d.InOutlook));
        Assert.All(view.Weeks, w => Assert.Equal(0, w.Total));
        Assert.Equal(5, view.Groups.Count);                  // the kinds are known, so the page can draw its frame
    }

    [Fact]
    public void ANewCountReplacesTheOldOneCompletely()
    {
        using var t = new TempDb();
        CountedDays(t, ("2026-12-18", MailGroups.Inbox, 5));
        CountedDays(t, ("2026-12-19", MailGroups.Sent, 2));
        var rows = t.Db.MailCountRows();
        Assert.Single(rows);
        Assert.Equal(("2026-12-19", MailGroups.Sent, 2), (rows[0].Day, rows[0].Grp, rows[0].N));
    }

    // ---- the sample source counts too

    [Fact]
    public async Task TheSampleSourceCountsReceivedAsInboxAndSentAsSent()
    {
        var path = Path.Combine(Path.GetTempPath(), "vera-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new List<SourceMail>
            {
                new("1", "c1", "2026-12-18T10:00:00Z", "A <a@example.com>", "S", "B", Direction: "received"),
                new("2", "c1", "2026-12-18T11:00:00Z", "A <a@example.com>", "S", "B", Direction: "received"),
                new("3", "c1", "2026-12-18T12:00:00Z", "J <j@example.com>", "S", "B", Direction: "sent"),
                new("4", "c2", "2026-01-01T12:00:00Z", "A <a@example.com>", "S", "B", Direction: "received"),   // outside the range
            }));
            var counts = await new JsonFileMailSource(path).CountAsync(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));
            Assert.Equal(3, counts.Days.Sum(d => d.Count));
            Assert.Equal(2, counts.Days.Single(d => d.Group == MailGroups.Inbox).Count);
            Assert.Equal(1, counts.Days.Single(d => d.Group == MailGroups.Sent).Count);
            Assert.Equal(5, counts.Groups.Count);
        }
        finally { File.Delete(path); }
    }

    // ---- the counting service

    private sealed class FakeSource(Func<Task<MailCounts>> count) : IMailSource
    {
        public Task<List<SourceMail>> GetMailsAsync(int? daysBack = null) => Task.FromResult(new List<SourceMail>());
        public Task<MailCounts> CountAsync(DateOnly from, DateOnly to) => count();
    }

    private static async Task WaitUntilDone(MailStatsService service)
    {
        for (var i = 0; i < 200 && service.Running; i++) await Task.Delay(25);
        Assert.False(service.Running, "the count did not finish");
    }

    [Fact]
    public async Task ACountIsWrittenWithItsMeta_AndOnlyOneRunsAtATime()
    {
        using var t = new TempDb();
        var gate = new TaskCompletionSource<MailCounts>();
        var service = new MailStatsService(t.Db, new FakeSource(() => gate.Task), true, Microsoft.Extensions.Logging.Abstractions.NullLogger<MailStatsService>.Instance);

        Assert.True(service.Start());
        Assert.True(service.Running);
        Assert.False(service.Start());                       // a second count while one runs: refused, not queued

        gate.SetResult(new MailCounts(MailGroups.All(), [new MailCountDay(new DateOnly(2026, 12, 18), MailGroups.Inbox, 7)], ["Koordination: 0x80040119"]));
        await WaitUntilDone(service);

        var meta = t.Db.LoadMailCountsMeta();
        Assert.NotNull(meta.At);
        Assert.Equal((7, "Outlook", null), (meta.Mails, meta.Source, meta.Error));
        Assert.Equal(["Koordination: 0x80040119"], meta.Problems);
        Assert.Single(t.Db.MailCountRows());
        Assert.True(service.Start());                        // free again afterwards
        gate.TrySetResult(null!);
        await WaitUntilDone(service);
    }

    [Fact]
    public async Task AFailedCountKeepsTheLastGoodNumbers_AndSaysSo()
    {
        using var t = new TempDb();
        CountedDays(t, ("2026-12-18", MailGroups.Inbox, 5));
        var service = new MailStatsService(t.Db, new FakeSource(() => throw new InvalidOperationException("Outlook is not running")), true,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MailStatsService>.Instance);

        Assert.True(service.Start());
        await WaitUntilDone(service);

        var meta = t.Db.LoadMailCountsMeta();
        Assert.Equal("Outlook is not running", meta.Error);
        Assert.NotNull(meta.ErrorAt);
        Assert.Equal("2026-12-19T20:00:00Z", meta.At);        // the time of the count before: the numbers are from then
        Assert.Equal(5, t.Db.MailCountRows().Single().N);     // and they are still there
    }

    [Theory]
    [InlineData("2026-12-14", "2026-12-14")]   // a Monday is its own Monday
    [InlineData("2026-12-19", "2026-12-14")]   // Saturday
    [InlineData("2026-12-20", "2026-12-14")]   // Sunday still belongs to the week that began on the 14th
    [InlineData("2026-12-21", "2026-12-21")]
    public void MondayOf(string day, string monday) => Assert.Equal(DateOnly.Parse(monday), MailStatsService.MondayOf(DateOnly.Parse(day)));
}
