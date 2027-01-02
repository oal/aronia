using Aronia.Navigation;
using Aronia.Razor;
using Aronia.Reading;

namespace Bench.Site;

/// <summary>A menu entry as a link, with its children.</summary>
public sealed record MenuLink(string Label, string? Href, IReadOnlyList<MenuLink> Children);

/// <summary>
/// Turns a menu singleton's components into links the layout can render. The labels and links are read in the request's
/// locale, as the site reads everything else.
/// </summary>
public static class MenuLinks
{
    public static IReadOnlyList<MenuLink> Of(SiteRequest request, EntryRead<Menu>? menu) =>
        menu is null ? [] : Of(request, menu.Entry.Items);

    private static IReadOnlyList<MenuLink> Of(SiteRequest request, Aronia.Components<MenuItem> items) =>
        [.. items.Select(item => new MenuLink(item.Value!.Label, request.UrlOf(item.Value.Link), Of(request, item.Value.Items)))];
}
