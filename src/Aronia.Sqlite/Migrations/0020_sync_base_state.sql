-- Sync bases record the published versions and published state, so a model change does not make an unedited entry look changed.
ALTER TABLE sync_entries ADD COLUMN state TEXT;
ALTER TABLE sync_pending_bases ADD COLUMN state TEXT;
