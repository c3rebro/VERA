using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// A copy that restarts itself (Settings > Address) is started with the id of the old one and waits until its port and database lock are free.
if (args.FirstOrDefault(a => a.StartsWith("--wait-for-pid=", StringComparison.Ordinal)) is { } waitArgument
    && int.TryParse(waitArgument["--wait-for-pid=".Length..], out var previousProcess))
{
    try { Process.GetProcessById(previousProcess).WaitForExit(30_000); } catch (ArgumentException) { /* it is gone already */ }
}

var startedAt = DateTime.Now;
var builder = WebApplication.CreateBuilder(args);

// In the "Outlook" environment (the Visual Studio profile) the user's own appsettings.Outlook.json is read. A fresh checkout has only the
// template: use it, so the profile starts (with the consent flag off) instead of silently showing the sample data.
if (builder.Environment.IsEnvironment("Outlook") && !File.Exists(Path.Combine(builder.Environment.ContentRootPath, "appsettings.Outlook.json")))
    builder.Configuration.AddJsonFile("appsettings.Outlook.template.json", optional: true, reloadOnChange: false);

var cfg = builder.Configuration.GetSection("Assistant");
var root = builder.Environment.ContentRootPath;
// Who the owner is: appsettings.json is the weakest source (Settings and the sent mails come first, see OwnerIdentity). The name may stay empty.
var configuredIdentity = new IdentityConfig(cfg["OwnerName"], cfg.GetSection("OwnerAliases").Get<string[]>() ?? [], cfg.GetSection("OwnerAddresses").Get<string[]>() ?? []);
var installed = cfg.GetValue("Installed", false);   // set by install.ps1 in the installed copy only

// Everything that belongs to the user (database, reports, backups, logs, own config) lives in one folder outside any synced or
// version-controlled folder. Real mail has its own database, so it can never mix with the fictional sample data.
var useOutlook = string.Equals(cfg["MailSource"], "Outlook", StringComparison.OrdinalIgnoreCase);
var legacyData = false;
var dbPath = cfg["DatabasePath"] is { Length: > 0 } configuredDb ? Path.GetFullPath(configuredDb) : null;
var dataFolder = dbPath is not null ? Path.GetDirectoryName(dbPath)! : DataFolder.Resolve(cfg["DataDirectory"], cfg["LegacyDataFolder"], useOutlook, out legacyData);
dbPath ??= Path.Combine(dataFolder, DataFolder.DatabaseFile(useOutlook, legacyData));
if (args.FirstOrDefault(a => a.StartsWith("--print-data-folder=", StringComparison.Ordinal)) is { } printArgument)
{
    File.WriteAllText(printArgument["--print-data-folder=".Length..], dataFolder);   // used by install.ps1 (a hidden program has no console to print to)
    return;
}
var configFiles = new ConfigFiles(dataFolder, root);   // the user's own profile and categories, or the templates that ship with VERA
builder.Services.AddSingleton(configFiles);

// Consent gate: real mail is only sent to the model when the user has set this flag to true themselves.
var allowRealMailToModel = cfg.GetValue<bool>("AllowRealMailToModel");
var outlookCfg = builder.Configuration.GetSection("Outlook");
var prices = builder.Configuration.GetSection("Pricing:Models").Get<Dictionary<string, ModelPrice>>() ?? [];

// The log goes to a file in the data folder: the installed program has no console and the scheduled runs are unattended.
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(dataFolder, "logs"), cfg.GetValue("LogKeepDays", 14)));

var db = new Db(dbPath) { ConfiguredIdentity = configuredIdentity };
builder.Services.AddSingleton(db);
if (args.Contains("--reset-server-settings=true"))   // used by install.ps1: the port chosen at installation wins over an older choice in Settings (the host stays)
{
    db.ClearServerPort();
    return;
}
var instanceLock = new InstanceLock(dbPath);   // who does the scheduled work when two copies run (installed app + development session)
builder.Services.AddSingleton(instanceLock);
builder.Services.AddSingleton(sp => new OutlookActions(
    outlookCfg.GetSection("ExtraFolders").Get<string[]>() ?? [],
    outlookCfg.GetSection("ExtraMailboxes").Get<string[]>() ?? [],
    outlookCfg["ArchiveFolder"] ?? "Archive",
    sp.GetRequiredService<ILogger<OutlookActions>>()));
builder.Services.AddSingleton<IMailSource>(sp => useOutlook
    ? new OutlookComMailSource(
        outlookCfg.GetValue("DaysBack", 14), outlookCfg.GetValue("IncludeSent", true), outlookCfg.GetValue("IncludeSubfolders", true),
        outlookCfg.GetSection("ExtraFolders").Get<string[]>() ?? [],
        outlookCfg.GetSection("ExtraMailboxes").Get<string[]>() ?? [],
        sp.GetRequiredService<ILogger<OutlookComMailSource>>())
    : new JsonFileMailSource(Path.Combine(root, "sample-data", "mails.json")));
builder.Services.AddSingleton(sp => new MailStatsService(
    sp.GetRequiredService<Db>(), sp.GetRequiredService<IMailSource>(), useOutlook, sp.GetRequiredService<ILogger<MailStatsService>>()));
builder.Services.AddSingleton(sp => new ClaudeService(
    cfg["Model"] ?? "claude-opus-5-5", () => configFiles.ReadText(cfg["ProfileFile"]), sp.GetRequiredService<Db>(), sp.GetRequiredService<ILogger<ClaudeService>>(),
    cfg.GetValue("PromptCaching", true)));   // Assistant:PromptCaching=false switches the cache markers off
builder.Services.AddSingleton(sp => new Pipeline(
    sp.GetRequiredService<Db>(), sp.GetRequiredService<IMailSource>(), sp.GetRequiredService<ClaudeService>(),
    () => configFiles.Find(cfg["TopicsFile"] ?? "sample-data/topics.json")?.Path,
    cfg["ReportLanguage"] ?? "English",
    cfg["OutputDir"] is { Length: > 0 } customOutput ? customOutput : Path.Combine(dataFolder, useOutlook ? "output" : "output-sample"),
    sp.GetRequiredService<ILogger<Pipeline>>()));

// Rotating backups of the database: one per day, in the data folder.
var backupDir = cfg["BackupDir"] is { Length: > 0 } customBackups ? customBackups : Path.Combine(dataFolder, "backups");
builder.Services.AddSingleton(sp => new BackupService(
    sp.GetRequiredService<Db>(), dbPath, backupDir, cfg.GetValue("BackupKeepDays", 14), cfg.GetValue("BackupKeepWeeks", 8), instanceLock,
    sp.GetRequiredService<ILogger<BackupService>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<BackupService>());

// One consent gate for the buttons and for the scheduled morning run (which starts with the program, once the owner switched it on).
var consent = new ConsentGate(useOutlook, allowRealMailToModel, cfg["Model"] ?? "", cfg["RequiredModelSuffix"] ?? "");
builder.Services.AddSingleton(consent);
builder.Services.AddSingleton(sp => new AutoAnalyzer(
    sp.GetRequiredService<Db>(), sp.GetRequiredService<Pipeline>(), consent, instanceLock, useOutlook, sp.GetRequiredService<ILogger<AutoAnalyzer>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<AutoAnalyzer>());
builder.Services.AddSingleton(sp => new MorningRun(
    sp.GetRequiredService<Db>(), sp.GetRequiredService<Pipeline>(), sp.GetRequiredService<OutlookActions>(), consent, instanceLock, useOutlook, prices,
    // The address this program listens on: the links in the morning-brief draft point here. (Read when the draft is made, not at startup.)
    () =>
    {
        var address = sp.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault(a => a.StartsWith("http://"))
                      ?? "http://127.0.0.1:5080";
        return System.Text.RegularExpressions.Regex.Replace(address, @"://(\*|\+|0\.0\.0\.0|\[::\]|localhost)", "://127.0.0.1");
    },
    sp.GetRequiredService<ILogger<MorningRun>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<MorningRun>());

// ASP.NET refuses every request whose Host header is not in "AllowedHosts" (appsettings.json: the names of this computer). That protects a program
// that listens on this computer only - and it would turn away every other computer once the owner chose "all network interfaces", because those
// come with the computer's name or address. Only in that case any host name is accepted.
if (installed && ServerAddress.IsExposed(db.LoadServerSettings().Host))
    builder.Services.PostConfigure<Microsoft.AspNetCore.HostFiltering.HostFilteringOptions>(o => o.AllowedHosts = ["*"]);

var app = builder.Build();

// The installed copy listens where the installer put it, unless the user chose another address in Settings. A development session (Visual
// Studio) takes its address from its launch profile and never from here.
var configuredPort = Uri.TryCreate(builder.Configuration["Urls"], UriKind.Absolute, out var configuredUri) ? configuredUri : new Uri("http://127.0.0.1:5085");
if (installed && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) && db.LoadServerSettings() is { } chosen && (chosen.Host is not null || chosen.Port is not null))
{
    var address = $"http://{chosen.Host ?? configuredPort.Host}:{chosen.Port ?? configuredPort.Port}";
    app.Urls.Clear();
    app.Urls.Add(address);
}

app.Services.GetRequiredService<Pipeline>().SyncTopics();
app.Logger.LogInformation("VERA {Version} started ({Mode}, {Source})", VersionInfo.Current.Full, installed ? "installed copy" : "development session", useOutlook ? "Outlook" : "sample data");
// Cross-site protection. This program listens on your own computer only, but your browser will happily send a request to it from ANY web
// page you visit. Browsers label such requests ("Sec-Fetch-Site: cross-site", and an Origin that is not ours): they are refused, for
// every method, so a stranger's page cannot start an analysis (money), a re-analysis or a report. The page itself (same-origin), a link
// clicked in Outlook (Sec-Fetch-Site: none) and tools like curl or PowerShell (they send neither header) are not affected.
app.Use(async (context, next) =>
{
    var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
    var origin = context.Request.Headers.Origin.ToString();
    var unsafeMethod = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) && !HttpMethods.IsOptions(context.Request.Method);
    var foreignSite = site.Length > 0 && site is not ("same-origin" or "none");
    var foreignOrigin = unsafeMethod && origin.Length > 0 &&
                        !string.Equals(origin, $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase);
    if (foreignSite || foreignOrigin)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Cross-site requests are refused.");
        return;
    }
    await next();
});

app.UseStaticFiles();

// Consent gate shared by every endpoint that sends mail content to the model.
IResult? Gate() => consent.Check() is { } why ? Results.Json(new { error = why }, statusCode: 403) : null;

app.MapGet("/", () => Results.Redirect("/index.html"));

app.MapGet("/api/topics", (Db db) => db.Topics());
app.MapGet("/api/projects", (Db db) => db.Projects());

app.MapGet("/api/mails", (Db db) => db.Mails().Select(m => new
{
    m.Id, m.ReceivedAt, m.Direction, from = m.FromAddr, m.Subject, m.TopicId, m.Project, m.State, m.Hint, m.Confidence, m.Summary,
    m.Suspicious, m.SuspiciousReason, m.Status, m.Error
}));

app.MapGet("/api/items", (Db db, string? status) =>
    db.Items().Where(i => status is null || i.Status == status));

app.MapPost("/api/ingest", async (Pipeline p) => Gate() ?? Results.Ok(await p.IngestAsync("manual")));

// Re-run the analysis for every mail in the re-analyze window (Settings). Clears mails/items/projects but keeps what the owner taught
// (people, rules, corrections, decisions).
app.MapPost("/api/reanalyze", async (Db db, Pipeline p, BackupService backups) =>
{
    if (Gate() is { } blocked) return blocked;
    // The old analysis cost money and the new one may turn out worse (about 4% of the mails change category from run to run): keep a copy.
    try { backups.CreateExtra("before-reanalyze"); }
    catch (Exception e) { return Results.Json(new { error = "Not started: the safety backup of the database failed first (" + e.Message + ")." }, statusCode: 500); }
    db.Reset();
    return Results.Ok(await p.IngestAsync("reanalyze"));
});

// Content-free check of the mail reader: counts only, nothing is stored or sent to the model.
app.MapGet("/api/source/check", async (IMailSource src) =>
{
    var mails = await src.GetMailsAsync();
    return new
    {
        source = src.GetType().Name,
        total = mails.Count,
        distinctMessages = mails.Select(m => m.Id).Distinct().Count(),
        received = mails.Count(m => m.Direction == "received"),
        sent = mails.Count(m => m.Direction == "sent"),
        conversations = mails.Select(m => m.ConversationId).Distinct().Count(),
        emptyBodies = mails.Count(m => string.IsNullOrWhiteSpace(m.Body)),
        avgBodyChars = mails.Count == 0 ? 0 : (int)mails.Average(m => m.Body.Length),
        maxBodyChars = mails.Count == 0 ? 0 : mails.Max(m => m.Body.Length),
        perDay = mails.GroupBy(m => m.ReceivedAt[..10]).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count())
    };
});

app.MapPost("/api/reset", (Db db) => { db.Reset(); return Results.Ok("database cleared (learned knowledge is kept)"); });

// ---- Teach UI: what the owner tells the assistant ----
app.MapGet("/api/meta", (Db db, Pipeline p) => new
{
    roles = Roles.All,
    topics = db.Topics().Select(t => new { t.Id, t.Name }).Append(new { Id = "unsorted", Name = "Unclassified" }),
    projects = db.Projects().Select(p => p.Name),
    mails = db.Mails().Count(m => m.Status == "analyzed"),
    pending = db.Mails().Count(m => m.Status != "analyzed"),
    realMail = useOutlook,
    // installed = the copy started by install.ps1 (starts with Windows); ownsScheduledWork = this copy does the morning run and the backups
    installed = cfg.GetValue("Installed", false),
    ownsScheduledWork = instanceLock.IsOwner,
    latestMailDate = p.LatestMailDate().ToString("yyyy-MM-dd"),
    // What "Re-analyze all" would cost: the mails of the re-analyze window (Settings), estimated from the mail volume of the last 14 days.
    // Mails sorted by a fast rule are free; the rest cost the measured average per analysis call.
    reanalyzeDays = db.LoadDataSettings().ReanalyzeDays,
    reanalyzeMails = EstimateReanalyzeMails(db),
    reanalyzeEstimateUsd = Math.Round(EstimateReanalyzeMails(db) * UsageStats.AnalysisCostPerMail(db.UsageRows(), prices), 2),
    reportDir = p.OutputDir,
    version = VersionInfo.Current
});

int EstimateReanalyzeMails(Db database)
{
    var cutoff = DateTime.UtcNow.AddDays(-14).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
    var perDay = database.Mails().Count(m => m.Status == "analyzed" && m.RuleId == null && string.CompareOrdinal(m.ReceivedAt, cutoff) >= 0) / 14.0;
    return (int)Math.Round(perDay * Math.Clamp(database.LoadDataSettings().ReanalyzeDays, 1, 365));
}

app.MapGet("/api/knowledge/parties", (Db db) => db.KnownParties());
app.MapPost("/api/knowledge/parties", (Db db, PartyInput i) =>
{
    if (string.IsNullOrWhiteSpace(i.Name)) return Results.BadRequest("name is required");
    if (!Roles.All.Contains(i.Role)) return Results.BadRequest("unknown role");
    db.UpsertKnownParty(new KnownParty
    {
        Name = i.Name.Trim(),
        Kind = i.Kind == "organization" ? "organization" : "person",
        Role = i.Role,
        Title = string.IsNullOrWhiteSpace(i.Title) ? null : i.Title.Trim(),
        Notes = i.Notes
    });
    return Results.Ok();
});
app.MapDelete("/api/knowledge/parties/{id:long}", (Db db, long id) => { db.DeleteKnownParty(id); return Results.Ok(); });
app.MapGet("/api/knowledge/candidates", (Db db) => PartyDirectory.Candidates(db.Projects(), db.KnownParties()));

app.MapGet("/api/knowledge/corrections", (Db db) => db.Corrections(200));
app.MapGet("/api/knowledge/rules", (Db db) => db.Rules());
app.MapPost("/api/knowledge/rules", (Db db, RuleInput i) =>
{
    if (string.IsNullOrWhiteSpace(i.Text)) return Results.BadRequest("text is required");
    db.AddRule(i.Text.Trim());
    return Results.Ok();
});
app.MapDelete("/api/knowledge/rules/{id:long}", (Db db, long id) => { db.DeleteRule(id); return Results.Ok(); });

// ---- Working with findings: the Today list, marks, and - on an explicit click only - changes to the real mailbox ----
// Statistics: mails per day (what VERA read) and per week for six months (counted in Outlook, in all folders). Counting only; no model, no mail text.
app.MapGet("/api/stats", (Db db, MailStatsService stats) =>
    StatsView.Build(db, DateOnly.FromDateTime(DateTime.Now), Math.Clamp(db.LoadDataSettings().ReanalyzeDays, 1, 60), TimeZoneInfo.Local, stats.Running));
app.MapPost("/api/stats/refresh", (MailStatsService stats) => stats.Start() ? Results.Accepted() : Results.Conflict("A count is running already."));

app.MapGet("/api/today", (Db db) => TodayView.Build(db, DateOnly.FromDateTime(DateTime.Now)));

app.MapPost("/api/items/{id:long}/mark", (Db db, long id, ItemMarkInput i) =>
{
    if (i.Status is not ("done" or "dismissed" or "snoozed")) return Results.BadRequest("status must be done, dismissed or snoozed");
    if (i.Status == "snoozed" && !DateOnly.TryParse(i.Until, out _)) return Results.BadRequest("snoozing needs a date");
    db.MarkItem(id, i.Status, i.Until);
    return Results.Ok();
});

// Tidy up: candidates are only listed here; the owner confirms them, and the batch can be undone.
app.MapGet("/api/tidy", (Db db) =>
{
    var (total, groups) = TidyView.Build(db, DateOnly.FromDateTime(DateTime.Now));
    return new { total, overdueDays = TidyView.OverdueDays, staleDays = TidyView.StaleDays, groups };
});

app.MapPost("/api/items/bulk-mark", (Db db, BulkMarkInput i) =>
{
    if (i.Status is not ("done" or "dismissed" or "snoozed")) return Results.BadRequest("status must be done, dismissed or snoozed");
    if (i.Status == "snoozed" && !DateOnly.TryParse(i.Until, out _)) return Results.BadRequest("snoozing needs a date");
    if (i.Ids is null || i.Ids.Count == 0 || i.Ids.Count > 300) return Results.BadRequest("between 1 and 300 findings");
    var open = db.Items().Where(x => x.Status == "open").Select(x => x.Id).ToHashSet();   // only findings that are open right now
    var ids = i.Ids.Distinct().Where(open.Contains).ToList();
    foreach (var id in ids) db.MarkItem(id, i.Status, i.Until);
    return Results.Ok(new { marked = ids.Count, ids });
});

app.MapPost("/api/items/bulk-reopen", (Db db, BulkReopenInput i) =>
    i.Ids is null || i.Ids.Count > 300 ? Results.BadRequest("at most 300 findings") : Results.Ok(new { reopened = db.ReopenItems(i.Ids) }));

app.MapPost("/api/projects/close", (Db db, ProjectNameInput i) => Results.Ok(new { closed = db.CloseProject(i.Name) }));

// Projects tab: what the mails say about each project; rename or merge (remembered, also across "Re-analyze all").
app.MapGet("/api/projects/overview", (Db db) => ProjectsView.Overview(db, DateOnly.FromDateTime(DateTime.Now)));
app.MapGet("/api/project", (Db db, string name) =>
    ProjectsView.Detail(db, name, DateOnly.FromDateTime(DateTime.Now)) is { } d ? Results.Ok(d) : Results.NotFound("unknown project"));
// The project memory: one model call, from what is already stored. Same consent gate as every other call that sends mail content.
app.MapPost("/api/projects/summary", async (Pipeline pipeline, ProjectNameInput i) =>
{
    if (Gate() is { } blocked) return blocked;
    try
    {
        var s = await pipeline.SummarizeProjectAsync(i.Name ?? "", DateOnly.FromDateTime(DateTime.Now));
        return Results.Ok(new { text = s.Text, at = s.At, mails = s.Mails });
    }
    catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
});
app.MapPost("/api/projects/rename", (Db db, ProjectRenameInput i) =>
{
    try
    {
        var (merged, mails) = db.RenameOrMergeProject(i.From ?? "", i.To ?? "");
        return Results.Ok(new { merged, mails });
    }
    catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
    catch (ArgumentException e) { return Results.BadRequest(e.Message); }
});

// "Park": handled elsewhere (a phone call, someone else's job). Hidden from Today and the reports until a new mail arrives on the topic.
app.MapPost("/api/items/{id:long}/park", (Db db, long id, ParkInput i) =>
{
    if (i.Scope is not ("item" or "project")) return Results.BadRequest("scope must be item or project");
    var parkId = db.Park(id, i.Scope, i.Note);
    return parkId == 0 ? Results.NotFound("unknown finding") : Results.Ok(new { parkId });
});
app.MapPost("/api/parks/{id:long}/release", (Db db, long id) => { db.ReleaseParkNow(id); return Results.Ok(); });
app.MapPost("/api/parks/{id:long}/ack", (Db db, long id) => { db.AcknowledgePark(id); return Results.Ok(); });

// Preview for the "Done" dialog: which mails belong to this finding, and what do they look like in Outlook right now? Changes nothing.
app.MapGet("/api/items/{id:long}/cleanup-preview", async (Db db, OutlookActions oa, long id) =>
{
    var item = db.Items().FirstOrDefault(x => x.Id == id);
    if (item?.MailId is null) return Results.NotFound();
    var source = db.Mail(item.MailId);
    var related = db.RelatedMails(item.MailId);
    var states = new Dictionary<string, MailboxState>();
    if (useOutlook && related.Count > 0)
        foreach (var s in await oa.StateAsync(related.Select(m => new MailRef(m.Id, m.MessageId, m.EntryId, m.StoreId)).ToList()))
            states[s.Id] = s;
    return Results.Json(new
    {
        canActOnMailbox = useOutlook,
        project = source?.Project,
        otherOpenItems = source?.Project is null ? 0 : db.OpenItemsInProject(source.Project, id),
        mails = related.Select(m => new { m.Id, m.Subject, receivedOn = m.ReceivedAt[..10], state = states.GetValueOrDefault(m.Id) })
    });
});

app.MapPost("/api/mails/{id}/open", async (Db db, OutlookActions oa, string id) =>
{
    if (!useOutlook) return Results.BadRequest("Opening mails only works with the real mailbox.");
    var m = db.Mail(id);
    if (m is null) return Results.NotFound("unknown mail");
    if (string.IsNullOrEmpty(m.EntryId) && string.IsNullOrEmpty(m.MessageId))
        return Results.NotFound("This mail has no Outlook locator yet. Press \"Analyze new mails\" once (known mails cost nothing) and try again.");
    var result = await oa.OpenAsync(new MailRef(m.Id, m.MessageId, m.EntryId, m.StoreId));
    return result == "ok" ? Results.Ok() : Results.NotFound(result);
});

app.MapPost("/api/mailbox/act", async (Db db, OutlookActions oa, MailboxActInput i) =>
{
    if (!useOutlook) return Results.BadRequest("Only available for the real mailbox.");
    if (i.Action is not ("mark-read" or "archive")) return Results.BadRequest("action must be mark-read or archive");
    var mails = db.MailsByIds(i.MailIds ?? []);   // only mails the assistant itself knows - never arbitrary ids from the request
    if (mails.Count == 0) return Results.BadRequest("no known mails selected");
    var refs = mails.Select(m => new MailRef(m.Id, m.MessageId, m.EntryId, m.StoreId)).ToList();
    var results = i.Action == "archive" ? await oa.ArchiveAsync(refs) : await oa.MarkReadAsync(refs);
    var batch = Guid.NewGuid().ToString("N");
    foreach (var r in results)
    {
        db.LogMailboxAction(batch, i.Action, r.Id, r.Ok, r.Detail, r.FromFolderId, r.FromStoreId);
        if (r.NewEntryId is not null) db.UpdateLocator(r.Id, r.NewEntryId, r.NewStoreId);   // a moved mail has a new entry id
    }
    return Results.Json(new { batch, action = i.Action, results = results.Select(r => new { r.Id, r.Ok, r.Detail }) });
});

app.MapPost("/api/mailbox/undo/{batch}", async (Db db, OutlookActions oa, string batch) =>
{
    if (!useOutlook) return Results.BadRequest("Only available for the real mailbox.");
    var rows = db.MailboxBatch(batch).Where(r => r.Ok && !r.Undone && (r.Detail is "marked read" or "moved to Archive")).ToList();
    if (rows.Count == 0) return Results.NotFound("nothing to undo in this batch");
    var mails = db.MailsByIds(rows.Select(r => r.MailId)).ToDictionary(m => m.Id);
    var undo = rows.Where(r => mails.ContainsKey(r.MailId)).Select(r =>
    {
        var m = mails[r.MailId];
        return new UndoRef(new MailRef(m.Id, m.MessageId, m.EntryId, m.StoreId), r.Detail!, r.FromFolderId, r.FromStoreId);
    }).ToList();
    var results = await oa.UndoAsync(undo);
    foreach (var r in results) if (r.NewEntryId is not null) db.UpdateLocator(r.Id, r.NewEntryId, r.NewStoreId);
    db.MarkBatchUndone(batch);
    return Results.Json(new { results = results.Select(r => new { r.Id, r.Ok, r.Detail }) });
});

// ---- Status strip: cheap, no model call, always answerable. The page asks every few seconds; when this stops answering the page says so. ----
// No user management yet: the program listens on this computer only, unless the owner chose "all network interfaces" on purpose (see ServerAddress).

string CurrentAddress(IServer server) => server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault() ?? "";
string ToLocal(string utcIso) => DateTime.Parse(utcIso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind)
    .ToLocalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);

app.MapGet("/api/status", (Db db, Pipeline p, AutoAnalyzer auto, MorningRun morning, InstanceLock inst, IServer server) =>
{
    var (analyzed, pending, failed) = db.MailCounts();
    var last = db.IngestRuns(1).FirstOrDefault();
    var analyzing = p.IsBusy;
    return new
    {
        alive = true,
        startedAt = startedAt.ToString("o"),
        installed,
        ownsScheduledWork = inst.IsOwner,
        address = CurrentAddress(server),
        version = VersionInfo.Current.Version,
        exposed = ServerAddress.IsExposedUrl(CurrentAddress(server)),   // true = other computers can reach this page (and there is no login)
        activity = new
        {
            busy = analyzing || morning.Running,
            kind = analyzing ? p.CurrentTrigger : morning.Running ? "morning" : null,
            text = analyzing ? (p.Progress.Total > 0 ? $"Analyzing mails ({p.Progress.Done} of {p.Progress.Total})..." : "Reading the mailbox...")
                             : morning.Running ? morning.Phase : "",
        },
        auto = auto.Describe(),
        lastCheck = last is null ? null : new
        {
            last.Id, at = ToLocal(last.At), last.StartedBy, last.Found, last.Analyzed, last.Failed, last.ByRule, last.NewItems, last.Error,
            seconds = Math.Round(last.Seconds, 1)
        },
        morning = morning.Status(),
        mails = new { analyzed, pending, failed }
    };
});

// ---- Settings ----
app.MapGet("/api/settings", (Db db, IServer server) =>
{
    var chosen = db.LoadServerSettings();
    var profile = configFiles.Find(cfg["ProfileFile"]);
    var topics = configFiles.Find(cfg["TopicsFile"] ?? "sample-data/topics.json");
    var gateMessage = consent.Check();
    return new
    {
        auto = db.LoadAutoSettings(),
        data = db.LoadDataSettings(),
        identity = IdentityView(db),
        server = new
        {
            host = chosen.Host ?? configuredPort.Host, port = chosen.Port ?? configuredPort.Port, hosts = ServerAddress.Options,
            exposedNow = ServerAddress.IsExposedUrl(CurrentAddress(server)),
            overridden = chosen.Host is not null || chosen.Port is not null, canRestart = installed
        },
        limits = new { minIntervalMinutes = AutoAnalyzer.MinIntervalMinutes, maxIntervalMinutes = AutoAnalyzer.MaxIntervalMinutes },
        info = new
        {
            installed, address = CurrentAddress(server), version = VersionInfo.Current, startedAt = startedAt.ToString("o"),
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, model = cfg["Model"], mailSource = useOutlook ? "Outlook (real mailbox)" : "Sample data (fictional mails)",
            consentAllowed = gateMessage is null, consentMessage = gateMessage,
            dataFolder, database = dbPath, backups = backupDir, logs = Path.Combine(dataFolder, "logs"),
            profile = profile is null ? null : new { profile.Path, profile.IsTemplate },
            topics = topics is null ? null : new { topics.Path, topics.IsTemplate }
        }
    };
});

bool ValidTime(string? t) => System.Text.RegularExpressions.Regex.IsMatch(t ?? "", @"^([01]\d|2[0-3]):[0-5]\d$");

app.MapPost("/api/settings/auto", (Db db, AutoAnalyzeInput i) =>
{
    if (i.IntervalMinutes < AutoAnalyzer.MinIntervalMinutes || i.IntervalMinutes > AutoAnalyzer.MaxIntervalMinutes)
        return Results.BadRequest($"The interval must be between {AutoAnalyzer.MinIntervalMinutes} and {AutoAnalyzer.MaxIntervalMinutes} minutes.");
    if (!ValidTime(i.ActiveFrom) || !ValidTime(i.ActiveTo)) return Results.BadRequest("Active hours must look like 07:00.");
    if (string.CompareOrdinal(i.ActiveFrom, i.ActiveTo) >= 0) return Results.BadRequest("The active hours must start before they end.");
    db.SaveAutoSettings(new AutoAnalyzeSettings
    {
        Enabled = i.Enabled, IntervalMinutes = i.IntervalMinutes, ActiveFrom = i.ActiveFrom, ActiveTo = i.ActiveTo, WorkdaysOnly = i.WorkdaysOnly
    });
    return Results.Ok();
});

// Who the owner is. What the owner types here wins over appsettings.json and over what the sent mails show; empty fields fall back to those.
static object IdentityView(Db db)
{
    var typed = db.LoadIdentitySettings();
    var now = db.Identity();
    return new
    {
        typed = new { name = typed.Name ?? "", aliases = typed.Aliases, addresses = typed.Addresses },
        effective = new { name = now.DisplayName, aliases = now.Aliases, addresses = now.Addresses, known = now.IsKnown }
    };
}

app.MapPost("/api/settings/identity", (Db db, IdentitySettingsInput i) =>
{
    static List<string> Clean(IEnumerable<string>? values) =>
        (values ?? []).Select(v => v.Trim()).Where(v => v.Length > 0 && v.Length <= 120).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
    var name = (i.Name ?? "").Trim();
    if (name.Length > 120) return Results.BadRequest("The name is too long.");
    var addresses = Clean(i.Addresses);
    if (addresses.Any(a => !a.Contains('@') || a.Contains(' '))) return Results.BadRequest("An e-mail address must look like name@example.com.");
    db.SaveIdentitySettings(new IdentitySettings { Name = name.Length > 0 ? name : null, Aliases = Clean(i.Aliases), Addresses = addresses });
    return Results.Ok(IdentityView(db));
});

app.MapPost("/api/settings/data", (Db db, DataSettingsInput i) =>
{
    if (i.ReanalyzeDays is < 1 or > 365) return Results.BadRequest("Between 1 and 365 days.");
    db.SaveDataSettings(new DataSettings { ReanalyzeDays = i.ReanalyzeDays });
    return Results.Ok();
});

app.MapPost("/api/settings/server", (Db db, IServer server, ServerSettingsInput i) =>
{
    if (!ServerAddress.IsAllowed(i.Host))
        return Results.BadRequest("Choose one of the offered addresses: this computer only (127.0.0.1, localhost, [::1]) or all network interfaces (0.0.0.0).");
    if (i.Port is < 1024 or > 65535) return Results.BadRequest("The port must be between 1024 and 65535.");
    var running = Uri.TryCreate(CurrentAddress(server), UriKind.Absolute, out var uri) ? uri : null;
    var unchanged = running is not null && running.Port == i.Port;
    if (!unchanged && !PortIsFree(i.Host!, i.Port)) return Results.BadRequest($"Port {i.Port} is already in use by another program. Pick another one.");
    db.SaveServerSettings(new ServerSettings { Host = i.Host!.ToLowerInvariant(), Port = i.Port });
    return Results.Ok(new { restartNeeded = true, installedOnly = !installed });
});

static bool PortIsFree(string host, int port)
{
    try
    {
        var listener = new TcpListener(ServerAddress.ListenerAddress(host), port);
        listener.Start();
        listener.Stop();
        return true;
    }
    catch (SocketException) { return false; }
}

// The installed copy starts a new copy of itself (which waits for this one to end) and stops. Only that copy: a development session is
// restarted from Visual Studio.
app.MapPost("/api/server/restart", (IHostApplicationLifetime lifetime) =>
{
    if (!installed) return Results.BadRequest("Only the installed copy can restart itself. Restart your development session from Visual Studio.");
    Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--wait-for-pid={Environment.ProcessId}") { WorkingDirectory = root, UseShellExecute = false });
    _ = Task.Run(async () => { await Task.Delay(400); lifetime.StopApplication(); });
    return Results.Ok(new { restarting = true });
});

// ---- Backups of the database ----
app.MapGet("/api/backups", (BackupService b) => b.List());
app.MapPost("/api/backups", (BackupService b) =>
{
    try { return Results.Ok(new { name = b.CreateExtra("manual") }); }
    catch (Exception e) { return Results.Json(new { error = "Backup failed: " + e.Message }, statusCode: 500); }
});

// ---- The morning run: analyze new mails + write the reports once a day, on a schedule (off until the owner switches it on) ----
app.MapGet("/api/brief", (MorningRun m) => m.State());

app.MapPost("/api/brief/settings", (Db db, BriefSettingsInput i) =>
{
    if (!System.Text.RegularExpressions.Regex.IsMatch(i.Time ?? "", @"^([01]\d|2[0-3]):[0-5]\d$")) return Results.BadRequest("time must look like 07:30");
    db.SaveBriefSettings(new BriefSettings
    {
        Enabled = i.Enabled, Time = i.Time!, WorkdaysOnly = i.WorkdaysOnly, DailyReport = i.DailyReport, WeeklyReport = i.WeeklyReport,
        DraftInOutlook = i.DraftInOutlook
    });
    return Results.Ok();
});

// "Put this brief in my Drafts": the draft from the latest finished run, on demand. Only saved in Drafts, never sent; no model call, no cost.
app.MapPost("/api/brief/draft", async (MorningRun m) =>
{
    if (!useOutlook) return Results.BadRequest("Creating a draft needs the real mailbox.");
    try { return Results.Ok(new { subject = await m.CreateDraftFromLastRunAsync() }); }
    catch (Exception e) { return Results.Json(new { error = e.Message }, statusCode: 500); }
});

// The "open mail" links in the morning-brief draft land here. A click in Outlook opens the browser, which opens the mail in Outlook.
// Only mails the program knows, and only a real page navigation: an image or script embedded in some other web page is refused.
app.MapGet("/open/{id}", async (HttpContext http, Db db, OutlookActions oa, string id) =>
{
    const string page = "<!doctype html><meta charset=utf-8><title>Mail Assistant</title><body style=\"font-family:sans-serif;margin:3em\">{0}</body>";
    var dest = http.Request.Headers["Sec-Fetch-Dest"].ToString();
    if (dest.Length > 0 && dest != "document") return Results.StatusCode(403);
    if (!useOutlook) return Results.Text(string.Format(page, "Opening a mail needs the real mailbox."), "text/html; charset=utf-8", null, 400);
    var m = db.Mail(id);
    if (m is null) return Results.Text(string.Format(page, "The assistant does not know this mail."), "text/html; charset=utf-8", null, 404);
    var result = await oa.OpenAsync(new MailRef(m.Id, m.MessageId, m.EntryId, m.StoreId));
    return result == "ok"
        ? Results.Text(string.Format(page, "Opened in Outlook. You can close this tab."), "text/html; charset=utf-8")
        : Results.Text(string.Format(page, System.Net.WebUtility.HtmlEncode(result)), "text/html; charset=utf-8", null, 404);
});

// "Run now": the same run, on demand and whatever the schedule says. Returns at once; the page watches the progress.
app.MapPost("/api/brief/run", (MorningRun m) =>
{
    if (Gate() is { } blocked) return blocked;
    if (m.Running) return Results.Conflict("A run is already in progress.");
    _ = Task.Run(() => m.RunAsync("manual"));
    return Results.Accepted();
});

// ---- Reply drafts: the model writes the text, the owner reviews it on the page, Outlook creates the draft. Nothing is ever sent. ----
app.MapPost("/api/items/{id:long}/draft", async (Db db, ClaudeService claude, long id, DraftRequest i) =>
{
    if (Gate() is { } blocked) return blocked;
    var item = db.Items().FirstOrDefault(x => x.Id == id);
    var source = item?.MailId is null ? null : db.Mail(item.MailId);
    if (item is null || source is null) return Results.NotFound("unknown finding");

    var thread = db.ThreadMails(source.ConversationId);
    if (thread.Count == 0) thread = [source];
    // out-of-office answers and delivery notices are noise: never reply to them and do not show them to the model
    var real = thread.Where(m => !MailKinds.IsAutoReply(m.Subject)).ToList();
    if (real.Count > 0) thread = real;
    // reply to the latest mail the owner RECEIVED; if the owner only wrote in this thread, to the latest one
    var target = thread.LastOrDefault(m => m.Direction == "received") ?? thread[^1];
    // the first mail decides the language, so it is always shown, plus the latest five
    var shown = thread.Count <= 6 ? thread : thread.Take(1).Concat(thread.TakeLast(5)).ToList();
    var project = source.Project is null ? null : db.Projects().FirstOrDefault(p => string.Equals(p.Name, source.Project, StringComparison.OrdinalIgnoreCase));
    var others = source.Project is null ? [] : db.OpenFindingsOfProject(source.Project, id, 8);

    var draft = await claude.DraftAsync(db.Identity().DisplayName, item, target, shown, db.RecentSentMails(source.ConversationId, 3), project, others, db.KnownParties(), i.Instruction);
    var draftId = db.SaveDraft(id, target.Id, draft.Language, i.Instruction, draft.Body, draft.Notes);
    return Results.Json(new
    {
        draftId,
        target = new { target.Id, target.Subject, from = target.FromAddr, date = target.ReceivedAt[..10], target.Direction },
        threadMails = thread.Count,
        language = draft.Language, body = draft.Body, notes = draft.Notes
    });
});

app.MapPost("/api/drafts/create", async (Db db, OutlookActions oa, DraftCreateInput i) =>
{
    if (!useOutlook) return Results.BadRequest("Creating a draft needs the real mailbox.");
    if (string.IsNullOrWhiteSpace(i.Body) || i.Body.Length > 20000) return Results.BadRequest("The draft text is empty or too long.");
    var m = db.Mail(i.MailId);
    if (m is null) return Results.NotFound("unknown mail");
    var work = oa.CreateReplyDraftAsync(new MailRef(m.Id, m.MessageId, m.EntryId, m.StoreId), i.Body, i.ReplyAll);
    // Outlook asks "Automatic Picture Download" before it opens a reply to a mail with blocked pictures, and waits for an answer.
    // Do not hold the page forever: say so, the draft opens as soon as the dialog is answered.
    if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(45))) != work)
        return Results.Accepted(null, "Outlook is waiting for an answer in a dialog (probably about downloading pictures). " +
                                      "Answer it in Outlook - the draft opens right after.");
    var result = await work;
    if (result != "ok") return Results.NotFound(result);
    if (i.DraftId is { } draftId) db.MarkDraftCreated(draftId);
    return Results.Ok();
});

// ---- Fast rules: patterns the owner defines. A matching mail is sorted without a model call. ----
app.MapGet("/api/fastrules", (Db db) =>
{
    var counts = db.RuleMatchCounts();
    return db.FastRules().Select(r => new
    {
        r.Id, r.Name, r.SubjectContains, r.SenderContains, r.TopicId, r.Enabled, matched = counts.GetValueOrDefault(r.Id)
    });
});
app.MapPost("/api/fastrules", (Db db, FastRuleInput i) =>
{
    if (FastRuleEngine.Validate(i, db.Topics().Select(t => t.Id)) is { } error) return Results.BadRequest(error);
    var s = i.SubjectContains?.Trim();
    var f = i.SenderContains?.Trim();
    db.SaveFastRule(new FastRule
    {
        Id = i.Id ?? 0,
        Name = string.IsNullOrWhiteSpace(i.Name) ? (s ?? f ?? "rule") : i.Name.Trim(),
        SubjectContains = string.IsNullOrEmpty(s) ? null : s,
        SenderContains = string.IsNullOrEmpty(f) ? null : f,
        TopicId = i.TopicId,
        Enabled = i.Enabled ?? true
    });
    return Results.Ok();
});
app.MapDelete("/api/fastrules/{id:long}", (Db db, long id) => { db.DeleteFastRule(id); return Results.Ok(); });
// "Test on my mails": how many of the mails already in the database would the rule have caught?
app.MapPost("/api/fastrules/preview", (Db db, FastRuleInput i) =>
{
    if (FastRuleEngine.Validate(i, db.Topics().Select(t => t.Id)) is { } error) return Results.Json(new { error });
    var probe = new FastRule { SubjectContains = i.SubjectContains, SenderContains = i.SenderContains, TopicId = i.TopicId };
    var all = db.Mails();
    var hits = all.Where(m => FastRuleEngine.Matches(probe, m.Subject, m.FromAddr)).ToList();
    return Results.Json(new
    {
        total = all.Count,
        matches = hits.Count,
        samples = hits.Take(5).Select(m => m.Subject).ToList(),
        senders = hits.Select(m => FastRuleEngine.Address(m.FromAddr)).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList(),
        warning = string.IsNullOrWhiteSpace(i.SenderContains)
            ? "No sender condition: anyone can send a mail with this subject and skip the model's check for phishing."
            : hits.Count > all.Count / 2 && all.Count > 10 ? "This rule would catch more than half of your mails - the pattern is probably too general." : null
    });
});
app.MapGet("/api/fastrules/suggestions", (Db db) =>
    FastRuleEngine.Suggest(db.Mails(), db.FastRules(), UsageStats.AnalysisCostPerMail(db.UsageRows(), prices)));

app.MapGet("/api/review/mails", (Db db, bool? medium) => db.ReviewMails(medium == true).Select(m => new
{
    m.Id, m.ReceivedAt, m.Direction, from = m.FromAddr, m.Subject, m.Summary, m.TopicId, m.Project, m.Confidence
}));
app.MapPost("/api/review/mails/{id}", (Db db, string id, CorrectionInput i) =>
{
    var valid = db.Topics().Select(t => t.Id).Append("unsorted");
    if (!valid.Contains(i.TopicId)) return Results.BadRequest("unknown category");
    if (i.Project is { Length: > 120 }) return Results.BadRequest("project name too long");
    db.ApplyCorrection(id, i.TopicId, i.Project);
    return Results.Ok();
});

app.MapGet("/api/report", async (Pipeline p, string? period, string? date) =>
{
    if (Gate() is { } blocked) return blocked;
    period ??= "daily";
    if (period is not ("daily" or "weekly")) return Results.BadRequest("period must be daily or weekly");
    DateOnly day;
    if (date is null) day = p.LatestMailDate();
    else if (!DateOnly.TryParse(date, out day)) return Results.BadRequest("date must look like 2026-12-16");
    return Results.Text(await p.ReportAsync(period, day), "text/markdown; charset=utf-8");
});

// Token usage and estimated cost (the ledger is kept across re-analysis).
app.MapGet("/api/usage", (Db db) => UsageStats.Summarize(db.UsageRows(), prices, db.Mails().Count(m => m.RuleId != null)));

// Reports that were already written (Markdown files next to the database).
app.MapGet("/api/reports", (Pipeline p) => p.ListReports());
app.MapGet("/api/reports/{name}", (Pipeline p, string name) =>
    p.ReadReport(name) is { } text ? Results.Text(text, "text/markdown; charset=utf-8") : Results.NotFound());

app.Run();
