-- A blank [Title] field is no title (#669): a stored document from before keeps "" or only spaces in sys.title.
-- The document's head is generated from doc; its etag follows the rewritten doc. The sort.keys marker was raised too
-- (DocumentSortKeys.MarkerFor), so startup rebuilds the sort keys and entry_find_keys from the rewritten documents.
UPDATE published_documents
SET doc = jsonb_set(doc, '{sys,title}', 'null'::jsonb),
    etag = '"' || left(encode(sha256(convert_to(jsonb_set(doc, '{sys,title}', 'null'::jsonb)::text, 'UTF8')), 'hex'), 32) || '"'
WHERE jsonb_typeof(doc -> 'sys' -> 'title') = 'string'
  AND btrim(doc -> 'sys' ->> 'title', E' \t\n\r') = '';

UPDATE draft_documents
SET doc = jsonb_set(doc, '{sys,title}', 'null'::jsonb),
    etag = '"' || left(encode(sha256(convert_to(jsonb_set(doc, '{sys,title}', 'null'::jsonb)::text, 'UTF8')), 'hex'), 32) || '"'
WHERE jsonb_typeof(doc -> 'sys' -> 'title') = 'string'
  AND btrim(doc -> 'sys' ->> 'title', E' \t\n\r') = '';

UPDATE overlay_documents
SET doc = jsonb_set(doc, '{sys,title}', 'null'::jsonb)
WHERE jsonb_typeof(doc -> 'sys' -> 'title') = 'string'
  AND btrim(doc -> 'sys' ->> 'title', E' \t\n\r') = '';
