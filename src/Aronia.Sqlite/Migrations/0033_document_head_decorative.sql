-- Document heads also keep an asset's decorative mark, which a reference stub carries beside alt
-- (docs/spec/05-storage.md#document-heads). SQLite's generated column has its expression inline, so the
-- tables are made anew, keeping their rows and indexes, as 0013 did.
ALTER TABLE draft_documents RENAME TO draft_documents_old;
CREATE TABLE draft_documents (
    layer_id TEXT NOT NULL,
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    tombstone INTEGER DEFAULT false NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    ref_ids TEXT DEFAULT '[]' NOT NULL,
    cache_tags TEXT DEFAULT '[]' NOT NULL,
    schema_hash TEXT NOT NULL,
    published_at TEXT,
    etag TEXT NOT NULL,
    sort_keys TEXT,
    head TEXT NOT NULL GENERATED ALWAYS AS (CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'decorative', doc -> '$.fields.decorative', 'blob', doc -> '$.fields.blob')) ELSE doc END) STORED,
    doc TEXT NOT NULL,
    CONSTRAINT draft_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT draft_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, tombstone, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, sort_keys, doc)
    SELECT layer_id, site_id, entry_id, locale, tombstone, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, sort_keys, doc FROM draft_documents_old;
DROP TABLE draft_documents_old;
CREATE UNIQUE INDEX draft_documents_key ON draft_documents (layer_id, coalesce(site_id, ''), entry_id, locale);
CREATE INDEX draft_documents_entry ON draft_documents (entry_id);
CREATE INDEX draft_documents_layer_entry ON draft_documents (layer_id, entry_id);
CREATE INDEX draft_documents_parent ON draft_documents (((head -> 'sys') ->> 'parent'));

ALTER TABLE published_documents RENAME TO published_documents_old;
CREATE TABLE published_documents (
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    ref_ids TEXT DEFAULT '[]' NOT NULL,
    cache_tags TEXT DEFAULT '[]' NOT NULL,
    schema_hash TEXT NOT NULL,
    published_at TEXT NOT NULL,
    etag TEXT NOT NULL,
    parent_id TEXT,
    sort_key TEXT,
    sort_keys TEXT,
    head TEXT NOT NULL GENERATED ALWAYS AS (CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'decorative', doc -> '$.fields.decorative', 'blob', doc -> '$.fields.blob')) ELSE doc END) STORED,
    doc TEXT NOT NULL,
    CONSTRAINT published_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT published_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, parent_id, sort_key, sort_keys, doc)
    SELECT site_id, entry_id, locale, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, parent_id, sort_key, sort_keys, doc FROM published_documents_old;
DROP TABLE published_documents_old;
CREATE UNIQUE INDEX published_documents_key ON published_documents (coalesce(site_id, ''), entry_id, locale);
CREATE INDEX published_documents_entry ON published_documents (entry_id);
CREATE INDEX published_documents_listing ON published_documents (site_id, type, locale, published_at DESC, entry_id);
CREATE INDEX published_documents_tree ON published_documents (site_id, locale, parent_id, sort_key, entry_id, visibility) WHERE (sort_key IS NOT NULL);
CREATE INDEX published_documents_parent ON published_documents (site_id, locale, (head -> 'sys' ->> 'parent'), published_at DESC, entry_id) WHERE (head -> 'sys' ->> 'parent') IS NOT NULL;
CREATE INDEX published_documents_title ON published_documents (site_id, type, locale, (nullif(sort_keys ->> '$."sys.title"', '!!')) COLLATE BINARY, entry_id);

ALTER TABLE overlay_documents RENAME TO overlay_documents_old;
CREATE TABLE overlay_documents (
    layer_id TEXT NOT NULL,
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    tombstone INTEGER DEFAULT false NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    published_at TEXT,
    sort_key TEXT,
    sort_keys TEXT,
    head TEXT NOT NULL GENERATED ALWAYS AS (CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'decorative', doc -> '$.fields.decorative', 'blob', doc -> '$.fields.blob')) ELSE doc END) STORED,
    doc TEXT NOT NULL,
    CONSTRAINT overlay_documents_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO overlay_documents (layer_id, site_id, entry_id, locale, tombstone, type, visibility, published_at, sort_key, sort_keys, doc)
    SELECT layer_id, site_id, entry_id, locale, tombstone, type, visibility, published_at, sort_key, sort_keys, doc FROM overlay_documents_old;
DROP TABLE overlay_documents_old;
CREATE UNIQUE INDEX overlay_documents_key ON overlay_documents (layer_id, entry_id, locale, coalesce(site_id, ''));
