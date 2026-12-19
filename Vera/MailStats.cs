using System.Globalization;

/// <summary>When the mail counts were made and what they cover. Kept with the counts (see <see cref="Db.ReplaceMailCounts"/>).</summary>
public class MailCountsMeta
{
    public string? At { get; set; }                    // UTC, when the counts were written; null = never counted
    public double Seconds { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public int Mails { get; set; }
    public string Source { get; set; } = "";
    public List<MailCountGroup> Groups { get; set; } = [];
    public List<string> Problems { get; set; } = [];   // folders that could not be counted
    public string? Error { get; set; }                 // the last attempt failed; the numbers are from an earlier one
    public string? ErrorAt { get; set; }
}

/// <summary>One day's count of one kind of folder (a row of the table that keeps the counts).</summary>
public class MailCountRow
{
    public string Day { get; set; } = "";
    public string Grp { get; set; } = "";
    public int N { get; set; }
}

/// <summary>What the statistics need of a mail VERA has read: when, which direction, what became of it. No text.</summary>
public class MailStatRow
{
    public string ReceivedAt { get; set; } = "";
    public string Direction { get; set; } = "received";
    public string Status { get; set; } = "new";
    public long? RuleId { get; set; }
}

/// <summary>
/// Counts the mails of the mailbox for the statistics (Settings of the mailbox are not touched, no mail text is read) and keeps the result.
/// One count at a time; it runs in the background and the page watches it.
/// </summary>
public class MailStatsService(Db db, IMailSource source, bool realMailbox, ILogger<MailStatsService> log)
{
    public const int Weeks = 26;   // six months
    private int _running;

    public bool Running => Volatile.Read(ref _running) == 1;

    public static DateOnly MondayOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>From the Monday of the oldest week shown to today.</summary>
    public static (DateOnly First, DateOnly Last) Window(DateOnly today) => (MondayOf(today).AddDays(-7 * (Weeks - 1)), today);

    /// <summary>Starts a count; false = one is running already.</summary>
    public bool Start()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
        _ = Task.Run(RunAsync);
        return true;
    }

    private async Task RunAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var (first, last) = Window(DateOnly.FromDateTime(DateTime.Now));
            var counts = await source.CountAsync(first, last);
            db.ReplaceMailCounts(counts.Days, new MailCountsMeta
            {
                At = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), Seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
                From = first.ToString("yyyy-MM-dd"), To = last.ToString("yyyy-MM-dd"), Mails = counts.Days.Sum(d => d.Count),
                Source = realMailbox ? "Outlook" : "sample data", Groups = counts.Groups, Problems = counts.Problems
            });
            log.LogInformation("mail counts written: {Mails} mails, {Seconds:0.0} s", counts.Days.Sum(d => d.Count), clock.Elapsed.TotalSeconds);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "counting the mails failed");
            var meta = db.LoadMailCountsMeta();   // keep the numbers of the last good count, and say that the latest attempt failed
            meta.Error = e.Message;
            meta.ErrorAt = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            db.SaveMailCountsMeta(meta);
        }
        finally { Volatile.Write(ref _running, 0); }
    }
}

/// <summary>
/// The numbers behind the Statistics tab. Per day (the days VERA reads): what VERA has stored, and what became of it. Per week (six months):
/// what Outlook holds in all folders, counted by <see cref="MailStatsService"/>, because VERA itself only keeps the days it reads.
/// </summary>
public static class StatsView
{
    public record DayStat(string Day, int Received, int Sent, int Total, int ByModel, int ByRule, int Open, int? InOutlook);
    public record WeekStat(string Start, string End, int Week, int Year, Dictionary<string, int> ByGroup, int Total, int ReadByVera, bool Partial);
    public record Result(string Today, int WindowDays, List<DayStat> Days, List<WeekStat> Weeks, List<MailCountGroup> Groups, MailCountsMeta Counted, bool HasCounts, bool Running);

    /// <param name="windowDays">How many days VERA reads (the window of "Re-analyze all"), counting today.</param>
    /// <param name="zone">The time zone that decides which day a mail belongs to (the mails are stored in UTC).</param>
    public static Result Build(Db db, DateOnly today, int windowDays, TimeZoneInfo zone, bool running)
    {
        var meta = db.LoadMailCountsMeta();
        var hasCounts = meta.At is not null;
        var groups = meta.Groups.Count > 0 ? meta.Groups : MailGroups.All();
        var readKeys = groups.Where(g => g.ReadByVera).Select(g => g.Key).ToHashSet();
        var counted = db.MailCountRows()
            .GroupBy(r => r.Day).ToDictionary(g => g.Key, g => g.ToDictionary(x => x.Grp, x => x.N));
        int CountOf(DateOnly day, Func<string, bool> wanted) =>
            counted.TryGetValue(day.ToString("yyyy-MM-dd"), out var perGroup) ? perGroup.Where(kv => wanted(kv.Key)).Sum(kv => kv.Value) : 0;

        // ---- the days VERA reads, from what VERA stored
        var firstDay = today.AddDays(-(windowDays - 1));
        var sinceUtc = TimeZoneInfo.ConvertTimeToUtc(firstDay.AddDays(-1).ToDateTime(new TimeOnly(12, 0)), zone);
        var perDay = new Dictionary<DateOnly, (int Received, int Sent, int Model, int Rule, int Open)>();
        foreach (var m in db.MailsForStats(sinceUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)))
        {
            var utc = DateTime.Parse(m.ReceivedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));
            var c = perDay.GetValueOrDefault(day);
            perDay[day] = (c.Received + (m.Direction == "sent" ? 0 : 1), c.Sent + (m.Direction == "sent" ? 1 : 0),
                           c.Model + (m.Status == "analyzed" && m.RuleId is null ? 1 : 0), c.Rule + (m.RuleId is not null ? 1 : 0), c.Open + (m.Status == "analyzed" ? 0 : 1));
        }
        var days = Enumerable.Range(0, windowDays).Select(i => firstDay.AddDays(i)).Select(day =>
        {
            var c = perDay.GetValueOrDefault(day);
            return new DayStat(day.ToString("yyyy-MM-dd"), c.Received, c.Sent, c.Received + c.Sent, c.Model, c.Rule, c.Open,
                hasCounts ? CountOf(day, readKeys.Contains) : null);
        }).ToList();

        // ---- the weeks of six months, from what was counted in Outlook (Monday to Sunday; the current week is not over yet)
        var thisMonday = MailStatsService.MondayOf(today);
        var weeks = Enumerable.Range(0, MailStatsService.Weeks).Select(i => thisMonday.AddDays(-7 * (MailStatsService.Weeks - 1 - i))).Select(start =>
        {
            var last = start.AddDays(6);
            var byGroup = groups.ToDictionary(g => g.Key, g => Enumerable.Range(0, 7).Select(d => start.AddDays(d)).Where(d => d <= today).Sum(d => CountOf(d, k => k == g.Key)));
            return new WeekStat(start.ToString("yyyy-MM-dd"), last.ToString("yyyy-MM-dd"), ISOWeek.GetWeekOfYear(start.ToDateTime(TimeOnly.MinValue)),
                ISOWeek.GetYear(start.ToDateTime(TimeOnly.MinValue)), byGroup, byGroup.Values.Sum(), byGroup.Where(kv => readKeys.Contains(kv.Key)).Sum(kv => kv.Value), last > today);
        }).ToList();

        return new Result(today.ToString("yyyy-MM-dd"), windowDays, days, weeks, groups, meta, hasCounts, running);
    }
}
