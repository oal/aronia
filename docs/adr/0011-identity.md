# Built-in users with passkeys, OIDC, and our own OAuth 2.1 server

Aronia has a minimal built-in user store (passkeys first, passwords optional), first-class OIDC sign-in, and its own
OAuth 2.1 authorization server for the CLI, MCP hosts, services and the future admin. MCP needs an
authorization server the CMS controls (CIMD, DCR, consent per scope, connections that can be revoked), as experience with editor-facing MCP modules shows. Requiring an external IdP would make local development and small installations harder.

## Considered options

- **External IdP only:** less to build, but it needs an IdP even for local development, and MCP OAuth would still
  need an AS.
- **Delegating to the host app's auth:** most flexible, least turnkey, and agents' token flows become the host's
  problem.

## Consequences

- We own security-sensitive code (consent, token rotation, CIMD fetching). It needs dedicated review and tests.
- Approvals can require passkey step-up, a boundary that agents can't satisfy.
- The authorization server is our own over the token store, not OpenIddict as first planned
  ([ADR 0023](0023-v0-authorization-server-over-the-token-store.md)): built minimal for v0, and kept and extended for v1 (M8).
