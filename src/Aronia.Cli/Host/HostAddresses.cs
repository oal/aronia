namespace Aronia.Cli.Host;

/// <summary>
/// The addresses the CLI makes from a host's answers, to print, open in a browser or hand to an agent
/// (docs/spec/08-agents.md#install-and-connect): a page of the host's is on the host signed in to, whatever the answer says, and
/// a link the host makes for another place (a site's preview, an invitation) is a web address.
/// </summary>
internal static class HostAddresses
{
    /// <summary>A page of the host's own (an approval page) by the path it names, or null when that leads anywhere else.</summary>
    public static string? Page(Uri baseUrl, string? path) =>
        path is not null && Uri.TryCreate(baseUrl, path.TrimStart('/'), out var url) && CatalogPaths.IsOnHost(baseUrl, url) ? url.AbsoluteUri : null;

    /// <summary>A link the host made, whole or as a path on the host; null when it isn't an http or https address.</summary>
    public static string? Link(Uri baseUrl, string? link) =>
        link is not null && Uri.TryCreate(baseUrl, link, out var url) && IsWeb(url) ? url.AbsoluteUri : null;

    /// <summary>What a browser is opened with: http and https, never an address another program answers.</summary>
    public static bool IsWeb(Uri url) => url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);

    /// <summary>The problem of a command that needs a page the host named elsewhere.</summary>
    public static CliProblemException Elsewhere(Uri baseUrl, string what) => new(new CliProblem("internal", "addressElsewhere",
        $"The host's answer names {what} that isn't on {baseUrl.GetLeftPart(UriPartial.Path)}, so it isn't opened or printed.",
        Hint: $"Check the environment's URL in aronia.json, and run {Invocation.Prefix} doctor."));
}
