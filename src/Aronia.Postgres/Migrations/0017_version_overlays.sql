-- Version overlays (M24-B, ADR 0037): a published changeset's entries at the versions of one side (before or after), stored once
-- per (changeset, side, site, schema hash) under a layer id derived from that key, and read through these indexes as a layer's
-- rows are. Derived from versions and today's routes and places: removing one loses nothing, a new preview token builds it again.
CREATE TABLE version_overlays (
    layer_id uuid NOT NULL,
    changeset_id uuid NOT NULL,
    side text NOT NULL,
    site_id text NOT NULL,
    schema_hash text NOT NULL,
    built_at timestamptz NOT NULL,
    last_used_at timestamptz NOT NULL,
    CONSTRAINT version_overlays_pkey PRIMARY KEY (layer_id),
    CONSTRAINT version_overlays_side_check CHECK (side IN ('before', 'after')),
    CONSTRAINT version_overlays_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE,
    CONSTRAINT version_overlays_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) ON DELETE CASCADE
);
CREATE INDEX version_overlays_changeset ON version_overlays (changeset_id);

-- An overlay's documents, shaped as draft_documents are; sort_key is a tree page's place (its published key, or its drafted
-- place's when the changeset took it down and it has no placement).
CREATE TABLE overlay_documents (
    layer_id uuid NOT NULL,
    site_id text,
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    tombstone boolean NOT NULL DEFAULT false,
    type text NOT NULL,
    visibility text NOT NULL DEFAULT 'public',
    doc jsonb NOT NULL,
    published_at timestamptz,
    sort_key text,
    CONSTRAINT overlay_documents_key UNIQUE NULLS NOT DISTINCT (layer_id, entry_id, locale, site_id),
    CONSTRAINT overlay_documents_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE
);

-- An overlay's canonical routes, full paths; a null path covers its key (the page has no path on that side).
CREATE TABLE overlay_routes (
    layer_id uuid NOT NULL,
    site_id text NOT NULL,
    locale text NOT NULL,
    entry_id uuid NOT NULL,
    path text,
    anchor_key text,
    anchor_entry_id uuid,
    anchor_path text,
    CONSTRAINT overlay_routes_pkey PRIMARY KEY (layer_id, entry_id, site_id, locale),
    CONSTRAINT overlay_routes_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE
);
CREATE INDEX overlay_routes_path ON overlay_routes (layer_id, site_id, locale, path);
