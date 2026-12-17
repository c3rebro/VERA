using System.Text.Json;

/// <summary>
/// Where mails come from: a JSON file with fictional mails (sample mode) or the running classic Outlook. Another source (Microsoft Graph,
/// .eml files) would implement the same interface - including the Sent folder, because decisions often only exist as the owner's own replies.
/// </summary>
public interface IMailSource
{
    /// <param name="daysBack">How far back to read; null = the source's own default.</param>
    Task<List<SourceMail>> GetMailsAsync(int? daysBack = null);
}

public class JsonFileMailSource(string path) : IMailSource
{
    public async Task<List<SourceMail>> GetMailsAsync(int? daysBack = null)
    {
        await using var stream = File.OpenRead(path);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return await JsonSerializer.DeserializeAsync<List<SourceMail>>(stream, options) ?? [];
    }
}
