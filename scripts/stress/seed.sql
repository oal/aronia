-- The stress harness's bulk seed (scripts/stress/stress.sh), adapted from LatencyBenchmark.SeedAsync for the sample
-- model: :sections section pages /s1…/sN under the root page :'root', and :size landing pages /s{k}/p{n} below them,
-- written straight into the read model (entries, placements, canonical routes, published documents), each published at
-- version 1 (its invariant and en parts) with its find keys written (refresh_entry_find_keys, as the store does at
-- commit), so the admin and entries.find see them. They have no drafts: the writers and the changeset publisher edit
-- pages made through the Authoring API. Search documents are rebuilt by the host's indexer afterwards (the script clears search.fts).
-- Prints the section ids, one per line.
\set ON_ERROR_STOP on
SET search_path = aronia;
BEGIN;
CREATE TEMP TABLE seed AS
    SELECT n, CASE WHEN n <= :sections THEN 0 ELSE ((n - :sections) % :sections) + 1 END AS section, uuidv7() AS id
    FROM generate_series(1, :sections + :size) AS n;
CREATE TEMP TABLE seed_pages AS
    SELECT s.n, s.id, s.section, coalesce(sec.id, :'root'::uuid) AS parent,
           CASE WHEN s.section = 0 THEN '/s' || s.n ELSE '/s' || s.section || '/p' || (s.n - :sections) END AS path,
           CASE WHEN s.section = 0 THEN 's' || s.n ELSE 'p' || (s.n - :sections) END AS slug,
           CASE WHEN s.section = 0 THEN 'Section ' || s.n ELSE 'Page ' || (s.n - :sections) END AS title
    FROM seed s LEFT JOIN seed sec ON s.section > 0 AND sec.n = s.section;
CREATE INDEX ON seed_pages (n);
INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
    SELECT id, 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = :'root'), 1 FROM seed_pages;
INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
    SELECT p.id, p.parent, 'b' || lpad(p.n::text, 8, '0'), 'main',
           (SELECT tree_path FROM placements WHERE entry_id = :'root') || CASE WHEN p.section = 0 THEN '' ELSE '/' || p.parent END || '/' || p.id
    FROM seed_pages p;
INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
    SELECT 'main', 'en', path, id, 'canonical', now() FROM seed_pages;
INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
    SELECT 'main', p.id, 'en', 'landingPage', 'public', d.doc,
           (SELECT schema_hash FROM published_documents WHERE entry_id = :'root' LIMIT 1),
           now() - make_interval(secs => p.n + 3600), md5(d.doc::text), p.parent, 'b' || lpad(p.n::text, 8, '0')
    FROM seed_pages p, LATERAL (SELECT jsonb_build_object(
        'id', p.id, 'type', 'landingPage', 'locale', 'en',
        'sys', jsonb_build_object('site', 'main', 'version', p.id, 'status', 'published', 'title', p.title, 'url', p.path,
            'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
            'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', p.parent, 'requestedLocale', 'en'),
        'fields', jsonb_build_object('slug', p.slug, 'heading', p.title,
            'summary', CASE WHEN p.n % 7 = 0 THEN NULL ELSE 'A summary of ' || p.title END)) AS doc) d;
INSERT INTO parts (entry_id, locale, created_at, updated_at, revision)
    SELECT p.id, l, now(), now(), 1 FROM seed_pages p, unnest(ARRAY['', 'en']) AS l;
INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at)
    SELECT uuidv7(), p.id, l, 1, 'published',
           CASE WHEN l = '' THEN '{}'::jsonb
                ELSE jsonb_build_object('slug', p.slug, 'heading', p.title,
                         'summary', CASE WHEN p.n % 7 = 0 THEN NULL ELSE 'A summary of ' || p.title END) END,
           (SELECT schema_hash FROM versions WHERE entry_id = :'root' LIMIT 1), (SELECT created_by FROM entries WHERE id = :'root'), now()
    FROM seed_pages p, unnest(ARRAY['', 'en']) AS l;
UPDATE parts pt SET published_version_id = v.id, published_at = v.created_at, first_published_at = v.created_at, published_revision = 1
    FROM versions v WHERE v.entry_id = pt.entry_id AND v.locale = pt.locale AND pt.entry_id IN (SELECT id FROM seed_pages);
\o /dev/null
SELECT refresh_entry_find_keys(ARRAY(SELECT id FROM seed_pages), '{}');
\o
COMMIT;
SELECT id FROM seed WHERE n <= :sections ORDER BY n;
