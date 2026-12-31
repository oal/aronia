# 11 DX and testing

## Project template

```sh
dotnet new install Aronia.Templates
dotnet new aronia -n Example --frontend tanstack   # or astro, razor or none; nuxt, sveltekit, next later
                                                   # with --starter blog: a finished blog
cd Example && aspire run                           # or: aronia dev
```

```
Example/
├── aronia.json                 # environments by URL (no secrets), the model and codegen paths
├── Example.AppHost/            # Aspire: Postgres, the CMS host, the front end, wired together
├── Example.Cms/                # the ASP.NET Core host: Program.cs, modules, configuration
├── Example.Model/              # content types + aronia.schema.json (committed)
├── Example.Tests/              # integration tests on Aronia.Testing
├── web/                        # front-end starter: aronia.gen.ts, catch-all route, templates, preview, revalidate
├── seed/plan.yaml              # starter content (seeded on an empty database)
└── .claude/skills/aronia/      # with --skill
```

- The project owns its host, model, tests and front end. Aronia ships as versioned NuGet and npm packages.
  `aronia upgrade` moves every Aronia package (NuGet and npm) to one version together and shows the release notes.
  It never touches project code.
- Starters are minimal by default. `--starter blog` (as built, below) writes a finished site instead: a model, templates, styles and
  example content. `docs` and `marketing` are later ([12](12-roadmap.md#after-v1)).
- As built (M6-B): `dotnet new install Aronia.Templates` then `dotnet new aronia -n Example [--frontend tanstack|astro|razor|none]
  [--skill]` writes the layout above: `Example.slnx`; `Directory.Build.props` and `Directory.Packages.props` with the
  repository's baseline (net10.0, Nullable, TreatWarningsAsErrors, central package management, lock files, locked
  restore in CI) and every Aronia package pinned to the template's own version; `.config/dotnet-tools.json` with the
  `aronia` CLI at that version (`dotnet tool restore`, then `dotnet aronia …`); `Example.Model` (a site and one page
  type, `page`, with its committed `aronia.schema.json`); `Example.Cms` (Postgres, the model, file-system blobs,
  NetVips; port 5180); `Example.Tests` (xUnit v3 on `Aronia.Testing`: a published page resolves on a real Postgres);
  `Example.AppHost` (below); `seed/plan.yaml` (the front page and an about page); with `--frontend tanstack` (the
  default) `web/`, the TanStack Start starter (`aronia.gen.ts`, the catch-all route, a template registry, preview and
  revalidation through `@aronia-cms/tanstack-start`; port 5181); and with `--skill` the Aronia skill for this model
  (`.claude/skills/aronia/`). `aronia upgrade` comes after v1
  ([12](12-roadmap.md#after-v1)).
  A dotted name works (`-n Acme.Site`: the AppHost names Aspire's `Projects.Acme_Site_Cms`, through a derived symbol
  that turns non-identifier characters into `_`), and `--frontend none` leaves out `web/` and everything in
  `aronia.json` and the AppHost that names it (`codegen`, `dev.web`; the AppHost runs no `codegen --watch`).
- **The blog (`--starter blog`), as built:** the same project with another model, seed, site and tests: posts with a photo, a
  category, tags and an author, the front page, category and tag pages with numbered pages, a tag cloud with counts, search, an RSS feed
  and structured data. The menu is the site's tree. One stylesheet of some eighty lines and one font file are all its design.
  - `--frontend` works as for the minimal starter: the same blog, from one stylesheet, with TanStack Start, Astro or Razor; with `none`
    the model, the seed and a test of the model. The three are small projects to compare, and each does it its framework's own way.
  - The photos are an asset type of the model's own, `Photo`, which adds a **credit** to the built-in image's fields. The seed fills it in, and a post
    shows it under its photo. The credit is read from the photo's entry beside the page, since a reference to an asset carries only its file and alt text.
  - In the template, `starters/blog/` holds the files that differ and is laid over the rest, which the two share (the AppHost, `Program.cs`,
    the configuration, the event handler); conditions on `blog` mark the few differing lines in shared files. Its `web/` and `web-astro/` go
    over the minimal front ends, `web-shared/` over both, and the stylesheet and font are kept once, in the Razor host's `wwwroot/`.
  - The tag cloud is one [count](06-api.md#counts) of the posts by tag. It is on the front page and the search page.
  - The seed's photos are CC0; `seed/files/CREDITS.md` names their sources. The font, Instrument Sans, is under the Open Font License,
    whose text is beside it.
  - A project whose name ends in one of the model's types (`Acme.Post`, `Acme.Tag`, `Category`, `Page`) doesn't compile, as its namespace
    hides the type. The front page is `FrontPage` so that `Acme.Blog` does.
- As built (M10-C1): `--frontend astro` writes `web/` as the Astro starter instead (the template's `web-astro/`,
  renamed): `output: "server"` on `@astrojs/node` (`npm run build && npm start`), `src/middleware.ts` exporting
  `aroniaMiddleware(cms)`, the catch-all `src/pages/[...path].astro` (`resolvePage`, the template registry,
  `pageHead`/`seoHead`), `src/pages/404.astro` and `src/pages/500.astro` (the error page, on demand, which reads nothing as reading from the CMS may be what failed), a layout with `SeoHead` and `AroniaPreview`, the `page` template with
  `editableFor` and `RichText`, `App.Locals` typed in `src/env.d.ts`, and `astro check` on TypeScript 6 (`npm run
  typecheck`; `@astrojs/check` doesn't run on TypeScript 7 yet). `aronia.json` names it as it names the TanStack
  front end (codegen into `web/src/aronia.gen.ts`, preview on port 5181, `dev.web`); the AppHost runs it with
  `AddJavaScriptApp("web", "../web")` on `aronia.WebPort` (its port in `PORT`) with `WithAronia`; `aronia dev` runs `npm run
  dev`, which is `astro dev --ignore-lock`: Astro 7 starts its dev server in the background when it detects a coding
  agent, which Aspire and `aronia dev` would take for a crash; `--ignore-lock` keeps it in the foreground. Both start
  it with `ASTRO_TELEMETRY_DISABLED=1`, so Astro's anonymous telemetry stays off, and its `astro.config.mjs` sets the
  same for `astro` commands run by hand (the npm scripts, CI), on every platform, and sets `security.allowedDomains` from
  `ARONIA_ALLOWED_HOSTS` (comma-separated public host names, empty by default; 07 "Per framework"). The template
  E2E builds and type-checks it and runs it under `aronia dev` (the seeded page, a 404, preview and revalidation), and
  then under its AppHost (the seeded page; M10-C2).
  As built (M7): the host calls `AddMcp()` (the remote MCP server at `/mcp` with its OAuth flow), and the project has a
  `.mcp.json` pointing Claude Code at `http://localhost:5180/mcp`; in development the local developer signs in, and
  `aronia.WithOidc(authority, clientId, secret)` in the AppHost names an identity provider instead. With `site:` (the
  starter passes `"main"`), `WithAronia` also sets the site's origin and preview address (`Aronia:Sites:{site}:Origin`
  and `:PreviewUrl`) to the front end's address, so the head's canonical and `hreflang` links are absolute and the
  admin's preview, MCP's `preview_link` and `aronia cs preview` open the front end's preview route; `aronia dev` does
  the same for a model with exactly one site, using the front end's address, or the host's own when there is no front
  end (Razor, or `--no-web`), since the host serves the site there (without a single site, it sets no address). For a site with a host
  per locale both set the default locale's (`Aronia:Sites:{site}:Locales:{locale}:Origin` and `:PreviewUrl`; `WithAronia` takes
  `locale:`), since one front end on one port is one host: the other locales resolve by path with their locale, and
  get an origin of their own in configuration (another port, or a name such as `nb.localhost` that resolves to the
  same machine). The template E2E checks `.mcp.json` and the
  401 challenge and metadata of `/mcp`.

  As built, `aronia.json` also has `dev`: `{ "host": "Example.Cms", "web": "web", "webPort": 5181 }`, what
  `aronia dev` starts.
- **Storage.** `--storage sqlite` (default `postgres`), with any `--frontend` and `--starter`, makes a project that keeps its content in
  `Example.Cms/data/aronia.db`, uploads beside it, ignored by git ([02](02-architecture.md#sqlite-storage)). Nothing in it names or needs Postgres: the host references
  `Aronia.Sqlite` and the packages it uses instead of the metapackage, `aronia.json` has `"dev": { "storage": "sqlite" }`, so the AppHost and `aronia dev`
  start no container, and its tests run on SQLite too. The host project excludes and `.gitignore` ignores only what Aronia writes under `data/`
  (`data/blobs/**`, `data/backups/**`, `data/*.db`, `data/*.db-*`), so a `Data/` folder of C# code (a `DbContext` and its migrations, say) stays in the build and in git, but for folders in it named as those two. What a host is told to write elsewhere under `data/` (`Aronia:Email:Directory`, say) needs a line of its own in both.
- **Ports.** `--cms-port` (default 5180) and `--web-port` (default 5181) set the two local ports where the template
  writes them: `aronia.json` (the local environment's URL and `dev.webPort`), the host's launch profile,
  `.mcp.json` and the front end's `ARONIA_URL` in development. After that `aronia.json` is where they live: `aronia dev` and
  the AppHost both read them there (the AppHost gives the host the local environment's port whatever its launch
  profile says, and the front end `aronia.WebPort`), so moving a port later means `aronia.json`, plus the launch
  profile for a plain `dotnet run`, `.mcp.json` and the `cms.ts` fallback. The Aspire dashboard's ports stay in the
  AppHost's launch profile.

- As built (M19-C): `--frontend razor` writes no `web/`. The host's project has the site
  ([07](07-frontend.md#the-razor-front-end-m19)), so there is one project to run and deploy and no Node: `App.razor` (the document),
  `Layouts/MainLayout.razor`, `Templates/` (the page type's template, the 404 page and the error page), `wwwroot/site.css`, and
  `AddRazorSite<App>()` and `MapStaticAssets()` in `Program.cs`. `aronia.json` names no codegen, and
  `appsettings.Development.json` names no site: `aronia dev` gives the model's single site the host's own address as
  its origin and preview address when the model is renamed, and the AppHost serves the site on the host's address with
  the CMS preview fallback. `aronia dev` and the AppHost start Postgres (not with `--storage sqlite`) and the host;
  `Example.Tests` also asks for a published page. The project sets
  `RequiresAspNetWebAssets` to false, as the SDK would otherwise add Blazor's script package. A content type without a template
  is `ARN0034`, an error under the template's warnings as errors. `tanstack` stays the default.

### `aronia.json`

The CLI finds `aronia.json` in the working directory or a parent, the way git finds its repository. It holds no
secrets and is committed. Paths are relative to the file, and members the CLI doesn't know are ignored, so newer
files work with older CLIs.

```json
{
  "environments": {
    "local": { "url": "http://localhost:5180" },
    "staging": { "url": "https://cms.staging.example.com" }
  },
  "model": "Example.Model",
  "codegen": { "output": "web/src/aronia.gen.ts" }
}
```

| Member | Meaning |
|---|---|
| `environments` | Environment name → `{ "url" }`, the host's base URL. `--from <name>` and `--env <name>` pick one. What kind of environment it is comes from the server, never from this file. |
| `model` | The content-model project's directory. `aronia codegen` reads `aronia.schema.json` there. |
| `codegen.output` | Where `aronia codegen` writes the TypeScript module. Without it, `src/aronia.gen.ts` in the working directory. |
| `codegen.graphql` | GraphQL's outputs beside the module (M9-B2): with it, `aronia codegen` writes `aronia.introspection.gen.ts`; its `documents` (globs relative to this file, such as `["web/src/**/*.{ts,tsx}"]`) are extracted as trusted documents into `aronia.documents.gen.ts` and `aronia.documents.json` ([07](07-frontend.md#two-ways-to-query-one-engine)). |
| `seed` | The seed plan `aronia seed` and `aronia reset` apply. Default `seed/plan.yaml`. |
| `preview` | Removed: the host gives preview links from each site's preview address (`Aronia:Sites:{site}:PreviewUrl`, else its origin; [03](03-content-model.md#sites)). A file that still has it works, and commands that talk to a host say so in `meta.warnings` (`aronia doctor` as a `config` warning). |
| `dev` | What `aronia dev` starts: `host` (the host project's directory), `web` (the front end's), `webPort` (default 5181), `pgPort` (the Postgres port on 127.0.0.1; default 55432, `--pg-port` wins) and `storage`: `postgres` (the default) has `aronia dev` and the AppHost start a database container, `sqlite` has them start none, as the host opens its own file. |

The sample site keeps its `aronia.json` in `samples/`, which plays the role of the project root. It is the website of
Halvard Outdoor, a made-up maker of outdoor gear, in English and Norwegian: a front page, an about page with two pages
below it (the workshop and careers), and a journal (the `newsPage`, at `/journal`) whose articles are mounted at
`/journal/{yyyy}/{slug}` (one of them, for dealers, hidden from search engines with `seo.noIndex`), the `main` and
`footer` menus (the built-in `Menu` type; the site settings' own menu field is `[Retired]`), and redirects from an
old site (`/about-us`, `/nb/om-halvard`, and the prefixes `/blog/*` and `/nb/blogg/*`), seeded by
`samples/seed/plan.yaml` (its lead images are drawn by `samples/seed/images.py`; internal links in its Markdown are
key links). Its front end (`samples/web`) renders the menus in the header and footer, a language switcher from the
page's alternates and the page's locale as `<html lang>`, a section's pages from the tree beside its text pages
(`cms.tree`), `/sitemap.xml` and `/robots.txt` from the client's `sitemap()` and `robots()` (the sitemap without
pages hidden from search engines), the CMS's redirects with their status, and a not-found page (404) and an error
page (500, or 503 while the CMS can't answer) in the site's frame. `appsettings.Development.json` makes
`http://localhost:3000` the site's origin, so a plain `dotnet run` gives absolute URLs (`aronia dev` and the E2E
scripts set their own). The tests, the E2E scripts and the `aronia-test` blocks check its content, so a change to the
seed is a change to them.

### Engineering baseline

The template and the Aronia repository share the same build settings:

- `net10.0`, `Nullable` enabled, `TreatWarningsAsErrors`;
- central package management (`Directory.Packages.props`) and lock files (`RestoreLockedMode` in CI);
- the `.slnx` solution format;
- the Aronia analyzers on by default.

## The local dev loop

`aspire run` (or `aronia dev` for those without Aspire) starts:

1. Postgres in a container, with a persistent volume. With SQLite storage there is none to start: the host opens its own file.
2. The host under `dotnet watch`.
3. The front-end dev server, with `ARONIA_URL` and a read token injected.

Then the loop is:

- **Change a content type in C#.** Hot reload or a restart applies non-destructive schema steps automatically and
  rewrites `aronia.schema.json`. `aronia codegen --watch` (run by the AppHost) regenerates `aronia.gen.ts`, and the
  front end hot-reloads with the new types.
- **Sign-in locally is free.** In a `development` environment reached over loopback, `aronia login --env local`
  issues a developer identity without a passkey. This is refused in every other environment kind. There, any command
  signs in by itself when nothing is stored, and replaces a stored token the host doesn't know (a token from an earlier
  project on the same URL), so `aronia dev` followed by `aronia create …` just works
  ([08](08-agents.md#install-and-connect)). As built (M8-A), an
  MCP host's sign-in in development without an identity provider shows the sign-in page with "Continue as the local
  developer" beside the passkey button (straight through when `Aronia:Identity:BuiltInUsers` is false), and
  invitation and recovery emails go to the host's log when the worker's job sends them (the development sender).
- **Two projects at once.** Each project's `aronia dev` names its Postgres container after its directory,
  `aronia-dev-<folder>`. Two projects whose folders have the same name would share it, so Postgres takes a second
  lock on the container's name as well as the project lock; the second is refused with
  `conflict`/`devAlreadyRunning`, a message that names the container and says to stop the other dev, and nothing is
  changed in the container or its data. There is no setting for the container's name: rename one folder to give it a
  container of its own. Two projects with different folder names can run together: give the second another port, in
  `dev.pgPort` in its `aronia.json` or with `--pg-port`, and its host and front end other ports (`aronia.json`'s local
  URL and `dev.webPort`). Browsers keep cookies per host name, not per port, so in development the host puts its port
  in its sign-in cookies' names (`aronia_session_5280`, [09](09-security.md#identity)), and signing in to one doesn't
  sign you out of the other.
- **Stop `aronia dev` before `--reset`.** One `aronia dev` runs per project at a time. It holds a lock file in the
  user's local application data, in `aronia/dev` (`ARONIA_DEV_LOCK_DIR` moves it for tests and scripts), named from
  the project's real path, so the system releases it when the process ends, even after `kill -9`, and a leftover file
  never blocks a new run. Only a real sharing violation reports `conflict`/`devAlreadyRunning`; when the lock folder
  can't be made or written, dev warns and goes on with the port check alone. While a lock is held, a second
  `aronia dev` for the same project, with or without `--reset`, `--dry-run` or `--confirm`, is refused before it
  deletes, starts, changes or stops anything, and says to stop the first one. A host port something else is using is
  refused with `usage`/`portInUse` before the reset confirmation and checked again after the confirmation and, on
  Postgres, after the container is started or taken over and before it resets; a port in `TIME_WAIT` from a stopped
  dev doesn't count. For SQLite storage, `--reset` also refuses a database whose `{file}-lock` is held by another
  process (`conflict`/`databaseInUse`). `Host: ready` is printed only for the host this run started: `aronia dev`
  sets `ARONIA_DEV_RUN` for the host, and `/health/ready` returns it in the `Aronia-Dev-Run` header whatever its
  status is (the host reads the variable from the environment itself, not from configuration); a host that returns
  this run's value, or an older host package that accepts this run's development token, is ours. A 503 or a failed
  request is not fatal, and a 200 that isn't ours is not fatal at once: when `/health/ready` has kept answering 200
  for 10 seconds without being ours, dev ends with `conflict`/`hostNotOurs`, saying what it saw and to stop what uses
  the port.
- **Replacing the starter's model.** A new project's site and page type have live seeded entries, so the first model
  change that removes or renames them is refused at startup. In development the error says that if `aronia dev` runs
  this database, `aronia dev --reset` starts over, losing all content, users, passkeys and tokens (staging and
  production are never told to reset). `--reset` empties the database
  before the host starts: Postgres drops and recreates the project container's `aronia` database, leaving the
  container and volume; SQLite deletes the file the host's configuration names (`ConnectionStrings:aronia` in its
  `appsettings.Development.json`, then `appsettings.json`, or the starter's `Data:Root`/`data/aronia.db`), with its
  `-wal` and `-shm` logs (a missing file is already empty), and refuses a file outside the project (resolving symlinks),
  naming it. It loses all content, local users, passkeys and API tokens, which `aronia reset` keeps, and says so first.
  When Postgres's container is running it counts entries, drafts, users and API tokens in one short `psql` query;
  otherwise (SQLite, or a Postgres container that isn't running, is missing or can't be read) it says which kinds are
  lost without counts, and for SQLite gives the file's path and size. On a terminal it asks `y/N` with those facts,
  before anything is changed or started (including Postgres's container); in a pipe or for an agent, or with `--json`,
  it stops before changing or starting anything with `needs_confirmation`/`confirmTokenRequired` (exit code 6), whose
  details carry the facts and the confirm token and whose `fix` is the same command line with `--confirm <token>`;
  `--dry-run` returns the token in `meta.confirmToken` with `meta.dryRun` without failing. The token is stateless
  (`arc_<unix seconds>_<target hash>_<hash>`, hashing the database, its observed state and issue time) and lasts ten
  minutes; it is a confirmation, not a security boundary, so it needn't be unforgeable. It is refused for another
  database (`usage`/`badConfirmToken`), after expiry, or after the database changed (`conflict`/`approvalStale`);
  single use follows from the reset changing that state (Postgres's database id, counts and event log position, or
  its container identity and start time while it isn't running, when its volume may still hold content; SQLite's
  database file size and last-write time with its `-wal`, which closing a host may change, asking again).
  Uploaded files stay (`blobs.collect` removes those nothing refers to later).
  `aronia dev` also watches the manifest: when the model's single site changes (a rename, or losing its only site), it stops the host's
  process tree, starts it again with the new site's address (or none) and prints one note saying why; a manifest caught
  mid-write is read again after a short wait. `aspire run` sets the same variables at launch and doesn't follow the
  manifest; update `WithAronia`'s `site:` and restart the AppHost after renaming a site.
- **The seed is idempotent and applied only to an empty database.** `aronia dev` and the AppHost apply it when the
  database has no entries. Deleted entries, drafts, entries in a changeset and entries of another site count;
  `system.hasEntries` answers for them whatever the caller may read. Users, sites and the schema are not entries.
  `aronia dev --no-seed` leaves an empty database empty. A start that skips the seed says so and names the command
  that applies it (`aronia seed`). `aronia seed --if-empty` makes the same check: it skips with
  `{ "seeded": false, "reason": "hasEntries" }` in JSON and exit code 0; `aronia seed` without it applies the plan
  again and repairs what drifted. A failed first seed that wrote some entries leaves the database nonempty, so later
  starts skip it with that message, which names `aronia seed` as the way to apply the plan after fixing it.
  `aronia reset` drops and reseeds the database, and is refused unless the environment is `development` or `test`.
  `aronia seed` applies the seed plan through `plans.apply` (a second apply reports every step `unchanged` and
  publishes nothing); `aronia reset` reads the seed and checks it with `plans.check` before it calls `system.reset`
  (a plan too large to check is a warning, and `--no-seed` skips the seed), so a missing or invalid seed deletes
  nothing, and its dry run reports the check's answer as `seed`; `aronia reset` then runs `system.reset` (it deletes
  all content and keeps the schema, sites, users and tokens; the domain core refuses it outside `development` and
  `test`, and it is confirmed like any destructive operation), then applies the seed again. A `test` environment allows it so a deployed demo or QA host can start over
  from its seed (`aronia reset` against it) without losing its users, passkeys or tokens. In both environments the dry
  run counts with a plain read (the entry count and the event log's last position and size, which a confirm token
  binds to) and locks nothing, and nothing is deleted before the call is real and confirmed: the real call locks the
  content and the event log before it reads that state, so nothing is written between the check and the reset. In
  `test` the domain core always asks for the confirm token (whoever calls, people included) and refuses a database
  another environment stamped (restored mode: a connection string pointing elsewhere, or a copy not yet adopted); in
  `development` only the clients that confirm destructive operations (agents) are asked. The host logs who reset it.
  A reset isn't a publish: approvals and four-eyes don't apply to it; its permissions (`settings.manage` and
  `content.delete`) are the gate. `staging` stays refused: it often holds a copy of production's content.
  What refers to the deleted content goes with it: **the sync state** (each source's cursor, sync changeset and
  identity, the per-entry bases and conflicts, the hashes recorded for review), so the next `sync pull` (or a push into
  this environment) is a first one and brings everything the source publishes again; the sources' configuration
  (`Aronia:Sync:Sources`) stays. The real call takes every sync source's lock (configured or stored, in name order)
  before its table locks, so a pull that is writing commits first and is cleared, and one that is still reading its source
  (holding nothing) finds its cursor gone and reads from the start ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md));
  a dry run, and a call that stops for its confirm token, lock nothing. **Webhook deliveries not yet sent** are dropped,
  for every event type (dead, `content reset by …`, as `environment.adopt` drops a restored copy's): the audit events'
  (`user.*`, `token.*` and the rest) too, not only content's; the webhooks stay. **Content migrations' records** go with the
  migration changesets they name: a migration runs only through `migrations.run`, never at startup, so it runs again
  only when someone asks, over the content that came in after the reset (a seed in the current shape usually gives it
  nothing to do; whatever it would change shows in its dry run and its changeset). The new event log starts with
  **`content.reset`** (audit: how many entries went, how many sources' sync state and unsent deliveries it cleared),
  tagged `s:{site}`, `x:{site}`, and `r:{site}:{locale}` for every site and locale, so revalidate webhooks purge each site's pages
  from the front end's cache, `meta.treeVersion` moves, and the vector search index builds again, which removes the
  chunks of the deleted entries (`vector_chunks` is the package's own table; the core doesn't know it). Files stay:
  `blobs.collect` removes the ones nothing references any more. Job runs, `jobs`' state and the transform cache name
  files and jobs, not content, and stay. Readers of a feed learn of it: `GET /feed` and `sync.changes` refuse a cursor read before the reset
  (`usage`/`badCursor`) once the read reaches `content.reset`, since the feed names none of the entries it deleted.
  `@aronia-cms/astro`'s loader then reads every route again (dropping the pages that went). A target that syncs *from*
  the reset environment gets `conflict`/`syncSourceChanged` from its next `sync pull` (nothing starts over by itself:
  pulling from the start would keep there what the source deleted): reset it too and pull again, or pull with
  `--reset` to keep what it has. A push from the reset environment reads its own feed from the target's cursor, so
  it is refused (`badCursor`) until it is sent with `--reset`.
- Aspire gives one dashboard for logs, traces and metrics across the host and the front end. This replaces hand-written dev orchestration and per-worktree port juggling.

As built (M6-B):

- **`Aronia.Aspire.Hosting`** (Aspire 13.6). The template's AppHost is two calls:
  `var aronia = builder.AddAronia<Projects.Example_Cms>("cms");` and
  `builder.AddViteApp("web", "../web").WithNpm(install: true).WithEndpoint("http", e => e.Port = aronia.WebPort).WithAronia(aronia);`.
  `AddAronia` adds Postgres 18 with a named volume mounted at `/var/lib/postgresql` (`{app}-cms-pgdata`; the password
  Aspire generates is kept in the AppHost's user secrets, so the volume keeps working), its database
  (`ConnectionStrings:aronia`), the host with a generated development token (`Aronia:Authoring:DevelopmentToken`),
  asset URLs on its own endpoint (`Aronia:Media:BaseUrl`), on the port of `aronia.json`'s local environment, and
  readiness from `/health/ready`; then `dotnet tool restore` and `aronia codegen --watch`. `AroniaResourceOptions.Cli`
  takes another CLI instead of the local tool (an executable path, relative to the project root: a CLI built
  from source), and `AroniaResources.WebPort` is `aronia.json`'s `dev.webPort`. `WithAronia` gives the front end `ARONIA_URL` and `ARONIA_REVALIDATE_SECRET` (and
  `ARONIA_READ_TOKEN` when a read-token parameter is passed, and `ASTRO_TELEMETRY_DISABLED=1`, as `aronia dev` does), waits for the host, and configures the host's revalidate
  webhook to the front end (`Aronia:Webhooks:Endpoints:web:{Url,Secret,Kind=revalidate}`, posting to
  `/__aronia/revalidate`; development allows loopback targets). `aspire run` (the Aspire CLI) or `dotnet run --project
  Example.AppHost` starts it; with Podman, set `ASPIRE_CONTAINER_RUNTIME=podman`. The AppHost turns `ASPIRE010` off: DCP
  and the dashboard come from NuGet, so the Aspire CLI's bundle isn't needed. It sets the site's origin and preview
  address (`Aronia:Sites:{site}`) in the host's environment when it starts and doesn't follow the manifest: after
  renaming a model's site, restart the AppHost (or update `site:` in `WithAronia`); `aronia dev` follows it.
- **`aronia dev`** does the same without Aspire: with `dev.storage` `sqlite` no container, otherwise Postgres 18 in one (`aronia-dev-{project}`, volume
  `aronia-dev-{project}-pgdata`, `--pg-port`, default `dev.pgPort` in aronia.json else 55432; a container from a run on another port or network is
  recreated, keeping the volume; a port something else uses is `usage`/`portInUse`, and a Postgres that exits while it is
  waited for fails at once with its last log lines; Podman or Docker, `ARONIA_CONTAINER_CLI` overrides, and a missing one is
  `usage`/`noContainerRuntime`; on Linux with rootless Podman it runs on the host's network with `-c port=… -c
  listen_addresses=127.0.0.1`, because rootless Podman's published ports stall results of about 8 to 32 KB for a
  delayed-ACK interval, about 40 ms a read; `ARONIA_DEV_HOST_NETWORK=0` or `1` decides instead), the host under `dotnet watch` at the `local` environment's URL with a development
  token (and `DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH=1`: the refresh script and its WebSocket would trip the CSP of
  the host's own pages), `codegen --watch` (when `aronia.json` has `codegen.output`), and the front end's `npm run dev` (after `npm install` when needed; `--no-web`) on
  `dev.webPort` with `ARONIA_URL`, the revalidate webhook and, for a model with one site, the site's origin and preview
  address (`Aronia:Sites:{site}:Origin` and `:PreviewUrl`: the front end's address, or the host's own when there is no
  front end) wired as Aspire does.
  It watches the manifest and restarts the host with new site variables when the model's single site changes, including
  while it waits for the first start. Before each start of the host it removes
  what an interrupted build (such a restart, or Ctrl+C, in the middle of one) left unfinished in the host project's own `obj`
  and `bin`: an empty or not yet executable apphost, or an empty `.json` file of the build's (in `bin` only those named after the
  host's assembly), which later builds would take as up to date so that the host could never start. It follows no links there. Child output is prefixed (`[host]`,
  `[web]`) on stderr; Ctrl+C stops the processes and the container and keeps the volume, and so does SIGTERM. With `--stop-on-stdin-end` so does the
  end of standard input, whatever arrives before it, so dev never outlives a program that starts it and holds the other end; dev then asks no questions. It exits only when
  all has stopped, and holds the project's lock until then, so a new `aronia dev` is refused.
  After two seconds it says it is still stopping. A Ctrl+C or SIGTERM after the first request ends it at once, and the container may then
  keep running; one within half a second is taken for the same request, since `npm run` and the `dotnet` host
  pass signals on twice. The container stop runs in a process group of its own, so the terminal's Ctrl+C doesn't reach it, and it
  ends with `aronia dev`. A stop that leaves the container running is run once more; if it still runs, `aronia dev` says
  how to stop it and ends with `internal`/`processFailed`. A container command that fails as Ctrl+C arrives is a stop,
  not a failed start. Only a dev that passed the
  project lock (and, on Postgres, the container's lock) manages the project's Postgres container; a refused dev
  starts, changes and stops nothing. It takes ownership of the container just before it starts or takes over it, so
  Ctrl+C or a timeout while Postgres starts still stops it (before that, dev leaves the container as it is and says so, with
  `stopped: false`), and an already running container with no other dev using
  it is taken over and stopped at the end. `Host: ready` is printed only when `/health/ready` answers and the answer
  is from the host this run started: its `Aronia-Dev-Run` header has this run's `ARONIA_DEV_RUN` value, or (for an
  older host package) `GET /api/authoring/v1/meta` accepts the development token made for this run. A server that
  answers 200 without either is waited out for 10 seconds and then refused with `conflict`/`hostNotOurs`. Each child
  runs in a process
  group of its own on Linux and macOS (through the CLI's hidden wrapper that calls `setpgid`): `aronia dev` gives the
  wrapper a stdin pipe it keeps open, and the wrapper gives the real child another that stays open and empty, so a child in the
  background group doesn't get SIGTTIN on the terminal, and a watcher that ends with its stdin (esbuild's, Tailwind's) keeps running. Stopping sends SIGTERM to each group (or to the wrapper before its group
  exists), gives it two seconds, then SIGKILLs what is left, and waits until the groups have ended (bounded). If the
  parent dies or its terminal closes, the wrapper reads end-of-file on its pipe, sends its group SIGTERM, waits, then
  SIGKILLs it. `npm install` is tracked in the same list. Windows kills the tree and waits. Only the groups this run
  started are signalled; a command missing from the `PATH` is `not_found`/`commandNotFound`.
  - It is a log whoever runs it, an agent included: its notes, the seed's outcome and codegen's lines are text on
    stderr, and stdout carries only its result when it stops (the output contract's envelope when piped).
  - A seed that fails is printed (`Seed: … failed: …`, with the problem's hint) and the rest keeps running, so the
    plan can be fixed and applied with `aronia seed`; the warnings collected while seeding and writing the skill are
    printed once each.
  - It keeps the repository's skill (`.claude/skills/aronia` beside `aronia.json`, when there is one) in step with the
    host: at start and whenever the host's catalog or schema hash changes (a model change rebuilds and restarts it), a
    stale, unedited skill is rewritten, and an edited one is kept with doctor's warning and the command that would
    overwrite it. The user's own skill (`~/.claude/skills/aronia`) is left to
    `aronia skill install --user`.

## `aronia doctor`

One command that says what's wrong and what to run:

- the CLI and server versions, and whether the catalog is compatible. A version difference is a warning that compares the
  whole semantic version without build metadata and says which side is older; the fix fits how the CLI runs, or says to
  update the host when the host is older. An unreadable version is `info`;
- whether each environment is reachable and signed in;
- the schema status (pending steps, retired fields), and whether the manifest and `aronia.gen.ts` are current;
- whether the installed skill is current;
- outbox lag per consumer;
- whether the scheduler is on, whether the database looks restored, and whether the host's connection pools fit the database's limit;
- published redirects whose `from` has a query or fragment;
- the Query API configuration (public or not, CORS), whether preview URLs are configured for the front end, and
  whether each site has an origin.

Each finding has a severity and a `fix` command.

`aronia doctor [--env <name>]` checks aronia.json, the manifest and whether `aronia.gen.ts` is generated
from it (an output at `codegen.output`, or one already at the default `src/aronia.gen.ts`; without either the `codegen`
finding is `ok` and says the project has no codegen), and for each environment (or the one named): reachability (the Query API serves public reads without a token),
sign-in, the server's version against the CLI's, the schema (pending steps, retired fields, and whether a loopback host
runs the manifest here), each event consumer's lag (a warning at 1,000 events or an event older than five minutes),
whether the host runs the worker role, the skill (current, stale or edited), and where each site is previewed (`info`
for a site without one). The `restored` finding is `ok` when the database is this environment's, a `warning` with the
fix `aronia env adopt` when it was restored from another, and `info` when the host checks no identity. A stored token
the host answers `invalidToken` to is named for what it usually is, a token from an earlier project on the same URL
(tokens are kept per URL, and every project starts on `http://localhost:5180`), with the fix `aronia login --env <name>`;
on a development host over loopback the CLI has already replaced it with the local developer's, and the `signedInAgain`
finding (`info`) says so. The `siteOrigin` finding makes a site without an origin (`Aronia:Sites:{site}:Origin`) a
`warning` on a production host (front ends can't build absolute URLs for sitemaps and canonical links) and `info`
elsewhere, and does the same for a site with a host per locale with a locale missing from its `origins` (naming
`Aronia:Sites:{site}:Locales:{locale}:Origin`); otherwise it lists each site's origin and whether it may be indexed. The
`connections` finding is a `warning` when the host's pools and listener could exceed the database's `max_connections`
less its reserved slots ([02](02-architecture.md#hosting)). Aronia sets no CORS policy, so that finding is informational.
Findings are `{ check, severity: ok|info|warning|error, message, fix }`; the exit code is 5 when one is an error.

With [SQLite storage](02-architecture.md#sqlite-storage), `system.status`'s `storage` gives three more: `backup` (a `warning` when backups are off outside
development, or late), `databaseFile` (the sizes of the file and its log; a `warning` with too little room for a copy, or a log that isn't cut back) and
`databaseDisk` (a `warning` on a network file system). With either storage it gives `systemSchema`, a `warning`, on a database a newer version of Aronia has
upgraded ([02](02-architecture.md#rolling-back-aronia)).

As built (M19-C), from `system.status`'s `addresses`: `reservedAddress`, a `warning` for each published page at a
[reserved address](03-content-model.md#reserved-addresses-m19), and `sharedHostName`, a note (`info`) when a site and the CMS share a host
name ([09](09-security.md#a-site-and-the-admin-on-one-host-name)). From `system.status`'s `redirects`: `redirectFrom`, a `warning` for each
published [manual redirect](03-content-model.md#routes) whose `from` has a query or fragment, naming its entry, site and `from`;
its route still works, and editing it to leave those characters out and publishing it succeeds. When there are more than 50, another
`redirectFrom` warning says only the first 50 are shown.

## Testing

### The local gate

Only approved work gets a gate: one before the review has to run again after it. A branch runs the tests of what it changed. Approved branches are merged into `gate/<name>` and get
one gate together, and what rarely breaks or takes long runs nightly on `main`, so a break there can stand on `main` for a day:

| | A batch (`scripts/gate.sh`) | A release (`--all`) | Nightly on `main` |
|---|---|---|---|
| Suites | both storages; the property suite on SQLite | and the property suite on Postgres, and the timing tests | as a release but the timing tests, with longer property runs |
| E2E scripts | `e2e-m1`, and those of the changed paths | all | all, and the upgrade and crash scripts |

A gate is refused on any other branch than `main`, `gate/*` and `release/*`, and one runs at a time in the clone (`--only` runs beside it); the next waits and is told who has it.
`NIGHTLY_STEPS` names what a batch leaves to nightly. A batch runs one of those only for a change to what it tests: the templates bring in the starters' runs.
When a batch fails, the branch at fault is fixed or taken out, and the failed steps and those the fix can have changed run again (`--only`). A failed nightly is fixed before the next batch merges.

Nightly runs on GitHub's runners, which are free for a public repository and leave the maintainers' machines alone. It is the same gate, split into jobs (`NIGHTLY_JOBS`), so there is
one table of steps. What holds something to a time is left out there (`NOT_ON_ACTIONS`), since the runners' speed varies: a release's gate has the timing tests, and the load script
runs with `--nightly` by hand.

On a machine with more than eight CPUs a test run takes eight threads (`tests/xunit.runner.json`), in a gate or by hand, since runs in several worktrees share one machine.

Tests with a tight time bound (`[Trait("Timing", "true")]`, `[timing]` in a Vitest name) fail on a busy machine for nothing. The suites leave them out, and a release's gate runs them in steps
of their own (`timing-*`), which run one test at a time, beside no other step of the same gate. A step never holds a slot while it waits for another.

The E2E steps run side by side, beside the suites, longest first (a step's own time and that of the steps that wait for it). They have a queue of
their own, since a suite keeps far more of the machine busy than a script does: one at once for each five CPU threads, at least one and at most eight
(`ARONIA_GATE_E2E_SLOTS`), across the clone's worktrees. What makes that safe is that they share nothing they write. The gate sets
`ARONIA_E2E_PREBUILT=1` on an E2E row, which says that the gate's own steps have restored, built and `pnpm build`-ed the tree (and the `playwright`
step has installed the shared browser): the script skips those, checks that what it runs is there, and writes nothing that another step reads. A
Release or AOT publish goes to `artifacts/e2e-build/<name>` (`--artifacts-path`), and the CLI's packaging packs a private copy of the npm
workspace, since packing rewrites the packages' manifests. `scripts/prebuilt.sh` holds this contract. A script run by hand, without the variable,
builds for itself. A script that doesn't read the variable yet (the gate looks) runs alone, as the timing and load steps do; a step that runs alone
starts only when nothing else runs, so it comes last. Rows that need the same thing that only one can use (a fixed container name, a work folder)
name a lock.

The two longest scripts run as parts, a step each: the admin's by its flows (`e2e-admin-<part>`, `E2E_PARTS` in `scripts/admin-shots.mjs`) and the
template's by its passes (`e2e-template-<part>`, `PARTS` in `scripts/e2e-template.sh`). Each script fails when a flow or a pass is in no part, and the
gate's tests fail when a part has no step. `e2e-pack` packs the NuGet and npm packages once for the template's parts and both EF Core runs; a
folder packed from another tree is refused.

`e2e-aot`'s admin browser run is nightly: `--all` publishes the native host, checks its APIs and images and runs `e2e-mcp.sh` on it, and
the last line names `e2e-aot's admin browser run` among what was left to nightly. The two have different result keys, so a pass without it is never
reused as the nightly one. By hand the script runs everything.

Local verification goes through `scripts/gate.sh` (a thin wrapper over `scripts/gate.mjs`, plain Node; its pure logic
and tests are `scripts/gate-lib.mjs` and `scripts/gate.test.mjs`). Its steps are
one table: build with zero warnings, npm install/build/test, each .NET test project on Postgres, the storage suites
on SQLite (`ARONIA_TEST_STORAGE=sqlite`), the snapshot/OpenAPI/CLI-reference checks, Storybook, the admin demo's
screenshots, codegen, and every `scripts/e2e-*.sh`. A batch's gate runs the base steps (`BASE_STEPS`) plus the union of matching path rows (`SELECTION_ROWS`);
root config and unknown paths run everything but nightly's steps, and docs prose keeps its own rule. `--plan`, the summary and the last line name what is left out (for example
`PASSED (left to nightly: stress-upgrade; left to a run by hand: stress-load)`). `--all` runs everything but the stress scripts, and `--nightly` the load,
upgrade and crash ones too, with `ARONIA_PROPERTY_ITERATIONS=300` on both storages; `--only <step,…>` takes the named steps, with `--nightly` as nightly runs them, and names its scope in
the last line. `--base <ref>` overrides the base; a missing base is an error. A gate refuses a dirty worktree (before
looking for changes), takes a per-worktree lock and waits for any steps of a previous gate in that worktree, and
rechecks HEAD, tree and clean status. Its queue and last results live under the git common directory, shared by all
worktrees of one clone, not the whole machine: `ARONIA_GATE_SLOTS` (default 3) limits concurrent steps, the longest starting first (`PLAIN_SECONDS` in `scripts/gate-lib.mjs`), a slot is held
only while a step runs (E2E steps in their own queue), memory is rechecked after winning a slot (with a printed line while waiting): 16 GB available on
the computer, and 8 GB, or half the limit where that is less, within each cgroup v2 memory limit it can see on the session
it runs in (a desktop's memory guard ends whole sessions that go over theirs), and queue/run times are reported
separately. A supervisor per step holds a shared active lock, inherits the locks the step and gate hold (its slot, named and port locks, and the full-gate lock), and stops its process group (TERM, grace, KILL)
when the gate dies in any way (SIGKILL or SIGHUP included) or it is signalled itself, so no lock is freed and another
gate cannot start until it is gone; lock descriptors never leak into children. Build and `pnpm install`/`pnpm
build` are worktree-local and always rerun; each other result is recorded atomically as the step finishes, with its
finish time and after checking HEAD/tree/clean, keyed by tree, exact command/environment and dotnet/node versions;
the current-document checks only compare their generated files and never rewrite the worktree, so a check can't
see another step's own write;
if a later check finds a change, what the run recorded is removed. Only clean passes are reused. Native AOT steps
delete that project and RID's `native` intermediate before every attempt. A `.NET` test step passes only with a
completed TRX with at least one executed test and no crash, abort or run-level error; `*-current` steps require every
named test to have run, and a rerun must execute every named test (another case the filter finds with it must pass too). At most three clean individual example-test
failures retry alone three times and pass as `flaky` (named in the summary and JSON, never reused, exit 0 unless
another step failed); `timing-npm` retries a failed run once and passes as `flaky` the same way; property or seed-based
tests, E2E scripts, `pnpm test` and builds are never retried. The SDK's
Internal CLR error during build/AOT publish is retried at most 3 times, only when that attempt died from the crash
itself, and the retries are noted in the summary. Caller environment is an allow-list: tools (`PATH`, `HOME`, user,
locale, terminal, temp, XDG/DBus), proxies, `DOTNET_ROOT`, `NUGET_PACKAGES`, Docker/container settings, Playwright
caches and test container settings; the ones that can change results are part of the key. Everything else
(`Aronia__*`, `ConnectionStrings__*`, `ASPNETCORE_ENVIRONMENT`, `NoWarn`, `Configuration`, `BuildEmbeddedUi`, test
switches) is dropped. E2E runs get probed free ports below 32768 through their own `ARONIA_E2E_*` variables, reserved
by lock; the template's fixed container names take a named lock. A release needs `--all` and benchy. A flaky test gets an issue; no agent
makes its own gate script or lock.

### .NET: `Aronia.Testing`

- **Real Postgres by default.** Testcontainers starts one Postgres per test run. A template database is migrated
  and has the test model's schema applied. **Each test gets its own database cloned from the template**
  (`CREATE DATABASE … TEMPLATE`, in milliseconds), so tests run in parallel with no shared state (the pgtestdb approach).
- **Or SQLite files.** `AroniaSqlite.UseInTests()`, called once before the first host (a `[ModuleInitializer]`; the template writes it with `--storage
  sqlite`), gives every test a file copied from a template instead, and needs no container. Test on the storage the site runs on.
- An in-memory host (`AroniaTestHost`) has a fake `TimeProvider` and an in-memory blob store, and gives typed access
  to the Authoring and Query APIs as HTTP clients, plus the operation executor (`CreateAsync(value, MainSite.Definition,
  slug: …)` creates a typed entry in a site named by its definition, or by id with `site: "…"`). It runs the `web` role only, so
  nothing happens in the background: a test publishes due changesets with `ScheduledPublisher.RunDueAsync()` after
  advancing the clock, or passes `Aronia:Roles = web,worker` in the host's configuration to run the worker loop on
  the fake clock. Site addresses (`Aronia:Sites:{id}`) in the appsettings files it reads that name a site the test
  doesn't register are ignored, so a referenced host project's `appsettings.Development.json` doesn't break a test
  that serves another site; a site named in the test's own `configuration` argument is still refused, as a typo there
  should be (real hosts refuse either).
  The host reads its appsettings files once and doesn't watch them: on Linux each watching host would hold an inotify instance,
  and many test runs at once would use up what a user has (`fs.inotify.max_user_instances`).
- `ContentPackageDefaults.Compare(packageAssembly, model)` is the backstop for a package's content types and plain
  objects ([04](04-schema.md#content-types-from-packages)): a new C# instance of each is serialized and compared with
  the defaults in the site model's manifest. It throws when the model has no content type or plain object from that
  assembly. `ContentModel.PackageObjects` gives it only the plain objects that come from packages, through their
  generated serializers.
- `ContentPackageReleases.Compare(releasedManifest, currentManifest)` is the release check for a content package
  ([10](10-platform.md#writing-a-content-package)): it reports changes a site's schema plan can't safely apply, and
  refuses an empty baseline or current manifest. A test model that includes only the package writes its manifest; keep
  the manifest of the latest release beside it as the baseline and move the baseline at a release, never before.
- `ARONIA_TEST_LOG=<file>` appends the hosts' warnings and errors (the cause of a test's 500) and their trace ids to a file.
- `ScriptedChatClient` (M22-B) is an `IChatClient` that answers the admin assistant's model calls from a list of
  `ScriptedReply` (text, tool calls, token counts, an action `Before` it answers, or a failure), streamed in pieces, and
  keeps every request (`Requests`: messages, tools, the last tool results), registered under a model's name
  (`cms.Services.AddKeyedSingleton<IChatClient>("default", scripted)`), so tests run the assistant's loop without a
  provider ([08](08-agents.md#tests)).
- `RemoteAddress` sets the address requests come from (first in the pipeline); with `Aronia:ForwardedHeaders:KnownProxies`
  in the host's configuration, a test sends `X-Forwarded-For` from one of them as a proxy would.
- As built (M7): `FakeOidcProvider` is a small OpenID Connect provider on a loopback port (discovery, JWKS, an
  authorization endpoint that signs `User` in at once, a token endpoint that checks the code, redirect URI and PKCE and
  returns an RS256 ID token with the nonce), which also serves JSON documents (`Serve(path, json, contentType)`, such as an OAuth
  client's metadata document). `FakeOidcUser.EmailVerified` sets the ID token's `email_verified` (null leaves it out). `HostConfiguration` points a host's `Aronia:Identity:Oidc` at it. With
  `AroniaTestHost.StartAsync(…, listen: true)` and `AddMcp()`, a test signs in over OAuth and speaks MCP to `/mcp`
  (`RemoteMcpTests` uses the official C# MCP client).
- As built (M8-A): `SoftwarePasskey` is a software WebAuthn authenticator (an ES256 key, a `none` attestation,
  user-present and user-verified flags, a counter) that answers a server's creation and request options with the JSON
  a browser's `PublicKeyCredential.toJSON()` gives, so the host runs the real ceremony on them. `SignInBrowser` drives
  the sign-in pages with one: `RegisterPasskeyAsync(link)` (an invitation or recovery link), `AuthorizeAsync(url,
  redirectUri, provider)` (through `/oauth/signin` with the passkey, a named provider or `"local"`, and the consent
  page), `PasswordSignInAsync`, keeping cookies and sending `Origin` as a browser does. `FakeOidcProvider`
  `ProviderConfiguration(name)` configures it as `Aronia:Identity:Providers:{name}`, and `FakeOidcUser.Claims` adds ID
  token claims (groups for role mapping). Hosts with `AddIdentity()` in development send email through the
  `DevelopmentEmailSender`, whose `Sent` messages a test reads for the links (`UserIdentityTests`). M8-B1 adds
  `ApproveDeviceAsync(verificationUri, userCode, provider, decision)`: the person's side of a device sign-in (the device
  page, sign-in, and the consent page that shows the code); `OAuthServerTests` and the CLI's `BrowserSignInTests` use it.
  M8-B2 adds `SessionTokenAsync(host)` (a session-bound token for the Authoring API from the browser's session, as the
  host's pages get one) and `StepUpAsync(stepUpUrl, provider)` (the step-up page: the passkey, a named provider's fresh
  sign-in, or `"local"`); `ApprovalTests` approve changesets with them (`FakeOidcUser.Claims` sets `amr` and `auth_time`
  for a provider step-up).
- **Finding a container runtime.** With no `DOCKER_HOST` and no Docker socket, `Aronia.Testing` uses the rootless
  Podman socket under `$XDG_RUNTIME_DIR/podman/podman.sock`. Testcontainers' reaper (Ryuk) works there; set
  `TESTCONTAINERS_RYUK_DISABLED=true` if it doesn't on a machine. With that socket the Postgres servers run on the
  host's network, on a free port of 127.0.0.1 (`ContainerRuntime.UseHostNetwork`; `ARONIA_TEST_HOST_NETWORK=0` or `1`
  decides instead), for the reason `aronia dev` does; a server whose port another process took before it could bind it starts again
  on another one. It learns that from the container's log, so test containers log with the `json-file` driver (which Docker always has, and Podman takes
  for its `k8s-file`): Podman's default is often journald, which drops lines on a busy machine. Testcontainers starts Ryuk itself, with the machine's default
  driver, and waits for a line in its log; a start that loses Ryuk this way is tried again (three times) by `Aronia.Testing`, and where that still times out, set `log_driver = "k8s-file"` under `[containers]` in `containers.conf` and restart Podman's service. One start of a test server has 3 minutes in all, retries included, and then fails with a message that names what was started and these ways on; `ARONIA_TEST_START_TIMEOUT` (seconds) raises the limit for a slow first image pull. The limit and the message hold for both shared servers, Postgres and pgvector. Once a shared server's start has timed out, every other test that needs that server fails at once with the same message instead of waiting again. `ARONIA_TEST_POSTGRES` (a superuser connection
  string) uses an existing server instead of a container, and `ARONIA_TEST_POSTGRES_IMAGE` overrides `docker.io/library/postgres:18`.
  The template database is built by the same startup code a host runs (migrations, then the schema plan), once per
  manifest hash. A template that failed isn't kept: the caller whose configuration made it gets the failure, whoever waited for
  that template tries again with its own configuration, and an attempt starts by removing what a failed one left. Since M10-A a second shared server has pgvector, for vector search tests only (the shared server stays
  plain `docker.io/library/postgres:18`, as databases without pgvector are): `AroniaTestHost.StartAsync<TModel>(…, server: await
  AroniaPostgres.GetVectorAsync())`, `docker.io/pgvector/pgvector:pg18` by default (`ARONIA_TEST_PGVECTOR_IMAGE`
  overrides it, `ARONIA_TEST_PGVECTOR` names a server you run). `AroniaPostgres.StartAsync(settings)` starts a server of its own with other
  Postgres settings (a small `max_locks_per_transaction`, say), always as a container; the test that starts it disposes it.
- Helpers:
  - `await cms.Apply(plan)` (as built: `host.Plan(title, ns)` gives the typed builder, `host.ApplyAsync(plan, dryRun)`
    applies it, or a plan document, through `plans.apply`);
  - typed builders (`await cms.Create(new Article { Heading = "Hi", … })`);
  - `await cms.Publish(changeset)`;
  - `await host.RunEventHandlersAsync()` (M18-A): runs the site's event handlers over every committed event, after
    waiting for them to pass the consumers' horizon (`host.WaitForEventsAsync()`), then `JobScheduler.RunPendingAsync`
    runs what they queued ([10](10-platform.md#event-handlers));
  - snapshot assertions on published documents.
- **Guidance:**
  - integration tests for anything touching storage;
  - unit tests for pure domain logic;
  - no mock-only tests of persistence;
  - every bug fix gets a test that fails without it.

  Tautological, mock-only tests hide real bugs.

### Consistency tests the project itself keeps

- **Round trip:** for every field kind, `GET` → `PUT` is a no-op, and `PATCH` with the values `GET` returned
  creates no version.
- **Read models agree:** property-based tests check that the Authoring API's view of a published entry and its
  published document agree field by field. An oracle test against the source of truth serves the same purpose.
- **Dry runs agree:** for every operation, the dry run's result equals the real run's result. As built (M3,
  `ConsistencyTests`): for every write in the catalog, a case in `WriteFixtures` sets up fresh content and the test
  compares the dry run's response with the real call's (ids and hashes made in the call, and secrets, numbered by first
  appearance); a write without a case fails the test. The same class checks that every operation answers over HTTP (an
  unknown property is a typed `usage` problem; its first example runs to a result or a documented typed problem, never
  a 500), and that every field kind round-trips through `GET`, `PATCH` and `PUT` of each part with no new version.
- **Catalog docs:** every operation has a summary, examples valid against its input schema and its typed reasons, and
  every reason has a description and a hint (`ReasonCatalog`). The committed OpenAPI document
  (`docs/openapi/authoring.v1.json`) is current (`OpenApiTests`; `ARONIA_UPDATE_SNAPSHOTS=1` regenerates it, and CI
  diffs it).
- **Every documented image transform renders.** As built (M6-A): `MediaTests.Every_documented_transform_renders`
  requests each parameter and preset against a real upload in the file system store and decodes the output's size
  and format with libvips; other media tests cover the policy and signatures, focal-point crops, upload sniffing and
  limits, location stripping and the blob collector. `PlatformTests` covers jobs, retention, webhooks (a fake receiver
  on a loopback port checks Standard Webhooks signatures, retries, redelivery and auto-disable), SSRF guards and the
  health endpoints. The test host takes `cms.UseFileSystemBlobs(tempDir).UseNetVips()` like any host, and runs no
  worker loop: tests call `JobScheduler.RunPendingAsync`, `WebhookDispatcher.RunAsync` and `WebhookSender.RunAsync`.
- **Rate limits, AVIF, image safety and vector search** (M10-A): `RateLimitTests` (limits trip and recover on the fake
  clock per network, IPv6 /64, actor and client, made-up tokens, each API apart, exemptions, a bounded key table under
  20 000 networks); `MediaAvifTests` (AVIF unsigned and uploaded, the budget's WebP fallback and the `transforms.avif`
  job, the preset sweep, an adversarial set of decompression bombs refused in milliseconds, renders checking again);
  `VectorSearchTests` on the pgvector server with a deterministic fake `IEmbeddingGenerator` (`ConceptEmbeddings`:
  words map to concepts, so texts about one thing are near each other): semantic and hybrid ranking through REST, batch
  and GraphQL, visibility and preview stacks, paging per mode, chunking, reuse by text hash, unpublishing, a failing
  provider, a model or dimension change; and `GraphQL/M10AFixTests` for the M9-B2 verification's fixes.
- **Every blob store keeps the same contract.** As built (the v0 gap phase): `BlobStoreContract` (whole files,
  skipped puts of existing keys, concurrent puts, seekable range reads, a 12 MiB file streamed from disk, missing keys,
  deletes) runs against the file system store, `S3BlobStore` on MinIO and `AzureBlobStore` on Azurite, both started
  once per run with Testcontainers (`BlobEmulators`; `ARONIA_TEST_MINIO_IMAGE` and `ARONIA_TEST_AZURITE_IMAGE` override
  the images: MinIO no longer publishes images, so the default is a build of its last community release).
  `CloudBlobStoreHostTests` uploads through a host on each cloud store, serves the original whole and as a range,
  and renders a transform that is cached in the store. `ContainerRuntime.Configure()` (Aronia.Testing) points other
  containers at the Podman socket too.
- **Every starter builds and passes its E2E test** against a fresh host in CI. As built (M6-B),
  `scripts/e2e-template.sh` (in CI) packs every NuGet package at one version into a local feed and the npm packages as
  tarballs at the same version (`scripts/pack-npm.mjs` stamps every `@aronia-cms/*` package.json and restores it; the
  test checks each tarball and the template's `web/package.json` are at that version), builds a second project made
  with `-n Acme.Site --frontend none` with zero warnings, installs the template from the feed into a private template hive, runs `dotnet new aronia -n Example
  --frontend tanstack --skill`, and points the project at the feed and tarballs with a `nuget.config` and npm
  `overrides` it writes (never part of the template). It restores the CLI tool, builds with zero warnings and a
  current manifest (`AroniaVerifyManifest`), runs `aronia codegen --check` and the project's tests, starts the AppHost
  (`aspire run --detach` when `ARONIA_E2E_ASPIRE` names an Aspire CLI, as in CI; the built AppHost otherwise), waits for
  health, the seed and the rendered front page, checks the `--skill` copy against `aronia skill print`, drafts a change
  in a changeset and checks it through the front end's preview handshake (the cookie's flags, the draft with editable
  attributes only in preview, `private, no-store`, the event stream, exit), checks the published page is served from
  the front end's cache, publishes and waits for the new content (purged by the signed revalidate webhook, not
  expired: the cache keeps pages an hour), then stops the AppHost (no containers left; the volume persisted) and runs
  `aronia dev` the same way. `CodegenTests` checks the starter's committed `aronia.gen.ts` against its manifest. The E2E
  scripts and harnesses build through `scripts/build-retry.sh`, which tries a build again only when the runtime itself
  crashed ("Internal CLR error"), at most three retries; any other failure fails at once with its output.
- **Both storages under the same suites.** `ARONIA_TEST_STORAGE=sqlite` runs the integration, property, Razor and CLI suites on `Aronia.Sqlite`. A
  test about Postgres itself is skipped there with the reason and its counterpart in `tests/Aronia.Sqlite.Tests`. `scripts/e2e-sqlite.sh` runs the sample in
  Production on a file (seed, front end, publish, backup, a kill, a restore, a move to Postgres and back), `ARONIA_E2E_STORAGE=sqlite` runs the template's, the
  admin's and the Razor E2E scripts on one, and `scripts/stress/sqlite.sh` loads, kills and cuts it off ([perf](../perf/sqlite.md)). CI runs the suites and the first two.
- **Generator snapshot tests:** the source generator's output (registry, serializers, validators, route builders)
  is snapshot-tested against sample models, and every analyzer diagnostic has a test that triggers it. Snapshots
  live in `tests/Aronia.Generators.Tests/Snapshots/`; a mismatch writes a `.received.txt` file beside the snapshot,
  and `ARONIA_UPDATE_SNAPSHOTS=1` accepts new output.
- **Codegen snapshot tests:** `aronia codegen`'s TypeScript for the sample and test models is snapshot-tested the
  same way (`tests/Aronia.Cli.Tests/Snapshots/`), with a test that it contains no `any` or `unknown`, a test that
  the sample front end's committed `aronia.gen.ts` is current, and a test that runs the source generator over a C#
  content type, adds fields, and checks they arrive in the TS types.
- **The stdio MCP** (`McpStdioTests`): `aronia mcp` runs as a process against a host listening on loopback
  (`AroniaTestHost.StartAsync(…, listen: true)`), and the test speaks MCP to it: the handshake, the tool list and its
  annotations, and an agent's session (find an article, read it, update it with Markdown into its per-client changeset,
  a preview link, a publish that returns its dry run and a token, a refused bad token, the confirmed publish, the
  developer tools and a module's tool).
- **The M1 end-to-end script** (`scripts/e2e-m1.sh`) runs the whole path against real processes: Postgres in a
  container, the sample host, the site seeded with `aronia login` and `aronia seed` (M5-B), content written over HTTP, codegen from the host, the built front end fetched over
  HTTP, and a C# model change flowing through to the TS types. Starter E2E tests in CI grow out of it. Since M7 it also
  runs a second front-end instance with a revalidate secret to check its page cache: a HEAD is never stored, the news
  page's `Cache-Tag` merges both server functions' tags, and a publish of the page purges it. Since the v0 gap phase it
  configures the sample site's origin and an alias (`Aronia__Sites__main__Origin`, `Aronia__Sites__main__Aliases__0`)
  and checks that `GET /resolve?url=` on the origin returns what the path-based resolve does, that an alias answers
  with a 308 redirect to the same path and query on the origin, that an unknown host is `not_found`/`host`, and that
  `GET /sites` gives the origin (not indexable in development) and no aliases. Since M9-B2 it proves GraphQL:
  codegen's GraphQL outputs match the host and the front end's sources (`--check`), `aronia graphql register` sends the
  trusted documents (idempotent), `GET /graphql?id=` runs one with REST's caching (public, its cache tags in the header
  and `extensions.cacheTags`, 304 on its ETag, `private, no-store` with a preview token), an unregistered id is
  `not_found`/`trustedDocument`, and a second host in `Production` over the same database (`ARONIA_E2E_PROD_PORT`) runs
  only registered documents (the same text sent ad hoc is a 403) while the built front end, pointed at it
  (`ARONIA_E2E_PROD_WEB_PORT`), renders the article page's GraphQL author card with the GraphQL call's tags on the page.
- **The M8-C end-to-end script** (`scripts/e2e-admin.sh`, in CI) drives the review UI in headless Chromium
  (`playwright-core`, installed once into `ARONIA_E2E_ADMIN_PLAYWRIGHT`, default `~/.cache/aronia/playwright`, never
  into the repository) with its virtual WebAuthn authenticator (`scripts/admin-e2e.mjs`): Ola registers a passkey from
  her invitation (read from `Aronia:Email:Directory`), opens the approval URL "Claude" got from `request_review`, sees
  the rendered diff, is asked to step up (`Aronia:Approvals:StepUpWindow` is 20 seconds there), confirms and the page
  approves; an edit after the approval shows it dropped; approved again, it publishes; the connections page revokes
  Claude's connection, the passkeys page adds and removes one, and she signs out. The host runs on `http://localhost`
  (WebAuthn takes no IP address); ports `ARONIA_E2E_ADMIN_{PG,CMS,OIDC}_PORT` (55434, 5184, 3291); screenshots in
  `artifacts/e2e-admin/shots`. `ARONIA_E2E_ADMIN_SHARD=<part>` runs one of the parts its flows are split into
  (`node scripts/admin-shots.mjs --parts` prints them), each with its own host, database and
  `artifacts/e2e-admin/<part>/`, side by side when each gets its own ports (`ARONIA_E2E_ADMIN_{PG,CMS,OIDC,WEB,MODEL}_PORT`);
  `ARONIA_E2E_PREBUILT=1` skips the script's builds. A run fails when a flow it takes never ran. The UI's own logic is tested with Vitest and Testing Library on happy-dom
  (`packages/admin/test`, against a fake host), and `AdminTests` checks what the host serves (`/admin`, assets, headers).
  `SignInBrowser.SignOutAsync(host, csrf)` signs a test browser out.
- **The M7 end-to-end script** (`scripts/e2e-mcp.sh`, in CI) proves "Claude signs in as a user, edits into its
  per-client changeset, and the user publishes" with real processes: Postgres in a container, a fake OIDC provider and
  a Node "Claude" (`scripts/mcp-claude.mjs`: discovery from the 401, CIMD on loopback, the authorization code flow with
  PKCE through the consent page, then MCP over Streamable HTTP), and the sample host; the user publishes with a token
  of their own and the Query API serves the edit. `ARONIA_E2E_MCP_KEEP=1` keeps it running for a real MCP host
  (`claude mcp add --transport http aronia http://127.0.0.1:5183/mcp`). `RemoteMcpTests` is its automated twin.
  Since the v0 gap phase it also signs the CLI in through the browser: `aronia login --browser --no-browser` prints the
  authorization URL, `mcp-claude.mjs browser` plays the person's browser through the provider and consent page to the
  CLI's loopback listener, then `whoami` (the person), an agent's `whoami` (the agent token minted from the sign-in) and
  `logout`. `BrowserSignInTests` (CLI integration tests, `FakeOidcProvider`, a scripted browser behind
  `CliContext.OpenBrowser`) cover refresh after expiry, denial, the timeout and the client's metadata document.
- **Batch and GraphQL equivalence:** a batch returns the same data as its sub-queries run alone, and (from v1)
  GraphQL returns the same data as REST for the same plan. As built (M4-B, `BatchAndSearchTests`): every kind of
  sub-query, and a failing one, in one batch equals each single call (problems without their `traceId`), with the
  union of their cache tags. As built (M9-B1, `tests/Aronia.IntegrationTests/GraphQL`): every root field
  (`GraphQLRootTests`, `GraphQLSpikeTests`) returns the items, values and cache tags of the REST call it compiles to,
  per-type selections included; `GraphQLEndpointTests` covers the HTTP contract (caching headers, 304, statuses and
  media types, read and preview tokens, the ad-hoc gate, introspection); `GraphQLLimitTests` times an adversarial set
  of documents (each refused, or merged to a small read, within 250 ms), the cost budget after binding and variable
  coercion; the committed `aronia.graphql` must equal the schema the host serves. As built (M9-B2):
  `GraphQLProperties` (property tests, CsCheck) draws random selections from the test model (fields of every kind,
  references as stubs or expanded, `Ref<IPage>` as an interface, component unions, plain objects and lists of them,
  per-type selections on `entries(types:)` and `entry`, locales including `nb` reads of a source in fallback whose
  target is live in both locales) with random `where`, `sort` and page sizes, runs each as REST's `select` (a batch) and
  as a GraphQL document, and requires the same data, order, next cursor and cache tags (or the same problem), over
  published content and a preview stack (`ARONIA_PROPERTY_ITERATIONS`, `ARONIA_PROPERTY_SEED`);
  `GraphQLTrustedDocumentTests` registers documents and runs them by id outside development, and
  `GraphQLFixTests` holds the M9-B1 verification's fixes. In the CLI, `GraphQLCodegenTests` (the introspection module's
  snapshot, extraction, the sample's committed GraphQL outputs current) and `GraphQLCommandTests` (codegen's
  introspection equals the host's own type for type; documents register and run).
- **Preview equivalence:** reading a stack returns the same data as publishing its layers in order and reading the
  result, including listings, sorting and routes. As built (M4-B, `QueryProperties`): random changes to the shared
  drafts and a changeset (field values, slugs, draft-only pages, a tombstone), read through a preview token (sorted,
  filtered and paged listings, routes, every route resolved, the tree), equal the reads after publishing the shared
  drafts and then the changeset, minus what only a publish sets (version, status, publish times). As of M5-A an entry
  may be drafted in both layers (different fields; the same field in both would be a conflict that blocks the publish),
  two pages sit under a third whose slug either layer may change, and new pages go under the root or that parent, so
  the overlay (ADR 0013) is exercised: merged fields, parents renamed in a lower or a higher layer, pages drafted below
  a parent renamed in their own layer. As of M5-A2 the stack has two changesets over the shared drafts, and either
  changeset may unpublish or delete a page (an unpublished page may be drafted in a higher layer, which puts it back;
  a deleted one may not, since that publish is refused). As of M5-B a localized article in a two-locale site is
  drafted per part (invariant, en, nb) and unpublished whole or in nb, so the per-locale takedown rule is exercised;
  a source in fallback (en only) references that target (live in both locales), read in nb, so references in a
  fallback document are compared in the preview stack and once published.
  `StackOverlayTests` covers what the generator can't: a delete in a lower layer with a draft above it, the localized
  takedown cases one by one, a mount moved in a lower layer, and the overlay limit's warning.
- **Markdown parity and bounds (M5-A2):** the shared Markdown fixtures (`tests/fixtures/richtext/markdown`) are run by
  both parsers, with each unsupported construct's line and column where a fixture lists `issues`;
  `markdown/adversarial/cases.json` builds inputs up to the `$markdown` limit from repeated parts, and both parsers must
  agree on each (blocks, depth, unsupported kinds, or refusing it as too large) in time linear in its size: at most
  `maxGrowth` (10) times as long as the same input with every repeat count quartered (a quadratic parse takes about
  16), under a 2 s ceiling, the best of three interleaved runs (the server's parses run in a no-GC region, since
  collecting a growing document tree isn't linear; a wall-clock bound alone failed on CI's slower runners). `MarkdownInputTests` checks the server's typed problems (length, size, depth, nesting) over HTTP.
- **HTML input fixtures and bounds:** the core's HTML fixtures (`tests/fixtures/richtext/html-input`) check the
  document, unsupported kinds and each issue's kind, name, line, column and top-level block (and `allow` letting a case
  unwrap what a field doesn't allow); `html-input/adversarial/cases.json` builds inputs up to the `$html` limit from
  repeated parts (deep nesting, many tags, rows, breaks, entities and attributes, unclosed raw text and comments, long
  names and hrefs) and the converter must stay linear in time and allocated bytes under the same ceiling and
  `maxGrowth` check as Markdown (and a byte ceiling, so a quadratic tokenizer fails even when fast). `HtmlInputTests`
  checks the server's typed problems, warnings and `$html` writes over HTTP and plans on both storage providers. Random
  inputs include metadata in `head`, unclosed `colgroup` and `caption`, omitted end tags and inline blocks without
  spaces around them, and check that conversion never throws and that all text outside the excluded elements is kept,
  blocks never run together, and results pass the validator and a field's allow-list (about a third carry an
  allow-list; `ARONIA_HTML_PROPERTY_ITERATIONS` and `ARONIA_HTML_PROPERTY_SEED` lengthen and seed the bounded suite
  run).
- **Read models agree, as built** (M4-B, `QueryProperties`): random landing pages (a value of every field kind) and
  localized articles (two locales, references, rich text, plain objects) are published, and the Authoring API's view
  equals the Query API's document field by field (references by id; a renamed field's deprecated alias aside).
- **Concurrent publishes:** a property-based suite runs publishes, unpublishes and scheduled changesets
  concurrently and checks that every invariant in [03](03-content-model.md#invariants-summary) holds afterwards.
  As built (`tests/Aronia.PropertyTests`, CsCheck): random programs of shared-draft writes, changeset writes, entry
  and changeset publishes, conflict resolutions and abandons run against a real host and are checked after every step
  against an in-memory model of the field-level merge rules (`NoteModel`: published values, every layer's view,
  every draft's conflict markers) and against storage invariants (`Invariants`: versions never change, no draft keeps
  a field equal to the published value, markers only on changed fields, published documents match their versions,
  draft documents match their layers; as of M2-E also: entry types never change, a part's published version is a
  published version of that part, no deleted or unpublished entry has documents, and the worker leaves no due
  changeset scheduled). Route programs (`RouteProperties`) check the route invariants after moves, renames and mount
  changes. `ConcurrentProperties` runs rounds of two to four commands at the same time, including the
  scheduled-publishing worker beside entry writes: the model must explain each round's outcomes and resulting state in
  one of its orders (linearizability), and the invariants hold after every round; concurrent route rounds keep the
  route invariants. `ARONIA_PROPERTY_ITERATIONS` lengthens a run; a failure prints its CsCheck seed, which
  `ARONIA_PROPERTY_SEED` replays.

### The Razor front end

`tests/Aronia.Razor.Tests` (M19-B) has a small site of its own, a model with its templates, and asks it for pages over HTTP on
`AroniaTestHost`. Rules written in both C# and TypeScript run the same fixtures in both test suites, as Markdown and stega do:
`tests/fixtures/preview` (the handshake, slots and cookies), `images` (URLs and `srcset`), `seo` (the head's links, the sitemap,
robots), `addresses` (where a component's fields are edited) and `richtext` (the HTML). The TypeScript tests are beside the packages the rules come from.

The sample site is rendered twice, by `samples/web` (TanStack Start) and by `samples/Example.Razor`, from the same model and
content. `scripts/e2e-razor.sh` (M19-B) starts both on one host and compares them: every page of the sitemap in both locales and
the edges (a page hidden from search engines, 404s, redirects, odd spellings) have the same status, caching, cache tags, head,
structured data, text, headings, landmarks, links and images. The differences that are meant are named in the script: the
TanStack site reads the site's settings on every page, ten articles for the front page's three and each article's tags whole,
so it has their cache tags too. Then, in headless Chromium, the Razor site's pages pass axe on a desktop and a phone, light and
dark, and the admin's preview pane shows one: typing, the host's rendering of the draft, a click that opens the field, also of a
component in a list and inside rich text, editing in place, publishing, a preview link and its Exit, with the admin on the
site's origin and on another. Last the published site runs in Production, loses its database and gets it back.

Since M19-C the script also starts a site-only host over the same database, as a user that may only read, on another origin: the pages are the same as the first
host's, images come from `/__aronia`, none of the CMS's addresses are served, the admin's pane previews and edits on it, and a publish
shows up. A page at `/admin` is refused while the site and the CMS share a host name and allowed when they don't.
`HostNameTests` hold the rest: what answers on which host name, no background work, and a host deployed before or after the
other. `SiteOnlyDatabaseTests` ask a site-only host for everything it serves as a database user that may only read. `AroniaTestHost.StartReplicaAsync(changes)` starts such a second host over a test's database.

`tests/Aronia.Razor.Tests/Examples` is an app with visitors who sign in, a form and page endpoints, as the website documents them, and
`ExampleAppTests` runs it. `scripts/e2e-template.sh` proves the starter from the packages, without Node on the
`PATH`: built without a warning, `ARN0034` when a template is removed, tested, under `aronia dev` (the page, a 404, preview, a publish, an edited
template), the output of `dotnet publish` in Production, and under its AppHost. `ARONIA_E2E_TPL_ONLY=razor` runs that pass alone.

### Front end: `@aronia-cms/testing`

These fixtures come in v1 (built in M10-C1; as built below).

Playwright fixtures:

- **Global setup** applies the seed plan (idempotent, deterministic ids).
- **Changeset isolation per worker.** Each worker gets its own changeset. Tests write into it and view the site
  through a preview token, so workers can't see each other's changes and nothing touches published content. The
  changeset is abandoned at the end.
- For tests that need truly published state, a worker can get a **sandbox subtree** that is published and deleted
  afterwards, or a **cloned database** (a development-only endpoint backed by template cloning).
- The `cms` fixture tracks what a test created and cleans it up. `keep: true` opts out.
- Seed refs are typed from the plan: `seed.refs.hello`.
- As built (M10-C1), `@aronia-cms/testing`, on `@aronia-cms/client`'s Authoring API client (no shape of its own):
  - `definePlan({ … } as const satisfies Plan<Schema>)` ([08](08-agents.md#plans)) returns `{ plan, refs }`: the plan
    document (`version: 1` unless it names one) and each step key's entry id: the step's `id` when it names one (the
    entry `plans.apply` writes; M10-C2), else UUIDv5(namespace, key) as the host's `DeterministicId` computes it; a key the plan doesn't declare, a type the schema doesn't have and a field a create
    step's type doesn't have are type errors.
  - `@aronia-cms/testing/playwright`: `aroniaGlobalSetup(seed, { site })` applies the plan (a run is followed to its end);
    `aroniaTest<Schema>({ site, schema, sandbox })` extends Playwright's `test`. The worker fixture `aronia` creates a
    changeset (`Playwright: worker N (run …)`) and a preview token for it alone (`shared: false`, two hours); every
    test's browser context gets the token as the front end's `aronia_preview` cookie (what the handshake sets), so the
    site shows that worker's drafts over published content and no other worker's (`test.use({ aroniaPreview: false })`
    shows published content). The `cms` fixture writes there (`create`, `update`; `query` reads through the preview
    token) and, after the test, takes what it created or changed out of the changeset (`changesets.removeEntry`; an
    entry created in it goes with it) unless `keep: true`. `cms.create(…, { published: true })` publishes into the
    worker's **sandbox subtree** instead: a page of the configured type under the configured parent (`sandbox: { type,
    parent, fields: (name) => … }`), opened on first use, its pages deleted after the test and itself when the worker
    ends (a kept published page belongs outside it: give `parent`). The worker's end deletes the sandbox, abandons the
    changeset and revokes the token. Confirmations the host asks for are answered with a dry run's token, as a person.
    Tokens: `ARONIA_URL` and `ARONIA_TOKEN` (an Authoring API token that may write and publish). `cms.update` checks
    field names against the schema (any type's, or with `{ type }` that type's; M10-C2).
  - **A crashed worker's leftovers (M10-C2).** A worker that dies before its end (a killed process, a crashed browser
    runner) leaves its changeset open, its sandbox published and its preview token until it expires (two hours). The
    next run's `aroniaGlobalSetup` cleans them up first (`AroniaSession.cleanupLeftovers`, or `leftovers: false` to
    skip): an open changeset of another run that this package made (titled `Playwright: … (run …)` and its
    description starting with `Written by @aronia-cms/testing;`) is abandoned, and the sandbox it recorded is deleted
    first, deepest first: the worker chooses its sandbox root's id when it opens and writes it into that description
    (`Sandbox root: {id}.`) before anything is created, so the root and the pages below its path are found by id, never
    by slug, and a page that merely looks like a sandbox (`sandbox-design-review`) is never touched (M10-D). Both only
    when older than `olderThanMs` (two hours by default), so a run going on at the same time against the same host
    keeps its own. Every open changeset is read, `changesets.list` page by page (`after`, M10-D). Sandboxes of runs
    before M10-D recorded no root and are left for a person.
  - **Sandboxes are published.** A worker's sandbox pages show up in every other worker's listings (`routes`, the tree,
    a listing of their type), as published content does. A test that counts a listing filters by its own sandbox root
    or name (`sandbox-{worker}-{run}`) rather than expecting the site's whole listing; keeping them out of other workers'
    reads would need a visibility group per worker, which isn't built.
  - The cloned database (a development-only endpoint over template cloning) isn't built: the sandbox covers published
    state, and `Aronia.Testing` clones databases for .NET tests.
  - The sample front end has a Playwright suite on it (`samples/web/e2e`, two workers: drafts only through a worker's
    preview, four tests changing one field at once each seeing its own, a page created in a changeset, the sandbox's
    published state, `keep`); `scripts/e2e-testing.sh` runs it against the sample host and front end (headless
    Chromium cached outside the repository) and checks what the workers left behind.

## Environment sync

- **`aronia sync pull --from prod`** brings content into a lower environment:
  - It follows the source's change feed from a cursor that **the target keeps** (`sync_sources`), not a client file.
  - It applies the changes as a changeset on the target, upserting by id, then publishes it.
  - A three-way check reports entries the target changed since the last sync as conflicts, and leaves them alone
    unless `--theirs` is given.
  - **Personal data:** fields marked `[PersonalData]` are scrubbed with `--scrub`, and users and tokens are never
    synced.
  - **Blob fall-through:** missing blobs are fetched from the source on first use instead of being copied up front,
    so syncing doesn't mean copying terabytes.
- **`aronia sync push --to staging`** creates a changeset on the target. On production-like environments it waits
  for approval there ([09 Security](09-security.md#environments-and-policies)). Outside development the target takes it only from the environments it lists,
  `Aronia:Sync:PushFrom`.
- The rules are in the core's `Aronia.Sync`:
  - **The feed.** `sync.changes` (Authoring API, `content:read`) is an environment's change feed in sync's form: the
    entries whose published state changed after a cursor (`{transaction}.{position}` in the event log, read in
    transaction order as every consumer reads it, so a late commit is never skipped: an item's state is read as it is
    now, an event only says it changed), each with that state (`live`, `deleted`, the published parent of a tree page,
    the invariant part's and each published variant's stored values, the blobs its file names, its own visibility, and
    `firstPublishedAt`, when the entry first published there, outside the three-way check's hash), the environment's
    identity and the schema hash; the values are the stored parts with references as ids, not shaped documents, so they
    have no reading locale and resolve when published and read in whatever locale is read; `scrub` replaces `[PersonalData]` values before they leave (the field's declared
    placeholder, with `{hash}` as 8 hex characters stable per entry and field; else a required text field's with
    `scrubbed-{8 hex}`; else an empty list, the field's default when it can't be null, or null: values that publish,
    which the build checks, ARN0029 in [04](04-schema.md)); `entries` reads given entries again. Pages hold up to
    `limit` entries (100, at most 500). One call reads at most 10 event pages (10,000 events) and stops there with
    `more: true` and the cursor it reached in `next`, even when it collected no items and even when the log ends exactly there,
    so the next call may return no items. It is every site's feed, so a reader whose `content.read` has a site limit is refused it
    ([09](09-security.md#grant-limits-m21)). A page that names a file by anything but its SHA-256, a size and a media type is refused whole:
    `usage`/`badInput` for a push, `unavailable`/`syncSourceUnavailable` for a pull.
  - **Personal data on the source.** A source scrubs whatever the reader asks where `Aronia:Sync:RequireScrub`
    is on (unset: on everywhere but development), and for a reader without the permission `sync.readPersonalData`
    (which `*` doesn't stand for and no built-in role has: name it in a role, `Aronia:Access:Roles`; the local
    developer, an identity of development only, holds it). The page says so (`scrubbed`). A push of a scrubbed page
    is refused (`refused`/`environmentPolicy`) when it would replace a real value: an entry live on the target
    with a non-empty `[PersonalData]` value that differs from the placeholder; entries the target lacks, or whose
    personal data there is empty, are pushed with the placeholders. So a developer signed in through an identity
    provider on a development host (not the local developer: without `sync.readPersonalData` their feed is scrubbed
    where `RequireScrub` is on) can push new content, and is refused only over real values. A pull isn't guarded the
    same way: pulling a scrubbed page into an environment that holds real values puts the placeholders there (a pull
    reads from a higher environment into a lower one, where that is the point; [09](09-security.md)).
  - **Sources.** A target pulls from sources configured on its host: `Aronia:Sync:Sources:{name}` with `Url` and
    `Token` (a token of the source with `content:read` only; a service token, say), optionally `ReadToken` (a Query
    API read token, for fall-through from a private site) and `AllowPrivateNetworks` (outside development only public
    addresses are fetched from, through `SafeHttp`); `Aronia:Sync:PageSize`, `Timeout` (a request to a source, reading
    its answer included) and `MaxResponseBytes` (the largest page a target reads, 64 MiB; a larger one fails the step).
    `aronia sync pull --from <name>` names one; give it the name the environment has in `aronia.json`.
  - **A pull** (`sync.pull`, `content:publish`) is one step a call, each in one transaction. The source is read before the
    transaction opens (`IOperationPreparer`), so no connection, lock or SQLite writer waits for it; the transaction takes the
    source's lock, and when another pull or a reset moved things on meanwhile, the step reads again from there (a few times at
    most, then `conflict`/`concurrentChange`). While the source's feed has
    more, read the next page from the cursor the target keeps (`sync_sources`: the source environment, the cursor, the
    pending sync changeset, whether the feed was read to its end) and write it into the source's sync changeset (kind
    `sync`) as a plan, so every write goes through the operations' handlers: an upsert by id of the default locale's
    values with the invariant part's, a set per other published variant, an unpublish of each variant published here
    that isn't published there (variants aren't deleted: there is no such operation, and the values stay as a draft), a
    move when a page's parent changed, an unpublish or delete for what isn't live there. A page may move under a
    parent the same changeset creates: both publish together. An entry new to the target
    keeps when it was first published at the source as its [original publish time](03-content-model.md#original-publish-time)
    (capped at the target's now, since clocks may disagree) when the actor syncing holds `content.backdate` without grant
    limits (the local developer does), in a pull and a push alike: a pushed page is the caller's to write, so without the permission the
    copy records the moment it publishes there, and sync never fails over it. Before the steps, an entry
    deleted here that is live there is restored in the changeset (a changeset that records an entry's restore may draft
    it; publishing restores it and publishes those drafts in one step), and parts published there but unpublished here
    are forked into the changeset, so they publish even where their values here are already the same. The cursor moves
    in the same transaction, so a page is applied once or not at all; a failed step repeats. An item's end time is
    carried as the source has it even if it passed here: the sync changeset publishes the entry with it and the
    worker takes it down next. If the entry is already down here and the source's time
    has passed here, the item settles as unchanged and records the entry's place here as its base, so repeating the sync
    neither brings it up nor takes it down again. Once read to
    its end, the next step publishes the changeset through the publishing pipeline, or, where the target's approval
    policy needs an approval, asks for its review (`awaitingApproval`, with the approval link) and waits; a sync
    changeset abandoned meanwhile is dropped (its changes come again when they change again, or with `--reset`). Each
    published entry's state is then recorded (`sync_entries`, its hash) as the next pull's base. A changeset a person
    publishes later (after approval) can't be read back that way: an editor may have changed an entry here since. So
    each page sync writes records for the entries it wrote the base they will have once that changeset publishes,
    computed as publishing would (`sync_pending_bases`), and the next step of that source takes those as the
    bases, so an edit made here after that publish is a conflict, not the base. Only what sync itself wrote becomes a
    base: an entry sync didn't write keeps its earlier base, and an entry sync wrote that a reviewer changed further
    in the changeset gets what sync wrote as its base, for a person's publish and the sync's own publish step alike;
    an entry with no earlier base gets none, so the reviewer's edit is reported. A reviewer's edit already in the
    sync changeset is a conflict when the source changes that entry again, unless `--theirs` is given. A page the
    changeset creates is recorded with the parent publishing gives it. A page that isn't live in any language keeps
    its place in the target; when it is live again it takes the source's place, or conflicts if it was moved here.
    An entry new to the target with no published language gets its invariant part alone. A page among them is drafted
    at the site's top level until a language is published.
    An end time on a language that isn't published is carried, set, changed and cleared alike, but only while the
    entry has a live part after the publish; a time on a language the target has no part for is left out
    until the source publishes it, when it comes with its time; a time set in the target meanwhile is a conflict, as
    for a published language. For an entry that won't be live, the state is recorded with the hash, so a change made
    here since is a conflict. A changeset with no pending bases at all (published without waiting, or from before they
    were recorded) has nothing sync wrote recorded: its entries keep their earlier bases, or none, and what it published
    is not adopted. An entry in the open sync changeset that the source changes again is taken out and compared
    with the published state, so a source that reverses a change, changes it again, deletes, unpublishes or clears an
    end time gets the published state as its base. A created entry is written over while the source has it live,
    taking out only the languages the source no longer has. Once the source no longer has it live, it and what still
    refers to it or sits under it leave together after the page's own changes; reviewer work in that set
    makes it a conflict and keeps it, while work sync wrote that only goes because of it is set aside and reported,
    except one already settled as unchanged here, which leaves unreported.
    A conflict keeps exactly what the changeset had. Pending bases keep only the state the comparison needs, not blob
    metadata or signed access, and go when the changeset settles (published, abandoned or failed). Agents confirm the
    publish step with a dry run's token.
  - **One bad entry doesn't stop a sync.** An incoming entry whose values wouldn't write here (they don't normalise)
    or break a publishing field rule (a required value, pattern or length) is left out and reported
    (`invalid`, with reason); entries that refer to one left out or one the target lacks are reported
    `missingReference`. A reference to an entry deleted here is kept as the source has it: an optional one reads as
    `null` (left out of lists), a required one sets the entry aside (`invalid`). Before the changeset publishes or is reviewed, it is validated as publishing would; an entry validation names (its route taken, a duplicate value, a
    computed value this code can't compute, a publish check that throws, a page deeper in its tree than one may be) is removed from the
    changeset and reported (`invalid`), with drafts referring to an entry it created, and the next step publishes the
    rest. The cursor moves on: an entry set aside returns on its change or `--reset` (not a
    conflict, so `--theirs` skips it).
  - **The three-way check.** An incoming entry the target has is left alone and reported as a conflict
    (`changedHere`) when the target changed it since the last sync: its published state differs from the recorded
    base, it was moved or given another visibility or end time while unpublished, or it has drafts written here; for
    an entry never synced, when this environment wrote it (a version or draft since the database's identity was
    stamped or adopted: what a restored copy brought doesn't count). An entry deleted here since the last sync is
    changed here too. A change of the model alone is not a change here, except where it publishes new versions (a
    type's first localized field) or comes between a sync's review and its settlement. An entry already equal to the
    incoming one just gets its base. `--theirs` takes the incoming state (restoring an entry deleted here), and first reads again the conflicts
    earlier pulls left (they stay marked until written). Entries that refer to an entry the target lacks and the page
    doesn't bring are reported (`missingReference`) and skipped; references are the declared reference fields
    (references, assets, links, links in rich text, shared components) and a page's parent.
  - **Refused:** a source running another schema (`conflict`/`schemaMismatch`: sync moves content, not schema; deploy
    the same model), and a source now another environment than the cursor's
    (`conflict`/`syncSourceChanged`; `--reset` reads its feed from the start).
  - **Blob fall-through.** A pulled asset's blob is recorded with `metadata.fallthrough` (the source, the asset, the
    file name), not copied. The first time its bytes are needed (the asset or a transform is served, a background
    render), `AssetServer` fetches them from that source's Query API, checks their SHA-256, size and media type (sniffed as an upload's is; `video/mp4` also fits a HEIF image, as earlier versions stored some) against the
    blob, and keeps them; anything else isn't kept and the asset isn't served. Requests for the same missing blob share
    one fetch; the fetch has a total timeout (`Aronia:Sync:Timeout`, the bytes included), and one that fails, is cut off
    or times out keeps nothing, is logged, and the asset answers 404 (never a 500). Nothing is fetched on a restored
    database until it is adopted. A restricted asset's file ([09](09-security.md#visibility-m20)) is served by the
    source only on a signed URL: when the plain one is refused, the target reads the asset from the source's
    `sync.changes` (`entries=`) with the source's `Token`, whose items sign each restricted asset's file (`blobs[].access`,
    for a reader of the feed sees every asset, as an authoring reader does), and asks again with it. A source that refuses
    that token (or gives no signature) is `refused`, not `missing`.
  - **Fetching every file at once.** Fall-through needs the source for as long as a file hasn't been asked
    for, so a site moved by sync ([02](02-architecture.md#moving-to-postgres-or-back)) fetches them all before its old
    host stops: `aronia sync files [--from <name>]` calls `sync.fetchFiles` (`content:write`) until it is done. Each call
    is one page of the blobs that still fall through and that their asset still uses (a version, draft or conflict marker
    of the asset the sync recorded names the hash; one nothing uses is the collector's), from `source` (an unknown one is
    `not_found`/`syncSource`) or every source, `after` a SHA-256, `limit` 20, at most 100, and about 15 seconds of
    fetching, in SHA-256 order. A blob whose bytes are in the blob store already (fetched on first use) is
    `present`; any other is fetched as fall-through fetches it (the shared fetch, the hash and size check, the timeout,
    streamed to a file in the staging folder and put in the store under the row's own key, so S3 and Azure work as the
    file system does) and is `fetched`, or `failed` with its reason: `missing` (the source answers 404), `mismatch`,
    `refused` (restricted there, and the source refused the token the signed URL), `unreachable` or `unknownSource` (the
    source it came from is no longer configured). The fetches happen before the operation's transaction opens (the
    executor's preparation step, `IOperationPreparer`): the page is read in a short read of its own and the sources are
    asked with no connection, lock or SQLite writer held. The transaction then only writes: a present or fetched blob's grace
    period starts over as an upload's does (if the collector removed it meanwhile, it is `removed` and its file goes
    with [the removed files](10-platform.md#removing-files), after their grace), and its `metadata.fallthrough` is removed. The answer lists each file and
    says how many still fall through from every source (`left`, the failed ones included), with `next` and `more`. Running it again is safe: it looks only at what still falls through, so it fetches what failed
    and nothing twice. A dry run lists what it would fetch (`wouldFetch`). On a restored database it is
    `unavailable`/`restoredDatabase`. Transforms aren't fetched: they are derived, and this host renders them from the
    files (on first use, or `transforms.avif` for the presets' AVIF).
  - **A push** (`aronia sync push --to <env>`) reads this environment's `sync.changes` from the cursor the target keeps
    for it (`sync.sources`: `push:{this database's id}`) and sends each page to the target's `sync.push` (`content:write`),
    which applies it as a pull's page is applied (the page must continue from that cursor); files the target lacks
    come back as `missingBlobs`, and the CLI uploads them from here and sends the page again. It reads each file
    through the Authoring API (`uploads.file`, `content:read`, which the local environment needs for `sync.changes`
    already): one way for public, restricted and unpublished assets alike, with no signed URL or `access` value in the
    output, and a file the token can't read or that is gone ends in a message saying why. Finishing publishes the
    changeset in a `development` target and asks for its review everywhere else, where it waits for a person's
    approval (M8-B2's gate; finishing first sets aside what wouldn't publish, and the CLI finishes again). A push
    after an earlier one a person published or abandoned settles it first, so its pages compare with what that push
    left. Users, tokens, identity and secrets are never part of the feed. The target takes pages only from an environment whose
    name (or database id) it lists in `Aronia:Sync:PushFrom` (`Aronia__Sync__PushFrom__0=staging`), else `refused`/`syncPushNotAccepted`; a `development`
    target takes any while none is listed. What the name proves: [09](09-security.md#environments-and-policies).
  - Events: `sync.applied` (audit class) for each page written, each set of entries set aside (`setAside`), and each sync
    changeset finished (without its changeset id when the caller doesn't see it). `scripts/e2e-sync.sh` is the end-to-end proof (three hosts: pull with scrub, a conflict and
    `--theirs`, fall-through and `sync files`, an entry deleted and restored there, restored mode and adopt with its confirm token, a push
    awaiting approval, approved, and a second push applying a change).
- **Restored databases are detected.** Each database stores the environment identity it was created for. When a host
  starts against a database that belongs to another environment (a `pg_dump` of production restored locally), it
  starts in **restored mode**: the scheduler, webhooks and outbound integrations are off until
  `aronia env adopt` is run. Host names come from configuration anyway, so nothing points at production.
- The `environment` table holds one row, `environment_id` (a UUIDv7 of its own),
  `name`, `kind`, `created_at`, and `adopted_at`, `adopted_by` and `adopted_from` (the identity it replaced). The first
  host that starts against a database stamps it (a startup task, `EnvironmentState`, after the migrations) with its
  configured kind (`Aronia:Environment`) and name (`Aronia:EnvironmentName`, lower-case letters, digits and dashes;
  the kind when unset). A host whose name or kind differs finds the database **restored** and logs a warning naming
  both. In restored mode the jobs scheduler queues and runs nothing (registered jobs wait; `jobs.run` queues a run that
  waits), the webhook dispatcher and sender do nothing, email is refused (`users.invite` is
  `unavailable`/`restoredDatabase`, recovery requests wait for the job, sign-in notices aren't sent), the vector
  indexer and query embeddings call no provider (vector searches rank by full text), `sync.pull` and `sync.fetchFiles` are `unavailable`/`restoredDatabase`, sync's blob fall-through
  fetches nothing, and the admin assistant is off; content, the Query API, publishing, scheduled publishing, runs and the full-text indexer work as
  usual (they touch only this database). Per the policy table ([09](09-security.md#environments-and-policies)) a
  `production` host reports a restored database (`restoredOutboundOn`) and keeps outbound work on (a restore there is a
  recovery). Loops, the assistant and the admin's page read the identity again while restored (every 5 seconds at most),
  and `system.status` and `GET /meta` whenever they are asked, so an adoption on one replica is seen by the others. **`aronia env adopt`** (`environment.adopt`, `settings.manage`) stamps the database with this
  host's name and kind and a new id (so a sync source can tell the copy from the original), records `environment.adopted`,
  and, outside production, quiets what came with the copy: webhooks made through the API are disabled
  (`disabledReason` names the source; their URLs were the other environment's; enable them again with
  `webhooks.update` once checked), deliveries not sent are dropped, the webhook consumer moves to the end of the log
  (nothing from before the adoption goes out), queued and running job runs fail, the input of job runs and of finished runs (a plan's content) is cleared, and pending recovery requests are
  removed. The credentials that came with the copy are revoked too: every API token (personal, service,
  read, preview, agent and OAuth), every OAuth connection with its unused codes and refresh tokens, every session, and
  every service client's secret (rotate one, `clients.rotateSecret`, to use it here), and every invitation and recovery
  link not yet used (it expires: an emailed link signs its holder in, so one sent from production mustn't open the copy;
  invite again on the copy for a new one), so production's people and services don't open the copy with what they hold
  there. The token making the call stays, with the token it was made
  with and their connection and session: revoking it would leave a copy no one is signed in to, so it is reported
  (`keptToken`) and its owner revokes it once signed in another way (`tokens.revoke`) if it came with the copy.
  Passkeys and passwords stay (they are the person's; a passkey works only on the domain it was made for), so the
  copy's users sign in again. Rows are only marked revoked, never removed, so stored work that names them still
  resolves, and approvals given with a revoked token are voided. `keepCredentials` (`--keep-credentials`) keeps them all.
  That needs the confirm token from a dry run, which shows the counts (`quieted`: `webhooks`, `deliveries`,
  `jobRuns`, `recoveryRequests` (including queued invitation and administrator recovery emails), `tokens`, `connections`, `sessions`, `clientSecrets`, `links` and `keptToken`). A
  production host only stamps the database again (no token; `quieted` all zeros): its webhooks, deliveries, jobs and
  credentials are production's own, a restore there being a recovery. Nothing is ever
  adopted silently. `aronia env status`
  shows the identity beside the host's; `system.status` reports it (`restored`, `identity`), `GET /meta` has `restored`,
  and `aronia doctor` warns; readiness stays healthy (the host serves and publishes; only outbound work waits).
  A database prepared outside a host (`Aronia.Testing`'s templates) isn't stamped; each test host stamps its own clone.
  What detection doesn't catch, by design: a restore into an environment of the same name and kind isn't restored mode
  (a production backup restored into production is a recovery, and its outbound work should run); a host without
  `ASPNETCORE_ENVIRONMENT` (or `Aronia:Environment`) is a production host, so a copy opened by such a host reports
  `restoredOutboundOn` and keeps sending; and a dump from before the environment table had an identity has none, so the first host
  that starts against it stamps it as its own (adopt nothing; check its webhooks by hand). Until it is adopted, the
  copy accepts the source's tokens, sessions and passkeys (with the Data Protection key ring, `data_protection_keys`):
  restored mode holds outbound work, not sign-ins (the production rehearsal adopts its staging copy with production's
  admin token, which adopting keeps as the caller's). Keep a restored copy where only the source's people reach it
  until it is adopted.
- **A database restored on another Postgres server**, whatever its environment, goes on delivering events where the dump left off ([10](10-platform.md#event-log)). Those who
  kept a cursor in its feed start over: `sync pull` from it is `conflict`/`syncSourceChanged`, and `sync pull --reset` reads the feed from
  the start (the three-way check still protects the target's changes). A push from it needs `--reset` too.

## Docs as tested artifacts

Documentation stays right only when tests enforce it. Aronia's tests check
that:

- every operation has a summary, examples and a reference entry;
- every error reason in the enum is documented, with a hint;
- every CLI command and option is named in the reference next to its command;
- every command and option that the skill mentions exists;
- code blocks marked `aronia-test` in the docs run in CI against a test host;
- the generated OpenAPI documents, TS types and skill are current (CI regenerates them and fails on a diff).

As built (M5-B, `tests/Aronia.Cli.IntegrationTests/DocsTests.cs` with the catalog tests in `ConsistencyTests`): every
operation has a summary, examples valid against its schema and documented reasons, and a reference entry in the
skill's `reference.md`; every reason has a description and a hint; `docs/reference/cli.md` is
generated from the command tree and current, and names every command and every option in its command's section; every
`aronia …` command line and `--option` the skill mentions exists; the sample's committed skill is
current; and the rules in the skill and the MCP instructions are 08's, word for word. `ARONIA_UPDATE_SNAPSHOTS=1`
regenerates the CLI reference and the sample's skill. `aronia-test` code blocks are v1.

As built (M10-C2), `aronia-test` blocks (`tests/Aronia.Cli.IntegrationTests/DocExampleTests.cs`): a fenced block whose
info string has `aronia-test` after its language, in the README or any page under `docs/` (the generated CLI reference
aside), runs against a test host of the sample site. Each document gets a fresh host, signed in (`aronia login`) and
seeded (`aronia seed`), and runs its blocks in order, so a later block sees what an earlier one did; the seed's ids are
UUIDv5(namespace, key), so a document can name a seeded entry by id. One format per kind, by the block's language:

| Language | What runs | Expectations |
|---|---|---|
| `sh` | Each line is a `aronia` command (nothing else is allowed), run in `samples/` | Exit 0 unless the line's comment says `# exit N`; `# expect TEXT` checks the output; `# => NAME=$.path` keeps a value of the JSON envelope as `$NAME` for later lines; several directives are separated by `;` |
| `http` | Requests: `METHOD /path`, headers, a blank line, a JSON body; another `METHOD /path` line starts the next | `# => STATUS [TEXT]` (a 2xx status when it says nothing); an Authoring API request without `Authorization` carries a token of the signed-in session |
| `graphql` | A document posted to the Query API's GraphQL endpoint (`# variables: {…}` gives variables) | No `errors`, and data; `# => $.path = JSON` checks a value of the response (M10-D) |
| `yaml` | A plan, applied with `aronia apply` | It applies |

In `sh`, `http` and `graphql` blocks every comment is a directive or prose in parentheses (`# (the local developer)`);
any other comment fails the block, so a misspelt directive can't pass by asserting nothing (M10-D).

A test also checks that the key examples are such blocks: the README's walk through the sample (CLI and a Query API
call), a Query API call and a GraphQL query in 06, and the CLI's main flow and a plan in 08. Other examples in the spec
stay illustrative (they use models other than the sample's).

## Repository layout (for implementation)

```
aronia/
├── src/                 # .NET packages (see 02 Architecture)
├── packages/            # npm packages
├── templates/           # dotnet new templates and front-end starters (Aronia.Templates; scripts/e2e-template.sh)
├── tests/               # .NET tests; E2E for each starter
├── scripts/             # end-to-end scripts (e2e-m1.sh, e2e-template.sh, e2e-mcp.sh, e2e-admin.sh, e2e-sync.sh,
│                        #   e2e-testing.sh, e2e-cli-dist.sh, e2e-efcore.sh) and the pack scripts
├── packaging/           # Homebrew and winget templates the release workflow fills
├── docs/                # spec (now), reference and guides (later)
└── samples/             # one reference site used by E2E and docs: aronia.json, Example.Model, Example.Cms, web/
```

The npm packages and the sample front end form one pnpm workspace at the repository root (`pnpm-workspace.yaml`,
TypeScript strict, Vitest). The packages build to `dist/` with `tsc`; the front end depends on them as
`workspace:*`.

Keep a single sample site. Several example sites each need their own database and fixtures, and they
collide.
