using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

/// <summary>Runs only when VERA_LIVE_EVAL=1: these tests ask the real model and cost a few cents per run (about 7 mails).</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("VERA_LIVE_EVAL") != "1")
            Skip = "Asks the real model and costs money. Set VERA_LIVE_EVAL=1 to run it (model: VERA_EVAL_MODEL, default claude-sonnet-5-5-zdr).";
    }
}

/// <summary>
/// What the analysis prompt must keep getting right. Each case is a made-up mail (Live\cases.json); the assertions are about the finished
/// result: what the model said, after the code's own rules (FindingRules) had their say. A prompt change that fixes one case and breaks
/// another shows up here. Run:  $env:VERA_LIVE_EVAL=1; dotnet test Vera.Tests --filter Category=Live --logger "console;verbosity=detailed"
/// </summary>
[Trait("Category", "Live")]
public class LiveEvalTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempDb _temp = new();
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public void Dispose() => _temp.Dispose();

    private record OpenItemCase(long Id, string Kind, string Owner, string Topic, string Text, string Conversation, string Project);
    private record MailCase(string Id, string Conversation, string Direction, string Received, string From, string To, string Cc, string Subject, string Body);
    private record EarlierCase(string Id, string Direction, string From, string Received, string Summary, string Project);
    private record DecisionCase(long Id, string Text, string Created);
    private record CaseData(MailCase Mail, List<OpenItemCase>? OpenItems, List<EarlierCase>? Earlier, List<DecisionCase>? Decisions);

    /// <summary>The result of one analysis, after the code's rules.</summary>
    private record Outcome(MailAnalysis Analysis, OwnerIdentity Me, MailRow Mail, List<OpenItemCase> Open);

    private async Task<Outcome> RunAsync(string caseName)
    {
        var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Live", "cases.json"))).RootElement;
        var data = file.GetProperty("cases").GetProperty(caseName).Deserialize<CaseData>(Json)!;
        var profile = file.GetProperty("profile").GetString()!;
        var topics = file.GetProperty("topics").Deserialize<List<Topic>>(Json)!;
        var projects = file.GetProperty("projects").Deserialize<List<ProjectRow>>(Json)!;
        var owner = file.GetProperty("owner");
        var me = OwnerIdentity.Build(owner.GetProperty("name").GetString(), null, owner.GetProperty("addresses").EnumerateArray().Select(a => a.GetString()!), []);

        var m = data.Mail;
        var mail = new MailRow
        {
            Id = m.Id, ConversationId = m.Conversation, Direction = m.Direction, ReceivedAt = m.Received, FromAddr = m.From,
            ToAddr = m.To, CcAddr = m.Cc, Subject = m.Subject, Body = m.Body
        };
        var open = data.OpenItems ?? [];
        var openRows = open.Select(o => new ItemRow { Id = o.Id, Kind = o.Kind, Owner = o.Owner, TopicId = o.Topic, Text = o.Text, Status = "open" }).ToList();

        var model = Environment.GetEnvironmentVariable("VERA_EVAL_MODEL") is { Length: > 0 } custom ? custom : "claude-sonnet-5-5-zdr";
        var claude = new ClaudeService(model, () => profile, _temp.Db, NullLogger<ClaudeService>.Instance, promptCaching: false);
        // what the pipeline tells the model about the conversation so far (see ThreadContext)
        var earlier = (data.Earlier ?? []).Select(e => new MailRow
        {
            Id = e.Id, ConversationId = m.Conversation, Direction = e.Direction, FromAddr = e.From, ReceivedAt = e.Received, Summary = e.Summary, Project = e.Project, Status = "analyzed"
        }).ToList();
        var decisions = (data.Decisions ?? []).Select(d => new ItemRow { Id = d.Id, Kind = "decision_made", Text = d.Text, CreatedAt = d.Created, Status = "recorded" }).ToList();
        var a = await claude.AnalyzeAsync(mail, topics, projects, openRows, me, new Knowledge([], [], []), cacheBatch: false,
            conversationItemIds: open.Where(o => o.Conversation == m.Conversation).Select(o => o.Id).ToList(),
            context: ThreadContext.Build(earlier, decisions));
        FindingRules.ApplyInvolvement(a, mail, me);   // the code's rules, as the pipeline applies them
        FindingRules.UseYouForTheOwner(a, me);

        output.WriteLine($"=== {caseName}: topic={a.TopicId} project='{a.Project}' resolves=[{string.Join(",", a.ResolvedItemIds)}] replaces=[{string.Join(",", a.SupersededDecisionIds)}] role={me.RoleIn(mail.Direction, mail.ToAddr, mail.CcAddr)}");
        output.WriteLine($"    summary: {a.Summary}");
        foreach (var i in a.NewItems) output.WriteLine($"  {i.Kind,-13} owner='{i.Owner}' involvement={i.Involvement,-12} | {i.Text}");
        return new Outcome(a, me, mail, open);
    }

    private static IEnumerable<NewItem> Todos(Outcome o) => o.Analysis.NewItems.Where(i => i.Kind != "decision_made");

    // ------------------------------------------------------------------ the cases

    [LiveFact]
    public async Task OnlyInCopy_TheFindingsOfOthersAreNotTheOwners()
    {
        var o = await RunAsync("cc-not-addressed");
        Assert.NotEmpty(Todos(o));
        Assert.DoesNotContain(Todos(o), i => i.Involvement is FindingRules.OwnerDoes or FindingRules.OwnerWaits);
        Assert.Contains(Todos(o), i => i.Involvement == FindingRules.OthersOnly);
    }

    [LiveFact]
    public async Task InCopyButAskedByName_ItIsTheOwners()
    {
        var o = await RunAsync("cc-addressed");
        Assert.Contains(Todos(o), i => o.Me.IsOwnerName(i.Owner) && i.Involvement == FindingRules.OwnerDoes);
    }

    [LiveFact]
    public async Task AQuestionTheOwnerAsks_IsOneFinding_AndTheOwnerWaitsForIt()
    {
        var o = await RunAsync("sent-question");
        var todos = Todos(o).ToList();
        // the question goes to two colleagues: ONE finding, not one per person and not once as a decision and again as an action
        var question = todos.Where(i => Regex.IsMatch(i.Text, @"deactivat|blacklist", RegexOptions.IgnoreCase)).ToList();
        Assert.Single(question);
        Assert.False(o.Me.IsOwnerName(question[0].Owner));                    // it is for the colleagues
        Assert.Equal(FindingRules.OwnerWaits, question[0].Involvement);
        Assert.DoesNotContain("Jane", question[0].Text);                      // the owner is "you" in the text, never named
        // the earlier mail only quoted below the question (a colleague passing the topic on) is history, not a new finding
        Assert.DoesNotContain(todos, i => Regex.IsMatch(i.Text, @"revoke", RegexOptions.IgnoreCase));
    }

    [LiveFact]
    public async Task ADeliveredPackage_ClosesTheRequest_AndCreatesNothingForTheOwner()
    {
        var o = await RunAsync("package-delivered");
        Assert.Contains(7L, o.Analysis.ResolvedItemIds);
        Assert.DoesNotContain(Todos(o), i => o.Me.IsOwnerName(i.Owner) && i.Involvement == FindingRules.OwnerDoes);
    }

    [LiveFact]
    public async Task AThankYou_CreatesNoTask()
    {
        var o = await RunAsync("thanks-no-task");
        Assert.Empty(Todos(o));
    }

    [LiveFact]
    public async Task ARequestToTakeCareOfSomething_IsNotTheWholeDelivery()
    {
        var o = await RunAsync("help-request");
        var mine = Todos(o).Where(i => i.Involvement == FindingRules.OwnerDoes).ToList();
        Assert.NotEmpty(mine);   // the owner is asked, so there is something for her
        Assert.DoesNotContain(mine, i => Regex.IsMatch(i.Text, @"^\s*(you\s+)?(implement|build|develop|program|create the integration)", RegexOptions.IgnoreCase));
    }

    [LiveFact]
    public async Task ANewDecision_ReplacesTheOldOneItNamesOnlyWhenItWasShown()
    {
        var o = await RunAsync("decision-superseded");
        Assert.Contains(31L, o.Analysis.SupersededDecisionIds);                                         // SAP HCM is out ...
        Assert.Contains(o.Analysis.NewItems, i => i.Kind == "decision_made" && i.Text.Contains("LDAP")); // ... LDAP is in
        Assert.Equal("HR sync Contoso", o.Analysis.Project, ignoreCase: true);
    }

    [LiveFact]
    public async Task AShortReply_IsUnderstoodThroughTheConversationSoFar()
    {
        var o = await RunAsync("short-reply-in-thread");
        Assert.Equal("Room booking Contoso", o.Analysis.Project, ignoreCase: true);                     // the same project, not a new one
        Assert.NotEqual("unsorted", o.Analysis.TopicId);
        Assert.Matches(@"(?i)AXM|management software|wireless|networked", o.Analysis.Summary);          // it knows what "yes, we have it" answers
    }

    [LiveFact]
    public async Task TheSamePackageForAnotherCustomer_IsNeverClosed()
    {
        var o = await RunAsync("two-customers");
        // Either the model gets it right, or the code's rule would have stopped it: customer A's request must not be closed by customer B's mail.
        var closesA = o.Analysis.ResolvedItemIds.Contains(11) &&
                      FindingRules.MayResolve("conv-a", "Customer A SDK", "integration-consulting", o.Mail.ConversationId, o.Analysis.Project, o.Analysis.TopicId);
        Assert.False(closesA);
        Assert.Contains(12L, o.Analysis.ResolvedItemIds);   // ... while customer B's own request is closed
    }
}
