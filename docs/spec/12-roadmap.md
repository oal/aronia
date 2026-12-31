# 12 Roadmap

What is built, what is under way, and what waits. Progress lives in the issues; what a finished milestone added is in the spec page it links to, and how it was
built in git's history.

## Milestones

Code, tests and the spec name milestones (M8) and their phases (M22-A is the first phase of M22). All of these are done, as far as code goes. What
remains is the human step: a real site in production on Aronia, its editors working in the admin.

| Milestone | What it added |
|---|---|
| **v0** | **The dogfood cut** |
| M1 | The path from a C# type to a rendered page |
| M2 | The model: variants, components, references, changesets, the tree, routes, redirects, schema plans ([03](03-content-model.md), [04](04-schema.md)) |
| M3 | The operation catalog and the Authoring API ([06](06-api.md)) |
| M4 | The query engine and the Query API ([06](06-api.md)) |
| M5 | The CLI, plans and the stdio MCP server ([08](08-agents.md)) |
| M6 | The npm packages, jobs, webhooks, files and images, the project template ([07](07-frontend.md), [10](10-platform.md)) |
| M7 | The remote MCP server ([08](08-agents.md)) |
| G | What a first deployment needed: history, S3 and Azure blobs, browser sign-in for the CLI |
| **v1** | **The production cut** |
| M8 | Users, passkeys, the rest of the OAuth server, approvals ([09](09-security.md)) |
| M9 | Read-only GraphQL ([06](06-api.md#graphql)) |
| M10 | Rate limits, AVIF, vector search, environment sync, Astro, native CLI binaries, the quality bars ([10](10-platform.md), [docs/perf/v1.md](../perf/v1.md)) |
| **v2** | **The admin cut** ([13](13-admin.md)) |
| M11 to M15 | The admin's foundations, the entry editor, rich text and preview, content and assets, workflow and people |
| M16 | The admin's look and layout ([13](13-admin.md#look-and-layout)) |
| M17 | Editing on the page ([07](07-frontend.md#editing-on-the-page), [13](13-admin.md#on-the-page)) |
| **After v2** | |
| M18 | Event handlers, documents in webhooks, the System section ([10](10-platform.md), [13](13-admin.md#system)) |
| M19 | The Razor front end ([07](07-frontend.md#the-razor-front-end-m19)) |
| M20 | Members-only content ([09](09-security.md#visibility-m20)) |
| M21 | Grant limits ([09](09-security.md#grant-limits-m21)) |
| M22 | The full-screen preview and the admin's assistant ([08](08-agents.md#the-admin-assistant-m22), [13](13-admin.md#the-assistant-m22)) |
| M23 | Editing any field in full screen ([13](13-admin.md#fields-over-the-page)) |
| M24 | Comparing a changeset on its pages ([13](13-admin.md#comparing-on-the-pages-m24)) |

Built since, without a number: SQLite storage, statistics, write mode, the Redirects view, and presence with field claims and live updates ([13](13-admin.md#working-together)).

## Open decisions

Nothing is published to a registry until these are settled; the code doesn't decide them:

- **The licence: decided (2026-12-05).** MPL-2.0 for Aronia, MIT-0 for what the project template writes
  ([ADR 0027](../adr/0027-mpl-2-0-with-mit-0-templates.md)).
- **npm names: decided.** The scope is `@aronia-cms` and the npx wrapper is the unscoped `aronia-cms` (its command is
  `aronia`); the unscoped `aronia` package belongs to an unrelated project ([ADR 0028](../adr/0028-names.md)).
- **NuGet names: decided (2026-12-08).** The `Aronia.*` ids (every package id was free); `.github/workflows/nuget.yml`
  packs them and the npm packages at one version and publishes both with trusted publishing (no stored key), npm's first. Reserving the
  `Aronia.*` prefix is asked of nuget.org once the first packages are up.
- **The other package names**: the Homebrew tap and the winget package id (`Aronia.Cli`).
- **Code signing**: an Apple Developer ID with notarization for the macOS binary, and Windows signing (Azure Trusted
  Signing or a certificate), wired into the release workflow's documented signing hook as secrets. Until then a
  downloaded macOS binary is quarantined on first run ([08](08-agents.md#install-and-connect)).

## SQLite storage

Done ([ADR 0036](../adr/0036-sqlite-as-a-second-storage-provider.md), [02](02-architecture.md#sqlite-storage)). Left for when someone needs it: titles in a
language's order, stop words outside English, and an index for filters on list fields.

## Multi-site

Under way: one organisation's related sites in one install ([ADR 0012](../adr/0012-multi-site-single-tenant.md)). Adding a site, removing one
([04](04-schema.md#removing-a-site)), and the admin following the chosen site are done. Removing a locale from a site comes later, through the schema plan as
removing a site does.

Open decisions, deferred until a site needs them:

- **A media host per site.** Today `Aronia:Media:BaseUrl` puts every site's asset URLs on one origin, and the media
  library is shared ([03](03-content-model.md#sites)).
- **Approval rules per site.** Four-eyes (`Aronia:Approvals:FourEyes`) and who may approve hold for every site alike; one
  site with stricter rules than another isn't possible yet ([09](09-security.md#approvals)).

## Statistics

Done ([10](10-platform.md#statistics), [ADR 0039](../adr/0039-people-are-counted-in-the-browser-bots-on-the-server.md)). Later, when asked for: fully static
sites, and checking bots by their operators' published addresses.

## The admin on one stage

Done ([ADR 0045](../adr/0045-one-stage-for-browsing-editing-and-reviewing.md)): the site's own page fills the admin, with one panel to pick in and one bar for the place and the action, in place of three editors and two
reviews. Decided after fifteen rounds of prototypes. [13](13-admin.md) describes it.

## Forms

Planned, not started: an optional package for forms that editors build ([plan](../plans/forms.md)). Two larger changes in the core come first, both useful without it: content
types from packages ([ADR 0042](../adr/0042-packages-bring-types-to-the-sites-one-model.md)) and matched lists
([ADR 0043](../adr/0043-matched-lists-are-kept-alike-not-shared.md)). Publish until ([ADR 0044](../adr/0044-publish-until-belongs-to-the-entry.md)) is beside them.
Smaller ones open what is closed to modules today: a scope and a permission of their own, a rate limit per visitor, event types, component views in Razor, a check at publish,
a reply-to in email, and a reference whose target must have every language that is published. They go to `main` one by one, and the package collects on a branch of its own
([issue 823](https://github.com/oal/aronia/issues/823)).

## After v1

| After v1 | v1 instead |
|---|---|
| Merging inside component lists by component key | A component list is one field for merging |
| Read-time conversions of lossless kind changes | Renames and defaults at read time; everything else through content migrations |
| `CREATE INDEX CONCURRENTLY` as a background job | Indexes created while a schema plan is applied |
| Resumable (tus) uploads | Streaming multipart uploads |
| TOTP | Passkeys, optional passwords, OIDC (with the provider's MFA) |
| Nuxt, SvelteKit and Next.js adapters | TanStack Start and Astro; the framework-free packages already work elsewhere |
| Co-editing inside one formatted text | Edit leases, field claims and conflict markers |
| `aronia upgrade` (every Aronia package to one version, with release notes) | `dotnet outdated`/`dotnet add package` and `npm install` at the one version every package shares; the template pins it |
| `dotnet new aronia --starter docs\|marketing` | The minimal starter, the blog (`--starter blog`, [11](11-dx-testing.md#project-template)), and the sample site as an example model |
| Native binaries for macOS on Intel (osx-x64) | `dotnet tool install -g Aronia.Cli`; GitHub's Intel macOS runners are being retired |
| Validation hooks: changeset validators (`IChangesetValidator`) and `IBeforeSave<T>` with its `sideEffects` ([04](04-schema.md#validation), [10](10-platform.md#modules)) | Type validators (`IValidator<T>`) at publish; the declarative attributes; a rule they can't express in a module operation; `sideEffects` is always empty |
| Agent guidance with `[AiInstructions("…")]` in `describe_schema` and tool hints ([04](04-schema.md#editor-and-query-metadata)) | `[Display]`'s descriptions in the manifest, which `describe_schema` returns, and `Aronia:Mcp:Instructions` |
| Admin extensions: plugin field editors (`[Editor("key")]`), then modules' pages, panels and actions in Find, on a public versioned API ([13](13-admin.md#later)) | The admin's own editors; modules' operations reach the admin through the catalog and the System section; the assistant's UI is the admin's own (M22) |
| The module model API: `IAroniaModule` and `AddModule<T>()`, `ConfigureModel<T>(t => t.AllowChild<…>())`, content types, field types and migrations from a module ([10](10-platform.md#modules)) | `cms.AddOperations`, `cms.AddJob`, `IAroniaEndpoints`, a startup task for a module's own tables, and a builder extension method that bundles them; one content model per host with the built-in field kinds |

Not cut from v1, though they look like extras:
- **The OAuth server with CIMD and DCR.** Remote MCP hosts can't connect without them. v0 has the minimal flow,
  and v1 completes it.
- **Tracking in-flight transactions in the outbox.** This is correctness, not a feature: without it a consumer can
  skip an event from a transaction that commits late. It is in v0.

## Open questions

Answers become spec changes or ADRs.

1. **Co-editing inside one formatted text.** When, and with which CRDT approach, for the admin? The draft model leaves room for it
   ([ADR 0046](../adr/0046-hints-and-field-claims-over-server-sent-events.md)).

### Deferred (don't block anything yet)

- **Content variations and personalization.** Nothing is reserved for them now. The layered reads that serve
  preview stacks ([03](03-content-model.md#preview)) are the likely mechanism: a variation would be a layer of
  patches over a published version, chosen per request.
- **An admin that shows more of what is waiting**: which changesets hold an entry (in the tree and the editor). It needs new data from the core.
- **A changeset's publish dry run is slower than its publish** (7.0 s against 5.5 s for 5 000 creates).
- **Name.** The CLI may want a shorter alias than `aronia` ([ADR 0028](../adr/0028-names.md)).
- **The template's default front end** is TanStack Start. Look at that again once a real site runs on Razor.
- **Target runtime.** .NET 10 LTS now with .NET 12 LTS in late 2027, or .NET 11 now.

### Resolved

| Question | Decision | Record |
|---|---|---|
| Merge granularity in M1? | Top-level fields; a component list is one field. Key-level merging after v1. | [03](03-content-model.md#drafts-changesets-and-versions) |
| Personal or shared drafts? | A shared draft per part for people, as in every mainstream CMS. Forked changesets for planned work. A per-client changeset for agents by default. | [ADR 0015](../adr/0015-shared-drafts-and-changesets.md) |
| Tree only, or route patterns? | Route patterns per content type, declared with a typed builder. Tree pages use `.Parent().Slug()`. Other routes are stored relative to an anchor: a mount page, or a prefix taken from a referenced entry. | [ADR 0016](../adr/0016-route-patterns.md) |
| Our own rich-text format, or ProseMirror? | ProseMirror-shaped JSON under a schema Aronia owns and validates | [ADR 0007](../adr/0007-portable-rich-text-ast.md) |
| Several queries in one REST call? | Yes, `batch`, cacheable over GET with merged cache tags | [ADR 0018](../adr/0018-batch-queries.md) |
| GraphQL? | Yes, read-only, on the same query engine as REST, in v1. Writes stay on the Authoring API. | [ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md) |
| Delivery/Management naming? | Renamed to the Query API and the Authoring API | [ADR 0005](../adr/0005-separate-query-and-authoring-apis.md) |
| Do fallback locales get routes? | No by default (Umbraco's behaviour, and Google's guidance on untranslated duplicates). `redirect` and `canonical` modes per site. | [03](03-content-model.md#fallback-and-routes) |
| Shared entries across sites: one published document per site × locale? | No. Shared entries are never pages, so they are projected once per locale and the site context is applied when they are read. | [ADR 0013](../adr/0013-projected-published-documents.md) |
| Concurrent publishes breaking rules that span entries? | One global publish lock serialises every operation that changes published state | [ADR 0019](../adr/0019-global-publish-lock.md) |
| Preview: overlays per request, or materialised drafts? | Materialised draft documents per layer, read as a stack | [ADR 0013](../adr/0013-projected-published-documents.md) |
| Large plans as one transaction? | No. Plans write into their changeset in chunks, and the publish is the atomic step. | [ADR 0020](../adr/0020-chunked-plan-application.md) |
| Schema changes and deployed front ends? | Expand/contract: deprecated aliases for renames, retired fields served until pruned, plans classified as consumer-safe or breaking | [ADR 0021](../adr/0021-schema-expand-contract.md) |
| Admin technology: React with TanStack, or Blazor? | React with TanStack, for the admin and M8's review and approval UI: it reuses the front-end packages (rich text, preview, `editable`) and matches TanStack Start. It ships as a static bundle served by the host, on the Authoring API only. | [ADR 0024](../adr/0024-admin-on-react-and-tanstack.md) |
| A front end in .NET, without Node? | Yes: static Razor components in an Aronia host, reading the query engine in process, equal to the other front ends (M19). Headless stays as it is. | [ADR 0031](../adr/0031-razor-front-end-reads-in-process.md) |
| Postgres only? | No. Postgres is the reference and the default; a small site in one process may use a SQLite file, and a storage change isn't done until both have it. | [ADR 0036](../adr/0036-sqlite-as-a-second-storage-provider.md) |
| An assistant built into the admin? | Yes, optional (`Aronia.Assistant`, M22): the loop in the host on a model the host configures, the conversation in the browser tab, its work in a changeset per conversation that a person publishes, personal data withheld. 01's non-goal narrowed to conversations stored by the host and prompts written in the admin. | [ADR 0034](../adr/0034-the-admin-assistant-runs-in-the-host.md), [ADR 0035](../adr/0035-the-assistant-writes-in-its-own-changeset.md) |
