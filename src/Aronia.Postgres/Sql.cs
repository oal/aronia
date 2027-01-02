using System.Buffers;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>Parameter and column helpers for explicit SQL.</summary>
internal static class Sql
{
    private static readonly string[] ParameterNames = CreateParameterNames();

    private static string[] CreateParameterNames()
    {
        var names = new string[64];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = "$" + (i + 1).ToString(CultureInfo.InvariantCulture);
        }
        return names;
    }

    public static string ParameterName(int number) =>
        number >= 1 && number <= ParameterNames.Length ? ParameterNames[number - 1] : "$" + number.ToString(CultureInfo.InvariantCulture);

    public static NpgsqlParameter Uuid(Guid? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    public static NpgsqlParameter Int(int? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer };

    public static NpgsqlParameter Long(long value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bigint };

    public static NpgsqlParameter Time(DateTimeOffset? value) =>
        new() { Value = value is { } v ? v.ToUniversalTime() : DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public static NpgsqlParameter Jsonb(string json) => new() { Value = json, NpgsqlDbType = NpgsqlDbType.Jsonb };

    public static NpgsqlParameter Jsonb(JsonNode node) => Jsonb(node.ToJsonString());

    public static NpgsqlParameter Actor(ActorRef actor) => Jsonb(JsonSerializer.Serialize(actor, AroniaJson.Context.ActorRef));

    /// <summary>A whole actor (with its scopes), for a scheduled changeset that runs as the actor who scheduled it.</summary>
    public static NpgsqlParameter NullableFullActor(Operations.Actor? actor) =>
        actor is null ? new() { Value = DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb } : Jsonb(JsonSerializer.Serialize(actor, AroniaJson.Context.Actor));

    public static NpgsqlParameter NullableJsonb(JsonNode? node) =>
        node is null ? new() { Value = DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb } : Jsonb(node);

    public static NpgsqlParameter NullableJsonbText(string? json) =>
        new() { Value = (object?)json ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb };

    public static NpgsqlParameter NullTextArray() => new() { Value = DBNull.Value, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };

    public static NpgsqlParameter NullUuidArray() => new() { Value = DBNull.Value, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };

    public static NpgsqlParameter TextArray(string[] values) =>
        new() { Value = values, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };

    public static NpgsqlParameter NullableLong(long? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint };

    public static NpgsqlParameter LongArray(IEnumerable<long> values) => new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint };

    public static NpgsqlParameter TextArray(IEnumerable<string> values) => TextArray(values.ToArray());

    public static NpgsqlParameter UuidArray(Guid[] values) =>
        new() { Value = values, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };

    public static NpgsqlParameter UuidArray(IEnumerable<Guid> values) => UuidArray(values.ToArray());

    public static NpgsqlParameter NullableUuidArray(IEnumerable<Guid?> values) =>
        new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };

    public static NpgsqlParameter NullableTextArray(IEnumerable<string?> values) =>
        new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };

    public static NpgsqlParameter TimeArray(IEnumerable<DateTimeOffset?> values) =>
        new() { Value = values.Select(v => v?.ToUniversalTime()).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz };

    public static NpgsqlParameter BoolArray(IEnumerable<bool> values) =>
        new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Boolean };

    public static NpgsqlParameter Bool(bool value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Boolean };

    public static NpgsqlParameter Xid8(ulong value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Xid8 };

    public static NpgsqlParameter Xid8Array(ulong[] values) => new() { Value = values, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Xid8 };

    public static Guid? GetUuid(this NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);

    public static string? GetText(this NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>
    /// A hit whose document (a text column) is parsed from the bytes Postgres sent: no text is made of it, and the buffer is a rented
    /// one. Without a document when the column is null.
    /// </summary>
    public static DocumentHit GetHit(this NpgsqlDataReader reader, Guid entryId, string? siteId, string locale, string type, string visibility, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return new(entryId, siteId, locale, type, visibility);
        }
        using var stream = reader.GetStream(ordinal);
        var length = checked((int)stream.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.ReadExactly(buffer, 0, length);
            return new(entryId, siteId, locale, type, visibility, buffer.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static DateTimeOffset GetTime(this NpgsqlDataReader reader, int ordinal) => reader.GetFieldValue<DateTimeOffset>(ordinal);

    public static DateTimeOffset? GetTimeOrNull(this NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    public static JsonObject GetObject(this NpgsqlDataReader reader, int ordinal) => StoredJson.Parse(reader.GetFieldValue<byte[]>(ordinal))!.AsObject();

    public static JsonArray GetArray(this NpgsqlDataReader reader, int ordinal) => StoredJson.Parse(reader.GetFieldValue<byte[]>(ordinal))!.AsArray();

    public static ActorRef GetActor(this NpgsqlDataReader reader, int ordinal) =>
        JsonSerializer.Deserialize(reader.GetFieldValue<byte[]>(ordinal).AsSpan(), AroniaJson.Context.ActorRef)!;

    public static Operations.Actor GetFullActor(this NpgsqlDataReader reader, int ordinal) =>
        JsonSerializer.Deserialize(reader.GetFieldValue<byte[]>(ordinal).AsSpan(), AroniaJson.Context.Actor)!;
}

/// <summary>The read behind reference stubs and shared components, shared by authoring reads and the Query API.</summary>
internal static class Referenced
{
    // For each id: the entry's type and site, and its document in the first locale of the chain ($3, the locale read
    // in and its fallbacks) that has one, in the site or shared, in the source (published, or a preview stack). The URL
    // comes from the routes, not the document: a route below an anchor moves with the anchor without rewriting the
    // documents below it. With $4 (the locale read in, on a site with a host per locale; $5 the visibilities the reader
    // sees) the URL is the reading locale's when the document is another locale's and the reader sees it (its fallback
    // route there, else the document's own canonical route in its locale); else the document's own canonical route, in
    // its locale. The documents of $6 (null for all) come whole, the others cut to what a stub shows
    // (ReferencedRow.Whole). $2 null reads every site's documents, with anySite only: a kept plan can't use the index for
    // a condition that may not hold.
    public static string SqlFor(Aronia.Query.ReadSource source, Aronia.Query.DocumentFieldCut? fields = null, Func<NpgsqlParameter, string>? param = null, bool anySite = false)
    {
        var whole = fields is not null && param is not null ? DocumentCutSql.Text("d", "e.type", fields, param) : "d.doc::text";
        return $"""
        SELECT e.id, e.type, d.locale,
               CASE WHEN d.locale IS NULL THEN NULL WHEN $6::uuid[] IS NULL OR e.id = ANY($6::uuid[]) THEN {whole}
                    ELSE jsonb_build_object('sys', jsonb_build_object('title', d.head -> 'sys' -> 'title', 'url', d.head -> 'sys' -> 'url'),
                                            'fields', d.head -> 'fields')::text END,
               coalesce(f.path, u.path),
               CASE WHEN f.path IS NOT NULL THEN f.anchor_route_id ELSE u.anchor_route_id END,
               d.visibility, d.site_id, e.site_id, CASE WHEN f.path IS NOT NULL THEN $4::text ELSE d.locale END,
               f.path IS NOT NULL,
               CASE WHEN f.path IS NOT NULL THEN d.visibility END,
               $6::uuid[] IS NULL OR e.id = ANY($6::uuid[]),
               (SELECT jsonb_agg(jsonb_build_array(p.locale, p.publish_until::text))::text FROM parts p
                WHERE p.entry_id = e.id AND p.publish_until IS NOT NULL)
        FROM unnest($1::uuid[]) AS ids(id)
        JOIN entries e ON e.id = ids.id
        LEFT JOIN LATERAL (
            SELECT pd.locale, pd.doc, pd.head, pd.site_id, pd.visibility
            FROM {QuerySql.Relation(source)} pd
            JOIN unnest($3::text[]) WITH ORDINALITY AS chain(locale, n) ON chain.locale = pd.locale
            WHERE pd.entry_id = e.id AND ({(anySite ? "$2::text IS NULL OR " : "")}pd.site_id = $2 OR pd.site_id IS NULL)
            ORDER BY chain.n, pd.site_id NULLS LAST
            LIMIT 1
        ) d ON true
        LEFT JOIN LATERAL (
            SELECT r.path, r.anchor_route_id FROM {RouteSql.Effective(source)} r
            WHERE r.entry_id = e.id AND r.site_id = d.site_id AND r.locale = d.locale
            LIMIT 1
        ) u ON true
        LEFT JOIN LATERAL (
            {RouteSql.Fallback("e.id", "d.site_id", "$4::text")}
              AND d.locale IS DISTINCT FROM $4::text
              AND ($5::text[] IS NULL OR d.visibility = ANY($5::text[]) OR visibility_admits(d.visibility, $5::text[]))
            LIMIT 1
        ) f ON true
        """;
    }

    public static readonly string Sql = SqlFor(Aronia.Query.ReadSource.Published, anySite: true);

    public static Aronia.Storage.ReferencedRow Map(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetText(3))
        {
            Url = r.GetText(4), AnchorRouteId = r.GetUuid(5), Visibility = r.GetText(6) ?? "public", SiteId = r.GetText(7), EntrySiteId = r.GetText(8),
            UrlLocale = r.GetText(9), UrlInReadLocale = !r.IsDBNull(10) && r.GetBoolean(10), UrlVisibility = r.GetText(11), Whole = r.GetBoolean(12),
            PublishUntilTimes = StoredPublishUntil.Parse(r.GetText(13)),
        };
}

/// <summary>
/// Canonical routes as a source sees them, with full paths (an anchored route's anchor path joined to its rest):
/// published routes, or for a preview stack the highest layer's route per (site, locale, entry), where a layer's draft
/// route wins over the published one and a layer that has a document of the entry but no route there (a tombstone, a
/// page without a path in the layer) hides it. Like documents, a stack reads the published routes no layer touches
/// (an anti-join) plus the layers' own. Columns: site_id, locale, path, entry_id, created_at, anchor_key,
/// anchor_entry_id, anchor_path, id, anchor_route_id.
/// </summary>
internal static class RouteSql
{
    private const string PublishedCanonical = """
        SELECT r.site_id, r.locale,
               CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END AS path,
               r.entry_id, r.created_at, coalesce(r.anchor_key, a.anchor_key) AS anchor_key, coalesce(r.anchor_entry_id, a.anchor_entry_id) AS anchor_entry_id,
               a.path AS anchor_path, r.id, r.anchor_route_id
        FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
        WHERE r.kind = 'canonical'
        """;

    /// <summary>
    /// An entry's published fallback route in a site and locale (its full path, and the anchor row it hangs off), as the
    /// start of a statement: append further conditions with <c>AND</c>. Preview stacks have no fallback routes of their
    /// own: resolve serves the published ones in every source.
    /// </summary>
    public static string Fallback(string entry, string site, string locale) => $"""
        SELECT CASE WHEN fa.id IS NULL THEN fr.path WHEN fa.path = '/' THEN '/' || fr.path ELSE fa.path || '/' || fr.path END AS path, fr.anchor_route_id
        FROM routes fr LEFT JOIN routes fa ON fa.id = fr.anchor_route_id
        WHERE fr.kind = 'fallback' AND fr.entry_id = {entry} AND fr.site_id = {site} AND fr.locale = {locale}
        """;

    /// <summary>
    /// An entry's URL on a locale's host (a site with a host per locale), for a read that serves it from another locale's
    /// document: the URL that host serves it at, which is its canonical route in the locale when the first document of
    /// the locale's fallback chain (<paramref name="chain"/>, in the source) is the locale's own, else its fallback route
    /// there, with the visibility of that document, the one the URL serves; nothing when the reader doesn't see it
    /// (<paramref name="visibilities"/>, null for every one) or the entry has no such route. As the start of a statement:
    /// append further conditions with <c>AND</c>. Columns: path, anchor_route_id, visibility.
    /// </summary>
    public static string InLocale(Aronia.Query.ReadSource source, string entry, string site, string locale, string chain, string visibilities) => $"""
        SELECT coalesce(lc.path, lf.path) AS path, CASE WHEN lc.path IS NOT NULL THEN lc.anchor_route_id ELSE lf.anchor_route_id END AS anchor_route_id,
               ld.visibility
        FROM (SELECT dv.locale, dv.visibility FROM {QuerySql.Relation(source)} dv
              JOIN unnest({chain}) WITH ORDINALITY AS lchain(locale, n) ON lchain.locale = dv.locale
              WHERE dv.entry_id = {entry} AND dv.site_id = {site} ORDER BY lchain.n LIMIT 1) ld
        LEFT JOIN LATERAL (SELECT r.path, r.anchor_route_id FROM {Effective(source)} r
                           WHERE r.entry_id = {entry} AND r.site_id = {site} AND r.locale = {locale} AND ld.locale = {locale} LIMIT 1) lc ON true
        LEFT JOIN LATERAL ({Fallback(entry, site, locale)} AND ld.locale <> {locale} LIMIT 1) lf ON true
        WHERE coalesce(lc.path, lf.path) IS NOT NULL AND ({visibilities} IS NULL OR (ld.visibility = ANY({visibilities}) OR visibility_admits(ld.visibility, {visibilities})))
        """;

    public static string Effective(Aronia.Query.ReadSource source) => source switch
    {
        Aronia.Query.StackSource { Overlay.HasRoutes: true } stack => $"""
            (SELECT o.site_id, o.locale, o.path, o.entry_id, NULL::timestamptz AS created_at, o.anchor_key, o.anchor_entry_id, o.anchor_path, NULL::uuid AS id,
                    NULL::uuid AS anchor_route_id
             FROM {QuerySql.OverlayRoutes(stack.Overlay!)} WHERE o.path IS NOT NULL
             UNION ALL
             SELECT n.* FROM {Effective(stack with { Overlay = null })} n
             WHERE NOT EXISTS (SELECT 1 FROM {QuerySql.OverlayRoutes(stack.Overlay!)} WHERE o.site_id = n.site_id AND o.locale = n.locale AND o.entry_id = n.entry_id))
            """,
        Aronia.Query.StackSource stack => $"""
            (SELECT p.site_id, p.locale, p.path, p.entry_id, p.created_at, p.anchor_key, p.anchor_entry_id, p.anchor_path, p.id, p.anchor_route_id
             FROM ({PublishedCanonical}) p
             WHERE NOT EXISTS (SELECT 1 FROM draft_routes x WHERE x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.site_id = p.site_id AND x.locale = p.locale
                               AND x.entry_id = p.entry_id AND x.kind = 'canonical')
               AND NOT EXISTS (SELECT 1 FROM draft_documents x WHERE x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.site_id = p.site_id AND x.locale = p.locale
                               AND x.entry_id = p.entry_id)
             UNION ALL
             SELECT er.site_id, er.locale, er.path, er.entry_id, er.created_at, er.anchor_key, er.anchor_entry_id, er.anchor_path, er.id, er.anchor_route_id
             FROM {Layered(stack)} er)
            """,
        _ => $"({PublishedCanonical})",
    };

    /// <summary>
    /// The canonical routes a stack's layers give their pages (the highest layer's per site, locale and entry; a layer
    /// with a document of the page but no route there, or a route without a path, hides it), as a relation with
    /// <see cref="Effective"/>'s columns. Within a layer, the page's own route wins over one derived for it (a draft write and
    /// a mount move in one layer at once can leave both for a moment).
    /// </summary>
    private static string Layered(Aronia.Query.StackSource stack) => $"""
        (SELECT er.* FROM (
                SELECT DISTINCT ON (u.site_id, u.locale, u.entry_id) u.* FROM (
                    SELECT dr.site_id, dr.locale, nullif(dr.path, '') AS path, dr.entry_id, dr.created_at, dr.anchor_key, dr.anchor_entry_id,
                           CASE WHEN dr.anchor_key LIKE 'mount:%' THEN coalesce(
                               (SELECT m.path FROM draft_routes m WHERE m.layer_id = dr.layer_id AND m.site_id = dr.site_id AND m.locale = dr.locale AND m.kind = 'mount' AND m.anchor_key = dr.anchor_key LIMIT 1),
                               (SELECT m.path FROM routes m WHERE m.site_id = dr.site_id AND m.locale = dr.locale AND m.kind = 'mount' AND m.anchor_key = dr.anchor_key LIMIT 1)) END AS anchor_path,
                           NULL::uuid AS id, NULL::uuid AS anchor_route_id, layer.n AS priority, dr.derived_from IS NULL AS own
                    FROM draft_routes dr JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON dr.layer_id = layer.id
                    WHERE dr.kind = 'canonical'
                    UNION ALL
                    SELECT dd.site_id, dd.locale, NULL::text, dd.entry_id, NULL::timestamptz, NULL::text, NULL::uuid, NULL::text, NULL::uuid, NULL::uuid, layer.n, true
                    FROM draft_documents dd JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON dd.layer_id = layer.id
                    WHERE dd.site_id IS NOT NULL AND NOT EXISTS (
                        SELECT 1 FROM draft_routes x WHERE x.layer_id = dd.layer_id AND x.site_id = dd.site_id AND x.locale = dd.locale AND x.entry_id = dd.entry_id AND x.kind = 'canonical')
                ) u ORDER BY u.site_id, u.locale, u.entry_id, u.priority DESC, u.own DESC
             ) er WHERE er.path IS NOT NULL)
        """;

    /// <summary>
    /// A stack's own canonical routes, without the published ones no layer touches: the overlay's (where layers overlap)
    /// and its layers' (<c>site_id, locale, path, entry_id</c>), whose number follows the stack, not the site.
    /// </summary>
    public static string StackOwn(Aronia.Query.StackSource stack) => stack.Overlay is { HasRoutes: true } overlay
        ? $"""
          (SELECT o.site_id, o.locale, o.path, o.entry_id FROM {QuerySql.OverlayRoutes(overlay)} WHERE o.path IS NOT NULL
           UNION ALL
           SELECT n.site_id, n.locale, n.path, n.entry_id FROM {Layered(stack)} n
           WHERE NOT EXISTS (SELECT 1 FROM {QuerySql.OverlayRoutes(overlay)} WHERE o.site_id = n.site_id AND o.locale = n.locale AND o.entry_id = n.entry_id))
          """
        : $"(SELECT n.site_id, n.locale, n.path, n.entry_id FROM {Layered(stack)} n)";

    /// <summary>A row of <see cref="Effective"/> (from <paramref name="offset"/>) as a canonical route.</summary>
    public static Aronia.Storage.RouteRow Map(NpgsqlDataReader r, int offset = 0) =>
        new(r.GetString(offset), r.GetString(offset + 1), r.GetString(offset + 2), r.GetGuid(offset + 3), Aronia.Storage.RouteRow.Canonical,
            r.IsDBNull(offset + 4) ? DateTimeOffset.MinValue : r.GetTime(offset + 4))
        {
            AnchorKey = r.GetText(offset + 5), AnchorEntryId = r.GetUuid(offset + 6), AnchorPath = r.GetText(offset + 7), Id = r.GetUuid(offset + 8),
            AnchorRouteId = r.GetUuid(offset + 9),
        };
}

/// <summary>
/// Writes a session holds back while deferring (<see cref="Aronia.Storage.IContentStore.DeferWrites"/>): statements whose
/// result nobody reads, sent together as one batch before the next statement of the session runs (any store's), or at
/// commit. Every statement still sees the effect of every statement issued before it, so deferring changes the number of
/// round trips, never what a statement sees. Shared by the stores of one session.
/// </summary>
internal sealed class PendingWrites(NpgsqlConnection connection, NpgsqlTransaction? transaction)
{
    /// <summary>How many statements a batch holds at most before it is sent anyway.</summary>
    internal const int MaxBatch = 2000;

    private readonly List<NpgsqlBatchCommand> _commands = [];

    /// <summary>How long each of the transaction's advisory locks is waited for, in milliseconds (<see cref="AdvisoryLocks"/>).</summary>
    public int LockWaitMs { get; set; }

    public bool Deferring { get; set; }

    public int Count => _commands.Count;

    /// <summary>Holds a statement back while deferring; otherwise runs it now.</summary>
    public async ValueTask WriteAsync(string sql, CancellationToken ct, NpgsqlParameter[] parameters)
    {
        if (!Deferring)
        {
            await FlushAsync(ct).ConfigureAwait(false);
            try
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddRange(parameters);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation || UniqueViolations.IsIndexRowTooLong(ex))
            {
                throw UniqueViolations.ToProblem(ex);
            }
            return;
        }
        var batched = new NpgsqlBatchCommand(sql);
        batched.Parameters.AddRange(parameters);
        _commands.Add(batched);
        if (_commands.Count >= MaxBatch)
        {
            await FlushAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Sends the statements held back, in the order they were issued, as one batch.</summary>
    public async ValueTask FlushAsync(CancellationToken ct)
    {
        if (_commands.Count == 0)
        {
            return;
        }
        var commands = _commands.ToArray();
        _commands.Clear();
        try
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            foreach (var command in commands)
            {
                batch.BatchCommands.Add(command);
            }
            await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation || UniqueViolations.IsIndexRowTooLong(ex))
        {
            throw UniqueViolations.ToProblem(ex);
        }
    }
}

/// <summary>
/// The bound on a wait for an advisory lock (ADR 0022's <i>Waiting</i>): <c>lock_timeout</c>, set and put back by the statement
/// that takes the lock, so that it costs no round trip and never bounds a row lock or a schema change that waits on purpose. A
/// shorter <c>lock_timeout</c> of the database or its role stands. The statement's first column is <c>set_config</c>'s, then
/// the lock's own.
/// </summary>
internal static class AdvisoryLocks
{
    /// <summary>The lock_timeout the connection had, as <c>p.v</c>: read before <see cref="Set"/> changes it (OFFSET 0 keeps it so).</summary>
    public const string Previous = "(SELECT current_setting('lock_timeout') AS v OFFSET 0) p";

    public const string Restore = "set_config('lock_timeout', p.v, true)";

    public static string Set(int ms) =>
        $"set_config('lock_timeout', least(nullif(extract(epoch FROM p.v::interval) * 1000, 0), {ms})::bigint || 'ms', true)";

    public static string Bounded(int ms, string locks) => $"SELECT {Set(ms)}, {locks}, {Restore} FROM {Previous}";

    /// <summary>
    /// <see cref="Storage.StorageOptions.EntriesWait"/>, held under the command timeout, which would otherwise end the wait
    /// first and read as the database not answering.
    /// </summary>
    public static int WaitMs(TimeSpan wait, int commandTimeoutSeconds)
    {
        var ms = wait < TimeSpan.Zero ? int.MaxValue : wait.TotalMilliseconds;
        if (commandTimeoutSeconds > 0)
        {
            ms = Math.Min(ms, commandTimeoutSeconds * 900d);
        }
        return (int)Math.Clamp(ms, 1, int.MaxValue);
    }
}

/// <summary>
/// A store bound to one connection and transaction. Every statement goes through it, so the session's held-back writes
/// (<see cref="PendingWrites"/>) are sent before anything else runs.
/// </summary>
internal abstract class PostgresStoreBase(NpgsqlConnection connection, NpgsqlTransaction? transaction, PendingWrites writes)
{
    protected PendingWrites Writes => writes;

    /// <summary>A statement that takes advisory locks, each waited for no longer than the transaction's bound.</summary>
    protected string Bounded(string locks) => AdvisoryLocks.Bounded(writes.LockWaitMs, locks);

    /// <summary>
    /// Whether a statement that only takes locks gave up on what another transaction holds: its <c>lock_timeout</c> ran out, or,
    /// waiting on one holder after another, the command's own did. The second counts only where the server answered the cancel,
    /// which leaves the connection open: one that stopped answering breaks it, and is the database not answering.
    /// </summary>
    protected bool GaveUpWaiting(NpgsqlException exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }
        || (exception.InnerException is TimeoutException && connection.FullState.HasFlag(ConnectionState.Open) && !connection.FullState.HasFlag(ConnectionState.Broken));

    /// <summary>
    /// Sends the held-back writes. Before a statement <see cref="GaveUpWaiting"/> is asked about: a timeout of theirs says nothing
    /// about locks.
    /// </summary>
    protected ValueTask FlushAsync(CancellationToken ct) => writes.FlushAsync(ct);

    /// <summary>Takes advisory locks within the bound; <paramref name="busy"/> says what was held when it runs out.</summary>
    protected async ValueTask LockAsync(string locks, Func<ProblemException> busy, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await FlushAsync(ct).ConfigureAwait(false);
        try
        {
            await ExecuteAsync(Bounded(locks), ct, parameters).ConfigureAwait(false);
        }
        catch (NpgsqlException ex) when (GaveUpWaiting(ex))
        {
            throw busy();
        }
    }

    /// <summary>A batch to run now: held-back writes are sent first.</summary>
    protected async ValueTask<NpgsqlBatch> BatchAsync(CancellationToken ct)
    {
        await writes.FlushAsync(ct).ConfigureAwait(false);
        return new NpgsqlBatch(connection, transaction);
    }

    /// <summary>A command to run now: held-back writes are sent first.</summary>
    protected async ValueTask<NpgsqlCommand> CommandAsync(CancellationToken ct, string sql, params NpgsqlParameter[] parameters)
    {
        await writes.FlushAsync(ct).ConfigureAwait(false);
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        return command;
    }

    /// <summary>
    /// Runs one statement once per set of parameters, each seeing what those before it did, in one round trip (batches of at
    /// most <see cref="PendingWrites.MaxBatch"/>), and returns each run's rows.
    /// </summary>
    protected async ValueTask<IReadOnlyList<IReadOnlyList<T>>> ListEachAsync<T>(string sql, IReadOnlyList<NpgsqlParameter[]> parameters,
        Func<NpgsqlDataReader, T> map, CancellationToken ct)
    {
        var results = parameters.Select(_ => new List<T>()).ToArray();
        try
        {
            for (var from = 0; from < parameters.Count; from += PendingWrites.MaxBatch)
            {
                var first = from;
                await ReadBatchAsync(ct, [.. parameters.Skip(first).Take(PendingWrites.MaxBatch).Select(p => (sql, p))], async (r, statement) =>
                {
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                    {
                        results[first + statement].Add(map(r));
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation || UniqueViolations.IsIndexRowTooLong(ex))
        {
            throw UniqueViolations.ToProblem(ex);
        }
        return results;
    }

    /// <summary>
    /// Runs several reads in one round trip (one batch), handing each statement's result set to <paramref name="read"/>
    /// with the statement's index. Every statement must return a result set.
    /// </summary>
    protected async ValueTask ReadBatchAsync(CancellationToken ct, IReadOnlyList<(string Sql, NpgsqlParameter[] Parameters)> statements,
        Func<NpgsqlDataReader, int, ValueTask> read)
    {
        await writes.FlushAsync(ct).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var (sql, parameters) in statements)
        {
            var command = new NpgsqlBatchCommand(sql);
            command.Parameters.AddRange(parameters);
            batch.BatchCommands.Add(command);
        }
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        for (var i = 0; i < statements.Count; i++)
        {
            if (i > 0 && !await reader.NextResultAsync(ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Statement {i} of a read batch returned no result set.");
            }
            await read(reader, i).ConfigureAwait(false);
        }
    }

    protected async ValueTask<int> ExecuteAsync(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        try
        {
            await using var command = await CommandAsync(ct, sql, parameters).ConfigureAwait(false);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation || UniqueViolations.IsIndexRowTooLong(ex))
        {
            throw UniqueViolations.ToProblem(ex);
        }
    }

    /// <summary>A write whose result nobody reads: held back while the session defers writes, otherwise run now.</summary>
    protected ValueTask WriteAsync(string sql, CancellationToken ct, params NpgsqlParameter[] parameters) => writes.WriteAsync(sql, ct, parameters);

    protected async ValueTask<T?> SingleAsync<T>(string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params NpgsqlParameter[] parameters)
        where T : class
    {
        await using var command = await CommandAsync(ct, sql, parameters).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? map(reader) : null;
    }

    protected async ValueTask<List<T>> ListAsync<T>(string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        try
        {
            await using var command = await CommandAsync(ct, sql, parameters).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var result = new List<T>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add(map(reader));
            }
            return result;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation || UniqueViolations.IsIndexRowTooLong(ex))
        {
            throw UniqueViolations.ToProblem(ex);
        }
    }
}

/// <summary>
/// Turns a unique violation into the typed conflict it means. The domain core checks these rules before writing;
/// a violation means a concurrent operation got there first, so it is a conflict, never a 500. A text that is too long for an index
/// gets here only from a host that hasn't followed the model that made the index yet.
/// </summary>
internal static class UniqueViolations
{
    /// <summary>Whether an index can't hold a row: other limits have the same state, but name no index (a row over a page's size is refused before one is known).</summary>
    public static bool IsIndexRowTooLong(PostgresException ex) => ex.SqlState == PostgresErrorCodes.ProgramLimitExceeded &&
        (ex.ConstraintName is not null || ex.Routine?.StartsWith("index_form_tuple", StringComparison.Ordinal) == true);

    public static ProblemException ToProblem(PostgresException ex) => ex.ConstraintName switch
    {
        var index when IsIndexRowTooLong(ex) => Fail.Validation(ValidationReason.FieldInvalid, "A text is too long for its index",
            $"A text is too long for {(index is null ? "an index" : $"the index '{index}'")}: one that holds the value of a filterable field or a keyed singleton holds at most {FieldValues.MaxIndexedBytes} bytes.",
            "Shorten it, then publish again. The index may be of a newer content model that this host hasn't read yet."),
        "entries_pkey" or "parts_pkey" => Fail.Conflict(ConflictReason.EntryExists,
            "An entry with this id already exists.", "Leave out 'id' to have one generated, or update the existing entry."),
        "entries_singleton" => Fail.Conflict(ConflictReason.SingletonExists,
            "Another request created this singleton at the same time.", "Find it with entries.singleton and update it."),
        "routes_canonical_path" or "routes_anchored_path" => Fail.Conflict(ConflictReason.RouteTaken,
            "Another entry took this path at the same time.", "Read the entry's route again; change the slug or move the page."),
        _ => Fail.Conflict(ConflictReason.ConcurrentChange,
            $"A concurrent operation changed the same data ({ex.ConstraintName ?? "a unique constraint"}).",
            "Read the current state and try again."),
    };
}
