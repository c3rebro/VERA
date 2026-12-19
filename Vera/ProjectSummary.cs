/// <summary>
/// The material for the "project memory": a summary of one project that tells the owner after weeks away what it is about, what is settled,
/// what is open and what the owner's part is. The code gathers the facts VERA already stored (mail summaries, findings, decisions); the model
/// only writes them up. That keeps a summary at about 4,000 tokens whatever the size of the mailbox.
/// </summary>
public static class ProjectSummary
{
    public const int MaxMails = 40;
    public const int MaxDecisions = 25;
    public const int MaxClosed = 10;
    private const int MaxText = 400;

    public record MailLine(string Id, string Date, string Direction, string From, string Subject, string Summary);
    public record FindingLine(long Id, string Kind, string Text, string? Owner, string? Due, string? Involvement, string? MailId);
    public record DecisionLine(long Id, string Date, string Text, string? MailId, bool Replaced);
    public record ClosedLine(string Text, string? Owner, string ClosedOn, string? ByMail);
    public record PartyLine(string Role, string Name, string? Title);
    public record Data(
        string Today, string Owner, string Name, string State, string? StateSince, string? LastActivity, string? Description, List<PartyLine> Parties,
        int MailsInProject, int OlderMailsNotShown, List<MailLine> Mails, List<FindingLine> OpenFindings, List<DecisionLine> Decisions, List<ClosedLine> RecentlyClosed);

    private static string Day(string? iso) => iso is { Length: >= 10 } ? iso[..10] : "";

    private static string Cut(string? text, int max)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
        return t.Length <= max ? t : t[..max].TrimEnd() + "...";
    }

    private static string Name(string? from) => System.Text.RegularExpressions.Regex.Replace(from ?? "", @"\s*<[^>]*>\s*$", "").Trim().Trim('"');

    public static Data Collect(ProjectRow project, IEnumerable<MailRow> allMails, IEnumerable<ItemRow> allItems, IEnumerable<ResolvedParty> parties, string owner, DateOnly today)
    {
        var mails = allMails
            .Where(m => m.Status == "analyzed" && !m.Suspicious && string.Equals(m.Project, project.Name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.ReceivedAt).ToList();
        var byId = mails.ToDictionary(m => m.Id);
        var items = allItems.Where(i => i.MailId is not null && byId.ContainsKey(i.MailId)).ToList();
        var shown = mails.TakeLast(MaxMails).ToList();

        return new Data(
            today.ToString("yyyy-MM-dd"), owner, project.Name, project.State, Day(project.StateSince), Day(project.LastActivity), project.Description,
            parties.Select(p => new PartyLine(p.Role, p.Name, p.Title)).ToList(),
            mails.Count, mails.Count - shown.Count,
            shown.Select(m => new MailLine(m.Id, Day(m.ReceivedAt), m.Direction, Name(m.FromAddr), Cut(m.Subject, 80), Cut(m.Summary, MaxText))).ToList(),
            items.Where(i => i.Status == "open" && i.Kind != "decision_made")
                .OrderBy(i => i.Due ?? "9999").ThenBy(i => i.Id)
                .Select(i => new FindingLine(i.Id, i.Kind, Cut(i.Text, MaxText), i.Owner, i.Due, i.Involvement, i.MailId)).ToList(),
            items.Where(i => i.Kind == "decision_made").OrderByDescending(i => i.Id).Take(MaxDecisions).OrderBy(i => i.Id)
                .Select(i => new DecisionLine(i.Id, Day(i.CreatedAt), Cut(i.Text, MaxText), i.MailId, i.SupersededBy is not null)).ToList(),
            items.Where(i => i.Status == "resolved" && i.ResolvedAt is not null && i.Kind != "decision_made")
                .OrderByDescending(i => i.ResolvedAt).Take(MaxClosed)
                .Select(i => new ClosedLine(Cut(i.Text, MaxText), i.Owner, Day(i.ResolvedAt), i.ResolvedByMailId)).ToList());
    }
}
