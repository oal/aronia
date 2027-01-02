# Documentation

Aronia is an agent-first CMS for .NET. It keeps content in PostgreSQL, or in a SQLite file for a small site, and supports both in-process Razor sites and headless front ends.

## Quickstart

This quickstart gives you a working blog, with posts, photos, categories, tags, search, an RSS feed, and the admin UI to edit them. The first run downloads, builds, and installs the front end, so it takes longer than later runs. To build a site from scratch, follow [the tutorial](/docs/tutorial).

> **Razor**
>
> ```sh
> dnx Aronia.Cli@0.1.0-preview.29 -y -- new MyBlog --starter blog --storage sqlite --frontend razor --yes
> cd MyBlog
> dotnet aronia dev
> ```
>
> Requires the .NET 10 SDK. You do not need Docker, Node.js, or a database server. When the terminal prints `Running`, open the blog at `http://localhost:5180`, and the admin UI at `http://localhost:5180/admin`.

> **Astro**
>
> ```sh
> dnx Aronia.Cli@0.1.0-preview.29 -y -- new MyBlog --starter blog --storage sqlite --frontend astro --yes
> cd MyBlog
> dotnet aronia dev
> ```
>
> Requires the .NET 10 SDK and Node.js 22 or later. You do not need Docker or a database server. When the terminal prints `Running`, open the blog at `http://localhost:5181` (if it does not load yet, the front end's dev server is still starting). The admin UI is at `http://localhost:5180/admin`.

> **TanStack Start**
>
> ```sh
> dnx Aronia.Cli@0.1.0-preview.29 -y -- new MyBlog --starter blog --storage sqlite --frontend tanstack --yes
> cd MyBlog
> dotnet aronia dev
> ```
>
> Requires the .NET 10 SDK and Node.js 22 or later. You do not need Docker or a database server. When the terminal prints `Running`, open the blog at `http://localhost:5181` (if it does not load yet, the front end's dev server is still starting). The admin UI is at `http://localhost:5180/admin`.

Content is stored in [a SQLite file](/docs/how-to/sqlite). Omitting `--storage sqlite` uses PostgreSQL instead: `aronia dev` runs PostgreSQL 18 in a Podman or Docker container, and a production host sets `ConnectionStrings:aronia` to a PostgreSQL 18 or later server.

## First steps

New to Aronia? Build a small site from an empty folder.

- [Tutorial](/docs/tutorial): Build a site with Aronia in five parts: scaffold a project, model a content type, render it, let an agent draft an edit, and review and publish.
- [Create a project](/docs/tutorial/create-a-project): Create a project with the Aronia CLI, start the dev loop, and tour the generated solution.
- [Model a content type](/docs/tutorial/model-a-content-type): Define a blog post as a C# record and watch the schema update automatically.
- [Render it](/docs/tutorial/render-it): Build a typed template for the new content type in TanStack Start, Astro, or Razor.
- [Let an agent draft](/docs/tutorial/let-an-agent-draft): Ask a coding agent to revise a post and see the edit land in an isolated changeset.
- [Review and publish](/docs/tutorial/review-and-publish): Inspect the agent's diff, preview it on the site, and publish the changeset.

## Content model

Define content types in C#, translate them, give pages their addresses, run several sites and change the model safely.

### How-to guides

- [Add a second site](/docs/how-to/add-a-site): Declare a second site, configure its URLs, and serve both sites with preview from one Razor, Astro, or TanStack Start front end.
- [Remove a site](/docs/how-to/remove-a-site): Take a site down through review, remove it from the code, and approve the schema plan step that deletes what it stored.
- [Translate an entry](/docs/how-to/translate-content): Add a language to an entry in the admin, CLI, or API, translate its fields, and publish the variant.
- [Backfill or reshape content](/docs/how-to/content-migrations): Update published content after a model change using a typed content migration, reviewed in a changeset.
- [Apply a schema change](/docs/how-to/apply-a-schema-change): Inspect a schema plan, approve destructive steps, and roll out a changed content model without downtime.
- [Turn on write mode](/docs/how-to/write-mode): Mark a content type with [WriteMode] so its entries open as one document in the admin, and arrange its fields with groups.
- [Give a field its own editor](/docs/how-to/field-editor): Write an editor in React for a field, build it with your host, and name it in the content model.
- [Show placeholders in empty fields](/docs/how-to/field-placeholders): Add placeholder hints to empty fields in the admin and render them on previewed pages in Razor, Astro, or TanStack Start.

### Topic guides

- [The content model](/docs/topics/content-model): Entries, pages, variants, components, and references: how Aronia models structured content.
- [Localization](/docs/topics/localization): Site locales, localized and invariant fields, variants, and fallback chains.
- [Pages and routes](/docs/topics/routes): Tree pages, mounted collections, and locale URL strategies.
- [Redirects](/docs/topics/redirects): Automatic redirects when pages move, manual redirects and 410s, prefix matching, rule precedence, and case folding.
- [Sites](/docs/topics/sites): Several sites in one install: what each site has of its own, shared entries, preview per site, and when to use separate installs instead.
- [Schema and content migrations](/docs/topics/schema-migrations): Schema plans, expand/contract renames and retirements, rolling deploys, and typed content migrations.

### Reference

- [Field types and attributes](/docs/ref/field-types): Every supported C# field type and its schema kind, model attributes, and build-time diagnostics.

## Changesets and plans

Collect changes and publish them together, and move content in and out as files.

### How-to guides

- [Work a changeset](/docs/how-to/work-a-changeset): Create a changeset, make edits, preview, publish or schedule it, and abandon or trim it when it no longer fits.
- [Import content](/docs/how-to/import-content): Bring existing content in with one plan, keep original publish dates, handle refused asset files, and review the result as a changeset.
- [Export content to a plan](/docs/how-to/export-content): Export entries to a portable plan folder, or write CMS edits back into an existing seed plan and its Markdown files.

### Topic guides

- [Drafts and changesets](/docs/topics/changesets): Shared drafts for everyday edits, changesets for coordinated releases, and how both publish.
- [Plans](/docs/topics/plans): A portable YAML format for seeding, importing, and exporting content as a single changeset.
- [Environment sync](/docs/topics/sync): Incremental pull and push between environments, [PersonalData] scrubbing, restored-database adoption, and test resets.

### Reference

- [Plan format](/docs/ref/plan-format): Every step action and field value a plan supports, plus what aronia apply --check verifies.

## Front ends

Render in the host with Razor, or in Astro or TanStack Start, with live preview and caching.

### How-to guides

- [Render a site with Razor](/docs/how-to/razor-front-end): Register Aronia.Razor in the host, write page templates and component views, and add custom page endpoints.
- [Render a site with Astro](/docs/how-to/astro-front-end): Connect an Astro front end using the middleware, catch-all page, templates, component views, and static builds.
- [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end): Connect a TanStack Start app using the server handler, catch-all route, templates, and component views.
- [Set up preview and click-to-edit](/docs/how-to/set-up-preview): Configure preview URLs, add the preview badge and bridge, and mark clickable elements in Razor, Astro, or TanStack Start.
- [Rebuild a static site when content is published](/docs/how-to/rebuild-a-static-site): Connect an event webhook on changeset.published to your build trigger, so a static site rebuilds after content changes.

### Topic guides

- [Front ends](/docs/topics/front-ends): Choosing between in-process Razor and a headless JavaScript front end, typed content end to end, and cache revalidation.
- [Razor sites](/docs/topics/razor): How the CMS host renders a site with Razor: templates, typed queries, components, and caching.
- [Headless front ends](/docs/topics/headless): Astro and TanStack Start over the Query API: the catch-all route, templates, the page cache, and revalidation.
- [Live preview and click-to-edit](/docs/topics/preview): Preview links and tokens, changeset stacks, stega marks, placeholder hints, and editable attributes in Razor and JavaScript.
- [Caching](/docs/topics/caching): Where pages can be cached, what each cache stores, and how publishing invalidates them.

### Reference

- [Razor](/docs/ref/razor): Options, SiteReader queries, built-in components, page results, and build diagnostics for Aronia.Razor.
- [JavaScript packages](/docs/ref/js): The npm packages for JavaScript front ends: the client, rich text, preview, and the React, Astro, and TanStack Start adapters.
- [Cache headers and tags](/docs/ref/cache-headers): Cache-Control headers, ETags, and cache tags emitted for pages, Query API responses, assets, and the CMS.

## Site features

Add images, search, forms and statistics.

### How-to guides

- [Add a contact form](/docs/how-to/contact-form): Let editors build forms in the admin, render them on Razor, TanStack Start, or Astro sites, and manage submissions.
- [Change how a form looks](/docs/how-to/customize-forms): Override input or form markup, style forms with CSS, render multiple forms on one page, and translate form messages.
- [Add your own form input](/docs/how-to/form-input): Create a custom input for editor-built forms, with server-side validation and a Razor view.
- [Pass form submissions on](/docs/how-to/form-submissions): Forward form submissions to another system using a host job or a webhook.
- [Add semantic search](/docs/how-to/semantic-search): Search published content by meaning with pgvector and an embedding model: OpenAI, Ollama, or your own.
- [Sign image URLs](/docs/how-to/signed-image-urls): Generate signed transform URLs for crops and formats outside the unsigned policy, and manage the signing key.
- [Turn on statistics](/docs/how-to/statistics): Count views, searches, missing pages, and bot fetches by adding the statistics module to your host and site.

### Topic guides

- [Media and image transforms](/docs/topics/media): Asset types, content-addressed blobs, focal points, image presets, AVIF/WebP transforms, and blob storage.
- [Search](/docs/topics/search): Built-in full-text search with snippets, plus optional semantic and hybrid search with pgvector.
- [Forms](/docs/topics/forms): How forms from editors work: what is checked and stored, how spam is handled, who can read submissions, and how long they are kept.
- [How statistics are counted](/docs/topics/statistics): What views, searches, and bot fetches measure, why totals differ from other analytics tools, how a CDN affects counts, and what is stored.

## APIs

Read published content over HTTP, GraphQL or from .NET, and write it from your own tools.

### How-to guides

- [Read content from .NET code](/docs/how-to/read-content-in-dotnet): Open a SiteReader from SiteReaders in a handler, service, or job, and query the C# model without an HTTP request.
- [Query published content from EF Core](/docs/how-to/ef-core): Join published entries with your own tables in one SQL statement through your DbContext.
- [Add likes and other counters](/docs/how-to/likes-and-counters): Store visitor-updated counters in your own table, increment them safely, and list the most-liked entries.

### Topic guides

- [The two APIs](/docs/topics/apis): The Query API for reading published content on the query engine, the Authoring API for tools, and the operation catalog behind the Authoring API and MCP tools.

### Reference

- [Query API](/docs/ref/query-api): Path resolution, filtered listings, field selection, page trees, search, counts by a field, and batched queries.
- [GraphQL](/docs/ref/graphql): The read-only GraphQL schema, query compilation, and trusted documents.
- [Authoring API](/docs/ref/authoring-api): Authentication, request conventions, every operation's endpoint, field patches, idempotency keys, dry runs and confirm tokens, problems, and rate limits.
- [Problems and reasons](/docs/ref/problems): Every error code, reason, HTTP status, and CLI exit code returned by the APIs, CLI, and MCP tools, with recovery steps.
- [EF Core bridge](/docs/ref/ef-core): How content fields translate to SQL in the EF Core bridge, which field kinds are supported, and SQLite differences.

## Tools and agents

Work from the command line, the separate DevTools desktop app, or a coding agent, under the same rules as your team.

### How-to guides

- [Add agent files to an existing project](/docs/how-to/agent-files): Write or update the Aronia skill, the AGENTS.md block, and CLAUDE.md in an existing project, keep local edits, and check the files.
- [Connect an MCP client](/docs/how-to/connect-an-mcp-client): Connect Claude Code, Codex, Cursor, Gemini CLI, or another MCP client to an Aronia host, sign in, and verify available tools.
- [Add an MCP tool](/docs/how-to/add-an-mcp-tool): Expose a custom C# operation as an MCP tool with the same permissions and confirmation rules as built-in tools.
- [Add the admin assistant](/docs/how-to/assistant): Add an AI assistant to the admin UI: choose a model, set style guidelines, cap usage costs, and test it.
- [Run Aronia DevTools](/docs/how-to/run-devtools): Install and run the Aronia DevTools desktop app against your Aronia environments or its built-in demo content.

### Topic guides

- [Agents](/docs/topics/agents): How agents connect via the CLI and MCP, and the core rules governing every write.

### Reference

- [CLI](/docs/ref/cli): Every aronia command and option, generated directly from the CLI.
- [MCP tools](/docs/ref/mcp-tools): Reference for the remote and stdio MCP server tools: arguments, permissions, confirmations, and approvals.
- [Aronia DevTools](/docs/ref/devtools): A desktop app for inspecting a running Aronia host, editing fields in a changeset, and running host operations.

## Events and jobs

Run your own code when content changes or on a schedule, and tell other systems.

### How-to guides

- [Receive a webhook](/docs/how-to/receive-webhooks): Register a webhook endpoint for content events, verify delivery signatures, respond within the timeout, and test deliveries.

### Topic guides

- [Event handlers](/docs/topics/event-handlers): React to content events in C#: handlers evaluate events, and background jobs run the work.
- [Background jobs](/docs/topics/jobs): Run custom code on the worker on a schedule, from an event handler, or manually, with retries, timeouts, and execution history.
- [Webhooks](/docs/topics/webhooks): Event and revalidation webhooks, document payloads, Standard Webhooks signing, and retries.

### Reference

- [Events and webhook payloads](/docs/ref/events): Every event type and its payload, how filters match events, and how to add event types of your own.
- [Webhook deliveries](/docs/ref/webhook-deliveries): Payload format, HTTP headers, HMAC-SHA256 signatures, retry backoff, and endpoint options for webhooks.
- [Event handler and job options](/docs/ref/handlers-and-jobs): Options, defaults, schedules, retry behavior, CLI commands, and built-in maintenance jobs for handlers and background jobs.

## Access and security

Sign people in, limit what they can do, and keep content for members.

### How-to guides

- [Sign in with your identity provider](/docs/how-to/sso): Sign people in through Entra ID, Okta, Keycloak, Google, or any OpenID Connect provider, map its groups to roles, and set up step-up for approvals.
- [Restrict content](/docs/how-to/restrict-content): Set entry visibility in the admin, CLI, or MCP, create a read token, and pass visitor groups to the Query API from Razor or a headless front end.
- [Give members data of their own](/docs/how-to/members-data): Store per-member rows in the host, call them from TanStack Start with a short-lived signed token, and pass the session's groups to the visitor hook.
- [Limit an editor to part of the site](/docs/how-to/limit-an-editor): Scope a user's role to a specific site, page subtree, content type, language, or their own entries, and verify their access.
- [Give the CMS its own host name](/docs/how-to/cms-hostname): Serve the admin UI, APIs, and sign-in on a separate hostname from your public site, and configure site security headers.

### Topic guides

- [Identity, access, and security](/docs/topics/security): Passkeys, OIDC providers, OAuth 2.1, roles and grant limits, approvals, and the audit trail.
- [Members-only content](/docs/topics/visibility): Restrict pages, fields, and files to signed-in visitors or specific groups using visibility rules, read tokens, and the visitor header.

### Reference

- [Permissions and scopes](/docs/ref/permissions): Every permission and the operations it gates, the built-in roles, custom roles and grants, grant limits, and the OAuth scopes tokens carry.

## Develop and test

Run everything on your machine, and test it against a real host.

### How-to guides

- [Run with Aspire](/docs/how-to/aspire): Start the host, its database, the seed, codegen, and the front end from an Aspire AppHost, and wire your own services to them.
- [Test your site](/docs/how-to/testing): Run integration tests on a real host and a cloned database per test.
- [Test a front end with Playwright](/docs/how-to/test-a-front-end): Run parallel Playwright tests against a real Aronia host using @aronia-cms/testing, with an isolated changeset per worker.
- [Fix a local host that does not start](/docs/how-to/troubleshoot-aronia-dev): Resolve common aronia dev startup failures: busy ports, running instances, container name clashes, and stale starter databases.

### Reference

- [Aronia.Testing](/docs/ref/testing): Parameters, host members, database environment variables, and sign-in helpers for AroniaTestHost.

## Deploy and operate

Go to production, cache, back up, upgrade and keep the site small.

### How-to guides

- [Deploy Aronia to production](/docs/how-to/deploy): Configure origins, reverse proxies, blob storage, first-admin bootstrap, and health checks for production.
- [Check the schema before a deploy](/docs/how-to/check-before-deploy): Run the site's own build against its database to catch a refused schema plan or a throwing computed getter before the new build starts.
- [Upgrade Aronia](/docs/how-to/upgrading): Update every Aronia package together, regenerate generated files, and deploy the CMS host first.
- [Back up, restore, and copy production to staging](/docs/how-to/backups): What to back up, how to restore it, and how to safely copy production into staging from a backup or with environment sync.
- [Store uploads in S3 or Azure Blob Storage](/docs/how-to/blob-storage): Store uploads in Amazon S3, an S3-compatible store, or Azure Blob Storage, and migrate existing files off local disk.
- [Put a CDN in front](/docs/how-to/cdn): Cache pages at the edge with the headers Aronia sends, purge them by tag on publish, and keep visitors' real IP addresses.
- [Serve the site from site-only hosts](/docs/how-to/site-only-hosts): Run a Razor site on dedicated hosts, without the admin UI or APIs, using a read-only database user.
- [Run Aronia on a small server](/docs/how-to/small-server): Tune the host and Postgres to run comfortably within a few hundred megabytes of RAM.
- [Keep a small site in SQLite](/docs/how-to/sqlite): Store a small site's content in a SQLite file instead of PostgreSQL, including trade-offs, deployment, backups, and migrating later.
- [Publish a native AOT host](/docs/how-to/native-aot): Compile a headless host to a native binary that starts faster, uses less memory, and needs no .NET runtime.

### Reference

- [Configuration](/docs/ref/configuration): Every Aronia host configuration section, aronia.json setting, and CLI environment variable.

## Editor guide

For people who write, review and publish in the admin.

- [Editor guide](/docs/editor-guide): How to use the editorial interface at /admin: the page tree, on-page editing, collaboration, review requests, media, People, Statistics, and System.
- [Pages and entries](/docs/editor-guide/content): Find, make, move, unpublish, and delete pages and entries, and look after redirects.
- [The entry editor](/docs/editor-guide/editor): Edit on the page or in a form from your content model, then publish, schedule, or ask for approval. With write mode, autosave, history, live presence, field claims, and edit leases.
- [Editing together](/docs/editor-guide/together): Presence, field claims, live updates, and edit leases for concurrent editing by people and agents.
- [Browse and edit on the page](/docs/editor-guide/preview): Browse the site as it will be, and edit text, images, links, and lists directly on the page.
- [Requests and review](/docs/editor-guide/review): Request approval, review what a request changes, compare the pages before and after, and approve, publish, or schedule it.
- [The assistant](/docs/editor-guide/assistant): Request edits in plain language, point to elements on the page, and review the assistant's changes in a request.
- [The media library](/docs/editor-guide/media): Upload assets, manage alt text and focal points, and check where each asset is used.
- [People](/docs/editor-guide/people): Inviting teammates, roles, connected apps, recovery links, and disabling or removing accounts.
- [Statistics](/docs/editor-guide/statistics): How to read views, searches, bot fetches, and findings to act on in the admin.
- [System](/docs/editor-guide/system): Webhooks and delivery logs, background jobs, parked event-handler failures, events, and sites.

## Choosing Aronia

Aronia compared with other CMSs, one page per CMS.

- [Comparisons](https://getaronia.com/docs/compare.md)
- [Aronia and Contentful](https://getaronia.com/docs/compare/contentful.md)
- [Aronia and Directus](https://getaronia.com/docs/compare/directus.md)
- [Aronia and Drupal](https://getaronia.com/docs/compare/drupal.md)
- [Aronia and Optimizely](https://getaronia.com/docs/compare/optimizely.md)
- [Aronia and Payload](https://getaronia.com/docs/compare/payload.md)
- [Aronia and Prismic](https://getaronia.com/docs/compare/prismic.md)
- [Aronia and Sanity](https://getaronia.com/docs/compare/sanity.md)
- [Aronia and Strapi](https://getaronia.com/docs/compare/strapi.md)
- [Aronia and Umbraco](https://getaronia.com/docs/compare/umbraco.md)
- [Aronia and WordPress](https://getaronia.com/docs/compare/wordpress.md)

## Every page

- [Tutorial](/docs/tutorial): Build a site with Aronia in five parts: scaffold a project, model a content type, render it, let an agent draft an edit, and review and publish.
  - [Create a project](/docs/tutorial/create-a-project): Create a project with the Aronia CLI, start the dev loop, and tour the generated solution.
  - [Model a content type](/docs/tutorial/model-a-content-type): Define a blog post as a C# record and watch the schema update automatically.
  - [Render it](/docs/tutorial/render-it): Build a typed template for the new content type in TanStack Start, Astro, or Razor.
  - [Let an agent draft](/docs/tutorial/let-an-agent-draft): Ask a coding agent to revise a post and see the edit land in an isolated changeset.
  - [Review and publish](/docs/tutorial/review-and-publish): Inspect the agent's diff, preview it on the site, and publish the changeset.
- [How-to guides](/docs/how-to): Practical recipes for deploying, running, testing, and extending a site.
  - [Add a second site](/docs/how-to/add-a-site): Declare a second site, configure its URLs, and serve both sites with preview from one Razor, Astro, or TanStack Start front end.
  - [Remove a site](/docs/how-to/remove-a-site): Take a site down through review, remove it from the code, and approve the schema plan step that deletes what it stored.
  - [Translate an entry](/docs/how-to/translate-content): Add a language to an entry in the admin, CLI, or API, translate its fields, and publish the variant.
  - [Backfill or reshape content](/docs/how-to/content-migrations): Update published content after a model change using a typed content migration, reviewed in a changeset.
  - [Apply a schema change](/docs/how-to/apply-a-schema-change): Inspect a schema plan, approve destructive steps, and roll out a changed content model without downtime.
  - [Turn on write mode](/docs/how-to/write-mode): Mark a content type with [WriteMode] so its entries open as one document in the admin, and arrange its fields with groups.
  - [Give a field its own editor](/docs/how-to/field-editor): Write an editor in React for a field, build it with your host, and name it in the content model.
  - [Show placeholders in empty fields](/docs/how-to/field-placeholders): Add placeholder hints to empty fields in the admin and render them on previewed pages in Razor, Astro, or TanStack Start.
  - [Work a changeset](/docs/how-to/work-a-changeset): Create a changeset, make edits, preview, publish or schedule it, and abandon or trim it when it no longer fits.
  - [Import content](/docs/how-to/import-content): Bring existing content in with one plan, keep original publish dates, handle refused asset files, and review the result as a changeset.
  - [Export content to a plan](/docs/how-to/export-content): Export entries to a portable plan folder, or write CMS edits back into an existing seed plan and its Markdown files.
  - [Render a site with Razor](/docs/how-to/razor-front-end): Register Aronia.Razor in the host, write page templates and component views, and add custom page endpoints.
  - [Render a site with Astro](/docs/how-to/astro-front-end): Connect an Astro front end using the middleware, catch-all page, templates, component views, and static builds.
  - [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end): Connect a TanStack Start app using the server handler, catch-all route, templates, and component views.
  - [Set up preview and click-to-edit](/docs/how-to/set-up-preview): Configure preview URLs, add the preview badge and bridge, and mark clickable elements in Razor, Astro, or TanStack Start.
  - [Rebuild a static site when content is published](/docs/how-to/rebuild-a-static-site): Connect an event webhook on changeset.published to your build trigger, so a static site rebuilds after content changes.
  - [Add a contact form](/docs/how-to/contact-form): Let editors build forms in the admin, render them on Razor, TanStack Start, or Astro sites, and manage submissions.
  - [Change how a form looks](/docs/how-to/customize-forms): Override input or form markup, style forms with CSS, render multiple forms on one page, and translate form messages.
  - [Add your own form input](/docs/how-to/form-input): Create a custom input for editor-built forms, with server-side validation and a Razor view.
  - [Pass form submissions on](/docs/how-to/form-submissions): Forward form submissions to another system using a host job or a webhook.
  - [Add semantic search](/docs/how-to/semantic-search): Search published content by meaning with pgvector and an embedding model: OpenAI, Ollama, or your own.
  - [Sign image URLs](/docs/how-to/signed-image-urls): Generate signed transform URLs for crops and formats outside the unsigned policy, and manage the signing key.
  - [Turn on statistics](/docs/how-to/statistics): Count views, searches, missing pages, and bot fetches by adding the statistics module to your host and site.
  - [Read content from .NET code](/docs/how-to/read-content-in-dotnet): Open a SiteReader from SiteReaders in a handler, service, or job, and query the C# model without an HTTP request.
  - [Query published content from EF Core](/docs/how-to/ef-core): Join published entries with your own tables in one SQL statement through your DbContext.
  - [Add likes and other counters](/docs/how-to/likes-and-counters): Store visitor-updated counters in your own table, increment them safely, and list the most-liked entries.
  - [Add agent files to an existing project](/docs/how-to/agent-files): Write or update the Aronia skill, the AGENTS.md block, and CLAUDE.md in an existing project, keep local edits, and check the files.
  - [Connect an MCP client](/docs/how-to/connect-an-mcp-client): Connect Claude Code, Codex, Cursor, Gemini CLI, or another MCP client to an Aronia host, sign in, and verify available tools.
  - [Add an MCP tool](/docs/how-to/add-an-mcp-tool): Expose a custom C# operation as an MCP tool with the same permissions and confirmation rules as built-in tools.
  - [Add the admin assistant](/docs/how-to/assistant): Add an AI assistant to the admin UI: choose a model, set style guidelines, cap usage costs, and test it.
  - [Run Aronia DevTools](/docs/how-to/run-devtools): Install and run the Aronia DevTools desktop app against your Aronia environments or its built-in demo content.
  - [Receive a webhook](/docs/how-to/receive-webhooks): Register a webhook endpoint for content events, verify delivery signatures, respond within the timeout, and test deliveries.
  - [Sign in with your identity provider](/docs/how-to/sso): Sign people in through Entra ID, Okta, Keycloak, Google, or any OpenID Connect provider, map its groups to roles, and set up step-up for approvals.
  - [Restrict content](/docs/how-to/restrict-content): Set entry visibility in the admin, CLI, or MCP, create a read token, and pass visitor groups to the Query API from Razor or a headless front end.
  - [Give members data of their own](/docs/how-to/members-data): Store per-member rows in the host, call them from TanStack Start with a short-lived signed token, and pass the session's groups to the visitor hook.
  - [Limit an editor to part of the site](/docs/how-to/limit-an-editor): Scope a user's role to a specific site, page subtree, content type, language, or their own entries, and verify their access.
  - [Give the CMS its own host name](/docs/how-to/cms-hostname): Serve the admin UI, APIs, and sign-in on a separate hostname from your public site, and configure site security headers.
  - [Run with Aspire](/docs/how-to/aspire): Start the host, its database, the seed, codegen, and the front end from an Aspire AppHost, and wire your own services to them.
  - [Test your site](/docs/how-to/testing): Run integration tests on a real host and a cloned database per test.
  - [Test a front end with Playwright](/docs/how-to/test-a-front-end): Run parallel Playwright tests against a real Aronia host using @aronia-cms/testing, with an isolated changeset per worker.
  - [Fix a local host that does not start](/docs/how-to/troubleshoot-aronia-dev): Resolve common aronia dev startup failures: busy ports, running instances, container name clashes, and stale starter databases.
  - [Deploy Aronia to production](/docs/how-to/deploy): Configure origins, reverse proxies, blob storage, first-admin bootstrap, and health checks for production.
  - [Check the schema before a deploy](/docs/how-to/check-before-deploy): Run the site's own build against its database to catch a refused schema plan or a throwing computed getter before the new build starts.
  - [Upgrade Aronia](/docs/how-to/upgrading): Update every Aronia package together, regenerate generated files, and deploy the CMS host first.
  - [Back up, restore, and copy production to staging](/docs/how-to/backups): What to back up, how to restore it, and how to safely copy production into staging from a backup or with environment sync.
  - [Store uploads in S3 or Azure Blob Storage](/docs/how-to/blob-storage): Store uploads in Amazon S3, an S3-compatible store, or Azure Blob Storage, and migrate existing files off local disk.
  - [Put a CDN in front](/docs/how-to/cdn): Cache pages at the edge with the headers Aronia sends, purge them by tag on publish, and keep visitors' real IP addresses.
  - [Serve the site from site-only hosts](/docs/how-to/site-only-hosts): Run a Razor site on dedicated hosts, without the admin UI or APIs, using a read-only database user.
  - [Run Aronia on a small server](/docs/how-to/small-server): Tune the host and Postgres to run comfortably within a few hundred megabytes of RAM.
  - [Keep a small site in SQLite](/docs/how-to/sqlite): Store a small site's content in a SQLite file instead of PostgreSQL, including trade-offs, deployment, backups, and migrating later.
  - [Publish a native AOT host](/docs/how-to/native-aot): Compile a headless host to a native binary that starts faster, uses less memory, and needs no .NET runtime.
- [Topic guides](/docs/topics): Explanations of Aronia's core concepts, design, and architecture.
  - [The content model](/docs/topics/content-model): Entries, pages, variants, components, and references: how Aronia models structured content.
  - [Localization](/docs/topics/localization): Site locales, localized and invariant fields, variants, and fallback chains.
  - [Pages and routes](/docs/topics/routes): Tree pages, mounted collections, and locale URL strategies.
  - [Redirects](/docs/topics/redirects): Automatic redirects when pages move, manual redirects and 410s, prefix matching, rule precedence, and case folding.
  - [Sites](/docs/topics/sites): Several sites in one install: what each site has of its own, shared entries, preview per site, and when to use separate installs instead.
  - [Schema and content migrations](/docs/topics/schema-migrations): Schema plans, expand/contract renames and retirements, rolling deploys, and typed content migrations.
    - [Less common schema changes](/docs/topics/schema-migrations/edge-cases): Reusing a renamed key, merging plain object classes, renaming a removed component, and handling retired fields still referenced by routes.
  - [Drafts and changesets](/docs/topics/changesets): Shared drafts for everyday edits, changesets for coordinated releases, and how both publish.
  - [Plans](/docs/topics/plans): A portable YAML format for seeding, importing, and exporting content as a single changeset.
  - [Environment sync](/docs/topics/sync): Incremental pull and push between environments, [PersonalData] scrubbing, restored-database adoption, and test resets.
  - [Front ends](/docs/topics/front-ends): Choosing between in-process Razor and a headless JavaScript front end, typed content end to end, and cache revalidation.
  - [Razor sites](/docs/topics/razor): How the CMS host renders a site with Razor: templates, typed queries, components, and caching.
  - [Headless front ends](/docs/topics/headless): Astro and TanStack Start over the Query API: the catch-all route, templates, the page cache, and revalidation.
  - [Live preview and click-to-edit](/docs/topics/preview): Preview links and tokens, changeset stacks, stega marks, placeholder hints, and editable attributes in Razor and JavaScript.
  - [Caching](/docs/topics/caching): Where pages can be cached, what each cache stores, and how publishing invalidates them.
  - [Media and image transforms](/docs/topics/media): Asset types, content-addressed blobs, focal points, image presets, AVIF/WebP transforms, and blob storage.
  - [Search](/docs/topics/search): Built-in full-text search with snippets, plus optional semantic and hybrid search with pgvector.
  - [Forms](/docs/topics/forms): How forms from editors work: what is checked and stored, how spam is handled, who can read submissions, and how long they are kept.
  - [How statistics are counted](/docs/topics/statistics): What views, searches, and bot fetches measure, why totals differ from other analytics tools, how a CDN affects counts, and what is stored.
  - [The two APIs](/docs/topics/apis): The Query API for reading published content on the query engine, the Authoring API for tools, and the operation catalog behind the Authoring API and MCP tools.
  - [Agents](/docs/topics/agents): How agents connect via the CLI and MCP, and the core rules governing every write.
  - [Event handlers](/docs/topics/event-handlers): React to content events in C#: handlers evaluate events, and background jobs run the work.
  - [Background jobs](/docs/topics/jobs): Run custom code on the worker on a schedule, from an event handler, or manually, with retries, timeouts, and execution history.
  - [Webhooks](/docs/topics/webhooks): Event and revalidation webhooks, document payloads, Standard Webhooks signing, and retries.
  - [Identity, access, and security](/docs/topics/security): Passkeys, OIDC providers, OAuth 2.1, roles and grant limits, approvals, and the audit trail.
  - [Members-only content](/docs/topics/visibility): Restrict pages, fields, and files to signed-in visitors or specific groups using visibility rules, read tokens, and the visitor header.
- [Reference](/docs/ref): Exact specifications for every command, endpoint, and option.
  - [Field types and attributes](/docs/ref/field-types): Every supported C# field type and its schema kind, model attributes, and build-time diagnostics.
  - [Plan format](/docs/ref/plan-format): Every step action and field value a plan supports, plus what aronia apply --check verifies.
  - [Razor](/docs/ref/razor): Options, SiteReader queries, built-in components, page results, and build diagnostics for Aronia.Razor.
  - [JavaScript packages](/docs/ref/js): The npm packages for JavaScript front ends: the client, rich text, preview, and the React, Astro, and TanStack Start adapters.
    - [Client, React and shared packages](/docs/ref/js/client): Exports, options, and defaults for @aronia-cms/client, richtext, preview, react, and testing.
    - [Astro package](/docs/ref/js/astro): Integration, middleware options, templates, components, and content layer loader for @aronia-cms/astro.
    - [TanStack Start package](/docs/ref/js/tanstack-start): Server handler options, server functions, error handling, and components for @aronia-cms/tanstack-start.
    - [Forms package](/docs/ref/js/forms): Submission endpoint, React and Astro components, and server helpers for @aronia-cms/forms.
    - [Admin extensions package](/docs/ref/js/admin-extensions): Props, hooks, components, build options, and host registration for @aronia-cms/admin-extensions.
  - [Cache headers and tags](/docs/ref/cache-headers): Cache-Control headers, ETags, and cache tags emitted for pages, Query API responses, assets, and the CMS.
  - [Query API](/docs/ref/query-api): Path resolution, filtered listings, field selection, page trees, search, counts by a field, and batched queries.
  - [GraphQL](/docs/ref/graphql): The read-only GraphQL schema, query compilation, and trusted documents.
  - [Authoring API](/docs/ref/authoring-api): Authentication, request conventions, every operation's endpoint, field patches, idempotency keys, dry runs and confirm tokens, problems, and rate limits.
  - [Problems and reasons](/docs/ref/problems): Every error code, reason, HTTP status, and CLI exit code returned by the APIs, CLI, and MCP tools, with recovery steps.
  - [EF Core bridge](/docs/ref/ef-core): How content fields translate to SQL in the EF Core bridge, which field kinds are supported, and SQLite differences.
  - [CLI](/docs/ref/cli): Every aronia command and option, generated directly from the CLI.
  - [MCP tools](/docs/ref/mcp-tools): Reference for the remote and stdio MCP server tools: arguments, permissions, confirmations, and approvals.
  - [Aronia DevTools](/docs/ref/devtools): A desktop app for inspecting a running Aronia host, editing fields in a changeset, and running host operations.
  - [Events and webhook payloads](/docs/ref/events): Every event type and its payload, how filters match events, and how to add event types of your own.
  - [Webhook deliveries](/docs/ref/webhook-deliveries): Payload format, HTTP headers, HMAC-SHA256 signatures, retry backoff, and endpoint options for webhooks.
  - [Event handler and job options](/docs/ref/handlers-and-jobs): Options, defaults, schedules, retry behavior, CLI commands, and built-in maintenance jobs for handlers and background jobs.
  - [Permissions and scopes](/docs/ref/permissions): Every permission and the operations it gates, the built-in roles, custom roles and grants, grant limits, and the OAuth scopes tokens carry.
  - [Aronia.Testing](/docs/ref/testing): Parameters, host members, database environment variables, and sign-in helpers for AroniaTestHost.
  - [Configuration](/docs/ref/configuration): Every Aronia host configuration section, aronia.json setting, and CLI environment variable.
- [Editor guide](/docs/editor-guide): How to use the editorial interface at /admin: the page tree, on-page editing, collaboration, review requests, media, People, Statistics, and System.
  - [Pages and entries](/docs/editor-guide/content): Find, make, move, unpublish, and delete pages and entries, and look after redirects.
  - [The entry editor](/docs/editor-guide/editor): Edit on the page or in a form from your content model, then publish, schedule, or ask for approval. With write mode, autosave, history, live presence, field claims, and edit leases.
  - [Editing together](/docs/editor-guide/together): Presence, field claims, live updates, and edit leases for concurrent editing by people and agents.
  - [Browse and edit on the page](/docs/editor-guide/preview): Browse the site as it will be, and edit text, images, links, and lists directly on the page.
  - [Requests and review](/docs/editor-guide/review): Request approval, review what a request changes, compare the pages before and after, and approve, publish, or schedule it.
  - [The assistant](/docs/editor-guide/assistant): Request edits in plain language, point to elements on the page, and review the assistant's changes in a request.
  - [The media library](/docs/editor-guide/media): Upload assets, manage alt text and focal points, and check where each asset is used.
  - [People](/docs/editor-guide/people): Inviting teammates, roles, connected apps, recovery links, and disabling or removing accounts.
  - [Statistics](/docs/editor-guide/statistics): How to read views, searches, bot fetches, and findings to act on in the admin.
  - [System](/docs/editor-guide/system): Webhooks and delivery logs, background jobs, parked event-handler failures, events, and sites.
- [Comparisons](https://getaronia.com/docs/compare.md)
  - [Aronia and Contentful](https://getaronia.com/docs/compare/contentful.md)
  - [Aronia and Directus](https://getaronia.com/docs/compare/directus.md)
  - [Aronia and Drupal](https://getaronia.com/docs/compare/drupal.md)
  - [Aronia and Optimizely](https://getaronia.com/docs/compare/optimizely.md)
  - [Aronia and Payload](https://getaronia.com/docs/compare/payload.md)
  - [Aronia and Prismic](https://getaronia.com/docs/compare/prismic.md)
  - [Aronia and Sanity](https://getaronia.com/docs/compare/sanity.md)
  - [Aronia and Strapi](https://getaronia.com/docs/compare/strapi.md)
  - [Aronia and Umbraco](https://getaronia.com/docs/compare/umbraco.md)
  - [Aronia and WordPress](https://getaronia.com/docs/compare/wordpress.md)
- [Tags](https://getaronia.com/docs/tags.md)

Source: https://getaronia.com/docs
