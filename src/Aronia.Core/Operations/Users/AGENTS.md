# Users, passkeys and tokens

- Users (M8-A): the rules (linking by verified email, provisioning, role mapping, links, throttles, lockout, disabled
  users, sessions) live in the core's `UserAccounts`; `Aronia.Identity` only does WebAuthn (`Passkeys`), password
  hashing and the pages. A user's access is `AccessGrants.LoadAsync` (configuration grants plus stored ones); roles are
  defined in configuration only. Passkey tests use `SoftwarePasskey` and `SignInBrowser` (Aronia.Testing) against a
  host started with `listen: true`, and read invitation and recovery links from `DevelopmentEmailSender.Sent`
  (`UserIdentityTests`). Recovery emails go out from the `users.recovery` job, never the request: tests call
  `JobScheduler.RunPendingAsync` after asking. An identity provider's sign-in finds an existing user only by a linked
  login or a trusted email, never by a bare subject; keep it that way (M8-A2). Built-in users are on by default, so an
  authorization goes to `/oauth/signin` first: a scripted
  browser follows the provider's `data-provider` link there (the test browsers and `scripts/mcp-claude.mjs` do). Read
  events in tests from `aronia.events` (there is no `GET /events` yet). Tokens made
  with them carry their connection (`details.authorization`) and are revoked with it. Whether a connection is the
  CLI's (first-party) is decided at authorize time and stored on it; never derive it from a token request. Outside
  development `Aronia:Identity:Issuer` is required.
- A person's own passkeys change only through `passkeys.*` from a session-bound token (`PasskeyRules`); the WebAuthn
  part is `IPasskeyCeremonies`, which `Aronia.Identity` implements on the current request. A changeset's content
  changing as a side effect (a rebase, a schema rewrite) calls `ctx.RecordContentChange`, so `FlushWritesAsync` drops
  its approval without making anyone an author; run chunks pass their input to `RunInTransactionAsync`, which
  authorizes it again.
- Every path that revokes tokens calls `ChangesetReviews.VoidRevokedAsync` in its transaction (approvals given with a
  revoked token are voided for good; `moveState: false` where the transaction holds a user's access lock exclusively,
  see ADR 0022's lock order). A new revoking path must call it too; never purge a token's row, revoked or not, that stored
  work still names: what comes to store an `Actor` to act as later joins `PruneOAuthTokensSql`, in both storages.
