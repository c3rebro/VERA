using Xunit;

public class ThreadContextTests
{
    private static MailRow Earlier(string id, string date, string direction, string from, string? summary, string? project = null, long? ruleId = null) => new()
    {
        Id = id, ReceivedAt = date + "T09:00:00Z", Direction = direction, FromAddr = from, Summary = summary, Project = project, RuleId = ruleId, Status = "analyzed"
    };

    private static ItemRow Decision(long id, string text, string created = "2026-12-10T09:00:00Z") => new() { Id = id, Kind = "decision_made", Text = text, CreatedAt = created, Status = "recorded" };

    [Fact]
    public void TheFirstMailOfAConversationWithoutDecisionsNeedsNoContext() =>
        Assert.Equal("", ThreadContext.Build([], []));

    [Fact]
    public void EarlierMailsComeOldestFirst_AndSaySoWhoWroteThem()
    {
        var text = ThreadContext.Build(
        [
            Earlier("b", "2026-12-12", "sent", "Doe, Jane <jane.doe@example.com>", "Jane asks sales whether the customer already uses the management software.", "Room booking"),
            Earlier("a", "2026-12-11", "received", "\"Vogel, Lena\" <lena.vogel@example.com>", "Lena reports that the customer wants to connect a room booking tool."),
        ], []);
        Assert.StartsWith("<conversation_so_far>", text);
        var first = text.IndexOf("2026-12-11", StringComparison.Ordinal);
        var second = text.IndexOf("2026-12-12", StringComparison.Ordinal);
        Assert.True(first > 0 && first < second);                 // oldest first
        Assert.Contains("from Vogel, Lena |", text);              // the display name, no address, no quotes
        Assert.DoesNotContain("example.com", text);
        Assert.Contains("WRITTEN BY THE OWNER | project: Room booking |", text);
    }

    [Fact]
    public void MailsWithoutASummaryOrSortedByAFastRuleSayNothingAboutTheConversation()
    {
        var text = ThreadContext.Build(
        [
            Earlier("a", "2026-12-11", "received", "X <x@example.com>", "Sorted by your fast rule \"Build notices\" - no model analysis.", ruleId: 3),
            Earlier("b", "2026-12-11", "received", "X <x@example.com>", "   "),
            Earlier("c", "2026-12-11", "received", "X <x@example.com>", null),
        ], []);
        Assert.Equal("", text);
    }

    [Fact]
    public void OnlyTheNewestMailsAreKept_AndLongSummariesAreCut()
    {
        var many = Enumerable.Range(1, 10).Select(n => Earlier("m" + n, $"2026-12-{n:00}", "received", "X <x@example.com>", "Summary number " + n)).ToList();
        var text = ThreadContext.Build(many, []);
        Assert.Equal(ThreadContext.MaxMails, text.Split('\n').Count(l => l.Contains("Summary number")));
        Assert.DoesNotContain("Summary number 4", text);          // the oldest four fall away
        Assert.Contains("Summary number 10", text);

        var long1 = ThreadContext.Build([Earlier("a", "2026-12-11", "received", "X <x@example.com>", new string('x', 2000))], []);
        Assert.True(long1.Length < 700);
        Assert.Contains("...", long1);
    }

    [Fact]
    public void TheDecisionsOfTheProjectCarryTheirIds()
    {
        var text = ThreadContext.Build([], [Decision(31, "SAP HCM is the leading source for personnel data.")]);
        Assert.Contains("<decisions_of_this_project>", text);
        Assert.Contains("[id=31] 2026-12-10: SAP HCM is the leading source for personnel data.", text);
        Assert.DoesNotContain("<conversation_so_far>", text);
    }

    [Fact]
    public void TheProjectOfAConversationIsTheNewestOneThatHasOne()
    {
        var mails = new[]
        {
            Earlier("a", "2026-12-10", "received", "X <x@example.com>", "s", "Old name"),
            Earlier("b", "2026-12-12", "received", "X <x@example.com>", "s", " New name "),
            Earlier("c", "2026-12-13", "received", "X <x@example.com>", "s", null),
        };
        Assert.Equal("New name", ThreadContext.ProjectOf(mails));
        Assert.Null(ThreadContext.ProjectOf([]));
    }
}
