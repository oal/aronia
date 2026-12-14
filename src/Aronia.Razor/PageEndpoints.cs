using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Reading;

namespace Aronia.Razor;

/// <summary>
/// The page endpoints the app mapped (docs/spec/07-frontend.md#page-endpoints): by name, the page types that answer it and how.
/// Asked only where no page is at a path, so a page always comes before its parent's endpoint of that name.
/// </summary>
internal sealed class PageEndpoints
{
    internal sealed record Mapped(Type PageType, string Name, RequestDelegate Handler);

    private ImmutableDictionary<string, ImmutableList<Mapped>> _byName = ImmutableDictionary.Create<string, ImmutableList<Mapped>>(StringComparer.Ordinal);

    private readonly Lock _lock = new();

    public void Add(Mapped endpoint)
    {
        lock (_lock)
        {
            var existing = _byName.GetValueOrDefault(endpoint.Name, []);
            if (existing.Any(e => e.PageType == endpoint.PageType))
            {
                throw new InvalidOperationException($"Aronia: the page endpoint '{endpoint.Name}' of {endpoint.PageType.Name} is mapped twice.");
            }
            _byName = _byName.SetItem(endpoint.Name, existing.Add(endpoint));
        }
    }

    /// <summary>
    /// The page's path and the endpoint's name, when the path's last segment names one: <c>/en/blog/feed.xml</c> is
    /// <c>feed.xml</c> of <c>/en/blog</c>, and <c>/feed.xml</c> of <c>/</c>. A path that ends with a slash names none.
    /// </summary>
    public (string Parent, string Name)? Split(string path)
    {
        var at = path.LastIndexOf('/');
        if (at < 0 || at == path.Length - 1)
        {
            return null;
        }
        var name = path[(at + 1)..];
        return _byName.ContainsKey(name) ? (at == 0 ? "/" : path[..at], name) : null;
    }

    /// <summary>The endpoint a page of this type answers by that name: one mapped for the type itself, else the first mapped for a type it is.</summary>
    public Mapped? Find(Type page, string name) =>
        _byName.GetValueOrDefault(name) is not { } mapped ? null
            : mapped.FirstOrDefault(e => e.PageType == page) ?? mapped.FirstOrDefault(e => e.PageType.IsAssignableFrom(page));

    /// <summary>Whether a name is one path segment as it is written in a URL: letters, digits, <c>-</c>, <c>.</c>, <c>_</c> and <c>~</c>.</summary>
    public static bool IsName(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.' or '_' or '~');

    /// <summary>A page's URL (a path or an absolute URL, with a query or not) with an endpoint's name after its path.</summary>
    public static string Append(string url, string name)
    {
        var end = url.IndexOfAny(['?', '#']);
        var path = end < 0 ? url : url[..end];
        return (path.EndsWith('/') ? path : path + "/") + name + (end < 0 ? "" : url[end..]);
    }
}

/// <summary>
/// The page a page endpoint answers for, bound as a parameter of its handler: <c>(SitePage&lt;Blog&gt; blog) =&gt; …</c>
/// (docs/spec/07-frontend.md#page-endpoints).
/// </summary>
/// <typeparam name="TPage">The page type the endpoint is mapped for, or an interface its page types have.</typeparam>
public sealed class SitePage<TPage> where TPage : IPage
{
    private SitePage(TPage entry, SiteRequest request)
    {
        Entry = entry;
        Request = request;
    }

    /// <summary>The page's entry, with the includes its template declares.</summary>
    public TPage Entry { get; }

    /// <summary>The page with what the system knows about it: its id, title, URL and breadcrumbs.</summary>
    public ResolvedPage Resolved => Request.Page!;

    /// <summary>The request, with how to link (<see cref="SiteRequest.UrlOf(string?, string?)"/>, <see cref="SiteRequest.AbsoluteUrl"/>).</summary>
    public SiteRequest Request { get; }

    /// <summary>Reads the site as the page's template does; what it reads adds its cache tags to the response's.</summary>
    public SiteReader Site => Request.Site;

    /// <summary>The endpoint's name: <c>feed.xml</c>.</summary>
    public string Name => Request.PageEndpoint!;

    /// <summary>How minimal APIs bind it: from the request a page endpoint answers.</summary>
    public static ValueTask<SitePage<TPage>?> BindAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.RequestServices.GetRequiredService<SiteRequest>();
        return request is { PageEndpoint: not null, Page.Page.Entry: TPage entry } ? ValueTask.FromResult<SitePage<TPage>?>(new SitePage<TPage>(entry, request))
            : throw new InvalidOperationException($"SitePage<{typeof(TPage).Name}> is a parameter of a page endpoint's handler (MapPageEndpoint<{typeof(TPage).Name}>), for a page of that type.");
    }
}

/// <summary>Maps page endpoints.</summary>
public static class PageEndpointExtensions
{
    /// <summary>
    /// Answers <c>{page}/{name}</c> for every page of <typeparamref name="TPage"/>, where no page of its own is at that path
    /// (docs/spec/07-frontend.md#page-endpoints): a feed (<c>feed.xml</c>), a calendar (<c>events.ics</c>), JSON, a fragment a
    /// script loads (<see cref="SiteFragmentResult{TComponent}"/>) or a page in the site's document (<see cref="SitePageResult{TComponent}"/>).
    /// The handler is a minimal API's: it takes a <see cref="SitePage{TPage}"/>, the query and services, and returns what an
    /// endpoint does. It answers <c>GET</c> and <c>HEAD</c>, after preview, visibility and redirects as the page's own path does,
    /// and the response carries the cache tags of what the page and the handler read.
    /// </summary>
    /// <typeparam name="TPage">The page type, or an interface page types have; one mapped for a type itself comes before one for an interface.</typeparam>
    /// <param name="endpoints">The app. A route group's prefix and conventions (<c>RequireAuthorization</c>, filters) don't apply to a page endpoint.</param>
    /// <param name="name">
    /// The last segment of the path: letters, digits, <c>-</c>, <c>.</c>, <c>_</c> and <c>~</c>. A slug never has a dot, so a name with one
    /// (<c>feed.xml</c>) is never a child page's path; a child page at a name without one (<c>more</c>) hides the endpoint.
    /// </param>
    /// <param name="handler">What answers.</param>
    [RequiresUnreferencedCode("A page endpoint's handler is bound as a minimal API's is, by reflection.")]
    [RequiresDynamicCode("A page endpoint's handler is bound as a minimal API's is, by generated code.")]
    public static IEndpointRouteBuilder MapPageEndpoint<TPage>(this IEndpointRouteBuilder endpoints, string name, Delegate handler) where TPage : IPage
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(handler);
        if (!PageEndpoints.IsName(name))
        {
            throw new ArgumentException($"'{name}' isn't a page endpoint's name: one path segment of letters, digits, '-', '.', '_' and '~'.", nameof(name));
        }
        // It runs inside the site's catch-all endpoint: a group's prefix and conventions, and the handler's attributes, don't apply.
        if (handler.Method.GetCustomAttributes(inherit: true).Any(a => a is IAuthorizeData or IAllowAnonymous))
        {
            throw new InvalidOperationException($"Aronia: the page endpoint '{name}' is as visible as its page (docs/spec/07-frontend.md#page-endpoints); authorization attributes on its handler don't apply.");
        }
        var mapped = endpoints.ServiceProvider.GetService<PageEndpoints>()
            ?? throw new InvalidOperationException("Aronia: MapPageEndpoint is for a site the host renders; call AddRazorSite first.");
        var factory = RequestDelegateFactory.Create(handler, new RequestDelegateFactoryOptions
        {
            ServiceProvider = endpoints.ServiceProvider,
            RouteParameterNames = [],
            // GET and HEAD have no body to bind a parameter from.
            DisableInferBodyFromParameters = true,
        });
        mapped.Add(new PageEndpoints.Mapped(typeof(TPage), name, factory.RequestDelegate));
        return endpoints;
    }
}
