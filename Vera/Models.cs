using System.Text.Json.Serialization;

public class Topic
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>How the report treats this topic: full (own section) | brief (short bullet in "Notices") | count (one line).</summary>
    public string ReportStyle { get; set; } = "full";
    /// <summary>create = may open new projects | existing = may only point at a known project | none = never a project (and never a state change).</summary>
    public string ProjectMode { get; set; } = "create";
}

/// <summary>A mail as delivered by an IMailSource (JSON file today, Outlook/Graph later).</summary>
/// <remarks>Direction is "received" or "sent" (sent = written by the mailbox owner). To and Cc = recipient display names, separated by ";".</remarks>
public record SourceMail(string Id, string ConversationId, string ReceivedAt, string From, string Subject, string Body,
    string To = "", string Direction = "received",
    string MessageId = "", string EntryId = "", string StoreId = "", string Cc = "");

public class MailRow
{
    public string Id { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string ReceivedAt { get; set; } = "";
    public string FromAddr { get; set; } = "";
    public string? ToAddr { get; set; }
    public string? CcAddr { get; set; }            // recipients in copy (null = not recorded yet: mails read before CC was captured)
    public string Direction { get; set; } = "received";
    public string? MessageId { get; set; }         // internet message id: survives moves between folders (used to find the mail in Outlook)
    public string? EntryId { get; set; }           // Outlook entry id: fast path, changes when the mail is moved
    public string? StoreId { get; set; }
    public long? RuleId { get; set; }              // set when a fast rule sorted this mail (no model call)
    public bool Corrected { get; set; }            // the owner fixed category/project by hand (see corrections)
    public string? Project { get; set; }
    public string? State { get; set; }
    public string? Hint { get; set; }              // suggested standard handling (a suggestion, not a fact from the mail)
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string? TopicId { get; set; }
    public string? Confidence { get; set; }
    public string? Summary { get; set; }
    public bool Suspicious { get; set; }
    public string? SuspiciousReason { get; set; }
    public string Status { get; set; } = "new";   // new | analyzed | failed
    public string? Error { get; set; }
}

public static class MailKinds
{
    private static readonly System.Text.RegularExpressions.Regex AutoReply = new(
        @"^\s*(automatic reply|automatische antwort|out of office|abwesenheit|undeliverable|unzustellbar|delivery status notification|autoreply)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Out-of-office answers and delivery notices: nobody replies to those.</summary>
    public static bool IsAutoReply(string? subject) => !string.IsNullOrEmpty(subject) && AutoReply.IsMatch(subject);
}

public class ItemRow
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";        // decision_made | open_decision | action
    public string Text { get; set; } = "";
    public string? Owner { get; set; }
    public string? Due { get; set; }
    public string Status { get; set; } = "open";  // open | resolved | recorded (decision_made)
    public string? TopicId { get; set; }
    public string? MailId { get; set; }
    public string? CreatedAt { get; set; }
    public string? ResolvedByMailId { get; set; }
    public string? ResolvedAt { get; set; }
    public string? SnoozeUntil { get; set; }       // hidden from the Today list until this date (yyyy-MM-dd)
    public string? Involvement { get; set; }       // owner_does | owner_waits | others_only | null (see FindingRules)
    public string? MaybeResolvedBy { get; set; }   // a mail that looks like the answer but belongs to another thread/project: only a suggestion
    public string? SupersededBy { get; set; }      // decision_made only: the mail whose decision replaced this one (the decision stays on record)
}

/// <summary>The written-up memory of one project (see ProjectSummary). Kept apart from the projects so it survives "Re-analyze all".</summary>
public class ProjectSummaryRow
{
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
    public string At { get; set; } = "";           // UTC, when it was written
    public int Mails { get; set; }                 // how many mails of the project it was written from
}

/// <summary>A project / engagement / support case discovered from the mails, with its latest known state.</summary>
public class ProjectRow
{
    public string Name { get; set; } = "";
    public string? Category { get; set; }          // = topic id
    public string? Description { get; set; }
    public string State { get; set; } = "unknown"; // new | in_progress | waiting_for_others | resolved | unknown
    public string? StateSince { get; set; }
    public string? LastActivity { get; set; }
    public string? Parties { get; set; }           // JSON: [{"role": "...", "name": "..."}], merged over all mails
}

// ---- Structured result Claude returns for each mail ----

public class MailAnalysis
{
    [JsonPropertyName("topic_id")] public string TopicId { get; set; } = "unsorted";
    [JsonPropertyName("confidence")] public string Confidence { get; set; } = "low";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("suspicious")] public bool Suspicious { get; set; }
    [JsonPropertyName("suspicious_reason")] public string SuspiciousReason { get; set; } = "";
    [JsonPropertyName("project")] public string Project { get; set; } = "";
    [JsonPropertyName("project_description")] public string ProjectDescription { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "unknown";
    [JsonPropertyName("parties")] public List<Party> Parties { get; set; } = [];
    [JsonPropertyName("routing_hint")] public string RoutingHint { get; set; } = "";
    [JsonPropertyName("new_items")] public List<NewItem> NewItems { get; set; } = [];
    [JsonPropertyName("resolved_item_ids")] public List<long> ResolvedItemIds { get; set; } = [];
    [JsonPropertyName("superseded_decision_ids")] public List<long> SupersededDecisionIds { get; set; } = [];
}

// ---- Fast rules: a mail that matches a pattern the owner defined is sorted without a model call ----

public class FastRule
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? SubjectContains { get; set; }
    public string? SenderContains { get; set; }    // matched against the sender's real address, never the display name
    public string TopicId { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public record FastRuleInput(long? Id, string? Name, string? SubjectContains, string? SenderContains, string TopicId, bool? Enabled);

/// <summary>A pattern found in already analyzed mails that would be worth a rule.</summary>
public class RuleSuggestion
{
    public string SubjectContains { get; set; } = "";
    public string SenderContains { get; set; } = "";
    public bool SenderIsAddress { get; set; }      // true = one exact address, false = a whole domain
    public string TopicId { get; set; } = "";
    public double TopicShare { get; set; }         // how consistently these mails were sorted into that category
    public int Count { get; set; }
    public string Example { get; set; } = "";
    public double EstSaving { get; set; }          // what the model calls for these mails cost (estimate)
}

// ---- Token usage and cost ----

/// <summary>One model call. Only tokens are stored; money is computed at read time so a price change applies to the whole history.</summary>
public class UsageRow
{
    public long Id { get; set; }
    public string At { get; set; } = "";           // UTC, ISO 8601
    public string Purpose { get; set; } = "";      // analysis | report
    public string? Reference { get; set; }         // mail id, or "daily 2026-12-15"
    public string Model { get; set; } = "";
    public long InputTokens { get; set; }          // fresh (uncached) input
    public long OutputTokens { get; set; }         // includes the model's thinking
    public long CacheReadTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    public long Millis { get; set; }
}

/// <summary>US dollars per million tokens. CacheRead/CacheWrite fall back to 10% / 125% of Input when not set.</summary>
public class ModelPrice
{
    public double Input { get; set; }
    public double Output { get; set; }
    public double? CacheRead { get; set; }
    public double? CacheWrite { get; set; }
}

// ---- Knowledge the owner teaches the assistant (survives a re-analysis) ----

/// <summary>The owner's own directory: e.g. "Frank Schirrmann" = product_management, title "PM software".</summary>
public class KnownParty
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "person";       // person | organization
    public string Role { get; set; } = "other";        // one of Roles.All; "ignore" hides the name from reports
    public string? Title { get; set; }                 // free text, e.g. "team lead service"
    public string? Notes { get; set; }
}

public static class Roles
{
    public static readonly string[] All =
        ["customer", "sales", "dealer", "integration_partner", "isv", "fae", "rnd", "product_management",
         "professional_services", "service_support", "other", "ignore"];
}

public class RuleRow
{
    public long Id { get; set; }
    public string Text { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public class CorrectionRow
{
    public long Id { get; set; }
    public string MailId { get; set; } = "";
    public string? TopicId { get; set; }
    public string? Project { get; set; }
    public string? Subject { get; set; }
    public string? FromAddr { get; set; }
    public string? CreatedAt { get; set; }
}

public record Knowledge(List<KnownParty> Parties, List<RuleRow> Rules, List<CorrectionRow> Corrections);
public record ResolvedParty(string Name, string Role, string? Title, bool Known);
public record PartyInput(string Name, string? Kind, string Role, string? Title, string? Notes);
public record RuleInput(string Text);
public record CorrectionInput(string TopicId, string? Project);

// ---- Working with findings: what the owner decided, and what was done to the mailbox ----

public record ItemMarkInput(string Status, string? Until);              // status: done | dismissed | snoozed
public record ProjectNameInput(string Name);
public record ProjectRenameInput(string From, string To);                  // a new name, or the name of another project = merge
public record BulkMarkInput(List<long> Ids, string Status, string? Until);   // the tidy-up: many findings at once
public record BulkReopenInput(List<long> Ids);                              // ... and its undo
public record MailboxActInput(string Action, List<string> MailIds);     // action: mark-read | archive
public record ParkInput(string Scope, string? Note);                    // scope: item (this finding and its thread) | project
// ---- The morning run: the scheduled "analyze new mails + write the reports", and what it brought ----

public class BriefSettings
{
    public bool Enabled { get; set; }                  // OFF until the owner switches it on: a run costs money
    public string Time { get; set; } = "07:30";        // local time after which the day's run starts (as soon as the app and Outlook are up)
    public bool WorkdaysOnly { get; set; } = true;
    public bool DailyReport { get; set; } = true;      // covers the time since the previous run, until today
    public bool WeeklyReport { get; set; } = true;     // last week's report, written by the first run of a new week
    public bool DraftInOutlook { get; set; } = true;   // also leave the brief as a DRAFT in Outlook's Drafts folder (addressed to the owner, never sent)
}

/// <summary>The automatic "analyze new mails": every <c>IntervalMinutes</c>, but only inside the active hours.</summary>
public class AutoAnalyzeSettings
{
    public bool Enabled { get; set; }                  // off until switched on: analysis costs money
    public int IntervalMinutes { get; set; } = 30;
    public string ActiveFrom { get; set; } = "07:00";
    public string ActiveTo { get; set; } = "19:00";
    public bool WorkdaysOnly { get; set; } = true;
}

public class DataSettings
{
    public int ReanalyzeDays { get; set; } = 14;       // how many days of mails "Re-analyze all" reads (and the longest look-back of a normal run)
}

/// <summary>The address of the INSTALLED copy. Null = as the installer set it. A development session takes its address from its launch profile.</summary>
public class ServerSettings
{
    public string? Host { get; set; }
    public int? Port { get; set; }
}

/// <summary>One run of the mail analysis, whoever started it (you, the timer, the morning run, "Re-analyze all").</summary>
public class IngestRunRow
{
    public long Id { get; set; }
    public string At { get; set; } = "";               // UTC, when it started
    public string StartedBy { get; set; } = "";        // manual | auto | morning | reanalyze
    public int Found { get; set; }                     // mails that needed analysis
    public int Analyzed { get; set; }
    public int Failed { get; set; }
    public int ByRule { get; set; }                    // sorted by a fast rule, no model call
    public int NewItems { get; set; }                  // findings created
    public double Seconds { get; set; }
    public string? Error { get; set; }
}

public record AutoAnalyzeInput(bool Enabled, int IntervalMinutes, string ActiveFrom, string ActiveTo, bool WorkdaysOnly);
public record DataSettingsInput(int ReanalyzeDays);

/// <summary>What the owner typed in Settings about who they are. Everything is optional: VERA fills the gaps from the sent mails.</summary>
public class IdentitySettings
{
    public string? Name { get; set; }                  // "Jane Doe" (empty = taken from appsettings or from the sent mails)
    public List<string> Aliases { get; set; } = [];    // other ways the name is written, or a first name that is safe to use on its own
    public List<string> Addresses { get; set; } = [];
}
public record IdentitySettingsInput(string? Name, List<string>? Aliases, List<string>? Addresses);
public record ServerSettingsInput(string Host, int Port);

public record BriefSettingsInput(bool Enabled, string Time, bool WorkdaysOnly, bool DailyReport, bool WeeklyReport, bool DraftInOutlook);

public class BriefRunRow
{
    public long Id { get; set; }
    public string StartedBy { get; set; } = "";        // schedule | manual
    public string Day { get; set; } = "";              // local date, yyyy-MM-dd
    public string Started { get; set; } = "";          // UTC, same format as mail times
    public string? Finished { get; set; }
    public string Since { get; set; } = "";            // UTC: mails and findings from this moment on count as "new" in this brief
    public string Status { get; set; } = "running";    // running | ok | partial (a report failed) | failed
    public int MailsAnalyzed { get; set; }
    public int MailsFailed { get; set; }
    public int MailsByRule { get; set; }
    public string? Reports { get; set; }               // JSON array of report file names
    public string? Draft { get; set; }                 // subject of the draft this run left in Outlook (null = none)
    public string? Error { get; set; }
}

public record DraftRequest(string? Instruction);                        // optional: what the owner wants the reply to say
public record DraftCreateInput(string MailId, string Body, bool ReplyAll, long? DraftId);

/// <summary>What the model returns for a reply draft. Only text: recipients and subject are Outlook's business, never the model's.</summary>
public class DraftOutput
{
    [JsonPropertyName("body")] public string Body { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "";
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";   // assumptions and placeholders the owner should check
}

/// <summary>
/// "Handled elsewhere (a phone call, someone else's job) - show it again when something new arrives." While a park is active its findings
/// are hidden from Today and from the reports. A new received mail in the same project or thread releases it; the note is then shown
/// next to the findings as context, until the owner acknowledges it.
/// </summary>
public class ParkRow
{
    public long Id { get; set; }
    public string At { get; set; } = "";             // UTC, same format as mail times so they compare as text
    public string? Note { get; set; }
    public string Scope { get; set; } = "item";
    public string? Project { get; set; }
    public string MailIds { get; set; } = "[]";      // JSON: the mails of the thread / project at the time of parking
    public string ConversationIds { get; set; } = "[]";
    public string? ReleasedAt { get; set; }
    public string? ReleasedBy { get; set; }          // id of the mail that released it (null = brought back by hand)
    public bool Acknowledged { get; set; }
}

/// <summary>A decision about a finding ("done", "not relevant", "snoozed"). Stored apart from the items so it survives a re-analysis.</summary>
public class ItemMark
{
    public long Id { get; set; }
    public string MailId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Until { get; set; }
    public string At { get; set; } = "";
}

/// <summary>One change made to the owner's mailbox by a button. Kept so a batch can be undone.</summary>
public class MailboxActionRow
{
    public long Id { get; set; }
    public string Batch { get; set; } = "";
    public string At { get; set; } = "";
    public string Action { get; set; } = "";
    public string MailId { get; set; } = "";
    public bool Ok { get; set; }
    public string? Detail { get; set; }
    public string? FromFolderId { get; set; }
    public string? FromStoreId { get; set; }
    public bool Undone { get; set; }
}

/// <summary>A name the model found in the mails that is not in the owner's directory yet.</summary>
public class PartyCandidate
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string GuessedRole { get; set; } = "other";
    public List<string> Projects { get; set; } = [];
}

/// <summary>Someone involved in a project: role = customer | sales | dealer | integration_partner | isv | fae | rnd | product_management | professional_services | service_support | other.</summary>
public class Party
{
    [JsonPropertyName("role")] public string Role { get; set; } = "other";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";   // person | organization ("" = not recorded)
}

public class NewItem
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("owner")] public string Owner { get; set; } = "";
    [JsonPropertyName("due")] public string Due { get; set; } = "";
    /// <summary>owner_does | owner_waits | others_only | "" - how the finding relates to the mailbox owner (settled by FindingRules.ApplyInvolvement).</summary>
    [JsonPropertyName("involvement")] public string Involvement { get; set; } = "";
}
