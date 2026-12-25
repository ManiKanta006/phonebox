namespace PhoneBox.Agent;

/// <summary>
/// An address as a browser's address bar shows it (often without its scheme), compared with what a "website in front"
/// rule asks for. The host is compared whole or as a parent domain, never as loose text: "192.168.1.5" is not
/// "192.168.1.50", and a search for "example.com" is not example.com.
/// </summary>
internal sealed record SiteAddress(string Host, string Port, string Path)
{
    /// <summary>The address in this text, or null when it isn't one of a website (about:blank, chrome://…, typed words).</summary>
    public static SiteAddress? Parse(string? text)
    {
        var s = text?.Trim() ?? "";
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s[8..];
        var end = s.IndexOfAny(['/', '?', '#']);
        var host = end < 0 ? s : s[..end];
        var path = end < 0 ? "" : s[end..];
        var port = "";
        // the colon of a port comes after the brackets of an IPv6 address
        if (host.LastIndexOf(':') is var colon && colon > host.LastIndexOf(']') && colon >= 0)
        {
            port = host[(colon + 1)..];
            host = host[..colon];
            if (port != "*" && (port.Length == 0 || !port.All(char.IsAsciiDigit))) return null;
        }
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        var bracketed = host.StartsWith('[') && host.EndsWith(']');
        if (host.Length == 0 || !(bracketed ? host[1..^1] : host).All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' || (bracketed && c == ':'))) return null;
        return new(host, port, path == "/" ? "" : path);
    }

    /// <summary>
    /// Whether the open <paramref name="address"/> is the site <paramref name="wanted"/> names: its host ("example.com",
    /// also for its subdomains; a single word such as "github" is one part of the host), the port the browser shows
    /// (none unless it is written; ":*" for any), and a path it starts with.
    /// </summary>
    public static bool Matches(string? address, string wanted)
    {
        if (Parse(address) is not { } open || Parse(wanted) is not { } want) return false;
        const StringComparison ci = StringComparison.OrdinalIgnoreCase;
        var host = open.Host.Equals(want.Host, ci) || open.Host.EndsWith("." + want.Host, ci)
            || (!want.Host.Contains('.') && !want.Host.All(char.IsAsciiDigit) && open.Host.Split('.').Contains(want.Host, StringComparer.OrdinalIgnoreCase));
        if (!host || (want.Port != "*" && want.Port != open.Port)) return false;
        if (want.Path.Length == 0) return true;
        // whole parts of the path: "/Docker" is not "/Dockerfile" or "/Docker.json"
        return open.Path.StartsWith(want.Path, ci) && (open.Path.Length == want.Path.Length
            || want.Path[^1] is '/' or '?' or '#' or '&' or '=' || open.Path[want.Path.Length] is '/' or '?' or '#' or '&');
    }
}

/// <summary>What one look at a browser's address bar gave.</summary>
/// <param name="Editing">The bar has the keyboard: it may hold half-typed text instead of the page's address.</param>
internal sealed record AddressBar(string Value, bool Editing)
{
    /// <summary>
    /// The address after a look at the bar. While the user types there, or the bar is hidden (full screen), the page is
    /// still the one <paramref name="kept"/> for the same window and title; an emptied bar has no address.
    /// </summary>
    public static string? Next(string? kept, AddressBar? seen) =>
        seen is null ? kept : seen.Value.Length == 0 ? null : seen.Editing ? kept : seen.Value;
}
