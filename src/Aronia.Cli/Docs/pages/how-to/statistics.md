# Turn on statistics

Count views, searches, missing pages, and bot fetches by adding the statistics module to your host and site.

> **At a glance**
>
> Statistics require Aronia 0.1.0-preview.17 or later and a server-rendered site in TanStack Start, Astro, or `Aronia.Razor` (fully static sites are not supported). Collection is off in `development` by default until you turn it on.
>
> - Call `AddStatistics()` when you [add the module to the host](/docs/how-to/statistics#1-add-the-module-to-the-host); tables are created at startup on a CMS host, on both PostgreSQL and SQLite.
> - In-process Razor sites need no token, while Astro, TanStack Start, and [Razor site-only hosts](/docs/how-to/statistics#razor-on-site-only-hosts) need a server-side `statistics:collect` service token; [giving the front end a token](/docs/how-to/statistics#2-give-the-front-end-a-token) ties it to the sign-in that created it.
> - Add the tracking components to regular and 404 pages when you [put the components on the site](/docs/how-to/statistics#3-put-the-components-on-the-site), and keep the wrapper rendered for zero-result queries when you [count searches](/docs/how-to/statistics#4-count-searches).
> - Wait about 30 seconds for batches to flush when you [check that it works](/docs/how-to/statistics#check-that-it-works), or set `Aronia__Statistics__Enabled=true` to [try it in development](/docs/how-to/statistics#try-it-in-development).

Enable statistics to see how visitors and bots find and read your site: page views, searches, missing pages (404s), and bot fetches. This guide adds the module to your host, configures a collection token for headless front ends, adds the tracking components, and verifies that counts arrive.

You need a host and a site rendered with TanStack Start, Astro, or `Aronia.Razor`. Fully static sites have no server to forward counts and are not supported. For details on what is counted and stored, see [How statistics are counted](/docs/topics/statistics).

> **Note: Version**
>
> Statistics require Aronia 0.1.0-preview.17 or later for both the host and the npm packages.

Projects created from the 0.1.0-preview.17 template or later already include the package, `AddStatistics()`, and the page-view components. Razor templates need nothing further; headless front ends only need to configure the [token](/docs/how-to/statistics#2-give-the-front-end-a-token). Search components ship only in the `blog` starter.

## 1\. Add the module to the host

Add `Aronia.Statistics` at the same version as your other Aronia packages. In template projects, add the version to `Directory.Packages.props`:

```xml
<PackageVersion Include="Aronia.Statistics" Version="$(AroniaVersion)" />
```

Reference the package from the host project:

```xml
<PackageReference Include="Aronia.Statistics" />
```

Then call `AddStatistics()` in the host's `Program.cs`:

```csharp
using Aronia.Statistics;

builder.AddAronia(cms => cms
    .UsePostgres(connectionString)
    .AddContentModel<StarterModel>()
    .AddSite<MainSite>()
    .AddStatistics()
    .AddAdmin());
```

The module creates its own tables at startup on a CMS host, on both PostgreSQL and SQLite. A site-only host creates no tables. It forwards counts to the CMS host instead (see [Razor on site-only hosts](/docs/how-to/statistics#razor-on-site-only-hosts)).

Collection is active in every environment except `development`, where it stays off unless you [enable it](/docs/how-to/statistics#try-it-in-development). It also pauses on a non-production host whose database was restored from another environment. On a CMS host, counts collected during that period are discarded on flush. A site-only forwarder holds off on sending batches while collection is paused. Adopting the database resumes counting from that point forward, and nothing from the paused period appears afterwards. A production host keeps counting.

## 2\. Give the front end a token

An in-process Razor site runs inside the CMS host and needs no token. Skip to [adding the components](/docs/how-to/statistics#3-put-the-components-on-the-site).

Astro and TanStack Start sites send counts to the CMS using a service token scoped to [`statistics:collect`](/docs/ref/permissions#scopes). That scope can submit counts and nothing else. Creating the token requires the `tokens.manage` permission (included in the `admin` role):

```sh
dotnet aronia login --admin --env production
dotnet aronia op tokens.create kind=service name="Website statistics" scopes='["statistics:collect"]' --env production
```

The returned `secret` (`ars_...`) is displayed once. Set it in your front-end server's environment alongside `ARONIA_URL`:

```sh
ARONIA_STATISTICS_TOKEN=ars_...
```

Keep this token server-side only. Never expose it to the browser through a public bundler variable.

> **Warning: Revoking the sign-in stops collection**
>
> The service token is tied to the sign-in session that created it. It survives session expiry, but it is revoked if you run `dotnet aronia logout`, revoke the CLI connection in admin Settings, or disable that user. If that happens, collection stops until you issue a new token.

## 3\. Put the components on the site

One component counts page views; add `missing` on your 404 page to count missing URLs. The components render no visible markup and do not count during preview sessions.

> **TanStack Start**
>
> Add `AroniaStatistics` to your catch-all route (`src/routes/$.tsx`):
>
> ```tsx
> import { PageTemplate, AroniaPreview, AroniaStatistics } from "@aronia-cms/tanstack-start";
>
> function CatchAll() {
>   const { page, preview } = Route.useLoaderData();
>   return (
>     <AroniaPreview session={preview}>
>       <AroniaStatistics page={page} preview={preview} />
>       <PageTemplate<Schema> templates={templates} page={page} />
>     </AroniaPreview>
>   );
> }
> ```
>
> Add it to your not-found component with `missing`:
>
> ```tsx
> <AroniaStatistics missing />
> ```
>
> `aroniaHandler` in `src/server.ts` handles the server-side collection endpoint automatically.

> **Astro**
>
> Add `AroniaStatistics.astro` to your catch-all page (`src/pages/[...path].astro`). It reads the resolved page automatically:
>
> ```astro
> ---
> import AroniaStatistics from "@aronia-cms/astro/AroniaStatistics.astro";
> ---
> <Layout head={head} preview={preview}>
>   <PageTemplate templates={templates} page={page} />
>   <AroniaStatistics />
> </Layout>
> ```
>
> Add `<AroniaStatistics missing />` to `src/pages/404.astro`. `aroniaMiddleware` handles the server-side part automatically.

> **Razor**
>
> Add `<SiteStatistics />` once at the end of `<body>` in `App.razor`. It covers both regular pages and the 404 page:
>
> ```razor
> <body>
>     <PageView DefaultLayout="typeof(MainLayout)" />
>     <SiteStatistics />
> </body>
> ```

## 4\. Count searches

If your site has a search page, wrap its results to record each search term, its result count, and whether the visitor clicked a result. Pass the locale being searched.

> **TanStack Start**
>
> Use `countSearches()` from `@aronia-cms/client/statistics`. Pass `settled: true` when the user submits a search:
>
> ```tsx
> import { countSearches } from "@aronia-cms/client/statistics";
> import { useEffect, useState } from "react";
>
> function SearchPage() {
>   const { q } = Route.useLoaderDeps();
>   const { pages, preview } = Route.useLoaderData();
>   const [searches] = useState(() => countSearches());
>   const count = preview === null ? pages?.length : undefined; // null before a search
>   useEffect(() => {
>     if (count !== undefined) searches.results({ term: q, locale: "en", results: count, settled: true });
>   }, [searches, q, count]);
>
>   return (
>     <ul>
>       {pages?.map((page) => (
>         <li key={page.id}>
>           <a href={page.url} onClick={() => searches.clicked(page.id)}>{page.title}</a>
>         </li>
>       ))}
>     </ul>
>   );
> }
> ```

> **Astro**
>
> Wrap the list in `SearchStatistics.astro` and set `data-aronia-entry` to each result's entry ID:
>
> ```astro
> ---
> import SearchStatistics from "@aronia-cms/astro/SearchStatistics.astro";
> ---
> {query !== "" && (
>   <SearchStatistics term={query} locale="en" results={posts.length}>
>     <ul>
>       {posts.map((post) => <li data-aronia-entry={post.id}><a href={post.sys.url}>{post.fields.heading}</a></li>)}
>     </ul>
>   </SearchStatistics>
> )}
> ```

> **Razor**
>
> Use `<SearchStatistics>` (`Locale` defaults to the current request's locale):
>
> ```razor
> <SearchStatistics Term="@_text" Results="_pages.Count">
>     <ul>
>         @foreach (var match in _pages)
>         {
>             <li data-aronia-entry="@match.Id"><a href="@match.Url">@match.Title</a></li>
>         }
>     </ul>
> </SearchStatistics>
> ```

Keep the wrapper rendered even when `results` is `0`: zero-result searches are the most useful ones to track.

For search-as-you-type boxes in any framework, call `results` each time results update and omit `settled`. Aronia records the search after two seconds without further typing, when the visitor clicks a result, or when they leave the page.

## Razor on site-only hosts

A [site-only host](/docs/how-to/site-only-hosts) does not write to the database, so it forwards counts to the CMS host over HTTP. Create a service token [as above](/docs/how-to/statistics#2-give-the-front-end-a-token), then configure the token and CMS origin on the site-only host:

```text
Aronia__Statistics__Forward__Url=https://cms.example.com
Aronia__Statistics__Forward__Token=ars_...
```

Set these only on site-only hosts.

> **Warning: Forward settings belong on site-only hosts only**
>
> A CMS host refuses to start if either setting is present. Without them, a site-only host logs a startup message and does not collect counts.

## Check that it works

1. Open a published page in a browser and keep the tab visible.
2. Fetch the same page as a bot (this records a real fetch attributed to `GPTBot`):

   ```sh
   curl -s -o /dev/null -A "GPTBot/1.4" https://www.example.com/
   ```
3. Wait about 30 seconds. The front end flushes batches every 10 seconds, and the CMS writes them every 10 seconds.
4. Open **Statistics** in the admin, or query the site summary via CLI:

   ```sh
   dotnet aronia op statistics.site site=main --env production
   ```

Both `views` and `fetches` should be at least `1`. The `collecting` field reports which collectors are active and the last day each received data.

If a count stays at zero:

| Symptom | Likely cause |
| --- | --- |
| `collecting.off` is `disabled` | Collection is disabled on this host (for example, in `development` or with `Aronia:Statistics:Enabled` set to `false`). |
| `collecting.off` is `restored` | The database was restored from another environment. Counts from the restored period are discarded at flush; collection resumes counting once the database is [adopted](/docs/topics/sync). |
| Front end logs `401` or `403` from the CMS | The token is invalid, revoked, or missing the `statistics:collect` scope. After a `401` or `403`, the front end backs off for five minutes before retrying. |
| No errors and no views | `ARONIA_STATISTICS_TOKEN` is unset, or the statistics component is missing from the page. Check the browser's network tab for `POST /__aronia/collect` (it returns `204` even without a token). |
| Views arrive, but no fetches | A CDN served the bot from cache. See [Pages from a CDN](/docs/topics/statistics#pages-from-a-cdn). |

## Try it in development

Development hosts disable collection by default so local testing does not pollute your data. To test statistics locally, enable it on the host:

```sh
Aronia__Statistics__Enabled=true
```

For Astro or TanStack Start, also create a service token against your local host and set `ARONIA_STATISTICS_TOKEN` on the front end. Tokens created by the local developer account work in development only.

## Turn parts off

Set `Aronia:Statistics:People`, `Aronia:Statistics:Search`, or `Aronia:Statistics:Bots` to `false` to disable individual collectors. Retention periods and other options are listed in the [configuration reference](/docs/ref/configuration).

To omit the front-end collection endpoint completely, pass `statistics: false` to `aroniaMiddleware` or `aroniaHandler`.

## Next

- [Statistics in the admin](/docs/editor-guide/statistics): how editors read reports and act on findings.
- [How statistics are counted](/docs/topics/statistics): definitions, CDN caveats, privacy details, and why totals differ from other tools.

Source: https://getaronia.com/docs/how-to/statistics
