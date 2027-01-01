# Sites

Several sites in one install: what each site has of its own, shared entries, preview per site, and when to use separate installs instead.

> **At a glance**
>
> Declare each site as a `[Site]` class in your content model and register it with `AddSite<T>()`. Its ID stays fixed once created, and every site in the install shares one content model, database, user list, media library, and deploy.
>
> - Pages, singletons, and redirects always belong to one site, while other entry types can be [shared across sites](/docs/topics/sites#site-entries-and-shared-entries) unless restricted with `[AllowedIn<TSite>]`; cross-site references between two different sites are refused (`crossSite`), and site-limited grants cannot edit shared entries.
> - Razor, Astro, and TanStack Start front ends [identify the site by hostname](/docs/topics/sites#how-a-request-finds-its-site) (or the preview token's site in preview) when it is picked per request, and then add `Vary: Host`; host-per-locale sites add `Vary: Host` even when the site is pinned, and the header partitions by host (origin, alias, and locale host), not by site alone.
> - Adding a site applies automatically in the schema plan, while [removing a site](/docs/topics/sites#adding-and-removing-sites) is refused until none of its entries are live or referenced from outside, no scheduled changeset holds one, and no shared entry has a variant in a locale only it has. Then it deletes all of its entries and history as a destructive step when something is stored for it. Applying it also deletes shared entries' documents in a locale only it has and that locale, even when the step is not destructive.
> - Use [separate installs](/docs/topics/sites#when-to-use-separate-installs-instead) for unrelated customers or teams that need independent content models, because upgrades, `Aronia:Media:BaseUrl`, and approval rules apply across the install.

One Aronia install can serve several **sites**, such as a shop and its help center, one brand per market, or a main site and a campaign site. Each site has its own pages, URLs, and settings, while sharing one content model, team, media library, and deploy.

## What a site is

A site is a class in your [content model](/docs/topics/content-model), registered on the host:

```csharp
[Site("main", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault), Display("Shop")]
public sealed partial class MainSite : ISite;

[Site("help", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault), Display("Help center")]
public sealed partial class HelpSite : ISite;
```

```csharp
builder.AddAronia(cms => cms
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")!)
    .AddContentModel<SiteModel>()
    .AddSite<MainSite>()
    .AddSite<HelpSite>());
```

The ID (`main`, `help`) identifies the site in APIs, grants, plans, and configuration, and stays fixed once created. The label from `[Display]` is shown in the admin UI, and a `Labels.{language}.resx` file translates it under the key `site:{id}`.

Each site owns these resources:

| Setting | Source |
| --- | --- |
| Locales, URL strategy, and `FallbackRouting`/`FieldFallback` | `[Site]` attribute (see [Localization](/docs/topics/localization)) |
| Fallback chains | `[Fallback]` attribute on the site class (see [Localization](/docs/topics/localization)) |
| Page tree, routes, and redirects | Site content; both sites can have `/about` (see [Pages and routes](/docs/topics/routes)) |
| Singletons such as menus and site settings | Site content |
| Per-environment addresses and indexing | Configuration keys `Aronia:Sites:{site}:Origin`, `:Aliases`, `:Indexable`, and `:PreviewUrl`, stored outside the database (see [Configuration](/docs/ref/configuration)) |

For example, set a site's public origin, aliases, and indexability in configuration:

```json
{
  "Aronia": {
    "Sites": {
      "main": {
        "Origin": "https://www.example.com",
        "Aliases": ["example.com"],
        "Indexable": true
      }
    }
  }
}
```

For a site with a host per locale, set `Aronia:Sites:{site}:Locales:{locale}:Origin` and `:Aliases` for each locale. A site-level `Origin` or `:Aliases` is a validation failure for such a site. Use `Aronia:Sites:{site}:Locales:{locale}:PreviewUrl` when a locale previews on a different host. A site named under `Aronia:Sites` that is missing a locale's origin fails startup outside development and test. An unnamed site is not refused. It warns at startup when the host serves several sites and is not in development.

Everything else is shared across the install: the content model, users, roles, approvals, the media library, webhooks, jobs, and the deploy itself.

## Site entries and shared entries

Every entry either belongs to one site or is **shared**. Pages always belong to a site. Other entries, such as authors, tags, or a `Standalone` component type, can be created without a site so every site can refer to them. For example, one author entry can serve both the shop's journal and the help center.

Add `[AllowedIn<TSite>]` to a type to limit its entries to specific sites. Types with `[AllowedIn]` cannot be shared.

Entries in one site can reference other entries in the same site and shared entries, not entries in another site. Because a shared entry is served on every site, it can point to a site-specific entry only through an optional reference or an optional (non-required) link, which resolves only when reading that site; a required link field is refused the same way as a required reference. All other cross-site references are refused on write (`crossSite`).

Shared entries also follow a separate permission rule. A grant limited to a site cannot edit a shared entry because the change affects every other site too. Only a grant without a site limit (for example, `editor,types=author|tag`) allows editing shared entries. Readers with access to a site can still read and select shared entries. See [Identity, access, and security](/docs/topics/security).

## How a request finds its site

Front ends identify sites by hostname. A Razor site in the host, `@aronia-cms/astro`, and `@aronia-cms/tanstack-start` all pick a request's site the same way:

1. An explicit site name, passed to pin a front end to one site.
2. If only one site is served, that site.
3. In preview, the preview token's site.
4. Otherwise, the site whose origin matches the request's hostname.
5. Otherwise, the site whose alias matches the hostname. The alias lookup is separate: via `resolve?url=` in the JavaScript front ends (Razor matches configured alias hosts). The `resolve?url=` lookup is skipped on probe hosts (localhost, `*.localhost`, or an IP address); Razor picks the alias's site from its configured host table even on a probe host.

A host no site has falls back to the first site on a probe host or when the first site isn't indexable; otherwise the request is not found. Pages whose site is picked per request (preview, origin, alias, or that fallback) and pages on a site with a host per locale include `Vary: Host`. The Razor page cache keeps one copy per site, host, and query when enabled; see [Configuration](/docs/ref/configuration#razor-page-cache-aronia-pagecache). CDNs already key caches by hostname. See [Add a second site](/docs/how-to/add-a-site) for each front end.

The [Query API](/docs/ref/query-api) and [GraphQL](/docs/ref/graphql) take the site on each read (`site=`, `/sites/{site}/…`, or the `site:` argument). `resolve?url=` picks the site from a full URL, so other front ends can serve several sites the same way.

## Preview per site

Each site has its own **preview address**. By default it is the site's origin plus the standard route: `{origin}/__aronia/preview?path=/#token={token}`. Set `Aronia:Sites:{site}:PreviewUrl` when previews run on a different host. A site with a host per locale uses a per-locale preview address instead (`Aronia:Sites:{site}:Locales:{locale}:PreviewUrl`, falling back to the site's, then the locale's origin). A site with no origin has no preview address, unless the host renders it with Razor, in which case it previews on the CMS's address.

When a site has a preview address, the host builds preview links from it. The admin's preview, MCP's preview links, `dotnet aronia cs preview`, and the assistant all open the right site's front end. When a site has no preview address, those surfaces say so instead of building a link. See [Live preview](/docs/topics/preview).

## In the admin

With more than one site, the site switcher in the panel lists each site plus **All sites** for users who can access several.

- Today, the list of requests (changesets), and search follow the selected site.
- Media, People, and System cover every site.
- The page tree belongs to one site. Under **All sites**, the admin asks you to choose one. The panel still lists media and the types whose entries may be shared.

When you create an entry of a type marked `[AllowedIn]`, the admin picks its site automatically if only one is allowed, uses the currently selected site if allowed, or prompts you to choose when multiple sites are allowed and none is selected (such as under **All sites**).

Uploading a file of an asset type marked `[AllowedIn]` follows the same rules. The media library prompts above the upload list, and an asset field on a shared entry prompts below the field. A shared entry's required reference can target only shared entries, so **Create new…** lists only shareable types; an optional reference can point to a site-specific entry.

A changeset can hold entries from several sites, and the admin's list of requests shows which sites each one touches. See [The admin UI](/docs/editor-guide).

## Adding and removing sites

Sites are added and removed through the [schema plan](/docs/topics/schema-migrations). Adding a site is a safe step that applies automatically.

Removing a site is refused while any of its entries are live, scheduled, or referenced from outside the site, or while a shared entry has a variant in a locale only that site has. Once clear, removal is a destructive step when something is stored for the site; when nothing is stored for it, the step isn't destructive and applies at startup.

Removing a site deletes its entries and their history, revokes its read and preview tokens, removes grants limited to it, and removes it from webhooks' site filters (a webhook filtered only to it is disabled). The entry rows of shared entries stay, but removal deletes shared entries' documents (and the locale row) in locales no remaining site has, and that deletion can happen even when the step is judged non-destructive because the destructiveness check does not count orphan locales. See [Add a second site](/docs/how-to/add-a-site) and [Remove a site](/docs/how-to/remove-a-site).

## When to use separate installs instead

Content model changes and Aronia upgrades ship to every site in an install at once, and sites share a database, user list, and media library. An administrator without a site limit manages all of them.

| Setup | Best for |
| --- | --- |
| Several sites in one install | One organization's related sites (brands, markets, or sub-sites) managed by the same team, sharing content, and moving on the same model schedule. |
| Separate installs | Unrelated tenants (such as different customers) or teams whose content model must move independently. |

Two settings always apply across every site: assets are served from one origin (`Aronia:Media:BaseUrl`), and approval rules (four-eyes and who may approve) apply alike to every site. You can still limit approval requirements to specific sites with `Aronia:Approvals:Sites`.

Source: https://getaronia.com/docs/topics/sites
