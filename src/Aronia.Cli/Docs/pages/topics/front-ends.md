# Front ends

Choosing between in-process Razor and a headless JavaScript front end, typed content end to end, and cache revalidation.

> **At a glance**
>
> Both in-process Razor sites and headless front ends read the same published content and support live preview and click-to-edit. Outside development, headless front ends add tag-based cache invalidation when revalidation is configured (an explicit `cache` can override the default). Razor has an optional in-memory page cache (`Aronia:PageCache:Megabytes`) that purges by tag from publish events instead. Scaffold any option with `aronia new Example --frontend <tanstack|astro|razor|none> --yes` (add `--starter blog` for a full example).
>
> - Pick [`Aronia.Razor`](/docs/topics/front-ends#razor-in-the-host) to render directly inside the .NET host with no Node.js runtime, second deployment, or codegen step.
> - Pick [`@aronia-cms/astro` or `@aronia-cms/tanstack-start`](/docs/topics/front-ends#astro-or-tanstack-start) for a separate JavaScript front end with a catch-all route, template registry, preview routes, and, outside development when revalidation is configured, a tag-purged page cache (or wire the [framework-agnostic packages](/docs/topics/front-ends#other-frameworks) yourself).
> - Run `dotnet aronia codegen` to generate `aronia.gen.ts` for JavaScript front ends so model renames fail TypeScript compilation; batchable queries over 4,000 characters switch to uncached `POST` batches ([typed end to end](/docs/topics/front-ends#typed-end-to-end)).
> - Pages that read content emit a cache-tag header (`Cache-Tag` by default): headless adapters purge on signed `/__aronia/revalidate` webhooks when revalidation is configured, while Razor renders from the database by default (or purges its optional in-memory cache from publish events) ([tag-based revalidation](/docs/topics/front-ends#tag-based-revalidation)).

Aronia works both as an integrated .NET CMS and as a headless CMS. You can render pages directly inside your ASP.NET Core host with `Aronia.Razor` (no Node.js required), or run a separate headless front end in any server-rendering framework over the [Query API](/docs/ref/query-api). Both read the same published content, with the same previews, URLs, and cache tags.

## Choosing a front end

### Razor in the host

`Aronia.Razor` renders the site inside the CMS host using static Razor components typed against your C# content model. There is no second deployment, no Node.js runtime, and no codegen step. Preview works on the host without extra configuration. See [Razor sites](/docs/topics/razor), [Render a site with Razor](/docs/how-to/razor-front-end), and [Razor reference](/docs/ref/razor).

```mermaid
flowchart TD
    accTitle: A Razor site in the host
    accDescr: Visitors and editors both reach the Aronia host. It renders the site's Razor pages and serves the admin, and both use the same database.
    visitor([Visitor]) --> site
    editor([Editor]) --> admin
    subgraph host [Aronia]
        site[Razor pages]
        admin[Admin]
    end
    site --> db[(Database)]
    admin --> db
```

### Astro or TanStack Start

The `@aronia-cms/astro` adapter provides `resolvePage` for the starter's `src/pages/[...path].astro` catch-all page. The `@aronia-cms/tanstack-start` adapter provides `loadPage` for the starter's `$.tsx` catch-all route, in a server function. Both provide a template registry per page type and preview support. See [Headless front ends](/docs/topics/headless), [Render a site with Astro](/docs/how-to/astro-front-end), [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end), the [Astro package](/docs/ref/js/astro), and the [TanStack Start package](/docs/ref/js/tanstack-start).

With a headless front end, visitors reach a separate application, which reads content from the host over HTTP:

```mermaid
flowchart TD
    accTitle: A headless front end beside the host
    accDescr: Visitors reach a separate front end, which reads from the Query API of the Aronia host. Editors reach the admin in the host. The Query API and the admin use the same database, and the front end never connects to it.
    visitor([Visitor]) --> web[Front end]
    web --> api
    editor([Editor]) --> admin
    subgraph host [Aronia]
        api[Query API]
        admin[Admin]
    end
    api --> db[(Database)]
    admin --> db
```

### Other frameworks

The framework-agnostic packages (`@aronia-cms/client`, `@aronia-cms/richtext`, and `@aronia-cms/preview`) run in any JavaScript runtime. `@aronia-cms/react` provides React components for rich text, images, templates, and preview. Frameworks without a dedicated adapter wire these packages together directly. See [Other frameworks](/docs/topics/headless#other-frameworks) and the [JavaScript packages reference](/docs/ref/js).

## Scaffolding a project

The project template scaffolds any of these setups with `aronia new Example --frontend <tanstack|astro|razor|none> --yes`; `--frontend none` creates the host, model, and tests without a front end.

Add `--starter blog` to start from a finished blog with posts, categories, tags, search, and an RSS feed instead of two bare pages. The blog starter is available for all three front ends. Its posts open in [write mode](/docs/how-to/write-mode) in the admin. The starter shows a language's search link only when that language has a front page; on a host-per-language Razor site, each language's search route answers only on that language's host. Its feed sends `Cache-Control: no-store` on hosts outside the site's configured origins. See [Create a project](/docs/tutorial/create-a-project).

The starter's built-in labels, such as "Read next", live in `Words.cs` in a Razor project and in `web/src/words.ts` in TanStack Start and Astro. To add a language, add its locale to the site in your model, then copy the English block in that file, translate it, and register it under the locale code. That block also sets the search page's path segment, so setting `sok` in a Norwegian block puts the search page at `/nb/sok`. Each language gets its own feed, such as `/nb/feed.xml`, and any language without a block falls back to English.

All three options support [live preview and click-to-edit](/docs/topics/preview). A preview link shows the site as its token names it. It can show a stack of changesets, optionally over the shared drafts. It can show published content only. It can show a published changeset's version overlay for one side. In the admin, editors [change fields directly on the page](/docs/editor-guide/preview).

## Typed end to end

With `Aronia.Razor`, your templates reference your C# content model directly with no codegen step.

For JavaScript front ends, [`dotnet aronia codegen`](/docs/ref/cli) generates `aronia.gen.ts` from the schema manifest built from your C# model, so renaming a field in C# makes TypeScript flag every template that needs updating. The generated types are described in the [JavaScript packages reference](/docs/ref/js).

`cms.entries(["article", "news"], { … })` queries multiple types under one sort and one cursor, typed as a union of their entries. `select` takes a fragment per type (`"...article": { … }`), while `where` and `sort` allow only the fields that all listed types filter or sort the same way.

A query whose URL exceeds `batchGetLimit` (4,000 characters by default) is sent as a single-item `POST` batch when the query is one a batch can hold: all kinds except `feed`, `batch`, `site`, and `sites`. A too-long `batch` query posts itself directly instead. It returns the same response, but shared caches do not cache `POST` requests and the client does not retry them. See [Query API](/docs/ref/query-api) and the [`createClient` options](/docs/ref/js/client).

## Tag-based revalidation

Every read returns the cache tags of the entries it read, and a rendered page includes the tags of everything it read in a `Cache-Tag` header. When content is published, the host knows which tags the publish touched.

For headless front ends, configuring a revalidate webhook on the host and a secret on the front end enables tag-based purging. Publishing sends a signed [revalidation webhook](/docs/topics/webhooks) containing the affected cache tags to `/__aronia/revalidate`. The adapter purges only the pages that read those entries from its page cache (and from a CDN if you configure its `purge` option), so the next visitor gets fresh HTML while unrelated pages stay cached.

Without a revalidate secret, or in development, the default page cache stays off (an explicit `cache` option is still used) and the endpoint answers 404. [Caching](/docs/topics/caching) explains the cache limits, the tag budget, and how to set it up, and [Cache headers and tags](/docs/ref/cache-headers) lists the headers.

By default, Razor sites render each request from the database, so the host itself never serves a stale page. If you do not run a CDN, you can cache rendered pages in the host's memory instead with `Aronia:PageCache:Megabytes`; publishing purges the pages that read the changed content. See [Caching](/docs/topics/caching).

Public pages are sent with a long `s-maxage` for a CDN, which should be purged by tag on publish. If nothing purges the CDN, shorten `s-maxage` with `RazorSiteOptions.CacheControl`. See [Put a CDN in front](/docs/how-to/cdn).

## Testing and EF Core

To test a site against a real host and database, see [Test your site](/docs/how-to/testing). To run Playwright tests on a front end with a changeset per worker, see [Test a front end with Playwright](/docs/how-to/test-a-front-end). To join published content with your own tables in an EF Core `DbContext`, see [Query published content from EF Core](/docs/how-to/ef-core).

Source: https://getaronia.com/docs/topics/front-ends
