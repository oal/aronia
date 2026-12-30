-- Pending sync bases record the same state as the base they become, so an entry that isn't live keeps its parent,
-- visibility and end times across review.
ALTER TABLE sync_pending_bases ADD COLUMN state text;
