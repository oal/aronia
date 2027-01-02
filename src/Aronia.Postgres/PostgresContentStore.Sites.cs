using Npgsql;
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
        // finds the entry gone. A draft write doesn't take the publish lock, nor the referred entry's lock. The site's own row does the
        // same for an entry made in it.
        await ListAsync("SELECT id FROM sites WHERE id = $1 FOR UPDATE", r => r.GetString(0), ct, Sql.Text(site)).ConfigureAwait(false);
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

    /// <summary>
    /// The approved changesets that hold one of the entries ($1), or something below one. It walks up, from what each approved changeset
    /// holds, since every kind of edge has an index by the entry it leads up from: the work follows what is approved, not the pages below
    /// the entries asked about. Each step looks up one entry in one table (OFFSET 0 keeps the other conditions out of the choice of an
    /// index) and what that row names by its primary key, so there is no join the planner could turn round. A mount leads to its
    /// settings' type, a step of its own, and that to the entries of the type: once for each changeset, not for each page below the mount.
    /// Run with <see cref="IndexLookupsOnly"/>.
    /// </summary>
    internal const string ApprovedChangesetsAffectedSql =
        """
        WITH RECURSIVE above(changeset_id, entry_id, type) AS (
            SELECT c.id, h.entry_id, NULL::text FROM changesets c CROSS JOIN LATERAL (
                SELECT d.entry_id FROM drafts d WHERE d.changeset_id = c.id
                UNION ALL SELECT ch.entry_id FROM changes ch WHERE ch.changeset_id = c.id
            ) h WHERE c.state = 'approved'
            UNION
            SELECT a.changeset_id, up.entry_id, up.type FROM above a CROSS JOIN LATERAL (
                SELECT p.parent_id AS entry_id, NULL::text AS type FROM placements p WHERE p.entry_id = a.entry_id
                UNION ALL SELECT dp.parent_id, NULL FROM draft_places dp WHERE dp.entry_id = a.entry_id
                UNION ALL SELECT d.parent_id, NULL FROM (SELECT changeset_id, parent_id FROM drafts WHERE entry_id = a.entry_id OFFSET 0) d
                    WHERE (SELECT state FROM changesets WHERE id = d.changeset_id) = 'approved'
                UNION ALL SELECT (ch.payload ->> 'parent')::uuid, NULL FROM (SELECT changeset_id, kind, payload FROM changes WHERE entry_id = a.entry_id OFFSET 0) ch
                    WHERE ch.kind IN ('create', 'move') AND (SELECT state FROM changesets WHERE id = ch.changeset_id) = 'approved'
                UNION ALL SELECT m.entry_id, CASE m.kind WHEN 'mount' THEN split_part(substr(m.anchor_key, 7), '.', 1) END
                    FROM (SELECT anchor_route_id FROM routes WHERE entry_id = a.entry_id OFFSET 0) r
                    CROSS JOIN LATERAL (SELECT entry_id, kind, anchor_key FROM routes WHERE id = r.anchor_route_id OFFSET 0) m
                UNION ALL SELECT dr.anchor_entry_id, CASE dr.kind WHEN 'mount' THEN split_part(substr(dr.anchor_key, 7), '.', 1) END
                    FROM (SELECT layer_id, kind, anchor_key, anchor_entry_id FROM draft_routes WHERE entry_id = a.entry_id OFFSET 0) dr
                    WHERE (SELECT state FROM changesets WHERE id = dr.layer_id) = 'approved'
                UNION ALL SELECT e.id, NULL FROM entries e WHERE e.type = a.type
            ) up WHERE up.entry_id IS NOT NULL OR up.type IS NOT NULL
        )
        SELECT DISTINCT changeset_id FROM above WHERE entry_id = ANY ($1) ORDER BY changeset_id
        """;

    /// <summary>
    /// For a statement that looks up many entries one by one: statistics from when a table held next to nothing can say that an entry has
    /// most of its rows, and then each lookup reads the whole table. Without JIT, which such a statement's estimate calls for and its work doesn't.
    /// </summary>
    internal const string IndexLookupsOnly = "SET LOCAL enable_seqscan = off; SET LOCAL jit = off";

    public async ValueTask<IReadOnlyList<Guid>> GetApprovedChangesetIdsAffectedByEntriesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return [];
        }
        // One round trip. The settings are for this statement alone: going back to the savepoint, which nothing was written after, restores them.
        await using var batch = await BatchAsync(ct).ConfigureAwait(false);
        foreach (var before in (string[])["SAVEPOINT index_lookups", .. IndexLookupsOnly.Split("; ")])
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(before));
        }
        batch.BatchCommands.Add(new NpgsqlBatchCommand(ApprovedChangesetsAffectedSql) { Parameters = { Sql.UuidArray(entryIds) } });
        batch.BatchCommands.Add(new NpgsqlBatchCommand("ROLLBACK TO SAVEPOINT index_lookups"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand("RELEASE SAVEPOINT index_lookups"));
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var changesets = new List<Guid>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            changesets.Add(reader.GetGuid(0));
        }
        // To the end, so that what follows the statement has run, and an error there is seen.
        while (await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
        }
        return changesets;
    }

    public async ValueTask<IReadOnlyList<(Guid Changeset, string Site)>> GetChangesetSitesAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        changesetIds.Count == 0 ? [] : await ListAsync(
            """
            SELECT DISTINCT t.changeset_id, t.site FROM (
                SELECT t.changeset_id, e.site_id AS site FROM (
                    SELECT changeset_id, entry_id FROM drafts WHERE changeset_id = ANY ($1)
                    UNION SELECT changeset_id, entry_id FROM changes WHERE changeset_id = ANY ($1)
                    UNION SELECT changeset_id, entry_id FROM versions WHERE changeset_id = ANY ($1) AND kind = 'published'
                ) t JOIN entries e ON e.id = t.entry_id
                UNION
                SELECT c.id, s.site FROM changesets c CROSS JOIN unnest(c.closed_sites) AS s(site)
                WHERE c.id = ANY ($1) AND c.closed_sites IS NOT NULL AND s.site <> ''
            ) t
            WHERE t.site IS NOT NULL
            ORDER BY 1, 2
            """,
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false);
}
