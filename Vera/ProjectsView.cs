/// <summary>
/// The Projects tab: every project the assistant found in the mails, with its state, how long it has been quiet, what is still open and who
/// is involved. Built from stored data only (no model call). It does not replace Planner: it shows what the mails say.
/// </summary>
public static class ProjectsView
{
    public const int IdleDays = 7;

    private static int DaysSince(string? iso, DateOnly today) =>
        iso is { Length: >= 10 } && DateOnly.TryParseExact(iso[..10], "yyyy-MM-dd", out var d) ? today.DayNumber - d.DayNumber : 9999;

    /// <summary>
    /// The findings Today shows right now. A project's open findings are more than that: Today leaves out parked projects and threads, snoozed
    /// findings and expired notices. The Projects tab says how many that is, so its numbers and Today's agree.
    /// </summary>
    private static (HashSet<long> Shown, HashSet<long> OnYou) TodaySets(Db db, DateOnly today)
    {
        var t = TodayView.Build(db, today);
        return (t.Overdue.Concat(t.Soon).Concat(t.Mine).Concat(t.Waiting).Concat(t.Unowned).Concat(t.Others).Select(r => r.Id).ToHashSet(),
                t.Overdue.Concat(t.Soon).Concat(t.Mine).Select(r => r.Id).ToHashSet());   // the findings that are the owner's to do
    }

    public static object Overview(Db db, DateOnly today)
    {
        var projects = db.Projects();
        var topics = db.Topics().ToDictionary(t => t.Id, t => t.Name);
        var directory = db.KnownParties();
        var mails = db.Mails();
        var (shown, onYouIds) = TodaySets(db, today);
        var open = db.Items().Where(i => i.Status == "open" && i.Kind != "decision_made").ToList();
        var projectOfMail = mails.Where(m => m.Project is not null).ToDictionary(m => m.Id, m => m.Project!);
        var t0 = today.ToString("yyyy-MM-dd");
        var parked = db.Parks().Where(p => p.ReleasedAt is null && p.Scope == "project" && p.Project is not null)
            .Select(p => p.Project!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rows = projects.Select(p =>
        {
            var own = open.Where(i => i.MailId is not null && projectOfMail.TryGetValue(i.MailId, out var name)
                                      && string.Equals(name, p.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var idle = DaysSince(p.LastActivity, today);
            return new
            {
                p.Name,
                topic = p.Category is not null && topics.TryGetValue(p.Category, out var topicName) ? topicName : p.Category,
                p.State,
                stateSince = p.StateSince is { Length: >= 10 } ? p.StateSince[..10] : null,
                lastActivity = p.LastActivity is { Length: >= 10 } ? p.LastActivity[..10] : null,
                idleDays = idle,
                idle = p.State != "resolved" && idle >= IdleDays,
                openFindings = own.Count,
                inToday = own.Count(i => shown.Contains(i.Id)),
                onYou = own.Count(i => onYouIds.Contains(i.Id)),   // findings that are YOURS to do (overdue, due soon, on you) - the project state says nothing about that
                hidden = own.Count(i => !shown.Contains(i.Id)),   // open, but Today leaves them out (parked, snoozed, expired notice)
                overdue = own.Count(i => i.Due is not null && string.CompareOrdinal(i.Due, t0) < 0),
                mails = mails.Count(m => m.Status == "analyzed" && string.Equals(m.Project, p.Name, StringComparison.OrdinalIgnoreCase)),
                parked = parked.Contains(p.Name),
                p.Description,
                parties = PartyDirectory.Resolve(p.Parties, directory).Select(x => new { x.Role, x.Name, x.Title }).ToList()
            };
        }).OrderBy(r => r.State == "resolved" ? 1 : 0).ThenBy(r => r.idleDays).ToList();

        return new { idleDays = IdleDays, count = rows.Count, projects = rows };
    }

    /// <summary>One project in detail: its open findings and its most recent mails.</summary>
    public static object? Detail(Db db, string name, DateOnly today)
    {
        var project = db.Projects().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (project is null) return null;
        var mails = db.Mails().Where(m => string.Equals(m.Project, project.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var byId = mails.ToDictionary(m => m.Id);
        var (shown, _) = TodaySets(db, today);
        var t0 = today.ToString("yyyy-MM-dd");
        var findings = db.Items().Where(i => i.Status == "open" && i.Kind != "decision_made" && i.MailId is not null && byId.ContainsKey(i.MailId))
            .OrderBy(i => i.Due ?? "9999").Select(i => new
            {
                i.Id, i.Kind, i.Text, i.Owner, i.Due, overdue = i.Due is not null && string.CompareOrdinal(i.Due, t0) < 0,
                inToday = shown.Contains(i.Id),
                snoozed = !string.IsNullOrEmpty(i.SnoozeUntil) && string.CompareOrdinal(i.SnoozeUntil, t0) > 0,
                mailId = i.MailId, mailSubject = byId[i.MailId!].Subject, mailDate = byId[i.MailId!].ReceivedAt[..10]
            }).ToList();
        var recent = mails.Where(m => m.Status == "analyzed").OrderByDescending(m => m.ReceivedAt).Take(12)
            .Select(m => new { m.Id, date = m.ReceivedAt[..10], m.Direction, from = m.FromAddr, m.Subject, m.Summary }).ToList();
        var summary = db.GetProjectSummary(project.Name);
        return new
        {
            project.Name, findings, recent,
            summary = summary is null ? null : new { summary.Text, summary.At, summary.Mails },
            mailsNow = mails.Count(m => m.Status == "analyzed"),
            others = db.Projects().Select(p => p.Name).Where(n => !string.Equals(n, project.Name, StringComparison.OrdinalIgnoreCase)).OrderBy(n => n).ToList()
        };
    }
}
