namespace Aronia.Operations;

/// <summary>
/// The rule for an operation's HTTP path (docs/spec/08-agents.md#install-and-connect): a path below the API's base,
/// made of segments of letters, digits, <c>-._~</c> and <c>{name}</c> placeholders, with no scheme, no <c>//</c>, no
/// backslash, no <c>.</c> or <c>..</c> segment and no query. The catalog refuses any other path when it is built, so a
/// module can't publish a catalog that points a client (the CLI, the remote MCP) and its token at another host.
/// Clients check the same rule on the catalogs they read.
/// </summary>
public static class OperationPaths
{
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
}
