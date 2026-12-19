using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// What the analysis is told about the conversation a mail belongs to. A short reply ("Yes, we have it.") only makes sense with what was
/// asked before, and a decision can only be replaced if the model knows it. Built from what VERA already stored (the one-or-two sentence
/// summary of each earlier mail, and the decisions of the project), so it costs no extra model call: about 60 tokens per earlier mail.
/// </summary>
public static class ThreadContext
{
    public const int MaxMails = 6;
    public const int MaxDecisions = 8;
    private const int MaxSummaryChars = 320;

    /// <summary>The project the earlier mails of the conversation were filed under (the newest one that has one).</summary>
    public static string? ProjectOf(IEnumerable<MailRow> earlier) =>
        earlier.Where(m => !string.IsNullOrWhiteSpace(m.Project)).OrderByDescending(m => m.ReceivedAt).Select(m => m.Project!.Trim()).FirstOrDefault();

    private static string Who(MailRow m) =>
        m.Direction == "sent" ? "WRITTEN BY THE OWNER" : "from " + Regex.Replace(m.FromAddr ?? "", @"\s*<[^>]*>\s*$", "").Trim().Trim('"');

    private static string Short(string? text)
    {
        var t = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        return t.Length <= MaxSummaryChars ? t : t[..MaxSummaryChars].TrimEnd() + "...";
    }

    /// <param name="earlier">Analyzed mails of the same conversation that arrived before the one being analyzed, in any order.</param>
    /// <param name="decisions">The decisions of the project that are still valid, in the order they should be shown.</param>
    /// <returns>The text for the prompt, or "" when there is nothing to tell (the first mail of a conversation in a project without decisions).</returns>
    public static string Build(IEnumerable<MailRow> earlier, IEnumerable<ItemRow> decisions)
    {
        // Mails a fast rule sorted have no summary of their own: they say nothing about the conversation.
        var mails = earlier.Where(m => m.RuleId is null && !string.IsNullOrWhiteSpace(m.Summary)).OrderBy(m => m.ReceivedAt).TakeLast(MaxMails).ToList();
        var known = decisions.Take(MaxDecisions).ToList();
        if (mails.Count == 0 && known.Count == 0) return "";

        var sb = new StringBuilder();
        if (mails.Count > 0)
        {
            sb.AppendLine("<conversation_so_far>");
            sb.AppendLine("(the earlier mails of this conversation, oldest first, in short - context only: extract nothing from these lines)");
            foreach (var m in mails)
            {
                var project = string.IsNullOrWhiteSpace(m.Project) ? "" : $" | project: {m.Project.Trim()}";
                sb.AppendLine($"{m.ReceivedAt[..Math.Min(10, m.ReceivedAt.Length)]} | {Who(m)}{project} | {Short(m.Summary)}");
            }
            sb.AppendLine("</conversation_so_far>");
        }
        if (known.Count > 0)
        {
            sb.AppendLine("<decisions_of_this_project>");
            foreach (var d in known)
                sb.AppendLine($"[id={d.Id}] {(d.CreatedAt is { Length: >= 10 } ? d.CreatedAt[..10] : "")}: {Short(d.Text)}");
            sb.AppendLine("</decisions_of_this_project>");
        }
        return sb.ToString();
    }
}
