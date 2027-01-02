# Permissions and scopes

Every permission and the operations it gates, the built-in roles, custom roles and grants, grant limits, and the OAuth scopes tokens carry.

> **At a glance**
>
> Every operation checks the intersection of the user's grants, the token's OAuth scopes, and environment policy (`grants ∩ scopes ∩ policy`). A user without grants has no permissions regardless of token scopes, and refusals are audited as `operation.refused` (rate-limited: the same refusal is recorded once a minute, with per-actor and global caps).
>
> - `content.backdate`, `sync.readPersonalData`, and `forms.readSubmissions` are [explicit permissions](/docs/ref/permissions#explicit-permissions) excluded even from `*` and the `admin` role; grant them directly in a [custom role](/docs/ref/permissions#custom-roles).
> - [Grant limits](/docs/ref/permissions#grant-limits) on one grant combine with `AND` and separate grants combine with `OR`, but a limited grant only confers content permissions (never admin permissions) and a site-limited grant cannot edit shared entries.
> - Among OAuth [scopes](/docs/ref/permissions#scopes), only `admin` covers `changesets.approve` and platform permissions (`users.manage`, `tokens.manage`, `webhooks.manage`), and unknown permission names in a custom role are treated as [field permissions](/docs/ref/permissions#field-permissions).
> - No one can grant more than they hold (granting a role excepts `assistant.use` and `statistics.read`), and [agents](/docs/ref/permissions#agents) or API tokens alone can never approve changesets or schema plans, which require a person in a browser session with a recent step-up.

This page lists every permission Aronia checks and the operations it gates, the built-in roles, how to define roles and grants in configuration, the limits a grant can have, the OAuth 2.1 clients and token types, and the OAuth scopes a token includes. For how identity, approvals, and the audit trail fit around them, read [Identity, access, and security](/docs/topics/security) first.

Every operation runs through one executor, whatever surface calls it: the admin, the Authoring API, the [CLI](/docs/ref/cli), MCP, or an [event handler](/docs/topics/event-handlers). Before the handler runs, the executor checks the token's scopes, then the actor's permissions:

```text
effective rights = grants(user) ∩ scopes(token) ∩ policy(client kind, environment)
```

A user with no grants has no permissions, regardless of a token's scopes. A refusal is the problem `refused` with the reason `missingScope`, `missingPermission`, or `providerSignInRequired` (a permission from an identity provider whose last sign-in is too old), and it is recorded in the event log as `operation.refused`.

## Permissions

Every operation needs the permission its scope implies (`content:write` implies `content.write`, for example), plus any it declares, plus any its input implies. Operations under the `admin` scope imply no default permission and declare one, except `events.types`, which needs only the `admin` scope because event names, labels and retention classes are public documentation.

| Permission | What it gates |
| --- | --- |
| `content.read` | Reading drafts, versions, and history through the Authoring API: `entries.get`, `entries.singleton`, `entries.getVersion`, `entries.find`, `entries.search`, `entries.versions`, `entries.diff`, `entries.validate`, `entries.whereUsed`, `entries.events`, `sites.list`, `sites.tree`, `changesets.get`, `changesets.list`, `changesets.diff`, `changesets.validate`, `changesets.compare`, `plans.check`, `schema.get`, `schema.plan`, `sync.changes`, `sync.sources`, `uploads.get`, `uploads.file`, `uploads.link`, `redirects.list`, `redirects.check`. Also `preview.createToken`, their own resources (tokens, connections, passkeys, runs, preferences), `access.mine`, `roles.list`, and `system.status`. |
| `content.write` | Creating entries and writing drafts: `entries.create`, `entries.update`, `entries.addLocale`, `entries.alignList`, `entries.duplicate`, `entries.replacePart`, `entries.restoreVersion`, `entries.approvers`, all `drafts.*` operations except `drafts.list` (which needs `content.read`), `components.extract` and `components.inline`, creating and editing changesets (`changesets.create`, `update`, `addEntry`, `removeEntry`, `requestReview`, `abandon`), `plans.apply`, `migrations.run`, `sync.push`, and `sync.fetchFiles`. A [field permission](/docs/ref/permissions#field-permissions) narrows it. |
| `content.publish` | `entries.publish`, `entries.unpublish`, `entries.setPublishUntil`, `entries.move`, `changesets.publish`, `changesets.schedule`, and `changesets.unschedule`. Also `changesets.updateScheduled` and `sync.pull`, which need `content.write` too. A plan or content migration with `publish: true` needs it too. |
| `content.delete` | `entries.delete` and `entries.restore`. Publishing a changeset that deletes an entry needs it too. |
| `content.visibility` | Changing who can read an entry: `entries.setVisibility`, `visibility` on `entries.create` (anything but `public`), a plan's or a sync's visibility change, and any move or publish that makes pages more public. See [Members-only content](/docs/topics/visibility). |
| `content.backdate` | Creating an entry with its original publish time (`publishedAt` on `entries.create` and on a plan's `create` step). An [explicit permission](/docs/ref/permissions#explicit-permissions). |
| `changesets.approve` | `changesets.approve` and `changesets.reject`, with `content.publish`. Approving also requires a person in a browser session with a recent step-up. |
| `assets.upload` | `uploads.create`. |
| `assistant.use` | Using the [admin assistant](/docs/editor-guide/assistant), which spends the host's model budget. It grants no other permissions, so the assistant can change only what the user can. |
| `statistics.read` | Reading a site's [statistics](/docs/topics/statistics): all `statistics.*` operations except `statistics.dismiss`, paired with `content.read`. `statistics.dismiss` also needs `content.read` and `content.write` (in addition to `statistics.read`). |
| [`schema.apply`](/docs/how-to/apply-a-schema-change) | `schema.apply` and `schema.approve`. |
| `users.manage` | `users.list`, `users.get`, `users.invite`, `users.recover`, `users.revokeInvitation`, `users.disable`, `users.enable`, and `users.delete`. Recovering, disabling, enabling, or deleting a user, or revoking their invitation, also needs every permission that user holds (except `assistant.use` and `statistics.read`, which never block acting on a user). |
| `roles.manage` | `users.setRoles`, and `users.invite` with roles or grants. Giving or taking away a role also needs every permission the role grants (except `assistant.use` and `statistics.read`, which give no rights over content or people). |
| `settings.manage` | `environment.adopt` (`aronia env adopt`), and with `content.delete`, `system.reset` (`aronia reset`). |
| `webhooks.manage` | The `webhooks.*` operations. |
| `jobs.run` | `jobs.list`, `jobs.get`, `jobs.getRun`, and `jobs.run`. |
| `handlers.manage` | `handlers.list`, `handlers.failures`, `handlers.replay`, `handlers.skip`, and `handlers.forget`. |
| `tokens.manage` | The `clients.*` operations (service clients), creating service and read tokens, listing other users' tokens and connections (`--all`), and revoking other users' tokens and connections. |
| `audit.read` | Other users' runs (`runs.list` with `all`, `runs.get`), all events of an entry in `entries.events`, and `events.list` (`GET /events`, `aronia events`, admin **System → Events**), which reads the whole log. Site-limited actors see only visible changesets' events and their sites' entries (shared entries included), plus platform events naming neither. `runs.cancel` cancels only the actor's own runs. |
| `graphql.register` | `graphql.registerDocuments` and `graphql.listDocuments`: what a front end's deploy pipeline needs to register trusted documents. |
| `sync.readPersonalData` | Reading `[PersonalData]` values unscrubbed from `sync.changes` where `Aronia:Sync:RequireScrub` is off. An [explicit permission](/docs/ref/permissions#explicit-permissions). |
| `forms.readSubmissions` | Reading a form's submissions and recipients through the forms package's operations, covered by `forms:read`. An [explicit permission](/docs/ref/permissions#explicit-permissions). |

The operation catalog (`GET /operations` on the Authoring API) lists each operation's scope and permissions; `aronia ops <name>` describes one.

### Explicit permissions

`content.backdate`, `sync.readPersonalData`, and `forms.readSubmissions` are explicit permissions. Backdating makes content look older than it is, and unscrubbed personal data should not leave production by accident, so all three must be granted intentionally in a [custom role](/docs/ref/permissions#custom-roles) for the import or sync that needs them.

> **Note: Explicit permissions are not covered by \***
>
> Wildcard `*` does not include explicit permissions, so not even the `admin` role has them. No built-in role includes them either; a role gets them only when named directly.

The local developer, the identity a development host signs you in as over loopback, holds every permission, including the explicit ones.

### Field permissions

A field with `[RequiresPermission<T>]` changes only for an actor with the permission `T`, where `T` is a type that implements `IPermission`. The permission's name is the type's name:

```csharp
public sealed class SeoPermission : IPermission;

[Page("article")]
public sealed partial record Article : IPage<Article>
{
    [RequiresPermission<SeoPermission>]
    public SeoMeta Seo { get; init; } = new();
}
```

Aronia checks it on every write at any depth, including inside a plain object, a list, or a component. Sending a value back unchanged needs no permission. In a changeset, unchanged means the value the changeset shows. A field permission narrows `content.write`. The `content:write` scope covers it, and `*` includes every field permission. Grant it by naming the permission type in a role (`"SeoPermission"`).

When the protected field sits inside an object, a list item, or a component, someone without the permission can still replace the object around it. What happens to the protected field depends on what they send:

| The write | Without the permission | With the permission |
| --- | --- | --- |
| Leaves the field out | The field keeps its value | The field resets to its default |
| Sends the value the draft or changeset shows | Accepted | Accepted |
| Sends another value, or `null` | Refused with `missingPermission` | The field changes |

List items and components are matched by key, so include the keys when writing. A new item receives the field's default. Removing an item, replacing a component with a different type under the same key, or omitting a whole list from an object removes the protected values inside it and requires no permission. Undoing a removal requires the permission because it writes the value back.

The first write to an unpublished entry in a [changeset](/docs/topics/changesets) copies the shared draft into it. An omitted protected field then receives the shared draft's value (or its default if the shared draft has none). Any field you send is compared against what the changeset shows, so sending the shared draft's value is refused if the changeset shows a different value. Setting the whole object to `null` is also refused if the changeset shows a protected value inside it.

These rules apply to fields nested inside a value. A patch leaves unnamed top-level entry fields unchanged, whereas `entries.replacePart` [resets omitted top-level fields](/docs/ref/authoring-api).

## Built-in roles

| Role | Permissions |
| --- | --- |
| `admin` | `*`: every permission except the explicit ones (`content.backdate`, `sync.readPersonalData`, `forms.readSubmissions`) |
| `editor` | `content.read`, `content.write`, `content.publish`, `content.delete`, `content.visibility`, `changesets.approve`, `assets.upload`, `assistant.use`, `statistics.read` |
| `author` | `content.read`, `content.write`, `assets.upload`, `assistant.use`, `statistics.read` |
| `viewer` | `content.read`, `statistics.read` |

An `editor` has no field permissions, so it can't change a field with `[RequiresPermission]`. `aronia roles` lists the roles a host has, with their permissions.

## Custom roles

Roles are defined in configuration only, under `Aronia:Access:Roles`, so they deploy with the code and are the same in every environment. Each key is a role name and its value is a list of permissions:

```json
{
  "Aronia": {
    "Access": {
      "Roles": {
        "seoEditor": [ "content.read", "content.write", "SeoPermission" ],
        "importer": [ "content.read", "content.write", "content.publish", "content.backdate" ],
        "frontEndDeploy": [ "graphql.register" ]
      }
    }
  }
}
```

A role with the same name as a built-in role replaces it. Any other name is read as a field permission, so a misspelled permission grants nothing. Verify configured roles with `aronia roles`.

## Grants

A grant gives a user a role. Grants come from three sources and add up:

| Source | How it is set |
| --- | --- |
| Configuration | Under `Aronia:Access:Grants:{name}`. Use this for initial administrators and for the site's own code: an event handler or job acts as `system:{name}` and holds what a grant to that ID gives, plus `content.read`. |
| Assigned grants | Set in the admin under People, or with `aronia users invite --role` and `aronia users set-roles`. |
| Provider grants | From an OIDC provider's `RoleMappings`, replaced on each sign-in. |

To give one person a role with limits, follow [Limit an editor to part of the site](/docs/how-to/limit-an-editor).

| Key | What it is |
| --- | --- |
| `Aronia:Access:Grants:{name}:User` | The user: an email address (matched in lowercase) or an identity provider's subject. Omit it to use `{name}`. |
| `Aronia:Access:Grants:{name}:Roles` | The roles granted. A grant without roles stops the host at startup. |

A plain name for the grant keeps every key valid as an environment variable:

```sh
Aronia__Access__Grants__ops__User=ops@example.com
Aronia__Access__Grants__ops__Roles__0=admin
```

Two grants of the same user with the same limits stop the host at startup: merge them. Grants with different limits are allowed.

No one can give more than they hold. Granting a role needs `roles.manage` and every permission the role grants (except `assistant.use`, which adds no other permissions, and `statistics.read`, which exposes only aggregate totals). Issuing a service token or client needs every permission of its roles, everywhere, except `statistics.read`. Disabling, recovering, or deleting a user, or revoking another user's token or connection, needs every permission that user holds (except `assistant.use` and `statistics.read`, which never block acting on a user). Neither `users.setRoles`, `users.disable`, nor `users.delete` removes `roles.manage` from the last user who can assign roles, except on a development host.

## Grant limits

A grant can be limited to part of the content. Every limit on a single grant applies together (`AND`). Multiple grants for the same user combine (`OR`), and there is no deny rule. For example, a blog author who also manages authors and tags holds two grants: `author` under the blog's page, and `author` for the types `author` and `tag`.

| Limit | Configuration key | `--grant` | What it narrows |
| --- | --- | --- | --- |
| Site | `Aronia:Access:Grants:{name}:Site` | `site=main` | Everything the grant gives, reading included. Entries in other sites return `not_found`. Shared entries stay readable, not writable. Changesets whose entries are all in unreadable sites return `not_found` and are omitted from `changesets.list`. Visible changesets show other sites' entries by ID and type only. Tokens require a readable site. |
| Subtree | `Aronia:Access:Grants:{name}:Subtree` | `subtree=<page id>` | Changes to the page, its descendants, and entries whose routes are anchored under them (a collection mounted there, or a reference anchor in the subtree). Because the page is referenced by ID, the limit stays attached when the page is moved or renamed. |
| Types | `Aronia:Access:Grants:{name}:Types` | `types=article|tag` | Changes to entries of these content types. Entries without a route (such as authors, tags, and settings) are never in a subtree, so use a types limit to cover them. It covers asset types too. |
| Locales | `Aronia:Access:Grants:{name}:Locales` | `locales=en|nb` | Changes to these locales' variants. A locale limit never covers the invariant part: shared fields, the entry's place, deleting, or moving it. |
| Own entries | `Aronia:Access:Grants:{name}:OwnOnly` | `own` | Changes to entries the holder created. |

The subtree, types, locales, and own-entries limits narrow what the grant lets its holder change: writing drafts, saving a version of one, creating, moving, deleting, setting visibility, publishing, and approving. Reading stays across the site, so a user limited to the blog still sees the rest of the tree, read-only in the admin, and can pick references outside it. An empty `Types` or `Locales` list would give nothing, so it stops the host at startup. `users.invite` and `users.setRoles` refuse unknown properties and an empty `site` in `grants` for the same reason.

> **Warning: A mistyped grant limit stops the host**
>
> The host also refuses to start if a grant has an unknown setting (`Own` instead of `OwnOnly`), a list written as a single value (`Types` instead of `Types:0`), or an empty limit (`Site` set from an empty environment variable). This prevents a mistyped limit from silently granting an unrestricted role.

In configuration, the limits sit alongside `Roles`:

```json
{
  "Aronia": {
    "Access": {
      "Grants": {
        "kari": {
          "User": "kari@example.com",
          "Roles": [ "editor" ],
          "Site": "main",
          "Locales": [ "nb" ]
        }
      }
    }
  }
}
```

On the command line, `aronia users invite` and `aronia users set-roles` take `--grant`, which you can repeat. The value is the role first, then the limits, separated by commas. Separate the values of a list with `|`, and quote the whole value so the shell doesn't read the `|`:

```sh
dotnet aronia users set-roles kari@example.com --grant "editor,site=main,locales=nb"
dotnet aronia users set-roles ola@example.com author --grant "editor,subtree=0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"
```

The roles named as arguments hold everywhere, each `--grant` only within its limits, and together they replace the user's assigned grants. Roles from configuration and identity providers stay.

### Rules for limited grants

Shared entries (entries with no site, such as authors, tags, or shared components used across sites) are outside every site limit for changes, regardless of which site refers to them. Only a grant without a site limit can change them, such as `editor,types=author|tag`. `entries.get` reports this in `sys.rights` for a site-limited actor, and the admin opens the entry read-only.

#### Changesets and site limits

A changeset whose entries are all in sites a grant cannot read behaves as an unknown ID: operations naming it return `not_found`/`changeset`, and `changesets.list` omits it before paging. A changeset stays visible when it has no entries, holds an entry in a readable site, holds a shared entry, or when the actor owns or wrote to it. Published and abandoned changesets keep the sites they had when they ended, which populate `sites` and the `site` filter.

`events.list` filters out events for unseen changesets and entries outside the reader's sites before paging. Because `audit.read` is a platform permission, events naming neither a changeset nor an entry remain visible. Querying an unknown or unseen ID returns an empty page rather than `404`.

- `changesets.update` requires the changeset's owner or a grant with `content.write` in one of its sites. A non-owner needs a grant without a site limit to rename a changeset holding only shared entries; an empty changeset needs only the operation's permission. While a changeset accepts writes, `changesets.get` includes `mayRename` for an actor with any limited grant (not only a site limit).
- `changesets.approve` requires read access to every site the changeset touches. Without it, the operation refuses with `missingPermission` before recording anything.
- Entry history omits checkpoints and events from unseen changesets, and requesting an unseen checkpoint directly returns an unknown version error.
- `sync.sources` omits an unseen pending changeset. `sync.pull`, `sync.push`, and finishing refuse a waiting unseen changeset with `conflict`/`syncChangesetWaiting`, and settle an ended one as bookkeeping before continuing.
- `migrations.run` omits an unseen changeset from its already-applied response.

#### Stored run results

Stored run results omit unseen changesets. When a run's own changeset is unseen, its result keeps counts, booleans, codes, and step outcomes without entry IDs, keys, types, or titles, and any problem keeps only code, reason, title, and cause. A stored problem about another unseen changeset (on a run or a failed changeset) is reduced the same way.

#### Other limit rules

A limited grant provides content permissions only: `content.*`, `changesets.approve`, `assets.upload`, `assistant.use`, `statistics.read`, `forms.readSubmissions` (when named directly in the role; not via a limited `*`/`admin` grant, since it is explicit), and field permissions. Even when the role is `admin`, a limited grant never grants `schema.apply`, `users.manage`, `roles.manage`, `settings.manage`, `webhooks.manage`, `jobs.run`, `handlers.manage`, `tokens.manage`, `audit.read`, `graphql.register`, or `sync.readPersonalData`.

Where a page sits depends on the layer being written. Writing to the shared draft checks the page's drafted location, writing to a changeset checks its location in that changeset, and publishing checks each entry's location after the publish. Use `aronia tree` to inspect the tree for a layer.

`statistics.read` is the one reading permission these limits narrow. A limited grant shows the statistics of the entries it covers. Numbers about the whole site (searches, missing pages, sources, and totals) need the permission without limits, or limited to that site alone.

Moving a page, creating one under a parent, or changing a reference that anchors a route requires permission both where the entry is and where it goes.

Publishing, scheduling, approving, or rejecting a changeset requires permission for every entry in it, so a reviewer cannot approve changes outside their scope. An approver must also be able to read every site the changeset's entries belong to. Someone limited to other sites cannot see or approve the changeset. A refusal lists up to 20 disallowed entries in `errors`.

Granting a role requires `roles.manage`, every permission the role grants, and an existing grant with those permissions and limits no narrower than the new grant. A grant limited to own entries (`own`) covers no other grant, so it cannot be delegated.

## OAuth 2.1 and tokens

Aronia embeds its own OAuth 2.1 authorization server for first-party and agent clients:

| Client | Authentication flow |
| --- | --- |
| Admin UI and approval pages | Server session cookie (`aronia_session`, or `aronia_session_{port}` in development on a port other than 80 or 443, or [`Aronia:Identity:SessionCookie`](/docs/ref/configuration)) that exchanges for short-lived session-bound bearer tokens |
| CLI | Authorization code + PKCE on loopback (`dotnet aronia login`), or device flow (`--device`) |
| Remote MCP hosts | Authorization code + PKCE via Client ID Metadata Documents (CIMD) or dynamic registration |
| CI and backend services | OAuth client credentials (`dotnet aronia clients create`, secret `arcs_…` → hour-long `aro_…` tokens), or service tokens (`ars_…`) |
| Personal scripts | Personal access tokens (`aru_…`) with explicit scopes and expiration |

Every token starts with a typed prefix (`aru_` user, `ars_` service, `arr_` read, `arp_` preview, `aro_` OAuth access, `aror_` OAuth refresh, `arcs_` service client secret) so secret scanners can identify leaks. Tokens are stored hashed in the database and validated with a short in-process cache, so revoking a token or OAuth connection takes effect within seconds.

## Scopes

A token includes OAuth scopes. They are coarse, and each covers a set of permissions; an actor's effective permissions are those their grants give that the token's scopes cover.

| Scope | Operations it allows | Permissions it covers |
| --- | --- | --- |
| `content:read` | Reading, and a user's own tokens, connections, and preferences | `content.read`, `statistics.read`, `sync.readPersonalData` |
| `content:write` | Writing drafts and changesets, uploads, visibility. Without `content:read`, results leave out field values and titles | `content.write`, `assets.upload`, `content.visibility`, `content.backdate`, `assistant.use`, every field permission |
| `content:publish` | Publishing, scheduling, moving, approving | `content.publish` |
| `content:delete` | Deleting and restoring | `content.delete` |
| `schema:apply` | Applying and approving schema plans | `schema.apply` |
| `admin` | Every operation | Every permission the grants give |
| `statistics:collect` | None. It only lets a [front end's server](/docs/how-to/statistics) send counts | None |
| `forms:read` | Reading form submissions | `forms.readSubmissions` |
| `forms:submit` | None. Send-only, like `statistics:collect` | None |

No scope but `admin` covers `changesets.approve` or the platform permissions (`users.manage`, `tokens.manage`, `webhooks.manage`, and the rest). An `admin` user whose token has only `content:read` and `content:write` acts with `content.read`, `statistics.read`, `content.write`, `assets.upload`, `content.visibility`, `assistant.use`, and every field permission, and nothing more.

Who can ask for which scopes:

| Client | Scopes |
| --- | --- |
| The admin, in a browser session | `Scopes.Default`: every scope except `statistics:collect`, `forms:submit`, and `forms:read` (forms scopes are granted only by naming them on a token/client). It includes `admin`, so a person whose role has `forms.readSubmissions` can open the inbox. |
| `aronia login` | `content:read`, `content:write`, `content:publish`, `content:delete`, and `schema:apply`. `--admin` adds `admin`, offered only to a user whose grants go beyond content. |
| Other OAuth clients (remote MCP hosts) | `content:read`, `content:write`, `content:publish`, and `content:delete` only; `content:read` and `content:write` when they ask for none. The consent page offers only the scopes the user's grants allow. |
| Personal access tokens (`aronia token create --scope`) | Any scope the creating token includes (asking for another is refused with `missingScope`); when none is given, the creating token's scopes filtered to `Scopes.Default` (excluding `statistics:collect`, `forms:submit`, and `forms:read`; a `*` token yields `Scopes.Default`). Forms scopes are granted only by naming them. |
| Read tokens (`arr_…`) | None. A read token reads the Query API only, for one site and the visibility groups it was created with. |

`aronia whoami` shows the scopes the stored token includes, and the `access.mine` operation reports the actor's effective permissions per site and type, with any limited grants.

## Agents

For how agents connect to Aronia, see [Agents](/docs/topics/agents).

An agent acts with its user's grants, narrowed by its token's scopes, under the same permission checks. Remote MCP hosts always act as agents. The CLI acts as an agent when running under a coding agent (detected by `ARONIA_AGENT` or coding-agent environment markers), using the agent token stored by `aronia login --agent`.

Agent restrictions:

- An agent's writes go to its own per-client changeset unless it names a changeset or the shared draft.
- Every change an agent makes to published content, every destructive operation, and every operation that acts outside Aronia, needs the confirm token from a dry run.
- The [admin assistant](/docs/editor-guide/assistant) writes to a changeset per conversation instead, and only there. It can't publish or approve at all.
- In production, publishing *by an agent client* needs a person's approval by default; publishing agent-written changesets needs one only when `Aronia:Approvals:AgentChangesets` is on (`Aronia:Approvals`).
- An agent can't approve a changeset or a schema plan, can't receive an invitation or recovery link (`--link`), can't change passkeys, and can't change its user's preferences. These are refused as `refused`/`personRequired`.

Approving needs a person in a browser session on the host's own pages with a recent step-up, so no token with API scopes alone can approve, whatever its kind. See [Approvals and passkey step-up](/docs/topics/security).

Source: https://getaronia.com/docs/ref/permissions
