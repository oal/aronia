using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed class PostgresPlatformStore(NpgsqlConnection connection, NpgsqlTransaction transaction, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IPlatformStore
{
    private const string BlobColumns = "sha256, size, media_type, storage_key, width, height, duration, metadata::text, created_at, created_by::text";

    private static BlobRow MapBlob(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5),
        r.IsDBNull(6) ? null : r.GetDouble(6), r.GetObject(7), r.GetTime(8), r.IsDBNull(9) ? null : r.GetActor(9));

    // A blob is referenced when a value named "blob" anywhere in a version's or draft's data (or a draft's conflict
    // markers) holds its hash: file fields store { "blob": "<sha256>", … }.
    private const string Referenced = """
        (EXISTS (SELECT 1 FROM versions v WHERE jsonb_path_exists(v.data, 'lax $.**.sha256 ? (@ == $h)', jsonb_build_object('h', b.sha256)))
         OR EXISTS (SELECT 1 FROM drafts d WHERE jsonb_path_exists(d.data, 'lax $.**.sha256 ? (@ == $h)', jsonb_build_object('h', b.sha256))
                                              OR jsonb_path_exists(d.conflicts, 'lax $.**.sha256 ? (@ == $h)', jsonb_build_object('h', b.sha256))))
        """;

    public ValueTask<BlobRow?> GetBlobAsync(string sha256, CancellationToken ct) =>
        SingleAsync($"SELECT {BlobColumns} FROM blobs WHERE sha256 = $1", MapBlob, ct, Sql.Text(sha256));

    // The cursor is the statement's own snapshot (ADR 0022): a transaction it couldn't see is one from its xmax on or one of those
    // still running, so what has committed since is found by the index on tx_id, whatever else is running. An event from the statement's
    // own xmax on was committed on another server: a dump keeps the ids of the one it was made on, which may be far ahead of this one's.
    // A cursor past it is from that server too, a tab's that was open during the move, and nothing tells what it has seen.
    public async ValueTask<StackEvents> GetStackEventsAsync(IReadOnlyCollection<Guid> changesets, string? since, CancellationToken ct)
    {
        // A refusal changed nothing, and a comment nothing of the content.
        const string stack = "((e.changeset_id IS NULL OR e.changeset_id = ANY($1)) AND e.type <> 'operation.refused' AND e.type NOT LIKE 'comment.%')";
        (ulong Next, ulong[] Running)? seen = since is null ? null : ParseSnapshot(since) ?? throw StackEvents.BadCursor();
        var parameters = new List<NpgsqlParameter> { Sql.UuidArray(changesets) };
        var changed = "false";
        if (seen is { } s)
        {
            changed = $"""
                $2 > pg_snapshot_xmax(s.now)
                OR EXISTS (SELECT 1 FROM events e WHERE e.tx_id >= $2 AND e.tx_id < pg_snapshot_xmax(s.now) AND {stack})
                OR EXISTS (SELECT 1 FROM events e WHERE e.tx_id = ANY($3) AND {stack})
                """;
            parameters.Add(Sql.Xid8(s.Next));
            parameters.Add(Sql.Xid8Array(s.Running));
        }
        return (await SingleAsync($"""
            SELECT coalesce((SELECT e.position FROM events e WHERE {stack} ORDER BY e.position DESC LIMIT 1), 0),
                   pg_snapshot_xmax(s.now), ARRAY(SELECT x FROM pg_snapshot_xip(s.now) x ORDER BY x),
                   {changed}
            FROM (SELECT pg_current_snapshot() AS now) s
            """, r =>
            {
                var (next, running) = (r.GetFieldValue<ulong>(1), r.GetFieldValue<ulong[]>(2));
                return new StackEvents(r.GetInt64(0), SnapshotCursor(next, running, StackEvents.MaxCursorLength), r.GetBoolean(3), SnapshotCursor(next, running, int.MaxValue));
            }, ct, [.. parameters]).ConfigureAwait(false))!;
    }

    /// <summary>
    /// A snapshot as "next-back-back": its xmax, then how far before it each transaction still running is, the oldest first. When that is
    /// longer than <paramref name="max"/>, the cursor starts at the first one that doesn't fit: the oldest are listed, and
    /// everything from that one on counts as unseen, what had committed among it too.
    /// </summary>
    internal static string SnapshotCursor(ulong next, ulong[] running, int max)
    {
        // Measured from the snapshot's xmax, the farthest any cursor starts from what it lists.
        var length = Number(next).Length;
        var listed = 0;
        while (listed < running.Length && (length += 1 + Number(next - running[listed]).Length) <= max)
        {
            listed++;
        }
        var from = listed < running.Length ? running[listed] : next;
        return string.Join('-', running.Take(listed).Select(id => from - id).Prepend(from).Select(Number));

        static string Number(ulong value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static (ulong Next, ulong[] Running)? ParseSnapshot(string cursor)
    {
        var parts = cursor.Split('-');
        var running = new ulong[parts.Length - 1];
        if (!Number(parts[0], out var next))
        {
            return null;
        }
        for (var i = 0; i < running.Length; i++)
        {
            if (!Number(parts[i + 1], out var back) || back > next)
            {
                return null;
            }
            running[i] = next - back;
        }
        return (next, running);

        static bool Number(string text, out ulong value) =>
            ulong.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    public ValueTask<BlobRow?> GetBlobBySourceAsync(string sourceSha256, CancellationToken ct) =>
        SingleAsync($"SELECT {BlobColumns} FROM blobs WHERE metadata ? 'sourceSha256' AND metadata ->> 'sourceSha256' = $1 ORDER BY created_at LIMIT 1", MapBlob, ct, Sql.Text(sourceSha256));

    // FOR KEY SHARE: a write that references the blobs keeps the collector from deleting them until it commits.
    public async ValueTask<IReadOnlyList<BlobRow>> GetBlobsAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct) =>
        sha256s.Count == 0 ? [] : await ListAsync($"SELECT {BlobColumns} FROM blobs WHERE sha256 = ANY($1) FOR KEY SHARE", MapBlob, ct, Sql.TextArray(sha256s)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<BlobRow>> GetBlobsForReadAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct) =>
        sha256s.Count == 0 ? [] : await ListAsync($"SELECT {BlobColumns} FROM blobs WHERE sha256 = ANY($1)", MapBlob, ct, Sql.TextArray(sha256s)).ConfigureAwait(false);

    public async ValueTask<bool> InsertBlobAsync(BlobRow b, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO blobs (sha256, size, media_type, storage_key, width, height, duration, metadata, created_at, created_by) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) ON CONFLICT (sha256) DO NOTHING",
            ct, Sql.Text(b.Sha256), Sql.Long(b.Size), Sql.Text(b.MediaType), Sql.Text(b.StorageKey), Sql.Int(b.Width), Sql.Int(b.Height), Double(b.Duration),
            Sql.Jsonb(b.Metadata), Sql.Time(b.CreatedAt), b.CreatedBy is null ? Sql.NullableJsonb(null) : Sql.Actor(b.CreatedBy)).ConfigureAwait(false) == 1;

    // The row stays locked until the commit: the collector waits for it, and then finds the blob uploaded just now.
    public async ValueTask<bool> TouchBlobAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE blobs SET last_uploaded_at = $3 WHERE sha256 = $1 AND storage_key = $2", ct, Sql.Text(sha256), Sql.Text(storageKey), Sql.Time(at))
            .ConfigureAwait(false) == 1;

    // Referenced as the collector decides it (Referenced), but only by the asset the sync recorded the blob for: its versions
    // and drafts, by the entry's index.
    private const string FallsThrough = """
        b.metadata ? 'fallthrough' AND ($1::text IS NULL OR b.metadata -> 'fallthrough' ->> 'source' = $1)
        AND (EXISTS (SELECT 1 FROM versions v WHERE v.entry_id = (b.metadata -> 'fallthrough' ->> 'asset')::uuid
                     AND jsonb_path_exists(v.data, 'lax $.**.sha256 ? (@ == $h)', jsonb_build_object('h', b.sha256)))
             OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = (b.metadata -> 'fallthrough' ->> 'asset')::uuid
                        AND (jsonb_path_exists(d.data, 'lax $.**.sha256 ? (@ == $h)', jsonb_build_object('h', b.sha256))
                             OR jsonb_path_exists(d.conflicts, 'lax $.**.sha256 ? (@ == $h)', jsonb_build_object('h', b.sha256)))))
        """;

    public async ValueTask<IReadOnlyList<BlobRow>> ListFallthroughBlobsAsync(string? source, string after, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {BlobColumns} FROM blobs b WHERE {FallsThrough} AND b.sha256 > $2 ORDER BY b.sha256 LIMIT $3",
            MapBlob, ct, Sql.Text(source), Sql.Text(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<long> CountFallthroughBlobsAsync(CancellationToken ct) =>
        (await ListAsync($"SELECT count(*) FROM blobs b WHERE {FallsThrough}", r => r.GetInt64(0), ct, Sql.Text(null)).ConfigureAwait(false))[0];

    public async ValueTask<bool> ForgetFallthroughAsync(string sha256, string storageKey, CancellationToken ct) =>
        await ExecuteAsync("UPDATE blobs SET metadata = metadata - 'fallthrough' WHERE sha256 = $1 AND storage_key = $2 AND metadata ? 'fallthrough'", ct,
            Sql.Text(sha256), Sql.Text(storageKey)).ConfigureAwait(false) == 1;

    // created_at is never after last_uploaded_at, and has the index.
    private const string Old = "b.created_at < $1 AND coalesce(b.last_uploaded_at, b.created_at) < $1";

    public async ValueTask<IReadOnlyList<BlobRow>> ListUnreferencedBlobsAsync(DateTimeOffset before, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {BlobColumns} FROM blobs b WHERE {Old} AND NOT {Referenced} ORDER BY b.created_at LIMIT $2",
            MapBlob, ct, Sql.Time(before), Sql.Int(limit)).ConfigureAwait(false);

    // FOR UPDATE waits for any writer holding FOR KEY SHARE on the blob (one about to reference it, or to keep a render of
    // it) or uploading it again to commit, and the DELETE then runs on a fresh snapshot that sees what that writer did. In one
    // statement the NOT EXISTS would use the snapshot taken before the wait, and a just-referenced blob would go. The
    // transforms are locked before their keys are written, the order transforms.cleanup takes the two in.
    public async ValueTask<bool> DeleteUnreferencedBlobAsync(string sha256, DateTimeOffset before, DateTimeOffset at, CancellationToken ct)
    {
        if (await SingleAsync("SELECT sha256 FROM blobs WHERE sha256 = $1 FOR UPDATE", r => r.GetString(0), ct, Sql.Text(sha256)).ConfigureAwait(false) is null)
        {
            return false;
        }
        await ExecuteAsync("SELECT 1 FROM transform_cache WHERE blob_sha256 = $1 FOR UPDATE", ct, Sql.Text(sha256)).ConfigureAwait(false);
        return await SingleAsync($"""
            WITH gone AS (DELETE FROM blobs b WHERE b.sha256 = $2 AND {Old} AND NOT {Referenced} RETURNING b.sha256, b.storage_key, b.metadata),
            files AS (
                INSERT INTO removed_files (storage_key, blob_sha256, removed_at, pending)
                SELECT storage_key, sha256, $3, metadata ? 'fallthrough' FROM gone
                UNION ALL SELECT t.storage_key, t.blob_sha256, $3, false FROM transform_cache t JOIN gone ON gone.sha256 = t.blob_sha256
                ON CONFLICT (storage_key) DO NOTHING)
            SELECT sha256 FROM gone
            """, r => r.GetString(0), ct, Sql.Time(before), Sql.Text(sha256), Sql.Time(at)).ConfigureAwait(false) is not null;
    }

    public async ValueTask AddRemovedFileAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO removed_files (storage_key, blob_sha256, removed_at, pending) VALUES ($1, $2, $3, false) ON CONFLICT (storage_key) DO NOTHING",
            ct, Sql.Text(storageKey), Sql.Text(sha256), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask AddPendingRemovedFileAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO removed_files (storage_key, blob_sha256, removed_at, pending) VALUES ($1, $2, $3, true) ON CONFLICT (storage_key) DO NOTHING",
            ct, Sql.Text(storageKey), Sql.Text(sha256), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<string>> ListRemovedFilesAsync(string after, int limit, DateTimeOffset pendingBefore, CancellationToken ct)
    {
        await ExecuteAsync("""
            DELETE FROM removed_files f
            WHERE EXISTS (SELECT 1 FROM blobs b WHERE b.sha256 = f.blob_sha256 AND b.storage_key = f.storage_key)
               OR EXISTS (SELECT 1 FROM transform_cache t WHERE t.blob_sha256 = f.blob_sha256 AND t.storage_key = f.storage_key)
            """, ct).ConfigureAwait(false);
        return await ListAsync("SELECT storage_key FROM removed_files WHERE storage_key > $1 AND (NOT pending OR removed_at < $3) ORDER BY storage_key LIMIT $2",
            r => r.GetString(0), ct, Sql.Text(after), Sql.Int(limit), Sql.Time(pendingBefore)).ConfigureAwait(false);
    }

    public async ValueTask<bool> ReplaceBlobFileAsync(string sha256, string oldStorageKey, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE blobs SET storage_key = $3, last_uploaded_at = $4 WHERE sha256 = $1 AND storage_key = $2", ct,
            Sql.Text(sha256), Sql.Text(oldStorageKey), Sql.Text(storageKey), Sql.Time(at)).ConfigureAwait(false) == 1;

    public async ValueTask ForgetRemovedFilesAsync(IReadOnlyCollection<string> storageKeys, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM removed_files WHERE storage_key = ANY($1)", ct, Sql.TextArray(storageKeys)).ConfigureAwait(false);

    public async ValueTask<(string Type, JsonObject? File, bool Restricted)?> GetPublishedFileAsync(Guid entryId, CancellationToken ct)
    {
        // The strictest document first: visibility is one value per entry, but a file is never served plainly while any of
        // its documents says otherwise.
        await using var command = await CommandAsync(ct,
            "SELECT type, (head -> 'fields' -> 'blob')::text, visibility <> 'public' AS restricted FROM published_documents WHERE entry_id = $1 ORDER BY restricted DESC LIMIT 1",
            Sql.Uuid(entryId));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }
        return (reader.GetString(0), reader.IsDBNull(1) ? null : StoredJson.Parse(reader.GetString(1)) as JsonObject, reader.GetBoolean(2));
    }

    private const string TransformColumns = "blob_sha256, params_hash, params, storage_key, media_type, size, created_at, last_used_at, pregenerated";

    private static TransformRow MapTransform(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetTime(6), r.GetTime(7)) { Pregenerated = r.GetBoolean(8) };

    public ValueTask<TransformRow?> GetTransformAsync(string sha256, string paramsHash, CancellationToken ct) =>
        SingleAsync($"SELECT {TransformColumns} FROM transform_cache WHERE blob_sha256 = $1 AND params_hash = $2", MapTransform, ct, Sql.Text(sha256), Sql.Text(paramsHash));

    // FOR KEY SHARE, as the foreign key takes it: the collector waits for the render's row, or has removed the blob.
    public ValueTask<string?> InsertTransformAsync(TransformRow t, CancellationToken ct) =>
        SingleAsync(
            """
            INSERT INTO transform_cache (blob_sha256, params_hash, params, storage_key, media_type, size, created_at, last_used_at, pregenerated)
            SELECT b.sha256, $2, $3, $4, $5, $6, $7, $8, $9 FROM blobs b WHERE b.sha256 = $1 FOR KEY SHARE
            ON CONFLICT (blob_sha256, params_hash) DO UPDATE SET pregenerated = transform_cache.pregenerated OR excluded.pregenerated
            RETURNING storage_key
            """,
            r => r.GetString(0), ct, Sql.Text(t.BlobSha256), Sql.Text(t.ParamsHash), Sql.Text(t.Params), Sql.Text(t.StorageKey), Sql.Text(t.MediaType), Sql.Long(t.Size),
            Sql.Time(t.CreatedAt), Sql.Time(t.LastUsedAt), Sql.Bool(t.Pregenerated));

    public async ValueTask<bool> ReplaceTransformFileAsync(string sha256, string paramsHash, string missing, string storageKey, CancellationToken ct) =>
        await ExecuteAsync("UPDATE transform_cache SET storage_key = $4 WHERE blob_sha256 = $1 AND params_hash = $2 AND storage_key = $3",
            ct, Sql.Text(sha256), Sql.Text(paramsHash), Sql.Text(missing), Sql.Text(storageKey)).ConfigureAwait(false) == 1;

    public async ValueTask TouchTransformAsync(string sha256, string paramsHash, DateTimeOffset at, DateTimeOffset olderThan, CancellationToken ct) =>
        await ExecuteAsync("UPDATE transform_cache SET last_used_at = $3 WHERE blob_sha256 = $1 AND params_hash = $2 AND last_used_at < $4",
            ct, Sql.Text(sha256), Sql.Text(paramsHash), Sql.Time(at), Sql.Time(olderThan)).ConfigureAwait(false);

    // One in use by another transaction (marked used, or going with its blob) is left for the next run.
    public async ValueTask<int> DeleteTransformsUnusedSinceAsync(DateTimeOffset before, int limit, DateTimeOffset at, CancellationToken ct) =>
        (await ListAsync("""
            WITH stale AS (
                SELECT blob_sha256, params_hash FROM transform_cache WHERE last_used_at < $1 AND NOT pregenerated
                ORDER BY last_used_at LIMIT $2 FOR UPDATE SKIP LOCKED),
            gone AS (
                DELETE FROM transform_cache t USING stale s WHERE t.blob_sha256 = s.blob_sha256 AND t.params_hash = s.params_hash
                RETURNING t.storage_key, t.blob_sha256),
            files AS (
                INSERT INTO removed_files (storage_key, blob_sha256, removed_at) SELECT storage_key, blob_sha256, $3 FROM gone
                ON CONFLICT (storage_key) DO NOTHING)
            SELECT count(*)::int FROM gone
            """, r => r.GetInt32(0), ct, Sql.Time(before), Sql.Int(limit), Sql.Time(at)).ConfigureAwait(false))[0];

    public async ValueTask MarkTransformsPregeneratedAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct) =>
        await ExecuteAsync("""
            UPDATE transform_cache c SET pregenerated = true FROM unnest($1::text[], $2::text[]) AS r(sha, hash)
            WHERE c.blob_sha256 = r.sha AND c.params_hash = r.hash AND NOT c.pregenerated
            """, ct, Sql.TextArray(renders.Select(r => r.Sha256)), Sql.TextArray(renders.Select(r => r.ParamsHash))).ConfigureAwait(false);

    public async ValueTask<IReadOnlySet<string>> GetCachedTransformsAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct) =>
        (await ListAsync("""
            SELECT c.blob_sha256 || '/' || c.params_hash FROM unnest($1::text[], $2::text[]) AS r(sha, hash)
            JOIN transform_cache c ON c.blob_sha256 = r.sha AND c.params_hash = r.hash
            """, r => r.GetString(0), ct, Sql.TextArray(renders.Select(r => r.Sha256)), Sql.TextArray(renders.Select(r => r.ParamsHash))).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);

    private const string QueueColumns = "blob_sha256, params_hash, params, request::text, queued_at, attempts, preset";

    private static QueuedTransformRow MapQueued(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), StoredJson.Parse(r.GetString(3))!.AsObject(), r.GetTime(4), r.GetInt32(5)) { Preset = r.GetBoolean(6) };

    public async ValueTask<bool> EnqueueTransformAsync(QueuedTransformRow t, int max, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO transform_queue (blob_sha256, params_hash, params, request, queued_at, preset)
            SELECT $1, $2, $3, $4, $5, $7 WHERE (SELECT count(*) FROM transform_queue) < $6
            ON CONFLICT (blob_sha256, params_hash) DO UPDATE SET preset = false WHERE transform_queue.preset AND NOT excluded.preset
            """, ct, Sql.Text(t.BlobSha256), Sql.Text(t.ParamsHash), Sql.Text(t.Params), Sql.Jsonb(t.Request), Sql.Time(t.QueuedAt), Sql.Int(max), Sql.Bool(t.Preset))
            .ConfigureAwait(false) == 1;

    public async ValueTask<IReadOnlyList<QueuedTransformRow>> ClaimQueuedTransformsAsync(int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {QueueColumns} FROM transform_queue ORDER BY preset, queued_at, blob_sha256, params_hash LIMIT $1 FOR UPDATE SKIP LOCKED", MapQueued, ct,
            Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask FinishQueuedTransformAsync(string sha256, string paramsHash, bool done, int maxAttempts, CancellationToken ct)
    {
        if (!done)
        {
            await ExecuteAsync("UPDATE transform_queue SET attempts = attempts + 1 WHERE blob_sha256 = $1 AND params_hash = $2", ct, Sql.Text(sha256), Sql.Text(paramsHash))
                .ConfigureAwait(false);
        }
        await ExecuteAsync("DELETE FROM transform_queue WHERE blob_sha256 = $1 AND params_hash = $2 AND ($3 OR attempts >= $4)",
            ct, Sql.Text(sha256), Sql.Text(paramsHash), Sql.Bool(done), Sql.Int(maxAttempts)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<PublishedImageRow>> ListPublishedImagesAsync(Guid? after, int limit, CancellationToken ct) =>
        await ListAsync("""
            SELECT DISTINCT ON (entry_id) entry_id, (head -> 'fields' -> 'blob')::text
            FROM published_documents
            WHERE head -> 'fields' -> 'blob' ->> 'mediaType' LIKE 'image/%' AND ($1::uuid IS NULL OR entry_id > $1)
            ORDER BY entry_id
            LIMIT $2
            """, r => new PublishedImageRow(r.GetGuid(0), StoredJson.Parse(r.GetString(1))!.AsObject()), ct, Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    // Jobs

    public async ValueTask<IReadOnlyDictionary<string, DateTimeOffset?>> GetJobSchedulesAsync(CancellationToken ct) =>
        (await ListAsync("SELECT name, next_run_at FROM jobs", r => (r.GetString(0), r.GetTimeOrNull(1)), ct).ConfigureAwait(false))
            .ToDictionary(r => r.Item1, r => r.Item2, StringComparer.Ordinal);

    public async ValueTask EnsureJobAsync(string name, DateTimeOffset? firstRun, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO jobs (name, next_run_at, updated_at) VALUES ($1, $2, $3) ON CONFLICT (name) DO NOTHING",
            ct, Sql.Text(name), Sql.Time(firstRun), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<JsonObject?> GetJobStateAsync(string name, CancellationToken ct) =>
        await SingleAsync("SELECT state::text FROM jobs WHERE name = $1 AND jsonb_typeof(state) = 'object'", r => StoredJson.Parse(r.GetString(0))!.AsObject(), ct, Sql.Text(name))
            .ConfigureAwait(false);

    public async ValueTask SetJobStateAsync(string name, JsonObject? state, DateTimeOffset now, CancellationToken ct) =>
        // Only a job the scheduler registered keeps state (a row made here would have no schedule).
        await ExecuteAsync("UPDATE jobs SET state = $3, updated_at = $2 WHERE name = $1", ct, Sql.Text(name), Sql.Time(now), Sql.NullableJsonb(state)).ConfigureAwait(false);

    // Two statements on purpose: the UPDATE locks the jobs row and moves the slot; the check for a waiting scheduled run
    // then runs with a fresh snapshot, which sees a run another worker inserted before it committed (it held this row).
    public async ValueTask<bool> TakeScheduledSlotAsync(string name, DateTimeOffset now, DateTimeOffset? next, CancellationToken ct)
    {
        var moved = await ExecuteAsync("UPDATE jobs SET next_run_at = $3, updated_at = $2 WHERE name = $1 AND next_run_at <= $2",
            ct, Sql.Text(name), Sql.Time(now), Sql.Time(next)).ConfigureAwait(false);
        if (moved == 0)
        {
            return false;
        }
        return !(await ListAsync(
            "SELECT EXISTS (SELECT 1 FROM job_runs WHERE job = $1 AND state = 'queued' AND trigger = 'schedule' AND attempts = 0)",
            r => r.GetBoolean(0), ct, Sql.Text(name)).ConfigureAwait(false))[0];
    }

    private const string RunColumns =
        "id, job, concurrency_key, trigger, state, actor::text, attempts, not_before, lease_until, started_at, heartbeat_at, finished_at, result::text, error, created_at, input::text, key";

    private static JobRunRow MapRun(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetActor(5), r.GetInt32(6), r.GetTime(7),
        r.GetTimeOrNull(8), r.GetTimeOrNull(9), r.GetTimeOrNull(10), r.GetTimeOrNull(11), r.IsDBNull(12) ? null : StoredJson.Parse(r.GetString(12)), r.GetText(13), r.GetTime(14))
    {
        Input = r.IsDBNull(15) ? null : StoredJson.Parse(r.GetString(15)),
        Key = r.GetText(16),
    };

    private static NpgsqlParameter[] RunParameters(JobRunRow run) =>
    [
        Sql.Uuid(run.Id), Sql.Text(run.Job), Sql.Text(run.ConcurrencyKey), Sql.Text(run.Trigger), Sql.Text(run.State),
        run.Actor is null ? Sql.NullableJsonb(null) : Sql.Actor(run.Actor), Sql.Int(run.Attempts), Sql.Time(run.NotBefore), Sql.Time(run.CreatedAt),
        Sql.NullableJsonb(run.Input), Sql.Text(run.Key),
    ];

    private const string InsertRun = "INSERT INTO job_runs (id, job, concurrency_key, trigger, state, actor, attempts, not_before, created_at, input, key)";

    public async ValueTask InsertJobRunAsync(JobRunRow run, CancellationToken ct) =>
        await ExecuteAsync($"{InsertRun} VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)", ct, RunParameters(run)).ConfigureAwait(false);

    public async ValueTask<(JobRunRow Run, bool Existing)> InsertKeyedJobRunAsync(JobRunRow run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run.Key);
        // Two transactions queueing the same key at once: the unique index makes the second wait for the first, then
        // conflict; a queued run the first one inserted is then returned.
        var inserted = await ExecuteAsync($"""
            {InsertRun} VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            ON CONFLICT (job, key) WHERE state = 'queued' AND attempts = 0 AND key IS NOT NULL DO NOTHING
            """, ct, RunParameters(run)).ConfigureAwait(false);
        if (inserted == 1)
        {
            return (run, false);
        }
        var existing = await SingleAsync($"SELECT {RunColumns} FROM job_runs WHERE job = $1 AND key = $2 AND state = 'queued' AND attempts = 0",
            MapRun, ct, Sql.Text(run.Job), Sql.Text(run.Key)).ConfigureAwait(false);
        // The waiting run started between the conflict and the read: queue this one after all.
        return existing is null ? await InsertKeyedJobRunAsync(run, ct).ConfigureAwait(false) : (existing, true);
    }

    public async ValueTask<bool> InsertJobRunUnlessQueuedAsync(JobRunRow run, CancellationToken ct) =>
        await ExecuteAsync($"""
            {InsertRun}
            SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11
            WHERE NOT EXISTS (SELECT 1 FROM job_runs WHERE job = $2 AND state = 'queued')
            """, ct, RunParameters(run)).ConfigureAwait(false) == 1;

    private sealed record ClaimCandidate(Guid Id, string Key);

    private const string Claimable = "((r.state = 'queued' AND r.not_before <= $1) OR (r.state = 'running' AND r.lease_until < $1))";
    private const string KeyFree = "NOT EXISTS (SELECT 1 FROM job_runs o WHERE o.concurrency_key = r.concurrency_key AND o.id <> r.id AND o.state = 'running' AND o.lease_until >= $1)";

    public async ValueTask<bool> HasRunnableJobRunAsync(TimeProvider clock, CancellationToken ct, IReadOnlyCollection<string>? jobs = null)
    {
        var filter = jobs is null ? "" : " AND r.job = ANY($2::text[])";
        return (await ListAsync($"""
            SELECT EXISTS (SELECT 1 FROM job_runs r WHERE {Claimable} AND {KeyFree}{filter})
            """, r => r.GetBoolean(0), ct, Parameters(jobs, Sql.Time(clock.GetUtcNow()))).ConfigureAwait(false))[0];
    }

    private static NpgsqlParameter[] Parameters(IReadOnlyCollection<string>? jobs, params NpgsqlParameter[] basics) =>
        jobs is null ? basics : [.. basics, Sql.TextArray(jobs)];

    // Claims are serialised per concurrency key: a candidate is locked, then the key's advisory lock is taken (held to
    // commit), and the claim re-checks the key on a fresh snapshot. Without the advisory lock two workers could claim two
    // runs of one key at once, each blind to the other's uncommitted claim.
    public async ValueTask<JobRunRow?> ClaimJobRunAsync(TimeProvider clock, TimeSpan lease, CancellationToken ct, IReadOnlyCollection<string>? jobs = null)
    {
        var now = clock.GetUtcNow();
        var candidateFilter = jobs is null ? "" : " AND r.job = ANY($2::text[])";
        var candidate = await SingleAsync($"""
            SELECT r.id, r.concurrency_key FROM job_runs r
            WHERE {Claimable} AND {KeyFree}{candidateFilter}
            ORDER BY r.not_before, r.id
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """, r => new ClaimCandidate(r.GetGuid(0), r.GetString(1)), ct, Parameters(jobs, Sql.Time(now))).ConfigureAwait(false);
        if (candidate is not { } c)
        {
            return null;
        }
        await LockAsync("pg_advisory_xact_lock(hashtext('aronia.job:' || $1))", () => Fail.WriteBusy("the job's queue"), ct, Sql.Text(c.Key)).ConfigureAwait(false);
        var claimFilter = jobs is null ? "" : " AND r.job = ANY($4::text[])";
        return await SingleAsync($"""
            UPDATE job_runs r SET state = 'running', attempts = attempts + 1, lease_until = $2, started_at = coalesce(started_at, $1), heartbeat_at = $1
            WHERE r.id = $3 AND {Claimable} AND {KeyFree}{claimFilter}
            RETURNING {RunColumns}
            """, MapRun, ct, Parameters(jobs, Sql.Time(now), Sql.Time(clock.GetUtcNow() + lease), Sql.Uuid(c.Id))).ConfigureAwait(false);
    }

    public async ValueTask<bool> HeartbeatJobRunAsync(Guid id, int attempts, TimeProvider clock, TimeSpan lease, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return await ExecuteAsync("UPDATE job_runs SET heartbeat_at = $3, lease_until = $4 WHERE id = $1 AND attempts = $2 AND state = 'running'",
            ct, Sql.Uuid(id), Sql.Int(attempts), Sql.Time(now), Sql.Time(now + lease)).ConfigureAwait(false) == 1;
    }

    public async ValueTask<bool> FinishJobRunAsync(Guid id, int attempts, string state, JsonNode? result, string? error, DateTimeOffset at, DateTimeOffset? notBefore, CancellationToken ct) =>
        await ExecuteAsync(
            """
            UPDATE job_runs SET state = $3, result = $4, error = $5, lease_until = NULL,
                finished_at = CASE WHEN $3 = 'queued' THEN NULL ELSE $6 END, not_before = coalesce($7, not_before)
            WHERE id = $1 AND attempts = $2 AND state = 'running'
            """,
            ct, Sql.Uuid(id), Sql.Int(attempts), Sql.Text(state), Sql.NullableJsonb(result), Sql.Text(error), Sql.Time(at), Sql.Time(notBefore)).ConfigureAwait(false) == 1;

    public ValueTask<JobRunRow?> GetJobRunAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {RunColumns} FROM job_runs WHERE id = $1", MapRun, ct, Sql.Uuid(id));

    public async ValueTask<IReadOnlyList<JobRunRow>> ListJobRunsAsync(string? job, int limit, CancellationToken ct) =>
        // Cut first: with no job named no index gives this order, and every run's input and result would be written out before the sort.
        await ListAsync($"SELECT {RunColumns} FROM (SELECT * FROM job_runs WHERE ($1::text IS NULL OR job = $1) ORDER BY created_at DESC, id DESC LIMIT $2) r ORDER BY created_at DESC, id DESC", MapRun, ct, Sql.Text(job), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<string, JobRunRow>> GetLatestJobRunsAsync(CancellationToken ct) =>
        (await ListAsync($"SELECT DISTINCT ON (job) {RunColumns} FROM job_runs ORDER BY job, created_at DESC, id DESC", MapRun, ct).ConfigureAwait(false))
            .ToDictionary(r => r.Job, StringComparer.Ordinal);

    // Webhooks

    private const string WebhookColumns =
        "id, name, kind, source, url, events, sites, types, locales, headers::text, secret, enabled, failures, disabled_reason, created_at, created_by::text, updated_at, " +
        "include, \"where\"::text, \"select\", reader::text, document_warning, document_warning_at, failing_since, visibility";

    private static WebhookRow MapWebhook(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<string[]>(5), r.GetFieldValue<string[]>(6),
        r.GetFieldValue<string[]>(7), r.GetFieldValue<string[]>(8), r.GetObject(9), r.GetString(10), r.GetBoolean(11), r.GetInt32(12), r.GetText(13),
        r.GetTime(14), r.IsDBNull(15) ? null : r.GetActor(15), r.GetTime(16))
    {
        Include = r.GetText(17),
        Where = r.IsDBNull(18) ? null : r.GetObject(18),
        Select = r.GetText(19),
        Reader = r.IsDBNull(20) ? null : r.GetFullActor(20),
        DocumentWarning = r.GetText(21),
        DocumentWarningAt = r.GetTimeOrNull(22),
        FailingSince = r.GetTimeOrNull(23),
        Visibility = r.GetText(24),
    };

    public async ValueTask InsertWebhookAsync(WebhookRow w, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO webhooks (id, name, kind, source, url, events, sites, types, locales, headers, secret, enabled, failures, disabled_reason, created_at, created_by, updated_at,
                include, "where", "select", reader, visibility)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22)
            """,
            ct, Sql.Uuid(w.Id), Sql.Text(w.Name), Sql.Text(w.Kind), Sql.Text(w.Source), Sql.Text(w.Url), Sql.TextArray(w.Events), Sql.TextArray(w.Sites),
            Sql.TextArray(w.Types), Sql.TextArray(w.Locales), Sql.Jsonb(w.Headers), Sql.Text(w.Secret), Sql.Bool(w.Enabled), Sql.Int(w.Failures),
            Sql.Text(w.DisabledReason), Sql.Time(w.CreatedAt), w.CreatedBy is null ? Sql.NullableJsonb(null) : Sql.Actor(w.CreatedBy), Sql.Time(w.UpdatedAt),
            Sql.Text(w.Include), Sql.NullableJsonb(w.Where), Sql.Text(w.Select), Sql.NullableFullActor(w.Reader), Sql.Text(w.Visibility)).ConfigureAwait(false);

    public async ValueTask UpdateWebhookAsync(WebhookRow w, CancellationToken ct) =>
        await ExecuteAsync(
            """
            UPDATE webhooks SET name = $2, kind = $3, url = $4, events = $5, sites = $6, types = $7, locales = $8, headers = $9, secret = $10, enabled = $11,
                failures = $12, failing_since = CASE WHEN $12 = 0 THEN NULL ELSE failing_since END, disabled_reason = $13, updated_at = $14,
                include = $15, "where" = $16, "select" = $17, reader = $18, document_warning = $19, document_warning_at = $20, visibility = $21
            WHERE id = $1
            """,
            ct, Sql.Uuid(w.Id), Sql.Text(w.Name), Sql.Text(w.Kind), Sql.Text(w.Url), Sql.TextArray(w.Events), Sql.TextArray(w.Sites), Sql.TextArray(w.Types),
            Sql.TextArray(w.Locales), Sql.Jsonb(w.Headers), Sql.Text(w.Secret), Sql.Bool(w.Enabled), Sql.Int(w.Failures), Sql.Text(w.DisabledReason), Sql.Time(w.UpdatedAt),
            Sql.Text(w.Include), Sql.NullableJsonb(w.Where), Sql.Text(w.Select), Sql.NullableFullActor(w.Reader), Sql.Text(w.DocumentWarning), Sql.Time(w.DocumentWarningAt), Sql.Text(w.Visibility)).ConfigureAwait(false);

    public async ValueTask SetWebhookDocumentWarningsAsync(IReadOnlyDictionary<Guid, string?> warnings, DateTimeOffset at, CancellationToken ct)
    {
        foreach (var (id, warning) in warnings)
        {
            // Only a change is written: a webhook whose documents keep being read (or withheld) costs nothing per batch.
            await ExecuteAsync("""
                UPDATE webhooks SET document_warning = $2, document_warning_at = CASE WHEN $2::text IS NULL THEN NULL ELSE $3 END
                WHERE id = $1 AND document_warning IS DISTINCT FROM $2
                """, ct, Sql.Uuid(id), Sql.Text(warning), Sql.Time(at)).ConfigureAwait(false);
        }
    }

    public async ValueTask<bool> DeleteWebhookAsync(Guid id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM webhooks WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false) == 1;

    public ValueTask<WebhookRow?> GetWebhookAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {WebhookColumns} FROM webhooks WHERE id = $1", MapWebhook, ct, Sql.Uuid(id));

    public ValueTask<WebhookRow?> GetWebhookByNameAsync(string name, CancellationToken ct) =>
        SingleAsync($"SELECT {WebhookColumns} FROM webhooks WHERE name = $1", MapWebhook, ct, Sql.Text(name));

    public async ValueTask<IReadOnlyList<WebhookRow>> ListWebhooksAsync(CancellationToken ct) =>
        await ListAsync($"SELECT {WebhookColumns} FROM webhooks ORDER BY name", MapWebhook, ct).ConfigureAwait(false);

    private const string DeliveryColumns =
        "id, webhook_id, message_id, event_id, type, payload::text, state, attempts, next_attempt_at, lease_until, last_status, last_response, last_error, created_at, delivered_at, reader";

    private static DeliveryRow MapDelivery(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetUuid(3), r.GetString(4), r.GetObject(5), r.GetString(6), r.GetInt32(7), r.GetTime(8),
        r.GetTimeOrNull(9), r.IsDBNull(10) ? null : r.GetInt32(10), r.GetText(11), r.GetText(12), r.GetTime(13), r.GetTimeOrNull(14))
    {
        Reader = r.GetText(15),
    };

    public async ValueTask InsertDeliveriesAsync(IReadOnlyList<DeliveryRow> deliveries, CancellationToken ct)
    {
        foreach (var d in deliveries)
        {
            await ExecuteAsync(
                "INSERT INTO webhook_deliveries (id, webhook_id, message_id, event_id, type, payload, state, attempts, next_attempt_at, last_status, last_response, last_error, created_at, delivered_at, reader) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15) ON CONFLICT (webhook_id, message_id) DO NOTHING",
                ct, Sql.Uuid(d.Id), Sql.Uuid(d.WebhookId), Sql.Text(d.MessageId), Sql.Uuid(d.EventId), Sql.Text(d.Type), Sql.Jsonb(d.Payload), Sql.Text(d.State),
                Sql.Int(d.Attempts), Sql.Time(d.NextAttemptAt), Sql.Int(d.LastStatus), Sql.Text(d.LastResponse), Sql.Text(d.LastError), Sql.Time(d.CreatedAt),
                Sql.Time(d.DeliveredAt), Sql.Text(d.Reader)).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<DeliveryRow>> ClaimDeliveriesAsync(DateTimeOffset now, DateTimeOffset leaseUntil, int limit, long size, CancellationToken ct) =>
        await ListAsync($"""
            WITH due AS (
                SELECT d.id FROM webhook_deliveries d JOIN webhooks w ON w.id = d.webhook_id
                WHERE ((d.state = 'pending' AND d.next_attempt_at <= $1) OR (d.state = 'sending' AND d.lease_until < $1)) AND w.enabled
                ORDER BY d.next_attempt_at, d.id
                LIMIT $3
                FOR UPDATE OF d SKIP LOCKED),
            sized AS (
                SELECT id, octet_length(payload::text) AS size, sum(octet_length(payload::text)) OVER (ORDER BY next_attempt_at, id) AS total
                FROM webhook_deliveries WHERE id IN (SELECT id FROM due))
            UPDATE webhook_deliveries SET state = 'sending', attempts = attempts + 1, lease_until = $2
            WHERE id IN (SELECT id FROM sized WHERE total <= $4 OR total = size)
            RETURNING {DeliveryColumns}
            """, MapDelivery, ct, Sql.Time(now), Sql.Time(leaseUntil), Sql.Int(limit), Sql.Long(size)).ConfigureAwait(false);

    public async ValueTask<bool> CompleteDeliveryAsync(Guid id, int attempts, string state, int? status, string? response, string? error, DateTimeOffset nextAttemptAt,
        DateTimeOffset? deliveredAt, CancellationToken ct) =>
        await ExecuteAsync(
            """
            UPDATE webhook_deliveries SET state = $3, last_status = $4, last_response = $5, last_error = $6, next_attempt_at = $7, delivered_at = $8, lease_until = NULL
            WHERE id = $1 AND attempts = $2 AND state = 'sending'
            """,
            ct, Sql.Uuid(id), Sql.Int(attempts), Sql.Text(state), Sql.Int(status), Sql.Text(response), Sql.Text(error), Sql.Time(nextAttemptAt), Sql.Time(deliveredAt)).ConfigureAwait(false) == 1;

    public ValueTask<DeliveryRow?> GetDeliveryAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {DeliveryColumns} FROM webhook_deliveries WHERE id = $1", MapDelivery, ct, Sql.Uuid(id));

    public async ValueTask<IReadOnlyList<DeliveryRow>> ListDeliveriesAsync(Guid webhookId, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {DeliveryColumns} FROM webhook_deliveries WHERE webhook_id = $1 ORDER BY created_at DESC, id DESC LIMIT $2", MapDelivery, ct, Sql.Uuid(webhookId), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<bool> RequeueDeliveryAsync(Guid id, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("UPDATE webhook_deliveries SET state = 'pending', next_attempt_at = $2, lease_until = NULL WHERE id = $1 AND state <> 'sending'",
            ct, Sql.Uuid(id), Sql.Time(now)).ConfigureAwait(false) == 1;

    public async ValueTask<int> WithholdDeliveryDocumentsAsync(Guid webhookId, Guid? delivery, string? reader, CancellationToken ct) =>
        (int)await ExecuteAsync("""
            UPDATE webhook_deliveries
            SET payload = jsonb_set(jsonb_set(payload, '{data,document}', 'null'::jsonb), '{data,documentReason}', '"documentWithheld"'::jsonb), reader = NULL
            WHERE webhook_id = $1 AND (reader IS NULL OR reader IS DISTINCT FROM $3)
              AND CASE WHEN $2::uuid IS NULL THEN state IN ('pending', 'sending') ELSE id = $2 END
              AND jsonb_typeof(payload -> 'data' -> 'document') = 'object'
            """, ct, Sql.Uuid(webhookId), Sql.Uuid(delivery), Sql.Text(reader)).ConfigureAwait(false);

    public async ValueTask<bool> RecordWebhookOutcomeAsync(Guid id, bool success, int threshold, TimeSpan period, string reason, DateTimeOffset at, CancellationToken ct)
    {
        if (success)
        {
            await ExecuteAsync("UPDATE webhooks SET failures = 0, failing_since = NULL WHERE id = $1 AND (failures <> 0 OR failing_since IS NOT NULL)", ct, Sql.Uuid(id)).ConfigureAwait(false);
            return false;
        }
        await ExecuteAsync("UPDATE webhooks SET failures = failures + 1, failing_since = coalesce(failing_since, $2) WHERE id = $1", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
        return await ExecuteAsync(
            "UPDATE webhooks SET enabled = false, disabled_reason = $3, updated_at = $4 WHERE id = $1 AND enabled AND failures >= $2 AND failing_since <= $5",
            ct, Sql.Uuid(id), Sql.Int(threshold), Sql.Text(reason), Sql.Time(at), Sql.Time(at - period)).ConfigureAwait(false) == 1;
    }

    public async ValueTask NotifyAsync(string channel, CancellationToken ct) =>
        await ExecuteAsync("SELECT pg_notify($1, '')", ct, Sql.Text(channel)).ConfigureAwait(false);

    // Retention

    public async ValueTask<long> PruneDraftEventsAsync(DateTimeOffset before, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM events WHERE retention = 'draft' AND at < $1", ct, Sql.Time(before)).ConfigureAwait(false);

    public async ValueTask<long> PruneDeliveriesAsync(DateTimeOffset before, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM webhook_deliveries WHERE created_at < $1 AND state IN ('succeeded', 'dead')", ct, Sql.Time(before)).ConfigureAwait(false);

    public async ValueTask<long> PruneJobRunsAsync(DateTimeOffset before, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM job_runs WHERE created_at < $1 AND state IN ('succeeded', 'failed')", ct, Sql.Time(before)).ConfigureAwait(false);

    public async ValueTask<long> PruneExpiredRedirectsAsync(DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM routes WHERE kind IN ('redirect', 'prefixRedirect') AND expires_at IS NOT NULL AND expires_at < $1", ct, Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<string>> GetDataProtectionKeysAsync(CancellationToken ct) =>
        await ListAsync("SELECT xml FROM data_protection_keys ORDER BY created_at, name", r => r.GetString(0), ct).ConfigureAwait(false);

    public async ValueTask InsertDataProtectionKeyAsync(string name, string xml, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO data_protection_keys (name, xml, created_at) VALUES ($1, $2, $3) ON CONFLICT (name) DO NOTHING",
            ct, Sql.Text(name), Sql.Text(xml), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask AcquireDataProtectionLockAsync(CancellationToken ct) =>
        await LockAsync("pg_advisory_xact_lock(hashtext('aronia.dataProtection:' || current_schema()))", () => Fail.WriteBusy("the key ring"), ct).ConfigureAwait(false);

    // The environment

    private const string EnvironmentColumns = "environment_id, name, kind, created_at, adopted_at, adopted_by::text, adopted_from::text";

    private static EnvironmentRow MapEnvironment(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetTime(3))
    {
        AdoptedAt = r.GetTimeOrNull(4), AdoptedBy = r.IsDBNull(5) ? null : r.GetActor(5), AdoptedFrom = r.IsDBNull(6) ? null : r.GetObject(6),
    };

    public ValueTask<EnvironmentRow?> GetEnvironmentAsync(CancellationToken ct) =>
        SingleAsync($"SELECT {EnvironmentColumns} FROM environment WHERE id = 1", MapEnvironment, ct);

    public async ValueTask<EnvironmentRow> StampEnvironmentAsync(EnvironmentRow environment, CancellationToken ct)
    {
        await ExecuteAsync("INSERT INTO environment (id, environment_id, name, kind, created_at) VALUES (1, $1, $2, $3, $4) ON CONFLICT (id) DO NOTHING",
            ct, Sql.Uuid(environment.EnvironmentId), Sql.Text(environment.Name), Sql.Text(environment.Kind), Sql.Time(environment.CreatedAt)).ConfigureAwait(false);
        return (await GetEnvironmentAsync(ct).ConfigureAwait(false))!;
    }

    public ValueTask<EnvironmentRow?> LockEnvironmentAsync(CancellationToken ct) =>
        SingleAsync($"SELECT {EnvironmentColumns} FROM environment WHERE id = 1 FOR UPDATE", MapEnvironment, ct);

    public async ValueTask UpdateEnvironmentAsync(EnvironmentRow environment, CancellationToken ct) =>
        await ExecuteAsync("""
            UPDATE environment SET environment_id = $1, name = $2, kind = $3, adopted_at = $4, adopted_by = $5, adopted_from = $6 WHERE id = 1
            """, ct, Sql.Uuid(environment.EnvironmentId), Sql.Text(environment.Name), Sql.Text(environment.Kind), Sql.Time(environment.AdoptedAt),
            environment.AdoptedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null), Sql.NullableJsonb(environment.AdoptedFrom)).ConfigureAwait(false);

    public async ValueTask<(int Webhooks, int Deliveries, int Runs, int RecoveryRequests)> QuietRestoredOutboundAsync(string reason, IReadOnlyList<string> outboundConsumers,
        DateTimeOffset now, CancellationToken ct)
    {
        var webhooks = await ExecuteAsync("UPDATE webhooks SET enabled = false, disabled_reason = $1, updated_at = $2 WHERE source = 'api' AND enabled",
            ct, Sql.Text(reason), Sql.Time(now)).ConfigureAwait(false);
        var deliveries = await DropUnsentDeliveriesAsync(reason, ct).ConfigureAwait(false);
        await ExecuteAsync("""
            INSERT INTO consumers (name, tx_id, position, updated_at)
            SELECT c.name, coalesce(l.tx_id, '0'), coalesce(l.position, 0), $1
            FROM unnest($2::text[]) c(name) LEFT JOIN LATERAL (SELECT tx_id, position FROM events ORDER BY tx_id DESC, position DESC LIMIT 1) l ON true
            ON CONFLICT (name) DO UPDATE SET tx_id = excluded.tx_id, position = excluded.position, updated_at = excluded.updated_at
            """, ct, Sql.Time(now), Sql.TextArray(outboundConsumers)).ConfigureAwait(false);
        // Outbound handlers' failures were the source environment's: their cursors moved to the end, and a parked event
        // replayed here would act on another environment's events.
        await ExecuteAsync("DELETE FROM handler_failures WHERE 'handler:' || handler = ANY ($1::text[])", ct, Sql.TextArray(outboundConsumers)).ConfigureAwait(false);
        var runs = await ExecuteAsync("UPDATE job_runs SET state = 'failed', error = $1, finished_at = $2, lease_until = NULL WHERE state IN ('queued', 'running')",
            ct, Sql.Text(reason), Sql.Time(now)).ConfigureAwait(false);
        // Runs' input came with the copy and may hold another environment's data: it goes with the runs it was for.
        await ExecuteAsync("UPDATE job_runs SET input = NULL WHERE input IS NOT NULL", ct).ConfigureAwait(false);
        await ExecuteAsync("UPDATE runs SET input = '{}', checkpoint = '{}' WHERE state IN ('succeeded', 'failed', 'cancelled')", ct).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM run_plans WHERE run_id IN (SELECT id FROM runs WHERE state IN ('succeeded', 'failed', 'cancelled'))", ct).ConfigureAwait(false);
        var recoveries = await ExecuteAsync("DELETE FROM recovery_requests", ct).ConfigureAwait(false);
        return (webhooks, deliveries, runs, recoveries);
    }

    public async ValueTask<int> DropUnsentDeliveriesAsync(string reason, CancellationToken ct) =>
        await ExecuteAsync("UPDATE webhook_deliveries SET state = 'dead', last_error = $1, lease_until = NULL WHERE state IN ('pending', 'sending')",
            ct, Sql.Text(reason)).ConfigureAwait(false);

    // Environment sync

    // sync_entries and sync_pending_bases go with their source (ON DELETE CASCADE).
    public async ValueTask<int> ResetSyncStateAsync(CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM sync_sources", ct).ConfigureAwait(false);

    public async ValueTask LockSyncSourceAsync(string name, CancellationToken ct) =>
        await LockAsync("pg_advisory_xact_lock(hashtext('aronia.sync:' || current_schema() || ':' || $1))", () => Fail.WriteBusy("a sync from this source"), ct,
            Sql.Text(name)).ConfigureAwait(false);

    private const string SyncSourceColumns =
        "name, direction, source_id, source_name, source_kind, cursor, pending_changeset, caught_up, last_synced_at, last_published_at, updated_at";

    private static SyncSourceRow MapSyncSource(NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetUuid(2), r.GetText(3), r.GetText(4), r.GetText(5), r.GetUuid(6),
        r.GetBoolean(7), r.GetTimeOrNull(8), r.GetTimeOrNull(9), r.GetTime(10));

    public ValueTask<SyncSourceRow?> GetSyncSourceAsync(string name, CancellationToken ct) =>
        SingleAsync($"SELECT {SyncSourceColumns} FROM sync_sources WHERE name = $1", MapSyncSource, ct, Sql.Text(name));

    public async ValueTask<IReadOnlyList<SyncSourceRow>> ListSyncSourcesAsync(CancellationToken ct) =>
        await ListAsync($"SELECT {SyncSourceColumns} FROM sync_sources ORDER BY name", MapSyncSource, ct).ConfigureAwait(false);

    public async ValueTask UpsertSyncSourceAsync(SyncSourceRow s, CancellationToken ct) =>
        await ExecuteAsync($"""
            INSERT INTO sync_sources ({SyncSourceColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            ON CONFLICT (name) DO UPDATE SET direction = excluded.direction, source_id = excluded.source_id, source_name = excluded.source_name,
                source_kind = excluded.source_kind, cursor = excluded.cursor, pending_changeset = excluded.pending_changeset, caught_up = excluded.caught_up,
                last_synced_at = excluded.last_synced_at, last_published_at = excluded.last_published_at, updated_at = excluded.updated_at
            """, ct, Sql.Text(s.Name), Sql.Text(s.Direction), Sql.Uuid(s.SourceId), Sql.Text(s.SourceName), Sql.Text(s.SourceKind), Sql.Text(s.Cursor),
            Sql.Uuid(s.PendingChangeset), Sql.Bool(s.CaughtUp), Sql.Time(s.LastSyncedAt), Sql.Time(s.LastPublishedAt), Sql.Time(s.UpdatedAt)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncEntriesAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct) =>
        entries.Count == 0 ? new Dictionary<Guid, SyncBaseRow>()
            : (await ListAsync("SELECT entry_id, hash, state, synced_at FROM sync_entries WHERE source = $1 AND entry_id = ANY($2) AND hash <> ''",
                r => (r.GetGuid(0), new SyncBaseRow(r.GetString(1), r.GetText(2)) { SyncedAt = r.GetTime(3) }), ct,
                Sql.Text(source), Sql.UuidArray(entries)).ConfigureAwait(false)).ToDictionary(r => r.Item1, r => r.Item2);

    public async ValueTask UpsertSyncEntriesAsync(string source, IReadOnlyCollection<(Guid Entry, SyncBaseRow Base)> entries, DateTimeOffset at, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return;
        }
        await ExecuteAsync("""
            INSERT INTO sync_entries (source, entry_id, hash, state, synced_at) SELECT $1, e, h, s, $5 FROM unnest($2::uuid[], $3::text[], $4::text[]) AS t(e, h, s)
            ON CONFLICT (source, entry_id) DO UPDATE SET hash = excluded.hash, state = excluded.state, conflict = false, synced_at = excluded.synced_at
            WHERE sync_entries.synced_at <= excluded.synced_at
            """, ct, Sql.Text(source), Sql.UuidArray(entries.Select(e => e.Entry)), Sql.TextArray(entries.Select(e => e.Base.Hash)),
            Sql.NullableTextArray(entries.Select(e => e.Base.State)), Sql.Time(at)).ConfigureAwait(false);
    }

    public async ValueTask MarkSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, DateTimeOffset at, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return;
        }
        await ExecuteAsync("""
            INSERT INTO sync_entries (source, entry_id, hash, conflict, synced_at) SELECT $1, e, '', true, $3 FROM unnest($2::uuid[]) AS t(e)
            ON CONFLICT (source, entry_id) DO UPDATE SET conflict = true
            """, ct, Sql.Text(source), Sql.UuidArray(entries), Sql.Time(at)).ConfigureAwait(false);
    }

    public async ValueTask ClearSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct)
    {
        if (entries.Count > 0)
        {
            await ExecuteAsync("UPDATE sync_entries SET conflict = false WHERE source = $1 AND entry_id = ANY($2) AND conflict", ct, Sql.Text(source), Sql.UuidArray(entries))
                .ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<Guid>> GetSyncConflictsAsync(string source, int limit, CancellationToken ct) =>
        await ListAsync("SELECT entry_id FROM sync_entries WHERE source = $1 AND conflict ORDER BY entry_id LIMIT $2", r => r.GetGuid(0), ct, Sql.Text(source), Sql.Int(limit))
            .ConfigureAwait(false);

    public async ValueTask UpsertSyncPendingBasesAsync(string source, Guid changeset, IReadOnlyCollection<(Guid Entry, SyncBaseRow Base)> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return;
        }
        await ExecuteAsync("""
            INSERT INTO sync_pending_bases (source, changeset_id, entry_id, hash, state, content) SELECT $1, $2, e, h, s, c FROM unnest($3::uuid[], $4::text[], $5::text[], $6::text[]) AS t(e, h, s, c)
            ON CONFLICT (source, changeset_id, entry_id) DO UPDATE SET hash = excluded.hash, state = excluded.state, content = excluded.content
            """, ct, Sql.Text(source), Sql.Uuid(changeset), Sql.UuidArray(entries.Select(e => e.Entry)), Sql.TextArray(entries.Select(e => e.Base.Hash)),
            Sql.NullableTextArray(entries.Select(e => e.Base.State)), Sql.NullableTextArray(entries.Select(e => e.Base.Content))).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncPendingBasesAsync(string source, Guid changeset, CancellationToken ct) =>
        (await ListAsync("SELECT entry_id, hash, state, content FROM sync_pending_bases WHERE source = $1 AND changeset_id = $2",
            r => (r.GetGuid(0), new SyncBaseRow(r.GetString(1), r.GetText(2), r.GetText(3))), ct,
            Sql.Text(source), Sql.Uuid(changeset)).ConfigureAwait(false)).ToDictionary(r => r.Item1, r => r.Item2);

    public async ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncPendingBasesAsync(string source, Guid changeset, IReadOnlyCollection<Guid> entries, CancellationToken ct) =>
        entries.Count == 0 ? new Dictionary<Guid, SyncBaseRow>()
            : (await ListAsync("SELECT entry_id, hash, state, content FROM sync_pending_bases WHERE source = $1 AND changeset_id = $2 AND entry_id = ANY($3)",
                r => (r.GetGuid(0), new SyncBaseRow(r.GetString(1), r.GetText(2), r.GetText(3))), ct,
                Sql.Text(source), Sql.Uuid(changeset), Sql.UuidArray(entries)).ConfigureAwait(false)).ToDictionary(r => r.Item1, r => r.Item2);

    public async ValueTask DeleteSyncPendingBasesAsync(string source, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM sync_pending_bases WHERE source = $1", ct, Sql.Text(source)).ConfigureAwait(false);

    public async ValueTask DeleteSyncPendingBasesAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct)
    {
        if (entries.Count > 0)
        {
            await ExecuteAsync("DELETE FROM sync_pending_bases WHERE source = $1 AND entry_id = ANY($2)", ct, Sql.Text(source), Sql.UuidArray(entries)).ConfigureAwait(false);
        }
    }

    public async ValueTask ReplaceSyncStateTextAsync(string from, string to, CancellationToken ct)
    {
        await ExecuteAsync("UPDATE sync_entries SET state = replace(state, $1, $2) WHERE strpos(state, $1) > 0", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        await ExecuteAsync("UPDATE sync_pending_bases SET state = replace(state, $1, $2) WHERE strpos(state, $1) > 0", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
    }

    private static NpgsqlParameter Double(double? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Double };
}
