<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/aronia-logo-dark.png">
    <img src="docs/brand/aronia-logo-light.png" alt="Aronia" width="240">
  </picture>
</p>

# Aronia

Aronia is an open-source CMS for .NET, on PostgreSQL or (for a small site) a SQLite file, built for people and agents. Render pages in Razor inside the
host, or go headless with any front end (TanStack Start and Astro have adapters and starters), while AI agents model
content, build pages, write and translate under your team's rules. Everything an editor or a developer can do is one
operation, reached the same way from the admin, the Authoring API, the `aronia` CLI and MCP, with the same rules and
permissions everywhere. Agents work in changesets of their own, and people review and approve what goes live.

**[getaronia.com](https://getaronia.com)** · [Documentation](https://getaronia.com/docs) ·
[Tutorial](https://getaronia.com/docs/tutorial) · [Changelog](https://getaronia.com/changelog)

## Status

Aronia is **pre-release**: the packages are published as previews on NuGet
([`Aronia`](https://www.nuget.org/packages/Aronia) and the rest of `Aronia.*`) and npm
([`@aronia-cms`](https://www.npmjs.com/org/aronia-cms)), and APIs may change before a first release. The planned cuts
are code-complete and proven by unit, property-based, integration and end-to-end tests
([roadmap](docs/spec/12-roadmap.md)), but no production site runs on it yet.

## Start a project

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Podman or Docker (not with SQLite storage), plus Node.js 22 or later for a
JavaScript front end.

```sh
dotnet new install Aronia.Templates@0.1.0-preview.12
dotnet new aronia -n Example --frontend razor    # or tanstack (the default), astro or none; --skill adds a skill for coding agents
# add --starter blog for a finished blog to change, with any of them
cd Example && aspire run                         # or: dotnet aronia dev
```

That starts Postgres, the host with its seed applied and the front end, with preview wired up. With `--storage sqlite` there is no
database server and no container: the content is in a file beside the uploads. The
[tutorial](https://getaronia.com/docs/tutorial) goes on from there: model a content type, render it, let an agent draft
an edit, and review and publish it.

**Postgres or SQLite?** Postgres is the default and has every feature. SQLite is for a small site that one process serves, on a machine with little to
spare: it takes about 130 to 250 MB less memory, and the host makes its own backups. Such a site can't run on several hosts, pauses for some seconds at a deploy, lets one
editor write at a time, and has no vector search and no EF Core bridge. SQLite storage is new, and no production site runs on it yet. [What to
know before you choose it](docs/spec/02-architecture.md#sqlite-storage), and how to move later.

A content type is a C# record; the build turns it into a schema manifest, planned database migrations and generated
TypeScript types (from [samples/Example.Model](samples/Example.Model/Article.cs), shortened):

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

## Run this repository

To work on Aronia itself you also need Node.js 22.13 or later with [pnpm](https://pnpm.io) (`corepack enable`): the
.NET build embeds the admin's front end.

Start Postgres and the sample host: the website of Halvard Outdoor, a made-up maker of outdoor gear, with a journal of
articles, pages, authors and tags in English and Norwegian:

```sh
podman run -d --name aronia-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_example -p 127.0.0.1:5432:5432 docker.io/library/postgres:18
dotnet run --project samples/Example.Cms        # http://localhost:5180, Development environment
```

Or on a SQLite file, with nothing to start first:

```sh
ConnectionStrings__aronia="Data Source=data/aronia.db" dotnet run --project samples/Example.Cms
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

The sample has two sites, picked by host name: the journal at http://localhost:3000 and its help centre at
http://docs.localhost:3000 (`*.localhost` reaches your own machine in browsers).

The same site is also written in Razor, for .NET teams who don't want Node: the CMS, the admin and the website in one process
([samples/Example.Razor](samples/Example.Razor/Program.cs)):

```sh
dotnet watch --project samples/Example.Razor     # http://localhost:5190 (and http://docs.localhost:5190), the admin at /admin; the same database
```

Remove the database container when you're done: `podman rm -f aronia-pg`. [AGENTS.md](AGENTS.md) has the details,
including how to build and test everything.

Code blocks marked `aronia-test` here and in the docs run against a test host of the sample in the test suite, so
they stay true ([11](docs/spec/11-dx-testing.md#docs-as-tested-artifacts)).

## In this repository

- [docs/spec](docs/spec/01-vision-scope.md): the specification, from vision and principles to the admin.
- [GLOSSARY.md](GLOSSARY.md): the domain language (entry, variant, changeset, component, reference, …).
- [docs/adr](docs/adr): architecture decision records.
- [docs/reference/cli.md](docs/reference/cli.md) and [docs/openapi](docs/openapi): the CLI and the two APIs.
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
