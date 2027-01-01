# Authoring API

Authentication, request conventions, every operation's endpoint, field patches, idempotency keys, dry runs and confirm tokens, problems, and rate limits.

> **At a glance**
>
> Every operation endpoint under `/api/authoring/v1` is projected from the host's operation catalog (`GET /operations` and `GET /openapi.json`). Operation requests require a bearer token (`aru_`, `ars_`, or `aro_`), and Query API or `/mcp` tokens are rejected.
>
> - Untargeted entry writes go to the shared draft for people and to a per-client changeset for agents; read `sys.revision` (`baseRevision`) from the [write target](/docs/ref/authoring-api#write-targets) you plan to update: one read in another view fails with `revisionMismatch`, as does a non-current one for a full part replacement.
> - Use `PATCH /entries/{entry}` for [field patches](/docs/ref/authoring-api#field-patches) (`set`, `unset`, `ops`) that merge concurrent edits to different fields, and `PUT .../parts/{locale}` only when replacing an entire part.
> - Send an [`Idempotency-Key`](/docs/ref/authoring-api#idempotency-keys) header when retrying writes after a `503` `databaseUnavailable`, and run [`?dryRun=true`](/docs/ref/authoring-api#dry-runs-and-confirm-tokens), which returns the 10-minute `Aronia-Confirm-Token` only when the operation requires confirmation, is destructive or external, or is a publish that changed published state; the token is required from agents for destructive, published-content, or external changes (e.g. `webhooks.test`), and for a few other actions (such as abandoning a changeset) from anyone.
> - Switch on `code` and `reason` in RFC 9457 [problem responses](/docs/ref/authoring-api#problems) rather than message text; many errors include a `fix` object naming the exact operation to run next.

The Authoring API is the HTTP API used by every tool that changes content, including the admin, the [CLI](/docs/ref/cli), the stdio [MCP server](/docs/ref/mcp-tools), and custom scripts. Use it when you call Aronia over HTTP directly from a script, an integration, or your own tooling. This page covers authentication, request and response formats, endpoints, field patches, idempotency keys, dry runs and confirm tokens, problems, paging, and rate limits. For how it compares to the Query API, see [The two APIs](/docs/topics/apis); for every error code and reason, see [Problems and reasons](/docs/ref/problems).

## Base path and discovery

Every endpoint is mounted under `/api/authoring/v1`. Each endpoint corresponds to an operation in the **operation catalog** defined by the domain core (such as `entries.update` and `changesets.publish`) plus any custom operations declared by the host. [The two APIs](/docs/topics/apis) explains how the catalog projects to HTTP routes, the OpenAPI document, the generic `ops`/`op` commands, and MCP tools. The other CLI commands are hand-written wrappers over catalog operations.

| Endpoint | Token | Returns |
| --- | --- | --- |
| `GET /api/authoring/v1/openapi.json` | None | The OpenAPI 3.1 document of the host's catalog. |
| `GET /api/authoring/v1/operations` | Any | `{ "items": [ … ], "next": null }`: every operation, described as below. |
| `GET /api/authoring/v1/operations/{name}` | Any | One operation (`not_found`/`operation` for an unknown name). |
| `GET /api/authoring/v1/meta` | Any | Host and caller details: `version`, `environment`, `catalogHash`, `schemaHash`, `schemaApplied`, `schemaPending`, `restored`, `actor` (`kind`, `id`, `name`, `client`, `agent`, `token`), `scopes`, effective `permissions`, and `features`. |
| `POST /api/authoring/v1/auth/local` | None | The local developer's personal access token, in a `development` environment over loopback only (see [Security](/docs/topics/security)). |

An operation's description contains:

- `name`, `summary`, `scope`, and `permissions`
- `effect` (`read`, `write`, `publish`, `destructive`, or `external`)
- Flags: `idempotent`, `dryRun`, `destructive`, `longRunning`, `noAgents`, `file` (true when the answer is a file, as for `uploads.file`), and `stream` (true when the answer is a live event stream, as for `live.stream`)
- `http`: `method`, `path`, and `successStatus`
- `input` and `result` as JSON Schema
- `examples`
- `reasons` it can return (each with `code`, `reason`, `description`, and `hint`, including common reasons)
- `mcpTool`, when the operation is also an MCP tool

The OpenAPI document includes `x-aronia-effect`, `x-aronia-scope`, `x-aronia-permissions`, `x-aronia-idempotent`, `x-aronia-dry-run`, `x-aronia-destructive`, `x-aronia-long-running`, `x-aronia-no-agents`, and `x-aronia-reasons` (the operation's own reasons) on each operation, and `x-aronia-examples` on operations without a body. Body operations put examples in the request body. `x-aronia-max-input-bytes` appears on body operations whose limit differs from the default, and `x-aronia-module` appears when the operation belongs to a module. It also adds `x-aronia-catalog-hash` in `info` and every reason under the `Problem` schema's `x-aronia-reasons`.

```sh
dotnet aronia ops                                 # the catalog
dotnet aronia ops entries.update                  # one operation's input schema
dotnet aronia op entries.update --input '{…}'     # run any operation
dotnet aronia op uploads.file sha256=… --output hero.jpg   # save an operation's file answer
```

## Authentication

Every endpoint except `openapi.json` and `auth/local` requires a bearer token:

```http
Authorization: Bearer aru_…
```

| Token | Prefix | Source |
| --- | --- | --- |
| Personal access token | `aru_` | `tokens.create`, with scopes and an expiration (90 days by default, up to one year). When scopes are omitted, a `*` creator gets `Scopes.Default` (every scope except `statistics:collect`, `forms:submit`, and `forms:read`), other creators get their scopes filtered to `Scopes.Default`, and a read token gets no scopes. |
| Service token | `ars_` | `tokens.create` with `kind: "service"` and roles, for automation that cannot use OAuth client credentials. Requires `tokens.manage`. |
| OAuth access token | `aro_` | Issued by Aronia's OAuth server via CLI browser or device sign-in, a service client's `arcs_` secret, or an admin session. Session-bound tokens are valid for at most 15 minutes. Tokens issued for the remote MCP server (`/mcp`) are not accepted here, and vice versa. |

The Authoring API rejects Query API read (`arr_`) and preview (`arp_`) tokens with `unauthenticated`/`invalidToken`. In a `development` environment, it also accepts `Aronia:Authoring:DevelopmentToken` from loopback addresses to sign in as the local developer. When using that token, `Aronia-Client` names the client and `Aronia-Agent: true` marks it as an agent. See [Security](/docs/topics/security) for sign-in flows.

What a token can do is the intersection of the user's grants and the token's scopes. A service token's permissions, or those of a service client's OAuth token, are its roles narrowed by its scopes. Each operation requires one scope, listed in the [catalog](/docs/ref/authoring-api#operations) below, and the permissions listed in its description ([Permissions and scopes](/docs/ref/permissions) maps permissions to scopes):

| Scope | Covers |
| --- | --- |
| `content:read` | Reading content, and the caller's own tokens, connections, passkeys, and preferences. |
| `content:write` | Writing drafts, changesets, uploads, and plans. Without `content:read`, results leave out field values and titles. |
| `content:publish` | Publishing, unpublishing, moving, scheduling, and approving or rejecting changesets. |
| `content:delete` | Deleting and restoring entries. |
| `schema:apply` | Applying and approving the schema plan. |
| `admin` | Users, clients, webhooks, jobs, event handlers, trusted GraphQL documents, and the environment. |
| `statistics:collect` | Sending counts to `POST /statistics/collect` (no other operations). Only a service token that explicitly names this scope can use it; neither `admin` nor `*` includes it. |

A missing scope returns `refused`/`missingScope`, and a missing permission returns `refused`/`missingPermission`. Refusals are final: the problem payload states this, and agents are instructed not to bypass them by another path.

## Requests

Each endpoint has a method and a path from the catalog. Operation inputs are bound from three sources:

| Source | How inputs bind |
| --- | --- |
| Path | Route parameters (`{entry}`, `{changeset}`) bind to the matching input property. Entries can be identified by ID, `id:locale`, or a page's published path or URL with escaped slashes (`/entries/%2Fabout`). |
| Query string | Other input properties bind from `name=value`. Arrays accept comma-separated values or repeated parameters, and `null` is the literal `null`. `GET` endpoints read their whole input this way. |
| Body | JSON object with `Content-Type: application/json` (`{}` for an empty body). Only `POST /uploads` accepts `multipart/form-data`. |
| Body size | At most 30,000,000 bytes for `plans.apply`, `plans.check`, and `sync.push` (configurable), 16 MiB for `entries.create`, `entries.update`, `entries.replacePart`, `entries.addLocale`, `drafts.resolveConflicts`, `drafts.checkpoint`, and `graphql.registerDocuments`, and 1 MiB for every other operation. The catalog gives each operation's own limits on lists and texts too. A larger input fails with `usage`/`tooComplex`. |

If a property appears in both the path and body, its values must match; a query string property cannot duplicate one in the path or body. Mismatches, duplicates, or unknown properties fail with `usage`/`badInput`. Unknown properties are also refused inside nested objects (such as grants, list operations, and plan steps); the error names the unknown property and lists the valid ones. `dryRun` and `confirmToken` in the query string are read by the API itself and are never bound to the operation's input.

> **Note: sync.push accepts a page payload from a newer host**
>
> The page payload received by `sync.push` is the one exception to refusing unknown properties inside nested objects, because it may come from a host on a newer version. See [Environment sync](/docs/topics/sync).

```http
PATCH /api/authoring/v1/entries/0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90?dryRun=true
Authorization: Bearer aru_…
Content-Type: application/json
If-Match: "7"

{ "locale": "en", "set": { "heading": "Hello, world" } }
```

### Responses

A successful request returns the operation's success status (`200`, or `201` with a `Location` header when creating a resource) and a JSON body. Responses include `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'`, and `Referrer-Policy: no-referrer`. Catalog operations, `GET /meta`, and `POST /auth/local` also send `Cache-Control: no-store`. `GET /operations`, `GET /operations/{name}`, and `GET /openapi.json` do not. The exception is `uploads.file`, which sends the file's private cache header and a `sandbox` policy.

An operation with `file: true` in the catalog answers with the file itself in its own media type, not JSON. `dotnet aronia op` saves it with `--output <path>` or streams it to redirected standard output; the catalog's `result` schema describes only what non-file surfaces receive. In Windows PowerShell, use `--output` rather than `>` because older PowerShell versions alter binary output when redirecting.

| Header | When |
| --- | --- |
| `ETag` | An entry (`"7"`, its `sys.revision`) or a changeset (`"3"`, its row version). |
| `Location` | A `201`, naming the new resource; or a `202`, naming the run. |
| `Aronia-Dry-Run: true` | The call was a dry run. |
| `Aronia-Confirm-Token`, `Aronia-Confirm-Token-Expires` | A dry run issued a [confirm token](/docs/ref/authoring-api#dry-runs-and-confirm-tokens). |
| `Aronia-Idempotent-Replay: true` | The result was replayed for an [idempotency key](/docs/ref/authoring-api#idempotency-keys). |
| `Aronia-Repeated: true` | The confirm token was already used; this is the first call's result. |
| `RateLimit-Policy`, `RateLimit` | The [rate limits](/docs/ref/authoring-api#rate-limits) that applied. |

Read values round-trip: reference stubs, resolved links, and shared components returned by a read can be sent back unchanged, and a write that changes nothing creates no new version.

### Write targets

An entry write goes either to the **shared draft** or to a [changeset](/docs/topics/changesets). Pass `changeset` to fork the entry's parts into a specific changeset on first write, or `target: "shared"` for the shared draft, but not both. When neither is given, a person writes to the shared draft and an agent writes to its own per-client changeset. The result's `target` field reports where it went.

A part the changeset hasn't written shows its published values, even when the shared draft has other values. A part that was taken down shows the version it was last published as, and a part that was never published shows its defaults at revision `0`.

Every write into a changeset, including the first, is compared with what the changeset shows:

- A write equal to that returns `unchanged: true` and saves nothing.
- Any other value is a change, so it is saved and goes live with the changeset. This includes writing a value that the shared draft already has.

The first change to an unpublished part also copies the part's other fields from the shared draft. A list operation or a nested path, such as `sections[k:7Hq2].headline`, starts from the shared draft's value of that field, so it can address items that only the shared draft has.

#### Revision tracking

The shared draft and each changeset track their own revisions of an entry. Read `sys.revision` from the same target you plan to write to: call `GET /entries/{entry}` with that `changeset`, or without a `changeset` for the shared draft.

A patch whose `baseRevision` was written in another view is refused with `conflict`/`revisionMismatch`, even if the number is no newer than the view's own or both views show the same values (for example, right after a direct publish). Two kinds of revision are exempt: a revision created by a publish (which every view may show), and a revision older than `Aronia:Retention:DraftEvents` (90 days), whose view is no longer known.

When `baseRevision` is refused, the error names the changeset or shared draft to read and includes the matching `entries.get` input in `fix`. If an agent has no open per-client changeset yet, `fix` points to `changesets.create` instead: create one changeset for the task (or reuse one you already created), read the entry there, and pass that `changeset` on every subsequent write.

A [plan](/docs/topics/plans) follows the same rule. If it names no changeset, sets `publish: false`, and repeats only what the shared drafts already have, its steps report `unchanged` and no changeset is left behind.

A plan large enough to run as a [run](/docs/ref/authoring-api#long-running-operations) keeps its non-empty changeset and names it in the result.

### Long-running operations

`plans.apply` and `migrations.run` are long-running. A plan with more steps than `Aronia:Plans:DryRunStepLimit` (500 by default) runs as a **run**. The call returns `202 Accepted` with `Location: /api/authoring/v1/runs/{id}`. An interrupted run resumes from its last checkpoint; [Plans](/docs/topics/plans) explains the chunk size. Use `plans.check` to check a plan before applying it without a transaction or run, up to `Aronia:Plans:CheckStepLimit` (50,000 steps by default) and a work budget of 1,000,000 JSON nodes plus 20 times the plan's own nodes for walked and copied values.

Poll `GET /runs/{run}` for its state (`queued`, `running`, `succeeded`, `failed`, `cancelled`), progress, and result. Stop it with `POST /runs/{run}/cancel`. `jobs.run` also returns `202`; poll `jobs.getRun`.

A stored result omits any changeset the caller cannot see, and a stored problem about one keeps only its code, reason, title, and cause without the changeset's ID, title, owner, or time. A run's visibility follows its own changeset (`changeset` in its input, or the one its result names): when unseen, any stored problem keeps only code, reason, title, and cause, and the stored result keeps counts, booleans, codes, and step outcomes without the changeset or its entries' IDs, keys, types, or titles.

### Paging

Paged list endpoints return `{ "items": [ … ], "next": … }`, where `next` is `null` on the last page, except the statistics list endpoints (`statistics.pages`, `statistics.searches`, `statistics.missing`), whose results carry a `cursor` field instead of `next`. To fetch the next page, pass `next` back unchanged with the same query parameters as `cursor`, or as `after` for `changesets.list`, `clients.list`, `connections.list`, `graphql.listDocuments`, and `users.list`. `changesets.diff` pages its entries the same way.

With `awaitingMyReview`, a page may hold fewer than `limit` items, or none: one call looks at no more than 200 changesets. Keep following `next` until it is `null`; an empty page with a `next` is not the end.

`tokens.list` and `runs.list` are unpaged: they accept `limit` (default 50, max 500) and `all` (`all=true` lists everyone's, with `tokens.manage` for `tokens.list` and `audit.read` for `runs.list`) and always return `next: null`. Other list endpoints return no `next`.

`limit` sets the page size up to the maximum in the operation's schema (`100` for `entries.find`, for example). A cursor that was altered or belongs to another query returns `usage`/`badCursor`. `entries.find` cursors from before a title sort key version return `badInput`.

## Field patches

`PATCH /entries/{entry}` (`entries.update`) updates fields of an entry's draft:

```json
{
  "locale": "nb",
  "set": { "heading": "Hei", "sections[k:7Hq2].headline": "Velkommen" },
  "unset": ["summary"],
  "ops": [
    { "op": "insert", "path": "sections", "value": { "type": "hero", "fields": { "headline": "Ny" } }, "after": "7Hq2" },
    { "op": "move", "path": "sections", "key": "Zr4k", "before": "7Hq2" },
    { "op": "remove", "path": "sections", "key": "p0Qe" }
  ],
  "baseRevision": 7
}
```

| Property | Behavior |
| --- | --- |
| `set` | Sets values by path: a top-level field (`heading`), a plain object's field (`seo.title`), a component or plain-object list item by key (`sections[k:7Hq2]`, `links[k:l1]`), or nested fields inside that item (`sections[k:faq].items[k:q1].answer`). Paths reported by a write result or diff can be sent back. |
| `unset` | Restores the listed paths to their default values. |
| `ops` | Applies list item operations in order after `set`: `insert` (appends to the end if `after` and `before` are omitted), `move`, and `remove` by key. A list counts as one field for merging and conflict detection. |
| `locale` | Names the target locale for localized fields (defaults to the site's default locale). Invariant fields in the same patch still write to the invariant part. Writing to a locale the entry does not yet have creates that variant. See [Localization](/docs/topics/localization). |
| `baseRevision` | Revision last read by the caller [from the write target](/docs/ref/authoring-api#write-targets) (also accepted via `If-Match: "7"`). If the draft moved on since, the patch still applies unless a field it touches also changed, in which case it returns `409` `conflict`/`fieldConflict` with both values in `fields`. |
| `restoreTexts` | For a matched-list undo: each other language changed mapped to the version holding its texts, or `null` when none was lost. Only items or objects the undo brings back take values from that version, by key and type; other nodes keep their current values. A dry run's IDs are placeholders. |
| `undoneRevision` | For a matched-list undo: the entry revision of the write being undone. Used with `restoreTexts` so a language added after that write still gets the items back, and a language changed since still warns `textsKept`, even when `baseRevision` is newer. |

For a matched list, the `undo` of a write names each changed language's version in `restoreTexts` and the undone write's revision in `undoneRevision`. Sending it back puts the items, their order, shared values, and every language's texts back in one write and one revision. Only items or objects the undo brings back take values from the named version, and a refusal names the language it is about.

A version of another language of the same entry is `badInput`. A version that is gone, not the entry's, not visible, or unreadable brings the items back without text and warns `textsNotRestored`. Later changes in other languages stay and warn `textsKept`; a language added since the undone write gets the items too. The same undo applies to `components.extract` and `components.inline`.

A renamed field's earlier key names the field when it is an entry type's own top-level field, and the value is saved under its current key. Fields inside objects and components need their current key.

In `set`, rich-text fields accept a document, `{ "$markdown": "…" }`, or `{ "$html": "…" }`, references accept an entry ID, and lists are replaced in full.

> **Warning: replacePart resets omitted fields to defaults**
>
> `PUT /entries/{entry}/parts/{locale}` (`entries.replacePart`) replaces an entire part (`invariant` or a locale). Omitted fields reset to their defaults.

If a field requires a permission the caller lacks and currently holds a non-default value, omitting it fails with `missingPermission`; send the field back as read. Omitted fields inside a nested object follow the rules in [Permissions](/docs/ref/permissions). The request must send the exact current revision [from the write target](/docs/ref/authoring-api#write-targets) or fail with `conflict`/`revisionMismatch`. Changeset operations that take `version` read `If-Match` as the changeset's row version. Approving or publishing a changeset takes the reviewed `contentHash` and returns `conflict`/`contentChanged` if the changeset's content changed since review.

## Idempotency keys

Any write accepts an `Idempotency-Key` header of 1 to 255 printable characters, typically a UUID per request. For 24 hours, retries from the same actor with the same key and input return the stored result with `Aronia-Idempotent-Replay: true` without running the operation again.

> **Warning: A replay does not return a secret shown once**
>
> A secret that is shown once (a new token, preview token or its link, service client or webhook) isn't stored: the replayed result has `null` in its place. If you lost the first answer, revoke or delete what it made and create another; for a service client, you can rotate its secret instead.

The same key with another operation or input returns `409` `conflict`/`idempotencyKeyReused`. For operations that aren't external, a second request with the same key while the first is still running runs the operation itself. It does not wait. When one of the two commits first, the other returns that call's result as a replay if a stored result is available. If no stored result is available, it returns `conflict`/`concurrentChange`. Reads and dry runs ignore the key and claim nothing.

If the input names an entry by path or URL, the key is compared with the input as you sent it. A retry returns the stored result even when the first call took the path away, or another page has taken it since. Naming the entry by its id in one call and by its path in the next counts as two different requests, and the second returns `idempotencyKeyReused`.

An external operation (such as `webhooks.test`) claims its key before it acts, and the same key never acts again once claimed. For an external operation, a second request with the same key while the first is still running, or one whose first call failed or died after claiming the key, returns `409` `conflict`/`concurrentChange` without acting. The answer says the operation may already have acted outside Aronia: check there (at a webhook's receiver, for example) before retrying with a new key.

A call refused before the claim (authorization, validation, bad input, an invalid or spent confirm token, or a missing required token) claims nothing. After the claim, `409` `conflict`/`approvalStale` and a missing target (such as an unknown webhook or delivery) spend the key too, as does a failure, cancellation, or crash; use a new key.

Include an idempotency key when retrying writes, because a `503` `unavailable`/`databaseUnavailable` response (with `Retry-After`) means the connection may have dropped after the write committed.

## Dry runs and confirm tokens

Every write accepts `?dryRun=true` (or `?dryRun`, or the `Aronia-Dry-Run: true` header). A dry run executes the real operation inside a database transaction and rolls it back, returning the exact result without persisting changes. Any value other than `true`, `1`, `false`, or `0` is refused instead of executed.

When an operation changes published content, is destructive or external, or requires confirmation, a dry run returns a **confirm token** in `Aronia-Confirm-Token` along with its expiration in `Aronia-Confirm-Token-Expires` (valid for 10 minutes). Publishing operations recorded in a changeset do not change published content immediately, so they do not issue a token. Repeat the request with the token in `Aronia-Confirm-Token` (or `?confirmToken=`) to execute the previewed change:

- The token is bound to the actor, the operation, and the input. Another call, an expired token, or an unknown token returns `usage`/`badConfirmToken`.
- It is bound to the state the dry run saw. If that state has changed, the call returns `409` `conflict`/`approvalStale` and requires a new dry run.
- It works once. Repeating the confirmed call returns the first call's result with `Aronia-Repeated: true`, and so does a second call with the token made while the first was still running. If the call named an entry by path or URL, repeating it as you sent it works even when the first call took the path away, or another page has taken it since.

### External operations

An operation with effect `external` (such as testing or redelivering a webhook) claims the confirm token and checks the dry run's state before its preparation or handler runs. If it also has an `Idempotency-Key`, it claims both or neither. If the state changed, it returns `409` `conflict`/`approvalStale` without acting and spends the key too.

An external operation whose sending isn't in a preparer is never run again once its handler starts: a failure after it may have sent returns a typed problem saying so. One whose preparer already ran may run its handler again.

A call that fails after the claim leaves the token spent, and the same token never acts again. While another call holds the claim without a stored result, this one returns `409` `conflict`/`concurrentChange` without acting. The answer says the operation may already have acted outside Aronia; check there (for a webhook, at its receiver) before confirming again with a new dry run. When a call fails after it may have sent, its answer says the message was sent or may have been.

### When confirm tokens are required

A call that requires a confirm token without providing one returns `428` `needs_confirmation`/`confirmTokenRequired`.

Every client needs a confirm token to:

- move a published page outside a changeset
- abandon a changeset
- skip an event handler's failing event
- adopt a restored database on a non-production host
- make content more public (`entries.setVisibility`, or a move that widens visibility)
- return an invitation or recovery link in the response instead of emailing it
- `system.reset` in a test environment

On a production host, `environment.adopt` only re-stamps the database. It needs no confirm token there.

Agent clients also need one for every change to published content and every destructive operation, such as `entries.delete`, and for every operation that acts outside Aronia, such as `webhooks.test` and `webhooks.redeliver`.

Publishing operations recorded in a changeset return no token when they publish nothing, except a recorded delete for an agent client and a recorded move that makes pages more public.

Applying a schema plan with destructive steps requires `allowDestructive: true`. Outside `development`, it also requires a person's approval of that plan (`schema.approve`), with the apply call passing its hash (`plan: "sha256:…"`). Without approval it returns `refused`/`approvalRequired`, and with an approval for another plan it returns `conflict`/`approvalStale`. Confirm tokens prevent accidental actions, while scopes, grants, and approvals enforce authorization boundaries.

```sh
curl -X POST "$HOST/api/authoring/v1/entries/$ID/publish?dryRun=true" -H "Authorization: Bearer $TOKEN" -i
curl -X POST "$HOST/api/authoring/v1/entries/$ID/publish" -H "Authorization: Bearer $TOKEN" -H "Aronia-Confirm-Token: $CONFIRM"
```

Where an environment requires a person's approval to publish, publishing an unapproved changeset returns `refused`/`approvalRequired`. Request a review and have a person approve it; see [Review and publish](/docs/tutorial/review-and-publish).

## Problems

Errors are RFC 9457 `application/problem+json`, extended with a stable `code`, a typed `reason`, a `hint`, and, where there is one, a machine-applicable `fix`:

```json
{
  "type": "urn:aronia:problem:validation",
  "title": "The changeset can't be published",
  "status": 422,
  "code": "validation",
  "reason": "invariantNotPublished",
  "detail": "The 'nb' variant of 'Hello' can't go live before the entry's shared fields are published.",
  "hint": "Add the invariant draft to this changeset, or publish it first.",
  "fix": { "operation": "changesets.addEntry", "input": { "changeset": "…", "entry": "…", "parts": ["invariant"], "from": "shared" } },
  "errors": [],
  "traceId": "00-…"
}
```

- `type` is `urn:aronia:problem:` and the code. `reason`, `detail`, `hint`, and `fix` are always present, `null` when they don't apply.
- `fix` names an operation and its input: run it, often after a dry run, to resolve the problem.
- `errors` lists field-level problems, each with a JSON Pointer (`pointer`), a `code`, and a `message`; publishing's also name the `entry`, and a variant's field its `locale`.
- Some problems include extra fields, such as `fields` with both values of a `fieldConflict`.
- `traceId` matches the host's logs and traces.

The [Query API](/docs/ref/query-api), the CLI, and MCP tools use the same codes and reasons. Clients should switch on `code` and `reason`, never on the text. [Problems and reasons](/docs/ref/problems) lists every code, its HTTP status, and every reason with what to do about it.

## Rate limits

When rate limits are enabled (`Aronia:RateLimits:Enabled`, on by default outside `development`), requests are counted per fixed window, which defaults to one minute. Requests with a valid Authoring API token count against their actor (user or token), and also against their client when the token names one. All other requests count against their network (an IPv4 address or IPv6 `/64`) and its wider prefix. The defaults are 1,200 requests per actor, 12,000 per client, and 300 per network per window.

Responses include the active limits using the IETF draft's structured fields:

```http
RateLimit-Policy: "authoring.actor";q=1200;w=60
RateLimit: "authoring.actor";r=1187;t=42
```

Once a limit is exceeded, the API returns `429` `rate_limited`/`tooManyRequests` with `Retry-After` in seconds. [Configuration](/docs/ref/configuration) lists the settings under `Aronia:RateLimits`, including networks to exempt.

## Operations

Every operation in the built-in catalog is listed below with its HTTP method and path under `/api/authoring/v1` and required scope. Call `GET /operations/{name}` for its input and result schemas.

### Entries

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `POST /entries` | `entries.create` | `content:write` | Create an entry, with optional initial field values in its draft. For a keyed singleton, the key field's rules are checked on create (`validation`/`fieldInvalid` on `/fields/{key}`) rather than waiting for publish. |
| `GET /entries` | `entries.find` | `content:read` | Find entries, drafts included, by type, site, words in the title or searchable text (`q`), status, locale, editor, or media type, right under a page (`parent`) or anywhere under up to 50 pages (`within`), with \`publishUntilFailed=true |
| `GET /entries/search` | `entries.search` | `content:read` | Full-text search over the shared drafts or a changeset. Entries with the words in their title come first, marked `inTitle`. |
| `GET /entries/{entry}` | `entries.get` | `content:read` | Read an entry in a locale: the invariant part and the locale's variant, with references (and conflict markers' values) as stubs; write results' `draft.conflicts` carry the same stubs. A checkpoint of a changeset the caller doesn't see answers as an unknown version. |
| `POST /entries/get-many` | `entries.getMany` | `content:read` | Read up to 100 entries by id, each in every locale it has, from the shared draft. Each is like `entries.get`, but references name only the target's id and type, and leases, conflicts, and rights are left out. Unreadable ids are left out; those the answer had no room for are in `rest`. |
| `PATCH /entries/{entry}` | `entries.update` | `content:write` | Change fields of a draft with a [field patch](/docs/ref/authoring-api#field-patches). |
| `PUT /entries/{entry}/parts/{locale}` | `entries.replacePart` | `content:write` | Replace an entire draft part. |
| `POST /entries/{entry}/locales` | `entries.addLocale` | `content:write` | Add a variant in another locale, empty or copied from one. A copy leaves out fields the caller can't set, with a `fieldNotCopied` warning. |
| `POST /entries/{entry}/align-list` | `entries.alignList` | `content:write` | Give one localized component list the same items in every language, in drafts: `field`, and `from` for the language whose items and order come first. `checkpoints` in the result names a saved version of each changed language. See [Matching a list in use](/docs/topics/schema-migrations#matching-a-list-in-use). |
| `POST /entries/approvers` | `entries.approvers` | `content:write` | Who could approve these entries' unpublished edits: up to three `names`, the `count` of people besides you, and whether `you` can. `null` when there is nothing to approve. |
| `POST /entries/{entry}/validate` | `entries.validate` | `content:read` | Validate what publishing the entry's shared drafts would put on the site, without publishing. `locales` and `invariant` choose the first entry's parts, as in `entries.publish`; `with` names up to 100 more entries to judge together, each with all its pending parts. It doesn't say who may publish. |
| `POST /entries/{entry}/publish` | `entries.publish` | `content:publish` | Publish an entry's shared drafts: the invariant part and every variant with unpublished changes, unless narrowed. `locales` picks variants (`[]`: the invariant part alone), `invariant: false` leaves out the invariant draft. `with` adds other entries in the same transaction. `publishUntil` sets an end time on the chosen `locales` or on `publishUntilLocales` (`[]`: the whole entry). |
| `POST /entries/{entry}/publish-until` | `entries.setPublishUntil` | `content:publish` | Set when an entry, or chosen locales, stops being published, or cancel it with `publishUntil: null`. Recorded in a changeset as a `publishUntil` change, or applied now through publishing. |
| `POST /entries/{entry}/unpublish` | `entries.unpublish` | `content:publish` | Unpublish an entry, or some of its variants. |
| `POST /entries/{entry}/move` | `entries.move` | `content:publish` | Move a tree page to another parent or among its siblings. |
| `POST /entries/{entry}/delete` | `entries.delete` | `content:delete` | Delete an entry: unpublish every part and mark it deleted. |
| `POST /entries/{entry}/restore` | `entries.restore` | `content:delete` | Restore a deleted entry with its drafts, unpublished. |
| `POST /entries/{entry}/duplicate` | `entries.duplicate` | `content:write` | Copy an entry into a new draft entry. |
| `POST /entries/{entry}/visibility` | `entries.setVisibility` | `content:write` | Set who can read an entry on the Query API. |
| `GET /entries/{entry}/references` | `entries.whereUsed` | `content:read` | List references to an entry, or from it. |
| `GET /entries/{entry}/diff` | `entries.diff` | `content:read` | Compare two states of an entry, field by field. |
| `GET /entries/{entry}/events` | `entries.events` | `content:read` | An entry's events, newest first. Events of changesets the caller doesn't see are left out. |
| `GET /entries/{entry}/versions` | `entries.versions` | `content:read` | List an entry's published versions and checkpoints. `together` returns one item for each save or publish. Checkpoints of changesets the caller doesn't see are left out. |
| `GET /entries/{entry}/versions/{version}` | `entries.getVersion` | `content:read` | Read one version. A checkpoint of a changeset the caller doesn't see answers as an unknown version. |
| `POST /entries/{entry}/versions/{version}/restore` | `entries.restoreVersion` | `content:write` | Restore an earlier version into a draft. `with` names a second version to restore in the same write. A checkpoint of a changeset the caller doesn't see answers as an unknown version. |
| `GET /singletons/{type}` | `entries.singleton` | `content:read` | Read a site's singleton of a type, or of a type and key. |

### Drafts and components

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `GET /entries/{entry}/drafts` | `drafts.list` | `content:read` | List an entry's drafts in every layer, and the changes unfinished changesets record about it without a draft (`changes`). Each change has `changeset`, `locale` (`null` for the whole entry) and `kind`: `move`, `unpublish`, `delete`, `restore`, `visibility` or `publishUntil`. |
| `POST /entries/{entry}/drafts/discard` | `drafts.discard` | `content:write` | Throw away a draft in a layer, keeping a checkpoint of it. |
| `POST /entries/{entry}/checkpoints` | `drafts.checkpoint` | `content:write` | Save a checkpoint of a draft. With `set`, the copy has those values and the draft stays as it is. |
| `POST /entries/{entry}/conflicts` | `drafts.resolveConflicts` | `content:write` | Resolve conflict markers: keep yours, take theirs, or set a value. |
| `POST /entries/{entry}/leases` | `drafts.lease` | `content:write` | Take or renew the caller's edit lease on a variant and its invariant part, or on one top-level `field` ([field claim](/docs/editor-guide/together#field-claims)), in a layer: `changeset`, `target: "shared"`, or the default. The same person's tabs and sessions share it. |
| `POST /entries/{entry}/leases/release` | `drafts.releaseLease` | `content:write` | Give up the caller's edit lease or `field` claim. Returns `entry`, `locale`, `changeset`, `field`, and `released`; `released` is `false` when someone else holds it or the caller's own lease has already lapsed. |
| `POST /entries/{entry}/components/{key}/extract` | `components.extract` | `content:write` | Turn an embedded component into a shared one. |
| `POST /entries/{entry}/components/{key}/inline` | `components.inline` | `content:write` | Replace a shared component with an embedded copy. |

### Presence and live stream

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `GET /live` | `live.stream` | `content:read` | The admin's live feed, as server-sent events when the request accepts `text/event-stream` (otherwise the JSON result `{ "since": … }`). `since` or `Last-Event-ID` resumes from a cursor; without it the stream starts now. Events are `ready`, `change`, `presence`, `claim`, `reset`, and `expired`. The CLI refuses it with `usage`/`notSupported`. |
| `GET /presence` | `presence.list` | `content:read` | Who has an entry open in an editing form, and which agents wrote to it in the last minute, where the caller may read (`entry`, `changeset`). At most 500 `items`, with `more`. Each item has `entry`, `locale`, `changeset`, `actor`, `agent`, `name`, `since`, and `expiresAt`. |
| `POST /entries/{entry}/presence` | `presence.report` | `content:write` | Report that the caller has an entry open in an editing form (`locale`, `changeset`, or `target: "shared"`). Returns `entry`, `locale`, `changeset`, `expiresAt`, and `reportAfter` in seconds. Agents are refused (`refused`/`agentNotAllowed`). |
| `POST /entries/{entry}/presence/leave` | `presence.leave` | `content:write` | Remove the caller's presence in a layer (`locale`, `changeset`, or `target: "shared"`). Returns `entry`, `locale`, `changeset`, and `left`. Agents are refused. |

#### Live stream events

| Event | `id` | `data` | Meaning |
| --- | --- | --- | --- |
| `ready` | The stream's starting cursor | `{ "changed": false }` | The stream is open. With `since` or `Last-Event-ID`, `changed` is `true` when the log moved since that cursor. |
| `change` | The event cursor | `{ "id", "type", "entry", "locale", "fields", "actor", "changeset", "at" }` | Something changed. `id` is the event's id and `fields` names the changed top-level fields. A hint carries no content. |
| `presence` | — | `{ "entry", "locale", "changeset", "field": null }` | Someone's presence started or ended. |
| `claim` | — | `{ "entry", "locale", "changeset", "field": "title" or null }` | A field claim or whole-part lease started or ended. `field` is `null` for a whole part. |
| `reset` | — | `{}` | The cursor was invalid or ahead of the log, or the stream fell more than 500 events behind. Read everything again. |
| `expired` | — | `{ "reason": "…" }` | The actor no longer passes the check. The stream ends. |

- The stream sends `retry: 3000`, an `id` on `ready` and each `change`, and a `: keep-alive` comment after 15 seconds with nothing else to send. It checks the actor again every 30 seconds and ends with `expired` when the token or permissions stop.
- Hints are filtered by readable sites and changesets. Entry, changeset, draft, presence, and claim hints need content access; other hints need the `admin` scope and `audit.read`. Entry and changeset hints follow the same rules as `entries.events`.
- Presence reports every 15 seconds and lapses 45 seconds after the last report; an agent's successful write shows it for 60 seconds, for up to the first 50 entries an operation writes. Presence writes no events. The operations refuse with `refused`/`liveOff` when `Aronia:Live:Enabled` is `false`.
- At most `Aronia:Live:StreamsPerToken` (4) live streams may be open per token, `Aronia:Live:StreamsPerPerson` (20) per person and `Aronia:Live:Streams` (200) per replica; past that the host returns `rate_limited`/`tooManyStreams`.
- A cursor (`since` or `Last-Event-ID`) is at most 100 characters. A change hint lists at most 100 changed field names. A reader whose queue fills (256 messages) gets `reset` instead of the backlog, and reads everything again.

#### Edit leases and field claims

- Edit leases and field claims remain active while unexpired and while their layer accepts writes (the shared draft, or an open, in-review, or approved changeset). Writing under someone else's lease returns a `leasedBy` warning naming the holder, or fails with `refused`/`draftLeased` when `Aronia:Leases:Blocking` is `true` (including on dry runs).
- A write triggers a claim warning only when it modifies the claimed field. `entries.replacePart` and component list moves check every claim on the part.
- Publishing, unpublishing, deleting, restoring, moving, checkpoints, schema actions, entries created in the same operation, environment sync, and Aronia's own writes skip lease checks.
- Calling `drafts.lease` with `field` acquires a field claim; omitting `field` acquires a whole-part lease. Agent leases default to the agent's target layer, while `drafts.releaseLease` never creates a changeset. Pass `takeOver: true` to displace conflicting leases and emit `draft.leaseTakenOver` for each displaced holder. When someone else holds a conflicting lease, `drafts.lease` returns `held: false` rather than failing. `drafts.releaseLease` releases only the caller's own active lease or claim.
- `drafts.lease` returns `entry`, `locale`, `changeset`, `field`, `held`, `lease`, `others`, `takenOver` (`true` if the caller was displaced), and `renewAfter` (seconds). `drafts.releaseLease` returns `entry`, `locale`, `changeset`, `field`, and `released` (`false` if another actor holds it or the caller's lease already expired).
- Each `lease` object (and each item in `others`) contains `locale`, `layer`, `field` (`null` for a whole-part lease), `actor`, `name`, `since`, and `expiresAt`.

### Changesets

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `POST /changesets` | `changesets.create` | `content:write` | Create a named changeset. |
| `GET /changesets` | `changesets.list` | `content:read` | List changesets by state, kind, owner, author, `authorClient` (`aronia-assistant` for the assistant), `awaitingMyReview` (at most 200 looked at per call; see [Paging](/docs/ref/authoring-api#paging)), or `site` (matching drafts, structural changes, or entry versions). Each item has affected `sites` (`[]` for shared entries only). Site-limited grants omit changesets in unreadable sites before paging. |
| `GET /changesets/{changeset}` | `changesets.get` | `content:read` | Read a changeset's state, version, content hash, `mayRename` (boolean for an actor with any limited grant while open for writes; `null` otherwise), entries, and `sites`. `review.approvers` says who can approve while it is open or in review, to someone who may ask for a review. Returns `not_found`/`changeset` if all entries belong to unreadable sites. |
| `PATCH /changesets/{changeset}` | `changesets.update` | `content:write` | Edit a changeset's title or description. Requires the owner or `content:write` in one of its sites. A visible changeset the caller cannot rename returns `refused`/`missingPermission`. |
| `GET /changesets/{changeset}/diff` | `changesets.diff` | `content:read` | What publishing the changeset would change. After a review, `since` in the answer names it, and each entry's `since` says what changed in it after that. |
| `GET /changesets/{changeset}/compare` | `changesets.compare` | `content:read` | Compare data for an open or published changeset, paged like `changesets.diff`. Returns each entry's `kind`, parts, `changedAgain`, `beforeMissing`, and page path; published changesets also return `publishedBy` and publish timestamp. Abandoned changesets return `conflict`/`changesetNotOpen`. |
| `POST /changesets/{changeset}/entries` | `changesets.addEntry` | `content:write` | Fork an entry's parts into the changeset. `move` takes them out of the shared draft. |
| `POST /changesets/{changeset}/entries/{entry}/remove` | `changesets.removeEntry` | `content:write` | Remove an entry's drafts from the changeset; an entry created in it is removed entirely. `move` puts the drafts in the shared draft instead of discarding them. |
| `POST /changesets/{changeset}/validate` | `changesets.validate` | `content:read` | Validate the changeset's projected published state in phases (entries, routes, scheduled changesets). Returns `valid`, `problem` (the first problem), `problems` (up to 100 `{ entry, problem }` items), `problemCount`, and `contentHash`. |
| `POST /changesets/{changeset}/request-review` | `changesets.requestReview` | `content:write` | Ask for a review. |
| `POST /changesets/{changeset}/approve` | `changesets.approve` | `content:publish` | Approve the changeset as it is. Requires a human session on the host's pages with read access to every site the changeset touches. |
| `POST /changesets/{changeset}/reject` | `changesets.reject` | `content:publish` | Send a changeset under review back to open, with a comment. `contentHash` is the content you reviewed. |
| `POST /changesets/{changeset}/publish` | `changesets.publish` | `content:publish` | Publish the changeset atomically. |
| `POST /changesets/{changeset}/schedule` | `changesets.schedule` | `content:publish` | Schedule the changeset to publish at `publishAt`. |
| `POST /changesets/{changeset}/update-scheduled` | `changesets.updateScheduled` | `content:publish` | Take newer shared drafts into a scheduled changeset and schedule it for the same time. Needs `content.write` too. Where approval is required, it moves to `in_review` and keeps the time as `wantedPublishAt`. |
| `POST /changesets/{changeset}/unschedule` | `changesets.unschedule` | `content:publish` | Take a scheduled or failed changeset off the schedule: back to approved if its approval still counts, otherwise to open. |
| `POST /changesets/{changeset}/abandon` | `changesets.abandon` | `content:write` | Abandon a changeset: discard its drafts and remove the entries created in it. |

In `changesets.compare`, each entry includes `kind` (`changed`, `created`, `deleted`, `unpublished`, or `moved`), parts (`before`, `after`, and `current` version IDs, or draft `revision` when open), `changedAgain` (who republished a part since, and when), `beforeMissing` (replaced version is not in this database), and page (`path`, plus `previousPath` after a move).

`changesets.validate` returns every problem from the first failing validation phase instead of stopping at the first error. Each item in `problems` pairs the problem with its `entry` (or `null`); the list is capped at 100 items, while `problemCount` holds the total.

Within an entry, all field problems are returned together, and route problems are collected across all pages and redirects. A path that can't be planned at all and the moves check after the route checks still stop that phase at the first, and the scheduled-changeset phase reports the first scheduled changeset the change would break, as publishing does. Personal data is withheld from every problem.

Dry runs that publish or schedule, `entries.validate`, and `changesets.validate` also warn with `pictureWithoutText` when a part going live shows a new picture that is not marked `decorative`, has no `alt` in that locale, and has no text of its own beside it, such as `heroAlt` for `hero`. The warning has the `entry`, the `path` of the reference, the `locales`, and the picture as `target`. It never refuses anything, and a real publish doesn't repeat it.

`changesets.publish` (including dry runs) still fails on the first problem. For multi-entry changesets, the error hint points to `changesets.validate`. In the CLI, `dotnet aronia cs validate` prints one line per problem with the entry's ID and type, plus the total count when truncated at 100.

### Schema, plans, and sites

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `GET /schema` | `schema.get` | `content:read` | Read the schema manifest, and whether this database has applied it. |
| `GET /schema/plan` | `schema.plan` | `content:read` | The steps applying the code's manifest would take. A site's removal names the scheduled changesets the caller sees, counts the unseen ones without naming them, and leaves unseen changesets out of `removal.changesets`. |
| `POST /schema/plan/approve` | `schema.approve` | `schema:apply` | Approve the schema plan as it is; only a person. |
| `POST /schema/apply` | `schema.apply` | `schema:apply` | Apply the schema plan. |
| `POST /plans/apply` | `plans.apply` | `content:write` | Apply a [plan](/docs/topics/plans) into one changeset and publish if requested. Each step has `index`, `action`, `entry`, `outcome`, and when known `type`, `key` and `title`. Non-publishing plans warn on incomplete entries; unnamed entries in a target changeset warn `unnamedEntries`; conflicting `$asset` values for one file warn `assetValueConflict` (last wins). An unreadable `changeset.id` returns `not_found`/`changeset`. |
| `POST /plans/check` | `plans.check` | `content:read` | Check a [plan](/docs/topics/plans) without applying it. With `empty: true`, check it as if there were no entries (what `aronia reset` does before deleting anything). Writes nothing, takes no locks, emits no events, and returns `valid`, `problems`, `warnings`, `notChecked`, `unresolvedKeys`, and `unresolvedKeyCount`. |
| `POST /migrations/{migration}/run` | `migrations.run` | `content:write` | Run a registered content migration. When already applied, `alreadyApplied` names its changeset only if the caller can see it. |
| `GET /runs` | `runs.list` | `content:read` | List the caller's runs. Stored results and problems follow changeset visibility: an unseen changeset omits changeset and entry details and reduces problems to code, reason, title, and cause. |
| `GET /runs/{run}` | `runs.get` | `content:read` | Read a run's state, progress, and result, with the same changeset visibility limits as `runs.list`. |
| `POST /runs/{run}/cancel` | `runs.cancel` | `content:read` | Ask one of your runs to stop after its current chunk, with the same changeset visibility limits as `runs.list`. |
| `GET /sites` | `sites.list` | `content:read` | List sites served by the host that the caller's grants reach (`limited: true` when some are left out), including labels, locales, URL strategy, origins, aliases, and preview templates. |
| `GET /sites/{site}/tree` | `sites.tree` | `content:read` | A site's page tree as the shared drafts or a changeset have it. |
| `GET /redirects` | `redirects.list` | `content:read` | List a site's redirects: those people made, and those that moved pages left. |
| `GET /redirects/check` | `redirects.check` | `content:read` | Check where an address leads on the published site, one redirect at a time. |
| `POST /preview-tokens` | `preview.createToken` | `content:read` | Create a preview token (`arp_`) for the Query API, returning `url` (omitted if the site has no preview address). Accepts `changesets` (optionally with `shared`), `published: true`, or `versions: { changeset, side }`. |

`plans.check` returns up to 100 `problems` with `step`, `path`, `code`, `reason`, `message`, and `publishOnly` (with `problemCount` as the total), `warnings` and `warningCount` for publishing-only findings when `publish: false` and advisory warnings that never make the plan invalid (such as `assetValueConflict`, with `publishOnly: false` and its code in `code` and `reason`), `notChecked`, and up to 100 `unresolvedKeys` (with `unresolvedKeyCount` as the total) for keys no step defines. It has no transaction or low dry-run limit, supporting up to `Aronia:Plans:CheckStepLimit` (50,000 steps by default) and a work budget of 1,000,000 JSON nodes plus 20 times the plan's own nodes.

With `empty: true`, stored content is ignored: stored entries, changesets, changes and drafts are not read, every key and id must come from the plan itself, and `notChecked` is shorter (it still lists routes and tree placement, uniqueness between the plan's own entries, permissions, approvals, blobs and runs).

Each item from `sites.list` includes `id`, `label` (from `[Display]`), `labels` (translations), locales, `defaultLocale`, URL strategy, and environment settings (`origin`, `aliases`, `indexable`, `origins`, `localeAliases`, and `preview` with `{token}`, or `null` without one). `previews` lists every locale that has a preview template, repeating the site's single template on non-`HostPerLocale` sites.

In `preview.createToken`, `changesets`, `published: true` (currently published content), and `versions: { changeset, side }` (a published changeset's version overlay, with `side` set to `before` or `after`) are mutually exclusive (`usage`/`badInput` if combined). Optional `language` (`en` or `nb`) selects the language of the preview's field hints; without it, the creator's stored language applies, else the model's own.

### Uploads

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `POST /uploads` | `uploads.create` | `content:write` | Upload a file as `multipart/form-data`, one part named `file`. |
| `GET /uploads/{sha256}` | `uploads.get` | `content:read` | Read an uploaded blob's metadata by its SHA-256. |
| `GET /uploads/{sha256}/file` | `uploads.file` | `content:read` | An uploaded file, or an image transform within the unsigned policy. |
| `GET /uploads/{sha256}/link` | `uploads.link` | `content:read` | A short-lived signed address for one uploaded file, usable without a bearer token. Returns `{ url, expiresAt }`. |

`uploads.link` needs the `content:read` scope and the `content.read` permission. Its `url` is `/api/authoring/v1/uploads/{sha256}/content?access=…`, usable without a bearer token with `GET` and `HEAD`, including `Range` (`206`, `416`, `If-Range`), until the end of the hour after it was made (at most two hours). Missing, altered, or expired access is `403` `refused`/`signatureRequired`, and an unknown blob is `404` `not_found`/`blob`. Transform parameters are ignored. The content endpoint is rate-limited under the Query policy. Signing out does not end an address already given.

### Access, tokens, and users

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `GET /access` | `access.mine` | `content:read` | Return the caller's scopes and effective permissions. Each type's `create` says where the caller may make one: `anywhere`, or `under` the listed pages. `changeset` answers for that changeset's view. |
| `GET /roles` | `roles.list` | `content:read` | List the built-in and configured roles. |
| `POST /tokens` | `tokens.create` | `content:read` | Create a personal access, service, or read token. |
| `GET /tokens` | `tokens.list` | `content:read` | List the caller's tokens. |
| `POST /tokens/{token}/revoke` | `tokens.revoke` | `content:read` | Revoke a token. |
| `GET /connections` | `connections.list` | `content:read` | List the user's connected apps (MCP hosts, the CLI). |
| `POST /connections/{connection}/revoke` | `connections.revoke` | `content:read` | Revoke a connection and its tokens. |
| `POST /clients` | `clients.create` | `admin` | Register a service client for client credentials. |
| `GET /clients` | `clients.list` | `admin` | List the registered OAuth clients. |
| `POST /clients/{client}/rotate-secret` | `clients.rotateSecret` | `admin` | Give a service client a new secret. |
| `POST /clients/{client}/delete` | `clients.delete` | `admin` | Remove a registered client. |
| `GET /passkeys` | `passkeys.list` | `content:read` | List the user's passkeys and other sign-in methods. |
| `POST /passkeys/options` | `passkeys.beginRegistration` | `content:read` | Start registering a passkey; only a person. |
| `POST /passkeys` | `passkeys.register` | `content:read` | Finish registering a passkey. |
| `POST /passkeys/{passkey}/delete` | `passkeys.delete` | `content:read` | Remove one of the user's passkeys. |
| `PUT /users/me/preferences` | `users.setPreferences` | `content:read` | Set the user's preferences, such as language. |
| `POST /users` | `users.invite` | `admin` | Invite someone by email. |
| `GET /users` | `users.list` | `admin` | List the users. |
| `GET /users/{user}` | `users.get` | `admin` | Read a user. |
| `PUT /users/{user}/roles` | `users.setRoles` | `admin` | Set the roles assigned to a user. |
| `POST /users/{user}/disable` | `users.disable` | `admin` | Disable a user and revoke their tokens. |
| `POST /users/{user}/enable` | `users.enable` | `admin` | Enable a disabled user. |
| `POST /users/{user}/recover` | `users.recover` | `admin` | Make a recovery link for a user who can't sign in. |
| `POST /users/{user}/invitation/revoke` | `users.revokeInvitation` | `admin` | Revoke a pending invitation. |
| `POST /users/{user}/delete` | `users.delete` | `admin` | Delete a user and everything that signs them in. |

### Webhooks, events, handlers, and jobs

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `POST /webhooks` | `webhooks.create` | `admin` | Register a [webhook](/docs/topics/webhooks). |
| `GET /webhooks` | `webhooks.list` | `admin` | List the webhooks, from the API and from configuration. |
| `GET /webhooks/{webhook}` | `webhooks.get` | `admin` | Read a webhook. |
| `PATCH /webhooks/{webhook}` | `webhooks.update` | `admin` | Change a webhook, or enable it again. |
| `POST /webhooks/{webhook}/delete` | `webhooks.delete` | `admin` | Remove a webhook and its deliveries. |
| `POST /webhooks/{webhook}/test` | `webhooks.test` | `admin` | Send a signed `webhook.test` message now. |
| `GET /webhooks/{webhook}/deliveries` | `webhooks.deliveries` | `admin` | List a webhook's deliveries. |
| `POST /webhooks/deliveries/{delivery}/redeliver` | `webhooks.redeliver` | `admin` | Send a delivery again with the same message ID. |
| `GET /events` | `events.list` | `admin` | The event log, newest first, paged. Filter by `type` (exact name, `prefix.*`, or `*`), `actor` (id or `me`), `client`, `entry`, `changeset`, or `since` a time. Needs `audit.read`. A site-limited reader gets unseen changesets and entries of other sites left out before paging. |
| `GET /events/types` | `events.types` | `admin` | List every event type. Needs only the `admin` scope: names, labels and retention classes are documentation. |
| `GET /handlers` | `handlers.list` | `admin` | List the [event handlers](/docs/topics/event-handlers) with their events, kinds, filters, cursors, and lag. |
| `GET /handlers/failures` | `handlers.failures` | `admin` | List the events handlers failed on. |
| `POST /handlers/{handler}/replay` | `handlers.replay` | `admin` | Replay a handler's parked events. |
| `POST /handlers/{handler}/skip` | `handlers.skip` | `admin` | Move a handler past the event it is failing on. |
| `POST /handlers/{handler}/forget` | `handlers.forget` | `admin` | Remove the cursor and parked events of a handler no longer declared. |
| `GET /jobs` | `jobs.list` | `admin` | List the declared jobs. |
| `GET /jobs/{job}` | `jobs.get` | `admin` | Read a job with its recent runs. |
| `POST /jobs/{job}/run` | `jobs.run` | `admin` | Queue a run of a job now. |
| `GET /jobs/runs/{run}` | `jobs.getRun` | `admin` | Read a job run. |
| `GET /graphql/documents` | `graphql.listDocuments` | `admin` | List the trusted [GraphQL](/docs/ref/graphql) documents. |
| `POST /graphql/documents` | `graphql.registerDocuments` | `admin` | Register trusted GraphQL documents. |

### Sync and the environment

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `GET /sync/changes` | `sync.changes` | `content:read` | This environment's change feed, for [sync](/docs/topics/sync). |
| `GET /sync/sources` | `sync.sources` | `content:read` | The environments this one has synced from. A pending changeset the caller doesn't see is left out. |
| `POST /sync/pull` | `sync.pull` | `content:publish` | Pull the next page of content from a configured source environment. A waiting unseen changeset returns `conflict`/`syncChangesetWaiting` without contacting the source or writing; an ended one is settled as bookkeeping and the pull continues. |
| `POST /sync/push` | `sync.push` | `content:write` | Receive a page of another environment's change feed into a sync changeset. A waiting unseen changeset returns `conflict`/`syncChangesetWaiting` on a page or finish with nothing written; an ended one is settled as bookkeeping and the push continues. |
| `POST /sync/files` | `sync.fetchFiles` | `content:write` | Fetch the next page of files that still fall through to a sync source and are still used by their asset (`source`, `after`, `limit` 1 to 100, default 20). |
| `GET /system/has-entries` | `system.hasEntries` | `content:write` | Whether the database has any entry, whatever the caller's rights: deleted entries, drafts, entries created in a changeset and entries of other sites included. `dotnet aronia dev` and `dotnet aronia seed --if-empty` read it. |
| `GET /status` | `system.status` | `content:read` | Returns the host's health, as `aronia doctor` reads it. Includes storage findings in `storage` (on SQLite: backups, file size, and disk space) and, in `redirects`, up to 50 published manual redirects of sites the actor may read whose `from` path contains a query or fragment, with `redirectsTruncated` when there are more. |
| `POST /environment/adopt` | `environment.adopt` | `admin` | Make a database restored from another environment this one's. |
| `POST /system/reset` | `system.reset` | `admin` | Delete all content, keeping the schema, sites, users, and tokens. |

In `sync.fetchFiles`, each file's `outcome` is `fetched`, `present` (already here), `wouldFetch` (dry run), `removed` (nothing used it anymore by the time it arrived), or `failed` with a `reason` (`missing`, `mismatch`, `refused`, `unreachable`, `unknownSource`). `left` counts files that still fall through from every source. Call it with `after` set to `next` until `more` is `false`. An unknown `source` returns `not_found`/`syncSource`, and a restored database on a non-production host returns `unavailable`/`restoredDatabase`. A production host still fetches files from a restored database.

### Statistics

Available when [`Aronia.Statistics`](/docs/how-to/statistics) is registered; otherwise these endpoints return `404`. Each requires `statistics.read` and `content.read`, and is tagged `x-aronia-module: "statistics"` in the OpenAPI document.

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `GET /statistics/findings` | `statistics.findings` | `content:read` | Actionable findings from the last 28 days, highest priority first (`limit` 1 to 20). `limited` is `true` when the caller's grant excludes site-wide findings. |
| `POST /statistics/findings/dismiss` | `statistics.dismiss` | `content:write` | Dismiss a finding for the site until its count doubles or 90 days pass. Pass `undo: true` to restore it. |
| `GET /statistics/site` | `statistics.site` | `content:read` | Daily views, entrances, and AI bot fetches for a site, plus `collecting` status showing active collectors and their last activity. |
| `GET /statistics/entries/{entry}` | `statistics.entry` | `content:read` | Views, publishes, bot fetches, and referring searches for one entry. Historical counts remain after unpublishing or soft-deleting. |
| `GET /statistics/pages` | `statistics.pages` | `content:read` | Published pages sorted by `views` or `fetches` (`sort`), optionally filtered by `filter`: `rising`, `falling`, `changedSinceAiSearch`, `neverFetchedByAiSearch`, `notUpdated`, or `readLess` (views down by 20% or more and AI fetches down by at most 5% against the prior period; not available with `days: 90`). |
| `GET /statistics/searches` | `statistics.searches` | `content:read` | Site search terms with result counts, clicks, and clicked entries. `filter`: `withoutResults` or `fewClicks`. |
| `GET /statistics/missing` | `statistics.missing` | `content:read` | 404 URLs requested by `people` or `bots` (`by`). URLs that now resolve are omitted unless `includeResolved` is `true`. |
| `GET /statistics/referrers` | `statistics.referrers` | `content:read` | Entrances grouped by source category and referring hostname. |
| `GET /statistics/bots` | `statistics.bots` | `content:read` | Bot fetches grouped by purpose and reported bot name. |

All endpoints except `statistics.findings` and `statistics.dismiss` accept `days`: `7`, `28` (default), or `90`, including today in UTC. Omit `site` on single-site hosts. `change` expresses the daily average change against the prior period as a fraction (`0.12` \= +12%), or `null` when no full prior period exists.

`POST /statistics/collect` accepts count batches from front-end servers. It is not a catalog operation and is omitted from the OpenAPI document; the front-end adapters call it automatically.

### Forms

Available when [`Aronia.Forms`](/docs/how-to/contact-form) is registered; otherwise these endpoints return `404`. Agents can run `forms.list` only. All other operations require `forms.readSubmissions`.

| Method and path | Operation | Scope | Purpose |
| --- | --- | --- | --- |
| `GET /forms` | `forms.list` | `content:read` | Lists forms with total, unhandled, and spam counts. `access` indicates what the caller can open (`none`, `locales`, or `whole`). Deleted forms remain listed while they have submissions. |
| `GET /forms/{form}/submissions` | `forms.listSubmissions` | `forms:read` | Lists a form's submissions newest first with a preview of the first answers. Filter by `spam` and `handled`. `limit` is 1 to 100 (default 20). |
| `GET /forms/{form}/submissions/{submission}` | `forms.getSubmission` | `forms:read` | Returns one submission with all answers and the field labels at submission time. |
| `GET /forms/{form}/submissions/export` | `forms.exportSubmissions` | `forms:read` | Exports submissions as CSV. Filter by `spam`. |
| `POST /forms/{form}/submissions/handled` | `forms.setHandled` | `forms:read` | Marks up to 1,000 submissions as handled (or unhandled with `handled: false`). |
| `POST /forms/{form}/submissions/spam` | `forms.setSpam` | `forms:read` | Marks up to 1,000 submissions as spam (or not spam with `spam: false`). |
| `POST /forms/{form}/submissions/delete` | `forms.deleteSubmissions` | `forms:read` | Permanently deletes up to 1,000 submissions. Dry runs return a confirm token used by the admin and CLI. |
| `GET /forms/{form}/recipients` | `forms.getRecipients` | `forms:read` | Lists email recipients for the form. |
| `PUT /forms/{form}/recipients` | `forms.setRecipients` | `forms:read` | Replaces recipients (up to 50). Passing `expected` returns `conflict` if the list changed since you read it. |

Callers restricted to specific languages cannot export submissions or view and edit recipients.

`POST /forms/submit` accepts visitor submissions forwarded from a site server using a service token with the `forms:submit` scope. It is not a catalog operation; `Aronia.Forms.Razor` calls it from site-only hosts.

Source: https://getaronia.com/docs/ref/authoring-api
