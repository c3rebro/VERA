/// <summary>
/// Made-up people and mails shared by the tests. The owner is Jane Doe. "Jane Ortner" is a different person with the same first name.
/// </summary>
static class TestData
{
    public const string JaneFrom = "Doe, Jane <jane.doe@example.com>";

    public static OwnerIdentity Jane() => new("Jane Doe", addresses: ["jane.doe@example.com"]);

    public static MailRow Mail(string direction, string to, string? cc, string body = "Hello Alex,\nplease have a look.", string conversation = "c1") => new()
    {
        Id = "m-" + Guid.NewGuid().ToString("N")[..6], ConversationId = conversation, Direction = direction, ToAddr = to, CcAddr = cc,
        FromAddr = direction == "sent" ? JaneFrom : "Meyer, Pat <pat.meyer@partner.example>", Subject = "Integration request",
        ReceivedAt = "2026-12-18T10:00:00Z", Body = body
    };

    public static NewItem Item(string kind, string owner, string involvement, string text = "Do the thing") =>
        new() { Kind = kind, Owner = owner, Involvement = involvement, Text = text };

    public static MailAnalysis Analysis(params NewItem[] items) => new() { TopicId = "t1", Confidence = "high", NewItems = [.. items] };
}

/// <summary>A database in a temporary file that is deleted afterwards.</summary>
sealed class TempDb : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vera-tests", Guid.NewGuid().ToString("N"));
    public Db Db { get; }

    public TempDb(IdentityConfig? identity = null)
    {
        Db = new Db(Path.Combine(_folder, "test.db")) { ConfiguredIdentity = identity ?? new IdentityConfig("Jane Doe", [], ["jane.doe@example.com"]) };
    }

    /// <summary>Stores a mail, as the importer does.</summary>
    public MailRow Add(string id, string conversation, string direction, string from, string to, string cc, string subject, string body, string receivedAt)
    {
        Db.InsertMailIfMissing(new SourceMail(id, conversation, receivedAt, from, subject, body, To: to, Direction: direction, Cc: cc));
        return Db.Mail(id)!;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* a leftover temp file is harmless */ }
    }
}
