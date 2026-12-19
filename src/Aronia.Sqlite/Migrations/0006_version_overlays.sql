-- Version overlays (Postgres' migration 0017, ADR 0037).
CREATE TABLE version_overlays (
    layer_id TEXT NOT NULL,
    changeset_id TEXT NOT NULL,
    side TEXT NOT NULL,
    site_id TEXT NOT NULL,
    schema_hash TEXT NOT NULL,
    built_at TEXT NOT NULL,
    last_used_at TEXT NOT NULL,
    CONSTRAINT version_overlays_pkey PRIMARY KEY (layer_id),
    CONSTRAINT version_overlays_side_check CHECK ((side IN ('before', 'after'))),
    CONSTRAINT version_overlays_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT version_overlays_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;
CREATE INDEX version_overlays_changeset ON version_overlays (changeset_id);

CREATE TABLE overlay_documents (
    layer_id TEXT NOT NULL,
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    tombstone INTEGER DEFAULT false NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    doc TEXT NOT NULL,
    published_at TEXT,
    sort_key TEXT,
    CONSTRAINT overlay_documents_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;
CREATE UNIQUE INDEX overlay_documents_key ON overlay_documents (layer_id, entry_id, locale, coalesce(site_id, ''));

CREATE TABLE overlay_routes (
    layer_id TEXT NOT NULL,
    site_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    path TEXT,
    anchor_key TEXT,
    anchor_entry_id TEXT,
    anchor_path TEXT,
    CONSTRAINT overlay_routes_pkey PRIMARY KEY (layer_id, entry_id, site_id, locale),
    CONSTRAINT overlay_routes_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;
CREATE INDEX overlay_routes_path ON overlay_routes (layer_id, site_id, locale, path);
