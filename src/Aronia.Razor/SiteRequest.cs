using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Media;
using Aronia.Operations;
using Aronia.Reading;
using Aronia.Schema;

namespace Aronia.Razor;

/// <summary>What a request in preview shows: the session the admin's preview pane and the overlay work with.</summary>
public sealed class PreviewSession
{
    internal PreviewSession(JsonObject json, string token, DateTimeOffset? expiresAt)
    {
        Json = json;
        Token = token;
        ExpiresAt = expiresAt;
    }

    /// <summary>The site the preview token is for.</summary>
    public string Site => (string)Json["site"]!;

    /// <summary>When the token, and so the preview, ends.</summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>
    /// The admin's origin, when the page is in the admin's preview pane and the host confirms it serves its admin there; null
    /// in a tab of its own. An app that sends <c>frame-ancestors</c> itself adds this origin.
    /// </summary>
    public string? AdminOrigin => (string?)Json["adminOrigin"];

    /// <summary>The session as the overlay's script reads it.</summary>
    internal JsonObject Json { get; }

    internal string Token { get; }
}

/// <summary>
/// The request a page is rendered for: its site, what is at its path, and how to read more and link. Every component of the
/// page can inject it; templates and component views (<see cref="SiteComponent"/>) have its parts as properties.
/// </summary>
public sealed partial class SiteRequest
{
    private SiteReader? _site;
    private SiteAddress? _address;
    private HttpContext? _context;

    /// <summary>Reads the site as the request's visitor sees it, or its preview. What it reads adds its cache tags to the page's.</summary>
    public SiteReader Site => _site ?? throw Unopened();

    /// <summary>
    /// The page at the request's path, or the page whose endpoint answers it; null on a not-found or error page and on a page the
    /// app renders itself.
    /// </summary>
    public ResolvedPage? Page { get; internal set; }

    /// <summary>The name of the page endpoint that answers the request (<c>feed.xml</c>), or null for the page itself (docs/spec/07-frontend.md#page-endpoints).</summary>
    public string? PageEndpoint { get; internal set; }

    /// <summary>The locale of the request: the path's, or its host's with a host per locale.</summary>
    public string Locale => _site is null ? throw Unopened() : _site.Locale ?? _site.Scope.Site.DefaultLocale;

    /// <summary>
    /// The culture the page renders in, as <see cref="RazorSiteOptions.Culture"/> chose it for <see cref="Locale"/>: the
    /// <c>CurrentCulture</c> and <c>CurrentUICulture</c> of its render. Null when it renders in the host's own.
    /// </summary>
    public CultureInfo? Culture { get; internal set; }

    /// <summary>The preview this request is in, or null.</summary>
    public PreviewSession? Preview { get; internal set; }

    /// <summary>Where the site is public in this environment: its origin, or one per locale.</summary>
    public SiteAddress Address => _address ?? throw Unopened();

    /// <summary>
    /// Whether search engines may index what this request gets: the site says so (<c>Aronia:Sites:{site}:Indexable</c>), it
    /// isn't a preview, and the request came to a host name of the site.
    /// </summary>
    public bool Indexable { get; internal set; }

    /// <summary>The request and its response.</summary>
    public HttpContext HttpContext => _context ?? throw Unopened();

    /// <summary>
    /// The page view's token: cancelled when the visitor leaves or the page's time limit runs out
    /// (<see cref="RazorSiteOptions.PageTimeout"/>). Pass it to a read of the app's own (a DbContext query, say) to ask
    /// it to stop. Stopping is cooperative: a database driver may take longer to notice a cancelled token (Npgsql can
    /// wait for a cancellation request or its own command timeout), but the site's own answer is bounded by the limit
    /// regardless, since the site's reads stop waiting at it.
    /// </summary>
    public CancellationToken CancellationToken => PageDeadline.Current(HttpContext)?.Token ?? HttpContext.RequestAborted;

    /// <summary>
    /// The page's canonical URL, with the endpoint's name after it in a page endpoint; null on a page without one. Where the
    /// page's <see cref="PageHead"/> gives one (<see cref="PageHead.Canonical"/>), that is the one from when the head is
    /// rendered: in the head's own content, for <c>og:url</c>, and in the structured data.
    /// </summary>
    public string? CanonicalUrl => string.IsNullOrEmpty(Head?.Canonical) ? OwnCanonicalUrl : SeoRules.Given(Head.Canonical, OwnCanonicalUrl,
        Address.OriginOf(Page is { } page ? SeoRules.CanonicalLocale(Urls(page), page.Canonical, page.CanonicalLocale) : Locale));

    /// <summary>The canonical URL of the page itself, whatever its head gives.</summary>
    internal string? OwnCanonicalUrl => Page is { } page ? AtEndpoint(SeoRules.Canonical(Urls(page), page.Path, page.Canonical, page.CanonicalLocale, Address)) : null;

    /// <summary>The page in each of its locales, for <c>hreflang</c> links and a language menu; in a page endpoint, the endpoint's in each.</summary>
    /// <param name="xDefault">The locale to name as <c>x-default</c> too.</param>
    public IReadOnlyList<AlternateLink> Alternates(string? xDefault = null) =>
        Page is not { } page ? [] : PageEndpoint is null ? SeoRules.Alternates(Urls(page), Address, xDefault)
            : [.. SeoRules.Alternates(Urls(page), Address, xDefault).Select(a => a with { Href = AtEndpoint(a.Href) })];

    /// <summary>Where a link to an endpoint of this request's page goes: <c>EndpointUrl("feed.xml")</c> on <c>/en/blog</c> is <c>/en/blog/feed.xml</c>.</summary>
    public string? EndpointUrl(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Page is { } page ? EndpointUrl(UrlOf(page.Page), name) : null;
    }

    /// <summary>A page's URL, as <c>UrlOf</c> gives it, with an endpoint's name after its path; null for a page without one.</summary>
    public static string? EndpointUrl(string? pageUrl, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return pageUrl is null ? null : PageEndpoints.Append(pageUrl, name);
    }

    /// <summary>
    /// A URL of the site as one outside it links to it, as a feed or a calendar needs: a path on the origin of this request's
    /// locale. Where the site has no origin it is the request's own in development, and elsewhere the path stays a path (a
    /// cache would keep whatever host a request named). Any other URL is as it is.
    /// </summary>
    public string? AbsoluteUrl(string? url) => url is not null && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)
        ? SiteAddress.Absolute(url, Address.OriginOf(Locale) ?? DevelopmentOrigin)
        : url;

    private string? DevelopmentOrigin =>
        HttpContext.RequestServices.GetRequiredService<HostInfo>().Environment == "development" ? $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}" : null;

    /// <summary>Where a link to a referenced entry goes; null when it has no page.</summary>
    public string? UrlOf<T>(Ref<T>? target) where T : IEntry => target is null ? null : UrlOf(target.Url, target.UrlLocale);

    /// <summary>Where a link field goes; null when its target has no page, or its URL isn't safe to link to.</summary>
    public string? UrlOf(Link? link) => link is { Url: { } url } && Markdown.IsSafeHref(url) ? UrlOf(url, link.UrlLocale) : null;

    /// <summary>Where a link to an entry that was read goes; null when it has no page.</summary>
    public string? UrlOf<T>(EntryRead<T>? entry) where T : class => entry is null ? null : UrlOf(entry.Url, entry.UrlLocale);

    /// <summary>Where a link to a page above this one goes.</summary>
    public string? UrlOf(Breadcrumb? crumb) => crumb is null ? null : UrlOf(crumb.Url, crumb.UrlLocale);

    /// <summary>
    /// A URL of the site as a page in this request's locale links to it: with a host per locale, a path in another locale goes
    /// to that locale's origin; on every other site it is the path itself.
    /// </summary>
    public string? UrlOf(string? url, string? locale) => SeoRules.LinkTo(url, locale, Locale, Address);

    /// <summary>
    /// The image a link to the page shows, for <see cref="PageHead.Image"/>: a JPEG (or a PNG, when that is all the preset has) with
    /// the size it is rendered at and the asset's text alternative. Null for a source without a file, for a file the host doesn't
    /// transform (an SVG), and for a preset with neither format.
    /// </summary>
    /// <param name="source">The image: an <c>Asset&lt;Image&gt;</c> field of an entry that was read.</param>
    /// <param name="preset">The name of one of the model's image presets. Default: the whole image, at most 1200 pixels wide.</param>
    public ShareImage? ShareImageOf(IAssetReference? source, string? preset = null)
    {
        var services = HttpContext.RequestServices;
        return ImageRules.Share(source?.File, ImageRules.Named(services.GetRequiredService<SchemaRegistry>().Schema, preset), services.GetRequiredService<MediaOptions>().Widths);
    }

    /// <summary>The origin of the locale the page's content is in; null when none is configured.</summary>
    internal string? EntryOrigin => Address.OriginOf(Page?.Page.Locale ?? Locale);

    /// <summary>The head the page has in the end: the last <see cref="PageHead"/> rendered.</summary>
    internal PageHead? Head { get; set; }

    /// <summary>What the page's template adds to its structured data.</summary>
    internal Func<JsonLdContext, IEnumerable<JsonObject?>>? JsonLd { get; set; }

    /// <summary>What the page's component views add to its structured data, in the order they rendered.</summary>
    internal List<Func<JsonLdContext, IEnumerable<JsonObject?>>> ComponentJsonLd { get; } = [];

    /// <summary>What the page shows: a component with its parameters.</summary>
    internal (Type Component, IReadOnlyDictionary<string, object?> Parameters) Body { get; set; }

    /// <summary>
    /// Whether what is at a path depends on the host: the site was picked by the request (a host serving several sites), or each
    /// locale has a host of its own.
    /// </summary>
    internal bool VariesByHost => SitePerRequest || !Site.Scope.Site.PathsNameLocale;

    /// <summary>Whether the site was picked by the request (its host name or preview token) rather than by configuration.</summary>
    internal bool SitePerRequest { get; private set; }

    /// <summary>Whether the request came to a host name that isn't the site's, so nothing may keep what it gets.</summary>
    internal bool OffOrigin { get; set; }

    /// <summary>
    /// Whether the request carried a preview token in its cookies, valid or refused: such an answer is never public
    /// (<c>private, no-store</c> in a valid preview, at least <c>private, max-age=0</c> otherwise).
    /// </summary>
    internal bool PreviewPresented { get; set; }

    /// <summary>Whether the page said there is nothing to show (<c>NavigationManager.NotFound()</c>).</summary>
    internal bool NothingFound { get; set; }

    /// <summary>
    /// How an answer that names no <c>Cache-Control</c> of its own is cached; null for a page of the site, which its tags purge. A page
    /// of the app's own is <c>no-store</c>, and so is what is shown in its place.
    /// </summary>
    internal string? CacheControl { get; set; }

    /// <summary>Whether this request must never be read from or kept in the page cache (a form post's page).</summary>
    internal bool BypassCache { get; set; }

    /// <summary>The status the page is rendered with instead of 200 (a form post's 422, 429 or 503).</summary>
    internal int? AnswerStatus { get; set; }

    /// <summary>The path to render instead of the request's (a form post to <c>/__aronia/form</c> renders its page).</summary>
    internal string? RenderPath { get; set; }

    /// <summary>The locale to render instead of the host's, on a site where paths name none (a form post in preview).</summary>
    internal string? RenderLocale { get; set; }

    /// <summary>The page from the page cache that answered the request, or null.</summary>
    internal KeptPage? Kept { get; set; }

    /// <summary>Where the page this request renders goes in the page cache, if it may be kept; null when it isn't asked for.</summary>
    internal PageKeeping? Keeping { get; set; }

    /// <summary>The render of this request's page that others wait for, or null.</summary>
    internal PageRender? Render { get; set; }

    internal bool Opened => _site is not null;

    /// <summary>The locale the request named (its host's, or a preview's), which its reader reads in whatever the path says.</summary>
    internal string? RequestedLocale { get; set; }

    internal void Open(HttpContext context, SiteReader site, SiteAddress address, PreviewSession? preview, bool offOrigin, bool sitePerRequest = false)
    {
        _context = context;
        SitePerRequest = sitePerRequest;
        _site = site;
        _address = address;
        Preview = preview;
        OffOrigin = offOrigin;
        Indexable = address.Indexable && preview is null && !offOrigin;
    }

    /// <summary>The same request for another render, in services of its own.</summary>
    internal void Continue(SiteRequest earlier)
    {
        Open(earlier.HttpContext, earlier.Site, earlier.Address, earlier.Preview, earlier.OffOrigin, earlier.SitePerRequest);
        CacheControl = earlier.CacheControl;
        PreviewPresented = earlier.PreviewPresented;
        RenderPath = earlier.RenderPath;
        RenderLocale = earlier.RenderLocale;
        BypassCache = earlier.BypassCache;
        AnswerStatus = earlier.AnswerStatus;
        // A page that ends in another answer (NavigationManager.NotFound()) keeps the limits it set.
        Limit = earlier.Limit;
    }

    /// <summary>
    /// Limits how long any shared cache may keep this page (docs/spec/07-frontend.md#cache-limits): for a page that shows
    /// something no publish purges, such as a poll's numbers. The shortest limit set while the page renders wins, in any
    /// order; it shortens <see cref="RazorSiteOptions.CacheControl"/> and never lengthens it, and <c>private</c> and
    /// <c>no-store</c> win over it. It also holds for a redirect or a not-found the page ends in. Templates and component
    /// views call <see cref="SiteComponent.CacheAtMost"/>. In development the answer's <c>X-Aronia-Cache-Limit</c> names
    /// the limit and what set it.
    /// </summary>
    /// <param name="limit">Whole seconds count. Zero, a negative one and less than a second mean <c>no-store</c>.</param>
    /// <param name="by">What the development header names. Default: the calling file.</param>
    /// <exception cref="InvalidOperationException">In development, the response's headers are already written. Elsewhere that is logged.</exception>
    public void CacheAtMost(TimeSpan limit, [CallerFilePath] string? by = null)
    {
        var seconds = CacheLimitRules.Seconds(limit);
        if (Limit.Closed)
        {
            var services = HttpContext.RequestServices;
            if (services.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind == EnvironmentKind.Development)
            {
                throw new InvalidOperationException(
                    $"CacheAtMost({limit}) was called after the response headers were written, so it can't change them. Call it while the page renders: in OnInitialized or OnParametersSet.");
            }
            LateLimit(services.GetRequiredService<ILogger<SiteRequest>>(), limit);
            return;
        }
        Limit.Add(seconds, by is null || by.Length == 0 ? "the page" : Path.GetFileName(by.Replace('\\', '/')));
    }

    /// <summary>The limits set for this request's page.</summary>
    internal CacheLimit Limit { get; private set; } = new();

    [LoggerMessage(Level = LogLevel.Warning, Message = "CacheAtMost({Limit}) was called after the response headers were written, so the page is cached as they say.")]
    private static partial void LateLimit(ILogger logger, TimeSpan limit);

    private string AtEndpoint(string url) => PageEndpoint is null ? url : PageEndpoints.Append(url, PageEndpoint);

    private static SeoRules.PageUrls Urls(ResolvedPage page) => new(page.Page.Locale, page.Page.Url, page.Page.UrlLocale, page.Page.Alternates);

    private static InvalidOperationException Unopened() =>
        new("This isn't a request for a page of the site. An endpoint of the app's own renders one with a SitePageResult.");
}
