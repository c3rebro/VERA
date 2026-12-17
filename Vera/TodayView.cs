using System.Text.RegularExpressions;

/// <summary>
/// The "Today" list: what is open and on you, what is overdue or due soon, what you are waiting for, and what has no owner yet.
/// Built from the findings the analysis extracted, minus what the owner already marked done, not relevant or snoozed.
/// </summary>
public static class TodayView
{
    private static readonly HashSet<string> Titles = ["dr", "prof", "herr", "frau", "mr", "mrs", "ms"];

    private static HashSet<string> Tokens(string? text) =>
        Regex.Matches((text ?? "").ToLowerInvariant(), @"\p{L}{2,}").Select(m => m.Value).Where(t => !Titles.Contains(t)).ToHashSet();

    /// <summary>
    /// The owner's own name as name parts ("Doe, Jane" -> doe, jane). The owner is the address that sends most of the
    /// sent mails; only the display names used with that one address count. (Outlook sometimes returns an internal Exchange path
    /// instead of a name - such entries have no real address in brackets and are ignored.)
    /// </summary>
    public static HashSet<string> OwnerTokens(IEnumerable<MailRow> mails)
    {
        var sent = mails.Where(m => m.Direction == "sent")
            .Select(m => (mail: m, address: FastRuleEngine.Address(m.FromAddr).ToLowerInvariant()))
            .Where(x => x.address.Contains('@') && !x.address.StartsWith("/o=", StringComparison.Ordinal))
            .ToList();
        var own = sent.GroupBy(x => x.address).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (own is null) return [];
        return own.Select(x => Regex.Match(x.mail.FromAddr ?? "", @"^\s*""?(.*?)""?\s*<").Groups[1].Value.Trim())
            .Where(n => n.Length > 0 && !n.StartsWith("/", StringComparison.Ordinal))
            .SelectMany(Tokens).ToHashSet();
    }

    /// <summary>"Jane Doe", "Doe", "John Smith, Jane Doe" and "you" are the owner; "John Smith" is not.</summary>
    public static bool IsMine(string? owner, HashSet<string> me)
    {
        if (string.IsNullOrWhiteSpace(owner)) return false;
        foreach (var part in Regex.Split(owner, @"\s*(?:,|;|/|&|\band\b|\bund\b)\s*"))
        {
            var p = part.Trim().ToLowerInvariant();
            if (p is "you" or "me" or "i" or "owner" or "mailbox owner") return true;
            var t = Tokens(p);
            if (me.Count > 0 && t.Count > 0 && t.All(me.Contains)) return true;
        }
        return false;
    }

    public record Row(long Id, string Kind, string Text, string? Owner, string? Due, string CreatedOn, int AgeDays,
        string? Project, string? ProjectState, string? TopicId, string MailId, string MailSubject, string MailDate,
        bool Overdue, string Section,
        long? ParkId, string? ParkNote, string? ParkedOn, string? NewMailId, string? NewMailSubject, string? NewMailDate,
        string? RepliedOn = null, string? RepliedMailId = null);   // a mail YOU wrote in the same thread after the one this finding came from

    public record Result(string Today, string YouAre, List<Row> Overdue, List<Row> Soon, List<Row> Mine, List<Row> Waiting, List<Row> Unowned, object Parked);

    public static Result Build(Db db, DateOnly today)
    {
        db.ReleaseParks();   // a new mail in a parked project or thread brings its findings back
        var allParks = db.Parks();
        var activeParks = new ParkIndex(allParks.Where(p => p.ReleasedAt is null));
        var releasedParks = new ParkIndex(allParks.Where(p => p.ReleasedAt is not null));
        var hidden = new Dictionary<long, int>();   // park id -> how many findings it hides right now

        var mails = db.Mails().ToDictionary(m => m.Id);
        var topics = db.Topics().ToDictionary(t => t.Id);
        var projects = db.Projects().ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);
        var me = OwnerTokens(mails.Values);
        string t0 = today.ToString("yyyy-MM-dd"), soon = today.AddDays(3).ToString("yyyy-MM-dd");

        // Mails written by the owner, per conversation: "you replied after this finding arrived" is a sign that it is already handled.
        var sentByConversation = mails.Values.Where(m => m.Direction == "sent" && !string.IsNullOrEmpty(m.ConversationId))
            .GroupBy(m => m.ConversationId).ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.ReceivedAt).ToList());

        var rows = new List<Row>();
        foreach (var i in db.Items().Where(i => i.Status == "open" && i.Kind != "decision_made"))
        {
            if (i.MailId is null || !mails.TryGetValue(i.MailId, out var mail)) continue;
            if (!string.IsNullOrEmpty(i.SnoozeUntil) && string.CompareOrdinal(i.SnoozeUntil, t0) > 0) continue;   // snoozed

            var parkHit = activeParks.Find(mail);
            if (parkHit is not null) { hidden[parkHit.Id] = hidden.GetValueOrDefault(parkHit.Id) + 1; continue; }   // parked
            var back = releasedParks.Find(mail);   // released: shown again, with the note as context
            MailRow? trigger = back?.ReleasedBy is { } triggerId && mails.TryGetValue(triggerId, out var triggerMail) ? triggerMail : null;

            // Notices (brief/count topics) only matter while they carry a live deadline.
            var style = topics.TryGetValue(i.TopicId ?? "", out var topic) ? topic.ReportStyle : "full";
            if (style != "full" && (i.Due is null || string.CompareOrdinal(i.Due, t0) < 0)) continue;

            var mine = IsMine(i.Owner, me);
            var hasOwner = !string.IsNullOrWhiteSpace(i.Owner);
            var overdue = i.Due is not null && string.CompareOrdinal(i.Due, t0) < 0;
            var section = mine
                ? (overdue ? "overdue" : i.Due is not null && string.CompareOrdinal(i.Due, soon) <= 0 ? "soon" : "mine")
                : hasOwner ? "waiting" : "unowned";

            var created = (i.CreatedAt ?? "")[..Math.Min(10, (i.CreatedAt ?? "").Length)];
            var age = DateOnly.TryParseExact(created, "yyyy-MM-dd", out var c) ? today.DayNumber - c.DayNumber : 0;
            projects.TryGetValue(mail.Project ?? "", out var project);
            // Only for findings that are on you or ownerless: when somebody else owns it, your own mail does not mean THEY did it.
            MailRow? replied = section is "waiting" || string.IsNullOrEmpty(mail.ConversationId) || !sentByConversation.TryGetValue(mail.ConversationId, out var mine2)
                ? null : mine2.FirstOrDefault(s => string.CompareOrdinal(s.ReceivedAt, mail.ReceivedAt) > 0);
            rows.Add(new Row(i.Id, i.Kind, i.Text, i.Owner, i.Due, created, age, mail.Project, project?.State, i.TopicId,
                mail.Id, mail.Subject, mail.ReceivedAt[..10], overdue, section,
                back?.Id, back?.Note, back?.At[..10], trigger?.Id, trigger?.Subject, trigger?.ReceivedAt[..10],
                replied?.ReceivedAt[..10], replied?.Id));
        }

        var parked = allParks.Where(p => p.ReleasedAt is null).Select(p =>
        {
            var firstMail = (System.Text.Json.JsonSerializer.Deserialize<List<string>>(p.MailIds) ?? []).FirstOrDefault();
            return new
            {
                p.Id, parkedOn = p.At[..10], p.Note, p.Scope, p.Project,
                findings = hidden.GetValueOrDefault(p.Id),
                title = p.Project ?? (firstMail is not null && mails.TryGetValue(firstMail, out var fm) ? fm.Subject : "a mail thread")
            };
        }).ToList();

        List<Row> In(string s) => rows.Where(r => r.Section == s).OrderBy(r => r.Due ?? "9999").ThenByDescending(r => r.AgeDays).ToList();
        return new Result(t0,
            string.Join(", ", me.OrderBy(x => x)),   // shown on the page so a wrong guess is visible
            In("overdue"), In("soon"), In("mine"), In("waiting"), In("unowned"), parked);
    }
}
