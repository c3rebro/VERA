using System.Text.Json;

/// <summary>
/// Where mails come from: a JSON file with fictional mails (sample mode) or the running classic Outlook. Another source (Microsoft Graph,
/// .eml files) would implement the same interface - including the Sent folder, because decisions often only exist as the owner's own replies.
/// </summary>
public interface IMailSource
{
    /// <param name="daysBack">How far back to read; null = the source's own default.</param>
    Task<List<SourceMail>> GetMailsAsync(int? daysBack = null);

    /// <summary>
    /// How many mails lie in the mailbox on each day, by kind of folder. Only counts: no mail text is read. Everything counts, wherever a mail
    /// was moved to (the Archive, the Online Archive, other folders), so a mail does not vanish from a day's number when it is archived.
    /// </summary>
    Task<MailCounts> CountAsync(DateOnly from, DateOnly to);
}

/// <summary>The kinds of folder the statistics tell apart. The order is the order of the colors and of the columns.</summary>
public static class MailGroups
{
    public const string Inbox = "inbox";
    public const string Sent = "sent";
    public const string Archive = "archive";
    public const string OnlineArchive = "online-archive";
    public const string Other = "other";

    /// <param name="readByVera">Which of the kinds VERA reads (the analysis sees those mails); the others are only counted.</param>
    public static List<MailCountGroup> All(bool inboxRead = true, bool sentRead = true, bool archiveRead = false) =>
    [
        new(Inbox, "Inbox", inboxRead), new(Sent, "Sent", sentRead), new(Archive, "Archive", archiveRead),
        new(OnlineArchive, "Online Archive", false), new(Other, "Other folders", false)
    ];
}

public record MailCountGroup(string Key, string Label, bool ReadByVera);
public record MailCountDay(DateOnly Day, string Group, int Count);

/// <param name="Problems">Folders that could not be counted (the rest is still right, and the page says so).</param>
public record MailCounts(List<MailCountGroup> Groups, List<MailCountDay> Days, List<string> Problems);

public class JsonFileMailSource(string path) : IMailSource
{
    /// <summary>The sample mails, counted by the day they arrived (local time): received ones as Inbox, sent ones as Sent.</summary>
    public async Task<MailCounts> CountAsync(DateOnly from, DateOnly to)
    {
        var days = (await GetMailsAsync())
            .Select(m => (Day: DateOnly.FromDateTime(DateTime.Parse(m.ReceivedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind).ToLocalTime()),
                          Group: m.Direction == "sent" ? MailGroups.Sent : MailGroups.Inbox))
            .Where(x => x.Day >= from && x.Day <= to)
            .GroupBy(x => x)
            .Select(g => new MailCountDay(g.Key.Day, g.Key.Group, g.Count()))
            .OrderBy(d => d.Day).ThenBy(d => d.Group).ToList();
        return new MailCounts(MailGroups.All(), days, []);
    }

    public async Task<List<SourceMail>> GetMailsAsync(int? daysBack = null)
    {
        await using var stream = File.OpenRead(path);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return await JsonSerializer.DeserializeAsync<List<SourceMail>>(stream, options) ?? [];
    }
}
