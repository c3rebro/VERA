using System.Text.RegularExpressions;

/// <summary>One sender as it appears in the sent mails ("Last, First &lt;address&gt;") and how many mails it wrote.</summary>
public class SenderCount
{
    public string FromAddr { get; set; } = "";
    public int N { get; set; }
}

/// <summary>What the program was told about the owner in appsettings.json (Assistant:OwnerName, OwnerAliases, OwnerAddresses).</summary>
public record IdentityConfig(string? Name, string[] Aliases, string[] Addresses);

/// <summary>
/// Who "the owner" (the person whose mailbox this is) is. ONE definition, used by everything that has to tell "that is me" from "that is
/// somebody else": the analysis prompt, the Today list, the reports and the drafts.
///
/// It is put together from three sources, strongest first: what the owner typed in Settings, what appsettings.json says, and what the sent
/// mails show (the address that sends most of them, and the names written next to it). A first name alone never identifies the owner:
/// other people share it. A single word counts only when the owner listed it as an alias on purpose.
/// </summary>
public sealed class OwnerIdentity
{
    /// <summary>The name used while nothing is known about the owner.</summary>
    public const string Unknown = "the mailbox owner";

    private static readonly HashSet<string> Titles = ["dr", "prof", "herr", "frau", "mr", "mrs", "ms"];
    private static readonly HashSet<string> Generic = ["you", "me", "i", "myself", "owner", "mailbox owner", "the mailbox owner"];
    private static readonly Regex Separators = new(@"\s*(?:;|/|&|\band\b|\bund\b)\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Where the newest message of a mail ends and the quoted history starts.
    private static readonly Regex QuotedHistory = new(
        @"(?mi)^(\s*>|von:|from:|am .{3,80} schrieb|on .{3,80} wrote|-{3,}\s*(original|urspr)|gesendet:|sent:)", RegexOptions.Compiled);

    private readonly List<HashSet<string>> _fullNames = [];   // name parts of every name with two or more words
    private readonly HashSet<string> _singleNames = [];       // one-word aliases: only the ones the owner chose
    private readonly Regex? _mention;

    public string DisplayName { get; }
    public IReadOnlyList<string> Aliases { get; }
    public IReadOnlyList<string> Addresses { get; }

    /// <summary>False while there is neither a name of two words nor an address: then nothing can be told about who is addressed.</summary>
    public bool IsKnown => _fullNames.Count > 0 || Addresses.Count > 0;

    public OwnerIdentity(string? displayName, IEnumerable<string>? aliases = null, IEnumerable<string>? addresses = null)
    {
        var name = Readable(displayName);
        DisplayName = IsPlaceholder(name) ? Unknown : name;
        Aliases = (aliases ?? []).Select(a => a.Trim().Trim('"')).Where(a => a.Length > 0 && !IsPlaceholder(a))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Addresses = (addresses ?? []).Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Contains('@')).Distinct().ToList();

        var words = new HashSet<string>();
        foreach (var n in (DisplayName == Unknown ? [] : new[] { DisplayName }).Concat(Aliases))
        {
            var t = Tokens(n);
            if (t.Count >= 2) _fullNames.Add(t);
            else if (t.Count == 1) _singleNames.Add(t.First());
            foreach (var w in t.Where(w => w.Length >= 3)) words.Add(w);
        }
        if (words.Count > 0)
            _mention = new Regex(@"\b(?:" + string.Join("|", words.Select(Regex.Escape)) + @")\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // The full name in both spellings ("Jane Doe", "Doe, Jane") - never a first name alone - for "speak of the owner as you".
        var spellings = new List<string>();
        foreach (var n in (DisplayName == Unknown ? [] : new[] { DisplayName }).Concat(Aliases))
        {
            if (Tokens(n).Count < 2) continue;
            spellings.Add(n);
            var words2 = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words2.Length == 2 && !n.Contains(',')) spellings.Add($"{words2[1]}, {words2[0]}");
        }
        if (spellings.Count > 0)
            _fullName = new Regex(@"(?<![\p{L}\p{N}])(?:" + string.Join("|", spellings.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Length).Select(Regex.Escape))
                + @")(?<s>['’]s)?(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    private readonly Regex? _fullName;

    /// <summary>
    /// "Answer Jane Doe's question" -> "Answer your question", "Tell Jane Doe if ..." -> "Tell you if ...". Only the FULL name is replaced, never a first
    /// name alone. The model is asked to write "you" itself; this makes it certain (used for the text of findings, which the owner reads as tasks).
    /// </summary>
    public string SpeakOfOwnerAsYou(string? text)
    {
        if (string.IsNullOrEmpty(text) || _fullName is null) return text ?? "";
        return _fullName.Replace(text, m =>
        {
            var word = m.Groups["s"].Success ? "your" : "you";
            var startsSentence = m.Index == 0 || Regex.IsMatch(text[..m.Index], @"[.!?:]\s*$");
            return startsSentence ? char.ToUpperInvariant(word[0]) + word[1..] : word;
        });
    }

    // ------------------------------------------------------------------ names

    private static bool IsPlaceholder(string? name) => string.IsNullOrWhiteSpace(name) || Generic.Contains(name.Trim().ToLowerInvariant());

    /// <summary>"Doe, Jane" -> "Jane Doe". Anything else is only trimmed.</summary>
    public static string Readable(string? name)
    {
        var n = (name ?? "").Trim().Trim('"').Trim();
        var parts = n.Split(',');
        return parts.Length == 2 && parts.All(p => p.Trim().Length > 0) && !n.Contains('@') ? $"{parts[1].Trim()} {parts[0].Trim()}" : n;
    }

    /// <summary>The words of a name, without titles and without anything in brackets ("Doe, Jane (Example Corp)" -> doe, jane).</summary>
    private static HashSet<string> Tokens(string? text) =>
        Regex.Matches(Regex.Replace((text ?? "").ToLowerInvariant(), @"\([^)]*\)", " "), @"\p{L}{2,}").Select(m => m.Value).Where(t => !Titles.Contains(t)).ToHashSet();

    /// <param name="mayHaveExtraWords">
    /// True: the known name plus at most two more words is the owner ("Jane Doe Example Corp"). False for text with a comma: that is either
    /// "Last, First" (the same words, nothing more) or a list of people, and a list must not turn two other people into the owner.
    /// </param>
    private bool NameMatches(string name, bool mayHaveExtraWords = true)
    {
        var t = Tokens(name);
        if (t.Count == 0) return false;
        if (t.Count == 1) return _singleNames.Contains(t.First());
        return _fullNames.Any(f => mayHaveExtraWords ? f.IsSubsetOf(t) && t.Count <= f.Count + 2 : f.SetEquals(t));
    }

    /// <summary>
    /// Is this text (the "owner" of a finding, one name, or a list of names) the mailbox owner? "Jane Doe", "Doe, Jane" and "you" are,
    /// "John Smith, Jane Doe" and "John Smith / Jane Doe" contain the owner, "Jane" alone is not unless it was listed as an alias.
    /// </summary>
    public bool IsOwnerName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var raw in Separators.Split(text))
        {
            var part = raw.Trim().Trim('"');
            if (part.Length == 0) continue;
            if (Generic.Contains(part.ToLowerInvariant()) || NameMatches(part, mayHaveExtraWords: !part.Contains(','))) return true;
            if (part.Contains(','))   // "John Smith, Jane Doe": a list, unless the whole part was one "Last, First" name (checked above)
                foreach (var sub in part.Split(','))
                {
                    var s = sub.Trim();
                    if (Generic.Contains(s.ToLowerInvariant()) || NameMatches(s)) return true;
                }
        }
        return false;
    }

    // ------------------------------------------------------------------ mails

    /// <summary>Is the owner in this recipient list ("Rivera, Alex; Doe, Jane")? By address, or by the full name.</summary>
    public bool ListsOwner(string? recipients)
    {
        if (string.IsNullOrWhiteSpace(recipients)) return false;
        foreach (var entry in recipients.Split(';'))
        {
            var e = entry.Trim();
            if (e.Length == 0) continue;
            if (Addresses.Any(a => e.Contains(a, StringComparison.OrdinalIgnoreCase))) return true;
            var shown = Regex.Replace(e, @"<[^>]*>", "").Trim().Trim('"');
            if (NameMatches(shown, mayHaveExtraWords: !shown.Contains(','))) return true;
        }
        return false;
    }

    /// <summary>
    /// How the owner takes part in a mail: sender (the owner wrote it) | to | cc | not_listed (a recipient list is known and the owner is not
    /// in it: a distribution list, a shared mailbox) | unknown (cannot be told: no CC recorded, or the owner is not known).
    /// </summary>
    public string RoleIn(string direction, string? to, string? cc)
    {
        if (direction == "sent") return "sender";
        if (!IsKnown) return "unknown";
        if (ListsOwner(to)) return "to";
        if (ListsOwner(cc)) return "cc";
        return string.IsNullOrWhiteSpace(cc) ? "unknown" : "not_listed";
    }

    /// <summary>Does the newest message of the mail (not the quoted history) name the owner, for example in the greeting?</summary>
    public bool Mentions(string? body)
    {
        if (_mention is null || string.IsNullOrEmpty(body)) return false;
        var text = body;
        var quote = QuotedHistory.Match(body);
        if (quote.Success && quote.Index > 20) text = body[..quote.Index];
        if (text.Length > 4000) text = text[..4000];
        return _mention.IsMatch(text);
    }

    // ------------------------------------------------------------------ for the prompts

    /// <summary>One sentence for the prompts: who the owner is, how the name may be written, which addresses are theirs.</summary>
    public string PromptLine()
    {
        if (!IsKnown && DisplayName == Unknown) return "The mailbox owner is the mailbox owner (the name has not been configured).";
        var s = $"The mailbox owner is {DisplayName}";
        if (Aliases.Count > 0) s += $" (also written: {string.Join("; ", Aliases.Select(a => $"\"{a}\""))})";
        if (Addresses.Count > 0) s += $", e-mail: {string.Join(", ", Addresses)}";
        return s + ".";
    }

    // ------------------------------------------------------------------ building it

    private static string NameOf(string from)
    {
        var name = Regex.Match(from ?? "", @"^\s*""?(.*?)""?\s*<").Groups[1].Value.Trim();
        return name.StartsWith('/') ? "" : name;   // Outlook sometimes returns an internal Exchange path instead of a name
    }

    /// <summary>
    /// The owner is the address that sends most of the sent mails; the names written next to that address are the owner's names.
    /// <paramref name="name"/> (settings or appsettings) wins over what the mails show.
    /// </summary>
    public static OwnerIdentity Build(string? name, IEnumerable<string>? aliases, IEnumerable<string>? addresses, IEnumerable<SenderCount> sentSenders)
    {
        var senders = sentSenders
            .Select(s => (Address: FastRuleEngine.Address(s.FromAddr).ToLowerInvariant(), Name: NameOf(s.FromAddr), s.N))
            .Where(x => x.Address.Contains('@') && !x.Address.StartsWith("/o=", StringComparison.Ordinal))
            .ToList();
        var top = senders.GroupBy(x => x.Address).OrderByDescending(g => g.Sum(x => x.N)).FirstOrDefault();
        var seenNames = top?.Where(x => x.Name.Length > 0).GroupBy(x => x.Name).OrderByDescending(g => g.Sum(x => x.N)).Select(g => g.Key).ToList() ?? [];

        var configured = IsPlaceholder(name) ? null : name;
        return new OwnerIdentity(
            configured ?? seenNames.FirstOrDefault(),
            (aliases ?? []).Concat(seenNames),
            (addresses ?? []).Concat(top is null ? [] : [top.Key]));
    }
}
