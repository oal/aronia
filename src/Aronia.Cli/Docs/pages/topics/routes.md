# Pages and routes

Tree pages, mounted collections, and locale URL strategies.

> **At a glance**
>
> Every page's URL comes from a typed C# `RoutePattern` on its content type, so broken patterns fail at build time (`ARN0009`). Routes are computed strictly from published state, and publishing is refused (`routeTaken`) if two pages would get the same URL.
>
> - Omit `Route` for a [tree page](/docs/topics/routes#tree-pages-vs-mounted-collections) arranged by editors, or define a pattern with `.MountedAt` on a `[Singleton]` settings type, optionally `.Segment`, and `.Slug()` for a collection mounted under the tree page that reference points to.
> - Changing a published page's slug, moving it, or moving a collection mount records [automatic redirects](/docs/topics/redirects#automatic-redirects); use the built-in `Redirect` entry type for manual redirects (including `/*` prefixes) and trace them with `dotnet aronia redirects check`.
> - `/__aronia` is always a [reserved URL prefix](/docs/topics/routes#reserved-url-prefixes), and when a site shares a hostname with the CMS, `/admin`, `/api`, `/auth`, `/oauth`, `/mcp`, `/.well-known` (plus `/health` for in-process sites) fail publish with `addressReserved`.
> - Set `UrlStrategy` on `[Site]` for [locale URLs](/docs/topics/routes#locale-url-strategies) (a non-root tree page requires its parent to have a canonical route (live, not a fallback route) in the same locale), and configure [site origins, aliases, and `Indexable`](/docs/ref/configuration#sites-aronia-sites-site) in settings rather than in code.

A page's URL comes from its content type's **route pattern**, defined in C# with a typed builder (see [The content model](/docs/topics/content-model)). Because each segment references C# symbols instead of strings, the compiler and source generator catch broken route patterns at build time (`ARN0009`).

## Tree pages vs mounted collections

Without a custom `Route` property, a page type defaults to `RoutePattern.For<T>().Parent().Slug()`. It lives in the site's **page tree**, where editors arrange pages under one another and each URL is its parent's path plus its own slug.

A slug is lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit. Repeated hyphens and underscores are allowed, so an address such as `/reports/2023_q4` or `/v2--draft` works. A slug cannot contain `.` or upper case. A `.Literal("…")` segment follows the same rule. A `.Literal` may hold `/` between segments, with each part following the slug rule.

When Aronia makes a slug from text, it drops accents and writes other letters out: `æ` becomes `ae`, `ø` becomes `o`, and `ß` becomes `ss`, so "Blåbær og rømme" becomes `blabaer-og-romme`. The admin does this when it suggests a slug from a page's title, and a text field used as a `.Segment(…)` gets the same treatment. Slugs that are already stored stay as they are.

A pattern has at most one anchor, `.MountedAt` comes first, and only literals may come before a reference segment. Any other pattern defines a **collection**. Collection pages are not placed in the page tree. Instead, they compute their URLs from a pattern combining these steps:

| Step | Effect |
| --- | --- |
| `.MountedAt<TSettings>(s => s.Blog)` | Mount under a tree page referenced by a `[Singleton]` settings type. |
| `.Literal("products")` | Insert a fixed segment (or, with `/` between parts, one segment per part): lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit. |
| `.Segment(p => p.PublishedOn, "yyyy")` | Take a segment from a required field on the page: text, slug, number, enum, or a formatted date such as `"yyyy"` or `"yyyy/MM"`. Remove a field from the pattern before marking it [`[Retired]`](/docs/topics/schema-migrations/edge-cases#retired-fields-that-are-still-needed). |
| `.Segment(p => p.Category, c => c.Slug)` | Take a segment from a required referenced entry. Renaming the category updates every page below it. |
| `.Slug()` | Always the final step. Appends the page's slug. |

```csharp
public static RoutePattern<BlogPost> Route { get; } = RoutePattern.For<BlogPost>()
    .MountedAt<SiteSettings>(s => s.Blog)     // under the page configured in site settings
    .Segment(p => p.PublishedOn, "yyyy")      // followed by the publication year
    .Slug();                                  // followed by the post's slug
```

That pattern produces URLs like `/blog/2026/v1-is-done`. If an editor renames or moves the blog page, every post updates with a single mount update and one prefix redirect. This site's [release notes](https://getaronia.com/release-notes) mount releases under the release notes page without a year segment, and list them by `ReleasedOn`.

Two collections can share a path, such as posts mounted at `/bikes` and products in a category with the slug `bikes`, as long as no two pages get the same URL. A publish that would give two pages the same URL is refused with `routeTaken`, whether it publishes a single page or moves a mount or category above many pages. The problem names the URL and both entries. Change the slug of one of them, or choose another path for the mount or category.

Routes are generated strictly from published state. When a page's slug changes, the page moves in the tree, a collection's mount moves, or a referenced entry's slug changes, Aronia records an automatic redirect from the old URL so inbound links keep working. See [Redirects](/docs/topics/redirects) for automatic and manual redirects, prefixes, and what happens when rules collide.

## Locale URL strategies

`UrlStrategy` on the `[Site]` attribute controls how locales appear in URLs:

| Value | URLs |
| --- | --- |
| `Default` | `SingleLocale` for a site with one locale, `LocalePrefix` otherwise. |
| `SingleLocale` | One locale, no prefix: `/news/hello`. |
| `LocalePrefix` | Every path starts with its locale: `/en/news/hello`, `/nb/nyheter/hei`. |
| `LocalePrefixExceptDefault` | Every path but the default locale's starts with its locale: `/news/hello`, `/nb/nyheter/hei`. |
| `HostPerLocale` | Each locale on its own host, no locale in the path. The hosts are each locale's origin in configuration (`Aronia:Sites:{site}:Locales:{locale}:Origin`). A missing locale origin is refused at startup only for a site named under `Aronia:Sites` outside development/test. An unnamed site warns only when the host serves several sites and is not in development. |

A locale code is a language of two or three lowercase letters, optionally followed by subtags, each of two to eight alphanumeric characters (`en`, `nb-NO`, `de-CH`). The build refuses a site with no locales, an invalid or repeated code, or `UrlStrategy.SingleLocale` with more than one locale (`ARN0017`).

```csharp
[Site("main", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault)]
public sealed partial class MainSite : ISite;
```

On a `HostPerLocale` site, a path doesn't indicate its locale, so reads by path must specify the locale or resolve the full URL. See [Configuration](/docs/ref/configuration#sites-aronia-sites-site) for origins, aliases, and preview addresses.

A page has a URL in a locale only when it is live in that locale. A tree page can be published in a locale only when its parent is live in that locale with a canonical route; a parent's fallback route does not count. Publishing a page's `nb` variant under a parent that is live only in `en` fails with `parentNotLive`. Publish the parent's `nb` variant first, or include it in the same changeset.

Adding or changing a site's locales is a schema plan step. See [Changing a site's locales](/docs/topics/schema-migrations#changing-a-site-s-locales).

Use `FallbackRouting` on the site (see [locale fallback](/docs/topics/localization#fallback-routing)) to choose how untranslated paths behave: return 404 (`None`, the default), redirect to the fallback locale's URL (`Redirect`), or serve the fallback content with a canonical link (`Canonical`).

## Reserved URL prefixes

When a site and the CMS share a hostname, such as with an in-process `Aronia.Razor` host, publishing a page or redirect under `/admin`, `/api`, `/auth`, `/oauth`, `/mcp`, or `/.well-known` fails validation with `addressReserved`. `/health` is also reserved when the host renders the site itself and the site shares an address with the CMS. That means its origin is the CMS's, it has no origin, or the CMS itself has no origin configured (`Aronia:Admin:Origin` / `Aronia:Identity:Issuer` unset), regardless of the site's distinct origin. A rendered host with a distinct origin of its own leaves `/health` free.

Every publish path runs this check. A changeset scheduled before the hostname became shared fails when it comes due. A schema plan is also refused if its new route pattern would move live pages or scheduled changeset pages under a reserved prefix. On every site, `/__aronia` is reserved for front-end preview routes and a Razor site's images and health checks.

Each site has its own tree, routes, and redirects, so two sites can both have a page at `/about`. A host serving [several sites](/docs/topics/sites) tells them apart by hostname. Hostnames and preview addresses are configured per environment in [Configuration](/docs/ref/configuration#sites-aronia-sites-site).

Source: https://getaronia.com/docs/topics/routes
