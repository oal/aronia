# 02 Architecture

## Shape

Aronia is a set of NuGet packages that you host in your own ASP.NET Core app ([ADR 0002](../adr/0002-library-hosted-in-your-app.md)).
Your project owns its `Program.cs`, its content types and its extensions. Aronia owns the domain core, storage,
the APIs and the background work.

```
            ┌──────────── your ASP.NET Core host ─────────────────────────────────────────┐
 websites ─▶│ Query API ─┐                                                             │
 (SSR)      │               ├─▶ read model (published documents, routes) ──┐               │
 CLI ──────▶│ Authoring API┤                                             │               │
 MCP hosts ▶│ MCP endpoint ─┼─▶ Operation executor ─▶ Domain core ────────┼─▶ PostgreSQL  │
 admin ────▶│ Auth (OAuth) ─┘     (authz, tx, dry run,  (entries, changesets,             │
 (later)    │                      idempotency, events)  schema, policies)                │
            │ Workers: event dispatch · webhooks · scheduled publish · jobs · indexing ───┼─▶ Blob store
            └─────────────────────────────────────────────────────────────────────────────┘
```

A small site can have a [SQLite file](#sqlite-storage) in PostgreSQL's place. Storage is behind one contract (`IStorage`, in the core), which
`Aronia.Postgres` and `Aronia.Sqlite` keep; where the spec describes tables, locks and statements, it describes Postgres, the reference.

- **Every write goes through the operation executor.** It authorizes, opens the transaction, runs the operation,
  writes events to the event log in the same transaction, and commits. For a dry run it rolls back instead. Nothing
  writes content tables from anywhere else, including extension modules.
- **Reads take two paths.** Authoring reads go through the domain core, which applies authorization and draft
  overlays. Query API reads hit the precomputed read model directly, with a minimal policy check (site, visibility).
  This keeps the hot path short ([ADR 0013](../adr/0013-projected-published-documents.md)).

## Hosting

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.AddAronia(cms => cms
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")!)
    .AddContentModel<SiteModel>()          // generated registry of content types in that assembly
    .AddSite<MainSite>()                   // site definition in code; its origin from configuration
    .ConfigureModel<NewsPage>(m => m.AllowChild<PressRelease>())   // typed rules, never strings (not built yet)
    .UseFileSystemBlobs("./data/blobs")    // or .UseS3Blobs(...), .UseAzureBlobs(...)
    .AddMcp(mcp => mcp.WithTools<SeoTools>())
    .AddModule<NewsletterModule>());       // not built yet: today .AddOperations(...), 10's Modules

var app = builder.Build();
app.MapAronia();   // /api/authoring/v1, /api/query/v1, /oauth/*, /mcp, /.well-known/*
app.Run();
```

- `MapAronia()` maps every surface with sensible prefixes. Each surface can be mapped on its own (`MapAroniaQuery()`,
  `MapAroniaAuthoring()`, `MapAroniaMcp()`) to put it on another host name or port, or to leave it out.
- **Sites are declared in code, host names in configuration.** The site's id, locales and root come from code, and
  where it is public per environment (its origin, its aliases and whether it may be indexed, `Aronia:Sites:{site}`;
  [03](03-content-model.md#sites)) from `appsettings.{Environment}.json` or the environment. A restored production
  database therefore never brings production host names into a developer's machine or a staging host (a recurring
  chore in CMSs that keep host names in the database; [ADR 0029](../adr/0029-site-host-names-in-configuration.md)).
- Configuration lives under the `Aronia` section and is validated at startup. Every map entry point (`MapAronia()`
  and each surface mapped on its own) first runs every options validator registered through `IValidateOptions<T>`
  with `ValidateOnStart()` (hosting, identity, admin, assistant, rate limits, forwarded headers, and a module's own),
  gathers all the failures (an unparsable value too: the binder's conversion error becomes one of the lines) into one
  `AroniaStartupException` listing one failure per line (each with the key and an example), logs the list as one critical message and stops with a non-zero exit code without a stack trace: a
  misconfiguration never limps along and never stops at just the first setting. The validators are the only place a
  rule is written; checks that used to throw from constructing the rate limiter, forwarded-headers setup or site
  origins report failures there too. Outside development, a host logs one warning for what is likely wrong without
  stopping it: a multi-site host whose sites lack origins ([03](03-content-model.md#sites)) and connections that go unencrypted outside a private
  network ([09](09-security.md#unencrypted-connections)) at startup; at the first
  request, forwarding headers from an address that isn't a known proxy ([09](09-security.md#identity)); and the first
  refused anonymous Query API reader ([06](06-api.md#rate-limits)). Today it holds `Aronia:Environment`
  (`development`, `test`, `staging` or `production`; defaults from the hosting environment), `Aronia:EnvironmentName` (M10-B: the
  environment's name a database is stamped with, the kind when unset; [11](11-dx-testing.md#environment-sync)),
  `Aronia:Sync` (M10-B: the sources this environment pulls content from; `PushFrom`, the environments that may push to it; M10-B2: `RequireScrub`, whether its own change
  feed always scrubs personal data, on by default outside development, and `MaxResponseBytes`) and `Aronia:Authoring:DevelopmentToken`
  (development only). The connection string is passed to `UsePostgres(…)`, normally from
  `ConnectionStrings:aronia`. Since v1 the host's two connection pools share one budget, weighted for a read-heavy
  CMS: the Query API's reads get about three quarters and operations (writes, the worker) the rest. The default budget follows
  the host's processors (those its container's CPU limit allows): 6 a processor, at least 10 and at most 65 (12 on two
  processors, 9 reads and 3 operations; 50 and 15 at the most), which leaves room under Postgres's default `max_connections`
  of 100 for the wake-up listener, maintenance and backups. Each busy connection keeps 10 to 20 MB of the database server's
  memory until it closes, and more connections than the processors serve make nothing faster: with the earlier default of
  65, a small Postgres ran out of memory under a burst of reads that 10 connections served as fast (#184). A burst then
  waits for a pooled connection instead of making the server refuse connections to everyone or run out of memory. No read holds
  a connection while it waits for another ([06](06-api.md#query-api)), a preview that merges its layers included, so waiting is all it does. An
  operation that reads through the Query API (the statistics of missing pages) waits for a read's connection while it holds its own, and nothing waits the other way. An idle
  pooled connection closes after a minute, in every pool Aronia opens (`Connection Idle Lifetime` in the connection string overrides it, and a longer `Connection Pruning Interval` lengthens it), so a burst's
  memory goes back soon after. `Maximum Pool Size` in the connection string sets the budget (split the same way), and so does
  `UsePostgres(…, o => o.MaxConnections = n)`; a budget under 3 (2 for operations, 1 for reads) stops the host.
  `Aronia.Search.Vector` and `Aronia.Assistant` each keep a pool of their own of at most 2 beside it, and the event consumers' claims one of 3 (one each
  for the search indexer, the webhook dispatcher and vector search): a claim holds its connection while the consumer works
  through its batch and writes on an operations connection, so the loops never take the connections an editor's save needs. The keys
  the system keeps for itself are made at startup and read from the reads' pool, since an operation that needs one holds its own
  connection already (#426). Startup logs a warning, and `system.status` (`connections`, which `aronia
  doctor` checks) reports it, when the budget plus the listener and the claims exceed the server's `max_connections` less its
  reserved slots. `Aronia:Identity` is checked too: outside development, `AllowLoopbackClients` set to
  true, or no `Issuer` (the host's public base URL, else taken from each request's `Host` header), stops the host;
  so do (M8-A) passwords without built-in users, a provider name that isn't lower case letters, digits and dashes, a
  provider with half its settings, role mappings without a role claim or naming an undefined role, and both
  `Aronia:Identity:Oidc` and a provider named `oidc`.
- As built (M6-A): `UseFileSystemBlobs(root)` (Aronia.Core) keeps blobs on disk, and `UseNetVips()`
  (`Aronia.Media.NetVips`) adds image probing and transforms. Worker settings live under `Aronia:Jobs`,
  `Aronia:Webhooks`, `Aronia:Retention` and `Aronia:Media`; `MapAronia()` also maps `/health/live` and `/health/ready`.
- The sites a host serves are declared in the model assembly (`[Site("main", "en")]`, so the manifest lists them)
  and added with `AddSite<MainSite>()`.

### Kept plans

Postgres plans a statement again each time it runs, and for a page of the site that took longer than reading it. The Query API's lookups
over what is published are therefore prepared, and each connection keeps one plan for each: the page at a path, redirects,
breadcrumbs, routes, singletons and referenced entries. `KeptPlans` (`Aronia.Postgres`) reads them.

- **Only lookups by key.** A listing, a search, the tree's walk and anything else with the reader's own filter or limit is planned
  with its values, as before. A plan made without them read up to 1 500 times as much on 100 000 pages (a search: 66 blocks became 101 000), and
  Postgres picks that plan by itself once such a statement is prepared, so they aren't. Nor is a preview's: its statements
  name its layers and can carry its documents.
- **Only statements whose text is always the same.** A prepared statement stays on its connection until that closes, so a referenced entry or a
  singleton read for a request that selects fields, whose text is written after them, is planned each time, and so are documents by id.
- **Lookups sent with other reads** (a page's document with its routes) are kept as they are alone. They come last in their batch, as the
  settings they are planned with hold until its end, and only they are prepared.
- **What a connection holds:** a statement is prepared on a connection when it was also read within the last minute, so a page asked for now and then costs no
  extra round trip. There are about ten in all, some 2 MB of the server's memory per connection. Operations, the worker and event consumers prepare nothing.
- **When a site grows**, a plan stays as it was made until Postgres next analyzes the tables, which autovacuum does about a minute after many rows
  changed. After an import into an almost empty database, some lookups read a whole index until then (up to 23 000 blocks instead of 44 on 20 000 pages);
  their answers are right. Planning each time has the same window, with other lookups. `ANALYZE` ends it at once.
- **When tables change** (a migration, a schema plan, another host's), Postgres plans again by itself. If a returned column changed its
  type, a prepared statement fails once on each connection; the lookup is then read again without it, and its answer is the same.
- **The connection string wins:** a `plan_cache_mode` in its `Options` is kept, and statements are planned as it says. `Max Auto Prepare` turns on
  Npgsql's own automatic preparation, which Aronia leaves off, since it would prepare the listings and searches too.
- **To turn it off**, put `Max Auto Prepare=0` in the connection string, or `UsePostgres(…, o => o.PrepareStatements = false)`. Npgsql's
  multiplexing turns it off too.
- **Behind a pooler nothing is prepared**, the tree's walk included. One that hands each transaction to any server can run a prepared statement on a
  server that has another under its name. The host asks each new connection once for the server's process id: PgBouncer gives its clients
  ids of its own, and the first difference turns preparing off. For a pooler that passes the server's id on, set `PrepareStatements = false`.
- **To prepare behind PgBouncer anyway**, set `PrepareStatements = true`, `max_prepared_statements` above 0 in PgBouncer and `No Reset On Close=true` in the
  connection string. Without `max_prepared_statements`, reads fail or **answer with another statement's rows**. The connection string's
  `No Reset On Close` is for the operations, which share PgBouncer's servers with the reads (below): in PgBouncer 1.21 their reset drops the statements it counts on, and most reads fail.

### Connections without a reset

Npgsql resets a pooled connection each time it is taken again: one statement (`DISCARD ALL`), or seven once it holds prepared ones. **The Query API's connections aren't
reset** (`NoResetOnClose`, set on their pool whatever the connection string says), as a read leaves nothing behind.

- **A read sets nothing for longer than its transaction:** only `SET LOCAL` or `set_config(…, true)`, temporary tables with `ON COMMIT DROP`, and no session locks or `LISTEN`. A new
  read must keep to that: `ReadConnectionTests` looks at the connection after each kind of read. Settings from the connection string are the connection's defaults, and stay.
- **However a read ends,** Npgsql rolls back a transaction left open when the connection is closed. That isn't part of the reset.
- **Other pools are reset** as before, unless the connection string says otherwise: operations, event consumers, and those of modules and of an app's own code. None of them uses the reads' connections.
- **Behind PgBouncer** reads need no reset either: in session mode a server is the connection's own until it closes, and in transaction mode a
  reset went to whichever server came next.

### One process, two host names (M19)

A host with a [Razor front end](07-frontend.md#the-razor-front-end-m19) serves the site and the CMS. They share a host name, or have one
each. Configuration says which: the site's origins (`Aronia:Sites:{site}:Origin`, or one per locale) and the CMS's
(`Aronia:Admin:Origin`, else the issuer's). Set `Aronia:Identity:Issuer` to the CMS's name too: sign-in, its links and the OAuth
metadata are at the issuer's name, so the CMS answers there as well when it is another.

- **The same origin, or either one unset** (development on one localhost address): everything answers on every host name, and
  the CMS's addresses can't be pages ([03](03-content-model.md#reserved-addresses-m19)).
- **An origin each:** each host name answers its own only. The admin, the Authoring and Query APIs, sign-in, MCP and
  `/.well-known` answer on the CMS's, so `/admin` on the site's is the site's to use. The site's pages answer on the site's, so
  their scripts never run on the admin's origin.
- **Each locale and each site by itself.** With a host per locale, or several sites in one host, the one on the CMS's origin shares
  it, and every other host name is its site's alone.
- **Any other name**, such as the IP address a load balancer probes, gets the site's pages and the health checks (`/health`). It gets
  the CMS's APIs only where a site shares an address with the CMS.
- The app's own endpoints and static files answer on every host name, except that what an endpoint renders as the site's (a
  `SitePageResult` or `SiteFragmentResult`) is a 404 on the CMS's where the site has another (or the failure's own status, where
  it is the app's error page). The endpoint's handler has run by then. One that must not run there at all takes
  `Aronia.AspNetCore`'s `RequireHostName` with the one host name it should answer on: it answers on no other, a name with a port
  wins over the same name without one, and a name with a port matches the request scheme's default port when the Host header names
  none. `RequireHostName` names one host per endpoint; a second call replaces the first, as with ASP.NET Core's `RequireHost`.
  It matches an internationalized name in either its Unicode or its ASCII form (`xn--…`), and an IPv6 address as `[::1]`; use it
  rather than `RequireHost`, which throws on IPv6 hosts. What a module maps through `IAroniaEndpoints` is the CMS's, so it can't be
  a page of the site.

The host goes by the `Host` header, so a proxy in front must pass it on. A name .NET can't read (`xn--a`, `!c!c-`, or an `xn--` name
with a label like `pr--12` beside it) is a 400 with an empty body at every address. An internationalized name may be configured in either form (`blåbær.example.com` or `xn--…`). In development, the local developer signs in at
`localhost` only: to try two host names, use `http://localhost:5180` for the CMS and `http://127.0.0.1:5180` for the site.

### Site-only hosts (M19)

A site with a Razor front end can also run in a second host on the same database. It is the same app with one setting,
`Aronia:Roles=site`, which stands alone (`site,worker` is refused at startup). It keeps the admin off the public network, and lets the
site scale and restart apart from the CMS ([09](09-security.md#a-site-and-the-admin-on-one-host-name)).

| Serves | Doesn't serve |
|---|---|
| the site's pages, sitemap and `robots.txt`, the app's own endpoints and static files | `/admin`, sign-in, `/mcp`, the Authoring API |
| previews, under `/__aronia/preview` | `/api`, `/health` and the rest at their usual addresses, which are the site's here |
| the Query API, images and health checks, under `/__aronia` | webhooks, jobs, scheduled publishing, search indexing: any background work |

**It changes nothing in the database:** it doesn't migrate it, applies no schema plan, and works with
[a database user that may only read](#a-database-user-that-may-only-read). What it would have written, it does without: a read or
preview token used here alone has no "last used", and an image transform that isn't in the cache is made here and kept in memory
(64 MB, the last used ones). An AVIF there is no room to encode right now is sent as WebP, and isn't queued.

With the [statistics module](10-platform.md#statistics) it sends its counts to the host with the CMS over HTTP, as a JavaScript front end does
(`Aronia:Statistics:Forward:Url` and `:Token`), and writes none itself; without those settings it counts nothing. With forms on Razor (`Aronia.Forms.Razor`) it sends
form submissions to the CMS with `Aronia:Forms:Forward:Url` and `:Token` (a service token with `forms:submit`), waiting at most ten seconds.

It reads which content model the database has applied every ten seconds and, with a [page cache](07-frontend.md#the-page-cache), what was published. So the hosts can be deployed in
either order, the CMS's first being the better one, and the only one when the Aronia version changes:

| The site-only host's model is | Pages |
|---|---|
| the applied one | as always |
| newer (it was deployed first) | read as they were stored, until the CMS's host has applied the plan |
| older (it wasn't deployed yet) | served, without what only the newer model knows, and each field to the readers both models admit ([04](04-schema.md#applying-plans)); a page of a type it doesn't know answers 503, never 404, and so does one that [queries by a field](#hosts-on-an-older-model) only the applied model restricts. If a field it reads was removed, pages aren't cached |
| one this version of Aronia can't read | 503 with `Retry-After`, until it can |
| of a newer Aronia version, with a system migration the database doesn't have | 503 with `Retry-After` from when it starts, until the CMS's host is deployed: on such an upgrade, deploy that one first |
| for a database no CMS host has prepared | 503 with `Retry-After`, until one has |
| of an older Aronia version than has upgraded the database | a running host goes on; one that starts [is refused](#rolling-back-aronia), and one that was still waiting for the database logs why and stays at 503 |

`/__aronia/health/ready` is unhealthy while pages answer 503 for want of the database or a manifest it can read, and degraded while the model is newer or older; `/__aronia/health/live` is healthy whenever the host runs.

#### A database user that may only read

The site-only host needs `SELECT` on Aronia's tables, also on those a later version adds. Once the CMS's host has
started, as the user it connects as (`aronia_owner` here), which owns the tables:

```sql
CREATE ROLE aronia_site LOGIN PASSWORD '…';
GRANT USAGE ON SCHEMA aronia TO aronia_site;
GRANT SELECT ON ALL TABLES IN SCHEMA aronia TO aronia_site;
ALTER DEFAULT PRIVILEGES FOR ROLE aronia_owner IN SCHEMA aronia GRANT SELECT ON TABLES TO aronia_site;
```

The host with the CMS makes the keys both need when it starts: those that sign cursors and image URLs, and the ASP.NET Core Data
Protection keys in `data_protection_keys`. A site-only host reads them and never makes one. While the first are missing, the
database counts as not prepared (503). With no Data Protection key it logs an error, and pages with a form and visitors' sign-in
fail; it happens only when the CMS's host keeps its keys somewhere else (`PersistKeysTo…`), and then this one must too. Hosts
that run from different folders read each other's form tokens and cookies only with the same `SetApplicationName(…)`.

#### Deploying one

1. Publish one build and run it twice. Give both the same database, the site-only host as its [own user](#a-database-user-that-may-only-read)
   if you like, and the same blob store (for files on disk, the same folder; S3 or Azure is easier across machines).
2. Configure the host with the CMS as usual, with both origins:

   ```ini
   Aronia__Identity__Issuer=https://cms.example.com
   Aronia__Sites__main__Origin=https://www.example.com
   Aronia__Sites__main__Indexable=true
   ```

3. Configure the site-only host:

   ```ini
   Aronia__Roles=site
   Aronia__Sites__main__Origin=https://www.example.com
   Aronia__Sites__main__Indexable=true
   Aronia__Admin__Origin=https://cms.example.com     # whose admin may show this site's previews
   ```

4. Send `www.example.com` to the site-only host and `cms.example.com` to the other. Probe `/__aronia/health/ready` and `/health/ready`.
5. On a release, deploy the host with the CMS first, then the site-only host, and then purge the CDN, as for any change to the
   templates. Publishing content needs no such purge: pages carry cache tags ([07](07-frontend.md#the-razor-front-end-m19)).

The admin's preview pane and preview links go to the site's origin on their own (`Aronia:Sites:{site}:PreviewUrl` overrides
it, [03](03-content-model.md#sites)). Several site-only hosts can run side by side.

### SQLite storage

A small site can keep its content in a SQLite file instead of Postgres, inside the host's process: no database server to run, back up and
upgrade, and about the memory of one less service ([ADR 0036](../adr/0036-sqlite-as-a-second-storage-provider.md)). It is
supported and **new**: no production site has run on it yet.

```csharp
builder.AddAronia(cms => cms.UseSqlite("/data/aronia.db") /* … */);
```

`dotnet new aronia --storage sqlite` makes a project with it. Postgres stays the default.

**Choose Postgres** for more than one host process, a deploy without a pause, many people editing at once, or anything in this table:

| A site on SQLite gives up | |
|---|---|
| A second process on the database | No replicas, no separate worker, no [site-only host](#site-only-hosts-m19), and no tool that writes to the file |
| A deploy without a pause | The old host stops before the new one starts |
| Writes at the same time | They queue. A publish of hundreds of pages makes other writers wait for it. Reads of published content never wait. What needs a session (looking up a token, a preview, an image, a read in the admin) waits for one when `MaxConnections` writers are queued. When a token or a cached image was last used is noted only when nobody writes just then |
| A handler's own commits | Once an [event handler](10-platform.md#event-handlers) has written itself (queued a job, say), its operations commit with it and not one by one. The next ones see what they wrote; the site's reads (`SiteReader`, the Query API) see it when the handler is done |
| [Vector search](10-platform.md#search) | It needs pgvector. Full-text search works, with word forms in 28 languages, but only English has stop words. A hyphenated word, an address or a file name is found by its parts, not whole |
| Text fields in a language's order | Titles and `[Sortable]` text fields sort by the language's alphabet through stored sort keys ([05](05-storage.md#sort-keys-497)); other fields keep their own order |
| Fast filters on list fields | Filtering on a list of references or values reads every document of the type |

The host refuses to start with something that can't work, and says why: a second process, another role than `web,worker`, both storages, vector
search.

#### Options

`Aronia:Storage:Sqlite` in configuration, or `UseSqlite`'s second argument, which wins:

| Option | Default | |
|---|---|---|
| `Durability` | `Full` | `Full`: a confirmed publish survives a power cut. `Normal`: a power cut can undo the last seconds, and the file stays sound. For disks where each commit costs 10 ms or more |
| `MaxConnections` | 16 | Sessions at once, and as many reads beside them |
| `LockTimeout` | `00:00:45` | How long startup waits for the old host to let go of the file |
| `Backup:Schedule` | `45 2 * * *` (UTC), off in development | When `storage.backup` runs: cron, an interval such as `12h`, or `off` |
| `Backup:Folder` | `backups` beside the database | Where the copies go |
| `Backup:Keep` | 7 | How many are kept |

#### Where the file lives

Give the database a folder of its own, on a local disk, outside the web root. Beside `aronia.db` come `aronia.db-wal` (the log: the newest commits are in it),
`-shm`, `-lock`, `-before-upgrade-…` and `backups/`. The files are readable by the host's user only (mode 0600 outside Windows), also a database
put there from a copy, which loses other users' access when the host starts. Network file systems (NFS, SMB) aren't supported: their locks don't hold, and `aronia doctor` warns.
Connections read the file through a 256 MiB memory map; a disk read error, or a file another process truncated, can end the process instead of returning a SQLite error.

In a container, **mount the folder, not the file** (a file mounted alone is refused), keep the uploads in it too, and run one container:

```yaml
services:
  cms:
    image: registry.example.com/site
    volumes: ["data:/data"]          # /data/aronia.db, /data/blobs, /data/backups
    stop_grace_period: 40s           # the host has up to 30 s to finish, then lets go of the file
    deploy: { replicas: 1, update_config: { order: stop-first } }
```

A rolling deploy, which starts the new host and waits until it is healthy before it stops the old one, can't work. The new host waits `LockTimeout` for
the file, then gives up. What opens the database by itself, such as the sample's `bootstrap-token` and `recovery-link`, runs while the host is stopped.

#### Backup, restore, upgrade

- **Backup.** The job `storage.backup` copies the database while the site runs (`aronia jobs run storage.backup` makes one now) and checks the copy.
  It is on by default outside development. A copy on the same disk helps against mistakes, not against losing the disk: copy the backup folder and
  the uploads (`blobs/`) to another machine as well. Don't copy `aronia.db` itself while the host runs: the newest commits are in the log. A
  snapshot of the whole file system at one moment is fine. A host that stopped cleanly has moved the log into `aronia.db`, also while the
  [EF Core bridge](10-platform.md#on-sqlite-storage)'s pooled connections of the app's still hold the file; if something was still reading it, it says
  so in its log, and `aronia.db-wal` goes with the copy.
- **Restore.** Stop the host, copy a backup to `aronia.db`, start the host. Remove `aronia.db-wal`, `aronia.db-shm` and `aronia.db-journal` first, whichever are there: they belong to the
  database you replace, and can ruin the copy. If you forget the first two, the host moves the old log aside (to `aronia.db-wal-replaced`, kept for 30 days) when the
  file is a copy it made. A journal, which only another tool or a first start that was cut off leaves, it can't tell from the copy's own. The
  [pre-deploy check](04-schema.md#checking-before-a-deploy) follows the same header rule: it ignores a log beside a copy and warns that startup
  moves it aside, and reports a nonempty journal as unchecked. In an environment other than the one
  it was made in, the copy starts in [restored mode](11-dx-testing.md#environment-sync).
- **Deleted people.** A backup holds what the database held that night, so a person's deletion reaches the backups only as they rotate (`Backup:Keep`). `storage.backup` also
  removes what an upgrade or a restore left beside the database once it is 30 days old. Copies elsewhere are yours to remove; after a restore, delete again who was deleted since.
- **Upgrade.** A new version of Aronia changes the schema when it first starts, and copies the database first, to a file named after the two versions of the schema
  (`aronia.db-before-upgrade-3-to-5`). An upgrade that fails on the way keeps its copy when it is started again. To go back, stop the host, put that copy back as
  `aronia.db` (as under Restore) and start the old version. What was published in between is lost. One copy is kept, for at most 30 days while `storage.backup` runs. Without room for a copy,
  the host upgrades without one and says so in its log. A file from a newer version is refused, unless [`Aronia:Storage:AllowNewerDatabase`](#rolling-back-aronia) is set.
- **Doctor.** `aronia doctor` reports the newest backup, the size of the file and its log, the room on the disk, and a network file system.

#### Moving to Postgres, or back

Use [environment sync](11-dx-testing.md#environment-sync): start a host with the same model and an empty database on the other storage, name the old site as a
source, and run `aronia sync pull`. `scripts/e2e-sqlite.sh` does it both ways and compares every page.

1. On the old host: make a role with `sync.readPersonalData`, grant it to the person whose token the new host uses, and set
   `Aronia:Sync:RequireScrub=false`. Otherwise personal data arrives scrubbed.
2. On the new host: `Aronia:Sync:Sources:old:Url` and `Token` (a token of the old host with `content:read`, of someone who reads
   all its content: the old host's change feed gives that token the signed URLs of members-only files, step 4), and `AllowPrivateNetworks=true` when the old host is on the same machine or a private network
   (outside development only public addresses are asked). Whoever pulls needs `content.backdate`, or every page counts as first published today.
3. `aronia sync pull --from old`, until it says there is nothing more.
4. `aronia sync files`, until it says no file still falls through (it counts every source's), then stop the old site. A pull doesn't copy files: each falls through to
   the old site the first time it is asked for, and the old site will be gone. Copying the folder of uploads doesn't move them either, since the
   new site keeps each file under a key of its own ([10](10-platform.md#removing-files)), and with S3 or Azure there is no folder. A file it reports
   `refused` is members-only there and the token in step 2 may not read it: give the new host one that may. Images' sizes and
   formats aren't fetched: the new site renders them from the files.

| Comes over | Stays behind |
|---|---|
| What is published, in every locale, with its ids, its place in the tree, first publish times and visibility | Drafts, open changesets and their schedules |
| The assets in use, and their files (step 4) | Earlier versions, the event log, uploads that aren't published |
| | Users, passkeys, grants, tokens, webhooks, OAuth connections |
| | Redirects from pages' old addresses. Make those you need as redirects in the content |

Publish or drop the drafts first, invite people again, and set up webhooks again (those in configuration need nothing). `aronia export` and `aronia
apply` move a few types or one site.

#### On a small machine

**Give a site of some thousand pages 384 MB or more, and 256 MB at the least.** With 10 000 pages, editors at work and large images uploaded, the host needs about 220 MB
([numbers](../perf/sqlite.md#in-little-memory)). In 256 MB without swap it does all of it, with little to spare; in 192 MB it is killed.

- **The template's host uses one collector heap that gives memory back** (`ServerGarbageCollection` false and `System.GC.ConserveMemory` 9 in its
  project, as the samples do; `DOTNET_gcServer=0` and `DOTNET_GCConserveMemory=9` do the same for a host built without them). With Postgres beside it on two
  processors and 576 MB for the host, it ended a round of everyday work at 187 MB instead of 292 MB, and 263 MB instead of 375 MB on a desktop without a
  limit: a container's limit alone doesn't keep the server collector small. Single requests were as fast; 16 readers at once took a sixth longer on
  two processors, and twice as long on 32. A host on a large machine serving bursts of readers sets `ServerGarbageCollection` true and leaves out
  `ConserveMemory`.
- `DOTNET_TieredPGO=0` saves about 30 MB more, for slower code. It doesn't make 192 MB enough.
- `DOTNET_GCHeapHardLimit` doesn't help: most of what is needed isn't the heap.
- Large images cost the most at once. Where memory is short, upload smaller ones.
- **With Postgres on the same machine**, most of what the database server needs beside its shared buffers is per connection, 10 to
  20 MB each while it is busy. The default budget follows the processors (above), so a two-processor server opens 12. With 10, Postgres
  stayed under 200 MB serving 16 readers at once; with 65 it ran out of memory in 384 MB. Set `Maximum Pool Size` lower still if the
  database has less.

A small computer with a slow disk or an SD card hasn't been tried. Each commit waits for the disk, so measure before you choose one.

## Packages

### .NET (NuGet)

| Package | Contents | Depends on |
|---|---|---|
| `Aronia` | The metapackage a host installs (2026-12-08): no assembly, only dependencies on the packages every site runs together, so a host references `Aronia` plus the optional packages it uses. The layers stay separate packages so their boundaries hold. | Core, Postgres, AspNetCore, GraphQL, Identity, Admin, Mcp |
| `Aronia.Abstractions` | Attributes, field value types (`Ref<T>`, `RichText`, `Components<T>`, `Asset<T>`, …), extension interfaces. Ships the source generator and analyzers. This is what a content-model project references. | – |
| `Aronia.Core` | Domain: schema registry, entries, variants, versions, changesets, validation, policies, operation catalog and executor, plans. No ASP.NET, no Npgsql. | Abstractions |
| `Aronia.Postgres` | Storage, system-schema migrations, read-model projection, event log, job queue | Core, Npgsql |
| `Aronia.Sqlite` | [SQLite storage](#sqlite-storage) for a site in one process: `UseSqlite(path)`, its own system-schema migrations, full-text search on FTS5, the `storage.backup` job. The metapackage doesn't bring it; a host on SQLite alone references it with `Aronia.AspNetCore` and the packages it uses, and gets no Npgsql unless it adds the assistant | Core, Microsoft.Data.Sqlite |
| `Aronia.AspNetCore` | `AddAronia`/`MapAronia`, Authoring and Query APIs (REST and, since M9-B1, GraphQL), OpenAPI, ProblemDetails, rate limits (M10-A: the core's `RateLimiter` applied per surface with `RequireRateLimit`), health | Core, GraphQL |
| `Aronia.Identity` | Users, passkeys, OIDC sign-in, OAuth 2.1 authorization server (our own over the token store, [ADR 0023](../adr/0023-v0-authorization-server-over-the-token-store.md)), API tokens | Core, AspNetCore |
| `Aronia.Mcp` | Remote MCP server (Streamable HTTP) on the official C# MCP SDK | Core, AspNetCore, Identity |
| `Aronia.GraphQL` | Read-only GraphQL on the query engine (M9): the schema written from the manifest (the writer in `Sdl/` is compiled into the model generator too, which commits `aronia.graphql`), Hot Chocolate's parser and validator (no executor), variables coerced, limits and the cost budget, documents compiled to the engine's selection, introspection in development. As built (M9-B1): packed; part of the Query API (`Aronia.AspNetCore` depends on it and serves `/api/query/v1/graphql`) | Core |
| `Aronia.Admin` | The review and approval web UI at `/admin` (`AddAdmin()`, M8-C): the built `packages/admin` bundle, embedded; from v2 the admin ([13](13-admin.md)) | AspNetCore, Identity |
| `Aronia.Assistant` | *M22, designed:* the admin assistant ([08](08-agents.md#the-admin-assistant-m22)): `AddAssistant()`, the loop, the `anthropic` and `openai` chat clients over HTTP, the turn endpoint, budgets and `assistant_usage`; its UI is the admin's own. Not in the `Aronia` metapackage | Core, AspNetCore, Postgres, Microsoft.Extensions.AI.Abstractions |
| `Aronia.Media.NetVips` | Image transforms (WebP, AVIF since M10-A within its budget, focal-point crops), the header checks against decompression bombs | Core |
| `Aronia.Media.Thumbnails` | Thumbnails of PDFs and videos in the media library, by the system's `pdftoppm` and `ffmpeg` | Core |
| `Aronia.Blobs.S3`, `Aronia.Blobs.Azure` | Blob stores (the file system store is built in): S3 and S3-compatible stores on `AWSSDK.S3`, Azure Blob on `Azure.Storage.Blobs` with `Azure.Identity` ([10](10-platform.md#media); the v0 gap phase) | Core |
| `Aronia.Search.Vector` | pgvector embeddings, hybrid search, embedding-provider interface. As built (M10-A): `AddVectorSearch()`; embeddings from a Microsoft.Extensions.AI `IEmbeddingGenerator` (an OpenAI-compatible endpoint and Ollama built in over HTTP), chunked per entry and locale by an event consumer, `mode=semantic` and `mode=hybrid` on the Query API's search ([10](10-platform.md#search)); packed | Core, Postgres, Microsoft.Extensions.AI.Abstractions |
| `Aronia.Assistant` | The admin assistant (M22-B, [08](08-agents.md#the-admin-assistant-m22)): `AddAssistant()`, the turn endpoint and loop, the `anthropic` and `openai` clients over HTTP (or the host's own `IChatClient`), `assistant_usage` and budgets. Not in the `Aronia` metapackage | Core, AspNetCore, Postgres, Microsoft.Extensions.AI.Abstractions |
| `Aronia.Statistics` | The optional [statistics module](10-platform.md#statistics): `AddStatistics()`, the endpoint counts arrive at, counting and its job, the `statistics.*` operations. Its stores are in `Aronia.Postgres` and `Aronia.Sqlite`; a host without the module has none of its tables | Core, AspNetCore |
| `Aronia.EntityFrameworkCore` | EF Core beside Aronia (2026-12-08, [10](10-platform.md#ef-core-beside-aronia)): what the bridge does on either storage: `db.Published<T>(MainSite.Definition, locale)` (or a site id known at runtime) with typed `Field` reads on the read model's indexes, and `Entry` through the generated reader; reads only. A host references the package for its storage | Core, Microsoft.EntityFrameworkCore.Relational |
| `Aronia.EntityFrameworkCore.Postgres` | The bridge on Postgres storage: `UseAronia()` on `UseNpgsql`'s options, `Ref<T>` as a `uuid` column | EntityFrameworkCore, Postgres, Npgsql.EntityFrameworkCore.PostgreSQL |
| `Aronia.EntityFrameworkCore.Sqlite` | The bridge on SQLite storage (2026-12-25): `UseAronia()` on `UseSqlite`'s options; the app's tables in a file of their own, Aronia's attached read-only | EntityFrameworkCore, Sqlite, Microsoft.EntityFrameworkCore.Sqlite.Core |
| `Aronia.Razor` | The Razor front end (M19-B, [07](07-frontend.md#the-razor-front-end-m19)): `AddRazorSite<App>()`, `PageTemplate<T>` and `ComponentView<T>`, the site's endpoints, the page head, image and rich text components, the preview routes and the overlay's script (the build of `packages/razor`, embedded), and the analyzer for types nothing renders. Typed reading in process, the query included, isn't tied to it and is in `Aronia.Core` (`Aronia.Reading`, M19-A). Not in the `Aronia` metapackage | Core, AspNetCore |
| `Aronia.Testing` | Testcontainers Postgres, template-database cloning, plan seeding, fake clock, an in-memory host; since M10-A a second shared server with pgvector (`AroniaPostgres.GetVectorAsync()`, `StartAsync(…, server:)`) for vector search tests; `AroniaSqlite.UseInTests()` runs the hosts on [SQLite files](11-dx-testing.md#net-aroniatesting) instead | all, and both storage providers |
| `Aronia.Aspire.Hosting` | Aspire resource for an Aronia host and its front end | – |
| `Aronia.Templates` | `dotnet new aronia` (host + content model + front-end starter) | – |
| `Aronia.Cli` | The `aronia` CLI as a .NET tool; from v1 (M10-C2) also native AOT single-file binaries for linux-x64, linux-arm64, osx-arm64 and win-x64 (the release workflow) | Protocol only |

### npm

| Package | Contents |
|---|---|
| `@aronia-cms/client` | A zero-dependency, fetch-based client that runs on Node, Bun, Deno, workers and edge runtimes. Typed by the generated module. |
| `@aronia-cms/richtext` | AST types and utilities, plus `toHtml`, `toPlainText`, `toMarkdown` and `fromMarkdown` |
| `@aronia-cms/preview` | Framework-free preview: the handshake routes and HttpOnly cookie, exit, the SSE bridge, the badge and editing overlay, `editable` attributes |
| `@aronia-cms/react`, `@aronia-cms/vue`, `@aronia-cms/svelte`, `@aronia-cms/astro` | Component lists, rich text renderers, image component, visual-editing attributes, preview bridge (`@aronia-cms/astro` is also Astro's adapter: middleware, catch-all page helpers, the content layer loader) |
| `@aronia-cms/tanstack-start`, `@aronia-cms/nuxt`, `@aronia-cms/sveltekit` | Framework adapters: route resolve, template registry, preview handshake, revalidation endpoint |
| `@aronia-cms/testing` | Playwright fixtures (per-worker changeset isolation, seed plans) |
| `aronia` | The CLI binary for JS projects (wraps the native binary, like esbuild): `npx aronia-cms`. Its optional dependencies `@aronia-cms/cli-<os>-<cpu>` (linux-x64, linux-arm64, darwin-arm64, win32-x64) each hold one native binary. From v1. |
| `@aronia-cms/razor` (private, not published) | The entry that bundles the preview overlay for `Aronia.Razor`, which embeds its build (M19-B) |
| `@aronia-cms/admin` (private, not published) | The review and approval UI's source (Vite, React, TanStack Router and Query); `Aronia.Admin` embeds its build |

As built (M6-B): `@aronia-cms/client`, `@aronia-cms/richtext`, `@aronia-cms/preview`, `@aronia-cms/react` and `@aronia-cms/tanstack-start`
(the Vue and Svelte packages and the other adapters come later; the `aronia` npm wrapper came in M10-C2). M10-C1 added
`@aronia-cms/astro` (the Astro adapter and components, [07](07-frontend.md#per-framework)) and `@aronia-cms/testing` (Playwright
fixtures, [11](11-dx-testing.md#front-end-aronia-cmstesting)); `pnpm pack` stamps them like the others. `Aronia.Aspire.Hosting` (on Aspire 13.6) and `Aronia.Templates` ship with the other NuGet packages, all at one
version: `dotnet pack` with `-p:Version=` stamps every package, and the template pins that version in the project it
writes (its `Directory.Packages.props`, local tool manifest, `package.json` and skill). The NuGet workflow
(`.github/workflows/nuget.yml`, run by hand) packs both kinds and publishes npm's first (`scripts/publish-npm.mjs`), so the template is
never out before the npm packages it pins;
`scripts/e2e-template.sh` packs everything into a local feed and npm tarballs; `node scripts/pack-npm.mjs <version>
<folder>` packs the npm packages at the NuGet packages' version (each `workspace:*` dependency becomes that version).
As built (M10-C2): the `aronia` wrapper (`packages/aronia-cms`) resolves `@aronia-cms/cli-<platform>-<arch>` among its installed
optional dependencies and runs its binary with the same arguments, streams and exit code (`ARONIA_CLI_PATH` overrides;
an unsupported platform, or a skipped optional dependency, is a message naming the other ways to install);
`pack-npm.mjs` gives it its platform packages at the same version, and `node scripts/pack-cli-npm.mjs <version>
<binaries> <folder>` packs one platform package per native binary. The release workflow
(`.github/workflows/release.yml`, run by hand) builds the binaries, the npm packages, the checksums and the
package-manager manifests into a draft GitHub release ([08](08-agents.md#install-and-connect)).

As built (M8-C): `Aronia.Admin` (`AddAdmin()`, which adds identity) serves the review UI at `/admin` from embedded
resources, not static web assets: one call works in any host (no `wwwroot`, no static-files middleware ordering, no
Razor SDK in the package), and the files ship inside the DLL (their size is in [13](13-admin.md#build-and-test)). The bundle is
never committed: building or packing `Aronia.Admin` builds `packages/admin` with pnpm when its output is missing or older
than its sources, and embeds `packages/admin/dist`. `Aronia.Razor` does the same with `packages/razor`, the preview pane's script,
and `Aronia.Forms` with `packages/forms-admin`, its section in the admin. Building Aronia from source therefore needs Node and pnpm; a project that uses the packages doesn't. `AddIdentity()` is idempotent, so `AddMcp()` and `AddAdmin()` both add it. The host's own
pages (`/admin`, `/auth/*`, `/oauth/*`) and the paths problems and tools give (`approvalPath`, `stepUp`) assume the host
at the root of its origin: a `PathBase` (the host mounted under a sub-path behind a proxy) isn't supported for them (the
bundle's asset URLs, its router's base and its calls are root-relative). Serve the host on its own origin, or a
subdomain (`cms.example.com`); supporting a sub-path means threading the base through the bundle, the identity pages and
every path the core returns, which waits for a need.

As built (M7): `Aronia.Identity` (`AddIdentity()`) and `Aronia.Mcp` (`AddMcp()`, which adds identity) register their
surfaces in DI (`IAroniaEndpoints`), so `MapAronia()` maps `/oauth/*`, the `/.well-known` metadata and `/mcp` when the
host added them. `Aronia.Mcp` is on `ModelContextProtocol.AspNetCore` 2.4; `Aronia.Identity` signs people in with ASP.NET
Core's OpenID Connect handler and keeps users, authorizations and tokens in the system schema. As built (M8-A): it adds
built-in users on ASP.NET Core Identity's passkey handler and password hasher (`AddIdentityCore` over a read-only
store of ours; every write goes through the domain core's `UserAccounts`), the sign-in, invitation and recovery
pages (`/oauth/signin`, `/auth/*`), one OpenID Connect scheme per provider, and `SmtpEmailSender` on MailKit; the core
owns the user rules, `IEmailSender` and the development sender, and the `users.*` and `roles.list` operations. Since
M8-A2, `AddIdentity()` also declares the `users.recovery` job (queued account emails — recovery links people asked
for, invitations and administrator recovery links — go out from the worker's scheduler, not the request), since M8-B1
the `oauth.registrations` job (unused dynamic registrations), and its startup checks refuse `Aronia:Access:Grants` entries that grant one user twice (two spellings of an address, say) or grant no roles. Behind
a reverse proxy, the per-IP throttles need the proxy named in `Aronia:ForwardedHeaders` (`KnownProxies`,
`KnownNetworks`), which puts ASP.NET Core's forwarded headers middleware first ([09](09-security.md#identity)).

Codegen lives in the CLI (`aronia codegen`), not in an npm package. One tool reads the manifest for every
language.

## Processes and roles

- One process type. `Aronia:Roles` turns the **web** surfaces and the **worker** loops on or off. The default is
  both, so a small deployment is a single container. (As built, `Aronia:Roles` is `web,worker` by default; the worker
  role runs scheduled publishing, runs, the search indexer, the webhook dispatcher and sender, and the jobs scheduler,
  which runs blob and transform-cache cleanup as jobs; the web surfaces are mapped by the host either way.) The third
  role, **site**, stands alone: a [site-only host](#site-only-hosts-m19). With [SQLite storage](#sqlite-storage) one process has both roles: that is the only
  shape staging and production accept.
- The worker loops are:
  - event dispatch (webhooks, cache purge, search indexing);
  - scheduled publishing;
  - jobs;
  - blob and transform-cache cleanup.
- All workers are safe to run on many instances: they claim rows with `FOR UPDATE SKIP LOCKED`, take advisory
  locks for singletons, and wake on `LISTEN/NOTIFY` with a polling fallback. A notification that arrives while a loop works starts
  another pass at once. After a failed pass a loop waits for its interval whatever would wake it, so that a failing database isn't asked in a tight loop.
- **v0 runs as a single replica.** The web role isn't yet safe to scale out: remote MCP sessions are stateful and
  live in one process (elicitation needs the session's stream), and the token cache (10 seconds) is per replica, so a
  revoked token can read for that long on another one (a write asks the database, [09](09-security.md#identity)). Everything else is shared through Postgres: since the v0 gap
  phase that includes the ASP.NET Core Data Protection key ring (`data_protection_keys`, wired by `AddAronia` unless
  the host chose its own repository), so the OIDC sign-in's state, correlation and nonce cookies stay valid across a
  restart, a redeploy or a second replica. Persist the blob directory (`UseFileSystemBlobs`) on a volume, so uploaded
  files survive a redeploy. Replicas must share Data Protection's application name (by default the content root path;
  `SetApplicationName` fixes it when they differ).
- The system schema (Aronia's own tables) migrates at startup under an advisory lock, before any hosted service starts
  (Aronia's startup work runs in `IHostedLifecycleService.StartingAsync`, so ASP.NET Core's Data Protection, which
  reads its key ring when it starts, finds `data_protection_keys` on a fresh database). Content-model changes are
  different: a pending schema plan is applied according to policy, which defaults to non-destructive changes only
  outside development (see [04 Schema](04-schema.md#applying-plans)).
- <a id="waiting-at-startup"></a>**A start waits for what another host holds.** Nobody waits for an HTTP answer then, so the schema apply
  doesn't give up: while another operation holds what it needs (a long publish holds the publish lock), it is run again until it gets
  through or the host is told to stop, whatever `Aronia:Storage:EntriesWait` says. A warning names what is held after about 5
  seconds and then about every 30. The other locks of a start:
  - The migrations' lock and the sort keys' lock wait as long as it takes, and say nothing.
  - The schema lock, which every start takes for a moment and holds while it applies a plan, waits as long as it takes. A warning
    comes after 5 seconds and then every 30. On SQLite this is the wait for whoever writes, and part of the apply's own.
  - The locks around the Data Protection key, the tokens, and the modules' own tables are held for moments. A host that waits 30
    seconds for one of them (on SQLite, some wait as long as it takes) doesn't start.

  **An orchestrator's own limit on a start still applies.** A startup probe or a deploy's health timeout that runs out restarts or
  gives up on a host that is only waiting, so allow for the longest publish or plan.
- **The first read path is warmed before the host is ready.** After the schema plan (on a site-only host, once it has found the
  database ready for this build and run its other startup tasks), a host that maps the site or the Query API reads the root page of its first served
  site through the query engine once, as a visitor without groups sees it (`StartupReadWarmup`). The read compiles the
  read path for the first visitor and changes nothing: a site-only host's read-only user is enough, and it touches no
  page cache, statistics or rate limit and holds no connection. It has a two-second limit; no site or published page, a
  pending schema plan and a failing read are all fine, and a failure is logged at most once. A host that maps only the
  Authoring API does neither.

### Very many entries at once

Postgres has room for a fixed number of locks, by its `max_locks_per_transaction`, `max_connections` and `max_prepared_transactions`.
An operation that writes more entries than a quarter of the three multiplied (1,600 with Postgres' default settings: 64 × 100 / 4) takes one lock over all
entries instead of one each ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#many-entries-179)). It can be a schema
plan that recomputes a type's routes or documents, the publish of a large changeset, or a new path or visibility for a page with a large section below it.

- **No setting is needed** for it to work, whatever the number of entries.
- **Writes wait until it is done**: every write that locks an entry that exists already (saves, publishes, moves, writes into changesets, and their
  dry runs), of other entries too. Creating an entry doesn't. Beside a 2,000-page publish (about 2.6 seconds), four editors of other pages saved 31
  times instead of about 1,900. Writes wait for a turn without a connection, in the order they came; in its turn a write waits in the database's queue
  for up to two seconds, holding no entry, then for its entries for less than half of `deadlock_timeout` (a third of the host's connections for operations take turns at once); after `Aronia:Storage:EntriesWait` (30 seconds) in all a write answers
  `unavailable`/`entriesBusy` with `Retry-After` (any other wait for another operation ends the same way, as `changesetBusy` or `writeBusy`,
  [ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#waiting-730)). A plan's run waits as long as it takes. The site's reads have connections of their own, and the
  admin's reads, files and tokens not seen before have the two thirds left. Saves of the entries the operation locked one by one before it took the
  one lock (for a changeset publish whose pages' sections tip it over, every entry in the changeset) wait on connections, as they did before.
  A plan over 40,000 pages takes about a minute, so deploy such a change when few people edit.
- **To let editors save meanwhile**, raise `max_locks_per_transaction` on the Postgres server (it takes a restart) until a quarter of the product above is more
  than the entries: 1,700 for 40,000 with 100 connections. Each lock takes a few hundred bytes of shared memory.
- **`unavailable`/`lockTableFull`** means the server had no room for a lock all the same, as other databases and applications on it
  share the room. Nothing was changed. Try again, or raise the setting.
- **Upgrade every host first.** A version of Aronia from before this lock doesn't know it, so while such a host still runs, a draft saved on it can be
  lost to any operation this large: a model change, a large changeset's publish, a move of a large section. On a site of this size, run none of them
  until every host runs the new Aronia.

With [SQLite storage](#sqlite-storage) there is one writer at a time, and none of this applies.

### Hosts on an older model

Another host can apply a newer content model while this one runs: a rolling deploy, or the CMS's host deployed before a site-only one.
So every host, whatever its roles, looks every ten seconds which model the database has applied (only reading), and goes by it without a
restart. What that means for content is in [04](04-schema.md#applying-plans). With [SQLite storage](#sqlite-storage) there is
one process and nobody else to apply a model, so nothing looks.

| The applied model is | Reads | Writes and background work | `/health/ready` |
|---|---|---|---|
| the host's own | as always | as always | healthy |
| newer, every step since expand-compatible | go on, by both models, finding a renamed field by its applied key | go on; a renamed field isn't written here, and documents, sort keys and search are written in the applied model's shape | healthy |
| newer, with a step that isn't | go on, by both models | none | unhealthy (a site-only host: degraded, and its pages aren't cached) |
| one this version of Aronia can't read | 503 | none | unhealthy |
| older: the host's own plan waits | by the applied model | writes are refused (`schemaPending`); scheduled publishing and the search indexers wait | unhealthy (a site-only host: degraded) |

- **Not ready** takes the host out of a load balancer, which sends its traffic to the replicas on the newer model. `/health/live` stays
  healthy: a restart wouldn't help, as a host that starts beside such a model is refused.
- **No writes and no background work** is what that refusal means for a host that already runs. Every operation that writes is
  `unavailable`/`schemaAhead` (but `schema.*`, which say what changed), and scheduled publishing, runs, jobs, event handlers, webhooks
  and the search indexers take nothing new. What is due, queued or halfway waits in the database for a host on the newer
  model: a scheduled changeset stays scheduled, a run goes on from its last checkpoint once its lease is out, and an event handler's attempt is rolled back
  without being counted. A job that was already running ends as it does; an operation it calls after that is refused, and the job's own retries apply.
- **A manifest this version can't read** (it isn't valid here, or has a kind a newer Aronia added) makes content `unavailable`/`schemaAhead`
  on the Query API, the site's pages, images and files, the Authoring API's content reads and the [EF Core bridge](10-platform.md#ef-core-beside-aronia)'s queries. The host logs why once, tries again every time it looks, and
  goes on by itself when it can read what is applied. The bridge's `d.Field(...)` reads by the applied model's keys and
  sort rules as the Query API does; a field the applied model removed, or one it can't be told apart, is refused naming
  the field and saying this host runs an older model once this host has followed the plan. Until it notices the plan
  (`SchemaFollower` checks every ten seconds), a renamed field reads as null.
- **A field's rules are both models'.** A reader gets a field when both admit them ([09](09-security.md#visibility-m20)). Changing it takes the
  permission of each (`[RequiresPermission]`), at any depth. It is personal data when either says so (`[PersonalData]`): withheld from the
  assistant and scrubbed by sync, with the newer model's placeholder where it has one. A webhook's stored deliveries are shown by the fields of both models, and
  a page of a type only the newer model has keeps that type's minimum visibility when a publish here recomputes it. Adding `[PersonalData]` has no step in the schema
  plan: the manifest is applied and recorded all the same, which is what the other hosts look at, and they go on as beside any compatible change.
- **Documents are stored in the applied model's shape.** A host on the applied model projects a type's published and draft documents again when a plan renames
  a field, and an older host that has followed it and still writes stores what it projects (published and draft documents, sort keys, and the search indexed
  from them) under the applied keys too, stamped with the applied manifest's hash, so a host on that model finds it in filters, sorts, counts and search
  ([04](04-schema.md#applying-plans)). Query reads on the older host compile its fields by the applied key as well, while answers keep its own field names and
  the deprecated aliases; the EF Core bridge does the same. Versions and drafts keep their stored values, read through the key history. Until the older host has
  followed the applied manifest (at most ten seconds), what it writes is in its own shape; an edit and publish of the entry, or a plan that rebuilds the type's
  documents, puts it right.
- **A read goes by one model from start to end**, a batch, a GraphQL request and a page with all of its reads included, also when another model is applied meanwhile.
- **The site's own queries** (typed reads, so Razor pages too) that sort, filter or count by a field the host's model gives the reader and only
  the applied one restricts are `unavailable`/`schemaAhead`, a page 503: the code was right for its model, and is again once it is deployed.
  A caller of the Query API is told `usage`/`fieldHidden`, as on any host.
- These 503 answers carry `Retry-After: 10`, and nothing caches them.
- **After a release that changes who may read something, purge the CDN once every host runs the new model.** Applying the plan purges what it changed,
  but until its next look (ten seconds at most) another host goes by its previous rules, and a CDN may keep what it answers then.

For up to ten seconds after a plan is applied, a running host may not have seen it yet. The search indexers and the webhook dispatcher look
each time they take events, and go by the applied model, not the host's own.

### Rolling back Aronia

A new version of Aronia can bring migrations of the system schema, and there are none that go back. So a host **refuses to start on a
database a newer version has upgraded**: one whose record has any migration this build doesn't know. It says which ones, what it knows itself
and the setting below, before it applies or writes anything. It is the same on Postgres (`system_migrations`) and SQLite (the file's
`user_version`), and for a [site-only host](#site-only-hosts-m19), which only reads the record. A migration of your content model is another
matter ([04](04-schema.md#applying-plans)).

To go back to the older version, put back a backup from before the upgrade. Or start it on the upgraded database anyway:

| Setting | Default | |
|---|---|---|
| `Aronia:Storage:AllowNewerDatabase` | `false` | Starts on a database a newer version has upgraded, and logs a warning each time. In the environment: `Aronia__Storage__AllowNewerDatabase=true` |

The older version's statements weren't written for that schema: they may fail, or write what the newer version doesn't expect. Use it when the
release's migrations are known to leave what the older version uses alone (they add a table, say), and remove it once the newer version runs
again. Until then `aronia doctor` warns (`systemSchema`).

If an older build than stored sort keys publishes or saves drafts on this database, its new rows have no keys and rows it updates keep
their old ones while the `sort.keys` marker still says the keys are current. Before a build with stored sort keys starts again, delete the
`sort.keys` row from `system_keys`; at startup it rebuilds every document's title and `[Sortable]` text field keys and the find keys.

**In a rolling deploy** only a start is refused. An older replica that runs when the first new one migrates the database keeps running
until it is replaced. If it restarts in the middle of the deploy (a crash, a node drained), it is refused, unless it has the setting: the deploy then goes on
with the replicas that are left. `aronia doctor` warns of such a replica too.

**Not every upgrade can be a rolling deploy.** A migration that writes the tables of documents anew needs every host of the older version stopped
first: one that is still running can answer a listing that waited for the rewrite as if there were no entries, and caches can keep that answer
([05](05-storage.md#document-heads)). The release notes say when.

**A database from 0.1.0-preview.18 or earlier** goes through 0.1.0-preview.19, the last release with the migrations that the baselines replaced
([05](05-storage.md)). A later version refuses it and says so, without changing anything.

## Technology choices

| Concern | Choice | Notes |
|---|---|---|
| Runtime | **.NET 10 LTS** (supported until Nov 2028) | Move to .NET 12 LTS when it ships (Nov 2027). C# 14. |
| Web | ASP.NET Core minimal APIs, `TypedResults` | Endpoints generated from the operation catalog |
| OpenAPI | `Microsoft.AspNetCore.OpenApi` (3.1) plus our own transformers | The spec is generated, committed and diffed in CI |
| Data access | Npgsql (Microsoft.Data.Sqlite for SQLite) + explicit SQL + source-generated row mappers | No ORM in the core ([ADR 0009](../adr/0009-explicit-sql-no-orm.md)) |
| Database | **PostgreSQL 18+** | `uuidv7()`, JSONB, `ltree`, FTS, `pg_trgm`, optional `pgvector`. Or [SQLite](#sqlite-storage) with FTS5, for a small site in one process ([ADR 0036](../adr/0036-sqlite-as-a-second-storage-provider.md)) |
| JSON | `System.Text.Json` with source generation | camelCase, no reflection on the hot path |
| Auth server | Our own, over the token store ([ADR 0023](../adr/0023-v0-authorization-server-over-the-token-store.md)) | OAuth 2.1 with PKCE and CIMD (built); DCR, the device flow and client credentials in M8-B, on the same tables and token kinds. Not OpenIddict, which would need custom stores on Npgsql. |
| Passkeys | ASP.NET Core Identity passkey support (.NET 10) | Behind our own minimal user store |
| MCP | `ModelContextProtocol.AspNetCore` (the official C# SDK) | |
| CLI | `System.CommandLine`, native AOT | |
| GraphQL | Hot Chocolate (MIT) | Parsing, validation, persisted operations. Execution is delegated to our query planner, which a spike must prove before v1 commits to it. |
| Images | NetVips (MIT) over libvips (LGPL-2.1, loaded dynamically), with `NetVips.Native` binaries | Fast, low memory, real WebP/AVIF. Not ImageSharp: its Six Labors Split License requires a paid licence for larger companies, and recent versions enforce a licence key at build time. That is the wrong burden to pass on to everyone who installs Aronia. AVIF depends on libheif's encoders in the native build, so it must be verified per platform with WebP as the fallback. |
| Telemetry | OpenTelemetry (traces, metrics, logs) | Activity sources per operation |
| Local orchestration | Aspire | Postgres, the host and the JS front end in one `aspire run` |
| Tests | xUnit v3, Testcontainers, Playwright | |

## Cross-cutting rules

- **Source-generated, trim-friendly core.** Content-type metadata, serializers, validators and operation bindings
  come from source generators. There is no runtime reflection over user types. The CLI is trim-safe from the first commit and ships as native AOT from v1. A
  headless host can be published as [native AOT](#native-aot) too, as an opt-in.
- **The clock is injectable** (`TimeProvider`) everywhere. Schedules and expiry are testable.
- **One version for everything.** All NuGet and npm packages and the CLI share one SemVer version. The CLI and SDK
  read the server's version and catalog hash from `GET /api/authoring/v1/meta` and warn when they are incompatible.
- **No hidden global state.** No static service locators. Extension modules get services through DI only.

## Starting faster: ReadyToRun

Most of a host's start is the runtime compiling code it is about to run. The hosts the template and the samples make can be
published with [ReadyToRun](https://learn.microsoft.com/dotnet/core/deploying/ready-to-run), compiled ahead for one platform: the
published host is ready in about two thirds of the time, for larger assemblies ([numbers](../perf/v1.md#readytorun)). Naming the
platform turns it on:

```sh
dotnet publish -c Release -p:PublishFor=linux-x64
```

A publish without it is portable, and runs wherever the runtime does. With it the output has only that platform's native libraries
and **runs only there**: `linux-x64` output doesn't start on arm64, or on Alpine, whose C library is musl. Name the platform the
host will run on, not the one that builds it (`linux-arm64`, `linux-musl-x64`, `linux-musl-arm64`, …). A build, `dotnet run`,
`aronia dev` and tests are as before.

- Where restore is a step of its own (a Dockerfile), give it the property too: it fetches the compiler and the runtime packs,
  from nuget.org or a source that has them. A `publish --no-restore` after a restore without it fails.
- The output folder has the platform in it (`bin/Release/net10.0/linux-x64/publish/`); `-o` names your own.
- The property sets `RuntimeIdentifier` in the host's project. Don't use `-r` instead with locked restore: it reaches every
  referenced project, and their lock files have no section for the platform. Without one, `-r` compiles the host ahead too.
- [Native AOT](#native-aot) takes precedence: a project with `PublishAot` is left as it was.

The project lines are these, and a site made before the template had them adds them to its host project:

```xml
<PropertyGroup>
  <RuntimeIdentifier Condition="'$(PublishFor)' != ''">$(PublishFor)</RuntimeIdentifier>
  <PublishReadyToRun Condition="'$(RuntimeIdentifier)' != '' And '$(PublishAot)' != 'true'">true</PublishReadyToRun>
</PropertyGroup>
```

**With a locked restore** (the template's `ContinuousIntegrationBuild=true`), `packages.lock.json` needs a section for the platform,
or the restore fails with `NU1004`. List the platforms you publish for, run `dotnet restore` and commit the lock file; musl and
arm64 are platforms of their own, so each is listed:

```xml
<RuntimeIdentifiers>linux-x64</RuntimeIdentifiers>
```

Listing them makes every restore, a plain one too, download their runtime packs (hundreds of megabytes unpacked). To fetch them
only for a publish that names a platform, add, as the samples' hosts do:

```xml
<Target Name="NoRuntimePacks" BeforeTargets="ProcessFrameworkReferences" Condition="'$(RuntimeIdentifier)' == '' And '$(PublishAot)' != 'true'">
  <PropertyGroup>
    <EnableRuntimePackDownload>false</EnableRuntimePackDownload>
    <EnableAppHostPackDownload>false</EnableAppHostPackDownload>
  </PropertyGroup>
</Target>
```

Without a lock section or locked restore, `-p:PublishFor=` works as is, but its restore writes the platform's section into the lock
file and the next plain restore takes it out again.

### Multi-core JIT

`AddAronia` starts the runtime's multi-core JIT profile by default: the methods the last start compiled are compiled on
background threads while the host starts. It calls `ProfileOptimization.SetProfileRoot` and `StartProfile` for the host even
if the application already started its own profile, replacing it. The profile is in the platform's local application data
folder, under `aronia/jit` (`~/.local/share/aronia/jit` on Linux), one file named after the host's entry assembly.
`Aronia:JitProfile` or `ARONIA_JIT_PROFILE` (the environment variable wins, even when empty) names another directory, or
turns it off with `0`, `false` or `off`; `1`, `true`, `on` or an empty value uses the default. When the local application
data folder isn't available, it doesn't start. Tests (`Testing`, `testhost` or an entry assembly ending in `Tests`),
`schema check` and native AOT hosts don't start it. If the directory can't be made or written, the host starts without the
profile.

## Native AOT

A headless host (the APIs, the admin, identity and MCP, with the front end somewhere else) can be published as a native AOT
binary. It is an opt-in and never the default; set it in the host's project:

```xml
<PublishAot>true</PublishAot>
```

`dotnet publish` then needs the platform's native toolchain (on Linux clang and zlib's headers) and writes a binary for the
system it runs on. Set it in the project, not as `-p:PublishAot=true`: a property on the command line reaches every project built
from source, a source generator included, which can't take it.

| | |
|---|---|
| Supported | What `Aronia` brings (Core, Postgres, AspNetCore, GraphQL, Identity, Admin, Mcp), `Aronia.Assistant`, `Aronia.Statistics`, `Aronia.Media.NetVips`, `Aronia.Media.Thumbnails`, `Aronia.Search.Vector`, `Aronia.Sqlite`, `Aronia.Blobs.S3` and `Aronia.Blobs.Azure`. They build with `IsAotCompatible`, so a trim or AOT warning in one fails its build |
| Not supported | The Razor front end (`Aronia.Razor` finds templates by reflection) and the EF Core bridge (`Aronia.EntityFrameworkCore` and its two storage packages build types at runtime). `AddRazorSite` and `UseAronia` say so as a warning in a project with `PublishAot` |

The host's own code has to be AOT-safe as well, and so do the packages it adds: JSON through source-generated contexts (as a
[job's input](10-platform.md#jobs-with-input-m18-a) already is), and endpoints without reflection (ASP.NET Core's request delegate
generator, which `PublishAot` turns on, covers the usual minimal APIs). The build and the publish warn about the rest; treat those
warnings as errors. The setting also turns reflection-based JSON off in `dotnet run`, so a missing context shows in development. GraphQL is no obstacle: only Hot Chocolate's parser and validator are used, not its executor.

`scripts/e2e-aot.sh` proves it on the sample host: published without warnings, seeded, its APIs, search, GraphQL, images and a
job checked, then signed in to through OIDC and OAuth, with passkeys, over MCP and in the admin. The sample doesn't reference
`Aronia.Blobs.Azure`, so for that package only the build's analyzers stand guard, and a test for what they miss: a collection
expression that calls `JsonArray.Add<T>`, looked for in the compiled assembly of every AOT-compatible package and the CLI.
