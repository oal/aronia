# Read content from .NET code

Open a SiteReader from SiteReaders in a handler, service, or job, and query the C# model without an HTTP request.

> **At a glance**
>
> Inject `SiteReaders` and call `OpenAsync` with a `ReadRequest` naming the site, locale, visitor groups, or preview token. The reader is the same typed `SiteReader` a Razor template uses, and every read collects cache tags.
>
> - Open a reader for a signed-in visitor with `VisitorGroups`, or for a preview with `PreviewToken`; a preview token wins over groups and is never public.
> - Query with `Query<T>()`, `EntryAsync<T>()`, `SingletonAsync<T>()`, `Search<T>()`, `TreeAsync()`, and `ResolveAsync()`; declare reference includes with `ReadIncludes.From`.
> - Check `CacheTags`, `Searched`, `Failed`, `Cacheable`, and `Personal` before storing a response in a shared cache.

Read content from C# code inside your host with `SiteReader`, the same typed reader that Razor templates use. Inject `SiteReaders`, open a reader for a site and visitor, and query your C# model directly without making an HTTP request.

The reader returns the same content the [Query API](/docs/ref/query-api) would return to that visitor. When opened with an ordinary preview token, it includes the token's preview stack. A `published: true` token reads published content only, and a `versions` token reads its stored version overlay.

Use `SiteReader` when your code runs inside the host and needs typed entries, URLs, or cache tags. Use the [EF Core bridge](/docs/how-to/ef-core) when you need to join published content with your own tables in one SQL statement. Use the HTTP Query API or [GraphQL](/docs/ref/graphql) for clients outside the host.

## Open a reader

`AddAronia` registers `SiteReaders` as a singleton. Inject it into a handler, service, or job, and call `OpenAsync`:

```csharp
using Aronia.Reading;

var site = await readers.OpenAsync(new ReadRequest { Site = "main", Locale = "en" });
var articles = await site.Query<Article>()
    .OrderByDescending(a => a.PublishedOn)
    .Take(10)
    .ToListAsync();
```

Calling `OpenAsync` with no request reads the host's only site in its default locale as an anonymous visitor. A host with multiple sites requires `Site`. When `Locale` is null, reads use the site's default locale and `ResolveAsync` adopts the path's locale. An explicit `Locale` stays in effect for later reads.

`ReadRequest` has seven properties:

| Field | Meaning |
| --- | --- |
| `Site` | The site's id. Optional when the host serves one site. |
| `Locale` | The locale to read in. Null reads the site's default locale. |
| `VisitorGroups` | The signed-in visitor's visibility groups. Null for a visitor who is not signed in. An empty collection means signed in with no groups. |
| `PreviewToken` | A preview token (`arp_…`). An ordinary preview token shows its changeset stack and every visibility. A `published: true` token reads published content only as a preview, and a `versions` token reads its stored version overlay. The token wins over `VisitorGroups`. |
| `Stega`, `Hints` | Preview-only flags for the admin's preview. They add stega marks to preview text and `sys.hints` to documents, and have no effect outside a preview. |
| `AssetUrls` | The asset URLs to return when a front end serves assets from its own addresses. Leave null to use the host's URLs. |

`VisitorGroups` is trusted as given. Verify who the visitor is in your own code before passing groups. A group the model does not declare is refused when the model declares any groups, so a typo does not quietly read as a visitor in no group.

A preview token is checked the same way as on the Query API. A token that is not a preview token is refused, as is a token for another site.

## Read entries

The reader has the same methods and query grammar as the `Site` member in a Razor template, including filters, sorts, limits, projections, includes, and search. See [Typed queries](/docs/ref/razor#typed-queries) for the full grammar.

| Method | What it reads |
| --- | --- |
| `Query<T>()` | A list of entries of a type, or of every type with an interface. |
| `EntryAsync<T>(id, include)` | One entry by ID, or null. A live entry the reader cannot access throws a `ProblemException` with reason `restricted`. |
| `EntriesAsync<T>(ids, include)` | Entries by ID in the order given, omitting any that are not live or readable. Accepts up to 500 distinct IDs, returning duplicates once, and refuses more than 500 distinct IDs with a `usage` problem. Reads in chunks of 100. |
| `SingletonAsync<T>(key, include)` | The site's singleton of a type, by key for a keyed singleton, or null when none is live in the locale or its fallbacks. Throws `InvalidOperationException` if the type is not a singleton. |
| `Search<T>(text)` | Full-text search in the reader's locale, best match first. |
| `TreeAsync(root, depth, limit, after)` | Pages in the order editors gave them, depth first. |
| `ResolveAsync(path)` | Resolves a path to a page, redirect, gone, nothing, or restricted result. |

Entries come back as `EntryRead<T>`, which holds the typed record in `Entry` alongside `Id`, `Type`, `Locale`, `RequestedLocale`, `Title`, `Url`, `UrlLocale`, `Alternates`, `PublishedAt`, `FirstPublishedAt`, `UpdatedAt`, and `Document`.

Reads that do not depend on each other can run concurrently. Start them all, then await them together with `Task.WhenAll`. Await every read you start. Await `ResolveAsync` before starting other reads when you want them to use the path's locale.

## HTTP and SiteReader

Each Query API endpoint maps to a `SiteReader` method with the same filters, sorts, and limits:

| HTTP | `SiteReader` |
| --- | --- |
| `GET /entries` with `type`, `where`, `sort`, `limit`, `offset`, `cursor`, `count=exact` | `Query<T>()` with `.Where(...)`, `.OrderBy(...)`, `.Take(n)`, `.Skip(n)`, `.After(cursor)`, `.WithTotal()` |
| `select=heading,authors{name}` | `.Select(...)` and `.Include("Author")` |
| `GET /entries/{id}` | `EntryAsync<T>(id)` |
| `GET /sites/{site}/singletons/{type}` | `SingletonAsync<T>(key)` |
| `GET /sites/{site}/tree` | `TreeAsync(root, depth, limit, after)` |
| `GET /sites/{site}/resolve` | `ResolveAsync(path)` |
| `GET /search` with `where`, `prefix`, `snippet`, `offset`, `count=exact` | `Search<T>(q)` with the same filters, `.AsYouType()`, `.Skip(n)`, `.WithSnippets()`, `.WithTotal()` |
| `GET /entries/counts` | `.CountByAsync(p => p.Field)` |

There is no single method for `GET /batch`. Start the reads and await them together with `Task.WhenAll`. The change feed, routes, and asset endpoints remain HTTP-only. To join published content with your own tables in one SQL statement, use the [EF Core bridge](/docs/how-to/ef-core) instead of `SiteReader`.

## Declare includes

A reference holds the target entry's ID, title, and URL. Reading `Ref<T>.Entry` requires an include. Razor templates declare includes with `[Include]`, while code that opens a reader directly passes them as `ReadIncludes`:

```csharp
var includes = ReadIncludes.From([
    (typeof(Article), typeof(ArticleRenderer)),
]);

var site = await readers.OpenAsync(new ReadRequest { Site = "main" }, includes);
```

`ArticleRenderer` is a class that renders `Article` and carries the includes:

```csharp
[Include(nameof(Article.Author))]
internal sealed class ArticleRenderer;
```

Each further name goes a level deeper, [up to three references deep](/docs/ref/razor#includes). Check the includes at startup with `readers.Check(includes)` so a path that names no reference fails before requests arrive.

## What the reader collected

Every read adds its cache tags to `CacheTags`, including misses, because missing entries may be published later. Pass `CacheTags` through `QueryOptions.Budget` ([`Aronia:Cache:MaxTags`](/docs/ref/configuration#query-api-caching-preview-and-graphql), default 200) before storing or sending a response built from the reads. Over the limit, the response collapses to `s:{site}` and `x:{site}`, so a publish purges site-wide via `x:{site}` instead of per tag.

Check the reader's state before storing a response in a shared cache:

| Property | Meaning |
| --- | --- |
| `CacheTags` | The cache tags of everything read so far, in ordinal order. |
| `Searched` | True if any search ran. Do not store the response in a shared cache after a search because the index lags behind a publish. |
| `Failed` | A read threw something other than a `badCursor` refusal. What was read may be incomplete, with no tag a later publish would purge. |
| `Cacheable` | Every read so far may be shared by caches. `SiteReader.Search<T>` is always full-text, so `Cacheable` is unaffected. A [vector search](/docs/how-to/semantic-search) that fell back to full text, or returned its approximate scan, sets `Cacheable` to `false`. |
| `Personal` | The response is for this visitor only, such as a preview, a visitor with groups, a private site, or non-public content. Never store it in a shared cache. |

> **Warning: A preview reader is never public**
>
> Opening a reader with an ordinary preview token reads drafts and bypasses public caching. A `published: true` token reads published content only, and a `versions` token reads its stored version overlay. Keep the token out of anything stored, logged, or returned to a visitor.

## Check it worked

Open a reader in a test against a real host, as in [Test your site](/docs/how-to/testing#read-it-back), and read the entry back:

```csharp
var site = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main" });
var article = await site.EntryAsync<Article>(articleId);
Assert.Equal("Heading", article?.Entry.Heading);
```

Source: https://getaronia.com/docs/how-to/read-content-in-dotnet
