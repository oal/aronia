# 09 Security

M8-A (v1) added built-in users with passkeys, optional passwords,
identity providers in general, invitations and recovery by email, and users and roles as operations (as built,
below); M8-B1 the rest of the OAuth server (dynamic registration, remembered consent, connections as operations, the
device flow, service clients); M8-B2 approvals, step-up and the environment policy's approval rules (as built,
below). The principles below hold for all of these.

## Principles

1. **One enforcement point.** Authorization, validation and safety policies run in the domain core, inside the
   operation executor. They hold for every surface (API, CLI, MCP, admin, modules) by construction. Hundreds of
   scattered permission checks, and re-implementations of rules that a CMS enforces only in its edit UI, are the
   counter-examples.
2. **Boundaries live on the server.** Client-side checks are for convenience and confirmation only.
3. **Least privilege for agents.** Effective rights are the intersection of the user's grants, the token's scopes
   and the client's policy.
4. **Secure defaults, not secure options.** Hardening that is only documented as configuration is on by default.

## Identity

[ADR 0011](../adr/0011-identity.md).

- **Built-in users.** A minimal user store with **passkeys first**, using ASP.NET Core Identity's passkey support.
  Passwords are optional per installation. TOTP comes after v1, since OIDC providers already cover multi-factor
  sign-in. Invitations and recovery go by email.
- **OIDC sign-in.** Entra ID, Google, Okta, Keycloak and others, configured in code or configuration. Claims map to
  roles, users can be provisioned just in time, and an installation can be OIDC-only.
- **As built (M8-A):** `AddIdentity()` (or `AddMcp()`) serves both, and the domain core holds their rules
  (`UserAccounts`, `users.*`); `Aronia.Identity` does the cryptography and the pages.
  - **Users** are keyed by their id, which grants are keyed by: the email in lower case (invitations, recovery, and an
    identity provider's email when it is verified), or a provider's subject without a trusted email (never an
    email-shaped subject: that could pose as the address, so such a sign-in is refused). `Aronia:Access:Grants` names
    its users the same way: an email-shaped user in lower case (`Kari@Example.com` grants `kari@example.com`), a
    subject exactly; two grants of one user (two spellings of an address, or a grant whose `User` another grant's name
    already is) are refused at startup. A user is `invited` until they first sign in, then `active`;
    `disabled` users sign in nowhere (passkeys, passwords and providers alike), and disabling one revokes their tokens
    (and the tokens made with them), connections and sessions at once. **Deleting a user excludes their own writes**
    (M8-B1, extended in M8-B2): every write a user makes through the operation executor, and each chunk of a run they
    started, holds a shared advisory lock on the user (taken before its first write); `users.delete` and `users.disable`
    take it exclusively first, so they wait for the user's writes in flight and then remove or revoke what they made; a
    write that gets the lock after they committed finds the token it came with gone or revoked and is refused
    (`unauthenticated`/`tokenRevoked`). **A change of what someone may do excludes their writes the same way**: setting their
    roles, inviting them again with others, a provider's sign-in that changes their mapped roles, and a recovery that replaces
    their ways in. What they were writing finishes first, and what comes after goes by the rights left, so nobody gives
    themselves back what was just taken from them; of two administrators who take each other's roles at once, one does. So on
    Postgres a role change waits for the person's running write, as disabling them does. **A request goes by its token as it is once its body has arrived**, however long that took:
    its expiry, its revocation, its user and their grants (a service's roles), on every surface that reads a body (the
    Authoring API, uploads and plans, `/mcp`, the assistant, statistics). The executor asks again for every operation
    (`TokenAuthenticator.CurrentAsync`), so no endpoint has a rule of its own; only the rights are read anew, narrowed by the scopes
    the request came with, and what else narrows the actor (its client, session, changeset, withheld personal data) stays. A host that
    replaces the sign-in (`IAuthoringAuthenticator`) and gives a token's actor less than the token does so with its scopes, which
    are kept, never with its permissions alone, which are read anew.
    A write reads them from the database as its transaction begins, so what another host changed counts at once. A read
    goes by the first look for as long as a new request with the same token would there: up to 10 seconds from when it was read, never past the
    token's expiry, and not after this process changed a token or a user's access
    ([02](02-architecture.md#processes-and-roles)). The Query API looks at its tokens after the body. Deleting and disabling both cancel the user's runs that haven't ended (queued ones at once, running
    ones at their next chunk, which also checks its actor again). The authorization server takes the user's shared
    access lock and locks the user's row (`FOR KEY SHARE`) before it claims a code, refresh token or device code or
    answers a consent page, and looks again there whether the user is disabled, in the lock order
    of [ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#lock-order-as-built-m8-b2-changeset-rows-m9-b1-placement-locks-m14-a3) (user, then the
    connection and its grants, then tokens), so a request racing the deletion or a disabling either issues first (and is
    revoked with the rest) or finds nobody to issue for (`access_denied` at the consent, `invalid_grant` at the token
    endpoint); a deadlock or serialization failure there is retried once and then answered `temporarily_unavailable`
    (503), never a 500. **Nothing acts through a stored actor without checking it again**
    (M8-B2, `StoredActors`): a run's chunk, a scheduled changeset when it comes due and an approval when a publish counts
    it re-read the actor in the transaction that acts: the user's row must be the one they acted with (not deleted, nor
    deleted and invited again), not disabled, the token they acted with not revoked (one that merely expired still
    counts: scheduling outlives a sign-in; revoked after it expired, it doesn't), and their rights are read again (grants narrowed by the stored scopes) and
    enforced: a run authorizes its operation's input again in every chunk and before its publish (the policy, as for a
    call, `IRequiresPermissions` included; M8-C), so a user demoted mid-run (an editor made a viewer, or an author when
    the plan publishes) writes no further chunk and publishes nothing, the run failing with the refusal (audited as
    `operation.refused`); a service must still have its token or its service client. A scheduled changeset whose scheduler can't act any more
    fails when due (`changeset.failed`, the problem recorded, its drafts kept, as for any scheduler who lost their
    rights) instead of publishing; someone who can schedules it again. What acts counts on that token until it commits
    (`IOperationStore.RelyOnTokenAsync`): one revoked since the check makes the transaction start over, and the check then
    refuses it, so nothing commits as a token whose revoke has already been answered. A
    personal or OAuth token made while the user's row existed names the row's creation time (`details.userSince`) and
    works only while that row does: a user deleted and invited again never inherits an old token. **The same person by email:** a sign-in through an
    identity provider is the user its subject is linked to; else the user whose id is the provider's trusted email
    (verified, or trusted by that provider's `TrustEmailWithoutVerification`), and the subject is linked to them from then
    on, **but only when that user has no way to sign in yet** (invited and not joined, or created for an address granted
    in configuration). A user who already signs in another way (a passkey, a password, another identity provider) is
    refused with a page that tells them to sign in the way they usually do, without saying which (M8-B1): a second
    provider vouching for an address must not take over an account its owner secured otherwise. A provider whose
    addresses are the organisation's own (its workforce directory) can set `LinkByEmail: true`, and then its trusted
    email signs in (and links) that user whatever else they sign in with, as M8-A did for every provider. A provider whose
    emails aren't trustworthy must not trust them. **A bare subject never finds an existing user** (M8-A2): subjects are unique per provider only, so
    without a link or a trusted email a sign-in only ever creates a new user keyed by its subject (with just-in-time
    provisioning), and is refused when a user with that id exists already (another provider made it, or it was granted
    by subject before anyone signed in) or when provisioning is off. The profile (name, email) is recorded only from a
    provider linked to the user. A subject granted in `Aronia:Access:Grants` goes to the first provider that provisions
    it: with several providers that provision users without trusted emails, grant roles through `users.setRoles` after
    the first sign-in instead.
  - **Passkeys** use ASP.NET Core Identity's passkey handler (`PasskeyHandler<T>`, .NET 10) over our own store (explicit
    SQL; only the read side of `IUserStore`/`IUserPasskeyStore` is implemented, and every write goes through the domain
    core). User verification and discoverable credentials are required (signing in names no user); the relying party
    is `Aronia:Identity:Issuer`'s host (the request's in development without one); the answer's origin must be the
    issuer's and the request's own `Origin`, never from a frame. The ceremony's state stays on the server (on the
    authorization request, or the invitation or recovery flow) and is used once (cleared before the answer is
    checked, so an answer can't be replayed). Attestation statements aren't verified (`none` is accepted): a passkey
    proves possession, not a device model.
  - **Passwords** are off by default (`Aronia:Identity:Passwords`): ASP.NET Core Identity's hasher (PBKDF2 with
    HMAC-SHA512), at least 12 characters, a lockout after 5 failures for 15 minutes, 20 attempts per IP in 15 minutes.
    An unknown address, an address without a password, a wrong password and a locked account (with the right password too)
    get the same answer for the same hashing work, which is done before the user is locked (attempts made at once don't wait for each other's), so the page doesn't say which addresses are users. That answer tells everyone
    that a password stops working for a while after several failed attempts, and names the recovery link. TOTP stays after v1.
  - **A provider sign-in that fails** shows a message of the host's own, in the person's language. What the provider said goes to the host's log only.
  - **The per-flow throttles count one at a time.** Attempts under one key made at once (password attempts, recovery
    requests, device codes, registrations) wait for each other to be counted, on both storages, so a limit is the number it
    says however the attempts arrive. The cap on unused registered clients is held the same way
    ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md)).
  - **Invitations** (`users.invite`, `users.manage`; granting roles with it needs `roles.manage`) create the user and
    queue a link emailed by the `users.recovery` job (`/auth/invitation?token=`, 32 random bytes, only the SHA-256
    stored, 7 days, single use, replaced by a new invitation); the page registers a passkey (or sets a password where allowed) and signs the person in. At most
    5 invitations to an address an hour (`rateLimited`/`tooManyEmails`). An OIDC-only installation
    (`Aronia:Identity:BuiltInUsers: false`) emails no link: the invitee signs in through the provider, and their
    verified email finds the invited user (with `Provisioning: false` too). **An invitation ends at its person's first
    sign-in**, whichever way they signed in: it lets in someone who has no way in yet, and the page then says to sign in
    as usual. Asking for a recovery link, which anyone can do for any address, doesn't end it.
    **A recovery link someone asked for themselves ends the same way**: once they have signed in after it was made, they
    have a way in, and the page says to ask for a new one if it is still needed. **An administrator's doesn't**: it is there to
    replace the person's ways in, whoever is using them, so it works, and its queued email is sent, whether anyone signs in
    meanwhile. It ends when it is used, expires, is replaced by another administrator's, or its user is disabled, deleted or linked to a provider.
  - **One link, one way in.** Completing an invitation or a recovery link ends the person's other unused ones, and the
    emails to them that are queued, except an administrator's recovery link, which only completing one of an administrator's ends;
    nor does asking for a link on `/auth/recover`, which anyone can. Disabling a user ends theirs too, so enabling them again brings none back:
    `users.recover` makes a new one. What someone asked for on `/auth/recover` a moment before and the job hasn't taken up yet
    is still answered, to the user's own address.
  - **Links handed back** (`delivery: link` on `users.invite` and `users.recover`): the link is the credential and
    email only carries it, so a host without an email sender (or an administrator who would rather pass it on in
    person) gets the link in the operation's result instead: the same single-use link, valid for
    `Aronia:Identity:HandedLinkLifetime` (24 hours: it passes through a clipboard or a terminal, not a mailbox), no email.
    Because whoever holds it signs in as the address, the rules are stricter than for an email: only a person takes one
    (an agent's or a service's token is refused, `refused`/`personRequired`, so the link never lands in a transcript or
    a CI log; the agent flag is self-reported, so this guards against accidents, while the permission rule below is the
    boundary); it is confirmed with the dry run's token first (`needs_confirmation`, and a dry run carries no link);
    and the actor must hold every permission the address will have, configuration grants included, also for an address
    without a user yet (an email would have kept the first administrator's address with its owner; a link handed to
    someone with `users.manage` alone must not make them an administrator). The result is never stored with the link:
    a result implementing `IShownOnceResult` is kept without its secret wherever the executor keeps results for a retry
    (idempotency keys, a confirm token's claim), so a replay answers without it. Every result with a secret does so: new
    tokens and preview tokens (their link, which carries the token, included), service clients' secrets and webhooks'
    signing secrets. A caller whose first answer was lost makes another and revokes that one. Events record the delivery
    (`user.invited`'s `delivery`, `user.recoveryLinkMade`), never the link. The CLI's `aronia users invite --link` and
    `aronia users recover --link` print it, `--open` opens it in the browser (to set up your own passkey); the admin's
    People page shows it with a copy button.
  - **An administrator's recovery link** (`users.recover`, `users.manage`): for a person who can't sign in, by email
    (1 hour, the recovery email worded as coming from the administrator) or handed back (above). It acts on the user's
    access, so the actor needs every permission the user holds (as for disabling them); a disabled user, a user without
    an email address, or one linked to an identity provider (unless `Recovery:AllowLinkedUsers`) gets none, and an
    address granted roles in configuration without a user yet gets one created, as recovery by email does. The link is a
    recovery link, but one someone else made: using it always replaces the person's other passkeys and password and
    revokes their tokens, connections and sessions (the page says so instead of offering it), so a link an administrator
    took for a peer can't add a passkey beside theirs and act as them unnoticed (approving under four-eyes, say); the
    notice email goes out where a sender exists. A pending invitation goes when the recovery link is made.
    At most 5 an hour per user. A link the local developer made (an invitation or, since this, a recovery link) works on
    a development host only.
  - **The host's `recovery-link` command** (`AroniaBootstrap.IssueRecoveryLinkAsync`, exposed by the sample and the
    template as `recovery-link <email>`): runs startup, then `users.recover` with `delivery: link` as Aronia itself and
    prints the link. Whoever can run host code on the server holds everything already, so it needs no confirmation:
    it is how the first administrator of a host without an email sender gets a passkey (their address granted in
    `Aronia:Access:Grants`), and how someone locked out gets back in. The link starts with
    `Aronia:Identity:Issuer`, which the command needs in development too (there is no request to take the address
    from).
  - **Recovery** (`/auth/recover`): anyone can ask; the answer is the same whether the address is a user. The request
    only records it (`recovery_requests`, with the issuer the link will point at) and queues a run of the
    `users.recovery` job, the same work for every address; the job (the worker's scheduler, M8-A2) looks the address up,
    makes the link and sends the email after committing it, outside any request or transaction, so neither the answer,
    its timing nor a mail server's failure says whether the address is a user (a failed send fails the job's run, is
    logged, and the person asks again). Invitations and administrator recovery links are queued in the same table by
    their operations, after their writes, and sent by the same job after commit; the link is made by the job, never
    stored before it is made, and a send that fails is logged (the administrator tries again). A link (1 hour, single use) goes to an enabled user's address, at most 3
    requests an hour per address (more are dropped silently) and 10 requests an hour per IP (refused). **Users linked
    to an identity provider don't recover by email** by default: their provider decides who they are (its multi-factor
    and conditional access rules, its offboarding), so a mailbox alone must not give them a passkey here. No link goes
    to them (the answer is still the same), and a recovery link stops working once its user is linked to a provider;
    `Aronia:Identity:Recovery:AllowLinkedUsers: true` allows it per installation. The page registers a new passkey (or
    password) beside the others: **recovery revokes nothing silently.** Only when the person ticks "also remove my other passkeys and sign out everywhere else"
    does it remove the other passkeys and the password and revoke their tokens, connections and sessions. Either way a
    notice goes to the address, and `user.recovered` records which. An address with a role in `Aronia:Access:Grants`
    but no user yet gets a link too, which creates the user: that is how an installation's first administrator sets up
    their passkey. With jobs off (`Aronia:Jobs:Enabled: false`) no queued account email goes out, and `users.invite`/`users.recover` by email answer `unavailable`/`emailUnavailable` (handed links still work).
  - **Language** (M11-D, [13](13-admin.md#choosing-the-language)): the host's pages (sign-in, consent, the device
    sign-in, invitation, recovery, step-up, the done and error pages) and its emails are in English or Norwegian
    Bokmål, from .NET resources (`HostText`). A page is in the person's preference when it knows the person (a
    session's user, an invitation's or recovery link's user), else the browser's `Accept-Language` among the shipped
    languages (`no` and `nn` choose `nb`), else English, and says so in `<html lang>`. An invitation email is in the
    invitation's language (`users.invite`'s `language`, which became the person's preference), a recovery email and the
    "your sign-in changed" notice in the person's preference (the request's language isn't stored with a recovery
    request, so without a preference they are English); each is sent with `Content-Language`. Messages meant for a
    developer stay English: client metadata problems and the JSON errors of the token, revocation, registration and
    session-token endpoints. Emails are plain text.
  - **Throttles behind a proxy.** The per-IP throttles (recovery requests, password attempts) key on the connection's
    remote address. Behind a reverse proxy or load balancer every request comes from the proxy, so one client could
    exhaust the limit for everyone; the host must take the client's address from `X-Forwarded-For`, trusted only from
    known proxies, named in configuration:

    ```json
    { "Aronia": { "ForwardedHeaders": { "KnownProxies": ["10.0.0.10"], "KnownNetworks": ["10.0.2.0/24"] } } }
    ```

    (`Aronia__ForwardedHeaders__KnownProxies__0=10.0.0.10` in the environment). With either set, `AddAronia` puts ASP.NET
    Core's forwarded headers middleware first in the pipeline (a startup filter), applying `X-Forwarded-For` and
    `X-Forwarded-Proto` from those addresses only; an entry that isn't an address (or a CIDR network) is a failure in
    the startup configuration report ([02](02-architecture.md#hosting)).
    The sample host and the template take it from there; a host that configures the middleware itself leaves the key
    unset. Don't use ASP.NET Core's `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` instead: it clears the known proxies and networks, so it
    trusts `X-Forwarded-For` from anyone who can reach the host directly, and a client can then pick a new address per
    request past the throttles and rate limits. The production rehearsal (`scripts/stress/rehearsal.sh`) checks that a
    spoofed `X-Forwarded-For` sent straight to the host, not through the proxy, still counts against the sender's
    network. The general rate limits (M10-A, [06](06-api.md#rate-limits)) key
    anonymous requests on the same address, so they need it too: without it every client behind the proxy is one
    network, and since M10-B a loopback request carrying forwarding headers is never exempt. A request whose forwarding
    headers nothing applied (its sender isn't a known proxy, or the header is `Forwarded`, which isn't read) counts as
    the sender's own network. Outside development the host logs one warning the first time it sees such a request (an
    `X-Forwarded-For`, `X-Forwarded-Proto` or `Forwarded` header still on the request), on any endpoint and whether or
    not rate limits are enabled, naming the address and the key to set: add it to `KnownProxies` (or `KnownNetworks`)
    if it is the proxy; otherwise a client sent the header itself and it was ignored. The warning isn't repeated, so a
    visitor can't fill the log by sending the header.
  - **Upgrading from M7.** Built-in users are on by default (`Aronia:Identity:BuiltInUsers`), so an M7 deployment
    that signed people in through one provider now shows a sign-in page (passkeys, and a button for the provider)
    instead of going straight to the provider, and the recovery page offers the first-administrator path (an address
    granted in `Aronia:Access:Grants` with no user yet). `Aronia:Identity:BuiltInUsers: false` keeps M7's behaviour:
    straight to the provider, no passkeys, no recovery.
  - **Sessions:** signing in on the host's pages (a passkey, a password, a provider, an invitation or recovery link, the
    local developer) starts a session in the session cookie (`HttpOnly`, `SameSite=Strict`, Secure over https,
    12 hours; only the hash of its secret is stored, in `user_sessions`) that records how (`passkey`, `password`,
    `oidc:{provider}`, `local`) and when the person signed in, and (M8-B2) when it last stepped up. The cookie is
    `aronia_session`, or `Aronia:Identity:SessionCookie` when set (used as it is, in every environment; blank is unset;
    a `__Host-` or `__Secure-` prefix is refused, since the cookie is Secure over https only, and so is a name of
    Aronia's other cookies). "Over https" is the request's scheme or the issuer's: with an https `Aronia:Identity:Issuer` every
    cookie of these pages is Secure, also where a proxy that ends TLS isn't named in `Aronia:ForwardedHeaders`. Browsers keep
    cookies per host name, not per port, so in development (without the setting) a request on a port other than 80 or
    443 gets the request's port in the name (`aronia_session_5280`): two hosts on one machine (`http://localhost:5280`
    and `http://localhost:5380`) then don't sign each other out. The other identity cookies that aren't per flow (the
    recovery and device pages' form cookies, `aronia_recover` and `aronia_device`) take the port the same way in
    development, as would the external sign-in cookie (`aronia_oidc_external`), which sign-in never writes (a provider's
    sign-in ends by binding the user to the request). Development sessions kept under the plain `aronia_session` before
    this naming are ignored: developers sign in once more. A name is no boundary: anything served on the
    same host name, on any port, can read these cookies whatever they are called; a separate host name is. Sessions never
    authenticate the APIs directly: a page on the host gets a short-lived bearer token bound to its session
    (`POST /auth/session/token`, [ADR 0025](../adr/0025-the-admin-calls-the-authoring-api-with-session-bound-tokens.md)).
    Its answer carries the session's CSRF value (`csrf`, derived from the session's stored hash, never a cookie), which
    **sign-out** (`POST /auth/signout`, M8-C: same origin, JSON `{ "csrf" }` or a form) needs: the session is revoked,
    the session-bound tokens issued for it (and the tokens made with those) expire at once, the cookie goes, and the
    answer is 204 (also without a session). They expire rather than being revoked (M9-A): a revoke says a credential may
    have been stolen and voids what was done with it (an approval, below); leaving a session doesn't.
  - **A person's own passkeys** (M8-C, the review UI's passkeys page): `passkeys.list` (any token of the user: their
    passkeys and how else they sign in), and, only from a session on the host's pages, `passkeys.beginRegistration`
    and `passkeys.register` (WebAuthn creation options kept on the session and used once; the same relying party and
    origin checks as the invitation page, through `Aronia.Identity`'s `IPasskeyCeremonies`) and `passkeys.delete`.
    Adding one needs a step-up within `Aronia:Approvals:StepUpWindow`, as removing one does. A fresh sign-in alone is
    never enough (M9-A), not even for a person with no passkey yet: a passkey is a step-up from then on, so one
    registered on the strength of a password, or of a provider sign-in that didn't meet the provider's multi-factor rule,
    would turn a phished password or a hijacked provider session into a lasting second factor. A person's first passkey
    comes from an invitation or recovery link (they prove the mailbox, or an administrator holding every permission they
    get vouches for them by handing the link over; recovery is refused for provider-linked users unless allowed), or, for a provider-linked person, from a session the provider's multi-factor rule stepped up
    (`StepUpAmr`/`StepUpAcr`); a password-only person without a passkey gets one through recovery. Removing the last way to sign in (no other passkey,
    password or identity provider) is refused (`refused`/`lastSignInMethod`, explaining that only a recovery link: by
    email where the host sends it, from an administrator, or with the host's `recovery-link` command, gets the person back
    in) unless `allowLastSignInMethod` says so. `user.passkeyAdded` and
    `user.passkeyRemoved` are audited.
  - **Removing a passkey ends what it signed in.** A session records the passkey it was started with and the one it last
    stepped up with (`user_sessions.passkey`, `step_up_passkey`). `passkeys.delete` ends every session of the person that names it in
    either place, as signing out there would: its session-bound tokens, and the tokens made with those, expire at once, and approvals
    given in it stay. The session it is removed from stays when it was started another way, also where it was stepped up with this
    passkey: whoever removes it is there. Where that session was itself started with it, it ends too (`signedOut` in the answer, `current` on the
    passkey in `passkeys.list`), as whoever else has the passkey could have started it; the page says so before it asks. Connections
    (the CLI, MCP) aren't sessions: they stay, and are ended on the connections page. A session started with a passkey before sessions recorded which names none, so it is
    taken for every passkey's: removing any of the person's passkeys ends it. Recovery's "remove my other passkeys and sign out everywhere else", and every recovery link someone else
    made, revoke all the person's sessions, connections and tokens (above), so they needn't ask which passkey was whose.
  - **Identity providers:** `Aronia:Identity:Providers:{name}` (`Authority`, `ClientId`, `ClientSecret`, `Scopes`,
    `DisplayName`, `TrustEmailWithoutVerification`, `LinkByEmail` (default off, above), `Provisioning` (just-in-time provisioning, default on), `RoleClaim`
    and `RoleMappings` (claim values to roles), and the step-up rule `StepUpAmr`/`StepUpAcr`/`StepUpAnySignIn` (below:
    a provider that sends no second-factor claim never steps up by default)), each its own OpenID Connect scheme with its callback at
    `/oauth/callback/{name}`. M7's `Aronia:Identity:Oidc` still works unchanged: it is the provider named `oidc`, with
    its callback at `/oauth/callback`, so existing registrations keep working. A provider that maps roles replaces its
    grants (source `provider:{name}`) with what the claims map to at each sign-in, so leaving a group takes the role
    away at the next one, and outside the session it started such a role counts only for a while after it
    ([below](#mapped-roles-and-connections)). `Aronia:Identity:BuiltInUsers: false` makes an OIDC-only installation.
  - **The pages** (`/oauth/signin` for an authorization request: a passkey, a password where allowed, a button per
    provider, and the local developer in development over loopback without a provider; with one provider and no
    built-in users, the browser goes straight to it; `/auth/invitation`, `/auth/recovery`, `/auth/recover`,
    `/auth/done`) are server-rendered with the consent page's hardening: no-store, `frame-ancestors 'none'`, a strict
    CSP whose one script (the passkey ceremony) is allowed by hash and whose styles come only from the host's own
    stylesheet (`style-src 'self'`, `/auth/assets/pages.css`, since M12-B), `connect-src 'self'`, posts checked for
    same origin and a CSRF value bound to the request or flow, which is bound to the browser by a cookie
    (`SameSite=Strict` for flows and sessions, `Lax` for the OAuth request, which comes back from a provider).
  - In development without `Aronia:Identity:Issuer`, the identity endpoints answer only a loopback `Host` (421
    otherwise), so a page that rebinds its own name to 127.0.0.1 can't reach the local developer's sign-in.
  - Email goes through `IEmailSender` (core): the development sender (log, memory, `.eml` files in
    `Aronia:Email:Directory`) in development, SMTP (`Aronia:Email:Smtp`, MailKit) when a host is set; without a sender,
    invitations and recovery by email are unavailable (`unavailable`/`emailUnavailable`); links handed back
    (above) and the host's `recovery-link` command still work.
- **An OAuth 2.1 authorization server** of our own, over the token store ([ADR 0023](../adr/0023-v0-authorization-server-over-the-token-store.md): built minimal in M7, kept and extended for v1):

  | Client | Grant |
  |---|---|
  | The admin and the approval page | A session on the host's pages, then session-bound tokens ([ADR 0025](../adr/0025-the-admin-calls-the-authoring-api-with-session-bound-tokens.md)) |
  | The CLI | Authorization code + PKCE on a loopback redirect, or the device flow |
  | MCP hosts | Authorization code + PKCE, registered through CIMD or dynamic registration ([08 Agents](08-agents.md#sign-in)) |
  | CI and services | Client credentials, or service tokens |
  | People's scripts | Personal access tokens (`aru_…`), with scopes and an expiry |

  As built (M8-B1; the protocol details are in [08 Agents](08-agents.md#sign-in)): every row but the admin's works; the
  admin's server side (the session sign-in and session-bound tokens) came with M8-B2, its pages (the review and
  approval UI at `/admin`, `Aronia.Admin`) with M8-C. MCP
  hosts register through CIMD or dynamic registration (public clients, redirect URIs on loopback or the
  `Aronia:Identity:Registration:RedirectHosts` allow-list, capped, unused registrations removed by the
  `oauth.registrations` job); the CLI signs in through the browser or with the device flow (`aronia login --device`; the
  CLI is the only client offered device codes, since a code shown on one screen and entered on another can be phished);
  consent is remembered within a connection for https redirects only; connections are listed and revoked with
  `connections.*` (another user's only with `tokens.manage` and every permission they hold).

  **Service clients and service tokens.** Both stay, for different needs. A service token (`ars_`, `tokens.create` with
  `kind: service`) is a long-lived bearer secret: simple, but whoever holds it holds it until it expires or is revoked,
  and it travels on every request. A service client (`clients.create`) is an OAuth confidential client: its secret
  (`arcs_`, hashed like every secret here) goes only to the token endpoint (`client_secret_basic` or
  `client_secret_post`), which issues hour-long `aro_` access tokens for the Authoring API, so a leaked access token is
  short-lived, a pipeline speaks plain OAuth (any client credentials library works), and rotating the secret
  (`clients.rotateSecret`) revokes the tokens issued with the old one at once. Both act as a service whose roles may
  grant only permissions their creator has, narrowed by their scopes, and both need `tokens.manage`. An agent or the
  assistant may register and rotate clients. A service client one of them registers is an agent's too: its metadata
  carries the agent mark, shown as `agent` on `ClientView`, and every token the client credentials grant issues for it
  is an agent's token, so it is refused every `NoAgents` operation whatever the client's roles and scopes. An agent or
  the assistant may rotate only a client an agent made; for any other client `clients.rotateSecret` refuses
  `refused`/`agentNotAllowed` before anything changes and says a person must rotate it. A person may rotate any client,
  and rotating an agent's client leaves it an agent's; a person's client is no agent. A service client acting with its
  own access token creates no tokens and no clients (M8-B2, `refused`/`serviceClient`): what it made would outlive its
  secret's rotation and its deletion. It may make preview tokens (`preview.createToken`), which never outlive the access
  token that made them and are revoked with it. Prefer a service client for CI and services that can do the client
  credentials grant; a service token for scripts that can't.

- **Tokens.**
  - Authoring API access tokens are opaque reference tokens, stored hashed, validated with a short in-process cache.
    Revoking a connection therefore takes effect within seconds.
    The cache holds at most 10 000 validated tokens per process and starts over when it is full, which only means reading
    a token again.
  - Typed prefixes (`aru_` user, `ars_` service, `arr_` read, `arp_` preview, `aro_` OAuth access, `aror_` OAuth
    refresh) make leaked tokens recognisable to secret scanners.
- **Data Protection keys and signing keys** (preview tokens, image signatures, confirm tokens) are stored in
  Postgres for multi-instance deployments and rotate on a schedule. As built (the v0 gap phase): `AddAronia` points the
  ASP.NET Core Data Protection key ring at `data_protection_keys` (`AroniaXmlRepository`, explicit SQL through the
  platform store) unless the host configured a repository of its own (`PersistKeysToFileSystem` and the like are kept),
  and Data Protection's own schedule rotates the keys (90 days). Startup warms the ring after the system migrations:
  under an advisory lock, a host whose ring has no key active now (by the system clock, which Data Protection uses)
  creates one, so replicas starting together against an empty ring share one key instead of creating one each. The
  keys are stored as Data Protection writes them,
  unencrypted at rest unless the host adds an encryptor (`ProtectKeysWith…`), so the database is their trust boundary,
  as it is for token hashes. The signing keys in `system_keys` (cursors) are shared the same way.
- **As built (M3, the v0 subset):**
  - `tokens.create` issues personal access tokens (`aru_`, for the caller; default 90 days, at most a year), and, with
    `tokens.manage`, service tokens (`ars_`, with roles of their own) and read tokens (`arr_`, for one site);
    `preview.createToken` issues preview tokens (`arp_`: a stack of changesets, optionally the shared drafts, one
    site, at most 24 hours; since M24, a token for what is published only (M24-A1), and one for a published changeset's
    [version overlay](06-api.md#comparing-a-changeset-m24) (M24-B1), each under the same rules and reading no more than a reader of
    the changeset's versions already may; like every preview they read as a reader admitted to every visibility, with today's
    visibility on both sides of a compare). They also carry one language for their reads' labels and field hints: the
    one `preview.createToken` was given, else the creator's stored `users.language`. Secrets are 24 random bytes, shown once; `api_tokens` keeps their SHA-256, a display
    prefix, scopes, expiry and last use (updated at most once a minute). `tokens.list` and `tokens.revoke` work on your
    own tokens, or everyone's with `tokens.manage`. A token can't carry a scope the token creating it lacks. A token
    can't mint tokens unless it has `tokens.manage` (a person signs in for that: the local identity, OIDC from M7), so
    a token can't renew itself; a personal token created with a token never outlives the token that made it (the
    default expiry is capped at the creator's, a later one refused), except the first-party CLI's agent token, which
    is capped at its sign-in connection's end rather than the hour-long access token that minted it, so it lives as
    long as that connection; an agent's tokens are always agents' tokens; and a service token's roles may grant only
    permissions its creator effectively has, so `tokens.manage` can't become `admin` through them. Every token created
    with a token, whatever its kind, records the token that made it (`details.parent`); revoking a token
    (`tokens.revoke`, or the OAuth revocation endpoint) revokes every token made with it, recursively. A session's
    tokens and every token made with them expire when the session ends (sign-out). Disabling or deleting a user, and a
    recovery's "remove my other passkeys and sign out everywhere else", revoke every token made with any of their tokens
    (personal, OAuth, session-bound, service and read). Personal and preview tokens never outlive the token creating
    them (their expiry is capped at its), except the CLI's agent token above; service and read tokens are long-lived by
    design (no default expiry) and can outlive a creator that merely expires, but are revoked when the creator is revoked
    or its connection, session or user ends. Token creation and every token revocation take one transaction-scoped token
    lock (per schema; SQLite's single writer is the same lock) before reading the creator or snapshotting the revoke:
    a revoke that comes second waits for a creation in flight and then sees and revokes the new token; a creation
    that comes second sees the creator revoked or expired and is refused. Tokens made by a person's token before
    `details.parent` was recorded (and tokens made with a service token before then) are found through `created_by`
    (`api_tokens_creator`) when the person's access is revoked (disable, delete, recovery) and for service-token
    chains; per-token revoke, sign-out, site removal and client revocation find only recorded
    parent/authorization/session lineage for those legacy rows.
  - Personal access and service tokens authenticate on the Authoring API, validated in the domain core with a
    10-second in-process cache (revoking drops it at once on the replica that revoked). Read and preview tokens are
    refused there; the Query API enforces them from M4. Preview tokens are opaque stored tokens, not signed ones.
  - A token carries its client's name and whether the client is an agent, so the per-client changeset is keyed by
    the token's client; a service client's client credentials token takes the client's agent mark. The self-reported
    `Aronia-Client`/`Aronia-Agent` headers count only with the development token.
  - The local developer identity: `Aronia:Authoring:DevelopmentToken` (development, loopback), and
    `POST /api/authoring/v1/auth/local`, which in development over loopback issues a personal access token for the
    local developer (for `aronia login --env local`, M5, and for the CLI signing in by itself on a loopback host,
    [08](08-agents.md#install-and-connect)). Elsewhere it is `refused`/`localIdentityNotAllowed`, which is also all
    that keeps the CLI from replacing a stored token there: the CLI never decides on its own that a host is a
    development host.
    **Nothing created by or acting as the local developer works outside development** (M10-C1, completed in M10-C2), so
    a development database restored on a staging or production host grants nothing through it: every token that is the
    local developer's (personal, agent, OAuth, preview), that it made (service and read tokens) or that was made through
    one of those (stamped `localDeveloper` in the token's details), and every service client it registered (its client
    credentials tokens), is refused there, on the Authoring API, the remote MCP server and the Query API alike
    (`unauthenticated`/`invalidToken`). Stored work checks the same (`StoredActors`): a changeset the local developer
    scheduled fails when it is due (`changeset.failed`, `unauthenticated`/`tokenRevoked`), a run it started stops, and
    its approvals don't count; a host that isn't a development host voids them at startup for good (their `voided_at`,
    a `voided` step in the history), as a revoke does, so they don't count again even once a development host opens
    the database. What else it stored is ignored there too (M10-D): a role grant the local developer (or a credential
    made through it) stored (`grants.local_developer`, with who granted it in `granted_by`) gives nothing outside
    development, and `users.get` and `users.list` there don't show it; an administrator of that host assigning the role
    again (`users.setRoles`, within their own permissions, as for any new role) makes the grant theirs, and it applies.
    An invitation it sent (`user_links.local_developer`) can't be accepted there (the link's page says to ask for a new
    invitation); inviting again sends one that can. The host's startup warning lists both. A session it started in
    development signs nobody in there, and its user id holds no permissions. No identity provider signs anyone in as it
    either: a subject that is an id Aronia uses itself (`local-developer`, `system`, `system:…`, `service:…`,
    `deleted-user:…`) never becomes a user's id. Tokens and service clients
    made through a chain of its credentials before M10-C2 stamped them (a token's parent, a service token's or service
    client's own tokens, a client a service registered) were stamped (once, when the stamp was introduced), which also took each existing
    grant's granter from the event log (`user.rolesChanged`). Host code passing an actor to the executor itself is
    trusted as it is; on a host without a person yet, host code issues the first user's token (below,
    `AroniaBootstrap.IssueUserTokenAsync`).
  - On a host with `AddIdentity()` (or `AddMcp()`), a person signs the CLI in through the browser (the v0 gap phase,
    below). On a host without it (or before anyone can sign in), host code (a bootstrap command, ADR 0014) issues a
    user's first token by running `tokens.create` through the executor as that user (`AroniaBootstrap.IssueUserTokenAsync`
    in `Aronia.AspNetCore` runs startup and does this; the sample host exposes it as `bootstrap-token <user> <name>
    [scope…]`):
    `executor.ExecuteAsync(new CreateToken { Name = "Kari's laptop" }, new ExecutionOptions(Actor.ForUser("kari", access, ["admin"])))`,
    whose rights come from `Aronia:Access:Grants` narrowed by the scopes. An `Actor` constructed without explicit
    `Permissions` may do nothing: scopes alone grant no permission. A grant has a name, and its roles
    (`Aronia:Access:Grants:{name}:Roles`); the user is its `User`, or the name itself when it has none
    (`Aronia:Access:Grants:ops@example.com:Roles:0=admin`). As environment variables, which Kubernetes refuses with an
    `@` in the name, give it a plain name and the user as a value: `Aronia__Access__Grants__ops__User=ops@example.com`
    and `Aronia__Access__Grants__ops__Roles__0=admin`. In JSON, `"Grants": { "ops": { "User": "ops@example.com",
    "Roles": ["admin"] } }`. Before v1 a grant was a user id mapped to roles (`Grants:{user}:0=admin`); that form
    binds as a grant without roles, which startup refuses, naming the new form.

- **As built (M7, the v0 OAuth flow; [ADR 0023](../adr/0023-v0-authorization-server-over-the-token-store.md)):**
  `Aronia.Identity` is a minimal authorization server for MCP hosts: authorization code with PKCE (S256 only) for
  public clients identified by Client ID Metadata Documents (fetched through the SSRF guard), sign-in through one OIDC
  provider (`Aronia:Identity:Oidc`; the local developer in development over loopback without one), a bare consent page,
  rotating refresh tokens with reuse detection, single-use codes, and revocation (details in
  [08 Agents](08-agents.md#sign-in)). Access tokens are opaque `aro_` tokens in `api_tokens` (kind `oauth`), an hour,
  bound to one resource (`details.audience`: the MCP server or the Authoring API), validated by `TokenAuthenticator`
  with the same 10-second cache; refresh tokens (`aror_`) and codes are stored hashed in `oauth_grants`. The actor is the
  user (grants by the user id: the provider's email when it says it is verified, or its subject), narrowed by the consented scopes, an
  agent with the client's name and host as its client (except the first-party CLI's, below). Hardening as built: exact redirect URI matching (loopback on any
  port; one with a control character never matches or registers), errors shown as a page until the redirect URI is trusted, `state` and `iss` (RFC 9207) on every redirect,
  the authorization request bound to the browser that started it, consent posts checked for same origin and a CSRF
  value, `HttpOnly`, `SameSite=Lax` (Secure over https) cookies, a strict CSP and `frame-ancestors 'none'` on the auth
  pages, repeated parameters ignored (a repeated `resource` refused), a parameter holding U+0000 (or a form that can't be
  read) refused as a bad request on every sign-in, OAuth and account endpoint (JSON bodies, client registrations and
  fetched client metadata documents included), `AllowLoopbackClients` refused at startup
  outside development, and, since the v0 gap phase's fixes, `Aronia:Identity:Issuer` required outside development (unset,
  the issuer comes from each request's `Host` header, which `AllowedHosts: *` lets anyone choose). A code is redeemed
  only at the issuer it was issued at, and a connection's refresh tokens work only at the issuer it was made at (the
  connection records it), so a token request naming another host gets nothing. Tokens made with a connection's tokens
  belong to the connection (`details.authorization`): preview tokens, and the CLI sign-in's agent token, are revoked
  with it, also after the hour-long access token that made them was purged. Not in v0: built-in users and passkeys, DCR, the device flow, the connections page, and rate
  limits on the OAuth endpoints (DCR, the device flow and per-IP caps on registration and device codes came with M8-B1). Data Protection keys live in Postgres since the v0 gap phase (above). Built-in users,
  passkeys and identity providers in general came with M8-A (above).
  - **The CLI's browser sign-in (the v0 gap phase).** The `aronia` CLI is a first-party public client whose Client ID
    Metadata Document the host serves itself (`{issuer}/oauth/clients/aronia-cli`; the server knows it without
    fetching it, so it works on any host, and on loopback outside development too). Only that exact id at this
    issuer is the CLI: whether a connection is first-party is decided once, when `/oauth/authorize` resolves the client
    as the built-in one, recorded on the connection (`authorizations.first_party`), and never computed from a token
    request; a client id on the CLI's path anywhere else (another host, or this host under another name) is refused
    rather than fetched. Its redirect URIs are loopback IP literals only (`http://127.0.0.1/callback` and
    `http://[::1]/callback`, any port; not `localhost`, RFC 8252 section 8.3). It signs in for the Authoring API only
    (the default `resource` for it; any other is `invalid_target`), with PKCE S256, checks `state` and `iss`, and may
    ask for `schema:apply` as well as the content scopes. Its tokens are the person's own: not an agent's, with
    `aronia-cli` as their client, so their writes land where the person's do. The one thing they may do that other
    tokens may not: mint the agent token coding agents use on that machine (`tokens.create` with `agent: true`,
    nothing else, enforced in the domain core); that token belongs to the sign-in's connection
    (`details.authorization`, and `details.parent` names the access token that minted it), expires with the connection
    and is revoked with it (logout, reuse detection, a revoked refresh token), as are the preview tokens it makes. A
    token made under a revoked or expired connection is refused (the connection is locked while the token is made, so a
    concurrent revoke can't miss it). The device flow came with M8-B1 (`aronia login --device`, [08](08-agents.md#install-and-connect)): the same connection and tokens.
  - **Microsoft Entra ID** doesn't send `email_verified`, so its users are keyed by their subject (`sub`, unique per
    app registration) unless the host trusts the email: grant the subject in `Aronia:Access:Grants`, or, for a
    single-tenant directory whose emails the organisation controls, set
    `Aronia:Identity:Oidc:TrustEmailWithoutVerification` to true (never for a multi-tenant or consumer authority). Such
    a directory is also the case for `LinkByEmail: true`, so people who set up a passkey first still sign in through it;
    without it, an Entra sign-in finds only users who have no other way to sign in yet.

- **`ARONIA_TOKEN` goes to whichever host the CLI talks to.** It overrides the stored token for every environment,
  so the host is the one `--env` (or `ARONIA_ENV`) names: a URL, or an environment in the `aronia.json` found in the
  working directory or a parent. Running the CLI in a repository you don't trust, with `ARONIA_TOKEN` set, sends the
  token to the URLs its `aronia.json` names; set the variable only for commands against a host you chose.

## Authorization

### Permissions

| Permission | Allows |
|---|---|
| `content.read` | Reading drafts, versions and history through the Authoring API, and checking plans (`plans.check`) |
| `content.write` | Creating entries and writing drafts (field-level `[RequiresPermission]` narrows it) |
| `content.visibility` | *As built (M20-A):* changing an entry's visibility ([below](#visibility-m20)); `editor` and `admin` have it, covered by the `content:write` scope |
| `content.backdate` | *As built (issue 72):* creating an entry with an [original publish time](03-content-model.md#original-publish-time) (`publishedAt` on `entries.create` and a plan's `create` step), which its first publish records instead of its own moment; covered by the `content:write` scope. An explicit permission, like `sync.readPersonalData`: `*` doesn't stand for it and no built-in role has it (name it in a role for an import); the local developer holds it |
| `content.publish` | Publishing and scheduling changesets, unpublishing |
| `content.delete` | Deleting and restoring entries |
| `changesets.approve` | Approving changesets (see [Approvals](#approvals)) |
| `assets.upload` | Uploading blobs |
| `schema.apply` | Applying schema plans and running content migrations |
| `users.manage`, `roles.manage` | Identity administration |
| `settings.manage`, `webhooks.manage`, `jobs.run`, `handlers.manage`, `tokens.manage` | Platform administration (`handlers.manage`, M18-A: event handlers' cursors, parked events, replays and skips) |
| `statistics.read` | [Statistics](#statistics): reading a site's statistics, together with `content.read`; every built-in role has it, covered by the `content:read` scope. Whoever grants a role, or makes a service token or client with one, needn't hold it (`Permissions.NoRights`) |
| `audit.read` | Reading the event log: `events.list` (`GET /events`, `aronia events`, the admin's Events tab) and the audit part of an entry's events |
| `assistant.use` | *M22:* talking to the admin assistant ([08](08-agents.md#the-admin-assistant-m22)), which spends the host's model budget; the built-in `editor`, `author` and `admin` roles have it, the local developer holds it. Not a platform permission: a limited grant gives it, and what the assistant then does is judged by the person's grants and their limits, as for any agent. *As built (M22-B):* `Permissions.AssistantUse`, covered by the `content:write` scope (as `content.visibility` is); `*` stands for it. It gives no rights of its own (`Permissions.NoRights`), so granting a role and acting on another user's access (which need every permission the role or the user has) leave it out: a configured role that gives others `author` or `editor` without `assistant.use` keeps working |
| `graphql.register` | Registering trusted GraphQL documents (M9-B2): what a front end's deploy pipeline needs, under the `admin` scope; no built-in role but `admin` has it |
| `sync.readPersonalData` | Reading `[PersonalData]` values unscrubbed from a sync source's change feed where `Aronia:Sync:RequireScrub` is off (M10-B2); covered by the `content:read` scope. An explicit permission: `*` doesn't stand for it and no built-in role has it (name it in a role); the local developer, an identity of development only, holds it |
| `forms.readSubmissions` | *Issue 833:* reading a form's submissions and recipients, covered by the `forms:read` scope. An explicit permission: `*` doesn't stand for it and no built-in role has it (name it in a role; the local developer holds it); it isn't in `Permissions.Platform`, so a grant's limits narrow it, and it isn't in `Permissions.NoRights` |

- **Roles** bundle permissions. A user can have several.
- **Grants** give a user (or an OIDC group) a role, optionally limited to:
  - a site;
  - a subtree of a site's tree or of the library;
  - content types;
  - locales;
  - entries they created (`ownOnly`).

  A separate role model for AI tools would be a second thing to keep right. Aronia has one model.
- **Reading is filtered at the source.** Authoring reads return only what the actor can read. Content they can't
  read is `not_found`, indistinguishable from content that doesn't exist.
- **Writing doesn't give reading.** An actor with a write permission and no `content.read` (a token with the scope
  `content:write` alone) may write, and gets back what it needs to go on: ids, revisions, status, addresses and which fields
  changed. The fields' values are left out and named in `withheld`, titles are null, a change, a conflict and a problem's
  message say `withheld` instead of a value, and there is no `undo` that would hold one. Dry runs, replays and problems go
  the same way (`EntryLoader.Withhold`, run by the executor on every result). Problems about the input itself are whole, except what a computed field's code threw in a refused schema plan.
  A write grant limited to a site is the exception: it needs `content.read` there too, since an entry of a site the actor doesn't read is `not_found`.

### Effective rights

```
effective = grants(user) ∩ scopes(token) ∩ policy(client kind, environment)
```

As built (M3): roles and grants come from configuration (`Aronia:Access:Roles` adds roles to the built-in `admin`
(`*`), `editor`, `author` and `viewer`; `Aronia:Access:Grants` grants users roles, a named grant each (`{name}: { User, Roles }`, the name being the user when `User` is left out); the local developer is granted
everything; a user with no grant may do nothing). As built (M8-A): grants are stored too (`grants`: `assigned` by
`users.invite` and `users.setRoles`, or `provider:{name}` from an identity provider's role mapping), added to the
configuration's; roles stay defined in configuration only (deployed with the code like the content model, the same in
every environment, so there is no `roles.create`; `roles.list` lists them), which is why `roles` and
`role_permissions` aren't tables. Granting or taking away a role needs `roles.manage` and every permission the role
grants (so `roles.manage` can't make an administrator), checked in the domain core. The same rule guards a user's
access (M8-A2): `users.disable`, `users.enable` and `users.delete` need every permission the user holds (from
configuration and storage), so `users.manage` alone can't disable, re-enable or delete an administrator
(`refused`/`missingPermission`). `users.revokeInvitation` (M15-B) follows the same rule. Since M15-B, `users.setRoles` also refuses
(`refused`/`ownUser`) to take `roles.manage` (or `*`) away from the caller unless the roles they hold some other way
(configuration's, an identity provider's, stored grants of their own) keep it. Nobody removes the last way to give roles
back by accident; another administrator can still do it. Since M15-B2 another administrator can't either when it is the
last way: `users.setRoles`, `users.disable` and `users.delete` refuse (`refused`/`lastRoleManager`) a change that takes
`roles.manage` (or `*`) from the last who can give roles back, unless the host is a development host, where the local
developer holds everything. Who can (since M15-B3): a user who has signed in and isn't disabled, holding it through
stored roles (assigned, or a provider's that count now: [below](#mapped-roles-and-connections)); and a user id a configuration grant gives it to, unless that user is disabled
(configuration is the way back: an id without a user can still sign in and gets it then, so deleting a configured
holder leaves them counting, while disabling one is guarded like the rest). An invited user doesn't count, whatever
their invitation's state: inviting them again needs every permission they hold, `roles.manage` included, so only
someone who could already give roles could send their link. The others are counted under a transaction advisory lock
on the role managers, taken only by a change that takes `roles.manage` from someone who counts, after that user's row
lock ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#lock-order-as-built-m8-b2-changeset-rows-m9-b1-placement-locks-m14-a3)):
two managers taking it from each other at once serialize, and the second is refused (or, when its token is read after
the first change, lacks the permission). Roles mapped from an identity provider are the provider's: its next sign-in
replaces them (`provider:{name}` grants) without this guard, by design, so a holder whose provider stops mapping the
role loses it there. A disabled user's grants give
nothing. `TokenAuthenticator` reads a user's grants with their token and caches both for the same 10 seconds;
changing a user's roles or state drops that cache at once on the replica that changed it, and another replica's reads go by the
old ones for those 10 seconds at most (a write reads them again; the rate limits look a token up first, which never lengthens what was read of its user). The scope-to-permission mapping is `content:read` → `content.read`, `statistics.read`,
`content:write` → `content.write`, `assets.upload`, `content.visibility`, `content.backdate`, `assistant.use` and field permissions, `content:publish` → `content.publish`,
`content:delete` → `content.delete`, `schema:apply` → `schema.apply`, `forms:read` → `forms.readSubmissions`, `admin` → everything. Every operation needs its
scope's permission plus any it declares (or its input implies); the executor checks them before the handler, and a
refusal is recorded as `operation.refused`. A field with `[RequiresPermission<T>]` changes only for an actor with that
permission, at any depth (inside a plain object, a list of them or a component), checked in the domain core on every
write (sending a value back unchanged needs none; in a changeset, unchanged means what the changeset shows). *Left out (#351):* a
nested field with it that a whole value around it leaves out, and the actor may not change where the entry is, keeps the value the
write starts from: what the layer has or, where a changeset forks the shared draft with the write, the shared draft's
([03](03-content-model.md#as-built-m2-b)). It is found in the same plain object, or in the list item, component or rich-text component
with the same key and type; a new one gets the default. A plain object left out that holds such a field takes its defaults but for
it (a host on an older model, which doesn't know the field, refuses that instead). A field the actor may change goes to its default when it is left out. This is
the core's, so patches, `entries.replacePart` (for the values it is sent; a field of the part itself that is left out is set to its
default, [06](06-api.md#field-patches)), plan steps, sync, restored versions and
resolved conflicts share it. Naming the field is a write of it, `null` and its default included, and so is setting or unsetting the
object that holds it to nothing: refused when that changes the value the layer shows (for a write that forks the shared draft, as the
changeset shows it, also when the shared draft has another; a nested path starts from the shared draft's object). Removing a list item or component is no write of the fields in it, so it
needs no permission and removes the protected values with it; so does another type of component under the same key. A write's `undo`
leaves out a value its writer can't change where the write took it from the shared draft, so that value stays and doesn't keep them from
making the undo. After such a removal the undo gives the item back with its protected value, which is a write of it: someone without
the permission is refused. Read-only (`[Retired]`) fields are kept the same way
([04](04-schema.md#schema-migrations)), for every actor and also when sent empty, but only in an object, item or component that is
sent: leaving out a plain object that holds one with a value is refused (`readOnlyField`). Grant limits (site,
subtree, types, locales, own entries) narrow a grant since M21-A ([below](#grant-limits-m21)). As built (M11-A): `access.mine` reports an actor's effective rights
by asking this same policy (without an input) for each operation, per site and type in the shape grant limits will
fill ([13](13-admin.md#permissions-in-the-admin)); it decides nothing, and every call is still checked.

- **Scopes** (OAuth) are coarse: `content:read`, `content:write`, `content:publish`, `content:delete`,
  `schema:apply`, `admin`. The user picks them on the consent page. *Issue 833:* `statistics:collect`, `forms:submit` and
  `forms:read` join them, named only on service (or personal) tokens and left out of `Scopes.Default`; a token with only
  send-only scopes (`statistics:collect`, `forms:submit` or both) is refused every operation, so a site's server can use
  one token for counts and form submissions. `forms:read` covers `forms.readSubmissions`; `forms:submit` covers no
  permission.
- **Client kinds** are `first-party`, `cli`, `mcp`, `service` and `script`. MCP hosts are always agent clients. The
  CLI reports itself as `cli` and can add `agent: true` when it detects an agent's environment. That flag drives labels
  and confirmations, and the mark stored on a token or service client is enforced for operations marked `NoAgents`
  (`refused`/`agentNotAllowed`); whoever makes a token with a person's own credentials still chooses whether it is
  marked. As built (M5-B), the CLI takes it from
  `ARONIA_AGENT` or the markers coding agents set, and then signs in with the environment's agent token (an `agent:
  true` personal access token), so the per-client changeset comes from the token, not the flag; `aronia mcp` always
  uses the agent token. v0 keeps CLI tokens in a user-only file; the OS keychain comes with the v1 native binaries
  ([08 Agents](08-agents.md#install-and-connect)).

### Mapped roles and connections

A role mapped from an identity provider's groups is what the provider said at the person's last sign-in through it. A connection
or a token can live for months without one, and someone with a passkey here can sign in every day without the provider being asked. So
the role counts for **seven days after that sign-in** (`Aronia:Identity:MappedRolesMaxAge`, a time span of at most 365 days; `0` for no limit):

- **Which roles.** Only grants with the source `provider:{name}`, each by the last sign-in through its own provider
  (`grants.confirmed_at`, set by every sign-in through it that read the groups, whether the roles changed or not; one through a provider
  whose `RoleClaim` was taken away reads none and confirms nothing). Roles assigned in Aronia and grants from
  configuration always count. A sign-in some other way (a passkey, another provider) doesn't confirm them, nor does a step-up at the
  provider, which reads no groups.
- **For what.** Everything the person does: connections (MCP hosts, the CLI, devices), personal tokens, stored work, and sessions on the
  host's pages (the admin). **The one exception is a session that a sign-in through that provider started**: it keeps that provider's
  roles while it lives, 12 hours at most, since its start is when the groups were read; only those the provider still gives (below), so
  taking a mapping or the `RoleClaim` out of the configuration ends the exception at once, also for sessions already started. Any other session goes by the seven days, however recently it
  began or stepped up. A person's access is read by one rule wherever it is asked (`AccessGrants.LoadInSessionAsync`): for a token, a request
  whose body arrived late, stored work, and an approval counted.
- **What the person sees.** What their other grants don't give is refused with `refused`/`providerSignInRequired`, whose hint names the provider
  and says to sign in through it again. The CLI prints it, an MCP host gets it as the tool's error (`whoami` says it too, in
  `signInAgain`). The admin says above every page that the roles don't count in this session, with a button that signs out to sign in
  again (`access.mine`'s `signInAgain`, or its refusal's `provider` when nothing else lets the person in), and its connections page says until when they count
  elsewhere (`providerRoles`). Reading what a role alone lets them see goes the same way. The connection and its tokens stay: after a sign-in through the provider they work
  again at once, with the roles the provider gives then. The consent page says it too when a new connection is approved in a session started some other way.
  A role whose permissions the person's other roles give anyway (the same role assigned in Aronia, say) is no loss, so nothing asks for a sign-in then;
  for a connection or a token, both are compared as its scopes narrow them.
- **When the provider can't give the role here any more** (it is gone from the configuration, has no `RoleClaim`, or no group in its `RoleMappings` maps to the role; one rule,
  `AccessOptions.GivesRole`), the role counts until its seven days are over and can't be confirmed again; a sign-in that reads the groups takes it away before that. What is missing is then
  `refused`/`missingPermission`, with a hint (and `providerRemoved`) that says so instead of naming a sign-in that doesn't exist.
- **When the provider is down for longer than that**, nobody can sign in through it, so its roles stop counting for everyone, administrators included.
  The way in is a role that doesn't come from it: one assigned in Aronia to a person with a passkey here, or a grant in configuration
  (`Aronia:Access:Grants`), which can also be added while the provider is down. An installation whose administrators all come from groups should keep one of these.
- **Stored work goes by the same rule** (`StoredActors.RecheckAsync`): a scheduled changeset when it is due, a run at each chunk, a webhook's
  reader when it delivers, and an approval when it is counted. Work stored from a session a sign-in through the
  provider started goes by that session while it is live, and by the seven days after it.
  - *A changeset scheduled further ahead* than the role lasts publishes only if the person has signed in through the provider
    meanwhile. Otherwise it fails with this reason, publishes nothing and keeps its drafts, as for a scheduler whose
    role was taken away: Aronia can't tell the two apart. `changesets.schedule` warns when the time is past
    what the scheduler's roles last (`providerRolesLapse`; `providerRemoved` when the provider doesn't give that role here any more), and the admin says so in the dialog. Signing in after it failed doesn't publish it by itself: it is scheduled again.
  - *An approval* counts only while its approver's role does, as for an approver who lost it ([Approvals](#approvals)): the changeset shows
    `in_review` meanwhile, and the approval counts again after their sign-in. It isn't voided.
  - *A webhook* whose reader's role stopped counting still delivers its events, with ids only. Give what must run on its own a
    service token, or its owner an assigned role.
- **What still counts them.** Whose access someone may change (`users.disable` and the like) goes by the
  grants stored, counting or not: a sign-in brings them back. Who else can give roles back (`lastRoleManager`), and what is left of your own when you change
  your roles (`ownUser`), go by the roles that count now and that a sign-in can confirm: nothing says one that doesn't will again, and one its provider
  can't give any more is about to go (with `MappedRolesMaxAge` `0`, one no sign-in reads the groups for stays, and counts).
- **After the upgrade most mapped roles first mapped more than a week ago stop counting at once**, for connections, personal tokens, scheduled publishes, approvals
  and sessions started another way, until each person signs in through the provider. The last sign-in is read from the sessions still kept, but expired
  sessions are swept, so for most people only the time the role was first mapped is left. Have people sign in through the provider right after upgrading, before a scheduled
  publish is due. To go on as before meanwhile, set `MappedRolesMaxAge` to `0`, and remove it once they have.

This bounds how long a role outlives its group; it is no immediate revocation. To end someone's access at once, disable
them here (`users.disable`).

### Grant limits (M21)

Designed with M20 ([ADR 0033](../adr/0033-grant-limits-narrow-changes-in-the-layer-written.md)); M21-A built it in the core and M21-B the admin's side. A grant's
limits narrow the role it gives:

- **What the limits narrow.** A **site** limit narrows everything the grant gives, reading included. The **subtree**,
  **types**, **locales** and **own entries** limits narrow what the grant lets its holder *change*: writing drafts,
  creating, moving, deleting, setting visibility, publishing and approving. Reading stays across the site, so a person
  limited to `/blog` still sees the rest of the tree (read-only in the admin), picks references outside it, and a
  translator reads the source locale.
- **Combining.** Within one grant every limit applies (and). Across grants rights add up (or). There is no deny.
  An author of the blog who also keeps the authors and tags has two grants: `author` under `/blog`, and `author` for the
  types `Author` and `Tag`.
- **A subtree** names a page by id (so moving or renaming it takes the limit along) and covers the page, its
  descendants, and the entries whose routes are anchored under one of them: a collection mounted there, or a reference
  anchor whose page is in the subtree. Entries without a route (authors, tags, settings) are never in a subtree; a
  types limit covers them. A subtree of the media library works the same over folders.
- **Where a page is** is decided by the layer written, as it stands when the operation runs: a write into the shared
  draft takes the page's drafted place, else its published placement; a write into a changeset takes its place in that
  changeset; publishing takes each entry's place after the publish. That is what `sites.tree` shows for the layer.
- **Moves are checked at both ends.** `entries.move`, a create's parent, and a change to a reference that anchors a
  route (an article's category) need the right at the entry's place and at the new one. Descendants come along
  unchecked; they are inside the source already.
- **A create asks about its site first.** Before `entries.create`, or a plan's create step, looks up anything in the
  site, one of the actor's grants must give the permission
  somewhere in that site. Otherwise it is `refused`/`missingPermission` with `/site`, the same for every such create.
  Limits narrower than a site are judged at the new entry's place, as below. A shared entry has no site.
- **Changesets.** Each write into a changeset is checked per entry (others may hold entries in it the writer can't
  change). Publishing a changeset needs the right for every entry at its place after the publish
  (`refused`/`missingPermission` naming the entries), and, for an entry it deletes, `content.delete` there too (what
  `entries.delete` asks); approving needs the same for every entry, so four-eyes never means "approved the part I
  could see". Removing an entry from a changeset (or discarding its drafts there) is judged where the changeset places
  it: a limited person may drop someone else's recorded move of an outside page into their subtree, but not a move of
  a page out of it.
- **No escalation.** Giving a grant needs `roles.manage`, every permission the role grants, and a grant of your own
  that covers those permissions with limits no narrower than the new grant's.
- **Whether the database has any entry** (`system.hasEntries`) is told to whoever has `content:write`, whatever site
  limits apply, because seeding depends on it.
- **One check.** The executor's policy decides limits, from one function over the entry's place in the layer; every
  authoring path that writes or decides goes through it (the research's advisories were endpoints that checked the
  section and not the page). `access.mine` reports the limits in the shape it already has. The property suite runs
  limited actors through its programs, moves into and out of subtrees included.

As built (M21-A):

- **Where limits are set.** A configuration grant takes `Site`, `Subtree` (a page id), `Types`, `Locales` and `OwnOnly`
  beside `Roles` (`Aronia:Access:Grants:{name}:Site = main`); two grants of one user are allowed when their limits
  differ, and an empty `Types` or `Locales` list is refused at startup (it would give nothing), as is a setting a grant
  doesn't take, a list given as one value (`Types = article` for `Types:0 = article`), one value given as a list or an empty limit (`Site =`, as an
  unset variable gives): left out, each would give the role without the limit. Stored grants carry the
  same columns ([05](05-storage.md#system-tables)); `users.setRoles` and `users.invite` take `grants` (`{ role, site?,
  subtree?, types?, locales?, ownOnly? }`) beside `roles` (roles everywhere), and together they replace the assigned
  ones. A grant's limits are checked against the model (a served site, entry types, the site's locales, a subtree that
  is an active page of the site outside changesets: `usage`/`badInput` at `/grants/{i}/…`), and a property a grant
  doesn't take (`limits`, `own`) or an empty `site` is refused the same way. The CLI's `users set-roles`
  and `users invite` take `--grant role,site=main,subtree=<id>,types=a|b,locales=en|nb,own`.
- **A limited grant gives content permissions only**: `content.*`, `changesets.approve`, `assets.upload`,
  `assistant.use` (M22-B), `forms.readSubmissions` (issue 833) and field permissions (`*` stands for those). Platform permissions (`schema.apply`, `users.manage`, `roles.manage`,
  `settings.manage`, `webhooks.manage`, `jobs.run`, `handlers.manage`, `tokens.manage`, `audit.read`,
  `graphql.register`, `sync.readPersonalData`) aren't about an entry, so a grant with limits never gives them, and a
  limited grant never counts as a role manager (`lastRoleManager`).
  A platform permission isn't narrowed by another grant's limits either: `schema.apply` writes the entries of every
  site a plan touches, one the actor's `viewer` grant leaves out too, and shows the actor none of their values.
- **One decision.** `IOperationPolicy.AuthorizeEntries` (default: `GrantLimitRules.Decide`) takes the actor, the
  operation, the permissions it narrows and the places of the entries it changes, and refuses with
  `refused`/`missingPermission`, naming up to 20 entries in `errors` (`/entries/{id}`). The executor checks first that
  some grant gives each permission somewhere (the union); the core then asks the policy, through `EntryLimits`, at
  the choke points every path shares: `EntryWrites.SaveDraftAsync` (every draft write, the anchor of a route reference
  included), creates (by parent, or by a mount's or reference's anchor), `entries.move` (both ends), `Publisher`
  (every direct publish, unpublish, delete and move, after the outcomes are prepared), `ChangesetPublishing` (publish,
  schedule, and the scheduled publish as the stored actor), approvals (`changesets.approve`, and an approval counts
  only while its approver's grants cover every entry the publish changes), recorded deletes and restores, restores,
  discards, forks into a changeset, versions saved of a draft (`drafts.checkpoint`), edit leases, removing an entry from
  a changeset and abandoning one (every entry in it). Asking for a changeset's review isn't: it publishes and changes
  nothing, and keeps a version of each of its drafts whoever asks. Plans,
  runs, sync, migrations, MCP and the CLI call the same handlers, and each step asks what its own operation asks (a
  plan's `delete` step `content.delete`, its `move` step `content.publish` at both ends, as `entries.delete` and
  `entries.move` do; `OperationContext.StepAsync`), not what the outer operation declared. A step is also authorized as a
  call of its operation is: its scope and its declared and input-implied permissions are checked through
  `IOperationPolicy.AuthorizeAsync` before its handler runs, for every actor. An actor that holds every permission a
  grant-limit check asks for without limits reads nothing for it; an actor without limited grants that lacks a
  dynamically checked permission (publishing a recorded delete needs `content.delete`, say) has the entries' places read
  to check it and is refused (`missingPermission` for the permission it lacks, not a grant limit; a missing scope is
  `missingScope` at the policy check before the step runs). A refusal for a permission no grant gives anywhere says the
  actor doesn't have it and to ask for a role or token that does; one a grant's limits leave out names the entry's place
  and the limits. No missing permission is skipped because the actor has no limited grants.
- **The place** is an `EntryPlace`: the entry's site, type, creator, the locales the operation touches (null for the
  invariant part) and its chain in the layer (the entry, then what its route hangs under: a tree page's parent as the
  layer has it, a mounted entry's mount page as the layer's settings name it, a reference anchor's entry, and so up,
  through deleted entries, to 256 steps). A publish is judged at each entry's place as the layer being published has it
  (the changeset's places, or the shared draft's) and, for a move, at its place before (for a move a changeset
  records, where the shared draft has the page: its published placement, else its drafted place); the destination of a move is
  judged by the new parent's chain, so the root page of a subtree can't be moved out by its grantee. A move to where a
  page already is, and a publish with nothing to publish, change nothing: the first answers `unchanged` before any
  check; the second is still checked.
- **Reading.** A site limit narrows reading: an entry of another site is `not_found` (`entries.get`, `entries.find`,
  `entries.search`, `sites.tree`, and every read through `EntryLoader`); entries of no site stay readable. `entries.singleton` gives one answer for a site the actor doesn't read: the site has no such singleton. A write
  that names an entry of a site the actor doesn't read (a reference, a new page's parent) and is refused for what it is (its type, its
  site, deleted) is refused as for one that doesn't exist, in the same words. A plan's steps find entries and paths in the sites
  the actor reads, as `plans.check` and the other operations do ([08](08-agents.md#plans)). `sync.changes` is every
  site's content, and a target would take what it leaves out for deleted, so an actor with a site limit on `content.read` is refused it
  (`refused`/`missingPermission`): a source's token reads without one. A webhook's documents go by its reader's site limit
  ([10](10-platform.md#documents-in-deliveries-m18-b)). A site
  limit doesn't narrow the change feed of the Query API, nor the Query API (read and preview
  tokens are their own grants), but it narrows what the event log shows: `events.list` leaves out events of changesets the actor doesn't see and of entries of other sites (shared entries stay), before paging; a token (`tokens.create`, `previewTokens.create`) is made only for a site its creator
  reads: another is `not_found`. `system.status` lists reserved pages, shared host names and stored redirects only for
  sites the actor may read. `sites.list` lists only those too, with their origins, aliases and preview addresses (`limited: true` says
  the host serves others), and what names the sites one can choose from (a hint, a problem, an MCP tool) names only those. Two things still name every site's
  id: the content model (`schema.get`), whose types say where they are allowed, and a changeset's entries, below. And the admin's page
  lists every site's origin in its Content-Security-Policy, which is made before anyone signs in: an address isn't a secret this limit keeps. A changeset holding entries of several sites names those of a site the actor doesn't read by id and
  type only, and a problem about one (in `changesets.validate`, a publish, `breaksScheduled`, or kept on a failed changeset
  or a run, where the site is stored with it) keeps its code and reason, without its detail, errors and addresses (a `treeCycle` keeps its pages, by
  id and type). A changeset whose entries are all in sites the actor doesn't read is not there for them ([Changesets and sites](#changesets-and-sites)).
- **Shared entries are their own place.** An entry of no site (an author, a term, a shared component) belongs to no
  site, so a grant limited to a site never changes it, whichever site uses it: only a grant without a site limit does (a
  types grant on `author`, say, or no limit at all). Reading stays open to every grant (above). This is the rule, not a
  gap: a shared entry shows in every site that refers to it, so a person who may change one site's entries mustn't change
  what the others show.
- **Field permissions** a limited grant gives (`[RequiresPermission]`) hold only at its places: the patch notes them and
  the entry's draft write (or a create's place) asks for them where the entry is. Elsewhere the actor may not change the
  field, so a whole value that leaves it out keeps it ([above](#permissions)).
- **No escalation.** `users.setRoles` and `users.invite` need, for every grant added or removed, a grant of the caller's
  that gives its permissions with limits no narrower (`GrantLimits.Contains`: the same site, a subtree that contains the
  new one by the shared draft's chain, types and locales that are a superset, and not limited to own entries: since M21-B's verification an own-only grant
  contains nothing, as another person's own entries aren't the giver's), and
  every grant the target holds must be one the caller could give (as for other users' access).
- **`access.mine`** lists sites a site limit leaves out not at all; per type, `permissions` are what grants give for
  every entry of the type there, and `limited` lists each narrower grant (`{ permissions, subtree, locales, ownOnly }`).

Deviations: the media library has no folders yet, so a subtree names a page only, and a types limit covers assets. A
locale limit never covers the invariant part (shared fields, an entry's place, deleting or moving it). Shared entries are
outside every site limit's reach for changes (above). Changing the settings entry
that mounts a collection is checked as an edit of that entry, not as a move of every entry mounted there.

As built (M21-B):

- **What an actor may change where an entry is.** For an actor with a limited grant, `entries.get` adds `sys.rights`
  and each `sites.tree` item `rights`: `{ variant, invariant, matchedItems }`. `variant` and `invariant` are the permissions of `content.write`, `content.publish`,
  `content.delete`, `content.visibility` (since M20 joined; the editor's visibility panel reads it) and `changesets.approve` that the policy allows at the entry's place in the layer read (`variant`
  for the locale read, `invariant` for the shared fields, the place and deleting). `matchedItems` says whether the actor may change items of a matched list in that layer, asked by the same place and policy check for every language a change reaches (so a locale-limited grant on an entry that has only that language allows it). `EntryLimits.RightsAsync` asks the
  same `AuthorizeEntries` the writes do; actors without a limited grant get neither field. The admin reads them so it
  holds no rule of its own ([13](13-admin.md#permissions-in-the-admin)).
- **People** shows each grant's limits and adds or removes limited grants in the invitation and roles dialogs; the
  core's refusals (a grant wider than the giver's, a limit the model doesn't have) show in the dialog as they come.

Verification fixes (M21-B), each with a test in `M21AFixTests` that failed on M21-A:

- **Service tokens and clients** (`tokens.create` with `roles`, `clients.create`/`clients.update`) checked the roles'
  permissions against the union of the caller's grants, so an author limited to `/blog` could mint a service token
  with `editor` everywhere. They now need each permission everywhere (`Actor.HasPermissionEverywhere`).
- **A create in a plan** marked the entry as checked for the rest of the operation (`ctx.LimitChecked`), so later draft
  writes in the same plan (a field a limited grant's field permission covers only at its places) went unchecked; and a
  reference-anchored entry a plan made was judged without its anchor (the placeholder had none), refusing a create a
  grant covered. The create forgets the mark once its parts are saved, and a plan's placeholder carries its anchor.
- **`changesets.reject` and `changesets.unschedule`** didn't check the limits; they now need the right for every entry,
  as approving and scheduling do.
- **`previewTokens.create`** ignored a site limit (a token for a site the actor can't read); the site is now `not_found`
  and the token covers only readable sites.
- **`changesets.get` and `changesets.diff`** showed the titles and diffs of entries in sites a site limit leaves out;
  they now show the entry's id and type only.
- **Publishing a reference-anchored entry** that the publish re-anchors (its anchor reference changed) was judged at
  the new place only; it is now judged at its published place too, as `entries.move` is. (No integration test: the
  test model has no reference anchor to a page; the code path is `EntryLimits.PublishPlacesAsync`.)
- **`entries.lease`** took a lease on an entry outside the actor's limits (blocking leases would then lock others out);
  it now needs `content.write` where the entry is.
- **`GrantLimits`** compared by reference (a grant read twice was two grants, so removing one could fail) and an
  own-only grant counted as containing a grant without that limit; both are fixed (equality by value; own-only
  contains nothing wider).

Review fixes (M21-B), each with a test in `M21BReviewFixTests` that failed before:

- **A move a changeset records** was judged at its destination twice when the changeset was published, scheduled or
  approved, and when an approval was counted: the changeset's layer already has the page where the move puts it. Its
  place before is now read from the shared draft (`EntryLimits.PublishPlacesAsync`), so an editor limited to `/blog`
  can't publish someone else's move of `/about` under `/blog`.
- **Plan steps** (and sync's and migrations' steps) asked for the outer operation's permissions (`plans.apply`'s
  `content.write`), so a limited author could delete, or move a page out of their subtree, as a plan step. Each step
  now asks what its own operation asks where the entry is, and is authorized for its scope and permissions as a call of
  its own operation is (`OperationContext.StepAsync`).
- **Publishing a recorded delete** asked only `content.publish`; it now needs `content.delete` where the entry is too,
  from an actor without limited grants as well, and so does scheduling one.
- **`entries.whereUsed`** showed referring entries of sites a site limit leaves out; they are left out of the page.
- **Counting an approval** asked only `changesets.approve` of the approver; it now asks what approving asks
  (`content.publish` and `changesets.approve`, and `content.delete` where the publish deletes).
- **Giving a limited grant** of a role with `*` (`fields.*` among what it gives) needed a literal `fields.*` grant;
  an unlimited `*` grant now covers it.

With visibility (M20 and M21 together):

- **`content.visibility` is narrowed like the other content permissions.** A limited grant gives it only at its places:
  `entries.setVisibility` (now or in a changeset, and a plan's or sync's `visibility` step, run through
  `OperationContext.StepAsync` as its own operation) needs `content.write` and `content.visibility` where the entry is
  in the layer written, and `entries.create` with a `visibility` asks for it by the parent. A widening needs it where
  the page will be: a move in a changeset under the new parent (`EntryLimits.RequireUnderAsync`), a publish (direct or
  of a changeset) at each widening entry's place after the publish, a moved page by its new parent's chain
  (`EntryLimits.RequireWideningAsync`, from `Publisher.CheckWideningAsync`). The executor's and sync's first check (some
  grant gives it somewhere) stays. Tested in `GrantLimitTests`.

Observed while testing and fixed separately (#49): a plan's keyless `create` step answered 500 ("lock on entry taken
after first write"); its id is now made before the plan's locks (`PlanKeylessCreateTests`).

### Changesets and sites

A site limit narrows which changesets exist for an actor. An actor who reads only some sites sees a changeset when it
has no entries, when it has an entry of a site they read, or when they own it or wrote to it. Shared entries belong to
no site, and an actor reads them, so a changeset with a shared entry is one they see. Any other changeset answers as
an unknown id: `not_found`/`changeset` with the same detail and hint, from every operation that takes it, including
`changesets.*`, the entry reads and writes that name a `changeset`, `previewTokens.create` with it in a stack or a
version overlay, and a plan whose `changeset.id` names it (`plans.check` reports it at `/changeset/id`, and applying
answers the same refusal as `changesets.get`). A plan's steps that name entries the changeset holds find them only
where the actor reads their sites, as other reads do. `changesets.list` leaves such a changeset out in SQL before
its limit and cursor paging, so a page is full unless it is the last; `site`, `state`, `awaitingMyReview` and the
`site` filter all follow the same rule. Leases on entries in changesets the reader doesn't see are left out of
entries' answers, and a refusal that would break a scheduled changeset the actor doesn't see keeps the failure's code
and reason and when it is due, without its title, id, entries or fix. An entry's history leaves out checkpoints and
events of a changeset the actor doesn't see, in SQL before the limit and cursor, so a checkpoint's changeset and note
and an event's changeset id and payload stay with it. A checkpoint named directly in `entries.getVersion`,
`entries.get` with `id@version`, `entries.restoreVersion` or `entries.diff` answers as an unknown version does; a
published version is never left out. `sync.sources` leaves out `pendingChangeset` for a changeset the actor doesn't
see. A sync source's pending changeset that the actor doesn't see and is still waiting is refused by `sync.pull` (with
`reset` too), `sync.push` and finishing with `conflict`/`syncChangesetWaiting`, before the source is asked and without
writing anything: another sync changeset, with entries in sites they don't read, is waiting, and someone who reads
those sites must publish or abandon it, or sync. A pending changeset that has already been published, abandoned or
failed is settled as the system's own bookkeeping (its bases recorded for a published one, without naming it in the
answer), and the sync goes on. `migrations.run` still answers `alreadyApplied` after its changeset ended, with no
`changeset` when the actor doesn't see it. A site removal's `schema.plan` lists only the scheduled changesets the
actor sees, counts the unseen ones in its refusal without naming them, and leaves unseen changesets out of
`removal.changesets`.
`plans.check` still reports an unseen changeset id: applying a plan with an unused `changeset.id` creates the changeset
under that id, so a taken id has to answer otherwise, and `plans.check` says what `plans.apply` would.
`changesets.create` with an id that is taken answers as for any taken id (`conflict`/`concurrentChange`). Resuming a
plan run or asking for its publishing confirm token checks that the actor sees the run's changeset too.

Who sees a changeset is asked against the entries it has when the operation runs: adding or removing an entry changes
it. When a changeset is published or abandoned, the sites of the entries it had are kept with it, with shared entries
kept as no site, so an actor who didn't read those sites still doesn't see it. An empty changeset that has ended stays
visible as it was before. A finished changeset's `sites` and the list's `site` filter go by those recorded sites; a row
recorded without them keeps its older answer.

`changesets.update` needs the actor to own the changeset, or a grant that gives `content.write` for one of the sites
its entries belong to (its other limits aside). A changeset of shared entries alone takes a grant without a site limit
that gives `content.write`. A changeset without entries takes no more than the operation itself. A visible changeset
the actor may not change is refused with `refused`/`missingPermission`. A changeset read carries `mayRename` for an
actor with any limited grant, not only a site limit, while the changeset takes writes: the answer for
`changesets.update`, true when the actor owns it or may change content in one of its sites and false otherwise. It is
null for an actor without limited grants, whose `access.mine` already names the operations they may run.

An approver whose grant is limited to sites outside a changeset's entries doesn't see it: `changesets.list` leaves it
out, and `changesets.get` and `changesets.approve` answer as for an unknown id. They therefore can't approve it. `changesets.approve` refuses with `refused`/`missingPermission` before recording an
approval when the approver doesn't read every site the changeset's entries are in, with no site or entry named; the
approval count uses the same rule. Counting an approval also checks that the approver holds what approving asks at each
entry, so losing a site's reading stops the approval counting.
Someone who sees a changeset but whose approval wouldn't count by that rule reads it without being asked: `awaitingMyReview`
leaves it out, so nothing counts it as waiting for them. Its entries in sites they don't read carry `unreadable: true` in
`changesets.get`, `changesets.diff` and `changesets.compare`, so an entry without a title or changes isn't taken for one that has none.

A stored problem that concerns a changeset the actor doesn't see keeps its code, reason, title and the cause's code
and reason, with no changeset id, title, owner, time, site or entry, generic detail and hint, no fix and no errors. A
problem about a changeset carries its id in the `changeset` extension (or its fix input or scheduled error pointer), so a
stored problem about another changeset is found too. A stored result leaves a changeset it names out when the actor
doesn't see it. A run is decided first by its own changeset (`changeset` in its input, or else the one its result
names): when the actor doesn't see it, any stored problem of the run is reduced whatever it names, and its stored result
keeps what counts things (booleans, counts, codes and step outcomes) and says nothing about the changeset: its
`changeset` is null, warnings keep no message or entry ids, steps keep no entry ids or keys, skipped entries keep no id
or reason, asset identifiers are left out, and an embedded run's result and problem are treated the same way. When the
run's changeset is seen or there is none, a stored problem about another changeset the actor doesn't see is reduced by
what the problem names. `runs.get`, `runs.list` and `runs.cancel` apply this (one read of the changesets for a whole
list, each run's own changeset and those its result and problem name included; none for an actor who reads every site).
An agent or the assistant is refused a run whose operation the catalog no longer knows, and `runs.list` leaves those
and runs of `NoAgents` operations out in SQL before the limit; people see them as before. A failed changeset's
`failure` applies it when it is about another changeset too. A pending sync changeset that
has ended and is settled as the system's own bookkeeping records the source row's update time, and finishing a published one
emits `sync.applied` without its changeset id. A scheduled publish and a run use the stored actor's rights and work in
their changeset even when its entries have changed since; a run's own reads and writes keep that changeset seen while
it works. Webhooks deliver with the stored actor's rights and field rules; a preview token already made keeps reading
its stack. Who manages webhooks or event handlers for the whole
installation reads what a webhook was sent (`webhooks.deliveries`) and what an event handler failed on
(`handlers.failures`), and both show events of every site; no limited grant gives either permission. The CLI's saved
write target and the MCP tools and the assistant call these operations, so they inherit these answers.

## Environments and policies

Each environment declares its kind in configuration. A **policy** per kind sets the defaults, and every rule can be
changed:

| Rule | development | staging | production |
|---|---|---|---|
| Apply non-destructive schema steps at startup | ✓ | ✓ | ✓ |
| Destructive schema steps | `--allow-destructive` | approved plan | approved plan |
| Agent clients write to | their changeset | their changeset | their changeset |
| Agent clients may publish | ✓ | ✓ | only with a person's approval of the changeset |
| Approval required to publish | – | configurable | configurable (by site, type, client kind) |
| `reset`, `seed --wipe` | ✓ | refused | refused |
| `sync push` to this environment | applies directly, from any environment while none is listed | from the environments listed in `Aronia:Sync:PushFrom` only; becomes a changeset awaiting approval | as staging |
| Scheduler and jobs on a restored database | off until enabled | off until enabled | on |

As built (M10-B), `sync push`: finishing a push publishes its sync changeset in a `development` target and asks for its
review everywhere else, so it waits for a person's approval (M8-B2's gate decides when it may publish); a `sync pull`
publishes unless the target's approval policy needs an approval, and then waits too. A sync source is read with a
token of the source carrying `content:read` only, kept in the target's configuration; files fall through from that
source only, checked against their SHA-256.

**An environment takes pushes only from those it lists** (`Aronia:Sync:PushFrom`: names, `Aronia:EnvironmentName` of the sender, or the ids of
their databases, which `aronia env status` shows). With none listed it takes none; a `development` environment then takes any,
as a push there is a developer's own, and goes by the list once it has one. Another sender is refused with
`refused`/`syncPushNotAccepted`, which names the setting, before anything is read or written. What the name proves is little: the
protocol has no key of an environment's, so both the name and the id are what the sender says of itself, and someone with a token of the
target can say another's. **The token is what authorizes a push** (`content:write` here), and the approval what publishes it. The list keeps a push from the wrong
environment, or to one that was never meant to take any, from happening by mistake or with a token that was made for something else.

As built (M10-B2): personal data leaves a source unscrubbed only where both hold: `Aronia:Sync:RequireScrub` is off
(it is on by default everywhere but development) and the reader's actor has `sync.readPersonalData`. Otherwise
`sync.changes` scrubs whatever was asked and says so (`scrubbed`). A push of a scrubbed page is refused
(`environmentPolicy`) only when it would replace a real `[PersonalData]` value on the target with a placeholder (an
entry live there with a non-empty value that differs; M10-C1); new entries, and entries whose personal data there is
empty or equal, push. To push real values, push from a source whose feed isn't scrubbed. A pull of a scrubbed page over
real values on the target isn't guarded: pulling scrubbed into an environment that holds real personal data is a choice
its operator makes ([11](11-dx-testing.md#environment-sync)).

As built (M10-B): "restored" means the database's stored environment identity (name and kind) isn't the host's;
"enabled" is `aronia env adopt` (`environment.adopt`), which re-stamps it. Restored mode turns off webhooks and outbound
integrations (email, the embedding provider, sync's pulls and blob fall-through) with the scheduler; `test` follows development
and staging. A production host keeps them on and reports the database as restored until it is adopted
([11](11-dx-testing.md#environment-sync)). As built (M10-B2): adopting outside production disables the restored API
webhooks, drops unsent deliveries, fails queued job runs and clears recovery requests only with the confirm token from
a dry run that shows those counts; on a production host adopting only stamps the database again and turns nothing off
(its webhooks and jobs are production's own). Before v1: adopting outside production also revokes the credentials that
came with the copy (every token, OAuth connection and session but the caller's own, service client secrets, and the
invitation and recovery links not yet used, which expire; passkeys and passwords stay), unless `keepCredentials` asks to
keep them ([11](11-dx-testing.md#environment-sync)).

As built (M8-B2): outside development, a schema apply with destructive steps runs only as an approved plan: a
person's approval of the plan's hash (`schema.approve`), with `allowDestructive` (and `plan`, the approved hash)
([04](04-schema.md#applying-plans)); development keeps `allowDestructive` alone. (M3's stand-in, the confirm token of a
dry run, is gone.) The rule is checked in the domain core (`schema.apply`, and startup through it): a host that needs a
destructive step starts with the schema pending until the approved apply. **Approval required to publish** is
`Aronia:Approvals` (`IApprovalPolicy`, asked by the domain core for every change to published state): `Required`
(every changeset), `Sites` and `Types` (changesets that change entries of them), `Clients` (publishes by `agent`,
`service` or `person` clients; unset, the environment's default: `agent` in production, so agent clients publish there
only with a person's approval of the changeset, and nothing elsewhere), and `AgentChangesets` (changesets an agent wrote
to, in the operation that publishes it too: a plan or a content migration an agent runs with `publish` is refused, and
applies without it for a person to review). `AgentChangesets` is about changesets: while it is on, a person with the right to can still
publish an agent's edits to the shared draft directly, without approval. Where one applies, a changeset's publish, its schedule, its due scheduled publish and a plan that publishes need a
valid approval of its content hash ([03](03-content-model.md#changeset-lifecycle); `refused`/`approvalRequired`, or
`conflict`/`approvalStale` when an edit dropped it), and a change made now without a changeset is refused. Agent
clients still confirm operations that change published content (scheduling a changeset included), destroy or act outside Aronia with their dry run's
token (the default confirmation policy, `IConfirmationPolicy`); a confirmation is not a boundary, an approval is. An
entry's end time is part of a confirm token's state when set, so changing it after a dry run makes the token stale
(`conflict`/`approvalStale`).

The environment, its kind and the actor appear in every Authoring API `/meta` response and in CLI and MCP output,
so production can't be mistaken for anything else.

## Approvals

- An approval binds to a changeset's **content hash** (what publishing would apply: its drafts and structural changes,
  including a `publishUntil` change and each part's end time when set, each entry's lifecycle, published base versions,
  own/effective visibility, placement or drafted place, routes, and its parent's published placement, routes and
  visibility). Any edit after approval drops it (`approvalStale`). End times and scheduled publishes form one timeline
  ([03](03-content-model.md#publish-until)); where approval is required, a changeset can't be scheduled at or after the
  end time of an entry it holds, because its approval would be stale by then, unless it is scheduled at that exact end
  time and sets or clears the end time that ends the entry (`conflict`/`approvalStale` at schedule, or
  `breaksScheduled` with that cause when setting a time would do so).
- **Approving needs a person:**
  - a first-party interactive session with recent passkey (or OIDC MFA) step-up;
  - tokens with API scopes alone can't approve.

  The CLI and MCP open the approval page in a browser (MCP through URL elicitation). A terminal-only check
  (sealed plans) is not used, because an agent could fake it.
- **Four-eyes** is optional: the approver must not be an author of the changeset.
- **As built (M8-B2):**
  - `changesets.approve` (and `schema.approve`) is refused to any actor that isn't a user (not an agent) signed in with
    a token bound to a first-party session (`refused`/`personRequired`): personal access tokens, OAuth access tokens
    (MCP hosts, the CLI), service tokens and clients and agent tokens can't approve, whatever their scopes. The session
    is read again when approving: live, the token's user, and stepped up within `Aronia:Approvals:StepUpWindow` (10
    minutes), else `refused`/`stepUpRequired` with `stepUp`, the step-up page (`/auth/step-up?return=…`).
  - The same rule (`StepUps` in the core) guards what a session-bound token does that matters as much: changing
    passkeys, a destructive `jobs.run` (M18-C), and, since M18-C's verification, minting a credential that acts without
    a session (`tokens.create`, `clients.create`, `clients.rotateSecret`), so a session can't make a token to run a
    destructive job unasked; its `stepUp` returns to `/admin/settings/connections`. It also guards what gives someone a
    way in or changes what they may do, and deleting them: `users.invite` and `users.recover` (by email or as a link),
    `users.setRoles`, `users.enable` and `users.delete`, dry runs included, with a `stepUp` that returns to `/admin/people`.
    What only takes access away isn't asked, since it can be urgent: `users.disable`, `users.revokeInvitation`,
    `clients.delete`, `tokens.revoke` and `connections.revoke`. Nor is `preview.createToken`, whose token reads previews
    and, from a session, lasts at most 15 minutes. Tokens without a session (the CLI's sign-in, a service's) aren't asked.
  - **Step-up** is recorded on the session (`stepped_up_at`, `step_up_method`): signing in with a passkey (user
    verification is always required) is one; so is signing in through an identity provider whose ID token meets the
    provider's rule (`Aronia:Identity:Providers:{name}:StepUpAmr`, default `mfa` in `amr`, or `StepUpAcr`, or
    `StepUpAnySignIn: true`, where any fresh sign-in through it counts) **and** carries an `auth_time` within the five minutes the step-up page
    uses (M8-C): the session is stepped up as of `auth_time`, not of the sign-in here, so a provider's single sign-on
    session whose second factor was a day ago (or a token without `auth_time`) starts no step-up; and, in development
    over loopback, the local developer. The step-up
    page asks again: the session's user's passkey (the request options name only their credentials; the answer must be
    theirs), or a fresh sign-in at the provider they are linked to (`prompt=login`, `max_age=300`; the callback needs
    the same linked subject, `auth_time` within five minutes and the rule), or the local developer's button. Its posts
    are same-origin with a CSRF value derived from the session; a password never steps up.
  - **Providers that say nothing about a second factor.** Some providers send neither `amr` nor `acr` (a Keycloak
    realm without a step-up flow, Dex), so by default **their users can never step up through them, and so can't
    approve, change their passkeys or do in the admin what else needs a step-up** (with built-in users off, an
    administrator invites people and sets their roles with the CLI); the "Not confirmed" page is all they see. Every way through a provider needs
    its ID token to carry `auth_time` (the freshness rule above isn't relaxed, and `iat` doesn't stand in for it: it
    says when the token was made, not when the person last proved who they are). Where it does, pick one per
    installation: configure the provider to send `mfa` in `amr` (or an `acr`) and name it in `StepUpAmr`/`StepUpAcr`;
    or set `StepUpAnySignIn: true` where the provider (or the upstream it federates) always asks for a second factor
    itself, so a fresh sign-in (by `auth_time`) is one. **Dex sends no `auth_time`** (v2.44, not even with
    `prompt=login` and `max_age`), so no rule steps up through it: Dex's users who approve step up with a passkey,
    which works for anyone with built-in users on (the step-up page offers a person's passkey whatever they signed in
    with). The account page adds a passkey only after a step-up, so the first one comes by email: an invitation
    accepted before the person first signs in through the provider (that sign-in then links to the user only with the
    provider's `LinkByEmail`, above), or, once they are linked, a recovery link, which needs
    `Aronia:Identity:Recovery:AllowLinkedUsers: true`. An empty `StepUpAmr` list doesn't mean "any sign-in":
    configuration binds an empty list as none, so the default (`mfa`) stays. The "Not confirmed" page says which it
    was: no `auth_time` (confirm with a passkey), or a sign-in that wasn't fresh or didn't meet the rule.
  - The approval records the approver as the whole actor (with the session), the time, the step-up method and a
    comment, bound to the content hash the approver sent (`contentChanged` if it differs). When a publish counts it, the
    approver is checked again (`StoredActors`: the same user row, enabled, still holding what approving this changeset
    asks, and with four-eyes not an author), so a deleted, disabled or demoted approver's approval no longer counts. What
    it asks is `changesets.approve` and `content.publish` for every entry where the publish leaves it, and
    `content.delete` for those it deletes, whether or not the approver's grants are limited (`ApprovalCoverage`). Nor does one given
    with a token that was revoked since (the approver's stored actor names the session-bound token): revoking a token
    (`tokens.revoke`, a connection's revoke, recovery's "sign out everywhere else") voids the approvals given with it, on
    purpose, since a revoked credential may have been a stolen one; the person approves again from a new session.
    Signing out, or the session or token expiring, voids nothing (M9-A): the token expired, it wasn't revoked. **A
    revoke voids for good (M9-B1):** every path that revokes tokens (`tokens.revoke`, a connection's revoke, a client's
    rotation or deletion, recovery's "sign out everywhere else", `users.disable` and `users.delete`, the OAuth
    revocation endpoint and reuse detection) marks the approvals given with them voided in the same transaction
    (`changeset_reviews.voided_at`, shown as a `voided` step in the review history), and moves an approved changeset left
    without an approval back to `in_review` (`changeset.approvalDropped`); `retention.expired` sweeps again before it
    removes token rows. So a voided approval never counts again, not when the token's row is purged a day after it
    expires, nor when a disabled approver is enabled again. The token-lineage system migrations that revoke legacy tokens
    (of already-deleted or already-disabled users) void approvals given with them in the migration's transaction; the
    next `retention.expired` sweep moves an approved changeset left without an approval back to `in_review` and records
    `changeset.approvalDropped`, as after `users.disable`, `users.delete` or a recovery that replaces a person's ways in. An expired token's row stays, revoked or not, while a queued or running
    run, a scheduled changeset, a schema approval, an approval that counts or a webhook with documents names it, so that a revoke that
    comes later (a service client's rotated secret, a connection's end) stops them (`tokenRevoked`). It goes once nothing names it, so
    there are never more of them than pieces of waiting work. A run resumed after it failed or was cancelled goes on as the
    sign-in that resumed it. A row that is missing was removed by a version that kept only revoked ones: its work goes on. A schema approval goes once another schema is applied
    (its plan can't run any more; M9-B2), and with it what kept such a row. `users.disable`, `users.delete` and a recovery that replaces a person's ways in hold the user's
    access lock exclusively and don't wait for a changeset row (ADR 0022's lock order): they void the approvals and
    leave the stored state to the next sweep. The review view (`changesets.get`, `changesets.diff`) and the list
    (`changesets.list`, with `?state=approved` and `?state=in_review` filtered by it) count approvals the same way as
    the publish gate (the same function): an approval is `current` only when the publish would count it,
    `review.approved` is true only then (`approvalStale` when approvals of this content no longer count), and they show
    `in_review` for a changeset stored as `approved` whose approvals stopped counting (an approver demoted, disabled
    meanwhile, or no longer holding what approving asks by configuration; promoted again, their approval counts).
    `changesets.unschedule` goes back to `approved` by the same count. A published changeset's approvals show as they
    were given, whatever its approver may do since: demoted, disabled or without the grants it took. Counting an approval of an
    approver with limited grants places every entry of the changeset, read together (`ChainReads`), so the database is
    asked as often for a changeset of many entries, or a list of many changesets, as for one.
  - **Content changes drop approvals however they happen:** an edit into the changeset, and also another publish that
    rebases its drafts (fields the publish set to the draft's value leave it, others get conflict markers), a schema
    plan that rewrites its drafts (nested prunes, type renames, a type's first localized field), and a direct write to
    shared state publishing applies for an entry in it (its lifecycle, published base versions, visibility, drafted
    place / placement, or a parent's published routes/placement, including cascades to descendants). The approved
    changeset goes back to `in_review` with `changeset.approvalDropped`; a side effect makes nobody its author (M8-C).
    Approvals are always counted against the current content hash, so a page showing a changeset must read it again
    rather than trust an `approved` it saw earlier. Approvals stored before these shared inputs joined the content
    hash don't count; a changeset scheduled under one fails when due and must be unscheduled and approved again. Two
    scheduled changesets changing the same entry overlap the same way: the first publish changes the entry's published
    base version, so the second fails when due with `approvalStale`; unschedule it, approve it as it now is and publish
    it again. Only approved changesets holding an affected entry or its tree descendants are checked and locked when
    shared state changes.
  - **Four-eyes** (`Aronia:Approvals:FourEyes`, default off) refuses an author (`refused`/`authorCannotApprove`):
    everyone who wrote to the changeset's drafts or structural changes, an agent's writes counting for its user, and
    whoever writes in the operation that publishes it. It is
    global, not per site, type or client kind: the policy's other settings are a flat set of reasons an approval is
    needed (any one suffices), not rules with their own settings, so "four-eyes for this type" would need rule objects
    (a type, sites, client kinds and their own four-eyes) and a precedence between overlapping rules. That shape waits
    for a need; v1 keeps one switch.
  - `Aronia:Approvals` is checked at startup (M8-C): an unknown client kind (`agent`, `service`, `person`), a site or
    content type the model doesn't have, or a `StepUpWindow` that isn't positive (or is over a day) stops the host with
    a message naming each.
  - `changesets.approve` needs the `changesets.approve` permission (the built-in `editor` and `admin` roles have it);
    only the `admin` scope covers it, which session-bound tokens carry. The CLI (`aronia cs approve`) and both MCP
    servers only point at the approval page (`/admin/changesets/{id}`, served by `AddAdmin()` since M8-C; MCP through URL elicitation where
    the host supports it, [08](08-agents.md#mcp-server)).

### Who can approve

A writer sees the names of the people who can approve their work, before asking and while it waits.

- **Who counts is the publish gate's own rule**, the same function: the right to approve and publish what the changeset
  changes, within the grants' limits, not disabled, and with four-eyes not an author. Before there is a changeset, the
  person who asks is its author to be. People who have never signed in aren't named.
- **`changesets.get`** says it (`review.approvers`) while the changeset is open or in review, to someone who may ask for its
  approval. **`entries.approvers`** says it of entries' unpublished edits before a changeset has them, to someone who may
  change each of them.
- **Names only**: at most three, in alphabetical order, with how many there are besides the person asking, and whether that
  person can approve it themselves. No email address, id or role. A person without a name, or whose name is an address, is counted and not named.
  So is the local developer on a development host.
- **With nothing to approve there are no names**: a changeset that publishing would change nothing by, or entries without an
  unpublished edit. Of several entries, only those with an edit decide.
- **Nobody** is an answer too, so that a writer hears it before they ask. Where the limits can't be worked out, because the
  changeset can't be published as it is, nothing is said.

## Who can read published content

- An entry has a **visibility**: `public` (the default), `signedIn`, or named
  [visibility groups](#visibility-m20). Since M20-A editors set it (below).
- A Query API request without a token sees `public` entries only. A read token carries the visibility groups it
  unlocks.
  Authenticating site visitors is the front end's job: it uses a server-side read token for members-only
  content.
- Responses that include content with restricted visibility are `Cache-Control: private` unless configured
  otherwise. As built (M4-B), so is every response read with a token (and so every read of a private site), and a
  preview token's are `private, no-store`.
- As built (M4-A): the Query API enforces this on the read model's `visibility` column (`IQueryAccess`, default
  `TokenQueryAccess`): no token sees `public`, a read token for the site sees `public`, `signedIn` and the groups it
  was issued with (`tokens.create` with `kind: read`, `groups`); `Aronia:Query:PrivateSites` makes a site need a token.
  Hidden entries are `not_found`, hidden references `null` (and hidden ancestors, alternates and field-fallback
  values left out), and responses with restricted content are `Cache-Control: private` with `Vary: Authorization`.
  Since M19-A, what a token may read is decided in `ReadScopes` (`Aronia.Reading`), for reads over HTTP and in process alike.
- As built (M4-B): a preview token (`arp_`) reads its stack on the Query API of its site only, sees every visibility,
  and its responses are `private, no-store`. Creating one needs `content.read` (the right to read drafts; site and
  changeset grant limits come with v1's grants, checked in the same place) and open changesets; it lasts an hour by
  default and at most 24 hours, and never outlives the token that created it. The development token counts only for a
  loopback `Host` without a foreign `Origin` or `Sec-Fetch-Site: cross-site`, like `POST /auth/local`. Setting an entry's visibility wasn't modelled in v0 (every
  published entry was `public`); since M20-A it is a system property drafted and published like placement ([below](#visibility-m20)).
- Drafts are reachable only with a preview token. There is no "signed-in authors get drafts by default" mode. That mode causes draft leaks and publicly cached draft responses.
- *As built (M14-A)*: an asset that isn't published shows in a preview through an asset URL bound to the preview token
  (`preview=`, [07](07-frontend.md#images-in-a-preview)): a grant for one asset's one file, MAC'd with a key derived from
  the media signing key, ending with the token (its expiry, its revocation after the authenticator's 10-second cache),
  served `private, no-store` and sandboxed. Like the preview link it is a bearer capability, so it lives no longer than
  the token and only in preview responses, which are themselves `private, no-store`. In the browser, each admin tab's
  preview frame has its own token cookie (a slot), `HttpOnly`; only the selector naming the slot is readable by script
  ([07](07-frontend.md#the-admin-preview-pane)).

- In a Razor front end (M19-B) the app signs visitors in with ASP.NET Core, and one hook (`options.VisitorGroups`) maps the request's user to the
  visibility groups they may read ([07](07-frontend.md#visitors-who-sign-in)). The query engine enforces them as it does a read token's, and
  a page read with them is `private`. `ReadRequest.VisitorGroups` is trusted as given, so
  only code that has authenticated the visitor may set it, while `ReadRequest.PreviewToken` is always checked.

### Visibility (M20)

Designed after looking at fifteen other CMSs ([ADR 0032](../adr/0032-visibility-is-content-inherited-down-the-tree.md)). M20-A (entry visibility), M20-B (field
visibility), M20-C (restricted files) and M20-D (the admin, [13](13-admin.md#visibility-m20)) are built, as below. The read side above
(the engine's visibility check, read tokens with groups, `VisitorGroups`, private sites) stays as it is and gains these:

- **Visibility is content.** An entry's visibility is a system property drafted and published like its placement: it
  goes into the shared draft or a changeset, is reviewed, approved, scheduled and versioned, and applies when it
  publishes. It is one value per entry, the same in every locale and site; the read model keeps a column per document,
  projected from it. A visibility is `public`, `signedIn`, or a list of groups (any of them admits a reader).
- **It narrows down the tree.** A tree page's effective visibility is its own and every ancestor's: a reader must be
  admitted by each level. A page can never be more public than its parent, so a page created under a members-only
  section is members-only without anyone remembering to set it. Publishing a page's visibility or a move recomputes its
  subtree's effective visibility, as publishing recomputes its paths; a preview stack shows the change. Entries outside
  the tree (a mounted collection, shared entries) don't inherit.
- **A type can declare a minimum** in code (`[Visibility("members")]` on the type), a level above each of its entries:
  an entry can narrow it, never widen it.
- **Groups are declared in the model** (`[VisibilityGroup("members")]` with en/nb labels; [04](04-schema.md#visibility-groups-m20)) and recorded
  in the manifest. Read tokens' groups, the visitor-groups header and Razor's `VisitorGroups` are checked against them.
  A schema plan renames a group (`[RenamedFrom]`) and refuses to remove one that entries or field rules still name,
  listing them, so a schema change never makes content more public.
- **Fields can have a visibility**, declared in code on the field (`[Visibility("members")]`), never set by editors.
  A reader the field's visibility doesn't admit gets the entry **without** the field: omitted, never `null`, so a hidden
  field can't be mistaken for an empty one. In GraphQL such a field is nullable. `select` naming it leaves it out;
  `where` or `sort` on it is refused (`usage`/`fieldHidden`; the schema is public anyway, and matching nothing would
  hide a front end's bug). Fields with a visibility are never indexed for search (full text or vector), so a search
  can't find a public entry by a hidden value. The strictest form, no reader on the Query API, is
  `[Visibility(Visibility.Nobody)]`: the field exists for authoring only. A computed value is a stored field of its
  own: it takes a `[Visibility]` as a field does, and none from the fields it is computed from (the build warns,
  [04](04-schema.md#computed-values-rules)).
- **A required reference's target must be readable by everyone who can read the referrer.** Publishing refuses a
  required reference from an entry to one with a narrower effective visibility (`validation`/`referenceRestricted`), as it
  refuses one to an entry that isn't live ([03](03-content-model.md#references)). A schema plan's step that makes a
  reference required lists the published entries whose reference publishing would then refuse, judged with the visibilities
  the plan leaves (its group renames and type minimums, and for a target page the pages above it), as it lists those whose
  target won't be live ([04](04-schema.md#schema-migrations)). A type's new minimum in a schema plan
  narrows its entries at once and leaves published referrers as they are until they are published again: the reference is
  left out for readers who can't see its target. Optional references stay `null` for
  readers who can't see the target.
- **Changing visibility** is `entries.setVisibility` (and `visibility` on `entries.create`), drafted like
  `entries.move`. It needs the permission `content.visibility` (the built-in `editor` and `admin` roles have it, `author`
  doesn't; the scope `content:write` covers it, so an agent can propose a change in its changeset and a person approves).
  Its dry run names the pages whose effective visibility changes (the subtree), and widening (anyone gaining access)
  needs the dry run's confirm token. Narrowing needs none. `content.visibility` is a content permission, so a
  [grant's limits](#grant-limits-m21) narrow it as they narrow writing.
- **One read token serves every visitor.** A read token carries the groups it may unlock; a request narrows them to the
  visitor's with `Aronia-Visitor-Groups: members, staff` (a subset of the token's; an empty header is a signed-in visitor
  in no group; without the header the token reads as it does now). The engine filters, so the front end doesn't
  have to; responses stay `private`. `@aronia-cms/client` takes `visitor: { groups }`; the token remains a server secret.
- **A direct read says `restricted`.** `resolve` and reading an entry by id or path answer a typed problem with
  the reason `restricted` (`unauthenticated`, 401, for a reader without a token or visitor groups; `refused`, 403, for one
  the visibility doesn't admit), naming the visibility it needs, so a front end can ask the visitor
  to sign in instead of showing a 404. The visitor already had the URL, so little is revealed. Listings, search, trees,
  routes, breadcrumbs and the feed still leave restricted entries out, and references to them stay `null` (no stub: the
  reference leak is the one the research found most, Umbraco's CVE-2026-69197). In GraphQL it is an error with
  `extensions.code: "restricted"`.
- **Asset files follow their asset's visibility.** A restricted asset's file is served only on a signed URL: the
  signature covers the file and an expiry rounded to the hour, valid until the end of the next hour, so a URL stays the
  same across reads within the hour and a leaked one dies within two. The engine signs it only in answers to readers who
  can see the asset; the response is `private`. It reuses the preview asset URL's design (a key derived from the media
  signing key). Public assets keep their plain URLs.
- **Webhooks** keep reading as their reader (an authoring actor, who sees everything): bodies carry restricted
  documents as before, and every entry event carries the entry's effective `visibility`, so a receiver building a public
  index can drop what isn't public. A webhook can be told to withhold them (`include: document` with
  `visibility: public`: restricted entries' events go out with ids only).
- **Caching and the feed.** A visibility change publishes like any change: its event, its cache tags (`e:`, listings,
  `r:` when routed pages change, and the `e:` tags of the entries that reference it), and `upsert`/`remove` in the feed
  for the readers it changes.
- **Checks.** The property suite's `NoteModel` gets visibility, and the read-model invariants check that no restricted
  document, field or file reaches a reader it doesn't admit on any read path (REST, batch, GraphQL, search, trees,
  routes, the feed, typed reads).

*As built (M20-A)*, with these differences from the design above:

- **Storage.** `entries.visibility` is the entry's own visibility as the shared draft has it (the published one for a
  live entry) and `entries.effective_visibility` what its documents carry; an invariant part's version records the own
  visibility it went live with. A stored value is `public`, or requirements joined by `&` (all must hold), each names
  joined by `|` (one is enough), sorted: `members|staff&vip`. `visibility_admits` in SQL and `VisibilityRule` in the core
  are the one rule (single names keep the old plain comparison). On the wire an own visibility is a list of names
  (`["members", "staff"]`) and an effective one a list of requirements (`[["members"], ["vip"]]`): `sys.visibility` and
  `sys.effectiveVisibility` in Authoring API reads, and the `visibility` of a `restricted` problem.
- **Drafted like a move.** With a changeset (or for an agent) the change is recorded there (`visibility`, a change kind
  like `move`) and applies when it publishes; setting it back to the entry's own removes it. In the shared draft a live
  entry's change publishes at once through the publishing pipeline (events, cache tags, the subtree), and a not-live
  entry's is written to the entry and applies when it first publishes. The dry run's `visibility` lists `before`,
  `after`, `widens` and the first 100 pages whose effective visibility changes (with `count`); the confirm token binds
  to them. Unchanged is a `nothingToChange` warning. `entry.visibilityChanged` is the event (tags `e:`, the type's
  listings, and `r:` for routed pages; since the M20 review also the referrers' `e:`; it carries the
  `previous` effective visibility, the one the entry was last live with, `null` when it never was live), and the feed reports the readers' `upsert`, or a `remove` to
  those who could read it before; an entry a reader never could read isn't in their feed ([06](06-api.md#query-api)).
- **Effective visibility** is the own visibility, the type's minimum and, for a placed tree page, its parent's
  effective visibility; publishing a change or a move recomputes the subtree (`Visibilities.CascadeAsync`). An entry that
  is taken down (unpublished or deleted, now, in a changeset or on schedule) keeps the effective visibility it was last
  live with, its parents' then included, until it is live again: nothing done to it, its parents or its type's minimum meanwhile
  changes who could read it, which the feed and webhooks go by. A group it alone still names that way can be removed from the model. A draft
  document's `visibility` is the entry's own in the layer, its type's minimum and its parent's effective one (for a parent that was taken down, the one it was last live with, with its own and its type's minimum now), so the drafts of
  those pages, and of pages drafted under them, are projected again too; also when a page takes its parent's visibility by being
  published for the first time, or again after it was taken down. A preview
  stack's documents show the stack's own value with the type's minimum and the parent's *published* effective value:
  a stack that changes an ancestor's visibility shows its descendants as published until it publishes.
- **The required-reference rule** checks both ways at publish: a referrer whose required reference's target fewer
  readers may read, and a target narrowed while live referrers require it (the problem lists them). Descendants whose
  ancestor changes in the same publish are checked with their stored effective visibility.
- **The visitor header.** `signedIn` is a signed-in visitor in no group (HTTP clients drop an empty header), and
  `public` alone is a visitor who isn't signed in: a front end with one read token for every visitor sends it for
  them, so the token's groups never reach an anonymous visitor (and a private site's token still works). Without the
  header the token reads with all its groups, as before. A preview token ignores the header. The response varies on
  `Authorization, Aronia-Visitor-Groups`.
- **Group names are ASCII.** Every name an operation, `tokens.create`, a read token's visitor header, Razor's
  `VisitorGroups`, `ReadRequest.VisitorGroups` or content visibility takes is 1 to 64 ASCII characters without spaces,
  `|`, `&` or `,` (`public` and `signedIn` are implied); a name outside is `usage`/`badInput` naming the group, also
  where the model declares no groups.
- **Declared groups** are checked (`tokens.create`'s groups, Razor's `VisitorGroups` and `ReadRequest.VisitorGroups`)
  only when the model declares groups, so a model from before M20 keeps its free-form (ASCII) groups until it declares them.
- **`restricted`** is 401 `unauthenticated` for a reader who isn't signed in and 403 `refused` for one who is, with
  `visibility` and `Cache-Control: no-store`. A fallback route leads to the page, which then says `restricted`. A
  route-history redirect carries only the entry's current address, so a redirect from the old address of a restricted
  fallback page (including one that later got a variant of its own) shows its new address to a reader who can't read
  the page, as any route-history redirect does; following it then says `restricted`. A singleton the reader isn't
  admitted to is still `not_found`. Typed reads: `ResolveAsync`
  gives `ResolvedRestricted` (with `SignedIn` and `Visibility`) and `EntryAsync` throws the problem.
- **Schema plans.** A group rename is `[VisibilityGroup("members", RenamedFrom = ["subscribers"])]` on the group's own
  attribute (`[RenamedFrom]` is for types and members): `rename` rewrites stored values, read tokens' groups and the
  visibilities in `entry.visibilityChanged` events (so a consumer that polls the feed after it is still told of what the group lost), and
  purges the site (`s:{site}` and `x:{site}`, where `s:` is the revalidation contract's tag for the whole site, and since
  the M20 review its `r:` tags). Removing a group is refused while entries name it (`prune` with the `groupInUse` check); read
  tokens that name it aren't counted (they unlock nothing). A type's minimum is `alterType` with
  `recomputeVisibility`, `destructive` when it widens. A `require` step or a retired field made writable again lists the
  published entries whose required reference would then be refused, by the rule above, as publishing would refuse it.
- **Not yet** (as M20-A shipped; fixed in M20-B, below): environment sync didn't carry visibility changes; a group
  rename left vector search chunks under the old name until they were indexed again; the EF Core bridge's
  `Published<T>` matched single-name visibilities only.
- **Checks.** The route programs of the property suite set visibility (now and in changesets) and check after every
  step that every live document carries its entry's effective visibility, that it is its own with its parent's, and
  that an entry that went keeps the one it was last live with, and that resolving every page as nobody gives it only when it is public and `restricted` otherwise; the note programs check
  the documents' column. `NoteModel` doesn't model visibility (the note entries aren't tree pages, and the route programs
  hold the cascade). `VisibilitySweepTests` reads a members-only article on every surface anonymously, as a visitor
  who isn't signed in, with the read token and as a signed-in visitor; `EntryVisibilityTests` holds the rest, and `LastVisibilityTests` what is told of an entry that went.

*As built (M20-B)*, field visibility, with these differences from the design above:

- **Where it goes.** `[Visibility]` on an entry type's own field or computed value (`signedIn`, declared groups, or `Visibility.Nobody`
  alone), recorded as `fields[].visibility` (`computed[].visibility`) in the manifest (names sorted). The generator refuses it (ARN0036) on a
  component's or plain object's field, the `[Title]` field, a field the type's route pattern names
  (its own segments; a `ref:` segment's target field on another type isn't checked), `public`, an undeclared group,
  and `nobody` or `signedIn` combined with other names. Its property must be nullable (`string?`, `required string?`
  for a value publishing requires) or a list: a reader it doesn't admit gets the entry without it, and a typed read has
  it `null` (a list empty). A computed value's property is `partial`, so that an instance keeps its rule ([04](04-schema.md#computed-values-rules)).
- **Who reads it.** Its rule is admitted as an entry's is (`VisibilityRule`). A preview reads every group's fields but
  never a `nobody` field (it shows what a member would see); the Authoring API, and a webhook's documents unless it
  has `visibility: public`, read every field. A response that carries a field with a visibility is `private`, as a
  restricted entry's is. A preview read's `sys.hints` (06) names only fields the document returned and the reader is
  admitted to; a withheld field is never reported as empty.
- **Left out everywhere a document is shaped**: entries, listings, trees, `resolve`, search hits, batch, GraphQL (the
  field is nullable in the SDL and the introspection, so `null` there), typed reads, expanded references and their
  stubs, field fallback, and a renamed field's deprecated alias. `where`, `sort` and a count's `by` naming it (REST, batch, GraphQL,
  typed queries) are `usage`/`fieldHidden` for a reader it doesn't admit (pointer `/where`, `/sort` or `/by`); a field that
  isn't `[Filterable]`/`[Sortable]` stays `notFilterable`/`notSortable` first.
- **On a host running an older model** than the applied one ([04](04-schema.md#applying-plans)), a field's rule is both
  models' rules joined, as requirements of an entry are: a reader needs to be admitted by each. A group only the applied
  model declares admits the readers who are in it, and `nobody` in either model admits no one. The applied model's field
  is the one with the same key, or the one it was renamed to. Fields and types the host's model doesn't have are left out.
  `where`, `sort` and `by` naming a field only the applied model restricts are `fieldHidden` on the Query API, and
  `unavailable`/`schemaAhead` for the site's own typed queries ([02](02-architecture.md#hosts-on-an-older-model)).
- **Search.** A field with a visibility, and everything below it in the entry (fields of the components and plain objects
  it holds), is never in the full-text index, the drafts' index (so `entries.search` doesn't find by it either) or the
  vector index, whatever `[Searchable]` says; a nested field inherits the rule from every field above it. Adding,
  removing or changing a field's visibility is an `alterField` step: not consumer-safe when it narrows (front ends must
  handle the field missing),
  `destructive` when it widens (more readers get its values: `allowDestructive`). When any searchable field at or below
  it — in the old or the new schema, whether it is the field itself, a component or plain object it holds, or a
  component's or plain object's own field — is affected, the step has a `dropSearchDocuments` action for every entry type
  that can hold it: their published and draft search documents and vector chunks are dropped before the indexers build
  them again after `schema.applied`, so a search before the indexer runs finds nothing through the hidden field. The
  step's description names who reads it before and after and the affected types.
- **Codegen.** The field is optional in the generated TypeScript (`signedInNote?: string | null`, with "Only for
  signed-in readers: left out for others." in its comment); the GraphQL outputs make it nullable.
- **Typed writes back.** A model's generated `ToFields` leaves a field with a visibility out when it is empty, so
  writing back what an anonymous read gave (the field `null`) never clears it; clearing it is an explicit `unset`.
- **Webhooks.** Every entry event's `data.visibility` is the entry's effective visibility when the event is
  dispatched, the one it was last live with after it went (a list of requirements, `[]` for public; `null` when the entry's row is gone). `visibility: "public"`
  (webhooks.create/update, and configured webhooks) needs `include: document` and is the only value; `""` on update
  takes it off. With it, an entry the public can't read goes out with ids only (`documentWithheld`, whatever the
  `where`), fields with a visibility are left out of the rest, and a `where` on such a field is refused when saved
  (`fieldHidden`). The admin's webhook form has it as "Only what the public may read".
- **The EF Core bridge** reads whole documents: its reader filters entries, not fields, so `Entry` and `Field` see
  fields with a visibility; code that shows one to a visitor checks the visitor itself (said on `Published<T>`).
- **Checks.** `OlderSiteHostTests` and `OlderModelTests` (a host on an older model), `FieldVisibilityTests` (every read path anonymously, as a member, as a signed-in visitor in no group and
  in a preview; `where`/`sort`; search; the schema step; webhooks), `TypedReadTests`' signed-in field, the generator's
  `VisibilityTests`; `GraphQLProperties` selects the test model's `memberNote` and `editorNote` (also through an
  expanded reference) and checks no authoring-only value, and no members-only value outside a preview, reaches either
  answer; `QueryProperties`' authoring/published agreement checks both fields for an anonymous reader and a member.
  The sample's article has a `signedInNote`.

*Verification fixes (M20-B)*: M20-A was checked again on its read and write paths; these failed a test before their
fix (`M20AFixTests`):

- **Environment sync carries visibility.** A sync item carries the entry's own visibility (`visibility`, requirements;
  absent for public, and in the three-way hash only when not public, so earlier bases stay valid), the feed includes
  `entry.visibilityChanged`, and the target sets it in the sync changeset as `entries.setVisibility` does (widening
  needs the pull's or push's confirm token). Plans gained the means: a `create` or `set` step takes `visibility`
  (refused on other steps).
- **A group rename rewrites the vector chunks' visibility** (`vector_chunks`, when the table exists), so a member's
  semantic search finds the group's entries without waiting for them to be indexed again.
- **The EF Core bridge admits combined visibilities** with `visibility_admits`, after the fallback chain, as the Query
  API does (before, a document visible to `members|staff` was left out for a member).

*As built (M20-C)*, restricted files, with these differences from the design above:

- **The URL.** A restricted asset's URL is the one it always had with `&access={expiry}~{mac}` appended: in its stub, in
  the `blob` value of the asset read whole, and so in its presets' URLs (the URL with `&preset=`). The expiry is the end of
  the hour after the one the read was made in (Unix seconds, whole UTC hours), the same for every URL of one answer. The
  MAC is the first 16 bytes (base64url) of HMAC-SHA256 over `{asset id}~{blob SHA-256}~{expiry}`, keyed with a key derived
  from the media signing key for this use only (`RestrictedAssets.DeriveKey`, as the preview asset URL's, and since M20-D
  with the host's environment name). It covers the
  file, not the transform, so `@aronia-cms/client`'s and Razor's image helpers, which append their parameters to the stub's
  URL, keep it in every `srcset`, preset and format without knowing about it (a case in `tests/fixtures/images` pins that);
  a transform outside the unsigned policy still needs `sig`, computed without `access` (or `preview`).
- **Who gets one.** `ReadScopes` gives every read whose reader sees more than public content (a read token, a visitor's
  groups over the header, Razor's `VisitorGroups`, typed reads) a signer, and the engine binds the URL of each asset whose
  effective visibility isn't `public`. Only assets the reader sees reach an answer at all, so no one else gets a URL: a
  hidden asset is `null` as before. That covers REST, batch, GraphQL, typed reads and the Razor components built on them.
  Authoring reads (`entries.get` and the rest, whose readers see everything) sign their stubs too, so the admin shows
  restricted files. So does sync's change feed (`sync.changes`, `content:read`, a reader who sees everything): each item's
  `blobs[].access` signs a restricted asset's file, so a target can fetch it for blob fall-through and `sync files`. A
  target keeps none of them. `sync push` passes the page it read on to the push target as it is, signatures included,
  which is harmless: one works only against the environment that signed it, and for two hours at most. A preview keeps its token-bound URLs instead. Rich text has no image node: an image in rich text is a
  component with an asset field, whose stub is signed like any other.
- **Serving.** The asset endpoint takes `access` out of the query before reading the transform. When any published
  document of the asset isn't `public`, the file and every transform of it (presets, widths, AVIF and WebP included) need
  a valid `access` for the current blob: without one, or with one altered, for another asset or blob, expired, or reaching
  beyond the end of the next hour, the answer is `refused`/`signatureRequired` (403, the reason an unsigned transform gets),
  checked before anything else about the file is read. With one it is served `private, max-age=` the seconds left (an
  AVIF fallback stays `no-store`). A public asset's URLs and caching are unchanged; with an `access` it is served
  `private, max-age=3600` (a URL given while it was restricted), so a shared cache never keeps a signed URL.
- **Site-only hosts** sign and verify with the key derived from `media.signing`, a shared system key the host with the CMS
  makes (`SystemKeys.Shared`), and write nothing for it (`SiteOnlyDatabaseTests`).
- **Not done:** webhook bodies read as an authoring actor through the preview reader, without a signer, so a restricted
  asset's URL in a delivery is its plain one (refused): a stored, retried delivery shouldn't carry a two-hour capability, and
  a receiver reads the file through the Query API. URLs an external transformer makes aren't signed; it fetches the plain
  URL, which a restricted asset refuses, so they fail closed. A URL already given keeps working until it expires after its
  reader loses access (a revoked read token, a narrowed group): that is the two-hour bound.
- **Checks.** `RestrictedFileTests` (a members-only PDF: no URL for an anonymous reader or a visitor not admitted, the
  member's URL the same across reads in the hour, working until the end of the next hour under the fake clock and refused
  after, the plain URL, tampered, moved and stretched signatures refused; every transform of a restricted image needs the
  signature; public assets unchanged). The visibility sweep adds a members-only image on a members-only article and
  follows every signed URL each reader got: anonymous readers and visitors who aren't signed in never get the file, a
  signed-in visitor does, and the plain URL never serves it. `SiteOnlyDatabaseTests` serves a member's Razor page with a
  signed `<img>` from a host whose database user may only read.

*Verification fixes (M20-D)*: M20-B and M20-C were checked again, merged, on every read path (batch, GraphQL fragments and
aliases, `where` and `sort` everywhere they are parsed, field fallback, stega, search snippets, vector chunks, sort cursors,
ETags and cache tags, typed reads and write-back, webhooks, sync) and on the signed URLs (replay for another asset, file or
transform, the hour boundaries, caching, a reader losing access, the site-only host, restored mode). These failed a test
before their fix (`M20BFixTests`, `M20CFixTests`):

- **A public webhook carries no draft.** A `visibility: public` webhook subscribed to draft events (`entry.created`,
  `entry.draftSaved` and the other events whose document is a draft's) delivered the draft's unpublished text. The public
  reads no draft: those events go out with ids only (`documentWithheld`), as a restricted entry's do.
- **Clocks a moment apart.** A URL made just after the hour turned on one host (the CMS) was refused by another whose clock
  was a moment behind (a site-only host, a replica), since its expiry reached past what that host could sign. Verifying
  allows five minutes of skew (`RestrictedAssets.ClockSkew`); a URL still stops working at its expiry, so the two-hour bound
  holds.
- **A restored copy's URLs work only there.** A database restored into another environment carries the media signing key,
  so a URL given to a reader of the copy (staging, a developer's machine) worked on the source. The key restricted URLs
  are signed with is derived with the host's environment name (`Aronia:EnvironmentName`, its kind when unset), so a
  site-only host must have its CMS host's name.

*Verification fixes (M20 review)*: an independent review of M20 found these; each failed a test before its fix
(`M20ReviewFixTests`, and the adapters' own tests):

- **Referrers are purged.** A visibility change purged the entry's responses, its listings and trees, but not those of
  entries that reference it, which kept showing its title and URL (or `null`) from the cache: publishing tags a
  referrer only when the stub changes, and visibility isn't in the stub. Every effective visibility change (a publish,
  the pages under it that follow, a type's minimum) now tags `e:` of each entry whose published values reference it, and
  a changeset's publish carries its visibility tags (and its cascaded pages') on its own event, the one revalidation
  reads.
- **A field's visibility step purges.** Adding, changing or removing `[Visibility]` on a field purged nothing, so a
  shared cache kept serving the field to everyone. The step has a `purgeType` action: `s:{site}` and `x:{site}` for every
  site and the type's listings, on `schema.applied`.
- **Routed pages outside the tree** (pattern-routed, mounted) name their site's `r:` tags when their visibility changes,
  as tree pages did: the routes listing carries only those.
- **A public webhook sends ids only.** With `visibility: public`, an event of an entry the public doesn't read (its
  effective visibility when dispatched; unknown counts as not public) went out without its document but with its
  payload (routes, moved paths, changed fields) and cache tags. Its `payload` is `null` and its `cacheTags` empty now,
  with `documentReason` `documentWithheld` (or `documentGone`) and the entry's `visibility`.
- **Widening needs `content.visibility` however it comes about.** A move under a more public parent widens the page and
  its subtree without a visibility change. `entries.move` (now or in a changeset) computes the pages whose effective
  visibility the move changes as `entries.setVisibility` does (its result's `visibility`), binds its confirm token to
  them, and a widening needs `content.visibility` and the dry run's confirm token (a move in a changeset too, and a plan's
  move step). Publishing checks it again for everything it publishes (`Publisher.CheckWideningAsync`): an entry live
  before and after whose effective visibility widens against what is published now needs the publisher to hold
  `content.visibility`, so a changeset whose recorded visibility has become wider since it was recorded (the entry
  narrowed meanwhile) can't be published by someone without it. The widening entries are observed, so an agent's
  confirm token for `changesets.publish` binds to them; a person's publish asks no confirm token (a scheduled publish
  has no dry run), the review shows the widening instead: `changesets.diff`'s `visibility` covers recorded moves and is
  computed against what is published now.
- **Sync asks for `content.visibility` when it changes a visibility.** `sync.push` asked for it only when a pushed item
  carried a visibility, but a public item carries none and still made a members-only entry public. A pull or push whose
  planned steps change any entry's visibility needs it.
- **The required-reference rule covers the pages that narrow with a section.** Only the published entry's own referrers
  were checked, so narrowing the home page narrowed the journal under it while the public site settings required it.
  The placed descendants that narrow with a page are checked too (as the cascade will compute them, referrers under the
  page included).
- **The adapters fail closed.** `@aronia-cms/tanstack-start` and `@aronia-cms/astro` read with all of the read token's
  groups when the app named no visitor, and cached the page publicly. Without a visitor they read as a visitor who isn't
  signed in ([07](07-frontend.md#members-only-content)); Razor already did (no `VisitorGroups` is an anonymous visitor).
- **Read tokens' group names** can't hold `|`, `&`, `,` or spaces (a model without declared groups takes free-form
  ASCII names), which the stored visibility and the visitor header use as separators.

Checked and kept as they are: a restricted asset in a field with a visibility (the field is left out before references
load, so only a reader admitted to the field and the asset gets its signed URL; a member admitted to the field but not
the asset gets `null`); sort cursors carry the last item's sort values readably, but only a reader admitted to a field may
sort on it, and a cursor is bound to its query; ETags are over the body; a URL already given works until it expires (two
hours at most) after its reader loses access; a public asset in a members-only field is as public as the asset (anyone who
lists files finds it: make the asset restricted too).

## Content and upload safety

- **Rich text is structural** (an AST with no raw HTML), so it can't carry script ([07 Frontend](07-frontend.md#rich-text)).
- **Uploads:**
  - the media type is detected from the bytes, not the name;
  - SVG is sanitized or served as an attachment;
  - coordinates are stripped, from whichever metadata carries them;
  - size limits apply per type.
- **Assets are served with** `X-Content-Type-Options: nosniff` and `Content-Security-Policy: sandbox`, plus
  `Content-Disposition: attachment` for active types. A separate asset host name is recommended. Serving
  uploads from the site's own origin makes HTML and SVG uploads an XSS vector.
- As built (M6-A): the media type is sniffed from the first bytes; uploads are cut off at their type's size limit as
  they stream; an image made of more parts than any real one is refused before the image library opens it ([10](10-platform.md#media)), and its header is checked against the pixel limit before anything decodes it (the v0 subset of
  decompression-bomb checks); coordinates (EXIF, XMP, a content credential) are stripped by re-encoding without metadata but the credits (and transforms never carry
  metadata; [10](10-platform.md#media) has the rule), and an image that can't be checked for it is refused: HEIC, without an HEVC
  decoder, and every raster image on a host without an image processor; staged uploads and the file system store's folder are
  readable by the host's user only; the
  scope and permission are checked before the upload is read; served names are ASCII in `filename` with the UTF-8
  name in `filename*`; unsigned transforms never enlarge the source, so the unsigned space stays small; SVG is never transformed and is served as an attachment; every asset response has `nosniff` and
  `Content-Security-Policy: sandbox`. Sanitizing SVG is not built (it is served as an attachment instead).
- **SSRF guards** apply to webhooks, uploads from a URL and CIMD fetches:
  - addresses are resolved and pinned;
  - private, loopback and link-local ranges are refused at connect time;
  - no redirects to them;
  - timeouts and size caps.

  As built (M6-A) for webhooks: `SafeHttp` resolves the host in its connect callback and connects only to an address it
  checked (so the answer can't change between check and connect), refuses private, loopback, link-local, CGNAT,
  multicast, documentation and reserved ranges (IPv4-mapped and NAT64 addresses by their IPv4 address; of IPv6, only what is
  routed on the internet is allowed, so neither Teredo nor 6to4), follows no
  redirect, uses no proxy, times out after 10 seconds and reads at most 2 KB of a response. Outside development a
  webhook URL must be https and not a private literal; `Aronia:Webhooks:AllowPrivateTargets` changes that for all,
  and `Aronia:Webhooks:Endpoints:{name}:AllowPrivateTargets` for one from configuration.

- <a id="unencrypted-connections"></a>**Unencrypted connections.** Outside development a host logs one warning at startup that names the
  settings whose connections may go unencrypted to somewhere that isn't clearly a private network (`UnencryptedConnectionsWarning`): a sync
  source, a webhook from configuration, an assistant model, the embedding provider, an S3 or Azure store, an identity provider or a statistics `Forward:Url` on `http:`,
  `Aronia:Email:Smtp:Security=none`, and a Postgres connection string whose `SSL Mode` is `Disable`, `Allow` or `Prefer` (Npgsql's default, which
  goes on without TLS when the server offers none). It gives the setting and the host name, never a URL or a connection string. Private and loopback addresses,
  Unix sockets, names without a dot (a container's or a service's) and names under `.localhost`, `.local`, `.internal`, `.lan`, `.home.arpa`, `.svc` and the like are
  quiet. It is a warning because a host can't tell a tunnel or a VPN from the internet by a name. A module that sends anything to
  an address from configuration registers an `IUnencryptedConnections`.
- **The review and approval UI** (M8-C, `Aronia.Admin`'s `AddAdmin()`, [ADR 0024](../adr/0024-admin-on-react-and-tanstack.md);
  since M11-B part of the admin's shell, [13](13-admin.md#structure)): `/admin/changesets` lists every changeset the
  actor can see, filtered by whose (waiting for my review, owned by me, written to by me), state and kind;
  `/admin/changesets/{id}` shows what publishing it changes, per entry and locale (each field before and after:
  rich text rendered by `@aronia-cms/react`'s `RichText` with the removed and added blocks marked, components by key as
  `changesets.diff` reports them (each added, removed or replaced with its type, the fields changed inside it, and a
  list's new order with the moved items marked), references by their entry's title, structural changes; it reads the
  diff page after page and offers Approve only once every page is shown, all with one content hash, reading it again
  from the start when the hash changed between pages), its validation, its review state and history (requests,
  approvals with how the approver stepped up, rejections, drops) and authors, a preview link when
  a site has a preview address (`sites.list`'s `preview`: `Aronia:Sites:{site}:PreviewUrl`, else its origin), and Approve (sending the content hash the person
  opened, never a newer one: when a refetch brings other content the page says so and Approve waits until they confirm
  they reviewed it as it is now) and Reject (with a comment). Refused for want of a step-up, the page keeps what the
  person asked to approve (the changeset, the hash, the comment and a random nonce) in the tab's `sessionStorage` and
  follows the problem's `stepUp` link, returning with only `?resume=<nonce>`; it approves then only when the nonce is
  that tab's and the same person's, for that changeset, under 15 minutes old and used once (signing out forgets it), and the content hash is still the one stored
  (M9-A: a link carrying an approval this browser never started approves nothing). Other refusals (four-eyes, the
  policy, a stale hash) show the problem's reason and hint. The page reads the changeset again after every action and when it
  comes back into view, never trusting an `approved` it saw. `/admin/schema/plans/{hash}` shows a schema plan's steps
  (destructive, breaking, expand-compatible, what they affect) and approves it the same way; `/admin/settings/connections`
  and `/admin/settings/passkeys` (M8-C's `/admin/account/*`, moved in M11-B without redirects) are the person's own
  (everyone's connections with `tokens.manage`), and a passkey's step-up returns there. Approve and Reject are hidden
  from an actor `access.mine` says can't approve (a convenience; the core decides). It calls the
  Authoring API only, through `@aronia-cms/client/authoring` (generated from the committed OpenAPI document), holds rules
  of none, and signs people in through the host's pages: without a session, `/auth/signin?return=` and back.

## Statistics

The optional [statistics module](10-platform.md#statistics) takes counts from outside.

- **The credential** is a service token with the scope `statistics:collect`, which the site's server holds, never the browser. It can send counts and nothing
  else: every operation refuses it. The scope has to be named: no token has it by default, and neither `*` nor `admin` stands for it at the endpoint. Whoever holds
  `tokens.manage` makes one with `tokens.create`. It signs in as any token does, so one the local developer made is refused outside development.
- **Nothing sent is trusted.** Anyone can post a view to the site or send a bot's user agent, so nothing but the numbers depends on them. The site refuses
  posts from other origins, bodies over 4 KB and fields it doesn't know, and never takes a bot's fetch from a browser. The CMS counts an entry only where it
  is published in that site and locale, caps how many different terms, addresses and hosts it keeps per site and day (the rest are "other"), and limits
  requests with a rate policy of its own (`statistics`). A flood can raise a number; it can't fill the database.
- **Terms and addresses are text typed by strangers.** Control and bidirectional characters are removed, they are shown as text only, never logged, and agents are
  told they are data.
- **Nothing about a person is stored**: referrers are hosts without paths, addresses have no query string, and terms and addresses with an `@`, a long number or
  something like a token are dropped, by rules that are a guess at the edges ([plan](../plans/statistics.md#6-privacy-rules-and-caps)). A dismissed finding
  holds its term or address, and goes with the last of its counts.
- **Reading** needs `statistics.read` and `content.read`. A [limited grant](#grant-limits-m21) reads the numbers of the entries it reaches, in the shared layer; lists for the
  whole site (searches, missing pages, referrers, bots) need it for the whole site, and `statistics.findings` gives only what the actor may see.
  Dismissing a finding needs the `content:write` scope too. Cursors are encrypted: a position in a list can be a page outside the reader's reach.

## Web hardening (on by default)

- Host header validation (`RequireHost`). Forwarded headers are trusted only from configured proxies (the host sets
  them up: see the throttles behind a proxy under [Identity](#identity)).
- Security headers on Authoring API, auth and MCP routes (CSP, `frame-ancestors`, `Referrer-Policy`). Auth pages check
  `Sec-Fetch-*`. As built: every Authoring API answer (problems and rate-limit refusals included) carries
  `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'` and
  `Referrer-Policy: no-referrer` (the production rehearsal found them missing; `RehearsalFixTests`), and so does every
  answer of the Query API (an asset's file has a policy of its own, above), of the remote MCP server at `/mcp` (its 401 challenges and rate-limit refusals too), and routing's 404 and 405
  problems under both APIs. The host sends no
  `Strict-Transport-Security`: TLS ends at the proxy in front of it, which sets HSTS for the public origin.
- CORS:
  - the Query API allows only configured origins;
  - the Authoring API allows none by default (the admin is same-origin);
  - MCP follows the MCP specification's requirements.
- CSRF: session cookies are `SameSite=Strict` with antiforgery tokens. Bearer-token routes don't accept cookies (the
  host's pages get session-bound tokens instead, ADR 0025). The posts that do read the session (the session token, the
  step-up page's, sign-out) check `Sec-Fetch-Site`/`Origin`, and those that change it carry a CSRF value derived from it.
- The review UI (`/admin`, M8-C) has the auth pages' hardening: `Content-Security-Policy: default-src 'none';
  script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; font-src 'self';
  form-action 'self'; frame-ancestors 'none'; base-uri 'none'` (no inline script or style: the host's settings reach the
  page in a meta tag; the diff shows an image's reference, never loads it from another origin (M9-A)), `X-Frame-Options: DENY`, `nosniff`, no referrer,
  `Cross-Origin-Opener-Policy: same-origin`; its index page is `no-store`, its hashed files (`/admin/static/…`, since M14-B;
  `/admin/assets` is the media library) are cached for a year as immutable, its scripts and styles sent
  with Brotli to browsers that accept it (as the scripts `Aronia.Razor` serves are), and a missing file is a 404, never the index page. Since M13-B, when a site has a preview address
  (`Aronia:Sites:{site}:PreviewUrl`, a locale's own with a host per locale, else its origin;
  [03](03-content-model.md#sites)), the policy adds `frame-src` with every site's preview origin and nothing else, so the
  editor's preview pane can frame the sites and no other origin; the admin itself still can't be
  framed. `img-src` also lists every served site's origin (with a host per locale, each locale's; origins only, never a
  path or a wildcard), from which the admin loads each site's favicon as its mark
  ([13](13-admin.md#the-admin-follows-the-chosen-site)); nothing else loads images from there. The pane's frame sends
  no referrer, and the messages between the two are bound to both origins and a protocol
  version ([07](07-frontend.md#the-admin-preview-pane)). The site's overlay trusts the admin origin only as the host
  confirms it (`GET /api/query/v1/preview`'s `adminOrigin`, from `Aronia:Admin:Origin` or the issuer), never as the
  link alone or the referrer claims it. *M14-A*: the frame is sandboxed (`allow-scripts allow-same-origin allow-forms
  allow-popups allow-popups-to-escape-sandbox`), a region's focus message is acted on only after a person's click or key
  press in the frame (user activation), and origins are compared as scheme, punycode host and port, without user info.
  *M14-A2*: the focus message also needs the frame to have the admin's focus (`document.activeElement` is the iframe:
  a click or key press in it puts it there, a gesture elsewhere in the admin takes it away), so an activation from the
  admin's own controls doesn't count. The preview site belongs on another origin than the admin: on the same origin the
  sandbox's `allow-same-origin` gives the site's scripts the admin's storage and DOM, so the host warns at startup,
  per site, when a site's preview origin is the admin's (`AdminPreviewOriginCheck`, comparing every site's and locale's
  preview address, those derived from an origin included, with `Aronia:Admin:Origin`, else the issuer; a site the host
  renders itself may share the admin's address on purpose, which the host warns about outside development: every script on
  its pages then runs where the admin does, in the frame or not, so give each a host name,
  [02](02-architecture.md#one-process-two-host-names-m19)). The sandbox can't leave `allow-same-origin` out instead: a frame
  without an origin has no storage or cookies, posts with `Origin: null`, and can't load module scripts or call its own site.
- Rate limits per actor, client and IP, with bounded keys ([06 API](06-api.md#rate-limits)), and a cap on the request bodies one actor has in
  flight at once. As built (M10-A): per API
  policy, counted per replica, an IPv6 /64 as one network, `429` with `Retry-After` and the IETF `RateLimit` headers.
  M10-B: a token counts against its actor and client only on an API that accepts it (anything else counts against
  the network, so a shared preview token sent to the Authoring API can't lock out its creator), read and preview tokens
  count as themselves; loopback is exempt by default in development only, and never when the request still carries
  forwarding headers (a proxy on the same machine that isn't a known proxy: the host warns once); the first refused
  anonymous Query API reader is logged once too, naming the address and `Aronia:RateLimits:ExemptNetworks` or a read
  token; each IPv4 /24 and IPv6 /48 also has an aggregate limit counted before its networks get keys; vector searches
  that need a new query embedding count against the `search` policy and the replica's query-embedding budget, past
  which they rank by full text.
- Problem responses never contain stack traces. `WWW-Authenticate` survives custom error pages.

### A site's pages

What the front ends send with a visitor's page. The three adapters (`aroniaHandler`, `aroniaMiddleware`, `AddRazorSite`) always send, unless the
app set the header itself:

- `X-Content-Type-Options: nosniff` and `Referrer-Policy: strict-origin-when-cross-origin`, on every answer;
- `Content-Security-Policy: frame-ancestors 'self'` on every page, error pages included. In the admin's preview pane the admin's origin is added, only as
  the host confirms it ([07](07-frontend.md#the-admin-preview-pane)).

**Who may frame the site** beside itself is the option `frameAncestors` (`FrameAncestors` in Razor): a list of sources, with or without the policy below. Where it, or the
preview pane, lets somebody in, an `X-Frame-Options` on the page is taken off, since it can't name them.

**A policy the app sets on a response itself wins.** It is sent in place of `contentSecurity`'s, so what that says about scripts and the rest is gone from the response; it only
gets `frame-ancestors`, with what the option lists, when it has none. To let another site frame the pages, use the option rather than a policy of one's own.

**In Astro with `contentSecurity` a page can't set that header**: Astro writes its policy over one in `Astro.response.headers`, without a word. What works there:

- A page that is stricter, or looser, about who may frame it says so in its own frontmatter: `Astro.csp?.insertDirective("frame-ancestors 'none'")`. The rest of the
  policy stays, and the option's `frameAncestors` isn't added. Under the dev server, which has no policy, it does nothing. In a layout or component it may come after the headers are made.
- A whole policy of one's own is set on an endpoint's `Response`, or by a middleware after `aroniaMiddleware` in a `sequence`: `response.headers.set(…)` on what `next()` gave.

Without `contentSecurity`, `Astro.response.headers` works as anywhere else.

**What a page may load** is the option `contentSecurity` (`ContentSecurity` in Razor). The starters and the samples set it, so a new project has a full
policy; a site without the option gets no more than the above, so upgrading a package blocks nothing on it.

```
default-src 'self'; script-src 'self' {the page's own inline scripts, by hash}; style-src 'self' 'unsafe-inline'; img-src 'self' data: https:;
media-src 'self' https:; font-src 'self' data:; connect-src 'self'; frame-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self';
frame-ancestors 'self'
```

- **A script from elsewhere is allowed in one place**: its origin in `contentSecurity.scripts` (`web/src/server.ts`, `web/astro.config.mjs` or `Program.cs`), and
  in `connect` when it sends something home. `styles`, `images`, `media`, `fonts`, `frames` and `forms` are the others. Each is a list of sources; one with a
  space, comma, semicolon or anything outside ASCII (a host name has its `xn--` form) is refused when the site starts. An inline script of the site's own is better in a file.
- **No nonce reaches a visitor**: a page kept in a shared cache would give everyone the same one. Scripts are allowed by hash, so a page and its header can
  be cached together. TanStack Start's router writes inline scripts: the adapter renders with a nonce nobody can guess, lists the scripts
  that carry it by their SHA-256, and takes the nonce out of the HTML. Text that got into a page as markup has no nonce, so its scripts are never listed. Astro
  hashes the scripts it writes itself (`security.csp`). A Razor site has no inline script.
- **Structured data** is a data block, which the policy doesn't govern. **The overlay, its stream and the statistics collector** are the site's own address.
- **Inline styles are allowed**: a focal point is a `style` attribute, and the overlay brings a `<style>`.
- **Images and media over https** are allowed from anywhere: the public address of the CMS's files (`Aronia:Media:BaseUrl`) isn't known to a JavaScript front
  end, whose `ARONIA_URL` may be an internal address that shouldn't be published in a header. While the page and `ARONIA_URL` are both on the loopback, the
  CMS's origin is added, so a production build shows its images on a developer's machine. An installation without TLS lists the CMS's origin in `images`; the
  Razor site adds an `Aronia:Media:BaseUrl` over http itself.
- **Development is looser**: inline and evaluated scripts, WebSockets, workers from blobs and images over http are allowed, which hot reload needs. Astro has no
  policy at all under its dev server. Try a change to the policy in a production build.

What it doesn't cover: a page that reaches `aroniaHandler` compressed (`Content-Encoding`) can't be read, so its scripts can't be listed: it is passed on byte for byte with
`nosniff`, the referrer policy and `frame-ancestors`, without the rest of the policy, and the log says so once. Compress after the handler. The answer to a `HEAD` that the page cache doesn't have has no page to
read either: it leaves out the same part of the policy and is `no-store`, so a cache in front never updates the page it keeps from it. Files a front end's static server sends before the adapter (stylesheets, scripts, `public/`) don't carry these headers, and nor do pages
Astro prerenders: their policy is a `<meta>` element, which can't say who may frame them, so the web server in front adds `frame-ancestors` and the rest. In TanStack
Start an inline script that a route adds to the head only during navigation in the browser isn't in the first page's list and is blocked. HSTS is
the proxy's, as for the CMS.

The rule is written twice, in `packages/client/src/security.ts` and `Aronia.Razor`'s `SiteHeaders`; both run `tests/fixtures/security/cases.json`. In a browser it is held by
`scripts/site-browser.mjs`, which `e2e-template.sh` and `e2e-razor.sh` run on every front end.

### A site and the admin on one host name

A site and `/admin` may share a host name, in production too: with the Razor front end in the host (M19,
[07](07-frontend.md#the-razor-front-end-m19)), or with another front end behind a proxy that splits by path. It is simpler to
run and fine for many smaller sites, and it is each developer's choice. Separate host names are the recommendation.

The risk to know: the browser then treats the site and the admin as one origin. Script that gets into a public page
(a third-party tag, an injection bug in a template) runs with the session of an editor who visits it and can call the
Authoring API as that person, within their rights. `HttpOnly` cookies and the admin's own CSP don't stop it. Approving and
other actions that need a step-up still need the person, unless they stepped up a moment ago. What lowers the risk:

- give the CMS its own host name, from the same process (`Aronia:Admin:Origin` and `Aronia:Identity:Issuer`, beside the site's origin): each
  then answers on its own only ([02](02-architecture.md#one-process-two-host-names-m19));
- run the site in a [site-only host](02-architecture.md#site-only-hosts-m19), with a database user that may only read;
- keep the starters' `Content-Security-Policy` on [the site's pages](#a-sites-pages) and load no third-party script there.

Two host names under one domain (`www.example.com` and `cms.example.com`) are enough: they are two origins, and the admin's cookies are
the CMS's host name's alone. `aronia doctor` mentions a shared host name as a note (`info`), never as a warning or an error.

## Audit

- **The event log is the audit trail** ([10 Platform](10-platform.md#event-log)). Every operation that changes
  something writes events with its actor (user, client id and name) and the changeset. Each
  event references the versions it created. Refusals are recorded too (as `operation.refused`, rate-limited), so
  attempts to get around a rule are visible. As built (M3): writes' events carry the actor and its client; tokens
  write `token.created` and `token.revoked` (audit class, never the secret); refusals
  write `operation.refused`: the policy's, and the rules' in handlers (a grant's limit, four-eyes, a missing step-up; every `refused` problem), a run's chunks included,
  with the operation, the reason, and the entry and changeset the call names. They are limited so nobody can fill the log
  (`RefusalLimit`, per process): the same refusal once a minute, and 30 a minute for an actor; the `aronia.operation.executions` metric counts every one.
  A call without a valid token is no refusal of an operation, and writes nothing. As built (M7): connections write `authorization.created` and `authorization.revoked`, and an
  OAuth client's writes carry it as the actor's client. An event's actor is the user, the client and the assistant's mark: the IP address, the token, the
  session and the connection aren't recorded. As built (M8-A): `user.invited`,
  `user.joined` (an invitation accepted), `user.provisioned` (just in time), `user.rolesChanged` (assigned or from a
  provider), `user.disabled`, `user.enabled`, `user.recovered` and `user.deleted` (M11-A2 adds `user.preferencesChanged`, M15-B `user.invitationRevoked`, and
  handed links `user.invited`'s `delivery` and `user.recoveryLinkMade`); a sign-in itself writes no event. M8-B1 adds
  `client.registered`, `client.secretRotated` and `client.deleted` (never a secret).
- **One entry's events** (`entries.events`, `GET /entries/{id}/events`, newest first, paged, which the admin's history
  uses): anyone who may read content (`content:read`, and the entry) sees its content events, the types `entry.*`,
  `changeset.*` and `draft.*` (`draft.leaseTakenOver`): they name nothing more than the entry and its changesets
  already show (who wrote, published or moved it, when, and which fields). Events of changesets the actor doesn't see
  are left out before paging ([Changesets and sites](#changesets-and-sites)). Everything else the log records with the
  entry's id (an `operation.refused`, say) is the audit trail: it needs `audit.read`, except an actor's own events,
  which it always sees. Each event's actor carries its display name.
- **The whole log** (`events.list`, `GET /events`, `aronia events`, the admin's System › Events) needs `audit.read`
  and the `admin` scope; `events.types` needs the `admin` scope and labels every type (its names, labels and retention
  classes are documentation). Filters combine with AND: `type` (an exact name, `prefix.*` or `*`), `actor` (an id or
  `me`), `client`, `entry`, `changeset`, and `since` (inclusive). Each page is by `position` descending, `limit` 1 to
  100 (default 20), continued with `cursor`; a bad cursor is `usage`/`badCursor`. Each item carries the event's id,
  type, retention class, entry and changeset ids, actor with display name, time and payload. For a reader whose grant
  limits sites, events are filtered in SQL before the limit: an event naming a changeset needs that changeset to be
  seen ([Changesets and sites](#changesets-and-sites)), an event naming an entry needs the entry's site to be read (a
  shared entry is readable; a missing entry row hides the event), and an event naming neither (a platform event such as
  `token.created` or `schema.applied`) is shown. Filtering by an entry or changeset the actor can't see gives an empty
  page, never a 404. Payloads are filtered too: for a limited reader, a `changeset.published` event keeps only `entry`
  and `type` for each entry of a site they don't read (or one no longer there), and a `changeset.failed` event drops
  those places. A `changeset.failed` event from an older version loses its `detail` text for every reader, since it may
  name field values.
- The log is retained forever by default. An audit that is only a log category disappears at the Warning log level.
- When a user is deleted, their name and email are redacted from events. A pseudonymous id stays. As built (M8-A):
  `users.delete` removes the assistant's usage rows, and replaces the user's id with `deleted-user:{random}` as the actor and as `user` in payloads (and
  wherever an actor's or a payload's `client` spells it, as a personal token named after them would), and removes
  `email`, `name` and `userName` from those payloads (by index). Since M12-A the actor references inside payloads get
  the pseudonym the same way, without a `name` or `email`: since M12-A2 exactly the members that hold one
  (`EventPayloadActors.Members` in the core: a changeset event's `owner`, `draft.leaseTakenOver`'s `from`; a payload
  type that adds an actor member adds it there), where the reference's kind is `user` and its id the user's. Nothing
  else in a payload is touched (an object elsewhere whose `id` happens to be the same text is no actor reference), and
  each member is found through its own index (`events_payload_owner`, `events_payload_from`, both
  partial to references of kind `user`), so a
  deletion reads only the events that name the user. The operation's own events (`user.deleted`, and
  `authorization.revoked` for each connection revoked with the user) name only the pseudonym. Identity rows that name
  the user as who did something (`users.invited_by`, `user_links.created_by`, `api_tokens.created_by`, `clients.created_by`, `grants.granted_by`,
  `recovery_requests.created_by`) name the
  pseudonym too, as do their runs (whose run it is goes by the id, so a later user with the address has none of them), and the throttles and queued recovery requests keyed by their address are removed. What a
  run stores of how it went calls them "whoever started the run". It can still name the owner of a changeset without a title, or who had an
  entry open, until the run is pruned. Content records
  (versions, drafts, changesets) and platform rows (`job_runs.actor`, `webhooks.created_by`, `blobs.created_by`) keep
  the actor reference they were written with, and an idempotency key's stored result (24 hours) keeps the response
  as sent, without a secret it showed once.

## Threats and where they are handled

| Threat | Handled by |
|---|---|
| A prompt-injected agent publishes or deletes | Scopes, per-client agent changesets, confirm tokens, environment policy, person-only approvals, "content is data" instructions |
| An agent works around a refusal (other ref spelling, env, token) | Refusals are checked on the server against the actor and the resource, not the spelling. Attempts are audited. |
| Draft content leaks to the public | Separate Query API, preview tokens only, `private, no-store` for previews |
| Stored XSS through content or uploads | AST rich text, upload sniffing and sanitizing, sandbox CSP, a separate asset host |
| Script on a public page acts as an editor, when the site and the admin share a host name (M19) | Documented, not prevented: another host name or a site-only host separates them ([above](#a-site-and-the-admin-on-one-host-name)); step-up for approvals |
| SSRF through webhooks, imports or CIMD | Connect-time address checks, pinning, no private redirects |
| Token theft | Short-lived reference tokens, rotation with reuse detection, prefixes for secret scanning, connection revocation |
| A malicious OAuth client or a client id that points inward (as built, M7) | CIMD fetched through the SSRF guard, exact redirect matching, the client's host and loopback warnings on the consent page, tokens bound to one resource, a code or refresh token reused revokes the connection |
| A user takes another's grants with an unverified email at the OIDC provider (as built, M7) | The email is the user id only when the ID token says `email_verified: true`; else the provider's subject. `Aronia:Identity:Oidc:TrustEmailWithoutVerification` trusts an email without the claim, per provider: turn it on only for a provider that issues verified emails alone (a single-tenant workforce directory), since anyone who can set an unverified email there could sign in as that address and inherit its grants. |
| A mailbox taken over to recover someone's user (as built, M8-A) | Recovery links are short-lived and single use; a notice goes to the address on every recovery; recovery never silently revokes (so the owner's devices keep working and can disable the user); throttles per address and IP. The per-address limit (3 an hour) also lets anyone hold back one person's recovery for an hour by asking first; M10-A's rate limits bound how many addresses one network can do that to (the identity policy, and the per-IP recovery throttle now per network), but holding back a single address stays possible: accepted, since the per-address cap is what protects the mailbox, and a user with a passkey needs no recovery |
| Recovery by email sidesteps an identity provider's multi-factor rules, conditional access or offboarding (as built, M8-A2) | Users linked to a provider get no recovery link and their recovery links stop working once linked, unless `Aronia:Identity:Recovery:AllowLinkedUsers`; a user removed at the provider can't get a new passkey here by email (passkeys registered before, and existing connections, still need `users.disable`) |
| A recovery request reveals whether an address is a user (by its answer, timing or a mail failure; as built, M8-A2) | The request only records the address and queues the job, the same work for every address; the job looks it up and mails outside the request |
| An identity provider's subject posing as an email address (as built, M8-A) | Users are keyed by a trusted email or a subject that isn't email-shaped; such a sign-in is refused |
| One provider's subject signing in as another provider's user with the same id (as built, M8-A2) | Existing users are found only by a linked login or a trusted email, never by a bare subject; a new subject-keyed user whose id is taken is refused; the profile is updated only from a linked provider |
| Per-IP throttles defeated or turned on everyone behind a proxy (as built, M8-A2) | The client address comes from `X-Forwarded-For` only from the proxies named in `Aronia:ForwardedHeaders` (documented above and in the template) |
| Floods of requests, or of made-up tokens, exhausting a replica or storage (M10-A) | Rate limits per API, per actor and client for valid tokens and per network otherwise ([06](06-api.md#rate-limits)); a token is looked up only while its network has requests left; the key table is bounded (exact keys up to a cap, then shared counters by hash); per-flow security throttles stay in Postgres across replicas. M10-B: a token counts against its user only where it is accepted; a network prefix (IPv4 /24, IPv6 /48) is limited as a whole before its networks get keys, so one party's addresses can't crowd others into the shared counters; loopback isn't exempt outside development or with forwarding headers. JSON bodies an actor has in flight are capped together (`BodyBytesPerActor`) |
| A sync source used to reach inside, or to plant other bytes (M10-B) | Sources are configured on the target's host only (never named in a request); fetched through `SafeHttp` (public addresses only outside development unless the source allows private networks, no redirects, a timeout covering the whole read); a fall-through file is kept only when its SHA-256 and size match the blob the sync recorded, and requests for one missing file share one fetch; a target reads a page of at most `Aronia:Sync:MaxResponseBytes`; the source token reads (`content:read`); users, tokens, identity and secrets are never in the feed, and `--scrub` keeps `[PersonalData]` values on the source |
| A source's personal data copied into a lower environment by a token that merely reads content (M10-B2) | Outside development a source scrubs `[PersonalData]` values whatever is asked (`Aronia:Sync:RequireScrub`); with it off, only an actor holding `sync.readPersonalData`, which neither `*` nor any built-in role grants, reads them unscrubbed; scrubbing gives values that publish (the build checks, ARN0029); a scrubbed page isn't pushed over real values (M10-C1). Not guarded: pulling a scrubbed page into an environment that holds real values (the placeholders replace them; a pull is meant to bring a higher environment's content down) |
| Content made to look older than it is: an agent or editor backdating a post so it reads as published long ago (issue 72) | An original publish time needs `content.backdate`, which neither `*` nor any built-in role grants; it applies only to an entry's first publish and never to a time later than now; the event log, change feed and webhooks keep the moment it really published. Not guarded: a modelled date field, which is content like any other |
| Content that instructs the admin assistant (M22, designed) | Its writes go to a changeset per conversation and never to the shared draft; the loop, not the model, sets the target; it has no tool to publish, approve or change the platform; confirmations go to the person (Apply in the panel) and the host keeps the confirm token ([08](08-agents.md#where-its-writes-go), [ADR 0035](../adr/0035-the-assistant-writes-in-its-own-changeset.md)). Its writes' actor is confined to that changeset (`Actor.ConfinedTo`), so the core refuses content a module's tool writes elsewhere (`outsideChangeset`). Personal data is withheld from entry reads, write results and conflict markers, not from titles, diffs and search; whether content may go to the provider is the operator's decision |
| Someone spending the host's model budget through the assistant (M22, designed) | Only a session-bound token calls its endpoint, and the session and the person's rights are read again at every step; `assistant.use`; one running turn per person across replicas; a daily budget per person, which charges an estimate when the provider reports no usage, a step limit per turn, a size limit on the conversation and the `assistant` rate policy; off in restored mode |
| Anonymous searches spending the embedding provider (M10-B) | A query embedding is cached per replica (LRU); a new one counts against the `search` rate policy and the replica's query budget (a rate and a concurrency, apart from the indexer's); past either the search ranks by full text (uncached, with a warning), so cost stays bounded and search keeps answering |
| Content sent to the embedding provider | With vector search on, the title and `[Searchable]` text of every published entry goes to the configured provider, those of entries only members read included, and so do visitors' searches; fields with a visibility and `[PersonalData]` fields never do ([10](10-platform.md#search)). Which provider may have the rest is the operator's decision |
| An IPv6 client rotating addresses inside its /64 to get around per-IP throttles (M10-A) | Every per-IP limit and throttle keys on the network: an IPv4 address or an IPv6 /64 (recovery and password attempts too, since M10-A) |
| A user administrator disables or deletes someone with more rights (as built, M8-A2) | `users.disable`, `users.enable` and `users.delete` need every permission the target holds, in the domain core; since M8-B1 so do `tokens.revoke` on another user's token, `connections.revoke` on another user's connection and `users.invite` of an existing user (it renames them and replaces their pending link), dry runs included |
| A second identity provider vouching for an address takes over the account of someone who signs in another way (M8-B1) | A trusted email finds only a user with no sign-in method yet, unless the provider sets `LinkByEmail` (its directory's addresses are the people's); the person is told to sign in the usual way, not how; the profile changes only from a linked provider |
| A deleted user's requests in flight leave tokens (or events naming them) behind, which a user invited again with the address would inherit (M8-B1) | Deletion takes the user's access lock exclusively and the user's writes share it; later writes find their token gone; tokens name the user row's creation time and stop working when it changes |
| Dynamic registration flooded, or used to pose as a known app (M8-B1) | Public clients only; redirect URIs on loopback or the allow-list (checked at every authorization); per network (an IPv4 address or an IPv6 /64) 10 registrations an hour and 20 unused, 500 unused in all with one unused registration making room (M8-B2): the oldest from the network holding the most, never one with an authorization request still waiting (M8-C); unused registrations expire in a day; loopback redirects as IP literals, never mixed with web redirects; the consent page says the name isn't verified and names the host it returns to; the client's name on tokens and changesets carries that host |
| A device code phished: someone gets a person to enter a code they started (M8-B1) | Device codes for the host's own CLI only; the consent page shows the client, the scopes and the code with a warning to deny unless the person just ran `aronia login`; codes last 10 minutes and are used once; user codes have about 2.6 × 10¹⁰ values and 20 tries per IP in 15 minutes |
| A remembered consent used by another local app to get tokens without the person looking (M8-B1) | Consent is remembered only for https redirect URIs on a non-loopback host; loopback and app-scheme redirects, and device sign-ins, are asked every time |
| A service client's secret leaked (M8-B1) | Secrets are hashed and shown once; they go only to the token endpoint; access tokens last an hour; `clients.rotateSecret` and `clients.delete` revoke the tokens issued with it; the client's roles grant only what its registrar has; and it mints nothing that would outlive that (M8-B2): `tokens.create` and `clients.create`/`rotateSecret`/`delete` are refused to a service client acting with its own token (`refused`/`serviceClient`), whatever its roles; an agent or the assistant that registers a service client marks it an agent's (issue 833), so every token it issues is an agent's token and is refused `NoAgents` operations, and an agent or the assistant can rotate only a client with that mark (otherwise `refused`/`agentNotAllowed`, for a person to rotate; a person rotating an agent's client leaves the mark); the preview tokens it makes end with the access token that made them |
| A user's runs or scheduled changesets act after the user is deleted or disabled, or as a later user with the same id (M8-B2) | Deletion and disabling take the user's access lock exclusively and cancel their runs; every run chunk, due changeset and counted approval re-checks its stored actor (`StoredActors`): the same user row, enabled, token not revoked, rights read again; run chunks and a run's publish are authorized again with them (M8-C) |
| A phished password, or a provider session without its second factor, registers a passkey that then steps up (M9-A) | Adding a passkey from the account page needs a step-up (a passkey, or the provider's multi-factor sign-in within the window), never a fresh sign-in alone; a first passkey otherwise comes only from an invitation or recovery link |
| An invitation or recovery link handed back (`delivery: link`) instead of emailed: someone with `users.manage` alone takes one for an address configuration makes an administrator, or the link lands in an agent's transcript or a stored result | The actor needs every permission the address will hold, configuration grants included; agents' and services' tokens are refused; a person confirms with the dry run's token; results are stored for retries without the link (`IShownOnceResult`), and events record only the delivery; the link lasts 24 hours |
| An administrator takes a recovery link for a peer with the same rights (`users.recover`) and registers a passkey beside theirs, then acts or approves as them | A recovery link someone else made always replaces the user's other passkeys and password and revokes their tokens, connections and sessions when used, so the takeover locks the real person out visibly; `user.recoveryLinkMade` records who made it |
| Signing out voids what a person approved in the session, or a revoked (possibly stolen) token's approval keeps counting (M9-A) | Sign-out expires the session's tokens; only a revoke voids approvals given with a token; the review view counts approvals with the publish gate's own function |
| An agent (or a stolen token) approves its own changeset, or a script fakes a person's approval (M8-B2) | Approving needs a token bound to a first-party session with a recent step-up (a passkey with user verification, or the provider's multi-factor sign-in), checked in the domain core; the approval binds to the content hash and any edit drops it; four-eyes optional; the approver is checked again when the approval is used |
| A token request or consent racing a user's deletion deadlocks or answers 500 (M8-B2) | One lock order (ADR 0022): the user's row before the connection and its grants; a deadlock is retried once, then `temporarily_unavailable` |
| Lost audit trail | Events written in the same transaction as the change |
