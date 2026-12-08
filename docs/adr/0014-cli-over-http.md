# The CLI is an HTTP client of the Authoring API

The `aronia` CLI talks to an Aronia host only over HTTP, never to its database: every read and write of content goes
through the Authoring API, with OAuth or personal access tokens, for every environment, local included. The one
use of the Query API is published, public data meant for front ends: `aronia codegen --from` reads the manifest from
`GET /api/query/v1/schema`, the same endpoint codegen in a front-end repository uses
([07 Frontend](../spec/07-frontend.md#codegen)). A CLI that calls the service layer directly over `DATABASE_URL` has no authentication or
RBAC, no user in the audit, no webhooks for CLI writes, and no way to target a remote instance. Direct SQL reads and an
injected site agent are only needed when the CMS has no Authoring API.

## Consequences

- The CLI needs a running host. `aronia dev` and Aspire make that the normal local state.
- Bootstrap tasks that run before any user exists (first admin, system migrations) run as host commands
  (`dotnet run -- aronia:bootstrap`), not CLI commands.
