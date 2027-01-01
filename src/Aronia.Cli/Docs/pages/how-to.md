# How-to guides

Practical recipes for deploying, running, testing, and extending a site.

How-to guides give the steps for one task each. They assume you have finished the [tutorial](/docs/tutorial). To read about how a feature works and why it is designed that way, see the [topic guides](/docs/topics). For every option, default and limit, see the [reference](/docs/ref).

A guide that differs between front ends either has tabs, which follow the front end you picked, or is a page per front end.

## In this section

### Content model

- [Add a second site](/docs/how-to/add-a-site): Declare a second site, configure its URLs, and serve both sites with preview from one Razor, Astro, or TanStack Start front end.
- [Remove a site](/docs/how-to/remove-a-site): Take a site down through review, remove it from the code, and approve the schema plan step that deletes what it stored.
- [Translate an entry](/docs/how-to/translate-content): Add a language to an entry in the admin, CLI, or API, translate its fields, and publish the variant.
- [Backfill or reshape content](/docs/how-to/content-migrations): Update published content after a model change using a typed content migration, reviewed in a changeset.
- [Apply a schema change](/docs/how-to/apply-a-schema-change): Inspect a schema plan, approve destructive steps, and roll out a changed content model without downtime.
- [Turn on write mode](/docs/how-to/write-mode): Mark a content type with [WriteMode] so its entries open as one document in the admin, and arrange its fields with groups.
- [Give a field its own editor](/docs/how-to/field-editor): Write an editor in React for a field, build it with your host, and name it in the content model.
- [Show placeholders in empty fields](/docs/how-to/field-placeholders): Add placeholder hints to empty fields in the admin and render them on previewed pages in Razor, Astro, or TanStack Start.

### Changesets and plans

- [Work a changeset](/docs/how-to/work-a-changeset): Create a changeset, make edits, preview, publish or schedule it, and abandon or trim it when it no longer fits.
- [Import content](/docs/how-to/import-content): Bring existing content in with one plan, keep original publish dates, handle refused asset files, and review the result as a changeset.
- [Export content to a plan](/docs/how-to/export-content): Export entries to a portable plan folder, or write CMS edits back into an existing seed plan and its Markdown files.

### Front ends

- [Render a site with Razor](/docs/how-to/razor-front-end): Register Aronia.Razor in the host, write page templates and component views, and add custom page endpoints.
- [Render a site with Astro](/docs/how-to/astro-front-end): Connect an Astro front end using the middleware, catch-all page, templates, component views, and static builds.
- [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end): Connect a TanStack Start app using the server handler, catch-all route, templates, and component views.
- [Set up preview and click-to-edit](/docs/how-to/set-up-preview): Configure preview URLs, add the preview badge and bridge, and mark clickable elements in Razor, Astro, or TanStack Start.
- [Rebuild a static site when content is published](/docs/how-to/rebuild-a-static-site): Connect an event webhook on changeset.published to your build trigger, so a static site rebuilds after content changes.

### Site features

- [Add a contact form](/docs/how-to/contact-form): Let editors build forms in the admin, render them on Razor, TanStack Start, or Astro sites, and manage submissions.
- [Change how a form looks](/docs/how-to/customize-forms): Override input or form markup, style forms with CSS, render multiple forms on one page, and translate form messages.
- [Add your own form input](/docs/how-to/form-input): Create a custom input for editor-built forms, with server-side validation and a Razor view.
- [Pass form submissions on](/docs/how-to/form-submissions): Forward form submissions to another system using a host job or a webhook.
- [Add semantic search](/docs/how-to/semantic-search): Search published content by meaning with pgvector and an embedding model: OpenAI, Ollama, or your own.
- [Sign image URLs](/docs/how-to/signed-image-urls): Generate signed transform URLs for crops and formats outside the unsigned policy, and manage the signing key.
- [Turn on statistics](/docs/how-to/statistics): Count views, searches, missing pages, and bot fetches by adding the statistics module to your host and site.

### APIs

- [Read content from .NET code](/docs/how-to/read-content-in-dotnet): Open a SiteReader from SiteReaders in a handler, service, or job, and query the C# model without an HTTP request.
- [Query published content from EF Core](/docs/how-to/ef-core): Join published entries with your own tables in one SQL statement through your DbContext.
- [Add likes and other counters](/docs/how-to/likes-and-counters): Store visitor-updated counters in your own table, increment them safely, and list the most-liked entries.

### Tools and agents

- [Add agent files to an existing project](/docs/how-to/agent-files): Write or update the Aronia skill, the AGENTS.md block, and CLAUDE.md in an existing project, keep local edits, and check the files.
- [Connect an MCP client](/docs/how-to/connect-an-mcp-client): Connect Claude Code, Codex, Cursor, Gemini CLI, or another MCP client to an Aronia host, sign in, and verify available tools.
- [Add an MCP tool](/docs/how-to/add-an-mcp-tool): Expose a custom C# operation as an MCP tool with the same permissions and confirmation rules as built-in tools.
- [Add the admin assistant](/docs/how-to/assistant): Add an AI assistant to the admin UI: choose a model, set style guidelines, cap usage costs, and test it.
- [Run Aronia DevTools](/docs/how-to/run-devtools): Install and run the Aronia DevTools desktop app against your Aronia environments or its built-in demo content.

### Events and jobs

- [Receive a webhook](/docs/how-to/receive-webhooks): Register a webhook endpoint for content events, verify delivery signatures, respond within the timeout, and test deliveries.

### Access and security

- [Sign in with your identity provider](/docs/how-to/sso): Sign people in through Entra ID, Okta, Keycloak, Google, or any OpenID Connect provider, map its groups to roles, and set up step-up for approvals.
- [Restrict content](/docs/how-to/restrict-content): Set entry visibility in the admin, CLI, or MCP, create a read token, and pass visitor groups to the Query API from Razor or a headless front end.
- [Give members data of their own](/docs/how-to/members-data): Store per-member rows in the host, call them from TanStack Start with a short-lived signed token, and pass the session's groups to the visitor hook.
- [Limit an editor to part of the site](/docs/how-to/limit-an-editor): Scope a user's role to a specific site, page subtree, content type, language, or their own entries, and verify their access.
- [Give the CMS its own host name](/docs/how-to/cms-hostname): Serve the admin UI, APIs, and sign-in on a separate hostname from your public site, and configure site security headers.

### Develop and test

- [Run with Aspire](/docs/how-to/aspire): Start the host, its database, the seed, codegen, and the front end from an Aspire AppHost, and wire your own services to them.
- [Test your site](/docs/how-to/testing): Run integration tests on a real host and a cloned database per test.
- [Test a front end with Playwright](/docs/how-to/test-a-front-end): Run parallel Playwright tests against a real Aronia host using @aronia-cms/testing, with an isolated changeset per worker.
- [Fix a local host that does not start](/docs/how-to/troubleshoot-aronia-dev): Resolve common aronia dev startup failures: busy ports, running instances, container name clashes, and stale starter databases.

### Deploy and operate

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

Source: https://getaronia.com/docs/how-to
