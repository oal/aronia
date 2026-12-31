using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Sqlite;

// History, visibility, deleting, reviews, scheduling, leases and anchors: what publishing and changesets need beyond a first
// publish.
internal sealed partial class SqliteContentStore
{
    private async ValueTask<bool> ExistsAsync(string condition, CancellationToken ct, params SqliteParameter[] parameters) =>
        (await ListAsync($"SELECT {condition}", r => r.GetBoolean(0), ct, parameters).ConfigureAwait(false))[0];

    private async ValueTask<int> NumberAsync(string sql, CancellationToken ct, params SqliteParameter[] parameters) =>
        (await ListAsync(sql, r => r.GetInt32(0), ct, parameters).ConfigureAwait(false))[0];

    public async ValueTask SetOriginalPublishedAtAsync(Guid id, DateTimeOffset? at, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET original_published_at = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask SetEntryVisibilityAsync(Guid id, string visibility, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET visibility = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(visibility)).ConfigureAwait(false);

    public async ValueTask SetEffectiveVisibilityAsync(IReadOnlyCollection<(Guid Entry, string Visibility)> entries, CancellationToken ct)
    {
        foreach (var (entry, visibility) in entries)
        {
            await WriteAsync("UPDATE entries SET effective_visibility = $2 WHERE id = $1", ct, Sql.Uuid(entry), Sql.Text(visibility)).ConfigureAwait(false);
            await WriteAsync("UPDATE published_documents SET visibility = $2 WHERE entry_id = $1 AND visibility <> $2", ct, Sql.Uuid(entry), Sql.Text(visibility)).ConfigureAwait(false);
            await WriteAsync("UPDATE search_documents SET visibility = $2 WHERE entry_id = $1 AND visibility <> $2", ct, Sql.Uuid(entry), Sql.Text(visibility)).ConfigureAwait(false);
        }
    }

    public async ValueTask<VersionRow?> GetLatestCheckpointAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct)
    {
        // The writer first: the checkpoint is about to be named as a parent, so it can't be pruned meanwhile.
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await SingleAsync(
            $"SELECT {VersionColumns} FROM versions WHERE entry_id = $1 AND locale = $2 AND kind = 'checkpoint' AND changeset_id IS $3 ORDER BY number DESC LIMIT 1",
            MapVersion, ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    public ValueTask<int> GetLastLayerPublishNumberAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) =>
        NumberAsync("SELECT coalesce(max(number), 0) FROM versions WHERE entry_id = $1 AND locale = $2 AND kind = 'published' AND changeset_id IS $3", ct,
            Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId));

    public ValueTask<int> GetLastVersionNumberAsync(Guid entryId, string locale, CancellationToken ct) =>
        NumberAsync("SELECT coalesce(max(number), 0) FROM versions WHERE entry_id = $1 AND locale = $2", ct, Sql.Uuid(entryId), Sql.Text(locale));

    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<LiveDocumentRow>>> GetLiveDocumentsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var rows = ids.Count == 0 ? [] : await ListAsync(
            "SELECT d.entry_id, d.site_id, d.locale, " +
            "(SELECT p.publish_until FROM parts p WHERE p.entry_id = d.entry_id AND p.locale = ''), " +
            "(SELECT p.publish_until FROM parts p WHERE p.entry_id = d.entry_id AND p.locale = d.locale) " +
            "FROM published_documents d WHERE d.entry_id IN (SELECT value FROM json_each($1))",
            r => new LiveDocumentRow(r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetTimeOrNull(3), r.GetTimeOrNull(4)),
            ct, Sql.UuidArray(ids)).ConfigureAwait(false);
        return rows.GroupBy(r => r.EntryId).ToDictionary(g => g.Key, g => (IReadOnlyList<LiveDocumentRow>)[.. g]);
    }

    public async ValueTask<IReadOnlyList<Guid?>> FindLiveDuplicatesAsync(string type, string? siteId, string locale, string field, IReadOnlyList<string> valuesJson,
        IReadOnlyCollection<Guid> except, CancellationToken ct)
    {
        var result = new Guid?[valuesJson.Count];
        var value = DocumentSql.Scalar(field, "doc");
        // A unique field is a scalar (ARN's constraint kinds), so its values compare as SQLite's own, as its index has them.
        var rows = result.Length == 0 ? [] : await ListAsync(
            $"""
            WITH held AS MATERIALIZED (
                SELECT {value} AS value, min(d.entry_id) AS entry_id FROM published_documents d
                WHERE d.type = {DocumentSql.Literal(type)} AND d.site_id IS $1 AND d.locale = $2
                  AND {value} IN (SELECT value FROM json_each($3)) AND d.entry_id NOT IN (SELECT value FROM json_each($4))
                GROUP BY {value}
            )
            SELECT k.key, h.entry_id FROM json_each($3) k CROSS JOIN held h ON h.value = k.value
            """,
            r => (Index: r.GetInt32(0), Entry: r.GetGuid(1)), ct,
            Sql.Text(siteId), Sql.Text(locale), Sql.Text($"[{string.Join(',', valuesJson)}]"), Sql.UuidArray(except)).ConfigureAwait(false);
        foreach (var (index, entry) in rows)
        {
            result[index] = entry;
        }
        return result;
    }

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetPublishedReferencesToAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            $"SELECT {TypedReferenceColumns} FROM reference_index WHERE to_entry_id IN (SELECT value FROM json_each($1)) AND published ORDER BY to_entry_id, from_entry_id, from_locale, field_path",
            MapTypedReference, ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Page, string Locale)>> GetFirstReferringPagesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            // As Postgres's LATERAL: each entry's first row in `reference_index_to_page`'s order whose referrer has a route in its locale.
            """
            SELECT x.id, ri.from_entry_id, ri.from_locale
            FROM (SELECT j.value AS id,
                         (SELECT r.id FROM reference_index r
                          WHERE r.to_entry_id = j.value AND r.published AND r.from_entry_id <> j.value
                            AND EXISTS (SELECT 1 FROM routes ro WHERE ro.entry_id = r.from_entry_id AND (ro.locale = r.from_locale OR r.from_locale = '') AND ro.kind = 'canonical')
                          ORDER BY r.from_entry_id, r.from_locale LIMIT 1) AS ref
                  FROM json_each($1) j) x
            JOIN reference_index ri ON ri.id = x.ref
            ORDER BY x.id
            """,
            r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesFromAsync(Guid entryId, bool publishedOnly, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {ReferenceColumns} FROM reference_index WHERE from_entry_id = $1 AND (published OR (draft AND NOT $2)) ORDER BY from_locale, draft, field_path, to_entry_id",
            MapReference, ct, Sql.Uuid(entryId), Sql.Bool(publishedOnly)).ConfigureAwait(false);

    public async ValueTask<bool> IsTermUnderAsync(Guid termId, Guid ancestorId, CancellationToken ct) =>
        // Most writes are of a term that has none under it, which is answered without going up.
        (await ListAsync(
            """
            WITH RECURSIVE up(id) AS (
                SELECT $1
                UNION
                SELECT r.to_entry_id FROM up CROSS JOIN reference_index r WHERE r.from_entry_id = up.id AND r.field_path = 'parent' AND (r.published OR r.draft))
            SELECT CASE WHEN EXISTS (SELECT 1 FROM reference_index c WHERE c.to_entry_id = $2 AND c.field_path = 'parent' AND (c.published OR c.draft))
                THEN EXISTS (SELECT 1 FROM up WHERE id = $2) ELSE false END
            """,
            r => r.GetBoolean(0), ct, Sql.Uuid(termId), Sql.Uuid(ancestorId)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<(Guid Term, Guid Parent)>> GetPublishedTermParentsAsync(Guid termId, CancellationToken ct) =>
        await ListAsync(
            """
            WITH RECURSIVE up(term, parent) AS (
                SELECT from_entry_id, to_entry_id FROM reference_index WHERE from_entry_id = $1 AND published AND field_path = 'parent' AND from_locale = ''
                UNION
                SELECT r.from_entry_id, r.to_entry_id FROM up CROSS JOIN reference_index r
                WHERE r.from_entry_id = up.parent AND r.published AND r.field_path = 'parent' AND r.from_locale = '')
            SELECT term, parent FROM up
            """,
            r => (r.GetGuid(0), r.GetGuid(1)), ct, Sql.Uuid(termId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Component)>> GetPublishedSharedComponentsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            "SELECT DISTINCT from_entry_id, to_entry_id FROM reference_index WHERE from_entry_id IN (SELECT value FROM json_each($1)) AND published AND kind = 'component' ORDER BY from_entry_id, to_entry_id",
            r => (r.GetGuid(0), r.GetGuid(1)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetChangesetReferencesToAsync(Guid changesetId, Guid entryId, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {ReferenceColumns} FROM reference_index WHERE draft AND from_changeset_id = $1 AND to_entry_id = $2 AND from_entry_id <> $2 ORDER BY from_entry_id, from_locale, field_path",
            MapReference, ct, Sql.Uuid(changesetId), Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesCreatedInAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync("SELECT id FROM entries WHERE created_in = $1 ORDER BY id", r => r.GetGuid(0), ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public ValueTask<bool> IsUnpublishedEntryHeldAsync(Guid entryId, CancellationToken ct) =>
        // What PurgeUnpublishedEntryAsync doesn't remove and the entry's foreign keys would refuse.
        ExistsAsync("""
            EXISTS (SELECT 1 FROM parts WHERE entry_id = $1 AND (published_version_id IS NOT NULL OR first_published_at IS NOT NULL))
                OR EXISTS (SELECT 1 FROM versions WHERE (entry_id = $1 AND kind <> 'checkpoint') OR (parent_id = $1 AND entry_id <> $1))
                OR EXISTS (SELECT 1 FROM published_documents WHERE entry_id = $1)
                OR EXISTS (SELECT 1 FROM placements WHERE entry_id = $1 OR parent_id = $1)
                OR EXISTS (SELECT 1 FROM routes WHERE entry_id = $1 OR anchor_entry_id = $1 OR source_entry_id = $1)
                OR EXISTS (SELECT 1 FROM search_documents WHERE entry_id = $1)
                OR EXISTS (SELECT 1 FROM reference_index WHERE NOT draft AND (from_entry_id = $1 OR to_entry_id = $1))
                OR EXISTS (SELECT 1 FROM drafts WHERE parent_id = $1 AND entry_id <> $1)
                OR EXISTS (SELECT 1 FROM draft_places WHERE parent_id = $1 AND entry_id <> $1)
            """, ct, Sql.Uuid(entryId));

    public async ValueTask<IReadOnlyList<Guid>> GetDraftsUnderAsync(Guid changesetId, Guid entryId, CancellationToken ct) =>
        await ListAsync("""
            SELECT entry_id FROM drafts WHERE changeset_id = $1 AND parent_id = $2 AND entry_id <> $2
            UNION
            SELECT entry_id FROM draft_places WHERE parent_id = $2 AND entry_id <> $2
            ORDER BY entry_id
            """, r => r.GetGuid(0), ct, Sql.Uuid(changesetId), Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask PurgeUnpublishedEntryAsync(Guid entryId, Guid createdIn, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        foreach (var sql in (string[])
        [
            "DELETE FROM reference_index WHERE draft AND (from_entry_id = $1 OR to_entry_id = $1)",
            "DELETE FROM draft_documents WHERE entry_id = $1",
            "DELETE FROM draft_search_documents WHERE entry_id = $1",
            "DELETE FROM draft_routes WHERE entry_id = $1 OR derived_from = $1",
            "DELETE FROM changes WHERE entry_id = $1",
            "DELETE FROM drafts WHERE entry_id = $1",
            // What still names it as a parent is from before a move took the page elsewhere (the move change says where it is).
            "UPDATE drafts SET parent_id = NULL WHERE changeset_id = $2 AND parent_id = $1",
            "UPDATE versions SET parent_id = NULL WHERE changeset_id = $2 AND parent_id = $1 AND kind = 'checkpoint' AND entry_id <> $1",
            // Never published, so its only versions are its drafts' checkpoints.
            "DELETE FROM versions WHERE entry_id = $1 AND kind = 'checkpoint'",
            "DELETE FROM parts WHERE entry_id = $1",
            "DELETE FROM entries WHERE id = $1",
        ])
        {
            await WriteAsync(sql, ct, Sql.Uuid(entryId), Sql.Uuid(createdIn)).ConfigureAwait(false);
        }
    }

    public ValueTask<ChangesetRow?> GetChangesetForUpdateAsync(Guid id, CancellationToken ct) => LockChangesetAsync(id, exclusive: true, ct);

    public ValueTask LockAgentKeyAsync(string ownerKey, CancellationToken ct) => Session.BecomeWriterAsync(ct);

    public ValueTask<ChangesetRow?> GetAgentChangesetAsync(string ownerKey, CancellationToken ct) =>
        SingleAsync($"SELECT {ChangesetColumns} FROM changesets WHERE kind = 'agent' AND owner_key = $1 AND state IN ('open', 'in_review', 'approved')",
            MapChangeset, ct, Sql.Text(ownerKey));

    public async ValueTask InsertReviewAsync(ChangesetReviewRow review, CancellationToken ct) =>
        await WriteAsync("INSERT INTO changeset_reviews (id, changeset_id, kind, content_hash, actor, method, comment, at, seen) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)", ct,
            Sql.Uuid(review.Id), Sql.Uuid(review.ChangesetId), Sql.Text(review.Kind), Sql.Text(review.ContentHash), Sql.NullableFullActor(review.Actor), Sql.Text(review.Method),
            Sql.Text(review.Comment), Sql.Time(review.At), Sql.NullableJsonb(review.Seen)).ConfigureAwait(false);

    public async ValueTask<ChangesetRow?> ClaimDueChangesetAsync(DateTimeOffset now, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await SingleAsync(
            $"SELECT {ChangesetColumns} FROM changesets WHERE state = 'scheduled' AND publish_at <= $1 AND (retry_at IS NULL OR retry_at <= $1) ORDER BY publish_at, id LIMIT 1",
            MapChangeset, ct, Sql.Time(now)).ConfigureAwait(false);
    }

    public async ValueTask DeleteChangesAsync(Guid changesetId, Guid entryId, string? kind, CancellationToken ct) =>
        await WriteAsync("DELETE FROM changes WHERE changeset_id = $1 AND entry_id = $2 AND ($3 IS NULL OR kind = $3)", ct,
            Sql.Uuid(changesetId), Sql.Uuid(entryId), Sql.Text(kind)).ConfigureAwait(false);

    public async ValueTask DeletePlacementAsync(Guid entryId, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync("DELETE FROM placements WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        await WriteAsync("UPDATE published_documents SET parent_id = NULL, sort_key = NULL WHERE entry_id = $1 AND sort_key IS NOT NULL", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<VisibilityTreeRow>> GetVisibilityTreeAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct) =>
        // A page's materialised path is longer than its parent's, so path length orders parents first.
        roots.Count == 0 ? [] : await ListAsync(
            """
            SELECT DISTINCT p.entry_id, p.parent_id, e.type, e.visibility, e.effective_visibility
            FROM placements t JOIN placements p ON p.tree_path > t.tree_path || '/' AND p.tree_path < t.tree_path || '0' JOIN entries e ON e.id = p.entry_id
            WHERE t.entry_id IN (SELECT value FROM json_each($1))
            ORDER BY length(p.tree_path), p.entry_id
            """,
            r => new VisibilityTreeRow(r.GetGuid(0), r.GetUuid(1), r.GetString(2), r.GetString(3), r.GetString(4)), ct, Sql.UuidArray(roots)).ConfigureAwait(false);

    public async ValueTask<bool> DeleteAnchorIfUnusedAsync(string siteId, string locale, string kind, string key, Guid? anchorEntry, CancellationToken ct)
    {
        if (await AnchorIdAsync(siteId, locale, key, anchorEntry, ct).ConfigureAwait(false) is not { } id)
        {
            return true;
        }
        if (await ExistsAsync("EXISTS (SELECT 1 FROM routes WHERE anchor_route_id = $1 AND kind IN ('canonical', 'fallback'))", ct, Sql.Uuid(id)).ConfigureAwait(false))
        {
            return false;
        }
        // The anchor's prefix redirects (its earlier paths) keep working for their retention period: they become prefix
        // redirects to the anchor's last path, where each route that was below it left a redirect of its own. One
        // from a path that another anchor left along with it isn't needed: that one's says the same, and goes on following it.
        await WriteAsync(
            """
            DELETE FROM routes AS x WHERE x.anchor_route_id = $1 AND x.kind = 'prefixRedirect'
              AND EXISTS (SELECT 1 FROM routes o WHERE o.site_id = x.site_id AND o.locale = x.locale AND o.path = x.path AND o.kind = 'prefixRedirect'
                                                   AND o.source_entry_id IS NULL AND o.id <> x.id)
            """, ct, Sql.Uuid(id)).ConfigureAwait(false);
        await WriteAsync("UPDATE routes SET anchor_route_id = NULL, location = (SELECT a.path FROM routes a WHERE a.id = $1) WHERE anchor_route_id = $1 AND kind = 'prefixRedirect'",
            ct, Sql.Uuid(id)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM routes WHERE anchor_route_id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM routes WHERE id = $1 AND kind = $2", ct, Sql.Uuid(id), Sql.Text(kind)).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<IReadOnlyList<Guid>> GetAnchoredEntriesAsync(string siteId, string locale, string key, Guid? anchorEntry, int limit, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT r.entry_id FROM routes a JOIN routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
            WHERE a.site_id = $1 AND a.locale = $2 AND a.anchor_key = $3 AND a.kind IN ('mount', 'anchor') AND a.anchor_entry_id IS $4
            ORDER BY r.entry_id LIMIT $5
            """,
            r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<bool> HasAnchoredRoutesAsync(string siteId, string locale, string key, Guid anchorEntry, IReadOnlyCollection<Guid> except, CancellationToken ct) =>
        await ExistsAsync(
            """
            EXISTS (SELECT 1 FROM routes a JOIN routes r ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                    WHERE a.site_id = $1 AND a.locale = $2 AND a.anchor_key = $3 AND a.kind = 'anchor' AND a.anchor_entry_id = $4 AND r.entry_id NOT IN (SELECT value FROM json_each($5)))
            """, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.UuidArray(except)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> FindAnchorsAtAsync(string siteId, string locale, string key, string path, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.locale = $2 AND r.kind IN ('mount', 'anchor') AND r.anchor_key = $3 AND r.path = $4",
            MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Text(path)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredAtAsync(Guid anchorRouteId, IReadOnlyCollection<string> rests, CancellationToken ct) =>
        await ListAsync(
            "SELECT entry_id, path FROM routes WHERE anchor_route_id = $1 AND kind = 'canonical' AND path IN (SELECT value FROM json_each($2)) ORDER BY path",
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.Uuid(anchorRouteId), Sql.TextArray(rests)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredUnderAsync(Guid anchorRouteId, IReadOnlyCollection<string>? segments, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT entry_id, path FROM routes WHERE anchor_route_id = $1 AND kind = 'canonical'
              AND ($2 IS NULL OR fold(substr(path, 1, instr(path || '/', '/') - 1)) IN (SELECT value FROM json_each($2)))
            ORDER BY path LIMIT 1000
            """,
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.Uuid(anchorRouteId), segments is null ? Sql.NullTextArray() : Sql.TextArray(segments)).ConfigureAwait(false);

    public async ValueTask<Guid?> FindLongAnchoredAsync(Guid anchorRouteId, int bytes, IReadOnlyCollection<Guid> except, CancellationToken ct) =>
        await ListAsync(
            "SELECT entry_id FROM routes WHERE anchor_route_id = $1 AND kind = 'canonical' AND octet_length(path) > $2 AND entry_id NOT IN (SELECT value FROM json_each($3)) LIMIT 1",
            r => r.GetGuid(0), ct, Sql.Uuid(anchorRouteId), Sql.Int(bytes), Sql.UuidArray(except)).ConfigureAwait(false) is [var entry] ? entry : null;

    public async ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowReferenceAsync(Guid anchorEntryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE a.kind = 'anchor' AND a.anchor_entry_id = $1 AND r.kind = 'canonical' ORDER BY r.site_id, r.locale, r.entry_id",
            MapRoute, ct, Sql.Uuid(anchorEntryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowMountAsync(string siteId, string key, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE a.kind = 'mount' AND a.site_id = $1 AND a.anchor_key = $2 AND r.kind = 'canonical' ORDER BY r.locale, r.entry_id",
            MapRoute, ct, Sql.Text(siteId), Sql.Text(key)).ConfigureAwait(false);

    public async ValueTask<JsonNode?> GetLayerFieldAsync(Guid layerId, Guid entryId, string siteId, string locale, string field, CancellationToken ct) =>
        (await ListAsync(
            "SELECT doc -> 'fields' -> $5 FROM draft_documents WHERE layer_id = $1 AND entry_id = $2 AND (site_id = $3 OR site_id IS NULL) AND locale = $4 AND NOT tombstone " +
            "ORDER BY site_id NULLS LAST LIMIT 1",
            r => r.GetText(0), ct, Sql.Uuid(layerId), Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(field)).ConfigureAwait(false)) is [{ } json]
            ? StoredJson.Parse(json) : null;

    public ValueTask<bool> HasLayerDocumentAsync(Guid layerId, Guid entryId, CancellationToken ct) =>
        ExistsAsync("EXISTS (SELECT 1 FROM draft_documents WHERE layer_id = $1 AND entry_id = $2)", ct, Sql.Uuid(layerId), Sql.Uuid(entryId));

    private static SqliteParameter[] LeaseParameters(LeaseRow lease) =>
    [
        Sql.Uuid(lease.EntryId), Sql.Text(lease.Locale), Sql.Uuid(lease.ChangesetId), Sql.Text(lease.Field), Sql.Actor(lease.Actor), Sql.Bool(lease.Agent),
        Sql.Uuid(lease.Session), WriteHolders(lease.TakenOverFrom), Sql.Time(lease.AcquiredAt), Sql.Time(lease.RenewedAt), Sql.Time(lease.ExpiresAt),
    ];

    private static SqliteParameter WriteHolders(IReadOnlyList<LeaseHolder>? holders)
    {
        if (holders is null || holders.Count == 0)
        {
            return Sql.NullableJsonb(null);
        }
        var array = new JsonArray();
        foreach (var holder in holders)
        {
            var node = JsonSerializer.SerializeToNode(holder.Actor, AroniaJson.Context.ActorRef)!.AsObject();
            node["agent"] = holder.Agent;
            node["locale"] = holder.Locale;
            node["field"] = holder.Field;
            array.Add((JsonNode)node);
        }
        return Sql.NullableJsonb(array);
    }

    public async ValueTask<IReadOnlyList<LeaseRow>> LockLeasesAsync(Guid entryId, Guid? changesetId, CancellationToken ct)
    {
        // One writer at a time on SQLite, so becoming the writer serializes takes on every entry and layer.
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await ListAsync($"SELECT {LeaseColumns} FROM draft_leases WHERE entry_id = $1 AND changeset_id IS $2 ORDER BY field",
            MapLease, ct, Sql.Uuid(entryId), Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    public async ValueTask<bool> InsertLeaseAsync(LeaseRow lease, CancellationToken ct)
    {
        // Postgres checks these two foreign keys in the statement, SQLite at commit: so they are asked first, by the one writer.
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        if (await GetEntryAsync(lease.EntryId, ct).ConfigureAwait(false) is null)
        {
            throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{lease.EntryId}'.", "It was deleted for good meanwhile.");
        }
        if (lease.ChangesetId is { } changeset && await GetChangesetAsync(changeset, ct).ConfigureAwait(false) is null)
        {
            throw Fail.NotFound(NotFoundReason.Changeset, $"There is no changeset '{lease.ChangesetId}'.", "List changesets with changesets.list.");
        }
        return await ExecuteAsync(
            $"INSERT INTO draft_leases ({LeaseColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11) ON CONFLICT (entry_id, locale, coalesce(changeset_id, ''), field) DO NOTHING",
            ct, LeaseParameters(lease)).ConfigureAwait(false) == 1;
    }

    public async ValueTask UpdateLeaseAsync(LeaseRow lease, CancellationToken ct) =>
        await WriteAsync(
            """
            UPDATE draft_leases SET actor = $5, agent = $6, session = $7, taken_over_from = $8, acquired_at = $9, renewed_at = $10, expires_at = $11
            WHERE entry_id = $1 AND locale = $2 AND changeset_id IS $3 AND field = $4
            """, ct, LeaseParameters(lease)).ConfigureAwait(false);

    public async ValueTask DeleteLeaseAsync(Guid entryId, string locale, Guid? changesetId, string field, CancellationToken ct) =>
        await WriteAsync("DELETE FROM draft_leases WHERE entry_id = $1 AND locale = $2 AND changeset_id IS $3 AND field = $4", ct,
            Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId), Sql.Text(field)).ConfigureAwait(false);

    public async ValueTask<int> CountAgentChangesetsAsync(string ownerKey, CancellationToken ct) =>
        (await ListAsync("SELECT count(*) FROM changesets WHERE kind = 'agent' AND owner_key = $1", r => r.GetInt32(0), ct, Sql.Text(ownerKey)).ConfigureAwait(false))[0];

    public async ValueTask<ChangesetRow> EnsureAgentChangesetAsync(ChangesetRow create, CancellationToken ct)
    {
        const string live = "kind = 'agent' AND state IN ('open', 'in_review', 'approved')";
        await WriteAsync($"INSERT INTO changesets ({ChangesetColumns}) VALUES ({ChangesetValues}) ON CONFLICT (owner_key) WHERE {live} DO NOTHING",
            ct, ChangesetParameters(create)).ConfigureAwait(false);
        return await SingleAsync($"SELECT {ChangesetColumns} FROM changesets WHERE {live} AND owner_key = $1", MapChangeset, ct, Sql.Text(create.OwnerKey)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The agent's changeset disappeared while it was being created.");
    }

    public async ValueTask<IReadOnlyList<Guid>> GetApprovedWithVoidedApprovalsAsync(CancellationToken ct) =>
        await ListAsync("""
            SELECT c.id FROM changesets c
            WHERE c.state = 'approved'
              AND EXISTS (SELECT 1 FROM changeset_reviews r WHERE r.changeset_id = c.id AND r.kind = 'approved' AND r.voided_at IS NOT NULL)
              AND NOT EXISTS (SELECT 1 FROM changeset_reviews r WHERE r.changeset_id = c.id AND r.kind = 'approved' AND r.voided_at IS NULL
                  AND r.seq > coalesce((SELECT max(x.seq) FROM changeset_reviews x WHERE x.changeset_id = c.id AND x.kind IN ('rejected', 'dropped')), 0))
            ORDER BY c.id
            """, r => r.GetGuid(0), ct).ConfigureAwait(false);

    public ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidRevokedApprovalsAsync(DateTimeOffset at, CancellationToken ct) =>
        VoidApprovalsAsync("EXISTS (SELECT 1 FROM api_tokens t WHERE t.id = actor ->> 'tokenId' AND t.revoked_at IS NOT NULL)", at, ct);

    public ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidLocalDeveloperApprovalsAsync(DateTimeOffset at, CancellationToken ct) =>
        VoidApprovalsAsync("actor ->> 'id' = $2", at, ct, Sql.Text(Aronia.Operations.Actor.LocalDeveloperId));

    private async ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidApprovalsAsync(string whose, DateTimeOffset at, CancellationToken ct, params SqliteParameter[] more) =>
        await WriteListAsync($"""
            UPDATE changeset_reviews SET voided_at = $1
            WHERE kind = 'approved' AND voided_at IS NULL AND {whose}
              AND changeset_id IN (SELECT id FROM changesets WHERE state NOT IN ('published', 'abandoned'))
            RETURNING {ReviewSelect}
            """, MapReview, ct, [Sql.Time(at), .. more]).ConfigureAwait(false);

    public async ValueTask<bool> HasEntriesAsync(CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM entries)", r => r.GetBoolean(0), ct).ConfigureAwait(false))[0];

    public async ValueTask<(long Entries, long LastEvent, long Events)> GetResetStateAsync(bool lockForReset, CancellationToken ct)
    {
        if (lockForReset)
        {
            await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        }
        return (await ListAsync("SELECT (SELECT count(*) FROM entries), (SELECT coalesce(max(position), 0) FROM events), (SELECT count(*) FROM events)",
            r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)), ct).ConfigureAwait(false))[0];
    }

    private static readonly string[] ContentTables =
    [
        "draft_leases", "presence", "reference_index", "search_documents", "draft_search_documents", "draft_routes", "draft_documents", "overlay_documents", "overlay_routes", "version_overlays",
        "changeset_reviews", "changeset_authors", "changes",
        "published_documents", "routes", "placements", "draft_places", "drafts", "versions", "parts", "entry_find_keys", "entries", "changesets", "events", "runs",
        "content_migrations", "idempotency_keys", "consumers", "handler_failures", "deferred_checks",
    ];

    public async ValueTask<long> ResetContentAsync(CancellationToken ct)
    {
        var entries = (await GetResetStateAsync(lockForReset: true, ct).ConfigureAwait(false)).Entries;
        foreach (var table in ContentTables)
        {
            await WriteAsync($"DELETE FROM {table}", ct).ConfigureAwait(false);
        }
        _findKeysTouched.Clear();
        _findKeyTitlesTouched.Clear();
        _findKeySitesTouched.Clear();
        _findKeyTreeTypesTouched.Clear();
        return entries;
    }

    private const string PrunableCheckpoint = """
        v.kind = 'checkpoint'
        AND NOT EXISTS (SELECT 1 FROM versions p, json_each(p.parent_version_ids) parent WHERE p.entry_id = v.entry_id AND p.kind = 'published' AND parent.value = v.id)
        AND EXISTS (SELECT 1 FROM versions n WHERE n.entry_id = v.entry_id AND n.locale = v.locale AND n.number > v.number)
        AND NOT (
            EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = v.entry_id AND d.locale = v.locale AND d.changeset_id IS v.changeset_id)
            AND NOT EXISTS (SELECT 1 FROM versions c WHERE c.entry_id = v.entry_id AND c.locale = v.locale AND c.kind = 'checkpoint'
                AND c.changeset_id IS v.changeset_id AND c.number > v.number))
        """;

    public async ValueTask<IReadOnlyList<Guid>> LockPrunableCheckpointsAsync(DateTimeOffset before, int limit, CancellationToken ct)
    {
        // Postgres locks the rows and skips those a publish holds. The one writer holds them all, and nobody publishes meanwhile.
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await ListAsync($"SELECT v.id FROM versions v WHERE v.created_at < $1 AND {PrunableCheckpoint} ORDER BY v.created_at, v.id LIMIT $2",
            r => r.GetGuid(0), ct, Sql.Time(before), Sql.Int(limit)).ConfigureAwait(false);
    }

    public async ValueTask<int> DeleteCheckpointsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? 0 : await ExecuteAsync($"DELETE FROM versions AS v WHERE v.id IN (SELECT value FROM json_each($1)) AND {PrunableCheckpoint}", ct, Sql.UuidArray(ids)).ConfigureAwait(false);

    public ValueTask<VersionRow?> GetVersionAsOfAsync(Guid entryId, string locale, DateTimeOffset at, CancellationToken ct) =>
        SingleAsync(
            $"SELECT {VersionColumns} FROM versions WHERE entry_id = $1 AND locale = $2 AND kind = 'published' AND created_at <= $3 ORDER BY number DESC LIMIT 1",
            MapVersion, ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Time(at));

    public async ValueTask<IReadOnlyList<DocumentStub>> GetDocumentStubsAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync("SELECT site_id, locale, head -> 'sys' ->> 'title', head -> 'sys' ->> 'url' FROM published_documents WHERE entry_id = $1",
            r => new DocumentStub(r.GetText(0), r.GetString(1), r.GetText(2), r.GetText(3)), ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask ReplaceVersionReferencesAsync(Guid versionId, IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM reference_index WHERE NOT draft AND from_version_id = $1", ct, Sql.Uuid(versionId)).ConfigureAwait(false);
        await InsertReferencesAsync(rows, ct).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<ReferencePageRow>> GetReferencePageAsync(ReferencePageQuery query, CancellationToken ct)
    {
        var (sql, parameters) = ReferencePageSql(query);
        return await ListAsync(sql, r => new ReferencePageRow(MapTypedReference(r), r.GetInt64(12)), ct, parameters).ConfigureAwait(false);
    }

    internal static (string Sql, SqliteParameter[] Parameters) ReferencePageSql(ReferencePageQuery query)
    {
        // The incoming order is the reference_index_to_page index (to_entry_id, then this key); outgoing rows are one entry's,
        // read from reference_index_from_latest and reference_index_from_draft and sorted here. The row's identity ends the key:
        // rows can agree on everything else.
        var other = query.Incoming ? "from_entry_id" : "to_entry_id";
        string Key(string alias) => $"{alias}{other}, {alias}from_locale, {alias}draft, coalesce({alias}from_changeset_id, '00000000-0000-0000-0000-000000000000'), {alias}field_path, {alias}id";
        var after = query.After;
        var mapClause = query.FieldKeys is { Count: > 0 }
            ? """
              OR EXISTS (SELECT 1 FROM json_each($11) m
                          WHERE m.value ->> 0 = (SELECT et.type FROM entries et WHERE et.id = ri.from_entry_id)
                            AND m.value ->> 1 = f.value
                            AND (ri.field_path = m.value ->> 2
                                 OR substr(ri.field_path, 1, length(m.value ->> 2) + 1) IN ((m.value ->> 2) || '.', (m.value ->> 2) || '[')))
              """
            : "";
        var columns = string.Join(", ", ReferenceColumns.Split(", ").Select(c => "ri." + c));
        var branchColumns = columns + ", ri.id";
        var mapParameter = query.FieldKeys is { Count: > 0 } fieldKeys
            ? Sql.Jsonb(new JsonArray([.. fieldKeys.Select(m => (JsonNode)new JsonArray(m.Type, m.Key, m.VersionKey))]))
            : null;
        var parameters = new[]
        {
            Sql.Uuid(query.EntryId), Sql.Bool(query.PublishedOnly), Sql.Uuid(query.Changeset),
            Sql.Uuid(after?.Other), Sql.Text(after?.Locale ?? ""), Sql.Bool(after?.Draft ?? false), Sql.Uuid(after?.Changeset ?? Guid.Empty),
            Sql.Text(after?.Path ?? ""), Sql.Int(query.Limit), Sql.Long(after?.Id ?? 0),
        }.Concat(mapParameter is null ? Enumerable.Empty<SqliteParameter>() : [mapParameter]).ToArray();
        var visible = $"""
            (ri.published OR (NOT $2 AND (ri.draft OR (ri.latest AND NOT EXISTS (
                SELECT 1 FROM drafts d
                WHERE d.entry_id = ri.from_entry_id AND d.locale = ri.from_locale
                  AND d.changeset_id IS $3
                  AND EXISTS (SELECT 1 FROM json_each(d.changed_fields) f
                              WHERE ri.field_path = f.value
                                 OR substr(ri.field_path, 1, length(f.value) + 1) IN (f.value || '.', f.value || '[')
                                 {mapClause}))))))
            """;
        const string Layer = "(ri.published OR (NOT $2 AND (ri.from_changeset_id IS NULL OR ri.from_changeset_id = $3)))";
        if (query.Incoming)
        {
            var key = Key("ri.");
            return (
                $"""
                SELECT {columns}, (SELECT t.type FROM entries t WHERE t.id = ri.from_entry_id), ri.id
                FROM reference_index ri CROSS JOIN entries e ON e.id = ri.from_entry_id AND e.lifecycle = 'active'
                WHERE ri.to_entry_id = $1
                  AND (ri.published OR ri.draft OR ri.latest)
                  AND {visible}
                  AND {Layer}
                  {(after is null ? "" : $"AND ({key}) > ($4, $5, $6, $7, $8, $10)")}
                ORDER BY {key}
                LIMIT $9
                """,
                parameters);
        }
        var outgoingKey = Key("w.");
        return (
            $"""
            SELECT {ReferenceColumns}, (SELECT t.type FROM entries t WHERE t.id = w.from_entry_id), w.id
            FROM (
                SELECT {branchColumns} FROM reference_index ri CROSS JOIN entries e ON e.id = ri.to_entry_id AND e.lifecycle = 'active'
                WHERE ri.from_entry_id = $1 AND ri.latest AND {visible}
                UNION ALL
                SELECT {branchColumns} FROM reference_index ri CROSS JOIN entries e ON e.id = ri.to_entry_id AND e.lifecycle = 'active'
                WHERE ri.from_entry_id = $1 AND ri.published AND NOT ri.latest
                UNION ALL
                SELECT {branchColumns} FROM reference_index ri CROSS JOIN entries e ON e.id = ri.to_entry_id AND e.lifecycle = 'active'
                WHERE ri.from_entry_id = $1 AND ri.draft AND NOT $2 AND {Layer}
            ) w
            {(after is null ? "" : $"WHERE ({outgoingKey}) > ($4, $5, $6, $7, $8, $10)")}
            ORDER BY {outgoingKey}
            LIMIT $9
            """,
            parameters);
    }

    public async ValueTask<IReadOnlyList<Guid>> GetChangesetPublishedEntriesAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT entry_id FROM versions WHERE changeset_id = $1 AND kind = 'published' ORDER BY entry_id", r => r.GetGuid(0), ct,
            Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<VersionRow>> GetChangesetPublishedVersionsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {VersionColumns} FROM versions WHERE changeset_id = $1 AND kind = 'published' ORDER BY entry_id, locale, number",
            MapVersion, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask DeleteChangesetAsync(Guid changesetId, CancellationToken ct)
    {
        await DeleteChangesetContentAsync(changesetId, ct).ConfigureAwait(false);
        await WriteAsync("DELETE FROM changesets WHERE id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<Guid, int>> CountDraftChildrenAsync(IReadOnlyList<Guid> parentIds, CancellationToken ct) =>
        parentIds.Count == 0 ? new Dictionary<Guid, int>() : (await ListAsync(
            """
            SELECT dp.parent_id, count(*) FROM draft_places dp JOIN entries e ON e.id = dp.entry_id
            WHERE dp.parent_id IN (SELECT value FROM json_each($1)) AND e.lifecycle = 'active' AND e.created_in IS NULL
            GROUP BY dp.parent_id
            """,
            r => (Parent: r.GetGuid(0), Count: r.GetInt32(1)), ct, Sql.UuidArray(parentIds)).ConfigureAwait(false)).ToDictionary(r => r.Parent, r => r.Count);

    public async ValueTask<IReadOnlyList<RouteRow>> GetAnchorsOfEntryAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.kind = 'anchor' AND r.anchor_entry_id = $1 ORDER BY r.site_id, r.locale, r.anchor_key", MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string Path)>> FindPagesUnderAsync(string siteId, string locale, IReadOnlyCollection<string> segments, int limit, CancellationToken ct) =>
        await ListAsync(
            // "0" is the character after "/": a range of the paths' index per segment. Paths below an anchor are the rest of
            // one: the anchor's path has the segment, or is the root, and then the rest begins with it.
            """
            SELECT entry_id, full_path FROM (
              SELECT r.entry_id, r.path AS full_path FROM json_each($3) s CROSS JOIN routes r
                ON r.site_id = $1 AND r.locale = $2 AND r.kind IN ('canonical', 'fallback') AND r.anchor_route_id IS NULL
                  AND (r.path = '/' || s.value OR (r.path >= '/' || s.value || '/' AND r.path < '/' || s.value || '0'))
              UNION ALL
              SELECT r.entry_id, CASE WHEN a.path = '/' THEN '/' ELSE a.path || '/' END || r.path FROM json_each($3) s
                CROSS JOIN routes a ON a.site_id = $1 AND a.locale = $2 AND a.kind IN ('mount', 'anchor')
                  AND (a.path IN ('/', '/' || s.value) OR (a.path >= '/' || s.value || '/' AND a.path < '/' || s.value || '0'))
                CROSS JOIN routes r ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                  AND (a.path <> '/' OR r.path = s.value OR (r.path >= s.value || '/' AND r.path < s.value || '0'))) found
            ORDER BY full_path, entry_id LIMIT $4
            """,
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.Text(siteId), Sql.Text(locale), Sql.TextArray(segments), Sql.Int(limit)).ConfigureAwait(false);

    // No join with entries: a deleted entry has no published documents (Publishing.ProjectAsync removes them). Joining the
    // readable sites lets SQLite use published_documents_listing (site_id and type), with the site filter before LIMIT.
    public async ValueTask<IReadOnlyList<(Guid Entry, string Site, string From)>> FindRedirectsWithQueryOrFragmentAsync(string type, IReadOnlyCollection<string> sites, int limit,
        CancellationToken ct) =>
        sites.Count == 0 ? [] : await ListAsync(
            """
            SELECT d.entry_id, d.site_id, min(d.doc -> 'fields' ->> 'from')
            FROM json_each($2) s JOIN published_documents d ON d.site_id = s.value
            WHERE d.type = $1
              AND (instr(d.doc -> 'fields' ->> 'from', '?') > 0 OR instr(d.doc -> 'fields' ->> 'from', '#') > 0)
            GROUP BY d.entry_id, d.site_id
            ORDER BY d.site_id, d.entry_id LIMIT $3
            """,
            r => (r.GetGuid(0), r.GetString(1), r.GetText(2) ?? ""), ct, Sql.Text(type), Sql.TextArray(sites), Sql.Int(limit)).ConfigureAwait(false);

    public ValueTask<bool> IsRouteTakenAsync(string siteId, string locale, string path, Guid? layer, CancellationToken ct) =>
        ExistsAsync(
            """
            EXISTS (SELECT 1 FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'canonical')
                OR EXISTS (SELECT 1 FROM draft_routes WHERE layer_id IN ($5, coalesce($4, $5)) AND site_id = $1 AND locale = $2 AND path = $3 AND kind = 'canonical')
            """,
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Uuid(layer), Sql.Uuid(SharedLayer));

    public async ValueTask<IReadOnlyList<EventListRow>> ListEventsAsync(EventListFilter filter, long? before, int limit, CancellationToken ct)
    {
        var parameters = new List<SqliteParameter>();
        string Param(SqliteParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var where = new List<string>();
        if (before is { } position)
        {
            where.Add($"ev.position < {Param(Sql.Long(position))}");
        }
        if (filter.Type is { } type)
        {
            where.Add($"ev.type = {Param(Sql.Text(type))}");
        }
        if (filter.TypePrefix is { } typePrefix)
        {
            where.Add($"ev.type GLOB {Param(Sql.Text(typePrefix + "*"))}");
        }
        if (filter.ActorId is { } actor)
        {
            where.Add($"ev.actor ->> 'id' = {Param(Sql.Text(actor))}");
        }
        if (filter.Client is { } client)
        {
            var p = Param(Sql.Text(client));
            where.Add($"substr(ev.actor ->> 'client', 1, 200) = substr({p}, 1, 200) AND ev.actor ->> 'client' = {p}");
        }
        if (filter.Entry is { } entry)
        {
            where.Add($"ev.entry_id = {Param(Sql.Uuid(entry))}");
        }
        string? changeset = filter.Changeset is { } cs ? Param(Sql.Uuid(cs)) : null;
        if (changeset is not null)
        {
            where.Add($"ev.changeset_id = {changeset}");
        }
        if (filter.Since is { } since)
        {
            where.Add($"ev.at >= {Param(Sql.Time(since))}");
        }
        var prefix = "";
        if (filter.Audience is { } audience)
        {
            var sites = Param(Sql.TextArray(audience.Sites));
            var kind = Param(Sql.Text(audience.Kind.ToString().ToLowerInvariant()));
            var id = Param(Sql.Text(audience.Id));
            prefix = $"WITH seen(id) AS MATERIALIZED (SELECT c.id FROM changesets c WHERE {SeenBy(sites, kind, id)}" +
                (changeset is null ? "" : $" AND c.id = {changeset}") + ") ";
            where.Add("(ev.changeset_id IS NULL OR ev.changeset_id IN (SELECT id FROM seen))");
            // An entry of no site is shared: every reader sees it.
            where.Add($"(ev.entry_id IS NULL OR EXISTS (SELECT 1 FROM entries e WHERE e.id = ev.entry_id AND coalesce(e.site_id, '') IN (SELECT value FROM json_each({sites}))))");
        }
        var limitParameter = Param(Sql.Int(limit));
        var condition = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
        return await ListAsync(
            $"""
            {prefix}SELECT ev.position, ev.id, ev.type, ev.retention, ev.entry_id, ev.changeset_id, ev.actor, ev.payload, ev.at FROM events ev{condition}
            ORDER BY ev.position DESC LIMIT {limitParameter}
            """,
            r => new EventListRow(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.GetString(3) == "audit" ? Aronia.Events.EventRetention.Audit : Aronia.Events.EventRetention.Draft,
                r.GetUuid(4), r.GetUuid(5), r.GetActor(6), r.GetObject(7), r.GetTime(8)), ct, [.. parameters]).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<string>> GetVariantLocalesAddedAfterRevisionAsync(Guid entryId, long revision, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT DISTINCT e.payload ->> 'locale' FROM events e INDEXED BY events_entry
            WHERE e.entry_id = $1 AND e.type = 'entry.variantCreated'
              AND e.position > COALESCE((
                SELECT min(w.position) FROM events w INDEXED BY events_entry
                WHERE w.entry_id = $1 AND w.type IN ('entry.draftSaved', 'changeset.entryAdded')
                  AND CAST(w.payload ->> 'revision' AS INTEGER) = $2), 9223372036854775807)
            """, r => r.GetString(0), ct, Sql.Uuid(entryId), Sql.Long(revision)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<EntryEventRow>> ListEntryEventsAsync(Guid entryId, long? before, int limit, bool all, string actorId, CancellationToken ct,
        ChangesetAudience? audience = null)
    {
        var parameters = new List<SqliteParameter>
        {
            Sql.Uuid(entryId), Sql.Long(before ?? long.MaxValue), Sql.Int(limit), Sql.Bool(all), Sql.Text(actorId),
        };
        var prefix = "";
        var seen = "";
        if (audience is not null)
        {
            parameters.Add(Sql.TextArray(audience.Sites));
            parameters.Add(Sql.Text(audience.Kind.ToString().ToLowerInvariant()));
            parameters.Add(Sql.Text(audience.Id));
            var p = parameters.Count;
            prefix = $"WITH candidate_changesets(id) AS MATERIALIZED (SELECT DISTINCT changeset_id FROM events WHERE entry_id = $1 AND changeset_id IS NOT NULL), " +
                $"seen(id) AS MATERIALIZED (SELECT c.id FROM changesets c WHERE c.id IN (SELECT id FROM candidate_changesets) AND {SeenBy($"${p - 2}", $"${p - 1}", $"${p}")}) ";
            seen = " AND (ev.changeset_id IS NULL OR ev.changeset_id IN (SELECT id FROM seen))";
        }
        return await ListAsync(
            $"""
            {prefix}SELECT ev.position, ev.id, ev.type, ev.changeset_id, ev.actor, ev.payload, ev.at FROM events ev
            WHERE ev.entry_id = $1 AND ev.position < $2
              AND ($4 OR ev.type GLOB 'entry.*' OR ev.type GLOB 'changeset.*' OR ev.type GLOB 'draft.*' OR ev.actor ->> 'id' = $5){seen}
            ORDER BY ev.position DESC LIMIT $3
            """,
            r => new EntryEventRow(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.GetUuid(3), r.GetActor(4), r.GetObject(5), r.GetTime(6)), ct,
            [.. parameters]).ConfigureAwait(false);
    }
}
