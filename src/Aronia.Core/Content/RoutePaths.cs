using System.Globalization;
using System.Text;

namespace Aronia.Content;

/// <summary>Builds and normalises route paths.</summary>
public static class RoutePaths
{
    /// <summary>
    /// The longest path a change may give a page, in UTF-8: what every storage can index. A page that had a longer one keeps it, or a
    /// shorter one that is still longer than this.
    /// </summary>
    public const int MaxBytes = 2048;

    /// <summary>
    /// How many levels below its site's root a change may put a page: its place in its tree is stored, and indexed, as the ids above it. A
    /// page that was deeper stays, and may go anywhere that isn't deeper still.
    /// </summary>
    public const int MaxDepth = 64;

    /// <summary>Whether a path is longer than <see cref="MaxBytes"/>.</summary>
    public static bool IsTooLong(string path) => path.Length > MaxBytes || (path.Length > MaxBytes / 3 && Encoding.UTF8.GetByteCount(path) > MaxBytes);

    /// <summary>Whether a page may not get a path: it is too long, and longer than the one the page had (<paramref name="was"/>, if any).</summary>
    public static bool IsTooLong(string path, string? was) => IsTooLong(path) && (was is null || Encoding.UTF8.GetByteCount(path) > Encoding.UTF8.GetByteCount(was));

    /// <summary>
    /// The path of a tree page: the site's root page sits at the locale prefix (<c>/</c> or <c>/en</c>), and every
    /// other page appends its slug to its parent's path.
    /// </summary>
    public static string TreePath(SiteDefinition site, string locale, string? parentPath, string slug)
    {
        if (parentPath is null)
        {
            var prefix = site.PathPrefix(locale);
            return prefix.Length == 0 ? "/" : prefix;
        }
        return parentPath == "/" ? "/" + slug : parentPath + "/" + slug;
    }

    /// <summary>
    /// Normalises a requested path: a leading slash, no trailing slash (except the root), no empty, <c>.</c> or
    /// <c>..</c> segments, no U+0000, no more than 2 048 characters. A query string or a fragment ends it. Returns null for a path that can never match a route.
    /// </summary>
    public static string? Normalize(string? path) => string.IsNullOrEmpty(path) ? null : NormalizePath(path.Split('?', '#')[0]);

    /// <summary><see cref="Normalize"/> for a path that is only one: a <c>?</c> or <c>#</c> in it is a character of it.</summary>
    internal static string? NormalizePath(string path)
    {
        var trimmed = path;
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }
        if (trimmed.Length > 1)
        {
            trimmed = trimmed.TrimEnd('/');
        }
        // Slashes alone, two or more, are no address either: nothing is left of them.
        if (trimmed.Length is 0 or > 2048 || trimmed.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }
        foreach (var segment in trimmed.Split('/').Skip(1))
        {
            if (trimmed != "/" && (segment.Length == 0 || segment == "." || segment == ".."))
            {
                return null;
            }
        }
        return trimmed;
    }

    /// <summary>
    /// A path lower-cased with the invariant culture, the same in both storage providers: what a path is looked up as
    /// when a request for it differs only in letter case (docs/spec/06-api.md#endpoints). A percent escape that decoding
    /// left in the path (an encoded slash, or a byte that isn't UTF-8) is a byte, not letters, and keeps its spelling.
    /// Never fold in SQL.
    /// </summary>
    public static string LowerInvariant(string path)
    {
        var start = 0;
        StringBuilder? folded = null;
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] != '%' || i + 2 >= path.Length || !Uri.IsHexDigit(path[i + 1]) || !Uri.IsHexDigit(path[i + 2]))
            {
                continue;
            }
            folded ??= new StringBuilder(path.Length);
            folded.Append(path[start..i].ToLower(CultureInfo.InvariantCulture)).Append(path, i, 3);
            i += 2;
            start = i + 1;
        }
        if (folded is null)
        {
            return path.ToLower(CultureInfo.InvariantCulture);
        }
        if (start < path.Length)
        {
            folded.Append(path[start..].ToLower(CultureInfo.InvariantCulture));
        }
        return folded.ToString();
    }

    /// <summary>
    /// The path the letter-case retry looks up: lower-cased with the invariant culture, and when the site's paths name
    /// the locale and the first segment matches one of its locale prefixes ignoring case, that prefix is written the way
    /// the site does (so <c>nb-NO</c> keeps its case). Null when it is the same path that was asked, so no retry is needed.
    /// </summary>
    public static string? FoldedPath(SiteDefinition site, string path)
    {
        var lower = LowerInvariant(path);
        if (site.PathsNameLocale)
        {
            foreach (var locale in site.Locales)
            {
                var prefix = site.PathPrefix(locale);
                if (prefix.Length == 0)
                {
                    continue;
                }
                var lowerPrefix = LowerInvariant(prefix);
                if (lower.Equals(lowerPrefix, StringComparison.Ordinal) || lower.StartsWith(lowerPrefix + "/", StringComparison.Ordinal))
                {
                    lower = prefix + lower[lowerPrefix.Length..];
                    break;
                }
            }
        }
        return string.Equals(lower, path, StringComparison.Ordinal) ? null : lower;
    }

    /// <summary>
    /// The paths an anchor or a prefix redirect must have to cover <paramref name="path"/>: <c>/</c> and every proper
    /// prefix ending at a segment boundary (<c>/a/b/c</c> gives <c>/</c>, <c>/a</c>, <c>/a/b</c>). Matching these with
    /// <c>path = ANY(…)</c> lets the lookup use an index instead of testing every stored prefix.
    /// </summary>
    public static string[] Prefixes(string path)
    {
        var result = new List<string> { "/" };
        for (var i = path.IndexOf('/', 1); i > 0; i = path.IndexOf('/', i + 1))
        {
            result.Add(path[..i]);
        }
        return [.. result];
    }
}
