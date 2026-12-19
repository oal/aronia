using Aronia.Storage;

namespace Aronia.Postgres;

// Removing a site (docs/spec/04-schema.md#removing-a-site): what it holds, and removing it for good.
internal sealed partial class PostgresContentStore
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
        var counts = (await ListAsync(
            $"""
            SELECT (SELECT count(*)::int FROM entries e WHERE e.site_id = $1),
                   (SELECT count(*)::int FROM entries e WHERE e.site_id = $1 AND {LiveInSomeLocale}),
                   (SELECT count(*)::int FROM drafts WHERE entry_id IN {SiteEntries}),
                   (SELECT count(*)::int FROM versions WHERE entry_id IN {SiteEntries}),
                   (SELECT count(*)::int FROM routes WHERE site_id = $1 AND kind NOT IN ('redirect', 'prefixRedirect')),
                   (SELECT count(*)::int FROM routes WHERE site_id = $1 AND kind IN ('redirect', 'prefixRedirect')),
                   (SELECT count(*)::int FROM api_tokens WHERE site_id = $1 AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > $2)),
                   (SELECT count(*)::int FROM grants WHERE site = $1 OR subtree IN {SiteEntries})
            """,
            r => (Entries: r.GetInt32(0), Live: r.GetInt32(1), Drafts: r.GetInt32(2), Versions: r.GetInt32(3), Routes: r.GetInt32(4), Redirects: r.GetInt32(5),
                Tokens: r.GetInt32(6), Grants: r.GetInt32(7)),
            ct, Sql.Text(site), Sql.Time(now)).ConfigureAwait(false))[0];
        var entries = await ListAsync("SELECT id FROM entries WHERE site_id = $1 ORDER BY id LIMIT $2", r => r.GetGuid(0), ct, Sql.Text(site), Sql.Int(sample)).ConfigureAwait(false);
        var live = counts.Live == 0 ? [] : await ListAsync($"SELECT e.id FROM entries e WHERE e.site_id = $1 AND {LiveInSomeLocale} ORDER BY e.id LIMIT $2",
            r => r.GetGuid(0), ct, Sql.Text(site), Sql.Int(sample)).ConfigureAwait(false);
        var referencing = await ReferencingAsync(site, ct).ConfigureAwait(false);
        var variants = orphanLocales.Count == 0 ? [] : await ListAsync(
            "SELECT e.id FROM entries e WHERE e.site_id IS NULL AND EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale = ANY ($1)) ORDER BY e.id",
            r => r.GetGuid(0), ct, Sql.TextArray(orphanLocales)).ConfigureAwait(false);
        var changesets = await ListAsync(SiteChangesets, r => (Id: r.GetGuid(0), State: r.GetString(1)), ct, Sql.Text(site)).ConfigureAwait(false);
        return new SiteFootprint
        {
            Entries = entries,
            EntryCount = counts.Entries,
            Live = live,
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
        // FOR UPDATE: a reference to one of them that another transaction is writing takes FOR KEY SHARE on the entry's row (its
        // foreign key check), so this waits for it to end and then sees it; one written later waits for the removal, and then
        // finds the entry gone. A draft write doesn't take the publish lock, nor the referred entry's lock.
        await ListAsync("SELECT id FROM entries WHERE site_id = $1 ORDER BY id FOR UPDATE", r => r.GetGuid(0), ct, Sql.Text(site)).ConfigureAwait(false);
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
            WHERE x.to_entry_id IN {SiteEntries} AND (x.draft OR x.published) AND f.lifecycle = 'active' AND f.site_id IS DISTINCT FROM $1
            ORDER BY 1
            """,
            r => r.GetGuid(0), ct, Sql.Text(site)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> RemoveSiteAsync(string site, IReadOnlyCollection<string> orphanLocales, CancellationToken ct)
    {
        var changesets = await ListAsync(SiteChangesets, r => r.GetGuid(0), ct, Sql.Text(site)).ConfigureAwait(false);
        var vector = await HasVectorChunksAsync(ct).ConfigureAwait(false);
        // Children before what they point to: the references, derived rows and places, then drafts and changes, versions
        // (after the parts stop naming one as published), parts, and the entries; then what only the site had.
        var statements = new List<string>
        {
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
        };
        if (vector)
        {
            statements.Insert(0, $"DELETE FROM vector_chunks WHERE site_id = $1 OR entry_id IN {SiteEntries}");
        }
        foreach (var sql in statements)
        {
            await WriteAsync(sql, ct, Sql.Text(site)).ConfigureAwait(false);
        }
        if (orphanLocales.Count > 0)
        {
            // Shared entries' documents in locales no site has any more (their variants there were refused by the analysis).
            var tables = new List<string> { "published_documents", "draft_documents", "search_documents", "draft_search_documents", "entry_find_keys" };
            if (vector)
            {
                tables.Add("vector_chunks");
            }
            foreach (var table in tables)
            {
                await WriteAsync($"DELETE FROM {table} WHERE site_id IS NULL AND locale = ANY ($1)", ct, Sql.TextArray(orphanLocales)).ConfigureAwait(false);
            }
            await WriteAsync("DELETE FROM locales WHERE code = ANY ($1)", ct, Sql.TextArray(orphanLocales)).ConfigureAwait(false);
        }
        await WriteAsync("DELETE FROM sites WHERE id = $1", ct, Sql.Text(site)).ConfigureAwait(false);
        return changesets;
    }

    public async ValueTask<bool> AnyApprovedChangesetAsync(CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM changesets WHERE state = 'approved')", r => r.GetBoolean(0), ct).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<Guid>> GetApprovedChangesetIdsAffectedByEntriesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            """
            WITH RECURSIVE affected(id) AS (
                SELECT unnest($1::uuid[])
                UNION
                SELECT e.child FROM (
                    SELECT p.entry_id AS child, p.parent_id AS parent FROM placements p WHERE p.parent_id IS NOT NULL
                    UNION ALL SELECT dp.entry_id, dp.parent_id FROM draft_places dp WHERE dp.parent_id IS NOT NULL
                    UNION ALL SELECT d.entry_id, d.parent_id FROM drafts d JOIN changesets c ON c.id = d.changeset_id
                        WHERE c.state = 'approved' AND d.parent_id IS NOT NULL
                    UNION ALL SELECT ch.entry_id, (ch.payload ->> 'parent')::uuid FROM changes ch JOIN changesets c ON c.id = ch.changeset_id
                        WHERE c.state = 'approved' AND ch.kind IN ('create', 'move') AND ch.payload ->> 'parent' IS NOT NULL
                    UNION ALL SELECT r.entry_id, a.entry_id FROM routes r JOIN routes a ON a.id = r.anchor_route_id WHERE a.entry_id IS NOT NULL
                    UNION ALL SELECT dr.entry_id, dr.anchor_entry_id FROM draft_routes dr JOIN changesets c ON c.id = dr.layer_id
                        WHERE c.state = 'approved' AND dr.anchor_entry_id IS NOT NULL
                    UNION ALL SELECT dr.entry_id, e.id FROM entries e JOIN draft_routes dr ON dr.kind = 'mount' AND dr.anchor_key LIKE 'mount:' || e.type || '.%'
                        JOIN changesets c ON c.id = dr.layer_id AND c.state = 'approved'
                    UNION ALL SELECT r.entry_id, e.id FROM entries e JOIN routes a ON a.kind = 'mount' AND a.anchor_key LIKE 'mount:' || e.type || '.%'
                        JOIN routes r ON r.anchor_route_id = a.id
                ) e JOIN affected a ON e.parent = a.id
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
            SELECT DISTINCT t.changeset_id, e.site_id FROM (
                SELECT changeset_id, entry_id FROM drafts WHERE changeset_id = ANY ($1)
                UNION SELECT changeset_id, entry_id FROM changes WHERE changeset_id = ANY ($1)
                UNION SELECT changeset_id, entry_id FROM versions WHERE changeset_id = ANY ($1) AND kind = 'published'
            ) t JOIN entries e ON e.id = t.entry_id
            WHERE e.site_id IS NOT NULL
            ORDER BY 1, 2
            """,
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false);
}
