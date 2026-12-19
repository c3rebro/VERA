using Xunit;

/// <summary>The whole way from a stored mail to the sections of the Today list, on a throw-away database.</summary>
public class TodayViewTests
{
    private static readonly DateOnly Today = new(2026, 12, 19);

    private static void Analyze(TempDb t, MailRow mail, MailAnalysis a, string topic = "t1", params long[] resolves)
    {
        FindingRules.ApplyInvolvement(a, mail, t.Db.Identity());   // as the pipeline does
        t.Db.SaveAnalysis(mail, a, topic, [.. resolves]);
    }

    private static MailAnalysis WithProject(MailAnalysis a, string project) { a.Project = project; return a; }

    [Fact]
    public void AMailInWhichTheOwnerIsOnlyInCopy_LandsInOthers_NotInWaiting()
    {
        using var t = new TempDb();
        // the partner writes to Alex; Jane is only in copy; the greeting names Alex
        var mail = t.Add("m1", "c1", "received", "Meyer, Pat <pat.meyer@partner.example>", "Rivera, Alex", "Schmidt, Kim; Doe, Jane",
            "Spec gaps", "Hello Alex,\n\nthe public spec misses the new lock type.", "2026-12-18T14:14:00Z");
        Analyze(t, mail, TestData.Analysis(
            TestData.Item("action", "Alex Rivera", FindingRules.OwnerWaits, "Add the new lock type to the update schema"),
            TestData.Item("open_decision", "", FindingRules.Unclear, "Whether the spec will change")));

        var today = TodayView.Build(t.Db, Today);
        Assert.Single(today.Others);
        Assert.Equal("Add the new lock type to the update schema", today.Others[0].Text);
        Assert.Empty(today.Waiting);
        Assert.Single(today.Unowned);          // "nobody named" stays visible: it may be the owner's after all
        Assert.Equal("Jane Doe", today.YouAre);
    }

    [Fact]
    public void WhatTheOwnerAsksForInASentMail_IsWaitingForOthers_AndOnlyOnce()
    {
        using var t = new TempDb();
        var mail = t.Add("m2", "c2", "sent", TestData.JaneFrom, "Rivera, Alex; Ortega, Sam", "",
            "Question", "Hello Alex, hello Sam,\n\ncan you tell me how a blocked id is kept from the locks?", "2026-12-18T13:52:00Z");
        Analyze(t, mail, TestData.Analysis(
            TestData.Item("action", "Alex Rivera / Sam Ortega", FindingRules.OthersOnly, "Answer your question on how a blocked id is kept from the locks")));

        var today = TodayView.Build(t.Db, Today);
        Assert.Single(today.Waiting);                 // the owner asked, so the owner waits
        Assert.Empty(today.Others);
        Assert.Equal(FindingRules.OwnerWaits, today.Waiting[0].Involvement);
    }

    [Fact]
    public void AFirstNameAloneIsNotTheOwner()
    {
        using var t = new TempDb();
        var mail = t.Add("m3", "c3", "received", "Meyer, Pat <pat.meyer@partner.example>", "Doe, Jane", "", "Package", "Hi Jane, here is the package.", "2026-12-18T09:00:00Z");
        Analyze(t, mail, TestData.Analysis(
            TestData.Item("action", "Jane", FindingRules.Unclear, "Check the package"),            // a first name alone: could be anybody called Jane
            TestData.Item("action", "Jane Doe", FindingRules.Unclear, "Install the package")));

        var today = TodayView.Build(t.Db, Today);
        Assert.Single(today.Mine);
        Assert.Equal("Install the package", today.Mine[0].Text);
        Assert.Single(today.Waiting);
        Assert.Equal("Check the package", today.Waiting[0].Text);
    }

    // ---- closing findings

    [Fact]
    public void AReplyInTheSameConversation_ClosesTheFinding()
    {
        using var t = new TempDb();
        var asked = t.Add("m4", "c4", "sent", TestData.JaneFrom, "Rivera, Alex", "", "SDK package", "Alex, can you send me the SDK package?", "2026-12-15T09:00:00Z");
        Analyze(t, asked, WithProject(TestData.Analysis(TestData.Item("action", "Alex Rivera", FindingRules.OwnerWaits, "Send the SDK package")), "Customer A"));
        var itemId = t.Db.OpenItems().Single().Id;

        var answer = t.Add("m5", "c4", "received", "Rivera, Alex <alex.rivera@example.com>", "Doe, Jane", "", "RE: SDK package", "Hi Jane, here is the package.", "2026-12-16T09:00:00Z");
        var (closed, suggested) = t.Db.SaveAnalysis(answer, WithProject(TestData.Analysis(), "Customer A"), "t1", [itemId]);

        Assert.Equal([itemId], closed);
        Assert.Empty(suggested);
        Assert.Empty(t.Db.OpenItems());
    }

    [Fact]
    public void ASimilarReplyForAnotherCustomer_DoesNotCloseIt_ItOnlyHintsAtIt()
    {
        using var t = new TempDb();
        var asked = t.Add("m6", "c6", "sent", TestData.JaneFrom, "Rivera, Alex", "", "SDK package", "Alex, can you send me the SDK package for Customer A?", "2026-12-15T09:00:00Z");
        Analyze(t, asked, WithProject(TestData.Analysis(TestData.Item("action", "Alex Rivera", FindingRules.OwnerWaits, "Send the SDK package for Customer A")), "Customer A"));
        var itemId = t.Db.OpenItems().Single().Id;

        // another thread, another customer: "here is the SDK package"
        var other = t.Add("m7", "c7", "received", "Rivera, Alex <alex.rivera@example.com>", "Doe, Jane", "", "SDK package", "Hi Jane, here is the SDK package for Customer B.", "2026-12-16T09:00:00Z");
        var (closed, suggested) = t.Db.SaveAnalysis(other, WithProject(TestData.Analysis(), "Customer B"), "t1", [itemId]);

        Assert.Empty(closed);
        Assert.Equal([itemId], suggested);
        Assert.Equal(itemId, t.Db.OpenItems().Single().Id);   // still open

        var row = TodayView.Build(t.Db, Today).Waiting.Single();
        Assert.Equal("m7", row.MaybeResolvedMailId);          // ... with the hint the page shows
    }

    [Fact]
    public void TheSameProjectMayCloseAcrossConversations()
    {
        using var t = new TempDb();
        var asked = t.Add("m8", "c8", "sent", TestData.JaneFrom, "Rivera, Alex", "", "SDK package", "Alex, the SDK package please.", "2026-12-15T09:00:00Z");
        Analyze(t, asked, WithProject(TestData.Analysis(TestData.Item("action", "Alex Rivera", FindingRules.OwnerWaits, "Send the SDK package")), "Customer A"));
        var itemId = t.Db.OpenItems().Single().Id;

        var later = t.Add("m9", "c9", "received", "Rivera, Alex <alex.rivera@example.com>", "Doe, Jane", "", "New thread", "Package sent yesterday.", "2026-12-17T09:00:00Z");
        var (closed, _) = t.Db.SaveAnalysis(later, WithProject(TestData.Analysis(), "customer a"), "t1", [itemId]);
        Assert.Equal([itemId], closed);
    }

    // ---- the CC list is kept

    [Fact]
    public void TheCopyListIsFilledInForMailsThatWereReadBefore()
    {
        using var t = new TempDb();
        // first read without CC (an older version of the importer) ...
        t.Db.InsertMailIfMissing(new SourceMail("m10", "c10", "2026-12-18T09:00:00Z", "Meyer, Pat <pat.meyer@partner.example>", "Subject", "Body", To: "Rivera, Alex"));
        // (a mail written before CC existed has no value at all)
        var stored = t.Db.Mail("m10")!;
        Assert.True(stored.CcAddr is null or "");

        // ... and read again with the copy list
        t.Add("m11", "c11", "received", "Meyer, Pat <pat.meyer@partner.example>", "Rivera, Alex", "Doe, Jane", "Subject", "Body", "2026-12-18T09:00:00Z");
        Assert.Equal("Doe, Jane", t.Db.Mail("m11")!.CcAddr);
    }
}
