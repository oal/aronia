-- Pending sync bases keep the sync item sync wrote, so a model change while the changeset waits can still tell what sync wrote from a reviewer's further edit.
ALTER TABLE sync_pending_bases ADD COLUMN content TEXT;
