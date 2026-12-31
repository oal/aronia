# 06 API

There are three HTTP surfaces and one definition of operations behind them.

| Surface | Base path | Who | Sees |
|---|---|---|---|
| **Query API** | `/api/query/v1` (REST; under `/__aronia` too in a host that renders a site with Razor, and only there in a [site-only host](02-architecture.md#site-only-hosts-m19)), `/api/query/v1/graphql` (from v1) | Websites, apps, static builds | Published content (or a preview overlay with a preview token). Read-only. |
| **Authoring API** | `/api/authoring/v1` | CLI, MCP, the admin, CI, integrations | Everything the actor may see, drafts included |
| **Auth** | `/oauth/*`, `/.well-known/*` | All clients | – |

The MCP endpoint (`/mcp`) is a projection of the Authoring API ([08 Agents](08-agents.md#mcp-server)).

## The operation catalog

[ADR 0008](../adr/0008-operation-catalog.md). Every management action is defined once, in C#, as an operation:

```csharp
[Operation("entries.update",
    Effect = Effect.Write, Scope = "content:write",
    Summary = "Change fields of an entry's draft: the shared draft, or a changeset's.")]
public sealed record UpdateEntry(
    EntryRef Entry,
    string? Locale,
    FieldPatch Patch,
    WriteTarget? Target = null,          // a changeset, or Shared; null lets the policy choose
    long? BaseRevision = null) : IOperation<EntryWriteResult>;

internal sealed class UpdateEntryHandler(IContentStore store, IPolicy policy) : IOperationHandler<UpdateEntry, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(UpdateEntry op, OperationContext ctx) { /* … */ }
}
```

The metadata is machine-readable:

- `Effect`: `Read`, `Write`, `Publish`, `Destructive` or `External`;
- the required scope;
- `Idempotent`;
- whether it can be dry-run (every write can);
- whether agents may run it (`NoAgents`, for operations only people and the site's own code may run; [08](08-agents.md#tools));
- examples;
- the error reasons it can return.

The **operation executor** runs every operation the same way:

1. Authenticate the actor, refuse an agent or the admin assistant for an operation marked `NoAgents` (before the policy, so a
   site's policy can't relax it, for dry runs and stored results too), and check its scope and permissions through the policy.
2. Validate the input against its JSON Schema.
3. Open a transaction. Run the handler. Write events.
4. Commit, or roll back for a dry run. Store the response under the idempotency key (an operation with effect `External`
   claims its key, and its confirm token when it has one, before it acts).
5. Emit OpenTelemetry spans and metrics named after the operation.

The generator projects each operation onto:

| Projection | How |
|---|---|
| HTTP endpoint | A minimal-API route with a REST-shaped path (below), `TypedResults`, ProblemDetails |
| OpenAPI 3.1 | Generated, committed, diffed in CI |
| TS authoring SDK | Generated from the OpenAPI document |
| CLI command | Generic `aronia op <name>` for every operation, plus curated verbs ([08 Agents](08-agents.md#cli)) |
| MCP tool | A curated, task-shaped subset, with descriptions and annotations from the metadata |
| Describe endpoint | `GET /api/authoring/v1/operations`: every operation with its input/output JSON Schema, effect, scope, reasons and examples |

Modules add operations the same way, and these appear on every surface automatically.

The HTTP projection is declared next to the operation with `[HttpEndpoint("PATCH", "entries/{entry}")]` (a path
relative to the Authoring API base). The source generator binds each operation to its handler and lists it in the
assembly's catalog class (`[OperationCatalog]`), so dispatch needs no reflection. One generic binder in
`Aronia.AspNetCore` serves every operation, and knows nothing about any of them: route values, query-string values
and the JSON body become the input (route and query values are typed by the property's JSON Schema, so
`?baseRevision=7` binds a number, `?published=true` a boolean and `?locales=en,nb` or repeated `?locales=` a list; a
value in the path and a different one in the body is a `usage` error), `If-Match` fills `baseRevision` (or a
changeset's `version`), and `?dryRun=true` or `Aronia-Dry-Run: true` asks for a dry run (`false` asks for the real call;
any other value is `usage`/`badInput`, so a mistyped dry run never writes; both MCP servers treat a tool's `dryRun`,
`full` and `diff` that aren't JSON booleans the same way). An empty body is the same as
`{}`. A string or property name holding U+0000 anywhere in the input is `usage`/`badInput` (with its pointer) before
anything looks it up, for every surface, since no stored text can hold one. The executor then validates the input against the operation's JSON Schema (its errors reported together, each with a
JSON Pointer, the first 50 of them, which the problem's `detail` then says; unknown properties are `usage`/`badInput`, a malformed entry ref `usage`/`badRef`) before
deserializing it, for every surface. An unknown property is refused at every depth (an op of `entries.update`, a grant,
a plan and its steps), naming it and the ones the object takes, except in the page `sync.push` receives, which a host
of a newer version may send ([11](11-dx-testing.md#environment-sync)); field values, a job's input and a webhook's
`where` are checked against the content model and the job's schema instead. Responses carry the result's `ETag` and, for a create (not its dry run), a
`Location`, through two small result interfaces (`IVersionedResult`, `ICreatedResult`).

**As built, the metadata of each operation** is declared next to it and published by `GET /operations`, the
OpenAPI document and the MCP tools' annotations (M5-B and M7):

```csharp
[Operation("entries.update", Effect = Effect.Write, Scope = Scopes.ContentWrite, Summary = "…",
    Permissions = [/* beyond the scope's */], Destructive = false, LongRunning = false, NoAgents = false, MaxInputBytes = InputSizes.Content)]
[HttpEndpoint("PATCH", "entries/{entry}")]
[OperationExample("Set a field", """{ "entry": "0195…", "set": { "heading": "Hello" } }""")]
[OperationReasons(ConflictReason.FieldConflict, UsageReason.BadPath /* the typed reasons it can return */)]
public sealed record UpdateEntry : IOperation<EntryWriteResult> { /* … */ }
```

`Effect` and `Scope` are always named (`ARN0105`): what is asked of a caller follows from them. An operation that needs no
scope says so with `Scopes.None`. The build warns (`ARN0106`) of one that does more than read and asks for no permission
([10](10-platform.md#modules)). An operation marked `NoAgents = true` is for people and the site's own code only: an
`Actor.Agent` or the admin assistant is refused with `refused`/`agentNotAllowed`, and neither MCP server nor the
assistant offers it as a tool ([08](08-agents.md#tools)).

Docs tests require a summary, at least one example (valid against the input schema) and documented reasons for every
operation; every member of the reason enums has a description and a hint (`ReasonCatalog`), and the reasons every
operation can return (authentication, scopes, permissions, idempotency, confirmation) are listed once as common.
Inputs that need more permissions depending on their values implement `IRequiresPermissions` (a plan with
`publish: true` needs `content.publish`). Defaults on inputs are nullable properties (`int? Limit`), because the
source-generated JSON contract sets every init-only property, losing initializers.

**Modules** add operations the same way, with a catalog class and a source-generated JSON contract of their own:
`cms.AddOperations(MyModuleOperations.Descriptors, MyModuleOperations.AddHandlers, MyModuleJsonContext.Default)`. The
catalog resolves JSON through Aronia's contract and every module's (no reflection), and module operations appear on
HTTP, in `GET /operations` and in OpenAPI like Aronia's own.

**OpenAPI 3.1** is generated from the catalog (the same JSON Schemas `GET /operations` serves, the metadata as
`x-aronia-*` extensions, the problem shape with every reason documented), served at `GET /api/authoring/v1/openapi.json`
and committed as `docs/openapi/authoring.v1.json`. A test fails when it is stale, and CI regenerates it and diffs it.
An input's `required` members are the schema's `required`; a request body is the input without the path's parameters
(`{Name}Body` where the path has any, else `{Name}Input`) and is marked required when it has required members; a page
size's bounds (`[Range]` on `limit`) are its `minimum` and `maximum`, which binding checks like any other schema
keyword, so a `limit` outside them is `usage`/`badInput`, never clamped.
The Query API's document is generated from its endpoint declarations (the same list the routes are mapped from),
served at `GET /api/query/v1/openapi.json` and committed as `docs/openapi/query.v1.json`, with the same staleness test
and CI diff.

The catalog today:

| Operation | Effect | HTTP |
|---|---|---|
| `entries.create` | Write | `POST /entries` (201, `Location`; a tree page takes `after` or `before`, a sibling, for its place, else it goes last; in the shared draft too, as its draft sort key, [03](03-content-model.md#entries); `publishedAt`, an imported entry's [original publish time](03-content-model.md#original-publish-time), which its first publish records, not later than now and needing `content.backdate`; issue 242: fields left out of `fields` take the type's starting content, written as this call's own input, [03](03-content-model.md#starting-content)) |
| `entries.get` | Read | `GET /entries/{entry}` (`sys.conflicts`, the conflict markers on the drafts the read shows, `{ field, base, published, theirs, mine, at, locale }` as write results' `draft.conflicts`, with references in `theirs` and `mine` expanded to stubs as the fields are; empty when none) |
| `entries.find` | Read | `GET /entries` (`type`, `site`, `q` (title text, drafts included), `locale`, `changeset`, `deleted`, `limit`, `cursor`; newest first, summaries; `select` adds each summary's `fields`, [below](#finding-entries)). `sort`, `status`, `editedBy`, `mediaType`, and `locale` as a filter; `publishUntilFailed` ([below](#finding-entries)) |
| `redirects.list` | Read | `GET /redirects` (`site`, `q`, `origin` (`manual` or `moved`), `status`, `editedBy`, `changeset`, `limit`, `cursor`): the redirects people made, then those moved pages left ([below](#redirects)) |
| `redirects.check` | Read | `GET /redirects/check` (`address`, `site`, `locale`, `changeset`): where an address leads on the published site, step by step ([below](#redirects)) |
| `entries.update` | Write | `PATCH /entries/{entry}` |
| `entries.validate` | Read | `POST /entries/{entry}/validate`: what stops the shared drafts from being published, without publishing or needing to; what only publishing has (approval, locks) isn't in it |
| `entries.publish` | Publish | `POST /entries/{entry}/publish` (`locales`; `publishUntil` sets the entry's end time with the publish, [03](03-content-model.md#publish-until): later publishes keep it, and one already past is refused with `publishUntilPassed`; `with`, up to 100 more entries to publish in the same transaction, [below](#publishing-entries-together)) |
| `entries.addLocale` | Write | `POST /entries/{entry}/locales` (201) |
| `entries.unpublish` | Publish | `POST /entries/{entry}/unpublish` |
| `entries.delete` | Publish | `POST /entries/{entry}/delete` |
| `entries.restore` | Write | `POST /entries/{entry}/restore` |
| `entries.whereUsed` | Read | `GET /entries/{entry}/references` (`changeset`, `limit`, `cursor`, and each item's `summary`; [Where used](#where-used)) |
| `entries.move` | Publish | `POST /entries/{entry}/move` (`parent`, `root`, `after`, `before`, `changeset`, `target`). `after`/`before` may name an unpublished sibling (its draft sort key); moving a published page in the shared draft needs the dry run's confirm token (`needs_confirmation`/`confirmTokenRequired`), and the result's `moved` (`routes`: `entry`, `site`, `locale`, `from`, `to`, the first 100; `total`) lists the addresses that change, each old one redirecting; an unplaced page (a new drafted parent and draft key) or a move recorded in a changeset needs none. The token binds to the pages that move with it, their routes and the target parent's routes, and the key it lands at, so a child published under the page or the target parent renamed and published after the dry run makes it stale (`conflict`/`approvalStale`); a neighbour that shares its sort key with other siblings has them re-keyed instead of a `noRoomBetween` ([03](03-content-model.md#entries)) |
| `entries.setPublishUntil` | Publish | `POST /entries/{entry}/publish-until` (`publishUntil`, a time or null to cancel; `locales`, null or absent for the whole entry; `changeset`, `target`). Recorded in a changeset as a `publishUntil` change (applied when it publishes, visible in `changesets.diff`), or applied now through publishing; makes no version, needs `content.publish` and the approval a publish needs ([03](03-content-model.md#publish-until)) |
| `entries.setVisibility` | Write | `POST /entries/{entry}/visibility` (`visibility`: `public`, `signedIn` or group names; `changeset`, `target`). Drafted into the shared draft or a changeset like a move; needs `content.visibility`. The dry run lists the entries whose effective visibility changes (the page's subtree); widening needs its confirm token ([09](09-security.md#visibility-m20)). `entries.create` takes `visibility` too (needing `content.visibility` unless it is `["public"]`). The result's `visibility` has `before`, `after`, `widens`, the first 100 `pages` (each `entry`, `before`, `after`, `widens`) and `count`; the MCP tool is `set_entry_visibility` |
| `entries.singleton` | Read | `GET /singletons/{type}` (`site`, `key`, `locale`, `changeset`) |
| `drafts.resolveConflicts` | Write | `POST /entries/{entry}/conflicts` |
| `changesets.create` | Write | `POST /changesets` (201, `Location`) |
| `changesets.get` | Read | `GET /changesets/{changeset}` |
| `changesets.list` | Read | `GET /changesets` (with a site limit, leaves out changesets whose entries are all in sites the actor doesn't read before paging, [09](09-security.md#changesets-and-sites); `state`, `kind`, `limit`, `after`: the `next` of the page before; M10-D. `owner` and `author`, each `me` or an actor's id, and `awaitingMyReview`: in review, not written to by the caller (in any way, four-eyes or not), and the caller may approve, by the approve gate's rules: a person (a user, not an agent) whom the executor's policy lets run `changesets.approve`; empty for anyone else. `kind` must be a changeset kind. `sort=publishAt`, the changesets with a publish time (scheduled ones, and failed ones when it came; never a wanted time), soonest first, paged the same way; the default stays the most recently updated first. Each changeset's `owner` and its review's authors carry the actor's display `name`, and an agent's changeset has an empty `title`: surfaces name it from its owner and client. `finished`: `false` for the changesets still under way (every state but `published` and `abandoned`; what `aronia cs ls` lists by default), `true` for those two; not with `state`, and `true` not with `awaitingMyReview`. `authorClient`, the changesets written to through a client (`aronia-assistant`: the admin assistant's), by `author` when one is named; writes recorded before M22-B have no client). `site`: the changesets that touch an entry of the site (a draft, a structural change or a published version of one, which a published changeset leaves; checkpoints don't count, so an entry taken out of a changeset no longer ties it to the site; a published or abandoned changeset's recorded sites count too; shared entries belong to no site, so a changeset of shared entries alone matches none), refused for a site the model doesn't have; every item, and `changesets.get`, names the sites its entries belong to in `sites` (a finished changeset's recorded sites; sorted, empty for shared entries only) |
| `changesets.update` | Write | `PATCH /changesets/{changeset}` (`title`, `description`, `version`; only in a state that takes writes: open, in review or approved, else `changesetNotOpen`; needs the actor to own it or a grant that may change content in one of its sites, else `refused`/`missingPermission`, [09](09-security.md#changesets-and-sites)) |
| `changesets.addEntry` | Write | `POST /changesets/{changeset}/entries` (`move` moves the shared draft instead of copying it; with it, `baseRevision` is the shared draft's revision the caller read, and a shared draft written since is refused, `conflict`/`revisionMismatch`) |
| `changesets.removeEntry` | Write | `POST /changesets/{changeset}/entries/{entry}/remove` (`move` moves the drafts into the shared draft instead of throwing them away, [03](03-content-model.md#changesets); with it, `baseRevision` is the newest revision of the changeset's drafts the caller read, and a move that lets more people read the entry needs the dry run's confirm token) |
| `changesets.diff` | Read | `GET /changesets/{changeset}/diff` (after a review, `since`: which one, and per entry what changed since its reviewer read it, [03](03-content-model.md#changeset-lifecycle)) |
| `changesets.compare` | Read | `GET /changesets/{changeset}/compare` (what the admin's review reads, for an open or a published changeset, [below](#comparing-a-changeset-m24)) |
| `changesets.validate` | Read | `POST /changesets/{changeset}/validate` |
| `changesets.publish` | Publish | `POST /changesets/{changeset}/publish` |
| `changesets.schedule` | Publish | `POST /changesets/{changeset}/schedule` |
| `changesets.updateScheduled` | Publish | `POST /changesets/{changeset}/update-scheduled` (`entries` and `locales` optional; shared changed fields win, and the result's `taken` names the fields taken and replaced; where approval is required the time is kept as `wantedPublishAt` in `in_review`; [03](03-content-model.md#changeset-lifecycle)) |
| `changesets.unschedule` | Publish | `POST /changesets/{changeset}/unschedule` |
| `changesets.abandon` | Write (destructive) | `POST /changesets/{changeset}/abandon` (drafts discarded and entries created in it removed, with no checkpoint, so nothing comes back: everyone confirms with the dry run's token, bound to the changeset's state and content; an edit to it since is `conflict`/`approvalStale`) |
| `changesets.requestReview` | Write | `POST /changesets/{changeset}/request-review` |
| `changesets.approve` | Write | `POST /changesets/{changeset}/approve` (`contentHash`; a person in a first-party session with a recent step-up only, M8-B2; needs reading every site the changeset's entries are in, else `refused`/`missingPermission`) |
| `changesets.reject` | Write | `POST /changesets/{changeset}/reject` (`comment`; optional `contentHash`, what the reviewer read) |
| `components.extract` | Write | `POST /entries/{entry}/components/{key}/extract` |
| `components.inline` | Write | `POST /entries/{entry}/components/{key}/inline` |
| `schema.get` | Read | `GET /schema` |
| `schema.plan` | Read | `GET /schema/plan` (a site's removal names the scheduled changesets the actor sees, counts the unseen ones without naming them, and leaves unseen changesets out of `removal.changesets`) |
| `schema.approve` | Write | `POST /schema/plan/approve` (`planHash`; a person, as for changesets) |
| `schema.apply` | Write (destructive capable) | `POST /schema/apply` (`plan`: the approved plan's hash, for destructive steps outside development) |
| `plans.apply` | Write (long-running) | `POST /plans/apply` (202 with a run over the dry-run step limit) |
| `plans.check` | Read | `POST /plans/check`: check a plan without applying it, without a transaction or low dry-run limit (up to `Aronia:Plans:CheckStepLimit`, default 50,000 steps; walked and copied values bounded by a fixed budget relative to the plan's own JSON nodes) |
| `migrations.run` | Write (long-running) | `POST /migrations/{migration}/run` (when already applied, `alreadyApplied` with its changeset only when the actor sees it) |
| `sync.changes` | Read | `GET /sync/changes` (`since`, `limit`, `scrub`, `entries`; the change feed in sync's form, what a sync source answers, [11](11-dx-testing.md#environment-sync); scrubbed whatever is asked where `Aronia:Sync:RequireScrub` is on or the reader lacks `sync.readPersonalData`, and `scrubbed` says so; a reader whose `content.read` has a site limit is `refused`/`missingPermission`, [09](09-security.md#grant-limits-m21); a `since` read before a reset (`content.reset`) is `usage`/`badCursor`, which a pulling target reports as `conflict`/`syncSourceChanged`) |
| `sync.pull` | Write | `POST /sync/pull` (`source`, `theirs`, `scrub`, `reset`; content:publish; one step a call: a page into the sync changeset, or its publish or review request; `unavailable`/`restoredDatabase` on a restored database; a pending changeset the actor doesn't see that is still waiting is `conflict`/`syncChangesetWaiting`, before the source is asked and with nothing written; one that has ended is settled as bookkeeping and the pull goes on) |
| `sync.push` | Write | `POST /sync/push` (`changes`, a page of `sync.changes`; `finish`, `theirs`, `reset`; published in development, waiting for approval elsewhere; a scrubbed page bringing personal data is `refused`/`environmentPolicy`; from an environment `Aronia:Sync:PushFrom` doesn't list `refused`/`syncPushNotAccepted`, [09](09-security.md#environments-and-policies); a pending changeset the actor doesn't see that is still waiting, on a page or finishing, is `conflict`/`syncChangesetWaiting`, with nothing written; one that has ended is settled as bookkeeping and the push goes on) |
| `sync.fetchFiles` | Write | `POST /sync/files` (`source`, `after`, `limit` 1–100, default 20; content:write; fetches the files that still fall through to a sync source and that their asset uses, a page a call in SHA-256 order, before its transaction opens: each file's `outcome` (`fetched`, `present`, `wouldFetch` in a dry run, `removed`, `failed` with a `reason`), `left` (from every source), `next` and `more`; `not_found`/`syncSource` for an unknown source; `unavailable`/`restoredDatabase` on a restored database, [11](11-dx-testing.md#environment-sync)) |
| `sync.sources` | Read | `GET /sync/sources` (the cursor and pending changeset kept per source, leaving out a pending changeset the actor doesn't see; the configured sources) |
| `access.mine` | Read | `GET /access` ([13](13-admin.md#permissions-in-the-admin): the actor, its scopes, its concrete permissions, `publishDirectly` and `publishApproval`, `approve`, per served site each entry type's permissions, `publishDirectly`, `publishApproval` and `readOnlyFields`, the operations it may run at all, and its `preferences`; `unsited`, the same rows for the types whose entries may stand outside any site (not pages, singletons, redirects or `[AllowedIn]` types), the approval policy asked for no site; `providerRoles`: the roles mapped from an identity provider, when it last confirmed them and until when they count outside a session started through it; `signInAgain`: the providers whose roles don't count for the actor now, [09](09-security.md#mapped-roles-and-connections)) |
| `sites.list` | Read | `GET /sites` (each served site's `id`, `locales`, `defaultLocale` and `urlStrategy`, and its `label` (`[Display]` on the site's class, null without one) with `labels`, its translations by language; and from this environment's configuration its `origin` (null when none), `aliases`, `indexable`, and `preview`, the template the site is previewed at (`Aronia:Sites:{site}:PreviewUrl`, else its origin with `/__aronia/preview?path=/#token={token}`; null without a preview), with `previews` per locale beside `origins`, [03](03-content-model.md#sites); with a grant limited to some sites only those, and `limited: true`, [09](09-security.md#grant-limits-m21)) |
| `sites.tree` | Read | `GET /sites/{site}/tree` (`root`, `depth`, `changeset`, `locale`, `limit` 1–200, default 50, `cursor`, `count`; the site's pages as the shared drafts or a changeset have them, depth first, [below](#searching-entries-and-the-authoring-tree)) |
| `entries.search` | Read | `GET /entries/search` (`q`, `locale`, `type`, `site`, `changeset`, `limit` 1–50, default 20, `cursor`; full text over the layer's view, drafts included, [below](#searching-entries-and-the-authoring-tree)) |
| `entries.duplicate` | Write | `POST /entries/{entry}/duplicate` (201; `id`, `changeset`, `target`; every part as the layer has it, into a new entry written as a draft, never published; a page's slug is the first of `{slug}-copy`, `{slug}-copy-2`, … no page's path holds, published or drafted in the shared drafts or the layer (after 50, `-copy-` and six hex digits); the copy goes right after the original (in a changeset as a recorded place, in the shared drafts as its draft place,
M14-A2); a singleton is `usage`/`notSupported`. `[Unique]` values other than the slug are left empty in the copy, each named in a `uniqueCleared` warning: a unique value identifies one entry, so the copy's would be refused when it publishes, and a made-up variant (a suffixed code, email or ISBN) could publish unnoticed as wrong data or break the field's pattern, while empty is valid in a draft and never a duplicate; retired fields aren't copied, being read-only) |
| `entries.diff` | Read | `GET /entries/{entry}/diff` (`from` and `to`, each a version id, `draft` or `published`, by default `published` to `draft`; since M24-B2 either may be `none`, nothing: from `none` every field the other side has is new; `changeset` (whose draft `draft` means), `locale`; per part, field by field as `changesets.diff` reports changes; two versions of different parts are `usage`/`badInput`) |
| `entries.events` | Read | `GET /entries/{entry}/events` (`limit` 1–100, default 20, `cursor`; newest first, with each actor's display name; content events for anyone who reads content, the rest of what the log has about the entry with `audit.read` or to the actor who did it; events of changesets the actor doesn't see are left out before paging, [09](09-security.md#changesets-and-sites)) |
| `drafts.list` | Read | `GET /entries/{entry}/drafts` (the shared draft's parts, then each open changeset's, most recently written first: changed fields, conflicts, revision, who wrote it last and when, and the changeset's title, kind, state and owner; `changes`: what unfinished changesets record without a draft, each with `changeset`, `locale` (null for the whole entry) and `kind` (`move`, `unpublish`, `delete`, `restore`, `visibility`, `publishUntil`; not `create`), the most recently written changeset first, then changeset id, kind and locale) |
| `drafts.discard` | Write (destructive) | `POST /entries/{entry}/drafts/discard` (`changeset`, `target`, `locale` (`invariant` or a locale; every part with changes when left out); each part's draft becomes a checkpoint first (reason `discard`), so `entries.restoreVersion` brings it back; the shared draft goes back to what is published (an unpublished part keeps an empty draft); an entry the changeset created is `usage`/`badInput` (remove it with `changesets.removeEntry`); nothing to discard is `not_found`/`draft`; writes `entry.draftDiscarded`; an agent confirms the dry run) |
| `drafts.lease` | Write | `POST /entries/{entry}/leases` (`locale`, `changeset`, `takeOver`; takes or renews the caller's edit lease on the variant (and the invariant part) in the layer, or answers who holds it (`held: false`, the holder's `lease`) instead of failing; `takeOver: true` takes it and writes `draft.leaseTakenOver`; `renewAfter` in seconds; the holder taken over from sees `takenOver: true` on its next call; `target` (`"shared"`), and without `changeset` or `target` the layer the caller's writes go to, an agent's per-client changeset for an agent; `target` pairs with `changeset` as a write's does, so `target: "changeset"` without `changeset` and `changeset` with `target: "shared"` are `usage`/`badInput` (`drafts.releaseLease` too); [13](13-admin.md#edit-leases)) |
| `drafts.releaseLease` | Write | `POST /entries/{entry}/leases/release` (`locale`, `changeset`; `released` only for the caller's own live lease; someone else's is left alone) |
| `uploads.file` | Read | `GET /uploads/{sha256}/file` (`w`, `fmt`, `preset`, `dpr`; a blob's file, or a transform within the unsigned policy, with `content:read`: the file itself, `nosniff`, `Content-Security-Policy: sandbox; default-src 'none'`, an attachment for active types, cached privately; a width outside the policy is `refused`/`signatureRequired`) |
| `users.setPreferences` | Write | `PUT /users/me/preferences` (`language`, `en` or `nb`, or null; a stored user's own; anyone else `refused`/`userRequired`, an agent `refused`/`personRequired`; writes `user.preferencesChanged`) |
| `passkeys.list` | Read | `GET /passkeys` (your own, and how else you sign in) |
| `passkeys.beginRegistration` | Write | `POST /passkeys/options` (WebAuthn creation options; a person in a session on the host's pages) |
| `passkeys.register` | Write | `POST /passkeys` (201; `credential`, the browser's answer, and `name`) |
| `passkeys.delete` | Write | `POST /passkeys/{passkey}/delete` (step-up; `allowLastSignInMethod` for the last way to sign in, M8-C; ends the sessions started or last stepped up with it, `signedOut` when this one was, [09](09-security.md#identity)) |
| `tokens.create` | Write | `POST /tokens` (201) |
| `tokens.list` | Read | `GET /tokens` (`all`, `limit`) |
| `tokens.revoke` | Write | `POST /tokens/{token}/revoke` |
| `preview.createToken` | Write | `POST /preview-tokens` (201): the token, its `secret`, and `url`, the site's preview template (`sites.list`'s `preview`, the default locale's with a host per locale) with the token in it, left out when the site has no preview; `published` since M24-A1, `versions` since M24-B1 ([below](#comparing-a-changeset-m24)); optional `language` selects the language of the preview's field hints (one of the host's languages, else `usage`/`badInput`; default the creator's stored `users.language`, else the model's own) |
| `runs.get` | Read | `GET /runs/{run}` (a stored result leaves out a changeset the actor doesn't see; when the run's own changeset is unseen, its problem keeps only code, reason, title and cause whatever it names, and its result keeps counts, booleans, codes and step outcomes with no changeset or entries; otherwise a stored problem about another unseen changeset keeps only code, reason, title and cause without its id, title, owner or time; an agent or the assistant is refused `refused`/`agentNotAllowed` for a run of an operation marked `NoAgents` or one the catalog no longer knows) |
| `runs.list` | Read | `GET /runs` (the same for each run, with one read of the changesets for the whole list, each run's own included, and none for an actor who reads every site; an agent's or the assistant's list leaves out `NoAgents` operations and operations the catalog no longer knows in SQL before `limit`; people see every run as before) |
| `runs.cancel` | Write | `POST /runs/{run}/cancel` (your own; its answer has the same stored result and problem limits, and an agent or the assistant is refused as for `runs.get`) |
| `system.hasEntries` | Read (`content:write`) | `GET /system/has-entries` (whether the database has any entry, whatever the caller's rights: deleted entries, drafts, entries created in a changeset and entries of other sites included; what `aronia dev` and `aronia seed --if-empty` read to seed only an empty database) |
| `system.status` | Read | `GET /status` (environment, roles, scheduler, schema, each event consumer's lag; `restored`: `no`, `restored`, `restoredOutboundOn` or `notChecked`, and `identity`, the database's environment identity beside the host's, M10-B; `addresses`, M19-C: `shared`, the sites that share a host name with the CMS, and `reserved`, up to 50 pages published at an address that is the CMS's there, only for sites the actor may read; `redirects`: up to 50 published manual redirects of sites the actor may read whose `from` has a query or fragment, each an `entry`, `site` and `from`, and `redirectsTruncated`: true when there are more) |
| `environment.adopt` | Write | `POST /environment/adopt` (`settings.manage`, admin scope, idempotent): makes a restored database this environment's, [11](11-dx-testing.md#environment-sync); outside production it needs the confirm token from a dry run showing what it quiets (`quieted`), on a production host it only stamps the database again; before v1, outside production it revokes the copy's credentials but the caller's own (`quieted.tokens`, `connections`, `sessions`, `clientSecrets`, `keptToken`) and expires unused invitation and recovery links (`quieted.links`) unless `keepCredentials` is true |
| `system.reset` | Destructive | `POST /system/reset` (deletes all content and what names it: the sync state, so the next pull starts from the beginning, and webhook deliveries not yet sent; keeps the schema, sites, users, tokens, webhooks and files; the new event log starts with `content.reset`; allowed in `development` and `test`, refused in `staging` and `production` (`environmentPolicy`); the dry run, and a real call that stops for its confirm token, count without deleting or locking; the real call takes every sync source's lock before its table locks, so a pull in flight commits first and is cleared; in `test` every client confirms it with the dry run's token (in `development`, agents), and a database another environment stamped is refused; needs `settings.manage` and `content.delete` besides the `admin` scope, so a user's own admin-scoped token isn't enough) |

Outside the catalog: `GET /meta`, `GET /operations`, `GET /operations/{name}`, `GET /openapi.json`, and
`POST /auth/local` (the local developer identity, below). `GET /operations` shows each operation's `noAgents` flag and
describes its MCP tool (`mcpTool: { name, title, description, annotations, assistant }`, from `[McpTool]`; the annotations
are `McpToolRules`'s, the same both MCP servers use): the core's curated tools and modules' own; an operation with
`noAgents: true` is not offered as a tool by either MCP server or the assistant. With `AddIdentity()`/`AddMcp()` the host also
serves the OAuth endpoints (`/oauth/authorize`, `/oauth/token`, `/oauth/revoke`, the sign-in and consent pages, and
the CLI's client metadata document `/oauth/clients/aronia-cli`; since M8-B1 also `POST /oauth/register` for dynamic
client registration, `POST /oauth/device_authorization` and the device page `/oauth/device` for the device flow, and
the client credentials grant at `/oauth/token`) and their metadata, the pages built-in users reach by
email (`/auth/invitation`, `/auth/recovery`, `/auth/recover`, `/auth/done`; M8-A; `/auth/recover` only queues the
request, which the `users.recovery` job mails), the host's own pages' session ([ADR 0025](../adr/0025-the-admin-calls-the-authoring-api-with-session-bound-tokens.md):
`GET /auth/signin?return=` signs a person in to the host itself and returns to the path; `POST /auth/session/token`
gives a page on the host, same origin with the session cookie, a bearer token for the Authoring API bound to the
session, at most 15 minutes, with the user and the session's step-up; `GET /auth/step-up?return=` and its posts
`/auth/step-up/passkey/options`, `/auth/step-up/passkey`, `/auth/step-up/local` and `GET /auth/step-up/provider/{name}`
record a step-up on the session; the token answer carries the session's `csrf`, which `POST /auth/signout` needs
to end the session and revoke its tokens), the review and approval UI at `/admin` with `AddAdmin()` (a static
bundle on this API, [09 Security](09-security.md#approvals)),
and `/mcp` ([08 Agents](08-agents.md#mcp-server), [09 Security](09-security.md#identity)); they are outside the
catalog and the OpenAPI document. The Authoring API also accepts OAuth access tokens (`aro_`) issued for it
(resource `{host}/api/authoring/v1`; the CLI's own client gets tokens for this resource only).

A changeset read (`changesets.get`, and the result of every changeset write; list items too) has its `state`, `version`,
`contentHash`, `publishAt` (only while scheduled or failed; null otherwise), `wantedPublishAt` (only while open, in review
or approved; null otherwise; the worker never publishes it), `failure` (the problem of a failed scheduled publish; one about a changeset the actor doesn't see keeps its code, reason, title and cause without that changeset's id, title, owner or time), a count of unresolved `conflicts`,
`mayRename` (for an actor with any limited grant, not only a site limit, while the changeset takes writes: whether
`changesets.update` is allowed, true when they own it or a grant may change content in one of its sites; null otherwise,
[09](09-security.md#changesets-and-sites)),
and its `entries`: each with the parts it drafts (`locale`, `revision`, `changedFields`, `conflicts`), its structural
`changes`, and whether it was `created` in the changeset. With a site limit, a changeset whose entries are all in sites
the actor doesn't read is `not_found`/`changeset`, as an unknown id, from every operation that names it. `changesets.diff` returns each drafted part's changes
(`before` is what is published now, `after` what publishing would publish; per component by key, with a list's order as
`sections#order`, [03](03-content-model.md#three-kinds-of-state-per-part)), a page of entries at a time: `limit` (1 to 500, default
50) entries in entry id order, `next` (the cursor of the next page, passed back as `cursor`; null on the last page;
bound to the changeset and checked, otherwise `usage`/`badCursor`) and `total` (how many entries the diff covers: the
changeset's entries, 0 once it is published or abandoned, when its drafts are gone and the diff is empty).
A page loads only its own entries' plans; `contentHash` is the whole changeset's on every page (for an open changeset
computing it still reads every draft in it), so a reader of several pages
(the review UI, `aronia cs diff --all`) can tell the content changed between them. `changesets.validate` returns `valid`,
the `problem` publishing would raise first, every problem as `problems` (each `{ entry, problem }`, at most 100; the
entry is null when the problem names none) and `problemCount`, the full number. Validation runs in phases (entries,
then routes, then scheduled changesets) and stops after the first phase with problems. Entries and routes collect all
their problems (a path that can't be planned at all, and the moves check after the route checks, still stop the phase
at the first), and scheduled changesets report the first scheduled changeset the change breaks, as publishing does. A
publish refusal (dry run included) stays
one problem, but its hint points a changeset of more than one entry at `changesets.validate`. an entry whose own
visibility the changeset changes carries
`visibility` in `changesets.diff` (`before` and `after`, its own names; `widens`; `pages`, the pages whose effective
visibility changes with each one's `before`, `after` and `widens`; `count`), computed against what is published as
`entries.setVisibility`'s dry run is. An entry with recorded `publishUntil` changes carries `publishUntil.parts` (`locale`, null for the whole entry; `before`, `after`). `changesets.publish` returns the changeset and, per entry, the versions written,
the parts unpublished, its lifecycle and routes. Since M8-B2 a changeset read and `changesets.diff` carry its `review`
(`requested`, `approvals` with `by`, `at`, `method`, `contentHash`, `current` and `comment`, `rejected`, `approved`,
`approvalStale`, `approvalPath`; since M8-C also `history`, every review step oldest first with its `kind`
(`requested`, `approved`, `rejected`, `dropped`), and `authors`, everyone who wrote to it with `agent`;
[03](03-content-model.md#changeset-lifecycle)); `changesets.list` items carry `reviewRequestedAt` and `authors` (two
queries for the page), and a refusal for want of an approval
(`approvalRequired`, `approvalStale`) carries `approvalPath` (and `planHash` for a schema plan); `stepUpRequired` carries
`stepUp`, the step-up page with the way back.

Dry runs work for every write (the executor rolls the transaction back), and a consistency test checks that every
write's dry run returns what its real call returns. Confirm tokens and idempotency keys work as described below.
Spans are named `aronia {operation}` (source `Aronia.Operations`, tagged with the operation, effect, actor, dry run,
outcome and reason), and the meter `Aronia.Operations` records `aronia.operation.executions` and
`aronia.operation.duration` by operation and outcome. Deadlocks and serialization failures (`40P01`, `40001`) are retried by the executor: the whole
operation runs again in a new transaction, up to four attempts, with a short randomised backoff.

**The catalog stays a dispatcher, not a framework.** An operation is a record plus a handler class, plus metadata.
The generated endpoints are ordinary ASP.NET Core minimal APIs. Any one of them can be replaced with a hand-written
endpoint that calls the executor, for example for streaming uploads or a custom response shape. As built, an operation
whose input implements `IUploadInput` (`uploads.create`) keeps its generated endpoint, which, for a multipart body,
streams the `file` part through the domain core's upload pipeline into a staging file and hands the staged upload to
the executor with the bound input; permissions, dry runs, idempotency and events apply as for any operation. There is no RPC
protocol of its own, and nothing stops a host from mapping its own endpoints beside the CMS.

### Comparing a changeset (M24)

([13](13-admin.md#comparing-on-the-pages-m24)). The admin compares a changeset on its pages, before and after, in two preview frames.
Published-only tokens are built, and version overlays and `changesets.compare`.

- **`preview.createToken`'s other forms** (M24-A and M24-B). `published: true` makes a token that reads what is published now, as
  a preview (`private, no-store`, stega marks, a reader admitted to every visibility, the overlay's features): it reads the published
  source with a preview's behaviour, not a stack with no layers, and is the before side of an open changeset. *As built*:
  the token keeps `published` in its details; `ReadScopes.AccessOf` makes it the published source with `Preview` set on the access
  and so on the scope (`ReadScope.Preview` is the scope's own flag, no longer `Source is StackSource`); `published` beside
  `changesets` or `shared: true` is `usage`/`badInput`; like any preview it has no feed. `versions: { changeset, side }` (M24-B1;
  `side` is `before` or `after`) makes a token that reads a
  [version overlay](03-content-model.md#preview) of a published changeset: everything as published now, except the changeset's
  entries, at the versions it published (`after`) or at the versions those replaced (`before`). Making the token builds and stores the
  overlay for the applied schema hash (every new token builds it again, so it is as fresh as the newest token); a token whose
  overlay was built for a schema hash no longer applied is refused on its reads with `conflict`/`previewOutdated`, and a new one
  builds it again. Each form excludes the others and
  `changesets`/`shared` (`usage`/`badInput`); `versions` names a published changeset only, anything else is
  `conflict`/`changesetNotPublished`. Both need what a stack needs (`content.read`, the site, the changeset readable to the actor)
  and keep its expiry rules and lineage (`details.parent`, the token that made it). A `versions` token's overlay is the token's site's
  (a changeset that touched two sites has one per site and side), and its `url` is that site's preview link. `GET /api/query/v1/preview` answers `published` (since M24-A1, always) and `versions` (since M24-B1:
  `{ changeset, side }`, or null) beside `changesets` and `shared`; an adapter that doesn't know them previews as before.
- **`changesets.compare`**: `GET /changesets/{changeset}/compare`, paged as `changesets.diff` is (`limit`, `cursor`,
  `next`, `total`; a cursor bound to the changeset). Per entry: its `kind` (`changed`, `created`, `deleted`, `unpublished`,
  `moved`), its parts (`locale`, with the `before`, `after` and `current` version ids of a published changeset, or the revision of
  an open one's draft), `changedAgain` (`by`, `at`: a part published again since), `beforeMissing` (the replaced version isn't in
  this database), and its own page (`path` today and its tree `key`, `previousPath` when the changeset renamed or moved it, and for a
  page it took down its last path). The answer says once that the visibility both sides show is today's (`visibility: "current"`).
  An open changeset answers
  from its drafts, as `changesets.get` does, so the admin reads one shape; an abandoned one is `conflict`/`changesetNotOpen`. A
  published changeset's field changes are `entries.diff` from a part's `before` version to its `after` one.

  Entries come in entry id order. Of a published changeset, a part is listed when the changeset published a
  version of it or took it down; its `before` and `after` are the part's live versions just before and right after the publish,
  replayed from the entry's publication events in log order (the versions by time where the log has none), `before` is null for a
  part the changeset created or that wasn't live (an entry it restored), and `beforeMissing` is set, with `before` null, when the
  replaced version isn't in the database. `changedAgain` is the newest publish of a part since. `previousPath` is the redirect the
  publish left (or a page's newest when it has no path today). `kind` takes the strongest of the entry's changes: `deleted`, then
  `unpublished` (the whole entry), `created`, `moved`, `changed`. Of an open changeset, `publishedAt` is null and a part is listed
  when the changeset drafts it, with `before` and `current` the published version and `revision` its draft's. An entry of a site the
  reader's grants leave out is named only (id and type), as in `changesets.diff`. It needs `content:read`.
  the answer names who published the changeset (`publishedBy`, an actor with their name, as `changesets.get`'s
  people are), and `changedAgain.by` is such an actor too.
  *Since the M24 review*: an entry without a page of its own (an author, an image) names a published page that shows it,
  `shownOn` (`entry`, `title`, `site`, `locale`, `path`): of the published entries with a canonical route that reference it, the
  first by entry id, at its route in the referring part's locale (any, for an invariant field); none when that page's site is one
  the reader's grants leave out. It is read
  for the whole page of entries at once (one query for the referrers, one for their routes, one for their titles); an entry nothing
  published shows has none.

## Conventions (both APIs)

### Shape

- JSON, **camelCase**, UTF-8. Using snake_case on the wire and camelCase in the SDK means two shapes to
  learn.
- Instants are RFC 3339 UTC (`2027-03-01T09:30:00Z`). Dates are `YYYY-MM-DD`.
- A single resource is returned as itself, with no `data` wrapper. Lists are `{ "items": [...], "next": "cursor" | null }`,
  plus `total` only when the caller asks for it with `count=exact` (it costs a query).
- Absent optional values are `null`, never omitted, so the wire matches the generated types. Empty lists are `[]`,
  never `null`.
- **Values round-trip.** Anything the API returns for a field can be sent back unchanged, and doing so is a no-op
  (`unchanged: true`, no new version). This is the most useful property an API can have for agents.

### Entries, components and references on the wire

Every content object has the same shape. Content fields live in `fields`, and system data lives beside it, so the
two can never collide:

```json
{
  "id": "0195f3a2-…", "type": "article", "locale": "en",
  "sys": { "site": "main", "version": "0195f3b0-…", "status": "published", "title": "Hello",
           "url": "/en/news/hello", "alternates": { "nb": "/nb/nyheter/hei" },
           "publishedAt": "2027-03-01T09:30:00Z", "requestedLocale": "en" },
  "fields": {
    "heading": "Hello",
    "author": { "id": "0195…", "type": "author", "sys": { "title": "Kari", "url": null, "locale": null } },
    "sections": [
      { "key": "7Hq2", "type": "hero", "sys": { "ref": null }, "fields": { "headline": "Welcome", "callToAction": null } },
      { "key": "Mx91", "type": "hero", "sys": { "ref": "0195…", "locale": "en" }, "fields": { "headline": "Shared" } }
    ]
  }
}
```

- A reference that isn't selected comes back as a **stub**: `id`, `type`, and `sys` with `title`, `url` and `locale`,
  the locale the URL is in (`null` with the URL). That's enough to render a link. A selected reference comes back as the full object. The type follows from the selection,
  so there is never a `string | Asset` union (a `MediaRef`-style union).
- `type` is always top-level, so TS discriminated unions narrow on it.
- Every component carries `sys.ref`: `null` for an embedded one, the shared entry's id for a shared one. (So the TS
  type has no optional member.) As read (the Query API and authoring reads alike), a live shared one also carries `sys.locale`, the locale of the
  shared entry's document as read (the reading locale, or one from its reading chain): its fields' address in that
  entry ([07](07-frontend.md#visual-editing)).
- An **asset stub** adds `url`, `mediaType`, `width`, `height`, `alt`, `focalPoint` and `placeholder` to the stub.
  They come from the asset's published `blob` field (`null` while it has none, or isn't published);
  `url` is `/api/query/v1/assets/{id}/{name}?v={sha256[..12]}` (on `Aronia:Media:BaseUrl` when set), and
  `placeholder` (a ThumbHash) is v1. An asset read whole (or expanded by `select`) carries the same URL as its
  `fields.blob.url`. Authoring reads build the same stubs.
- A **link** comes back as `{ kind: "internal", ref: <stub>, anchor, query, url }` or
  `{ kind: "external", href, url }`; `url` is resolved on the server (an internal link's target URL with its query and
  anchor, `null` when the target has no URL) and an internal link's `locale` is the locale that URL is in. Rich-text
  internal links come back with `ref.sys` (`title`, `url`, `locale`), `ref.sys.url` being the target's own URL, and
  `url` beside `ref`: the target's URL with its `query` and `anchor`, `null` when the target has no URL or the reader
  may not see it (`url` is ignored on input; an older host omits it, and renderers use `ref.sys.url` then).
- **The URL a reference, a link or a breadcrumb carries** is the target's in the locale being read. A reference, a
  link (in a field or rich text), an asset or shared component resolves in that locale's reading chain
  ([03](03-content-model.md#invariant-part-and-variants)), also inside a document served from a fallback locale: the
  document's own fields stay in the locale it was served from, while each target is its first document in the chain,
  for the stub's title, URL and locale and for expanded fields alike. Nested levels keep the same reading chain, a
  shared component's own references included. A target whose first document in the chain the reader may not see is left out
  as if it weren't live, never replaced by a later fallback's document (a variant for a group only never shows its
  path to others). On a site whose paths name no locale (a host per locale, [03](03-content-model.md#sites)) the URL
  is the target's route in the requested locale: its canonical route there when its document is the requested
  locale's, else its fallback route there, with the requested locale; without one, its canonical URL in the locale
  its document is in, with that locale. Whenever the target's document is another locale's than the requested one,
  the response adds the target's `e:{id}` cache tag, since that locale's routes can change its URL. An expanded
  reference or a listing's item there carries the same URL in `sys.url`, with `sys.locale` (every entry on such a
  site has it), and its own URL among `sys.alternates`. On a site with prefixes the target's canonical URL names its
  document's own locale, so `locale` is the document's in the chain: the reading locale's when the target is live
  there, else its fallback's. A page served by canonical fallback routing is read in the locale of its route.
  Breadcrumbs resolve their ancestors in the reading chain the same way, each with its title, URL
  and URL locale from the document it resolves to.
- **Published reads** (the Query API) expand references in the reading chain: an optional reference
  to an entry that isn't live there, or whose first document there the reader may not see, is `null` and drops out of
  lists, shared components come back with their entry's fields in that chain (and add its `e:{id}` cache tag).
  **Authoring reads** keep every reference, with the target's published title and URL (`null` when it isn't published)
  and a shared component's published fields.
- Everything returned is accepted back: stubs lose their `sys`, links their `url` and `locale` (a rich-text link its `url` beside `ref`), shared components their `fields`.
- Authoring reads also carry `sys.locales` (the locales the entry has variants in) and `sys.revision`, the draft revision (for a read that combines the invariant part and a variant, the newer of the two), to send back as `baseRevision` (or
  `If-Match`); `sys.version` is then the published version the read is based on (`null` when never published).
  Responses that return an entry carry the revision as their `ETag`. `entries.get`'s `sys` carries `publishUntil`
  (the effective end time for the locale read: the earlier of the entry's and its variant's), `publishUntilEntry`
  (the entry's own time) and `publishUntilLocale` (the locale's variant's own time), beside `publishUntilFailed` (the
  problem recorded when the worker was refused at its time, while the time stands) and `publishUntilChanged` (true when
  the layer's changeset records an end-time change). `entries.find` summaries carry `publishUntil`, `publishUntilEntry`,
  `publishUntilLocale` and `publishUntilFailed`, and filter with `publishUntilFailed=true|false`.

### Refs (identifiers in input)

Input that names an entry accepts:

| Form | Example |
|---|---|
| An id | `0195f3a2-…` |
| An id with a version | `0195f3a2-…@0195f3b0-…` |
| An id with a locale | `0195f3a2-…:nb` |
| A path (in the served site that has it) | `/en/news/hello` |
| A site and a path | `main:/en/news/hello` |
| A full URL | `https://www.example.com/en/news/hello` |

Responses always use plain ids. The CLI and MCP accept the same forms.

An id, `id@version` and `id:locale`. `entries.get` with `id@version` reads the entry as published in that
version: the version's part, with the other part as it was published at the time (the newest version created no
later); `sys.version` is the version read and `sys.status` is `published` only when that is what is published now.
Every write refuses a version ref (`badRef`).

`sys.address` is the entry's path in the layer read, published or not: where a preview of that layer alone has the page, by the same draft routes.
It is null when the page has none there, and an entry summary's `address` is the same; `sys.url` stays the published path.
While it is null, `sys.addressNeeds` names the empty fields it is built from.

For a limited grant ([09](09-security.md#grant-limits-m21)), `entries.get` adds `sys.rights`
(`{ variant, invariant, matchedItems }`: `content.write`, `content.publish`, `content.delete` and
`changesets.approve` at the entry in the layer read, for the locale read and shared, and whether matched-list
items may change); `sites.tree` items share `rights`. Every call is checked.

Paths and URLs are built too. The executor's JSON binding (`BindInputAsync`, used by the HTTP endpoints and the remote
MCP server; the CLI and the stdio MCP go through HTTP) replaces each one at an entry-reference position of the
operation's input schema with the id of the page published there, before the input is validated:

- An actor who may not run the operation is refused before anything is looked up, and paths are looked up only in the
  sites the actor reads: a path or URL in another site answers as one in a site that doesn't exist.
- A bare path is looked up in every served site and must match in exactly one; a path that matches in several is
  `usage`/`badRef` and asks for the site.
- `site:/path` is looked up in that site.
- A URL is looked up in the site whose origin or aliases name its host (`Aronia:Sites:{site}:Origin`, `:Aliases`, as
  `GET /resolve?url=` picks it), or in the only served site when none has an origin.

A path where no page is published is `not_found`/`route`. In a route (`entries/{entry}`), the path's slashes are sent
escaped (`%2F`). Plan steps keep their own forms (`{ "$key" }`, `{ "id" }`, `{ "path" }` for a parent).

### Paging, selection, filtering

- **Cursor paging** with keyset cursors (opaque, sealed). `limit` defaults to 50, with a maximum of 500.
- **Selection** (`select`): a compact projection syntax that is the same in both APIs:

  ```
  select=heading,summary,hero,author{name,portrait},sections{...hero{headline},...faq{items}},related{sys,heading}
  ```

  Rules:
  - `*` means all own fields, which is the default.
  - References are stubs unless selected.
  - Components and shared components are always resolved, because they are part of the entry. Shared components inside
    shared components are resolved five levels deep, and for one entry (an expanded reference is an entry of its own) at
    most 1,000, until their documents come to 4 000 000 characters of JSON (the one that reaches it is the last): the
    outer levels first, each in the entry's order. The rest come back as they are stored, `{ key, type,
    ref }` without `sys` and `fields`. This holds for every read, authoring reads, previews, GraphQL and webhook documents too.
  - What references and shared components bring into **one answer** has a limit too, `Aronia:Query:MaxExpandedSize`
    (16 000 000 characters of JSON): stubs, shared components and the entries a selection expands, at every level, counted
    while they are expanded. A listing's items, a batch's sub-queries and a GraphQL operation's root fields share it, and an
    answer that goes over it is refused whole (`usage`/`tooComplex`), never returned with something left out. 500 articles with
    their stubs and shared components come to about 2 million, with their authors, tags and linked articles' summaries
    expanded to about 4. In process each read has its own. The Authoring API reads one entry and doesn't refuse it, so it can
    always be opened and changed; a webhook's document that is too large is left out of its delivery
    ([10](10-platform.md#documents-in-deliveries-m18-b)).
  - `sys` selects system data only.
  - `...article{heading}` at an entry's level selects per entry type (as GraphQL's `... on Article`): on a
    query of several types (`?type=article,author`, the tree, search, `resolve`, an entry by id, a reference to several
    types) each entry gets its type's selection with the shared fields; a type the query can never return is
    `badSelect`.
  - The default maximum depth is 3.
  - **Image presets** are requested on an asset field with `:`. `hero:card:wide` adds `presets.card` and
    `presets.wide` URLs to the asset stub. Presets are named in code and appear in the manifest, so they are
    typed in TS.

  GraphQL selections compile to the same plan ([GraphQL](#graphql)). The TS client builds `select` from a typed
  object and infers the result type
  ([07 Frontend](07-frontend.md#the-client-and-the-typed-query-builder)).
- **Filtering** (`where`) uses bracket syntax that works with curl:
  `where[publishedOn][gte]=2027-01-01&where[author]=0195…&where[or][0][type]=article`.
  - Operators: `eq`, `ne`, `in`, `nin`, `gt`, `gte`, `lt`, `lte`, `exists`, `contains` (lists and references),
    `startsWith`, `containsText` (text and slugs), `match` (full text).
  - Allowed on system fields (`id`, `type`, `parent`, `ancestor`, `folder`, `publishedAt`, `updatedAt`, `locale`) and on
    `[Filterable]` fields; a content field named like a system field stands in for it and must be `[Filterable]` in
    every queried type (the refusal's hint leaves the shadowed system field out).
  - Anything else is a `usage` error naming the allowed fields; unknown query parameters are never ignored.
- **Sorting** (`sort=-publishedOn,title`): a name sorts by the content field when that field is `[Sortable]` in every
  queried type, otherwise by the system field of that name (so `title` sorts by the entry's title when a type's own
  `title` field isn't `[Sortable]`). The id is always the final tie-breaker. The system `title` sort and every
  `[Sortable]` text field compare the stored language key (`SortKeys.Of`, docs/plans/sorting.md) as bytes
  (`COLLATE "C"`/`BINARY`), so both storages give the same order: the site's language alphabet for nb, nn, da, sv, fi,
  de and en, the general order for other locales, numbers by value, and each document's key made in its own locale's
  rules. Missing, null and empty titles and text fields sort last ascending and first descending. Other `[Sortable]`
  content fields (numbers, dates, enums, slugs) keep their value order. `where` does not use the keys: `=` stays exact
  and ranges still compare values as each database does.

### Errors

[RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) `application/problem+json`, extended:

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
  "errors": [ { "pointer": "/changes/3", "code": "invariantNotPublished", "message": "…" } ],
  "traceId": "00-…"
}
```

- `code` is one of a small, stable set. `reason` comes from a **typed enum per code** that is documented and
  published in the OpenAPI document, so clients can switch on it (as built: every reason with its description and
  hint in the `Problem` schema's `x-aronia-reasons`, and per operation in `GET /operations`). Reasons that are free strings described
  only in prose can't be switched on.
- `hint` tells a person or an agent what to do next. `fix`, when present, is a machine-applicable next step: an
  operation with its input, or a confirming parameter.
- `errors` place the problem: each a JSON Pointer into the input or the entry (`/fields/sections/0/fields/headline`),
  a code and a message. Since M12-A, publishing's field problems (the publish dry run, `changesets.validate`, a
  refused publish) also name the `entry` the field belongs to and, for a variant's field, its `locale`, so the
  admin's problems panel links each to its field in the right locale. Since M15-A a `requiredRefNotLive` error also
  names its `target`, the referenced entry that must be live first, so a publish dialog can list what must publish
  with it. A `parentNotLive` error names its `target` too, the page above, and its `locale` is the language that page isn't
  live in, and a `targetLanguageMissing` error the entry that must get the language. When `entries.publish` has `with`, every error names its `entry`.
  A `checkFailed` error from a publish check ([04](04-schema.md#validation)) has an English `message` and
  carries `title: { en, nb }`, which the admin shows in its UI language; with one such error the problem's `detail`
  and `hint` are the check's (its title when it has no detail), and with several they are null.
- A `treeCycle` names the pages involved in `pages` (#222): each `{ entry, type, title }`, the page that would move first, each
  under the next and the last under the first (at most 100). When a changeset can't publish because its moves and the tree it
  publishes into make the loop together, `acrossLayers` is true and the hint says to move one of them out of it in the
  changeset; a single move's hint is about its own parent. A title is the entry's in the layer, null where
  the actor doesn't read its site, and `withheld: true` with null for an actor that withholds personal data when it comes
  from such a field. A problem kept for later (a failed changeset's `failure`, a run's `problem`) has the pages without their
  titles, since whoever reads it has rights of their own. The MCP servers' and the assistant's
  refusals carry `pages` too.

| `code` | HTTP | CLI exit | Typical reasons |
|---|---|---|---|
| `usage` | 400 | 1 | `badInput`, `unknownField`, `unknownType`, `notFilterable`, `notSortable`, `badRef`, `badPath`, `badSelect`, `badCursor`, `notSupported`, `readOnlyField`, `badConfirmToken`, `methodNotAllowed` (HTTP 405, with `Allow`) |
| `unauthenticated` | 401 | 8 | `missingToken`, `invalidToken`, `tokenExpired`, `tokenRevoked` |
| `refused` | 403 | 3 | `missingPermission`, `providerSignInRequired` (a role from an identity provider that stopped counting, [09](09-security.md#mapped-roles-and-connections)), `syncPushNotAccepted`, `missingScope`, `agentNotAllowed` (issue 833: an agent or the admin assistant on an operation marked `NoAgents`, and an agent or the assistant rotating a service client not marked as an agent's), `environmentPolicy`, `approvalRequired`, `personRequired`, `stepUpRequired`, `authorCannotApprove`, `serviceClient`, `publishingDisabled`, `destructiveNotAllowed`, `localIdentityNotAllowed`, `ownUser`, `lastRoleManager`, `draftLeased` (only when leases are blocking), `outsideChangeset` (the admin assistant writing content outside its conversation's changeset, [08](08-agents.md#its-tools)) |
| `not_found` | 404 | 2 | `entry`, `version`, `changeset`, `route`, `site`, `operation`, `gone`, `singleton`, `run`, `token`, `migration`, `component`, `user`, `endpoint` (content the actor can't read is also `not_found`) |
| `conflict` | 409 | 5 | `revisionMismatch`, `fieldConflict`, `routeTaken`, `entryExists`, `entryInAnotherChangeset` (a plan's create step), `variantExists`, `concurrentChange`, `changesetNotOpen`, `contentChanged`, `approvalStale`, `idempotencyKeyReused`, `singletonExists`, `runFinished`, `userExists`, `noRoomBetween`, `turnRunning` (the assistant is already answering the person, [08](08-agents.md#one-turn-at-a-time)), `tooManyRuns` ([runs](#long-running-operations)), `syncChangesetWaiting` (a sync source's pending changeset in sites the actor doesn't read is still waiting, [09](09-security.md#changesets-and-sites)) |
| `validation` | 422 | 5 | `fieldInvalid`, `requiredMissing`, `invariantNotPublished`, `requiredRefNotLive`, `targetLanguageMissing`, `notAllowedChild`, `treeCycle` (a move under the page itself or one of its descendants, as the target layer has the tree, [03](03-content-model.md#entries)), `parentNotLive`, `referenced`, `liveChildren`, `draftedChildren` (removing a page created in a changeset with pages created under it, [03](03-content-model.md#as-built-m2-b)), `createdInChangeset` (moving an entry out of a changeset before what it needs there), `visibilityLeftOut` (moving one out that fewer may read there), `notUnique`, `breaksScheduled`, `entryDeleted`, `crossSite`, `addressReserved` ([03](03-content-model.md#reserved-addresses-m19)), `pathTooLong`, `treeTooDeep` ([03](03-content-model.md#routes)), `checkFailed` (a publish check of the content type, [04](04-schema.md#validation)) |
| `needs_confirmation` | 428 | 6 | `confirmTokenRequired`, `referencesWillBreak`, `destructiveSteps` |
| `rate_limited` | 429 | 4 | `tooManyStreams`, `tooManySessions` ([MCP sessions](08-agents.md#sessions)), `tooManyEmails`, `tooManyRequests` ([rate limits](#rate-limits)), `tooManyBytes` (an actor's request bodies in flight, the same) |
| `unavailable` | 503 | 4 | `maintenance`, `schemaPending`, `schemaAhead`, `queryTimeout`, `confirmationTimeout` (an MCP confirmation question outlived the confirm token's ten minutes), `emailUnavailable`, `embeddingsUnavailable`, `databaseUnavailable`, `lockTableFull` (Postgres had no room for another lock, [02](02-architecture.md#very-many-entries-at-once)), `entriesBusy` (a write waited too long for an operation over very many entries, with `Retry-After`; [02](02-architecture.md#very-many-entries-at-once)), `changesetBusy` (a write waited too long for a changeset another operation holds) and `writeBusy` (for something else it holds, which the detail names: the publish lock, an entry, a place in the tree, the draft routes, a user's access, or on SQLite the right to write), both with `Retry-After: 5` ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#waiting-730)), `blobStoreUnavailable`, `runInterrupted` ([runs](#long-running-operations)) |
| `internal` | 500 | 1 | – |

Problem-specific values go in extension members at the top level. A `fieldConflict` carries
`fields: [{ field, current, yours }]` and the current `revision` (for a publish blocked by conflict markers, each
item also names its `entry` and `locale`). A `changesetNotOpen` of a write into a changeset carries `changeset` (its id). A `breaksScheduled` carries `changeset: { id, title, kind, owner, publishAt }` (an agent's changeset has an empty title: its owner, `{ kind, id, client }`, names it) and the
`cause` (`code`, `reason`) the scheduled changeset would fail with; its `fix` unschedules it.

Routing's own answers under either API are problems too: a path neither API has is `not_found`/`endpoint`, and a path
that exists for other methods is `usage`/`methodNotAllowed` with status 405 and routing's `Allow` header (the one
problem whose status isn't its code's). Kestrel's refusals before the app runs (414 for a request line over its 8 KB
limit, 431 for headers) can't carry a body and stay empty; keep long inputs in a `POST` body (`batch`, GraphQL).

While Postgres is out of reach (restarting, a connection refused or lost), every endpoint of both APIs answers
`unavailable`/`databaseUnavailable` (503, with `Retry-After: 1`) instead of `internal`, and the host reconnects by
itself (no restart; `/health/ready` answers 503 meanwhile). The same request works once the database is back; a write
whose connection dropped as it committed may have been applied, so clients retry writes with their `Idempotency-Key`.
A 503 for the content model (`schemaPending`, `schemaAhead`) has `Retry-After: 10`; when a host on another model than the applied one gives it is in
[02](02-architecture.md#hosts-on-an-older-model).
Storage decides what counts as out of reach (`IStorage.IsUnavailable`: Npgsql's connection, I/O and timeout failures, a wait for a pooled
connection that ran out included, and the server's connection-class, shutdown and too-many-connections errors); a scheduled
publish that meets it stays scheduled without counting an attempt. The background loops (scheduled publishing, runs,
the indexers, jobs, webhooks, the wake-up listener) log an outage once: a warning when each first meets it, debug while
it lasts, and one information line when it gets through again, with how many passes failed and for how long
(`LoopLog`); any other failure is still an error each time.

A **refusal** (`refused`) is deliberate and final for that actor. Agents are told never to work around one ([08 Agents](08-agents.md#rules-agents-are-given)).

### Dry runs

- Every write accepts `dryRun=true` (query parameter or `Aronia-Dry-Run: true`). The operation **really runs** in a
  transaction that is rolled back. The response is the full result the real call would give, plus `dryRun: true`.
- **Large plans are the exception.** A plan over the dry-run step limit is applied into its changeset in chunks, and
  the unpublished changeset is its reviewable result ([ADR 0020](../adr/0020-chunked-plan-application.md)).
- Operations with effect `Destructive` or `External` return a `confirmToken` from their dry run, and those with
  effect `Publish` when the dry run changed published state (or scheduled a publish): a move or unpublish recorded in a
  changeset publishes nothing, so its dry run has no token and its real call needs none. It is bound to a
  hash of the input and of the state the dry run read, and it expires after 10 minutes. The policy can require it
  (it does by default for MCP and for agent clients). A real call with a token whose state no longer matches fails
  with `conflict`/`approvalStale`. A person or agent therefore confirms exactly what they were shown.
  **Confirm tokens bind to where a page is placed.** The token of a publish (`entries.publish`, `changesets.publish`, a
  `plans.apply` or `migrations.run` that publishes, a sync's publish) also binds to where each entry is placed once it is live: its
  parent and place there, its addresses and its effective visibility. A page moved after the dry run, or a page above it
  moved, renamed or given another visibility, makes the token stale. The move or creation of a sibling doesn't, and neither does
  another publish elsewhere, a scheduled changeset's included. A plan chooses the places among the siblings of the pages it creates and moves when it
  is applied, so its token binds to its steps for those, not to the place they got in the dry run.
  `changesets.schedule` binds to where a publish now would put the entries; when only the changesets scheduled before it make
  that possible, to where it puts them after those. `entries.unpublish` and `entries.delete` bind to what goes: the page's parent and the addresses it
  loses, and for a delete the unpublished pages under it that its warning names, in no order. A plan over the dry-run limit
  shows no places, so its token binds to the plan and to the content of a changeset it goes on with. The same pattern covers plan tokens, seals and drift fingerprints.
- **Confirm tokens are single use.** The real call claims the token atomically, so it runs exactly once even when
  retried against several replicas. A repeated call with the same token returns the first result with `repeated: true`.
  An operation with effect `External` claims its token durably and checks the state its dry run observed before its
  preparation or handler runs; when it also carries an `Idempotency-Key`, both are claimed in that same transaction
  (both, or neither). A call whose state changed so fails `conflict`/`approvalStale` without acting. A
  preparer (such as `webhooks.test`'s sender) runs outside the transaction and sends without holding one; a handler that
  sends runs inside its operation's transaction and holds that transaction and connection while it sends. An external
  operation whose sending is not in a preparer is never rerun once its real handler has been entered: a deadlock,
  serialization failure, `RunAgain`, entries busy or handler failure ends in a typed problem saying it may already have
  acted outside Aronia. One with a preparer may rerun its handler, because the preparer ran once.
  A call that fails after the claim (a handler error, cancellation or crash, `conflict`/`approvalStale` or a missing
  target) leaves the token claimed with no result: the same token never acts again. A call that finds the token claimed
  by another that hasn't stored a result answers `conflict`/`concurrentChange` without acting and says the operation may
  already have acted outside Aronia; check there (for a webhook, at its receiver) before confirming again with a new dry
  run. A call whose own failure came after it may have sent says the message was sent or may have been in its answer.
  Where the call that used the token named an entry by path or URL, the same call as it was sent is a repeat too, after the path is gone or leads to another page. An unused token goes by the entry the dry run showed.
  A second call with the token can check it before the first commits and then fail on what the first did, so a real call
  with a token that fails looks the token up once more, and answers as a repeat where another call has stored its result.
  The checks are a repeat's, and nothing is recorded for the failure then.
- The dry run returns the token in the `Aronia-Confirm-Token` header (with
  `Aronia-Confirm-Token-Expires`), and the real call sends it back in the same header (or `?confirmToken=`). The
  state the token binds to is what the operation observed while it ran: each entry's lifecycle, parts and drafts as
  loaded, each changeset's state and row version, a schema apply's plan. A token for another actor, operation or input,
  or an expired one, is `usage`/`badConfirmToken`; a repeat carries `Aronia-Repeated: true`. For an external operation
  (`webhooks.test`, `webhooks.redeliver`) that is the webhook or delivery it read; `webhooks.test`'s preparer compares
  the webhook it read again with that state before sending, and the other external operations compare it before their
  handler runs.
  The default policy asks
  agent clients to confirm operations that change published content, scheduling included, whatever the operation's
  declared effect (checked after the handler, from what it did: an agent's unpublish recorded in its changeset needs no
  token, a `plans.apply` or `migrations.run` with `publish: true` does), and every destructive or external one whatever it changes: an external one is refused without
  its token before anything of it runs, since what it sends can't be rolled back. Which operations those are is one rule
  (`ConfirmationRules`), which the remote MCP server's tools and the admin assistant go by too; the CLI, which references no Aronia assembly, has a copy that a test holds to it. It also asks for a token for destructive schema
  steps outside development; a dry run of any publishing, destructive or external operation returns one. A plan over
  the dry-run limit that publishes is confirmed when its run starts (its publish happens later, in the worker): for an
  agent client its dry run applies nothing and returns the confirm token, bound to the plan, with a `notDryRun` warning
  (the step `count`, and how to check it instead: run `plans.check` (`aronia apply --check`), or apply or run it with
  `publish: false` and validate its changeset); the real call with the token starts the run. The state a plan's token binds to is what its steps read (its new changeset under a stable
  name, not its id).

### Concurrency and idempotency

- Draft writes take `If-Match: <draft revision>` or `baseRevision`. A **patch** still applies when the draft has
  moved on but none of the top-level fields it touches changed since that revision; otherwise it is
  `conflict`/`fieldConflict`, naming the fields and both values. (Patches address components by key, but in v1
  conflicts are detected per top-level field, so a component list counts as one field.) A full replace needs the exact revision (`revisionMismatch`). Responses carry `ETag`.
- **A revision belongs to the view it was read in.** The shared draft and each changeset have their own for an entry, so
  `baseRevision` is the `sys.revision` of a read where the write goes: `entries.get` with the same `changeset`, or without
  one for the shared draft. A revision newer than that view's is refused (`revisionMismatch`), even when the changeset has
  no draft of the entry: it shows what is published, not the shared draft the caller read, and a write forks that. A part
  that was never published shows its default values there, at revision 0 (an unpublished one what it was last published
  as), but a patch of it forks the shared draft: it takes the shared draft's values for the fields it doesn't set, and the
  refusal says so. A refused
  `baseRevision` (`revisionMismatch` or `fieldConflict`, on `entries.update`, `entries.replacePart`,
  `entries.restoreVersion` and `drafts.resolveConflicts`) names that view, and its `fix` is the `entries.get` that reads it.
  When an agent's untargeted write would have opened its per-client changeset, the refusal rolled that back, so it names
  no id and the `fix` is `changesets.create`: create one changeset for the work, or use one already created for it, read
  the entry there, and name that changeset in every later write (a named changeset doesn't become the per-client one).
- **Which layer a revision was written in** is read from the event log, the one place that keeps it: `entry.draftSaved`
  and `changeset.entryAdded` carry the entry, the changeset (none for the shared draft) and the `revision`. A patch that
  changes something is refused (`revisionMismatch`) when its `baseRevision` was written in another layer than the one it
  goes to, even though that number is no newer than the view's own and no field changed since: it says nothing of what
  this view showed. That holds when both views show the same values too, as right after a direct publish, when the shared
  draft still shows its last save's number and a changeset without a draft of the entry shows the publish's. These are
  never refused for that:
  - a revision the view has shown, however old, whatever has changed in it since;
  - a revision a publish took. A publish changes what every view without a draft of the part shows, and rebases the
    drafts of the others, so its number may have been read in any of them. A base read after a publish in one view is
    therefore not told from the same number read in another;
  - a revision with no such event: 0, a schema plan's, and one whose event `Aronia:Retention:DraftEvents` (90 days) has
    removed. Such a base is checked by the rules above alone.

  The view's current revision needs no lookup; an older one is found by reading the entry's events back to it.
- **Where a write goes:** the named `changeset`, or `target: "shared"` for the shared draft. With neither, people's
  clients write to the shared draft and agent clients write to the actor's per-client changeset (policy-configurable,
  see [03 Content model](03-content-model.md#changesets-planned-and-reviewable-changes)). As built, `entries.create`,
  `entries.update` and `entries.addLocale` take both; `entries.get` takes `changeset` to read through one;
  `entries.unpublish`, `entries.delete` and `entries.restore` take `changeset` to record the change in it instead of
  applying it. A token carries its client's name and whether it is an agent (set when it is issued, and a service client's token takes the client's mark); the development
  token reads them from `Aronia-Client` and `Aronia-Agent: true` instead (self-reported, so they drive defaults and
  labels only).
- **Changesets carry a row version** (`version`, also the `ETag` of a changeset read). `changesets.update`, `publish`,
  `schedule`, `unschedule` and `abandon` take `version` and refuse a stale one (`revisionMismatch`). `publish` and
  `schedule` also take `contentHash`, the hash of exactly what would publish, and refuse when the content changed since
  (`contentChanged`).
- Every write accepts `Idempotency-Key`. A retry with the same key and body returns the stored response
  (`Aronia-Idempotent-Replay: true`). A different body with the same key is a `conflict`. Keys are per
  actor and kept 24 hours (`idempotency_keys`); the result is stored in the operation's own transaction, so for
  operations that aren't external, concurrent requests with one key run once (the others get the stored result, or
  `conflict`/`concurrentChange` while the first is still running). The result is stored after the handler has run, so a
  second call can look the key up before the first commits and then fail on what the first did (`changesetNotOpen` for a
  changeset it abandoned, say): a real call that fails looks the key up once more, and answers with the stored result if
  there is one, with the checks a replay makes. Nothing is recorded for the failure then, a refusal included. With nothing
  stored the failure stands, and a key stored for a different body answers `conflict`/`idempotencyKeyReused`.
  Where the input names an entry by path or URL, the key is compared with the input as it was sent, and looked up before
  the path is: a retry replays after the first call has taken the path away, or another page has taken it since. So one
  entry named by id in one call and by path in another is two requests under one key, and the second answers
  `idempotencyKeyReused`. An operation with effect `External` claims its
  key durably in a short transaction of its own before its preparation or handler runs; with a confirm token it claims
  both in that transaction, or neither. A call that finds the key claimed by another that hasn't stored a result, or
  that failed or died after claiming it, answers `conflict`/`concurrentChange` without acting and says the operation
  may already have acted outside Aronia: check there (for a webhook, at its receiver) before using a new key (and a new
  dry run, when a confirm token was spent). The same key never acts again once claimed; a call refused before the claim
  (authorization, validation, bad input, an invalid or spent confirm token, a missing required token) claims nothing,
  while `conflict`/`approvalStale` and a missing target after the claim spend the key too, as does any later failure,
  cancellation or crash. A call whose own failure came after it may have sent says the message was sent or may have been
  in its answer. Calling an operation that acts outside Aronia from an event handler belongs in a job instead: on
  SQLite, a session begun after the handler's session has written joins its transaction, so the key's claim isn't
  durable until the handler commits and the operation could act twice if that transaction rolls back. A secret shown
  once (a token's, a service client's, a webhook's, a preview link) is never stored: the replay has `null` in its place
  ([09](09-security.md#identity)). Dry runs and reads ignore the key and claim nothing.

### Write results

Writes return a rich, uniform result (`published` is present on publishes: the version of each part written, with
the first one's id and number at the top for single-part entries, the locales the entry is live in, and its routes):

```json
{
  "entry": { "id": "…", "type": "article", "locale": "en", "sys": { … }, "fields": { … } },
  "target": { "kind": "changeset", "changeset": { "id": "…", "title": "Claude's changes for Kari" } },
  "draft": { "revision": 7, "changedFields": ["heading", "sections"], "conflicts": [] },
  "otherLocales": [ { "locale": "nb", "revision": 7, "changedFields": ["inputs"] } ],
  "changes": [ { "path": "heading", "before": "Hello", "after": "Hello, world", "component": null },
               { "path": "sections[k:7Hq2].headline", "before": "Welcome", "after": "Welcome!", "component": "hero" },
               { "path": "sections[k:9Pz1]", "before": null, "after": { "key": "9Pz1", "type": "faq", "fields": { … } }, "component": "faq" },
               { "path": "sections#order", "before": [ { "key": "7Hq2", "type": "hero" } ],
                 "after": [ { "key": "9Pz1", "type": "faq" }, { "key": "7Hq2", "type": "hero" } ], "component": null } ],
  "sideEffects": [ { "source": "SlugFromHeading", "path": "slug", "before": "hello", "after": "hello-world" } ],
  "warnings": [ { "code": "requiredMissing", "path": "/fields/hero", "message": "Required to publish" },
                { "code": "leasedBy", "message": "Kari Nordmann is editing this entry ('en') (an edit lease until 14:32 UTC): …" } ],
  "links": { "preview": "https://…", "admin": "https://…", "live": "https://www.example.com/en/news/hello" },
  "undo": { "operation": "entries.update", "input": { … } },
  "unchanged": false
}
```

- `draft.changedFields` lists the top-level fields the draft changes relative to its base, which is the unit of
  merging in v1. `otherLocales` lists each other language whose draft this write changed by carrying a matched list's
  change to it ([03](03-content-model.md#components)): its locale, the part's new revision (one revision for every
  part it changes), and the fields its draft changes, empty when the carry returns the language to its published
  version and deletes the draft. It is empty unless a carry changed another language, and every entry write result
  carries it; `entries.create`, `entries.duplicate` and `entries.addLocale` with `from` report it empty, and a dry
  run gives the same as the real call. A matched-list carry warns `matchedListKeys`, and `textsLost` naming each
  language whose texts it removed or replaced and where a checkpoint or published version holds them, as
  [03](03-content-model.md#components) says. A publish leaving out a non-live carried-only language warns
  `languageNotLive`; its carry into a shared draft warns `textsLost` on lost texts.
- `changes` lists exactly what this write changed, per component by key, from the same differ as
  `changesets.diff`: list ops and a list set whole show up as the items inserted (`before` null), removed (`after`
  null) and changed inside, and the list's order (`sections#order`) unless the list is the old one with removed items
  dropped and new ones appended at the end (so an item inserted anywhere else, or a move, reports it).
- `sideEffects` shows what hooks changed. Clients would otherwise have to reconstruct it, because event
  handlers that rewrite saves do so invisibly. Always empty, since the hooks (`IBeforeSave<T>`,
  [10](10-platform.md#modules)) are not built yet.
- `undo` is an operation call that reverses this one.
- `leasedBy` comes on every result that carries `warnings` (entry writes, `ChangesetView` from
  `changesets.addEntry` and `changesets.removeEntry`, `DraftDiscardResult` from `drafts.discard`, and `plans.apply`)
  when the write touched a part someone else holds an edit lease on: the executor attaches what the core noted,
  whichever handler wrote ([13](13-admin.md#edit-leases)). The CLI's envelope and both MCP servers pass `warnings` on.
- A warning may carry `count` and `entries` (ids). `entries.delete` of a tree page with pages
  under it that aren't placed (never published or unpublished: they live in its drafted children, [05](05-storage.md#drafted-places))
  warns `unplacedChildren` with how many and the first 20 ids, in the shared draft and when the delete is recorded in a
  changeset (the changeset's view of its children), on the dry run and the real call alike: deleted, it hides them
  from the tree until it is restored or they are moved under another page. They stay drafts and aren't deleted.
- A plan written into an existing open changeset warns `unnamedEntries` for entries created in
  that changeset that no step of the plan names or touches, with `count` and the first 10 ids in `entries`, on the dry
  run and the real call alike and once at the end of a run ([08](08-agents.md#plans)); the message names each entry by
  its type and id only.
- `plans.apply` and `plans.check` warn `assetValueConflict` once for each file whose `$asset` values set a field
  (the same field after renamed keys, except a computed value's whole key, and for a localized field only in the same
  locale with the default filled in; compared after `$key` is resolved) and a later value overrides it with a
  different value, naming the fields and the paths of the overridden value and the last one that sets that field and
  saying that the last one counts; a field one value leaves out is no conflict, and the `blob` field and file names
  never warn. The type is the asset entry's own when it exists in the plan's changeset or published (renamed type keys
  resolved), else the first value's named type, else the uploaded blob's kind; a file whose type can't be known gives
  no warning. When an `$asset` value updates an asset entry that already exists, it uses the entry's own type, leaves
  out each field a later `$asset` value of the plan for the same file sets too, and uses the last value's file name, so
  applying the plan again leaves no draft or changeset for it; a value that creates the entry writes all its own
  fields. A wrong value a later value overrides is not refused once the asset entry exists; `plans.check` still
  reports it. `plans.check`, a dry run and a real apply, whole or in chunks, give each warning once
  ([08](08-agents.md#plans)).

### Long-running operations

Exports, large plans (applied in chunks), migrations and reindexing return `202 Accepted` with a **run**:
`GET /api/authoring/v1/runs/{id}` (state, progress, result or problem), plus `GET …/runs/{id}/events` as SSE. The CLI
waits on runs by default (`--no-wait` to detach). A failed plan run reports the last applied step, and applying the
same plan again resumes it.

`plans.apply` and `migrations.run` with more steps than `Aronia:Plans:DryRunStepLimit` (default 500)
create the changeset and a run, and return `202 Accepted` with `Location: …/runs/{id}` and the result's `run`
(`id`, `operation`, `state`: queued, running, succeeded, failed or cancelled, `progress`: `{ done, total }`,
`result` or `problem`; a stored result leaves out a changeset the actor doesn't see, and a stored problem about one
keeps its code, reason, title and cause without its id, title, owner or time; a run whose own changeset the actor
doesn't see keeps only counts, booleans, codes and step outcomes in its result and reduces its problem whatever it
names, [09](09-security.md#changesets-and-sites)). The worker role applies runs (`Aronia:Worker:RunInterval`); each chunk of
`Aronia:Plans:ChunkSize` steps (default 100) is a transaction that also writes the run's checkpoint, and runs are
claimed with a lease (`FOR UPDATE SKIP LOCKED`), so a crashed worker's run continues from its last chunk. The lease
lasts 30 s from the claim, each checkpoint and each heartbeat, which the worker sends a third of the way through it
while it works on the run (a long chunk or the final publish can outlast one lease), so another worker, or the same
host restarted, takes a crashed worker's run over within about half a minute. A chunk the database broke off (a restart or a failover
while it ran) leaves the run running from its last checkpoint for its lease to hand on.
A run that five workers took up since its last checkpoint, none of them getting any further, fails with `unavailable`/`runInterrupted`
instead of being taken up again, so work that stops its host doesn't stop the next one too; applying the plan again resumes it, with
five new tries. Only claims since the checkpoint that counts them are counted (its `claims`), so a run of an older version starts afresh. An actor has at most `Aronia:Plans:MaxUnfinishedRuns` runs (default 5) queued or running: starting or resuming one more is
`conflict`/`tooManyRuns`, however many starts come at once. Actors take turns: a free worker takes the queued run of the actor with the fewest runs being worked on, then of the one whose
last run ended longest ago (resuming a run doesn't change when it ended), then the oldest. Publishing is the last, atomic step. A run that leaves no drafts or changes in a changeset it made itself deletes it when it is still open, at version 1, with no live lease, no version saved in it (a discarded draft's, say) and no other unfinished run naming it, and emits `changeset.abandoned` for it; otherwise it keeps it, and its result names it unless the changeset is empty and was published or abandoned meanwhile. A run refused with a problem that wrote nothing deletes its changeset when recording the failure, unless recording the failure is refused (as when its actor was disabled or its token revoked; it stays, to resume); a cancelled run, a run given up as `runInterrupted` and an unexpected internal error keep theirs. A corrected plan over the untouched changeset of a failed or cancelled `plans.apply` run of the same actor replaces it: it is abandoned first, and the plan applies from step 0 in its own ([08](08-agents.md#plans)). `runs.cancel` stops a run of the caller's own after its current chunk (`audit.read` reads everyone's runs and cancels none; disabling or
deleting a user ends theirs, and a service's stop at their next chunk once its token is revoked); applying the same plan
again (same input, same actor) resumes a failed or cancelled run, or starts a fresh one when that run's changeset was
published, abandoned or deleted since. A worker writes a run's checkpoint with a fenced update (the run must still be running
under the worker's claim; `attempts` is the fencing token) that never touches `cancel_requested`, so a cancel is never
lost and a worker whose lease ran out rolls its chunk back instead of writing beside the worker that took the run over. A dry run of a plan over the limit is
`usage`/`notSupported`: its unpublished changeset is the reviewable result. `plans.check` is bounded separately by
`Aronia:Plans:CheckStepLimit` (default 50,000 steps) and a work budget of 1,000,000 JSON nodes plus 20 times the plan's
own nodes for values it walks and copies (over either `usage`/`tooComplex`), and what it allocates goes by the plan's size whatever
its shape ([08](08-agents.md)).

### Versioning and stability

- The major version is in the path (`/v1`). Additive changes ship freely. Breaking changes need a new major,
  served side by side for a deprecation period. The `Deprecation` and `Sunset` headers announce them.
- CI diffs the generated OpenAPI documents against the previous version and fails on undeclared breaking changes.
- **Content fields** change with the project's model, not with Aronia's version. They follow expand/contract:
  renamed keys stay as deprecated aliases while `[RenamedFrom]` is in the code, and retired fields are served,
  deprecated, until pruned ([ADR 0021](../adr/0021-schema-expand-contract.md)). Every Query API response carries
  `Aronia-Schema: <manifest hash>`.

### Rate limits

Limits apply per actor and per client, and per network (and, for form submissions, per visitor), with IETF `RateLimit`
and `RateLimit-Policy` headers. Auth endpoints and the CIMD fetches have their own limits. Limiter keys are bounded,
because unbounded limiter keys are a memory-exhaustion risk.

The limiter is the core's `RateLimiter` (`Aronia.RateLimits`), and each HTTP surface names its
policy on its endpoints (`RequireRateLimit`), so a request is counted before the endpoint runs (before it is
authenticated, for MCP too):

- **Policies** (`Aronia:RateLimits:{Query|GraphQL|Authoring|Identity|Mcp|Cimd|Assistant|Statistics|Forms}`, requests per window; 0 is none):
  `query` (the Query API's REST endpoints, assets and transforms): 6 000 per actor, 3 000 per network;
  `graphql`: 3 000 per actor, 1 200 per network; `authoring`: 1 200 per actor, 12 000 per client, 300 per network;
  `identity` (every `/oauth/*` and `/auth/*` endpoint, the sign-in, consent, device and account pages, the metadata
  documents): 300 per network; `mcp`: 600 per actor, 6 000 per client, 120 per network; `cimd` (fetching a Client ID
  Metadata Document): 30 per host fetched from. `assistant` (`Aronia:RateLimits:Assistant`, the admin
  assistant's turns, [08](08-agents.md#the-admin-assistant-m22)): 20 per actor. And 20 per network
  for requests without a token it accepts (so made-up tokens can't make the host read storage without limit); it accepts
  what `authoring` accepts; the package's endpoint names it with `RequireRateLimit("assistant")`. *Issue 833:* `forms`
  (`Aronia:RateLimits:Forms`, form submissions, [09](09-security.md#permissions)): 600 per service token and 10 per visitor's
  network (both configurable), counted as below. The window is `Aronia:RateLimits:Window` (a minute; fixed windows).
- **Keys.** A request with a valid Aronia token **that the policy's API accepts** counts against its **actor** (the
  user; a token without a user is its own actor) and its **client** (the client the token names: an OAuth client, the
  CLI, a personal token's `client`); one without such a token counts against its **network**: an IPv4 address, or an
  IPv6 address's /64 (an IPv4-mapped address is its IPv4 address), and the network's **prefix** (an IPv4 /24, an IPv6
  /48). Accepted means: on `authoring`, a personal, service or OAuth token issued for the Authoring API; on `mcp`, an
  OAuth token issued for MCP; on `forms`, a service token with `forms:submit`; on `query` and `graphql`, a read or preview
  token. A token sent where it doesn't work (a
  shared preview token on the Authoring API, a personal token on the Query API) counts against the network, never its
  user. Read and preview tokens are shared by design (a front end's servers, a preview link), so each counts as
  itself, never as the user who made it. A token is looked up (and then cached with authentication's cache) only while
  its network has requests left, so made-up tokens can't make the host read storage without limit. Kestrel on a Unix
  socket or a named pipe has no client address: every request there counts as one network (`local-socket`) unless a known proxy
  (`Aronia:ForwardedHeaders`) names the client.
- **Visitor addresses** (issue 833). On `forms`, a service token with `forms:submit` is shared by all of a site's visitors,
  so its requests also count against the visitor address the site sends in the header `Aronia-Visitor-Address`: its
  network and prefix key, made with `ClientNetwork.Of` and `ClientNetwork.PrefixOf` as for any other network and
  prefixed `visitor:` so they never share a counter with the sender's networks. A header that is missing or isn't an
  address counts against one shared key for that token. On `forms`, an exempt sender from `ExemptNetworks` exempts
  itself only: its own keys aren't counted, while the visitor's keys still are. Only that token and policy read the
  header; on any other token or policy it does nothing. The address is never logged, stored, put in a metric or put in
  a problem.
- **Prefixes**. A prefix's limit is `PerPrefix`, else `Aronia:RateLimits:PrefixFactor` (16) times the
  per-network one, for all its networks together. A prefix that used its share is refused before its networks are
  counted, so they get no keys of their own: one party's many addresses (a /48 holds 65 536 /64s) can't fill the exact
  key table and push everyone else into the shared counters.
- **Bounded.** Each policy counts at most `Aronia:RateLimits:MaxKeys` keys (100 000) exactly; when full, keys whose
  window passed are swept (once a window), and new keys past it share `OverflowBuckets` (4 096) counters chosen by hash:
  a flood of addresses never grows memory, it can only make the limit stricter for keys that share a counter.
- **Responses.** Every limited response carries `RateLimit-Policy: "authoring.actor";q=1200;w=60, …` and
  `RateLimit: "authoring.actor";r=1187;t=42, …` (draft-ietf-httpapi-ratelimit-headers' structured fields, one item per
  limit that applied); a refused request is `429` `rate_limited`/`tooManyRequests` with `Retry-After` and
  `Cache-Control: no-store` (GraphQL answers in its error shape; a CIMD fetch over its limit is the OAuth error
  `invalid_client`). A refused request is counted nowhere.
- **Bodies in flight.** What one actor's requests hold of JSON bodies at once is capped at `Aronia:RateLimits:BodyBytesPerActor`
  (64 MiB; 0 is none), over the Authoring API, the assistant and MCP together and per process. It counts bytes as they arrive, not what
  `Content-Length` says, and lets go of them when the request ends, however it does. A request that goes over is
  `429` `rate_limited`/`tooManyBytes` with `Retry-After`; one whose body alone is over the cap is `usage`/`tooComplex`, since waiting wouldn't help. Uploads and
  plans with files (multipart) go to disk and aren't counted. Like the other limits it is off in development unless turned on, and exempt networks are exempt.
- **Not limited:** the health endpoints, the admin's static files, requests from loopback (`ExemptLoopback`; unset,
  true in development only: outside it a proxy on the same machine would make every client loopback; since M10-B) and
  from `Aronia:RateLimits:ExemptNetworks` (CIDR, say the front end's servers, which otherwise send anonymous requests
  from one address; or give them a read token; on `forms`, an exempt sender exempts itself only, and its visitors'
  keys are still counted). Limits off, and the loopback exemption in development, stay as before for every policy.
  Nothing inside the host (publishing, workers, jobs, webhooks) is limited. A
  loopback request that still carries `X-Forwarded-For` or `Forwarded` (a proxy's, which no forwarded headers
  middleware applied: it removes what it applies) is never exempt, and outside development the host logs a warning the
  first time it sees a request with an unapplied forwarding header, on any endpoint and whether or not limits are
  enabled. The sample's `Program.cs` shows both ways for a site's own server-side rendering.
- **Search**: a vector search (`mode=semantic|hybrid`, through REST, batch or GraphQL) that needs a query
  embedding the replica hasn't cached also counts against the `search` policy (300 per actor, 30 per network) with the
  keys its API counted it against; past it, the search ranks by full text (below). Only provider calls are counted.
- **Environments.** On by default in every environment kind but development (`Aronia:RateLimits:Enabled` overrides).
  Behind a proxy, per-network limits need the proxy named in `Aronia:ForwardedHeaders`
  ([09](09-security.md#identity)), or every client is the proxy's network (one count for everyone, never none). When
  the limiter first refuses an anonymous Query API reader, the host logs one warning naming the address and pointing to
  `Aronia:RateLimits:ExemptNetworks` (a CIDR network) or a read token for a front end's server-side rendering; it isn't
  repeated.
- **Per replica.** Counters live in the process: with N replicas behind a balancer a key gets up to N times its limit.
  That is the trade-off for not writing to Postgres on every read; the per-flow security throttles (recovery,
  invitations, passwords, registrations, device codes) stay in Postgres (`throttle_hits`), counted across replicas,
  and since M10-A all of them key on the network (an IPv6 /64), as registrations and device codes did.

## Authoring API

The resources and operations below are an outline; the catalog is the authority. `plans.check` is a read operation
(scope `content:read`, the `authoring` rate limit): it checks a plan from the plan, the model and a bulk read of the
entries it names, writes nothing, takes no locks and emits no events, and returns every problem at once with its step
and field path, capped at 100 with the total, plus what it did not check ([08](08-agents.md#plans)).

| Area | Endpoints (outline) | Operations |
|---|---|---|
| Meta | `GET /meta` | Version, environment kind, catalog hash, schema hash, features, the current actor and its scopes |
| Catalog | `GET /operations`, `GET /operations/{name}` | Describe |
| Schema | `GET /schema`, `GET /schema/types/{type}` (JSON Schema), `GET /schema/plan`, `POST /schema/apply`, `POST /schema/prune` | `schema.*` |
| Entries | `GET /entries`, `GET /entries/{ref}` (`version`, `locale`, `changeset` overlay), `POST /entries`, `PATCH /entries/{id}`, `PUT /entries/{id}/parts/{locale}`, `POST /entries/{id}/publish`, `…/unpublish`, `…/move`, `…/delete`, `…/restore`, `…/duplicate`, `…/locales` (add a variant) | `entries.*`. `entries.duplicate`, and `entries.find`'s sorts, status, locale, `editedBy` and media-type filters, with each row's status, locales, last edit and leases ([13](13-admin.md#new-operations-and-model-attributes)). `entries.find`'s sorts, filters, statuses per locale, last edit and scheduled publish ([Finding entries](#finding-entries)); leases come with them in M11 (*as built*: each row's `leases`). `entries.duplicate` (the `-copy` slug rule in the catalog above), and `editedBy` as an index range over the keys' last writer |
| History | `GET /entries/{id}/versions`, `GET /entries/{id}/versions/{v}`, `POST /entries/{id}/versions/{v}/restore`, `GET /entries/{id}/diff?from=&to=`, `GET /entries/{id}/events` | `entries.versions` (newest first, `locale`, `kind`, `changeset`, paged; with `together`, one item for each save or publish), `entries.getVersion` (the part's fields through the key history, references as stubs), `entries.restoreVersion` (a patch into the shared draft or a changeset, of one part or `with` the other; [03](03-content-model.md#history)); `entries.diff` (`from`/`to`, each a version, `draft` or `published`) and `entries.events` (one entry's, paged, visibility as in [09](09-security.md#audit)); checkpoints and events of changesets the actor doesn't see are left out before paging, and a checkpoint named directly answers as an unknown version ([09](09-security.md#changesets-and-sites)) |
| References | `GET /entries/{id}/references?direction=in\|out&published=&changeset=&limit=&cursor=` (`{ items: [{ from, to, locale, path, kind, required, published, draft, changeset, summary }], next }`, stubs for both ends; `locale` is the referring part's, `null` for the invariant part; paged since M14-B, [Where used](#where-used)) | `entries.whereUsed` |
| Components | `POST /entries/{id}/components/{key}/extract`, `POST /entries/{id}/components/{key}/inline` | `components.*` |
| Changesets | CRUD, `GET /changesets/{id}/diff`, `POST …/validate`, `…/request-review`, `…/approve`, `…/reject`, `…/schedule`, `…/unschedule`, `…/publish`, `…/abandon`, `…/entries` (add an entry by forking it from published or from the shared draft; remove), `…/conflicts` (resolve) | `changesets.*`. `changesets.addEntry` with `move` (fork the shared draft and discard it in one transaction) and `changesets.list`'s kind, owner, author and `awaitingMyReview` filters. The `changesets.list` filters. `move` (fork from the shared draft, keep a checkpoint of it with reason `discard`, discard it) and `changesets.list`'s `sort=publishAt` |
| Drafts | `GET /entries/{id}/drafts`, `POST /entries/{id}/drafts/{locale}/discard`, `POST /entries/{id}/checkpoints`, `…/conflicts` (resolve), `POST /entries/{id}/leases` (take, renew, take over), `…/leases/release` | `drafts.*`. `drafts.list` and `drafts.discard` ([13](13-admin.md#edit-leases)): `POST /entries/{id}/drafts/discard` takes `locale` in the body and a checkpoint of each part first; `drafts.lease` and `drafts.releaseLease` take the locale and changeset in the body |
| Preview | `POST /preview-tokens` (a stack of changesets, optionally the shared drafts, a site, an expiry) | `preview.createToken` |
| Uploads | `POST /uploads` (streaming multipart; resumable [tus](https://tus.io/) uploads come after v1), `POST /uploads/from-url` (SSRF-guarded) | Returns a blob, which an asset entry references. `uploads.create` (multipart/form-data, one part named `file`; `201` with `{ blob: { sha256, size, mediaType, width, height, duration, name, createdAt }, created }`) and `uploads.get` (`GET /uploads/{sha256}`); from-url is not built in v0. `uploads.file` (`GET /uploads/{sha256}/file`, a blob's file or a transform within the unsigned policy, with `content.read`, for the admin's thumbnails of unpublished assets). `uploads.file`, sandboxed ([the catalog](#the-operation-catalog)); `@aronia-cms/client/authoring` returns it as a `Blob` |
| Sites | `GET /sites`, `GET /sites/{id}/tree`, `GET /sites/{id}/routes`, `GET /sites/{id}/resolve?path=` (including drafts) | `sites.list`, and `sites.tree` in a layer (the shared drafts or a changeset), paged as the Query API's tree, with each page's status, locales and leases. `sites.list`. `sites.tree`; with leases since M11-D |
| Plans | `POST /plans/apply` (multipart: plan + files), `POST /plans/check`, `POST /exports` → run | `plans.apply`, `plans.check`, `exports.create` |
| Search | `GET /search` (drafts included, permission-filtered) | `entries.search`, in a layer, [below](#searching-entries-and-the-authoring-tree) |
| Events | `GET /events?since=&entry=&changeset=&actor=&type=` | Audit and history. `entries.events` for one entry |
| Access (own) | `GET /access`, `PUT /users/me/preferences` | `access.mine` (the actor's effective permissions per site and type, and whether it may publish directly) and `users.setPreferences` (the person's language) ([13](13-admin.md#permissions-in-the-admin)). Both, and `users.invite`'s `language` |
| Access | `users`, `roles`, `grants`, `tokens`, `clients` (OAuth), `connections` (MCP and app sign-ins; revoke) | `users.list` (`GET /users`, by id, `after` and `limit`), `users.get` (`GET /users/{user}`: state, roles with their source, sign-in methods), `users.invite` (`POST /users`, 201; roles need `roles.manage`), `users.setRoles` (`PUT /users/{user}/roles`, the assigned roles), `users.disable`, `users.enable` and `users.delete` (`POST /users/{user}/…`; delete is destructive), all needing `users.manage` (or `roles.manage` for roles) with the `admin` scope; disable, enable and delete also need every permission the user holds (`refused`/`missingPermission`); `roles.list` (`GET /roles`). `users.list` takes `q` (up to 200 characters; a case-insensitive text in the id, email or name, `%` and `_` literal) and `state` (`invited`, `active`, `disabled`; anything else is `usage`/`badInput`), and each invited user's view has `invitationExpiresAt` (the latest unused invitation link's expiry, null when none is open); `users.revokeInvitation` (`POST /users/{user}/invitation/revoke`, idempotent: the user's unused invitation links stop working, the user stays invited with their roles, `user.invitationRevoked` when one was open; `conflict`/`userExists` for a user who has signed in; every permission the user holds); `users.setRoles` refuses (`refused`/`ownUser`) to take `roles.manage` (or `*`) away from the caller unless their other roles (configuration's, a provider's, stored grants) keep it. `users.setRoles`, `users.disable` and `users.delete` refuse (`refused`/`lastRoleManager`) to take `roles.manage` from the last who can give roles back when the local developer can't act: since M15-B3 a user who has signed in (not invited, not disabled) holding it through stored roles, or a user id a configuration grant gives it to that isn't a disabled user ([09](09-security.md#effective-rights)); a user's view names each linked provider in `signIn.providerNames` (beside the issuers in `providers`) and a provider role's provider in `roles[].sourceName` (the configured display name, else the authority's host). `connections.list` (`GET /connections`: your live connections, `ended` for revoked and expired ones too, `all` for everyone's with `tokens.manage`; each with its client, kind `cli`, `dynamic` or `metadata`, scopes, audience, end and last use; `after` and `limit`) and `connections.revoke` (`POST /connections/{connection}/revoke`: yours, or another user's with `tokens.manage` and every permission they hold); `clients.list` (`GET /clients`, `kind` `dynamic` or `service`; each `ClientView` carries `agent`), `clients.create` (`POST /clients`, 201: a service client with roles and scopes; its `arcs_` secret is returned once; an agent or the assistant that creates one registers an agent's client), `clients.rotateSecret` (`POST /clients/{client}/rotate-secret`: an agent or the assistant may rotate only an agent's client, else `refused`/`agentNotAllowed` before anything changes for a person to rotate; a person may rotate any, and the mark stays) and `clients.delete` (`POST /clients/{client}/delete`), all needing `tokens.manage` with the `admin` scope, a service client's roles within the actor's permissions; a client credentials token takes its client's agent mark and is refused `NoAgents` operations. `tokens.revoke` of another user's token and `users.invite` of an existing user also need every permission that user holds. |
| GraphQL | `POST /graphql/documents`, `GET /graphql/documents` | `graphql.registerDocuments` (`POST /graphql/documents`: trusted documents, each checked against the read schema as a request's document is, stored by the SHA-256 of its text; idempotent; one that doesn't check refuses the whole call, `usage`/`badDocument` with a pointer per document) and `graphql.listDocuments` (`GET /graphql/documents`: newest first, each checked against the schema served now, `valid` and `problem`; `text` for their texts), both needing `graphql.register` with the `admin` scope ([GraphQL](#graphql)) |
| Platform | `webhooks`, `jobs`, `runs` | `webhooks.create` (`POST /webhooks`), `webhooks.list`, `webhooks.get`, `webhooks.update` (`PATCH /webhooks/{id}`), `webhooks.delete`, `webhooks.test`, `webhooks.deliveries`, `webhooks.redeliver` (`POST /webhooks/deliveries/{id}/redeliver`); `jobs.list`, `jobs.get`, `jobs.run` (`POST /jobs/{name}/run`, 202), `jobs.getRun` (`GET /jobs/runs/{id}`) ([10](10-platform.md)) |

### Input limits

How large an operation's input may be is part of its definition (`MaxInputBytes`), so it is the same over HTTP and for the remote MCP server's tools, and `GET /operations`
(`maxInputBytes`) and OpenAPI (`x-aronia-max-input-bytes`) say it:

| Operations | Bytes of JSON |
|---|---|
| `plans.apply`, `plans.check`, `sync.push` | 30 000 000, or `Aronia:Plans:MaxRequestBytes` (both plan operations) and `Aronia:Sync:MaxRequestBytes` |
| `entries.create`, `entries.update`, `entries.replacePart`, `entries.addLocale`, `drafts.resolveConflicts`, `graphql.registerDocuments` | 16 MiB |
| Every other | 1 MiB |

- A larger body is `usage`/`tooComplex`. An actor who may not run the operation whatever its input is refused before the body is read.
- The web server's own limit (Kestrel's `MaxRequestBodySize`) follows the operation's on each request, so a raised setting is enough. A proxy in front has its own.
- A refusal of an input lists its first 50 errors, and says so in its `detail` when it has that many.
- A list's and a text's limits are in the input schema (`maxItems`, `maxProperties`, `maxLength`, from `[MaxItems]` and `[MaxLength]` on the input's property) and are checked before what is inside: a
  patch has at most 1 000 `ops`, and 2 000 paths in `set` and `unset` together; a token, a client or a user at most 100 scopes, roles, grants or groups; a
  changeset's title 500 characters and its description 10 000, a review's comment 2 000; a plan step's key 200.

Rich text has no byte limit of its own, but a node limit per part ([Field patches](#field-patches)). A body the server can't read (shorter than its
`Content-Length`) is `usage`/`badInput`, never a 500 (found by the large-content harness). JSON that isn't
well formed is `usage`/`badInput` too, for the whole request (a batch's or a GraphQL request's included), and so are bytes that aren't
UTF-8, half a surrogate pair (`"\ud800"`) in a string or a name, and a property given twice in one object. A tool call's
arguments are held to these rules by the MCP servers too ([08](08-agents.md#tools)). Uploads stream past it to their kind's own limit.

### Field patches

`PATCH /entries/{id}` changes a draft without resending the whole entry. Paths address components by key:

```json
{
  "locale": "en",
  "changeset": "0195…",
  "set":   { "heading": "Hello, world", "seo.title": "Hello", "sections[k:7Hq2].headline": "Welcome!" },
  "unset": ["summary"],
  "ops": [
    { "op": "insert", "path": "sections", "after": "7Hq2", "value": { "type": "faq", "fields": { "items": [] } } },
    { "op": "move",   "path": "sections", "key": "Mx91", "before": "7Hq2" },
    { "op": "remove", "path": "sections", "key": "Zr4k" }
  ]
}
```

`changeset` can be replaced by `"target": "shared"`, or left out (see [where a write goes](#concurrency-and-idempotency)).
Today a patch takes `locale`, `set` and `unset` (which restores a field's default) by path — top-level fields, plain
objects' fields (`seo.title`) and items of component lists and lists of plain objects by key, with their fields
(`sections[k:7Hq2].headline`, `links[k:l1].url`, or `sections[k:7Hq2]` to replace an item, keeping its key) — and
`baseRevision`, and `changeset` or `target`; `changes` reports each path, and every path a write result or
`changesets.diff` reports (except a list's `#order`, which ops change) can be sent back in `set`. A path inside a value
the patch also writes applies on top of it (`seo` and `seo.title` together: the object, then its field).
`ops` (insert, move, remove, as built in M3) are applied in order after `set`: each names a list (a component list or
a list of plain objects, also nested: `sections[k:7Hq2].items`), and `insert` takes a `value` (after or before a key,
or at the end; without a key, or with a null one, it gets a new key), `move` a `key` (after or before
another, or to the end), `remove` a `key`. They become a set of the whole list, so normalisation, references and
conflicts follow the same rules; an unknown key is `not_found`/`component`. A `set` inside an item of the list
(`sections[k:7Hq2].headline`) composes with them, applied on top of the list the ops make: it moves with its item, it
may address an item an `insert` adds with its own key, and one inside an item an op removes is `usage`/`badPath` (it
would be lost); the write reports the list once, its items and order compared with what was there. A dry run and the
real call may give different new keys. A list that `set` or `unset` names, or one inside a value `set` writes whole
(`sections[k:7Hq2]` with an op on `sections[k:7Hq2].items`), can't also take ops (`usage`/`badPath`). Conflicts are
detected per top-level field, so a component list counts as one field.

A matched-list write changes the entry's other languages in the layer written, as [03](03-content-model.md#components)
describes.

`components.extract` turns an embedded component (found by key anywhere in the entry's component fields) into a
shared component entry of its type (which must be standalone), and puts a reference to it in its place under the same
key; `components.inline` replaces a shared component reference with an embedded copy of its fields. Both write like
`entries.update` (shared draft, changeset, or an agent's changeset) and return `{ entry, component, path }`. On a
matched list both are done in every language the layer has, each language keeping its own texts, and `otherLocales`
names the other languages changed; extracting is refused when an invariant field of the shared type differs between
languages, as [03](03-content-model.md#components) says.
Rich text accepts the AST, or Markdown or HTML for agents and imports (`{ "$markdown": "## Intro\n…" }`, `{ "$html": "<h2>Intro</h2>" }`). Markdown is
converted losslessly for its subset, and the result reports what it couldn't express. The domain core
converts it (`Aronia.Content.Markdown`, the same parser as `fromMarkdown` in `@aronia-cms/richtext`, checked against the
shared fixtures in `tests/fixtures/richtext/markdown`) wherever a rich-text value is normalised, so every write, a
plan's step and the MCP and CLI get the same document; the result is then validated like any other document.
`{ "$markdown": … }` must be the only key and a string (`validation`/`fieldInvalid` otherwise). Constructs the schema
can't express (raw HTML and images kept as text, unsafe links without the link, table alignment dropped, quotes and
list items nested deeper than six kept as text) add a `markdownUnsupported` warning per kind, at the pointer of the
top-level block it ended up in (`/fields/body/content/2`), naming the kind and where it is in the Markdown (`html, at
line 3, column 84`; a tab counts as four columns). Markdown has no syntax for a link's `newTab`, so it never sets it. A directive (`:::callout{#k1 tone=tip}` … `:::`, see
[07](07-frontend.md#rich-text)) is a component node at the top level: its attributes set fields, `#k1` its key (without one it keeps the key of the
component in its place, [03](03-content-model.md#components)), and its body, parsed as Markdown, goes into the component type's first rich-text field (`fieldInvalid` at `…/attrs/body` when
the type has none or the directive sets that field too; a component node sent as the AST may carry `attrs.body` the
same way). A directive inside a list or quote, or one that isn't well formed, stays text (`directive`).
`[text](aronia:<entry id>)` is an internal link, `[text](aronia:<entry id>?<query>#<anchor>)` one with a query and an
anchor (and `aronia:$key` names a plan's entry: [08](08-agents.md#plans)); a reference error
for one adds its place in the source (`(Markdown line 3, column 5)`). **Limits:** a `$markdown` value is at
most 200 000 UTF-16 code units (`fieldInvalid` at `…/$markdown` beyond it), and Markdown that would convert to a
document of more nodes than what is left of its part's node limit (below), or larger than the conversion's output budget (4 000 000 units:
16 a node, a text node its text, 16 a mark plus a link's target, which bounds marks copied onto many text nodes), is
`fieldInvalid` at `…/$markdown` too; the conversion counts as it goes and stops at the limit, so a table padding
empty cells (4 250 characters that would make a 6.7 MB document) is refused before it is built. **The node limit is
a part's:** a variant, or the invariant part, holds at most `Aronia:RichText:MaxNodes` rich-text nodes (50 000 by
default) across all its rich-text values together: top-level fields, fields of components (nested ones too) and of
plain objects, components embedded in rich text, and directive bodies. A node is a document or any node in a
`content` list (a text node, a component node). A shared component's fields are its own entry's. The limit holds for
the part as a write leaves it: a write's values are checked against what is left once the values it keeps are counted
(what it replaces is freed), in field order, so the value that runs out is refused, found the moment a walk of the
input passes it and before anything is copied: `validation`/`fieldInvalid` at that value's pointer
(`/fields/sections/2/fields/items/0/fields/answer`). Every write is a patch (create, `PATCH`, `PUT` of a part,
resolving conflicts, restoring a version, plans, environment sync), so none can grow a part past it, however many
components or successive patches carry the nodes. Publishing checks the merged result too (a field-level merge can put
together fields two drafts each kept within the limit; `fieldInvalid` at the value where the count passes it). A part
that already has more (the limit was lowered) can still be written and published, but not grow: its limit is then
what it had. Conversion is linear in the
input whatever its shape (each parser, timing-checked on its adversarial fixtures; random HTML inputs check that all
text outside the excluded elements is kept, blocks never run together, and results pass the validator and a field's
allow-list). Every rich-text
document, Markdown or not, nests at most 20 levels deep (the document is level 1, a text node the deepest;
`fieldInvalid` with a pointer to the first node too deep), which keeps every document's JSON well inside
System.Text.Json's default depth with any envelope around it.

**HTML input (`{ "$html": "…" }`).** Wherever a rich-text value is written, HTML for imports is accepted too (`Aronia.Content.Html`
in the core; fixtures are in `tests/fixtures/richtext/html-input`). HTML is never stored (ADR 0007): it is converted to the document and validated
like any other write. `{ "$html": … }` must be the only key and a string (`validation`/`fieldInvalid` at
`…/$html` otherwise), at most 200 000 UTF-16 code units (`fieldInvalid` at `…/$html` beyond it), converted against
what is left of the part's node limit and the conversion's 4 000 000-unit output budget like Markdown
(`fieldInvalid` at `…/$html` when either would be passed). The conversion is linear in the input, reads the input
once, bounds its element tree in depth (64) and keeps the document within the validator's 20 levels; adversarial inputs
are timing-checked in `html-input/adversarial/cases.json` (including many attributes on one tag). Paragraphs,
headings (`h1`–`h6`, with an `id`), lists (`ul`/`ol` with `start`, `li`), block quotes, `pre`/`code` (a `language-…`
class), rules, tables (`thead`/`tbody`/`tfoot`, `tr`, `th`/`td`, `colspan`/`rowspan`), breaks (`br`), bold, italic,
underline, strike, inline code, sub- and superscript and links are the subset that maps onto the schema. Entities
decode with `WebUtility.HtmlDecode`'s named set and numeric references (including the whitespace references), and the
common semicolon-less forms (`nbsp`, `amp`, `lt`, `gt`, `quot`, `copy`, `reg`) decode too; unknown entities stay
literal, and CDATA text is kept. Attribute values decode `&colon;`, `&Tab;` and `&NewLine;` too, before a link's
href is checked. Whitespace collapses outside `pre`, and HTML whitespace is one explicit class; a line break or spaces
right after `br` keep no leading space, and blocks inside a heading are separated by a hard break when the field allows
it, else a space, while blocks inside `pre` separate by a newline and a block inside an inline element separates the
text after it from the text before it. Blocks inside an inline element keep that element's marks (a link too). Closing
a formatting element while another is open keeps the open mark on following text as browsers do; a new `a` closes an
open one; and `b`/`strong` with `font-weight: normal` (or `400`) is not bold. Head metadata tags read their attributes
like any tag (an apostrophe in an unquoted value does not swallow the document), and an optional `</head>` ends at
`<body>` or at the first element or text belonging to the body. `script`, `style`, `template`, `title`, comments,
`svg` and `math` give no text (`script`, `style`, `comment`, `element`); self-closing syntax counts only for `svg` and
`math`, which end there, while `script`, `style`, `title`, `template` and `textarea` consume their raw content until
their closing tag or the end, and `noscript`, `textarea`, `select`/`option`, `object` and `video` keep their fallback
text. `img` is skipped with a warning (`image`), with no upload or fetch. A link is always an external link (a safe
scheme or relative path by `Markdown.IsSafeHref`; never resolved to an entry, and `aronia:` stays unsafe); an unsafe
or empty href loses the link and warns `unsafeLink`, while an anchor without an href (such as `<a name=x>`) unwraps
quietly. A new link closes an open one; where a paragraph, list, table or other element opened inside the open one, that
stays whole and the inner link wins for its own text. A link's `target` (`target="_blank"` included) never sets `newTab` — it is off unless an author chose it in
the document or editor — and warns `newTab`; `newTab` is never made from HTML. Event attributes and `style` are always
dropped (`attribute`), including on `li`, `tr`, `td`/`th` and table captions and sections. A table's `caption` becomes
a paragraph before the table, and a `div` or `p` directly in a table or a row (or other stray content there) is
unwrapped into a paragraph beside it; an open `colgroup` closes at any start tag except `col`/`template` or at
non-whitespace text, an open `caption` closes before `tr`, `thead`, `tbody`, `tfoot` or `colgroup`, and `colgroup`'s
children convert too; nothing in a table the field doesn't allow is dropped. Any element rich text can't express is
unwrapped, keeping its text (`element`), and anything the field's `[RichText(Allow = …)]` doesn't allow is unwrapped or
dropped the way pasted HTML in the admin is (a heading or code block as a paragraph, a list, quote or table unwrapped, a
horizontal rule gone, a disallowed mark or hard break dropped/space; `disallowed`); a field that doesn't allow
paragraphs gets `validation`/`fieldInvalid` from the validator, never a server error. Every construct kept as text or
left out adds an `htmlUnsupported` warning per kind and name, at the pointer of the top-level block it ended up in
(`/fields/body/content/1`, including inside a wrapping `div` or `body`), naming what and where in the source
(`element div, at line 1, column 4`, a tab counts as four columns; names are cut to 64 characters). At most 100 issues
are listed per value, ranked with real losses (`image`, `script`, `style`, `comment`, excluded `svg`/`math`/`title`/
`template`) before lost links and disallowed constructs, then generic unwrapping (`element`, `nesting`), then dropped
attributes (`attribute`, `newTab`); each kind and name gets a slot before a duplicate of another uses one, with the rest
counted in a final `htmlUnsupported` warning; issues are otherwise in source order. `PUT …/parts/{locale}` replaces
a part's fields whole, and sending back what `GET` returned is a no-op.

`PUT /entries/{id}/parts/{locale}` is `entries.replacePart`: `locale` is `invariant` or a locale code,
`fields` holds the part's fields (missing ones go back to their defaults, which is a write of them: refused for a field
the actor may not change that has another value, so send it back; a field missing inside an object that is sent follows
[09](09-security.md#permissions); a field of the other part is
`unknownField`), and `baseRevision` (or `If-Match`) must be the current revision of the read in that locale
(`revisionMismatch` otherwise). It is a patch of every field of the part, so forking, references and conflict
markers follow the same rules. Computed values in input are ignored, in `PATCH` too: everything returned is accepted
back.

### References that won't be live

An optional reference to an entry that isn't live is `null` on the site, so a publish that leaves one empty is allowed and says so.

- **`refNotLive`** is a warning on `entries.publish`, `entries.validate`, `changesets.publish`, `changesets.schedule`, `changesets.validate`, `plans.apply` and a
  schema run, in dry runs and in real ones, and on a refusal too. Each has the published `entry`, the `path` of the reference in it (in rich
  text and components too), the `locales` it is in, and the `target`.
- **It is judged as the site is after the publish.** A target that goes live in the same publish gives no warning. One whose end time
  has passed when the changeset publishes, or is scheduled to, does, with that time in the message.
- **Only what this publish puts live is asked**, never what was live before.
- When the caller withholds personal data and the field of the entry the warning is about holds it, the warning stays without its `target`.

### Publishing entries together

`entries.publish` takes `with`, a list of other entries to publish from the shared draft together with the one in the path. It
is for work that only holds as a whole: a new page under a new section, or settings that require a page which isn't live.

- **One transaction, judged together.** Each entry goes through the checks it would alone (rights, approvals, grant limits,
  fields, routes, scheduled changesets), against a site where all of them are published. A parent or a required reference in
  the list counts as live if publishing it puts it there. Either all of it goes live or none of it.
- **One dry run, one confirm token.** The token binds to every entry named, so an edit to any of them after the dry run makes it
  stale.
- **The result** describes the first entry as before. Its `with` has one item for each other entry, in the order given: `entry`,
  `type`, `changes`, `published` and `unchanged`. An entry that is the same as on the site has `published: null` and
  `unchanged: true`, and doesn't stop the others. An entry named twice counts once.
- **Problems are collected** over all the entries, and each error names its `entry`. Checks of rights and fields come first, then
  routes, so an address problem may show only once the fields are right. A scheduled changeset that the publish would break is
  refused as a whole, since it may be no single entry's doing.
- **`locales`** is about the first entry. The others publish everything they have in the shared draft.
- **An empty list** publishes the entry alone, with `with: []` in the result and `entry` on each error.

Each entry gets its own version and `entry.published` event. The command line has it as `aronia publish <entry> --with <entry>`.

### Finding entries

`entries.find` (`GET /entries`) is the Authoring API's listing: entries as a layer has them (the shared drafts, or a
changeset's with `changeset`), drafts included, a page at a time. *As built*:

- **Statuses.** An entry's status in a locale is the one `entries.get` reports there: `unpublished` (not live: never
  published, or unpublished), `published` (live, with no draft changes in the layer) or `changed` (live, with draft
  changes). Live means the invariant part is published and, for a type with variants, the locale's variant too; draft
  changes are a draft of the invariant part or of that variant with changed fields. Each row carries `status` (its
  summary locale's) and `statuses` (`[{ locale, status }]`: each variant the entry has, published or drafted, or one
  with a null locale for a type without variants).
- **Filters.** `type`, `site`, `q` (title text in the source document the entry's title comes from: the layer's draft document when it exists, else the published one, and the shared draft for a shared-draft entry in a changeset; a document whose title is null or empty matches nothing, and does not fall back to an older published title);
  `locale` (entries with a variant in it, or of a type without variants whose site has it; it is also the summary's
  locale, and a locale no site has is `badInput`; it means that with every status, `scheduled` included);
  `status`: `draft` (some locale, or `locale`, is `unpublished`), `published`, `changed` (likewise), `scheduled` (a
  scheduled changeset has a draft of it, in `locale` or its invariant part when `locale` is given, or a structural change
  to it), `deleted` (the same as `deleted: true`; the two can't ask for different things); `editedBy`, `me` or an actor's id (an entry one of whose parts that actor last wrote: the part's
  draft in the layer was last saved by them, or, without a draft, its published version was published by them);
  `mediaType`, `image/png` or `image/*` (an asset whose blob field's file, as the layer has it, has that media type).
- **Sorts.** `sort` is `createdAt`, `updatedAt` or `title`, ascending, or descending with a leading `-`; the default is
  `-createdAt`, newest first. `updatedAt` is the last edit (below); `title` follows the language's alphabet: the stored
  key of the title in the summary's locale (`locale`, else each entry's default locale: its site's, the first site's
  for a shared entry; an entry not written in that one is summarised in the first locale it has, by code, and one with
  none in the view in the first it was last published in; the summary's `locale` says which), from the layer's draft
  document or the published one; a draft document that exists is the source even when its title is null, empty or only
  ignorable characters (it then has no title key). With a locale chosen a type with variants sorts by that language's
  rules; a type without variants keeps its entry's default-locale rules (as its stored row does); without one, by the
  language its title is shown in. Keys compare as bytes on both storages (docs/plans/sorting.md), so nb, nn, da, sv,
  fi, de and en have their letters' order and numbers sort by value. Entries without a title there (missing, null or
  empty) come last in either direction, by id in the same direction: a draft without its title field (an
  asset without one goes by its file's name, M14-B2; a cleared title is untitled). The entry id, in the same direction, breaks ties. The cursor
  (`next`) belongs to its sort and carries the key as well as the id: one passed with another sort, with an older
  key version (the tag is `title{SortKeys.Version}`, so a cursor from before #497 or another version is `badInput`),
  or with a key that isn't one (`SortKeys.IsKey`) is `badInput`. Cursors from before M11-A still read as
  `-createdAt`'s.
- **Rows** add `lastEdit: { at, by }` (the newest of the entry's drafts in the layer and its parts' published
  versions, its creation when it has neither), `scheduledAt` (when the earliest scheduled changeset that changes it
  publishes) and `deleted` (true for a deleted entry). an asset's row carries `asset` (its blob field's file as
  the layer has it: `sha256`, `name`, `mediaType`, `size`, `width`, `height`, `focalPoint`; `null` without a file), so
  a media library needs no read per asset, and a deleted tree page's row `unplacedChildren` (how many pages that aren't
  published name it as their parent, which it hides; counted for the page's deleted rows in one statement).
  `hasDraftChanges` is true when a draft of the entry in the layer changes a field. It is false for an entry that isn't
  live and has nothing drafted there: its shared draft moved into a changeset (`changesets.addEntry` with `move`) or was
  discarded, which leaves an empty one, or it was unpublished as it was. `status` alone can't tell these from a draft.
- **Shared drafts in a changeset's view** (*M15-A*). A changeset's view of an entry it holds no draft of is the
  published one, so an entry that was never published (its invariant part has no published version, now or before)
  has nothing there. Its row is read from its shared draft instead, marked `layer: "shared"`: its title, file
  (`asset`), locales, statuses and parent as the shared draft has them (`lastEdit` stays the layer's: its creation).
  The sort keys agree: the keys' published view, which a changeset's listing reads for the entries it doesn't touch,
  takes such an entry's titles from its shared draft document, and the walk over the changeset's own
  entries does the same for one it holds only a structural change of. One the changeset drafts only a part of (a variant,
  without the shared fields) has no draft document there, so its title key and `q` read the title fields the row reads: the draft's where it
  changed them, else those last published;
  `mediaType` reads the shared draft's file, and
  `q` searches the shared draft document's title for such an entry when no changeset draft document exists. A title
  sort reads those titles first in one statement and makes their keys in C# before the page's statement, so such an
  entry sorts by the key of the title its row shows. Once the changeset holds a draft of the entry
  (`changesets.addEntry`, or a write there), the row is the changeset's own and `layer` is absent. `entries.search`,
  `sites.tree` and where used summarise such entries the same way (below). The admin marks them "Shared draft only"
  with **Add to changeset** ([13](13-admin.md#changesets)). Locale and status filters still read the changeset's view
  (a never-published entry's variants aren't the changeset's). A changeset that records the entry's delete or
  unpublish doesn't fall back. In that view the entry is gone, so it isn't listed from its shared draft: not in
  `entries.find`'s rows or keys, `entries.search`'s shared side, `sites.tree` or where used. `layer` is an enum in the
  OpenAPI documents (`"shared"`, or absent).
- **Fields (`select`).** `select` is a comma-separated list of top-level field keys, or `*` for all, parsed with the
  Query API's projection syntax ([Paging, selection, filtering](#paging-selection-filtering)). Nested selections,
  per-type selections, image presets and reference expansion are refused (`usage`/`badSelect`, saying they aren't
  supported here). A key none of the asked types has (all entry types without `type`) is `badSelect`; a key only some
  have is absent from the others' `fields`. Each summary then carries `fields` with exactly the values `entries.get`
  returns for that entry in the summary's `locale`, with the same `changeset` and actor. Selected personal-data
  fields left out for the actor are named in `withheld`, only for the selected keys, as `entries.get` names them. A page loads only the leading entries whose stored drafts in the layers read
  and published versions fit 4 000 000 stored characters, and whose shared components do too, always at least one, and
  ends there with `next`. The selected
  fields of a page are bounded at 4 000 000 characters of JSON too: the entry that passes it is the page's last, at
  least one entry is always returned, and `next` continues after the last entry given, so every sort walks each entry
  once. `select` with `deleted` or `status: deleted` is `usage`/`badInput`, since `entries.get` doesn't read deleted
  entries either. The CLI's `aronia find --select` and MCP's `find_entries` (long rich text shortened as
  `get_entry` does) take it too.
- **Cost.** One statement finds a page (filters, sort and keyset position in SQL, with the schema facts it needs passed
  in: which types have variants, the blob fields' keys, each site's default locale); the page's entries and canonical
  routes are then read in bulk (`GetEntryInputsAsync`, one routes read) and summarised without further reads: no query
  per row, and no reference expansion without `select` (a plain summary needs none). Storage cuts each draft and version to what a summary shows (title fields, an
  asset's file, a reference its address goes by), so a list doesn't send or parse its entries' texts; `entries.search`, where used, `sites.tree`,
  `changesets.get` and `changesets.compare` read their entries the same way. Sorted by `updatedAt` or `title`,
  a page reads `entry_find_keys` ([05](05-storage.md)), the sort keys the content store keeps for each
  part an entry has, in two views: as the shared drafts have it, and as published (its status there, its title in the
  part's locale and in the locale the entry is summarised in, the entry's last edit). For one type, with or without `status`
  (`draft`, `published`, `changed`) and `locale`, a page is an index range read in the sort's order until the page is
  full, so its cost is the page plus the rows it steps over, not the type's entries (about 1 ms a statement and 3 ms an operation at 100 000 entries, flat from 10 000). In a changeset's view
  (`changeset`) the entries the changeset doesn't touch are read from the published view the same way, and the
  changeset's own entries (its drafts, structural changes and draft documents, and the entries made in it) are walked
  with their sort keys computed as the changeset has them, so the cost is bounded by the page plus the changeset's
  entries (about 2–3 ms a statement with 100 entries in it, 5–11 ms with 1 000). What the keys don't hold is checked on
  the rows walked: `site`, `q`, `editedBy`, `mediaType`, and `locale` for a type without variants (its site's
  locales); a filter that matches few of a type's entries steps over the rest. `scheduled` starts from the scheduled
  changesets' entries, so it costs those. Newest or oldest first walks the entries' creation index (`entries_created`)
  with the same checks, sort keys computed per entry.

### Searching entries and the authoring tree

`entries.search` is full-text search over a layer's view: the shared drafts (the default) or a
changeset's, drafts and entries never published included, filtered by type, site and locale, each
entry once with its summary (as `entries.find` gives one), the locale it matched in, whether the document that matched
is a draft (`drafted`), whether its title alone matches (`inTitle`), its rank and a snippet with the matches' offsets. `q` reads as a web search does (quoted
phrases, `or`, `-word`), up to 200 characters. Entries whose title matches come first, whatever their type, and the best match first in each part:
a long text that says a word often would otherwise outrank the page named by it. Draft documents get search documents of their own
(`draft_search_documents`), built by the search indexer from the same events as the published ones, so
a draft write becomes searchable after the indexer's interval, as publishing does for the Query API. A search reads the
layer's drafted documents from them and every other entry's from `search_documents`; each lookup is cut at the newest
1 000 matches per locale before ranking, and at the newest 1 000 titles that match, which an old page is found by however many newer
texts say the words. So ranking, snippets and summaries cost a bounded number of rows; the index lookup itself grows with the matches. The cursor is the last match's `inTitle`, rank and id. In a changeset's view an entry the changeset holds no draft of and
never published is searched in its shared draft's search documents (a third side per locale, cut the same way), and
its summary carries `layer: "shared"` ([Finding entries](#finding-entries)).

`sites.tree` is the authoring side of the Query API's [paged tree](#trees): a depth-first walk in pages of `limit`,
from the site's top level or from `root`, `depth` levels deep, over the layer's structure: the published placements,
the pages that aren't placed (never published, or unpublished) under the parent their shared draft names, among their
placed siblings by their draft sort keys, a placed page first at an equal key (the keys' `tree_parent` and `tree_key`,
M14-A2), and in a changeset's view the pages its moves and creates
put elsewhere (`moved: true`; read once, they are the changeset's size). A page already on the walk's path is stepped
over, so a loop of parents that a changeset's view can have (its move against a later publish, [03](03-content-model.md#entries))
lists each page at most once, and `effectiveVisibility` stops climbing at a page it met before. Unlike the Query API's single recursive
statement, it steps through sibling ranges (three index ranges cut at the page size each: placed pages, unplaced pages
with a draft key, and, keyless ones last by id) and asks which of each range's
pages have children in one statement, so a page costs a few statements per level it visits, never the tree's size. Each item is the page's
summary in the view (title, status, each locale's status, locales, URL, last edit), its depth, parent and whether it
has children. each item also carries `effectiveVisibility` (the requirements its published documents would
carry in the view: its own visibility, its type's minimum and every ancestor's, drafted changes in a changeset's view
included, ancestors above `root` read once per level), its own `visibility` (null when public) and `visibilityChanged`
(the view's changeset records a change of it, like `moved`); `entries.find`'s summaries carry `visibility` and
`visibilityChanged` the same way, and `entries.get`'s `sys.visibilityChanged`. The cursor is the last item's path from depth 0. With `count=true` the answer also carries `childCount`:
how many children the root has in the view (without a root, the site's top-level pages), what a changeset moves away
left out and what it puts there counted. It is counted over the same sibling ranges and stops at 5000 (`{ "count": 5000,
"more": true }`), so its cost is bounded too. Each item carries the page's live
edit leases (`leases`, read for the whole page at once), as `entries.get` (`sys.leases`) and `entries.find`'s rows do.
in a changeset's view a page that exists only as a never-published shared draft is summarised from that draft
(its title, statuses and locales), with `layer: "shared"`, as `entries.find` does.
an item's URL is its address in the view: the layer's draft route where its drafts give it one (a page never
published, a slug changed, a page below a rename or a move), read for the whole page at once, else its published route.

### Where used

`entries.whereUsed` reads the reference index a page at a time: `direction` `in` (the default:
entries that reference this one) or `out`, `limit` 1 to 200 (default 50) and the `next` cursor. What a page holds is
what the layer sees: references from published versions, and unless `published` the shared drafts' and the named
`changeset`'s (other changesets' drafts are their own work; a changeset that doesn't exist is `not_found`), never a
deleted entry's. For an unpublished part it holds what `entries.get` shows: the last published version's references
for the fields its draft in the layer doesn't change, and the draft's for the fields it does; an item from that version
has `published` and `draft` false. The entry is looked up in that layer too (*M14-B2*): one created in the changeset is
found there, and is `not_found` without it. Each item names its layer (`changeset`, null for the shared draft or a
published version) and carries the other entry's `summary` as the layer has it (the row `entries.find` would give:
title, type, status, address, last edit), read in bulk for the page. `required` is as the model has it now, not when
the reference was written.

Pages follow `(other entry, locale, draft, changeset, path, row)`: the row's identity ends the key,
since two references can agree on everything else (a rich-text field linking the same entry twice), and a page that
ended between them skipped one. `next` is signed (HMAC-SHA256 with the system key `authoring.cursor`) and bound to the
entry, the direction, `published` and the changeset, like the tree's cursors; one that doesn't verify, parse or belong
to the walk is `badCursor`. Incoming pages walk the partial index `reference_index_to_page` (over the rows that are
published, latest or drafts) from the cursor, so a page costs its own rows plus the rows the layer leaves out on the way
(other changesets' drafts, references from deleted entries), not every reference to a widely used entry; outgoing pages
sort the entry's own references. The CLI's `aronia refs` follows the cursor, in the current write target's layer
(`--changeset`, `aronia cs use`, or an agent's own changeset; `--shared` for the shared draft's view).

### Redirects

A site's redirects are of two kinds ([03](03-content-model.md#routes)): entries of the built-in `Redirect`
type, and what route history keeps when a page moves. Two operations read them together; writing one is writing an entry
(`entries.create`, `entries.publish`), and what a page left can't be written.

`redirects.list` gives them a page at a time (1 to 100, 50 by default): first the entries as the shared drafts (or a `changeset`) have
them, by address, each with `entry`, its summary as `entries.find` gives it; then the published history, by locale and path, each
with `movedAt` and `expiresAt`. An expired one is left out. One from history stays listed while a manual redirect
at its address wins over it, and answers again without that one. `origin` says which kind an item is: `manual` or `moved`. `from` is as it was written, and a prefix redirect's ends in `/*`. `to` is
the page (`entry`, `type`, `title`, `url`, and `live`, whether it is published where the redirect leads) or the address somebody wrote (`url` alone); it is `null` for a redirect with status 410 (gone).
Only the asked site's are given, and each entry's `rights` for an actor with a limited grant.

- `q` looks, case-insensitively, in the address (as it was written, and as a request for it is read, so `/blå` finds `/bl%C3%A5`) and in the target's title and URL, which is what the answer shows. No index holds
  that, so a page looks through at most 1 000 redirects: one can be short, or empty, while `next` is set, and a reader goes on with it.
- `origin`, `status` (as in `entries.find`, `deleted` included) and `editedBy` filter. What a page left has no status and no editor: with either
  it is left out, and `origin: moved` with either is `badInput`.
- The number of statements doesn't grow with the page: targets, titles and URLs are read in bulk.

`redirects.check` follows one address as a visitor would: a path, or a full URL whose host names the site (and with a host per
locale, the locale, which a path there needs as `locale`). Each step is the query engine's own answer, the one `resolve` gives, so the
two can't disagree; a query string and a fragment aren't looked at. `steps` has every address on the way, the end included, each with the
`redirect` that answers there (its `origin` is `manual`, `moved`, `fallback` for a page shown in another locale, `alias` for another host name, or `letterCase` when the address differs only in letter case) or the
`page`, with its `visibility` when only some may read it. A manual redirect with status 410 is a `redirect` step with status 410 and no `location`. `outcome` is how it ends:

| `outcome` | |
|---|---|
| `page` | A page answers at the last step. |
| `elsewhere` | Another site, whose answer isn't checked: nothing is fetched. |
| `loop` | Back at an address already passed, or more than 20 redirects, about where browsers give up. |
| `gone` | What was at the last step isn't published any more, or a manual redirect there answers 410 (gone). |
| `nothing` | Nothing answers there. |

What is asked is always the published site. A step's `waiting` is a redirect from that address that is drafted in the layer read and
not published as it is there: the one that would answer once published. There is none where a page answers, which
comes before every redirect, unless the changeset read takes that page away and has a redirect from that very address. A prefix of more than 50 segments isn't looked for. A `letterCase` step names the address that answered as `from` and has no `entry` for a page: its `location` is the page's canonical address, or, for a fallback route, where the retry sends the visitor (the fallback locale's URL with the fallback's status in redirect mode, the fallback route's own address with 301 in canonical mode).

## Query API

Published content only, shaped for SSR and CDNs. Every response carries `Aronia-Schema: <manifest hash>`. Tokens:

| Token | Prefix | Use |
|---|---|---|
| none | – | Allowed when the site's published content is public; returns entries with visibility `public` only |
| Read token | `arr_` | Read-only and site-scoped. It can unlock visibility groups (members-only content) and private sites. It is meant for servers, never browsers. A request can narrow its groups to the visitor's with `Aronia-Visitor-Groups` (below). |
| Preview token | `arp_` | Short-lived and signed. It names a stack (changesets, optionally the shared drafts), a site and an expiry, and turns on the preview overlay and `Cache-Control: private, no-store`. |

([09](09-security.md#visibility-m20)); the first two are built, fields too, assets are planned:

- **`Aronia-Visitor-Groups: members, staff`** narrows a read token's groups to a visitor's for one request: a subset of
  the token's groups (`usage`/`badInput` otherwise), an empty value for a signed-in visitor in no group. Without it the
  token reads with all its groups. The response is `private` with `Vary: Authorization, Aronia-Visitor-Groups`.
  `signedIn` is a signed-in visitor in no group too (HTTP clients drop an empty header), and
  `public` alone a visitor who isn't signed in (public content only, read through the token); a preview token ignores
  the header.
- **`restricted`.** `resolve` and reading an entry by id or path answer a problem with the reason `restricted` when the
  entry is live but the reader isn't admitted (`unauthenticated`, 401, without a token or visitor groups; `refused`,
  403, otherwise), with the visibility it needs (`visibility: ["members"]`). Everything else leaves the entry out as
  now. GraphQL reports it as an error with `extensions.code: "restricted"` and the same `visibility`.
  The `visibility` is the effective one, a list of requirements that must all hold (`[["members"]]`), and
  the problem is `no-store`; a fallback route leads to the page, which then says `restricted`. A route-history
  redirect, also from the old address of a restricted fallback page that later got its own variant, carries the new
  address to anyone, and following it to the page says `restricted`.
- **Fields with a visibility** are left out of documents for readers they don't admit, at every path (expanded
  references, batch, GraphQL, typed reads); `where` and `sort` on one are `usage`/`fieldHidden` for such a reader, and
  `select` leaves it out. In the GraphQL schema such a field is nullable. Omitted from every
  shaped document (search hits, trees, `resolve` and stubs included); a preview reads group fields but never a
  `Visibility.Nobody` field; an answer carrying such a field is `private`, and so is a listing or count whose
  `where`, `sort` or `by` uses such a field for a reader it admits (one that only reads public fields with public
  filters and sorts stays shareable); never in a search index.
- **Restricted assets' URLs** in answers are signed and expire ([09](09-security.md#visibility-m20)).

### Endpoints

| Endpoint | Purpose |
|---|---|
| `GET /sites` and `GET /sites/{site}` | The served sites ([below](#sites)): locales, URL strategy, the **origin** (per locale too) and whether search engines may index each, from the environment's configuration |
| `GET /sites/{site}/resolve?path=/en/news/hello[&locale=]` (or `GET /resolve?url=https://…` to pick the site by host) | **The catch-all route.** Returns `{ kind: "entry", entry, route, breadcrumbs }`, `{ kind: "redirect", location, status }` or `{ kind: "gone", locale }` for a path gone for good (410); a missing route is a 404 problem. `locale` names the locale the path is in: required on a site with a host per locale (`usage`/`missingLocale` without it, since every locale's root is `/`), elsewhere the locale looked in (the path's prefix says it otherwise). A redirect to a path carries `locale` (the locale the path is in), and a page served from its fallback's content `route.canonical` with `route.canonicalLocale`, so a front end puts each on its locale's origin. `breadcrumbs` lists the ancestors' stubs (title and URL) from the tree, or from the anchor for anchored routes. `kind` is an explicit, typed discriminant, so frameworks branch on it. Redirects are returned, not followed, because the front end owns the HTTP response. |
| `GET /entries/{id}?site=&locale=&select=` | One entry |
| `GET /entries?site=&type=&locale=&where=&sort=&limit=&cursor=&select=&count=` | Listings |
| `GET /entries/counts?site=&type=&by=&locale=&where=&limit=` | How many entries have each value of one field ([below](#counts)) |
| `GET /sites/{site}/tree?root=&depth=&limit=&cursor=&select=` | Navigation trees, a page of a depth-first walk at a time |
| `GET /sites/{site}/singletons/{type}?locale=&select=` | Settings, header, footer |
| `GET /sites/{site}/routes?locale=&limit=&cursor=` | Every route with `lastModified` and `alternates`, a sitemap feed for sitemaps and static builds |
| `GET /search?site=&locale=&q=&type=&where=&mode=fts\|semantic\|hybrid&select=` | Search |
| `GET /feed?site=&since=` | The **change feed**: published upserts and removals since a cursor (`since=latest` starts at the end of the log now), for incremental static builds, external indexes and the Astro content layer |
| `GET /assets/{id}/{filename}?w=&h=&fit=&fmt=&q=&fp=&sig=` | Assets and image transforms ([10 Platform](10-platform.md#media)) |
| `GET /preview/stream` (preview token) | SSE: "changeset X changed entries […]", for live preview refreshes |
| `GET /batch?q=…`, `POST /batch` | **Several queries in one round trip** ([below](#batch)) |
| `GET /schema` | The manifest (public or token-protected, per configuration), for codegen in other repositories |
| `GET /graphql?query=&operationName=&variables=`, `POST /graphql` | *M9-B1*: GraphQL on the same engine ([below](#graphql)) |
| `GET /graphql/schema` | the GraphQL schema as SDL, what the model build commits as `aronia.graphql` |

A resolved page today:

```json
{
  "kind": "entry",
  "entry": { "id": "0195…", "type": "article", "locale": "en",
             "sys": { "site": "main", "version": "0195…", "status": "published", "title": "Hello", "url": "/hello",
                      "alternates": {}, "createdAt": "…Z", "updatedAt": "…Z", "publishedAt": "…Z",
                      "firstPublishedAt": "…Z", "parent": "0195…", "requestedLocale": "en" },
             "fields": { "slug": "hello", "heading": "Hello", "summary": null, "body": { "type": "doc", … }, "publishedOn": "2027-03-01" } },
  "route": { "site": "main", "locale": "en", "path": "/hello" },
  "breadcrumbs": [ { "id": "0195…", "type": "article", "sys": { "title": "Home", "url": "/", "locale": "en" } } ]
}
```

Against the sample site (a `aronia-test` block: the test suite runs it, [11](11-dx-testing.md#docs-as-tested-artifacts)),
a page, a redirect from a path its page no longer has, a listing with `select` and `sort`, and a path nothing holds:

```http aronia-test
GET /api/query/v1/sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes
# => 200 "heading":"Layering for autumn hikes"

GET /api/query/v1/entries?site=main&type=article&select=heading,publishedOn&sort=-publishedOn&limit=2
# => 200 "publishedOn":"2026-10-14"

GET /api/query/v1/sites/main/resolve?path=/no-such-page
# => 404 "reason":"route"
```

It carries `Cache-Control: public, max-age=0, s-maxage=60, stale-while-revalidate=300`, a `Cache-Tag` header with
`e:{id}`, and an `ETag` computed over the whole body, so it changes when the breadcrumbs or a read-time upgrade
change, not only the document. A document
published under an older manifest is served in the current manifest's shape (missing fields get their defaults,
values stored under a renamed field's earlier key read as the field), and a renamed field's earlier keys are served
beside it with the same value, as deprecated aliases, while `[RenamedFrom]` stays ([ADR 0021](../adr/0021-schema-expand-contract.md)).

Resolve as built matches a path in the locale its prefix names: a canonical route (a full path, or the longest
anchor prefix and the rest below it), then a fallback route, then a manual redirect, a redirect from route history,
then the longest prefix redirect. A redirect is `{ "kind": "redirect", "location": "/new", "status": 301 }` (HTTP 200,
with `Cache-Tag` naming the target entry and `r:{site}:{locale}`; a manual redirect's response also names its own
entry, `e:{id}`, so removing it purges the answer). A manual redirect with status 410 is `{ "kind": "gone", "locale": "en" }`
(HTTP 200, tagged `e:{id}` and `r:{site}:{locale}`), not a 404 problem and not a redirect; a page published at its path
is served there, as for any manual redirect. A prefix redirect's location ends with what the visitor's URL
has below the prefix, as it was written there: `/old/a%3Fb` leads to `/new/a%3Fb`, `%2541` stays `%2541`, and a stray `%` or a
byte that isn't UTF-8 is left. When the path matched only by letter case and the target is on this site, the rest is
instead lower-cased after decoding once and percent-encoded again (`/Y/%C3%85%41` leads to `/new/%C3%A5a`, and a percent
sign that is part of the address itself stays encoded: `/Y/%252Fx` leads to `/new/%252Fx`); when the target
is another host, it stays as asked. A prefix redirect whose target is at or below its own prefix does not answer paths at
or below that target: SQL leaves them out for exact lookups, and the engine applies the same rule to a retry and an
own-origin absolute target. Publishing a manual prefix redirect like that (for example `/files/*` to `/Files/new`) is allowed and harmless: `/files/a`
leads once to `/Files/new/a`, and a retry of a path at or below the target misses instead of adding another segment. What
can't stand in a URL's path (a control character, a space, a letter outside ASCII, a backslash) is percent-encoded. Every way to resolve (`resolve?path=`, `resolve?url=`, a batch's `resolve`, GraphQL's, the typed reads'
and the Razor front end) matches the path **decoded once**, as a web server decodes it, a query string or fragment cut off:
`/bl%C3%A5b%C3%A6r` finds the redirect from `/blåbær`, and `/old%20page` the one from `/old page`. `%2F` stays (so `/a%2Fb` is never the
page at `/a/b`), and so do bytes that aren't UTF-8, so `/a%252Fb` is matched as `/a%2Fb` is. `%3F` and `%23` are characters of the path, and
nothing is at one with a dot segment or `%00`. A manual redirect's `from` accepts any path, dots and upper case included (`/v1.2/Old-Page`), and is read the same way
([03](03-content-model.md#as-built-m2-d)).
`resolve?path=` takes the rest below a prefix as written in a URL, so a front end sends the path of the request's URL (Astro's adapter does) or one that keeps what is
encoded in it for a reason (TanStack's router leaves `%3F`, `%23`, `%25` and `%2F`); from a path decoded all the way it can't be
told, and `%41` in one is an `A`. A control character in a stored address is left out, and the address is otherwise as it was
written. A path whose page isn't live any more is a 404 with
reason `gone`, and a path that never had a route a 404 with reason `route`. In a site's `canonical` fallback mode the
fallback locale's document is returned with `route.canonical`, read in the locale of its route (its references and
breadcrumbs follow that locale's reading chain). `sys.url` and `sys.alternates` come from the routes
when read (so they follow anchor moves), and so does every reference stub's URL. A mounted page's breadcrumbs are its
mount page and that page's ancestors. On a site whose paths name their locale, a path without `locale` that matches
nothing in the locale it names is looked up in the site's other locales' redirects (manual, route history and prefix
redirects only, never their pages), in one statement: a path that belonged to another locale before the site's default
locale or URL strategy changed still redirects. Only a redirect at a path in the requested path's own locale counts, never
a prefix redirect at `/` (another locale's old root would catch every miss); when several locales have one, the first in
the site's order of locales wins. The redirect carries the locale it was found in, and a miss is tagged with every
locale's `r:{site}:{locale}`.

A path that matches nothing exactly, and has an upper-case letter or a first segment that is a locale prefix in another
letter case, is looked up a second time folded in C#, on both storages and never in SQL, with the same indexed lookup and
the same rules: `/About` answers a 301 to a page's canonical address `/about` (`{ "kind": "redirect", "location": "/about",
"status": 301 }`), and `/Old-Page` after `/old-page` moved leads straight to the new address in one redirect. The path is
lower-cased with the invariant culture; when the site's paths name the locale and the first segment matches one of its
locale prefixes ignoring case, that prefix is written the way the site writes it and looked up in that locale, so with
locale `nb-NO` both `/nb-no/veileder` and `/NB-NO/VEILEDER` answer a 301 to `/nb-NO/veileder`. A site whose default locale
has no path prefix (`localePrefixExceptDefault`) has no prefix for that locale to rewrite. The second lookup follows what
it finds as an exact lookup would: a manual redirect keeps its status and target, a 410 stays gone, and a prefix redirect
keeps the rest below its prefix so it sends the visitor where the exact lower-case address would: on this site the rest
is lower-cased after decoding once and encoded again (so `/Y/%C3%85%41` reaches `/new/%C3%A5a` in one redirect), and when
the target is on another host the rest stays as it was asked. A fallback route keeps its own status and target: in
redirect mode it answers with the same status as the exact address and straight to the same fallback-locale URL, and in
canonical mode it answers a 301 to the fallback route's own address. The retry may never be more permanent than the exact
address. It runs only after the exact lookup found nothing: a live page, a manual redirect or a 410 (exact or prefix), and
an earlier address in route history all win first, so `/About` with a manual redirect from `/About` goes where the editor
said. A page is never served under the other case. A retry that finds something leading back to the path asked (compared
as asked after decoding, including for an absolute URL on one of the site's own origins) is a miss, and so is a prefix
redirect whose target is at or below its own prefix and at or below the path asked as written (own-origin targets
included): a retry does not loop through itself, and a missing `/Files/Readme.PDF` under `/letters/*` to `/Letters` answers
404 directly instead of taking one more hop to `/Letters/readme.pdf`. A direct manual redirect whose target differs only
in letter case is allowed at publish for a static file or another app to answer, while a chain through another redirect
back to its own path is refused as `redirectLoop`. That loop check runs when a redirect is published; unpublishing a
redirect in a chain can leave a loop among the remaining redirects (for example `/B` to elsewhere, `/a` to `/B` and `/b` to
`/A`, then unpublishing `/B`, leaves `/A` and `/B` redirecting to each other). The answer carries `r:{site}:{locale}` for every locale involved (the asked path's locale too when the
retry found something in another locale, and `e:{entry}` for a page) so publishing a page there purges it; a miss with
upper case carries the tags of both the exact and the folded lookup, including both locales on a site whose paths name
them. A stored path whose upper case is anywhere but in a locale prefix as the site writes it (a manual redirect's `from`,
an old address) is found only as written: the retry compares against stored paths as they are, so `/old` does not find a
redirect from `/Old`. The lookup is the same on `resolve?path=`, `resolve?url=`, a batch, GraphQL, the typed reads, preview
stacks (draft routes and a stack whose page moved included) and `LeadsSomewhereAsync`, so statistics' missing pages leave
such an address out; `redirects.check` marks the step `letterCase` without an entry when a page answered, and the admin
and CLI say so. The CMS's reserved addresses are unaffected: `/Admin` is still the CMS's where it
shares a host name with a site.

A page takes three round trips to Postgres and one connection at a time: its route; its document with its routes (and the route of the
page it is mounted on); then what it references with its breadcrumbs. Each deeper `select` of a reference adds one, and a preview
stack a few to match the path. A normal hit costs nothing more. A miss with upper case does the same lookup twice: on a
site of one locale its first miss is two round trips (the canonical lookup, then fallback and redirect together, three
queries), and the retry sends its canonical, fallback and redirect queries together in one batch (one round trip, three
queries), so an upper-case 404 is three round trips and six queries against two and three for a lower-case one there (a
site whose paths name the locale and has others adds one cross-locale redirect check to each lookup). A listing takes two: its documents, then what they reference with their routes. On a site with field
fallback either takes one more when a localized field of a document is empty (and so does each deeper level where one is): the documents it
falls back to are read before the references, which can be theirs. With `count=exact` a listing takes one more, the end of the transaction that gives the documents and the count one
snapshot, and so does a search with snippets or by vectors, whose settings need one. Preparing a lookup takes one too, once per
connection ([02](02-architecture.md#kept-plans)). Reads that need nothing of each other are sent together (`IQueryStore.TogetherAsync`)
rather than on several connections, so a small pool can't run dry.
SQLite has no round trips and makes them in order.

### As built (M4-A): the query engine and the REST endpoints

Every Query API read goes through the **query engine** (`Aronia.Query.QueryEngine`, in the domain core, with no HTTP in
it): a request is checked against the manifest, turned into a plan (`DocumentQuery`: source, site, locale chain, types,
`where` predicates, `sort` keys, keyset position, visibility, limit) that storage compiles to explicit SQL, and the
documents found are shaped (upgraded to the current manifest, field fallback, `select`, reference expansion, URLs from
the routes) with their cache tags. Plans don't depend on the source: published reads use `published_documents`, and a
preview stack supplies its own relation to the same SQL. The REST endpoints are declared once (route,
parameters, engine call), and the routes and the OpenAPI document are generated from that list.

| Endpoint | Returns |
|---|---|
| `GET /sites/{site}/resolve?path=&select=` | As above, with `select` applied to `entry` |
| `GET /entries?site=&type=&locale=&where[…]=&sort=&limit=&cursor=&select=&count=exact` | `{ items, next, total? }`; `type` takes one type or several, comma-separated |
| `GET /entries/{id}?site=&locale=&select=` | The entry in the locale, or in the first locale of its chain where it is live (`locale` is what was served, `sys.requestedLocale` what was asked) |
| `GET /sites/{site}/tree?root=&depth=&locale=&select=&limit=&cursor=` | `{ items: [{ …entry, depth, hasChildren }], next, meta: { treeVersion } }`: a page of a depth-first walk from `root` (the site's root page by default) down to `depth` levels (unlimited by default, at most 64), at most `limit` items (default 50, at most 500); see [Trees](#trees) |
| `GET /sites/{site}/singletons/{type}?key=&locale=&select=` | The site's singleton (a keyed one, such as a menu, with `key`); `404` (`not_found`/`singleton`) when none is published, `usage`/`unknownType` for a type the site doesn't allow (`[AllowedIn]`), as a listing of it there answers |
| `GET /sites/{site}/routes?locale=&limit=&cursor=` | `{ items: [{ path, locale, id, type, lastModified, alternates }], next }`: canonical routes (fallback routes left out), a sitemap feed by locale and then entry id, not by path: each page is one range of the canonical-routes index after the cursor, each route's anchored full path and document read for that route alone, so a page costs the same at any site size (about 2 ms for 500 routes of 100 000, in a locale or across all). Routes of pages the reader can't see are left out. A preview stack merges the published routes no layer touches with its own routes, each in that order and limited on its own. For a tree of the site, walk the tree endpoint |
| `GET /feed?site=&since=&limit=` | `{ items: [{ kind: "upsert" \| "remove", id, type, locale, at }], next, more }`: for every entry whose published state changed since the cursor (read from the event log, so a late commit is never skipped), an `upsert` per site locale where it is live now and a `remove` where it isn't, was ever published in that locale and the reader could read it before (as it was last live, its parents' visibility then included, or before a visibility change among the events read: `entry.visibilityChanged` carries the `previous` effective visibility, `null` for an entry that never was live): an entry the reader never could read isn't named. When it can't be told (an event without `previous`, which an older host wrote) the `remove` is kept. A variant never published gets no `remove`, a type without variants goes by its invariant part, and when that can't be told (the entry's parts can't be read, or the host doesn't know its type) the `remove` is kept. `since=latest` starts at the end of the log now: `{ items: [], next, more: false }`, where `next` is the cursor after the last event of transactions finished before every transaction in flight (a cursor is signed text, so the word can't be mistaken for one). A page whose URL moved without its own publish is named too: a tree page's descendants when its route changed (the `moved` of `entry.published` and `entry.moved`), and every page below an anchor (a mount page or a reference prefix) that moved, whether a publish moved it or a schema plan did (a pattern's literals before a reference segment changed: `schema.applied` carries the anchors' tags). The entries that refer to a changed entry are named too when its title or URL they show changes (including going live, being unpublished or deleted) or its visibility changes: their published answer shows its stub, or null for it, and changed with it. A response names at most `limit` entries: an event naming more (a parent with thousands of descendants, a moved mount, an entry with thousands of referrers) is named over several responses, `next` resuming inside the event after the last entry named (in id order) and `more` true, so a response's size and cost stay bounded. An id is named once per response, but may be named again in a later response when several events of one publish name it (its own event and `changeset.published` can both carry an anchor's tag): consumers treat items as idempotent upserts and removes. The feed reads only each entry's type, site, its parts' first publish times and its visibility, never its documents. A cursor read before a reset (`system.reset`, whose `content.reset` the log starts with) is refused with `usage`/`badCursor` once the read reaches that event: the feed names none of what the reset deleted, so a reader reads every route again and the feed from the start (`@aronia-cms/astro`'s loader does). A cursor from before the database was restored on another Postgres server is refused too ([10](10-platform.md#event-log)). `next` is always set; `Cache-Control: no-store` |
| `GET /health` | `{ status: "ready" \| "schemaPending", schema, readSchema }`, always 200 |
| `GET /openapi.json` | The Query API's OpenAPI document |

`site` may be left out where the host serves one site. Unknown query parameters are `usage`/`badInput` on every Query API read except `health`, which ignores them so that a probe's own query can't make it fail, and asset files, which answer `usage`/`badTransform`. On `GET /resolve?url=`, the error hints to percent-encode the URL: one whose own query string isn't encoded spills its parameters into the request.

- **Listings** read the site's documents (its own and shared entries) in the requested locale. With a fallback chain
  (any locale but a site's default), each entry is served in the first locale of the chain that has its document
  (entry fallback), and filters and sorting apply to what is served. So a listing in `nb` also has the entries that
  only `en` has, served in `en` (their `locale` says so); to keep only entries with content in the requested locale,
  filter on it: `where[locale]=nb` (`where: { locale: "nb" }` in the typed client, `.Where("locale", "nb")` in C#).
  Without `sort`, the newest published come first.
- **`select`.** Entries always carry `id`, `type`, `locale` and `sys`; `select=sys` returns no fields. A field selected
  with a sub-selection is expanded: a reference, reference list, internal link or asset becomes the full entry (shaped
  the same way), a plain object or component list is projected (`sections{...hero{headline},...faq{items}}`, or fields
  common to the allowed component types), and so is rich text that embeds components (`body{...factBox{*,source{name}}}`, M19-B:
  the document itself always comes whole, and a component type that isn't named comes back without fields; GraphQL
  returns rich text whole). Inside a component field or rich text, `*` keeps the component types not named whole
  (`sections{*,...hero{headline}}`: a named type gets its own selection only). Expansion goes at most three levels deep (`badSelect` beyond) and costs one
  batched lookup per level. `hero:card:wide` adds `presets: { card, wide }` to an asset stub; preset names come from
  the manifest (`[ImagePreset]` on the model class, 04), and their URLs are the file's URL with `&preset=`. Unknown fields,
  presets and component types are `badSelect`, naming what is allowed. Where the type is learned only when the entry is
  read (`resolve` by path or URL, an entry by id), a field is checked against every type the read may return, as in a
  reference to several types or a listing of several: a field the found entry's type lacks is left out of it, and a
  field no such type has, or a sub-selection none of them accepts, is `badSelect`. A catch-all route can so select `heading,author{name}` whatever page it lands on.

  When `select` names fields (rather than `*` or no selection), storage cuts the returned documents to the selection
  before they reach the shaper: a `DocumentFieldCut` per entry type holds the selected fields' stored read keys (their
  aliases and earlier or newer keys) and the type's computed values, omitting fields whose visibility doesn't admit the
  reader; every other top-level key (`id`, `type`, `locale`, `sys`) stays whole, and unselected field values are neither
  sent to the host nor parsed by the shaper (storage still reads and rewrites the stored JSON server-side to filter it).
  Listings, single entries, singletons, resolve, trees, search hits, preview stacks and
  overlays, webhook delivery documents and field-fallback lenders all use it; `where`, `sort`, keyset paging and counts
  still run on the whole stored document. The shaper parses and upgrades only the selected keys (so older and
  pending models are served the same), and unselected fields receive default nodes only for the upgrade and
  are dropped before the response. A search snippet comes
  from the text kept with the search document, whatever is selected ([10](10-platform.md#search)); a document read for it where none
  is kept is internal, never returned in `fields`. Reference stubs are cut
  to what they show; selected/expanded whole reference documents are still read whole. A computed value's
  key can be selected in REST and in GraphQL (it is an output field of its type) too, and returns its stored value;
  it is a stored field like any other, with its own visibility where it declares one
  ([04](04-schema.md#computed-values-rules)) and none from the fields it is computed from, so a
  hidden input doesn't make the answer restricted or private. Its inputs are never read or returned for that
  selection. A typed selector that reads a computed property takes that same stored value; only the computed field
  and the other selected fields are read, with visible fields kept as **computed inputs** only when a pending plan
  has not stored the new computed key yet (their getter fallback uses them, they are trimmed from the returned
  `Document`, and hidden fields are never named or read as inputs; visible fields an `Include` returns whole stay
  returned). A typed query also applies the reader's declared component-view includes to its components. Field fallback
  checks only selected fields and reads the lenders' documents cut to the union of every candidate's selected keys for
  the type in storage too (whole for the type if any candidate includes every field): a restricted lender that only
  has a value for a field no candidate selects isn't sent to the host or read by the shaper (storage still reads and
  rewrites its stored JSON server-side), and it no longer makes the answer restricted, so an answer that would
  otherwise be publicly cacheable stays so (while one that takes a selected field's value from a restricted lender is
  still private).
- **`where`** takes bracket syntax over REST and the same structure as JSON (for batch): a field maps to a value
  (equality) or to operators; `and`/`or` take lists, `not` an object. Content fields must be `[Filterable]` in every
  queried type (a content-field filter needs `type`); values are typed by the field (`usage`/`badInput` otherwise). A text
  holding U+0000, and a number with more than 131072 digits before the decimal point or 16383 after it, are `badInput`
  too, on either storage: Postgres can't hold them.
  Operators by kind: text and slugs `eq ne in nin gt gte lt lte exists startsWith containsText match`; numbers, dates,
  times, instants and enums the same without those three; decimals and booleans `eq ne (in nin) exists`; references and assets
  `eq ne in nin exists` (by id); reference lists and lists `contains` (every value given) and `exists`. System fields:
  `id` (the entry's own; `eq ne in nin`, so `where[id][in]=…` reads a set of entries by id, up to 100), `type`,
  `locale` (`eq ne in nin`), `parent` (and `exists`), `ancestor` (`eq`, through the placements' tree paths;
  a preview stack reads the tree publishing it would leave, from the ancestor down at any depth, and a page that its
  layers' moves put in a cycle is in no tree, so nothing matches below it), `publishedAt`, `updatedAt`, `createdAt`,
  `firstPublishedAt` (comparisons). `folder` is `notSupported` until the library has folders. `match` takes
  web-search syntax (at most 256 characters, as `q`; longer is `usage`/`badInput`) on a `[Filterable]` text or slug field, in the document locale's text-search configuration
  (computed per row, so it also matches drafts in a preview). `startsWith` and `containsText` compare
  `NFC(simple case fold(NFC(x)))` (Unicode 16.0.0): case and normalization ignore, accents stay distinct, `%`, `_` and
  `\` are ordinary, missing never matches. `containsText` takes 1–256 characters (null, empty, non-string, NUL and
  several values are `usage`/`badInput`) and refuses lists of text (`notFilterable`); both scan the type, up to tens
  of thousands. `instant` values compare as stored UTC. A disallowed field or operator is `notFilterable`, naming
  filterable fields.
  `search` takes the same `where`: content fields must be `[Filterable]` in the searched types (with `type`; system
  fields alone without one), a field a reader isn't admitted to is `fieldHidden`, and a filter on a field with a
  visibility makes the answer private as in a listing.
- **`sort`** takes up to four keys: `[Sortable]` fields (not decimals or references) and `publishedAt`, `updatedAt`,
  `createdAt`, `firstPublishedAt`, `title`. A name is the content field when that field is `[Sortable]` in every
  queried type; otherwise the system field with that name, if any; otherwise refused. So a type whose own `title`
  field isn't `[Sortable]` sorts `title` by the entry's title, and if that field later becomes `[Sortable]`, `sort=title`
  sorts by the field. The entry id, ascending, always breaks ties. Missing values sort last ascending and first
  descending; `null` or empty text counts as missing for `title` and every `[Sortable]` text field
  (`nullif(sort_keys ->> 'field', '!!')` on Postgres and SQLite, the key indexes' expression);
  other content fields are read as `NULLIF(doc->'fields'->'key', 'null')`, the expression their value indexes
  are built on. Both directions are served by the indexes.
- **Paging** is keyset: `next` is an opaque cursor, encrypted and authenticated (AES-GCM, keys derived from `Aronia:Query:CursorKey`, the same on
  every replica; unset, a random key kept once in the system schema's `system_keys`, shared by every replica):
  it can go in a page's link without saying anything of its row another reader may not see, and a position always gives the same cursor. It binds site, locale, types, `where`, `sort` (`where` canonicalized: object keys sorted at
  each level, arrays in order, so one filter from a query string, a POST body, a GraphQL literal or GraphQL variables shares its cursors); a language-key sort (system `title` or a `[Sortable]` text field) adds the key version to the fingerprint, so another version is `badCursor`. A cursor
  sent with another query, altered, or with values not fitting the sort keys (a title or text field key not made by
  `SortKeys.IsKey`, or a feed, routes or tree position that doesn't parse) is `badCursor`. `limit` is 1–500, default 50. `count=exact` adds `total`
  from the same snapshot.
- **Caching.** Every JSON body carries `meta.cacheTags`, the same tags as the header (`Aronia:Cache:TagHeader`, default
  `Cache-Tag`). Entries whose fields or system data are returned (items, tree nodes, expanded references, shared
  components) add `e:{id}`; stubs add none (their anchored URLs add `a:{anchorRouteId}`); listings add
  `l:{site}:{type}:{locale}` per queried type (every type without `type`); trees, routes and resolve misses
  `r:{site}:{locale}`; singletons `s:{site}` and `l:{site}:{type}:{locale}`. Over `Aronia:Cache:MaxTags` (200) the
  response carries `s:{site}` and `x:{site}`. Each tag comes once, in ordinal order, in the header and the body (REST, each
  batch sub-query, the batch and GraphQL), so equal answers are equal bytes and keep their `ETag` whichever read ended first.
  Every publish of an entry (published, unpublished, deleted, moved) emits `l:{site}:{type}:{locale}` for the lists
  it is or was live in: its site's (every site of the model for a shared entry) in each locale whose reading chain
  reaches a locale it is or was live in, so a type without variants has them in every locale of its site. A list
  doesn't name an entry it doesn't show yet, and its `where` and `sort` may read any field, so an edit emits them too,
  not only coming live or going. A publish emits `r:{site}:{locale}` when a path in the locale changes, and when a
  tree page's placement changes (its parent or its place among its siblings) for every locale it is or was live in, so
  a move among siblings, which changes no path, purges the trees that show the old order. A manual redirect's publish,
  change (`from`, target, status or `fromLocale`), unpublish, delete, restore, scheduled publish or reroute by a schema
  plan emits `r:{site}:{locale}` for its site and for its from-path's locale before and after, so answers kept at its
  old and new addresses and at a redirect there are purged. Tree versions (`meta.treeVersion`) count the same `r:` tags.
  Every GET has a strong `ETag` over the body and answers `If-None-Match` with 304; responses carry
  `Vary: Authorization`, are `private` when they include restricted content or were read with a token (read tokens,
  and so every read of a private site), `private, no-store` with a preview token, and the feed is `no-store`. A problem
  response (a resolve miss, a missing entry) carries the tags that would purge it.
- **Readers** (09): without a token, the public entries of a public site; `Aronia:Query:PrivateSites` lists sites that
  need a read token (`unauthenticated`/`missingToken` otherwise). A read token for the site adds `signedIn` and its
  visibility groups (`tokens.create` with `kind: read` takes `groups`); one for another site is `refused`. Entries,
  references and routes the reader can't see are left out, `null`, or `not_found`, as if not live; so are breadcrumbs,
  `alternates` and the values field fallback borrows. Authoring tokens are `unauthenticated`/`invalidToken`. A
  preview token reads its stack (below).
- While a schema plan is pending, reads use the newest applied manifest (04), and `Aronia-Schema` names it.
- **`GET /resolve?url=&select=`** (the v0 gap phase) resolves a full URL: the site is the served site whose origin or
  aliases (`Aronia:Sites:{site}:Origin` and `:Aliases`, per environment, so in configuration rather than in the
  database or the site's code; [03](03-content-model.md#sites)) match the URL's host. A name without a port (an origin
  on the scheme's default port) matches the host on any port, one with a port only that port (the scheme's default
  when the URL has none); matching ignores case and the scheme (http or https). When no site has an origin and the host
  serves one site, every host is that site's. A host no site has is `not_found`/`host`, a URL that isn't absolute
  http(s) `usage`/`badInput`. On the origin's host, the URL's path then resolves as `sites/{site}/resolve?path=`
  does (locale prefix, fallback routing, redirects, misses), with the same body, cache tags and ETag; its query string
  and fragment are ignored. On an **alias**, the answer is `{ kind: "redirect", location, status: 308 }` with
  `location` the origin plus the URL's path and query (published or not: the front end redirects before it resolves),
  read with the site's access rules (a private site's alias redirects only for a token that reads it). The URL's path is
  decoded as a URL path: a `+` in it stays a `+`. In `path=`, the path is itself a query parameter, so form decoding
  turns an unescaped `+` into a space; send `%2B` there for a literal plus (neither is changed: both follow their
  standards). An origin or aliases naming a site the host doesn't serve, malformed ones, one host given to two sites,
  an alias that is the origin itself (its host on the origin's port, which would redirect to itself), the renamed
  `Hosts` key or any other key a site doesn't take fail at startup. On a site with a host per locale, the host names
  the locale too (`Aronia:Sites:{site}:Locales:{locale}:Origin` and `:Aliases`): the path resolves in that locale, and
  an alias redirects to its own locale's origin, with `locale` in the answer. In a `batch` the same lookup is the `resolveUrl` kind (`{ "url": …, "select": … }`, no `site`: the host names it), which answers exactly as `GET /resolve?url=` does. Assets, the transform policy and the preview handshake check
  are M6-A's, the preview stream M6-B's (below).

### Sites

`GET /sites` lists the served sites the request may read: every public site, and a private site
(`Aronia:Query:PrivateSites`) only with a read or preview token for it (with a token the response is personal);
`GET /sites/{site}` is one site, read with the site's access rules as every other site read is. Each site is

```json
{
  "id": "main",
  "locales": ["en", "nb"],
  "defaultLocale": "en",
  "urlStrategy": "localePrefixExceptDefault",
  "origin": "https://www.example.com",
  "origins": { "en": "https://www.example.com", "nb": "https://www.example.com" },
  "indexable": true
}
```

and with a host per locale (`"urlStrategy": "hostPerLocale"`), each locale's own:
`"origin": "https://www.example.com", "origins": { "en": "https://www.example.com", "nb": "https://www.example.no" }`.

`origin` is `Aronia:Sites:{site}:Origin` as front ends need it (scheme, lower-case host, a port only when it isn't the
scheme's, no trailing slash), or null when the environment configures none. `origins` gives each locale's origin, so a
front end builds a locale's absolute URLs from `origins[locale]`: every locale's is `origin`, except with a host per
locale, where each is `Aronia:Sites:{site}:Locales:{locale}:Origin` and `origin` is the default locale's (a locale
without one is left out; empty when there is no origin). `indexable` is
`Aronia:Sites:{site}:Indexable`, by default true only in a production environment. Aliases are never listed: they are
the host's business (`resolve?url=` redirects from them), and `sites.list` on the Authoring API shows them (with a host
per locale, `origins` and `localeAliases` per locale), with where each site is previewed (`preview`, `previews`) and its
label. The
answer changes only when the host restarts: it carries an ETag and the usual `Cache-Control` (public with `s-maxage`
without a token), no cache tags, and `Aronia-Schema`. Since nothing purges it (configuration isn't content, so no
publish names it), a cache may serve the old answer for up to `s-maxage` plus `stale-while-revalidate` after a
restart with new configuration; so may an alias's redirect from `resolve?url=`, which carries no cache tags either.
The client keeps a `site()` or `sites()` answer for 60 seconds itself, and answers `cms.site()` from a kept `cms.sites()`
answer when it holds the site (so a front end serving several sites reads one request for both). That includes another
public site a read token for one site sees in the list, where `GET /sites/{site}` with that token answers 403. The client
reads it with `cms.site()` and `cms.sites()` ([07](07-frontend.md#the-client-and-the-typed-query-builder)).

### Counts

`GET /entries/counts?site=main&type=article&by=tags` says how many entries have each value of one field, for a tag cloud
or a category menu with numbers, in one query:

```json
{
  "items": [
    { "value": { "id": "0195…", "type": "tag", "sys": { "title": "Hiking", "url": "/tags/hiking", "locale": "en" } }, "count": 12 },
    { "value": { "id": "0195…", "type": "tag", "sys": { "title": "Camping", "url": "/tags/camping", "locale": "en" } }, "count": 3 }
  ],
  "more": false,
  "meta": { "cacheTags": ["e:0195…", "l:main:article:en", "l:main:tag:en"] }
}
```

- **What is counted** is what `GET /entries` lists with the same `site`, `type` (one or several, required), `locale` and
  `where`: each count is the `total` of that listing filtered on the value. An entry counts once for each of its values, so
  the counts of a list add up to more than the entries, and one without a value isn't counted.
- **`by`** (required) is one `[Filterable]` field, of the same kind in every queried type: a reference, a reference list, a
  list (by item, except of points), an enum or a boolean. Other kinds are `usage`/`notFilterable`, and a field whose visibility doesn't
  admit the reader is `usage`/`fieldHidden`, as in `where`.
- **A reference's value** is the target's stub, resolved in the reading chain of the requested locale: its first
  document in the chain, unless the reader isn't admitted to it (a later fallback's document never replaces it). A
  target that isn't live in the chain or that the reader isn't admitted to is left out before `limit` applies, its id
  included.
- **Order:** the largest counts first, then by the value's JSON text (a reference's by id). `limit` is 1–500 (default 50), and `more` says whether values were left
  out. There are no pages: a listing with `where` reads the entries of a value.
- **Cache tags** are the listing's, and for a reference also the target types' listings and `e:{id}` for each target shown, so a
  renamed or unpublished tag purges the answer.
- **Cost:** it reads every entry the query matches, as `count=exact` does, with no index to shorten it. That suits some
  thousands of entries on any page; on a type with a hundred thousand, keep it behind a cache.
- In a `batch` it is the `counts` kind, with the same parameters. In [GraphQL](#graphql) each type that has a field to count by
  has a root field for it, `articleCounts`.

Against the sample site:

```http aronia-test
GET /api/query/v1/entries/counts?site=main&type=article&by=tags&limit=3
# => 200 "count":

GET /api/query/v1/entries/counts?site=main&type=article&by=heading
# => 400 "reason":"notFilterable"
```

The same tag cloud in GraphQL:

```graphql aronia-test
query TagCloud($first: Int) {
  articleCounts(site: "main", by: tags, first: $first) {
    items {
      count
      value { __typename ... on CountedEntry { id title url } }
    }
    more
  }
}
# variables: { "first": 1 }
# => $.data.articleCounts.items[0].value.__typename = "CountedEntry"
# => $.data.articleCounts.more = true
```

### Trees

`GET /sites/{site}/tree` pages through a depth-first walk of the site's tree in a locale, so navigation of any size
costs what one page costs ([07](07-frontend.md#navigation) says which navigation reads it).

- **Shape.** `{ items: [{ id, type, locale, sys, fields, depth, hasChildren }], next, meta: { treeVersion, cacheTags }
  }`. Items come in pre-order: the root page first (`depth` 0), each page after its parent, siblings by sort key and then id.
  The parent is `sys.parent`; `depth` is the levels below the walk's root. `hasChildren` is exact: true when the page
  has a child live in the locale that the reader sees, whether or not the walk's `depth` reaches it. So a page with
  `hasChildren` and no children listed after it is a page the depth limit left closed.
- **Parameters.** `root` (an entry id; the site's root page, its first top-level page live in the locale, by
  default), `depth` (levels below the root, 0–64, unlimited by default, which is 64), `locale`, `select` (as listings,
  per entry type), `limit` (1–500, default 50) and `cursor`. A root that isn't live in the locale (or that the reader
  can't see) is `not_found`; an empty site's tree is `not_found`/`route`. Pages not live in the locale, or hidden
  from the reader, drop out with their descendants.
- **A page holds at most `limit` items, and only `next: null` ends the walk.** A page may hold fewer when the work
  budget runs out first: each page steps over at most `Aronia:Query:TreeBudget` pages (2 000 by default) that the
  reader can't see, and probes at most that many children for `hasChildren`. Pages not live in the locale cost
  nothing: they have no row in the tree index. So a page's cost follows the page and the budget, never the size or
  shape of the tree (about 1–4 ms of statement for a page of 500 on a site of
  100 000 or 960 000 pages, at any position in the walk).
- **Cursors** are sealed like listings' (`Aronia:Query:CursorKey`) but binary and compressed, since a position is the
  path of (sort key, id) pairs from the root down to where the page ended, up to 64 levels: about 140 characters one
  level down, about 700 at depth 40. A cursor is bound to the site, locale, `root` and `depth`; `limit` and `select`
  may change between pages. A cursor sent with another query, altered or unreadable is `usage`/`badCursor`.
- **A cursor is a position, not a snapshot.** A page deleted, taken down or moved away while a client pages through
  loses nothing after it: resuming checks the cursor's path, and at the first page on it that isn't where the path
  says any more, the walk goes on after that page's old place among its old parent's children (its subtree went with
  it). A page moved across the cursor's position can be skipped or listed twice, as in any keyset paging; when the
  walk's root itself goes, the walk ends. `meta.treeVersion` changes whenever the locale's tree may have changed (a
  publish that emits `r:{site}:{locale}`), so a client paging through can tell: `cms.tree()` restarts once when it
  does (07). A preview stack's version also covers its own tree rows.
- **Preview stacks** walk the tree publishing the stack would leave: drafted parents, recorded moves, pages created
  or taken down, at the sort keys a publish would give them. Each layer is placed as one publish, from the bottom up,
  with publishing's rule for a recorded key a sibling holds by then ([03](03-content-model.md#entries)), so the stack's
  order is the order publishing its layers in order leaves. An unplaced page goes to its draft key (its drafted place's).
  A page one layer takes down and a later one puts back goes to the drafted place publishing the layers below the put-back leaves it:
  where one of those layers moved it, else the place it had, published or given by a layer below. The stack's tree rows are read once per page (they follow
  the stack, not the site) into temporary tables of the read's transaction, indexed by (parent, sort key, id) and by
  id; every read of a page's children merges the published tree index, without the pages the stack has rows of, with
  the stack's rows, each side read in index order and limited on its own. So the walk costs the same for a stack of
  any size, and loading the rows follows the stack (about 1.6 ms per 1 000 rows). Layers can together put a page under its own descendant (a changeset's move against a later publish,
  [03](03-content-model.md#entries)): a child already on the walk's path is left out, so a `root` inside such a loop lists
  each page at most once, and from the top the loop's pages are in no tree.
- **Cache tags:** `r:{site}:{locale}` and `e:{id}` for each page returned.
- `published_documents` carries each tree page's `parent_id` and `sort_key`, kept
  in step with `placements` by every writer that publishes, moves or projects a document again, and checked by the
  property suite's storage invariants; the tree index is (site, locale, parent, sort key, id), live documents only.
  A page is one recursive statement (`TreeSql`): runs of siblings read in index order, descending into the first page
  with children, climbing back when a run ends, prepared and with JIT off. `GET /sites/{site}/tree` runs in batches
  (kind `tree`) and in GraphQL (`tree` → `TreeConnection`).

### As built (M6-A): assets, the transform policy and the preview check

- `GET /assets/{id}/{name}` serves a published asset's file and its transforms ([10 Platform](10-platform.md#media)):
  the parameters are `v`, `w`, `h`, `fit`, `fmt`, `q`, `dpr`, `fp`, `preset` and `sig`; anything else is
  `usage`/`badTransform`, and a transform outside the policy without a valid `sig` is `refused`/`signatureRequired`.
  `fp` is the spec's focal-point parameter as `x,y` (each 0–1). `preview`, a grant bound to a preview token,
  serves an asset that isn't published: a read through a preview token appends it to every asset URL it returns, and
  the endpoint serves the blob it names, under the same policy, `private, no-store`, while the token is live; an
  invalid, altered, expired or revoked grant is `not_found`/`asset` ([07](07-frontend.md#images-in-a-preview)). *M20-C*:
  `access`, a restricted asset's signature: a read by a reader who sees the asset appends it to the asset's URL, and the
  file and its transforms are served only with it, `private` until it expires; without it, or with one that doesn't verify
  or has expired, the file is `refused`/`signatureRequired` (403) ([09](09-security.md#visibility-m20)).
- `GET /media/policy` returns the transform policy: the unsigned set (`widths`, `formats` avif, webp and jpeg, `dpr` 1–2,
  `enlarge: false`, `presets` with name, width, height, fit and formats), `defaultQuality`, `maxDimension`, and
  `signed` (the parameters, formats, fits, quality range and `dpr` a signature allows, and how to sign). An unsigned
  transform is a preset or a `w` bucket and never enlarges the source.
- These hand-written endpoints (assets, the policy, the preview check, `schema`, `health`) are rows of the same
  endpoint table as the reads, so the Query API's OpenAPI document describes them too (an asset as a binary file);
  the Authoring API's document declares `uploads.create` as `multipart/form-data` with a binary `file` part.
- `select` presets (`hero:card:wide`) add `presets: { card, wide }` with each preset's URL (the file's URL with
  `&preset=card`), `null` when the file isn't an image transforms render (SVG, video, no file).
- `GET /preview` (with `Authorization: Bearer arp_…`) is the preview handshake's check for framework adapters:
  `{ kind: "preview", site, changesets, shared, cursor, expiresAt }`, `private, no-store`; a missing, unknown, expired or
  revoked token, or another kind of token, is `unauthenticated` with its reason. `cursor` (opaque)
  says which of the stack's events there were at the check: an adapter checks the token before it reads the page's content,
  and the bridge gives it to the stream below ([07](07-frontend.md#a-change-the-stream-missed)).
- `GET /preview/stream` (same token) is the preview bridge's feed as server-sent events (`text/event-stream`,
  `private, no-store`): `ready` with the event log position and `changed`, whether the stack has events since the cursor the
  request names (`?since=`, the page's; or `Last-Event-ID`, which goes first: each event's `id` is a cursor, so a browser that
  connects again says where it left off; without one `changed` is false, and one the host can't read, or longer than 1000 characters, is refused with `badCursor`), then `change` whenever an event is recorded for shared
  drafts or publishing (no changeset) or one of the token's changesets (the event log is queried when `LISTEN/NOTIFY`
  wakes the stream, and every 10 seconds without a wake-up), a keep-alive comment every 15 seconds, and `expired` when
  the token does, or when the token is found revoked (it is authenticated again every 30 seconds; `data` names the
  reason). At most `Aronia:Query:PreviewStreamsPerToken` (4) streams per token and `Aronia:Query:PreviewStreams` (200)
  in all are open on a replica; another is `rate_limited`/`tooManyStreams` (429). Framework adapters proxy it to
  the browser with the token from their HttpOnly cookie.

### As built (M4-B): preview stacks, batch and search

- **Preview tokens** (`arp_`, `preview.createToken`) work on every Query endpoint of their site (another site is
  `refused`). The token's stack is the shared drafts (when it names them) and then its changesets in the token's order,
  over published content; the reader sees every visibility. Responses are `Cache-Control: private, no-store`, still
  carry their cache tags and ETag, and never set cookies. The feed lists published changes only, so it is
  `usage`/`notSupported` with a preview token. The engine reads a stack exactly as it reads published content: the
  source changes, not the plan (05). Listings, filters, sorting and keyset paging see the stack's documents (a draft
  that changes a sorted field moves; a draft-only page appears; a tombstone hides its entry). Resolve tries the
  stack's draft routes first (draft-only pages, draft slug changes, pages moved below a mount or a reference prefix the
  layer changes); a published path whose page has another path in the stack answers with a redirect to it, and one
  whose page the stack takes down is `gone`, as route history would after publishing the stack. Trees, routes,
  breadcrumbs, reference stubs and field fallback read the stack too. **Stack semantics:** a stack reads as publishing
  its layers in order would: an entry drafted in one layer as that layer has it, and the overlap (an entry drafted in
  several layers, a page whose parent another layer renames, a mounted page whose mount another layer moves, settings that say where a mount is) merged per
  request, field by field (ADR 0013, amended in M5-A and M5-A2); a batch builds the overlay once per site. The overlay
  runs on the Query API's pool and `statement_timeout` (`unavailable`/`queryTimeout`), and merges at most
  `Aronia:Query:OverlayLimit` entries (default 200): above it the rest read as their highest layer has them, and the
  response's `meta.warnings` holds `{ "code": "overlayLimited", "message" }` (each batch sub-query's too) with the
  header `Aronia-Overlay: limited; left-out=N`.
  A new page in a stack's tree goes after its published siblings, lower layers first, in the order its layer created
  them (the shared drafts, which record no order, by id: uuidv7, so creation order to the millisecond), or at the key
  its `create` recorded when it was created after or before a sibling, as a publish places it; the walk pages through
  a stack's tree as it does the published one ([Trees](#trees)).
- **Batch:** `GET /batch?q=<json>` (the batch as JSON with object keys sorted and no insignificant whitespace, so equal
  batches share a cache entry) and `POST /batch` (the same JSON as the body; never stored by shared caches). Up to 10
  sub-queries, each `{ "name": { "kind": { parameters } } }` with a kind of `resolve`, `resolveUrl`, `entries`, `counts`, `entry`,
  `tree`, `singleton`, `routes` or `search` and the endpoint's parameters (`site` per sub-query, `where` as JSON, `sort` as a
  string or a list, `count: "exact"` or `true`). Names are letters, digits, `-` and `_`, and not `meta`. Each name holds
  exactly what its endpoint returns (its body with its own `meta.cacheTags`, or its problem without a `traceId`); an
  unknown kind or parameter fails that sub-query only (what they expand together is limited, and refuses the whole batch:
  [Selection](#paging-selection-filtering)). The response's `meta.cacheTags` and tag header are the
  union of the sub-queries' tags with the budget applied once (over it, each site's `s:{site}` and `x:{site}`); `Cache-Control` is the
  strictest of theirs; the ETag covers the whole body. Sub-queries run concurrently as separate engine calls (at most
  `Aronia:Query:BatchConcurrency`, default 4, at a time) and share the request's reference cache (a stub or expansion
  is loaded once per request) and one token check per site, not one SQL round trip; response headers are written once,
  outside them. A batch sent with an `Authorization` header is never publicly cacheable, whatever its sub-queries
  returned (an invalid token included), and neither is one with an `unauthenticated` or `refused` sub-query.
- **Statement timeout:** Query API statements run with a `statement_timeout` (`Aronia:Query:StatementTimeout`, default
  5 s, zero turns it off; a separate connection pool from operations). A search's statements share one deadline, each
  getting the time left; a read that runs longer is `unavailable`/`queryTimeout` (in a batch, that sub-query's problem).
- **Search:** `GET /search?site=&locale=&q=&type=&where=&mode=&select=&limit=&cursor=&snippet=&prefix=` returns `{ items, next }`, entries
  shaped like a listing's, best match first: `ts_rank_cd` over the search document (the title at weight A and the
  `[Searchable(Weight)]` fields at theirs, rich text by its text nodes, including those of a page's embedded components and
  plain objects at any depth and inside rich text, where the outer rich text stops at embedded components and a
  component's rich text is searched only through the component's own searchable fields; a shared component is not
  followed; a field with a visibility, a nested field that asks for a permission, and everything below such a field stay
  out — an entry's own searchable field that asks for an edit permission is indexed, and personal data is indexed too;
  only a snippet read as an actor that withholds personal data leaves it out) in the locale's text-search configuration,
  ties by id, keyset-paged. Ranking is capped: a query matching more than 1 000 documents ranks the newest 1 000
  (by entry id, which is time-ordered) and returns only those, so a common word costs what a selective one does. A match counts towards the 1 000 only if it has a published document, is of
  a type asked for and admits the reader, by what the document says now. (On Postgres a published search without `where` sorts its
  matches newest first, of the types asked for by their search documents, and looks them up in the documents only until it has
  1 000; with `where` it joins them all first, since the filter's index may find the few documents at once. The
  result is the same.) `q` takes web-search syntax (words, `"phrases"`, `or`, `-word`; 1–256 characters). Text the engine looks up (`q`, a resolve path, a singleton's `key`) can't contain U+0000, as no stored text can: `usage`/`badInput` (`badPath` for a path) through REST, batch and GraphQL alike.
  `where` is a listing's filter (its operators, `[Filterable]` rule and `fieldHidden` check; [Filtering](#paging-selection-filtering)),
  applied to the documents **before** the candidates are chosen: in full text (and prefix search) it is part of the
  match before the newest 1 000 are taken, and in vector search it filters the nearest-chunk scan before at most
  `Candidates * 4` chunks (800 by default) are taken and grouped into at most `Candidates` (200) documents. A vector
  search ranks at most `Candidates` documents, each at its nearest matching chunk: the chunk limit only bounds the
  approximate index scan. The reader's visibility, the sought types and locale, the site and the documents a preview
  stack's layers replace are filters in that scan too. When the chunks already group into `Candidates` documents, or
  there are no more matching chunks, the approximate rows stand and nothing further runs. When the approximate HNSW
  scan returns fewer rows than its chunk limit (the iterative scan can stop at `hnsw.max_scan_tuples`, and any search
  with fewer than that many matching chunks is short too, so a small site always runs both statements), or when its
  chunks group into fewer than `Candidates` documents while more matching chunks exist (long documents with many near
  chunks can crowd the chunk limit), a second statement ranks every matching document by its nearest matching chunk
  and takes at most `Candidates` documents instead. The exact ranking gets at most `Aronia:Query:ExactSearchTimeout`
  (default 1 second) or what is left of the search's statement timeout, whichever is less (0 never ranks exactly, for
  a short scan or a crowded one). When it runs out, the answer is what the approximate scan found (in hybrid mode
  fused with its full-text list), `no-store` with a `searchApproximate` warning in `meta.warnings` (a batch's
  sub-query's `meta`, GraphQL's `extensions.warnings`); hybrid fuses the two filtered lists. It is part of the cursor (another `where` refuses the cursor with `badCursor`), and a filter
  on a field with a visibility makes the answer private. A preview stack applies it to the stack's documents, as
  listings do (`ancestor` reads the stack's tree).
  `mode=fts` is the default. Since M10-A, with vector search (`Aronia.Search.Vector`, [10](10-platform.md#search)),
  `mode=semantic` ranks by meaning (the cosine similarity of the query's embedding to the documents' nearest chunk, at
  most 200 documents) and `mode=hybrid` fuses the full-text and the vector lists by reciprocal rank (1 / (60 + r) per
  list); both keep `select`, visibility, paging (a cursor is bound to its mode), cache tags and preview tokens (in a
  stack, drafted documents rank by full text only). Without the package they are `notSupported`; a provider that fails
  is `unavailable`/`embeddingsUnavailable`. Since M10-B a query embedding comes from the replica's cache (the last
  `QueryCacheSize`, least recently used out first) or from the provider within two budgets: the request's `search`
  rate policy ([rate limits](#rate-limits)) and the replica's own (`Aronia:Search:Vector:MaxQueryEmbeddingsPerMinute`,
  120, and `MaxConcurrentQueryEmbeddings`, 4, apart from the indexer's pace). Without room the search ranks by full text
  instead of failing: `no-store`, `Aronia-Search-Fallback: fts` and a `searchFallback` warning in `meta.warnings` (a
  batch's sub-query's `meta`, GraphQL's `extensions.warnings`); its `next` cursor is full text's, so the next page goes
  on in full text whatever mode it is sent with. A semantic search's nearest-chunk scan applies the reader's visibility itself (each chunk
  carries its document's), so a reader who sees few documents isn't left with the candidates others see; if any
  filter leaves the HNSW scan short or too few documents from its chunks, the exact statement ranks every matching
  document by its nearest matching chunk, within the deadline above.
  GraphQL's `search` takes `mode: FTS | SEMANTIC | HYBRID`. Search reads one
  locale (no entry fallback). Published documents are matched through `search_documents`, which the search indexer (an
  event consumer in the worker role, 10) keeps current, so a publish shows up after its next pass; a preview stack also
  matches its drafted documents by the vector computed from them. Cache tags are `e:` per item and
  `l:{site}:{type}:{locale}` per searched type. No highlights in v0. **Snippets (since v1):** `snippet=true` (a batch's
  `"snippet": true`) gives each item `meta.snippet`: `{ "text", "matches": [{ "start", "end" }] }`, an excerpt of the
  entry's searchable text (its `[Searchable]` fields in document order, nested components' and plain objects' too, rich
  text as its text blocks and stopping at embedded components; nested text cut at 100 000 characters per entry; the
  title when they are empty; the first 20 000 characters) around the matches (Postgres `ts_headline` in the locale's configuration, up to
  two fragments of about 30 words joined by ` … `), the matches as UTF-16 offsets into `text`, never markup, so a front
  end renders it as text (`snippetParts` in `@aronia-cms/client` splits it into runs). Only the page's hits are excerpted,
  after the limit; a search without it costs nothing more. With `select=sys` a hit is what a result list shows (title, URL and
  snippet), and its document's texts are never read: the snippet's text is kept with the search document ([10](10-platform.md#search)).
  A snippet always says what the entry says now, also when the search index hasn't caught up with a publish. A semantic hit's snippet is the excerpt's opening words when
  no word matches; a hit with no searchable text has `null`. GraphQL selects it: `search { hits { node { … } snippet {
  text matches { start end } } } }` (`hits` reads the same page as `nodes`; selecting `snippet` turns it on).
  **Sections (since 0.1.0-preview.6):** a snippet whose first match is in a rich text field, below one of its top-level
  headings, also has `section`: `{ "field", "index", "heading", "level", "id" }`, the field's key, the heading's position
  among the field's top-level headings (0 first, so a heading whose text comes twice is still told apart), its text (the first 1 000 characters) and
  level, and its `attrs.id` when it names one (omitted otherwise, and when it is longer than that). A front end links the hit to that heading's anchor.
  It is found from the snippet: the engine takes the searchable text the excerpt came from (with each tag Postgres's parser read in that text, which the query returns with the snippet, as one space,
  as `ts_headline` gives it back), finds the fragment holding the first match in it, and takes the heading that
  part of the text is under (a block inside a list or an embedded component counts as the top-level node holding it).
  A match in a nested rich-text field names that field's nearest heading, and a nested field of a component embedded in
  rich text inherits the heading above that component node in the parent rich text when it has none of its own. When
  the fragment isn't found, the match with the text just before it, or the match alone, is used only where it is in the
  text once; otherwise there is no section rather than a wrong one. A match above the first heading, in a field that
  isn't rich text, or in the title has none. GraphQL's
  `SearchSnippet` has `section { field index heading level id }`.
  **Search as you type (since 0.1.0-preview.6):** `prefix=true` (a batch's `"prefix": true`, GraphQL's `prefix: true`)
  makes the last word of `q` also find the words it begins, when `q` doesn't end in a space or a quote and the word is at
  least two letters or digits, outside a phrase, not `-word`, not `or` and not right after `or` (joined with AND, it
  would undo the OR). The words before it keep web-search syntax and match the stems as before (unless they are only
  stop words); the last is matched as a prefix of the document's words as written: a search document keeps them beside
  its stems (`search_documents.words`, the same fields at the same weights in the `simple` configuration, which neither
  stems nor drops stop words). So `do` finds `document`, `usin` finds `using` (whose stem `use` it isn't a prefix of),
  `configuratio` finds `configuration`, and `postgres` doesn't find `posts` (whose stem `post` it begins). The rank adds
  the two parts. Snippets mark the words the prefix matched (and the other forms of their stems). A prefix search's
  cursor is its own (another search refuses it with `badCursor`), and vector modes rank their vector side as before.

Authoring API tokens are separate from Query API tokens. As built, the Authoring API accepts personal access
tokens (`aru_`) and service tokens (`ars_`); read (`arr_`) and preview (`arp_`) tokens are refused there
(`unauthenticated`/`invalidToken`) and are enforced by the Query API from M4. `Aronia:Authoring:DevelopmentToken` still
signs in as the local developer identity, from loopback in a `development` environment only (configuring it elsewhere
stops the host at startup; an unknown remote address isn't loopback; as of M4-B it also needs a loopback `Host`, no
foreign `Origin` and no `Sec-Fetch-Site: cross-site`, the checks below), and `POST /api/authoring/v1/auth/local` (no token
needed; development and loopback only) issues a personal access token for the local developer, for
`aronia login --env local`. Against DNS rebinding and cross-site pages it also requires a loopback `Host`
(`localhost`, `127.0.0.1` or `[::1]`, any port), refuses a foreign `Origin` and `Sec-Fetch-Site: cross-site` (`Origin: null` counts as foreign unless `Sec-Fetch-Site`
is `same-origin`: a browser's form post from the host's own sign-in page, which sends `Referrer-Policy: no-referrer`), and
takes `Content-Type: application/json` only (so a browser must preflight, which it never answers).

### The cost budget

What a request may ask for is estimated before anything is read, by the same rule for REST, a batch and GraphQL
(`QueryCost` in the engine), and refused as `usage`/`tooComplex` over `Aronia:Query:CostBudget` (20 000). A single read is
held to it by itself, a batch by the sum of its sub-queries and a GraphQL operation by the sum of its root fields.

| What | Costs |
| --- | --- |
| The entries a query may return | 1 each: one for `resolve`, an entry by id and a singleton; `limit` (GraphQL's `first`), or the default page size, for a listing, a search and a tree |
| What each of them expands | The expanded entry's own cost for each reference, link or asset field, times 10 in a list. Lists of components and plain objects inside one another are one stored document, so together they count as one list |
| A count (`counts`, `count=exact`, `totalCount`) | 2 000: it reads every entry its filter matches, however few come back, and that number isn't known before it runs. `counts` costs the values it may return beside it |
| A search | 1 000: it ranks up to a thousand matches whatever its page size |
| A page of a tree | 500: the walk may step over pages hidden from the reader |

A stub costs nothing. The default has room for a page of 500 entries that each expand three lists of references, or for eight
counts beside a page's own reads (a request of nothing but counts is refused at ten); the message names what each part cost. The host's own code reading in process
([07](07-frontend.md#reading)) isn't a request and isn't held to it.

### Batch

[ADR 0018](../adr/0018-batch-queries.md). A page shell usually needs several reads: the route, a menu, the footer, a
listing of related articles and site settings. `batch` runs up to 10 named sub-queries in one request:

```json
{
  "page":    { "resolve":   { "site": "main", "path": "/en/news/2027/hello", "select": "heading,body,sections" } },
  "menu":    { "singleton": { "site": "main", "type": "menu", "key": "primary", "locale": "en" } },
  "related": { "entries":   { "type": "article", "where": { "tags": { "contains": "0195…" } }, "limit": 4, "select": "heading,hero:card" } }
}
```

- The response has the same keys, each holding exactly what the single endpoint would have returned, or its problem.
  One failing sub-query doesn't fail the others. Together they share one [cost budget](#the-cost-budget): over it the
  whole batch is refused and none runs.
- Sub-queries run in the query engine with shared batching, so their reference expansions share SQL round trips.
- **Caching:** `GET /batch?q=<canonical encoding>` is cacheable like any other read. The client encodes it
  deterministically, so equal batches share a CDN entry. `POST` is for batches too large for a URL and is not
  publicly cacheable. It is also the way to send any one query too long for a URL (a catch-all route's `select` with a
  fragment per page type, for one): as a batch of one, whose item is exactly what the single endpoint would have
  answered. The typed client does that by itself ([07](07-frontend.md#the-client-and-the-typed-query-builder)). The response carries the **union of the sub-queries' cache tags** and the strictest
  `Cache-Control` among them.
- **A page shell** (menus, settings, the reads around every page that need only the site and locale) is sent as a `batch`
  beside `resolve`, not as side queries on `resolve` or folded into one request with it: a menu publish then purges one
  answer per site and locale in a shared cache rather than one per page, a path with nothing published stays a 404, and
  the page keeps its own `Cache-Control` and cost budget while the two requests run in parallel. Astro's `defineShell`,
  `readShell` and `resolvePage`'s `shell` option do this ([07](07-frontend.md#per-framework)); TanStack Start's root and
  page loaders already run together.
- GraphQL needs no batch endpoint, because one GraphQL document can already hold several root fields.

### GraphQL

[ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md). GraphQL and REST are two syntaxes for the same **query
engine**. A GraphQL selection set and a REST `select` compile to the same query plan, run as the same batched SQL over
published documents, pass the same visibility check and produce the same cache tags.

```graphql
query ArticlePage($path: String!) {
  resolve(site: "main", path: $path) {
    __typename
    ... on EntryRoute {
      entry {
        ... on Article {
          heading
          publishedOn
          author { name portrait { url width height alt } }
          sections {
            __typename
            ... on Hero { key headline callToAction { url label } }
            ... on Faq  { key items { question answer { json } } }
          }
          sys { url alternates { locale url } }
        }
      }
    }
    ... on Redirect { location status }
  }
}
```

The same page through GraphQL, against the sample's schema (`aronia-test`: the suite runs it on the sample host):

```graphql aronia-test
query ArticlePage($path: String!) {
  resolve(site: "main", path: $path) {
    __typename
    ... on EntryRoute {
      entry {
        ... on Article {
          heading
          publishedOn
          author { name }
          tags { label }
          sys { url alternates { locale url } }
        }
      }
    }
    ... on Redirect { location status }
  }
}
# variables: { "path": "/journal/2026/layering-for-autumn-hikes" }
# => $.data.resolve.__typename = "EntryRoute"
# => $.data.resolve.entry.heading = "Layering for autumn hikes"
# => $.data.resolve.entry.sys.url = "/journal/2026/layering-for-autumn-hikes"
```

- **The schema is generated from the manifest at build time** and committed as `aronia.graphql`. It is never
  rebuilt at runtime. Its shape:
  - every content type is an object type;
  - component lists are unions;
  - `Ref<IInterface>` becomes an interface;
  - listings are cursor connections (`articles(where:, sort:, first:, after:)`);
  - a type with a field to count by also has `articleCounts(by:, where:, first:)` ([Counts](#counts));
  - `where` and `sort` input types contain only `[Filterable]` and `[Sortable]` fields;
  - a computed value is an output field beside the type's fields, read from its stored published value.
- **The root fields mirror the REST endpoints:** `resolve`, `entry`, one listing field per type and its counts, `tree`, `singleton`
  and `search`. `resolve` returns a union, `EntryRoute | Redirect | Gone`.
- **Read-only.** There are no mutations. Changes go through operations on the Authoring API.
- **Persisted operations.**
  - In production the endpoint accepts **trusted documents** by default: operations registered at build time by the
    front end's codegen, sent as `GET /api/query/v1/graphql?id=<hash>&variables=…`, so CDNs can cache them.
  - Ad-hoc queries are allowed in development, and with a read token when the site enables them.
- **Limits come from the plan, after variables are bound:** depth, reference expansion, page size and a cost
  budget. A complexity limit computed before variables are bound can be bypassed through them.
- **Caching:** the same `ETag` and cache-tag headers as REST, plus `extensions.cacheTags` in the body. Preview
  tokens work the same way and turn caching off.

As built (the spike; [ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md#the-m9-a-spike) has the findings
and M9-B's plan), and since M9-B1 served:

- **The schema** is written from the manifest by one writer (`src/Aronia.GraphQL/Sdl`) that the model's source
  generator runs at build time (committed as `aronia.graphql` beside `aronia.schema.json`, stale fails a CI build:
  [04](04-schema.md#the-schema-manifest)) and the host runs at startup, so the committed file is what the endpoint
  serves (`GET /graphql/schema` serves it too). An object type per content type (`implements Entry`, and the
  interfaces it implements); a component type has `key`, an entry type `id`, `locale` and `sys`, an asset type its
  file (`url`, `mediaType`, `width`, `height`, `focalPoint`, `presets`). A reference returns its one target type, the
  interface it is declared with (`Ref<IPromotable>` → `interface Promotable implements Entry` with the fields every
  implementing type shares, recorded in the manifest's `interfaces[]`), or `Entry`; a component field returns its one
  component type, the union of the interface it is declared with (`Components<ISection>` → `union Section = Hero |
  Quote`), or a union named after the field (`PagePromos`). Connections have `nodes`, `pageInfo { endCursor
  hasNextPage }` and `totalCount`; sort keys are `field_ASC`/`field_DESC`. A renamed field's earlier keys are served
  as `@deprecated` aliases while `[RenamedFrom]` stays, and a retired field is `@deprecated`. Types and root fields
  carry descriptions.
- **Naming rule.** Names are taken in a fixed order: the schema's own (`Query`, `Entry`, `Sys`, `Route`, `EntryRoute`,
  `Redirect`, `Gone`, `ResolveResult`, `PageInfo`, `TreeConnection`, `TreeItem`, `EntryConnection`, `SearchConnection`, `EntryWhere`,
  `EntrySort`, `EntryType`, `SearchHit`, `SearchSnippet`, `SnippetMatch`, `ImagePresets`, the scalars and the filter inputs), then content types (`Pascal(key)`; one
  whose name is taken gets `Entry`, or `Component` for a component type: the built-in `redirect` type is
  `RedirectEntry`), enums (`…Enum` when taken), plain objects (`…Object`), interfaces (the C# name without its `I`, or
  the C# name when that is taken: `IImage` beside the `image` type). Names derived from those (`ArticleWhere`,
  `ArticleSort`, `ArticleConnection`, `ArticleCountBy`, a filter input per enum, a component field's union) and root fields (the fixed
  ones, `plural(camel(key))` per listable type, or the type's declared `Plural` (`[Entry("person", Plural = "people")]`), `camel(key)` per singleton,
  `camel(key)` and `Counts` per type with a field to count by: `personCounts`, whatever its plural) that would name two things fail the build
  (`ARN0027`), as does a field key its type uses itself. The types every count returns (`ValueCounts`, `ValueCount`, `CountedValue`,
  `CountedEntry`, `CountedString`, `CountedNumber`, `CountedBoolean`) are in the schema only when the model has a field to count by, and a
  model type that has one of their names then fails the build too, rather than being renamed. So does a field to count by whose key is
  `true`, `false` or `null`, an enum member stored under one of the three (`True`, `False`, `Null`), and a page, entry or asset type
  keyed one of them (a value of `EntryType`), which no GraphQL enum can have.
- **Roots:** `resolve(site, path)` → `EntryRoute | Redirect | Gone`; `entry(id, site, locale)` → `Entry`; `entries(site,
  locale, types: [EntryType!], where: EntryWhere, sort: [EntrySort!], first, after)` across types (the system fields
  only); a listing per listable type (`articles(where:, sort:, first:, after:)`, its `[Filterable]` and `[Sortable]`
  fields); for a listable type with a field to count by, `articleCounts(site, locale, by: ArticleCountBy!, where: ArticleWhere, first)` →
  `ValueCounts { items { count value } more }`, the engine's [counts](#counts) (`first` its `limit`): `ArticleCountBy` has exactly the fields
  the engine counts by, and `value` is the union `CountedValue`: `CountedEntry { id type title url }` for a reference (its stub: the target's own
  fields aren't there to select), `CountedString { string }` (an enum's member is its key, and a list's decimals are strings, as in a listing), `CountedNumber { number }` or
  `CountedBoolean { boolean }`. A field the reader doesn't get is in the enum, and refused when it is read (`fieldHidden`), as in `where`;
  `tree(site, root, depth, locale, first, after)` → `TreeConnection { nodes: [TreeItem { entry depth hasChildren }]
  pageInfo treeVersion }`, a page of the REST tree's walk (`first` its `limit`, `after` its cursor); `search(site, locale, q, types, where: EntryWhere, mode, prefix, first, after)` → `SearchConnection` (`nodes`, `hits { node snippet }`,
  `pageInfo`); a field
  per singleton type (`siteSettings(site, key?, locale)`); `__typename` is `Query`. Every root compiles to the REST
  call it mirrors with the engine's `Selection`; wherever a root may return several types (`resolve`, `entry`,
  `entries`, `tree`, `search`, a reference to several types) the selection is per entry type, which REST's `select`
  takes too (`...article{heading}` at an entry's level): over one queried type its fragment is merged in, over several
  each type gets its own checked selection and the shaper picks one per entry. A per-type selection naming a type the
  query can never return (a listing of articles asked for `...author{…}`, a singleton) is `badSelect` with the types it
  can return in the hint; `resolve` and an entry by id may return any entry type (by id a standalone component type too,
  since M19-A).
- **Endpoint:** `GET /api/query/v1/graphql?query=&operationName=&variables=` (cacheable) and `POST` with `{ query,
  operationName, variables }` (never stored by shared caches), in the Query API's endpoint list and
  `query.v1.json`. REST's caching contract: a strong `ETag` over the body (304 on `If-None-Match`), the cache tags in
  the configured header and `extensions.cacheTags` (the union of the root fields' tags, budgeted once), `Vary:
  Authorization`, `Cache-Control` public for public content, `private` with a token or restricted content, `private,
  no-store` with a preview token, `no-store` for a response with a root field's error (REST answers that problem with a
  `no-store` problem response, so a missing or hidden entry isn't cached as missing), and `Aronia-Schema`. A
  trusted document's GET (`?id=`) is cacheable the same way. Read tokens, visibility and preview tokens are REST's: each root
  field's site resolves its scope as a batch's sub-query does, and they share one reference cache. **Media type:**
  `application/graphql-response+json`, or `application/json` when the request accepts that and not the former; with
  the former a request that ran nothing (the document didn't parse, validate or stay within the limits, or the
  variables didn't coerce) answers 400 with `errors` only, with the latter 200 (GraphQL over HTTP). A root field's
  problem is a field error (`data.field` null, `errors[].path`, `extensions` `code`, `reason`, `status`, `hint`) in a
  200. A token that isn't valid is a 401 (as REST), in GraphQL's error shape: since M9-B2 any `Authorization` header
  that isn't an Aronia bearer token (`Basic`, another scheme, a foreign token), in development too.
- **Trusted documents** ([ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md#as-built-m9-b2)): a
  front end's documents are registered with the host before the front end that sends their ids is deployed:
  `aronia codegen` extracts them ([07](07-frontend.md#codegen)) and `aronia graphql register` sends them to
  `graphql.registerDocuments` (from CI with a service client's token in `ARONIA_TOKEN`). Each is checked as a request's
  document is (parsed, within the limits, valid against the read schema, queries only) and stored in `graphql_documents`
  by its **id, the lowercase hex SHA-256 of its UTF-8 text** (nothing normalized; the id GraphQL Codegen's and
  gql.tada's persisted-document manifests use, so theirs register too). A request names one by id, following the
  GraphQL-over-HTTP persisted documents proposal: `GET /graphql?id=<hex>` (or `documentId`; `sha256:<hex>` too) with
  `variables`, a POST's `documentId`, or Apollo's `extensions.persistedQuery.sha256Hash`. A trusted document runs for
  anyone the request's token (or none) lets read, in production too, with REST's caching (a GET is CDN-cacheable); the
  host keeps its text by id and its parsed, validated syntax tree per id and read schema, so per request only the
  variables bind and the plan compiles (both caches are bounded by count, 4 096, and since M10-A by size, 8M characters,
  a parsed document weighing four times its text). An unregistered id is `not_found`/`trustedDocument` (404); an id with a
  document is `badInput`, as are a POST's `query`, `operationName`, `documentId` or `id` that isn't a JSON string,
  an `extensions.persistedQuery` that isn't an object with a string `sha256Hash`, and a `documentId` with a
  `persistedQuery.sha256Hash` naming another document; registering the same documents concurrently reports each created
  once, with one `graphql.documentsRegistered`; a registered document a schema change broke is refused (`badDocument`, "isn't valid against
  the schema served now") and `graphql.listDocuments` flags it until a fixed one is registered. Registration is
  idempotent and append-only (a document never changes, and an old one stays servable while an older front end may
  still send it).
- **Ad-hoc documents** (a `query`) run in development; elsewhere only with a read or preview token whose site enables
  them (`Aronia:GraphQL:Sites:{site}:AdHoc`, off by default); otherwise `refused`/`adHocDocumentsOff` (403). Trusted
  documents aren't gated.
- **Variables** are coerced against their declared types over the schema before anything binds them (scalars by kind,
  `Date` and `DateTime` by format, enums by value, input objects field by field, a single value as a list of one,
  defaults applied); an error names the variable and the path inside it (`$w.publishedOn.gte`), with the variable
  definition's location (`usage`/`badVariables`). Since M9-B2: `DateTime` takes ISO 8601 with a date, a time and an
  offset (`Z` or `±hh:mm`) only, `Float` finite numbers only; an integer or float literal out of range is
  `badDocument` (never a 500); an `ID` argument takes an integer literal, as the spec allows.
- **Limits** (`Aronia:GraphQL`, typed `usage`/`tooComplex`): before parsing, the document's length (16 384 characters);
  while parsing, tokens (4 000), syntax nodes (4 000), fields (500), four directives per location and the recursion
  depth (told apart from a syntax error by Hot Chocolate's own message for each limit, read from its resources:
  `tooComplex`); before validation, in one linear walk, aliases (64), selections with fragments expanded where spread
  (1 000: fields, inline fragments and fragment spreads, a spread the walk doesn't follow, a cycle's back edge or an
  undefined fragment, included; every step of the walk is a counted selection, so it takes at most 1 000 steps and any
  fragment bomb costs no more than the cap) and depth (16); Hot Chocolate's validator then runs with its
  merge-comparison and fragment-visit caps tied to those; after variables are bound, root fields (10), page size and
  expansion depth (the engine's checks) and the [cost budget](#the-cost-budget) over the root fields together. `GraphQLLimitTests` times an adversarial set against them. Shared with REST and
  batch: a `where` has at most `Aronia:Query:MaxWhereTerms` terms (1 000: conditions, the `and`/`or`/`not`
  holding them and the values of `in`, `nin` and `contains`), counted in the engine before it is parsed, and a Query API
  POST body (a batch, a GraphQL request) at most `Aronia:Query:MaxRequestBytes` (64 KiB); both `usage`/`tooComplex`.
  So is what an answer expands (`Aronia:Query:MaxExpandedSize`, [Selection](#paging-selection-filtering)): the operation is refused, without `data`.
  A `match` takes at most 256 characters, as `q` does (`usage`/`badInput`).
- **Development's extras can be turned off.** Ad-hoc documents without a token and introspection are for development only: there
  `Aronia:GraphQL:AdHoc=false` and `Aronia:GraphQL:Introspection=false` turn them off, and elsewhere no setting turns them on.
- **Introspection** (`__schema`, `__type`) is answered in development only, from the generated schema's syntax tree, in
  a document of its own; elsewhere `refused`/`introspectionOff`, with a hint to read the committed `aronia.graphql` or
  `GET /graphql/schema`.
- **Errors** carry `extensions.code` (the problem code: `usage`, `refused`, `not_found`, …) and a typed `reason` from
  the reason catalog (`badDocument`, `badVariables`, `tooComplex`, `adHocDocumentsOff`, `introspectionOff`,
  `trustedDocument`, or the
  engine problem's own).
- `Aronia.GraphQL` is part of the Query API: `Aronia.AspNetCore` depends on it (it is packed), and `AddAronia()`
  serves it; nothing to opt into.

### Stega marks

([07](07-frontend.md#stega)): a read with a preview token and `Aronia-Stega: 1` gets the text a person reads
marked with its field's address, for the admin's preview pane. Marking is a step of the query engine's projection,
after selection and before the response is written, so every Query API surface (resolve, listings, trees' entries,
routes' entries, `batch`, search hits, GraphQL) marks the same values, and `where`, `sort`, search and cache tags see
the values unmarked. The response says `Aronia-Stega: on` and `Vary: Aronia-Stega`. The header is ignored without a
preview token and when `Aronia:Preview:Stega` is `false` (default `true`). The fields marked, the mark's form and the
codec are in [07](07-frontend.md#stega); the engine's encoder is `Aronia.Content.Stega`. The
header must be exactly `1`; the scope carries it (`ReadScope.Stega`, never true outside a preview stack), and
`DocumentShaper` marks with `StegaMarker`. A batch or GraphQL response says `Aronia-Stega: on` when any of its reads
marked. Writes (the Authoring API, every surface) drop well-formed marks from text,
links and rich text (its attributes too) before they are stored (`Stega.Unmark`), so text dragged out of the preview pane can't carry addresses
into content. A rich-text text node that held nothing but marks is dropped rather than refused as empty
(its neighbours joined when their marks are the same), and a rich-text block's mark is written before its first text
(`Stega.MarkBefore`), a plain value's after it ([07](07-frontend.md#stega)). A shared component's fields (in a component
field or in rich text) are marked with the shared entry's own address, `{sys.ref}:{sys.locale}:{path}` with the path
from that entry's root, so a click opens the shared entry.

### Field hints

A preview read that sends `Aronia-Hints: 1` with its preview token gets `sys.hints` on every shaped entry
document: an object keyed `{entryId}:{path}` (`{entryId}` its own, or a shared component's entry, with the path
from that entry's root: `heading`, `seo.title`, `sections[k:7Hq2].headline`, `body[k:q].text`; no locale in
the key) of `{ "label", "placeholder", "kind" }` (`kind`: `text`, `richText`, `asset` or `components`), for each
selected field that is present in the document, empty, readable by the reader, not `[Hidden]`, `[Retired]`
or `[ReadOnly]`, and declares a placeholder (`[Display(Placeholder)]` or a label file's
`{type}.{field}:placeholder`, `{object}.{field}:placeholder`; same keys and fallback as the admin,
[13](13-admin.md#languages)). Empty is null or `""` for unformatted text, an empty rich-text document, a
null asset, a null component and an empty component list; whitespace and `[Format]` text are not empty.
The language is the token's `language` (`preview.createToken` takes it, else the creator's stored
`users.language`), else the model's own `[Display]` text; a missing translation falls back per key.

Only a preview read can carry hints, and only when it asks: a published read, a read or visitor token and a
preview that sends no header or a value other than `1` get exactly the answer they get without this feature,
and a published document's body, ETag and cache tags never change. GraphQL leaves `sys.hints` out (its `Sys`
has no such field; the endpoint ignores the header). A field withheld from the reader (visibility, a
permission or personal-data gate where one applies, or a field only the applied model knows) is absent from
the shaped document and is never reported as empty, top level or nested; write permissions don't filter
hints. Hints add no cache tags. The response says `Aronia-Hints: on` and `Vary` names `Aronia-Hints` beside
`Aronia-Stega` when both were asked for. Tests: `PreviewHintTests`, `HintMarkerTests`, the shared
`tests/fixtures/hints` fixture.

### Caching

- Public responses: `Cache-Control: public, max-age=0, s-maxage=…, stale-while-revalidate=…` plus a strong `ETag`.
  `If-None-Match` gives `304`.
- Every response carries **cache tags**, both in a header (`Cache-Tag` / `Surrogate-Key`, configurable) and in the
  body (`meta.cacheTags`), so an SSR framework can merge the tags of every fetch a page made:
  - `e:{id}` for each entry whose fields the response includes: the entry itself, selected references and shared
    components, and for each page in a resolved page's breadcrumbs, whose title is there (one left out because the reader
    isn't admitted to it adds its locale's `r:` tag instead, which a visibility change emits, so its id isn't told);
  - `l:{site}:{type}:{locale}` for listings of a type; every publish of an entry emits it for each list the entry is
    or was in (its site's lists, every site's for a shared entry, in each locale whose reading chain reaches one it is
    live in), because a list's filter and sort can depend on any field and a list never names an entry it doesn't show;
  - `r:{site}:{locale}` for route sets (resolve misses, redirects and gone answers, trees, sitemaps and the routes listing); a publish emits it when a
    path in the locale changes or a tree page's placement does (a new parent, or a new place among its siblings);
  - `a:{anchorRouteId}` (as built) for a page whose route hangs off an anchor (a mount or a reference prefix), and
    for a response showing such a page's URL in a stub or link: moving the anchor changes those URLs in one row, so the
    publish that moves it emits this tag instead of one per page below it;
  - `s:{site}` for singletons, and as the catch-all tag described below; a singleton read also carries
    `l:{site}:{type}:{locale}`, so a publish of a type whose singleton was missing purges the page that showed none; a
    miss while a pending schema plan hasn't made the type carries `x:{site}` as well, since the first publish of an entry
    of the type emits it;
  - `x:{site}` on a response over the tag budget, meaning "the response's tags were collapsed" (below). Every publish
    that can change a site's published content emits it: for its entry's site, for every site of the model when the
    entry or a referrer whose stub changed (or whose visibility changed) is shared, and for each site named by a moved
    anchor or an `r:` tag. Schema changes and `content.reset` emit it for every site they can change.
- **References returned only as stubs add no tags.** A stub carries only a title and a URL. When a publish changes
  an entry's title or any of its URLs, its event also lists `e:{referrer}` for every entry that references it,
  found through the reference index. So does the event of a page that moves the pages below it, for the entries that reference those,
  including where the page below shows a fallback's content at its address in that locale. A target's document being
  added at or removed from the front of a reading chain changes the stub from, or to, a later document's, so its event
  carries the tag of each page showing it too. Each page carries its own entry's tag, so pages
  showing the stub are purged.
  This keeps a page with a large menu from carrying hundreds of tags.
- **Tag budget.** A response that would carry more than `Aronia:Cache:MaxTags` tags (default 200) carries
  `s:{site}` and `x:{site}` in their place, because CDN header limits (about 16 KB) would otherwise truncate them.
  `s:{site}` says the whole site; `x:{site}` is emitted by every publish that can change the site's content, so a
  collapsed response is still purged.
- A publish emits exactly the affected tags in its events. Renaming a widely referenced entry can purge many
  referrers. The webhook consumer sends those purges asynchronously, batched to the CDN's limits. Webhooks and the framework adapters' revalidate
  endpoints turn them into CDN purges or framework revalidation ([07 Frontend](07-frontend.md#caching-and-revalidation)).
  A fixed `s-maxage` alone isn't enough.
- Responses that depend on the token (read tokens unlock visibility groups, so hidden references come back as
  `null` for other callers) carry `Vary: Authorization`, and are `private` when they include restricted content.
- Preview responses are never cacheable, and they never set cookies.
