namespace Aronia.Cli.Host;

/// <summary>
/// The rule for paths a catalog names (docs/spec/08-agents.md#install-and-connect): an operation's HTTP path, and every
/// path the CLI sends a request to, is a path on the host it signed in to. The CLI never follows a catalog (or a cached
/// copy of one) to another host with the person's or the agent's token. The same rule holds on the server
/// (<c>OperationPaths</c> in the domain core refuses such a path when the catalog is built); the CLI keeps its own copy
/// because it references no Aronia assembly.
/// </summary>
internal static class CatalogPaths
{
    /// <summary>
    /// Whether <paramref name="path"/> is a path on the host: one leading <c>/</c> at most, then segments of letters,
    /// digits, <c>-._~</c> and <c>{name}</c> placeholders; no scheme, no <c>//</c>, no backslash, no <c>.</c> or
    /// <c>..</c> segment, no query or fragment.
    /// </summary>
    public static bool IsHostPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 512)
        {
            return false;
        }
        var body = path[0] == '/' ? path[1..] : path;
        if (body.Length == 0)
        {
            return false;
        }
        foreach (var segment in body.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
            foreach (var c in segment)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '{' or '}'))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>Throws unless <paramref name="path"/> is a path on the host (see <see cref="IsHostPath"/>).</summary>
    public static void Require(string? path, string what)
    {
        if (!IsHostPath(path))
        {
            throw new CliProblemException(new CliProblem("internal", "unsafeCatalogPath",
                $"The host's catalog names '{path}' as the path of {what}, which isn't a path on the host; the CLI refuses to send a request (or a token) there.",
                Hint: $"The host's catalog is broken or not from an Aronia host. Check the environment's URL in aronia.json, and run {Invocation.Prefix} doctor."));
        }
    }

    /// <summary>Whether <paramref name="url"/> is on the host (<paramref name="baseUrl"/>: same scheme, host and port, below its path).</summary>
    public static bool IsOnHost(Uri baseUrl, Uri url) =>
        string.Equals(url.Scheme, baseUrl.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(url.IdnHost, baseUrl.IdnHost, StringComparison.OrdinalIgnoreCase)
        && url.Port == baseUrl.Port
        && url.AbsolutePath.StartsWith(baseUrl.AbsolutePath, StringComparison.Ordinal)
        && string.IsNullOrEmpty(url.UserInfo);
}
