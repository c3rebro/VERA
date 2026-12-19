using Xunit;
using static FindingRules;

public class FindingRulesTests
{
    private static string Inv(MailAnalysis a, int index = 0) => a.NewItems[index].Involvement;

    // ---- involvement: does a finding concern the owner?

    [Fact]
    public void InCopyAndNotAddressed_TheFindingsOfOthersAreNotTheOwnersBusiness()
    {
        // The real case this came from: a partner writes to a colleague, the owner is only in CC, the greeting names the colleague.
        var mail = TestData.Mail("received", to: "Rivera, Alex", cc: "Schmidt, Kim; Doe, Jane", body: "Hello Alex,\n\nthe API spec misses the new lock type.");
        var a = TestData.Analysis(
            TestData.Item("action", "Alex Rivera", OwnerWaits),          // the model wrongly thinks the owner waits for it
            TestData.Item("open_decision", "Alex Rivera", OwnerDoes),    // ... or even that it is the owner's
            TestData.Item("action", "Alex Rivera", Unclear));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.All(a.NewItems, i => Assert.Equal(OthersOnly, i.Involvement));
    }

    [Fact]
    public void InCopyButAddressedInTheText_NothingIsHidden()
    {
        var mail = TestData.Mail("received", to: "Rivera, Alex", cc: "Doe, Jane", body: "Hello Alex, hello Jane,\n\nplease check the spec.");
        var a = TestData.Analysis(TestData.Item("action", "Alex Rivera", OwnerWaits));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.Equal(OwnerWaits, Inv(a));   // the model's judgment stands
    }

    [Fact]
    public void WhenTheOwnerIsNamedAsResponsible_ItIsTheOwnersEvenInCopy()
    {
        var mail = TestData.Mail("received", to: "Rivera, Alex", cc: "Doe, Jane", body: "Hello Alex,\n\nplease check this.");
        var a = TestData.Analysis(TestData.Item("action", "Jane Doe", OthersOnly), TestData.Item("action", "Alex Rivera / Jane Doe", Unclear));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.All(a.NewItems, i => Assert.Equal(OwnerDoes, i.Involvement));
    }

    [Fact]
    public void WithoutAnOwnerNothingIsEverMarkedAsNotForTheOwner()
    {
        // "no owner named" may still be the owner's job (the name may just not have been recognized): it must stay visible
        var mail = TestData.Mail("received", to: "Rivera, Alex", cc: "Doe, Jane");
        var a = TestData.Analysis(TestData.Item("action", "", OthersOnly), TestData.Item("open_decision", "  ", OthersOnly));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.All(a.NewItems, i => Assert.Equal(Unclear, i.Involvement));
    }

    [Fact]
    public void WhatTheOwnerAsksSomebodyElseToDo_TheOwnerWaitsFor()
    {
        var mail = TestData.Mail("sent", to: "Rivera, Alex; Ortega, Sam", cc: "");
        var a = TestData.Analysis(TestData.Item("action", "Alex Rivera / Sam Ortega", OthersOnly));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.Equal(OwnerWaits, Inv(a));
    }

    [Fact]
    public void ADirectRecipient_KeepsTheModelsJudgment()
    {
        var mail = TestData.Mail("received", to: "Doe, Jane; Rivera, Alex", cc: "");
        var a = TestData.Analysis(TestData.Item("action", "Alex Rivera", OthersOnly), TestData.Item("action", "Alex Rivera", OwnerWaits));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.Equal(OthersOnly, Inv(a, 0));
        Assert.Equal(OwnerWaits, Inv(a, 1));
    }

    [Fact]
    public void SomebodyElseIsNamed_SoItCannotBeTheOwnersToDo()
    {
        var mail = TestData.Mail("received", to: "Doe, Jane", cc: "");
        var a = TestData.Analysis(TestData.Item("action", "Alex Rivera", OwnerDoes));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.Equal(Unclear, Inv(a));
    }

    [Fact]
    public void DecisionsAreNeverInvolvement()
    {
        var mail = TestData.Mail("received", to: "Rivera, Alex", cc: "Doe, Jane");
        var a = TestData.Analysis(TestData.Item("decision_made", "Alex Rivera", OthersOnly));
        ApplyInvolvement(a, mail, TestData.Jane());
        Assert.Equal(Unclear, Inv(a));
    }

    [Fact]
    public void WhenNothingIsKnownAboutTheCopyList_NothingIsOverridden()
    {
        // older mails have no CC recorded; an owner that is not known cannot be told apart in any list either
        var older = TestData.Mail("received", to: "Rivera, Alex", cc: null);
        var a = TestData.Analysis(TestData.Item("action", "Alex Rivera", OwnerWaits));
        ApplyInvolvement(a, older, TestData.Jane());
        Assert.Equal(OwnerWaits, Inv(a));

        var inCopy = TestData.Mail("received", to: "Rivera, Alex", cc: "Doe, Jane");
        var b = TestData.Analysis(TestData.Item("action", "Alex Rivera", OwnerWaits));
        ApplyInvolvement(b, inCopy, new OwnerIdentity("the mailbox owner"));
        Assert.Equal(OwnerWaits, Inv(b));
    }

    [Theory]
    [InlineData("owner_does", "owner_does")]
    [InlineData("others_only", "others_only")]
    [InlineData("unclear", "")]
    [InlineData("", "")]
    [InlineData("nonsense", "")]
    [InlineData(null, "")]
    public void CleanAcceptsOnlyTheKnownValues(string? raw, string expected) => Assert.Equal(expected, Clean(raw));

    // ---- may a mail close a finding?

    [Theory]
    // same conversation: yes, whatever the projects say
    [InlineData("c1", "Alpha", "t1", "c1", "Beta", "t1", true)]
    // same project, other conversation: yes (a partner answers in a new mail)
    [InlineData("c1", "Alpha", "t1", "c2", "Alpha", "t1", true)]
    [InlineData("c1", "Alpha", "t1", "c2", "alpha ", "t1", true)]
    // two customers need the same package: another conversation AND another project: no, only a suggestion
    [InlineData("c1", "Customer A", "t1", "c2", "Customer B", "t1", false)]
    // the finding has a project, the answer has none (or the other way round): no
    [InlineData("c1", "Alpha", "t1", "c2", "", "t1", false)]
    [InlineData("c1", "", "t1", "c2", "Alpha", "t1", false)]
    // notices without any project may close each other inside one category
    [InlineData("c1", "", "notices", "c2", "", "notices", true)]
    [InlineData("c1", "", "notices", "c2", "", "other", false)]
    // no conversation known: the empty ids are not "the same conversation"
    [InlineData("", "Alpha", "t1", "", "Beta", "t1", false)]
    [InlineData(null, null, null, null, null, null, false)]
    public void MayResolve(string? fc, string? fp, string? ft, string? mc, string? mp, string? mt, bool expected) =>
        Assert.Equal(expected, FindingRules.MayResolve(fc, fp, ft, mc, mp, mt));
}
