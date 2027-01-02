# Render a site with Razor

Register Aronia.Razor in the host, write page templates and component views, and add custom page endpoints.

> **At a glance**
>
> `Aronia.Razor` renders your site inside the CMS host from `App.razor` and templates that inherit `PageTemplate<T>`. Register it with `AddRazorSite<App>()` and map it with `MapAronia()`.
>
> - `MapAronia()` maps the site behind your own endpoints and static files, and `RequireHostName` restricts custom endpoints to one host ([Register the site in the host](/docs/how-to/razor-front-end#register-the-site-in-the-host)).
> - Place `<SiteHead />` and `<PageView />` in `App.razor` ([The catch-all page](/docs/how-to/razor-front-end#the-catch-all-page)), and serve feeds or fragments under a page with `MapPageEndpoint<TPage>` ([Page endpoints](/docs/how-to/razor-front-end#page-endpoints)).
> - [Templates](/docs/how-to/razor-front-end#templates) inherit `PageTemplate<T>` and [component views](/docs/how-to/razor-front-end#component-views) inherit `ComponentView<T>`. Build analyzers `ARN0034` and `ARN0035` check both at compile time.
> - Query content with `Site` ([Lists and menus](/docs/how-to/razor-front-end#lists-and-menus)). See the [Razor reference](/docs/ref/razor) for every query, projection, include, and component.
> - Verify `/sitemap.xml` and `/robots.txt` ([Check that it works](/docs/how-to/razor-front-end#check-that-it-works)). Set `Aronia:PageCache:Megabytes` to enable the host page cache ([Caching](/docs/topics/caching)).

`Aronia.Razor` renders your site inside the CMS host with static Razor components typed against your C# model. For how the pieces fit together, see [Razor sites](/docs/topics/razor). For every option, query method, and component, see [Razor reference](/docs/ref/razor).

You need an ASP.NET Core host with an Aronia content model. The project template includes one, along with tests.

## Set up a project

Scaffold a new project with `aronia new Example --frontend razor --yes`. Add `--starter blog` for a working blog you can inspect. Without the CLI installed, [Create a project](/docs/tutorial/create-a-project) shows the `dnx` command.

To add Razor rendering to an existing host, install the `Aronia.Razor` package and register the site with `AddRazorSite<App>()`:

```csharp
builder.AddAronia(cms => cms
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")!)
    .AddContentModel<SiteModel>()
    .AddSite<MainSite>()
    .AddAdmin()
    .AddRazorSite<App>(site => site.SiteName = "Example"));

var app = builder.Build();
app.MapStaticAssets();
app.MapAronia();
app.Run();
```

`App` is the site's root document, `App.razor`, shown under [The catch-all page](/docs/how-to/razor-front-end#the-catch-all-page). All `RazorSiteOptions` settings and defaults are listed in [Razor reference](/docs/ref/razor#razorsiteoptions).

## Register the site in the host

`AddRazorSite<App>(options => ...)` registers the site in the host's services. `MapAronia()` maps the site behind every other endpoint in the app. Your own endpoints and static files take precedence, and CMS paths such as `/admin`, `/api`, and `/mcp` are never routed as pages.

### Your own endpoints

An endpoint you map yourself answers on every hostname unless you restrict it. Use `RequireHostName` from `Aronia.AspNetCore` to bind it to one hostname:

```csharp
app.MapGet("/search", () => Results.Text("Search")).RequireHostName("www.example.com");
app.MapGet("/preview", () => Results.Text("Preview")).RequireHostName("www.example.no", 8443);
```

`RequireHostName` binds an endpoint to one host, and a later call replaces an earlier one. A hostname without a port matches any port. A hostname with a port matches that port, or the request scheme's default port (80 for HTTP, 443 for HTTPS) when the `Host` header omits a port. A match with a port takes precedence over the same hostname without a port.

IPv6 addresses keep their brackets (`[::1]`), and an internationalized name matches in either its Unicode or ASCII (`xn--...`) form. A request on another host falls through to the next matching endpoint, such as the site's page route. Use `RequireHostName` instead of ASP.NET Core's `RequireHost`, which throws on IPv6 hosts.

## The catch-all page

`App.razor` is the HTML document for every page. Place `<SiteHead />` in `<head>` instead of Blazor's `HeadOutlet`, and place `<PageView />` in `<body>` to render the page's template inside its layout:

```razor
@inject SiteRequest Request
<!DOCTYPE html>
<html lang="@Request.Locale">
<head>
    <meta charset="utf-8" />
    <link rel="stylesheet" href="@Assets["site.css"]" />
    <SiteHead />
</head>
<body>
    <PageView DefaultLayout="typeof(MainLayout)" />
</body>
</html>
```

A template can choose its own layout with `@layout`, like any Razor component. Templates without `@layout` use `DefaultLayout`.

Serve static files with `MapStaticAssets()`. `@Assets["site.css"]` then returns a root-relative fingerprinted URL, so links work for pages at any depth. If you use `UseStaticFiles()` instead, call it before an explicit `UseRouting()`. `UseStaticFiles()` skips requests that already matched an endpoint, and the site's catch-all endpoint matches every path.

`NotFoundTemplate` and `ErrorTemplate` define the site's 404 and error pages. Aronia discovers any component that inherits from either base class automatically. The host shows the error page outside development. Do not query content inside it, because a content read may be what failed. See [Razor reference](/docs/ref/razor#built-in-components) for both templates and the other built-in components.

### Page endpoints

A page endpoint serves sub-paths under every page of a given type, such as a feed, a calendar, JSON, or an HTML fragment loaded by a script.

```csharp
app.MapPageEndpoint<BlogIndex>("feed.xml", async (SitePage<BlogIndex> blog) =>
{
    var posts = await blog.Site.Query<Post>().OrderByDescending(p => p.PublishedOn).Take(20).ToListAsync();
    // … build the feed, with links from blog.Request.AbsoluteUrl(blog.Request.UrlOf(post))
    return Results.Text(xml, "application/rss+xml; charset=utf-8");
});
app.MapPageEndpoint<Home>("more", (string? after) => new SiteFragmentResult<MoreStories>(new { After = after }));
```

The handler is a minimal-API delegate that can bind `SitePage<TPage>`, which exposes `Entry`, `Resolved`, `Site`, `Request`, and `Name`. It responds to `GET` and `HEAD` requests at `{page}/{name}`, such as `/en/blog/feed.xml`, whenever no CMS page uses that path. A name with a dot cannot clash with a page slug, whereas a child page named `more` hides the `more` endpoint.

Page endpoints inherit the page's request context. Preview, visitor groups, hosts, redirects, members-only responses, and cache tags all follow the page. Return `SiteFragmentResult<TComponent>` to render a component without the document or layout, `SitePageResult<TComponent>` to render inside the site's document, or any other minimal-API result. A `404` without a body renders the site's 404 page. Both result types are described in [Razor reference](/docs/ref/razor#page-results).

Link to an endpoint with `Request.EndpointUrl("feed.xml")`. Use `Request.AbsoluteUrl(path)` for absolute URLs such as feed links. It uses the site's configured origin, or the request's address in development when no origin is set. Authorization attributes on the handler are refused because an endpoint shares its page's visibility. [Stega marks](/docs/topics/preview#stega-marks) are off in page endpoints so feeds and JSON stay clean, while `Edit(...)` still works in a fragment.

## Templates

A template renders pages of one content type. Inherit from `PageTemplate<T>` so Aronia discovers it automatically:

```razor
@inherits PageTemplate<BlogPost>
@attribute [Include(nameof(BlogPost.Author))]

<PageHead Title="@Entry.Heading" Description="@Entry.Summary" />
<article>
    <h1 @attributes="Edit(p => p.Heading)">@Entry.Heading@Hint(p => p.Heading)</h1>
    @if (Entry.Author?.Entry is { } author)
    {
        <p>By @author.Name</p>
    }
    <RichTextView Value="Entry.Body" Field="@nameof(BlogPost.Body)" />
    <ComponentList Items="Entry.Sections" Field="@nameof(BlogPost.Sections)" />
</article>
```

`Entry` is the page's entry, typed as your model record. `T` can also be an interface. For example, `PageTemplate<IPage>` renders every page type that has no template of its own.

A type uses its own template when one exists, or otherwise the template for its nearest interface or base type. Two templates for one type, or two templates for equally close base types, stop the host at startup. Add a template for the concrete type to settle the second case.

Template members such as `Site`, `Page`, `Request`, `UrlOf`, `Edit`, and `Hint` are listed in [Razor reference](/docs/ref/razor#sitecomponent-members). A layout inherits `LayoutComponentBase`, not `PageTemplate<T>`. Inject the request with `@inject SiteRequest Request` and use `Request.Site` to query content.

### Naming conventions

Name templates `{Type}Template.razor` and component views `{Type}View.razor`, such as `ArticleTemplate` and `QuoteView`, so the component class does not shadow your model type. When that name is already taken, pick another. For example, the blog starter names its `Page` template `StandardPage.razor`. Do not give model types names used by `Aronia.Razor`, such as `Picture`, `PageHead`, `RichTextView`, or `PageTemplate`.

### Compile-time view checks

`Aronia.Razor.Analyzers` warns when a page or component type has no template or view (`ARN0034`). The project template treats `ARN0034` as an error. Opt out with `[assembly: WithoutView(typeof(T))]` for a component rendered inside another view or a page type the site has no pages for. The analyzer also reports an error on invalid `[Include]` paths (`ARN0035`). The analyzer codes are listed in [Razor reference](/docs/ref/razor#build-diagnostics).

## Lists and menus

`Site` reads the site as the request's visitor sees it, or as its preview shows it. Everything it reads adds its cache tags to the page's `Cache-Tag` header, including missing lookups, so a publish purges every page that read it. [Razor reference](/docs/ref/razor#typed-queries) lists every `SiteReader` method, filter, sort, projection, include, and search option.

Build queries with LINQ-style methods and execute them with `ToListAsync()`, or `ToPageAsync()` for a page. This blog index reads 20 posts at a time with a cursor:

```razor
@inherits PageTemplate<BlogIndex>

<PageHead Canonical="@(string.IsNullOrEmpty(_after) ? null : $"?after={Uri.EscapeDataString(_after)}")" />
@foreach (var post in _posts.Items)
{
    <h2><a href="@UrlOf(post)">@post.Entry.Heading</a></h2>
}
@if (_posts.Next is { } next)
{
    <a href="?after=@next">Older posts</a>
}

@code {
    private EntryPage<Post> _posts = null!;
    private string? _after;

    protected override async Task OnInitializedAsync()
    {
        _after = Request.HttpContext.Request.Query["after"];
        _posts = await Site.Query<Post>()
            .Where("parent", Page!.Page.Id)
            .OrderByDescending(p => p.PublishedOn)
            .Take(20)
            .After(_after)
            .ToPageAsync();
    }
}
```

`Canonical` gives each older page its own canonical URL, so search engines don't treat it as a duplicate of the first. Use a cursor for "Older posts" paging, exports, and reading everything.

For numbered pages, combine `Skip`, `Take`, and `WithTotal`. Validate the page value before any read, and return 404 for a value that isn't a positive whole number without leading zeros, or for a page past the end:

```razor
<PageHead
    Canonical="@(_page == 1 ? null : $"?page={_page}")"
    Title="@(_page == 1 ? null : $"{Page!.Page.Title ?? Page!.Page.Id.ToString()}, page {_page}")" />
@foreach (var post in _posts.Items)
{
    <h2><a href="@UrlOf(post)">@post.Entry.Heading</a></h2>
}
@if (_pages > 1)
{
    <nav class="wrap pager" aria-label="Pages">
        @for (var n = 1; n <= _pages; n++)
        {
            if (n == _page)
            {
                <span aria-current="page">@n</span>
            }
            else
            {
                <a href="@(n == 1 ? Request.UrlOf(Page!.Page) : $"{Request.UrlOf(Page!.Page)}?page={n}")">@n</a>
            }
        }
    </nav>
}

@code {
    private const int Size = 20;
    private EntryPage<Post> _posts = null!;
    private int _page = 1;
    private int _pages = 1;

    protected override async Task OnInitializedAsync()
    {
        var raw = Request.HttpContext.Request.Query["page"].FirstOrDefault() ?? "1";
        if (raw.Length is < 1 or > 5 || raw[0] is < '1' or > '9' || raw.Any(c => c is < '0' or > '9')
            || !int.TryParse(raw, out _page) || (_page - 1) * Size > 10_000)
        {
            NavigationManager.NotFound();
            return;
        }
        _posts = await Site.Query<Post>()
            .Where("parent", Page!.Page.Id)
            .OrderByDescending(p => p.PublishedOn)
            .Skip((_page - 1) * Size)
            .Take(Size)
            .WithTotal()
            .ToPageAsync();
        _pages = Math.Max(1, ((_posts.Total ?? 0) + Size - 1) / Size);
        if (_page > 1 && _posts.Items.Count == 0)
        {
            NavigationManager.NotFound();
        }
    }
}
```

The blog starter's `PostPages.razor`, `AroniaStarter.Cms/Paging.cs`, and `web-shared/src/paging.ts` implement these rules, including a pager shortened with `…` and `aria-current="page"` on the current page.

For a menu, footer, or settings block, start the independent reads together and await them once:

```razor
@code {
    private SiteSettings? _settings;
    private Menu? _main, _footer;

    protected override async Task OnInitializedAsync()
    {
        var settings = Request.Site.SingletonAsync<SiteSettings>();
        var main = Request.Site.SingletonAsync<Menu>("main");
        var footer = Request.Site.SingletonAsync<Menu>("footer");
        await Task.WhenAll(settings, main, footer);
        (_settings, _main, _footer) = ((await settings)?.Entry, (await main)?.Entry, (await footer)?.Entry);
    }
}
```

Await every read you start. The page's cache tags are the same whichever read finishes first.

For search, use `Site.Search<T>(text)` with `.AsYouType()`, `.WithSnippets()`, and `Take`. For hierarchical navigation, use `TreeAsync()`. Both are described in [Razor reference](/docs/ref/razor#search).

## Component views

A component view renders one component type wherever `<ComponentList>`, `<ComponentItem>`, or `<RichTextView>` encounters it. Inherit from `ComponentView<T>`:

```razor
@inherits ComponentView<Quote>

<blockquote id="@Key">
    <p @attributes="Edit(q => q.Text)">@Value.Text@Hint(q => q.Text)</p>
    <cite>@Value.Source</cite>
</blockquote>
```

`Value` holds the component's fields, and `Key` holds its stable identifier, which you can use as an HTML `id`. If a component in a list has no view, Aronia omits it and logs a warning.

A view can add nodes to the page's structured data by overriding `JsonLd(JsonLdContext context)`:

```razor
@using System.Text.Json.Nodes

@code {
    protected override IEnumerable<JsonObject?> JsonLd(JsonLdContext context) =>
    [
        new() { ["@type"] = "Quotation", ["text"] = Value.Text },
    ];
}
```

Its nodes come after the template's, in document order, and never become the page's main entity. A view that isn't rendered adds nothing. The graph's rules are in [Razor reference](/docs/ref/razor#built-in-components).

A package can register component views from its own builder method with `cms.AddComponentViews(assembly)`. The site needs no extra registration, and a site view for the same model type overrides a package view. Two views for one type, whether both are in the site or in two packages without a site override, stop the host at startup. Any page template in a package assembly also stops the host at startup.

`<RichTextView>` also takes `<Node>` to render a kind of block another way and `<Mark>` to render a kind of mark. Both examples are in [Razor reference](/docs/ref/razor#built-in-components).

## Several sites

`AddRazorSite<App>()` serves every site registered on the host. Set `options.Site` to render one site ID on a multi-site host. Without it, the request hostname selects the site by its origin or alias, previews use the token's site, and multi-site hosts send `Vary: Host`. Templates read the active site from `SiteRequest.Site.Scope.Site.Id`.

A host with several sites needs origins for each site, or an alias. See [Sites](/docs/topics/sites) and [Add a second site](/docs/how-to/add-a-site) for the model, the configuration keys, and the preview origins. `RequireHostName` restricts your own endpoints to one host when several sites share the host.

## Check that it works

Start the project with `dotnet aronia dev` and open the site at `http://localhost:5180`. Open the admin at `http://localhost:5180/admin` and edit a page in preview. The preview badge and click-to-edit work without extra configuration.

Check these addresses:

- A page with a template renders its template in `App.razor`'s layout.
- A path with no page renders the 404 page (`NotFoundTemplate`).
- `/sitemap.xml` and `/robots.txt` are served by the site.
- A page endpoint answers below its page's path, such as `/en/blog/feed.xml`.

To test a site against a real host and database, see [Test your site](/docs/how-to/testing). For editor-built forms, see [Add a contact form](/docs/how-to/contact-form). For caching in the host and at a CDN, see [Caching](/docs/topics/caching).

### Sitemap and robots.txt

The site serves its own `/sitemap.xml` and `/robots.txt`. Your own endpoint or static file at the same address takes precedence.

`sitemap.xml` lists every published page anyone can see, along with its alternate locales and last-modified timestamp. Sites with a host per locale list only the request host's locale. Other sites list every locale. The sitemap excludes pages named by `HiddenFromSearch` and includes the routes' cache tags so a publish purges it.

A sitemap holds at most 50,000 URLs, matching the sitemaps.org limit. Larger sites log a warning and should map a custom sitemap index at `/sitemap.xml`.

`robots.txt` allows all crawlers and names the sitemap when the site is indexable, and disallows all crawlers otherwise. `Aronia:Sites:{site}:Indexable` controls indexability and defaults to production only (see [Deploy](/docs/how-to/deploy)). When a site is not indexable, `sitemap.xml` includes `X-Robots-Tag: noindex`.

Source: https://getaronia.com/docs/how-to/razor-front-end
