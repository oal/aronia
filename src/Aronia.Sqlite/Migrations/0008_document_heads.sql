-- Every stored document gets a head (Postgres' migration 0019, docs/spec/05-storage.md#document-heads): the document with its
-- fields cut to an asset's file and alternative text, which is what titles, URLs, dates, parents and reference stubs are read from.
-- SQLite reads a row from its start and parses a document each time something is read from it, so head comes first and doc last.
--
-- SQLite can't add a stored generated column, so the three tables of documents are made anew: it takes about their size in the
-- write-ahead log and in the file, whose old pages are used again later. The expression is DocumentHead.Sql's. The
-- indexes of the content model's fields go with the table; the migrator makes them again.

CREATE TABLE draft_documents_new (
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
    head TEXT NOT NULL GENERATED ALWAYS AS (CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'blob', doc -> '$.fields.blob')) ELSE doc END) STORED,
    doc TEXT NOT NULL,
    CONSTRAINT draft_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT draft_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO draft_documents_new (layer_id, site_id, entry_id, locale, tombstone, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, doc) SELECT layer_id, site_id, entry_id, locale, tombstone, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, doc FROM draft_documents;
DROP TABLE draft_documents;
ALTER TABLE draft_documents_new RENAME TO draft_documents;
CREATE UNIQUE INDEX draft_documents_key ON draft_documents (layer_id, coalesce(site_id, ''), entry_id, locale);
CREATE INDEX draft_documents_entry ON draft_documents (entry_id);
CREATE INDEX draft_documents_layer_entry ON draft_documents (layer_id, entry_id);
CREATE INDEX draft_documents_parent ON draft_documents (((head -> 'sys') ->> 'parent'));

CREATE TABLE published_documents_new (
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
    head TEXT NOT NULL GENERATED ALWAYS AS (CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'blob', doc -> '$.fields.blob')) ELSE doc END) STORED,
    doc TEXT NOT NULL,
    CONSTRAINT published_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT published_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO published_documents_new (site_id, entry_id, locale, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, parent_id, sort_key, doc) SELECT site_id, entry_id, locale, type, visibility, ref_ids, cache_tags, schema_hash, published_at, etag, parent_id, sort_key, doc FROM published_documents;
DROP TABLE published_documents;
ALTER TABLE published_documents_new RENAME TO published_documents;
CREATE UNIQUE INDEX published_documents_key ON published_documents (coalesce(site_id, ''), entry_id, locale);
CREATE INDEX published_documents_listing ON published_documents (site_id, type, locale, published_at DESC, entry_id);
CREATE INDEX published_documents_tree ON published_documents (site_id, locale, parent_id, sort_key, entry_id, visibility) WHERE (sort_key IS NOT NULL);
CREATE INDEX published_documents_parent ON published_documents (site_id, locale, (head -> 'sys' ->> 'parent'), published_at DESC, entry_id) WHERE (head -> 'sys' ->> 'parent') IS NOT NULL;
CREATE INDEX published_documents_entry ON published_documents (entry_id);

CREATE TABLE overlay_documents_new (
    layer_id TEXT NOT NULL,
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    tombstone INTEGER DEFAULT false NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    published_at TEXT,
    sort_key TEXT,
    head TEXT NOT NULL GENERATED ALWAYS AS (CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'blob', doc -> '$.fields.blob')) ELSE doc END) STORED,
    doc TEXT NOT NULL,
    CONSTRAINT overlay_documents_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO overlay_documents_new (layer_id, site_id, entry_id, locale, tombstone, type, visibility, published_at, sort_key, doc) SELECT layer_id, site_id, entry_id, locale, tombstone, type, visibility, published_at, sort_key, doc FROM overlay_documents;
DROP TABLE overlay_documents;
ALTER TABLE overlay_documents_new RENAME TO overlay_documents;
CREATE UNIQUE INDEX overlay_documents_key ON overlay_documents (layer_id, entry_id, locale, coalesce(site_id, ''));
