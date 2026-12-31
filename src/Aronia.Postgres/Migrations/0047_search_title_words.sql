-- The words of a search document's title alone as written, in the simple configuration: entries.search looks a query of
-- only stop words up here (docs/spec/06-api.md#searching-entries-and-the-authoring-tree). Null until the search indexer
-- has built every search document again, which it does at the start of its next pass.
ALTER TABLE search_documents ADD COLUMN title_words tsvector;
ALTER TABLE draft_search_documents ADD COLUMN title_words tsvector;
CREATE INDEX search_documents_title_words ON search_documents USING gin (title_words);
CREATE INDEX draft_search_documents_title_words ON draft_search_documents USING gin (title_words);
-- A search document without its title's words makes the indexer rebuild them all, as one without words does; these keep the check cheap.
CREATE INDEX search_documents_title_words_missing ON search_documents (entry_id) WHERE title_words IS NULL;
CREATE INDEX draft_search_documents_title_words_missing ON draft_search_documents (entry_id) WHERE title_words IS NULL;
DELETE FROM system_keys WHERE name = 'search.fts';
