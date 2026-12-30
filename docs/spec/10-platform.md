# 10 Platform

## Event log

[ADR 0010](../adr/0010-event-log-outbox.md). Every operation that changes state appends events to the `events` table
**in the same transaction** as the change. Emitting events from an in-process bus after commit would lose them on a crash,
and writes from other processes would never reach webhooks.

- An event has: `position` (a gap-tolerant, monotonic bigint), `id`, `type`, `at`, `actor`, `changesetId`,
  `entryId`, `payload`, and `cacheTags` for publish events.
- **Event types** are named `{area}.{verb}`:
  - `entry.created`, `entry.draftSaved`, `entry.moved`, `entry.deleted`, `entry.restored`;
  - `changeset.created`, `changeset.reviewRequested`, `changeset.approved`, `changeset.scheduled`,
    `changeset.published` (the affected entries, parts, versions, routes and cache tags), `changeset.failed`;
    `entry.publishUntilChanged` (the parts whose end time changed) and `entry.publishUntilFailed` (a takedown the
    worker was refused; the entry stays live with its time, the problem on the part);
  - Taking an entry or a language down clears its end time, and `entry.unpublished` is the only event that says so. A
    takedown at an end time is Aronia's own act even when a scheduled changeset publishes the same entry in the same
    transaction: its `entry.unpublished` has the system actor and no changeset, and the changeset's own events carry
    its author.
  - `schema.applied`, `user.*`, `grant.*`, `token.*`, `operation.refused`, and others. As built (M7):
    `authorization.created` and `authorization.revoked` (a connection: user, client, scopes, audience; audit class).
    As built (M8-A, audit class): `user.invited`, `user.joined`, `user.provisioned`, `user.rolesChanged` (grants
    change as part of it, so there is no separate `grant.*`), `user.disabled`, `user.enabled`, `user.recovered`,
    `user.deleted` ([09](09-security.md#audit)); since M11-A2 `user.preferencesChanged` (user, language); since M15-B `user.invitationRevoked` (user); `user.recoveryLinkMade` (user, delivery `email` or `link`, expiry: an administrator's or the host command's recovery link, never the link itself); since M8-C `user.passkeyAdded` and `user.passkeyRemoved` (user, passkey
id, name). As built (M8-B1, audit class): `client.registered` (a dynamic
    registration or a service client: id, kind, name, roles, scopes, redirect URIs; never a secret),
    `client.secretRotated` and `client.deleted`; `connections.revoke` writes `authorization.revoked`. As built (M8-B2,
    audit class): `changeset.reviewRequested`, `changeset.approved` (the approver as the actor; the content hash, the
    step-up method and the comment), `changeset.rejected` (with the comment), `changeset.approvalDropped` (an edit
    changed what an approval was bound to; the new content hash) and `schema.planApproved` (the plan's hash, from and to
    which manifests, the step-up method). As built (M9-B2, audit class): `graphql.documentsRegistered` (the trusted
    documents a registration stored: their ids and operation names). As built (M10-B, audit class): `environment.adopted`
    (the new identity, the one it replaced, and how many webhooks, deliveries, job runs and, since M10-B2, recovery
    requests (`recoveryRequestsCleared`) and, before v1, tokens, connections, sessions and service client secrets
    (`tokensRevoked`, `connectionsRevoked`, `sessionsEnded`, `clientSecretsCleared`) adopting quieted; all zeros on a
    production host) and `sync.applied` (a page
    of another environment's changes written into a sync changeset, entries set aside before it publishes (`setAside`,
    M10-B2), or the changeset finished: the source, its environment, the step, the counts and the cursor). As built
    (audit class): `content.reset`, the first event of the log `system.reset` leaves (how many entries went, how many
    sources' sync state and unsent webhook deliveries it cleared), tagged `s:{site}`, `x:{site}`, and `r:{site}:{locale}`
    for every site and locale, so revalidate webhooks purge every site. A feed (`GET /feed`, `sync.changes`) reaching it from an earlier cursor refuses that cursor (`badCursor`).

  Payloads are typed records in C# and appear in the OpenAPI document as webhook schemas.

  Written today: `entry.created`, `entry.draftSaved` (draft retention; one per part written, `locale` null for the
  invariant part, with `revision`, `changedFields`, the top-level fields the draft changes relative to its base, and
  `fields`, the part's top-level fields the write changed: always field keys, never paths inside a field, so a
  consumer can match them against the model; the write result's `changes` has the paths), `entry.variantCreated`, `entry.published` (the parts and versions published, the locales the
  entry is live in, its routes, moved descendants; cache tags in the event), `entry.unpublished`, `entry.deleted`,
  `entry.restored`, `entry.draftRebased` (draft retention: a publish changed the base under a draft; the fields that
  left it, got conflict markers, or changed in its view), `entry.checkpointSaved` (draft retention: an explicit save;
  the part, version, number, reason and note; the autosave history writes no event), `changeset.created`, `changeset.updated`,
  `changeset.entryAdded` (with the `revision` its drafts were written at), `changeset.entryRemoved`, `changeset.changeAdded`, `changeset.scheduled`,
  `changeset.unscheduled`, `changeset.published` (every entry it changed; the cache tags of the whole publish),
  `changeset.failed` (a scheduled publish that couldn't run: the problem's code and reason, and its `places`, up to 100
  of its errors' `pointer`, `code`, `entry` and `locale`; the problem's words, which may quote a value, are the changeset's
  `failure` in `changesets.get`, and a message made from an event an earlier version wrote with a `detail` goes without it),
  `changeset.abandoned`, `schema.applied` (the revision, its steps, and the cache tags of anchors the plan moved) and
  `operation.refused`. *M11-C2*: an agent's changeset has an empty title (each surface names it), so the changeset
  events (`changeset.created`, `updated`, `scheduled`, `unscheduled`, `abandoned`, `published`, `failed`,
  `reviewRequested`, `approved`, `rejected`, `approvalDropped`) carry its `kind` and `owner` (`{ kind, id, client }`:
  the person or service it works for and the client) beside `title`; a webhook receiver names it from them, as the
  scheduled publisher's log lines do in English ("Claude Code's changes for kari@example.com"). A schema plan that recomputes routes emits `entry.moved` for each page whose URL changed. A
  publish that moves an anchor lists its `a:{anchorRouteId}` tag ([06](06-api.md#caching)). Events of a changeset write or publish carry its
  `changesetId` (the entry events of a changeset publish too). Each `EventType` in `EventTypes` declares its retention
  class.
- **Consumers** keep a cursor in `consumers` and process events in order, claiming batches with a transaction-scoped
  advisory lock (a row lock would take a transaction id and hold the horizon back).
  `LISTEN/NOTIFY` wakes them, and polling is the fallback. Built-in consumers:
  - webhook delivery;
  - cache purge integrations;
  - the search indexer;
  - published-document rebuilds after schema changes;
  - event handlers, the site's own code ([Event handlers](#event-handlers), M18-A).
- **Ordering and gaps.** Consumers read up to the oldest in-flight transaction's horizon, using
  `pg_snapshot_xmin`-style visibility tracking, so a late-committing transaction is never skipped. A long
  transaction holds every consumer back, which is one reason large plans apply in chunks
  ([ADR 0020](../adr/0020-chunked-plan-application.md)).
  - **As built** ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md)): positions are taken before
    commit, so they don't follow commit order. A reader sees only events
    whose `tx_id` is below `pg_snapshot_xmin(pg_current_snapshot())` (every such transaction has finished), in
    (`tx_id`, `position`) order, and a consumer's cursor is that pair. A transaction still running has an id at or
    above the horizon, so its events always sort after anything already read: nothing is skipped, whichever of two
    transactions writes or commits first. Events of one entry follow its write order: entry and changeset locks
    are advisory locks (they assign no transaction id), and every writer takes its entry locks before its first
    write, so a transaction that waited for a writer of the entry gets a larger id than it. The store refuses an
    entry lock taken after a write.
  - The horizon is cluster-wide: a long transaction in *any* database of the Postgres cluster delays every
    consumer (it never makes one skip).
  - Transaction ids are the server's own. A database restored on another Postgres server (`pg_dump`, logical replication) has its log numbered
    again when the first CMS host starts on it, so every consumer goes on where it was: nothing is skipped or delivered twice
    ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#another-servers-ids-413)). Keep hosts stopped until the restore is
    done: only a start looks for it. A site-only host doesn't, as it writes nothing.
  - `IStorage.EventLog` (`IEventLog`) reads the log (`ReadAsync`) and hands out batches per consumer (`ClaimAsync`).
    A claim holds a transaction-scoped advisory lock (which needs no transaction id, so it doesn't hold the horizon
    back), so two workers of one consumer never get the same batch; `AcknowledgeAsync` moves the cursor (only
    forward).
  - As built (M6-A): every append also runs `pg_notify('aronia_events')` in its transaction, so the notification
    arrives when it commits. `PostgresWakeSignals` listens on one dedicated connection (`aronia_events`,
    `aronia_jobs`), reconnects with backoff after a failure, and wakes the worker loops (the search indexer, the
    webhook dispatcher, the jobs scheduler); each loop still polls on its interval, so a lost listener only slows it.
- **Retention classes.** Every event type declares one:
  - `audit` events (publishes, structural changes, schema, access, tokens and refusals) are kept forever, because
    they are the audit trail;
  - `draft` events (`entry.draftSaved` and similar draft-level events, which autosave produces often) are kept for
    90 days, matching draft checkpoints.

  The log stays append-only: what happened is never changed. Two writes touch an event's text without its place or its cursor: deleting a
  user pseudonymizes them, and a schema plan that renames a visibility group renames it in `entry.visibilityChanged`. Expired `draft` events are removed by a declared, non-destructive maintenance job.
- **Event types from modules.** A module registers event types with `cms.AddEventTypes(…)` ([Modules](#modules)): each has
  its name, retention class and labels in English and Norwegian (`LocalizedText`, the same type publish check titles
  use). The first version has no document or entry flag. A
  module type's name follows the webhook event rule in one place (`EventPatterns`): lower-case letters, optionally
  followed by a dot and letters, such as `form.submitted`, without digits, capitals, wildcards or extra dots. The part
  before the dot must not be one of the core's own event areas, taken from `EventTypes`, so `entry.somethingNew` is
  refused and `entry.*` keeps matching only entry events. The error also says that a newer Aronia may have taken the
  area, and that stored webhooks need the new name after a rename. The host's `EventCatalog` service is made from the
  core's types and the registered ones; `events.types`, the webhook save checks and emission checks read it. Event
  handlers match by `EventFilters` without reading the catalog. The host doesn't start when a name is registered twice,
  is one of the core's, is invalid or uses a core area, or lacks a label. An operation emits a registered type with
  `OperationContext.Emit`; a module's endpoint, job or handler emits one with `EventCatalog.AppendAsync` or
  `EventCatalog.Record`, in the transaction it writes in. Those methods refuse an unregistered type clearly;
  `IStorageSession.Events.AppendAsync` itself doesn't check, so a module doesn't call it directly. The event stores
  the registered retention class, so `retention.prune` removes a `draft`-class module event after 90 days as it does the
  core's, on both storages. Patterns such as `form.*` match module types and `*` includes them. A stored webhook may
  name a type whose module is no longer installed: it stays as it is, no module emits that type any more, and the
  admin shows the type's name. A host without the module still consumes events of its types from the log, and a
  site-only host registers the types without writing, so neither a site-only host nor a rolling deploy stops consumers
  or loses events.
- **Payload names the core reads.** The core's readers take a payload member only when it has the expected JSON kind;
  any other kind is absent. The names with a meaning to the core are `site` (string), `type` (string, a content type
  key), `locale` (string), `locales` (array of strings), `entries` (array of objects with `type` and `entry`, both
  strings with `entry` a UUID), `moved` (array of UUID strings), `user` (string, a person's id), and `owner` and `from`
  (actor references: objects with `kind` and `id`, and optionally `client`). Webhook and event-handler filters use
  `site`, `type`, `locale`, `locales` and `entries`, while the feeds and moves use `entries` and `moved`. A module that
  wants filters by site, content type or language sets `site`, `type` and `locale` or `locales` as strings (never
  another kind); `entries` and `moved` are the core's own shapes. Deleting a user matches top-level `user` equal to
  their id and `owner` or `from` actor references of kind `user` with their id: `user` gets the pseudonym and the
  top-level `email`, `name` and `userName` beside it are removed (so `{"user":"ada","name":"Contact form"}` loses its
  `name`), and `owner` and `from` get the pseudonym in their `id` and `client` and lose their nested `name` and
  `email`; a person's id under any other name stays. A payload holds ids and no personal data: webhooks,
  `entries.events` and the assistant get payloads as they are. `user` is indexed (`events_user`), so keep it short. The
  search and vector indexers read the entry and `entries` ids of every event, module events and event types from a
  newer Aronia included, so a module event costs only an extra re-index; the page cache follows cache tags only. Every
  way to emit (`OperationContext.Emit`, `EventCatalog.Record` and `EventCatalog.AppendAsync`) refuses a payload that
  gives a property twice or nests deeper than 32 levels, naming the event type (and the 32-level limit for depth), so
  stored payloads stay readable by every consumer. The admin, audit and history reads pass a payload through as JSON.
- **Actors for module events.** `EventCatalog.AppendAsync` and `Record` take the actor the event names. A handler uses
  `Actor.ForCode(handlerName, access)` (in `context.Session`'s transaction), so the handler's loop skips the event it
  caused; a job uses `Actor.ForCode(context.Run.Job, access, Actor.OriginOf(context.Run.Actor))` (in the session it
  writes in), keeping the handler that queued it as origin, so that handler's loop skips it too. An endpoint uses the
  request's actor, or `Actor.ForCode` for code it runs as. Passing `Actor.System` makes a handler that listens to what
  it emits feed itself.
- **Read surfaces built on the log:**
  - entry history (`GET /entries/{id}/events`);
  - audit (`GET /events`);
  - the change feed (`GET /feed`, published changes only, filtered per site);
  - environment sync ([11 DX](11-dx-testing.md#environment-sync); as built, M10-B, `sync.changes` reads the log in
    transaction order from a cursor the target keeps).

  Both feeds refuse a cursor read before a reset with `usage`/`badCursor` when the read reaches `content.reset` (the
  first event of the log `system.reset` leaves): the reset names none of the entries it deleted, so a reader going on
  would keep them. They refuse a cursor from before the database moved to another Postgres server in the same way, at once: its
  transaction id means nothing there. The refusal tells it to start over ([06](06-api.md#query-api), [11](11-dx-testing.md#the-local-dev-loop)).

## Webhooks

- Configured through the Authoring API or code. Each webhook has event types, optional filters (site, type,
  locale), a URL, a secret and headers. A header's name is 1 to 64 letters, digits and `-`, and not `webhook-*` or
  `Content-Type`, which Aronia sets, nor one that describes a message's content and a request can't carry as a header of its own
  (`Allow`, `Content-Disposition`, `Content-Encoding`, `Content-Language`, `Content-Length`, `Content-Location`, `Content-MD5`,
  `Content-Range`, `Expires`, `Last-Modified`): `badInput` on
  `/headers`. Its value is printable ASCII and tabs: a line break, another
  control character or a character outside ASCII is refused (`badInput` on `/headers/{name}`, without the value).
  Header values are write-only, and go only to the server they were given for: a `webhooks.update` that changes the URL's scheme, host or port gives the
  headers again (`{}` for none), or is `badInput` on `/headers`, naming them. The signing secret is never sent, so it stays.
- Deliveries are signed with HMAC-SHA256 following the Standard Webhooks convention (`webhook-id`,
  `webhook-timestamp`, `webhook-signature`), so common libraries verify them.
- A delivery worker sends them with exponential backoff and a dead-letter state. SSRF guards are checked at connect
  time ([09 Security](09-security.md#content-and-upload-safety)). A failing endpoint is disabled automatically after
  a threshold.
- Payloads are thin by default (ids, cache tags, links). `include: document` adds the document the event is about,
  and `where`/`select` filter and shape it ([Documents in deliveries](#documents-in-deliveries-m18-b)).
- A publish's cache tags include the referrers of any entry whose title or URL changed
  ([06 API](06-api.md#caching)), so one rename can produce many tags. Purge integrations send them in batches that fit
  the CDN's API limits. Every publish also carries the site's `x:{site}` budget tag for each site whose published
  content it can change (every site for a shared entry or referrer), so a response whose tags were collapsed over the
  budget is purged too.
- `aronia webhooks test <id>` and replaying a delivery are built in.

As built (M6-A):

- **Two kinds.** An `events` webhook gets each event whose type it subscribes to (`entry.published`, a prefix such
  as `entry.*`, or `*`), filtered by site, type and locale when it names any; its body is
  `{ "type": "<event type>", "timestamp", "data": { "id", "type", "at", "entryId", "changesetId", "actor", "payload",
  "cacheTags" } }` (the event as the log has it; since M18-B `include: document` adds `locale`, `document` and
  `documentReason`, [below](#documents-in-deliveries-m18-b)). A `revalidate` webhook gets the
  cache tags of every publish (below), for framework adapters and CDN purges.
- **Where they come from.** `webhooks.create` (and `list`, `get`, `update`, `delete`, `test`, `deliveries`,
  `redeliver`; permission `webhooks.manage`) or configuration: `Aronia:Webhooks:Endpoints:{name}` with `Url`,
  `Secret`, `Kind` and `Events` (since M18-B also `Sites`, `Types`, `Locales`, `Include`, `Where` as JSON text and
  `Select`), kept in step with the `webhooks` table at startup and read-only through the API
  (`refused`/`configuredInCode`; enabling a disabled one again is allowed). A secret is `whsec_` and base64 of at least
  24 bytes; one is generated when none is given and returned once. Secrets are stored as given in v0 (encrypted at
  rest with v1's data protection).
- **Dispatch.** The `webhooks` event consumer turns each event into one delivery per matching webhook created no later
  than the event, with the message id `msg_{eventId}` (and `_{part}`), unique per webhook, so a batch processed again
  after a crash adds nothing twice. The delivery loop (the worker role's `WebhookService`, every
  `Aronia:Webhooks:Interval`, default 2 s, or when events commit) claims due deliveries with `FOR UPDATE SKIP LOCKED`
  under a lease, at most 20 whose payloads come to at most 4 MB together (a larger one alone), and posts them, eight at a time.
- **Signatures** follow Standard Webhooks: `webhook-id` (the message id, the same on every retry and redelivery),
  `webhook-timestamp` (Unix seconds) and `webhook-signature: v1,<base64 HMAC-SHA256 of "{id}.{timestamp}.{body}">`
  keyed by the secret's bytes (the base64 after `whsec_`). `WebhookSignature.Verify` is the reference check; a receiver
  should also refuse timestamps more than five minutes off.
- **A delivery calls no operation.** The Authoring API answers a request with `webhook-id` and `webhook-signature` with `usage`/`notSupported`
  before it is authenticated and before anything runs or is recorded, whatever host name it came by: a refused operation is an event
  (`operation.refused`), which a webhook calling this API would be sent again and again.
- **Outcomes.** A 2xx succeeds. The status is the receiver's answer: a body that isn't finished within `Aronia:Webhooks:Timeout`
  (default 10 s, for the whole attempt), or whose connection ends first, is kept as far as it came and fails nothing. Any other status (or none within the timeout) is
  retried after 30 s, doubling (±10% jitter, at most 6 h) until `Aronia:Webhooks:MaxAttempts` (default 8), then the
  delivery is `dead`. `Aronia:Webhooks:FailureThreshold` (default 20) failed attempts in a row disable the webhook
  with its reason, once that run of failures also spans `Aronia:Webhooks:FailurePeriod` (since v1; default 24 h, kept
  as the webhook's `failing_since`): a receiver down for a while during a burst of publishing (a front end's redeploy)
  isn't switched off, and its pending deliveries go out on their own retry schedule when it is back (a delivery is
  `dead` after its attempts, about two hours; `webhooks.redeliver` queues it again). A success ends the run;
  `webhooks.update` with `enabled: true` turns it on again and resets the count. The first 2 KB of
  each response and the error are kept on the delivery for 30 days. `webhooks.test` posts a signed `webhook.test`
  message before its transaction opens, waits no lock or connection on the receiver, and records the delivery after
  with the receiver's answer (a concurrent revoke or deletion can't retract a request already going out; recording it
  still needs the operation's checks); `webhooks.redeliver` queues a delivery again, dead ones too.
- **A connection closed under a delivery** ([#316](https://github.com/oal/aronia/issues/316)). A receiver, or a proxy before
  it, may close an idle connection just as a delivery goes out on it. When a connection that has answered before ends with
  nothing at all read back, the sender posts the message once more at once, on a new connection (its address checked again), with the same
  `webhook-id` and a signature made then, and within the attempt's one timeout. Both are one attempt: the delivery's count, the
  webhook's failures and the metrics see only what the second got (the delivery's trace has an `aronia.webhook.connection_closed` event).
  A timeout, a status or any part of an answer is never sent again this way, nor a connection that couldn't be made or a new one
  that ends without an answer (a receiver that fails on the message); those wait for the retry. The receiver may have handled the first
  one, so it tells duplicates by `webhook-id` here too.
- **SSRF guards.** `SafeHttp`'s connect callback resolves the host and connects only to an address it checked:
  private, loopback, link-local, CGNAT, multicast, documentation and reserved ranges (IPv4, IPv6, mapped and NAT64)
  are refused, redirects are never followed, no proxy is used, and response reads are capped. A webhook URL must be
  absolute http(s) without credentials, https outside development, and not a private literal address.
  `Aronia:Webhooks:AllowPrivateTargets` allows private targets; unset, it allows them in development only (where the
  front end runs on localhost). A webhook from configuration can be allowed one by itself, over http too:
  `Aronia:Webhooks:Endpoints:{name}:AllowPrivateTargets`, for a front end on the host's own network. Webhooks made through the API
  stay with public targets.
- **Revalidation payload** (the contract `@aronia-cms/tanstack-start` and the other adapters implement in
  `handleRevalidate(request)`): one message per publish, `{ "type": "aronia.revalidate", "timestamp",
  "data": { "tags": ["e:…", "l:main:article:en", "a:…", "r:main:en", …], "event": { "id", "type", "at" },
  "part": 1, "parts": 1 } }`. The tags are the publish event's (`entry.published`, `entry.unpublished`,
  `entry.deleted`, `changeset.published`, `schema.applied`, `entry.moved`, any event with cache tags); the entry events
  of a changeset publish are left out, because the changeset's event carries every tag of the publish. More than
  `Aronia:Webhooks:MaxTagsPerDelivery` (default 250) tags are sent in parts. The adapter verifies the signature, then
  purges or revalidates every tag (`s:{site}` means the whole site; `x:{site}` names a response collapsed over the tag
  budget, and every publish that can change the site's content emits it). A site with a host per locale needs nothing else:
  the route tags already name the locale (`r:{site}:{locale}`), and the page cache keys its pages by host and path
  (the adapters send `Vary: Host` there), so a purge reaches each locale's host's pages.
- **Deploying a front end on a host per locale.** The front end tells the locale from the browser's `Host`, so whatever
  sits in front of it keeps that header (nginx: `proxy_set_header Host $host;`; Caddy and most platforms keep it by
  default), or redirects the aliases to their origins itself before the request reaches the front end. A proxy that
  sends its upstream's name instead makes every request an unknown host: a 404 on an indexable site
  ([07](07-frontend.md#which-site-and-locale)). Health checks may ask the pod's IP address or `localhost`: those hosts
  get the default locale's page (`noindex`, `Cache-Control: no-store`), so a probe on `/` passes.

### Documents in deliveries (M18-B)

Decided in M18's design, built in M18-B (as-built notes and deviations after the list):

- **The document follows the state the event is about.** Each event type declares a document source:
  - *published*: `entry.published`, `entry.moved`, and `entry.restored` of a published entry: the published document;
  - *draft*: `entry.created`, `entry.draftSaved`, `entry.variantCreated`, `entry.draftRebased`,
    `changeset.entryAdded`, `changeset.changeAdded`: the draft as a preview reads it in the event's layer (the shared
    draft, or the changeset the event names), through `DraftProjection` as a preview stack does;
  - *none*: `entry.unpublished`, `entry.deleted`, `entry.draftDiscarded`, `changeset.entryRemoved` and every
    non-entry event: `document: null`, ids only.

  The document is read **when the delivery is dispatched**, not as of the event (payloads carry no documents), so it
  may be newer than the event. Every delivery says what it carries:
  `"document": { "source": "published" | "draft", "layer": "shared" | "<changeset id>", "version": n, "locale", "body" }`;
  an entry unpublished or deleted in the meantime gets `document: null`. A receiver that needs the exact state reads
  the API with the version.
- **One delivery per (event, locale).** Documents are read for each locale the event names, narrowed by the webhook's
  locale filter; the message id is `msg_{eventId}_{locale}`. Changeset publishes are covered by their entry events,
  which carry `changesetId`. The delivery's locale is also the reading locale of its document's references, which
  resolve in that locale's reading chain ([06](06-api.md#entries-components-and-references-on-the-wire)); the document
  itself is read in that locale alone, never from a fallback.
- **`where` and `select`** are the Query API's own syntax ([06](06-api.md)), with no second filter language: `where`
  is checked against the document (on a *none* event, against the last published document when there is one), and
  `select` shapes the body, as `include: document` with a selection. They are allowed only on a webhook whose events
  are all entry events, and are validated against the model when the webhook is saved (`webhooks.create`/`update`
  refuse an unknown field there, never at dispatch).
- **Whose rights.** An API-created webhook keeps its creator as a stored actor (`StoredActors.RecheckAsync`, as runs and
  scheduled publishes do), and its documents are read with that actor's site, type and field permissions; a draft
  document also needs the creator to read drafts in that layer. When the creator lost those rights (or was deleted)
  the delivery goes out with `document: null` and the reason `documentWithheld`, and the webhook shows a warning.
  Webhooks from configuration are code and read as the system. So `webhooks.manage` is never a way around field
  permissions.
- **Draft events are not coalesced.** `entry.draftSaved` fires on every autosave; a webhook on it is noisy by design.
  The docs point to quieter events (`entry.checkpointSaved`, `changeset.reviewRequested`, `entry.published`).
  Coalescing per (entry, layer) over a window is later.
- **The catalog.** Event types come from the host's `EventCatalog` service, made from the core's types and the types a
  module registers with `cms.AddEventTypes(…)`. A webhook pattern matches a module type like any other: `form.*` matches
  `form.submitted` and `*` includes it. A stored webhook can name a type whose module is no longer installed: it stays
  as it is and the admin shows the type's name. A host without the module still dispatches events of that type from the
  log to matching webhooks, so a rolling deploy loses none.
- **`events.types`** (a read operation) lists every event type with its document source, retention class and a label
  (en and nb), for the admin's webhook form and the CLI, including module types.

As built (M18-B):

- **Where it lives.** `EventCatalog` (core, `Events/EventCatalog.cs`) is the host's service over the core's rows and the
  event types modules register with `cms.AddEventTypes(…)`: each row holds the document source, whether it is an entry
  event, and its labels in English and Norwegian. A new core event type needs a row there (the catalog throws at startup
  without one, and `WebhookDocumentTests` checks it). Module types have no document and are not entry events yet; saving
  a webhook with `include: document` on a pattern matching one is refused `badInput` for the same reason as any event
  that isn't an entry event. `entry.checkpointSaved` is a *draft* event too (the list above left it out), and
  `draft.leaseTakenOver` a *none* entry event. `events.types` (`GET /events/types`, `webhooks.manage`) returns them all,
  and `aronia webhooks events` prints them.
- **Saving.** `webhooks.create` and `webhooks.update` take `include` (`document`; `update` also takes `none`, which
  drops `where` and `select`), `where` (the JSON form; `{}` removes it on `update`) and `select` (an empty string removes
  it). `WebhookDocuments.Check` refuses with the Query API's own typed reasons: `where`/`select` without `include`, an
  `include` on a revalidate webhook or on a pattern matching any event that isn't an entry event (`*`, `changeset.*`,
  `user.*`) are `badInput`; an unknown type `unknownType`; `where` and `select` are parsed by the query engine against
  the webhook's `types` as a listing's `type` (`notFilterable`, `tooComplex`, `notSupported`, `badSelect`). Without
  `types`, `where` takes system fields only, as a listing without a type does. Configuration webhooks are checked the
  same way at startup, and a mistake stops the host. The CLI's `aronia webhooks create` and `update` take `--include`,
  `--where`, `--select` beside the URL, events and filters, and `--header "Name: value"` (repeatable; split at the first
  colon and trimmed; the headers given replace the webhook's; `--no-headers` on `update` sends an empty set). Header
  values are never printed, and the help says a value on a command line ends up in the shell's history.
- **Whose rights, as built.** The reader is whoever last saved the webhook's settings through the API (the creator, or
  the last to update anything but `enabled`): changing a URL never sends documents with someone else's rights. It is
  stored whole (`webhooks.reader`) and checked with `StoredActors.RecheckAsync` once per webhook per batch. A reader
  whose `content.read` has a site limit ([09](09-security.md#grant-limits-m21)) gets no document of another site's entry: its events go
  out with ids only (`documentWithheld`), whatever the `where` says, and what a document of theirs holds of another site's entry (a
  reference's stub, an expanded document, a link, a shared component) is left out as one that isn't live is. That holds at dispatch, at
  each attempt to send, and for whoever lists the deliveries with `payloads`. Field
  permissions in the codebase are edit permissions (`[RequiresPermission<T>]`): a field whose permission the reader lacks is left out of the body (at any depth of
  the body's documents: in components, plain objects and lists of them, rich text and expanded references, under the field's
  key or an earlier or newer one that isn't another field's own, with the title and URL it gives, and the values an asset's
  reference stub takes from its fields, null: `alt` from its alt text field, and `url`, `mediaType`, `width`, `height`, `focalPoint`,
  `placeholder` and `presets` from its file, whose name may be its title); a `where` naming such a field by any of these, a reader without `content.read`,
  or a reader who can't act any more (a revoked token, a deleted or disabled user) withholds the document
  (`documentWithheld`; the event still goes out, ids only) and sets the webhook's `documentWarning` (with
  `documentWarningAt`) until documents are read again. Reading drafts needs `content.read` as reading published
  documents does. A webhook from configuration reads as the system.
- **Locales.** The locales an event names are its `locale`, its parts' and routes' locales, and, when a publish wrote
  the invariant part, every locale the entry is live in. An event that names none (an invariant part alone, a
  delete) is delivered for every locale of the entry's sites, narrowed by the webhook's `locales`. The site is the
  entry's; a shared entry is read in the first site (of the webhook's `sites`, if any) that has the locale. The
  webhook's `sites` and `types` filters are checked against the entry itself, not only the payload (a draft save
  names neither).
- **The delivery.** `data` gains `locale`, `document` (`source`, `layer`: null for published, `shared` or the
  changeset id for drafts, `version`: the document's `sys.version`, the published version's id (null for a draft
  never published), `locale`, `body`) and, when the source has no document, `documentReason`: `documentGone` (nothing
  in that source and locale when it was dispatched), `documentWithheld` or `documentTooLarge` (its `body` is more than
  1 000 000 characters of JSON as sent, where a letter outside ASCII is six (`\u00e5`), with what it expands, or expands more than an answer may,
  [06](06-api.md#paging-selection-filtering); a narrower `select` helps). A *none* event carries `document: null`
  without a reason. With no document to check the `where` against, the event goes out (ids only); with one, an event
  whose document doesn't match isn't delivered. Message ids are `msg_{eventId:N}_{locale}` for webhooks with
  `include`; others keep `msg_{eventId:N}`.
- **Reading at dispatch, in bulk.** `WebhookDocumentReader` reads, per batch of events, the entries' heads in one
  query and then the documents in one query per webhook, source, layer, site and locale (two with a `where`: every
  document, then those that match), through `QueryEngine.DeliveryDocumentsAsync` (`DocumentQuery.EntryIds`, the
  listing's SQL with `entry_id = ANY`); a draft is read as a preview stack of its one layer reads it. Nothing is read
  per event (a batch whose documents are together more than an answer may expand is read again with half as many events, down to one,
  and the batches after it grow back), and the read happens at dispatch, as decided above, so a delivery may carry a newer state than its event.
- **Verification fixes (M18-C).** A document is read with its reader's rights, so nothing else hands it on with
  them: each delivery records its reader (`webhook_deliveries.reader`: kind, id and token); `webhooks.deliveries` with
  `payloads` shows a stored document only as the caller may read it (gated fields stripped by the same rule, no document without
  `content.read`, then `documentWithheld`; for a caller that withholds personal data, without those fields, which `withheld` names); a settings save that changes the reader withholds the documents of that
  webhook's undelivered deliveries (`document: null`, `documentWithheld`), and `webhooks.redeliver` does the same to a
  delivery read by someone other than the current reader, since either may now go to a URL the new reader chose.
  The dispatcher reads a webhook before it reads documents and inserts deliveries, so a save in between can leave a
  delivery read by the previous reader; the sender checks each claimed delivery's reader against the webhook's current
  one (`WebhookDocuments.CurrentReaderKey`: none without `include`, the system for a webhook from configuration, else its
  reader) and withholds a document read by another before it posts, in the claim's transaction. A document with no
  recorded reader (stored before readers were) counts as another's. Each attempt to send a document (the sender's retries
  and a redelivery alike) goes by its reader's rights at that time, read once per webhook for the claimed deliveries in the
  claim's transaction: a field they have lost the permission for is stripped from what is sent (the stored delivery keeps it,
  shown only as above), and a reader who reads nothing now (one who can't act any more, without `content.read`, or whose
  webhook's `where` names a field they may not see) gets no document (`document: null`, `documentWithheld`, stored so).
  Retention keeps an OAuth token's row while a webhook's reader names it (`PruneOAuthTokensSql`), so the recheck
  refuses it once it is revoked. Events of an entry whose row is gone by dispatch (a created entry removed, its changeset abandoned)
  go out with ids only and `documentGone`; the webhook's `types` and `sites` filters use what the batch's events say of
  the entry (its creation names its type and site; a draft save names neither, so with a type filter and no creation in
  the same batch such an event is not delivered). A `where` field is gated when it is gated on any of the webhook's
  types. The `sys` values derived from a gated field are nulled in the body and every document or stub in it
  (`sys.title` from a gated title field; `sys.url` and `sys.alternates` from a gated slug or a field the route names).
  `webhooks.update` refuses `where` or `select` (non-empty) on a webhook without `include` (`badInput`, pointer
  `/where` or `/select`) instead of dropping them. Deliveries of a batch are inserted in event order (ids within a
  millisecond are still random, so the sender's order within one is not guaranteed). Known limits, kept: reads are not
  shared across webhooks with the same source, layer, site and locale (each webhook's `where` and `select` shape its
  own read); `entry.restored` of an entry never published reads the published source (there is none, so
  `documentGone`); `entry.moved` of an unplaced page names no route, so it fans out to every locale of its site.

**Visibility (M20)** ([09](09-security.md#visibility-m20)): every entry event carries the entry's
effective `visibility` (`public`, `signedIn` or groups), so a receiver building a public index can drop the rest. A
webhook with `include: document` and `visibility: public` withholds documents of entries that aren't public (their
events go out with ids only, as `documentWithheld`) and leaves fields with a visibility out of the rest. Without it,
bodies carry everything the webhook's reader reads, as today. *As built (M20-B)*: `data.visibility` is a list of
requirements (`[]` public, `[["members"]]`), read when the event is dispatched (`null` once the entry's row is gone);
`visibility: "public"` needs `include` and refuses a `where` on a field with a visibility; `""` on update removes it. Since
M20-D it withholds draft documents too (events whose document is a draft's go out with ids only): the public reads no draft.
Since the M20 review "ids only" is literal: such an event's `payload` is `null` and its `cacheTags` empty (they named the
page's routes, moved paths and changed fields), for every event of an entry the public doesn't read when it is dispatched. Each
attempt to send such a webhook's delivery (the sender's retries and a redelivery alike) goes by what the public reads at that
time, with the entries' effective visibilities read once for the claimed deliveries in the claim's transaction: the event of
an entry that isn't public any more goes out with ids only (`documentWithheld`, its `visibility` as it is then), and a document
goes without the fields whose visibility leaves the public out in the model the host runs or the applied one, and without what
it holds of entries the public doesn't read (a reference's stub or expanded document and a field's internal link are `null` or
left out of their list, a shared component is left out of its list and a rich-text one out of the document's content, a rich-text
link keeps its target's id without its title and URL). The stored delivery keeps what dispatch made. A webhook's `documentWarning`
is set at a send as at dispatch (a `where` or `select` that no longer fits the model, a reader who can't read), and a document
that can't be shaped at a send goes out withheld (`documentWithheld`, ids only) rather than holding the sender on its claim.
Without it a webhook reads every field, `Visibility.Nobody` ones included.

## Jobs

A small scheduler kept in the database, with no external dependency.
 A webhook's refused `types`, `where` and `select` point at the field, and a failing webhook says since when (`failingSince`).
- **Jobs are declared in code** with a name, a schedule (cron or interval), a timeout, a concurrency key and
  **`Destructive: true|false`**. As built, the declaration is a static member, so registering a job reads no attributes
  at run time (`cms.AddJob<PruneVersions>()`):

  ```csharp
  public sealed class PruneVersions : IJob
  {
      public static JobDefinition Definition => new("versions.prune", "0 3 * * *") { Destructive = true };
      public Task<JsonNode?> RunAsync(JobContext context, CancellationToken ct) { … }
  }
  ```
- Runs are claimed with `SKIP LOCKED`, have heartbeats, are retried on failure, and are recorded in `job_runs`.
  `aronia jobs run <name>` exists, and destructive jobs need `--allow-destructive`, which nothing else implies.
- **Restored databases don't run jobs** until an operator turns the scheduler on for that environment, unless the job sets
  `RunsWhenRestored = true` (maintenance that removes expired data and sends nothing out, such as `forms.prune`). A copy of
  production started on a laptop never empties a recycle bin or sends emails. Local copies need the scheduler off for exactly this reason.
- As built (M6-A): schedules are five-field cron in UTC (`*`, lists, ranges, steps) or intervals (`30s`, `5m`, `2h`,
  `1d`). The jobs loop (the worker role's `JobService`, with `Aronia:Jobs:Enabled`, default on) turns every
  `Aronia:Jobs:Interval` (default 15 s), when a run is queued, or when a running run ends. After a failed turn, or one
  that finds a run whose outcome couldn't be written, only the interval counts. Each turn moves each due
  job's `jobs.next_run_at` to its next time with one conditional update (so one replica takes each slot and queues
  the run), then claims queued runs with `FOR UPDATE SKIP LOCKED` while a slot is free, without waiting for the runs it
  started, up to `Aronia:Jobs:MaxConcurrent` (default 4) in the whole process. Each job runs on the thread pool, so
  one that blocks synchronously before its first await doesn't hold the loop. Stopping the host cancels the running
  runs and waits for them to unwind. A job's schedule skips a slot while an earlier scheduled run of the same job is
  still queued and has never been attempted (`state = 'queued'` and `attempts = 0`), so slots of a slow job don't
  pile up: the update advances `jobs.next_run_at` and queues nothing. A run that is only running doesn't block
  queueing the next one, runs queued from code or by hand are never skipped, and a run waiting for a retry
  (`attempts > 0`) doesn't make the schedule skip slots. Both providers decide this in storage, so it holds with
  several workers: Postgres locks the `jobs` row with its conditional update and checks for a waiting scheduled run
  in a second statement with a fresh snapshot, and SQLite makes the same decision as its one writer. Queued runs
  are claimed one running run per concurrency key (the job's name by default; claims of one key are
  serialised by a transaction-scoped advisory lock and re-checked on a fresh snapshot, so two workers can't both claim
  it), under a lease (`Aronia:Jobs:Lease`, default 1 min) that a heartbeat extends a third of the way through. On
  SQLite a lease counts from when the claim or the heartbeat gets to write, not from when it asked: it may have waited for the one writer. A
  heartbeat that fails (the database briefly away) is logged and doesn't fault the run; a heartbeat that finds the run
  no longer its own (the lease ran out and another worker took it over) cancels the job, and the other worker records
  the outcome. A run past its timeout
  is cancelled; a failure is retried after 30 s, doubling, up to the job's attempts (default 3). An operation a job runs
  that waited too long for another one (`changesetBusy`, `entriesBusy`, `writeBusy`,
  [ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#waiting-730)) is no failure: the job waits and runs it
  again until its timeout, and an attempt that ends then says what it waited for. One that may already have acted outside
  Aronia is not run again; a worker that died
  leaves its run to be taken over when the lease runs out. `jobs.list`, `jobs.get`, `jobs.run` (202, queued; a
  destructive job needs `allowDestructive: true`) and `jobs.getRun` need `jobs.run`; `aronia jobs ls|show|run` wraps
  them. *M18-C*: a destructive run from a session-bound token (the admin's) also needs a step-up within
  `Aronia:Approvals:StepUpWindow`, as approving does (`stepUpRequired`, with `stepUp` naming the step-up page that
  returns to `/admin/system/jobs`); a token without a session isn't asked, and a session can't mint one to get past it
  (`tokens.create`, `clients.create` and `clients.rotateSecret` from a session need the step-up too, [09](09-security.md#approvals)). `jobs.list` says whether a restored database
  holds jobs back (`restored`), beside `schedulerOn` ([13](13-admin.md#system)). Since M10-B a restored database is detected ([11](11-dx-testing.md#environment-sync)): its scheduler queues and runs
  only jobs whose definition sets `RunsWhenRestored = true` until `aronia env adopt` (outside production), and `Aronia:Jobs:Enabled` still turns jobs off by hand.
  Built-in jobs: `retention.expired` (5 m: expired idempotency keys and confirm tokens, sign-in leftovers, and since M11-D lapsed edit leases), `retention.prune` (03:30:
  the retention table, 05), `versions.prune` (03:15, destructive: draft checkpoints past
  `Aronia:Retention:DraftCheckpoints`, keeping the ones published versions name as parents), `runs.prune` (03:20, destructive: runs that finished more than
  `Aronia:Retention:Runs` ago, 30 days, with their plans), `blobs.collect` (04:00,
  destructive: blobs nothing references, after a day's grace, and their cached transforms), `transforms.cleanup`
  (04:15: cached transforms unused for 30 days, except AVIF preset renders the background job made) and `transforms.avif` (M10-A, every 15 minutes and queued with the
  trigger `request` by an AVIF fallback: AVIF renders in the background, [media](#media)). `AddIdentity()` adds `users.recovery` (M8-A2: queued account emails —
  the recovery links people asked for on `/auth/recover`, invitations and administrator recovery links — queued by each
  request or operation as a run with the trigger `request`, unless one is queued already, and every 5 m for requests a
  lost run left; one attempt) and `oauth.registrations` (M8-B1, hourly: dynamically registered OAuth clients
  past their end with no live connection). Scheduled
  publishing, runs and the search indexer stay their own loops: they are state machines over their own tables and
  must run whether or not jobs are enabled.
- **Scheduled publishing is not a job.** It is changeset state, processed by a dedicated worker loop that is always
  on and idempotent ([03 Content model](03-content-model.md#changeset-lifecycle)). It processes due end times and
  changesets in time order. Each due changeset tries to publish together with the takedowns due at its moment as the
  actor who scheduled it, whose rights are checked again; what remains due comes down in batches of at most 500
  entries, and a changeset that couldn't publish together is validated alone on what is stored, failing with a generic
  problem when the database refuses the data.

### Jobs with input (M18-A)

Built in M18-A. A job is no longer only maintenance: it is any work declared in code that the worker's scheduler runs,
on a schedule or queued.

- **Typed input.** A job that takes input implements `IJob<TInput>`; the input is a record in a JSON serializer context
  (source-generated, so the core stays AOT-safe), stored on the run (`job_runs.input jsonb`), and its JSON schema is in
  `jobs.get`. Scheduled runs pass none, so a job with a schedule takes optional input or none.
- **Queued from code** through `IJobQueue`:

  ```csharp
  await jobs.QueueAsync<RenderPdf, RenderPdfInput>(new(entryId),
      new() { Key = $"pdf:{entryId}", ConcurrencyKey = $"pdf:{entryId}", NotBefore = later }, ct);
  ```

  Inside an event handler (`context.Jobs`) or an operation (`ctx.Jobs` on the `OperationContext`, for a module's
  operations) it joins that transaction, so a rollback or a dry run queues nothing; the `IJobQueue` resolved from DI
  uses its own. A run queued in a handler or an operation records who queued it as the run's actor. `Key` deduplicates: while a run of the job with that key is queued, queueing again returns that run (this
  generalises the `request` trigger, which becomes `code`). `NotBefore` delays it.
- **Concurrency per run.** `ConcurrencyKey` can be given per run, falling back to the definition's key and then the
  job's name; `Aronia:Jobs:MaxConcurrent` (default 4) caps the runs in progress in the process, shared by the worker
  loop and direct `RunPendingAsync`/`RunDueAsync` calls.
- **Input from the CLI and the admin** is JSON (`aronia jobs run render-pdf --input '{…}'` or `--input @file.json`; the
  admin's JSON editor validates against the schema), checked by `jobs.run` in the core, which refuses with the schema's
  errors. A job whose input is required has no plain "run now".
- **Input is data with a retention.** It is pruned with its run (`retention.prune`), emptied by
  `aronia sync pull --scrub`, and shown only to holders of `jobs.run`.
- **Changing content.** A site's jobs change content only through operations: `JobContext.ExecuteAsync` runs one as
  `system:{job name}`, an actor holding only what `Aronia:Access:Grants` gives it (reading content by default), with
  every rule applying as for any caller. `JobContext.ExecuteConfirmedAsync` runs an operation that needs confirming
  (such as `changesets.abandon`): it runs the operation's dry run and then the call with the token that gave, without
  exposing either; an operation that needs no confirmation runs too. The plain `ExecuteAsync` still answers
  `needs_confirmation`/`confirmTokenRequired`. With an idempotency key that already stored a result,
  `ExecuteConfirmedAsync` returns it before the dry run; a change between its dry run and its call is
  `conflict`/`approvalStale` and changes nothing. Built-in jobs keep their direct storage access.
- **As built (M18-A).** A job with input is registered with `cms.AddJob<TJob, TInput>()` and declares
  `static JsonTypeInfo<TInput> InputType` (its JSON schema comes from that contract, as operations' do); a job with a
  schedule and input sets `InputOptional = true`. `IJobQueue` is in DI (its own transaction) and is
  `EventHandlerContext.Jobs` in a handler (the handler's); input that doesn't fit the contract throws there, and
  `jobs.run` refuses it with `badInput` and the errors under `/input`. `Key` deduplicates only against a run that is
  queued and was never attempted (`job_runs_waiting_key`), so a run being retried or running doesn't swallow new work.
  `job_runs` has `input jsonb` and `key text`; the trigger is `schedule`, `manual` or `code` (rows that said `request`
  became `code`). `Aronia:Jobs:MaxConcurrent` (default 4) caps the runs in progress in the process for the worker loop
  and for `RunPendingAsync`/`RunDueAsync` too; those direct calls still run queued runs until none is left, and await
  them. They return without waiting for a slot when nothing is runnable, even beside a loop whose slots are all busy,
  and throw `InvalidOperationException` when called from inside a running job, because a job queues work with
  `IJobQueue` instead. A slot freed by a direct call wakes the worker loop. `jobs.get`
  shows `inputSchema` and `inputRequired`, a run its `input`, `key`, `concurrencyKey` and `notBefore`. Deviation:
  `aronia sync pull` carries no job runs, so there is nothing to scrub there; instead adopting a restored database
  (`aronia env adopt`) empties every run's input, which came from another environment. `JobContext.ExecuteAsync` and
  `JobContext.ExecuteConfirmedAsync` run an operation as `system:{job}` in its own transaction (`Actor.ForCode`).

## Event handlers

Built in M18-A ([ADR 0030](../adr/0030-event-handlers-commit-with-their-cursor.md)). An **event
handler** is the site's own code reacting to events after they commit. It never runs before a write and can't veto or
change one: rules stay in the core.

```csharp
public sealed class NotifySlack : IEventHandler
{
    public static EventHandlerDefinition Definition =>
        new("slack.articles", ["entry.published"]) { Types = ["article"] };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken ct)
    {
        var published = e.Payload<EntryPublishedPayload>();
        await context.Jobs.QueueAsync<PostToSlack, PostToSlackInput>(new(e.Event.EntryId!.Value), ct: ct);
    }
}
// cms.AddEventHandler<NotifySlack>();
```

- **Its own consumer.** Each handler is a consumer named `handler:{name}` with its own cursor, so a slow or broken
  handler holds back only itself. The framework claims batches; the handler is called once per event its definition
  matches (the host's event types, including a module's, with `entry.*`/`*` prefixes, and optional sites, types, kinds
  and locales; sites, types and locales filter as they do for webhooks); events it doesn't match only move the cursor. `Kinds` names the manifest's
  kinds (`page`, `entry`, `component`, `asset`) and is resolved to type keys against the registry's current schema
  when an event is matched, so a type added while the host runs is followed; an event that names no type matches, and
  `Types` and `Kinds` together narrow.
  At startup the host warns once for each handler type key the model doesn't have by key or an earlier name (a
  warning, not a refusal: an older host may meet a newer model). Delivery is at least once; the event's id is the
  idempotency key. Each event is handled in its own DI scope; `e.Payload<T>()` reads the payload as its public record.
- **A handler decides, a job does.** The handler gets the batch's storage session: what it writes there (above all
  queueing a job, [Jobs with input](#jobs-with-input-m18-a)) commits in the same transaction as its cursor moving
  past the event, so a job is queued exactly once. So handlers must be quick: slow or outbound work (HTTP calls,
  emails) goes into a job, which has retries, timeouts and a run record. A handler that calls out itself still works,
  at least once. The rule is enforced, not only written: a handler running longer than 5 s logs a warning that names
  it, its timeout (default 30 s) fails it with a message that says to queue a job, `IEventHandler`'s documentation,
  `AgentRules` and the generated skill state it, the website's docs have a guide page on it, and the starter ships an
  example handler that queues a job.
- **Failures park.** A failing event is retried with backoff (30 s, doubling, `MaxAttempts` default 5) while the cursor
  waits, so order holds; after the last attempt the event is **parked** for that handler (a `handler_failures` row
  with the error and attempts) and the cursor moves on. `OnFailure = Block` keeps today's consumers' behaviour (retry
  forever) for a handler that needs strict order. The core's own consumers (search, vector, webhook dispatch) keep
  blocking: skipping an event there would corrupt derived data.
- **Waiting for another operation.** A failure with `changesetBusy`, `entriesBusy` or `writeBusy` is no attempt: someone else's long
  write never parks an event. It is recorded as a `retrying` row with the busy error and the attempts the event had, and
  tried again after 30 s, so `handlers.list` (`waitingOn`), doctor and the admin show it and `handlers.skip` can move the
  handler on. The row's `reason` (`changesetBusy`, `entriesBusy` or `writeBusy`, null for a failure of the handler's own) is how they
  tell a wait from a failure and word it, never the error's text. A **replay** that waited is parked again with the busy
  error, its reason and the attempts it had, as any failed replay is, and the replays behind it go on in the same run.
  It is not left marked `replay`: it would be tried on every run, hold up the replays behind it, and one that waits for
  itself would never end, with nothing to show why. A handler that waits for itself, having locked in its own session what an operation it runs needs, stays
  there until it is skipped. The handler's own timeout still counts as an attempt, and so does an operation that may
  already have acted outside Aronia, which fails as a `conflict`.
- **Where it starts.** A new handler starts at the end of the log, not at its beginning; `StartAt = Beginning` asks for
  a backfill. A renamed handler is a new one. A handler no longer declared keeps its cursor row, shown as "no longer
  declared" by `handlers.list` and doctor until `handlers.forget` removes it and its parked events.
- **Restored databases.** A handler claims nothing while the database is restored (it is outbound unless its definition
  says `RunsWhenRestored = true`); adoption moves every outbound consumer's cursor to the end of the log (the reset
  that today names `webhooks` only).
- **Changing content.** Only through operations: `EventHandlerContext.ExecuteAsync` runs one as `system:{handler name}`,
  holding only what `Aronia:Access:Grants` gives it (reading content by default), and `EventHandlerContext.ExecuteConfirmedAsync`
  runs one that needs confirming, as jobs do. A handler skips events its own actor
  caused unless its definition sets `IncludeOwnEvents`, so a handler that edits on publish can't feed itself. The
  same goes for the recommended pattern, a job that does the edit: a run queued through the handler's context records
  the handler as its actor, the job then acts as `system:{job}` with the handler as its **origin** (the actor's
  `origin`, carried on through jobs it queues in turn, a run's later chunks and a changeset it scheduled), and the handler skips events whose actor has it as origin. A
  handler and a job can't share a name (they would be one actor): the host refuses to start.
- **Operations.** `handlers.list` (definitions with their events and kinds, cursor, lag), `handlers.failures`, `handlers.replay` (one parked event or
  all), `handlers.skip` (past a blocked event, with a confirm token) and `handlers.forget`, under the permission
  `handlers.manage`; the CLI's `aronia handlers ls|failures|replay|skip|forget`. No curated MCP tool.
- **Tests** run them like the other loops: `EventHandlers.RunAsync()` on an `AroniaTestHost`, or the `worker` role.
  As built: `host.RunEventHandlersAsync()` waits until every committed event is below the consumers' horizon
  (`host.WaitForEventsAsync()`; under a parallel test run another test's open transaction holds it back) and then
  runs them, so a test can assert right after.
- **As built (M18-A).** `src/Aronia.Core/Events/EventHandlers.cs`; the worker loop wakes on the event log's
  notifications and polls every `Aronia:EventHandlers:Interval` (5 s; `Enabled`, `BatchSize` 100 and `SlowAfter` 5 s
  are there too). Each event is one transaction: the handler's consumer claimed with a transaction-scoped advisory
  lock, its cursor read, the event handled in the session, the cursor moved, committed; a failure rolls that back and
  records it (`handler_failures`, re-checking the cursor didn't move) in a transaction of its own. Backoff is 30 s
  doubling, at most an hour; a blocking handler never parks. A replay marks parked rows `replay`; they are handled
  first, out of order, and their rows go with that commit. `EventFilters.Matches` is the one filter webhooks and
  handlers share. A handler's consumer is created at startup at the end of the log (or its beginning with
  `StartAt = Beginning`); restored mode and adoption treat every handler without `RunsWhenRestored` as outbound, beside
  `webhooks`. `system:{name}` actors (`Actor.ForCode`) take their grants from `Aronia:Access:Grants` under that id, and
  are not Aronia itself (`Actor.IsAronia`: no approval, lease or confirmation is waived for them); `StoredActors`
  derives them again. Deviations: an operation a handler runs through `ExecuteAsync` commits in its own transaction
  (the executor owns one per operation), so it is at least once, not tied to the cursor; on SQLite it joins the
  handler's transaction once the handler has written in its session, and the dry run `ExecuteConfirmedAsync` runs there
  also leaves that transaction as it was. `context.IdempotencyKey`
  (`{handler}:{event id}`) is the key to pass for writes that must happen once, and queueing a job (which does join
  the handler's transaction) stays the exactly-once way. `handlers.skip` parks the event it passes (it stays
  replayable) rather than dropping it. `handlers.forget` is `POST handlers/{handler}/forget` (no operation is a
  `DELETE`). Doctor reports parked events, a handler waiting on a failing event or for another operation, and handlers no longer declared.
  Verification fixes: a handler's transaction sets `statement_timeout` to its timeout, and a timed-out attempt whose
  session can't roll back (a statement still running) has its connection ended (`IStorageSession.AbortAsync`, which
  waits until the backend is gone) before the failure is recorded, so the claim is free for it; whenever the cursor moves, every retrying row at or behind it (an event the
  handler stopped matching) is dropped, and "waiting on" counts only rows after the cursor; `system.reset` truncates
  `handler_failures`, and adoption deletes the outbound handlers' failures with their cursors; `handlers.replay`
  counts only what it marked and refuses a handler no longer declared; a replay that fails is recorded under the claim.

## Search

- **Full text in Postgres:**
  - `search_documents` is built from published documents by an event consumer;
  - each field's weight comes from `[Searchable(Weight)]`;
  - each locale has its own text-search configuration (`locales.fts_config`);
  - `pg_trgm` covers fuzzy title matches.

  Nothing is hard-coded (such as `body->>'title'`); everything comes from the schema.
- **On [SQLite storage](02-architecture.md#sqlite-storage)** search uses FTS5 and ranks, stems and excerpts in C# by the same rules: word forms in 28 languages,
  stop words in English only, the same queries and snippets. Vector search needs Postgres.
- **Vector search** (the `Aronia.Search.Vector` package):
  - pgvector embeddings per (entry, locale) from an `IEmbeddingProvider` (an OpenAI-compatible endpoint, Ollama,
    and others);
  - chunking for long rich text;
  - an HNSW index, with the dimension taken from configuration and checked at startup;
  - **hybrid** ranking by reciprocal rank fusion of full-text and vector results.
- Query API search (`GET /search`) respects site, locale, visibility, a listing's `where` (applied before candidates
  are chosen, in full text and vector search) and preview overlays. Authoring search also
  includes drafts and is filtered by permissions.
- As built (M4-B): `search_documents` holds one row per published document (shared entries once per locale, like
  published documents). The **search indexer** (`SearchIndexer`, consumer `search`, the worker role's
  `SearchIndexService`, every `Aronia:Worker:SearchIndexInterval`, default 2 s) claims the events after its cursor (in
  transaction order, so a late-committing publish is still indexed), recomputes the search documents of every entry
  they name (a changeset's publish names its entries) from the published documents, removes those no longer published,
  and rebuilds everything after `schema.applied` and whenever a locale's `locales.fts_config` or the search rules'
  stamp differs from the configurations the search documents were built with (recorded in `system_keys` as
  `search.fts`, checked at the start of every pass; in a rolling deploy an old host disagrees with the new fingerprint,
  so both rebuild until the old host stops — stop old hosts first). Indexing is idempotent, so a batch processed twice after a crash does
  no harm. The indexer writes a document's text only beside the document at the etag it read; an entry whose document
  changes meanwhile is read again a bounded number of times, and one that keeps changing keeps its existing row's `tsv`
  and `words` with only its snippet columns cleared (its own event follows), while an entry without a row gets a
  title-only row from `head` until its event indexes the whole document. A document too deep to parse is still indexed
  by its title from `head`, without a kept snippet text. On Postgres the draft search documents have the same etag guard
  and bounded reread; SQLite reads and writes a batch in one single-writer transaction, so no gap exists there. A
  preview stack's search reads its admitted drafts newest first in bounded batches, cut to their searchable roots and
  matched in Postgres, instead of every drafted document whole; the 1 000 cap is on matches, not on drafts read. The
  whole search shares one deadline (`Aronia:Query:StatementTimeout`): every statement, from the first to the snippet's
  headline in the same transaction, gets the time left as `SET LOCAL statement_timeout`, so a stack's batches cannot run
  past it. The search text is read once in C# (`SearchTexts`) from the document: the title at weight A, each
  `[Searchable]` field at its weight (rich text by its text blocks), and the weighted texts are sent to Postgres per
  weight, where `to_tsvector` in `locales.fts_config` of the document's locale turns them into the search vector and
  words; SQLite runs the same C# definition. Rules are keyed by component/object type and field, never by whole path, so
  a document is read once in document order whatever combinations of component types its type allows. A `[Searchable]`
  field inside an embedded component or plain object (any depth, also a component embedded in rich text) contributes its
  occurrences at its own weight; a shared component is not followed. Rich text stops at embedded components, so a
  component's rich text is searched only through the component's own `[Searchable]` fields. A field with a visibility, a
  nested field that asks for a permission, or the applied model's restriction takes its branch out (an entry's own
  searchable field that asks for an edit permission is indexed). Personal data is indexed: an entry is still found by a
  searchable personal field; only a snippet read as an actor that withholds personal data is cut from the other
  searchable fields ([08](08-agents.md#personal-data)). Nested components and plain objects contribute at most 100 000
  characters per entry, cut in document order (`SearchTexts.NestedTextLimit`), so a page of many components stays bounded.
  Rich-text text nodes within a block are joined as written: a word split by a mark (`Half**word**`) is indexed as
  `Halfword`, not `Half` and `word`, on both storages and also in models without components (Postgres used to join a
  block's text nodes with spaces; SQLite already joined them as written). There is no separate SQL path walk: a document
  without a kept snippet text, and a preview stack's drafted documents, have their text read by the same C# definition
  (the stack's drafted documents are filtered by the reader's visibility, types and `where`, read newest first in bounded
  batches, cut to their searchable roots, and each batch matched in Postgres with its vectors built once; the walk stops
  at the 1,000 candidate matches or when the admitted drafts run out, and published documents match together with them so
  the newest 1,000 matches are ranked—a draft whose text wasn't read is never matched as empty text); Postgres only runs
  `ts_headline` over the text, in one statement after the search when no kept text is available. Since v1 a search can return snippets (`snippet=true`,
  [06](06-api.md#query-api)): `ts_headline` over the hits' searchable text, computed when read for the page's hits
  only, from the text kept with the search document (below), each with the heading above its first match when it has one (`section`), and
  with `prefix=true` the last word of the query also finds the words it begins, for search as you type (both since
  0.1.0-preview.6, [06](06-api.md#query-api)). For that a search document also keeps its words as written
  (`search_documents.words`: the same expression in the `simple` configuration, with a GIN index of its own; a pass
  rebuilds every search document when one has no words). `pg_trgm` fuzzy title matching and Authoring API search are not built yet.
- **The text snippets are excerpted from** is kept with a published document's search document, on both storages: taking it out of a long
  rich text for every hit was most of what a search with snippets cost.
  - `snippet_text` is the entry's searchable text as a snippet has it ([06](06-api.md#query-api)), its first 20 000 characters, and
    `snippet_outline` which heading each part of it is under. The indexer makes both with the rest of the search document
    (`SearchSections`), 100 entries a transaction. On Postgres `snippet_tags` has what the parser reads as tags in the text, for the
    section, and `snippet_words` its words as written, where `prefix=true` finds the words to mark (at most 32): reading the text for either
    took as long as excerpting from it. `words` can't stand in for them: it has the whole document's words, and one split by formatting in pieces.
  - It is used only while it is the text of the document as published now: `snippet_etag` is the etag of the document it was made
    from, and `snippet_fields` is the stamp of the search rules it was made by (`SearchSections.Stamp`, which includes
    the rules of nested components and objects). The `search.fts` fingerprint also includes that stamp, so a deploy that
    adds or changes a nested searchable field rebuilds the search documents even without a new migration. After a publish
    the indexer hasn't reached, or a model that searches other fields (one given a visibility, say), the snippet is made
    from the document instead. So it never shows what the entry no longer says, or a field that isn't searched. A move
    changes only the URLs of the pages below, which keep their texts (one the indexer is writing as the page moves is
    indexed again after it, from the event's `moved`).
  - A preview stack's drafts, and drafts in `entries.search`, have no kept text: they are few and rewritten at every autosave,
    and their text is read in process by `SearchTexts` (and headlined by Postgres for the page's rows).
  - `SearchSections.Version` and SQLite's `SearchText.Version` were raised when rich text stopped at embedded components;
    Postgres migration `0024` deletes the `search.fts` fingerprint so the index is built again.
- As built (M10-A), **vector search** (`Aronia.Search.Vector`, `cms.AddVectorSearch()`, configured by
  `Aronia:Search:Vector`; [ADR 0026](../adr/0026-vector-search-on-pgvector-with-microsoft-extensions-ai.md)):
  - **Embeddings** come from a Microsoft.Extensions.AI `IEmbeddingGenerator<string, Embedding<float>>` (what the spec
    called `IEmbeddingProvider`): the host's own when it registers one (any MEAI generator: OpenAI's SDK, Azure,
    OllamaSharp, …), else one of two built in over plain HTTP, `Provider: openai` (an OpenAI-compatible
    `POST {Endpoint}/embeddings`: OpenAI, Azure OpenAI's v1 API, Ollama's `/v1`, vLLM, LM Studio) or `Provider: ollama`
    (`POST {Endpoint}/api/embed`). `Model` and `Dimensions` (1–2000) are required; `ApiKey` goes in the
    `Authorization` header only and is never logged. Connections go through `SafeHttp`: a provider on loopback or a
    private network only when the endpoint is an IP literal there or `localhost`, or with `AllowPrivateNetworks`.
  - **Storage**, in the host's database and system schema, made by the package's startup task (never by the system
    migrations, so hosts without the package need no pgvector): `CREATE EXTENSION IF NOT EXISTS vector` (in the system
    schema when it isn't installed yet; its type and operators are then named through the schema it lives in),
    `vector_meta` (the model and dimensions the index was built for, when a full build finished, and `fields`: which
    fields' text it holds, by type) and
    `vector_chunks` (`site_id`, `entry_id`, `locale`, `chunk`, `type`, `visibility`, `text_hash`, `embedding
    vector(Dimensions)`, an HNSW index with `vector_cosine_ops`). Another model or dimensions at startup drop and make
    `vector_chunks` again (under an advisory lock), and the indexer builds it from the published documents.
  - **Chunks.** A published document's text is its title and its `[Searchable]` fields without personal data (rich text block by block, stopping
    at embedded components; the same nested components and plain objects, skipping shared components and inherited
    restrictions, and the same 100 000-character limit on nested text per entry, cut in document order), as paragraphs
    packed into chunks of about `ChunkCharacters` (1500), a longer paragraph cut at words with `ChunkOverlap` (200)
    repeated, at most `MaxChunksPerDocument` (64); one row per (entry, locale, site) chunk. `DocumentText.Version` is
    part of what a chunk is made by (`vector_meta.text_version` and each chunk's text hash), so a change to the rule
    drops the chunks at startup and has them embedded again.
  - **What the provider gets.** Those chunks, for every published entry, the ones only members may read included: a
    search finds them for the readers they admit, which takes an embedding. And what visitors search for, in the
    vector modes. Never a field with a visibility, and never a `[PersonalData]` field: neither goes in a chunk, though full-text search, which
    stays in the database, has personal data where the field is `[Searchable]`. A title that is a personal field's text is
    left out too. Inside components and plain objects no field
    that asks for a permission goes in either; personal data can't be marked there (`ARN0028`). Whether the site's text may go to the provider at all is the operator's decision; one on the
    host's own network (Ollama) keeps it there.
  - **When a field becomes personal data** (or gets a visibility), the index holds text it shouldn't. The indexer compares `vector_meta.fields`
    with the applied model on every pass; when they differ it first removes the chunks of the types that had such a
    field (or one inside a component or plain object that isn't taken any more, there or through one of the fields that hold it), whether or not the provider answers, then builds the index again. An index from before it kept `fields`
    is treated as one that held personal data, so upgrading rebuilds it only where the model has some. What a provider already received is
    beyond the host's reach.
  - **After a rolling deploy with such a change**, have the index built once more. A worker still on the previous version of Aronia (the one
    that sent personal data) or of the model can embed an entry by the old rule after the new one has rebuilt, and that chunk stays until the
    entry is published again or the index is built again. Once the last old host has stopped, run
    `UPDATE aronia.vector_meta SET fields = NULL, built_at = NULL WHERE id = 1` (with the site's own schema name): a worker's next pass builds the index, and sends the provider only text it has no embedding for. Stopping
    the old workers before the new version starts avoids it.
  - **The indexer** (`VectorIndexer`, consumer `search.vector`, the worker role's `VectorIndexService` every
    `IndexInterval`, 5 s, or when events are committed) works like the full-text one: it claims the events after its
    cursor, re-embeds every entry they name (and removes what is no longer published), rebuilds everything after
    `schema.applied` or `content.reset` (which removes the deleted entries' chunks) or when the index was made anew, and acknowledges. A chunk's embedding is first looked up by the
    SHA-256 of the model and its text among the stored chunks, so unchanged text (a republish, a rebuild) costs no
    provider call; the provider gets batches of `BatchSize` (64) texts at most `MaxRequestsPerMinute` (300) a minute. A
    failing provider fails the pass before the batch is acknowledged, so the next pass tries again; indexing is
    idempotent. Vector search trails publishing as full text does. Every build, the first included, runs under the
    consumer's claim (M10-B), so two workers never build at once and an older build can't overwrite fresher chunks.
  - **Search** (`mode=semantic` and `mode=hybrid` on the Query API's `search`, REST, batch and GraphQL; [06](06-api.md#as-built-m4-b-preview-stacks-batch-and-search)):
    The reader's visibility, the sought types and locale, the site, a preview stack's replaced documents and `where`
    all filter the documents inside the nearest-chunk scan (and in full text before its candidate cap), so a filtered
    search chooses its candidates from those it admits. A vector search ranks at most `Candidates` (200) documents,
    each at its nearest matching chunk; its approximate HNSW scan reads at most `Candidates * 4` (800 by default)
    chunks and groups them into documents. If the chunks already give `Candidates` documents or there are no more
    matching chunks, nothing else runs. If the approximate scan returns fewer chunks than its limit (the iterative
    scan stops at `hnsw.max_scan_tuples`, and any search with fewer than that many matching chunks is short too, so a
    small site always runs both statements), or its chunks group into fewer documents than `Candidates` while more
    matching chunks exist, a second statement ranks every matching document by its nearest matching chunk instead,
    with a deadline of its own of at most `Aronia:Query:ExactSearchTimeout` (default 1 second) or the Query API's
    remaining statement timeout, whichever is less, and vector searches run without JIT. If that deadline runs out,
    the answer is what the approximate scan found (hybrid keeps its full-text list), uncached and with a
    `searchApproximate` warning. The query text is embedded (the last `QueryCacheSize`, 1024, kept in memory, least recently used out first; a new
    one within the request's `search` rate policy and this replica's own query budget, `MaxQueryEmbeddingsPerMinute`
    120 and `MaxConcurrentQueryEmbeddings` 4, apart from the indexer's pace; without room the search ranks by full
    text with a `searchFallback` warning, M10-B), the nearest chunks in the site and locale that the reader may see
    (each chunk carries its document's visibility as indexed) are read through the HNSW index (`hnsw.iterative_scan = relaxed_order`, `ef_search` 400, set for the
    transaction, so filtered scans keep going), each document at its nearest chunk's cosine distance, at most
    `Candidates * 4` (800) chunks grouped to at most `Candidates` (200) documents (ranked as documents by their
    nearest chunk, with the exact ranking as above), joined to the read source so only documents it still has as
    published count (a stack's drafts and takedowns replace them) with visibility as full text applies it. `semantic` ranks by
    similarity (1 − distance); `hybrid` fuses the full-text list and the vector list by **reciprocal rank**: each list's
    rank r (1 first) adds 1 / (60 + r), so a document found both ways ranks above one found one way. In a preview
    stack, drafted documents rank by full text only: their embeddings aren't computed per request (`hybrid` finds them,
    `semantic` shows the stack's published documents it doesn't replace). A provider that fails a search is
    `unavailable`/`embeddingsUnavailable` (503); without the package, or before startup made the index, the vector
    modes are `usage`/`notSupported`.
  - **Locally** with Ollama: run Postgres with pgvector (`podman run … docker.io/pgvector/pgvector:pg18`), `ollama pull
    nomic-embed-text`, and start the sample with `Aronia__Search__Vector__Provider=ollama`,
    `Aronia__Search__Vector__Model=nomic-embed-text` and `Aronia__Search__Vector__Dimensions=768` (the sample adds
    vector search only when a model is configured).
- **Not in core:** what people search for, which the [statistics module](#statistics) counts; best bets and synonym management, candidates for
  modules.

## Media

- **Blob store** abstraction (`IBlobStore`): the file system (built in), S3-compatible stores and Azure Blob (packages,
  built in the v0 gap phase). Blobs
  are content-addressed by SHA-256, so uploading the same file twice stores it once. Uploads stream as multipart in v1. Resumable
  [tus](https://tus.io/) uploads for very large files come after v1.
- **Images.**
  - Probed on upload: dimensions, media type, a ThumbHash placeholder, and coordinates stripped from its metadata.
  - **Decompression bombs are refused before decoding:** the dimensions are read from the header and checked against
    a pixel limit (default 64 megapixels) and the maximum output size.
  - Transforms with NetVips (MIT, over libvips). ImageSharp was rejected because of its licence: see
    [02 Architecture](02-architecture.md#technology-choices). Transforms: `w`, `h`, `fit` (`cover`, `contain`, `fill`, `inside`), `fmt` (`avif`, `webp`, `jpeg`,
    `png`), `q`, `dpr`, and focal-point aware cropping.
  - **Named presets** are declared in code (size, fit, formats), appear in the manifest and never need a signature.
  - **AVIF has a CPU budget.** AVIF encoding is far slower than WebP. Concurrent AVIF encodes are capped by a
    semaphore. When the budget is full, the request gets WebP, and a background job pre-generates AVIF for presets.
  - Results go to a disk/blob cache with LRU cleanup, behind the CDN.
- **The transform policy** decides which parameters need no signature ([07 Frontend](07-frontend.md#images)).
  Requests outside it need an HMAC signature. Transforms can break unnoticed for months, so
  an integration test renders every documented parameter.
- **External transformers** (imgproxy, Cloudflare Images, a CDN's image service) can replace the built-in one
  through `IImageUrlBuilder`.
- **Video and audio** are stored and served with range requests. Metadata comes from ffprobe when it is available.
  Transcoding is out of scope; use a video service through a module.

As built (M6-A, the v0 subset: WebP, JPEG and PNG, a basic pixel cap; M10-A added AVIF with its budget and the
decompression-bomb checks):

- **Blob store.** `IBlobStore` with the built-in `FileSystemBlobStore` (`cms.UseFileSystemBlobs("./data/blobs")`):
  keys `blobs/ab/cd/<sha256>.<id>` and `transforms/ab/<sha256>/<params hash>.<id>.<ext>`, written to a temporary file and moved
  into place. The id is new each time a file is stored ([removing files](#removing-files)), so a file is found by its row's
  `storage_key`, never by its hash alone. The folder is made for the host's user only (mode 0700 outside Windows), since it holds
  files that aren't published; one that is there keeps its access. `schema check` makes none and warns when the folder is missing
  and couldn't be made; reading a missing folder makes none. Files stored by earlier versions have keys without one, and keep them. So copying
  another host's folder of blobs gives this host no file: a site moved by environment sync fetches its files from the old one
  with `aronia sync files` ([11](11-dx-testing.md#environment-sync)), whatever its blob store is. A store that doesn't take a file (a folder that isn't writable, a bucket or container out of
  reach), or a host that can't stage the upload (`Aronia:Media:StagingDirectory` full or not writable), fails the upload as `unavailable`/`blobStoreUnavailable` (503; the blob row rolls back, the cause goes to the
  host's log, not the answer), while what it holds is still served; a transform it can't keep is served anyway,
  uncached, and rendered again next time (the AVIF job lets the failure stand, so its run retries).
- **Blob stores** (the v0 gap phase, G-B). Two packages implement `IBlobStore` with the file system store's
  semantics; a shared contract suite (`BlobStoreContract`) runs against all three, the cloud ones against MinIO and
  Azurite in containers:
  - **`Aronia.Blobs.S3`** (`cms.UseS3Blobs(o => …)`, or `Aronia:Blobs:S3` in configuration: `Bucket`, `Prefix`,
    `Region`, `ServiceUrl` for S3-compatible stores, `ForcePathStyle` (default true with a `ServiceUrl`), `CreateBucket`,
    `PartSize`). On the AWS SDK (`AWSSDK.S3`): it is the reference client for S3 and its lookalikes, it carries the
    default credential chain (environment, shared profile, container and instance roles, SSO) and SigV4, and a lighter
    client would mean re-implementing those; its size only lands in hosts that choose S3. Credentials come from that
    chain; `AccessKey`/`SecretKey` exist for local stores such as MinIO. With a `ServiceUrl` the SDK sends checksums only
    where S3 requires them, since not every compatible store takes its trailing checksums.
  - **`Aronia.Blobs.Azure`** (`cms.UseAzureBlobs(o => …)`, or `Aronia:Blobs:Azure`: `Container`, `ConnectionString`
    (Azurite, or an account key) or `ServiceUri` with `DefaultAzureCredential` (Azure.Identity: managed and workload
    identity, environment, the Azure CLI), `Prefix`, `CreateContainer`, `BlockSize`). On `Azure.Storage.Blobs`, the
    only maintained client.
  - Puts stream the staged file (an S3 multipart upload, Azure staged blocks) and become visible only when complete,
    so a reader never sees a partial file; a key that exists is skipped (Azure also puts under `If-None-Match: *`).
    Reads are seekable streams that fetch byte ranges as they are read (S3: 8 MiB ranged GETs pinned to the ETag;
    Azure: the SDK's lazy read stream), so range requests read only their range and nothing is buffered whole.
    Transforms copy the source to the staging folder first (only the file system store is read in place). Deletes
    (the retention jobs) ignore missing keys. Secrets are never logged. There is no health check for the store: the
    file system store has none either, and a failing store shows up as failing uploads and asset requests.
  - Switching a host (the template's `Program.cs` included): reference the package and replace
    `UseFileSystemBlobs(…)` with `UseS3Blobs()` or `UseAzureBlobs()`, configured in `appsettings` or user secrets.
    The sample host references `Aronia.Blobs.S3` and uses it when `Aronia:Blobs:S3:Bucket` is set (the production
    rehearsal runs it on MinIO that way, configured through environment variables only).
    Blobs already stored move with any copy tool: a file's key is in its row, and is the same in every store.
- **Uploads.** `uploads.create` (`POST /api/authoring/v1/uploads`, multipart/form-data with one part named `file`,
  permission `assets.upload`) is the catalog operation whose endpoint streams: `BlobUploads` stages the part in a
  temporary file only the host's user may read (in `Aronia:Media:StagingDirectory`, default an `aronia-uploads` folder in the system's temp folder,
  which is made that user's alone; when another user of the machine has it, or a file or a link has its name, the host makes one with a random name instead;
  a host that dies mid-upload leaves its file there, and every start removes staged files older than an hour) while
  hashing it, sniffs the media type from the first bytes (never the name or the client's type),
  cuts the stream off at that type's limit (`Aronia:Media:MaxImageBytes` 30 MB, `MaxVideoBytes` 1 GB,
  `MaxAudioBytes` 200 MB, `MaxFileBytes` 100 MB), refuses an image made of too many parts (below), reads an image's header (no decoding) and refuses one over
  `Aronia:Media:MaxPixels` (64 megapixels), and re-encodes an image whose metadata has coordinates (the
  re-encoded file is the blob, and the uploaded file's hash is kept as `metadata.sourceSha256`; no copy stays behind when that fails partway). Coordinates are EXIF's GPS latitude and
  longitude, XMP's GPS properties (UTF-8 or UTF-16, and the same names in a content credential's JSON or CBOR), and the position of a
  video a phone keeps behind a photo; empty ones don't count. The name of a place (a city, a country, a sublocation) is text someone wrote for the photo, not
  a coordinate, and an image without coordinates is stored byte for byte. Metadata that a file has in parts is put together
  first (a JPEG's extended XMP and content credentials, over several segments), and a PNG is read to its end: its EXIF and its texts, by name and by
  value, compressed or in hexadecimal, before the picture or behind it. The check takes time that follows the file's size: a file whose EXIF
  has more fields than any photo's (100 000 in all), or whose parts and texts take more than 64 MB unpacked, counts as one with coordinates.
  - **What a re-encoded image keeps:** it is upright, with its color profile and, for an animated WebP or GIF, its frames and timing. Its
    credits are written anew, and all other metadata goes, place names included: EXIF's `Artist`, `Copyright` and `ImageDescription`; XMP's `dc:creator`,
    `dc:rights`, `dc:description` (in every language) and `photoshop:Credit`; IPTC's by-line, credit, copyright notice and caption. JPEG carries all three
    kinds; PNG, WebP and AVIF carry EXIF and XMP but no IPTC; a GIF carries none, so its credits go. A kind that can't be read, that is
    longer than 60 000 bytes, or whose texts hold coordinates, is left out whole. The new file is checked again, and refused (`usage`/`badUpload`) if coordinates are left.
  - **Images already stored keep what they have.** The rule holds when a file is uploaded; upload an older image again to have its coordinates removed.

  An image the processor
  can't read can't be checked for a location, so it is refused (`usage`/`badUpload`): HEIC, since `NetVips.Native` has
  no HEVC decoder. So a host without an image processor takes no raster image (`usage`/`notSupported`: JPEG, PNG, GIF, WebP, AVIF, HEIC), only
  other files. Those are stored as they come: a TIFF or a camera's raw file is a file here, not an image, and it, a video or a PDF keeps its metadata. The endpoint checks the scope and permission before it reads the file, and probing and stripping
  share the transform concurrency cap. The blob is recorded once per SHA-256 (`created: false` for bytes already
  there, which starts the blob's grace period over, and puts its file again if it has gone missing: one existence check per such upload,
  a `HEAD` request on S3 and Azure). The file is put before the operation's transaction opens (its key recorded pending
  in `removed_files` first, and a row whose file is already there touched in a short transaction so the collector leaves
  it): no connection or lock is held while a bucket takes the bytes, and the transaction only writes the row or the
  upload's touch. `uploads.get` answers whether a SHA-256 is uploaded, by the stored hash or the uploaded file's
  (`sourceSha256`), and `not_found` for one whose file has gone missing (the same check; not for a blob a sync fetches when it is needed), so clients upload only what is missing (applying a plan with `$asset` again uploads nothing).
  Stored names keep the upload's name with an extension that matches the sniffed type (`photo.png` holding a JPEG is
  `photo.jpg`). Uploads from a URL and ffprobe metadata are not built in v0.
- **Assets.** An asset type's bytes are its invariant `blob` field (kind `blob`, C# `AssetBlob`):
  `{ "sha256", "name", "focalPoint": { "x", "y" } | null }` as written; saving it checks that the blob was uploaded
  and fits the asset's kind (an image asset holds an image; `usage`/`badUpload` otherwise), and fills in `mediaType`,
  `size`, `width`, `height` and `duration` from `blobs`. A blob is referenced by any version, draft or conflict marker
  that names its hash, which is what `blobs.collect` checks.
- <a id="removing-files"></a>**Removing files.** A blob store and the database can't commit together, so `blobs.collect` and `transforms.cleanup`
  remove rows first and files after. The transaction that removes a row writes its storage key to `removed_files`; after it,
  and in no transaction, the job deletes the files listed there and then forgets them. **A storage key is never used twice**, so
  nothing that is stored meanwhile, on this host or another, can be what a late delete removes: an upload or a render of the same bytes
  has a key of its own. The jobs hold no lock while the blob store deletes. What follows:
  - An upload that answered has its file. The file is put before its transaction opens under its own key, whose pending row in
    `removed_files` is written first; the transaction then inserts the blob row (or names that key on the row whose file was
    missing) and forgets the pending row. A row whose file was there already is touched before and in the transaction
    (`last_uploaded_at`), so the collector, which asks for the age and the references again once it has the row, leaves it for
    another grace period. If the collector had the row first, the upload finds no row and writes a new one under its key.
    An upload that loses a race to another upload of the same bytes touches the winning row and removes its unused file after
    commit. No connection or lock is held while the blob store takes the bytes or an existence check runs.
  - A pending key covers a file put by an upload that fails, reports failure after the store took the file, or whose host dies
    before the row commits: the transaction that named it removes the pending row, and otherwise the collector takes the file
    once its grace has passed (an hour), checking again for a row naming it. Its own cleanup after commit runs outside the
    transaction, and a failure there leaves the pending row for the collector.
  - The file of a blob that falls through to a sync source ([11](11-dx-testing.md#environment-sync)) is put by a fetch that
    holds no lock and may end after its row is gone. So when the collector removes such a row, or an upload gives it
    another file, its old key is recorded pending too and its file goes once the grace has passed. A fetch has ended by
    then (`Aronia:Sync:Timeout`, 30 seconds; keep it well under the hour), and fetching writes nothing for this.
  - A run that stops part way leaves rows in `removed_files`, and the next run of either job finishes them. A file that can't be
    deleted keeps no other from going, and the run fails with its reason.
  - A render is stored before it is recorded. When its blob was collected meanwhile, or another request recorded the same
    render first, its file is written to `removed_files`; when the recorded one's file is missing, it takes its place.
  - While a host of a version before this one still runs on the same database, its uploads use keys without an id, and can lose their
    file to a collector as they could before. Uploading the file again repairs it.
- **Serving.** `GET /api/query/v1/assets/{id}/{name}?v=<sha256[..12]>` serves a published asset's file (an
  unpublished asset is `not_found`/`asset`, as is a `v` that isn't the current blob) with range requests, a strong
  ETag, `X-Content-Type-Options: nosniff`, `Content-Security-Policy: sandbox`, `Cross-Origin-Resource-Policy:
  cross-origin`, `Content-Disposition: attachment` for active types (HTML, SVG, XML, PDF; `inline` otherwise, with an
  ASCII `filename` and the UTF-8 name in `filename*`), `Cache-Tag: e:{id}`, and
  `Cache-Control: public, max-age=31536000, immutable` when `v` is given (the URL changes with the file).
  `Aronia:Media:BaseUrl` puts asset URLs on another origin (one for every site; a media host per site isn't built,
  [03](03-content-model.md#sites)).
- **Transforms** (`Aronia.Media.NetVips`, `cms.UseNetVips()`, libvips 8.17 from `NetVips.Native`): `w`, `h`, `fit`
  (`cover`, `contain`, `fill`, `inside`; cover by default), `fmt` (`webp`, `jpeg`, `png`; WebP by default), `q`,
  `dpr` (1–3), `fp` (`x,y`), or `preset` (with an optional `w` bucket, `fmt` among the preset's formats, and `dpr`).
  A bucket scales the preset to that width; a preset that sets only a width or only a height keeps the image's shape at
  every bucket. With both sides, `cover`, `contain` and `fill` render the preset's box (`contain` pads the image to it, so the file of a small image can be wider or higher than the image), and `inside`
  renders the image scaled to fit in the box, so its file can be narrower than the box or the bucket. `ImagePlan` in the core has the
  arithmetic; the processor, Razor's `<Picture>` and the `transforms.avif` job go by it, and `@aronia-cms/client`'s helpers by a copy.
  Images are turned upright by their EXIF orientation, converted to sRGB, shrunk on load, cropped around the focal
  point (the asset's, or `fp`), padded for `contain` (white for JPEG, transparent otherwise), and saved without
  metadata. Each render is kept in the blob store and `transform_cache`, so it runs once (a
  [site-only host](02-architecture.md#a-database-user-that-may-only-read) reads them there, and keeps its own renders in memory); renders are capped at
  `Aronia:Media:MaxConcurrentTransforms` (the processor count) and `Aronia:Media:MaxDimension` (8192) pixels a side.
  AVIF and its CPU budget came with M10-A (below).
- **AVIF** (M10-A): `fmt=avif` renders through libvips' `heifsave` (AV1 in HEIF; `NetVips.Native` 8.17 bundles libheif
  with aom, so every platform it ships for encodes AVIF; `Aronia:Media:AvifEffort`, 0–9, default 4; the transform's
  quality is mapped onto AVIF's lower scale, 80 → 58), served as `image/avif`. It is in the unsigned space (a `w` bucket
  with `fmt=avif`, or a preset that lists `avif`; `ImageFormat.Avif` in `[ImagePreset(Formats = …)]`); AVIF uploads are
  read (their dimensions, renders from them).
  - **The budget.** At most `Aronia:Media:MaxConcurrentAvifEncodes` AVIF encodes run at once in a process (default a
    quarter of the processors, at least one), inside the transform cap. A request for an AVIF that isn't cached takes a
    slot only if one is free now; when none is, it gets the same transform as WebP with `Cache-Control: no-store` (so
    neither a CDN nor a browser keeps WebP as that URL's answer; the URL names the format, so `Vary` has nothing to say)
    and `Aronia-Transform-Fallback: webp`, and the AVIF is queued (`transform_queue`, at most
    `MaxQueuedTransforms`, 10 000) for the `transforms.avif` job, which a fallback wakes. Browsers negotiate formats
    themselves through `<picture>` sources, so URLs stay cacheable without `Vary: Accept` (there is no `fmt=auto`).
  - **Pre-generation.** `transforms.avif` (every 15 minutes and when a fallback queues work) queues, for every preset
    that lists `avif`, each published image's AVIF renders that aren't cached (the preset, and each width bucket
    `<Image>` asks for: those up to the preset's width that don't repeat a file, or the smallest one when all are wider), then renders the queue, waiting for AVIF slots, at
    most 200 a run; a render that fails three times is dropped. Since M10-B: a run looks at
    `Aronia:Media:PresetSweepImages` (2 000) published images from a cursor it keeps in `jobs.state`, starting over after
    the last, so a run's cost doesn't grow with the library; renders made for a preset (and cached ones the sweep finds)
    are **pregenerated**, which `transforms.cleanup` keeps (they go with their blob, through `blobs.collect`), so the
    sweep and the cleanup don't render and remove the same files in turn; renders a request queued go before the
    sweep's backlog (a request for one the sweep queued moves it up), and the sweep fills at most half the queue.
- **The parts of an image file.** Before the image library opens a file, for an upload and for every render, its parts are counted: what a library does
  for each is work before any pixel is looked at, and for some kinds it grows with the parts before it. A JPEG may have 4 096 segments
  (one holds up to 64 KB, so 30 MB of depth map, extended XMP or content credentials take 480), a PNG 100 000 chunks, a WebP 16 384 chunks (a frame of an
  animation takes two or three) and an AVIF or HEIC 4 096 outermost boxes (libheif limits the inner ones). A file with more can't be read as an image
  (`usage`/`badUpload`, `usage`/`badTransform` for a render). A GIF's blocks aren't counted: they cost next to nothing.
- **Decompression bombs** (M10-A, beyond the pixel cap): every upload and every render reads the image's header (no
  decoding) and refuses (`usage`/`imageTooLarge`) more than `Aronia:Media:MaxPixels` (64 megapixels), a side longer
  than `MaxInputSide` (32 768), more than `MaxFrames` frames (256; animated and multi-page images), frames whose pixels
  together pass `MaxTotalPixels` (1 gigapixel), or a frame that would take more than `MaxDecodedBytes` decoded (512 MB:
  width × height × bands × bytes per sample, so a 16-bit or float image of many bands counts double or more). Renders
  read the header again, so a blob that predates a lower limit is refused too. Animated images render their first
  frame. libvips' operation cache is off, its loaders marked untrusted are blocked (`BlockUntrusted`), and its threads
  per operation are the processors divided by the transform cap (`LibvipsThreads` overrides), so concurrent renders don't
  each spread over every core. An adversarial set (huge declared dimensions in a few dozen bytes, a thin image, many
  frames, deep samples) is refused in milliseconds (`MediaAvifTests`).
- **Transform policy.** The unsigned space is small enough for a cache to hold: without a signature, a URL may name a
  preset (with an optional `w` bucket and `fmt` among the preset's formats) or a `w` from `Aronia:Media:Widths`
  (64 … 3840, with an optional `fmt` of `avif`, `webp` or `jpeg`), either with `dpr` 1 or 2, and an unsigned transform never
  renders larger than the source (the whole box shrinks by one factor, so a crop keeps its aspect; a 64×64 upload asked
  for at `w=3840&dpr=2` comes back 64×64). Everything else (`h`, `fit`, `q`, `fp`, `png`, `dpr=3`, enlarging) needs
  `sig`: base64url of the first 16 bytes of HMAC-SHA256 over `{assetId}?{the other parameters sorted by name, as
  name=value joined by &}` (leaving out `preview` and, since M20-C, `access`, which grant the file rather than the transform), keyed by `Aronia:Media:SigningKey` (base64, at least 32 bytes; the host doesn't start with another) or a key the system keeps in `system_keys`
  (`media.signing`). A missing or wrong signature is `refused`/`signatureRequired`. `GET /api/query/v1/media/policy`
  publishes the unsigned set (`widths`, `formats`, `dpr`, `enlarge: false`, `presets`, `defaultQuality`,
  `maxDimension`) and what a signature adds (`signed`: parameters, formats, fits, the quality range, `dpr`, `enlarge`,
  the algorithm). `@aronia-cms/react`'s `Image` builds `srcset` from presets and width buckets only.
- **The integration test renders every documented parameter** (`MediaTests.Every_documented_transform_renders`) and
  checks the output's size and format.

## Email

Invitations and recovery links go by email ([09](09-security.md#identity)). As built (M8-A): the domain core sends
through `IEmailSender` (`EmailMessage`: to, name, subject, plain text; templates are plain and generic). An email can
carry a `ReplyTo` address, a `Language` (`Content-Language`) and `Private`, a mark for a message whose text mustn't be
logged (a form's answers, for example). `ReplyTo` is null for none, else one plain address: one `@`, a dotted domain, no display name, list or surrounding
space, an ASCII local part, and a domain of letters, digits and hyphens, with letters outside ASCII allowed there
(written as punycode) unless the domain's compatibility normal form has whitespace. The rule `EmailMessage.IsValidReplyTo`
asks first, and accepts only what MimeKit writes and reads back as one mailbox for the SMTP sender. The local part is
ASCII because it is sent as written without SMTPUTF8. `To` keeps any account address and refuses only header
breaks. `EmailMessage` refuses a carriage return, a line feed, another control
character or a Unicode line or paragraph separator (U+2028 or U+2029) in `To`, `ToName`, `Subject`, `Language` and
`ReplyTo`, naming the property and never repeating the value. Two senders:

- `DevelopmentEmailSender` (core): logs each message (links included, so development only), keeps the last 100 in
  memory (tests read `Sent`), and writes `.eml` files to `Aronia:Email:Directory` when set. For a `Private` message
  the log gives the recipient and subject and says the text was left out, and `ToString` leaves the text out too;
  `Sent` and the `.eml` file keep the text.
- `SmtpEmailSender` (`Aronia.Identity`, on MailKit): `Aronia:Email:Smtp` (`Host`, `Port` (587), `Security`: `auto`
  (implicit TLS on 465, else STARTTLS, required except to a relay on loopback), `starttls`, `tls` or `none`;
  `UserName`, `Password`, `Timeout`), from `Aronia:Email:From`. MailKit rather than `System.Net.Mail.SmtpClient`, which
  Microsoft recommends against for new code and which has no implicit TLS.

Both senders write `ReplyTo` as `Reply-To`. Account emails take the recipient's display name with control characters
and Unicode line or paragraph separators replaced by spaces, so a saved name with a line break still sends.

`AddIdentity()` picks SMTP when `Aronia:Email:Smtp:Host` (or `Sender: smtp`) is set, the development sender in a
development environment, and none otherwise (`Sender: none` forces it; `Sender: development` outside development stops the host at startup, since it
writes the links to the log); without a sender `users.invite` and recovery are
`unavailable`/`emailUnavailable` by email, and work with `delivery: link` instead, the link handed to the person who
asked ([09](09-security.md#identity)), or the host's `recovery-link` command for the first administrator. Every account email — an invitation, a recovery link an administrator made, a recovery link someone asked for on `/auth/recover` — is queued in the operation's transaction and sent by the `users.recovery` job after commit, outside any request or transaction: the operation doesn't wait for SMTP and no email goes out for a write that rolled back. The job makes the link for an invitation or administrator recovery link when it sends it (no secret is stored in the queue), and a send that fails fails the job's run and is logged (the administrator invites again or makes a new link, the person asks again); neither `users.invite`'s answer nor a recovery request says, by its answer or its timing, whether an address is a user's. Without jobs (`Aronia:Jobs:Enabled: false`), invitation and recovery emails are `unavailable`/`emailUnavailable`. One message per connection: these are rare.

## Modules

A module is a class library with an `IAroniaModule`, registered through `cms.AddModule<T>()`.

```csharp
public sealed class NewsletterModule : IAroniaModule
{
    public void Configure(IAroniaModuleBuilder m)
    {
        m.AddContentTypes<NewsletterModel>();
        m.AddOperations<SendNewsletter>();          // appears in the API, CLI and MCP automatically
        m.AddEventConsumer<ScheduleOnPublish>();     // outbox consumer with its own cursor
        m.AddJob<CleanupBounces>();
        m.AddMigrations(typeof(NewsletterModule).Assembly);   // its own tables, its own schema
        m.ConfigureModel<NewsPage>(t => t.AllowChild<NewsletterIssue>());   // typed rules on core or host types
    }
}
```

| Extension point | Kind | Runs |
|---|---|---|
| Content types and field types | Model | Compile time and startup |
| `IValidator<T>` | Synchronous, in the publish's transaction under the publish lock, without a database session; keep checks quick and make no network calls | On publish and when a publish is validated ahead (validation, scheduling, dry runs, simulations) |
| `IChangesetValidator`, `IBeforeSave<T>` | Not built yet | – |
| Operations | Through the executor | Requests |
| Event consumers ([event handlers](#event-handlers), M18-A) | Asynchronous, from the outbox | After commit |
| Jobs | Scheduled | The worker |
| Endpoints | Plain ASP.NET Core, beside the CMS | Requests |
| Admin extensions | Later ([13](13-admin.md#later)) | – |

The rules for modules:

- **Modules never write core tables.** They change content through operations, like every other client. A module that
  writes raw `UPDATE` statements duplicates core logic and ends up with its own parallel auth.
- **Core gives modules real seams:** services through DI, identity abstractions and the event log, so a module
  never has to go around core to get something done.
- Modules own their tables in their own Postgres schema, with their own migrations. On SQLite storage they keep theirs in a file of their own.

As built (M3): `AddModule` and the module builder come later; a host adds a module's operations today with
`cms.AddOperations(Descriptors, AddHandlers, JsonContext)`: the module's `[OperationCatalog]` class (filled by the
same source generator) and the source-generated JSON contract of its inputs and results. Its operations run through
the executor with Aronia's own (authorization, validation, dry runs, idempotency, confirm tokens, events), and appear
on HTTP, in `GET /operations` and in OpenAPI.

Every operation names its `Effect` and its `Scope` (`ARN0105`). **What it asks of its caller** beyond being signed in is
that scope and its `Permissions`. `content:read`, `content:write`, `content:publish`, `content:delete` and `schema:apply` ask for the
permission of the same name too, so a person needs a role that gives it. `admin`, a scope of the module's own and `Scopes.None` ask for no
permission: someone signed in to the admin has every scope, so without `Permissions` such an operation is open to everyone who
can sign in, whatever their role. Name the `Permissions` there, or implement `IRequiresPermissions` on the input. The build warns (`ARN0106`) of
one that does more than read and does neither; where it is meant for everyone who signs in, say so with `#pragma warning disable ARN0106`
around its `[Operation]`. It can't see an input whose `RequiredPermissions` names nothing for some values, and it passes over files marked as generated.

Not built yet ([12](12-roadmap.md#after-v1)): `IAroniaModule`, `AddModule` and the module builder (`AddContentTypes`,
`AddMigrations`, `ConfigureModel`); content types and field types registered by a module at startup (a host has one
content model, `AddContentModel`, and the field kinds of [04](04-schema.md#field-types); a NuGet package brings entry
and component types to that one model at compile time by `[ContentModel(Include = …)]`, [04](04-schema.md#content-types-from-packages));
and the changeset and save hooks (`IChangesetValidator`, `IBeforeSave<T>`; [04](04-schema.md#validation)). Event
consumers come with M18-A's event handlers, and admin extensions later. What a module does today, from the host's
`AddAronia`:

- operations with `cms.AddOperations(…)`, as above, and MCP tools with `[McpTool]` on them
  ([08](08-agents.md#module-tools));
- publish checks for a content type with `cms.AddValidator<TEntry, TValidator>()`
  ([04](04-schema.md#validation)), which a site registers the same way; a check runs in the publish transaction under
  the publish lock for the database transaction's duration, so it must be quick and make no network calls;
- event types with `cms.AddEventTypes(…)` ([Event log](#event-log)): each has a name that follows the webhook event rule
  and avoids the core's event areas, a retention class and labels in English and Norwegian; the first version has no
  document or entry flag;
- jobs with `cms.AddJob<T>()` ([Jobs](#jobs));
- endpoints as plain ASP.NET Core, mapped by the host or by `MapAronia()` from an `IAroniaEndpoints` in DI (as the
  admin, identity and MCP packages do). They get no sign-in and no rate limit unless the module adds them
  (`RequireRateLimit(policy)`, [06](06-api.md#rate-limits)): what should have the rules above is an operation;
- its own tables, made by a startup task (an `IAroniaStartupTask` registered in `cms.Services`, as
  `Aronia.Search.Vector`, `Aronia.Assistant` and `Aronia.Statistics` make theirs) rather than migrations Aronia runs;
- services through `cms.Services`, and an extension method on the builder to bundle all of this
  (`cms.AddNewsletter()`), as Aronia's own packages do (`AddMcp()`, `AddVectorSearch()`).

A module's handler or job emits its registered event in the transaction it writes in, naming itself so the handler's
own loop guard skips it:

```csharp
// In an event handler, in context.Session's transaction:
await catalog.AppendAsync(context.Session, FormEvents.Submitted, null, null,
    Actor.ForCode(context.Definition.Name, access), payload, FormJsonContext.Default.Submitted,
    context.Clock.GetUtcNow(), cancellationToken: ct);

// In a job, in the session it writes in, keeping the handler that queued it as origin:
await catalog.AppendAsync(session, FormEvents.Submitted, null, null,
    Actor.ForCode(context.Run.Job, access, Actor.OriginOf(context.Run.Actor)), payload, FormJsonContext.Default.Submitted,
    context.Clock.GetUtcNow(), cancellationToken: ct);
```

## Writing a content package

A NuGet package can bring entry and component types to a site's model without changing the site's own C# types
([04](04-schema.md#content-types-from-packages), [ADR 0042](../adr/0042-packages-bring-types-to-the-sites-one-model.md)).
The package builds like any library; it declares what it is and its prefix, and a site names it. It writes no manifest
and has no host.

**The project.** Reference `Aronia.Abstractions`. Mark the project packable and as a content package:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <IsPackable>true</IsPackable>
    <AroniaContentPackage>true</AroniaContentPackage>
  </PropertyGroup>
  <ItemGroup>
    <!-- The version of Aronia the site uses. -->
    <PackageReference Include="Aronia.Abstractions" Version="0.1.0" />
  </ItemGroup>
</Project>
```

In this repository a package project also sets `<AroniaModelProject>true</AroniaModelProject>`.

**The assembly and its types.** `[assembly: ContentPackage("form")]` declares the package and its key prefix (`form`,
or `formEmailInput`). Packages declare entry and component types only, as public records or classes with the compiler's
parameterless constructor, public auto-property fields, and `[Default(…)]` where the default differs from C#. Their build
refuses page types, starting content, computed values with a `[Visibility]`, visibility groups, sites, generic
`[AllowedIn<T>]`, non-public types, and unsafe fields or initializers ([04](04-schema.md#content-types-from-packages)).
Sites and which sites allow a type belong to the site's model.

**What the site chooses.** The site names the package with `[ContentModel(Include = typeof(…))]` and can't change the
package's types. It can:

- limit a package's entry type to some sites with `[AllowedIn(typeof(FormEntry), typeof(MainSite))]` on the model
  class (without it, every site allows the type);
- leave component types out with `[ContentModel(Include = typeof(…), Except = [typeof(EmailInput)])]`, for example
  because it has an input of its own. A field that names a left-out type directly is an error, and an
  interface field loses it from its list.

**Labels.** The package ships `Labels.{language}.resx` files beside its types, in the model's key form (`{type}`,
`{type}.{field}`, `group:{name}`, and so on, [13](13-admin.md#languages)); `AroniaContentPackage=true` packs them with
the package, including for a multi-targeted package. The site's own label for a key wins, key by key and language by
language; two packages translating one key differently in a language are `ARN0031` unless the site's own file chooses.
A package's own build refuses a key it doesn't have (`ARN0031`) and reads only its own label files, not a dependency's.
At a site, keys of left-out types and unknown keys are ignored; labels of a package the model doesn't include are
ignored too.

**Testing it.** A test model that includes only the package and a site writes the package's manifest. Commit it beside
the package's test model with the manifest of the latest release as the baseline; `ContentPackageReleases.Compare`
reports changes a site's schema plan can't safely apply, and is empty for a compatible release. It leaves out tighter
constraints on values, such as a lowered `maxLength` or fewer allowed marks in rich text: a site's schema plan applies
them, and published values stay until they are published again. At a release, copy the
current manifest over the baseline after the changes are final, never earlier; for an intended break, move it by hand
and say so in the package's release notes. Use `ContentPackageDefaults.Compare` as a backstop that a new C# instance has
the defaults the manifest records. Test the packed package from a local NuGet feed too: its labels arrive in a site's
build and running admin model, with the site's own label winning, including a dependent package and a package whose id
differs from its assembly's name.

**Changing it between releases.** Updating a package is an ordinary schema plan on the site ([04](04-schema.md#schema-migrations)):
a renamed field names its earlier key with `[RenamedFrom]`, a field or type being removed is marked `[Retired]` for at
least one release first, and removing a package whose content is stored is refused as removing the site's own type is.
The package builds and the site's build check the same rules from the same package metadata.

## EF Core beside Aronia

A host keeps its own tables beside Aronia's, often with EF Core ([ADR 0009](../adr/0009-explicit-sql-no-orm.md)). The
optional EF Core bridge (2026-12-08; on SQLite storage since 2026-12-25) lets such a DbContext refer to entries and read
published content in the same statements. It reads Aronia's read model and writes nothing of Aronia's: entries change
only through operations, and nothing of Aronia's ever appears in the app's migrations.

There is a package for each storage, and `UseAronia` is on that provider's own options, so on the wrong provider it
doesn't compile:

| Package | Holds |
| --- | --- |
| `Aronia.EntityFrameworkCore` | What both share: `Published<T>`, `Field`, `Entry`, key history, the refusals. Both packages below bring it |
| `Aronia.EntityFrameworkCore.Postgres` | `UseAronia` for `UseNpgsql`; the app's tables are in Aronia's database, in a schema of their own |
| `Aronia.EntityFrameworkCore.Sqlite` | `UseAronia` for `UseSqlite`; the app's tables are in a file of their own ([below](#on-sqlite-storage)) |

```csharp
// Postgres storage
builder.Services.AddDbContext<ShopDb>((sp, o) => o.UseNpgsql(connectionString, x => x.UseAronia(sp)));
// SQLite storage: the app's own file, never Aronia's
builder.Services.AddDbContext<ShopDb>((sp, o) => o.UseSqlite("Data Source=data/shop.db", x => x.UseAronia(sp)));

public sealed class Review
{
    public int Id { get; set; }
    public Ref<Article> Article { get; set; } = null!;   // a uuid column
    public int Rating { get; set; }
}

var rows = await (
    from r in db.Reviews
    join d in db.Published<Article>(MainSite.Definition, "en") on r.Article equals d.Id
    where d.Field(a => a.PublishedOn) >= since
    orderby d.Field(a => a.PublishedOn) descending
    select new { r.Rating, Heading = d.Field(a => a.Heading), Article = d.Entry }).ToListAsync();
```

What follows holds on both storages; where SQL is named, it is Postgres's, and [SQLite's part](#on-sqlite-storage) says
what differs.

- **References on the app's rows.** `Ref<T>` maps to `uuid`, on SQLite to lowercase uuid `TEXT` (a scalar property, never a navigation). There is no
  foreign key into Aronia's schema: deleting an entry is a lifecycle change it can be restored from, an entry created
  in a changeset is removed outright when the changeset drops it, and a database synced from another environment may
  lack the row. A row's reference to an entry that isn't published simply doesn't join.
- **`db.Published<T>(site, locale, reader?)`** names the site by its class's generated definition
  (`MainSite.Definition`, from `ISite`), so the compiler and find-references follow it; an overload takes the site's id
  for one known only at runtime (taken from the request, say). Locales are strings, checked against the site. It is a
  query over the published documents of `T`, keyless and never
  tracked (`PublishedDocument<T>`: `Id` as `Ref<T>`, `SiteId`, `Locale`, `Visibility`, `PublishedAt`, `Document`). It
  reads what the Query API's listings read: the site's documents, and for a type whose entries may be shared
  (any type but pages, singletons and redirects) the shared entries' too, whose `SiteId` is null; with a
  fallback chain, each entry in the first locale of the chain it is live in (`DISTINCT ON`, as `QuerySql.From`); and
  only the visibilities the reader sees (`Reader.Anonymous` by default: public). A site the host doesn't serve, a
  locale the site lacks, or a type not allowed in the site (`[AllowedIn]`) is an `ArgumentException`. The type key is
  inlined, so the planner matches the fields' partial indexes; site and locales are parameters. A sort on a
  field through a fallback chain of several locales doesn't use the field's index, and on Postgres a filter doesn't
  either: each entry's locale is chosen before either applies ([SQLite](#on-sqlite-storage) reads a chain another way). For a type whose entries may be shared, both sets are read through indexes, but no index
  gives one order across the two, so a sort with `Take` reads the site's and the shared documents of the type and sorts
  them. `UseAronia` refuses a host on the other storage when the context's options are built.
- **`d.Field(x => x.Property)`** reads a field in a query as the read model's own expression,
  `NULLIF(doc -> 'fields' -> 'key', 'null'::jsonb)` (defined by `Aronia.Postgres.DocumentSql`, which the schema plan's
  indexes and the Query API's listings use; the bridge builds the same expression as an EF Core SQL tree), with parameters written as the stored JSON, so
  filters and comparisons compare as the Query API's `where` and use the `aronia_f_{type}_{field}` indexes. A
  stored JSON null and a missing key both read as null (`== null`, `!= value`). A boolean field used where SQL needs a
  boolean (a condition, `!`, `&&`/`||`, a `?:` test or result, `Count(f)`/`Any(f)`/`All(f)`/`g.Count(f)`, the operands of a
  comparison with a computed condition, `p.Value`, `p ?? true`, `p ?? false`) is made a proper SQL boolean in a pass over
  the translated SQL. In a filter position (the root of WHERE, JOIN ON, HAVING, an aggregate FILTER or a searched CASE
  test, and what AND/OR reach from there) a bare stored `f` becomes `NULLIF(…) = 'true'::jsonb` (SQLite
  `aronia_field(…) = 1`) and a bare `!f` becomes `= 'false'` (SQLite `= 0`), a plain equality that keeps the field's
  `aronia_f_{type}_{field}` index. Everywhere else SQL needs a boolean on Postgres (under NOT, beside a computed boolean, in
  a mixed CASE, COALESCE, IN or set operation, or a setter into an app column) the field goes through the built-in
  `jsonb_eq(value, 'true'::jsonb)`, which EF Core sees as nullable and which does not propagate nullability from its
  arguments, so EF Core applies its own null handling; a rewritten COALESCE or CASE also takes the boolean type mapping.
  Only what a stored boolean goes into changes: the app's own columns keep their converters. On Postgres a stored boolean
  that would meet an app boolean with a converter (a comparison, `??`, `?:`, `IN`, a set operation, the setter of
  `ExecuteUpdate`) is refused with an `InvalidOperationException`, since SQL would read the converted value as something
  else. SQLite needs no other rewrite, since its stored form is already its boolean; a converted app `bool` there goes by the
  [rules for text forms](#on-sqlite-storage), which refuse some uses of it. A null or missing value matches
  neither `== true` nor `== false`; `!f` as a filter matches `f == false` (null left out), `All(f)` is true over null or
  missing rows (they match neither `f` nor `!f`), and `p ?? true`/`p ?? false` mean what C# says. A projection of a plain
  stored boolean stays the stored value; a negated projection is null for a null or missing value (so materializing a
  non-nullable `bool` throws, as selecting any missing scalar does), and `p.GetValueOrDefault()` isn't translated by
  EF Core (use `p ?? false`). Full boolean expressions (`&&`, `||`, `!`, `?:` results including a projection) are SQL
  booleans; a plain `Select(f)`, a sort or a grouping reads the stored value. Two forms EF Core can't type are refused
  with an `InvalidOperationException` that names the workaround: a join key comparing a stored boolean field with an
  app boolean column in SQL (`join … on new { r.Art, r.C } equals new { d.Id, d.Field(a => a.MemberPick) }`), and on
  Postgres a list or inline list compared with both a stored boolean field and an app boolean column
  (`list.Any(v => v == p && v == r.C)`). Compare the field with `== true`, or read the value first.
  It takes scalar fields (text, slug,
  number, boolean, date, time, instant; a decimal compares for equality only, since it is stored as a JSON string, so
  `<`, `>`, sorts, `Min`, `Max`, `Sum` and `Average` on it are refused, as the Query API refuses them, and so is any arithmetic,
  cast or function in SQL (SQLite would compute with a float: 19.9 * 3 = 59.699999999999996); selecting it, null checks,
  `Count`, `Distinct` and `GroupBy` stay. The check runs on every statement of the translated SQL (a split query's
  collections and an `ExecuteUpdate`'s setters included), so a `let`, `??`, `CompareTo` or `Order()` that reaches one is
  refused too. A decimal column of the app's own is never refused: arithmetic over it with a field of another kind (for
  example `l.Price * d.Field(p => p.ReadingMinutes)`) is EF Core's own decimal function, in EF Core's form, so it can be
  selected, compared, used in `?:`/`??` and set by `ExecuteUpdate`; arithmetic on a stored decimal is still refused. Read
  the stored value and compute in memory) and reference fields, which read
  as the target's `Ref<T>` (for joins; not indexed). The value is the stored JSON, not text: string functions
  (`StartsWith`, `Contains` on the string, `EF.Functions.Like`) and `.Length` are refused, while `Contains` on a
  collection works.
  Enums, lists, components, assets and rich text are refused when the query compiles (select `Entry`), and so is a
  lambda that casts the property to anything but its nullable form. The property names its field by the generator's
  rule (camel case), checked against the schema. Like the Query API's filters, it reads the current key; a field
  rename projects the type's documents again under it (04), so documents published before the rename are found.
  On a host running an older model than the database's applied one (`SchemaFollower`), it follows the applied model as
  the Query API and typed reads do: the field is found by key history, under the key the applied model gives it now,
  and the applied model's kind and whether a text field sorts by its stored key are used. A field removed from the
  applied model, or a case that can't be told apart, is refused at query compilation with an error naming the field and
  saying that the host runs an older model, never answered as empty once this host has followed the applied plan.
  Between another host applying a plan and this host noticing it (`SchemaFollower` checks every ten seconds), the host
  still reads by its previous view: a field the plan just renamed reads as null, and filters on it match nothing, for
  that window. Filter, sort and field visibility rules are the applied model's where the bridge applies them
  (`ContentSchema.Follow`).
  A direct `OrderBy`, `OrderByDescending`, `ThenBy` or `ThenByDescending` whose key selector is exactly
  `d.Field(x => x.SomeText)` on a `[Sortable]` text field sorts by that field's stored language key
  (`nullif(sort_keys ->> 'field', '!!') COLLATE "C"`, `DocumentSql.SortKey` and the `aronia_s_{type}_{field}` index),
  as the Query API's `sort` does: missing, null and empty text sort last ascending and first descending. It works
  across joins, over several `Published<T>` in one query, through the fallback chain's `DISTINCT ON`, with
  `Skip`/`Take`, inside a subquery and in a compiled query; `Published<T>` selects `sort_keys` for it (the column is
  internal, never part of the query surface). Everything else sorts by the stored value and the database's collation,
  as before: comparisons, `==`, `Where`, `Contains`, `GroupBy`, sorting after a projection, other field kinds,
  text fields that aren't `[Sortable]`, and the title (the bridge exposes no `sys.title` ordering; a `[Title]` text
  field sorts by its value unless it is `[Sortable]` too). Sorting a field with a `[Visibility]` or
  `[RequiresPermission]` is no more reachable than reading it with `Field`: `Field` reads the stored JSON, and the
  stored keys of hidden fields stay internal.
- **`d.Entry`** is the entry as its C# type: the stored fields brought to the code's manifest's shape (renamed keys,
  defaults: `ContentTypeSchema.Upgrade`), then the generated reader (`FromFields`). The code's shape even while a plan
  is pending, when queries read with the applied manifest: the generated reader reads the code's. It is read in
  memory, so a list that needs a few fields selects them with `Field`. `d.Entry` and `d.Field` can differ once a stored
  key has gone to another field: `Field` resolves the field by key history and reads that field's value, while `Entry`
  reads what is stored under the key now (through the code manifest's upgrade), so on a host running an older model it
  can show another field's value. A document keeps no reference to its DbContext and reads `Entry` after the context is
  disposed.
### On SQLite storage

The app keeps its tables in a SQLite file of its own. The bridge attaches Aronia's file to each of the context's
connections as `aronia`, **read-only**, so one statement joins the two.

- **Why read-only.** A write transaction of EF Core's is `BEGIN IMMEDIATE`, which takes the write lock of every writable
  attached file: attached for writing, the app's saves would stop the CMS's. Where the read-only attachment can't be had,
  the bridge fails; there is no other way of attaching.
- **The connection.** SQLite attaches read-only only on a connection opened with a `file:` name, so the bridge gives the
  connection string one before the connection opens. A `SqliteConnection` the app opened itself with a plain path can
  read the app's own tables only: the first query over content is refused, as it is after an interceptor of the app's has
  changed the connection string back to a plain path.
- **Before the host's first start** there is no file of Aronia's. The app and `dotnet ef` work without it (the bridge
  neither makes nor changes it), and `Published<T>` says that there is no published content yet.
- **Aronia's own file is refused** as the app's database.
- **A file replaced while the host is stopped** (a restore) is read by the next host of the same process too: each host
  that takes the file again makes the bridge attach it anew to the pooled connections.
- **A type whose entries may be shared** is read by one condition, `coalesce(site_id, '') IN (site, '')`, in one locale.
  A join from the app's rows seeks each entry by id, and a filter on a field uses its index. A listing that sorts by
  `PublishedAt` or a field reads all the site's and the shared documents of the type and sorts them. A sorted listing, a
  count or a filter that no field index narrows also skips through the other sites' index entries of the type. A
  `UNION ALL` of the two sets sorts some listings from the indexes, but SQLite pushes a join into it in some statements
  only, and reads both halves in full in the others.
- **A fallback chain** reads, for each locale, the documents whose entry has none in an earlier locale, asked per
  document (`NOT EXISTS`), for any type. A join from the app's rows seeks each entry by id, however many times it joins
  the type, and a filter on an indexed field uses the index. A listing seeks the type's documents in each locale of the
  chain, the site's and the shared ones, and reads no other type's or site's. Without `OrderBy`, the order of its rows
  isn't defined; ordering by id sorts them. A join from very many rows of the app's costs a seek for each row, whether
  it filters on a content field or not, unless it asks for one value of an indexed field. That is slower than reading a small type once.
- **The same as on Postgres:** references, `Published<T>`, the fallback chain, the reader's visibility, `Field`, sorting
  a `[Sortable]` text field by its language key, key history and the refusals. Ids, dates and instants are compared as
  text, so the bridge writes parameters and constants as Aronia stores them. Empty values that come from content (a field,
  or a published document's column that a join leaves empty, however computed: `??`, `?:`, arithmetic, `Max`, a subquery,
  either side of a union) sort last ascending and first descending, as in the Query API and on Postgres.
- **Content values never meet other text.** SQLite compares ids, instants, decimals and times as text, and the app's own
  `Guid`, `DateTimeOffset`, `DateTime`, `decimal` and `TimeOnly` columns are written as EF Core writes them (uppercase ids,
  `20.0`, another instant format), so `r.At == d.PublishedAt` would be false and `!=` true. Where the two would meet in SQL
  the query is refused when it compiles (`NotSupportedException`, naming both): a comparison, a join, `Contains` over a
  subquery, a list of columns or the app's JSON collection, `Union`/`Intersect`/`Except`, `??`, `?:`, the setter of
  `ExecuteUpdate`, the predicate of `ExecuteDelete`, two content values of different forms (`PublishedAt` and a date-time
  field), and a cast, `ToString()` or function on a content value (an id's text is the same, so it stays). Read the
  content value first and pass it to the query as a variable (it is then written as the other side is), or read both and
  compare in memory. Text that is the same on both still works: strings, booleans, numbers, `DateOnly` and `Ref<T>`
  properties, one in a JSON column (`ToJson()`) too, and a computed string or date from an unconverted column (`Trim`,
  `Substring`, concatenation, `AddDays`), which is the provider's ordinary form. A converter of your own on a
  `DateTimeOffset`, `decimal`, `TimeOnly` or `Guid` column that writes Aronia's form compares with content, and so does
  one on a `bool` or `DateOnly` column that writes the provider's own form. Any converter on a `string` column is refused
  against content. A `DateTime` column doesn't compare, whatever its converter writes, since it meets an instant only
  through a cast.
  - A collection parameter or an inline list (`new[] { … }`) has one form for all its values. A list compared with both
    content and an app column is refused when the two write the type differently (`DateTimeOffset`, `decimal`, a `bool`
    converted to other than `1`/`0`, a `string` with a converter). Beside content a list takes only a column or a value of
    a known form: a value computed from a column (`r.At.AddDays(1)`), or from a converted one, is refused. Compare each side
    with `ats.Contains(…)` on its own, or read the value first.
  - What is content is told by where a value comes from: a field, or a column traced through subqueries, unions and inline
    tables to a published document. Where that can't be told, it counts as content. The app's own values are left as they
    are, converters included. Two of them compare when the same converter, or none, writes both (a column with a parameter
    or constant that took its mapping, or with another column whose converter is the same code), also as `ExecuteUpdate`'s
    setters. What a converter does to a few values proves nothing about the rest, so two that differ are refused even if
    they would write the same; a `bool` has only two values, so there the written values decide. Instants, times and ids go by what is
    written for sample values too, so the usual converters that only set a `DateTime`'s kind compare with each other and with a plain column.
    A list of content beside the app's own values (`new[] { r.At, d.PublishedAt }.Contains(v)`) is refused where the two are written
    differently: `v` takes one form only. Compare `v` with each side. A converter that takes
    arguments and is made twice counts as two, even with equal arguments: make it once and share the instance. A `??` or `?:` has a form
    only when every result is written the same way, and keeps it. A `bool` that a converter writes as other than `1` or `0`
    can't be negated, or be the condition as a `??` or `?:`, since SQLite would read its text as false: compare it with
    `true` or `false` (EF Core does that itself for such a column alone). A statement that reads no content isn't checked at
    all. In a query that does read it, another form of id (a `Guid` cast to `Ref<T>`) can't meet a `Ref<T>` of the app's
    either; in a query that reads no content, nothing stops it.
  - A value computed from a converted `string`, `bool`, `DateOnly` or `decimal` column has no known form, so in a statement
    that reads content it is refused where it meets another value: `r.Email.ToLower() == mail`, `Substring`,
    `string.IsNullOrWhiteSpace(r.Note)`, `r.Note ?? r.Slug` (even when only selected) or a `Sum` compared with a number.
    Compare the column itself, run that part as a query of its own that reads no content and pass the result in, or read
    the values and compute in memory. The exception is a `decimal` with `HasConversion<double>()` on a `REAL` column:
    `+`, `-`, `*`, `/`, `Sum` and `Average` over such columns, and whole numbers cast to them, work, computed as doubles.
    Such a decimal cast to another type of number is a plain number.
    `%`, rounding functions and converters to `float`, `int` or `long` don't.
  - The check is on the type mappings in every statement of the translated SQL, a split query's collections included. Raw
    SQL isn't checked, nor is what you save with `SaveChanges` (it writes the value you read in your column's own form).
- **What differs:**
  - The app's own columns keep SQLite's order: empty values first ascending.
  - A text field that isn't `[Sortable]` compares byte by byte, not by a database collation.
  - A table is looked up in the app's file first, then in `aronia`. A name the app's file lacks (in raw SQL, or before a
    migration) can read one of Aronia's tables, never write it.
- **Limits:**
  - One process, as [SQLite storage](02-architecture.md#sqlite-storage) has.
  - The app's file isn't part of `storage.backup`: back it up yourself.
  - The two files don't commit together: no transaction holds both the app's rows and a change to content.
  - A read transaction the app holds open over content keeps Aronia's write-ahead log from being cut back.

### On both storages

- **The bridge's services.** The bridge writes and checks SQL through EF Core services of its own. A `ReplaceService` (or
  an extension after `UseAronia`) that replaces the `IQueryTranslationPostprocessorFactory`, or on SQLite the
  `IQuerySqlGeneratorFactory`, is refused by name by `Published<T>`, whatever the query reads.
- **Not with native AOT** ([02](02-architecture.md#native-aot)): the bridge builds types and queries at runtime.
- **Not in the bridge:** previews, routes and URLs, reference expansion, field fallback and cache tags are the Query
  API's (`QueryEngine` in process, or HTTP). A page rendered from a bridge query has no cache tags to revalidate by,
  so the bridge suits the app's own screens, reports and APIs, and the Query API what the front end renders.
  Reacting to entries being unpublished or deleted (to tidy the app's rows) waits for host event consumers
  ([modules](#modules)).
- **Migrations and compiled models.** The published-document types are in the DbContext's model (queries need them),
  mapped to no table or view: `dotnet ef migrations add` creates nothing of Aronia's, and the model snapshot lists
  them as unmapped entity types (so it gains one when the content model gains an entry type, with no migration
  operation and no pending model change). A compiled model (`dotnet ef dbcontext optimize`) holds the content types
  it was compiled with: optimize again after adding an entry type. It caches the EF model, not query SQL, so its
  queries follow a schema plan as other contexts do.
- **Schema plans applied while the app runs.** EF Core caches a query by its expression, which doesn't carry what
  the bridge read from the schema (a field's key, whether a text field sorts by its stored key). `Published<T>` puts
  the code's and the applied schema's hashes, hashed to hex, in a comment in its SQL, so a plan applied on a running
  host, or a newer model another host applied and this one followed, changes the cache key. A query built again with `Published<T>` (with the same shape, in the same context or a new one) then
  compiles with the applied keys and sorts: a direct sort on a field that became `[Sortable]`, and a field renamed by
  the plan (read under its applied key while the plan waits, then its new key), agree with the Query API afterwards,
  and a query with captured parameters changes with it. An `IQueryable` built before the plan and kept, then run
  again after it, still carries the old SQL: after a rename it returns 0 rows, so build the query again. A compiled
  query (`EF.CompileAsyncQuery`) also keeps the SQL it was built with until the process restarts.
## Statistics

`Aronia.Statistics`, an optional module (`cms.AddStatistics()`), counts how people and AI find and read a site, by entry, and turns the counts into
things to do in the [admin](13-admin.md#statistics). The exact contract is the [plan](../plans/statistics.md).

- **What is counted.** Views and entrances per entry, referrer hosts, searches on the site with their results and clicks, missing pages, and fetches by
  bots. People are counted by their browser and bots by the site's server, in front of its page cache, and the two are never added together
  ([ADR 0039](../adr/0039-people-are-counted-in-the-browser-bots-on-the-server.md), [07](07-frontend.md#statistics)).
- **What is stored.** Totals per UTC day in the module's own tables, made at startup on both storages. No events, cookies, IP addresses or visitor ids. Terms and
  missing addresses that look like personal data are dropped before they are stored, and a term shows only when it was searched for three times.
  Terms, missing addresses and fetches per page are kept for 90 days, the rest for 25 months; `statistics.prune` removes them. Counts aren't in the
  event log and aren't synced between environments.
- **What bots are.** What they identify as, from their user agent. The name is stored; whether it fetches for a person, for AI search, for training or for a
  search engine is looked up when reading. `Aronia:Statistics:KnownBots` adds to the list.
- **When it counts.** Not in development unless `Aronia:Statistics:Enabled` says so, and never in [restored mode](11-dx-testing.md#environment-sync). `People`,
  `Search` and `Bots` switch the kinds off one by one.
- **How.** The site's server posts batches to `POST /api/authoring/v1/statistics/collect` with a token that can do nothing else
  ([09](09-security.md#statistics)). The CMS checks them, counts in memory and writes every ten seconds, each replica adding to the same rows. What is lost
  when a process dies is lost: the numbers show direction, not accounts. A site rendered by the host itself needs no token;
  [a site-only host](02-architecture.md#site-only-hosts-m19) posts like any other front end.
- **Reading.** `statistics.findings` (the things to do, the same list in the admin, the CLI, MCP and the assistant), `.dismiss`, `.site`, `.entry`, `.pages`,
  `.searches`, `.missing`, `.referrers` and `.bots`. All need `statistics.read`.
- **What it can't see.** Fetches a CDN answers from its own cache, and fully static sites.

## Forms

`Aronia.Forms`, an optional package (`cms.AddForms()`), adds a form to a site's model as content: an entry type with a matched list of inputs. It never references `Aronia.Razor`, so a site with another front end installs nothing of Razor's and the host can still be published with native AOT. A site without page types can't include the package today (ARN0044); see issue #1011.

- **The form is an entry.** It has a title, inputs and rich text in order, the text on the send button, a message or a page on the same site to go to after sending, and optional days to keep submissions. Every text a visitor needs except the message is required in every language, including rich text and option labels, so an untranslated language can't publish an empty form. A publish needs a message or a page. The page after sending must be on the form's own site, since a site's content security policy may stop a form from leading to another origin; the core's reference check refuses another site's page. When the chosen page isn't live, the visitor gets the form's message or a built-in sent message.
- **Inputs.** Short and long text, email, phone, number, date, one choice, several choices, a checkbox and rich text are built in; a site adds its own with a record that implements `IFormInput` and its check method. Whether it is required, its limits and its name for integrations are shared by every language; its label, help text and option labels are per language. The host refuses to start when a site input's `Required` or `Name` lacks `[Invariant]`. A choice is known by its item key, never its label. Limits are shortest and longest length on short and long text, smallest and largest value or date, and fewest and most choices.
- **Messages.** Built-in answer messages are in English and Norwegian, with placeholders for limits. A site adds another language with `cms.AddForms(forms => forms.AddMessages("sv", ...))`; a locale is looked up by removing one subtag at a time, an unknown language falls back to English, and the host logs a warning at startup for each locale of its sites without messages. Norwegian follows the core's UI language rule: `no` and `nn` count as `nb`.
- **Answer checks.** A required answer can't be empty or only white space. An answer has at most 200 values, each at most 20 000 UTF-16 code units; a short text takes at most 500 characters and a long text 10 000 by default, with an editor's longest length above 20 000 refused at publish. Email takes at most 254 characters, phone at most 32; email must be an email address with no line breaks, separators or direction marks, and phone allows any white space between digits, slashes, dots, parentheses and dashes, with one plus before the first digit and 5 to 15 digits. A number is at most 64 characters; numbers and dates are in the invariant culture, dates as `yyyy-MM-dd`. Short text refuses control characters; long text allows only tab and line breaks. A choice takes one option's key, several choices take allowed keys within their count, and a checkbox is ticked only by `true` or `on`; `false` or nothing is unticked. NUL and unpaired surrogates are refused in every answer, and one choice that gets several values is refused.
- **Publish checks.** A form needs at least one input that asks something (rich text alone doesn't count), non-blank visitor texts, integration names with no control characters or outer spaces that are unique without regard to case, a smallest length, value or date not above the largest, options for every choice, multiple-choice counts within the options (a higher maximum is allowed), and retention days of at least 1. Each problem points at the field and has a title in English and Norwegian.
- **Pages and labels.** A page refers to a form through an optional `[RequiresTargetLanguage]` reference, so the page needs the form's language but not its live state. Package labels ship in English and Norwegian, and a site's own label wins key by key.
- **The endpoint.** `POST /api/authoring/v1/forms/submit` takes a submission from a site's server with a service token that has `forms:submit`, under the `forms` rate limit ([06](06-api.md#rate-limits)) with the visitor's address in `Aronia-Visitor-Address`. It isn't an operation, so nothing goes in the idempotency table. The JSON body holds `id` and `form` (UUIDs), `site`, `locale`, `page`, `answers` (an input key to a string or a list of strings), optional `hidden` and `previewToken`; `Aronia-Visitor-Groups` carries the visitor's groups as the Query API reads them. The body is at most 256 KiB.
- **The answers.** `200` `{ "status": "sent", "successMessage": "…", "successPage": "/path" | null }`; `422` `{ "status": "problems", "problems": { "<inputKey>": "<message in the visitor's language>" } }`; `404` `{ "status": "unavailable" }` when the form isn't live there in that language or isn't visible to the visitor, with no reason; `429`/`rate_limited` from the rate limit; `413`/`usage` for a body over the limit; `401`/`403` for the token; `400`/`usage` for a malformed submission.
- **Checks.** The form is read as published now on the posted site and language (a fallback doesn't count), with the visitor's groups. Answers to inputs the form no longer has are dropped. Preview marks are removed before checking. A post with problems stores nothing, so the same id is accepted again.
- **One id, one submission.** The id is the submission's key: a repeat, also at once or after the form changed, stores nothing more and gets the first result.
- **Preview.** With `previewToken` the form is read in that preview, every answer is checked, and nothing is stored or sent on. `FormSubmissions` is the one entry point, also for a Razor site in the same process without HTTP.
- **Spam.** A non-empty hidden input, or any registered `IFormSpamCheck` (such as a captcha service) that says so, marks the submission as suspected spam. A check that throws or takes more than five seconds counts as not spam. Suspected spam is stored as spam and gets the ordinary answer.
- **Submissions and retention.** Submissions live in the package's own `forms_submissions` tables, made at startup on both storages. A submission keeps its id, site, language, form id and title, the answers by input key, the labels as they were (including a choice's option labels), the text a checkbox agreed to, when it arrived, when it will be deleted, whether it is suspected spam, who marked it handled and when, and what the form said after sending. Deleting a form leaves its submissions readable until their time is out. Every read leaves out what is past its time, also before the destructive `forms.prune` job (daily, also restored) removes it; its result is only a count. Who handled a submission is cleared when that user is deleted (`IUserRecords`). Default 30 days (`Aronia:Forms:DefaultRetentionDays`) and maximum 365 (`Aronia:Forms:MaxRetentionDays`); a form's `RetentionDays` may ask for less and is capped at the maximum, and suspected spam is kept 7 days at most.

## Observability

- **OpenTelemetry** traces, metrics and logs:
  - one span per operation (as built: `aronia {operation}` from the `Aronia.Operations` source, with the name, effect,
    actor, dry run, outcome and reason; the `Aronia.Operations` meter counts executions and records their duration);
  - spans for Query API reads;
  - Npgsql spans.
- **Metrics:**
  - read latency by endpoint;
  - cache-tag fan-out;
  - publish duration;
  - outbox lag per consumer;
  - webhook failures;
  - job durations.
- **Health:** `/health/live` and `/health/ready`. Readiness covers the database, migrations, the schema status and
  outbox lag above a threshold.
- As built (M6-A): `MapAronia()` maps `/health/live` (the process answers) and `/health/ready` (startup finished, the
  schema is applied and this host can [work beside it](02-architecture.md#hosts-on-an-older-model), the database answers,
  and no consumer's oldest pending event is older than `Aronia:Health:MaxOutboxLag`, default 10 minutes; an advisory
  consumer's lag answers `Degraded`, which stays ready). The worker loops trace to `Aronia.Workers` and record its
  `aronia.job.runs`, `aronia.job.duration`, `aronia.webhook.deliveries`, `aronia.webhook.failures`,
  `aronia.publish.cache_tags`, `aronia.media.transforms` and `aronia.media.transform.duration`. Read latency by endpoint
  comes from ASP.NET Core's own metrics.
- **Structured logs** carry the actor, operation and changeset ids. Content values and secrets are never logged.
