using System.Text.Json;
using Xunit;

/// <summary>The Projects tab and Today must agree: what a project counts as open, and what Today shows of it.</summary>
public class ProjectsViewTests
{
    private static readonly DateOnly Today = new(2026, 12, 19);

    private static void Analyzed(TempDb t, string id, string conversation, string project, string receivedAt, params NewItem[] items)
    {
        var mail = t.Add(id, conversation, "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "Subject " + id, "Body of " + id, receivedAt);
        var a = TestData.Analysis(items); a.Project = project; a.Summary = "summary " + id;
        t.Db.SaveAnalysis(mail, a, "t1", []);
    }

    private static JsonElement Project(JsonElement overview, string name) =>
        overview.GetProperty("projects").EnumerateArray().Single(p => p.GetProperty("Name").GetString() == name);

    [Fact]
    public void ACardCountsEverythingOpen_AndSaysHowMuchOfItTodayLeavesOut()
    {
        using var t = new TempDb();
        Analyzed(t, "a1", "ca", "Alpha", "2026-12-10T09:00:00Z",
            TestData.Item("action", "Jane Doe", "owner_does", "Alpha one"), TestData.Item("action", "Jane Doe", "owner_does", "Alpha two"));
        Analyzed(t, "b1", "cb", "Beta", "2026-12-11T09:00:00Z",
            TestData.Item("action", "Jane Doe", "owner_does", "Beta one"), TestData.Item("action", "Jane Doe", "owner_does", "Beta two"), TestData.Item("action", "Jane Doe", "owner_does", "Beta three"));
        Analyzed(t, "c1", "cc", "Gamma", "2026-12-12T09:00:00Z", TestData.Item("action", "Jane Doe", "owner_does", "Gamma one"));

        // Beta is parked as a whole project; one finding of Gamma is snoozed
        t.Db.Park(t.Db.Items().First(i => i.Text == "Beta one").Id, "project", "handled by phone");
        t.Db.MarkItem(t.Db.Items().Single(i => i.Text == "Gamma one").Id, "snoozed", "2026-12-30");

        var overview = JsonSerializer.SerializeToElement(ProjectsView.Overview(t.Db, Today));
        var alpha = Project(overview, "Alpha"); var beta = Project(overview, "Beta"); var gamma = Project(overview, "Gamma");

        Assert.Equal((2, 2, 0), (alpha.GetProperty("openFindings").GetInt32(), alpha.GetProperty("inToday").GetInt32(), alpha.GetProperty("hidden").GetInt32()));
        Assert.Equal((3, 0, 3), (beta.GetProperty("openFindings").GetInt32(), beta.GetProperty("inToday").GetInt32(), beta.GetProperty("hidden").GetInt32()));   // parked: open, but not in Today
        Assert.Equal((1, 0, 1), (gamma.GetProperty("openFindings").GetInt32(), gamma.GetProperty("inToday").GetInt32(), gamma.GetProperty("hidden").GetInt32()));  // snoozed

        // the cards add up to what Today does not show
        var today = TodayView.Build(t.Db, Today);
        var shown = today.Overdue.Count + today.Soon.Count + today.Mine.Count + today.Waiting.Count + today.Unowned.Count + today.Others.Count;
        var inToday = overview.GetProperty("projects").EnumerateArray().Sum(p => p.GetProperty("inToday").GetInt32());
        Assert.Equal(shown, inToday);
    }

    [Fact]
    public void ACardSaysHowManyFindingsAreYours_WhateverTheProjectState()
    {
        using var t = new TempDb();
        // a project somebody else is working on, with one finding for the owner and one for a colleague
        Analyzed(t, "a1", "ca", "Alpha", "2026-12-10T09:00:00Z",
            TestData.Item("action", "Jane Doe", "owner_does", "Mine"), TestData.Item("action", "Alex Rivera", "owner_waits", "Theirs"));
        // a project where everything is with others
        Analyzed(t, "b1", "cb", "Beta", "2026-12-11T09:00:00Z", TestData.Item("action", "Alex Rivera", "owner_waits", "Theirs too"));
        // one with a finding nobody owns: not counted as yours (Today lists it under "no owner")
        Analyzed(t, "c1", "cc", "Gamma", "2026-12-12T09:00:00Z", TestData.Item("action", "", "", "Ownerless"));
        // a finding that is the owner's but overdue counts too
        Analyzed(t, "d1", "cd", "Delta", "2026-12-13T09:00:00Z", new NewItem { Kind = "action", Owner = "Jane Doe", Involvement = "owner_does", Text = "Late", Due = "2026-12-01" });

        var overview = JsonSerializer.SerializeToElement(ProjectsView.Overview(t.Db, Today));
        int OnYou(string name) => Project(overview, name).GetProperty("onYou").GetInt32();
        Assert.Equal((1, 0, 0, 1), (OnYou("Alpha"), OnYou("Beta"), OnYou("Gamma"), OnYou("Delta")));
    }

    [Fact]
    public void TheDetailMarksWhichFindingsTodayShows()
    {
        using var t = new TempDb();
        Analyzed(t, "a1", "ca", "Alpha", "2026-12-10T09:00:00Z", TestData.Item("action", "Jane Doe", "owner_does", "Visible"));
        Analyzed(t, "b1", "cb", "Beta", "2026-12-11T09:00:00Z", TestData.Item("action", "Jane Doe", "owner_does", "Parked away"));
        t.Db.Park(t.Db.Items().Single(i => i.Text == "Parked away").Id, "project", null);

        var alpha = JsonSerializer.SerializeToElement(ProjectsView.Detail(t.Db, "Alpha", Today));
        var beta = JsonSerializer.SerializeToElement(ProjectsView.Detail(t.Db, "Beta", Today));
        Assert.True(alpha.GetProperty("findings")[0].GetProperty("inToday").GetBoolean());
        Assert.False(beta.GetProperty("findings")[0].GetProperty("inToday").GetBoolean());
    }

    [Fact]
    public void ABringBackMakesTheFindingsVisibleAgain()
    {
        using var t = new TempDb();
        Analyzed(t, "b1", "cb", "Beta", "2026-12-11T09:00:00Z", TestData.Item("action", "Jane Doe", "owner_does", "Parked away"));
        var parkId = t.Db.Park(t.Db.Items().Single().Id, "project", null);
        Assert.Equal(1, Project(JsonSerializer.SerializeToElement(ProjectsView.Overview(t.Db, Today)), "Beta").GetProperty("hidden").GetInt32());

        t.Db.ReleaseParkNow(parkId);
        var beta = Project(JsonSerializer.SerializeToElement(ProjectsView.Overview(t.Db, Today)), "Beta");
        Assert.Equal((1, 0), (beta.GetProperty("inToday").GetInt32(), beta.GetProperty("hidden").GetInt32()));
    }
}
