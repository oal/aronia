# Aronia's authorization server is our own, over its token store, not OpenIddict

Status: accepted for v0 (M7), and confirmed for v1 (M8-A, below).

[ADR 0011](0011-identity.md) puts the OAuth 2.1 authorization server on OpenIddict. For v0 (M7) we built the minimal
flow ourselves in `Aronia.Identity`: the authorization code grant with PKCE (S256 only) for public clients, Client ID
Metadata Documents, refresh tokens with rotation and reuse detection, revocation, and the RFC 8414 and RFC 9728
metadata. Access tokens are opaque `aro_` tokens in `api_tokens`, validated by the domain core's `TokenAuthenticator`
like every other token. Sign-in to the upstream OIDC provider uses ASP.NET Core's OpenID Connect handler, which checks
state, nonce, PKCE and the ID token.

The trade-off: OpenIddict brings protocol breadth we will want in v1 (device flow, client credentials, dynamic
registration, introspection), but on our storage rules (Npgsql and explicit SQL, no ORM, ADR 0009) it needs custom
application, authorization and token stores (well over a hundred members, many over `IQueryable`), CIMD isn't built in,
and its tokens would sit beside `api_tokens` with a second validation path, cache and revocation story. The v0 subset
is a few hundred lines on tables we already have the patterns for, and one token store keeps "revoking takes effect
within seconds" and "an agent can never do more than its user" in one place.

## Amendment (the v0 gap phase): the CLI as a first-party client

The CLI's browser sign-in uses this server. A native app can't host a Client ID Metadata Document, loopback client ids
are development-only, and DCR is v1, so the host serves the CLI's document itself at `{issuer}/oauth/clients/aronia-cli`
and recognises that id without fetching it. Clients still see a CIMD client (the id is a URL that serves its
document), and nothing is configured per host. Its redirect URIs are loopback only (RFC 8252). Unlike other clients'
tokens, its tokens are the person's own (not an agent's), and they may mint the agent token coding agents use on that
machine, which is tied to the sign-in's connection. The alternatives were a document on a project website (one more
service every host depends on) and a pre-registered client per host (configuration, and no CIMD).

Because first-party status grants more than any other client gets, it is never inferred from a request after the
fact (the gap phase's verifier showed that recomputing it at the token endpoint from the request's issuer, which comes
from the `Host` header when `Aronia:Identity:Issuer` is unset, let a fetched look-alike document pass as the CLI):

- It is decided once, at `/oauth/authorize`, only when the client id is exactly `{issuer}/oauth/clients/aronia-cli`
  for that request's issuer, and stored on the connection (`authorizations.first_party`). A client id
  on that path anywhere else is refused, never fetched.
- Codes are redeemed, and a connection's refresh tokens used, only at the issuer they were issued at (stored with the
  code and on the connection).
- `Aronia:Identity:Issuer` is required outside development, so a production issuer never comes from a request.
- The CLI's client gets tokens for the Authoring API only, and its redirect URIs are loopback IP literals
  (`127.0.0.1`, `[::1]`), not `localhost`.
- Tokens made with a connection's tokens (the agent token, preview tokens) carry the connection
  (`details.authorization`) and are revoked by it, so they don't outlive it when the hour-long access
  token that made them is purged.

## Amendment (M8-A): confirmed for v1

M8 was to decide again. We keep our own server and extend it; `Aronia.Identity` does not move to OpenIddict. What M8-B
adds, looked at concretely:

- **Dynamic client registration (RFC 7591):** a registration endpoint that validates client metadata (with the same
  rules as a CIMD document) and stores it in a `clients` table next to `client_metadata_cache`; `ClientMetadataResolver`
  resolves a registered id as it resolves a CIMD URL. OpenIddict would store it in its application store, which we would
  write ourselves on Npgsql anyway.
- **The device flow (RFC 8628):** a device authorization endpoint, a user-code page (signed in like the consent page),
  and a `device` kind in `oauth_grants` (the device code by its hash, the user code, polling interval, the authorization
  once approved); the token endpoint's polling answers (`authorization_pending`, `slow_down`, `expired_token`) are a few
  branches beside the existing grants.
- **Client credentials:** confidential clients (a hashed secret on a registered client, `client_secret_basic` or
  `client_secret_post`) get `aro_` access tokens with no user, acting as a service actor with the client's roles, which
  `TokenAuthenticator` already validates for service tokens.

Each of these is a table or a grant kind and an endpoint on the patterns M7 and the gap phase built. Moving to OpenIddict
instead would mean implementing its application, authorization, scope and token stores over Npgsql (ADR 0009), custom
event handlers for CIMD, the issuer-bound codes and refresh tokens, first-party connections decided at authorize time
and connection-bound child tokens (all M7/G-B hardening), and a second token validation path beside `api_tokens`. None of
M8's protocol breadth is blocked by staying, so the trade-off above still holds; the wire contract (endpoints,
metadata, `aro_` and `aror_` tokens, scopes) stays the same either way. The consequence stands too: this is
security-sensitive code we own, pinned by `RemoteMcpTests`, `OAuthHardeningTests`, `OAuthBindingTests` and the identity
tests M8 adds.

## Amendment (M8-B1): as built

The three additions landed on the patterns above, as planned:

- **Dynamic client registration** stores public clients in `clients` (kind `dynamic`, ids `dcr_…`), and
  `ClientMetadataResolver` resolves a `dcr_` id from it as it resolves a CIMD URL from its cache. Two choices beyond the
  plan: no registration access token (RFC 7592's read, update and delete aren't offered; a client registers again), and
  the redirect-host allow-list applies to registered clients only, since nothing vouches for their metadata, while a
  CIMD client's redirect URIs are vouched for by the host serving its document. Registrations are capped per IP and in
  all, and expire unused (the `oauth.registrations` job).
- **The device flow** is a `device` kind in `oauth_grants` with a nullable `authorization_id` (bound when the person
  approves) and a unique `user_code_hash`. Its verification page reuses the authorization request, sign-in and consent
  machinery: an authorization request without a redirect URI that names its device grant. Only the host's own CLI gets
  device codes.
- **Client credentials**: service clients in `clients` (kind `service`, ids `svc_…`, a hashed `pdcs_` secret, roles and
  scopes), and their access tokens are `api_tokens` of kind `oauth` with no user, which `TokenAuthenticator` reads as a
  service actor with the token's roles, as it reads service tokens.
- **Remembered consent** needed no table: a live connection whose scopes cover a new request is the remembered consent,
  and the re-authorization's code is issued under it.

## Considered options

- **OpenIddict with custom Npgsql stores:** the spec's choice; most of the effort goes into store plumbing for a
  subset that uses little of it.
- **OpenIddict in degraded mode:** no stores, but then codes and refresh tokens are self-contained, so single use,
  reuse detection and revocation need handlers of our own anyway.
- **Our own minimal server over the token store (chosen for v0, and kept for v1).**

## Consequences

- We own more security-sensitive protocol code; `RemoteMcpTests` pins its behaviour (PKCE, exact redirect matching,
  code and refresh reuse, audience binding, CSRF on consent, revocation).
- M8 (DCR, device flow, client credentials, the full consent and connections pages) decided again and kept this server
  (the amendments above); M8-B1 built DCR, the device flow, client credentials, remembered consent and connections as
  operations, and the connections page comes with M8-C. The wire contract (endpoints, metadata, `aro_` tokens, scopes) is what clients depend on, and
  it doesn't change with the implementation.
