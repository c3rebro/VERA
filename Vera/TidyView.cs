/// <summary>
/// "Tidy up": open findings that probably no longer need the owner. Nothing here is decided by the program - it only groups the candidates;
/// the owner confirms, and every batch can be undone. It costs no model call.
///
/// The three signals, in this order (a finding appears in the first group it fits):
///  - replied:   a mail the OWNER wrote in the same thread after the one the finding came from (only for findings that are on the owner or ownerless);
///  - overdueOld: due date more than 7 days ago (a meeting that took place, a deadline that moved);
///  - stale:     no due date, the mail is more than 10 days old and nothing newer arrived in its thread.
/// </summary>
public static class TidyView
{
    public const int OverdueDays = 7;
    public const int StaleDays = 10;

    public record Group(string Reason, string Title, string Hint, List<TodayView.Row> Rows);

    public static (int Total, List<Group> Groups) Build(Db db, DateOnly today)
    {
        var t = TodayView.Build(db, today);
        var mails = db.Mails().ToDictionary(m => m.Id);
        var newestInConversation = mails.Values.Where(m => !string.IsNullOrEmpty(m.ConversationId))
            .GroupBy(m => m.ConversationId).ToDictionary(g => g.Key, g => g.Max(m => m.ReceivedAt)!);

        var overdueCutoff = today.AddDays(-OverdueDays).ToString("yyyy-MM-dd");
        var staleCutoff = today.AddDays(-StaleDays).ToString("yyyy-MM-dd");
        var all = t.Overdue.Concat(t.Soon).Concat(t.Mine).Concat(t.Waiting).Concat(t.Unowned).Concat(t.Others).ToList();

        bool NothingNewerInThread(TodayView.Row r) =>
            mails.TryGetValue(r.MailId, out var m)
            && (string.IsNullOrEmpty(m.ConversationId) || !newestInConversation.TryGetValue(m.ConversationId, out var newest)
                || string.CompareOrdinal(newest, m.ReceivedAt) <= 0);

        var replied = all.Where(r => r.RepliedOn is not null).ToList();
        var rest = all.Except(replied).ToList();
        var overdueOld = rest.Where(r => r.Due is not null && string.CompareOrdinal(r.Due, overdueCutoff) < 0).ToList();
        rest = rest.Except(overdueOld).ToList();
        var stale = rest.Where(r => r.Due is null && string.CompareOrdinal(r.MailDate, staleCutoff) < 0 && NothingNewerInThread(r)).ToList();

        var groups = new List<Group>
        {
            new("replied", "You replied after this finding arrived",
                "Probably handled: there is a mail from you in the same thread that is newer than the one this finding came from. Open your reply to check, then mark done.", replied),
            new("overdueOld", $"Overdue by more than {OverdueDays} days",
                "Dates that old are usually obsolete (a meeting that took place, a deadline that moved). Mark what is done or not relevant, keep what is still real.", overdueOld),
            new("stale", $"Old, no date, and nothing new in the thread",
                $"No due date, the mail is more than {StaleDays} days old and nothing newer arrived in its thread. If nobody has asked again, it may be dead.", stale)
        };
        groups.RemoveAll(g => g.Rows.Count == 0);
        return (groups.Sum(g => g.Rows.Count), groups);
    }
}
