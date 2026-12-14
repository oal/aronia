# The admin calls the Authoring API with session-bound tokens

M8-C's review and approval UI (and later the admin) is a static bundle the host serves ([ADR 0024](0024-admin-on-react-and-tanstack.md)),
talking to the Authoring API only. Approving a changeset needs a person in a first-party interactive session with a
recent step-up, which no token with API scopes alone may stand in for (docs/spec/09-security.md#approvals). Sessions
live in the `aronia_session` cookie the host's sign-in pages set (`HttpOnly`, `SameSite=Strict`; its name now follows
[09](../spec/09-security.md#identity): the port in development, `Aronia:Identity:SessionCookie`). The question was how a
page on the host calls the API as that session. We chose **session-bound bearer tokens**: the page posts to
`POST /auth/session/token` (same origin, the session cookie) and gets a short-lived OAuth access token (`aro_`, at most
15 minutes, never past the session) for the Authoring API that names the session (`details.session`). The page calls
the API with it as `Authorization: Bearer`, as every other client does; approving checks the token's session (live, the
same user, stepped up within `Aronia:Approvals:StepUpWindow`), read again from storage at that moment.

The trade-off: accepting the session cookie on the Authoring API itself (same-site requests, an antiforgery header)
would save a round trip and keep no token in the page's memory. But it would make every Authoring API endpoint a
cookie-authenticated one, so every one of them (some 80 operations, and modules' own) would need CSRF protection and
the `Origin`/`Sec-Fetch-Site` checks, and a mistake in any would let another site act as the person. "Bearer-token routes
don't accept cookies" (09, web hardening) stays true with session-bound tokens: CSRF is confined to two endpoints on the
auth pages (the token endpoint and the step-up posts), which already carry the auth pages' hardening. A script that
runs on the host's origin (XSS) could read the token, but it could equally make cookie-authenticated requests; the token
lasts minutes and dies with the session, and approving still needs the session's recent step-up, which only the
person's passkey or provider sign-in gives.

## Considered options

- **The session cookie on the Authoring API** (`SameSite=Strict`, an antiforgery header on unsafe methods): no token
  in the page, but CSRF on every endpoint, and the API would accept two kinds of credential with different rules.
- **The authorization code flow with PKCE for an admin client** (09's table for "the admin (later)"): standard, but a
  public client in the browser gets a refresh token or repeats the flow every hour, and the approval still needs the
  session's step-up, so the session has to be consulted anyway.
- **Session-bound tokens (chosen):** the API stays bearer-only; the page asks for a token while its session lasts; the
  token names the session, which approvals check.

## Consequences

- `POST /auth/session/token` answers `401` with `signIn` (`/auth/signin?return=`) when the browser has no session; the
  sign-in page returns to the path once the person signed in, without a consent page.
- A session-bound token has the person's rights (every scope, narrowed only by their grants) and is revoked with their
  access (disabling or deleting the user). It can't mint the CLI's agent token, and its actor is not an agent.
- Approving (`changesets.approve`, `schema.approve`) is refused to any actor without a session (`personRequired`) and to
  a session without a recent step-up (`stepUpRequired`, with the step-up page's address).

## As built (M8-C)

The review UI asks for a token on its first call, and again on any call made when the token has less than a minute
left (or when a call answers 401); there is no timer, so an idle page holds an expired token until its next call, which
fetches a new one first. It keeps the token in memory only. The token answer carries the session's CSRF value, derived
from the session's stored hash, which `POST /auth/signout` needs; sign-out revokes the session and expires the tokens
issued for it (M9-A: expires, not revokes, so approvals given in the session still count; a revoke voids them).
Refused with `stepUpRequired`, the page keeps what the person asked to approve in the tab's `sessionStorage` behind a
random nonce, follows the problem's `stepUp` link and returns with the nonce alone, approving then only if the nonce is
the tab's and the content hash is unchanged (M9-A: before, the return URL carried the hash, so a crafted link approved
without a click).
