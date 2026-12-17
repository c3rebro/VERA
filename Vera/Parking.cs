using System.Text.Json;

/// <summary>Which mails does a park cover? The mails it was created with, their conversations, and (for a project park) the project.</summary>
public class ParkIndex
{
    private readonly List<(ParkRow park, HashSet<string> mails, HashSet<string> conversations)> _parks;

    public ParkIndex(IEnumerable<ParkRow> parks) =>
        _parks = parks.Select(p => (p, Set(p.MailIds), Set(p.ConversationIds))).ToList();

    private static HashSet<string> Set(string json) => (JsonSerializer.Deserialize<List<string>>(json) ?? []).ToHashSet();

    /// <summary>The first park that covers this mail, or null.</summary>
    public ParkRow? Find(MailRow m) => _parks.FirstOrDefault(x =>
        x.mails.Contains(m.Id)
        || (!string.IsNullOrEmpty(m.ConversationId) && x.conversations.Contains(m.ConversationId))
        || (!string.IsNullOrEmpty(x.park.Project) && string.Equals(x.park.Project, m.Project, StringComparison.OrdinalIgnoreCase))).park;
}
