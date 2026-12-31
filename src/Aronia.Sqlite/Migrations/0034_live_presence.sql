-- Field claims and presence (docs/spec/13-admin.md#field-claims, docs/adr/0046-hints-and-field-claims-over-server-sent-events.md).
-- Leases last two minutes, so dropping the existing ones is safe, and it lets taken_over_from become a list of holders.
DELETE FROM draft_leases;
ALTER TABLE draft_leases ADD COLUMN field TEXT NOT NULL DEFAULT '';
DROP INDEX draft_leases_part;
CREATE UNIQUE INDEX draft_leases_part ON draft_leases (entry_id, locale, coalesce(changeset_id, ''), field);
CREATE TABLE presence (
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    changeset_id TEXT,
    holder TEXT NOT NULL,
    actor TEXT NOT NULL,
    agent INTEGER DEFAULT false NOT NULL,
    since TEXT NOT NULL,
    expires_at TEXT NOT NULL
) STRICT;
CREATE UNIQUE INDEX presence_part ON presence (entry_id, locale, coalesce(changeset_id, ''), holder);
CREATE INDEX presence_expires ON presence (expires_at);
