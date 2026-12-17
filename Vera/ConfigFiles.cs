/// <summary>
/// Finds the user's own configuration files (the profile that describes the mailbox owner, the list of categories).
/// For a relative path such as <c>config/owner-profile.md</c> the first file that exists wins:
/// <list type="number">
/// <item><c>&lt;data folder&gt;\config\owner-profile.md</c> - the user's own copy (no reinstall needed when it changes)</item>
/// <item><c>&lt;program folder&gt;\config\owner-profile.md</c> - next to the program (for a development checkout; ignored by git)</item>
/// <item><c>&lt;program folder&gt;\config\owner-profile.template.md</c> - the neutral template that ships with VERA</item>
/// </list>
/// Nothing is copied or overwritten: the page shows which of the three is in use.
/// </summary>
public class ConfigFiles(string dataFolder, string contentRoot)
{
    public record Found(string Path, bool IsTemplate);

    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTime Stamp, string Text)> _cache = new();

    public Found? Find(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var rel = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        foreach (var candidate in new[] { Path.Combine(dataFolder, rel), Path.Combine(contentRoot, rel) })
            if (File.Exists(candidate)) return new Found(candidate, false);
        var template = Path.Combine(contentRoot, Path.GetDirectoryName(rel) ?? "",
            Path.GetFileNameWithoutExtension(rel) + ".template" + Path.GetExtension(rel));
        return File.Exists(template) ? new Found(template, true) : null;
    }

    /// <summary>The text of the file (empty when there is none). Re-read only when the file changed.</summary>
    public string ReadText(string? relativePath)
    {
        if (Find(relativePath) is not { } found) return "";
        lock (_gate)
        {
            var stamp = File.GetLastWriteTimeUtc(found.Path);
            if (_cache.TryGetValue(found.Path, out var hit) && hit.Stamp == stamp) return hit.Text;
            var text = File.ReadAllText(found.Path);
            _cache[found.Path] = (stamp, text);
            return text;
        }
    }
}
