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

    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentKey>>> GetLiveDocumentsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var rows = ids.Count == 0 ? [] : await ListAsync("SELECT entry_id, site_id, locale FROM published_documents WHERE entry_id IN (SELECT value FROM json_each($1))",
            r => (Id: r.GetGuid(0), Key: new DocumentKey(r.GetText(1), r.GetString(2))), ct, Sql.UuidArray(ids)).ConfigureAwait(false);
        return rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => (IReadOnlyList<DocumentKey>)[.. g.Select(r => r.Key)]);
    }

    public async ValueTask<Guid?> FindLiveDuplicateAsync(string type, string? siteId, string locale, string field, string valueJson, IReadOnlyCollection<Guid> except, CancellationToken ct) =>
        // A unique field is a scalar (ARN's constraint kinds), so its values compare as SQLite's own, as its index has them.
        (await ListAsync(
            $"SELECT d.entry_id FROM published_documents d WHERE d.type = {DocumentSql.Literal(type)} AND d.site_id IS $1 AND d.locale = $2 " +
            $"AND {DocumentSql.Scalar(field, "doc")} = ($3 ->> '$') AND d.entry_id NOT IN (SELECT value FROM json_each($4)) ORDER BY d.entry_id LIMIT 1",
            r => (Guid?)r.GetGuid(0), ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(valueJson), Sql.UuidArray(except)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetPublishedReferencesToAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            $"SELECT {ReferenceColumns} FROM reference_index WHERE to_entry_id IN (SELECT value FROM json_each($1)) AND published ORDER BY to_entry_id, from_entry_id, from_locale, field_path",
            MapReference, ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesFromAsync(Guid entryId, bool publishedOnly, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {ReferenceColumns} FROM reference_index WHERE from_entry_id = $1 AND (published OR (draft AND NOT $2)) ORDER BY from_locale, draft, field_path, to_entry_id",
            MapReference, ct, Sql.Uuid(entryId), Sql.Bool(publishedOnly)).ConfigureAwait(false);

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
                OR EXISTS (SELECT 1 FROM reference_index WHERE NOT draft AND (from_entry_id = $1 OR to_entry_id = $1))
                OR EXISTS (SELECT 1 FROM drafts WHERE parent_id = $1 AND entry_id <> $1)
                OR EXISTS (SELECT 1 FROM draft_places WHERE parent_id = $1 AND entry_id <> $1)
            """, ct, Sql.Uuid(entryId));

    public async ValueTask PurgeUnpublishedEntryAsync(Guid entryId, CancellationToken ct)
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
            // Never published, so its only versions are its drafts' checkpoints.
            "DELETE FROM versions WHERE entry_id = $1 AND kind = 'checkpoint'",
            "DELETE FROM parts WHERE entry_id = $1",
            "DELETE FROM entries WHERE id = $1",
        ])
        {
            await WriteAsync(sql, ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        }
    }

    public ValueTask<ChangesetRow?> GetChangesetForUpdateAsync(Guid id, CancellationToken ct) => LockChangesetAsync(id, exclusive: true, ct);

    public ValueTask LockAgentKeyAsync(string ownerKey, CancellationToken ct) => Session.BecomeWriterAsync(ct);

    public ValueTask<ChangesetRow?> GetAgentChangesetAsync(string ownerKey, CancellationToken ct) =>
        SingleAsync($"SELECT {ChangesetColumns} FROM changesets WHERE kind = 'agent' AND owner_key = $1 AND state IN ('open', 'in_review', 'approved')",
            MapChangeset, ct, Sql.Text(ownerKey));

    public async ValueTask InsertReviewAsync(ChangesetReviewRow review, CancellationToken ct) =>
        await WriteAsync("INSERT INTO changeset_reviews (id, changeset_id, kind, content_hash, actor, method, comment, at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", ct,
            Sql.Uuid(review.Id), Sql.Uuid(review.ChangesetId), Sql.Text(review.Kind), Sql.Text(review.ContentHash), Sql.NullableFullActor(review.Actor), Sql.Text(review.Method),
            Sql.Text(review.Comment), Sql.Time(review.At)).ConfigureAwait(false);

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
        // redirects to the anchor's last path, where each route that was below it left a redirect of its own.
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

    public async ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowReferenceAsync(Guid anchorEntryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE a.kind = 'anchor' AND a.anchor_entry_id = $1 AND r.kind = 'canonical' ORDER BY r.site_id, r.locale, r.entry_id",
            MapRoute, ct, Sql.Uuid(anchorEntryId)).ConfigureAwait(false);

    public async ValueTask<JsonNode?> GetLayerFieldAsync(Guid layerId, Guid entryId, string siteId, string locale, string field, CancellationToken ct) =>
        (await ListAsync(
            "SELECT doc -> 'fields' -> $5 FROM draft_documents WHERE layer_id = $1 AND entry_id = $2 AND (site_id = $3 OR site_id IS NULL) AND locale = $4 AND NOT tombstone " +
            "ORDER BY site_id NULLS LAST LIMIT 1",
            r => r.GetText(0), ct, Sql.Uuid(layerId), Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(field)).ConfigureAwait(false)) is [{ } json]
            ? JsonNode.Parse(json) : null;

    public ValueTask<bool> HasLayerDocumentAsync(Guid layerId, Guid entryId, CancellationToken ct) =>
        ExistsAsync("EXISTS (SELECT 1 FROM draft_documents WHERE layer_id = $1 AND entry_id = $2)", ct, Sql.Uuid(layerId), Sql.Uuid(entryId));

    private static SqliteParameter[] LeaseParameters(LeaseRow lease) =>
    [
        Sql.Uuid(lease.EntryId), Sql.Text(lease.Locale), Sql.Uuid(lease.ChangesetId), Sql.Actor(lease.Actor), Sql.Bool(lease.Agent), Sql.Uuid(lease.Session),
        WriteHolder(lease.TakenOverFrom), Sql.Time(lease.AcquiredAt), Sql.Time(lease.RenewedAt), Sql.Time(lease.ExpiresAt),
    ];

    private static SqliteParameter WriteHolder(LeaseHolder? holder)
    {
        if (holder is null)
        {
            return Sql.NullableJsonb(null);
        }
        var node = JsonSerializer.SerializeToNode(holder.Actor, AroniaJson.Context.ActorRef)!.AsObject();
        node["agent"] = holder.Agent;
        return Sql.NullableJsonb(node);
    }

    public async ValueTask<LeaseRow?> LockLeaseAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await SingleAsync($"SELECT {LeaseColumns} FROM draft_leases WHERE entry_id = $1 AND locale = $2 AND changeset_id IS $3",
            MapLease, ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);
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
            $"INSERT INTO draft_leases ({LeaseColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) ON CONFLICT (entry_id, locale, coalesce(changeset_id, '')) DO NOTHING",
            ct, LeaseParameters(lease)).ConfigureAwait(false) == 1;
    }

    public async ValueTask UpdateLeaseAsync(LeaseRow lease, CancellationToken ct) =>
        await WriteAsync(
            """
            UPDATE draft_leases SET actor = $4, agent = $5, session = $6, taken_over_from = $7, acquired_at = $8, renewed_at = $9, expires_at = $10
            WHERE entry_id = $1 AND locale = $2 AND changeset_id IS $3
            """, ct, LeaseParameters(lease)).ConfigureAwait(false);

    public async ValueTask DeleteLeaseAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) =>
        await WriteAsync("DELETE FROM draft_leases WHERE entry_id = $1 AND locale = $2 AND changeset_id IS $3", ct,
            Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);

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
        VoidApprovalsAsync("actor ->> 'tokenId' IN (SELECT id FROM api_tokens WHERE revoked_at IS NOT NULL)", at, ct);

    public ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidLocalDeveloperApprovalsAsync(DateTimeOffset at, CancellationToken ct) =>
        VoidApprovalsAsync("actor ->> 'id' = $2", at, ct, Sql.Text(Aronia.Operations.Actor.LocalDeveloperId));

    private async ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidApprovalsAsync(string whose, DateTimeOffset at, CancellationToken ct, params SqliteParameter[] more) =>
        await WriteListAsync($"""
            UPDATE changeset_reviews SET voided_at = $1
            WHERE kind = 'approved' AND voided_at IS NULL AND {whose}
              AND changeset_id IN (SELECT id FROM changesets WHERE state NOT IN ('published', 'abandoned'))
            RETURNING {ReviewSelect}
            """, MapReview, ct, [Sql.Time(at), .. more]).ConfigureAwait(false);

    public async ValueTask<bool> HasStoredFieldAsync(string type, string key, CancellationToken ct) =>
        (await ListAsync(
            """
            SELECT EXISTS (SELECT 1 FROM entries e CROSS JOIN versions v ON v.entry_id = e.id WHERE e.type = $1 AND v.data -> $2 IS NOT NULL)
                OR EXISTS (SELECT 1 FROM entries e CROSS JOIN drafts d ON d.entry_id = e.id WHERE e.type = $1 AND d.data -> $2 IS NOT NULL)
            """, r => r.GetBoolean(0), ct, Sql.Text(type), Sql.Text(key)).ConfigureAwait(false))[0];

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
        "draft_leases", "reference_index", "draft_search_documents", "draft_routes", "draft_documents", "changeset_reviews", "changeset_authors", "changes",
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

    /// <summary>
    /// Entries of a scope. Live: the invariant part is published, and for an entry with variants at least one of them; an
    /// entry with no variant parts is one of a type without variants.
    /// </summary>
    private static string ScopeSql(EntryScope scope) => scope switch
    {
        EntryScope.Live => """
            e.lifecycle = 'active' AND e.created_in IS NULL AND EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale = '' AND p.published_version_id IS NOT NULL)
            AND (NOT EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale <> '')
                 OR EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale <> '' AND p.published_version_id IS NOT NULL))
            """,
        EntryScope.Active => "e.lifecycle = 'active'",
        _ => "true",
    };

    public async ValueTask<IReadOnlyList<Guid>> GetEntryIdsAsync(string type, EntryScope scope, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT e.id FROM entries e WHERE e.type = $1 AND e.id > coalesce($2, '') AND {ScopeSql(scope)} ORDER BY e.id LIMIT $3",
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<long> CountEntriesAsync(string type, EntryScope scope, CancellationToken ct) =>
        (await ListAsync($"SELECT count(*) FROM entries e WHERE e.type = $1 AND {ScopeSql(scope)}", r => r.GetInt64(0), ct, Sql.Text(type)).ConfigureAwait(false))[0];

    public async ValueTask PruneFieldAsync(string type, string key, CancellationToken ct)
    {
        TouchFindKeyTreeTypes([type]);
        await WriteAsync(
            """
            UPDATE drafts SET data = json_remove(data, $3), changed_fields = (SELECT json_group_array(f.value ORDER BY f.key) FROM json_each(changed_fields) f WHERE f.value <> $2),
                   bases = json_remove(bases, $3), field_revisions = json_remove(field_revisions, $3)
            WHERE entry_id IN (SELECT id FROM entries WHERE type = $1) AND (data -> $2 IS NOT NULL OR $2 IN (SELECT value FROM json_each(changed_fields)))
            """,
            ct, Sql.Text(type), Sql.Text(key), Sql.Text($"$.\"{key}\"")).ConfigureAwait(false);
        // Not LIKE, which ignores case here.
        await WriteAsync(
            """
            DELETE FROM reference_index WHERE from_entry_id IN (SELECT id FROM entries WHERE type = $1)
            AND (field_path = $2 OR substr(field_path, 1, length($2) + 1) IN ($2 || '.', $2 || '['))
            """,
            ct, Sql.Text(type), Sql.Text(key)).ConfigureAwait(false);
    }
}
