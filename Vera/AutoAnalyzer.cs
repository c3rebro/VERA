using System.Globalization;

/// <summary>
/// The automatic "Analyze new mails": every few minutes, inside the active hours, it reads what arrived and analyzes it, so the page is up to
/// date without a click. It is OFF until switched on (every analysis costs money), runs in the program that holds the instance lock (one copy only),
/// and waits for a settled Outlook when the real mailbox is used. A failed run is logged like any other and the interval then applies again:
/// there is no retry loop that could spend money.
/// </summary>
public class AutoAnalyzer(Db db, Pipeline pipeline, ConsentGate gate, InstanceLock instance, bool realMailbox, ILogger<AutoAnalyzer> log) : BackgroundService
{
    public const int MinIntervalMinutes = 5, MaxIntervalMinutes = 24 * 60;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(25);

    private static TimeSpan ParseTime(string text, TimeSpan fallback) =>
        TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var t) ? t : fallback;

    private static bool Allowed(AutoAnalyzeSettings s, DateTime at)
    {
        if (s.WorkdaysOnly && at.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var from = ParseTime(s.ActiveFrom, new TimeSpan(7, 0, 0));
        var to = ParseTime(s.ActiveTo, new TimeSpan(19, 0, 0));
        return at.TimeOfDay >= from && at.TimeOfDay < to;
    }

    /// <summary>Null when a run is due now; otherwise why not. Pure.</summary>
    public static string? NotDueBecause(AutoAnalyzeSettings s, DateTime now, DateTime? lastCheck)
    {
        if (!s.Enabled) return "Switched off.";
        if (!Allowed(s, now)) return s.WorkdaysOnly && now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "No automatic check on weekends." : $"Outside the active hours ({s.ActiveFrom}-{s.ActiveTo}).";
        if (lastCheck is { } last && now < last.AddMinutes(s.IntervalMinutes)) return $"Next check at {last.AddMinutes(s.IntervalMinutes):HH:mm}.";
        return null;
    }

    /// <summary>When the next automatic check will start at the earliest (interval and active hours), or null when switched off. Pure.</summary>
    public static DateTime? NextCheck(AutoAnalyzeSettings s, DateTime now, DateTime? lastCheck)
    {
        if (!s.Enabled) return null;
        var candidate = lastCheck is { } last && last.AddMinutes(s.IntervalMinutes) > now ? last.AddMinutes(s.IntervalMinutes) : now;
        var from = ParseTime(s.ActiveFrom, new TimeSpan(7, 0, 0));
        for (var guard = 0; guard < 14 && !Allowed(s, candidate); guard++)
        {
            var weekend = s.WorkdaysOnly && candidate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            candidate = !weekend && candidate.TimeOfDay < from ? candidate.Date + from : candidate.Date.AddDays(1) + from;
        }
        return candidate;
    }

    private DateTime? LastCheck() =>
        db.IngestRuns(1).FirstOrDefault() is { } run
        && DateTime.TryParse(run.At, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at.ToLocalTime() : null;

    /// <summary>For the status strip: the settings and when the next check is expected.</summary>
    public object Describe()
    {
        var s = db.LoadAutoSettings();
        var next = NextCheck(s, DateTime.Now, LastCheck());
        return new
        {
            s.Enabled, s.IntervalMinutes, s.ActiveFrom, s.ActiveTo, s.WorkdaysOnly,
            nextCheck = next?.ToString("o", CultureInfo.InvariantCulture),
            ownsScheduledWork = instance.IsOwner
        };
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(StartupDelay, ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var s = db.LoadAutoSettings();
                if (instance.IsOwner && !pipeline.IsBusy && gate.Check() is null
                    && NotDueBecause(s, DateTime.Now, LastCheck()) is null && OutlookReadiness.Check(realMailbox, out _))
                {
                    log.LogInformation("automatic check starts");
                    await pipeline.IngestAsync("auto");
                }
            }
            catch (Exception e) { log.LogError(e, "automatic check failed"); }
            try { await Task.Delay(Tick, ct); } catch (OperationCanceledException) { break; }
        }
    }
}
