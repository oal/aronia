-- The words of a search document's title by themselves, with an index of their own: entries.search puts entries found by their title
-- first, and looks those up whatever their age (docs/spec/06-api.md#searching-entries-and-the-authoring-tree). Null until the search
-- indexer has built every search document again, which it does at the start of its next pass.
ALTER TABLE search_documents ADD COLUMN title tsvector;
ALTER TABLE draft_search_documents ADD COLUMN title tsvector;
CREATE INDEX search_documents_title ON search_documents USING gin (title);
CREATE INDEX draft_search_documents_title ON draft_search_documents USING gin (title);
-- A search document without a title makes the indexer rebuild them all, as one without words does; these keep the check cheap.
CREATE INDEX search_documents_titleless ON search_documents (entry_id) WHERE title IS NULL;
CREATE INDEX draft_search_documents_titleless ON draft_search_documents (entry_id) WHERE title IS NULL;
DELETE FROM system_keys WHERE name = 'search.fts';
