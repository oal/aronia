# Events and webhook payloads

Every event type and its payload, how filters match events, and how to add event types of your own.

> **At a glance**
>
> Every change appends an `EventRecord` to the event log in the same database transaction. `Audit` events are kept permanently, `Draft` events are kept for 90 days by default, and payloads never contain secrets.
>
> - [Filters](/docs/ref/events#how-filters-match) on `Sites`, `Types`, `Kinds` (event handlers only), and `Locales` only narrow events that carry those fields; narrow `Events` too, or `*` with `Types = ["article"]` will still deliver user and token events.
> - Every event type and payload record is listed under [Event types](/docs/ref/events#event-types) and [Payloads](/docs/ref/events#payloads); `dotnet aronia webhooks events` lists the same types from the running host.
> - A [changeset publish](/docs/ref/events#changeset-publishes) emits entry events for changed entries plus one `changeset.published` event; `revalidate` webhooks skip the per-entry events and send the combined cache tags.
> - Modules can add their own event types; see [Event types from modules](/docs/ref/events#event-types-from-modules).
> - Only events after a webhook is created are delivered to it, and filters pass events that name no checked field.

Every change in Aronia appends an event to the event log in the same database transaction. [Event handlers](/docs/topics/event-handlers) read the log in C#, and [webhooks](/docs/topics/webhooks) deliver events over HTTP. This page lists the event record, every event type and its payload, and the rules for matching events with filters. To receive a webhook, see [Receive a webhook](/docs/how-to/receive-webhooks). For delivery bodies, headers, signatures, retries and endpoint options, see [Webhook deliveries](/docs/ref/webhook-deliveries).

`dotnet aronia webhooks events` (the `events.types` operation) prints the same list of types from the running host, including each type's name, document source, and English label. With `--json`, it also returns each type's retention class, whether it is an entry event, and its Norwegian label. `events.types` requires only the `admin` scope because its names, labels, and retention classes are static metadata.

## Reading the log

`events.list` (`GET /events`, `dotnet aronia events`, and **System → Events** in the admin) reads the event log newest first, one page at a time. It requires the `admin` scope and `audit.read`.

```sh
dotnet aronia events --type entry.published --actor me --since 2026-01-01T00:00:00Z --limit 20
```

Available filters are `type` (exact name, `prefix.*`, or `*`), `actor` (actor ID or `me`), `client`, `entry`, `changeset`, and `since` (inclusive). `limit` accepts 1 to 100 (default 20); pass the previous response's `next` value as `cursor`. Each item returns `id`, `type`, `retention`, `entry`, `changeset`, `actor`, `at`, and `payload`.

Site-limited readers see only events for accessible changesets and entries in their readable sites (including shared entries), plus platform events that name neither. Filtering runs in SQL before paging so pages stay full. For limited readers, unreadable entries in `changeset.published` payloads keep only `entry` and `type`, and their paths are omitted from `changeset.failed`. Legacy `detail` text in `changeset.failed` is stripped for all readers.

## The event record

Each event in the log is an `EventRecord` in namespace `Aronia.Events`:

| Field | JSON | What it holds |
| --- | --- | --- |
| `Id` | `id` | Event ID (UUIDv7). Event handler idempotency keys and webhook message IDs are derived from it. |
| `Type` | `type` | Event type in `{area}.{verb}` format, such as `entry.published`. |
| `Retention` | — | `Draft` (kept 90 days, configured by `Aronia:Retention:DraftEvents`) or `Audit` (kept permanently). |
| `EntryId` | `entryId` | Entry the event is about, or `null`. |
| `ChangesetId` | `changesetId` | Changeset the event belongs to, or `null`. For a draft event, `null` means the shared draft. |
| `Actor` | `actor` | Who acted: `{ "kind": "user" | "service" | "system", "id", "client" }`. Changes made by a job that an event handler queued also include `origin` (the handler's name). |
| `Payload` | `payload` | Event-specific payload documented below. |
| `CacheTags` | `cacheTags` | Cache tags purged by the change, in the format of [cache tags](/docs/ref/cache-headers#cache-tags) (`e:{id}`, `l:{site}:{type}:{locale}`, `r:{site}:{locale}`, `a:{id}`, `s:{site}`, `x:{site}`). Empty when the event changes nothing visible to readers. |
| `At` | `at` | UTC timestamp in RFC 3339 format (`2027-03-01T09:00:00Z`). |

An event handler receives a `LoggedEvent`, which holds the record in `e.Event` along with its log position (`Position`, `TxId`). Call `e.Payload<T>()` to read the payload as one of the record types below, `e.Payload(jsonTypeInfo)` to read it with a custom source-generated context, or access `e.Event.Payload` as a raw `JsonObject`.

Payloads are a public contract. New members may be added over time, while existing members are never renamed or removed. Consumers should ignore unknown members. An event's payload is refused when emitted if a property is given twice or the payload nests deeper than 32 levels.

## Event types

The Document column shows which document a delivery includes when its webhook has `include: document` (see [Documents in deliveries](/docs/ref/webhook-deliveries#documents-in-deliveries)): the entry's published document, its draft in the event's layer, or none. Only entry events, the types the catalog marks as entry events (`entry` in `events.types`), allow `include`, `where`, and `select`.

### Entries and drafts

| Type | Emitted when | Retention | Document | Payload |
| --- | --- | --- | --- | --- |
| `entry.created` | An entry is created. | Audit | Draft | `EntryCreatedPayload` |
| `entry.draftSaved` | A write changed one part's draft (the shared draft, or a changeset's). | Draft | Draft | `DraftSavedPayload` |
| `entry.variantCreated` | A locale variant is added, empty or copied from another locale. | Audit | Draft | `VariantCreatedPayload` |
| `entry.published` | A publish wrote new versions of an entry's parts. | Audit | Published | `EntryPublishedPayload` |
| `entry.unpublished` | Parts of an entry were unpublished. | Audit | None | `EntryUnpublishedPayload` |
| `entry.deleted` | An entry was deleted, directly or by a changeset's publish. | Audit | None | `EntryLifecyclePayload` |
| `entry.restored` | A deleted entry was restored. | Audit | Published | `EntryLifecyclePayload` |
| `entry.draftRebased` | A publish changed the published version under a draft: fields it set to the draft's values left the draft, fields it changed otherwise got conflict markers. It also fires when only the draft's view changed, with empty `dropped`/`conflicts`. | Draft | Draft | `DraftRebasedPayload` |
| `entry.moved` | A tree page moved in its draft (no routes yet), or a published move with no parts published. When parts are published, the move is reported in the `entry.published` payload instead. | Audit | Published | `EntryMovedPayload` |
| `entry.visibilityChanged` | An entry's own or effective visibility changed. A page's change also emits one for each descendant whose effective visibility changed. | Audit | Published | `EntryVisibilityChangedPayload` |
| `entry.publishUntilChanged` | An entry's end time changed, or was cleared. | Audit | Published | `EntryPublishUntilChangedPayload` |
| `entry.publishUntilFailed` | The worker could not take the entry down at its end time. The entry stays live and keeps its time. | Audit | None | `EntryPublishUntilFailedPayload` |
| `entry.checkpointSaved` | An explicit save (or a review request) copied a part's draft to a checkpoint. | Draft | Draft | `CheckpointSavedPayload` |
| `entry.draftDiscarded` | A part's draft was thrown away (kept as a checkpoint). | Draft | None | `DraftDiscardedPayload` |
| `draft.leaseTakenOver` | Someone took over an edit lease or field claim from another editor. | Draft | None | `LeaseTakenOverPayload` |

### Changesets

| Type | Emitted when | Retention | Document | Payload |
| --- | --- | --- | --- | --- |
| `changeset.created` | A changeset is created. | Audit | None | `ChangesetPayload` |
| `changeset.updated` | Its title or description changed. | Audit | None | `ChangesetPayload` |
| `changeset.entryAdded` | Parts of an entry were forked into the changeset. | Audit | Draft | `ChangesetEntryPayload` |
| `changeset.entryRemoved` | Parts of an entry (or the whole entry) were removed from the changeset. | Audit | None | `ChangesetEntryPayload` |
| `changeset.changeAdded` | A structural change (a move, unpublish, delete, restore, visibility or publish-until change) was recorded in the changeset. A create in a changeset emits `entry.created`, not this event. | Audit | Draft | `ChangesetChangePayload` |
| `changeset.scheduled` | It was scheduled to publish. | Audit | None | `ChangesetPayload` |
| `changeset.unscheduled` | Its schedule was removed. | Audit | None | `ChangesetPayload` |
| `changeset.published` | It was published. | Audit | None | `ChangesetPublishedPayload` |
| `changeset.failed` | A scheduled changeset couldn't publish when it came due. It keeps its drafts. | Audit | None | `ChangesetFailedPayload` |
| `changeset.abandoned` | It was abandoned. | Audit | None | `ChangesetPayload` |
| `changeset.reviewRequested` | A review was requested. | Audit | None | `ChangesetReviewPayload` |
| `changeset.approved` | A reviewer approved it. | Audit | None | `ChangesetReviewPayload` |
| `changeset.rejected` | A reviewer asked for changes. | Audit | None | `ChangesetReviewPayload` |
| `changeset.approvalDropped` | An approval stopped counting: the content changed, the approver's credentials were revoked, or the approval was given by the local developer and the host now runs outside development. | Audit | None | `ChangesetReviewPayload` |

### Schema, environment and system

| Type | Emitted when | Retention | Payload |
| --- | --- | --- | --- |
| `schema.planApproved` | A schema plan that needs approval was approved. | Audit | `SchemaPlanApprovedPayload` |
| `schema.applied` | A schema plan was applied. | Audit | `SchemaAppliedPayload` |
| `operation.refused` | An operation was refused: a missing permission or scope, or a rule about the content, such as a grant's limit or a missing approval. Repeats are recorded at most once a minute. | Audit | `OperationRefusedPayload` |
| `graphql.documentsRegistered` | Persisted GraphQL documents were registered, only when at least one document is newly created (the payload's `ids` are the new ones). | Audit | `GraphQLDocumentsPayload` |
| `environment.adopted` | A restored database was adopted (`dotnet aronia env adopt`), when adoption changes its stored name or kind; a same-identity adoption is a no-op and emits nothing. | Audit | `EnvironmentAdoptedPayload` |
| `sync.applied` | [Environment sync](/docs/topics/sync) wrote a page of another environment's changes (only when something was written or conflicted), finished a published sync changeset (without its changeset ID when the caller doesn't see it; not for abandoned or failed changesets), or set entries aside while finishing a sync changeset (`step: setAside`). | Audit | `SyncAppliedPayload` |
| `content.reset` | `dotnet aronia reset` deleted all content. It is the first event of the new log. | Audit | `ContentResetPayload` |

### People, tokens and clients

| Type | Emitted when | Retention | Payload |
| --- | --- | --- | --- |
| `token.created` | An API token was created. | Audit | `TokenPayload` |
| `token.revoked` | A token was revoked. | Audit | `TokenPayload` |
| `authorization.created` | A user connected an OAuth client (an MCP host, the CLI). | Audit | `AuthorizationPayload` |
| `authorization.revoked` | A connection was revoked. | Audit | `AuthorizationPayload` |
| `client.registered` | An OAuth or service client was registered. | Audit | `ClientPayload` |
| `client.secretRotated` | A client's secret was replaced. | Audit | `ClientPayload` |
| `client.deleted` | A client was deleted. | Audit | `ClientPayload` |
| `user.invited` | A user was invited. | Audit | `UserInvitedPayload` |
| `user.joined` | An invitation was accepted. | Audit | `UserSignedUpPayload` |
| `user.provisioned` | A user was created at their first sign-in through an identity provider. | Audit | `UserProvisionedPayload` |
| `user.passkeyAdded` | A passkey was added. | Audit | `UserPasskeyPayload` |
| `user.passkeyRemoved` | A passkey was removed. | Audit | `UserPasskeyPayload` |
| `user.rolesChanged` | A user's roles from one source changed. | Audit | `UserRolesChangedPayload` |
| `user.preferencesChanged` | A user changed their preferences. | Audit | `UserPreferencesChangedPayload` |
| `user.disabled` | A user was disabled. | Audit | `UserDisabledPayload` |
| `user.enabled` | A user was enabled again. | Audit | `UserPayload` |
| `user.deleted` | A user was deleted (the payload holds their pseudonymous ID). | Audit | `UserPayload` |
| `user.invitationRevoked` | An invitation was withdrawn. | Audit | `UserPayload` |
| `user.recovered` | A user recovered their account through a recovery link. | Audit | `UserSignedUpPayload` |
| `user.recoveryLinkMade` | An administrator made a recovery link. | Audit | `UserRecoveryLinkPayload` |

None of these payloads contain secrets.

### Forms

Emitted when [`Aronia.Forms`](/docs/topics/forms) is registered.

| Type | Emitted when | Retention | Payload |
| --- | --- | --- | --- |
| `form.submitted` | A visitor's submission was received, or moved out of spam for the first time. | Audit | `FormSubmittedPayload`: `submission`, `form`, `site`, `locale` |
| `form.recipientsChanged` | A form's email recipients changed. | Audit | `FormRecipientsChangedPayload`: `form`, `site`, `count` |

Neither holds an answer or an email address. Read the answers with `forms.getSubmission` (see [Pass form submissions on](/docs/how-to/form-submissions)).

## Payloads

Fields are listed by their JSON names; the C# records use the same names in PascalCase. A `locale` of `null` on a part means the invariant part (fields that are not localized). Every record below is read with `e.Payload<T>()` (all are in the source-generated JSON context) in the namespace listed for each; only a caller-defined type needs the `Payload(jsonTypeInfo)` overload.

### Entry payloads (`Aronia.Events`)

| Record | Fields |
| --- | --- |
| `EntryCreatedPayload` | `type`, `site`, `parent` (tree parent ID, or `null`), `locale` |
| `DraftSavedPayload` | `locale`, `revision`, `changedFields` (fields the draft changes relative to its base), `fields` (top-level fields changed by this write) |
| `VariantCreatedPayload` | `locale`, `from` (source locale, or `null`) |
| `EntryPublishedPayload` | `type`, `site`, `parts` (each `{ locale, version, number, changedFields }`), `locales` (where the entry is live now), `routes` (each `{ site, locale, path }`), `moved` (IDs of entries whose URLs moved with it) |
| `EntryUnpublishedPayload` | `type`, `site`, `parts` (unpublished locales, `null` for the invariant part), `locales` (where it is still live) |
| `EntryLifecyclePayload` | `type`, `site` |
| `DraftRebasedPayload` | `locale`, `revision`, `dropped` (fields removed from the draft), `conflicts` (fields given conflict markers), `viewChanged` (field keys whose view changed, with `dropped` and `conflicts` empty when only the view changed) |
| `EntryMovedPayload` | `type`, `site`, `parent` (`null` for a root), `routes`, `moved` |
| `EntryVisibilityChangedPayload` | `type`, `site`, `visibility` (entry's own: `["public"]`, `["signedIn"]`, or group names), `effective` (requirements that must all hold, each a list of names any one of which admits a reader; `[]` for public), `previous` (the effective visibility it was last live with, in the same shape as `effective`, or `null` when it never was live) |
| `EntryPublishUntilChangedPayload` | `type`, `site`, `parts` (each `{ locale, publishUntil }`, `locale` `null` for the invariant part, `publishUntil` `null` when cleared) |
| `EntryPublishUntilFailedPayload` | `type`, `site`, `locales` (the parts that could not be taken down), `code`, `reason` |
| `CheckpointSavedPayload` | `locale`, `version`, `number`, `reason`, `note` |
| `DraftDiscardedPayload` | `locale`, `changedFields`, `checkpoint` (checkpoint holding the discarded draft) |
| `LeaseTakenOverPayload` | `locale`, `field` (`null` for a whole part), `from` (the previous holder as an actor reference: `kind`, `id`, `client`, and `origin` when present), `since` (when `from` acquired the lease). The event's `actor` is the new holder. |

### Changeset payloads

| Record | Namespace | Fields |
| --- | --- | --- |
| `ChangesetPayload` | `Aronia.Events` | `title`, `kind` (`named`, `agent`, `migration`, `sync`), `state`, `version`, `publishAt`, `wantedPublishAt` (requested publish time while open, in review, or approved; `null` otherwise), `owner` (owning actor and client). An agent's changeset has an empty title. |
| `ChangesetEntryPayload` | `Aronia.Events` | `entry`, `parts` (locales, `null` for the invariant part), `from` (`published` or `shared`, the fork source; `null` on removal), `revision` (the entry revision of the added drafts; `null` on removal), `movedToShared` (on removal only: `true` if moved to the shared draft; omitted if discarded or on addition) |
| `ChangesetChangePayload` | `Aronia.Events` | `entry`, `kind` (`move`, `unpublish`, `delete`, `restore`, `visibility`, `publishUntil`), `locale` |
| `ChangesetPublishedPayload` | `Aronia.Events` | `title`, `contentHash`, `entries`, `kind`, `owner`. Each item of `entries` is `{ entry, type, published, unpublished, lifecycle, locales }`: the parts published (as in `entry.published`), unpublished locales, lifecycle (`active` or `deleted`), and currently live locales. In `events.list`, entries a limited reader cannot read are reduced to `entry` and `type`. |
| `ChangesetFailedPayload` | `Aronia.Events` | `title`, `code`, `reason`, `places` (up to 100 `{ pointer, code, entry, locale }` objects), `kind`, `owner`. Legacy `detail` is stripped from webhook deliveries and from `events.list` for every reader; in `events.list`, places of entries a limited reader cannot read are dropped. |
| `ChangesetReviewPayload` | `Aronia.Operations.Changesets` | `title`, `contentHash` (what was reviewed), `method` (how the approver stepped up), `comment`, `kind`, `owner` |

### Schema, environment and system payloads

| Record | Namespace | Fields |
| --- | --- | --- |
| `SchemaPlanApprovedPayload` | `Aronia.Operations.Schema` | `planHash`, `fromHash`, `toHash`, `method` |
| `SchemaAppliedPayload` | `Aronia.Events` | `revision`, `fromHash`, `toHash`, `steps` (the plan's steps) |
| `OperationRefusedPayload` | `Aronia.Events` | `operation` (such as `entries.publish`), `reason` |
| `GraphQLDocumentsPayload` | `Aronia.Operations.GraphQL` | `ids`, `operations` |
| `EnvironmentAdoptedPayload` | `Aronia.Operations` | `id`, `name`, `kind` (new identity), `previousId`, `previousName`, `previousKind`, and cleanup counts (`webhooksDisabled`, `deliveriesDropped`, `jobRunsFailed`, `recoveryRequestsCleared`, `tokensRevoked`, `connectionsRevoked`, `sessionsEnded`, `clientSecretsCleared`, `linksExpired`; all zero on a production host) |
| `SyncAppliedPayload` | `Aronia.Sync` | `source`, `direction`, `step`, `sourceId`, `changeset`, `written`, `conflicts`, `cursor` |
| `ContentResetPayload` | `Aronia.Operations` | `entries` (how many were deleted), `syncSources`, `deliveriesDropped` |

### People, token and client payloads

| Record | Namespace | Fields |
| --- | --- | --- |
| `TokenPayload` | `Aronia.Operations.Tokens` | `token`, `kind`, `name`, `user`, `client`, `scopes`, `site` |
| `AuthorizationPayload` | `Aronia.Operations.Users` | `authorization`, `user`, `clientId`, `client`, `scopes`, `audience` |
| `ClientPayload` | `Aronia.Operations.Tokens` | `client`, `kind`, `name`, `roles`, `scopes`, `redirectUris` |
| `UserInvitedPayload` | `Aronia.Operations.Users` | `user`, `email`, `roles`, `expiresAt`, `delivery` (`link` when handed to the inviter, `null` when emailed) |
| `UserSignedUpPayload` | `Aronia.Operations.Users` | `user`, `method` (sign-in method), `revokedOthers` (on recovery: whether other passkeys and sign-ins were ended) |
| `UserProvisionedPayload` | `Aronia.Operations.Users` | `user`, `provider` |
| `UserPasskeyPayload` | `Aronia.Operations.Users` | `user`, `passkey`, `name` |
| `UserRolesChangedPayload` | `Aronia.Operations.Users` | `user`, `source` (`assigned` or `provider:{name}`), `roles`, `added`, `removed`, and `grants` (with their limits) when a grant before or after is limited |
| `UserPreferencesChangedPayload` | `Aronia.Operations.Users` | `user`, `language` |
| `UserDisabledPayload` | `Aronia.Operations.Users` | `user`, `tokens`, `connections`, `sessions` (revoked counts) |
| `UserPayload` | `Aronia.Operations.Users` | `user` |
| `UserRecoveryLinkPayload` | `Aronia.Operations.Users` | `user`, `delivery` (`email` or `link`), `expiresAt` |

Deleting a user replaces their ID with a pseudonym in the `actor` of their events and in payloads that reference them.

## Event types from modules

Modules can register custom event types with `cms.AddEventTypes(…)` and emit them in the same database transaction as their writes. Each type has a name, a retention class, and labels in English and Norwegian:

```csharp
cms.AddEventTypes(new ModuleEventType(
    "order.placed", EventRetention.Audit, "Order placed", "Bestilling mottatt"));
```

Handlers and webhooks match module events just like core events, using exact names (`order.placed`), prefixes (`order.*`), or `*`:

```csharp
builder.AddAronia(cms => cms
    .AddEventTypes(new ModuleEventType("order.placed", EventRetention.Audit, "Order placed", "Bestilling mottatt"))
    .AddEventHandler<OnOrderPlaced>());

public sealed class OnOrderPlaced : IEventHandler
{
    public static EventHandlerDefinition Definition => new("orders.placed", ["order.placed"]);

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken ct) => Task.CompletedTask;
}
```

A module type's name is lower-case letters, optionally followed by a dot and letters, such as `order.placed`. It cannot use one of the core's event areas (the part before the dot of its built-in event types, such as `entry`, `changeset`, `user` or `content`), so `entry.*` keeps matching only entry events. The host refuses to start when a type is registered twice, takes a core name, uses a core area, has an invalid name, or lacks a label.

Registered types appear in `events.types` (`dotnet aronia webhooks events`), and webhook patterns such as `order.*` and `*` match them. Module event types have no document and are not entry events, so `include: document`, `where`, and `select` do not apply to them.

From an operation, emit the type in the operation's transaction with `OperationContext.Emit`:

```csharp
ctx.Emit(OrderEvents.Placed, null, payload, OrderJsonContext.Default.OrderPlacedPayload);
```

A module's endpoint, job, or event handler emits it in the transaction it writes in with `EventCatalog.AppendAsync` or `EventCatalog.Record`, passing its own source-generated `JsonTypeInfo`. Emitting an unregistered type throws. A host without the module still consumes events of its types from the log, so rolling deploys and site-only hosts do not lose them.

## How filters match

Event handlers (`EventHandlerDefinition`) and webhooks accept the same filters and evaluate them identically, except `Kinds` applies only to event handlers:

| Filter | Matches against |
| --- | --- |
| `Events` | Exact type (`entry.published`), prefix (`entry.*`), or `*` for all types. An event must match at least one pattern. |
| `Sites` | Payload's `site`. Events whose payload names no site pass this filter. |
| `Types` | Payload's `type`, plus the `type` of each item in `entries` (`changeset.published` includes all published entry types). Events that name no content type pass this filter. |
| `Kinds` | Manifest kind (`page`, `entry`, `component`, `asset`) of each type named by the event, resolved against the current schema at match time (including `[RenamedFrom]` aliases). When combined with `Types`, the type must match both filters. Events that name no content type pass. |
| `Locales` | Payload's `locale` and `locales`. Events that name no locale pass this filter. |

> **Warning: Filters pass events that name no checked field**
>
> An empty filter matches everything, so a filter narrows only events that carry the checked field. A webhook subscribed to `*` with `Types = ["article"]` still receives every user, token, and changeset event except `changeset.published` (whose entries name their types), because those events name no content type. Subscribe to specific event types in `Events` as well as setting `Sites`, `Types`, or `Locales` (and `Kinds` for event handlers).

If an event handler's `Types` filter lists a key not found in the model (including `[RenamedFrom]` names), the host logs one warning at startup and still starts, allowing an older host to run against a newer model. `Kinds` values must be `page`, `entry`, `component`, or `asset`.

A webhook receives only events that occurred after it was created. An event handler starts from the position configured in `StartAt` (see [Where a handler starts](/docs/ref/handlers-and-jobs#where-a-handler-starts)).

## Changeset publishes

Publishing a changeset writes one or more events per changed entry (the applicable ones of `entry.published`, `entry.unpublished`, `entry.deleted`, `entry.restored`, `entry.moved`, `entry.visibilityChanged`) with the changeset's `changesetId`, followed by one `changeset.published` event listing all entries and all cache tags for the publish. Publishing a single entry directly (`entries.publish`) writes entry events without a `changesetId`.

Events webhooks and event handlers receive each matching entry event and the `changeset.published` event.

Revalidate webhooks skip entry events that have a `changesetId` and send the `changeset.published` event's tags instead, so one publish triggers one revalidation (split into parts if it exceeds the tag limit). See [Revalidate webhooks](/docs/ref/webhook-deliveries#revalidate-webhooks).

Source: https://getaronia.com/docs/ref/events
