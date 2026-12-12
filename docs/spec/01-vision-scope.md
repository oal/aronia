# 01 Vision and scope

## Vision

The CMS a .NET team picks in 2027 when it wants three things together:

- a typed, efficient, boring-to-operate back end that it owns;
- free choice of a modern SSR front end;
- AI agents as first-class users, not an add-on.

It should feel like a modern TypeScript CMS (schema in code, generated types, instant local dev) while running on
.NET and Postgres with the operational profile of a single ASP.NET Core app.

## Where it is going

Aronia is built in two cuts ([12 Roadmap](12-roadmap.md)):

- **v0 is a dogfood cut, with no production promise.** It has the complete content model and thin surfaces: enough
  to run a real site of the maintainers' own, edited through the CLI and an assistant, and to learn from it. Nobody should run a
  client's site on v0.
- **v1 is the production cut.** It adds the surfaces and hardening v0 leaves out: built-in users and passkeys,
  approvals and a review UI, GraphQL, sync and the rest of the [scope below](#scope-v1-core).

This page describes v1. The roadmap lists what v0 leaves out.

## Who it's for

| Who | Uses | Cares about |
|---|---|---|
| **.NET developer** (back end) | NuGet packages, C# content types, extension points, the CLI | Typed model, migrations reviewed in PRs, testability, few moving parts |
| **Front-end developer** | Generated TS types, `@aronia-cms/*` SDK and adapters, the Query API | Full SSR, precise types (no `unknown`), preview and visual editing that just work, cache invalidation |
| **Coding agent** (Claude Code etc.) | CLI, the stdio MCP from the CLI, the skill | Machine-readable everything, dry runs, typed refusals, round-trippable values |
| **Editor's assistant** (Claude, ChatGPT, …) | The remote MCP server, as the editor | Acting with the editor's rights, drafts and changesets for review, previews |
| **Editor** | The admin (v2, [13](13-admin.md)); their assistant | Changesets, preview, safe publishing, history |
| **Operator** | Container image, config, Postgres | One process, health checks, OpenTelemetry, backups, upgrades without surprises |

## Goals

1. **Typed end to end.** From a C# content type to a TS discriminated union, with no hand-written types, no
   optional-everything and no `Record<string, unknown>` bodies.
2. **Fast reads.** A route resolve plus a page render is one indexed lookup of a precomputed published
   document, plus one batched lookup per level of references (one level covers every reference stub). Every
   response is cacheable and tagged.
3. **Safe, atomic publishing.** Drafts are field-level patches. Publishing (an entry, or a changeset) is a single
   validated transaction. Nobody publishes someone else's unrelated edits by accident.
4. **Agent-native.** Every management operation can be reached from HTTP, CLI and MCP with identical rules and
   results. Each one can be dry-run, gives typed errors and is described for agents.
5. **Small to run.** One ASP.NET Core process (scale out horizontally), Postgres, and a blob store. Workers run
   in-process by default and can be split out by configuration.
6. **Great local DX.** `dotnet new` → `aspire run` (or `aronia dev`) gives a working CMS, a front end, seeded
   content and live type generation in minutes.

## Scope (v1 core)

- C# code-first content types and component types, with a schema manifest and planned schema migrations.
- Entries with an invariant part and per-locale variants, immutable versions, a shared draft per part, and
  changesets with preview, approval and scheduling.
- Components (embedded, with stable keys) and references (typed, indexed, integrity-checked).
- Assets with blob storage, image transforms and focal points.
- Multi-site, one tenant: sites, host names, locales with fallback chains, route patterns (tree pages and collections), routes, redirects
  from route history, singletons.
- Authoring API (REST, OpenAPI 3.1). Query API with REST and read-only GraphQL from one query engine, cacheable and
  tagged. Change feed.
- Rich text as ProseMirror-shaped JSON under a schema Aronia owns, with pure-JS renderers for React, Vue, Svelte and
  Astro, plus HTML, plain text and Markdown.
- TS client (with `batch`), codegen, and framework adapters for TanStack Start and Astro. Nuxt, SvelteKit and
  Next.js follow after v1 ([12 Roadmap](12-roadmap.md#after-v1)).
- A front end in .NET for teams without Node, equal to the others: static Razor components in an Aronia host (M19,
  planned, [07 Frontend](07-frontend.md#the-razor-front-end-m19)). Headless use is unchanged by it.
- CLI (a .NET tool and a native single-file binary), plans, export/import, environment sync.
- MCP server (remote, with OAuth) and a stdio MCP from the CLI.
- Identity: built-in users with passkeys, OIDC sign-in, an OAuth 2.1 authorization server, roles and grants.
- Event log, webhooks, Postgres-backed jobs, full-text search, optional vector search.

## Non-goals

These are deliberate. Each one is a common source of scope creep and of bugs in CMSs that took it on.

- **Commerce.** Carts, orders, prices and promotions belong in a separate product. Products as content are just
  content types.
- **GraphQL writes.** GraphQL is read-only. Writes have dry runs, changesets and confirmations, and those belong
  to the operation catalog. A GraphQL surface with its own resolvers and access checks drifts from the REST one; Aronia's runs on
  the shared query engine. See [ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md).
- **An embedded AI chat** with conversation storage. Agents connect through MCP, and the admin may host an MCP
  client later.
- **Admin-authored code** (JS validators, scripts). Validation is C#.
- **Runtime-defined content types** and a visual schema builder.
- **Hard multi-tenant isolation.** The schema leaves room for it but doesn't implement it. See
  [ADR 0012](../adr/0012-multi-site-single-tenant.md).
- **Search analytics, best bets, synonyms management, A/B testing, personalization, forms.** These are candidates
  for modules later.
- **Row-level security in Postgres.** The application owns its tables. Authorization is enforced in the domain
  core (row-level security that is added but never enforced only adds a second place to be wrong).

## Quality bars

These are v1 gates. v0 measures and reports the latency, publish and startup bars without being blocked by them. The
types and security bars hold from the first milestone. The read latency measured at M4 (in process, 100 000 pages): a cache-miss resolve is 2.0 ms at
p95; see [docs/perf/m4.md](../perf/m4.md). Measured for v1 ([docs/perf/v1.md](../perf/v1.md)): every bar holds with
room. Publishing missed its bar at M10-C2 for 500 created pages (about 2.3 s); M10-D batched the publishing pipeline
across entries, and a changeset of 500 edits now publishes in about 0.31 s, one creating 500 pages in about 0.42 s.

| Area | Bar |
|---|---|
| Read latency | p95 under 15 ms server time for a cached-miss route resolve on a 100k-entry dataset on modest hardware |
| Publish | A changeset of 500 changes publishes in under 2 s, atomically |
| Startup | Under 2 s to ready for a typical project (schema check included) |
| Types | Zero `any` or `unknown` in generated TS for declared fields; the C# analyzers catch model errors at compile time |
| API stability | OpenAPI is diffed in CI; breaking changes need a new major or a versioned endpoint |
| Docs | Every operation, option and error reason is documented, and tests enforce it (see [11 DX](11-dx-testing.md#docs-as-tested-artifacts)) |
| Security | Rules enforced only in the domain core; no draft is reachable without a preview token; uploads can't run script on the CMS origin |
| Tests | Integration tests against real Postgres by default; mocks only for external services |
