# Configuration

Every Aronia host configuration section, aronia.json setting, and CLI environment variable.

> **At a glance**
>
> Host settings bind from ASP.NET Core providers (`appsettings.json`, `__`\-separated environment variables, and user secrets) under `Aronia`. Startup validators check core sections before mapping endpoints and stop the host with one `AroniaStartupException` listing every invalid setting among the `ValidateOnStart`\-registered sections (host, media, identity, admin, assistant, statistics, rate limits, forwarded headers, site origins, and other modules' registered validators); manually bound sections such as `Aronia:Query`, `Aronia:Cache`, `Aronia:Live`, `Aronia:Leases`, `Aronia:RichText`, and `Aronia:Webhooks` are not part of that report.
>
> - Outside `development`, [`Aronia:Identity:Issuer`](/docs/ref/configuration#identity-and-oauth-aronia-identity) is required (except on a site-only host), [rate limits](/docs/ref/configuration#reverse-proxy-and-rate-limits) turn on by default, and `production` by default requires human approval for `agent` publishes under [`Aronia:Approvals`](/docs/ref/configuration#access-and-approvals-aronia-access-aronia-approvals).
> - Site hostnames, aliases, and preview URLs belong in [`Aronia:Sites:{site}`](/docs/ref/configuration#sites-aronia-sites-site), not in `aronia.json` or the database; typos, duplicate hostnames, or removed `Admin:PreviewUrl` / `Mcp:PreviewUrl` keys fail startup.
> - Behind a [reverse proxy](/docs/ref/configuration#reverse-proxy-and-rate-limits), configure `KnownProxies` or `KnownNetworks` instead of `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, and exempt internal SSR servers via `ExemptNetworks` or a read token.
> - Commit [`aronia.json`](/docs/ref/configuration#project-configuration-aronia-json-and-cli-variables) to git without secrets, and use `ARONIA_ENV` and `ARONIA_TOKEN` for scripts and CI.

This page lists every Aronia host configuration section and setting, with its default and purpose, plus the `aronia.json` project settings and the CLI environment variables. Aronia binds configuration from ASP.NET Core's standard providers (`appsettings.json`, environment variables with `__` separators, and user secrets) under the `Aronia` section. The startup-validated options are checked at startup so invalid settings stop the host immediately instead of failing silently in production.

Before mapping any endpoint surface (`MapAronia()`, or a standalone `MapAroniaAuthoring()`, `MapAroniaHealth()`, `MapAroniaQuery()`, or `MapAroniaMcp()`), the host runs its startup options validators (hosting, media, identity, admin, assistant, statistics, rate limits, forwarded headers, site origins, and any module's `IValidateOptions<T>` registered with `ValidateOnStart()`). A module takes part by registering `IValidateOptions<T>` and calling `ValidateOnStart()` on its options.

Failures are gathered into one `AroniaStartupException`, one failure per line naming the setting(s), often with an example. The host logs it as one critical message without a stack trace and exits non-zero. Settings bound manually rather than through startup validators (such as `Aronia:Query`, `Aronia:Cache`, `Aronia:Live`, `Aronia:Leases`, `Aronia:RichText`, and `Aronia:Webhooks`) are not part of this report. A valid configuration continues normally.

## Core host (`Aronia`)

| Key | Default | Purpose |
| --- | --- | --- |
| `ConnectionStrings:aronia` | *(required with PostgreSQL)* | PostgreSQL connection string passed to `UsePostgres(...)`. |
| `Aronia:Environment` | From ASP.NET Core environment | One of `development`, `test`, `staging`, or `production`; any other value stops the host from starting. When unset, `Development`, `Staging`, `Test`, and `Testing` map to their kind, and any other name maps to `production`. |
| `Aronia:EnvironmentName` | Same as `Environment` | Distinct environment identifier (lowercase letters, digits, hyphens) stamped into the database to detect restored copies. |
| `Aronia:Roles` | `"web,worker"` | Comma-separated process roles: `web` (HTTP surfaces) and `worker` (background loops), or `site` alone for a read-only `Aronia.Razor` front-end host. |
| `Aronia:Authoring:DevelopmentToken` | `null` | Loopback-only bearer token (min 16 chars) signing in as the local developer. Rejected at startup outside `development`. |
| `Aronia:Worker:ScheduledPublishingInterval` | `00:00:05` | Polling interval for due scheduled changesets when nothing wakes the worker sooner. |
| `Aronia:Worker:RunInterval` | `00:00:02` | Polling interval for chunked plan and migration runs. |
| `Aronia:Worker:SearchIndexInterval` | `00:00:02` | Polling interval for the full-text search indexer. |
| `Aronia:Plans:DryRunStepLimit` | `500` | Maximum steps applied in a single transaction and eligible for dry run; larger [plans](/docs/topics/plans) run in chunks. |
| `Aronia:Plans:ChunkSize` | `100` | Steps per transaction during a chunked plan run. |
| `Aronia:Plans:MaxUnfinishedRuns` | `5` | Maximum queued and running plan runs per actor. |
| `Aronia:Plans:CheckStepLimit` | `50000` | Maximum steps `plans.check` accepts in one plan. |
| `Aronia:Plans:MaxRequestBytes`, `Aronia:Sync:MaxRequestBytes` | `30,000,000 bytes`, `30,000,000 bytes` | Maximum request body of `plans.apply`, `plans.check` and `sync.push`. |
| `Aronia:Health:MaxOutboxLag` | `00:10:00` | Maximum age of an event consumer's oldest pending event before `/health/ready` reports `unhealthy` and names the non-advisory (critical) lagging consumers. Advisory-only lag reports `degraded` instead and keeps `/health/ready` ready; when both advisory and non-advisory consumers lag, the host is unhealthy and the advisory consumers are not named in that result. |
| `Aronia:JitProfile` | `aronia/jit` in the platform's local application data folder (`~/.local/share/aronia/jit` on Linux) | Folder for the runtime's multi-core JIT profile. `0`, `false`, or `off` turns it off. `ARONIA_JIT_PROFILE` overrides it, even when empty; `1`, `true`, `on`, or an empty value uses the default. Tests, `schema check`, and native AOT hosts don't start it. Relative paths use the working directory; `~` isn't expanded. |

### PostgreSQL storage options

`UsePostgres(connectionString, options => …)` accepts these options in code only (they are not read from configuration):

| Option | Default | Purpose |
| --- | --- | --- |
| `Schema` | `"aronia"` | PostgreSQL schema containing Aronia's tables, keeping them separate from host application tables. |
| `MaxConnections` | Connection string's `Maximum Pool Size` if set, else `6` per processor (min `10`, max `65`) | Budget for operations and Query API reads. Three event-consumer claim connections and the wake listener sit beside it. Split: reads (majority), operations (about 3/13, min `2`). Leaves headroom under PostgreSQL's `max_connections` of `100`. Idle connections close after one minute unless `Connection Idle Lifetime` (or a longer `Connection Pruning Interval`) is set. |
| `PrepareStatements` | `null` (on, unless PgBouncer is detected) | Keeps the query plans of the most common page lookups on each connection. Set `false` behind a connection pooler that the host can't detect. Set `true` behind PgBouncer only with its `max_prepared_statements` above `0` and `No Reset On Close=true` in the connection string: without them, reads can fail or return wrong rows. |

### Storage (`Aronia:Storage`)

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Storage:AllowNewerDatabase` | `false` | Starts the host on a database migrated by a newer Aronia version (logging a warning once per host) instead of refusing startup. See [Upgrade Aronia](/docs/how-to/upgrading). |
| `Aronia:Storage:EntriesWait` | `00:00:30` | How long a write waits for another operation before returning `entriesBusy`, `changesetBusy` or `writeBusy` with `Retry-After: 5`. On PostgreSQL the waits for one changeset, publish or other lock stay below nine tenths of the connection string's `Command Timeout`, so the default is 27 seconds. Added in `0.1.0-preview.10`. |

### SQLite storage options (`Aronia:Storage:Sqlite`)

Applies to hosts calling `UseSqlite(path)` ([Keep a small site in SQLite](/docs/how-to/sqlite)). Options passed in code to `UseSqlite(path, options => …)` override configuration:

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Storage:Sqlite:Durability` | `Full` | `Full` ensures a confirmed write survives power loss. `Normal` risks losing the last seconds of writes on power loss while keeping the file intact, useful on disks with slow commits. |
| `Aronia:Storage:Sqlite:MaxConnections` | `16` | Maximum open sessions and concurrent reads. Minimum `2`. |
| `Aronia:Storage:Sqlite:LockTimeout` | `00:00:45` | How long startup waits for an exiting host to release the database file. |
| `Aronia:Storage:Sqlite:Backup:Schedule` | `45 2 * * *` (UTC); off in `development` | Schedule for `storage.backup`: a cron expression, an interval such as `12h`, or `off`. |
| `Aronia:Storage:Sqlite:Backup:Folder` | `backups` next to the database | Backup destination folder. Give each site its own folder. |
| `Aronia:Storage:Sqlite:Backup:Keep` | `7` | Number of backup copies retained. |

## Sites (`Aronia:Sites:{site}`)

Hostnames and preview addresses live in environment configuration, not in the database or model code (see [Pages and routes](/docs/topics/routes) and [Sites](/docs/topics/sites)). Each site registered with `AddSite<T>()` uses keys under its site ID:

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Sites:{site}:Origin` | `null` | Canonical public origin (`https://www.example.com`, no path). Used for absolute URLs, sitemaps, canonicals, and `GET /api/query/v1/resolve?url=`. |
| `Aronia:Sites:{site}:Aliases` | `[]` | Secondary hostnames (e.g. `example.com`) that `resolve?url=` redirects with `308` to `Origin`. Requires `Origin`. |
| `Aronia:Sites:{site}:Indexable` | `true` in `production`, `false` elsewhere | Controls `robots.txt` and `<meta name="robots" content="noindex">` in front ends so staging and preview copies stay out of search engines. |
| `Aronia:Sites:{site}:PreviewUrl` | `{Origin}/__aronia/preview?path=/#token={token}` | Preview URL used by the admin, `preview.createToken`, MCP `preview_link`, `dotnet aronia cs preview`, and the assistant. Accepts an origin (appends the standard route) or an `http`/`https` URL containing `{token}`. See [Live preview](/docs/topics/preview). |
| `Aronia:Sites:{site}:Locales:{locale}:Origin` | `null` | Per-locale origin for sites using `UrlStrategy.HostPerLocale` (replaces the site-level `Origin`). |
| `Aronia:Sites:{site}:Locales:{locale}:Aliases` | `[]` | Per-locale alias hostnames redirecting to that locale's origin. |
| `Aronia:Sites:{site}:Locales:{locale}:PreviewUrl` | Site's `PreviewUrl`, else locale's `Origin` with the standard route | Preview address for a locale on a `HostPerLocale` site only. Accepts the same forms as the site-level setting. |

Set `PreviewUrl` only when previews run on a different host than `Origin`. If neither is set, a host-rendered Razor site uses the CMS address; other sites have no preview, and the admin reports this.

The host fails startup if site configuration contains any of these errors:

- A malformed origin or alias, including an origin with a path
- An alias without an origin
- An alias naming the origin itself
- A hostname assigned to two sites
- A site ID the host does not serve
- An unrecognized site key (such as a typo)
- `Locales` configured on a site that does not use `UrlStrategy.HostPerLocale`
- A site-level `Origin` or `Aliases` on a `HostPerLocale` site
- A `Locales` entry for a locale the site does not have
- A locale without an origin outside development or test on a `HostPerLocale` site named under `Aronia:Sites` (an unnamed site only warns, see below).
- A `PreviewUrl` that is neither an origin nor a URL containing `{token}`
- Removed keys `Aronia:Admin:PreviewUrl` or `Aronia:Mcp:PreviewUrl`
- Removed key `Aronia:Sites:{site}:Hosts`

The `Aronia.Testing` test host ignores site addresses from appsettings files for sites the test does not register; see [Test your site](/docs/how-to/testing).

Outside development, a host serving multiple sites logs a single startup warning listing each site or locale with a missing origin (`Aronia:Sites:{site}:Origin`, or `Aronia:Sites:{site}:Locales:{locale}:Origin` on a host-per-locale site). The host still starts so API-only hosts can run without origins; see [Deploy Aronia to production](/docs/how-to/deploy#2-configure-site-origins-and-indexability).

`GET /api/authoring/v1/sites` (`sites.list`) returns the resolved configuration for each site, including `preview`. The admin displays the same information under **System → Sites**.

## Identity and OAuth (`Aronia:Identity`)

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Identity:Issuer` | Request host in `development`; **required** elsewhere except on a site-only host | Public base URL of the CMS host (`https://cms.example.com`). Used for OAuth metadata, passkey relying party, and invitation/recovery links. |
| `Aronia:Identity:BuiltInUsers` | `true` | Enables built-in passkey users and email invitations. Set `false` for OIDC-only installations. |
| `Aronia:Identity:Passwords` | `false` | Allows passwords alongside passkeys for built-in users (min 12 chars, PBKDF2-SHA512, lockout after 5 failures). |
| `Aronia:Identity:SessionCookie` | `aronia_session` (`aronia_session_{port}` in `development`) | Sign-in session cookie name, used verbatim in every environment. When unset in `development` on a port other than `80` or `443`, the port is appended so two local hosts do not sign each other out. |
| `Aronia:Identity:AccessTokenLifetime` | `01:00:00` | Lifetime of OAuth access tokens (`aro_…`). |
| `Aronia:Identity:RefreshTokenLifetime` | `30.00:00:00` | Idle lifetime of rotating refresh tokens (`aror_…`). |
| `Aronia:Identity:MaxConnectionLifetime` | `90.00:00:00` | Maximum lifetime of an OAuth connection before re-consent. |
| `Aronia:Identity:RefreshReuseGrace` | `00:00:10` | Window after refresh token use during which a second use counts as a client retry (refused, connection kept) instead of a stolen token (connection revoked). |
| `Aronia:Identity:DeviceCodeLifetime` | `00:10:00` | How long a device code (`aronia login --device`) waits for approval. Must be between 1 minute and 1 hour. |
| `Aronia:Identity:AllowLoopbackClients` | `true` in `development`, `false` elsewhere | Accepts Client ID Metadata Documents on `http://` loopback URLs. Setting `true` outside `development` stops startup; elsewhere client IDs must be public `https` URLs. |
| `Aronia:Identity:InvitationLifetime` | `7.00:00:00` | Lifetime of emailed invitation links. |
| `Aronia:Identity:RecoveryLifetime` | `01:00:00` | Lifetime of emailed recovery links. |
| `Aronia:Identity:HandedLinkLifetime` | `1.00:00:00` | Lifetime of links printed via `--link` or the server `recovery-link` command. |
| `Aronia:Identity:Recovery:AllowLinkedUsers` | `false` | Allows users linked to an OIDC provider to register a passkey via email recovery. |
| `Aronia:Identity:MappedRolesMaxAge` | `7.00:00:00` | How long roles mapped from a provider's groups count after a person's last sign-in through that provider (at most 365 days; `0` for no limit). See [Single sign-on](/docs/how-to/sso). |
| `Aronia:Identity:Registration:Enabled` | `true` | Serves `POST /oauth/register` for dynamic MCP client registration. |
| `Aronia:Identity:Registration:RedirectHosts` | `[]` | Extra HTTPS hosts (`claude.ai`, `*.example.com`) or app schemes allowed for dynamically registered clients beyond loopback. |
| `Aronia:Identity:Registration:PerIpPerHour` | `10` | Maximum dynamic registrations accepted per IP address per hour. |
| `Aronia:Identity:Registration:MaxUnused` | `500` | Maximum registered clients that have not connected yet. When full, a new registration evicts the oldest unused registration from the network holding the most. |
| `Aronia:Identity:Registration:MaxUnusedPerNetwork` | `20` | Maximum unused registrations per network (IPv4 address or IPv6 `/64`). Additional requests are refused until some connect or expire. |
| `Aronia:Identity:Registration:UnusedLifetime` | `1.00:00:00` | How long an unused registration is kept before expiration. |

Browsers scope cookies by hostname rather than port, which is why `Aronia:Identity:SessionCookie` appends the port in `development` on a port other than `80` or `443`, so two local hosts do not sign each other out. `__Host-` or `__Secure-` prefixes and names of other Aronia cookies are refused. A cookie name is not a security boundary: anything served on the same hostname can read it.

### OIDC providers (`Aronia:Identity:Providers:{name}`)

Configure one or more OpenID Connect providers (each gets callback `/oauth/callback/{name}`; the legacy single-provider key `Aronia:Identity:Oidc` uses `/oauth/callback`):

| Key | Default | Purpose |
| --- | --- | --- |
| `Authority`, `ClientId`, `ClientSecret` | `null` | Provider issuer URL and client credentials. |
| `Scopes` | `"openid profile email"` | Space-separated OIDC scopes. |
| `RequireHttpsMetadata` | `true` | Fetch the provider's discovery document over HTTPS only. Turn it off only for a local provider in development. |
| `DisplayName` | Provider host | Button label on the sign-in page. |
| `Provisioning` | `true` | Just-in-time user creation on first sign-in. |
| `TrustEmailWithoutVerification` | `false` | Trust `email` when `email_verified` is omitted (only for single-tenant directories such as Entra ID). |
| `LinkByEmail` | `false` | Automatically link sign-ins by trusted email to existing users who already have another sign-in method. |
| `RoleClaim`, `RoleMappings` | `null`, `{}` | Map an ID token claim (such as `roles` or `groups`) to Aronia roles on every sign-in. |
| `StepUpAmr`, `StepUpAcr`, `StepUpAnySignIn` | `["mfa"]`, `[]`, `false` | Control which fresh provider sign-ins satisfy approval step-up checks. |

## Access and approvals (`Aronia:Access`, `Aronia:Approvals`)

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Access:Roles:{name}` | Built-in: `admin`, `editor`, `author`, `viewer` | Defines additional roles as arrays of permission names (e.g. `content.read`, `content.write`, `content.publish`). |
| `Aronia:Access:Grants:{name}:User` | Key `{name}` | User email (lowercase) or subject, or `system:{handlerOrJob}` for code actors. Use a plain key name when setting via environment variables (`Aronia__Access__Grants__owner__User`). |
| `Aronia:Access:Grants:{name}:Roles` | *(required)* | Roles granted to the user from configuration. A grant without roles, or two grants naming the same user with the same limits, stops the host from starting. An unlisted setting, a list given as a single value, or an empty limit also stops the host from starting. |
| `Aronia:Access:Grants:{name}:Site` | `null` (every site) | Restricts the grant to one site, limiting both reads and writes. |
| `Aronia:Access:Grants:{name}:Subtree` | `null` (whole site) | Restricts writes to one page (by ID) and its descendants. |
| `Aronia:Access:Grants:{name}:Types`, `Locales` | `null` (all) | Restricts writes to these content types or locales. Empty lists are refused. |
| `Aronia:Access:Grants:{name}:OwnOnly` | `false` | Restricts writes to entries created by the user. |

All configured limits on a grant apply together, and limited grants confer only content permissions (never administrative permissions). Multiple grants for the same user with different limits are combined. See [Identity, access, and security](/docs/topics/security) for roles and permissions.

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Approvals:Required` | `false` | Require human approval for every changeset publish and schedule. |
| `Aronia:Approvals:FourEyes` | `false` | Prevent anyone who authored edits in a changeset (directly or via an agent) from approving it. |
| `Aronia:Approvals:StepUpWindow` | `00:10:00` | How recent a passkey or MFA step-up must be to approve changesets or destructive schema plans, create tokens from the browser, run destructive jobs, change passkeys, or give a person access. |
| `Aronia:Approvals:AgentChangesets` | `false` | Require approval on any changeset an agent wrote to, even when a human editor publishes it. It covers changesets, not an agent's edits to the shared draft, which a person can publish directly. |
| `Aronia:Approvals:Clients` | `["agent"]` in `production`, `[]` elsewhere | Client kinds (`agent`, `service`, `person`) that require approval to publish. |
| `Aronia:Approvals:Sites`, `Types` | `[]` | Require approval whenever a changeset touches entries in these sites or content types. |

## Reverse proxy and rate limits

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:ForwardedHeaders:KnownProxies` | `[]` | Exact IP addresses of trusted reverse proxies allowed to supply `X-Forwarded-For` and `X-Forwarded-Proto`. |
| `Aronia:ForwardedHeaders:KnownNetworks` | `[]` | Trusted proxy CIDR ranges (for example `10.0.2.0/24` or `172.20.0.0/14`). |
| `Aronia:ForwardedHeaders:ForwardHost` | `false` | Also apply `X-Forwarded-Host` from the trusted proxies. Turn it on only when every proxy overwrites that header with the public host. |
| `Aronia:RateLimits:Enabled` | `false` in `development`, `true` elsewhere | Enable per-actor, per-client, and per-network rate limiting. |
| `Aronia:RateLimits:Window` | `00:01:00` | Fixed rate-limit window duration. |
| `Aronia:RateLimits:ExemptLoopback` | `true` in `development`, `false` elsewhere | Exempt direct loopback calls (requests with unapplied forwarding headers are never exempt). |
| `Aronia:RateLimits:ExemptNetworks` | `[]` | CIDR ranges whose requests are exempt from rate limits (such as internal SSR front-end servers). |
| `Aronia:RateLimits:{Policy}` | Built-in defaults | Override `PerActor`, `PerClient`, `PerNetwork`, `PerPrefix`, or `PerHost` for a named policy below. `PerPrefix` defaults to `PrefixFactor` times `PerNetwork`. |
| `Aronia:RateLimits:BodyBytesPerActor` | `67108864` | Bytes of JSON request bodies one person can have in flight over the Authoring API, the assistant, and MCP together (`0` for no limit). |
| `Aronia:RateLimits:MaxKeys` | `100000` | Maximum keys counted exactly by a policy before new keys share `OverflowBuckets` counters by hash. |
| `Aronia:RateLimits:OverflowBuckets` | `4096` | Shared counters for keys past `MaxKeys` (hash collisions only make limits stricter). |
| `Aronia:RateLimits:PrefixFactor` | `16` | Default multiplier applied to `PerNetwork` to compute a network prefix's limit (IPv4 `/24`, IPv6 `/48`). |

Configure the trusted proxies with addresses or CIDR networks, for example:

```text
Aronia__ForwardedHeaders__KnownProxies__0=10.0.0.10
Aronia__ForwardedHeaders__KnownNetworks__0=172.20.0.0/14
```

With either list set, the host applies `X-Forwarded-For` and `X-Forwarded-Proto` only from those addresses, and `X-Forwarded-Host` too only with `ForwardHost` on (default off: a proxy that passes a client's header through would let the client choose the host name). An entry that isn't an IP address or CIDR network fails the startup configuration report. Do not use `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, which trusts forwarding headers from any caller. [Deploy Aronia to production](/docs/how-to/deploy#3-trust-your-reverse-proxy) covers proxy setup.

Outside development, the first request carrying an unapplied `X-Forwarded-For`, `X-Forwarded-Proto`, `Forwarded`, or `X-Forwarded-Host` (only when `ForwardHost` is on) header logs one warning naming the sender's address and `Aronia:ForwardedHeaders:KnownProxies` with an example. This runs on every endpoint, whether or not rate limits are enabled, and is not repeated, so a visitor can't fill the log. A request from a known proxy has its headers applied and removed, so it logs nothing; `X-Forwarded-Host` is ignored silently unless `ForwardHost` is on. Development hosts log no warning.

A loopback request that still carries `X-Forwarded-For` or `Forwarded` is never exempt from rate limits. When the limiter first refuses an anonymous Query API reader, the host logs one warning naming the address and how to fix a front end's server-side rendering: add its CIDR range to `Aronia:RateLimits:ExemptNetworks`, or give it a read token. The warning isn't repeated. Invalid `ExemptNetworks` entries and non-positive `Window`, `MaxKeys`, `OverflowBuckets`, or `PrefixFactor` values are reported at startup (a per-policy limit at or below zero means no limit).

### Default rate-limit policies

Default request limits per window (`Aronia:RateLimits:Window`). Override any policy with `Aronia:RateLimits:{Policy}`, for example `Aronia:RateLimits:Search` or `Aronia:RateLimits:Assistant`:

| Policy | PerActor | PerClient | PerNetwork | PerHost |
| --- | --- | --- | --- | --- |
| `Query` | `6000` | — | `3000` | — |
| `GraphQL` | `3000` | — | `1200` | — |
| `Authoring` | `1200` | `12000` | `300` | — |
| `Identity` | — | — | `300` | — |
| `Mcp` | `600` | `6000` | `120` | — |
| `Search` | `300` | — | `30` | — |
| `Cimd` | — | — | — | `30` |
| `Assistant` | `20` (turns) | — | `20` | — |
| `Statistics` | `600` | — | `240` | — |
| `Forms` | `600` | — | `10` | — |

## Email (`Aronia:Email`)

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Email:From` | `null` | Sender address (`Aronia <no-reply@example.com>`). Required when using SMTP. |
| `Aronia:Email:Sender` | `smtp` if `Smtp:Host` is set, else `development` in `development`, else none | Explicit sender override (`smtp`, `development`, or `none`). `development` only logs or writes emails, so a non-site-only host outside `development` refuses to start with it. |
| `Aronia:Email:Directory` | `null` | Directory where the development sender writes `.eml` files. |
| `Aronia:Email:Smtp:Host`, `Port`, `Security`, `UserName`, `Password`, `Timeout` | `null`, `587`, `"auto"`, `null`, `null`, `00:00:30` | SMTP relay settings (`Security`: `auto`, `starttls`, `tls`, or `none`). |

## Query API, caching, preview, and GraphQL

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Query:DefaultLimit`, `Aronia:Query:MaxLimit` | `50`, `500` | Default and maximum page sizes for listings and trees. |
| `Aronia:Query:MaxOffset` | `10000` | Largest `offset` a listing or search accepts. `0` allows only offset `0`. A larger offset returns `usage`/`badInput`; continue with a cursor instead. |
| `Aronia:Query:StatementTimeout` | `00:00:05` | Maximum database execution time for a Query API read (`0` disables). PostgreSQL enforces it as `statement_timeout`; SQLite enforces it as a read time limit. |
| `Aronia:Query:ExactSearchTimeout` | `00:00:01` | Longest exact ranking of a semantic or hybrid search may run, capped by remaining `StatementTimeout`. When it expires, returns vector-scan hits uncached with a `searchApproximate` warning. `0` never ranks exactly, so every short-scan search is answered that way. |
| `Aronia:Query:MaxWhereTerms`, `Aronia:Query:MaxRequestBytes` | `1000`, `65536` | Upper bounds on `where` filter terms and `POST` body size (`batch` and GraphQL). |
| `Aronia:Query:CostBudget` | `20000` | Maximum estimated work of one request: a REST read, a whole batch, or a whole GraphQL operation (see [what a request costs](/docs/ref/query-api#cost-budget)). |
| `Aronia:Query:MaxExpandedSize` | `16000000` | Maximum JSON characters that expanded references and shared components can add to one response. Larger responses fail with `tooComplex`. |
| `Aronia:Query:CursorKey` | `null` | Used as the HMAC-SHA256 key that signs pagination cursors (any string). When unset, a random key is generated once and shared by all replicas. When set explicitly, configure the same value on every replica. |
| `Aronia:Query:PrivateSites` | `[]` | Site IDs that require a read token (`arr_…`) on the [Query API](/docs/ref/query-api). |
| `Aronia:Query:BatchConcurrency`, `Aronia:Query:OverlayLimit`, `Aronia:Query:TreeBudget` | `4`, `200`, `2000` | Concurrency for batched sub-queries, max overlapping entries merged in preview stacks, and hidden-page scan budget in trees. |
| `Aronia:Query:PreviewStreamsPerToken`, `Aronia:Query:PreviewStreamsPerPerson`, `Aronia:Query:PreviewStreams` | `4`, `20`, `200` | SSE `/preview/stream` connection limits per token, per person and per replica. |
| `Aronia:Cache:TagHeader` | `"Cache-Tag"` | Response header containing cache tags (for example `Surrogate-Key` for Fastly). |
| `Aronia:Cache:MaxTags` | `200` | Maximum tags per response before collapsing to `s:{site}` and `x:{site}`. |
| `Aronia:Cache:SharedMaxAge`, `Aronia:Cache:StaleWhileRevalidate` | `60`, `300` | `s-maxage` and `stale-while-revalidate` seconds for public Query API responses. |
| `Aronia:Preview:Stega` | `true` | Allow `Aronia-Stega: 1` click-to-edit markers on preview reads. |
| `Aronia:Preview:OverlayRetention` | `7.00:00:00` | How long a stored version overlay is kept after the last preview token made for it; never less than a preview token's 24-hour life. |
| `Aronia:GraphQL:Sites:{site}:AdHoc` | `false` | Permit ad-hoc [GraphQL](/docs/ref/graphql) queries outside `development` when presenting a read or preview token. |

### GraphQL limits (`Aronia:GraphQL`)

Document size is checked before parsing, query shape before validation, and query cost after variable binding. The cost limit is `Aronia:Query:CostBudget`, shared with REST:

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:GraphQL:MaxDocumentLength` | `16384` | Longest document, in characters. |
| `Aronia:GraphQL:MaxTokens` | `4000` | Lexical tokens the parser reads. |
| `Aronia:GraphQL:MaxNodes` | `4000` | Syntax nodes the parser builds. |
| `Aronia:GraphQL:MaxFields` | `500` | Field selections a document can include. |
| `Aronia:GraphQL:MaxSelections` | `1000` | Field selections once fragments are expanded where they are spread. |
| `Aronia:GraphQL:MaxAliases` | `64` | Aliases a document can define. |
| `Aronia:GraphQL:MaxDepth` | `16` | Deepest selection set, counted from the root fields. |
| `Aronia:GraphQL:MaxRootFields` | `10` | Root fields one operation runs. |
| `Aronia:GraphQL:AdHoc` | `true` in `development`, `false` elsewhere | Run ad-hoc GraphQL queries. In `development` it can be turned off; outside development, unauthenticated ad-hoc documents are always off, and ad-hoc queries run only with a read or preview token on a site that enables them (`Aronia:GraphQL:Sites:{site}:AdHoc`). |
| `Aronia:GraphQL:Introspection` | `true` in `development`, `false` elsewhere | Answer `__schema` and `__type`. In `development` it can be turned off; outside development introspection is always off. |

Introspection and unauthenticated ad-hoc documents run only in `development`. `Aronia:GraphQL:AdHoc=false` and `Aronia:GraphQL:Introspection=false` turn them off there too; no setting turns them on elsewhere.

## Razor page cache (`Aronia:PageCache`)

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:PageCache:Megabytes` | `0` | Memory budget (in megabytes) for caching rendered `Aronia.Razor` pages. `0` disables the cache. |

Each host maintains its own in-memory cache and starts empty. When the cache is full, it evicts the least recently used page first. Pages larger than a quarter of the cache are not cached. Cache hits carry an `X-Aronia-Cache` header set to `hit`, and a fresh response the cache may keep carries `miss`; other responses omit the header.

The cache stores entry pages whose `Cache-Control` header allows shared caching, provided the site has a [configured origin](/docs/ref/configuration#sites-aronia-sites-site). Each page is kept for its `s-maxage` duration (or `max-age` if `s-maxage` is absent), up to 1 hour. A page with a [cache limit](/docs/how-to/cdn#shorten-one-page-s-lifetime) has that limit in its header, and its hits send an `Age`.

These responses are always rendered fresh and never cached:

- Previews
- Pages for signed-in users or visitors with visibility groups
- Responses that set a cookie, use a `nonce`, or vary on any header other than `Host`, `Origin`, or `Accept-Encoding`
- Pages where a template caught a failed read and rendered fallback content (also sent with `Cache-Control: no-store` so a CDN does not cache them)
- Redirects, 404 and 410 responses, page endpoints, and your application's own pages

On every host, publishing purges the pages that read changed content, typically within milliseconds and within about 2 seconds at most. If a host cannot read the event log for 1 minute, it stops serving from its cache.

> **Warning: Check for visitor-specific content before enabling the cache**
>
> Before enabling the cache, check that no template renders visitor-specific content (such as a name or basket from a cookie) or your application's own data. Any such page must set `Cache-Control: private` or `no-store`, just as it must behind a CDN.

## Media and blob storage

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Media:BaseUrl` | `null` | Optional CDN or separate asset origin prepended to asset URLs. |
| `Aronia:Media:MaxImageBytes`, `Aronia:Media:MaxVideoBytes`, `Aronia:Media:MaxAudioBytes`, `Aronia:Media:MaxFileBytes` | `30 MB`, `1 GB`, `200 MB`, `100 MB` | Upload size caps per asset kind. |
| `Aronia:Media:MaxPixels`, `Aronia:Media:MaxDimension`, `Aronia:Media:MaxDecodedBytes` | `64000000`, `8192`, `536870912` | Decode and output dimension safeguards (checked from headers before decoding). |
| `Aronia:Media:MaxFrames`, `Aronia:Media:MaxTotalPixels`, `Aronia:Media:MaxInputSide` | `256`, `1000000000`, `32768` | Additional header checks before decoding: maximum frames or pages in an animated or multi-page image, total pixels across all frames, and longest declared side. |
| `Aronia:Media:Widths`, `Aronia:Media:DefaultQuality` | `[64, 128, 256, 384, 640, 750, 828, 1080, 1200, 1600, 1920, 2048, 2560, 3840]`, `80` | Allowed unsigned width buckets and default encoding quality. |
| `Aronia:Media:SigningKey` | `null` | Base64 key (at least 32 random bytes; a shorter one stops the host at startup) used to sign transform URLs. When unset, a random key is generated once and shared by all replicas. When set explicitly, configure the same value on every replica. |
| `Aronia:Media:MaxConcurrentTransforms`, `Aronia:Media:LibvipsThreads` | CPU count, CPU count ÷ `MaxConcurrentTransforms` (at least `1`) | Image transform parallelism (see [Run Aronia on a small server](/docs/how-to/small-server)). |
| `Aronia:Media:MaxConcurrentAvifEncodes` | CPU count ÷ 4 (at least `1`) | Concurrent AVIF encodes per process. When full, an AVIF request returns WebP (not cached by shared caches) and queues AVIF generation in the background. |
| `Aronia:Media:AvifEffort` | `4` | AVIF encoder effort, `0` (fastest) to `9` (smallest files). |
| `Aronia:Media:MaxQueuedTransforms` | `10000` | Maximum queued background AVIF renders; beyond this limit, fallbacks do not queue background generation. |
| `Aronia:Media:PresetSweepImages` | `2000` | Published images checked per run of the `transforms.avif` job for missing AVIF preset renders, continuing from where the previous run stopped. |
| `Aronia:Media:MaxConcurrentThumbnails` | CPU count ÷ 4 (at least `1`) | PDF and video thumbnails made at once per process (`Aronia.Media.Thumbnails`). |
| `Aronia:Media:Thumbnails:Ffmpeg`, `Aronia:Media:Thumbnails:Pdftoppm` | `ffmpeg`, `pdftoppm` | The programs that make thumbnails of videos and PDFs: a path, or a name found in `PATH`. An empty value turns that kind off. |
| `Aronia:Media:Thumbnails:Timeout` | `00:00:30` | How long a program may take over one file before it is stopped. |
| `Aronia:Media:StagingDirectory` | `aronia-uploads` in system temp folder | Folder where uploads are staged while streaming in. The default folder is readable only by the host's user. |
| `Aronia:Media:BlobGracePeriod`, `Aronia:Media:TransformCacheRetention` | `1 day`, `30 days` | Retention period for unreferenced blobs after upload, and for cached transforms after last use. |
| `Aronia:Blobs:S3:*` | — | `Aronia.Blobs.S3`: `Bucket` (required), `Prefix`, `Region` (defaults to `us-east-1` with a `ServiceUrl`), `ServiceUrl`, `ForcePathStyle` (defaults to `true` with a `ServiceUrl`, else `false`), `AccessKey`, `SecretKey`, `CreateBucket` (defaults to `false`), `PartSize` (16 MiB). |
| `Aronia:Blobs:Azure:*` | — | `Aronia.Blobs.Azure`: `Container` (required), `ConnectionString` or `ServiceUri` (`DefaultAzureCredential`), `Prefix`, `CreateContainer` (defaults to `false`), `BlockSize` (8 MiB). |

## Platform surfaces

| Section | Key settings & defaults |
| --- | --- |
| `Aronia:Admin` | `Origin` sets the [origin where people open the admin](/docs/how-to/cms-hostname) (defaults to the origin of `Identity:Issuer`, or the request origin when unset). Previews use each site's `Aronia:Sites:{site}:PreviewUrl`; setting the removed `Aronia:Admin:PreviewUrl` stops the host at startup. |
| `Aronia:Mcp` | `Instructions` appends extra guidance to MCP server instructions. `SessionIdleTimeout` (`00:30:00`) ends idle sessions, and `MaxSessionsPerPerson` (`50`) limits each person's sessions per replica (see [Sessions](/docs/ref/mcp-tools#sessions)). Preview links come from each site's preview address; setting the removed `Aronia:Mcp:PreviewUrl` stops the host at startup. |
| `Aronia:Jobs` | `Enabled` (`true`), `Interval` (`15s`), `Lease` (`1m`), `MaxConcurrent` (`4`). |
| `Aronia:EventHandlers` | `Enabled` (`true`), `Interval` (`5s`), `BatchSize` (`100`), `SlowAfter` (`5s`). |
| `Aronia:Assistant` | Admin assistant configuration; see [Admin assistant](/docs/ref/configuration#admin-assistant-aronia-assistant). |
| `Aronia:Statistics` | Statistics configuration; see [Statistics](/docs/ref/configuration#statistics-aronia-statistics). |
| `Aronia:Forms` | Forms configuration; see [Forms](/docs/ref/configuration#forms-aronia-forms). |
| `Aronia:Sync` | `PushFrom` lists environments that can push here, by name or database ID. Required for non-development senders; with it empty, `development` senders are still accepted. `Sources:{name}:{Url, Token, ReadToken, AllowPrivateNetworks}` (private or loopback addresses need `AllowPrivateNetworks` outside `development`), `PageSize` (`100`, max `500`), `RequireScrub` (`true` outside `development`), `Timeout` (`30s`), `MaxResponseBytes` (`64 MiB`; larger pages fail the step). |
| `Aronia:Retention` | `DraftEvents` (`90d`), `DraftCheckpoints` (`90d`), `WebhookDeliveries` (`30d`), `JobRuns` (`30d`), `Runs` (`30d`: finished runs of long operations, such as applied plans). |
| `Aronia:History` | `AutosaveInterval` (`10m`; `0` disables autosave checkpoints). |
| `Aronia:Live` | `Aronia:Live:Enabled` (`true`), `Aronia:Live:StreamsPerToken` (`4`), `Aronia:Live:StreamsPerPerson` (`20`), `Aronia:Live:Streams` (`200`), `Aronia:Live:PresenceInterval` (`15s`), `Aronia:Live:PresenceLifetime` (`45s`), `Aronia:Live:AgentPresence` (`60s`). `StreamsPerToken`, `StreamsPerPerson` and `Streams` must be at least 1, `PresenceInterval` and `AgentPresence` positive, and `PresenceLifetime` at least `PresenceInterval`. `Enabled: false` turns off presence and the live stream; field claims stay on. |
| `Aronia:Leases` | `Aronia:Leases:RenewInterval` (`30s`), `Aronia:Leases:Lifetime` (`2m`), `Aronia:Leases:Blocking` (`false`, advisory by default). Field claims use the same renewal interval and lifetime. |
| `Aronia:RichText` | `MaxNodes` (`50000` rich-text nodes per entry part). |

## Webhooks (`Aronia:Webhooks`)

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Webhooks:AllowPrivateTargets` | `true` in `development`, `false` elsewhere | Allow targets on private, loopback, and link-local addresses. |
| `Aronia:Webhooks:MaxAttempts` | `8` | Delivery attempts before marking a delivery dead (about 2 hours of exponential backoff). |
| `Aronia:Webhooks:FailureThreshold`, `FailurePeriod` | `20`, `1.00:00:00` | Disables a webhook after this many consecutive failed attempts spanning at least this period. |
| `Aronia:Webhooks:Timeout` | `00:00:10` | Timeout per delivery attempt. |
| `Aronia:Webhooks:MaxTagsPerDelivery` | `250` | Maximum cache tags per revalidation delivery; larger publishes split across multiple deliveries. |
| `Aronia:Webhooks:Interval` | `00:00:02` | Polling interval for the delivery loop when nothing wakes it sooner. |

`Aronia:Webhooks:Endpoints:{name}` declares a webhook in configuration. It is synchronized with the database at startup and is read-only through the API (see [Webhooks](/docs/topics/webhooks)):

| Key | Default | Purpose |
| --- | --- | --- |
| `Url` | *(required)* | Target URL. Private addresses follow `AllowPrivateTargets`. |
| `AllowPrivateTargets` | `false` | Set to `true` to let this webhook use `http` and reach private addresses, regardless of `Aronia:Webhooks:AllowPrivateTargets`. |
| `Secret` | *(required)* | Signing secret, `whsec_` followed by base64 of at least 24 bytes. |
| `Kind` | `"events"` | `events` (each matching event) or `revalidate` (cache tags for each publish). |
| `Events` | `[]` (all) | Event types for an `events` webhook; `entry.*` and `*` match by prefix. Ignored for `revalidate`. |
| `Sites`, `Types`, `Locales` | `[]` (all) | Restricts events to these sites, content types, and locales. |
| `Include` | `null` | Set to `document` to include the event's document. |
| `Where` | `null` | Query API `where` filter as a JSON string (`{"category":{"eq":"news"}}`), because configuration has no native JSON values. |
| `Select` | `null` | Query API `select` expression for the included document. |
| `Visibility` | `null` | Set to `public` to deliver only fields readable by anonymous visitors. Requires `Include`. |

## Vector search (`Aronia:Search:Vector`)

| Key | Default | Purpose |
| --- | --- | --- |
| `Provider` | `"openai"` | `openai` (any OpenAI-compatible `/embeddings` endpoint) or `ollama` (Ollama's `/api/embed`). Ignored when the host registers its own `IEmbeddingGenerator<string, Embedding<float>>`. |
| `Endpoint` | `https://api.openai.com/v1` for `openai`, `http://localhost:11434` for `ollama` | Provider base URL. |
| `ApiKey` | `null` | Sent as a bearer token; never logged. |
| `Model` | *(required)* | Embedding model (`text-embedding-3-small`, `nomic-embed-text`). Changing it rebuilds the index. |
| `Dimensions` | *(required)* | Embedding dimensions, `1` to `2000`. Changing it rebuilds the index. |
| `AllowPrivateNetworks` | `false` | Allows a provider endpoint with a public hostname to resolve to a private network or loopback address. Any non-public IP literal (loopback, private, link-local, CGNAT, multicast, documentation, or reserved) and `localhost` are always allowed. |
| `BatchSize` | `64` | Texts sent per embedding request. |
| `MaxRequestsPerMinute` | `300` | Maximum indexing requests per minute to the provider (`0` disables the limit). |
| `ChunkCharacters`, `ChunkOverlap` | `1500`, `200` | Chunk length for long text, and how many characters repeat in the next chunk when a paragraph is split. |
| `MaxChunksPerDocument` | `64` | Maximum chunks embedded per document; text beyond this limit is searchable by full-text search only. |
| `Candidates` | `200` | Number of candidate documents ranked by a vector search. |
| `IndexInterval` | `00:00:05` | Polling interval for the vector indexer when nothing wakes it. |
| `RequestTimeout` | `00:01:00` | Timeout for provider requests. |
| `MaxQueryEmbeddingsPerMinute` | `120` | Provider calls per replica per minute for search queries (`0` disables the limit); when exceeded, searches fall back to full-text ranking. |
| `MaxConcurrentQueryEmbeddings` | `4` | Concurrent provider calls for search queries per replica; searches finding no free slot fall back to full-text ranking. |
| `QueryCacheSize` | `1024` | Number of query embeddings cached in memory (LRU). |

See [Search](/docs/topics/search) for how indexing and fallback work.

## Admin assistant (`Aronia:Assistant`)

Read by `Aronia.Assistant` (`AddAssistant()`); see [Add the admin assistant](/docs/how-to/assistant). Without a configured model, the assistant is off.

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Assistant:Instructions` | `null` | Text prepended to every conversation. Set either `Instructions` or `InstructionsFile`, not both. |
| `Aronia:Assistant:InstructionsFile` | `null` | Markdown file containing instructions, relative to the host's content root. |
| `Aronia:Assistant:DailyBudget` | `null` (no limit) | Weighted tokens allowed per user per UTC day. |
| `Aronia:Assistant:MaxStepsPerTurn` | `25` | Maximum tool calls in one turn. |
| `Aronia:Assistant:MaxToolResultTokens` | `8000` | Maximum size of one tool result; longer results are truncated with a note to the model. |
| `Aronia:Assistant:MaxConversationTokens` | `200000` | Maximum size of a conversation; past this limit, the user must start a new conversation. |
| `Aronia:Assistant:MaxRequestBytes` | `4194304` | Maximum turn request body size accepted by the host. |
| `Aronia:Assistant:CacheTtl` | `5m` | Anthropic prompt cache lifetime: `5m` or `1h`. |
| `Aronia:Assistant:SendPersonalData` | `false` | Whether to include `[PersonalData]` field values in prompts sent to the model. |
| `Aronia:Assistant:RequestTimeout` | `00:05:00` | Timeout waiting for the provider's response to begin. |
| `Aronia:Assistant:StreamIdleTimeout` | `00:01:30` | Maximum idle time on a response stream before failing the turn. |
| `Aronia:Assistant:StreamTimeout` | `01:00:00` | Maximum time for one model answer, from when it starts. |

Each model sits under a key name of 1 to 40 letters, digits, dashes, or underscores. The model named `default` is used by default; if none is named `default`, the first model by name is used.

| Key (`Aronia:Assistant:Models:{name}:`) | Default | Purpose |
| --- | --- | --- |
| `Protocol` | *(required)* | `anthropic` (Messages API) or `openai` (Chat Completions). Not needed when the host registers its own `IChatClient` under the name. |
| `Model` | *(required)* | Provider model ID. Not needed with a registered `IChatClient` under the name. |
| `Endpoint` | Protocol's public API | Base URL, such as `https://api.openai.com/v1`. |
| `ApiKey` | `null` | Provider API key. Required for `anthropic`. Not needed with a registered `IChatClient` under the name. |
| `Effort` | `null` | Reasoning effort passed to the provider. |
| `MaxOutputTokens` | `8000` | Output tokens per model call (`256` to `128,000`). |
| `Weights` | `Input` `1`, `CacheWrite` `1.25` (`2` with `CacheTtl` `1h`), `CacheRead` `0.1`, `Output` `5` | Multipliers for counting each token type against `DailyBudget`. |
| `AllowPrivateNetwork` | `false` | Allows `Endpoint` on loopback or private networks. Always allowed in `development`. |

## Statistics (`Aronia:Statistics`)

Read by `Aronia.Statistics` (`AddStatistics()`); see [Turn on statistics](/docs/how-to/statistics). An out-of-range value prevents the host from starting.

| Key | Default | Purpose |
| --- | --- | --- |
| `Aronia:Statistics:Enabled` | `false` in `development`, `true` elsewhere | Enables recording counts. A database restored from another environment pauses collection until adopted, regardless of this setting. Reading always works. |
| `Aronia:Statistics:People` | `true` | Records page views, entrances, referring hosts, and visitor 404s. |
| `Aronia:Statistics:Search` | `true` | Records search terms, result counts, and result clicks. |
| `Aronia:Statistics:Bots` | `true` | Records bot fetches and bot 404s. |
| `Aronia:Statistics:FlushInterval` | `00:00:10` | How often buffered counts are written to the database (`1s` to `5m`). An abrupt shutdown loses at most one interval of buffered counts. |
| `Aronia:Statistics:MinTermSearches` | `3` | Minimum searches in the requested period before a term appears in reports (`1` to `1,000,000`). |
| `Aronia:Statistics:MaxTermsPerDay` | `1000` | Distinct search terms retained per site per day (`1` to `100,000`). Overflow counts group under "other". |
| `Aronia:Statistics:MaxReferrersPerDay` | `500` | Distinct referring hosts retained per site per day (`1` to `100,000`). |
| `Aronia:Statistics:MaxMissingPerDay` | `1000` | Distinct 404 URLs retained per site per day, separately for visitors and bots (`1` to `100,000`). |
| `Aronia:Statistics:SearchDays` | `90` | Days to retain search terms and clicks (`7` to `366`). |
| `Aronia:Statistics:MissingDays` | `90` | Days to retain 404 URLs (`7` to `366`). |
| `Aronia:Statistics:BotPageDays` | `90` | Days to retain per-page bot fetches (`7` to `366`). |
| `Aronia:Statistics:MonthsKept` | `25` | Months to retain page views, referring hosts, per-bot totals, and each bot's last fetch per page (`3` to `60`). |
| `Aronia:Statistics:KnownBots:{name}:Token` | `{name}` | Case-insensitive substring matched against `User-Agent` (`4` to `100` characters). Adds a bot or overrides the built-in entry with that name. |
| `Aronia:Statistics:KnownBots:{name}:Kind` | *(required)* | Bot category: `person`, `aiSearch`, `training`, `search`, or `other`. |
| `Aronia:Statistics:Forward:Url` | `null` | CMS origin for a [site-only host](/docs/how-to/site-only-hosts) to forward counts to. Setting this on a CMS host stops startup. |
| `Aronia:Statistics:Forward:Token` | `null` | Service token with the `statistics:collect` scope for a site-only host. |

Astro and TanStack Start front ends read the token from `ARONIA_STATISTICS_TOKEN` and the CMS origin from `ARONIA_URL`.

## Forms (`Aronia:Forms`)

Read by `Aronia.Forms` (`AddForms()`) and `Aronia.Forms.Razor` (`AddRazorForms()`); see [Add a contact form](/docs/how-to/contact-form). An out-of-range value prevents the host from starting.

| Key | Default | Purpose |
| --- | --- | --- |
| `DefaultRetentionDays` | `30` | Days a submission is kept when the form does not set its own number (at least `1`, at most `MaxRetentionDays`). |
| `MaxRetentionDays` | `365` | Most days a form can keep its submissions (`1` to `3650`). A form that asks for more gets this. |
| `EmailLinkOnly` | `false` | Sends recipients a link to the inbox without the answers. Requires `Aronia:Admin:Origin`. |
| `Forward:Url` | `null` | CMS origin a [site-only host](/docs/how-to/site-only-hosts) sends submissions to. Setting this on a CMS host stops startup. |
| `Forward:Token` | `null` | Service token with the `forms:submit` scope for a site-only host. Required with `Forward:Url`. |
| `Forward:Timeout` | `00:00:10` | How long a site-only host waits for the CMS (at most 10 seconds). |

## Project configuration (`aronia.json`) and CLI variables

`aronia.json` sits at the repository root, holds no secrets, and is committed to git:

```json
{
  "environments": {
    "local": { "url": "http://localhost:5280" },
    "production": { "url": "https://cms.example.com" }
  },
  "model": "MySite.Model",
  "seed": "seed/plan.yaml",
  "dev": { "host": "MySite.Cms", "web": "web", "webPort": 5181 },
  "codegen": {
    "output": "web/src/aronia.gen.ts",
    "graphql": { "documents": ["web/src/**/*.ts"] }
  }
}
```

`aronia.json` has no preview setting. The CLI and stdio MCP server print the preview link built by the host from `Aronia:Sites:{site}:PreviewUrl` (or the site's origin).

> **Note: A preview property in aronia.json is ignored**
>
> Any `preview` property from older files is ignored.

`dev` configures `dotnet aronia dev`. The [Aspire AppHost](/docs/how-to/aspire) reads `webPort` and `storage` from it too:

| Key | Default | Purpose |
| --- | --- | --- |
| `host` | *(required by `aronia dev`)* | Host project folder. |
| `web` | none | Front-end folder, if separate. |
| `webPort` | `5181` | Front-end port. |
| `pgPort` | `55432` | Postgres port on `127.0.0.1` for `aronia dev` (`--pg-port` overrides it). Must be 1 to 65535; an invalid value stops the CLI with `usage`/`badConfig`. Unused with SQLite storage. |
| `storage` | `postgres` | `postgres` starts a database container. `sqlite` starts none, because the host opens [its own file](/docs/how-to/sqlite). |

The [CLI](/docs/ref/cli) also reads these environment variables:

| Variable | Purpose |
| --- | --- |
| `ARONIA_ENV` | Default environment name from `aronia.json` (or a host URL) when `--env` is omitted. |
| `ARONIA_TOKEN` | Bearer token used for CI or scripts, overriding stored sign-ins. |
| `ARONIA_AGENT` | Set to `1` (or `true`) to force agent mode (agent token and per-client changeset) or `0` to force personal mode even inside a coding-agent environment. |
| `ARONIA_CONFIG_DIR` | Folder for stored credentials and per-project state. Defaults to `$XDG_CONFIG_HOME/aronia`, else the platform's application data folder. |
| `ARONIA_KEYCHAIN` | `1` (or `true`) or `0` to enable or disable storing token secrets in the OS keychain. Defaults to enabled unless `ARONIA_CONFIG_DIR` is set, in which case credentials stay in that folder. |
| `ARONIA_CONTAINER_CLI` | Container runtime used by `aronia dev` for Postgres (`podman`, `docker`, or a path). Defaults to `podman`, then `docker`, from `PATH`. |
| `ARONIA_DEV_HOST_NETWORK` | `1` (or `true`) or `0` to run the `aronia dev` Postgres container on the host network. Defaults to enabled for rootless Podman on Linux, whose published ports stall mid-sized results. |
| `ARONIA_COMMAND` | Command prefix printed by the CLI in hints and fixes. Defaults to `dotnet aronia` when run as a .NET tool, else `aronia`. The `aronia-cms` npm wrapper sets it to `npx aronia-cms`. |

`Aronia.Testing` also reads test environment variables, including `ARONIA_TEST_PGVECTOR` (a pgvector server you run) and `ARONIA_TEST_PGVECTOR_IMAGE` (default `docker.io/pgvector/pgvector:pg18`). [The Aronia.Testing reference](/docs/ref/testing) lists them all.

Source: https://getaronia.com/docs/ref/configuration
