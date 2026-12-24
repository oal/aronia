using System.Text;
using System.Text.RegularExpressions;

namespace Aronia.Content;

/// <summary>
/// A requested path as it is matched and as it was written in the URL. Routes are matched on the first; what a prefix redirect keeps
/// of the path comes from the second, since a decoded <c>?</c>, <c>#</c> or <c>%</c> can't be told from one that means something in a
/// URL.
/// </summary>
public sealed partial class RequestedPath
{
    private readonly string _written;

    private RequestedPath(string path, string written) => (Path, _written) = (path, written);

    /// <summary>The path routes are matched on, as it was asked for: <see cref="RoutePaths.Normalize"/> hasn't seen it.</summary>
    public string Path { get; }

    /// <summary><see cref="Path"/> normalised, or null for one that can never match a route.</summary>
    internal string? Normalized => RoutePaths.NormalizePath(Path);

    /// <summary>
    /// A path given as text, read as it is written in a URL: a query string or a fragment ends it, and it is matched decoded once, as a
    /// web server decodes a request's. A manual redirect is from the path its address is matched on.
    /// </summary>
    public static RequestedPath AsGiven(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var cut = path.IndexOfAny(['?', '#']);
        var given = cut < 0 ? path : cut == 0 ? "/" : path[..cut];
        return new RequestedPath(DecodeAllButSlashes(given), given.StartsWith('/') ? given : "/" + given);
    }

    /// <summary>The path of an absolute URL, matched decoded (a <c>+</c> stays a <c>+</c>).</summary>
    public static RequestedPath OfUrl(Uri url) => AsGiven(PathAndQuery(url));

    /// <summary>
    /// A path a web server decoded, all but <c>%2F</c>, with the path it had in the request. Where that is another path (rewritten
    /// since, or with <c>..</c> in it) or isn't known, the decoded one is encoded again. A request that names a whole URL (<c>GET http://…</c>) counts as that, so what
    /// didn't decode, such as <c>%FF</c>, is encoded once more there.
    /// </summary>
    public static RequestedPath OfServer(string path, string? written)
    {
        ArgumentNullException.ThrowIfNull(path);
        var known = written is not null && DecodeAllButSlashes(written) == path;
        return new RequestedPath(path, known ? written!
            : path.Replace("%", "%25", StringComparison.Ordinal).Replace("%252F", "%2F", StringComparison.Ordinal).Replace("%252f", "%2f", StringComparison.Ordinal));
    }

    /// <summary>A path decoded once, as a web server does it: a <c>%2F</c> stays, as it couldn't be told from a slash, and so does what isn't UTF-8.</summary>
    private static string DecodeAllButSlashes(string path) =>
        Uri.UnescapeDataString(path.Replace("%2F", "%252F", StringComparison.Ordinal).Replace("%2f", "%252f", StringComparison.Ordinal));

    /// <summary>The path as it was written in the URL, with what can't be in one encoded.</summary>
    public string Written => Escape(_written);

    /// <summary>
    /// Where a visitor at this path is sent by a redirect's location, resolved as a browser does it (a backslash is a slash to it, and .NET
    /// throws on some addresses with two). A location on the visitor's own host has <see cref="OwnHost"/> as its host. Null for one that is no address.
    /// </summary>
    internal Uri? Follow(string location) =>
        Uri.TryCreate(new Uri("https://" + OwnHost + Written), location.Replace('\\', '/'), out var url) ? url : null;

    /// <summary>The host that stands for the visitor's own in <see cref="Follow"/>.</summary>
    internal const string OwnHost = "site.invalid";

    /// <summary>
    /// What was written below <paramref name="prefix"/>, a path that <see cref="Path"/> is below: a percent-encoded character stays
    /// one, and what would end the path, be read as a slash or can't be in a URL is encoded. It never starts or ends with a slash.
    /// </summary>
    internal string Below(string prefix)
    {
        var slashes = prefix == "/" ? 1 : prefix.Count(c => c == '/') + 1;
        var at = 0;
        while (at < _written.Length && slashes > 0)
        {
            if (_written[at] == '/')
            {
                slashes--;
            }
            at++;
        }
        return Escape(_written[at..].Trim('/'));
    }

    /// <summary>
    /// What was written below <paramref name="prefix"/>, decoded once, lower-cased with the invariant culture and encoded as
    /// a URL path: for a prefix redirect found by the letter-case retry whose target is on this site, so that one redirect
    /// reaches the canonical address. A percent sign that is part of the path's own text is encoded again (<c>%252F</c> stays
    /// that), so it is never taken for the start of an encoded character.
    /// </summary>
    internal string BelowLower(string prefix)
    {
        var rest = Below(prefix);
        if (rest.Length == 0)
        {
            return "";
        }
        // Encoded once more, the text's own percent signs are the only %25 left when the rest is decoded.
        const string percent = "%25";
        var own = StrayPercent().Replace(rest, percent).Replace(percent, "%2525", StringComparison.Ordinal);
        var texts = AsGiven("/" + own).Path[1..].Split(percent);
        // Lower-cased as the path is looked up, with those signs as they are matched; the length stays the same.
        var lower = RoutePaths.LowerInvariant(string.Join('%', texts));
        var result = new StringBuilder(lower.Length + 2 * texts.Length);
        var at = 0;
        foreach (var text in texts)
        {
            result.Append(at == 0 ? "" : percent).Append(lower, at, text.Length);
            at += text.Length + 1;
        }
        return Escape(result.ToString());
    }

    /// <summary>
    /// A URL's path and query as .NET writes them, but for a <c>%</c> that starts no percent-encoded character: .NET encodes it, and
    /// browsers leave it.
    /// </summary>
    public static string PathAndQuery(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var text = url.OriginalString;
        if (!StrayPercent().IsMatch(text))
        {
            return url.PathAndQuery;
        }
        // Something .NET leaves alone in place of each: random, as a fixed text could be in the URL already.
        var mark = $"percent-{Guid.NewGuid():N}-";
        if (!Uri.TryCreate(StrayPercent().Replace(text, mark), UriKind.Absolute, out var marked))
        {
            return url.PathAndQuery;
        }
        // Where .NET has decoded what comes after one, so that it would now start an encoded character, it stays encoded.
        return Regex.Replace(marked.PathAndQuery, mark + "(?=[0-9A-Fa-f]{2})", "%25", RegexOptions.CultureInvariant).Replace(mark, "%", StringComparison.Ordinal);
    }

    /// <summary>
    /// Encodes what can't stand in a URL's path. A percent sign is left: it is part of
    /// an encoded character, or a stray one that was in the URL.
    /// </summary>
    private static string Escape(string path)
    {
        if (!path.AsSpan().ContainsAnyExceptInRange('!', '~') && path.AsSpan().IndexOfAny("\"#<>?\\^`{|}") < 0)
        {
            return path;
        }
        var result = new StringBuilder(path.Length + 16);
        foreach (var rune in path.EnumerateRunes())
        {
            if (rune.Value is > ' ' and <= '~' && "\"#<>?\\^`{|}".IndexOf((char)rune.Value, StringComparison.Ordinal) < 0)
            {
                result.Append((char)rune.Value);
            }
            else
            {
                result.Append(Uri.EscapeDataString(rune.ToString()));
            }
        }
        return result.ToString();
    }

    [GeneratedRegex("%(?![0-9A-Fa-f]{2})", RegexOptions.CultureInvariant)]
    private static partial Regex StrayPercent();
}
