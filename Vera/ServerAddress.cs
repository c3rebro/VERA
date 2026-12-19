using System.Net;

/// <summary>
/// The addresses the page may listen on. VERA has no login, so by default it listens on this computer only. The one other choice is the
/// wildcard 0.0.0.0 ("all network interfaces"): then anybody who can reach this computer on the port can use the page. That is allowed
/// because it is the owner's decision (it needs an explicit confirmation on the Settings page), but it is never the default and the
/// page says so wherever it is active.
/// </summary>
public static class ServerAddress
{
    public const string AllInterfaces = "0.0.0.0";
    public static readonly string[] Loopback = ["127.0.0.1", "localhost", "[::1]"];

    public record Option(string Value, string Label, bool Exposed);

    /// <summary>What the Settings page offers, safest first.</summary>
    public static IReadOnlyList<Option> Options { get; } =
    [
        new("127.0.0.1", "127.0.0.1 - this computer only (IPv4)", false),
        new("localhost", "localhost - this computer only", false),
        new("[::1]", "[::1] - this computer only (IPv6)", false),
        new(AllInterfaces, "0.0.0.0 - all network interfaces: reachable from your network, there is no login", true),
    ];

    public static bool IsAllowed(string? host) => Options.Any(o => string.Equals(o.Value, host?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Will a program on another computer be able to connect? True for the wildcard and for any real network address.</summary>
    public static bool IsExposed(string? host)
    {
        var h = (host ?? "").Trim();
        if (h.Length == 0) return false;
        return !Loopback.Contains(h, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The same question for an address as the server reports it ("http://0.0.0.0:5085", "http://[::]:5085", "http://+:5085").</summary>
    public static bool IsExposedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (url.Contains("://+") || url.Contains("://*")) return true;   // not a valid Uri, but a wildcard for Kestrel
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsExposed(uri.Host);
    }

    /// <summary>The address to test whether a port is free: the wildcard is tested on all interfaces, the others where they would listen.</summary>
    public static IPAddress ListenerAddress(string host) => host.Trim().ToLowerInvariant() switch
    {
        AllInterfaces => IPAddress.Any,
        "[::1]" => IPAddress.IPv6Loopback,
        _ => IPAddress.Loopback
    };
}
