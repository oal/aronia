-- Field claims and presence (docs/spec/13-admin.md#field-claims, docs/adr/0046-hints-and-field-claims-over-server-sent-events.md).
-- Leases last two minutes, so dropping the existing ones is safe, and it lets taken_over_from become a list of holders.
DELETE FROM draft_leases;
ALTER TABLE draft_leases ADD COLUMN field text NOT NULL DEFAULT '';
ALTER TABLE draft_leases DROP CONSTRAINT draft_leases_part;
ALTER TABLE draft_leases ADD CONSTRAINT draft_leases_part UNIQUE NULLS NOT DISTINCT (entry_id, locale, changeset_id, field);
CREATE TABLE presence (
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    changeset_id uuid,
    holder text NOT NULL,
    actor jsonb NOT NULL,
    agent boolean NOT NULL DEFAULT false,
    since timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CONSTRAINT presence_part UNIQUE NULLS NOT DISTINCT (entry_id, locale, changeset_id, holder)
);
CREATE INDEX presence_expires ON presence (expires_at);
