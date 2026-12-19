using System.Reflection;
using System.Text.RegularExpressions;

/// <summary>
/// Which version of VERA this is. The number lives in ONE place, <c>&lt;Version&gt;</c> in Vera.csproj (semantic versioning: MAJOR.MINOR.PATCH,
/// 0.x while the program is still taking shape); CHANGELOG.md says what each version brought. The build adds the git revision (and "dirty"
/// when it was built from uncommitted changes) and the build time, so a copy that runs can always be traced back to its source.
/// </summary>
public record VersionDetails(string Version, string? Revision, bool Dirty, string? BuiltAt, string Configuration)
{
    /// <summary>"0.4.0" - what people say and what the page shows in the header.</summary>
    public override string ToString() => Version;

    /// <summary>"0.4.0 (build 1a2b3c4d, built 2026-12-19 21:30 UTC)", with a warning when the build had uncommitted changes.</summary>
    public string Full =>
        Version + " (" + string.Join(", ", new[]
        {
            Revision is null ? "build without git information" : $"build {Revision}" + (Dirty ? " + uncommitted changes" : ""),
            BuiltStamp is { } stamp ? "built " + stamp : null,
            Configuration == "Release" ? null : Configuration + " build"
        }.Where(x => x is not null)) + ")";

    /// <summary>"2026-12-19 21:30 UTC" (the build time is stored as 2026-12-19T21:30:12Z).</summary>
    public string? BuiltStamp => BuiltAt is { Length: >= 16 } ? BuiltAt[..16].Replace('T', ' ') + " UTC" : BuiltAt;
}

public static class VersionInfo
{
    private static readonly Regex SemVer = new(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$", RegexOptions.Compiled);

    public static bool IsSemanticVersion(string? text) => text is not null && SemVer.IsMatch(text);

    /// <summary>The version of the running program.</summary>
    public static VersionDetails Current { get; } = Read(typeof(VersionInfo).Assembly);

    public static VersionDetails Read(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var builtAt = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuiltAt")?.Value;
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        return Parse(informational, builtAt, configuration);
    }

    /// <summary>"0.4.0+1a2b3c4d" or "0.4.0+1a2b3c4d-dirty" (what the build writes into the program) -> the parts.</summary>
    public static VersionDetails Parse(string informational, string? builtAt = null, string configuration = "Release")
    {
        var plus = informational.IndexOf('+');
        var version = plus < 0 ? informational : informational[..plus];
        var revision = plus < 0 ? null : informational[(plus + 1)..];
        var dirty = revision is not null && revision.EndsWith("-dirty", StringComparison.OrdinalIgnoreCase);
        if (dirty) revision = revision![..^"-dirty".Length];
        return new VersionDetails(version, string.IsNullOrWhiteSpace(revision) ? null : revision, dirty, string.IsNullOrWhiteSpace(builtAt) ? null : builtAt, configuration);
    }
}
