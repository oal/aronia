-- M20-B, field visibility (docs/spec/09-security.md#visibility): a webhook that carries documents can deliver only what the
-- public may read ('public': restricted entries' events with ids only, fields with a visibility left out of bodies).
-- M20-C (restricted files) needed no migration, so this took 0006 when the two were merged; IF NOT EXISTS keeps a database
-- that applied it as 0007 before then starting.
ALTER TABLE webhooks ADD COLUMN IF NOT EXISTS visibility text CHECK (visibility IS NULL OR visibility = 'public');
