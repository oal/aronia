-- M20-B, field visibility (docs/spec/09-security.md#visibility): a webhook that carries documents can deliver only what the
-- public may read ('public': restricted entries' events with ids only, fields with a visibility left out of bodies).
-- 0006 is left for M20-C, built beside this phase.
ALTER TABLE webhooks ADD COLUMN visibility text CHECK (visibility IS NULL OR visibility = 'public');
