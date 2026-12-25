-- A published search of some types filters its matches by type before it looks them up (docs/perf/search-cut.md).
CREATE INDEX search_documents_type ON search_documents (type, locale, entry_id);
