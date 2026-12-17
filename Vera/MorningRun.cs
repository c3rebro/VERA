using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

/// <summary>
/// The morning run: once per day, after the configured time, as soon as the program is running (and, for the real mailbox, Outlook is
/// up and has settled): analyze the new mails, write the daily report (and last week's report on the first run of a new week).
///
/// It lives inside the program the owner starts with F5, so it does "catch-up": if the program starts after the configured time and today's
/// run is still missing, it runs right away. It is OFF until the owner switches it on, it never runs twice on one day (except to retry a
/// failed attempt, at most 3 times, 15 minutes apart), and it obeys the same consent gate as the buttons. It only reads and analyzes:
/// it never changes the mailbox and never sends anything.
/// </summary>
/// <summary>What a brief says, as lists of finding ids (the page and the draft look the rows up live, so their buttons and links work).</summary>
public record BriefDigest(string Since, int NewMails, List<long> NewFindings, List<long> Overdue, List<long> Soon,
    List<long> BackFromPark, List<long> WaitingLate);

public class MorningRun(
    Db db, Pipeline pipeline, OutlookActions actions, ConsentGate gate, InstanceLock instance, bool useOutlook, Dictionary<string, ModelPrice> prices,
    Func<string> baseUrl, ILogger<MorningRun> log) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan OutlookSettleTime = TimeSpan.FromSeconds(90);
    private const int MaxAttemptsPerDay = 3;

    private int _running;
    private volatile string _stage = "";

    public bool Running => Volatile.Read(ref _running) == 1;

    /// <summary>What the running run is doing right now, in words.</summary>
    public string Phase => !Running ? "" : _stage switch
    {
        "ingest" when pipeline.Progress.Total > 0 => $"Analyzing new mails ({pipeline.Progress.Done} of {pipeline.Progress.Total})...",
        "ingest" => "Reading Outlook...",
        "daily" => "Writing the daily report...",
        "weekly" => "Writing last week's report...",
        "draft" => "Leaving the brief as a draft in Outlook...",
        _ => "Working..."
    };

    // ------------------------------------------------------------------ when is a run due?

    private static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTime FromIso(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    /// <summary>Null when a run is due now; otherwise why not. Pure, so it can be reasoned about (and tested) without Outlook or a model.</summary>
    public static string? NotDueBecause(BriefSettings s, DateTime now, List<BriefRunRow> runsToday)
    {
        if (!s.Enabled) return "Switched off.";
        if (s.WorkdaysOnly && now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return "No run on weekends.";
        if (!TimeSpan.TryParse(s.Time, CultureInfo.InvariantCulture, out var at)) at = new TimeSpan(7, 30, 0);
        if (now.TimeOfDay < at) return $"Starts after {at:hh\\:mm}.";
        if (runsToday.Any(r => r.Status == "ok")) return "Done for today.";
        if (runsToday.Any(r => r.Status == "running")) return "Running.";
        if (runsToday.Count >= MaxAttemptsPerDay) return $"Stopped: {MaxAttemptsPerDay} attempts failed today (see the history).";
        var lastEnd = runsToday.Where(r => r.Finished is not null).Select(r => FromIso(r.Finished!)).DefaultIfEmpty(DateTime.MinValue).Max();
        if (lastEnd != DateTime.MinValue && DateTime.UtcNow - lastEnd < RetryAfter)
            return $"The last attempt failed: next try at {lastEnd.Add(RetryAfter).ToLocalTime():HH:mm}.";
        return null;
    }

    private bool OutlookReady(out string reason) => OutlookReadiness.Check(useOutlook, out reason);

    private List<BriefRunRow> RunsToday() => db.BriefRuns(20).Where(r => r.Day == DateTime.Now.ToString("yyyy-MM-dd")).ToList();

    /// <summary>One sentence for the page: what the scheduler will do next.</summary>
    public string Status()
    {
        if (Running) return "A run is in progress.";
        var s = db.LoadBriefSettings();
        if (NotDueBecause(s, DateTime.Now, RunsToday()) is { } why) return why;
        if (!instance.IsOwner) return "Another copy of the assistant (the installed app or a development session) does the scheduled work.";
        if (gate.Check() is not null) return "Blocked by the consent gate (see the message when you press Run now).";
        return OutlookReady(out var wait) ? "Due now: starts within a minute." : wait;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        db.FailStaleBriefRuns();
        try { await Task.Delay(StartupDelay, ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!Running && instance.IsOwner && gate.Check() is null
                    && NotDueBecause(db.LoadBriefSettings(), DateTime.Now, RunsToday()) is null && OutlookReady(out _))
                    await RunAsync("schedule");
            }
            catch (Exception e) { log.LogError(e, "morning run tick failed"); }
            try { await Task.Delay(Tick, ct); } catch (OperationCanceledException) { break; }
        }
    }

    // ------------------------------------------------------------------ the run itself

    private static DateOnly PreviousWorkday(DateOnly day) => day.DayOfWeek switch
    {
        DayOfWeek.Monday => day.AddDays(-3),
        DayOfWeek.Sunday => day.AddDays(-2),
        _ => day.AddDays(-1)
    };

    /// <summary>Runs now, whatever the schedule says ("Run now" and the scheduler both come here). False when a run is already going.</summary>
    public async Task<bool> RunAsync(string startedBy)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
        long runId = 0;
        string status = "failed"; string? error = null; string? draftSubject = null;
        var reports = new List<string>();
        var summary = new IngestSummary(0, 0, 0);
        try
        {
            if (gate.Check() is { } blocked) throw new InvalidOperationException(blocked);
            var settings = db.LoadBriefSettings();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var todayText = today.ToString("yyyy-MM-dd");

            // "prior" = the last successful run on an EARLIER day: the reports cover everything since then (weekends, holidays, days off).
            var runs = db.BriefRuns(50);
            var lastOk = runs.FirstOrDefault(r => r.Status == "ok");
            var prior = runs.FirstOrDefault(r => r.Status == "ok" && r.Day != todayText);
            var since = lastOk?.Started ?? Iso(DateTime.Today.AddDays(-1).ToUniversalTime());   // first run: from yesterday 00:00
            runId = db.StartBriefRun(startedBy, todayText, since);
            log.LogInformation("morning run {Id} started ({By})", runId, startedBy);

            _stage = "ingest";
            await pipeline.IngestAsync("morning");
            summary = pipeline.LastIngest;

            var problems = new List<string>();
            var priorDay = prior is not null && DateOnly.TryParse(prior.Day, out var pd) ? pd : (DateOnly?)null;

            if (settings.DailyReport)
            {
                _stage = "daily";
                try
                {
                    var from = priorDay is { } p ? (p < today.AddDays(-7) ? today.AddDays(-7) : p) : PreviousWorkday(today);
                    await pipeline.ReportAsync("daily", today, from);
                    reports.Add($"report-daily-{todayText}.md");
                }
                catch (Exception e) { problems.Add("daily report: " + e.Message); log.LogError(e, "daily report failed"); }
            }

            // Last week's report: written by the first run of a new week, unless that report already exists.
            var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));   // Monday of this week
            var lastSunday = weekStart.AddDays(-1);
            var weeklyName = $"report-weekly-{lastSunday:yyyy-MM-dd}.md";
            if (settings.WeeklyReport && (priorDay is null || priorDay < weekStart) && !File.Exists(Path.Combine(pipeline.OutputDir, weeklyName)))
            {
                _stage = "weekly";
                try
                {
                    await pipeline.ReportAsync("weekly", lastSunday);
                    reports.Add(weeklyName);
                }
                catch (Exception e) { problems.Add("weekly report: " + e.Message); log.LogError(e, "weekly report failed"); }
            }

            status = problems.Count == 0 ? "ok" : "partial";
            error = problems.Count == 0 ? null : string.Join("; ", problems);

            // The draft is a convenience. If it fails the run still counts as done (a retry would pay for the reports again); the problem is noted.
            if (settings.DraftInOutlook && useOutlook)
            {
                _stage = "draft";
                try { draftSubject = await CreateDraftAsync(today, since, reports.FirstOrDefault(r => r.StartsWith("report-daily-", StringComparison.Ordinal))); }
                catch (Exception e)
                {
                    error = (error is null ? "" : error + "; ") + "draft in Outlook: " + e.Message;
                    log.LogError(e, "brief draft failed");
                }
            }
        }
        catch (Exception e)
        {
            status = "failed";
            error = e.Message;
            log.LogError(e, "morning run failed");
        }
        finally
        {
            _stage = "";
            if (runId != 0)
                db.FinishBriefRun(runId, status, summary.Analyzed, summary.Failed, summary.ByRule,
                    reports.Count == 0 ? null : JsonSerializer.Serialize(reports), draftSubject, error);
            Interlocked.Exchange(ref _running, 0);
            log.LogInformation("morning run {Id} finished: {Status}", runId, status);
        }
        return status != "failed";
    }

    // ------------------------------------------------------------------ what the page shows

    /// <summary>
    /// What a brief says, as lists of finding ids: the page shows the live rows of Today for these ids, so the buttons work there too.
    /// Nothing here costs a model call.
    /// </summary>
    public static BriefDigest Digest(Db db, DateOnly today, string sinceUtc)
    {
        var t = TodayView.Build(db, today);
        var createdAt = db.Items().ToDictionary(i => i.Id, i => i.CreatedAt ?? "");
        var all = t.Overdue.Concat(t.Soon).Concat(t.Mine).Concat(t.Waiting).Concat(t.Unowned).ToList();
        return new BriefDigest(
            sinceUtc,
            // "new" = from mails that arrived after the previous run started
            db.Mails().Count(m => m.Direction == "received" && m.Status == "analyzed" && string.CompareOrdinal(m.ReceivedAt, sinceUtc) >= 0),
            all.Where(r => string.CompareOrdinal(createdAt.GetValueOrDefault(r.Id, ""), sinceUtc) >= 0).Select(r => r.Id).ToList(),
            t.Overdue.Select(r => r.Id).ToList(),
            t.Soon.Select(r => r.Id).ToList(),
            all.Where(r => r.ParkId is not null).Select(r => r.Id).ToList(),
            // Things other people owe you whose due date has passed. (Old findings of others without a date are background noise, not nudges.)
            t.Waiting.Where(r => r.Overdue).Select(r => r.Id).ToList());
    }

    // ------------------------------------------------------------------ the brief as an Outlook draft

    /// <summary>
    /// Leaves the brief as a DRAFT in Outlook's Drafts folder, addressed to the owner. It is only saved: never sent, and nothing
    /// is deleted or replaced (an earlier brief draft stays where it is). Returns the subject of the draft.
    /// </summary>
    public async Task<string> CreateDraftAsync(DateOnly today, string sinceUtc, string? dailyReportName)
    {
        if (!useOutlook) throw new InvalidOperationException("A draft needs the real mailbox (classic Outlook).");
        var glance = BriefDraft.AtAGlance(dailyReportName is null ? null : pipeline.ReadReport(dailyReportName));
        var (subject, html) = BriefDraft.Build(db, today, Digest(db, today, sinceUtc), glance, baseUrl(), DateTime.Now);
        var result = await actions.CreateBriefDraftAsync(subject, html, today.ToString("yyyy-MM-dd"));
        if (result != "ok") throw new InvalidOperationException(result);
        return subject;
    }

    /// <summary>The "Put this brief in my Drafts" button: the draft from the latest finished run, no model call, no cost.</summary>
    public Task<string> CreateDraftFromLastRunAsync()
    {
        var last = db.BriefRuns(20).FirstOrDefault(r => r.Status is "ok" or "partial");
        var daily = last?.Reports is null ? null
            : (JsonSerializer.Deserialize<List<string>>(last.Reports) ?? []).FirstOrDefault(n => n.StartsWith("report-daily-", StringComparison.Ordinal));
        var since = last?.Since ?? Iso(DateTime.Today.AddDays(-1).ToUniversalTime());
        return CreateDraftAsync(DateOnly.FromDateTime(DateTime.Now), since, daily);
    }

    private string LocalText(string utcIso) => FromIso(utcIso).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public object State()
    {
        var settings = db.LoadBriefSettings();
        var rows = db.UsageRows();
        var runs = db.BriefRuns(14);
        var lastDone = runs.FirstOrDefault(r => r.Status is "ok" or "partial");

        // What a run is expected to cost: new mails per workday at the measured cost per mail, plus the reports.
        var cutoff = Iso(DateTime.UtcNow.AddDays(-14));
        var recent = db.Mails().Count(m => m.Status == "analyzed" && m.RuleId == null && string.CompareOrdinal(m.ReceivedAt, cutoff) >= 0);
        var mailsPerWorkday = recent / 10.0;   // 14 days = 10 workdays
        var perMail = UsageStats.AnalysisCostPerMail(rows, prices);
        var daily = UsageStats.AverageReportCost(rows, prices, "daily") ?? 0.08;
        var weekly = UsageStats.AverageReportCost(rows, prices, "weekly") ?? 0.20;
        var perWorkday = mailsPerWorkday * perMail + (settings.DailyReport ? daily : 0) + (settings.WeeklyReport ? weekly / 5 : 0);

        return new
        {
            settings,
            running = Running,
            phase = Phase,
            status = Status(),
            estimate = new { mailsPerWorkday, perMail, daily, weekly, perWorkday, perMonth = perWorkday * 21 },
            runs = runs.Select(r => new
            {
                r.Id, r.StartedBy, r.Day, started = LocalText(r.Started), finished = r.Finished is null ? null : LocalText(r.Finished),
                seconds = r.Finished is null ? (double?)null : (FromIso(r.Finished) - FromIso(r.Started)).TotalSeconds,
                r.Status, r.MailsAnalyzed, r.MailsFailed, r.MailsByRule, r.Draft, r.Error,
                reports = r.Reports is null ? [] : JsonSerializer.Deserialize<List<string>>(r.Reports) ?? [],
                cost = UsageStats.CostBetween(rows, prices, r.Started, r.Finished)
            }).ToList(),
            digest = lastDone is null ? null : Digest(db, DateOnly.FromDateTime(DateTime.Now), lastDone.Since),
            digestRun = lastDone is null ? null : new { lastDone.Id, started = LocalText(lastDone.Started), lastDone.Status }
        };
    }
}
