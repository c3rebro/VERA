using System.Text.Json;

/// <summary>What the last ingest did: mails analyzed by the model, mails that failed (retried next time), mails sorted by a fast rule, findings created.</summary>
public record IngestSummary(int Analyzed, int Failed, int ByRule, int NewItems = 0, int Found = 0);

/// <summary>Orchestrates: load mails -> analyze one by one (oldest first) -> store -> build reports.</summary>
public class Pipeline(
    Db db, IMailSource source, ClaudeService claude,
    Func<string?> topicsFile, string language, string outputDir,
    ILogger<Pipeline> log)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // ------------------------------------------------------------------ ingest

    private const int MinMailsForPromptCaching = 3;

    /// <summary>Which mail of how many the running ingest is at (for the progress shown on the page).</summary>
    public (int Done, int Total) Progress { get; private set; }

    public IngestSummary LastIngest { get; private set; } = new(0, 0, 0);

    /// <summary>True while an analysis runs, and who started it (manual | auto | morning | reanalyze).</summary>
    public bool IsBusy => _lock.CurrentCount == 0;
    public string? CurrentTrigger { get; private set; }

    private List<Topic> ReadTopics()
    {
        var path = topicsFile() ?? throw new FileNotFoundException("No topics file found: copy config/topics.template.json to config/topics.json and adapt it.");
        return JsonSerializer.Deserialize<List<Topic>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
    }

    /// <summary>
    /// How many days of mail to read. "Re-analyze all" reads the full window from the settings. Every other run reads only as far back as needed:
    /// from the newest mail already known (plus a margin for late arrivals), at least 3 days, at most the full window. That keeps a run every
    /// half hour short, and still catches up after days of absence.
    /// </summary>
    private int WindowDays(string trigger)
    {
        var full = Math.Clamp(db.LoadDataSettings().ReanalyzeDays, 1, 365);
        if (trigger == "reanalyze" || db.NewestMailReceivedAt() is not { } newest
            || !DateTime.TryParse(newest, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
            return full;
        return Math.Clamp((int)Math.Ceiling((DateTime.UtcNow - at.ToUniversalTime()).TotalDays) + 2, 3, full);
    }

    public async Task<List<object>> IngestAsync(string trigger = "manual")
    {
        await _lock.WaitAsync();
        var startedUtc = DateTime.UtcNow;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        CurrentTrigger = trigger;
        string? error = null;
        var summary = new IngestSummary(0, 0, 0);
        try
        {
            Progress = (0, 0);
            db.UpsertTopics(ReadTopics());
            foreach (var m in await source.GetMailsAsync(WindowDays(trigger))) db.InsertMailIfMissing(m);

            var results = new List<object>();
            var me = db.Identity();   // once per run: the same words in every prompt of the run keep the prompt cache valid
            var fastRules = db.FastRules();
            int analyzed = 0, failed = 0, byRule = 0, newItems = 0, position = 0;
            var pending = db.PendingMails();
            // Prompt caching pays off only when several model calls follow each other: the first one writes the cache (25% extra),
            // the others read it (90% off). Measured on 8 mails: -32%. A lone mail is cheaper without.
            var cacheBatch = pending.Count(m => FastRuleEngine.Match(fastRules, m.Subject, m.FromAddr) is null) >= MinMailsForPromptCaching;
            // Oldest first: whether a mail resolves an earlier item depends on the earlier mails being processed.
            foreach (var mail in pending)
            {
                Progress = (++position, pending.Count);
                // Fast rules: a mail that matches a pattern the owner defined is sorted without the model.
                var hit = FastRuleEngine.Match(fastRules, mail.Subject, mail.FromAddr);
                if (hit is not null && db.Topics().Any(t => t.Id == hit.TopicId))
                {
                    db.SaveAnalysis(mail, new MailAnalysis
                    {
                        TopicId = hit.TopicId, Confidence = "high",
                        Summary = $"Sorted by your fast rule \"{hit.Name}\" - no model analysis."
                    }, hit.TopicId, []);
                    db.MarkRule(mail.Id, hit.Id);
                    db.ReapplyCorrection(mail.Id);   // a correction by the owner still wins over a rule
                    log.LogInformation("{Id} -> {Topic} by fast rule '{Rule}'", mail.Id, hit.TopicId, hit.Name);
                    byRule++;
                    results.Add(new
                    {
                        mail = mail.Id, subject = mail.Subject, topic = hit.TopicId, confidence = "high", rule = hit.Name,
                        newItems = 0, resolved = Array.Empty<long>(), suspicious = false
                    });
                    continue;
                }

                var knownTopics = db.Topics();
                var open = db.OpenItems();
                var knownProjects = db.Projects();
                var knowledge = db.LoadKnowledge();   // reloaded per mail: the owner may teach while an analysis runs
                try
                {
                    // What came before in this conversation (from the stored summaries: no extra model call), and the decisions of its project.
                    var earlier = db.EarlierMailsInConversation(mail, ThreadContext.MaxMails);
                    var threadProject = ThreadContext.ProjectOf(earlier);
                    var decisions = threadProject is null ? [] : db.ActiveDecisions(threadProject, ThreadContext.MaxDecisions);
                    var a = await claude.AnalyzeAsync(mail, knownTopics, knownProjects, open, me, knowledge, cacheBatch,
                        db.OpenItemIdsInConversation(mail.ConversationId), ThreadContext.Build(earlier, decisions));

                    var topicId = knownTopics.Any(t => t.Id == a.TopicId) ? a.TopicId : "unsorted";
                    EnforceProjectMode(a, knownTopics.FirstOrDefault(t => t.Id == topicId), knownProjects);
                    FindingRules.ApplyInvolvement(a, mail, me);   // the code has the last word on "does this concern the owner?"
                    FindingRules.UseYouForTheOwner(a, me);        // ... and on how a finding speaks of the owner
                    var asked = a.ResolvedItemIds.Where(id => open.Any(o => o.Id == id)).Distinct().ToList();
                    // Only findings of the same conversation or project are closed on the model's word; the rest is a suggestion.
                    var offered = decisions.Select(d => d.Id).ToHashSet();   // only a decision the model was shown can be replaced
                    var replaced = a.SupersededDecisionIds.Where(offered.Contains).Distinct().ToList();
                    var (resolved, suggested) = db.SaveAnalysis(mail, a, topicId, asked, replaced);
                    db.ReapplyCorrection(mail.Id);   // what the owner decided earlier beats the model's answer
                    db.ReapplyMarks(mail.Id);        // so do the owner's "done" / "not relevant" decisions on findings

                    log.LogInformation("{Id} -> {Topic} ({Conf}) +{New} items, resolves [{Resolved}]{Replaced}{Maybe}{Susp}",
                        mail.Id, topicId, a.Confidence, a.NewItems.Count, string.Join(",", resolved),
                        replaced.Count > 0 ? $", replaces decision [{string.Join(",", replaced)}]" : "",
                        suggested.Count > 0 ? $", may answer [{string.Join(",", suggested)}] (other thread and project: left open)" : "", a.Suspicious ? " SUSPICIOUS" : "");
                    analyzed++;
                    newItems += a.NewItems.Count;
                    results.Add(new
                    {
                        mail = mail.Id, subject = mail.Subject, topic = topicId, confidence = a.Confidence,
                        project = a.Project, state = a.State,
                        newItems = a.NewItems.Count, resolved, suspicious = a.Suspicious
                    });
                }
                catch (Exception ex)
                {
                    db.MarkFailed(mail.Id, ex.Message);
                    log.LogError(ex, "{Id} failed", mail.Id);
                    failed++;
                    results.Add(new { mail = mail.Id, subject = mail.Subject, error = ex.Message });
                }
            }
            summary = new IngestSummary(analyzed, failed, byRule, newItems, pending.Count);
            LastIngest = summary;
            return results;
        }
        catch (Exception e)
        {
            error = e.Message;
            log.LogError(e, "analysis run ({Trigger}) failed", trigger);
            throw;
        }
        finally
        {
            CurrentTrigger = null;
            try { db.LogIngestRun(trigger, startedUtc, summary.Found, summary.Analyzed, summary.Failed, summary.ByRule, summary.NewItems, clock.Elapsed.TotalSeconds, error); }
            catch (Exception e) { log.LogWarning(e, "could not record the analysis run"); }
            _lock.Release();
        }
    }

    // ------------------------------------------------------------------ reports

    private static List<Party> ParseParties(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<Party>>(json) ?? [];

    private static string Day(string iso) => iso.Length >= 10 ? iso[..10] : iso;
    private static bool Between(string? iso, string from, string to) =>
        iso is not null && string.CompareOrdinal(Day(iso), from) >= 0 && string.CompareOrdinal(Day(iso), to) <= 0;

    /// <summary>Loads the topic list from its JSON file into the database. Also done at startup, so the UI knows
    /// new categories before the next analysis runs.</summary>
    public void SyncTopics() => db.UpsertTopics(ReadTopics());

    /// <summary>Notices and absences must not invent projects or move a project's state - enforced here, not only asked of the model.</summary>
    private static void EnforceProjectMode(MailAnalysis a, Topic? topic, List<ProjectRow> known)
    {
        var mode = topic?.ProjectMode ?? "create";
        if (mode == "create") return;
        var existing = known.FirstOrDefault(p => string.Equals(p.Name, a.Project?.Trim(), StringComparison.OrdinalIgnoreCase));
        a.Project = mode == "existing" && existing is not null ? existing.Name : "";
        a.ProjectDescription = "";
        a.State = "unknown";
        a.Parties = [];
    }

    private const int NoticeGraceDays = 2;

    public string OutputDir => outputDir;

    /// <summary>Writes up one project from what is stored and keeps the result. One model call (about 2 cents).</summary>
    public async Task<ProjectSummaryRow> SummarizeProjectAsync(string name, DateOnly today)
    {
        var project = db.Projects().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                      ?? throw new KeyNotFoundException("unknown project");
        var data = ProjectSummary.Collect(project, db.Mails(), db.Items(), PartyDirectory.Resolve(project.Parties, db.KnownParties()), db.Identity().DisplayName, today);
        var text = await claude.SummarizeProjectAsync(JsonSerializer.Serialize(data, Camel), db.Identity().DisplayName, language, "summary " + project.Name);
        var row = new ProjectSummaryRow
        {
            Name = project.Name, Text = text.Trim(), Mails = data.MailsInProject,
            At = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
        };
        db.SaveProjectSummary(row);
        return row;
    }

    public List<object> ListReports() =>
        !Directory.Exists(outputDir)
            ? []
            : new DirectoryInfo(outputDir).GetFiles("report-*.md")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => (object)new { name = f.Name, modified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"), bytes = f.Length })
                .ToList();

    /// <summary>Only plain report file names are accepted - no paths, nothing outside the output folder.</summary>
    public string? ReadReport(string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^report-(daily|weekly)-\d{4}-\d{2}-\d{2}[\w.\-]*\.md$")) return null;
        var path = Path.Combine(outputDir, name);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public DateOnly LatestMailDate()
    {
        var latest = db.Mails().LastOrDefault()?.ReceivedAt;
        return latest is null ? DateOnly.FromDateTime(DateTime.Today) : DateOnly.Parse(Day(latest));
    }

    /// <param name="firstDay">Optional start of the period. The morning run uses it so that a Monday report also covers the weekend and Friday.</param>
    public async Task<string> ReportAsync(string period, DateOnly date, DateOnly? firstDay = null)
    {
        var owner = db.Identity().DisplayName;
        var to = date.ToString("yyyy-MM-dd");
        var from = (firstDay ?? (period == "weekly" ? date.AddDays(-6) : date)).ToString("yyyy-MM-dd");

        var mails = db.Mails().Where(m => m.Status == "analyzed" && Between(m.ReceivedAt, from, to)).ToList();
        db.ReleaseParks();
        var parkIndex = new ParkIndex(db.Parks().Where(p => p.ReleasedAt is null));   // parked findings stay out of the report until something new arrives
        var mailsById = db.Mails().ToDictionary(m => m.Id);
        var items = db.Items().Where(i => i.Status != "dismissed")   // "not relevant" findings are gone for good
            .Where(i => i.MailId is null || !mailsById.TryGetValue(i.MailId, out var sourceMail) || parkIndex.Find(sourceMail) is null)
            .ToList();
        var topics = db.Topics();
        var projects = db.Projects();
        var directory = db.KnownParties();
        var ruleNames = db.FastRules().ToDictionary(r => r.Id, r => r.Name);
        var projectByMail = db.Mails().ToDictionary(m => m.Id, m => m.Project);
        string? ProjectOf(string? mailId) => mailId is not null && projectByMail.TryGetValue(mailId, out var p) ? p : null;

        // "open as of the report date" so past dates can be re-reported correctly.
        bool OpenAsOf(ItemRow i) =>
            i.Kind != "decision_made" && string.CompareOrdinal(Day(i.CreatedAt ?? ""), to) <= 0 &&
            (i.Status == "open" || (i.ResolvedAt is not null && string.CompareOrdinal(Day(i.ResolvedAt), to) > 0));

        // Notices (brief/count topics) are information, not tasks: never flagged OVERDUE, and dropped from the open list
        // a couple of days after their date (an old reboot or log-off request is obsolete, not late).
        var noticeCutoff = date.AddDays(-NoticeGraceDays).ToString("yyyy-MM-dd");
        bool StillRelevant(ItemRow i) => i.Due is null || string.CompareOrdinal(i.Due, noticeCutoff) >= 0;

        object ItemView(ItemRow i, bool openNow) => new
        {
            i.Id, i.Kind, i.Text, i.Owner, i.Due, i.Involvement, superseded = i.SupersededBy is not null, i.MailId, project = ProjectOf(i.MailId), createdOn = Day(i.CreatedAt ?? ""),
            resolvedOn = i.ResolvedAt is null ? null : Day(i.ResolvedAt), resolvedByMail = i.ResolvedByMailId,
            overdue = openNow && i.Due is not null && string.CompareOrdinal(i.Due, to) < 0
        };
        object MailView(MailRow m) => new { m.Id, receivedOn = Day(m.ReceivedAt), m.Direction, from = m.FromAddr, m.Subject, m.Summary, m.Confidence, m.Project, m.State, m.Hint,
            viaRule = m.RuleId is { } ruleId && ruleNames.TryGetValue(ruleId, out var ruleName) ? ruleName : null };

        var topicData = topics.Select(t => new
        {
            t.Id, t.Name, t.Description, reportStyle = t.ReportStyle,
            projects = projects.Where(p => p.Category == t.Id).Select(p => new
            {
                p.Name, p.State, p.Description, parties = PartyDirectory.Resolve(p.Parties, directory),
                stateSince = p.StateSince is null ? null : Day(p.StateSince),
                lastActivity = p.LastActivity is null ? null : Day(p.LastActivity)
            }).ToList(),
            mails = mails.Where(m => m.TopicId == t.Id).Select(MailView).ToList(),
            newItems = items.Where(i => i.TopicId == t.Id && Between(i.CreatedAt, from, to)).Select(i => ItemView(i, false)).ToList(),
            closedInPeriod = items.Where(i => i.TopicId == t.Id && Between(i.ResolvedAt, from, to)).Select(i => ItemView(i, false)).ToList(),
            openItems = items.Where(i => i.TopicId == t.Id && OpenAsOf(i) && (t.ReportStyle == "full" || StillRelevant(i)))
                .Select(i => ItemView(i, t.ReportStyle == "full")).ToList(),
        }).ToList();

        var payload = new
        {
            reportType = period, from, to, today = to, mailboxOwner = owner,
            topics = topicData,
            unsortedMails = mails.Where(m => m.TopicId == "unsorted" && !m.Suspicious).Select(MailView).ToList(),
            suspiciousMails = mails.Where(m => m.Suspicious).Select(m => new { m.Id, receivedOn = Day(m.ReceivedAt), from = m.FromAddr, m.Subject, reason = m.SuspiciousReason }).ToList(),
        };
        var json = JsonSerializer.Serialize(payload, Camel);

        var markdown = await claude.ReportAsync(json, owner, period, language, $"{period} {to}");

        Directory.CreateDirectory(outputDir);
        await File.WriteAllTextAsync(Path.Combine(outputDir, $"report-{period}-{to}.md"), markdown);
        await File.WriteAllTextAsync(Path.Combine(outputDir, $"report-{period}-{to}.input.json"), json); // what the model saw
        return markdown;
    }
}
