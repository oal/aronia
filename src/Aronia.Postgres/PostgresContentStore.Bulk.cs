using Npgsql;
using Aronia.Storage;

namespace Aronia.Postgres;

// Bulk reads and writes of the publishing pipeline (docs/perf/v1.md): what it reads about every entry it writes, in one
// round trip, and set-based forms of per-entry statements.
internal sealed partial class PostgresContentStore
{
    public async ValueTask<PublishInputs> GetPublishInputsAsync(IReadOnlyCollection<Guid> ids, Guid? layer, IReadOnlyCollection<Guid> placements,
        IReadOnlyCollection<Aronia.Content.SiblingProbe> siblings, CancellationToken ct)
    {
        var probes = siblings.ToList();
        var siblingKeys = new Aronia.Content.SiblingKeyProbes();
        var revisions = new Dictionary<Guid, long>();
        var drafts = new List<DraftRow>();
        var stubs = new List<(Guid Entry, DocumentStub Stub)>();
        var routes = new List<RouteRow>();
        var referrers = new List<ReferenceRow>();
        var referrerSites = new Dictionary<Guid, string?>();
        var lastNumbers = new Dictionary<(Guid, string), int>();
        var checkpoints = new Dictionary<(Guid, string), VersionRow>();
        var layerNumbers = new Dictionary<(Guid, string), int>();
        var placementRows = new Dictionary<Guid, PlacementRow>();
        if (ids.Count > 0)
        {
            var idValues = ids.ToArray();
            NpgsqlParameter Ids() => Sql.UuidArray(idValues);
            await ReadBatchAsync(ct,
            [
                ("SELECT id, revision FROM entries WHERE id = ANY($1)", [Ids()]),
                ($"SELECT {DraftColumns} FROM drafts WHERE entry_id = ANY($1) ORDER BY entry_id, changeset_id NULLS FIRST, locale COLLATE \"C\"", [Ids()]),
                ("SELECT entry_id, site_id, locale, head -> 'sys'->>'title', head -> 'sys'->>'url' FROM published_documents WHERE entry_id = ANY($1)", [Ids()]),
                ($"{RouteSelect} WHERE r.entry_id = ANY($1) AND r.kind IN ('canonical', 'fallback') ORDER BY r.entry_id, r.site_id, r.locale, r.kind", [Ids()]),
                ($"SELECT {string.Join(", ", ReferenceColumns.Split(", ").Select(c => "ri." + c))}, e.site_id FROM reference_index ri JOIN entries e ON e.id = ri.from_entry_id " +
                    "WHERE ri.to_entry_id = ANY($1) AND ri.published ORDER BY ri.to_entry_id, ri.from_entry_id, ri.from_locale COLLATE \"C\", ri.draft, ri.field_path",
                    [Ids()]),
                ("SELECT entry_id, locale, max(number) FROM versions WHERE entry_id = ANY($1) GROUP BY entry_id, locale", [Ids()]),
                // FOR KEY SHARE: versions.prune (FOR UPDATE SKIP LOCKED) can't remove a checkpoint this transaction is about to
                // name as a parent; one it removed first is simply not found.
                ($"""
                  SELECT {VersionColumns} FROM versions WHERE id IN (
                      SELECT DISTINCT ON (entry_id, locale) id FROM versions
                      WHERE entry_id = ANY($1) AND kind = 'checkpoint' AND changeset_id IS NOT DISTINCT FROM $2
                      ORDER BY entry_id, locale, number DESC)
                  FOR KEY SHARE
                  """, [Ids(), Sql.Uuid(layer)]),
                ("SELECT entry_id, locale, max(number) FROM versions WHERE entry_id = ANY($1) AND kind = 'published' AND changeset_id IS NOT DISTINCT FROM $2 GROUP BY entry_id, locale",
                    [Ids(), Sql.Uuid(layer)]),
                ($"""
                  WITH RECURSIVE up(id) AS (
                      SELECT unnest($2)
                      UNION
                      SELECT p.parent_id FROM up JOIN placements p ON p.entry_id = up.id WHERE p.parent_id IS NOT NULL)
                  SELECT {PlacementColumns} FROM placements WHERE entry_id IN (SELECT unnest($1) UNION SELECT id FROM up)
                  """, [Ids(), Sql.UuidArray(placements.ToArray())]),
                // The siblings outside the publish that placing its tree pages asks about (SiblingSql).
                (probes.Count > 0 ? SiblingSql.Probes : "SELECT NULL::bigint, NULL::text[] WHERE false", probes.Count > 0 ? SiblingSql.Parameters(probes, ids) : []),
            ],
            async (r, statement) =>
            {
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    switch (statement)
                    {
                        case 0: revisions[r.GetGuid(0)] = r.GetInt64(1); break;
                        case 1: drafts.Add(MapDraft(r)); break;
                        case 2: stubs.Add((r.GetGuid(0), new DocumentStub(r.GetText(1), r.GetString(2), r.GetText(3), r.GetText(4)))); break;
                        case 3: routes.Add(MapRoute(r)); break;
                        case 4:
                            var reference = MapReference(r);
                            referrers.Add(reference);
                            referrerSites[reference.FromEntryId] = r.GetText(11);
                            break;
                        case 5: lastNumbers[(r.GetGuid(0), r.GetString(1))] = r.GetInt32(2); break;
                        case 6: var checkpoint = MapVersion(r); checkpoints[(checkpoint.EntryId, checkpoint.Locale)] = checkpoint; break;
                        case 7: layerNumbers[(r.GetGuid(0), r.GetString(1))] = r.GetInt32(2); break;
                        case 8: var placement = MapPlacement(r); placementRows[placement.EntryId] = placement; break;
                        case 9: SiblingSql.Read(siblingKeys, probes, r.GetInt64(0), r.GetFieldValue<string[]>(1)); break;
                    }
                }
            }).ConfigureAwait(false);
        }
        return new PublishInputs(revisions, drafts.ToLookup(d => d.EntryId), stubs.ToLookup(s => s.Entry, s => s.Stub), routes.ToLookup(r => r.EntryId),
            referrers.ToLookup(r => r.ToEntryId), lastNumbers, checkpoints, layerNumbers, placementRows, siblingKeys, referrerSites);
    }

    public async ValueTask<ILookup<Guid, RouteRow>> GetEntryRoutesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? Array.Empty<RouteRow>().ToLookup(r => r.EntryId) : (await ListAsync(
            $"{RouteSelect} WHERE r.entry_id = ANY($1) AND r.kind IN ('canonical', 'fallback') ORDER BY r.entry_id, r.site_id, r.locale, r.kind",
            MapRoute, ct, Sql.UuidArray(ids)).ConfigureAwait(false)).ToLookup(r => r.EntryId);

    public async ValueTask<IReadOnlyList<IReadOnlyList<RouteRow>>> FindRouteHoldersAsync(IReadOnlyList<(string SiteId, string Locale, string Path)> paths, CancellationToken ct)
    {
        if (paths.Count == 0)
        {
            return [];
        }
        var rows = await ListAsync(RouteHoldersSql,
            r => (Index: (int)r.GetInt64(15) - 1, Route: MapRoute(r)), ct,
            Sql.TextArray(paths.Select(p => p.SiteId)), Sql.TextArray(paths.Select(p => p.Locale)), Sql.TextArray(paths.Select(p => p.Path)),
            PrefixesOf(paths.Select(p => p.Path))).ConfigureAwait(false);
        var result = paths.Select(_ => new List<RouteRow>()).ToArray();
        foreach (var (index, route) in rows)
        {
            result[index].Add(route);
        }
        return result;
    }

    /// <summary>
    /// <see cref="HoldersSql"/> for each path (its prefixes as a JSON array), the path's index last. A page is found by its path whatever the
    /// statistics say, as in <see cref="AnchorCollisionsSql"/>.
    /// </summary>
    internal const string RouteHoldersSql =
        """
        SELECT h.site_id, h.locale, h.path, h.entry_id, h.kind, h.created_at, h.anchor_key, h.anchor_entry_id, h.anchor_path, h.status, h.location, h.source_entry_id,
               h.expires_at, h.id, h.anchor_route_id, k.n
        FROM unnest($1::text[], $2::text[], $3::text[], $4::jsonb[]) WITH ORDINALITY AS k(site_id, locale, path, prefixes, n)
        CROSS JOIN LATERAL (
            SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, NULL::text AS anchor_path, r.status, r.location,
                   r.source_entry_id, r.expires_at, r.id, r.anchor_route_id
            FROM routes r
            WHERE r.site_id = k.site_id AND r.locale = k.locale AND r.path = k.path AND (r.kind = 'canonical' AND r.anchor_route_id IS NULL) IS TRUE
            UNION ALL
            SELECT r.site_id, r.locale, k.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, a.path, r.status, r.location, r.source_entry_id,
                   r.expires_at, r.id, r.anchor_route_id
            FROM routes a
            JOIN routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
                         AND r.path = CASE WHEN a.path = '/' THEN substr(k.path, 2) ELSE substr(k.path, length(a.path) + 2) END
            WHERE a.site_id = k.site_id AND a.locale = k.locale AND a.kind IN ('mount', 'anchor')
              AND a.path = ANY (ARRAY(SELECT jsonb_array_elements_text(k.prefixes)))
        ) h
        ORDER BY k.n
        """;

    /// <summary>Each path's prefixes (where an anchor or a prefix redirect that covers it is), as a JSON array per path.</summary>
    private static NpgsqlParameter PrefixesOf(IEnumerable<string> paths) => new()
    {
        Value = paths.Select(p => new System.Text.Json.Nodes.JsonArray([.. Aronia.Content.RoutePaths.Prefixes(p).Select(x => (System.Text.Json.Nodes.JsonNode?)x)]).ToJsonString()).ToArray(),
        NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Jsonb,
    };

    public async ValueTask<ILookup<Guid, RouteRow>> GetAnchorsOfEntriesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? Array.Empty<RouteRow>().ToLookup(r => r.AnchorEntryId!.Value) : (await ListAsync(
            $"{RouteSelect} WHERE r.kind = 'anchor' AND r.anchor_entry_id = ANY($1) ORDER BY r.anchor_entry_id, r.site_id, r.locale, r.anchor_key",
            MapRoute, ct, Sql.UuidArray(ids)).ConfigureAwait(false)).ToLookup(r => r.AnchorEntryId!.Value);

    public async ValueTask DeleteHistoryRedirectsAsync(IReadOnlyList<(string SiteId, string Locale, string Path)> paths, CancellationToken ct)
    {
        foreach (var group in paths.GroupBy(p => (p.SiteId, p.Locale), p => p.Path))
        {
            await WriteAsync(DeleteHistoryRedirectsSql, ct, Sql.Text(group.Key.SiteId), Sql.Text(group.Key.Locale), Sql.TextArray(group)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// No join with a list of paths: a page that moves leaves a redirect for every page below it, and with statistics from before those
    /// a join read the whole list again for each redirect. This reads the redirects once at most.
    /// </summary>
    internal const string DeleteHistoryRedirectsSql =
        "DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND path = ANY($3) AND kind = 'redirect' AND source_entry_id IS NULL";

    public async ValueTask BumpRevisionAsync(Guid id, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET revision = revision + 1 WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false);
}
