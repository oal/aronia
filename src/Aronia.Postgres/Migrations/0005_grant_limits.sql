-- M21-A: grant limits (docs/spec/09-security.md#grant-limits-m21, ADR 0033). A stored grant gives its role limited to a
-- site, a subtree (a page, by id), content types, locales and the holder's own entries; every limit set applies, and
-- grants add up. A grant is its role with its limits, so the same role can be granted twice from one source with
-- different limits: limits_key is a stable text of the limits ('' for none), part of the key.
ALTER TABLE grants ADD COLUMN site text;
ALTER TABLE grants ADD COLUMN subtree uuid;
ALTER TABLE grants ADD COLUMN types text[];
ALTER TABLE grants ADD COLUMN locales text[];
ALTER TABLE grants ADD COLUMN own_only boolean NOT NULL DEFAULT false;
ALTER TABLE grants ADD COLUMN limits_key text NOT NULL DEFAULT '';
ALTER TABLE grants DROP CONSTRAINT grants_pkey;
ALTER TABLE grants ADD CONSTRAINT grants_pkey PRIMARY KEY (user_id, role, source, limits_key);
