namespace Aronia.IntegrationTests;

/// <summary>What a bulk seed written straight into the tables adds so the authoring side sees its pages as published.</summary>
internal static class BulkSeeds
{
    /// <summary>
    /// SQL (search path <c>aronia</c>) that gives the entries <paramref name="ids"/> (a query of one uuid column) without
    /// parts an invariant part published at version 1, holding their published document's fields, by <paramref name="root"/>'s
    /// creator under its schema hash; then writes their find keys (refresh_entry_find_keys), as every
    /// writer through the store does at commit.
    /// </summary>
    public static string PublishedParts(string ids, string root) => $$"""
        INSERT INTO parts (entry_id, locale, created_at, updated_at, revision)
            SELECT s.id, '', now(), now(), 1 FROM ({{ids}}) s(id) ON CONFLICT DO NOTHING;
        INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at)
            SELECT uuidv7(), s.id, '', 1, 'published',
                   coalesce((SELECT pd.doc -> 'fields' FROM published_documents pd WHERE pd.entry_id = s.id ORDER BY pd.locale LIMIT 1), '{}'),
                   (SELECT schema_hash FROM versions WHERE entry_id = '{{root}}' LIMIT 1), (SELECT created_by FROM entries WHERE id = '{{root}}'), now()
            FROM ({{ids}}) s(id) WHERE NOT EXISTS (SELECT 1 FROM versions v WHERE v.entry_id = s.id);
        -- In one transaction with what wrote them the tables have no statistics, and the update compares every part with every version.
        ANALYZE parts, versions;
        UPDATE parts p SET published_version_id = v.id, published_at = v.created_at, first_published_at = v.created_at, published_revision = 1
            FROM versions v WHERE v.entry_id = p.entry_id AND v.locale = p.locale AND p.locale = '' AND p.published_version_id IS NULL
              AND p.entry_id IN ({{ids}});
        SELECT refresh_entry_find_keys(ARRAY({{ids}}), '{}');
        """;
}
