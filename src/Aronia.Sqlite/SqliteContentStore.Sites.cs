using Aronia.Storage;

namespace Aronia.Sqlite;

// Removing a site (docs/spec/04-schema.md#removing-a-site): what it holds, and removing it for good. The same statements
// as PostgresContentStore.Sites.cs.
internal sealed partial class SqliteContentStore
{
    /// <summary>The site's entries, any lifecycle, as a subquery over <c>$1</c>.</summary>
    private const string SiteEntries = "(SELECT id FROM entries WHERE site_id = $1)";

    /// <summary>Changesets still under way that hold a draft or a recorded change of one of the site's entries.</summary>
    private const string SiteChangesets = """
        SELECT c.id, c.state FROM changesets c
        WHERE c.state NOT IN ('published', 'abandoned')
          AND (EXISTS (SELECT 1 FROM drafts d JOIN entries e ON e.id = d.entry_id WHERE d.changeset_id = c.id AND e.site_id = $1)
            OR EXISTS (SELECT 1 FROM changes x JOIN entries e ON e.id = x.entry_id WHERE x.changeset_id = c.id AND e.site_id = $1))
        ORDER BY c.id
        """;

    public async ValueTask<SiteFootprint> GetSiteFootprintAsync(string site, IReadOnlyCollection<string> orphanLocales, int sample, DateTimeOffset now, CancellationToken ct)
    {
        var live = ScopeSql(EntryScope.Live);
        var counts = (await ListAsync(
            $"""
            SELECT (SELECT count(*) FROM entries e WHERE e.site_id = $1),
                   (SELECT count(*) FROM entries e WHERE e.site_id = $1 AND {live}),
                   (SELECT count(*) FROM drafts WHERE entry_id IN {SiteEntries}),
                   (SELECT count(*) FROM versions WHERE entry_id IN {SiteEntries}),
                   (SELECT count(*) FROM routes WHERE site_id = $1 AND kind NOT IN ('redirect', 'prefixRedirect')),
                   (SELECT count(*) FROM routes WHERE site_id = $1 AND kind IN ('redirect', 'prefixRedirect')),
                   (SELECT count(*) FROM api_tokens WHERE site_id = $1 AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > $2)),
                   (SELECT count(*) FROM grants WHERE site = $1 OR subtree IN {SiteEntries})
            """,
            r => (Entries: r.GetInt32(0), Live: r.GetInt32(1), Drafts: r.GetInt32(2), Versions: r.GetInt32(3), Routes: r.GetInt32(4), Redirects: r.GetInt32(5),
                Tokens: r.GetInt32(6), Grants: r.GetInt32(7)),
            ct, Sql.Text(site), Sql.Time(now)).ConfigureAwait(false))[0];
        var entries = await ListAsync("SELECT id FROM entries WHERE site_id = $1 ORDER BY id LIMIT $2", r => r.GetGuid(0), ct, Sql.Text(site), Sql.Int(sample)).ConfigureAwait(false);
        var lives = counts.Live == 0 ? [] : await ListAsync($"SELECT e.id FROM entries e WHERE e.site_id = $1 AND {live} ORDER BY e.id LIMIT $2",
            r => r.GetGuid(0), ct, Sql.Text(site), Sql.Int(sample)).ConfigureAwait(false);
        var referencing = await ReferencingAsync(site, ct).ConfigureAwait(false);
        var variants = orphanLocales.Count == 0 ? [] : await ListAsync(
            "SELECT e.id FROM entries e WHERE e.site_id IS NULL AND EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale IN (SELECT value FROM json_each($1))) ORDER BY e.id",
            r => r.GetGuid(0), ct, Sql.TextArray(orphanLocales)).ConfigureAwait(false);
        var changesets = await ListAsync(SiteChangesets, r => (Id: r.GetGuid(0), State: r.GetString(1)), ct, Sql.Text(site)).ConfigureAwait(false);
        return new SiteFootprint
        {
            Entries = entries,
            EntryCount = counts.Entries,
            Live = lives,
            LiveCount = counts.Live,
            ReferencedFrom = [.. referencing.Take(sample)],
            ReferencedFromCount = referencing.Count,
            SharedVariants = [.. variants.Take(sample)],
            SharedVariantCount = variants.Count,
            ScheduledChangesets = [.. changesets.Where(c => c.State is "scheduled" or "publishing").Select(c => c.Id)],
            Changesets = [.. changesets.Where(c => c.State is not ("scheduled" or "publishing")).Select(c => c.Id)],
            Drafts = counts.Drafts,
            Versions = counts.Versions,
            Routes = counts.Routes,
            Redirects = counts.Redirects,
            Tokens = counts.Tokens,
            Grants = counts.Grants,
        };
    }

    public async ValueTask<IReadOnlyList<Guid>> GetSiteEntryIdsAsync(string site, CancellationToken ct) =>
        await ListAsync("SELECT id FROM entries WHERE site_id = $1 ORDER BY id", r => r.GetGuid(0), ct, Sql.Text(site)).ConfigureAwait(false);

    public async ValueTask<(IReadOnlyList<Guid> Entries, int Count)> HoldSiteEntriesAsync(string site, int sample, CancellationToken ct)
    {
        // Nothing to lock: since the publish lock this transaction has been the only writer, so nobody can have made a reference since
        // the analysis, nor make one before it commits.
        var referencing = await ReferencingAsync(site, ct).ConfigureAwait(false);
        return ([.. referencing.Take(sample)], referencing.Count);
    }

    /// <summary>
    /// The active entries outside the site whose drafts or published versions refer to its entries (older versions keep theirs
    /// as history, and lose the rows with the entries).
    /// </summary>
    private async ValueTask<IReadOnlyList<Guid>> ReferencingAsync(string site, CancellationToken ct) =>
        await ListAsync(
            $"""
            SELECT DISTINCT x.from_entry_id FROM reference_index x JOIN entries f ON f.id = x.from_entry_id
            WHERE x.to_entry_id IN {SiteEntries} AND (x.draft OR x.published) AND f.lifecycle = 'active' AND f.site_id IS NOT $1
            ORDER BY 1
            """,
            r => r.GetGuid(0), ct, Sql.Text(site)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> RemoveSiteAsync(string site, IReadOnlyCollection<string> orphanLocales, CancellationToken ct)
    {
        var changesets = await ListAsync(SiteChangesets, r => r.GetGuid(0), ct, Sql.Text(site)).ConfigureAwait(false);
        // Children before what they point to: the references, derived rows and places, then drafts and changes, versions
        // (after the parts stop naming one as published), parts, and the entries; then what only the site had.
        foreach (var sql in (string[])
        [
            $"DELETE FROM reference_index WHERE from_entry_id IN {SiteEntries} OR to_entry_id IN {SiteEntries}",
            $"DELETE FROM search_documents WHERE site_id = $1 OR entry_id IN {SiteEntries}",
            $"DELETE FROM draft_search_documents WHERE site_id = $1 OR entry_id IN {SiteEntries}",
            $"DELETE FROM published_documents WHERE site_id = $1 OR entry_id IN {SiteEntries}",
            $"DELETE FROM draft_documents WHERE site_id = $1 OR entry_id IN {SiteEntries}",
            $"DELETE FROM draft_routes WHERE site_id = $1 OR entry_id IN {SiteEntries} OR derived_from IN {SiteEntries}",
            "DELETE FROM routes WHERE site_id = $1",
            $"DELETE FROM placements WHERE site_id = $1 OR entry_id IN {SiteEntries}",
            $"DELETE FROM draft_places WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM draft_leases WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM presence WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM comments WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM entry_find_keys WHERE site_id = $1 OR entry_id IN {SiteEntries}",
            $"DELETE FROM changes WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM drafts WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM sync_entries WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM sync_pending_bases WHERE entry_id IN {SiteEntries}",
            $"UPDATE parts SET published_version_id = NULL WHERE entry_id IN {SiteEntries} AND published_version_id IS NOT NULL",
            $"DELETE FROM versions WHERE entry_id IN {SiteEntries}",
            $"DELETE FROM parts WHERE entry_id IN {SiteEntries}",
            "DELETE FROM entries WHERE site_id = $1",
            // tree_versions stays: the purge this removal sends counts it again, and a site of the same id coming back keeps counting
            // from there, so no cursor or treeVersion from before matches.
        ])
        {
            await WriteAsync(sql, ct, Sql.Text(site)).ConfigureAwait(false);
        }
        if (orphanLocales.Count > 0)
        {
            // Shared entries' documents in locales no site has any more (their variants there were refused by the analysis).
            foreach (var table in (string[])["published_documents", "draft_documents", "search_documents", "draft_search_documents", "entry_find_keys"])
            {
                await WriteAsync($"DELETE FROM {table} WHERE site_id IS NULL AND locale IN (SELECT value FROM json_each($1))", ct, Sql.TextArray(orphanLocales)).ConfigureAwait(false);
            }
            await WriteAsync("DELETE FROM locales WHERE code IN (SELECT value FROM json_each($1))", ct, Sql.TextArray(orphanLocales)).ConfigureAwait(false);
        }
        await WriteAsync("DELETE FROM sites WHERE id = $1", ct, Sql.Text(site)).ConfigureAwait(false);
        return changesets;
    }

    public async ValueTask<bool> AnyApprovedChangesetAsync(CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM changesets WHERE state = 'approved')", r => r.GetBoolean(0), ct).ConfigureAwait(false))[0];

    // A term per kind of edge, each looked up from the entry it leaves, in this order (CROSS JOIN): one join over all the edges would read
    // them all for each affected entry. What approved changesets draft has no index by parent, so it is read once and indexed by the statement.
    public async ValueTask<IReadOnlyList<Guid>> GetApprovedChangesetIdsAffectedByEntriesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            """
            WITH RECURSIVE approved(id) AS MATERIALIZED (SELECT id FROM changesets WHERE state = 'approved'),
            drafted(child, parent) AS MATERIALIZED (
                SELECT d.entry_id, d.parent_id FROM approved l CROSS JOIN drafts d ON d.changeset_id = l.id WHERE d.parent_id IS NOT NULL
                UNION SELECT ch.entry_id, json_extract(ch.payload, '$.parent') FROM approved l CROSS JOIN changes ch ON ch.changeset_id = l.id
                    WHERE ch.kind IN ('create', 'move') AND json_extract(ch.payload, '$.parent') IS NOT NULL
                UNION SELECT dr.entry_id, dr.anchor_entry_id FROM approved l CROSS JOIN draft_routes dr ON dr.layer_id = l.id WHERE dr.anchor_entry_id IS NOT NULL
            ),
            mounts(id, anchor_key) AS MATERIALIZED (SELECT id, anchor_key FROM routes WHERE kind = 'mount'),
            drafted_mounts(entry_id, anchor_key) AS MATERIALIZED (
                SELECT DISTINCT dr.entry_id, dr.anchor_key FROM approved l CROSS JOIN draft_routes dr ON dr.layer_id = l.id AND dr.kind = 'mount'
            ),
            affected(id) AS (
                SELECT value FROM json_each($1)
                UNION SELECT p.entry_id FROM affected a CROSS JOIN sites s CROSS JOIN placements p ON p.site_id = s.id AND p.parent_id = a.id
                UNION SELECT dp.entry_id FROM affected a CROSS JOIN draft_places dp ON dp.parent_id = a.id
                UNION SELECT d.child FROM affected a CROSS JOIN drafted d ON d.parent = a.id
                UNION SELECT r.entry_id FROM affected a CROSS JOIN routes m ON m.entry_id = a.id CROSS JOIN routes r ON r.anchor_route_id = m.id
                UNION SELECT m.entry_id FROM affected a CROSS JOIN entries e ON e.id = a.id CROSS JOIN drafted_mounts m ON m.anchor_key LIKE 'mount:' || e.type || '.%'
                UNION SELECT r.entry_id FROM affected a CROSS JOIN entries e ON e.id = a.id CROSS JOIN mounts m ON m.anchor_key LIKE 'mount:' || e.type || '.%'
                    CROSS JOIN routes r ON r.anchor_route_id = m.id
            )
            SELECT c.id FROM changesets c
            WHERE c.state = 'approved'
              AND (
                  EXISTS (SELECT 1 FROM drafts d WHERE d.changeset_id = c.id AND d.entry_id IN (SELECT id FROM affected))
                  OR EXISTS (SELECT 1 FROM changes ch WHERE ch.changeset_id = c.id AND ch.entry_id IN (SELECT id FROM affected))
              )
            ORDER BY c.id
            """, r => r.GetGuid(0), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Changeset, string Site)>> GetChangesetSitesAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        changesetIds.Count == 0 ? [] : await ListAsync(
            """
            SELECT DISTINCT t.changeset_id, t.site FROM (
                SELECT t.changeset_id, e.site_id AS site FROM (
                    SELECT changeset_id, entry_id FROM drafts WHERE changeset_id IN (SELECT value FROM json_each($1))
                    UNION SELECT changeset_id, entry_id FROM changes WHERE changeset_id IN (SELECT value FROM json_each($1))
                    UNION SELECT changeset_id, entry_id FROM versions WHERE changeset_id IN (SELECT value FROM json_each($1)) AND kind = 'published'
                ) t JOIN entries e ON e.id = t.entry_id
                UNION
                SELECT c.id, s.value FROM changesets c, json_each(c.closed_sites) s
                WHERE c.id IN (SELECT value FROM json_each($1)) AND c.closed_sites IS NOT NULL AND s.value <> ''
            ) t
            WHERE t.site IS NOT NULL
            ORDER BY 1, 2
            """,
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false);
}
