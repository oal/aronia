namespace Aronia.Cli.Docs;

/// <summary>
/// Page names the CLI accepts: <c>topics/content-model</c>, with or without <c>.md</c>, with a leading
/// <c>/docs/</c>, or a full <c>getaronia.com</c> http(s) URL. <c>index</c>, <c>/docs</c> and <c>/docs.md</c> are the
/// docs index. Page names keep their case.
/// </summary>
internal static class DocPaths
{
    private const string DocsHost = "getaronia.com";

    /// <summary>
    /// Normalizes a page argument to its id, or returns false for anything that isn't a plain docs path or a
    /// getaronia.com URL (including traversal-like input: the pages are embedded resources, and no path ever reaches
    /// the file system).
    /// </summary>
    public static bool TryNormalizePage(string? input, out string id) => TryNormalize(input, allowEmpty: false, out id);

    /// <summary>The page prefix a listing asked for (empty lists every page).</summary>
    public static bool TryNormalizePrefix(string? input, out string prefix) => TryNormalize(input, allowEmpty: true, out prefix);

    private static bool TryNormalize(string? input, bool allowEmpty, out string value)
    {
        value = "";
        if (string.IsNullOrWhiteSpace(input))
        {
            return allowEmpty;
        }
        var text = input.Trim();
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !uri.Host.Equals(DocsHost, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            text = uri.AbsolutePath;
        }
        else
        {
            var cut = text.IndexOfAny(['?', '#']);
            if (cut >= 0)
            {
                text = text[..cut];
            }
        }
        try
        {
            text = Uri.UnescapeDataString(text);
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (text.Length == 0 || text.Any(c => c == '\0' || char.IsControl(c) || c == '\\'))
        {
            return false;
        }
        if (text == "/docs" || text == "/docs/" || text == "/docs.md")
        {
            value = "index";
            return true;
        }
        if (text.StartsWith("/docs/", StringComparison.Ordinal))
        {
            text = text["/docs/".Length..];
        }
        else if (text.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }
        text = text.TrimEnd('/');
        if (text.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^3];
        }
        if (text.Length == 0)
        {
            if (allowEmpty)
            {
                return false;
            }
            value = "index";
            return true;
        }
        foreach (var segment in text.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.StartsWith('.'))
            {
                return false;
            }
            foreach (var ch in segment)
            {
                if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.'))
                {
                    return false;
                }
            }
        }
        value = text.Equals("index", StringComparison.Ordinal) ? "index" : text;
        return true;
    }

    /// <summary>The closest names to a typo, for "did you mean" hints.</summary>
    public static IReadOnlyList<string> Closest(string input, IEnumerable<string> candidates, int max = 3)
    {
        var typed = input.ToLowerInvariant();
        var limit = Math.Max(2, typed.Length / 3);
        return candidates.Distinct(StringComparer.Ordinal)
            .Select(candidate =>
            {
                var lower = candidate.ToLowerInvariant();
                var slash = lower.LastIndexOf('/');
                var lastSegment = slash < 0 ? lower : lower[(slash + 1)..];
                var distance = Math.Min(Distance(typed, lower), Distance(typed, lastSegment));
                if (typed.Length > 0
                    && (lower.StartsWith(typed, StringComparison.Ordinal) || lastSegment.StartsWith(typed, StringComparison.Ordinal)))
                {
                    distance = Math.Min(distance, 1);
                }
                return (Candidate: candidate, Distance: distance);
            })
            .Where(item => item.Distance <= limit)
            .OrderBy(item => item.Distance)
            .ThenBy(item => item.Candidate, StringComparer.Ordinal)
            .Take(max)
            .Select(item => item.Candidate)
            .ToList();
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
