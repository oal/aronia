-- A search document keeps the text its snippets are excerpted from (docs/spec/10-platform.md#search): building it from the
-- stored document walked all of its rich text for every hit. snippet_outline says which heading each part of the text is under, and
-- snippet_tags what the locale's text-search parser reads as tags in it. They are used only with the document they were made from (snippet_etag, its etag) and by the searchable fields they were made
-- by (snippet_fields); otherwise a snippet is made from the document, as before.
ALTER TABLE search_documents
    ADD COLUMN snippet_text text,
    ADD COLUMN snippet_outline text,
    ADD COLUMN snippet_tags text[],
    ADD COLUMN snippet_etag text,
    ADD COLUMN snippet_fields text;

-- LZ4 unpacks several times faster than pglz. A server can be built without it.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_settings WHERE name = 'default_toast_compression' AND 'lz4' = ANY (enumvals)) THEN
        ALTER TABLE search_documents ALTER COLUMN snippet_text SET COMPRESSION lz4;
    END IF;
END $$;

-- Forgetting the text-search configurations the index was built with makes the indexer's next run build every search document
-- again, which fills the columns; so does one without a text, written by a host from before this migration during a rolling
-- deploy. The index keeps the check at the start of each pass cheap.
CREATE INDEX search_documents_textless ON search_documents (entry_id) WHERE snippet_text IS NULL;
DELETE FROM system_keys WHERE name = 'search.fts';
