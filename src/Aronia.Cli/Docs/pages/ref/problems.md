# Problems and reasons

Every error code, reason, HTTP status, and CLI exit code returned by the APIs, CLI, and MCP tools, with recovery steps.

> **At a glance**
>
> Every error from the Authoring API, Query API, GraphQL, CLI, and MCP tools carries a stable `code` and typed `reason`. Switch on those fields rather than message text.
>
> - REST returns RFC 9457 `application/problem+json`, and GraphQL puts `code`, `reason`, and `hint` in `errors[].extensions` ([How problems are reported](/docs/ref/problems#how-problems-are-reported)).
> - [Problem codes](/docs/ref/problems#problem-codes) maps each code to its HTTP status, and [Reasons](/docs/ref/problems#reasons) lists every reason with how to resolve it.
> - [CLI output contract and exit codes](/docs/ref/problems#cli-output-contract-and-exit-codes) maps exit codes to problem codes. Exit `3` is a final refusal, and exit `6` requires a dry run and confirmation.
> - Scripts read `meta.confirmToken` or `error.details.confirmToken` from JSON output and pass it back with `--confirm` ([Scripting confirmed commands](/docs/ref/problems#scripting-confirmed-commands)).

Every error from the Authoring API, the Query API, GraphQL, the CLI, and the MCP tools has a stable `code` and a typed `reason`. Switch on those two values instead of message text.

## How problems are reported

REST endpoints return RFC 9457 `application/problem+json` responses with these extensions:

- `code`: a stable category (`validation`, `conflict`, `refused`, and others).
- `reason`: a typed cause (`invariantNotPublished`, `fieldConflict`, and others).
- `hint`: a human-readable explanation of what to do next.
- `errors`: field-level errors with JSON Pointers.
- `fix` (when available): a machine-executable operation and input that resolves the problem.

GraphQL reports the same `code`, `reason`, and `hint` values inside `errors[].extensions`. The CLI exit codes and MCP tool errors return the same codes and reasons, so clients can switch on them instead of message text. The [Authoring API](/docs/ref/authoring-api#problems) shows a full problem response and its headers. [MCP tools](/docs/ref/mcp-tools#problems) shows how a tool result carries a problem.

## Problem codes

| Code | Status | Meaning |
| --- | --- | --- |
| `usage` | 400 (405 for an unsupported method) | Malformed request (invalid input, paths, cursors, or uploads). |
| `unauthenticated` | 401 | No token, or a token that is not valid here. |
| `refused` | 403 | The caller lacks the required scope or permission, or the environment's policy forbids the call. |
| `not_found` | 404 | The named resource does not exist, or the caller cannot read it. |
| `conflict` | 409 | Concurrent changes, or state that does not allow the call. |
| `validation` | 422 | The content would break a rule when published. |
| `needs_confirmation` | 428 | Run a dry run and confirm with its token. |
| `rate_limited` | 429 | Too many requests. Wait for `Retry-After`. |
| `unavailable` | 503 | The host cannot serve the request now (schema pending, maintenance, or database unreachable). |
| `internal` | 500 | An unexpected error, logged with the trace ID. |

Reasons any operation can return:

- `usage`: `badInput`, `tooComplex`, `badConfirmToken`
- `unauthenticated`: `missingToken`, `invalidToken`, `tokenExpired`, `tokenRevoked`
- `refused`: `missingScope`, `missingPermission`, `providerSignInRequired`, `environmentPolicy`, `agentNotAllowed`
- `conflict`: `idempotencyKeyReused`, `approvalStale`, `concurrentChange`
- `needs_confirmation`: `confirmTokenRequired`
- `unavailable`: `schemaPending`, `maintenance`, `databaseUnavailable`, `lockTableFull`, `entriesBusy`, `changesetBusy`, `writeBusy`

Writes return `schemaPending` while the content model's schema plan waits to be applied. Each operation lists its specific reasons in the catalog.

An unknown path returns `404` `not_found`/`endpoint`. A path that only supports other methods returns `405` `usage`/`methodNotAllowed` with an `Allow` header.

## Reasons

The catalog documents each reason under its problem code. Some reasons belong only to the Query API or GraphQL.

### `usage`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `badInput` | The input does not match the operation's schema, or a value is out of range. | Check the input against `GET /operations/{name}`. `errors[]` points at each problem. |
| `unknownField` | A field the content type does not have. | Use field keys from the schema (`GET /schema`). |
| `unknownType` | A content type the model does not have. | Use a type key from the schema (`GET /schema`). |
| `badRef` | An entry reference in a form the operation does not accept here (such as a version ref for a write). | Name the entry by its ID (or `id:locale`). |
| `missingLocale` | The site serves each locale on its own host, so a path does not name its locale. | Send the locale with the path (`locale=nb`), or resolve the full URL with `GET /resolve?url=` so the host names the locale. |
| `badPath` | A field path that does not address a field, an object's field, or a component by key. | Write paths like `heading`, `seo.title`, or `sections[k:7Hq2].headline`. |
| `notSupported` | The change is not supported (a schema step that cannot apply, or an unsupported value). | Follow the hint, which often calls for an expand/contract content migration. |
| `readOnlyField` | The field is retired or computed, so it cannot be written. | Omit it from the input. A retired field stays read-only until pruned. |
| `notFilterable` | A `where` names a field that is not a system field or `[Filterable]`, or an operator the field does not take. | Filter on the fields the problem lists, or mark the field `[Filterable]` in the model. |
| `fieldHidden` | A `where`, `sort`, or count's `by` names a field whose visibility does not admit the reader (it is omitted from their documents). | Filter, sort, and count on fields every reader of the query gets, or read with a token and visitor groups the field admits. |
| `notSortable` | A `sort` names a field that is not a system field or `[Sortable]`. | Sort on the fields the problem lists, or mark the field `[Sortable]` in the model. |
| `badSelect` | A `select` does not parse, names an unknown field or preset, or nests deeper than allowed. | Write `select` like `heading,author{name},sections{...hero{headline}}`. `errors[]` points at the problem. |
| `badCursor` | The cursor is malformed, was tampered with, belongs to another query, or comes from before a language-sort key version. | Send the previous page's `next` value unchanged with the same query. Reload the first page after a key version change. |
| `badTransform` | An image transform's parameters do not parse, or request a transform the image cannot support (such as transforming an SVG). | Use `w`, `h`, `fit`, `fmt`, `q`, `dpr`, `fp`, or `preset` as documented. See `GET /media/policy`. |
| `badUpload` | The upload is not `multipart/form-data` with one file part, its detected type is not allowed in that field, or an image cannot be decoded. | Send the file as the `file` part. An image asset requires an image, and a video asset requires a video. `detail` includes the decoder error without temporary staging paths. |
| `uploadTooLarge` | The upload is larger than the size limit for its kind. | Upload a smaller file, or raise `Aronia:Media:MaxUploadBytes` for that kind. |
| `imageTooLarge` | The image's dimensions exceed the pixel limit (read from its header before decoding). | Scale the image down before uploading it (`Aronia:Media:MaxPixels`). |
| `badDocument` | A GraphQL document does not parse, is not valid against `aronia.graphql`, or does not name which operation to run. | Check the document against the committed `aronia.graphql`. `errors[]` includes the locations. |
| `badVariables` | A GraphQL operation's variables do not coerce to their declared types (missing required variable, unknown input field, or wrong type). | Send variables matching the operation's declarations. The error names the variable and the path inside it. |
| `tooComplex` | A request exceeds a limit on GraphQL document size, tokens, fields, aliases, depth, or root fields, on read/batch/GraphQL cost budget, on `where` terms, on request body size, on expanded references and shared components, or on plan steps preceding required parents. | Ask for less (smaller pages, fewer expansions or conditions), or split the request. Limits are in `Aronia:GraphQL`, `Aronia:Query:CostBudget`, `Aronia:Query:MaxWhereTerms`, `Aronia:Query:MaxRequestBytes`, and `Aronia:Query:MaxExpandedSize`. |
| `unsafeUrl` | A webhook URL is not an absolute `http` or `https` URL, or points to a private, loopback, or link-local address outside development. | Use a public `https` URL, or allow private targets in development (`Aronia:Webhooks:AllowPrivateTargets`). |
| `methodNotAllowed` | The API has the path, but not for the request's method (HTTP 405). | Use a method listed in the `Allow` header. |
| `badConfirmToken` | The confirm token is unknown, expired, or issued for another actor, operation, or input. | Run the operation with `dryRun=true` again and confirm with the token it returns. |
| `modelChanged` | An admin assistant turn names a different model than earlier messages in the same conversation. A conversation keeps its initial model. | Send the model the conversation started with, or start a new conversation with the other model. |
| `conversationTooLong` | The admin assistant's conversation exceeds `Aronia:Assistant:MaxConversationTokens`. | Start a new conversation. |

### `unauthenticated`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `missingToken` | The request has no token. | Send `Authorization: Bearer <token>` (a personal access token, or `aronia login`). |
| `invalidToken` | The token is not known here, or is a Query API token. | Check the token. Read and preview tokens work only on the Query API. |
| `tokenExpired` | The token has expired. | Create a new token (`tokens.create`) or sign in again. |
| `tokenRevoked` | The token was revoked. | Create a new token, or ask whoever revoked it. |
| `restricted` | The entry is live, but only signed-in readers can access it. The request read as an anonymous visitor. | Sign the visitor in, then read with the site's read token and their groups (`Aronia-Visitor-Groups`). `visibility` says which groups are needed. |

### `refused`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `missingPermission` | The actor's grants do not include a permission the operation (or a field it writes) needs. | Ask for a role that grants it. A refusal is final. Do not try to reach the same result another way. |
| `missingScope` | The token's scopes do not cover the operation. | Use a token with the scope. Do not work around the refusal. |
| `environmentPolicy` | The environment's policy does not allow this here (such as a reset in production). | Run it in an environment that allows it, or change the policy. |
| `configuredInCode` | The resource comes from code or configuration, so the API cannot change or delete it. | Change it where it is declared (appsettings, `Aronia:Webhooks:Endpoints`). |
| `signatureRequired` | An image transform outside the transform policy needs a valid signature. | Use a preset or the policy's widths, formats, and qualities, or [sign the URL](/docs/how-to/signed-image-urls) on the server. |
| `destructiveNotAllowed` | The change removes data, and this environment does not allow that as requested. | Keep the data (retire instead of removing), or apply with `allowDestructive` and a confirm token. |
| `ownUser` | An administrator cannot disable or delete their own user, or remove `roles.manage` from themselves (nobody could undo it). | Ask another administrator. |
| `lastRoleManager` | The change (new roles, disabling, or deleting) would remove `roles.manage` from the last active user who can grant roles. No other signed-in user holds it via stored roles, and no configuration grant gives it to an active user. | Give another signed-in person a role with `roles.manage` first, or grant one in configuration (`Aronia:Access:Grants`). |
| `approvalRequired` | This environment's policy requires a person's approval before publishing or scheduling a changeset (bound to its content hash), or before applying destructive schema steps (bound to the plan hash). | Request a review (`changesets.requestReview`) and have a person approve it on the approval page. Do not look for another way to publish. |
| `personRequired` | Only a person can perform this action. Approving and changing passkeys require a first-party session on the host's pages rather than an API token (personal, OAuth, service, or agent). An agent cannot change its user's preferences. | Open the approval page in a browser (`aronia cs approve` opens it) and approve there. Set preferences directly. |
| `providerSignInRequired` | The permission comes from a role mapped from an identity provider's groups, and the person's last sign-in through the provider is older than `Aronia:Identity:MappedRolesMaxAge`. `provider` names it. | Sign in through the provider again on the host's sign-in page. The same connection or token works again immediately. |
| `syncPushNotAccepted` | The target environment does not list the sender in `Aronia:Sync:PushFrom`. | Add the sender's name to `Aronia:Sync:PushFrom` on the target and restart it. |
| `stepUpRequired` | Privileged session actions (approving, changing passkeys, inviting, recovering, enabling or deleting a person, changing roles, running a destructive job, or minting a token or client secret) require a recent step-up via a passkey with user verification or the identity provider's multi-factor sign-in. | Confirm it is you on the step-up page (the problem's `stepUp` link), then try again. |
| `authorCannotApprove` | Four-eyes approval is on. Anyone who wrote to the changeset (directly or through an agent) cannot approve it. | Ask a colleague who did not write to it to approve. |
| `adHocDocumentsOff` | Ad-hoc GraphQL documents are accepted in development. Elsewhere they require a read or preview token on a site that enables them. Otherwise, use trusted documents. | Send a read token for a site with `Aronia:GraphQL:Sites:{site}:AdHoc` on, or use the REST endpoints. |
| `introspectionOff` | GraphQL introspection is only enabled in development. | Read the committed `aronia.graphql` next to `aronia.schema.json` (or `GET /api/query/v1/graphql/schema`). |
| `lastSignInMethod` | Removing the passkey would leave the user with no other passkey, password, or identity provider to sign in. | Add another passkey first, or pass `allowLastSignInMethod` and sign in again through a recovery link (sent by email where configured, from an administrator, or with the host's `recovery-link` command). |
| `serviceClient` | A service client acting with its own access token cannot create tokens or clients, because they would outlive its secret rotation and deletion. | Sign in as a person, or use a service token. |
| `userRequired` | Preferences belong to a stored user. A service token or client, Aronia itself, or an identity without a user (the local developer before signing in on the host's pages) has none. | Set preferences as a person signed in to the host. For the local developer, sign in on the host's pages once. |
| `draftLeased` | Someone else holds the edit lease on the part or a field claim on a modified field, and `Aronia:Leases:Blocking` is enabled so only the holder can write. | Wait until they finish (a lease or claim lapses two minutes after its last renewal), or take it over with `drafts.lease` (with `field` for a field claim) and `takeOver: true`. |
| `liveOff` | Presence and the live stream are turned off on this host (`Aronia:Live:Enabled`). | Turn them on in the host's configuration. Field claims keep working without them. |
| `outsideChangeset` | The admin assistant writes only in its conversation's changeset, and the tool would have written elsewhere or published. | Make the change in the conversation's changeset. A person makes other changes and publishes. |
| `restricted` | The entry is live, but its visibility does not admit the reader (the read token's groups, narrowed to the visitor's). | Show the visitor that the page is restricted (`visibility` says who can read it). Read with a token or visitor groups that match. |
| `localIdentityNotAllowed` | The local developer identity is issued only by a development environment, over loopback. | Use a personal access token, or sign in. |
| `sessionRequired` | The admin assistant accepts only a token bound to a person's session on the host's own pages. Personal access tokens, outside OAuth tokens, and service tokens cannot spend the host's model budget. | Use the assistant in the admin, or bring your own assistant through the MCP server. |
| `agentNotAllowed` | Only people and the site's own code may run the operation. Agent tokens and the admin assistant are refused. | Run it as a person, or through the site's own code. |

### `not_found`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `entry` | No entry has the ID, or the actor cannot read it. | Check the ID. Content the actor cannot read also returns `not_found`. |
| `version` | The entry has no such version. | List the entry's versions, or read the entry without `@version`. |
| `route` | No route matches the path. | Check the site, the locale prefix, and the path. |
| `site` | No site has the ID. | Use a site ID from the schema. |
| `operation` | No operation has the name. | See `GET /operations` for the catalog. |
| `endpoint` | The Authoring or Query API has no endpoint at the path. | Check the path against the API's OpenAPI document (`GET openapi.json` under its base path). |
| `changeset` | No changeset has the ID, or the caller's grant does not read any of its sites. | List changesets with `changesets.list`. |
| `gone` | The path was published before, but what was there is no longer live. | Remove links to it, or publish the entry again. |
| `singleton` | The site has no singleton of the type (and key) yet. | Create it with `entries.create`. |
| `run` | No run has the ID, or it belongs to another actor. | Use the run ID the long-running operation returned. |
| `token` | No token has the ID, or it belongs to another actor. | List tokens with `tokens.list`. |
| `migration` | No content migration with the ID is registered in the host. | Register it with `AddContentMigration`, or check the ID. |
| `component` | The entry has no component with the key in that field. | Read the entry and use a key it returns. |
| `job` | The host declares no job with the name. | List the jobs with `jobs.list` (`aronia jobs ls`). |
| `jobRun` | There is no job run with the ID (finished runs are kept 30 days). | List a job's runs with `jobs.get`. |
| `webhook` | There is no webhook with the ID. | List the webhooks with `webhooks.list`. |
| `handler` | No event handler of the name is declared here, and none has a cursor. | List the event handlers with `handlers.list` (`aronia handlers ls`). |
| `handlerFailure` | The event handler has no parked event (or failing one) with the ID. | List its parked events with `handlers.failures` (`aronia handlers failures`). |
| `finding` | No active finding with that ID exists for the site. | List current findings with `statistics.findings`. Findings clear automatically once resolved. |
| `submission` | No form submission has that ID, the submission has expired, or the actor's grant for `forms.readSubmissions` does not cover its site or form. | List a form's submissions with `forms.listSubmissions`. Submissions outside your grant return the same error as missing ones. |
| `delivery` | There is no webhook delivery with the ID (deliveries are kept 30 days). | List a webhook's deliveries with `webhooks.deliveries`. |
| `blob` | No uploaded file has the SHA-256. | Upload the file first (`POST /uploads`, `aronia upload`). |
| `asset` | The asset is not published, has no file, or its file changed since the URL was made. | Read the asset again for its current URL, and publish it to serve it. |
| `draft` | The entry has no draft in that layer, so there is nothing to checkpoint. | Change the entry first, or name the changeset that holds its draft. |
| `user` | There is no user with the ID. | List the users with `users.list` (`aronia users ls`). |
| `passkey` | The user has no passkey with that ID. | List passkeys with `passkeys.list` (the account page). |
| `connection` | There is no connection with the ID, or it belongs to another user. | List connections with `connections.list` (`aronia connections ls`). |
| `client` | There is no registered OAuth client with the ID. | List the registered clients with `clients.list` (`aronia clients ls`). |
| `syncSource` | No sync source of the name is configured. | Add it under `Aronia:Sync:Sources:{name}` (`Url` and `Token`, a read-only token of the source) on this environment's host. |
| `trustedDocument` | No trusted GraphQL document is registered with the ID (the SHA-256 of its text). | Register the front end's documents (`aronia graphql register`, `graphql.registerDocuments`) before deploying it. |
| `host` | No site served here is configured for the URL's host. | Use the host of a site's origin or one of its aliases (`Aronia:Sites:{site}:Origin`, `:Aliases`), or resolve by path with `/sites/{site}/resolve`. |

### `conflict`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `revisionMismatch` | The draft or changeset moved on since the revision or version sent, or the revision was read in another view. | Read the entry again from the write target (the same changeset, or without a changeset for the shared draft) and retry with that revision (`sys.revision` or the ETag). |
| `fieldConflict` | A field the patch changes was changed since the base revision. | `fields[]` has both values. Merge them and patch again with the revision read from the write target (the same changeset, or the shared draft). |
| `routeTaken` | Another live page has the route. | Choose another slug or parent. |
| `noRoomBetween` | No sort key fits between the two neighbors' keys because they are equal or adjacent (such as `b` and `b0`). | Move one of the neighbors so it gets a new key, then try again. |
| `entryExists` | An entry with the ID exists already. | Update it instead, or use another key. |
| `entryInAnotherChangeset` | The entry exists only in another changeset that is not finished, so the plan cannot create or update it in its own. | Publish or abandon the changeset named in `changeset`, then apply the plan again. Unschedule a scheduled changeset first, and note that abandoning removes entries created in it. An open changeset can also take the plan via `changeset.id`. |
| `concurrentChange` | A concurrent change got there first, the same idempotency key or confirm token is still claimed, or an external operation failed after it may have acted outside Aronia. | Read the current state and retry. If an external operation may have already acted outside Aronia, check there (for example, at a webhook receiver) before running a new dry run or retrying with a new key. |
| `variantExists` | The entry already has a variant in the locale. | Update that variant instead. |
| `changesetNotOpen` | The changeset is scheduled, published, failed, or abandoned, so it takes no writes. For a write, the problem's `changeset` extension carries its ID. | Unschedule it, or write into another changeset. |
| `contentChanged` | The changeset's content changed since the content hash sent. | Review the changeset again (`changesets.diff`) and send its new `contentHash`. |
| `singletonExists` | The site already has the singleton. | Update the existing singleton. |
| `idempotencyKeyReused` | The `Idempotency-Key` was used for a different request in the last 24 hours. | Use a new key for a new request. Reuse a key only to retry the same request. |
| `approvalStale` | The confirmed dry run, approved changeset, or approved schema plan has changed since approval. Any edit after approval drops it. | Run the dry run again and confirm with its new token. For an approval, request a new review and have it approved again. |
| `runFinished` | The run has finished, so it cannot be canceled. | Read the run's result instead. |
| `schemaMismatch` | The sync source runs a different schema than this environment. Sync moves content, not schema. | Deploy the same content model to both environments (apply the schema plan on the older one), then sync again. |
| `syncSourceChanged` | The sync source is a different environment or database than the one the stored cursor was read from (it was restored or replaced). | Pull again with `reset: true` (`aronia sync pull --reset`) to read the change feed from the start. The three-way check still protects this environment's changes. |
| `handlerDeclared` | The event handler is declared by this host, so its cursor and parked events stay. | Remove the handler from the host's code and deploy first, then forget it. |
| `handlerNotBlocked` | The event handler is not waiting on a failing event, so there is nothing to skip. | Check its state with `handlers.list`. Replay parked events with `handlers.replay`. |
| `changesetNotPublished` | The changeset is not published, so it has no versions for a version overlay. | Preview an open changeset with `changesets` (and `shared`), or name a published one. |
| `previewOutdated` | The preview token reads a version overlay built for a model that is no longer applied. | Create a new preview token with the same `versions` to rebuild the overlay for the applied model. |
| `syncChangesetWaiting` | Another sync changeset is waiting here, with entries in sites the caller does not read, so this sync cannot continue or finish. | Someone with read access to those sites must publish, abandon, or sync it before you sync again. |
| `tooManyRuns` | You have as many unfinished runs as one actor can have at once (`Aronia:Plans:MaxUnfinishedRuns`). | Wait until one ends (`runs.list`) or cancel one (`runs.cancel`), then start this one. |
| `userExists` | The address belongs to a user who has already signed in, or to a disabled user. | Change their roles with `users.setRoles`, or enable them with `users.enable`. A user who lost their passkey can recover it by email. |
| `turnRunning` | The admin assistant is already answering this user in another request or tab. Only one turn runs at a time. | Wait until it ends or stop it, then send again. A turn whose host died stops counting after half a minute. |

### `validation`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `fieldInvalid` | A field value breaks the field's rules. | `errors[]` names the field and the rule. |
| `requiredMissing` | A required field has no value, and publishing needs one. | Set the field, then publish. |
| `notAllowedChild` | The parent does not take children of this type. | Choose a parent whose type allows it. |
| `parentNotLive` | The page's parent is not live in the locale. | Publish the parent first, or in the same changeset. |
| `invariantNotPublished` | A variant cannot go live before the entry's invariant part is published. | Publish the invariant part first, or with it. |
| `requiredRefNotLive` | A required reference points to an entry that will not be live. | Publish the referenced entry first, or with it. |
| `targetLanguageMissing` | A reference marked `[RequiresTargetLanguage]` points to an entry without a variant in a language being published. | Add that language to the target (`entries.addLocale`), or publish the referrer without that language. |
| `checkFailed` | A publish check (`IValidator<T>`) of the content type reported a problem. | `errors[]` names each field and includes the check's `title` in English and Norwegian. Follow its detail and hint. |
| `referenced` | Published content requires the entry, so it cannot be unpublished or deleted. | Remove the references first (`entries.whereUsed` lists them). |
| `liveChildren` | A page with live children cannot stop being live in their locale. | Unpublish or move the children first. |
| `draftedChildren` | Pages created in the changeset are drafted under the page being removed from it. | Remove those pages from the changeset first, or move them elsewhere. |
| `createdInChangeset` | An entry being moved out of the changeset references, or sits under, entries that exist only in that changeset. | Move the entries listed in `entries` out first using `changesets.removeEntry` with `move`. |
| `visibilityLeftOut` | The entry has narrower visibility in the changeset, which cannot be moved into the shared draft. | Set the visibility outside the changeset first with `entries.setVisibility`, then move the entry out. |
| `notUnique` | Another live entry of the type has the value (`[Unique]`). | Choose another value. |
| `breaksScheduled` | The change would make a scheduled changeset fail when it comes due. | Unschedule that changeset (the fix does), or change it. A scheduled changeset whose sites the caller cannot read is named only by its due time and the kind of failure. |
| `entryDeleted` | The entry is deleted, so its drafts cannot be published. | Restore it first. |
| `referenceRestricted` | A required reference points to an entry fewer readers can read than the referrer, so some would get `null` where the type promises a value. | Make the referenced entry at least as visible as the referrer, narrow the referrer, or make the reference optional. |
| `publishUntilConflict` | The change creates conflicting end times because an entry that stays published longer requires an entry that ends sooner. | Adjust the end times so required entries stay live as long as needed, or remove the reference. |
| `publishUntilPassed` | The entry's end time has already passed, so it would not stay published. | Publish with a later `publishUntil`, or cancel the end time first with `entries.setPublishUntil`. |
| `crossSite` | A reference crosses sites in a way the model does not allow. | Create the entry in the referenced entry's site (set `site`), or reference an entry of the same site or a shared entry. |
| `mountNotLive` | A collection's route needs its mount page to be live in the locale. | Publish the settings singleton's page reference first. |
| `mountInUse` | The mount would disappear while routes below it are live. | Move or unpublish the pages below it first. |
| `treeCycle` | The move would make a page its own ancestor, either directly or when a changeset's moves combine with the published tree. `pages` lists the pages in the loop. | Move the page under one outside its subtree. For a changeset that cannot publish, move one of the pages out of the loop in the changeset. |
| `redirectLoop` | The redirect would lead back to itself. | Point it at a page, not a redirect chain back to it. |
| `addressReserved` | The address belongs to the CMS, which shares its hostname with the site (`/admin`, `/api`, and the rest), or to the site's front end (`/__aronia`). | Choose another address, or [give the CMS its own hostname](/docs/how-to/cms-hostname). |
| `pathTooLong` | The change would put the page, or one below it, at a path longer than 2,048 bytes. A draft of such a page has no URL. | Give the page, or one above it, a shorter slug, or move it up. |
| `treeTooDeep` | The change would put the page, or one below it, more than 64 levels below its site's root page. | Put the page further up. |
| `singleton` | Singletons cannot be deleted. | Change its fields instead. |

A `treeCycle` problem lists up to 100 pages in `pages`. Each item has `entry`, `type`, and `title`, ordered so each page is a child of the next and the last is a child of the first. `acrossLayers` is `true` when the loop comes from combining a changeset's moves with the published tree. `title` is `null` if the caller cannot read the page's site, and stored problems on a failed changeset or run omit titles.

### `needs_confirmation`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `confirmTokenRequired` | The operation needs the confirm token from its dry run (such as an agent publishing). | Run it with `dryRun=true`, show the result, then repeat it with `confirmToken`. |
| `referencesWillBreak` | The change breaks references. | Review them in the dry run, then confirm with its token. |
| `destructiveSteps` | The schema plan removes data. | Review the steps, then apply with `allowDestructive: true` and, outside `development`, the hash of a plan a person approved (`schema.approve`). Without that approval, the call returns `refused`/`approvalRequired`. An approval for another plan returns `conflict`/`approvalStale`. |

### `unavailable`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `maintenance` | The host is in maintenance. | Retry later. |
| `schemaPending` | The content model's schema has not been applied to this database yet. | Run `schema.apply`, or restart the host so it applies the plan. |
| `schemaAhead` | The database runs a newer schema this host cannot safely run against. | Deploy the newer model. |
| `queryTimeout` | A Query API read ran longer than the statement timeout (`Aronia:Query:StatementTimeout`). | Narrow the query with a smaller `limit`, a more selective `where`, or fewer expansions. |
| `confirmationTimeout` | A person did not answer an MCP confirmation question within the confirm token's 10-minute lifetime. | Ask again, or show the user the dry run and repeat the call with its confirm token. A new dry run issues a new token. |
| `emailUnavailable` | Email cannot be sent because no sender (`Aronia:Email`) is configured, no sign-in pages (`AddIdentity`) exist to link to, or sending failed. | Configure `Aronia:Email` and `Aronia:Identity:Issuer`, then try again. |
| `embeddingsUnavailable` | The embedding provider used by vector search did not respond. | Try again, or search with `mode=fts`. Check the provider in `Aronia:Search:Vector`. |
| `syncSourceUnavailable` | The sync source did not respond, refused the token, or returned something other than its change feed. | Check `Aronia:Sync:Sources:{name}:Url` and `Token` (a token of the source with `content:read`), and confirm the source runs the same Aronia version. |
| `databaseUnavailable` | The database did not respond because it is restarting or the connection was lost. Nothing was written. | Retry after `Retry-After`. The host reconnects automatically. |
| `blobStoreUnavailable` | The blob store did not accept the file (an unwritable folder, or an unreachable bucket or container). Nothing was uploaded. | Upload it again later. Check the host's log for the cause. |
| `restoredDatabase` | The database is a restored copy from another environment on a non-production host, so jobs, webhooks, email, and other outbound work are paused. Production hosts still run outbound work. Event handlers pause per handler (`RunsWhenRestored`). | Check that nothing in it points at the other environment, then run `aronia env adopt` (`environment.adopt`) to adopt it. |
| `runInterrupted` | A run was picked up several times without finishing its next steps because its worker stopped or lost the database each time. Finished steps are kept in its changeset, unpublished. | Check the host's log, then apply the plan again to resume the run. |
| `lockTableFull` | The database had no room for another lock, so the operation was rolled back. | Retry when less is running. If it recurs, raise `max_locks_per_transaction` on Postgres and restart it. |
| `entriesBusy` | Another operation was writing very many entries at once and held every entry's lock for longer than a write waits. Nothing was changed. | Retry after `Retry-After`. Raising `max_locks_per_transaction` on Postgres lets larger operations run alongside other writes. |
| `changesetBusy` | Another operation held the changeset for longer than a write waits (`Aronia:Storage:EntriesWait`). Nothing was changed. | Retry after `Retry-After`. |
| `writeBusy` | Another operation held something else the write needs, such as the publish lock, for longer than a write waits. On SQLite, any other write can do this. Nothing was changed. | Retry after `Retry-After`. |
| `assistantOff` | The admin assistant is off because no model is configured (`Aronia:Assistant:Models`), the database was restored on a non-production host, or this is a site-only host. | Configure a model or adopt the database (`aronia env adopt`). Run `aronia doctor` to see why it is off. |

### `rate_limited`

| Reason | Meaning | What to do |
| --- | --- | --- |
| `tooManySessions` | The person has as many MCP sessions as allowed (`Aronia:Mcp:MaxSessionsPerPerson`), each with a request running. | Close an unused assistant, then connect again. |
| `tooManyStreams` | Too many preview or live streams are open for the token, for the person or on the replica (`Aronia:Query:PreviewStreamsPerToken`, `Aronia:Query:PreviewStreamsPerPerson`, `Aronia:Query:PreviewStreams`, `Aronia:Live:StreamsPerToken`, `Aronia:Live:StreamsPerPerson`, `Aronia:Live:Streams`). | Close another preview or admin tab, or wait for a stream to end. |
| `tooManyEmails` | Too many emails went to the address in the last hour. | Wait an hour, or check the address. |
| `tooManyBytes` | The caller's requests in flight hold more bytes of JSON than `Aronia:RateLimits:BodyBytesPerActor`. | Wait for the other requests to finish (`Retry-After`), and send large requests one after another. |
| `tooManyRequests` | Too many requests from the actor, the client, or the network in the rate limit's window. | Wait for `Retry-After` (`RateLimit` shows what is left), then send fewer requests. |
| `budgetSpent` | The person has spent their daily admin assistant budget (`Aronia:Assistant:DailyBudget`, in weighted tokens per UTC day). | Wait for the next UTC day, or ask an administrator to raise the budget. |

## CLI output contract and exit codes

When stdout is not a terminal, or when you pass `--json`, every CLI command returns a single JSON object with `ok`, `data`, and `meta`. On failure, it also includes `error` with `code`, `reason`, `message`, `hint`, and an optional machine-executable `fix`. Redirected stdout and stderr use UTF-8 without a byte order mark, and redirected stdin is read as UTF-8. An interactive terminal keeps its own encoding.

| Exit code | Problem `code` | Meaning |
| --- | --- | --- |
| `0` | — | Success. |
| `1` | `usage`, `internal` | Invalid arguments, unknown field or type, or unexpected error. |
| `2` | `not_found` | Entry, route, changeset, or resource not found (or not visible to this actor). |
| `3` | `refused` | Policy or permission refusal. This is final for the actor. Report `reason` and `hint` instead of retrying or working around it. |
| `4` | `unavailable`, `rate_limited` | Temporary outage, `schemaPending`, or rate limit hit. |
| `5` | `conflict`, `validation` | Field conflict, stale revision, validation error, or `doctor`/`codegen --check` failure. |
| `6` | `needs_confirmation` | Publishing or destructive command requires dry-run confirmation (`--confirm <token>`). |
| `8` | `unauthenticated` | Missing, expired, or revoked token. Sign in with `dotnet aronia login`. |
| `130` | `cancelled` | Interrupted (`Ctrl+C`). |

When a plan references local files, `dotnet aronia apply` uploads them before applying the plan. If the host refuses any upload (`badUpload`, `uploadTooLarge`, or `imageTooLarge`), the CLI still attempts the remaining files before exiting with code `1` and a single `usage` error. That error uses the first refusal's `reason` and lists up to ten refused file paths relative to the plan folder. `details.files` lists every refused file with its `path`, `reason`, and `message`.

Files that uploaded stay on the host, so fixing the refused files and running `apply` again uploads only what is missing. Other plan errors still fail immediately.

In a piped, JSON, or agent run whose dry run issues a confirm token, publishing and destructive commands exit with code `6` instead of running immediately. The response includes the dry-run result and a `fix` command with `--confirm <token>`. A dry run issuing no token runs the command instead. An interactive human is prompted instead of getting exit code `6`. An agent shows the dry run to the user and passes `--confirm` only after they agree.

### Scripting confirmed commands

In text mode, the confirm token appears only on stderr, either in the `fix:` line of a `needs_confirmation` problem or in the `--dry-run` note (`dry run: nothing was kept. Confirm with --confirm <token>`).

A script should request the dry run in JSON instead. Read `meta.confirmToken` from the JSON response, or `error.details.confirmToken` on a `needs_confirmation` error, then repeat the command with `--confirm`. Each token is single-use and expires after 10 minutes:

```sh
token=$(dotnet aronia cs publish "$changeset" --dry-run --json | jq -r '.meta.confirmToken')
dotnet aronia cs publish "$changeset" --confirm "$token"
```

Source: https://getaronia.com/docs/ref/problems
