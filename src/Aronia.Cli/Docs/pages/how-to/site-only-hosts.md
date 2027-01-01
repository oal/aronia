# Serve the site from site-only hosts

Run a Razor site on dedicated hosts, without the admin UI or APIs, using a read-only database user.

> **At a glance**
>
> Site-only hosts apply only to `Aronia.Razor` sites on PostgreSQL; headless front ends are already separate processes, and SQLite runs in one process. Both hosts run from the same container image, with `Aronia:Roles=site` restricting what `MapAronia()` maps.
>
> - `site` cannot be combined with `web` or `worker`, and a site-only host performs no database writes or migrations. It can serve only once a CMS host has prepared the database and [created the signing keys](/docs/how-to/site-only-hosts#3-share-the-keys); until then it answers 503. A missing Data Protection key only logs an error and breaks form antiforgery tokens and visitor sign-in. Pages still serve.
> - Set `Aronia:Admin:Origin` on the site-only host so the admin can embed previews, and point both hosts at the same database and [blob store](/docs/how-to/site-only-hosts#2-configure-the-site-only-host).
> - Probe `/__aronia/health/live` and `/__aronia/health/ready` instead of `/health/*`, which belong to the site on a [site-only host](/docs/how-to/site-only-hosts#4-probe-the-right-health-endpoints).
> - [Deploy the CMS host first](/docs/how-to/site-only-hosts#5-deploy-the-cms-host-first) when upgrading Aronia; site-only hosts keep no [in-memory page cache](/docs/how-to/site-only-hosts#caching-across-replicas) by default, so purge your CDN via a `revalidate` webhook on publish (or shorten `s-maxage`).

A site rendered with `Aronia.Razor` usually runs in the same host as the CMS. You can also run the same app a second time as a [**site-only host**](/docs/topics/razor#site-only-hosts) that serves only the public site. Use a site-only host when you want to:

- keep `/admin`, sign-in, `/api`, and `/mcp` off the public network on an internal hostname for editors;
- scale or restart the public site separately from the CMS;
- connect the public site to PostgreSQL as a read-only database user.

Site-only hosts are for Razor sites. A headless front end (Astro, TanStack Start) is already a separate process that reads the Query API.

Site-only hosts require PostgreSQL. [SQLite storage](/docs/how-to/sqlite) runs everything in a single process.

This guide assumes the CMS host is set up as in [Deploy Aronia to production](/docs/how-to/deploy).

## What a site-only host serves

Setting `Aronia:Roles` to `site` makes a host site-only.

> **Warning: Do not combine site with other roles**
>
> You cannot combine `site` with other roles: `site,worker` or `site,web` stops the host at startup.

| Serves | Doesn't serve |
| --- | --- |
| The site's pages, page endpoints, `sitemap.xml`, `robots.txt`, and your app's own endpoints and static files | `/admin`, sign-in and OAuth, `/mcp`, and the Authoring API |
| Previews, under `/__aronia/preview` | The Query API and health checks at `/api` and `/health`: on this host those paths belong to the site |
| The Query API, images, and health checks, under `/__aronia` | Background work: webhooks, jobs, event handlers, scheduled publishing, and search indexing |

A site-only host makes no changes to the database. It does not run system migrations or apply the schema plan, and it performs no writes while serving requests:

- Read and preview tokens used only on a site-only host do not have their last-used timestamp updated.
- Image transforms not yet in the transform cache are generated in memory (up to 64 MB, least recently used) and are not written to the cache. If there is no capacity to encode an AVIF, the host sends WebP instead and does not queue a background encode.

The CMS host's `worker` role still runs the search index, scheduled publishing, and all other background work. That holds in production, or on a database that is not restored. On a non-production host over a restored database, jobs, webhooks, embeddings, and event handlers that do not run when restored stay off until you adopt the database with `aronia env adopt`.

## 1\. Create a read-only database user

A site-only host can use the CMS database user, or you can restrict it to `SELECT` only. After the CMS host has started against the database at least once so the `aronia` schema exists, connect as the user that owns Aronia's tables (`aronia_owner` here) and run:

```sql
CREATE ROLE aronia_site LOGIN PASSWORD '…';
GRANT USAGE ON SCHEMA aronia TO aronia_site;
GRANT SELECT ON ALL TABLES IN SCHEMA aronia TO aronia_site;
ALTER DEFAULT PRIVILEGES FOR ROLE aronia_owner IN SCHEMA aronia GRANT SELECT ON TABLES TO aronia_site;
```

The last statement grants `SELECT` on tables added by future Aronia versions, provided the owner creates them when running migrations. Aronia's own tests run a site-only host with these exact grants to verify pages, page endpoints, feeds, search, images and transforms, read tokens, and previews.

If you passed another schema to `UsePostgres(…, o => o.Schema = …)`, use that schema name instead. If your templates read your own tables (for example, with [EF Core](/docs/how-to/ef-core)), grant `SELECT` on those tables too.

## 2\. Configure the site-only host

Publish one build and run it from the same container image for both hosts. Point both hosts to the same database and [blob store](/docs/how-to/blob-storage) (the same S3 bucket, Azure container, or shared disk folder; object storage is easier across separate machines).

The examples below show a site with one origin. The CMS host uses its normal configuration, with its own hostname and the site's origin:

```text
Aronia__Environment=production
Aronia__Identity__Issuer=https://cms.example.com
Aronia__Sites__main__Origin=https://www.example.com
Aronia__Sites__main__Indexable=true
```

The site-only host adds the `site` role, connects as the read-only user, and sets the admin origin:

```text
Aronia__Environment=production
Aronia__Roles=site
ConnectionStrings__aronia=Host=db;Database=aronia;Username=aronia_site;Password=…
Aronia__Sites__main__Origin=https://www.example.com
Aronia__Sites__main__Indexable=true
Aronia__Admin__Origin=https://cms.example.com
```

A site with a host per locale (`UrlStrategy.HostPerLocale`) has no site-level origin. On both hosts, drop `Aronia__Sites__main__Origin` (and any site-level `Aliases`) from the examples above. Set one origin per locale instead, on both hosts:

```text
Aronia__Sites__main__Locales__en__Origin=https://www.example.com
Aronia__Sites__main__Locales__nb__Origin=https://www.example.no
```

Use your site's locale codes in place of `en` and `nb`. Keep `Aronia__Sites__main__Indexable=true` as shown. A host-per-locale site named under `Aronia:Sites` fails startup outside development and test until every locale has an origin.

`Aronia:Admin:Origin` specifies which admin origin can show this site's previews in the admin; if unset, it falls back to `Aronia:Identity:Issuer`. The site-only host does not need `Aronia:Identity:Issuer` because it does not sign anyone in.

`Program.cs` stays the same because `Aronia:Roles` controls what `MapAronia()` maps.

> **Warning: A site-only host needs a Razor site**
>
> However, the host must configure a Razor site: running with `Aronia:Roles=site` and no `AddRazorSite<App>()` stops the host at startup.

Route `www.example.com` to your site-only hosts and `cms.example.com` to the CMS host. For a host-per-locale site, route each locale's origin host to your site-only hosts instead. You can run as many site-only hosts side by side as you need. Both the admin preview and the links returned by MCP's `preview_link` use the site's origin automatically. Set [`Aronia:Sites:{site}:PreviewUrl`](/docs/how-to/set-up-preview) on the CMS host only if you want previews to go elsewhere.

If your site has [forms](/docs/how-to/contact-form#on-site-only-hosts) or [statistics](/docs/how-to/statistics#razor-on-site-only-hosts), the site-only host also needs a token to send submissions and counts to the CMS host.

## 3\. Share the keys

Both kinds of host sign and verify the same tokens and cookies, so they need the same keys.

### Cursor and image signing keys

The CMS host creates these keys at startup and stores them in the database. A site-only host reads them and never creates new ones.

> **Warning: Site-only hosts return 503 until the CMS host creates the keys**
>
> Until they exist, the site-only host treats the database as unprepared and returns `503`. If you set `Aronia:Query:CursorKey` or `Aronia:Media:SigningKey` yourself, set the same values on every host.

### ASP.NET Core Data Protection keys

By default, the CMS host keeps its key ring in the database and creates the first key at startup. A site-only host reads the ring and never creates keys. If the CMS host stores keys elsewhere using `PersistKeysTo…`, configure the site-only host the same way. Without a key, a site-only host logs an error, and form antiforgery tokens and visitor sign-in fail.

Data Protection also isolates keys by application name, which defaults to the app's content root path. Hosts running from the same image share the same path. If you run them from different folders, call `SetApplicationName(…)` with the same name on both.

## 4\. Probe the right health endpoints

On a site-only host, `/health/live` and `/health/ready` are ordinary site paths. Probe these endpoints instead:

- `GET /__aronia/health/live`: the process responds.
- `GET /__aronia/health/ready`: the database responds and is ready for this build.

Keep probing the CMS host at `/health/live` and `/health/ready`.

A site-only host's readiness check does not wait for workers or check event consumers. It reports:

| State | When | Status |
| --- | --- | --- |
| Healthy | The database responds and has applied this host's content model. | `200` |
| Degraded | The database has applied a different content model, newer or older, during a deploy. | `200` |
| Unhealthy | The database doesn't respond, no CMS host has prepared it yet, it lacks a system migration this build needs, or it has applied a content model this build can't read. | `503` |

## 5\. Deploy the CMS host first

A site-only host notices when the database's content model changes, so you can deploy the hosts in either order in most cases. Deploying the CMS host first is the better order, and it is required when the Aronia version changes:

| Site-only host build | Behavior |
| --- | --- |
| Same as the CMS host's | Served as usual. |
| Newer (deployed first) | Read as they were stored, until the CMS host applies the new schema plan. |
| Older (not deployed yet) | Served. A page of a type it doesn't know returns `503`, never `404`. If a field it reads was removed, its pages aren't cached. |
| Applied a content model this build can't read | `503` with `Retry-After` until the matching host is deployed. |
| Newer Aronia version with a system migration the database doesn't have | `503` with `Retry-After` until the CMS host starts on the new version and migrates the database. |

On each release:

1. Deploy the CMS host and wait until `/health/ready` is healthy.
2. Deploy the site-only hosts.
3. If templates changed, purge your CDN. Publishing content does not require this purge, as described below.

See [Upgrade Aronia](/docs/how-to/upgrading) for the rest of a version upgrade.

## Caching across replicas

By default, a site-only host keeps no page cache in memory: `Aronia:PageCache:Megabytes` is `0` until a size is set. If you set it, each replica keeps its own page cache in memory, purged by following the event log. [Caching](/docs/topics/caching) explains what the Razor host's page cache, a headless front end's page cache, and a CDN keep, how a publish clears them, and when to use which.

Pages from a site-only host include `Cache-Tag` and `Cache-Control` headers for a shared cache or CDN in front of them. A public page defaults to `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60`. [Cache headers and tags](/docs/ref/cache-headers) lists every value. To purge the CDN on publish, register a `revalidate` [webhook](/docs/topics/webhooks) on the CMS host that sends the affected cache tags to an endpoint that purges your CDN by tag; [Put a CDN in front](/docs/how-to/cdn#3-purge-by-tag-on-publish) has the steps.

## Send statistics to the CMS

Because a site-only host does not write to the database, it forwards collected statistics to the CMS host over HTTP using a service token. See [Turn on statistics](/docs/how-to/statistics#razor-on-site-only-hosts).

Source: https://getaronia.com/docs/how-to/site-only-hosts
