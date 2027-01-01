# Aronia

Aronia is an open-source CMS for .NET, on PostgreSQL or (for a small site) a SQLite file, built for people and agents. It runs as a library inside your own
ASP.NET Core app. Render pages in Razor inside the host, or go headless with any server-rendered front end. Content
types are C# records in git; every operation is reached the same way from the admin, over HTTP, from the `aronia` CLI
and through MCP, with the same rules everywhere; agents work in changesets of their own, and people review and approve
what goes live.

Aronia is **pre-release**: APIs may change without notice before 1.0.

## Getting started

```sh
dotnet new install Aronia.Templates
dotnet new aronia -o MySite                    # or a finished blog: --starter blog
```

The template makes a host, a content model, integration tests, an Aspire AppHost, a seed plan and a front end: Razor
in the host (`--frontend razor`), TanStack Start or Astro. `--storage sqlite` keeps the content in a file instead of Postgres. The CLI is a .NET tool: `dotnet tool install -g Aronia.Cli`.

## Packages

A host references `Aronia` and the optional packages it uses; a content-model project references
`Aronia.Abstractions`.

| Package | What it is |
| --- | --- |
| `Aronia` | The host's packages in one reference (the packages from Core to Mcp below) |
| `Aronia.Abstractions` | Attributes and field types for content models, with the source generator |
| `Aronia.Core` | The domain core: entries, drafts, changesets, publishing, the operation catalog |
| `Aronia.Postgres` | PostgreSQL storage |
| `Aronia.Sqlite` | SQLite storage in its place, for small sites in one process (new) |
| `Aronia.AspNetCore` | Hosting: the Authoring and Query APIs |
| `Aronia.Admin` | The admin UI at `/admin` |
| `Aronia.Identity` | Built-in users with passkeys, OIDC providers and the OAuth server |
| `Aronia.GraphQL` | Read-only GraphQL over the query engine |
| `Aronia.Mcp` | The remote MCP server |
| `Aronia.Assistant` | The admin assistant, on a model the host configures |
| `Aronia.Statistics` | Statistics: how people and AI find and read the site, as totals and things to do |
| `Aronia.Forms` | Forms: a form as content, its submissions kept for a limited time, the submit endpoint, spam checks and labels in English and Norwegian |
| `Aronia.Forms.Razor` | Forms on Razor sites: the component views for a form and its inputs, the `/__aronia/form` address, sending in process or from a site-only host, and the script that sends without reloading the page |
| `Aronia.Media.NetVips` | Image probing and transforms |
| `Aronia.Media.Thumbnails` | Thumbnails of PDFs and videos in the media library, with the system's `pdftoppm` and `ffmpeg` |
| `Aronia.Blobs.S3`, `Aronia.Blobs.Azure` | Blob stores |
| `Aronia.Search.Vector` | Vector and hybrid search on pgvector |
| `Aronia.EntityFrameworkCore.Postgres`, `Aronia.EntityFrameworkCore.Sqlite` | Your own EF Core tables beside Aronia, on either storage: `Ref<T>` columns and published content in the same queries (both bring `Aronia.EntityFrameworkCore`) |
| `Aronia.Razor` | A site in static Razor components, rendered by the host without Node |
| `Aronia.Aspire.Hosting` | Aspire resources |
| `Aronia.Testing` | Integration test support |
| `Aronia.Cli` | The `aronia` CLI |
| `Aronia.Templates` | `dotnet new aronia` |

A host without `Aronia.Razor` and the `Aronia.EntityFrameworkCore` packages can be published as native AOT: set `<PublishAot>true</PublishAot>`
in its project ([what is supported](https://github.com/oal/aronia/blob/main/docs/spec/02-architecture.md#native-aot)).

Documentation is at [getaronia.com](https://getaronia.com); the specification and the source are at
[github.com/oal/aronia](https://github.com/oal/aronia).
Licensed under MPL-2.0.
