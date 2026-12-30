-- What a draft stood beside: for each of the entry's other parts (the invariant part, or every variant for it), the revision of its
-- draft in the same layer, or the id of its last published version; null for a part with neither. A checkpoint keeps it with its
-- draft's own revision, a published version what was published beside it, so the history names only versions the entry had at one time (docs/spec/03-content-model.md#history).
-- Null where it isn't known, as for everything from before.
ALTER TABLE drafts ADD COLUMN beside jsonb;
ALTER TABLE versions ADD COLUMN draft_revision bigint;
ALTER TABLE versions ADD COLUMN beside jsonb;
