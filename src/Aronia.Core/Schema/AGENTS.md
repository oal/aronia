# Schema and schema plans

- Schema plans: a model change shows up as plan steps (`schema.plan`). Integration tests pretend the database applied an
  older manifest (`SchemaPlanTests.PretendAppliedAsync`), with content stored the old way, then apply. Destructive
  steps need `allowDestructive` (and a confirm token from the dry run). Schema actions reshape storage under the
  publish lock without changing published values; anything that changes routes or values goes through `Publisher`.
  What a step finds stored is asked once the plan's entries are locked (`SchemaApplication.LockAsync`): draft writes don't take the publish lock (`SchemaConcurrentDraftTests`).
  Entries made after that aren't in the plan's judgement: a step that removes stored values asks what it removed them from and throws `JudgeAgain`, which rolls back and
  runs the operation again (`ProblemException.RunAgain`). A new step that drops something does the same, but only for what the analysis would then find
  (`SchemaAnalysis.HoldsRemovedAsync`), never for a step that only reshapes: a host that goes on making entries would use up the four attempts.
  Plans write through the operation handlers. An operation that writes many entries locks them all up front (`LockEntriesAsync`; an entry lock the
  transaction already holds is re-entrant, so the handlers' own locking after that is a no-op).
- A stored key can have changed hands (#345, [04](../../../docs/spec/04-schema.md#reading-old-versions)): whatever reads a version's stored `Data` runs `SchemaHistory.Rekey`
  with its schema hash first (`EntryLoader` does for what it loads), and stamps new versions with `ctx.VersionHash`. What finds stored values by key in SQL or
  in versions as written asks `FieldSchema.VersionKeys`, what reads rekeyed values, drafts or documents `ReadKeys`, and names in input `GoesBy`. Drafts and documents carry no
  revision, so a plan step that gives a key away rewrites both. `SchemaPlannerTests`' random programs of renames, removals and reuse check every version, draft and document;
  `ReusedFieldKeyTests` the surfaces. An enum member's key is the same (#352, `SchemaHistoryData.MembersTaken`, by field, since a field can move to another enum; `ReusedEnumMemberTests`), but nothing in a draft is moved for it afterwards. A removed component type's record stays (#419, `SchemaHistoryData.Removed`) until a type has its key or names it, which is refused where a value could be misread (`SchemaPlanner.PlanFormerTypes`; `LateComponentRenameTests`). What nothing
  stored can tell apart is refused, whatever is stored: a field renamed in the deploy that gives its key to another (`SchemaPlanner.ReusedAtOnce`), and plain object classes with different key histories that become one (`PlanMergedObjects`).
- A schema action that rewrites a changeset's content calls `ctx.RecordContentChange`, or an approval stands on content nobody approved ([Changesets](../Operations/Changesets/AGENTS.md)).
