# Aronia

Aronia is a headless CMS for .NET teams. It runs as a library inside your own ASP.NET Core app, stores everything in
PostgreSQL, and serves any server-rendered front end. Content types are C# records in git; every authoring operation
is reached the same way over HTTP, from the `aronia` CLI and through MCP; editors get an admin at `/admin` with live
preview, shared drafts and reviewed changesets.

Aronia is **pre-release**: APIs may change without notice before 1.0.

## Getting started

```sh
dotnet new install Aronia.Templates
dotnet new aronia -o MySite
```

The template makes a host, a content model, integration tests, an Aspire AppHost, a seed plan and a TanStack Start or
Astro front end. The CLI is a .NET tool: `dotnet tool install -g Aronia.Cli`.

## Packages

A host references `Aronia` and the optional packages it uses; a content-model project references
`Aronia.Abstractions`.

| Package | What it is |
| --- | --- |
| `Aronia` | The host's packages in one reference (the packages from Core to Mcp below) |
| `Aronia.Abstractions` | Attributes and field types for content models, with the source generator |
| `Aronia.Core` | The domain core: entries, drafts, changesets, publishing, the operation catalog |
| `Aronia.Postgres` | PostgreSQL storage |
| `Aronia.AspNetCore` | Hosting: the Authoring and Query APIs |
| `Aronia.Admin` | The admin UI at `/admin` |
| `Aronia.Identity` | Built-in users with passkeys, OIDC providers and the OAuth server |
| `Aronia.GraphQL` | Read-only GraphQL over the query engine |
| `Aronia.Mcp` | The remote MCP server |
| `Aronia.Media.NetVips` | Image probing and transforms |
| `Aronia.Blobs.S3`, `Aronia.Blobs.Azure` | Blob stores |
| `Aronia.Search.Vector` | Vector and hybrid search on pgvector |
| `Aronia.EntityFrameworkCore` | Your own EF Core tables beside Aronia: `Ref<T>` columns and published content in the same queries |
| `Aronia.Razor` | A site in static Razor components, rendered by the host without Node |
| `Aronia.Aspire.Hosting` | Aspire resources |
| `Aronia.Testing` | Integration test support |
| `Aronia.Cli` | The `aronia` CLI |
| `Aronia.Templates` | `dotnet new aronia` |

Documentation, the specification and the source are at [github.com/oal/aronia](https://github.com/oal/aronia).
Licensed under MPL-2.0.
