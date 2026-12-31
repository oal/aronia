-- Document heads also keep an asset's decorative mark, which a reference stub carries beside alt
-- (docs/spec/05-storage.md#document-heads). The function changes and the stored generated columns are rewritten.
CREATE OR REPLACE FUNCTION document_head(doc jsonb) RETURNS jsonb
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN CASE WHEN jsonb_typeof(doc -> 'fields') = 'object'
        THEN jsonb_set(jsonb_set(jsonb_set((doc - 'fields') || '{"fields": {}}'::jsonb,
            '{fields,blob}', coalesce(doc -> 'fields' -> 'blob', 'null'::jsonb)), '{fields,alt}', coalesce(doc -> 'fields' -> 'alt', 'null'::jsonb)),
            '{fields,decorative}', coalesce(doc -> 'fields' -> 'decorative', 'null'::jsonb))
        ELSE doc END;
UPDATE published_documents SET doc = doc;
UPDATE draft_documents SET doc = doc;
UPDATE overlay_documents SET doc = doc;
