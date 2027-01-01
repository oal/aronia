# Add a second site

Declare a second site, configure its URLs, and serve both sites with preview from one Razor, Astro, or TanStack Start front end.

> **At a glance**
>
> Adding a site keeps both sites in one Aronia install, with the same team and front end. Each site starts with an empty page tree and is selected per request by its hostname or preview token.
>
> - Pick the site ID carefully because it cannot be changed later, and use `[AllowedIn<…>]` to limit site-specific types when [declaring the site](/docs/how-to/add-a-site#1-declare-the-site-in-the-model).
> - Set `Origin` for every site in every environment when [configuring site addresses](/docs/how-to/add-a-site#3-give-each-site-its-addresses), including `appsettings.Development.json` locally (per locale, as `Locales:{locale}:Origin`, for a host-per-locale site).
> - The `addSite` schema step applies automatically on [startup](/docs/how-to/add-a-site#4-start-the-host), then create and publish a root page so the site responds.
> - Existing users keep access to the new site unless their grants are scoped to a site (`site=<id>`) when [giving people access](/docs/how-to/add-a-site#7-give-people-access); site-scoped grants cannot edit shared types.

This guide shows how to add a second site to a single-site project: a help center at `help.example.com` beside a shop at `www.example.com`, sharing the same install, team, and front end. If you aren't sure whether the second site belongs in this install or a separate one, read [Sites](/docs/topics/sites) first.

You need a project with a working site and front end, such as one made with `dotnet new aronia`.

## 1\. Declare the site in the model

Add a class for the new site next to the first one. Give both a display label for the admin:

```csharp
[Site("main", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault), Display("Shop")]
public sealed partial class MainSite : ISite;

[Site("help", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault), Display("Help center")]
public sealed partial class HelpSite : ISite;
```

> **Warning: Choose the site ID carefully**
>
> Choose the site ID carefully because it cannot be changed later. Grants, plans, configuration, and the APIs all refer to the site by this ID.

To translate the label, add the key `site:help` to your `Labels.{language}.resx` files.

Every content type is available in every site by default. Add `[AllowedIn<…>]` to types that belong to only one site so the admin hides them from other sites and the host rejects them there:

```csharp
[Page("guide"), Localized, AllowedIn<HelpSite>, Display("Guide")]
public sealed partial record Guide : IPage<Guide> { /* … */ }

[Entry("siteSettings"), Singleton, AllowedIn<MainSite>]
public sealed partial record SiteSettings : IEntry { /* … */ }
```

Entry types without `[AllowedIn]` that are not pages, singletons, or redirects (such as authors and tags) can be shared across both sites as a single entry. A component type can do the same only with `Standalone = true`.

In the admin, creating an entry of a type with `[AllowedIn]`, or uploading a file into an asset type with it, picks or asks for its site, and a reference field offers only types the entry can refer to. See [Sites](/docs/topics/sites) for how the admin chooses the site and handles references.

Build the model project and commit the updated `aronia.schema.json` and `aronia.graphql` files. If you use a headless front end, regenerate its TypeScript types with `dotnet aronia codegen` (`dotnet aronia dev` does this automatically). The schema now lists both sites, and `SiteId` becomes `"main" | "help"`.

## 2\. Register it on the host

Register the new site in `Program.cs` next to the existing one:

```csharp
builder.AddAronia(cms => cms
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")!)
    .AddContentModel<SiteModel>()
    .AddSite<MainSite>()
    .AddSite<HelpSite>()
    .AddAdmin());
```

## 3\. Give each site its addresses

A front end distinguishes sites by host name, so each site needs its own origin in every environment. Because `dotnet aronia dev` sets an origin only when a model has one site, and Aspire's [`WithAronia`](/docs/how-to/aspire#wire-a-front-end) sets it only for the site you specify, configure both sites in `appsettings.Development.json`. Subdomains under `localhost`, such as `help.localhost`, resolve to your local machine in browsers:

> **Razor**
>
> ```json
> {
>   "Aronia": {
>     "Sites": {
>       "main": { "Origin": "http://localhost:5180" },
>       "help": { "Origin": "http://help.localhost:5180" }
>     }
>   }
> }
> ```
>
> The Razor site runs in the host, so both origins use the host's port.

> **TanStack Start and Astro**
>
> ```json
> {
>   "Aronia": {
>     "Sites": {
>       "main": { "Origin": "http://localhost:5181" },
>       "help": { "Origin": "http://help.localhost:5181" }
>     }
>   }
> }
> ```
>
> Both origins use the front end's port (`dev.webPort` in `aronia.json`) because one app serves both sites.

In production, set the same keys in environment variables:

```sh
Aronia__Sites__main__Origin=https://www.example.com
Aronia__Sites__help__Origin=https://help.example.com
Aronia__Sites__help__Aliases__0=help.example.org
```

Set `Origin` for every site in each environment. For a host-per-locale site, set `Locales:{locale}:Origin` for each locale instead of a site-level `Origin`.

Outside development, a host serving multiple sites logs a single startup warning listing each missing origin key (`Aronia:Sites:help:Origin`, or a locale key on a host-per-locale site). A host-per-locale site named under `Aronia:Sites` but missing a locale's origin is refused at startup outside development and test. In test, the same site warns and still starts. Only an unnamed host-per-locale site gets the warning outside development and test. The host still starts so API-only hosts can run without origins, but without them a headless front end cannot pick sites by hostname, and canonical links and sitemaps lack absolute URLs.

In DNS and your reverse proxy, point both hostnames at the front end (or at the host for a Razor site). Configure the proxy to overwrite `Host` and `X-Forwarded-Host` with the public hostname. Requests with a hostname that does not match any site's origin or alias return `404` with `Cache-Control: no-store` on an indexable site; on a probe host (`localhost`, `*.localhost`, or an IP address) or when the first site is not indexable, the first site is served instead.

Each site uses its own origin for previews by default, so no extra preview configuration is needed. Set `Aronia:Sites:help:PreviewUrl` only if the help center's previews run at a different address (see [Live preview](/docs/topics/preview)).

## 4\. Start the host

When the host starts, the [schema plan](/docs/topics/schema-migrations) generates an `addSite` step. Because it is non-destructive, it applies automatically in every environment. If the new site introduces a locale that no existing site has, every non-variant entry type allowed in the new site (such as site settings) becomes live in that locale immediately.

Check how the host resolved the configuration:

```sh
dotnet aronia doctor   # lists where each site is previewed
```

You can see the same details in the admin under **System → Sites**, including each site's label, locales, origin, aliases, and preview address, along with warnings for any missing keys.

## 5\. Give the site its first page

The new site starts with an empty page tree. Create a root page (a page with no parent) either in the admin by choosing the help center in the site switcher and then **New content**, or in your seed plan with `site:` set:

```yaml
- create: landingPage
  key: help-home
  site: help
  locale: en
  fields:
    slug: home
    heading: Help center
```

Publish the page, and the site becomes reachable at its origin.

## 6\. Serve both sites from the front end

> **Razor**
>
> `AddRazorSite<App>()` serves every site registered on the host. Each request selects a site by its host name, or by the preview token during a preview. Responses include `Vary: Host`. Add a Razor template for each new page type; missing templates report diagnostic `ARN0034`.
>
> A layout or template that differs per site can inspect which site it is rendering:
>
> ```razor
> @inject SiteRequest Request
>
> @if (Request.Site.Scope.Site.Id == "help")
> {
>     <span class="wordmark">Help center</span>
> }
> ```
>
> Menus, singletons, and listings read through `SiteRequest` automatically scope to the current site. To restrict a host to a single site, set `options.Site` in `AddRazorSite`. If you run [site-only hosts](/docs/how-to/site-only-hosts), route both host names to them.

> **TanStack Start**
>
> Create the client without a `site` option, as the starter does. With multiple sites in the schema, `cms.siteId` is `null`, and `loadPage` and `withRequest` resolve the site per request from the preview token or the request's host name. The client passed to your server functions is bound to that site, so menus, singletons, and listings read from it automatically:
>
> ```ts
> export const siteChrome = createServerFn({ method: "GET" })
>   .validator((locale: string) => locale)
>   .handler(({ data: locale }) =>
>     withRequest(cms, async (client) => {
>       // The request's site: "main" on www.example.com, "help" on help.example.com.
>       const menu = await client.run(client.q.singleton("menu", { key: "main", locale }));
>       return { site: client.siteId, menu };
>     }),
>   );
> ```
>
> Reading a singleton whose type is excluded from the current site by `[AllowedIn]` fails with `unknownType`. Only read the main site's settings when `client.siteId === "main"`.
>
> For server routes outside a page's server function, such as `/sitemap.xml` and `/robots.txt`, get a site-bound client with `clientForRequest`. It reads as a signed-out visitor:
>
> ```ts
> import { clientForRequest } from "@aronia-cms/tanstack-start/server";
>
> export async function robotsResponse(request: Request): Promise<Response> {
>   const site = await (await clientForRequest(cms, request)).site();
>   return new Response(robots(site, { sitemap: "/sitemap.xml" }), { headers: { "Content-Type": "text/plain", "Vary": "Host" } });
> }
> ```
>
> A GraphQL document uses the request's site when it declares a `$site` variable and passes it to the query; the bound client supplies the value:
>
> ```graphql
> query ArticleDetails($id: ID!, $site: String, $locale: String) {
>   entry(id: $id, site: $site, locale: $locale) { __typename }
> }
> ```
>
> Responses for request-selected sites include `Vary: Host`, and the page cache stores separate entries per site. To pin the app to a single site, pass `site` in the options of `loadPage` or `withRequest`.

> **Astro**
>
> Create the client without a `site` option, as the starter does. With multiple sites in the schema, `cms.siteId` is `null`, and the middleware resolves the site per request from the preview token or the request's host name. `Astro.locals.aronia.client` is bound to that site, so menus, singletons, and listings read from it automatically:
>
> ```astro
> ---
> import { aroniaOf } from "@aronia-cms/astro";
> const { client } = aroniaOf(Astro.locals);
> const menu = await client.run(client.q.singleton("menu", { key: "main", locale: Astro.currentLocale ?? "en" }));
> const isHelp = client.siteId === "help";
> ---
> ```
>
> Reading a singleton whose type is excluded from the current site by `[AllowedIn]` fails with `unknownType`, so only read the main site's settings when `client.siteId === "main"`. Endpoints such as `/sitemap.xml` use the same `Astro.locals.aronia.client` instance.
>
> Responses for request-selected sites include `Vary: Host`, and the page cache stores separate entries per site. Prerendered pages have no incoming request, so they fall back to the middleware's `site` option or the client's `site` option; only prerender pages in an app pinned to a single site. To serve one site from this app, pass `site` to `aroniaMiddleware`.
>
> In production, set `ARONIA_ALLOWED_HOSTS` when building the Astro front end to the comma-separated public hostnames of both sites (include the port if it is not the scheme's default). The template's `astro.config.mjs` passes this list to Astro's `security.allowedDomains`, which validates `Astro.url`, same-origin checks on preview form posts, and `clientAddress` behind a proxy.
>
> Do not set `security.allowedDomains` to `[{}]`. A bare `{}` trusts `X-Forwarded-Host` from any caller, which lets a visitor poison a `Host`\-keyed cache with another site's page.
>
> Your proxy must overwrite `Host` and `X-Forwarded-Host` with the public hostname. When Astro's own request URL is a probe host such as `localhost`, the middleware uses the `Host` header to pick the site, key the page cache, and resolve previews, as long as `Host` is not a probe host or matches a configured origin (host and exact port, including any locale origin).
>
> A probe `Host` that matches no configured origin serves the first site, and a failed origin lookup keeps Astro's URL with `Cache-Control: no-store`. An unknown hostname on an indexable site returns `404` with `Cache-Control: no-store`. See the [JavaScript packages reference](/docs/ref/js) for the middleware details.

For other frameworks, resolve the site with `siteOfRequest(cms, request, { preview })` from `@aronia-cms/preview` and create a site-scoped client with `cms.forSite(site)`. See the [JavaScript packages reference](/docs/ref/js).

[Read tokens](/docs/how-to/restrict-content#read-tokens) (`arr_…`), used for members-only content or private sites, are scoped to a single site, so a front end using one can read only that site.

## 7\. Give people access

Users and roles are shared across the install, so existing users keep their access on the new site unless their grants are scoped to a site. To restrict someone to the help center, add `site=help` to their grant:

```sh
dotnet aronia users invite writer@example.com --grant "editor,site=help"
```

Grants limited to a site cannot edit shared entries such as authors or tags. To allow editing shared types, add an unscoped grant such as `--grant "editor,types=author|tag"`. See [Permissions and scopes](/docs/ref/permissions).

## Check that it works

- Open each origin: the shop at `http://localhost:5181` and the help center at `http://help.localhost:5181` (or on the host's port for Razor). Each site shows its own pages.
- Run `curl -sI http://help.localhost:5181/` and verify that `Vary: Host` is present in the response headers.
- In the admin, verify that the site switcher lists both sites by their labels. Each site displays its favicon if it serves `/favicon.ico` or `/favicon.svg`, or its initials otherwise.
- Open a page in each site in the admin to verify that the page loads from the matching origin.
- Run `dotnet aronia cs ls --site help` to list changesets still under way that touch the help center. Add `--all` for published and abandoned ones too.

To take a site out again, see [Remove a site](/docs/how-to/remove-a-site).

Source: https://getaronia.com/docs/how-to/add-a-site
