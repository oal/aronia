# Identity, access, and security

Passkeys, OIDC providers, OAuth 2.1, roles and grant limits, approvals, and the audit trail.

> **At a glance**
>
> Aronia checks every authentication, authorization, and approval rule in one operation executor, so no surface can bypass a permission check. Effective access is the intersection of a user's grants, the token's scopes, and the policy for the client kind and environment.
>
> - People sign in with [built-in passkey users](/docs/topics/security#built-in-users-and-passkeys) (passwords are off until enabled) or [OIDC providers](/docs/topics/security#oidc-providers-and-sso); [provider sign-in](/docs/topics/security#how-a-provider-sign-in-works) runs in the authorization code flow with PKCE and reads only the ID token. Local developer access is refused outside `development`.
> - [Roles and grants](/docs/topics/security#roles-permissions-and-grants) are listed in [Permissions and scopes](/docs/ref/permissions); to scope one person to a section, type, site or language, follow [Limit an editor to part of the site](/docs/how-to/limit-an-editor).
> - Approvals bind to the changeset's `contentHash` (or the plan's `planHash`), and [sensitive browser actions require step-up](/docs/topics/security#approvals-and-passkey-step-up) within 10 minutes by default. In `production`, publishes by agent clients require human approval by default.
> - Successful writes and refusals go to the [audit trail and event log](/docs/topics/security#audit-trail-and-visitor-visibility), which keeps audit events indefinitely and prunes draft events after 90 days.
> - Serve the CMS on its own hostname with [Give the CMS its own host name](/docs/how-to/cms-hostname) so scripts on public pages cannot share the admin's browser origin.

Aronia enforces every authentication, authorization, and approval rule in one place: the domain core's operation executor. The admin UI, Authoring API, [CLI](/docs/ref/cli), [MCP](/docs/topics/agents), and [event handlers](/docs/topics/event-handlers) all pass through the same executor, so no surface can bypass a permission check or approval rule.

This page explains how access is enforced, how people sign in, how approvals and step-up work, and what the audit trail records. To set up sign-in, read [Sign in with your identity provider](/docs/how-to/sso). For every permission, role, grant limit and scope, read [Permissions and scopes](/docs/ref/permissions).

Effective permissions for any operation are the intersection of three layers: the user's grants, the token's scopes, and the policy for the client kind and environment. [Permissions and scopes](/docs/ref/permissions) lists each layer and the permissions it covers.

## Identity

### Built-in users and passkeys

By default (`Aronia:Identity:BuiltInUsers: true`), Aronia maintains a minimal built-in user store centered on passkeys (WebAuthn discoverable credentials with user verification).

Administrators invite users via `/admin` → [People](/docs/editor-guide/people) or `dotnet aronia users invite <email> --role editor`. With SMTP configured, Aronia emails a single-use passkey registration link (valid 7 days). Pass `--link` to print a single-use 24-hour link instead of emailing it, or `--open` to open it in your browser to register your own passkey; both work whether or not SMTP is configured.

Users who lose access can request an emailed recovery link at `/auth/recover` (valid 1 hour, or until they next sign in), or an administrator can issue one via `dotnet aronia users recover <user>`. For the first administrator on a host without email, run `dotnet MySite.Cms.dll recovery-link <email>` directly on the server.

Removing a passkey signs out the browser sessions that were started, or last stepped up, with it; the session in use stays, unless it was started with the removed passkey. Connected apps and tokens are not affected.

Passwords are off by default. Enable `Aronia:Identity:Passwords: true` if your installation needs passwords alongside passkeys (minimum 12 characters, PBKDF2-SHA512, lockout after 5 failures).

[Configuration](/docs/ref/configuration#identity-and-oauth-aronia-identity) lists the identity settings and their defaults.

### OIDC providers and SSO

Aronia can sign people in through one or more OpenID Connect providers, such as Microsoft Entra ID, Google, Okta, or Keycloak, alongside or instead of built-in passkey users. Configure them under `Aronia:Identity:Providers:{name}`, or use the legacy single-provider key `Aronia:Identity:Oidc`. Named providers get a callback at `/oauth/callback/{name}`; the legacy provider uses `/oauth/callback`. [Sign in with your identity provider](/docs/how-to/sso) walks through registering a provider and mapping its groups to roles.

Just-in-time provisioning is enabled by default (`Provisioning: true`). Set `Provisioning: false` for invite-only sign-in. `RoleClaim` (`roles` or `groups`) and `RoleMappings` sync provider groups to Aronia roles on every sign-in, so removing someone from a provider group revokes their CMS role on their next sign-in. `LinkByEmail` and `TrustEmailWithoutVerification` control when a verified email links to an existing user. Set `Aronia:Identity:BuiltInUsers: false` for OIDC-only mode: with one provider configured, sign-in goes straight to it; with several, the sign-in page lists them.

Roles mapped from a provider's groups count for seven days after a person's last sign-in through that provider (`Aronia:Identity:MappedRolesMaxAge`), for connections, personal tokens, work that runs later, and sessions started some other way. A session that sign-in started keeps them while it lives. Roles given in Aronia or in configuration always count.

### How a provider sign-in works

Each provider uses the authorization code flow with PKCE.

> **Note: Aronia reads only the ID token**
>
> Aronia does not call the provider's userinfo endpoint, so every claim it uses (`sub`, `email`, `email_verified`, `name`, your role claim, `amr`, `acr`, and `auth_time`) must be in the ID token itself.

When someone signs in, Aronia looks for the user in this order:

1. The user this provider's subject (`sub`) was linked to at an earlier sign-in.
2. The user whose ID is the token's email, if the email is trusted (see [Decide how sign-ins find existing users](/docs/how-to/sso#4-decide-how-sign-ins-find-existing-users)).
3. Otherwise, when just-in-time provisioning is enabled (`Provisioning`, on by default), Aronia creates a new user. Their ID is the trusted email, or the provider's subject when there is no trusted email. A subject that looks like an email address is never used as an ID, so without a trusted email, that sign-in is refused. Reserved subjects (the local developer, `system`, or an ID starting `system:`, `service:`, or `deleted-user:`) are refused the same way.

A bare subject never matches an existing user directly. Subjects are unique per provider only, so another provider's user with the same subject is treated as a different user.

### OAuth 2.1 and tokens

Aronia embeds its own OAuth 2.1 authorization server for the admin UI, approval pages, CLI, remote MCP hosts, CI and backend services, and personal scripts. [Permissions and scopes](/docs/ref/permissions#oauth-2-1-and-tokens) lists each client, the typed prefix of every token, and how revoking a token or OAuth connection takes effect.

> **Note: Local developer isolation**
>
> In `development`, loopback requests can sign in as the local developer without setting up passkeys or OIDC. Every token, role grant, and invitation created by the local developer is refused outside `development`, so restoring a local database into staging or production does not grant access through them. A scheduled changeset it made is not protected the same way; outside `development`, the publisher re-checks its scheduler and fails it.

## Roles, permissions, and grants

Permissions are fine-grained (`content.write`, `content.publish`, `content.visibility`, `users.manage`, and so on), and roles group them. Aronia ships with four built-in roles: `admin`, `editor`, `author`, and `viewer`. Define more roles in `Aronia:Access:Roles`, so the roles deploy consistently across environments. [Permissions and scopes](/docs/ref/permissions#built-in-roles) lists every built-in role and its permissions.

Grants come from three sources that add up:

1. Configuration (`Aronia:Access:Grants`), used for initial administrators and `system:{name}` code actors (event handlers and jobs).
2. Assigned grants, managed via `/admin` → People or `dotnet aronia users set-roles`.
3. Provider grants, synced from an OIDC provider's `RoleMappings` on sign-in.

To prevent privilege escalation, no actor can grant a role, issue a service client or token, or disable, recover, or delete a user who holds permissions the actor does not hold themselves. Granting a role may add `assistant.use` or `statistics.read` without holding them, and issuing a service client or token does not require holding `statistics.read`. [Permissions and scopes](/docs/ref/permissions#grants) has the full rules.

A grant can be limited to one site, one page and its descendants, content types, locales, or the user's own entries. Every limit on a grant applies together, and several grants add up. A site limit narrows reading as well as editing; the other limits narrow only what the user can change, so the user still reads the rest of the site and picks references outside their part. To give someone one section or language, follow [Limit an editor to part of the site](/docs/how-to/limit-an-editor). [Permissions and scopes](/docs/ref/permissions#grant-limits) lists every limit key.

Field permissions restrict individual fields with `[RequiresPermission<T>]`. They are narrower than `content.write`, and the permission is the type's name. See [Field permissions](/docs/ref/permissions#field-permissions).

## Approvals and passkey step-up

Sensitive actions require a fresh step-up verification in a browser session (a passkey ceremony, or a fresh MFA sign-in from an OIDC provider matching `StepUpAmr`/`StepUpAcr`) within `Aronia:Approvals:StepUpWindow` (10 minutes by default):

- Approving [changesets](/docs/topics/changesets) (`dotnet aronia cs approve`)
- Approving destructive [schema plans](/docs/topics/schema-migrations) outside development (`dotnet aronia schema approve`)
- Creating personal tokens or service clients, or rotating secrets from a browser session
- Giving someone access from a browser session: inviting them, creating a recovery link, changing their roles, or enabling or deleting an account
- Running destructive background jobs from the admin UI

Actions that only remove access, such as disabling an account, revoking an invitation, or revoking a token, do not require step-up. Tokens used outside a browser session, such as CLI tokens, do not require step-up either.

Changeset publishing can require human approval, configured under `Aronia:Approvals`: `Required`, `Sites`, `Types` and `Clients` enforce it globally or for specific sites, content types, or client kinds; `FourEyes` prevents anyone who authored edits in a changeset from approving it; `AgentChangesets` requires approval on any changeset an agent wrote to, even when a human editor publishes it. By default, only `agent` clients require approval, and only in `production`. [Configuration](/docs/ref/configuration#access-and-approvals-aronia-access-aronia-approvals) lists the keys and defaults.

Every approval binds cryptographically to the changeset's `contentHash` (or schema plan's `planHash`); any subsequent edit invalidates the approval automatically. An approval also counts only while the approver may still publish everything the changeset holds (and delete what it deletes), so one from a person whose role was removed no longer lets the changeset through.

## Audit trail and visitor visibility

Successful writes, publishes, approvals, role changes, and token creations append their events to the event log inside the same database transaction as the change. Refused operations are recorded as `operation.refused` in their own transaction, but not every repeat: at most once a minute for the same actor, operation, reason, entry, and changeset, and at most 30 a minute for one actor.

An event names the user, the client, and whether the admin assistant acted; it holds no IP address or session. Audit-class events are retained indefinitely, while draft-level events prune after 90 days. Deleting a user pseudonymizes their actor references in the event log while preserving history.

`events.list` (`GET /events`, `dotnet aronia events`, and **System → Events** in the admin) reads the full event log and requires the `admin` scope and `audit.read`:

```sh
dotnet aronia events --type operation.refused --since 2026-01-01T00:00:00Z --limit 20
```

A user with `audit.read` and a site-limited grant sees only events for accessible changesets and entries in their readable sites (including shared entries), plus platform events naming neither. [Event log](/docs/ref/events#reading-the-log) describes the filters and payload rules.

By default, published content on the [Query API](/docs/ref/query-api) is public. Add a site ID to `Aronia:Query:PrivateSites` to require a Query API token for that site on every Query API call to it: a read token (`arr_…`) or a preview token (`arp_…`). To restrict specific pages to signed-in visitors or groups, set a visibility on those entries: see [Members-only content](/docs/topics/visibility).

Source: https://getaronia.com/docs/topics/security
