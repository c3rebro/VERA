using Xunit;

/// <summary>Replaced decisions, the conversation lookup and the project summary material, on a throw-away database.</summary>
public class ProjectMemoryTests
{
    private static MailAnalysis Analysis(string project, params NewItem[] items) { var a = TestData.Analysis(items); a.Project = project; return a; }

    private static MailRow Analyzed(TempDb t, string id, string conversation, string direction, string project, string summary, string receivedAt, params NewItem[] items)
    {
        var mail = t.Add(id, conversation, direction, direction == "sent" ? TestData.JaneFrom : "Meyer, Pat <pat.meyer@partner.example>",
            "Doe, Jane", "", "Subject " + id, "Body of " + id, receivedAt);
        var a = Analysis(project, items); a.Summary = summary;
        t.Db.SaveAnalysis(mail, a, "t1", []);
        return t.Db.Mail(id)!;
    }

    [Fact]
    public void AReplacedDecisionStaysOnRecordButIsNoLongerCurrent()
    {
        using var t = new TempDb();
        Analyzed(t, "m1", "c1", "received", "HR sync", "HR export via SAP planned", "2026-12-10T09:00:00Z",
            TestData.Item("decision_made", "", "", "SAP HCM is the leading source."));
        var old = t.Db.Items().Single();
        Assert.Equal([old.Id], t.Db.ActiveDecisions("hr sync", 8).Select(d => d.Id));       // project name is case-insensitive

        var later = t.Add("m2", "c1", "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "Update", "LDAP it is.", "2026-12-14T09:00:00Z");
        var a = Analysis("HR sync", TestData.Item("decision_made", "", "", "LDAP is the leading source."));
        t.Db.SaveAnalysis(later, a, "t1", [], [old.Id]);

        Assert.Equal("m2", t.Db.Items().First(i => i.Id == old.Id).SupersededBy);
        var current = t.Db.ActiveDecisions("HR sync", 8);
        Assert.Single(current);
        Assert.Equal("LDAP is the leading source.", current[0].Text);
        Assert.Equal(2, t.Db.Items().Count(i => i.Kind == "decision_made"));                // nothing was deleted
    }

    [Fact]
    public void OnlyDecisionsCanBeReplaced_AndOnlyOnce()
    {
        using var t = new TempDb();
        Analyzed(t, "m1", "c1", "received", "Proj", "s", "2026-12-10T09:00:00Z",
            TestData.Item("decision_made", "", "", "Decision A"), TestData.Item("action", "Alex Rivera", "owner_waits", "An action"));
        var decision = t.Db.Items().Single(i => i.Kind == "decision_made");
        var action = t.Db.Items().Single(i => i.Kind == "action");

        var m2 = t.Add("m2", "c1", "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "S", "B", "2026-12-11T09:00:00Z");
        t.Db.SaveAnalysis(m2, Analysis("Proj"), "t1", [], [decision.Id, action.Id]);
        Assert.Equal("m2", t.Db.Items().Single(i => i.Id == decision.Id).SupersededBy);
        Assert.Null(t.Db.Items().Single(i => i.Id == action.Id).SupersededBy);               // an action is not a decision

        var m3 = t.Add("m3", "c1", "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "S", "B", "2026-12-12T09:00:00Z");
        t.Db.SaveAnalysis(m3, Analysis("Proj"), "t1", [], [decision.Id]);
        Assert.Equal("m2", t.Db.Items().Single(i => i.Id == decision.Id).SupersededBy);      // the first replacement stays
    }

    [Fact]
    public void TheEarlierMailsOfAConversationAreOnlyTheEarlierAnalyzedOnesOfThatConversation()
    {
        using var t = new TempDb();
        Analyzed(t, "a", "c1", "received", "P", "first", "2026-12-10T09:00:00Z");
        Analyzed(t, "b", "c1", "sent", "P", "second", "2026-12-11T09:00:00Z");
        Analyzed(t, "x", "other", "received", "Q", "another conversation", "2026-12-11T10:00:00Z");
        var newest = t.Add("c", "c1", "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "S", "B", "2026-12-12T09:00:00Z");   // not analyzed yet
        t.Add("d", "c1", "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "S", "B", "2026-12-13T09:00:00Z");              // later, and new

        var earlier = t.Db.EarlierMailsInConversation(newest, 6);
        Assert.Equal(["b", "a"], earlier.Select(m => m.Id));                                // newest first, nothing from "other", nothing later
        Assert.Equal("second", earlier[0].Summary);
        Assert.Empty(t.Db.EarlierMailsInConversation(new MailRow { Id = "z", ConversationId = "", ReceivedAt = "2026-12-12T09:00:00Z" }, 6));   // no conversation known
    }

    [Fact]
    public void ASummaryIsKeptByProjectName_AndTheOldOneGoesWhenTheProjectIsRenamed()
    {
        using var t = new TempDb();
        Analyzed(t, "m1", "c1", "received", "Old name", "s", "2026-12-10T09:00:00Z");
        t.Db.SaveProjectSummary(new ProjectSummaryRow { Name = "Old name", Text = "**Goal** ...", At = "2026-12-12T09:00:00Z", Mails = 1 });
        Assert.Equal("**Goal** ...", t.Db.GetProjectSummary("old NAME")!.Text);              // case-insensitive

        t.Db.SaveProjectSummary(new ProjectSummaryRow { Name = "Old name", Text = "newer", At = "2026-12-13T09:00:00Z", Mails = 2 });
        Assert.Equal("newer", t.Db.GetProjectSummary("Old name")!.Text);                      // one per project

        t.Db.RenameOrMergeProject("Old name", "New name");
        Assert.Null(t.Db.GetProjectSummary("Old name"));                                      // the text no longer fits a renamed or merged project
        Assert.Null(t.Db.GetProjectSummary("New name"));
    }

    // ---- the material for a project summary

    [Fact]
    public void TheSummaryMaterialHoldsTheCurrentStateAndFlagsReplacedDecisions()
    {
        using var t = new TempDb();
        Analyzed(t, "m1", "c1", "received", "HR sync", "Customer wants an HR sync", "2026-12-10T09:00:00Z",
            TestData.Item("decision_made", "", "", "SAP HCM is the leading source."),
            TestData.Item("action", "Alex Rivera", "owner_waits", "Provide the export folder"));
        Analyzed(t, "m2", "c1", "sent", "HR sync", "Jane answers", "2026-12-11T09:00:00Z");
        Analyzed(t, "x1", "c9", "received", "Other project", "unrelated", "2026-12-11T09:00:00Z", TestData.Item("action", "Jane Doe", "owner_does", "Unrelated"));
        var oldDecision = t.Db.Items().Single(i => i.Kind == "decision_made");
        var m3 = t.Add("m3", "c1", "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "S", "B", "2026-12-14T09:00:00Z");
        var a = Analysis("HR sync", TestData.Item("decision_made", "", "", "LDAP is the leading source."));
        a.Summary = "LDAP chosen";
        t.Db.SaveAnalysis(m3, a, "t1", [], [oldDecision.Id]);

        var project = t.Db.Projects().Single(p => p.Name == "HR sync");
        var data = ProjectSummary.Collect(project, t.Db.Mails(), t.Db.Items(), [], "Jane Doe", new DateOnly(2026, 12, 19));

        Assert.Equal(3, data.MailsInProject);
        Assert.Equal(["m1", "m2", "m3"], data.Mails.Select(m => m.Id));                      // chronological, only this project
        Assert.Single(data.OpenFindings);
        Assert.Equal("owner_waits", data.OpenFindings[0].Involvement);
        Assert.Equal(2, data.Decisions.Count);
        Assert.True(data.Decisions.Single(d => d.Id == oldDecision.Id).Replaced);
        Assert.False(data.Decisions.Single(d => d.Id != oldDecision.Id).Replaced);
        Assert.DoesNotContain(data.OpenFindings, f => f.Text == "Unrelated");
        Assert.Equal("Jane Doe", data.Owner);
        Assert.Equal("2026-12-19", data.Today);
    }

    [Fact]
    public void TheSummaryMaterialStaysSmallForALongProject()
    {
        using var t = new TempDb();
        for (var n = 1; n <= 55; n++)
            Analyzed(t, "m" + n, "c" + n, "received", "Big", new string('s', 900), $"2026-11-{(n % 28) + 1:00}T{n % 24:00}:00:00Z");
        var project = t.Db.Projects().Single();
        var data = ProjectSummary.Collect(project, t.Db.Mails(), t.Db.Items(), [], "Jane Doe", new DateOnly(2026, 12, 19));
        Assert.Equal(55, data.MailsInProject);
        Assert.Equal(ProjectSummary.MaxMails, data.Mails.Count);
        Assert.Equal(55 - ProjectSummary.MaxMails, data.OlderMailsNotShown);
        Assert.All(data.Mails, m => Assert.True(m.Summary.Length <= 403));                    // each summary is cut
    }
}
