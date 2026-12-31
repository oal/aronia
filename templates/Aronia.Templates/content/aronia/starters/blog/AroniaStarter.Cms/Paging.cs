using System.Globalization;

namespace AroniaStarter.Cms;

/// <summary>
/// Numbered pages of a list, the same rules as web-shared/src/paging.ts (which the TanStack Start and Astro front ends
/// use). The first page has no ?page= in its address.
/// </summary>
public static class Paging
{
    /// <summary>The Query API's largest offset (Aronia:Query:MaxOffset, default 10 000): change this with it.</summary>
    public const int MaxOffset = 10_000;

    /// <summary>
    /// The page a request asks for: 1 without ?page=, and null when the value isn't a positive number without leading
    /// zeros (or has more than five digits). Only ASCII digits are read, never the culture's.
    /// </summary>
    public static int? PageNumber(string? value)
    {
        if (value is null)
        {
            return 1;
        }
        if (value.Length is < 1 or > 5 || value[0] is < '1' or > '9')
        {
            return null;
        }
        foreach (var c in value)
        {
            if (c is < '0' or > '9')
            {
                return null;
            }
        }
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var page) ? page : null;
    }

    /// <summary>The most pages a list can have, given whether page 1 shows a lead post: the last page the offset limit reaches.</summary>
    public static int MaxPages(bool lead) => lead
        ? (MaxOffset >= 7 ? 2 + (MaxOffset - 7) / 9 : 1)
        : 1 + MaxOffset / 9;

    /// <summary>What to skip and take for a page: page 1 takes 7 with a lead (9 without), every other page takes 9.</summary>
    public static (int Offset, int Limit) SliceOf(int page, bool lead) => page <= 1
        ? (0, lead ? 7 : 9)
        : (lead ? 7 + (page - 2) * 9 : (page - 1) * 9, 9);

    /// <summary>How many pages a list of <paramref name="total"/> entries has, at most what the offset limit reaches.</summary>
    public static int PageCount(int total, bool lead)
    {
        var pages = lead
            ? (total <= 7 ? 1 : 1 + ((total - 7) + 8) / 9)
            : Math.Max(1, (total + 8) / 9);
        return Math.Min(pages, MaxPages(lead));
    }

    /// <summary>
    /// The pages to show: the first, the last, and the current page with one on each side. A gap of one page shows that
    /// page's number; a longer gap is null (shown as an ellipsis).
    /// </summary>
    public static IReadOnlyList<int?> PageLinks(int page, int pages)
    {
        var shown = new SortedSet<int> { 1, pages };
        for (var n = page - 1; n <= page + 1; n++)
        {
            if (n >= 1 && n <= pages)
            {
                shown.Add(n);
            }
        }
        var links = new List<int?>();
        int? previous = null;
        foreach (var n in shown)
        {
            if (previous is { } prev)
            {
                if (n - prev == 2)
                {
                    links.Add(prev + 1);
                }
                else if (n - prev > 2)
                {
                    links.Add(null);
                }
            }
            links.Add(n);
            previous = n;
        }
        return links;
    }

    /// <summary>The query for a page: ?page=n, or null for page 1 (its address has no ?page=).</summary>
    public static string? PageQuery(int page) => page > 1 ? $"?page={page}" : null;
}
