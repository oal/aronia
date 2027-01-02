# Razor

Options, SiteReader queries, built-in components, page results, and build diagnostics for Aronia.Razor.

> **At a glance**
>
> API reference for `Aronia.Razor` site options, `SiteReader` queries, built-in components, page results, forms, and compiler diagnostics.
>
> - [`RazorSiteOptions`](/docs/ref/razor#razorsiteoptions) configures the site ID, visitor groups, search hiding, security headers, `PageTimeout` (10 seconds), and `Culture`.
> - Templates and component views expose `Site`, `Page`, `Request`, `UrlOf`, `Edit`, and `Hint` ([SiteComponent members](/docs/ref/razor#sitecomponent-members)).
> - [Typed queries](/docs/ref/razor#typed-queries) covers `SiteReader` methods, filters, sorting, cursors, limits, [projections](/docs/ref/razor#projections), [search](/docs/ref/razor#search), [tree](/docs/ref/razor#tree), [includes](/docs/ref/razor#includes), and [parallel reads](/docs/ref/razor#reading-several-things-at-once).
> - [Built-in components](/docs/ref/razor#built-in-components) covers `SiteHead`, `PageView`, `PageHead`, `RichTextView`, `ComponentList`, `ComponentItem`, `Picture`, `SiteStatistics`, `SearchStatistics`, and [share images](/docs/ref/razor#share-images).
> - [Page results](/docs/ref/razor#page-results) and [Forms](/docs/ref/razor#forms) cover `SitePageResult<TComponent>`, `SiteFragmentResult<TComponent>`, and `AntiforgeryToken`. [Build diagnostics](/docs/ref/razor#build-diagnostics) covers `ARN0034`, `ARN0035`, and `ARN0038`.

`Aronia.Razor` renders a site inside the CMS host. For setup steps, see [Render a site with Razor](/docs/how-to/razor-front-end). For the architecture, see [Razor sites](/docs/topics/razor).

## `RazorSiteOptions`

`AddRazorSite<App>(options => ...)` configures the site:

| Option | Default | What it does |
| --- | --- | --- |
| `Assemblies` | The assembly of `App` | Assemblies scanned for templates and component views. Add an assembly to load views from a library. Register package component views separately with `AddComponentViews`. |
| `Site` | none | Site ID to render on a multi-site host. Without it, the request hostname selects a site (by origin or alias), previews use the token's site, and multi-site hosts send `Vary: Host`. Templates read the active site from `SiteRequest.Site.Scope.Site.Id`. See [Sites](/docs/topics/sites). |
| `VisitorGroups` | none | Callback taking `HttpContext` and returning the visibility groups a visitor signed in with ASP.NET Core can read. Return `null` for an anonymous visitor, or an empty list for one in no group. Responses for signed-in visitors are never stored by a shared cache. See [visitor visibility](/docs/topics/security). |
| `VisitorScheme` | none | Authentication scheme visitors sign in with. A restricted page a visitor cannot access responds with its challenge (when signed out) or forbid (when not in an allowed group). Without it, the host returns a plain `401` or `403`. |
| `OnRestricted` | none | Handles restricted pages directly for a custom "sign in to read this" page, given `ResolvedRestricted` (`SignedIn`, `Visibility`). The response is `private, no-store` unless you set a `private` header of your own. It is never public. |
| `HiddenFromSearch` | none | Callback taking `(SiteReader, CancellationToken)` and returning entry IDs hidden from search engines, omitted from `sitemap.xml`. Called once per locale. Also add `<PageHead NoIndex>` on those pages. |
| `SiteName` | none | The site's name in the pages' structured data, including the root breadcrumb, and as `og:site_name`. |
| `Organization` | none | Publisher of the site, as a schema.org `Organization` `JsonObject`, in structured data. String `url`, `logo` and `image` values are made absolute on the page's origin. |
| `DefaultShareImage` | none | Site-wide share image (`ShareImage`) used by `<PageHead>` when the page has no `Image`. |
| `StructuredData` | `true` | Whether pages include a JSON-LD graph. Set to `false` if the site writes its own. |
| `CacheControl` | `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60` | `Cache-Control` for tagged public pages, redirects, 404s, and 410s. Untagged responses get `no-store`. Shorten `s-maxage` when no webhook purges the CDN. Preview and visitor pages are never public, even if a page or endpoint sets a public header. |
| `ContentSecurity` | none | Allowed external sources sent as `Content-Security-Policy`. Pass `new() { Scripts = ["https://plausible.io"] }` or `new()` to allow only the site. Also supports `Styles`, `Images`, `Media`, `Fonts`, `Connect`, `Frames`, and `Forms`. The starter sets this. See [the site's own headers](/docs/how-to/cms-hostname#the-site-s-own-headers). |
| `FrameAncestors` | `[]` | Origins allowed to embed the site in a frame alongside the site itself, such as `["https://partner.example.com"]`. |
| `SecurePreviewCookies` | `true` | Marks preview cookies `Secure`, which the admin preview on another origin requires. Browsers treat `http://localhost` as secure. Set `false` only for a development host on plain HTTP under another hostname. |
| `PageTimeout` | 10 seconds | Maximum total time for a page view across template, layout, component, and search reads. Exceeding it returns the error page with `503`, `Retry-After: 1`, `Cache-Control: no-store`, and security headers, logging `Aronia.Reading.PageTimeoutException` even if caught. Pass `TimeSpan.Zero` to disable. Preview routes, sitemaps, `robots.txt`, and statistics are exempt. Pass `SiteRequest.CancellationToken` to custom reads. |
| `Culture` | The culture named as the locale (`CultureOf`) | Callback taking `SiteRequest` and returning the `CultureInfo?` used to render a page. Returning `null` keeps the current culture. Setting the option to `null` keeps the current culture for every page. |

`PageTimeoutException` derives from `TimeoutException`, so Blazor does not treat it as component cancellation. Disconnected visitors are never logged as failed pages, even at the timeout boundary.

Requests with a preview cookie bypass the page cache and are never cached publicly (`private, no-store` for valid previews, at least `private, max-age=0` otherwise). `SiteRequest.CancellationToken` cancels cooperatively when the timeout expires or the visitor disconnects. A raw Npgsql read may outlive the limit, while the page response itself remains bounded.

## SiteComponent members

Templates, component views, and any component with `@inherits SiteComponent` get these members:

| Member | What it is |
| --- | --- |
| `Site` | The `SiteReader` for the request. See [Typed queries](/docs/ref/razor#typed-queries). |
| `Page` | The resolved page, with `Page` (the entry read, including `Id`, `Title`, and `Url`), `Path`, `Locale`, `Breadcrumbs`, and canonical path (`Canonical` and `CanonicalLocale`). Null on a not-found or error page. Use `Request.CanonicalUrl` or `Request.OwnCanonicalUrl` for the URL. |
| `Request` | The `SiteRequest`, providing `Locale`, `Culture`, `Preview` session, `Address`, `HttpContext`, `CanonicalUrl`, `Alternates()`, `EndpointUrl(name)`, and `AbsoluteUrl(url)`. |
| `UrlOf(...)` | Returns the URL of a `Ref<T>`, `Link`, `EntryRead<T>`, or breadcrumb. Returns `null` when the target has no page. |
| `Edit(...)` | Returns attributes that open a field in the admin preview. Returns `null` outside preview. See [Live preview](/docs/topics/preview). |
| `Hint(...)` | Returns a placeholder hint for an empty field in preview. Call `@Hint(a => a.Heading)` on a page, `@Hint(b => b.Text)` in a component view, or `@Hint(entry, a => a.Heading)` for an entry in a listing. Returns `null` outside preview or when the field has no hint. See [Placeholders in empty fields](/docs/how-to/field-placeholders#show-placeholders-on-the-previewed-page). |

A layout (`LayoutComponentBase`) is not a `SiteComponent`. Inject `SiteRequest` with `@inject SiteRequest Request` and read through `Request.Site`.

## Typed queries

`Site` reads the site as the request's visitor sees it, or as the preview shows it. Every read adds its [cache tags](/docs/ref/cache-headers) to the page's `Cache-Tag` header, including missing items that might be published later. Within the 200-tag budget (`Aronia:Cache:MaxTags`), a publish purges only the pages that read the changed content. Over that budget, the header collapses to the site's `s:` and `x:` catch-all tags, and a publish purges the whole site.

| Method | What it reads |
| --- | --- |
| `Query<T>()` | A list of entries of a type, or of every type implementing an interface, with the [Query API](/docs/ref/query-api)'s filters, sorts, and limits. |
| `EntryAsync<T>(id, include)` | One entry by ID, or `null`. A live entry the visitor cannot access throws `ProblemException` with reason `restricted`. |
| `EntriesAsync<T>(ids, include)` | Entries by ID in the order given, omitting any that are not live or readable. Duplicate IDs return once, and the 500 limit counts distinct IDs. Passing more than 500 distinct IDs throws a `usage` problem. Reads run in chunks of 100. |
| `SingletonAsync<T>(key, include)` | The site's singleton of a type, or by key for a keyed singleton (such as `SingletonAsync<Menu>("main")`). Throws `InvalidOperationException` if the type is not a singleton. |
| `Search<T>(text)` | A [full-text search](/docs/topics/search) in the page's locale, best match first. |
| `TreeAsync(root, depth, limit, after)` | Pages in editor order, depth first, for tree-based navigation. |
| `ResolveAsync(path)` | Resolves a path to `ResolvedPage`, `ResolvedRedirect`, `ResolvedGone` (a manual redirect with status `410`), `ResolvedNothing`, or `ResolvedRestricted`. The site resolves the request's own path automatically. Use this for other paths. |

Entries return as `EntryRead<T>`, with the record in `Entry` and system metadata in `Id`, `Type`, `Locale`, `RequestedLocale`, `Title`, `Url`, `UrlLocale`, `Alternates`, `PublishedAt`, `FirstPublishedAt`, `UpdatedAt`, and `Document`.

`Query<T>()` builds like LINQ and executes with `ToListAsync()`, or `ToPageAsync()` for a paged result.

### Filters and sorting

Filters require every condition to hold. `.Where(p => p.Field, value)` checks equality. `.Where(p => p.PublishedOn, Is.AtLeast, from)` accepts `Is.EqualTo`, `NotEqualTo`, `GreaterThan`, `AtLeast`, `LessThan`, `AtMost`, `StartingWith`, or `ContainingText`. `StartingWith` and `ContainingText` ignore case and Unicode composition, while `EqualTo` stays exact.

Use `.WhereIn(p => p.Field, values)` for up to 100 values, `.WhereContains(p => p.Tags, tag)` to match entries whose list holds every given value, and `.WhereExists(p => p.Image)` to match entries with a value (pass `false` for those without).

System fields are named by key. `.Where("parent", id)` finds a page's children, `.Where("ancestor", id)` finds every page below it at any depth, and `.Where("publishedAt", Is.AtLeast, from)` compares a date. `.WhereIn("id", ids)` and `.WhereIn("parent", ids)` filter on IDs. `.WhereIn("type", ...)` and `.WhereIn("locale", ...)` filter on names.

Sort with `OrderBy` and `OrderByDescending`, passing a lambda or a system field (`publishedAt`, `updatedAt`, `createdAt`, `firstPublishedAt`, `title`). Titles and `[Sortable]` text fields follow the language's alphabet, as in the Query API. Up to four calls break ties. Without a sort, the newest published entries come first.

### Paging

`Take(n)` reads 1 to 500 entries (50 by default). `Skip(n)` skips the first `n` matches, up to `Aronia:Query:MaxOffset` (10,000 by default), and cannot be combined with `.After(cursor)`.

`ToPageAsync()` returns an `EntryPage<T>` whose `Next` is a query-string-safe cursor for the next page (or `null` on the last). Pass `Next` to `.After(cursor)` to resume from that point. `.WithTotal()` populates `EntryPage<T>.Total` with the total match count at the cost of one extra query, ignoring `Skip`.

For numbered pages, combine `Skip`, `Take`, and `WithTotal`. Validate the page value before any read, and return `404` for a value that is not a positive whole number without leading zeros, or for a page past the end. See [Render a site with Razor](/docs/how-to/razor-front-end#lists-and-menus) for cursor and numbered-page examples.

### Counting by a field

`.CountByAsync(p => p.Tags)` counts how many matching entries have each value of a `[Filterable]` reference, list, enum, or boolean, largest first. It returns `Items` with `Value` (a reference includes `Title` and `Url`) and `Count`, plus `More` when values were omitted. Pass a `limit` (1 to 500, default 50) to cap how many values return. Active filters apply, while sort, `Take`, `Skip`, `After`, and `Include` are ignored.

### Reading several things at once

Independent reads can run in parallel. A layout that displays settings and two menus can start all three reads and await them together:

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

Await every read you start. The page's cache tags are the same regardless of completion order.

## Projections

`.Select(...)` reads only the fields the selector uses and returns `EntryValue<TResult>`. Each item has the projected `Value`, the cut `Document`, and metadata (`Id`, `Type`, `Title`, `Url`, `UrlLocale`, `Alternates`, `Locale`, `RequestedLocale`, `PublishedAt`, `FirstPublishedAt`, `UpdatedAt`). `ToPageAsync()` returns `EntryValuePage<TResult>` with `Items`, `Next`, and `Total`. A bare member selector (`Select(p => p.Summary)`) works too.

```csharp
var cards = await Site.Query<Post>()
    .Where("parent", Page!.Page.Id)
    .OrderByDescending(p => p.PublishedOn)
    .Select(p => new { p.Heading, p.Summary, Author = p.Author.Entry!.Name })
    .Take(10)
    .ToListAsync();

foreach (var card in cards)
{
    Console.WriteLine($"{card.Value.Heading} by {card.Value.Author}");
}
```

`Select` can come before or after `Where`, `OrderBy`, `Take`, `Skip`, `Include`, `After`, and `WithTotal`. Filters and sorts may name fields the selector does not return, because the engine filters and sorts on the stored document.

A selector can follow references through `Entry` (`p.Author.Entry!.Name` reads `author{name}`), plain objects, components, and lists. It can also call methods on field values such as `p.Body.ToPlainText()`. A reference stays a stub unless the selector reads through `Entry` or the query adds it with `Include`. `Include("Author")` adds the whole reference even when the selector does not name it, while `Value` contains only what the selector returns.

Selectors can chain LINQ operators that keep or return entries (`Where`, `OrderBy`, `Select`, `SelectMany`, `First`, `ToList`, and their variants), as well as scalar operations and aggregates (`Any`, `All`, `Count`, `LongCount`, `Sum`, `Min`, `Max`, `Average`, `Contains`, `SequenceEqual`).

Operators that regroup or combine collections of entries are refused. This includes `GroupBy`, `ToDictionary`, `ToLookup`, `Aggregate`, `Concat`, `Union`, `Intersect`, `Except` (and their `By` forms), `Join`, `GroupJoin`, `Zip`, `Chunk`, and similar operators.

The query throws an `ArgumentException` naming the member, method, or path if a selector does any of the following:

- Returns or passes the entry itself.
- Calls a method on the entry, a reference, or a component.
- Passes an entry, reference, component, or a collection or container of them to a helper.
- Coalesces or switches on one.

A computed property returns its stored published value, matching REST and GraphQL. Under a pending schema plan that has not stored a new computed property yet, its getter runs on the fields the reader can see. A computed value can declare [a `[Visibility]` of its own](/docs/topics/visibility). A visitor it does not admit gets `null` or an empty list, including when reading the entry whole.

> **Warning: Computed values do not inherit source visibility**
>
> Computed values are public stored fields unless you give them a `[Visibility]` of their own, so they are not restricted by the visibility of the fields they derive from. Give a computed value its own `[Visibility]` if it derives from restricted fields, or narrow the entry's visibility.

When a selector reads a subset of fields, the host parses only the selected fields and the type's computed values, and cuts the returned `Document` to the selection. A field the reader is not admitted to is never read or included in the model or `Document`.

A filter or sort the engine would refuse, such as on a field without `[Filterable]` or `[Sortable]` or on a misspelled system field, fails the build (`ARN0038`) instead of failing on every read.

## Search

`Search<T>(text)` takes web-search syntax (words, `"phrases"`, `or`, `-word`). Chain `.AsYouType()` to match the last word by prefix unless it ends in a space, and `.WithSnippets()` to populate each hit's `Snippet` (`Matches` and `Section`, the heading above the first match).

Page hits with `Take` (1 to 50, default 20), `Skip`, `After`, `WithTotal`, and `ToPageAsync()`. `Skip(n)` cannot be combined with `After`. `.WithTotal()` fills `Total` and `TotalKind` (`SearchTotalKind`). Search accepts `.Where(...)`, `.WhereIn(...)`, `.WhereContains(...)`, `.WhereExists(...)`, and `.Include(...)`. Filters run before ranking, so excluded entries do not crowd out matches.

```csharp
var hits = await Site.Search<DocPage>(q).AsYouType().WithSnippets().Take(8).ToListAsync();
```

A results list rarely needs the full document. Add `.Select(...)` to load only the displayed fields:

```csharp
var hits = await Site.Search<DocPage>(q)
    .Select(p => p.Summary)
    .WithSnippets()
    .Take(8)
    .ToListAsync();
```

Each hit carries the projected value in `Entry.Value` alongside `Entry.Title`, `Entry.Url`, and the snippet. Matching, ranking, and snippets still run against all searchable text.

## Tree

`TreeAsync()` reads from the site's root page down across every level, returning up to 50 pages by default (`limit`, up to 500). `TreeAsync(root: id, depth: 1)` reads a page and its children. Pages that are not live in the locale are omitted along with their descendants.

Each `TreeItem` has `Id`, `Type`, `Title`, `Url`, `UrlLocale`, `ParentId`, `Depth`, and `HasChildren`. Pass `TreePage.Next` as `after` to read the next page. For a menu chosen by editors, read a `Menu` singleton instead. For a listing by date, use a query.

## Includes

A reference holds the referenced entry's ID, title, and URL. To read its fields through `Ref<T>.Entry`, declare `[Include(nameof(BlogPost.Author))]` on the template, or on a component view for a reference inside its component. Each further name goes one level deeper (`[Include("Author", "Company")]`), through plain objects and components, up to three references deep. Without an include, `Entry` throws a `NotIncludedException` naming the missing include, preventing accidental N+1 reads.

Queries and reads pass includes as arguments, such as `Site.Query<Post>().Include("Author")` or `Site.EntryAsync<Post>(id, ["Author.Company"])`. A path into a component reads that component whole and expands the named reference inside it.

## Built-in components

| Component | What it does |
| --- | --- |
| `<SiteHead />` | Goes in `App.razor`'s `<head>`. Renders `<PageHead>` output, Blazor's `PageTitle` and `HeadContent`, and structured data. |
| `<PageView DefaultLayout="..." />` | Goes in `App.razor`'s `<body>`. Renders the page's template (or the 404, error, or app page) in its layout, and the preview overlay when in preview. |
| `<PageHead Title Description Canonical NoIndex XDefault Image Type ShareTitle>` | Sets the page's title, description, canonical URL, `hreflang` alternates, [share image](/docs/ref/razor#share-images) (`Image`), `Type` (default `website`), `ShareTitle` (`og:title` override), and `noindex`. Previews, non-production environments, off-origin hosts, and all 4xx and 5xx statuses get `noindex` automatically. The last `<PageHead>` rendered wins. |
| `<RichTextView Value Field Class>` | Renders a rich-text field as HTML, with embedded components rendered by their views. `<Node>` overrides a block type, and `<Mark>` overrides a mark. A link mark exposes `Href`, `Title`, and `NewTab`. |
| `<ComponentList Items Field>`, `<ComponentItem Value Field>` | Renders a component field's items (or single component) with their views. `Field` enables visual editing on the page. |
| `<Picture Source Preset Sizes Alt Priority Class>` | Renders an image as a responsive `<picture>` in the model's formats and the host's widths, with size, alt text, and focal point. An SVG renders as an `<img>`. Extra attributes pass through to the element. |
| `<SiteStatistics />` | Placed at the end of `<body>` in `App.razor`. Records page views and 404s on hosts with [statistics](/docs/how-to/statistics) enabled. |
| `<SearchStatistics Term Locale Results>` | Wraps search results, with `data-aronia-entry` on each item. Records the search term, result count, and clicked result. |

On `<PageHead>`, `Canonical` replaces the page's own URL. A query string such as `?after=...` or `?page=2` appends to the page's path, and a path or full URL works too. Child content adds extra tags such as other Open Graph tags or a feed link.

`<Node>` overrides block rendering, such as highlighting code blocks with a custom `CodeBlockView` component:

```razor
<RichTextView Value="Entry.Body" Field="@nameof(DocPage.Body)">
    <Node Context="node">
        @if (node.Type == "codeBlock")
        {
            <CodeBlockView Code="@node.PlainText" Language="@node.Language" />
        }
        else
        {
            @node.Default
        }
    </Node>
</RichTextView>
```

`<Mark>` overrides mark rendering. A link mark has `Type`, `Href`, `Title`, `NewTab`, `Content`, and `Default`. `Href` is `null` when the link's target has no page or its URL is not safe, in which case it renders as plain text:

```razor
<RichTextView Value="Entry.Body" Field="@nameof(DocPage.Body)">
    <Mark Context="mark">
        @if (mark.Type == "link" && mark.Href is { } href)
        {
            <a href="@href" title="@mark.Title" target="@(mark.NewTab ? "_blank" : null)" rel="@(mark.NewTab ? "noopener" : null)">@mark.Content</a>
        }
        else
        {
            @mark.Default
        }
    </Mark>
</RichTextView>
```

`NotFoundTemplate` and `ErrorTemplate` define the site's 404 and error pages. Any component inheriting one is picked up automatically. `NotFoundTemplate.Gone` reports whether something was once published at the path. `ErrorTemplate.TraceId` holds the identifier logged by the host. The error page is shown outside development and should not read content, because reading may be what failed.

Structured data is on by default. Every entry page with an absolute canonical URL gets a JSON-LD graph of the site and page. A canonical URL is absolute when a configured origin makes it so, or when the page's own canonical URL is already absolute. Without an absolute canonical URL, no graph is emitted. A template adds what the page is about by overriding `JsonLd(JsonLdContext context)` with schema.org nodes, placing the main node first.

Component views add nodes to the same graph by overriding `JsonLd(JsonLdContext context)` on `ComponentView<T>`. Their nodes follow the template's in document order: a view's own nodes, then its nested views in render order, then the next sibling's. A view that isn't rendered adds nothing, and a component view's nodes never become what the page is about. Nodes with the same `@id` merge, later winning. Null and empty values are omitted. The breadcrumb list ends with the entry's title, and its root uses `SiteName` when set; `WebPage.name` is the page's title.

### Share images

`ShareImageOf(source, preset)` creates the share image for a page, and `<PageHead>` writes its meta tags:

```razor
<PageHead Description="@Entry.Summary" Image="@ShareImageOf(Entry.Hero, "card")" />
```

`ShareImageOf` renders the preset as JPEG, or as PNG if the preset allows PNG but not JPEG, because many link-preview readers do not support AVIF or WebP. Without a preset, it renders the whole image as JPEG at the largest host width up to 1200 that does not exceed the source file.

It returns `null` (and `<PageHead>` writes no share image tags) when the field is empty, when the file is an SVG or another type the host does not transform, or when the preset allows neither JPEG nor PNG. Passing a preset name not in the model throws.

`<PageHead>` writes `og:title`, `og:description`, `og:type` (default `website`), `og:url`, and `og:site_name` (when `SiteName` is set) on every page; `ShareTitle` replaces the document title in `og:title`, and `Type=""` omits `og:type`. With an image it also writes `og:image`, `og:image:alt`, `og:image:width`, `og:image:height`, and `twitter:card` using an absolute URL on the content locale's origin (`Page.Page.Locale`, falling back to the request locale). That origin comes from `Aronia:Sites:{site}:Origin`, or `Aronia:Sites:{site}:Locales:{content-locale}:Origin` with a host per locale. A site with no configured origin gets no share image tags, even in development. When `Image` is not set, the site's `DefaultShareImage` is used.

Templates and component views inherit `ShareImageOf`, while other components call it on an injected `SiteRequest`. For an image outside the CMS, pass `new ShareImage("/share.jpg", "A jar of jam", 1200, 630)`. JavaScript front ends have the matching helper [`shareImageOf`](/docs/ref/js).

## Page results

A component rendered by an endpoint returns `SitePageResult<TComponent>` to render in the site's document and layout, or `SiteFragmentResult<TComponent>` to render without the document or layout. Any other minimal-API result works too. A `404` without a body renders the site's 404 page.

## Forms

For a form that editors build in the admin, such as a contact form, see [Add a contact form](/docs/how-to/contact-form) and [Change how a form looks](/docs/how-to/customize-forms). A form handled by your own code is a regular endpoint of your app. Return its page with `SitePageResult<TComponent>` to render the component in the site's document and layout:

```razor
@using Microsoft.AspNetCore.Components.Forms
@inherits SiteComponent
<PageHead Title="Contact us" />
<h1>Contact us</h1>
@if (Sent)
{
    <p role="status">Thank you. We answer by email.</p>
}
else
{
    <form method="post" action="/contact">
        <AntiforgeryToken />
        <label>Your email <input type="email" name="email" value="@Email" required aria-describedby="problem" /></label>
        <p id="problem" role="alert">@Problem</p>
        <label>Message <textarea name="message" required>@Message</textarea></label>
        <button>Send</button>
    </form>
}

@code {
    [Parameter] public bool Sent { get; set; }
    [Parameter] public string? Email { get; set; }
    [Parameter] public string? Message { get; set; }
    [Parameter] public string? Problem { get; set; }
}
```

```csharp
using Microsoft.AspNetCore.Mvc; // [FromForm]

app.UseAntiforgery();
app.MapMethods("/contact", ["GET", "HEAD"], (bool sent = false) => new SitePageResult<ContactPage>(new { Sent = sent }));
app.MapPost("/contact", IResult ([FromForm] string email, [FromForm] string message) =>
{
    if (!email.Contains('@'))
    {
        return new SitePageResult<ContactPage>(
            new { Email = email, Message = message, Problem = "Write an email address we can answer." },
            StatusCodes.Status422UnprocessableEntity);
    }
    // ... send or store the message
    return Results.LocalRedirect("/contact?sent=true");
});
```

`AntiforgeryToken` writes a hidden field, and `UseAntiforgery()` refuses a POST without it. Because the token belongs to one visitor, ASP.NET Core sends any page containing one as `no-store`. For high-traffic pages, link to the form instead of embedding it on the page.

## Build diagnostics

| Code | What it reports |
| --- | --- |
| `ARN0034` | A page or component type has no template or view. `Aronia.Razor.Analyzers` warns by default, and the project template treats `ARN0034` as an error. Opt out with `[assembly: WithoutView(typeof(T))]` for a component rendered inside another view or a page type the site has no pages for. |
| `ARN0035` | An invalid `[Include]` path. |
| `ARN0038` | A filter or sort the engine would refuse, such as on a field without `[Filterable]` or `[Sortable]`, or on a misspelled system field. Fails the build instead of failing on every read. |

Source: https://getaronia.com/docs/ref/razor
