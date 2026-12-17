using System.Text.RegularExpressions;

/// <summary>
/// Matching, validation and suggestions for fast rules. A fast rule is a pattern (subject and/or sender) plus a category:
/// a mail that matches is stored in that category without any model call - no project, no items, no state.
/// Because the model never sees such a mail, the rules are deliberately strict (see Validate and Address).
/// </summary>
public static class FastRuleEngine
{
    public const int MinConditionLength = 4;

    /// <summary>
    /// The real address of "Name &lt;address&gt;". The display name is NEVER used: it can be faked
    /// ("news@example.com" &lt;x@evil.example&gt;). Without an address in angle brackets there is no sender to match.
    /// </summary>
    public static string Address(string? from)
    {
        var m = Regex.Match(from ?? "", @"<([^<>]+)>\s*$");
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    private static string Domain(string? from)
    {
        var address = Address(from);
        var at = address.LastIndexOf('@');
        return at >= 0 ? address[(at + 1)..].ToLowerInvariant() : "";
    }

    public static bool Matches(FastRule r, string? subject, string? from)
    {
        var hasSubject = !string.IsNullOrWhiteSpace(r.SubjectContains);
        var hasSender = !string.IsNullOrWhiteSpace(r.SenderContains);
        if (!hasSubject && !hasSender) return false;   // an empty rule must never match everything
        if (hasSubject && (subject ?? "").IndexOf(r.SubjectContains!.Trim(), StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (hasSender && Address(from).IndexOf(r.SenderContains!.Trim(), StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    public static FastRule? Match(IEnumerable<FastRule> rules, string? subject, string? from) =>
        rules.FirstOrDefault(r => r.Enabled && Matches(r, subject, from));

    /// <summary>Returns an error text, or null when the rule may be saved.</summary>
    public static string? Validate(FastRuleInput i, IEnumerable<string> topicIds)
    {
        var s = i.SubjectContains?.Trim() ?? "";
        var f = i.SenderContains?.Trim() ?? "";
        if (s.Length == 0 && f.Length == 0) return "A rule needs a subject or a sender condition.";
        if (s.Length is > 0 and < MinConditionLength || f.Length is > 0 and < MinConditionLength)
            return $"Each condition needs at least {MinConditionLength} characters - a shorter pattern would catch far too many mails.";
        if (s.Length > 200 || f.Length > 200) return "Conditions are limited to 200 characters.";
        if (i.TopicId == "unsorted" || !topicIds.Contains(i.TopicId)) return "Pick a category for the rule.";
        return null;
    }

    // ------------------------------------------------------------------ suggestions

    private static readonly Regex ReplyPrefix = new(@"^\s*((re|aw|fw|fwd|wg|antw)\s*:\s*)+", RegexOptions.IgnoreCase);

    /// <summary>Subject without reply prefixes, lower case, numbers replaced: "Invitation 17" and "...18" are the same template.</summary>
    private static string Key(string? subject)
    {
        var s = ReplyPrefix.Replace(subject ?? "", "").ToLowerInvariant();
        s = Regex.Replace(s, @"\d+", "#");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static string CommonPrefix(List<string> texts)
    {
        var first = texts[0];
        var length = first.Length;
        foreach (var t in texts.Skip(1))
        {
            var n = 0;
            while (n < length && n < t.Length && char.ToLowerInvariant(first[n]) == char.ToLowerInvariant(t[n])) n++;
            length = n;
        }
        return first[..length].TrimEnd();
    }

    /// <summary>Addresses like noreply@, no-reply@, notifications@, alerts@: mail sent by a system, not written by a person.</summary>
    private static readonly Regex AutomaticLocalPart =
        new(@"^(no[-_.]?reply|do[-_.]?not[-_.]?reply|notifications?|alerts?|mailer|bounce|automat|system)", RegexOptions.IgnoreCase);

    private static bool IsAutomaticSender(string address)
    {
        var at = address.IndexOf('@');
        return at > 0 && AutomaticLocalPart.IsMatch(address[..at]);
    }

    /// <summary>
    /// Suggestions are limited to mail that really is automatic: groups of at least 3 received mails from a system address
    /// (never a person, never a reply or forward - a conversation with a partner must not look like a template), with the same
    /// subject template, that the model sorted consistently (80%+ into one category). Only mails no rule covers yet, nothing
    /// suspicious, nothing the owner corrected by hand. Rules for other mails can still be written by hand.
    /// </summary>
    public static List<RuleSuggestion> Suggest(List<MailRow> mails, List<FastRule> rules, double costPerMail)
    {
        var active = rules.Where(r => r.Enabled).ToList();
        var pool = mails.Where(m => m.Status == "analyzed" && m.RuleId is null && !m.Suspicious && !m.Corrected
                                    && m.Direction == "received" && m.TopicId is not null && m.TopicId != "unsorted"
                                    && IsAutomaticSender(Address(m.FromAddr)) && !ReplyPrefix.IsMatch(m.Subject ?? "")
                                    && Match(active, m.Subject, m.FromAddr) is null);
        var result = new List<RuleSuggestion>();
        foreach (var group in pool.GroupBy(m => (key: Key(m.Subject), domain: Domain(m.FromAddr))))
        {
            var list = group.ToList();
            if (list.Count < 3 || group.Key.domain.Length == 0) continue;

            var top = list.GroupBy(m => m.TopicId!).OrderByDescending(g => g.Count()).First();
            var share = top.Count() / (double)list.Count;
            if (share < 0.8) continue;

            var subject = CommonPrefix(list.Select(m => m.Subject).ToList());
            if (subject.Length < 8) continue;

            var addresses = list.Select(m => Address(m.FromAddr)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var oneAddress = addresses.Count == 1;
            result.Add(new RuleSuggestion
            {
                SubjectContains = subject,
                SenderContains = oneAddress ? addresses[0] : "@" + group.Key.domain,
                SenderIsAddress = oneAddress,
                TopicId = top.Key, TopicShare = share, Count = list.Count, Example = list[0].Subject,
                EstSaving = list.Count * costPerMail
            });
        }
        return result.OrderByDescending(s => s.Count).Take(12).ToList();
    }
}
