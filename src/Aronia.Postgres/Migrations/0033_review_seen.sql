-- What a decision (approved, rejected) was made of, for the next review to say what changed since: each entry with a hash of
-- its state around the drafts and the checkpoint of each drafted part (docs/spec/03-content-model.md#changeset-lifecycle).
-- Null for the other steps, and where what the reviewer saw isn't known.
ALTER TABLE changeset_reviews ADD COLUMN seen jsonb;
