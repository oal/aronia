# The two APIs

The Query API for reading published content on the query engine, the Authoring API for tools, and the operation catalog behind the Authoring API and MCP tools.

> **At a glance**
>
> Aronia keeps published reads and content writes on separate HTTP surfaces with separate authentication and caching. Pick the API that matches whether you are serving a site or changing content.
>
> - Use [the Query API](/docs/topics/apis#the-query-api) (`/api/query/v1`) for published reads over REST or read-only GraphQL; public reads need no token unless the site is in `Aronia:Query:PrivateSites` or the content is restricted; outside development, ad-hoc GraphQL documents need a read or preview token for an `AdHoc`\-enabled site even for public published content, while trusted documents by id do not.
> - Use [the Authoring API](/docs/topics/apis#the-authoring-api) (`/api/authoring/v1`) for creating, editing, reviewing, and publishing content; it requires a bearer token and refuses Query API read and preview tokens.
> - Every authoring action comes from one operation catalog that generates HTTP routes and an OpenAPI document, and drives the generic `dotnet aronia op` / `dotnet aronia ops` commands, with support for field patches, idempotency keys, and rolled-back dry runs.
> - Operations marked `[McpTool]` become MCP tools, alongside hand-written tools `whoami`, `describe_schema`, and `preview_link`. The CLI stdio server also adds `upload_asset`, `schema_status`, `schema_plan`, and `codegen`.
> - Both APIs, GraphQL, the CLI and MCP use stable `code` and `reason` values; see [Problems and reasons](/docs/ref/problems) for every code and reason and for the CLI's exit codes.

Aronia separates reading published content from authoring it into two APIs, each with its own endpoints, authentication, and caching rules. Use the Query API to serve a site and the Authoring API to change content or read drafts.

## The Query API

The **Query API** (`/api/query/v1`) delivers published content to [headless front ends](/docs/topics/headless) and external clients. It serves REST and read-only [GraphQL](/docs/ref/graphql) over one query engine, with `ETag` headers, cache headers, and tag-based invalidation. In-process Razor sites read the same typed model directly, and other .NET code in the host can open a reader the same way: see [Read content from .NET code](/docs/how-to/read-content-in-dotnet).

Public reads need no token unless the site is listed in `Aronia:Query:PrivateSites` or the content is restricted. Ad-hoc GraphQL documents outside development also need a read or preview token for an `AdHoc`\-enabled site; trusted documents by id do not. A read token (`arr_…`) reads published restricted content, and a preview token (`arp_…`) reads its preview stack. See the [Query API reference](/docs/ref/query-api).

> **Warning: Stack preview tokens expose drafts and bypass public caching**
>
> A preview token that names a stack overlays its drafts for preview sessions, including on private sites. A `published: true` token reads published content only. A `versions` token reads a published changeset's stored overlay. Every preview token disables public caching.

## The Authoring API

The **Authoring API** (`/api/authoring/v1`) backs every tool that creates, edits, reviews, or publishes content: the admin UI, the [CLI](/docs/ref/cli), [Aronia DevTools](/docs/ref/devtools), [MCP](/docs/topics/agents), and your own scripts. Every action is defined once in an **operation catalog** (`entries.create`, `changesets.publish`, `plans.apply`, and so on). Aronia generates the HTTP routes and an OpenAPI 3.1 document (`/api/authoring/v1/openapi.json`) from it, and drives the generic `dotnet aronia op` / `dotnet aronia ops` commands.

Catalog operations marked `[McpTool]` become MCP tools on both servers. The remote server adds hand-written `whoami`, `describe_schema`, and `preview_link` tools, and the stdio server adds those plus `upload_asset`, `schema_status`, `schema_plan`, and `codegen` ([MCP tools](/docs/ref/mcp-tools)). Enforcing a rule once in the catalog enforces it everywhere.

Callers authenticate with bearer tokens: personal access tokens, OAuth access tokens from a sign-in or a service client, service tokens, and the admin's session-bound tokens. The Authoring API refuses the Query API's read and preview tokens. See [Authentication](/docs/ref/authoring-api#authentication) for token types and [Security](/docs/topics/security) for how permissions and scopes combine.

The API supports safe retries and previewable writes: [field patches](/docs/ref/authoring-api#field-patches) change single fields, components by key, and list items, and merge with concurrent edits to other fields; [idempotency keys](/docs/ref/authoring-api#idempotency-keys) make a retried write return the first result instead of running twice; [dry runs](/docs/ref/authoring-api#dry-runs-and-confirm-tokens) execute in a rolled-back transaction and return a single-use confirm token where needed (from agents for destructive, published-content, or external changes); and large [plans](/docs/topics/plans) and migrations return `202 Accepted` and run as resumable runs. The [Authoring API reference](/docs/ref/authoring-api) documents every scope, request convention, endpoint, and limit.

## Problems and codes

Both APIs, GraphQL, the CLI, and MCP tools report the same stable `code` and typed `reason`. REST endpoints return RFC 9457 `application/problem+json`; GraphQL puts them in `errors[].extensions`; CLI exit codes and MCP tool errors use the same values. See [Problems and reasons](/docs/ref/problems) for every code and reason.

Source: https://getaronia.com/docs/topics/apis
