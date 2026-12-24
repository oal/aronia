namespace Aronia.Navigation;

// The built-in navigation types: manual redirects and menus. A model with page types includes them in its manifest
// (unless it declares a type with the same key). They are ordinary entry types, drafted and published like any other.

/// <summary>
/// A manual redirect in a site: requests for <see cref="From"/> (a path with the locale prefix, or a prefix ending in
/// <c>/*</c>; with a host per locale, a path in <see cref="FromLocale"/>) get <see cref="Status"/> (301 when empty) to <see cref="To"/>,
/// or 410 Gone when <see cref="Status"/> is 410 and there is no <see cref="To"/>. Published redirects become routes; a
/// redirect that would loop is refused.
/// </summary>
[Entry("redirect")]
public sealed record Redirect : IEntry
{
    /// <summary>
    /// The path to redirect, such as <c>/old-page</c>, or <c>/old-blog/*</c> for everything under a prefix. It is a
    /// path only: a query or fragment in it warns when the redirect is written and is refused when it is published. One written percent-encoded
    /// (<c>/bl%C3%A5</c>) redirects the path it reads as (<c>/blå</c>).
    /// </summary>
    [Title, MaxLength(2048), Display("From", Description = "The path to redirect, or a prefix ending in /*.")]
    public required string From { get; init; }

    /// <summary>
    /// Where it goes: a page (its current URL), or an external or relative URL (from a prefix, one that starts with <c>/</c> or is a full URL).
    /// Required unless <see cref="Status"/> is 410, and left out for 410.
    /// </summary>
    [Display("To", Description = "Where it goes. Leave empty for 410 Gone.")]
    public Link? To { get; init; }

    /// <summary>301 (the default), 302, 307 or 308, or 410 (gone, with no <see cref="To"/>).</summary>
    [Display("Status", Description = "301, 302, 307, 308, or 410 (Gone, with no target).")]
    public int? Status { get; init; }

    /// <summary>
    /// The locale whose URLs <see cref="From"/> is among. Needed on a site with a host per locale, where a path doesn't
    /// say its locale (the redirect answers on that locale's host); elsewhere the path's locale prefix says it, and a
    /// locale given must be that one.
    /// </summary>
    [MaxLength(35), Display("From locale", Description = "The locale whose URLs the path is among, on a site with a host per locale.")]
    public string? FromLocale { get; init; }
}

/// <summary>A site's menu per menu key (<c>main</c>, <c>footer</c>): an ordered tree of links. Labels are per locale.</summary>
[Entry("menu"), Singleton(Key = "key"), Localized]
public sealed record Menu : IEntry
{
    /// <summary>Which menu this is within its site (<c>main</c>, <c>footer</c>), set when it is created.</summary>
    [Invariant, Title, Pattern("^[a-z][a-z0-9-]*$")]
    public required string Key { get; init; }

    public Components<MenuItem> Items { get; init; } = [];
}

/// <summary>A menu entry: a label, an optional link, and nested items.</summary>
[Component("menuItem")]
public sealed record MenuItem : IComponent
{
    public required string Label { get; init; }

    public Link? Link { get; init; }

    public Components<MenuItem> Items { get; init; } = [];
}
