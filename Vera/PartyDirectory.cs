using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// Applies the owner's directory to the parties the model found. Done at read time ("late binding"), so a new
/// classification shows up in the next report without re-analyzing any mail.
/// </summary>
public static class PartyDirectory
{
    /// <summary>Exact name first; otherwise the directory name as a whole word inside the found name
    /// ("Acme (Alex)" and "Globex Data GmbH" still hit the entries "Acme" and "Globex").</summary>
    public static KnownParty? Match(string? name, IEnumerable<KnownParty> directory)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim();
        var list = directory.ToList();
        var exact = list.FirstOrDefault(d => string.Equals(d.Name, n, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        return list.Where(d => d.Name.Length >= 3)
            .OrderByDescending(d => d.Name.Length)
            .FirstOrDefault(d => Regex.IsMatch(n, $@"(?<!\w){Regex.Escape(d.Name)}(?!\w)", RegexOptions.IgnoreCase));
    }

    /// <summary>
    /// Parties as they should appear in prompts and reports:
    /// directory entries win (canonical name, role, title); unknown organizations stay visible with the model's role;
    /// unknown persons are left out until the owner classifies them; the owner (fae) and "ignore" entries are never listed.
    /// </summary>
    public static List<ResolvedParty> Resolve(string? partiesJson, List<KnownParty> directory)
    {
        var found = string.IsNullOrEmpty(partiesJson) ? [] : JsonSerializer.Deserialize<List<Party>>(partiesJson) ?? [];
        var result = new List<ResolvedParty>();
        foreach (var p in found)
        {
            ResolvedParty resolved;
            var hit = Match(p.Name, directory);
            if (hit is not null)
            {
                if (hit.Role is "ignore" or "fae") continue;
                resolved = new ResolvedParty(hit.Name, hit.Role, hit.Title, true);
            }
            else
            {
                if (p.Role == "fae" || string.IsNullOrWhiteSpace(p.Name)) continue;
                if (p.Kind == "person") continue;
                resolved = new ResolvedParty(p.Name.Trim(), p.Role, null, false);
            }
            if (!result.Any(x => x.Role == resolved.Role && string.Equals(x.Name, resolved.Name, StringComparison.OrdinalIgnoreCase)))
                result.Add(resolved);
        }
        return result;
    }

    /// <summary>Names found in the mails that the directory does not know yet - the "to classify" queue.</summary>
    public static List<PartyCandidate> Candidates(List<ProjectRow> projects, List<KnownParty> directory)
    {
        var map = new Dictionary<string, PartyCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            if (string.IsNullOrEmpty(project.Parties)) continue;
            foreach (var p in JsonSerializer.Deserialize<List<Party>>(project.Parties) ?? [])
            {
                var name = p.Name?.Trim() ?? "";
                if (name.Length == 0 || p.Role == "fae" || Match(name, directory) is not null) continue;
                if (!map.TryGetValue(name, out var c))
                    map[name] = c = new PartyCandidate { Name = name, Kind = p.Kind, GuessedRole = p.Role };
                if (!c.Projects.Contains(project.Name)) c.Projects.Add(project.Name);
            }
        }
        return map.Values.OrderByDescending(c => c.Projects.Count).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
