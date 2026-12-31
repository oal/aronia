# Changesets and approvals

- Approvals (M8-B2): the gate is `ChangesetReviews.EnsureApprovedAsync`, called through
  `PublishFinalization.CheckApprovalAsync` (which checks the content hash first) from `ChangesetPublishing.PublishAsync`
  (every changeset publish: the operation, scheduled publishes, plans), the schedule handler and
  `DueWorkPublisher.TryJointMomentAsync` (a due changeset with takedowns together); direct publishes go
  through `ChangesetReviews.EnsureDirectAllowed` in `Publisher.RunAsync` (and restore). Don't add a publish path that
  skips them. Whether the approvals given are enough is `ApprovalCoverage`'s to say, wherever it is asked (the gate, what a view shows, unschedule). A write into a changeset goes through `ChangesetRules.ForWriteAsync` (via `WriteTargets.ResolveAsync`,
  `AgentChangesetAsync`, add/remove entry) before its entry locks: it records the author and, for an approved
  changeset, takes its lock exclusively so `ChangesetReviews.FlushWritesAsync` (run by the executor after the handler)
  can drop the approval. Review steps are ordered by `changeset_reviews.seq` (times can be equal under a fake clock).
  Approving needs `ctx.Actor.SessionId` (a session-bound token) and a stepped-up session: tests get one with
  `SignInBrowser.RegisterPasskeyAsync` (or a provider sign-in at `/auth/signin?return=`), `SignInBrowser.SessionTokenAsync`
  and `SignInBrowser.StepUpAsync` (`ApprovalTests`), or insert a stepped-up `user_sessions` row and run the operation
  with `Actor.LocalDeveloper(...) with { SessionId = … }` (`SchemaPlanTests`). Nothing acts through a stored actor
  without `StoredActors.RecheckAsync` (runs' chunks, due changesets, counted approvals and schema approvals); lock order
  is in ADR 0022's last section.
- A changeset's content
  changing as a side effect (a rebase, a schema rewrite) calls `ctx.RecordContentChange`, so `FlushWritesAsync` drops
  its approval without making anyone an author; run chunks pass their input to `RunInTransactionAsync`, which
  authorizes it again.
- A scheduled changeset is validated at its `publishAt`; an open or failed one at now. Its `publishUntil` changes set or clear end times on parts it doesn't unpublish when any part of the entry is live after it publishes, and a change due at a part's old end time is the later will (03, publish until).
