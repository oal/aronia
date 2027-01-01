# Topic guides

Explanations of Aronia's core concepts, design, and architecture.

Topic guides explain how Aronia works and the design decisions behind it. Unlike the [tutorial](/docs/tutorial), they don't walk through a build step by step. Read them when you want to understand a concept before you make a choice in your own project.

If you are new to Aronia, start with [the content model](/docs/topics/content-model), then read [drafts and changesets](/docs/topics/changesets) and [front ends](/docs/topics/front-ends).

## In this section

### Content model

- [The content model](/docs/topics/content-model): Entries, pages, variants, components, and references: how Aronia models structured content.
- [Pages and routes](/docs/topics/routes): Tree pages, mounted collections, and locale URL strategies.
- [Redirects](/docs/topics/redirects): Automatic redirects when pages move, manual redirects and 410s, prefix matching, rule precedence, and case folding.
- [Localization](/docs/topics/localization): Site locales, localized and invariant fields, variants, and fallback chains.
- [Sites](/docs/topics/sites): Several sites in one install: what each site has of its own, shared entries, preview per site, and when to use separate installs instead.
- [Schema and content migrations](/docs/topics/schema-migrations): Schema plans, expand/contract renames and retirements, rolling deploys, and typed content migrations.

### Changesets and plans

- [Drafts and changesets](/docs/topics/changesets): Shared drafts for everyday edits, changesets for coordinated releases, and how both publish.
- [Plans](/docs/topics/plans): A portable YAML format for seeding, importing, and exporting content as a single changeset.
- [Environment sync](/docs/topics/sync): Incremental pull and push between environments, [PersonalData] scrubbing, restored-database adoption, and test resets.

### Front ends

- [Front ends](/docs/topics/front-ends): Choosing between in-process Razor and a headless JavaScript front end, typed content end to end, and cache revalidation.
- [Razor sites](/docs/topics/razor): How the CMS host renders a site with Razor: templates, typed queries, components, and caching.
- [Headless front ends](/docs/topics/headless): Astro and TanStack Start over the Query API: the catch-all route, templates, the page cache, and revalidation.
- [Live preview and click-to-edit](/docs/topics/preview): Preview links and tokens, changeset stacks, stega marks, placeholder hints, and editable attributes in Razor and JavaScript.
- [Caching](/docs/topics/caching): Where pages can be cached, what each cache stores, and how publishing invalidates them.

### Site features

- [Media and image transforms](/docs/topics/media): Asset types, content-addressed blobs, focal points, image presets, AVIF/WebP transforms, and blob storage.
- [Search](/docs/topics/search): Built-in full-text search with snippets, plus optional semantic and hybrid search with pgvector.
- [How statistics are counted](/docs/topics/statistics): What views, searches, and bot fetches measure, why totals differ from other analytics tools, how a CDN affects counts, and what is stored.
- [Forms](/docs/topics/forms): How forms from editors work: what is checked and stored, how spam is handled, who can read submissions, and how long they are kept.

### APIs

- [The two APIs](/docs/topics/apis): The Query API for reading published content on the query engine, the Authoring API for tools, and the operation catalog behind the Authoring API and MCP tools.

### Tools and agents

- [Agents](/docs/topics/agents): How agents connect via the CLI and MCP, and the core rules governing every write.

### Events and jobs

- [Event handlers](/docs/topics/event-handlers): React to content events in C#: handlers evaluate events, and background jobs run the work.
- [Webhooks](/docs/topics/webhooks): Event and revalidation webhooks, document payloads, Standard Webhooks signing, and retries.
- [Background jobs](/docs/topics/jobs): Run custom code on the worker on a schedule, from an event handler, or manually, with retries, timeouts, and execution history.

### Access and security

- [Identity, access, and security](/docs/topics/security): Passkeys, OIDC providers, OAuth 2.1, roles and grant limits, approvals, and the audit trail.
- [Members-only content](/docs/topics/visibility): Restrict pages, fields, and files to signed-in visitors or specific groups using visibility rules, read tokens, and the visitor header.

Source: https://getaronia.com/docs/topics
