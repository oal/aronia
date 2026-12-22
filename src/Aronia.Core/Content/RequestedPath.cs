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
    /// <summary>Whether a <c>%2F</c> in <see cref="_written"/> is a slash of <see cref="Path"/>.</summary>
    private readonly bool _slashesDecoded;

    private readonly string _written;

    private RequestedPath(string path, string written, bool slashesDecoded) => (Path, _written, _slashesDecoded) = (path, written, slashesDecoded);

    /// <summary>The path routes are matched on, as it was asked for: <see cref="RoutePaths.Normalize"/> hasn't seen it.</summary>
    public string Path { get; }

    /// <summary><see cref="Path"/> normalised, or null for one that can never match a route.</summary>
    internal string? Normalized => RoutePaths.NormalizePath(Path);

    /// <summary>
    /// For a path given as text, which is most often a URL's path still encoded: the path a web server would have decoded it to,
    /// normalised. Null where that is no other path, or one that can never match a route (a <c>%2F</c> stays, as it can't be told
    /// from a slash once decoded, and <c>%00</c> is in no route). It is matched where nothing is at <see cref="Path"/> itself.
    /// </summary>
    internal string? Decoded { get; private init; }

    /// <summary>
    /// A path given as text, which is matched as it is given (then <see cref="Decoded"/>) and read as written in a URL: a query
    /// string or a fragment ends it, and a percent-encoded character in it is one.
    /// </summary>
    public static RequestedPath AsGiven(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var cut = path.IndexOfAny(['?', '#']);
        var given = cut < 0 ? path : cut == 0 ? "/" : path[..cut];
        var decoded = given.Contains('%', StringComparison.Ordinal) ? DecodeAllButSlashes(given) : given;
        return new RequestedPath(given, given.StartsWith('/') ? given : "/" + given, slashesDecoded: false)
        {
            Decoded = decoded == given || decoded.Contains('\0', StringComparison.Ordinal) ? null : RoutePaths.NormalizePath(decoded),
        };
    }

    /// <summary>The path of an absolute URL, matched decoded (a <c>+</c> stays a <c>+</c>).</summary>
    public static RequestedPath OfUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var written = PathAndQuery(url);
        var query = written.IndexOf('?', StringComparison.Ordinal);
        return new RequestedPath(Uri.UnescapeDataString(url.AbsolutePath), query < 0 ? written : written[..query], slashesDecoded: true);
    }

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
            : path.Replace("%", "%25", StringComparison.Ordinal).Replace("%252F", "%2F", StringComparison.Ordinal).Replace("%252f", "%2f", StringComparison.Ordinal), slashesDecoded: false);
    }

    /// <summary>A path decoded once, as a web server does it: a <c>%2F</c> and what isn't UTF-8 stay as they are.</summary>
    private static string DecodeAllButSlashes(string path) =>
        Uri.UnescapeDataString(path.Replace("%2F", "%252F", StringComparison.Ordinal).Replace("%2f", "%252f", StringComparison.Ordinal));

    /// <summary>The path as it was written in the URL, with what can't be in one encoded.</summary>
    public string Written => Escape(_written);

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
            else if (_slashesDecoded && string.Compare(_written, at, "%2F", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
            {
                slashes--;
                at += 2;
            }
            at++;
        }
        return Escape(_written[at..].Trim('/'));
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
