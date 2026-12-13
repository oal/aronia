-- Search as you type (docs/spec/06-api.md#search): a search document's words as written, beside its stems (tsv). The
-- same fields at the same weights in the simple configuration (no stemming, no stop words), which the last word of a
-- prefix search is matched against as a prefix ("usin" finds "using", which tsv has as "use"). Forgetting the text-search
-- configurations the index was built with makes the indexer's next run rebuild every search document, which fills it.
ALTER TABLE search_documents ADD COLUMN IF NOT EXISTS words tsvector;
CREATE INDEX IF NOT EXISTS search_documents_words ON search_documents USING gin (words);
-- A search document without words (written by a host from before this migration, as during a rolling deploy) makes the
-- indexer rebuild them all; this keeps the check at the start of each pass cheap.
CREATE INDEX IF NOT EXISTS search_documents_wordless ON search_documents (entry_id) WHERE words IS NULL;
DELETE FROM system_keys WHERE name = 'search.fts';
