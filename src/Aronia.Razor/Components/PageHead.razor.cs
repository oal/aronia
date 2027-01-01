using Microsoft.AspNetCore.Components;

namespace Aronia.Razor;

/// <summary>
/// What a page says in the document's head (docs/spec/07-frontend.md#seo-and-i18n-helpers): its title and description, its
/// canonical URL, its other locales (<c>hreflang</c>), and <c>noindex</c> where search engines shouldn't have it (a preview,
/// any environment but production, a 404). Every page has one with the entry's title; a template adds its own to say more, and
/// the last one rendered counts, whole. The document shows it where <see cref="SiteHead"/> is.
/// </summary>
public sealed partial class PageHead : ComponentBase
{
    /// <summary>The request the page is rendered for.</summary>
    [Inject]
    public SiteRequest Request { get; set; } = null!;

    /// <summary>The site's options, for its name and default share image.</summary>
    [Inject]
    internal RazorSiteOptions Options { get; set; } = null!;

    /// <summary>The document's title, and <c>og:title</c> unless <see cref="ShareTitle"/> says otherwise. Default: the entry's title, or what a <c>PageTitle</c> says.</summary>
    [Parameter]
    public string? Title { get; set; }

    /// <summary>The title in link previews (<c>og:title</c>), when it differs from the document's title: a title without the site's name, say. Default: <see cref="Title"/>, else the entry's title.</summary>
    [Parameter]
    public string? ShareTitle { get; set; }

    /// <summary>The page's description, for search results and <c>og:description</c>.</summary>
    [Parameter]
    public string? Description { get; set; }

    /// <summary>The page's Open Graph type, <c>og:type</c>: <c>website</c> by default, <c>article</c> for a post, say. An empty string leaves it out.</summary>
    [Parameter]
    public string? Type { get; set; } = "website";

    /// <summary>Whether to keep search engines from the page, as an editor may say. List such pages in <see cref="RazorSiteOptions.HiddenFromSearch"/> too, so the sitemap leaves them out.</summary>
    [Parameter]
    public bool NoIndex { get; set; }

    /// <summary>
    /// The page's canonical URL in place of its own: a path with its query, or a query alone after the page's own path
    /// (<c>?after=…</c> on a paged list), made absolute on the site's origin and otherwise written as it is, so escape what
    /// goes in it (docs/spec/07-frontend.md#the-canonical-url-of-a-paged-list). Null or empty: the page's own.
    /// </summary>
    [Parameter]
    public string? Canonical { get; set; }

    /// <summary>The locale that visitors of no listed language should get, as <c>hreflang="x-default"</c>.</summary>
    [Parameter]
    public string? XDefault { get; set; }

    /// <summary>
    /// The image a link to the page shows (<c>ShareImageOf(Entry.Hero, "card")</c>): <c>og:image</c> with its text alternative and
    /// size, and a large Twitter card. A relative URL is made absolute on the site's origin; an absolute one (as
    /// <c>Aronia:Media:BaseUrl</c> gives) is kept, and must be reachable by the public (or a proxy must send
    /// <c>/api/query/v1/assets</c> to the CMS); without an origin there are no tags. When it is null or has no URL,
    /// <see cref="RazorSiteOptions.DefaultShareImage"/> is used.
    /// </summary>
    [Parameter]
    public ShareImage? Image { get; set; }

    /// <summary>More tags for the head: a feed, JSON-LD, or an Open Graph tag Aronia doesn't write.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Whether this is the head every page has, before its template says anything.</summary>
    [Parameter]
    public bool IsDefault { get; set; }
}
