using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

public class VersionInfoTests
{
    [Fact]
    public void TheBuildWritesRevisionAndDirtyFlagIntoTheVersion()
    {
        var clean = VersionInfo.Parse("0.4.0+1a2b3c4d", "2026-12-19T21:30:12Z");
        Assert.Equal("0.4.0", clean.Version);
        Assert.Equal("1a2b3c4d", clean.Revision);
        Assert.False(clean.Dirty);
        Assert.Equal("2026-12-19 21:30 UTC", clean.BuiltStamp);
        Assert.Equal("0.4.0 (build 1a2b3c4d, built 2026-12-19 21:30 UTC)", clean.Full);

        var dirty = VersionInfo.Parse("0.4.0+1a2b3c4d-dirty");
        Assert.Equal("1a2b3c4d", dirty.Revision);
        Assert.True(dirty.Dirty);
        Assert.Contains("uncommitted", dirty.Full);
    }

    [Theory]
    [InlineData("0.4.0", "0.4.0", null)]
    [InlineData("1.2.3-beta.1+abc12345", "1.2.3-beta.1", "abc12345")]
    [InlineData("0.4.0+", "0.4.0", null)]
    public void ParseSplitsTheVersionFromTheRevision(string informational, string version, string? revision)
    {
        var v = VersionInfo.Parse(informational);
        Assert.Equal(version, v.Version);
        Assert.Equal(revision, v.Revision);
    }

    [Fact]
    public void ABuildWithoutGitSaysSo() =>
        Assert.Contains("without git information", VersionInfo.Parse("0.4.0").Full);

    [Theory]
    [InlineData("0.4.0", true)]
    [InlineData("10.20.30", true)]
    [InlineData("1.2.3-rc.1", true)]
    [InlineData("1.2", false)]
    [InlineData("v1.2.3", false)]
    [InlineData("1.2.3+abc", false)]   // the revision is not part of the version
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SemanticVersion(string? text, bool expected) => Assert.Equal(expected, VersionInfo.IsSemanticVersion(text));

    [Fact]
    public void TheRunningProgramHasASemanticVersion()
    {
        Assert.True(VersionInfo.IsSemanticVersion(VersionInfo.Current.Version), VersionInfo.Current.Version);
        Assert.NotNull(VersionInfo.Current.BuiltAt);   // the build stamps its time
    }

    private static string RepositoryRoot([CallerFilePath] string thisFile = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, ".."));

    /// <summary>Raising the version without writing down what changed (or the other way round) is caught here.</summary>
    [Fact]
    public void TheChangelogNamesTheCurrentVersionFirst()
    {
        var changelog = File.ReadAllText(Path.Combine(RepositoryRoot(), "CHANGELOG.md"));
        var newest = Regex.Match(changelog, @"(?m)^## \[(\d+\.\d+\.\d+[^\]]*)\] - (\d{4}-\d{2}-\d{2})\s*$");
        Assert.True(newest.Success, "CHANGELOG.md has no entry like '## [0.4.0] - 2026-12-19'");
        Assert.Equal(VersionInfo.Current.Version, newest.Groups[1].Value);
    }

    [Fact]
    public void TheChangelogListsVersionsNewestFirstWithoutRepeats()
    {
        var changelog = File.ReadAllText(Path.Combine(RepositoryRoot(), "CHANGELOG.md"));
        var versions = Regex.Matches(changelog, @"(?m)^## \[(\d+)\.(\d+)\.(\d+)[^\]]*\]").Select(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))).ToList();
        Assert.True(versions.Count >= 2);
        Assert.Equal(versions.OrderByDescending(v => v).ToList(), versions);
        Assert.Equal(versions.Count, versions.Distinct().Count());
    }
}

public class ServerAddressTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("[::1]", true)]
    [InlineData("0.0.0.0", true)]     // the wildcard: offered, but only with the confirmation on the page
    [InlineData("192.168.1.20", false)]   // a single network address is not offered
    [InlineData("::", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheOfferedAddressesAreAllowed(string? host, bool allowed) => Assert.Equal(allowed, ServerAddress.IsAllowed(host));

    [Fact]
    public void TheSafeChoicesComeFirst_AndExactlyOneChoiceOpensTheNetwork()
    {
        Assert.False(ServerAddress.Options[0].Exposed);
        Assert.Equal("127.0.0.1", ServerAddress.Options[0].Value);
        var exposed = ServerAddress.Options.Where(o => o.Exposed).ToList();
        Assert.Single(exposed);
        Assert.Equal("0.0.0.0", exposed[0].Value);
        Assert.Contains("no login", exposed[0].Label);   // the label itself carries the warning
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("localhost", false)]
    [InlineData("[::1]", false)]
    [InlineData("0.0.0.0", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("", false)]
    public void IsExposed(string host, bool expected) => Assert.Equal(expected, ServerAddress.IsExposed(host));

    [Theory]
    [InlineData("http://127.0.0.1:5085", false)]
    [InlineData("http://localhost:5085", false)]
    [InlineData("http://[::1]:5085", false)]
    [InlineData("http://0.0.0.0:5085", true)]
    [InlineData("http://[::]:5085", true)]       // how the server reports "all interfaces, IPv4 and IPv6"
    [InlineData("http://+:5085", true)]
    [InlineData("http://*:5085", true)]
    [InlineData("http://192.168.1.20:5085", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsExposedUrl(string? url, bool expected) => Assert.Equal(expected, ServerAddress.IsExposedUrl(url));

    [Fact]
    public void ThePortIsTestedWhereTheServerWouldListen()
    {
        Assert.Equal(System.Net.IPAddress.Any, ServerAddress.ListenerAddress("0.0.0.0"));
        Assert.Equal(System.Net.IPAddress.IPv6Loopback, ServerAddress.ListenerAddress("[::1]"));
        Assert.Equal(System.Net.IPAddress.Loopback, ServerAddress.ListenerAddress("localhost"));
    }

    [Fact]
    public void InstallingAgainKeepsTheHostButForgetsThePort()
    {
        using var t = new TempDb();
        t.Db.SaveServerSettings(new ServerSettings { Host = "0.0.0.0", Port = 6001 });
        t.Db.ClearServerPort();
        var kept = t.Db.LoadServerSettings();
        Assert.Equal("0.0.0.0", kept.Host);
        Assert.Null(kept.Port);

        t.Db.SaveServerSettings(new ServerSettings { Host = null, Port = 6002 });   // only a port was chosen: nothing left to keep
        t.Db.ClearServerPort();
        var none = t.Db.LoadServerSettings();
        Assert.Null(none.Host);
        Assert.Null(none.Port);
    }
}
