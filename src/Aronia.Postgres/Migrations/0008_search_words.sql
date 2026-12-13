-- Search as you type (docs/spec/06-api.md#search): a search document's words as written, beside its stems (tsv). The
-- same fields at the same weights in the simple configuration (no stemming, no stop words), which the last word of a
-- prefix search is matched against as a prefix ("usin" finds "using", which tsv has as "use"). Forgetting the text-search
-- configurations the index was built with makes the indexer's next run rebuild every search document, which fills it.
ALTER TABLE search_documents ADD COLUMN IF NOT EXISTS words tsvector;
CREATE INDEX IF NOT EXISTS search_documents_words ON search_documents USING gin (words);
DELETE FROM system_keys WHERE name = 'search.fts';
