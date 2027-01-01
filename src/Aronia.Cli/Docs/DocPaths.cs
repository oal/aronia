namespace Aronia.Cli.Docs;

/// <summary>
/// Page names the CLI accepts: <c>topics/content-model</c>, with or without <c>.md</c>, with a leading
/// <c>/docs/</c>, or a full http(s) URL. <c>index</c>, <c>/docs</c> and <c>/docs.md</c> are the docs index.
/// </summary>
internal static class DocPaths
{
    public static string Canonical(string id) => id == "index" ? "/docs" : $"/docs/{id}";

    /// <summary>
    /// Normalizes a page argument to its id, or returns false for anything that isn't a plain docs path or URL
    /// (including traversal-like input: the pages are embedded resources, and no path ever reaches the file system).
    /// </summary>
    public static bool TryNormalizePage(string? input, out string id)
    {
        id = "";
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }
        var text = input.Trim();
        string path;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }
            path = uri.AbsolutePath;
        }
        else
        {
            var cut = text.IndexOfAny(['?', '#']);
            if (cut >= 0)
            {
                text = text[..cut];
            }
            path = text;
        }
        try
        {
            path = Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (path.Length == 0 || path.Any(c => c == '\0' || char.IsControl(c) || c == '\\'))
        {
            return false;
        }
        if (path == "/docs" || path == "/docs/" || path == "/docs.md")
        {
            id = "index";
            return true;
        }
        if (path.StartsWith("/docs/", StringComparison.Ordinal))
        {
            path = path["/docs/".Length..];
        }
        else if (path.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }
        path = path.TrimEnd('/');
        if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^3];
        }
        if (path.Length == 0)
        {
            id = "index";
            return true;
        }
        foreach (var segment in path.Split('/'))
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
        id = path.Equals("index", StringComparison.OrdinalIgnoreCase) ? "index" : path.ToLowerInvariant();
        return true;
    }

    /// <summary>The page prefix a listing asked for (empty lists every page).</summary>
    public static bool TryNormalizePrefix(string? input, out string prefix)
    {
        prefix = "";
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }
        var text = input.Trim();
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!TryNormalizePage(text, out var page))
            {
                return false;
            }
            prefix = page;
            return true;
        }
        if (text.StartsWith("/docs", StringComparison.Ordinal))
        {
            if (text is "/docs" or "/docs/" or "/docs.md")
            {
                prefix = "index";
                return true;
            }
            if (!text.StartsWith("/docs/", StringComparison.Ordinal))
            {
                return false;
            }
            text = text["/docs/".Length..];
        }
        else if (text.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }
        try
        {
            text = Uri.UnescapeDataString(text);
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (text.Any(c => c == '\0' || char.IsControl(c) || c == '\\'))
        {
            return false;
        }
        text = text.TrimEnd('/');
        if (text.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^3];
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
        prefix = text.ToLowerInvariant();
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
                var distance = Distance(typed, candidate.ToLowerInvariant());
                if (typed.Length > 0 && candidate.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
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
