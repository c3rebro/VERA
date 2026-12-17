using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// Rotating backups of the database (it holds everything you taught the assistant: people, rules, corrections, decisions, parked
/// findings, the cost ledger, and the analysis of the mails, which costs money to regenerate).
///
/// One backup per day (SQLite's online backup: safe while the program runs), kept for <c>keepDays</c> days; older than that only the newest
/// backup of each week is kept, for <c>keepWeeks</c> more weeks. "Extra" backups (before "Re-analyze all", or by button) are kept
/// separately: the newest 5. Backups hold real mail text, so they live next to the database, outside the synced project folder.
/// Restoring is deliberately manual: stop the program, copy a backup over the database file (see the README).
/// </summary>
public class BackupService(Db db, string dbPath, string directory, int keepDays, int keepWeeks, InstanceLock instance, ILogger<BackupService> log) : BackgroundService
{
    private const int KeepExtras = 5;
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1);
    private readonly string _prefix = Path.GetFileNameWithoutExtension(dbPath);
    private readonly object _gate = new();

    public string Directory => directory;
    public int KeepDays => keepDays;
    public int KeepWeeks => keepWeeks;

    private string DailyName(DateOnly day) => $"{_prefix}-{day:yyyy-MM-dd}.db";
    private Regex DailyPattern => new($"^{Regex.Escape(_prefix)}-(\\d{{4}}-\\d{{2}}-\\d{{2}})\\.db$");
    private Regex ExtraPattern => new($"^{Regex.Escape(_prefix)}-extra-.+\\.db$");

    private void Write(string name)
    {
        System.IO.Directory.CreateDirectory(directory);
        var final = Path.Combine(directory, name);
        var temp = final + ".tmp";   // a half-written file must never look like a backup
        if (File.Exists(temp)) File.Delete(temp);
        db.BackupTo(temp);
        File.Move(temp, final, overwrite: true);
    }

    /// <summary>An extra backup, kept apart from the daily ones. Throws when it cannot be written: callers that are about to destroy data must stop.</summary>
    public string CreateExtra(string reason)
    {
        lock (_gate)
        {
            var name = $"{_prefix}-extra-{reason}-{DateTime.Now:yyyyMMdd-HHmm}.db";
            Write(name);
            log.LogInformation("backup written: {Name}", name);
            Rotate(DateOnly.FromDateTime(DateTime.Now));
            return name;
        }
    }

    /// <summary>Today's daily backup, unless it exists already. Returns its name when one was written.</summary>
    public string? EnsureToday()
    {
        lock (_gate)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var name = DailyName(today);
            if (File.Exists(Path.Combine(directory, name))) return null;
            Write(name);
            log.LogInformation("daily backup written: {Name}", name);
            Rotate(today);
            return name;
        }
    }

    /// <summary>Which daily backups to delete: those older than keepDays that are not the newest of their ISO week, and everything beyond the weekly window. Pure.</summary>
    public static List<DateOnly> DailyToDelete(IEnumerable<DateOnly> existing, DateOnly today, int keepDays, int keepWeeks)
    {
        var all = existing.OrderBy(d => d).ToList();
        var recentCutoff = today.AddDays(-keepDays);
        var weeklyCutoff = today.AddDays(-keepDays - 7 * keepWeeks);
        // The newest backup of each ISO week, counted over ALL files: a week that is still partly inside the recent window already has its
        // dailies, so it gets no extra older keeper.
        var newestOfWeek = all
            .GroupBy(d => (ISOWeek.GetYear(d.ToDateTime(TimeOnly.MinValue)), ISOWeek.GetWeekOfYear(d.ToDateTime(TimeOnly.MinValue))))
            .Select(g => g.Max()).ToHashSet();
        return all.Where(d => d < recentCutoff && (!newestOfWeek.Contains(d) || d < weeklyCutoff)).ToList();
    }

    private void Rotate(DateOnly today)
    {
        if (!System.IO.Directory.Exists(directory)) return;
        var files = new DirectoryInfo(directory).GetFiles("*.db");
        var daily = files.Select(f => (f, m: DailyPattern.Match(f.Name))).Where(x => x.m.Success)
            .Select(x => (x.f, day: DateOnly.ParseExact(x.m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture))).ToList();
        var drop = DailyToDelete(daily.Select(d => d.day), today, keepDays, keepWeeks).ToHashSet();
        foreach (var d in daily.Where(d => drop.Contains(d.day))) TryDelete(d.f);
        foreach (var extra in files.Where(f => ExtraPattern.IsMatch(f.Name)).OrderByDescending(f => f.LastWriteTimeUtc).Skip(KeepExtras)) TryDelete(extra);
        foreach (var leftover in new DirectoryInfo(directory).GetFiles("*.tmp")) TryDelete(leftover);   // from a run that was interrupted
    }

    private void TryDelete(FileInfo file)
    {
        try { file.Delete(); log.LogInformation("old backup removed: {Name}", file.Name); }
        catch (IOException e) { log.LogWarning(e, "could not remove old backup {Name}", file.Name); }
    }

    public object List() => new
    {
        directory, keepDays, keepWeeks, keepExtras = KeepExtras,
        files = !System.IO.Directory.Exists(directory) ? [] :
            new DirectoryInfo(directory).GetFiles("*.db").OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => (object)new { name = f.Name, bytes = f.Length, modified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") }).ToList()
    };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(StartupDelay, ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { if (instance.IsOwner) EnsureToday(); }   // one copy of the program does the daily backup, not two
            catch (Exception e) { log.LogError(e, "daily backup failed"); }
            try { await Task.Delay(CheckEvery, ct); } catch (OperationCanceledException) { break; }
        }
    }
}
