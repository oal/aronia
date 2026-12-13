<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/aronia-mark-dark.svg">
    <img src="docs/brand/aronia-mark-light.svg" alt="Aronia" width="120">
  </picture>
</p>

# Aronia

Aronia is a headless CMS for .NET teams. It runs as a library inside your own ASP.NET Core app, stores everything in
PostgreSQL, and serves any server-rendered front end; TanStack Start and Astro have adapters and starters. Content
types are C# records in git, and the build turns them into a schema manifest, planned database migrations and
generated TypeScript types. Every authoring operation is defined once and reached the same way over HTTP, from the
`aronia` CLI and through MCP, so coding agents and editors' assistants work with the same rules, dry runs and typed
errors as people. Editors get an admin at `/admin` with a live preview of the site, a shared draft per page, and
changesets that are reviewed, approved and published atomically.

## Status

Aronia is **pre-release** (version 0.1.0). The three planned cuts are code-complete: v0 (the content model), v1 (the
production surfaces: identity, approvals, GraphQL, sync, hardening) and v2 (the admin), each proven by unit,
property-based, integration and end-to-end tests ([12 Roadmap](docs/spec/12-roadmap.md)). It has not run a production
site yet, and APIs may change without notice before a first release. The packages are published as previews: on NuGet
([`Aronia`](https://www.nuget.org/packages/Aronia) and the rest of `Aronia.*`) and on npm
([`@aronia-cms`](https://www.npmjs.com/org/aronia-cms)).

## Features

- **Code-first content model.** Entries, per-locale variants with an invariant part, components with stable keys,
  typed references with integrity checks, assets with image transforms and focal points, singletons, multi-site with
  locale fallback chains and per-environment origins (configuration, never the database).
- **Schema changes as plans.** A model change shows up as a reviewed plan of steps, with expand/contract for renames
  and removals so consumers keep working.
- **Drafts, changesets and approvals.** A shared draft per page; changesets that fork drafts, merge field by field with
  conflict markers, preview as a whole and publish atomically or on a schedule; review requests, passkey step-up and
  four-eyes approval.
- **Routing.** Typed route patterns: tree pages, and collections mounted under a page; redirects kept from route history.
- **Query API.** Published-only REST and read-only GraphQL compiled by one query engine, with `select`/`where`/`sort`,
  batched queries, cache tags for invalidation, preview stacks, full-text search and optional vector search (pgvector).
- **Authoring API.** REST with OpenAPI 3.1, dry runs and confirm tokens, idempotency keys, chunked runs for large plans.
- **Agents.** The `aronia` CLI (a .NET tool and native binaries) with plan files, export/import and environment sync;
  a stdio MCP server in the CLI; a remote MCP server with its own OAuth 2.1 server, where an assistant edits into its
  own changeset for a person to review.
- **Front end.** Generated TypeScript types, a typed client, rich text as ProseMirror-shaped JSON with renderers,
  `@aronia-cms/react`, `@aronia-cms/tanstack-start`, `@aronia-cms/astro`, live preview and revalidation webhooks,
  Playwright fixtures in `@aronia-cms/testing`. Or stay in .NET: the host renders the site with static Razor components
  (`Aronia.Razor`), in the CMS's process or in a site-only host of its own.
- **Admin.** An entry editor with autosave, history and restore, rich text on TipTap, a preview pane, the page tree,
  a media library, changesets, people and roles, in English and Norwegian, checked against WCAG 2.2 AA.
- **Identity.** Built-in users with passkeys and email invitations, OIDC providers with role mapping, tokens per actor.
- **Platform.** A transactional event log feeding webhooks, cache invalidation and search; Postgres-backed jobs;
  file system, S3 and Azure blob stores; rate limits; OpenTelemetry. Postgres and a blob store are all it needs.
  Your own EF Core tables can refer to entries and join published content in one query (`Aronia.EntityFrameworkCore`).

## Getting started

Aronia runs from source today. You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), Node.js 22 or later
with [pnpm](https://pnpm.io) (`corepack enable`), and Podman or Docker.

Start Postgres and the sample host: the website of Halvard Outdoor, a made-up maker of outdoor gear, with a journal of
articles, pages, authors and tags in English and Norwegian:

```sh
podman run -d --name aronia-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_example -p 127.0.0.1:5432:5432 postgres:18
dotnet run --project samples/Example.Cms        # http://localhost:5180, Development environment
```

Startup migrates the database and applies the model's schema plan. The admin is at http://localhost:5180/admin; in
development its sign-in page offers the local developer over loopback.

Seed the sample content with the CLI, from `samples/`. From source, the CLI is
`dotnet run --project ../src/Aronia.Cli --` (for example `alias aronia='dotnet run --project ../src/Aronia.Cli --'`):

```sh aronia-test
aronia login                                                      # (the local developer, in development)
aronia seed                                                       # (the sample's pages, articles, authors, menus and redirects)
aronia find article                                               # expect Layering for autumn hikes
aronia get 5d4d1f01-2ed0-5323-bf20-4df46f54f831 --path heading    # expect About Halvard
```

The about page's id is the same everywhere: a seed plan's ids are UUIDv5(namespace, key). A website reads what is
published through the Query API, with no token:

```http aronia-test
GET /api/query/v1/sites/main/resolve?path=/about
# => 200 "heading":"About Halvard"
```

Then build the npm packages and run the sample front end (TanStack Start) against the host:

```sh
pnpm install && pnpm build                       # at the repository root
pnpm --filter example-web dev                    # Vite dev server on port 3000 (ARONIA_URL defaults to http://localhost:5180)
```

The same site is also written in Razor, for .NET teams who don't want Node: the CMS, the admin and the website in one process
([samples/Example.Razor](samples/Example.Razor/Program.cs)):

```sh
dotnet watch --project samples/Example.Razor     # http://localhost:5190, the admin at /admin; the same database
```

Remove the database container when you're done: `podman rm -f aronia-pg`. [AGENTS.md](AGENTS.md) has the details,
including how to build and test everything.

Code blocks marked `aronia-test` here and in the docs run against a test host of the sample in the test suite, so
they stay true ([11](docs/spec/11-dx-testing.md#docs-as-tested-artifacts)).

### A new project

A project starts from the template (a preview, so name the version):

```sh
dotnet new install Aronia.Templates::0.1.0-preview.1
dotnet new aronia -n Example --frontend tanstack    # or astro, or none; --skill adds a skill for coding agents
cd Example && aspire run                            # or: aronia dev
```

That starts Postgres, the host with its seed applied, `aronia codegen --watch` and the front end, with preview and
revalidation wired up. `--frontend razor` (in the template here, and in the next preview) writes a project without Node instead: the host
renders the site itself.

## A taste

A content type is a C# record. Attributes carry validation, labels and editor hints, and the route pattern is typed
(from [samples/Example.Model](samples/Example.Model/Article.cs), shortened):

```csharp
[Page("article"), Localized, Display("Article", Description = "A journal story, listed under the journal by year.")]
public sealed partial record Article : IPage<Article>
{
    public static RoutePattern<Article> Route { get; } = RoutePattern.For<Article>()
        .MountedAt<SiteSettings>(s => s.NewsPage)
        .Segment(a => a.PublishedOn, "yyyy")
        .Slug();

    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    public RichText<Quote> Body { get; init; } = RichText<Quote>.Empty;

    [Invariant, Filterable, Sortable]
    public required DateOnly PublishedOn { get; init; }

    [Invariant]
    public Ref<Author>? Author { get; init; }

    [Invariant, MaxItems(5), Filterable]
    public Refs<Tag> Tags { get; init; } = [];

    public Components<ISection> Sections { get; init; } = [];
}
```

The host registers the model in its own `Program.cs`:

```csharp
builder.AddAronia(cms => cms
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")!)
    .AddContentModel<ExampleModel>()
    .AddSite<MainSite>()
    .AddAdmin());
```

`aronia codegen` turns the manifest into TypeScript types for the front end, and the CLI does everything else an
author can (see the [CLI reference](docs/reference/cli.md)):

```sh
aronia find article --status draft            # entries by type and status
aronia cs new "Spring campaign" --use         # a changeset, made the write target
aronia set <id> summary="A new summary"       # an edit, written into the changeset
aronia cs preview                             # a preview link for the front end
aronia cs publish --dry-run                   # what publishing would do, and a confirm token
aronia mcp --env local                        # the stdio MCP server for a coding agent
```

## Principles

1. **One core, many faces.** The domain core is the only place rules live. The Authoring API, CLI, MCP server,
   SDK and the admin are all clients of it. Nothing gets a back door: not the CLI, and not an extension
   module.
2. **Code is the schema.** Content types are C# types in the repository, reviewed in PRs. The database stores
   content, not the model. Changes to the model are diffed, planned and applied like migrations.
3. **Reading is not authoring.** Websites read published content through a separate API with its own
   tokens, caching and shape. Seeing drafts always takes an explicit preview token.
4. **Drafts first, publishing is explicit and exact.** Writes are drafts by default: the shared draft, or a
   changeset for planned and agent-made work. Publishing applies only the fields that changed, and nothing else
   rides along with it.
5. **A dry run is the real run, rolled back.** Large plans are the one exception: they write into an unpublished
   changeset in chunks, and that changeset is what gets reviewed. Approval binds to a hash of exactly what was
   previewed.
6. **One identity, refs that round-trip.** Everything has one stable id (UUIDv7). Anything an API returns can be
   sent back to it unchanged.
7. **Types end to end, no string references.** C# → schema manifest → OpenAPI, GraphQL SDL and JSON Schema →
   generated TS types → framework components. Model code refers to other types, fields, permissions and route
   segments by C# symbol, never by string.
8. **Agent-native by construction.** Operations carry machine-readable metadata (effect, scope, idempotency,
   dry-run). Errors are typed, with a reason, a hint and a fix. Every surface explains itself to an agent.
9. **One append-only event log.** It feeds history, audit, webhooks, cache invalidation, search indexing and
   environment sync.
10. **Postgres is the platform.** In production you need Postgres plus somewhere to store blobs. No Redis,
    no message broker and no search cluster are required.
11. **A small core with explicit non-goals.** No commerce, no GraphQL writes, no embedded AI chat, and no
    admin-authored code.

## Documentation

| Document | What it covers |
|---|---|
| [01 Vision and scope](docs/spec/01-vision-scope.md) | Who it's for, goals, scope, non-goals, quality bars |
| [02 Architecture](docs/spec/02-architecture.md) | Packages, hosting model, processes, tech stack |
| [03 Content model](docs/spec/03-content-model.md) | Entries, variants, versions, changesets, components, references, assets, sites, tree, routing |
| [04 Schema](docs/spec/04-schema.md) | C# content types, field types, validation, manifest, schema migrations |
| [05 Storage](docs/spec/05-storage.md) | The Postgres design |
| [06 API](docs/spec/06-api.md) | Operation catalog, Authoring API, Query API, conventions, errors |
| [07 Frontend](docs/spec/07-frontend.md) | Codegen, TS client, framework adapters, preview, visual editing, rich text, images, caching |
| [08 Agents](docs/spec/08-agents.md) | CLI, plans, MCP server, skills, agent safety |
| [09 Security](docs/spec/09-security.md) | Identity, authorization, environments, approvals, audit |
| [10 Platform](docs/spec/10-platform.md) | Event log, webhooks, jobs, search, media, modules, observability |
| [11 DX and testing](docs/spec/11-dx-testing.md) | Project template, dev loop, testing, environment sync |
| [12 Roadmap](docs/spec/12-roadmap.md) | The v0, v1 and v2 cuts, milestones and open questions |
| [13 Admin](docs/spec/13-admin.md) | The admin (v2): scope, the entry editor, edit leases, preview, content, assets, changesets, people, accessibility, languages |


Also:

- [GLOSSARY.md](GLOSSARY.md): the domain language (entry, variant, changeset, component, reference, …).
- [docs/adr](docs/adr): architecture decision records, the hard-to-reverse choices and their trade-offs.
- [docs/overview.html](docs/overview.html): a visual summary of the spec (open it in a browser).
- [docs/reference/cli.md](docs/reference/cli.md): every CLI command and option.
- [docs/openapi](docs/openapi): the OpenAPI documents of the Authoring API and the Query API.
- [docs/perf](docs/perf): performance and quality-bar reports.

## Contributing

Issues and pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) first: commits are signed off under the
Developer Certificate of Origin, and [AGENTS.md](AGENTS.md) is the full guide to building, testing and the project's
conventions (written for coding agents, and just as true for people).

## Licence

Aronia is licensed under the [Mozilla Public License 2.0](LICENSE): changes to Aronia's own files stay open, while the
sites you build on it, your content model, host and front end, can be under any licence. What `dotnet new aronia`
writes into your project is [MIT-0](templates/Aronia.Templates/LICENSE): it is yours, with no notice to keep. See
[ADR 0027](docs/adr/0027-mpl-2-0-with-mit-0-templates.md).
