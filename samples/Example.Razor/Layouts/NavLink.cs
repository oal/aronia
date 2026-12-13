using Aronia;
using Aronia.Navigation;
using Aronia.Razor;

namespace Example.Razor.Layouts;

/// <summary>A link of a menu: its label, where it goes (null for a heading over the links below it), and those links.</summary>
public sealed record NavLink(string? Key, string Label, string? Href, bool External, IReadOnlyList<NavLink> Children)
{
    /// <summary>The links below it that go somewhere.</summary>
    public IEnumerable<NavLink> Linked => Children.Where(c => c.Href is not null);

    /// <summary>
    /// One of the site's menus (the built-in <c>Menu</c> type, a singleton per key) in the request's locale. An item whose page
    /// isn't live has no URL: it is left out, unless it is the heading of some that are.
    /// </summary>
    public static async Task<IReadOnlyList<NavLink>> MenuAsync(SiteRequest request, string key) =>
        From((await request.Site.SingletonAsync<Menu>(key))?.Entry.Items, request);

    private static List<NavLink> From(Components<MenuItem>? items, SiteRequest request)
    {
        var links = new List<NavLink>();
        foreach (var item in items ?? [])
        {
            if (item.Value is { } value)
            {
                var link = new NavLink(item.Key, value.Label, request.UrlOf(value.Link), value.Link?.Kind == LinkKind.External, From(value.Items, request));
                if (link.Href is not null || link.Children.Count > 0)
                {
                    links.Add(link);
                }
            }
        }
        return links;
    }

    /// <summary>Whether this is the page at a path, or one above it (the journal, on an article).</summary>
    public bool IsCurrent(string path) =>
        !External && Href is not null && (path == Href || (Href.TrimEnd('/') is { Length: > 0 } section && path.StartsWith(section + "/", StringComparison.Ordinal)));
}
