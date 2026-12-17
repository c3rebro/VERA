using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

/// <summary>
/// The morning brief as the HTML body of an Outlook draft. Everything that comes from mails is HTML-encoded (it is untrusted text);
/// the only links are "open mail" links to this program (/open/&lt;mail id&gt;, ids the program knows) and one link to the brief page.
/// </summary>
public static class BriefDraft
{
    private const int MaxPerSection = 10;

    private static string H(string? text) => WebUtility.HtmlEncode(text ?? "");

    private static string Shorten(string? text, int max) =>
        text is null ? "" : text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>The bullets under "## At a glance" of a report (the model's own summary of the period), without the leading dash.</summary>
    public static List<string> AtAGlance(string? markdown)
    {
        var bullets = new List<string>();
        if (markdown is null) return bullets;
        var inside = false;
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal)) { inside = line.Contains("At a glance", StringComparison.OrdinalIgnoreCase); continue; }
            if (inside && line.StartsWith("- ", StringComparison.Ordinal)) bullets.Add(line[2..].Trim());
        }
        return bullets;
    }

    public static (string Subject, string Html) Build(Db db, DateOnly today, BriefDigest digest, List<string> glance, string baseUrl, DateTime now)
    {
        baseUrl = baseUrl.TrimEnd('/');
        string Link(string? mailId, string text) =>
            string.IsNullOrEmpty(mailId) ? H(text) : $"<a href=\"{H(baseUrl)}/open/{Uri.EscapeDataString(mailId)}\">{H(text)}</a>";

        var t = TodayView.Build(db, today);
        var byId = t.Overdue.Concat(t.Soon).Concat(t.Mine).Concat(t.Waiting).Concat(t.Unowned).GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
        var shown = new HashSet<long>();   // a finding appears once, in the most urgent section it belongs to

        string Item(TodayView.Row r, string extra = "")
        {
            var meta = new List<string>();
            if (r.Project is not null)
                meta.Add(H(r.Project) + (r.ProjectState is null ? "" : " (" + H(r.ProjectState.Replace('_', ' ')) + ")"));
            if (r.Due is not null) meta.Add((r.Overdue ? "overdue since " : "due ") + H(r.Due));
            if (r.Section == "waiting" && !string.IsNullOrWhiteSpace(r.Owner)) meta.Add("with " + H(r.Owner));
            meta.Add($"from \"{H(Shorten(r.MailSubject, 70))}\" ({H(r.MailDate)})");
            return $"<li style=\"margin:0 0 8px 0\"><b>{H(r.Text)}</b><br>" +
                   $"<span style=\"color:#666666;font-size:10pt\">{string.Join(" &middot; ", meta)} &middot; {Link(r.MailId, "open mail")}</span>{extra}</li>";
        }

        string Section(string title, IEnumerable<long> ids, Func<TodayView.Row, string>? extra = null)
        {
            var rows = ids.Where(id => !shown.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id]).ToList();
            if (rows.Count == 0) return "";
            foreach (var r in rows) shown.Add(r.Id);
            var more = rows.Count > MaxPerSection
                ? $"<p style=\"color:#666666;font-size:10pt;margin:2px 0 0 0\">... and {rows.Count - MaxPerSection} more: see the <a href=\"{H(baseUrl)}/#brief\">brief page</a>.</p>"
                : "";
            return $"<h3 style=\"font-size:13pt;margin:20px 0 6px 0\">{H(title)} ({rows.Count})</h3>" +
                   $"<ul style=\"margin:0;padding-left:20px\">{string.Concat(rows.Take(MaxPerSection).Select(r => Item(r, extra?.Invoke(r) ?? "")))}</ul>{more}";
        }

        string ParkNote(TodayView.Row r) => r.ParkId is null ? "" :
            $"<br><span style=\"color:#b45309;font-size:10pt\">You parked this on {H(r.ParkedOn)}" + (string.IsNullOrWhiteSpace(r.ParkNote) ? "" : $": \"{H(r.ParkNote)}\"") +
            (r.NewMailId is null ? "" : $". New mail: \"{H(Shorten(r.NewMailSubject, 70))}\" ({H(r.NewMailDate)}) {Link(r.NewMailId, "open")}") + "</span>";

        // The "At a glance" bullets cite mails as [id], [id][id] or [m: id, id]: turn the ids the program knows into links. A bracket without
        // any known id is left exactly as it is.
        var exists = new Dictionary<string, bool>();
        bool Known(string id)
        {
            if (!exists.TryGetValue(id, out var known)) exists[id] = known = db.Mail(id) is not null;
            return known;
        }
        const string IdPattern = @"[A-Za-z0-9_\-]{2,24}";
        string GlanceLine(string bullet)
        {
            var text = H(bullet.Replace("`", ""));
            text = Regex.Replace(text, @"\*\*(.+?)\*\*", "<b>$1</b>");
            return Regex.Replace(text, $@"\s*\[(?:m:?\s*)?({IdPattern}(?:\s*,\s*{IdPattern})*)\]", m =>
            {
                var known = m.Groups[1].Value.Split(',').Select(s => s.Trim()).Where(Known).ToList();
                return known.Count == 0 ? m.Value : " " + string.Join(" ", known.Select(id => Link(id, "[open]")));
            });
        }

        var body = new System.Text.StringBuilder();
        var summary = $"{digest.NewMails} new mails &middot; {digest.NewFindings.Count} new findings &middot; {digest.Overdue.Count} overdue &middot; {digest.Soon.Count} due within 3 days";
        body.Append($"<h2 style=\"font-size:16pt;margin:0 0 4px 0\">Morning brief - {today.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)}</h2>");
        body.Append($"<p style=\"margin:0 0 6px 0\"><b>{summary}</b></p>");
        if (glance.Count > 0)
            body.Append("<h3 style=\"font-size:13pt;margin:16px 0 6px 0\">At a glance</h3><ul style=\"margin:0;padding-left:20px\">" +
                        string.Concat(glance.Select(g => $"<li style=\"margin:0 0 5px 0\">{GlanceLine(g)}</li>")) + "</ul>");
        body.Append(Section("Overdue - on you", digest.Overdue));
        body.Append(Section("New findings since the previous brief", digest.NewFindings));
        body.Append(Section("Back from parked", digest.BackFromPark, ParkNote));
        body.Append(Section("Due within 3 days - on you", digest.Soon));
        body.Append(Section("Waiting for others, past their due date - maybe time to nudge", digest.WaitingLate));
        if (shown.Count == 0 && glance.Count == 0) body.Append("<p>Nothing needs you right now.</p>");
        body.Append($"<p style=\"color:#666666;font-size:9pt;margin:24px 0 0 0\">Written by your assistant at {now:HH:mm}. This is a draft: nothing was sent. " +
                    $"The \"open mail\" links work while the assistant is running; <a href=\"{H(baseUrl)}/#brief\">open the full brief</a>.</p>");

        var subject = $"Morning brief {today:yyyy-MM-dd} ({today.ToString("dddd", CultureInfo.InvariantCulture)})";
        return (subject, $"<div style=\"font-family:Calibri,Arial,sans-serif;font-size:11pt\">{body}</div>");
    }
}
