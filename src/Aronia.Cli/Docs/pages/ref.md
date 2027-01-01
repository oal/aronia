# Reference

Exact specifications for every command, endpoint, and option.

Reference pages list the options, defaults, limits and errors of Aronia's APIs, tools, configuration and content model. A page generated from source code says so at its top.

## In this section

### Content model

- [Field types and attributes](/docs/ref/field-types): Every supported C# field type and its schema kind, model attributes, and build-time diagnostics.

### Changesets and plans

- [Plan format](/docs/ref/plan-format): Every step action and field value a plan supports, plus what aronia apply --check verifies.

### Front ends

- [Razor](/docs/ref/razor): Options, SiteReader queries, built-in components, page results, and build diagnostics for Aronia.Razor.
- [JavaScript packages](/docs/ref/js): The npm packages for JavaScript front ends: the client, rich text, preview, and the React, Astro, and TanStack Start adapters.
- [Cache headers and tags](/docs/ref/cache-headers): Cache-Control headers, ETags, and cache tags emitted for pages, Query API responses, assets, and the CMS.

### APIs

- [Query API](/docs/ref/query-api): Path resolution, filtered listings, field selection, page trees, search, counts by a field, and batched queries.
- [GraphQL](/docs/ref/graphql): The read-only GraphQL schema, query compilation, and trusted documents.
- [Authoring API](/docs/ref/authoring-api): Authentication, request conventions, every operation's endpoint, field patches, idempotency keys, dry runs and confirm tokens, problems, and rate limits.
- [Problems and reasons](/docs/ref/problems): Every error code, reason, HTTP status, and CLI exit code returned by the APIs, CLI, and MCP tools, with recovery steps.
- [EF Core bridge](/docs/ref/ef-core): How content fields translate to SQL in the EF Core bridge, which field kinds are supported, and SQLite differences.

### Tools and agents

- [CLI](/docs/ref/cli): Every aronia command and option, generated directly from the CLI.
- [MCP tools](/docs/ref/mcp-tools): Reference for the remote and stdio MCP server tools: arguments, permissions, confirmations, and approvals.
- [Aronia DevTools](/docs/ref/devtools): A desktop app for inspecting a running Aronia host, editing fields in a changeset, and running host operations.

### Events and jobs

- [Events and webhook payloads](/docs/ref/events): Every event type and its payload, how filters match events, and how to add event types of your own.
- [Webhook deliveries](/docs/ref/webhook-deliveries): Payload format, HTTP headers, HMAC-SHA256 signatures, retry backoff, and endpoint options for webhooks.
- [Event handler and job options](/docs/ref/handlers-and-jobs): Options, defaults, schedules, retry behavior, CLI commands, and built-in maintenance jobs for handlers and background jobs.

### Access and security

- [Permissions and scopes](/docs/ref/permissions): Every permission and the operations it gates, the built-in roles, custom roles and grants, grant limits, and the OAuth scopes tokens carry.

### Develop and test

- [Aronia.Testing](/docs/ref/testing): Parameters, host members, database environment variables, and sign-in helpers for AroniaTestHost.

### Deploy and operate

- [Configuration](/docs/ref/configuration): Every Aronia host configuration section, aronia.json setting, and CLI environment variable.

Source: https://getaronia.com/docs/ref
