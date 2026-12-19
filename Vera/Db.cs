using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;

public class Db
{
    private readonly string _connectionString;

    public Db(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        DefaultTypeMap.MatchNamesWithUnderscores = true;

        using var c = Open();
        c.Execute("""
            CREATE TABLE IF NOT EXISTS topics (
                id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS mails (
                id TEXT PRIMARY KEY, conversation_id TEXT, received_at TEXT NOT NULL,
                from_addr TEXT, to_addr TEXT, direction TEXT NOT NULL DEFAULT 'received', subject TEXT, body TEXT,
                topic_id TEXT, confidence TEXT, summary TEXT,
                suspicious INTEGER NOT NULL DEFAULT 0, suspicious_reason TEXT,
                status TEXT NOT NULL DEFAULT 'new', error TEXT);
            CREATE TABLE IF NOT EXISTS items (
                id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, text TEXT NOT NULL,
                owner TEXT, due TEXT, status TEXT NOT NULL, topic_id TEXT, mail_id TEXT,
                created_at TEXT, resolved_by_mail_id TEXT, resolved_at TEXT);
            CREATE TABLE IF NOT EXISTS projects (
                name TEXT PRIMARY KEY COLLATE NOCASE, category TEXT, description TEXT,
                state TEXT NOT NULL DEFAULT 'unknown', state_since TEXT, last_activity TEXT);
            CREATE TABLE IF NOT EXISTS known_parties (
                id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                kind TEXT NOT NULL DEFAULT 'person', role TEXT NOT NULL, title TEXT, notes TEXT);
            CREATE TABLE IF NOT EXISTS rules (
                id INTEGER PRIMARY KEY AUTOINCREMENT, text TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS corrections (
                id INTEGER PRIMARY KEY AUTOINCREMENT, mail_id TEXT NOT NULL UNIQUE, topic_id TEXT, project TEXT,
                subject TEXT, from_addr TEXT, created_at TEXT);
            CREATE TABLE IF NOT EXISTS usage_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, purpose TEXT NOT NULL, reference TEXT, model TEXT NOT NULL,
                input_tokens INTEGER NOT NULL, output_tokens INTEGER NOT NULL,
                cache_read_tokens INTEGER NOT NULL DEFAULT 0, cache_write_tokens INTEGER NOT NULL DEFAULT 0,
                millis INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS fast_rules (
                id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, subject_contains TEXT, sender_contains TEXT,
                topic_id TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS item_marks (
                id INTEGER PRIMARY KEY AUTOINCREMENT, mail_id TEXT NOT NULL, kind TEXT NOT NULL, text TEXT NOT NULL,
                status TEXT NOT NULL, until TEXT, at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS mailbox_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT, batch TEXT NOT NULL, at TEXT NOT NULL, action TEXT NOT NULL, mail_id TEXT NOT NULL,
                ok INTEGER NOT NULL, detail TEXT, from_folder_id TEXT, from_store_id TEXT, undone INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS parks (
                id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, note TEXT, scope TEXT NOT NULL, project TEXT,
                mail_ids TEXT NOT NULL, conversation_ids TEXT NOT NULL,
                released_at TEXT, released_by TEXT, acknowledged INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS drafts (
                id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, item_id INTEGER, mail_id TEXT NOT NULL, language TEXT,
                instruction TEXT, body TEXT, notes TEXT, created INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS settings (name TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_aliases (alias TEXT PRIMARY KEY COLLATE NOCASE, canonical TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS mail_counts (
                day TEXT NOT NULL, grp TEXT NOT NULL, n INTEGER NOT NULL, PRIMARY KEY (day, grp));
            CREATE TABLE IF NOT EXISTS project_summaries (
                name TEXT PRIMARY KEY COLLATE NOCASE, text TEXT NOT NULL, at TEXT NOT NULL, mails INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS ingest_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, started_by TEXT NOT NULL,
                found INTEGER NOT NULL DEFAULT 0, analyzed INTEGER NOT NULL DEFAULT 0, failed INTEGER NOT NULL DEFAULT 0,
                by_rule INTEGER NOT NULL DEFAULT 0, new_items INTEGER NOT NULL DEFAULT 0, seconds REAL NOT NULL DEFAULT 0, error TEXT);
            CREATE TABLE IF NOT EXISTS brief_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT, started_by TEXT NOT NULL, day TEXT NOT NULL, started TEXT NOT NULL, finished TEXT,
                since TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'running',
                mails_analyzed INTEGER NOT NULL DEFAULT 0, mails_failed INTEGER NOT NULL DEFAULT 0, mails_by_rule INTEGER NOT NULL DEFAULT 0,
                reports TEXT, draft TEXT, error TEXT);
            """);

        // Migrate databases created by an earlier version of this PoC.
        foreach (var ddl in new[]
                 {
                     "ALTER TABLE mails ADD COLUMN to_addr TEXT",
                     "ALTER TABLE mails ADD COLUMN direction TEXT NOT NULL DEFAULT 'received'",
                     "ALTER TABLE mails ADD COLUMN project TEXT",
                     "ALTER TABLE mails ADD COLUMN state TEXT",
                     "ALTER TABLE mails ADD COLUMN hint TEXT",
                     "ALTER TABLE projects ADD COLUMN parties TEXT",
                     "ALTER TABLE mails ADD COLUMN corrected INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE topics ADD COLUMN report_style TEXT NOT NULL DEFAULT 'full'",
                     "ALTER TABLE topics ADD COLUMN project_mode TEXT NOT NULL DEFAULT 'create'",
                     "ALTER TABLE mails ADD COLUMN rule_id INTEGER",
                     "ALTER TABLE mails ADD COLUMN message_id TEXT",
                     "ALTER TABLE mails ADD COLUMN entry_id TEXT",
                     "ALTER TABLE mails ADD COLUMN store_id TEXT",
                     "ALTER TABLE items ADD COLUMN snooze_until TEXT",
                     "ALTER TABLE brief_runs ADD COLUMN draft TEXT",
                     "ALTER TABLE mails ADD COLUMN cc_addr TEXT",
                     "ALTER TABLE items ADD COLUMN involvement TEXT",
                     "ALTER TABLE items ADD COLUMN maybe_resolved_by TEXT",
                     "ALTER TABLE items ADD COLUMN superseded_by TEXT"
                 })
        {
            try { c.Execute(ddl); } catch (SqliteException) { /* column already exists */ }
        }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    /// <summary>A consistent copy of the whole database into a new file (SQLite online backup: safe while other connections write).</summary>
    public void BackupTo(string path)
    {
        using var source = Open();
        var targetString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using (var target = new SqliteConnection(targetString))
        {
            target.Open();
            source.BackupDatabase(target);
        }
        SqliteConnection.ClearPool(new SqliteConnection(targetString));   // release the file so it can be renamed
    }

    public void Reset()
    {
        using var c = Open();
        c.Execute("DELETE FROM items; DELETE FROM mails; DELETE FROM topics; DELETE FROM projects; DELETE FROM sqlite_sequence WHERE name='items';");
    }

    public void UpsertTopics(IEnumerable<Topic> topics)
    {
        using var c = Open();
        foreach (var t in topics)
            c.Execute("""
                INSERT INTO topics(id, name, description, report_style, project_mode)
                VALUES(@Id, @Name, @Description, @ReportStyle, @ProjectMode)
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, description = excluded.description,
                    report_style = excluded.report_style, project_mode = excluded.project_mode
                """, t);
    }

    public void InsertMailIfMissing(SourceMail m)
    {
        using var c = Open();
        c.Execute("""
            INSERT OR IGNORE INTO mails(id, conversation_id, received_at, from_addr, to_addr, cc_addr, direction, subject, body, status,
                                        message_id, entry_id, store_id)
            VALUES(@Id, @ConversationId, @ReceivedAt, @From, @To, @Cc, @Direction, @Subject, @Body, 'new', @MessageId, @EntryId, @StoreId)
            """, m);
        // Mails the assistant already knows get fresh locators (a mail moved to the Archive has a new entry id) - no model call involved.
        c.Execute("UPDATE mails SET message_id = @MessageId, entry_id = @EntryId, store_id = @StoreId WHERE id = @Id AND @EntryId <> ''", m);
        // ... and the CC list, for mails that were read before CC was captured (it cannot change afterwards).
        c.Execute("UPDATE mails SET cc_addr = @Cc WHERE id = @Id AND cc_addr IS NULL", m);
    }

    // ------------------------------------------------------------------ who the owner is

    /// <summary>What appsettings.json says about the owner. Set once at startup.</summary>
    public IdentityConfig ConfiguredIdentity { get; set; } = new(null, [], []);

    public IdentitySettings LoadIdentitySettings() => LoadSetting<IdentitySettings>("identity");
    public void SaveIdentitySettings(IdentitySettings s) => SaveSetting("identity", s);

    /// <summary>The senders of the mails the owner wrote, with their counts (one row per distinct "Name &lt;address&gt;").</summary>
    public List<SenderCount> SentSenders()
    {
        using var c = Open();
        return c.Query<SenderCount>("SELECT from_addr, COUNT(*) AS n FROM mails WHERE direction = 'sent' GROUP BY from_addr").ToList();
    }

    /// <summary>The ONE answer to "who am I": Settings, then appsettings.json, then what the sent mails show. See <see cref="OwnerIdentity"/>.</summary>
    public OwnerIdentity Identity()
    {
        var typed = LoadIdentitySettings();
        return OwnerIdentity.Build(
            string.IsNullOrWhiteSpace(typed.Name) ? ConfiguredIdentity.Name : typed.Name,
            ConfiguredIdentity.Aliases.Concat(typed.Aliases),
            ConfiguredIdentity.Addresses.Concat(typed.Addresses),
            SentSenders());
    }

    /// <summary>Ids of the findings still open that came from mails of this conversation (the model is told to prefer them when it closes findings).</summary>
    public List<long> OpenItemIdsInConversation(string? conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return [];
        using var c = Open();
        return c.Query<long>("""
            SELECT i.id FROM items i JOIN mails m ON m.id = i.mail_id
            WHERE i.status = 'open' AND m.conversation_id = @conversationId ORDER BY i.id
            """, new { conversationId }).ToList();
    }

    public List<Topic> Topics()
    {
        using var c = Open();
        return c.Query<Topic>("SELECT * FROM topics ORDER BY id").ToList();
    }

    public List<ProjectRow> Projects()
    {
        using var c = Open();
        return c.Query<ProjectRow>("SELECT * FROM projects ORDER BY category, name").ToList();
    }

    public List<MailRow> Mails()
    {
        using var c = Open();
        return c.Query<MailRow>("SELECT * FROM mails ORDER BY received_at").ToList();
    }

    public List<MailRow> PendingMails()
    {
        using var c = Open();
        return c.Query<MailRow>("SELECT * FROM mails WHERE status IN ('new','failed') ORDER BY received_at").ToList();
    }

    public List<ItemRow> Items()
    {
        using var c = Open();
        return c.Query<ItemRow>("SELECT * FROM items ORDER BY id").ToList();
    }

    public List<ItemRow> OpenItems()
    {
        using var c = Open();
        return c.Query<ItemRow>("SELECT * FROM items WHERE status = 'open' ORDER BY id").ToList();
    }

    private class FindingOrigin
    {
        public string? TopicId { get; set; }
        public string? ConversationId { get; set; }
        public string? Project { get; set; }
    }

    /// <returns>
    /// The findings this mail closed, and the ones it only MAY have answered: they belong to another conversation and another project
    /// (see <see cref="FindingRules.MayResolve"/>), so they stay open and carry a hint for the owner.
    /// </returns>
    /// <param name="supersededDecisionIds">Decisions this mail replaces. The caller has checked them against the list it showed the model.</param>
    public (List<long> Resolved, List<long> Suggested) SaveAnalysis(MailRow mail, MailAnalysis a, string topicId, List<long> resolvedIds,
        IReadOnlyCollection<long>? supersededDecisionIds = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();

        // Project registry: reuse an existing project (case-insensitive name) or register a new one.
        // The newest mail wins the project's state; "unknown" never overwrites a known state.
        var state = a.State is "new" or "in_progress" or "waiting_for_others" or "resolved" ? a.State : "unknown";
        string? project = null;
        if (!string.IsNullOrWhiteSpace(a.Project) && topicId != "unsorted" && !a.Suspicious)
        {
            var name = ResolveAlias(c, a.Project.Trim(), tx);   // a project the owner renamed or merged keeps its new name
            c.Execute("""
                INSERT INTO projects(name, category, description, state, state_since, last_activity)
                VALUES(@name, @cat, @desc, @state, @at, @at)
                ON CONFLICT(name) DO UPDATE SET
                    last_activity = excluded.last_activity,
                    description = COALESCE(NULLIF(description, ''), excluded.description),
                    state = CASE WHEN excluded.state = 'unknown' THEN state ELSE excluded.state END,
                    state_since = CASE WHEN excluded.state = 'unknown' THEN state_since ELSE excluded.state_since END
                """, new { name, cat = topicId, desc = a.ProjectDescription, state, at = mail.ReceivedAt }, tx);
            project = c.ExecuteScalar<string>("SELECT name FROM projects WHERE name = @name", new { name }, tx);

            // Merge the parties seen in this mail into the project's party list (distinct by role + name).
            if (a.Parties.Count > 0)
            {
                var stored = c.ExecuteScalar<string?>("SELECT parties FROM projects WHERE name = @name", new { name }, tx);
                var parties = string.IsNullOrEmpty(stored) ? [] : JsonSerializer.Deserialize<List<Party>>(stored) ?? [];
                foreach (var p in a.Parties)
                {
                    if (string.IsNullOrWhiteSpace(p.Name)) continue;
                    if (!parties.Any(x => x.Role == p.Role && string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase)))
                        parties.Add(p);
                }
                c.Execute("UPDATE projects SET parties = @json WHERE name = @name", new { json = JsonSerializer.Serialize(parties), name }, tx);
            }
        }

        c.Execute("""
            UPDATE mails SET topic_id=@topicId, confidence=@conf, summary=@summary,
                suspicious=@susp, suspicious_reason=@why, project=@project, state=@state, hint=@hint,
                status='analyzed', error=NULL
            WHERE id=@id
            """,
            new
            {
                topicId, conf = a.Confidence, summary = a.Summary,
                susp = a.Suspicious ? 1 : 0, why = a.SuspiciousReason, project, state,
                hint = string.IsNullOrWhiteSpace(a.RoutingHint) ? null : a.RoutingHint.Trim(), id = mail.Id
            }, tx);

        foreach (var item in a.NewItems)
        {
            c.Execute("""
                INSERT INTO items(kind, text, owner, due, status, topic_id, mail_id, created_at, involvement)
                VALUES(@kind, @text, @owner, @due, @status, @topicId, @mailId, @createdAt, @involvement)
                """,
                new
                {
                    kind = item.Kind,
                    text = item.Text,
                    involvement = FindingRules.Clean(item.Involvement) is { Length: > 0 } involvement ? involvement : null,
                    owner = string.IsNullOrWhiteSpace(item.Owner) ? null : item.Owner,
                    due = System.Text.RegularExpressions.Regex.IsMatch(item.Due ?? "", @"^\d{4}-\d{2}-\d{2}$") ? item.Due : null,
                    status = item.Kind == "decision_made" ? "recorded" : "open",
                    topicId,
                    mailId = mail.Id,
                    createdAt = mail.ReceivedAt
                }, tx);
        }

        var closed = new List<long>();
        var suggested = new List<long>();
        foreach (var id in resolvedIds)
        {
            var origin = c.QuerySingleOrDefault<FindingOrigin>("""
                SELECT i.topic_id, m.conversation_id, m.project FROM items i LEFT JOIN mails m ON m.id = i.mail_id
                WHERE i.id = @id AND i.status = 'open'
                """, new { id }, tx);
            if (origin is null) continue;   // not open (any more)

            if (FindingRules.MayResolve(origin.ConversationId, origin.Project, origin.TopicId, mail.ConversationId, project, topicId))
            {
                c.Execute("""
                    UPDATE items SET status='resolved', resolved_by_mail_id=@mailId, resolved_at=@at
                    WHERE id=@id AND status='open'
                    """, new { mailId = mail.Id, at = mail.ReceivedAt, id }, tx);
                closed.Add(id);
            }
            else
            {
                c.Execute("UPDATE items SET maybe_resolved_by = @mailId WHERE id = @id AND status = 'open'", new { mailId = mail.Id, id }, tx);
                suggested.Add(id);
            }
        }

        // A decision that this mail replaces stays on record, but it is no longer the current one.
        foreach (var id in supersededDecisionIds ?? [])
            c.Execute("UPDATE items SET superseded_by = @mailId WHERE id = @id AND kind = 'decision_made' AND superseded_by IS NULL", new { mailId = mail.Id, id }, tx);

        tx.Commit();
        return (closed, suggested);
    }

    // ------------------------------------------------------------------ what the analysis is told about the conversation

    /// <summary>The analyzed mails of the same conversation that arrived before this one (newest first), without their text: the summaries are what is used.</summary>
    public List<MailRow> EarlierMailsInConversation(MailRow mail, int take)
    {
        if (string.IsNullOrEmpty(mail.ConversationId)) return [];
        using var c = Open();
        return c.Query<MailRow>("""
            SELECT id, conversation_id, received_at, from_addr, to_addr, direction, subject, project, summary, rule_id, status
            FROM mails
            WHERE conversation_id = @conversationId AND received_at < @receivedAt AND id <> @id AND status = 'analyzed'
            ORDER BY received_at DESC LIMIT @take
            """, new { conversationId = mail.ConversationId, receivedAt = mail.ReceivedAt, id = mail.Id, take }).ToList();
    }

    /// <summary>The decisions of a project that still stand (not replaced by a later one), newest last.</summary>
    public List<ItemRow> ActiveDecisions(string project, int take)
    {
        using var c = Open();
        var newest = c.Query<ItemRow>("""
            SELECT i.* FROM items i JOIN mails m ON m.id = i.mail_id
            WHERE i.kind = 'decision_made' AND i.superseded_by IS NULL AND m.project = @project COLLATE NOCASE
            ORDER BY i.id DESC LIMIT @take
            """, new { project, take }).ToList();
        newest.Reverse();
        return newest;
    }

    // ------------------------------------------------------------------ statistics: mail counts per day (survive Reset: they describe the mailbox, not the analysis)

    public MailCountsMeta LoadMailCountsMeta() => LoadSetting<MailCountsMeta>("mailcounts");
    public void SaveMailCountsMeta(MailCountsMeta meta) => SaveSetting("mailcounts", meta);

    /// <summary>Replaces all counts by a new count (one transaction: a reader sees the old numbers or the new ones, never a mixture).</summary>
    public void ReplaceMailCounts(IEnumerable<MailCountDay> days, MailCountsMeta meta)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        c.Execute("DELETE FROM mail_counts", transaction: tx);
        foreach (var d in days)
            c.Execute("INSERT INTO mail_counts(day, grp, n) VALUES(@day, @grp, @n)", new { day = d.Day.ToString("yyyy-MM-dd"), grp = d.Group, n = d.Count }, tx);
        c.Execute("INSERT INTO settings(name, value) VALUES('mailcounts', @json) ON CONFLICT(name) DO UPDATE SET value = excluded.value",
            new { json = JsonSerializer.Serialize(meta) }, tx);
        tx.Commit();
    }

    public List<MailCountRow> MailCountRows()
    {
        using var c = Open();
        return c.Query<MailCountRow>("SELECT day, grp, n FROM mail_counts").ToList();
    }

    /// <summary>When each stored mail arrived and what became of it - no text, so this stays cheap however many mails there are.</summary>
    public List<MailStatRow> MailsForStats(string sinceUtc)
    {
        using var c = Open();
        return c.Query<MailStatRow>("SELECT received_at, direction, status, rule_id FROM mails WHERE received_at >= @sinceUtc", new { sinceUtc }).ToList();
    }

    // ------------------------------------------------------------------ project summaries (survive Reset, like knowledge)

    public ProjectSummaryRow? GetProjectSummary(string name)
    {
        using var c = Open();
        return c.QuerySingleOrDefault<ProjectSummaryRow>("SELECT * FROM project_summaries WHERE name = @name", new { name });
    }

    public void SaveProjectSummary(ProjectSummaryRow s)
    {
        using var c = Open();
        c.Execute("INSERT INTO project_summaries(name, text, at, mails) VALUES(@Name, @Text, @At, @Mails) " +
                  "ON CONFLICT(name) DO UPDATE SET text = excluded.text, at = excluded.at, mails = excluded.mails", s);
    }

    // ------------------------------------------------------------------ learned knowledge
    // known_parties, rules and corrections are NOT touched by Reset(): the owner teaches once, re-analysis reuses it.

    public Knowledge LoadKnowledge() =>
        new(KnownParties(), Rules().Where(r => r.Enabled).ToList(), Corrections(15));

    public List<KnownParty> KnownParties()
    {
        using var c = Open();
        return c.Query<KnownParty>("SELECT * FROM known_parties ORDER BY name").ToList();
    }

    public void UpsertKnownParty(KnownParty p)
    {
        using var c = Open();
        c.Execute("""
            INSERT INTO known_parties(name, kind, role, title, notes) VALUES(@Name, @Kind, @Role, @Title, @Notes)
            ON CONFLICT(name) DO UPDATE SET kind = excluded.kind, role = excluded.role, title = excluded.title, notes = excluded.notes
            """, p);
    }

    public void DeleteKnownParty(long id)
    {
        using var c = Open();
        c.Execute("DELETE FROM known_parties WHERE id = @id", new { id });
    }

    public List<RuleRow> Rules()
    {
        using var c = Open();
        return c.Query<RuleRow>("SELECT * FROM rules ORDER BY id").ToList();
    }

    public void AddRule(string text)
    {
        using var c = Open();
        c.Execute("INSERT INTO rules(text) VALUES(@text)", new { text });
    }

    public void DeleteRule(long id)
    {
        using var c = Open();
        c.Execute("DELETE FROM rules WHERE id = @id", new { id });
    }

    public List<CorrectionRow> Corrections(int take)
    {
        using var c = Open();
        return c.Query<CorrectionRow>("SELECT * FROM corrections ORDER BY id DESC LIMIT @take", new { take }).ToList();
    }

    /// <summary>Mails the owner should look at: unsure ones and everything the model left unclassified.</summary>
    public List<MailRow> ReviewMails(bool includeMedium)
    {
        using var c = Open();
        return c.Query<MailRow>("""
            SELECT * FROM mails
            WHERE status = 'analyzed' AND corrected = 0 AND suspicious = 0
              AND (confidence = 'low' OR topic_id = 'unsorted' OR (@includeMedium = 1 AND confidence = 'medium'))
            ORDER BY CASE WHEN confidence = 'low' THEN 0 WHEN topic_id = 'unsorted' THEN 1 ELSE 2 END, received_at DESC
            LIMIT 300
            """, new { includeMedium = includeMedium ? 1 : 0 }).ToList();
    }

    /// <summary>The owner's decision for one mail: category + project. Also remembered as a correction for later prompts.</summary>
    public void ApplyCorrection(string mailId, string topicId, string? project)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var mail = c.QuerySingleOrDefault<MailRow>("SELECT * FROM mails WHERE id = @mailId", new { mailId }, tx);
        if (mail is null) return;

        project = string.IsNullOrWhiteSpace(project) || topicId == "unsorted" ? null : ResolveAlias(c, project.Trim(), tx);
        if (project is not null)
        {
            c.Execute("""
                INSERT INTO projects(name, category, description, state, state_since, last_activity)
                VALUES(@project, @topicId, '', COALESCE(@state, 'unknown'), @at, @at)
                ON CONFLICT(name) DO UPDATE SET last_activity = MAX(last_activity, excluded.last_activity)
                """, new { project, topicId, state = mail.State, at = mail.ReceivedAt }, tx);
            project = c.ExecuteScalar<string>("SELECT name FROM projects WHERE name = @project", new { project }, tx);
        }

        c.Execute("UPDATE mails SET topic_id = @topicId, project = @project, corrected = 1 WHERE id = @mailId",
            new { topicId, project, mailId }, tx);
        c.Execute("UPDATE items SET topic_id = @topicId WHERE mail_id = @mailId", new { topicId, mailId }, tx);
        c.Execute("""
            INSERT INTO corrections(mail_id, topic_id, project, subject, from_addr, created_at)
            VALUES(@mailId, @topicId, @project, @subject, @from, @now)
            ON CONFLICT(mail_id) DO UPDATE SET topic_id = excluded.topic_id, project = excluded.project, created_at = excluded.created_at
            """, new { mailId, topicId, project, subject = mail.Subject, from = mail.FromAddr, now = DateTime.UtcNow.ToString("o") }, tx);
        tx.Commit();
    }

    /// <summary>After a re-analysis the model's answer must not overwrite what the owner decided.</summary>
    public void ReapplyCorrection(string mailId)
    {
        CorrectionRow? correction;
        using (var c = Open())
            correction = c.QuerySingleOrDefault<CorrectionRow>("SELECT * FROM corrections WHERE mail_id = @mailId", new { mailId });
        if (correction is not null) ApplyCorrection(mailId, correction.TopicId ?? "unsorted", correction.Project);
    }

    // ------------------------------------------------------------------ fast rules (patterns the owner defined; Reset() leaves them alone)

    public List<FastRule> FastRules()
    {
        using var c = Open();
        return c.Query<FastRule>("SELECT * FROM fast_rules ORDER BY id").ToList();
    }

    public void SaveFastRule(FastRule r)
    {
        using var c = Open();
        var args = new { r.Name, r.SubjectContains, r.SenderContains, r.TopicId, Enabled = r.Enabled ? 1 : 0, r.Id };
        if (r.Id > 0)
            c.Execute("""
                UPDATE fast_rules SET name = @Name, subject_contains = @SubjectContains, sender_contains = @SenderContains,
                    topic_id = @TopicId, enabled = @Enabled WHERE id = @Id
                """, args);
        else
            c.Execute("""
                INSERT INTO fast_rules(name, subject_contains, sender_contains, topic_id, enabled)
                VALUES(@Name, @SubjectContains, @SenderContains, @TopicId, @Enabled)
                """, args);
    }

    public void DeleteFastRule(long id)
    {
        using var c = Open();
        c.Execute("UPDATE mails SET rule_id = NULL WHERE rule_id = @id", new { id });
        c.Execute("DELETE FROM fast_rules WHERE id = @id", new { id });
    }

    public void MarkRule(string mailId, long ruleId)
    {
        using var c = Open();
        c.Execute("UPDATE mails SET rule_id = @ruleId WHERE id = @mailId", new { ruleId, mailId });
    }

    public Dictionary<long, int> RuleMatchCounts()
    {
        using var c = Open();
        return c.Query("SELECT rule_id, COUNT(*) AS n FROM mails WHERE rule_id IS NOT NULL GROUP BY rule_id")
            .ToDictionary(r => (long)r.rule_id, r => (int)r.n);
    }

    // ------------------------------------------------------------------ token usage (the cost ledger; Reset() leaves it alone)

    public void LogUsage(UsageRow u)
    {
        using var c = Open();
        c.Execute("""
            INSERT INTO usage_log(at, purpose, reference, model, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, millis)
            VALUES(@At, @Purpose, @Reference, @Model, @InputTokens, @OutputTokens, @CacheReadTokens, @CacheWriteTokens, @Millis)
            """, u);
    }

    public List<UsageRow> UsageRows()
    {
        using var c = Open();
        return c.Query<UsageRow>("SELECT * FROM usage_log ORDER BY id").ToList();
    }

    // ------------------------------------------------------------------ working with findings

    public MailRow? Mail(string id)
    {
        using var c = Open();
        return c.QuerySingleOrDefault<MailRow>("SELECT * FROM mails WHERE id = @id", new { id });
    }

    public List<MailRow> MailsByIds(IEnumerable<string> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return [];
        using var c = Open();
        return c.Query<MailRow>("SELECT * FROM mails WHERE id IN @list", new { list }).ToList();
    }

    /// <summary>Received mails of the same project or conversation as the given mail: the thread and its siblings.</summary>
    public List<MailRow> RelatedMails(string mailId)
    {
        var m = Mail(mailId);
        if (m is null) return [];
        using var c = Open();
        return c.Query<MailRow>("""
            SELECT * FROM mails
            WHERE status = 'analyzed' AND direction = 'received'
              AND (id = @id OR conversation_id = @conversation OR (@project IS NOT NULL AND project = @project))
            ORDER BY received_at DESC
            """, new { id = m.Id, conversation = m.ConversationId, project = m.Project }).ToList();
    }

    public int OpenItemsInProject(string project, long exceptItemId)
    {
        using var c = Open();
        return c.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM items i JOIN mails m ON m.id = i.mail_id
            WHERE m.project = @project AND i.status = 'open' AND i.kind <> 'decision_made' AND i.id <> @exceptItemId
            """, new { project, exceptItemId });
    }

    private static void ApplyMark(SqliteConnection c, long itemId, string status, string? until, string at)
    {
        switch (status)
        {
            case "done":
            case "dismissed":
                c.Execute("UPDATE items SET status = @status, resolved_at = @at WHERE id = @itemId AND status = 'open'", new { status, at, itemId });
                break;
            case "snoozed":
                c.Execute("UPDATE items SET snooze_until = @until WHERE id = @itemId", new { until, itemId });
                break;
        }
    }

    /// <summary>The owner's decision about a finding: done, not relevant, or snoozed until a date. Also remembered as a mark.</summary>
    public void MarkItem(long itemId, string status, string? until)
    {
        using var c = Open();
        var item = c.QuerySingleOrDefault<ItemRow>("SELECT * FROM items WHERE id = @itemId", new { itemId });
        if (item?.MailId is null) return;
        var at = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        c.Execute("INSERT INTO item_marks(mail_id, kind, text, status, until, at) VALUES(@mail, @kind, @text, @status, @until, @at)",
            new { mail = item.MailId, kind = item.Kind, text = item.Text, status, until, at });
        ApplyMark(c, itemId, status, until, at);
    }

    /// <summary>
    /// Undo for MarkItem: findings that the owner marked done / not relevant (or snoozed) become open again, and the stored decision is
    /// removed so that a later re-analysis does not apply it again. Findings the model closed by itself are left alone.
    /// </summary>
    public int ReopenItems(IEnumerable<long> itemIds)
    {
        using var c = Open();
        var reopened = 0;
        foreach (var itemId in itemIds.Distinct())
        {
            var item = c.QuerySingleOrDefault<ItemRow>("SELECT * FROM items WHERE id = @itemId", new { itemId });
            if (item?.MailId is null) continue;
            var ownerDecided = item.Status is "done" or "dismissed" || !string.IsNullOrEmpty(item.SnoozeUntil);
            if (!ownerDecided) continue;
            c.Execute("DELETE FROM item_marks WHERE mail_id = @mail AND kind = @kind AND text = @text",
                new { mail = item.MailId, kind = item.Kind, text = item.Text });
            c.Execute("UPDATE items SET status = 'open', resolved_at = NULL, snooze_until = NULL WHERE id = @itemId", new { itemId });
            reopened++;
        }
        return reopened;
    }

    private static double Similarity(string a, string b)
    {
        static HashSet<string> Words(string s) =>
            System.Text.RegularExpressions.Regex.Matches(s.ToLowerInvariant(), @"\p{L}{3,}|\d+").Select(m => m.Value).ToHashSet();
        var x = Words(a);
        var y = Words(b);
        return x.Count == 0 || y.Count == 0 ? 0 : x.Intersect(y).Count() / (double)x.Union(y).Count();
    }

    /// <summary>
    /// After a re-analysis the model words its findings differently. A finding of the same mail and kind whose text is similar
    /// enough (at least half of the words) gets the owner's earlier decision back.
    /// </summary>
    public void ReapplyMarks(string mailId)
    {
        using var c = Open();
        var marks = c.Query<ItemMark>("SELECT * FROM item_marks WHERE mail_id = @mailId", new { mailId }).ToList();
        if (marks.Count == 0) return;
        var items = c.Query<ItemRow>("SELECT * FROM items WHERE mail_id = @mailId AND status = 'open'", new { mailId }).ToList();
        foreach (var item in items)
        {
            var best = marks.Where(m => m.Kind == item.Kind)
                .Select(m => (mark: m, score: Similarity(m.Text, item.Text)))
                .OrderByDescending(x => x.score).FirstOrDefault();
            if (best.mark is not null && best.score >= 0.5) ApplyMark(c, item.Id, best.mark.Status, best.mark.Until, best.mark.At);
        }
    }

    // ------------------------------------------------------------------ projects: rename / merge (the alias table is knowledge: it survives Reset)

    /// <summary>The current name for a project name that may have been renamed or merged away (follows the chain; case-insensitive).</summary>
    private static string ResolveAlias(SqliteConnection c, string name, SqliteTransaction? tx = null)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            var target = c.ExecuteScalar<string?>("SELECT canonical FROM project_aliases WHERE alias = @name", new { name }, tx);
            if (target is null || string.Equals(target, name, StringComparison.Ordinal)) return name;
            name = target;
        }
        return name;
    }

    /// <summary>
    /// Renames a project; when the new name belongs to another project, the two are merged into it. Mails, the owner's corrections and
    /// parks follow, the parties are combined, the newer state wins. The old name is remembered as an alias, so a re-analysis (or a
    /// model that still uses the old name) lands in the right project.
    /// </summary>
    public (bool Merged, int Mails) RenameOrMergeProject(string from, string to)
    {
        from = from.Trim(); to = to.Trim();
        if (to.Length is 0 or > 100) throw new ArgumentException("The new name needs 1 to 100 characters.");
        using var c = Open();
        using var tx = c.BeginTransaction();
        var source = c.QuerySingleOrDefault<ProjectRow>("SELECT * FROM projects WHERE name = @from", new { from }, tx)
                     ?? throw new KeyNotFoundException("unknown project");
        if (string.Equals(source.Name, to, StringComparison.Ordinal)) return (false, 0);

        var target = c.QuerySingleOrDefault<ProjectRow>("SELECT * FROM projects WHERE name = @to", new { to }, tx);
        var caseOnly = target is not null && string.Equals(target.Name, source.Name, StringComparison.OrdinalIgnoreCase);
        var merge = target is not null && !caseOnly;
        var finalName = merge ? target!.Name : to;
        var mails = c.ExecuteScalar<int>("SELECT COUNT(*) FROM mails WHERE project = @from COLLATE NOCASE", new { from = source.Name }, tx);

        if (!merge)
            c.Execute("UPDATE projects SET name = @to WHERE name = @from", new { to, from = source.Name }, tx);
        else
        {
            List<Party> Parse(string? json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<Party>>(json) ?? [];
            var parties = Parse(target!.Parties);
            foreach (var p in Parse(source.Parties))
                if (!parties.Any(x => x.Role == p.Role && string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase))) parties.Add(p);
            var sourceIsNewer = string.CompareOrdinal(source.LastActivity ?? "", target.LastActivity ?? "") > 0;
            c.Execute("""
                UPDATE projects SET parties = @parties,
                    description = COALESCE(NULLIF(description, ''), @description),
                    last_activity = CASE WHEN @sourceIsNewer = 1 THEN @lastActivity ELSE last_activity END,
                    state = CASE WHEN @sourceIsNewer = 1 AND @state <> 'unknown' THEN @state ELSE state END,
                    state_since = CASE WHEN @sourceIsNewer = 1 AND @state <> 'unknown' THEN @stateSince ELSE state_since END
                WHERE name = @name
                """, new
            {
                parties = JsonSerializer.Serialize(parties), description = source.Description, sourceIsNewer = sourceIsNewer ? 1 : 0,
                lastActivity = source.LastActivity, state = source.State, stateSince = source.StateSince, name = target.Name
            }, tx);
            c.Execute("DELETE FROM projects WHERE name = @from", new { from = source.Name }, tx);
        }

        // everything that carried the old name now carries the new one
        var move = new { from = source.Name, to = finalName };
        c.Execute("UPDATE mails SET project = @to WHERE project = @from COLLATE NOCASE", move, tx);
        c.Execute("UPDATE corrections SET project = @to WHERE project = @from COLLATE NOCASE", move, tx);
        c.Execute("UPDATE parks SET project = @to WHERE project = @from COLLATE NOCASE", move, tx);
        c.Execute("DELETE FROM project_summaries WHERE name = @from COLLATE NOCASE OR name = @to COLLATE NOCASE", move, tx);   // the old text no longer fits

        // remember the old name (and let earlier aliases of it follow); a live project name is never an alias
        c.Execute("UPDATE project_aliases SET canonical = @to WHERE canonical = @from COLLATE NOCASE", move, tx);
        if (!caseOnly)
            c.Execute("INSERT INTO project_aliases(alias, canonical) VALUES(@from, @to) ON CONFLICT(alias) DO UPDATE SET canonical = excluded.canonical", move, tx);
        c.Execute("DELETE FROM project_aliases WHERE alias = @to COLLATE NOCASE", move, tx);
        tx.Commit();
        return (merge, mails);
    }

    /// <summary>Closes every open finding of a project and sets the project to resolved. New mails can reopen it.</summary>
    public int CloseProject(string name)
    {
        List<ItemRow> open;
        using (var c = Open())
            open = c.Query<ItemRow>("""
                SELECT i.* FROM items i JOIN mails m ON m.id = i.mail_id
                WHERE m.project = @name AND i.status = 'open' AND i.kind <> 'decision_made'
                """, new { name }).ToList();
        foreach (var i in open) MarkItem(i.Id, "done", null);
        using var c2 = Open();
        c2.Execute("UPDATE projects SET state = 'resolved', state_since = @now WHERE name = @name",
            new { now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), name });
        return open.Count;
    }

    // ------------------------------------------------------------------ parking: "handled elsewhere, show it again when something new arrives"

    private static string NowUtc() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Parks that are not acknowledged yet: active ones (hiding findings) and released ones (still showing their note).</summary>
    public List<ParkRow> Parks()
    {
        using var c = Open();
        return c.Query<ParkRow>("SELECT * FROM parks WHERE acknowledged = 0 ORDER BY id").ToList();
    }

    /// <summary>Parks a finding - and with it its mail thread, or (scope "project") every mail of its project. Returns 0 if unknown.</summary>
    public long Park(long itemId, string scope, string? note)
    {
        ItemRow? item;
        using (var c0 = Open()) item = c0.QuerySingleOrDefault<ItemRow>("SELECT * FROM items WHERE id = @itemId", new { itemId });
        var source = item?.MailId is null ? null : Mail(item.MailId);
        if (source is null) return 0;

        var wholeProject = scope == "project" && !string.IsNullOrEmpty(source.Project);
        var covered = wholeProject
            ? RelatedMails(source.Id)
            : Mails().Where(m => !string.IsNullOrEmpty(source.ConversationId) && m.ConversationId == source.ConversationId).ToList();
        var mailIds = covered.Select(m => m.Id).Append(source.Id).Distinct().ToList();
        var conversations = covered.Select(m => m.ConversationId).Append(source.ConversationId)
            .Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
        var text = note?.Trim();
        if (text is { Length: > 500 }) text = text[..500];

        using var c = Open();
        c.Execute("""
            INSERT INTO parks(at, note, scope, project, mail_ids, conversation_ids)
            VALUES(@at, @note, @scope, @project, @mailIds, @conversations)
            """, new
        {
            at = NowUtc(), note = string.IsNullOrEmpty(text) ? null : text, scope = wholeProject ? "project" : "item",
            project = wholeProject ? source.Project : null,
            mailIds = JsonSerializer.Serialize(mailIds), conversations = JsonSerializer.Serialize(conversations)
        });
        return c.ExecuteScalar<long>("SELECT last_insert_rowid()");
    }

    /// <summary>A park ends when a new received mail turns up in its project or thread (the owner's own replies do not count).</summary>
    public void ReleaseParks()
    {
        var active = Parks().Where(p => p.ReleasedAt is null).ToList();
        if (active.Count == 0) return;
        var received = Mails().Where(m => m.Status == "analyzed" && m.Direction == "received" && !m.Suspicious && m.RuleId is null).ToList();
        foreach (var p in active)
        {
            var index = new ParkIndex([p]);
            var trigger = received.Where(m => string.CompareOrdinal(m.ReceivedAt, p.At) > 0 && index.Find(m) is not null)
                .OrderBy(m => m.ReceivedAt).FirstOrDefault();
            if (trigger is null) continue;
            using var c = Open();
            c.Execute("UPDATE parks SET released_at = @at, released_by = @mail WHERE id = @id", new { at = NowUtc(), mail = trigger.Id, id = p.Id });
        }
    }

    public void ReleaseParkNow(long id)
    {
        using var c = Open();
        c.Execute("UPDATE parks SET released_at = @at, released_by = NULL WHERE id = @id AND released_at IS NULL", new { at = NowUtc(), id });
    }

    public void AcknowledgePark(long id)
    {
        using var c = Open();
        c.Execute("UPDATE parks SET acknowledged = 1 WHERE id = @id", new { id });
    }

    // ------------------------------------------------------------------ the morning run (settings survive Reset, like the ledger)

    private T LoadSetting<T>(string name) where T : new()
    {
        using var c = Open();
        var json = c.QuerySingleOrDefault<string>("SELECT value FROM settings WHERE name = @name", new { name });
        try { return json is null ? new T() : JsonSerializer.Deserialize<T>(json) ?? new T(); }
        catch (JsonException) { return new T(); }
    }

    private void SaveSetting<T>(string name, T value)
    {
        using var c = Open();
        c.Execute("INSERT INTO settings(name, value) VALUES(@name, @json) ON CONFLICT(name) DO UPDATE SET value = excluded.value",
            new { name, json = JsonSerializer.Serialize(value) });
    }

    public BriefSettings LoadBriefSettings() => LoadSetting<BriefSettings>("brief");
    public void SaveBriefSettings(BriefSettings s) => SaveSetting("brief", s);
    public AutoAnalyzeSettings LoadAutoSettings() => LoadSetting<AutoAnalyzeSettings>("auto");
    public void SaveAutoSettings(AutoAnalyzeSettings s) => SaveSetting("auto", s);
    public DataSettings LoadDataSettings() => LoadSetting<DataSettings>("data");
    public void SaveDataSettings(DataSettings s) => SaveSetting("data", s);
    public ServerSettings LoadServerSettings() => LoadSetting<ServerSettings>("server");
    public void SaveServerSettings(ServerSettings s) => SaveSetting("server", s);

    /// <summary>
    /// Forgets the port chosen on the Settings page (the installer's port wins), but keeps the host: whoever chose "all network interfaces"
    /// on purpose does not have to choose it again after every update.
    /// </summary>
    public void ClearServerPort()
    {
        var s = LoadServerSettings();
        if (s.Host is null) { using var c = Open(); c.Execute("DELETE FROM settings WHERE name = 'server'"); return; }
        SaveServerSettings(new ServerSettings { Host = s.Host, Port = null });
    }

    // ------------------------------------------------------------------ the analysis runs (status strip, scheduling)

    public void LogIngestRun(string startedBy, DateTime startedUtc, int found, int analyzed, int failed, int byRule, int newItems, double seconds, string? error)
    {
        using var c = Open();
        c.Execute("""
            INSERT INTO ingest_runs(at, started_by, found, analyzed, failed, by_rule, new_items, seconds, error)
            VALUES(@at, @startedBy, @found, @analyzed, @failed, @byRule, @newItems, @seconds, @error)
            """, new
        {
            at = startedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            startedBy, found, analyzed, failed, byRule, newItems, seconds, error
        });
        c.Execute("DELETE FROM ingest_runs WHERE id <= (SELECT MAX(id) FROM ingest_runs) - 500");   // a log, not an archive
    }

    public List<IngestRunRow> IngestRuns(int take)
    {
        using var c = Open();
        return c.Query<IngestRunRow>("SELECT * FROM ingest_runs ORDER BY id DESC LIMIT @take", new { take }).ToList();
    }

    /// <summary>How many mails are analyzed, waiting for analysis, or failed. A cheap count: the status strip asks every few seconds.</summary>
    public (int Analyzed, int Pending, int Failed) MailCounts()
    {
        using var c = Open();
        var counts = c.Query("SELECT status, COUNT(*) AS n FROM mails GROUP BY status").ToDictionary(r => (string)r.status, r => (int)(long)r.n);
        return (counts.GetValueOrDefault("analyzed"), counts.GetValueOrDefault("new"), counts.GetValueOrDefault("failed"));
    }

    /// <summary>When the newest mail the program knows was received (UTC text), or null for an empty database.</summary>
    public string? NewestMailReceivedAt()
    {
        using var c = Open();
        return c.ExecuteScalar<string?>("SELECT MAX(received_at) FROM mails");
    }

    public long StartBriefRun(string startedBy, string day, string since)
    {
        using var c = Open();
        c.Execute("INSERT INTO brief_runs(started_by, day, started, since) VALUES(@startedBy, @day, @started, @since)",
            new { startedBy, day, started = NowUtc(), since });
        return c.ExecuteScalar<long>("SELECT last_insert_rowid()");
    }

    public void FinishBriefRun(long id, string status, int analyzed, int failed, int byRule, string? reports, string? draft, string? error)
    {
        using var c = Open();
        c.Execute("""
            UPDATE brief_runs SET finished = @finished, status = @status, mails_analyzed = @analyzed, mails_failed = @failed,
                mails_by_rule = @byRule, reports = @reports, draft = @draft, error = @error WHERE id = @id
            """, new { finished = NowUtc(), status, analyzed, failed, byRule, reports, draft, error, id });
    }

    public List<BriefRunRow> BriefRuns(int take)
    {
        using var c = Open();
        return c.Query<BriefRunRow>("SELECT * FROM brief_runs ORDER BY id DESC LIMIT @take", new { take }).ToList();
    }

    /// <summary>A run that was still "running" when the program stopped did not finish: mark it, so it is not shown as running forever.</summary>
    public void FailStaleBriefRuns()
    {
        using var c = Open();
        c.Execute("UPDATE brief_runs SET status = 'failed', finished = @now, error = 'The program stopped during this run.' WHERE status = 'running'",
            new { now = NowUtc() });
    }

    // ------------------------------------------------------------------ reply drafts

    /// <summary>The analyzed mails of one conversation, oldest first.</summary>
    public List<MailRow> ThreadMails(string? conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return [];
        using var c = Open();
        return c.Query<MailRow>("SELECT * FROM mails WHERE conversation_id = @conversationId AND status = 'analyzed' ORDER BY received_at",
            new { conversationId }).ToList();
    }

    /// <summary>The owner's own recent sent mails from other conversations: examples of how the owner writes.</summary>
    public List<MailRow> RecentSentMails(string? exceptConversation, int take)
    {
        using var c = Open();
        return c.Query<MailRow>("""
            SELECT * FROM mails
            WHERE direction = 'sent' AND length(body) > 120 AND COALESCE(conversation_id, '') <> COALESCE(@exceptConversation, '')
            ORDER BY received_at DESC LIMIT @take
            """, new { exceptConversation, take }).ToList();
    }

    public List<ItemRow> OpenFindingsOfProject(string project, long exceptItemId, int take)
    {
        using var c = Open();
        return c.Query<ItemRow>("""
            SELECT i.* FROM items i JOIN mails m ON m.id = i.mail_id
            WHERE m.project = @project AND i.status = 'open' AND i.kind <> 'decision_made' AND i.id <> @exceptItemId
            ORDER BY i.id DESC LIMIT @take
            """, new { project, exceptItemId, take }).ToList();
    }

    public long SaveDraft(long itemId, string mailId, string language, string? instruction, string body, string? notes)
    {
        using var c = Open();
        c.Execute("""
            INSERT INTO drafts(at, item_id, mail_id, language, instruction, body, notes)
            VALUES(@at, @itemId, @mailId, @language, @instruction, @body, @notes)
            """, new { at = NowUtc(), itemId, mailId, language, instruction = string.IsNullOrWhiteSpace(instruction) ? null : instruction.Trim(), body, notes });
        return c.ExecuteScalar<long>("SELECT last_insert_rowid()");
    }

    public void MarkDraftCreated(long draftId)
    {
        using var c = Open();
        c.Execute("UPDATE drafts SET created = 1 WHERE id = @draftId", new { draftId });
    }

    public void LogMailboxAction(string batch, string action, string mailId, bool ok, string? detail, string? fromFolderId, string? fromStoreId)
    {
        using var c = Open();
        c.Execute("""
            INSERT INTO mailbox_actions(batch, at, action, mail_id, ok, detail, from_folder_id, from_store_id)
            VALUES(@batch, @at, @action, @mailId, @ok, @detail, @fromFolderId, @fromStoreId)
            """, new { batch, at = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), action, mailId, ok = ok ? 1 : 0, detail, fromFolderId, fromStoreId });
    }

    public List<MailboxActionRow> MailboxBatch(string batch)
    {
        using var c = Open();
        return c.Query<MailboxActionRow>("SELECT * FROM mailbox_actions WHERE batch = @batch ORDER BY id", new { batch }).ToList();
    }

    public void MarkBatchUndone(string batch)
    {
        using var c = Open();
        c.Execute("UPDATE mailbox_actions SET undone = 1 WHERE batch = @batch", new { batch });
    }

    public void UpdateLocator(string mailId, string? entryId, string? storeId)
    {
        using var c = Open();
        c.Execute("UPDATE mails SET entry_id = @entryId, store_id = @storeId WHERE id = @mailId", new { entryId, storeId, mailId });
    }

    public void MarkFailed(string mailId, string error)
    {
        using var c = Open();
        c.Execute("UPDATE mails SET status='failed', error=@error WHERE id=@mailId", new { mailId, error });
    }
}
