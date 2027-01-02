using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqlitePlatformStore(SqliteSession session) : SqliteStoreBase(session), IPlatformStore
{
    private const string BlobColumns = "sha256, size, media_type, storage_key, width, height, duration, metadata, created_at, created_by";

    private static BlobRow MapBlob(SqliteDataReader r) => new(
        r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5),
        r.IsDBNull(6) ? null : r.GetDouble(6), r.GetObject(7), r.GetTime(8), r.IsDBNull(9) ? null : r.GetActor(9));

    public ValueTask<BlobRow?> GetBlobAsync(string sha256, CancellationToken ct) =>
        SingleAsync($"SELECT {BlobColumns} FROM blobs WHERE sha256 = $1", MapBlob, ct, Sql.Text(sha256));

    public ValueTask<BlobRow?> GetBlobBySourceAsync(string sourceSha256, CancellationToken ct) =>
        SingleAsync($"SELECT {BlobColumns} FROM blobs WHERE metadata ->> 'sourceSha256' = $1 ORDER BY created_at LIMIT 1", MapBlob, ct, Sql.Text(sourceSha256));

    // The right to write first, as Postgres's FOR KEY SHARE: the collector can't delete them between this read and the write
    // that references them.
    public async ValueTask<IReadOnlyList<BlobRow>> GetBlobsAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct)
    {
        if (sha256s.Count == 0)
        {
            return [];
        }
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await ListAsync($"SELECT {BlobColumns} FROM blobs WHERE sha256 IN (SELECT value FROM json_each($1))", MapBlob, ct, Sql.TextArray(sha256s)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<BlobRow>> GetBlobsForReadAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct) =>
        sha256s.Count == 0 ? [] : await ListAsync($"SELECT {BlobColumns} FROM blobs WHERE sha256 IN (SELECT value FROM json_each($1))", MapBlob, ct, Sql.TextArray(sha256s)).ConfigureAwait(false);

    public async ValueTask<bool> InsertBlobAsync(BlobRow b, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO blobs (sha256, size, media_type, storage_key, width, height, duration, metadata, created_at, created_by) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) ON CONFLICT (sha256) DO NOTHING",
            ct, Sql.Text(b.Sha256), Sql.Long(b.Size), Sql.Text(b.MediaType), Sql.Text(b.StorageKey), Sql.Int(b.Width), Sql.Int(b.Height), Sql.Double(b.Duration),
            Sql.Jsonb(b.Metadata), Sql.Time(b.CreatedAt), b.CreatedBy is null ? Sql.NullableJsonb(null) : Sql.Actor(b.CreatedBy)).ConfigureAwait(false) == 1;

    // A blob is referenced when a value named "sha256" (or a text in a list of that name) anywhere in a version's or draft's
    // data, or a draft's conflict markers, is its hash. Few versions name a file, and versions_files lists those.
    private const string NamesFile = "instr(v.data, '\"sha256\"') > 0";
    private const string Hash = "t.type = 'text' AND (t.key = 'sha256' OR (typeof(t.key) = 'integer' AND t.path GLOB '*.sha256'))";

    // created_at is never after last_uploaded_at, and has the index.
    private const string Old = "created_at < $1 AND coalesce(last_uploaded_at, created_at) < $1";

    // One pass over what names a file, not one for each blob.
    internal const string Unreferenced = $"""
        WITH used (sha256) AS MATERIALIZED (
            SELECT t.atom FROM versions v, json_tree(v.data) t WHERE {NamesFile} AND {Hash}
            UNION SELECT t.atom FROM drafts d, json_tree(d.data) t WHERE {Hash}
            UNION SELECT t.atom FROM drafts d, json_tree(d.conflicts) t WHERE {Hash})
        SELECT {BlobColumns} FROM blobs WHERE {Old} AND sha256 NOT IN (SELECT sha256 FROM used) ORDER BY created_at LIMIT $2
        """;

    public async ValueTask<IReadOnlyList<BlobRow>> ListUnreferencedBlobsAsync(DateTimeOffset before, int limit, CancellationToken ct) =>
        await ListAsync(Unreferenced, MapBlob, ct, Sql.Time(before), Sql.Int(limit)).ConfigureAwait(false);

    // Referenced as DeleteUnreferencedBlobAsync decides it (the hash in the text), but only by the asset the sync recorded the
    // blob for: its versions and drafts, by the entry's index.
    private const string FallsThrough = """
        json_type(b.metadata, '$.fallthrough') = 'object' AND ($1 IS NULL OR b.metadata ->> '$.fallthrough.source' = $1)
        AND (EXISTS (SELECT 1 FROM versions v WHERE v.entry_id = b.metadata ->> '$.fallthrough.asset' AND instr(v.data, b.sha256) > 0)
             OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = b.metadata ->> '$.fallthrough.asset'
                        AND (instr(d.data, b.sha256) > 0 OR instr(coalesce(d.conflicts, ''), b.sha256) > 0)))
        """;

    public async ValueTask<IReadOnlyList<BlobRow>> ListFallthroughBlobsAsync(string? source, string after, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {BlobColumns} FROM blobs b WHERE {FallsThrough} AND b.sha256 > $2 ORDER BY b.sha256 LIMIT $3",
            MapBlob, ct, Sql.Text(source), Sql.Text(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<long> CountFallthroughBlobsAsync(CancellationToken ct) =>
        (await ListAsync($"SELECT count(*) FROM blobs b WHERE {FallsThrough}", r => r.GetInt64(0), ct, Sql.Text(null)).ConfigureAwait(false))[0];

    public async ValueTask<bool> ForgetFallthroughAsync(string sha256, string storageKey, CancellationToken ct) =>
        await ExecuteAsync("UPDATE blobs SET metadata = json_remove(metadata, '$.fallthrough') WHERE sha256 = $1 AND storage_key = $2 AND json_type(metadata, '$.fallthrough') = 'object'", ct,
            Sql.Text(sha256), Sql.Text(storageKey)).ConfigureAwait(false) == 1;

    public async ValueTask<bool> TouchBlobAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE blobs SET last_uploaded_at = $3 WHERE sha256 = $1 AND storage_key = $2", ct, Sql.Text(sha256), Sql.Text(storageKey), Sql.Time(at))
            .ConfigureAwait(false) == 1;

    // Asked again by the one writer: a write that references the blob has committed, or comes after and finds it gone. The
    // texts are searched before any is parsed, since nobody else writes meanwhile.
    public async ValueTask<bool> DeleteUnreferencedBlobAsync(string sha256, DateTimeOffset before, DateTimeOffset at, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        var transforms = await ListAsync("SELECT storage_key FROM transform_cache WHERE blob_sha256 = $1", r => r.GetString(0), ct, Sql.Text(sha256)).ConfigureAwait(false);
        var gone = await WriteListAsync($"""
            DELETE FROM blobs WHERE sha256 = $2 AND {Old}
                AND NOT EXISTS (SELECT 1 FROM versions v WHERE {NamesFile} AND instr(v.data, $2) > 0
                    AND EXISTS (SELECT 1 FROM json_tree(v.data) t WHERE t.atom = $2 AND {Hash}))
                AND NOT EXISTS (SELECT 1 FROM drafts d WHERE instr(d.data, $2) > 0 AND EXISTS (SELECT 1 FROM json_tree(d.data) t WHERE t.atom = $2 AND {Hash}))
                AND NOT EXISTS (SELECT 1 FROM drafts d WHERE instr(d.conflicts, $2) > 0 AND EXISTS (SELECT 1 FROM json_tree(d.conflicts) t WHERE t.atom = $2 AND {Hash}))
            RETURNING storage_key, json_type(metadata, '$.fallthrough') IS NOT NULL
            """, r => (Key: r.GetString(0), FallsThrough: r.GetBoolean(1)), ct, Sql.Time(before), Sql.Text(sha256)).ConfigureAwait(false);
        if (gone.Count == 0)
        {
            return false;
        }
        foreach (var (key, fallsThrough) in gone)
        {
            await (fallsThrough ? AddPendingRemovedFileAsync(sha256, key, at, ct) : AddRemovedFileAsync(sha256, key, at, ct)).ConfigureAwait(false);
        }
        foreach (var key in transforms)
        {
            await AddRemovedFileAsync(sha256, key, at, ct).ConfigureAwait(false);
        }
        return true;
    }

    public async ValueTask AddRemovedFileAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO removed_files (storage_key, blob_sha256, removed_at, pending) VALUES ($1, $2, $3, 0) ON CONFLICT (storage_key) DO NOTHING",
            ct, Sql.Text(storageKey), Sql.Text(sha256), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask AddPendingRemovedFileAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO removed_files (storage_key, blob_sha256, removed_at, pending) VALUES ($1, $2, $3, 1) ON CONFLICT (storage_key) DO NOTHING",
            ct, Sql.Text(storageKey), Sql.Text(sha256), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<string>> ListRemovedFilesAsync(string after, int limit, DateTimeOffset pendingBefore, CancellationToken ct)
    {
        await ExecuteAsync("""
            DELETE FROM removed_files
            WHERE EXISTS (SELECT 1 FROM blobs b WHERE b.sha256 = removed_files.blob_sha256 AND b.storage_key = removed_files.storage_key)
               OR EXISTS (SELECT 1 FROM transform_cache t WHERE t.blob_sha256 = removed_files.blob_sha256 AND t.storage_key = removed_files.storage_key)
            """, ct).ConfigureAwait(false);
        return await ListAsync("SELECT storage_key FROM removed_files WHERE storage_key > $1 AND (pending = 0 OR removed_at < $3) ORDER BY storage_key LIMIT $2",
            r => r.GetString(0), ct, Sql.Text(after), Sql.Int(limit), Sql.Time(pendingBefore)).ConfigureAwait(false);
    }

    public async ValueTask<bool> ReplaceBlobFileAsync(string sha256, string oldStorageKey, string storageKey, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE blobs SET storage_key = $3, last_uploaded_at = $4 WHERE sha256 = $1 AND storage_key = $2", ct,
            Sql.Text(sha256), Sql.Text(oldStorageKey), Sql.Text(storageKey), Sql.Time(at)).ConfigureAwait(false) == 1;

    public async ValueTask ForgetRemovedFilesAsync(IReadOnlyCollection<string> storageKeys, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM removed_files WHERE storage_key IN (SELECT value FROM json_each($1))", ct, Sql.TextArray(storageKeys)).ConfigureAwait(false);

    private const string TransformColumns = "blob_sha256, params_hash, params, storage_key, media_type, size, created_at, last_used_at, pregenerated";

    private static TransformRow MapTransform(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetTime(6), r.GetTime(7)) { Pregenerated = r.GetBoolean(8) };

    public ValueTask<TransformRow?> GetTransformAsync(string sha256, string paramsHash, CancellationToken ct) =>
        SingleAsync($"SELECT {TransformColumns} FROM transform_cache WHERE blob_sha256 = $1 AND params_hash = $2", MapTransform, ct, Sql.Text(sha256), Sql.Text(paramsHash));

    public async ValueTask<string?> InsertTransformAsync(TransformRow t, CancellationToken ct) =>
        (await WriteListAsync(
            """
            INSERT INTO transform_cache (blob_sha256, params_hash, params, storage_key, media_type, size, created_at, last_used_at, pregenerated)
            SELECT sha256, $2, $3, $4, $5, $6, $7, $8, $9 FROM blobs WHERE sha256 = $1
            ON CONFLICT (blob_sha256, params_hash) DO UPDATE SET pregenerated = transform_cache.pregenerated OR excluded.pregenerated
            RETURNING storage_key
            """,
            r => r.GetString(0), ct, Sql.Text(t.BlobSha256), Sql.Text(t.ParamsHash), Sql.Text(t.Params), Sql.Text(t.StorageKey), Sql.Text(t.MediaType), Sql.Long(t.Size),
            Sql.Time(t.CreatedAt), Sql.Time(t.LastUsedAt), Sql.Bool(t.Pregenerated)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask<bool> ReplaceTransformFileAsync(string sha256, string paramsHash, string missing, string storageKey, CancellationToken ct) =>
        await ExecuteAsync("UPDATE transform_cache SET storage_key = $4 WHERE blob_sha256 = $1 AND params_hash = $2 AND storage_key = $3",
            ct, Sql.Text(sha256), Sql.Text(paramsHash), Sql.Text(missing), Sql.Text(storageKey)).ConfigureAwait(false) == 1;

    public async ValueTask TouchTransformAsync(string sha256, string paramsHash, DateTimeOffset at, DateTimeOffset olderThan, CancellationToken ct) =>
        await ExecuteIfFreeAsync("UPDATE transform_cache SET last_used_at = $3 WHERE blob_sha256 = $1 AND params_hash = $2 AND last_used_at < $4",
            ct, Sql.Text(sha256), Sql.Text(paramsHash), Sql.Time(at), Sql.Time(olderThan)).ConfigureAwait(false);

    public async ValueTask<int> DeleteTransformsUnusedSinceAsync(DateTimeOffset before, int limit, DateTimeOffset at, CancellationToken ct)
    {
        var gone = await WriteListAsync("""
            DELETE FROM transform_cache WHERE (blob_sha256, params_hash) IN (
                SELECT blob_sha256, params_hash FROM transform_cache WHERE last_used_at < $1 AND NOT pregenerated ORDER BY last_used_at LIMIT $2)
            RETURNING blob_sha256, storage_key
            """, r => (Sha256: r.GetString(0), StorageKey: r.GetString(1)), ct, Sql.Time(before), Sql.Int(limit)).ConfigureAwait(false);
        foreach (var file in gone)
        {
            await AddRemovedFileAsync(file.Sha256, file.StorageKey, at, ct).ConfigureAwait(false);
        }
        return gone.Count;
    }

    private static SqliteParameter Renders(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders) =>
        Sql.Jsonb(new JsonArray([.. renders.Select(r => new JsonArray(r.Sha256, r.ParamsHash))]));

    public async ValueTask MarkTransformsPregeneratedAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct) =>
        await ExecuteAsync("""
            UPDATE transform_cache SET pregenerated = true
            WHERE (blob_sha256, params_hash) IN (SELECT value ->> 0, value ->> 1 FROM json_each($1)) AND NOT pregenerated
            """, ct, Renders(renders)).ConfigureAwait(false);

    public async ValueTask<IReadOnlySet<string>> GetCachedTransformsAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct) =>
        (await ListAsync("""
            SELECT c.blob_sha256 || '/' || c.params_hash FROM json_each($1) r
            CROSS JOIN transform_cache c ON c.blob_sha256 = r.value ->> 0 AND c.params_hash = r.value ->> 1
            """, r => r.GetString(0), ct, Renders(renders)).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);

    private const string QueueColumns = "blob_sha256, params_hash, params, request, queued_at, attempts, preset";

    private static QueuedTransformRow MapQueued(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetObject(3), r.GetTime(4), r.GetInt32(5)) { Preset = r.GetBoolean(6) };

    public async ValueTask<bool> EnqueueTransformAsync(QueuedTransformRow t, int max, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO transform_queue (blob_sha256, params_hash, params, request, queued_at, preset)
            SELECT $1, $2, $3, $4, $5, $7 WHERE (SELECT count(*) FROM transform_queue) < $6
            ON CONFLICT (blob_sha256, params_hash) DO UPDATE SET preset = false WHERE transform_queue.preset AND NOT excluded.preset
            """, ct, Sql.Text(t.BlobSha256), Sql.Text(t.ParamsHash), Sql.Text(t.Params), Sql.Jsonb(t.Request), Sql.Time(t.QueuedAt), Sql.Int(max), Sql.Bool(t.Preset))
            .ConfigureAwait(false) == 1;

    internal const string Queued = $"SELECT {QueueColumns} FROM transform_queue ORDER BY preset, queued_at, blob_sha256, params_hash LIMIT $1";

    // Only read: on Postgres the rows are locked until the claim commits, which is before any of them renders, so what keeps
    // two workers from rendering the same is the job's lease on both.
    public async ValueTask<IReadOnlyList<QueuedTransformRow>> ClaimQueuedTransformsAsync(int limit, CancellationToken ct) =>
        await ListAsync(Queued, MapQueued, ct, Sql.Int(limit)).ConfigureAwait(false);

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
            SELECT entry_id, head -> 'fields' -> 'blob' FROM published_documents
            WHERE entry_id > coalesce($1, '') AND head -> 'fields' -> 'blob' ->> 'mediaType' GLOB 'image/*'
            GROUP BY entry_id ORDER BY entry_id LIMIT $2
            """, r => new PublishedImageRow(r.GetGuid(0), r.GetObject(1)), ct, Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    // Jobs

    public async ValueTask<IReadOnlyDictionary<string, DateTimeOffset?>> GetJobSchedulesAsync(CancellationToken ct) =>
        (await ListAsync("SELECT name, next_run_at FROM jobs", r => (r.GetString(0), r.GetTimeOrNull(1)), ct).ConfigureAwait(false))
            .ToDictionary(r => r.Item1, r => r.Item2, StringComparer.Ordinal);

    public async ValueTask EnsureJobAsync(string name, DateTimeOffset? firstRun, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO jobs (name, next_run_at, updated_at) VALUES ($1, $2, $3) ON CONFLICT (name) DO NOTHING",
            ct, Sql.Text(name), Sql.Time(firstRun), Sql.Time(now)).ConfigureAwait(false);

    public ValueTask<JsonObject?> GetJobStateAsync(string name, CancellationToken ct) =>
        SingleAsync("SELECT state FROM jobs WHERE name = $1 AND json_type(state) = 'object'", r => r.GetObject(0), ct, Sql.Text(name));

    public async ValueTask SetJobStateAsync(string name, JsonObject? state, DateTimeOffset now, CancellationToken ct) =>
        // Only a job the scheduler registered keeps state (a row made here would have no schedule).
        await ExecuteAsync("UPDATE jobs SET state = $3, updated_at = $2 WHERE name = $1", ct, Sql.Text(name), Sql.Time(now), Sql.NullableJsonb(state)).ConfigureAwait(false);

    // The + keeps the planner to the few queued runs, where the job's index has every run it ever had.
    public async ValueTask<bool> TakeScheduledSlotAsync(string name, DateTimeOffset now, DateTimeOffset? next, CancellationToken ct) =>
        (await WriteListAsync("""
            UPDATE jobs SET next_run_at = $3, updated_at = $2
            WHERE name = $1 AND next_run_at <= $2
            RETURNING NOT EXISTS (SELECT 1 FROM job_runs WHERE +job = $1 AND state = 'queued' AND trigger = 'schedule' AND attempts = 0)
            """, r => r.GetBoolean(0), ct, Sql.Text(name), Sql.Time(now), Sql.Time(next)).ConfigureAwait(false)).FirstOrDefault();

    private const string RunColumns =
        "id, job, concurrency_key, trigger, state, actor, attempts, not_before, lease_until, started_at, heartbeat_at, finished_at, result, error, created_at, input, key";

    private static JobRunRow MapRun(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetActor(5), r.GetInt32(6), r.GetTime(7),
        r.GetTimeOrNull(8), r.GetTimeOrNull(9), r.GetTimeOrNull(10), r.GetTimeOrNull(11), r.IsDBNull(12) ? null : StoredJson.Parse(r.GetString(12)), r.GetText(13), r.GetTime(14))
    {
        Input = r.IsDBNull(15) ? null : StoredJson.Parse(r.GetString(15)),
        Key = r.GetText(16),
    };

    private static SqliteParameter[] RunParameters(JobRunRow run) =>
    [
        Sql.Uuid(run.Id), Sql.Text(run.Job), Sql.Text(run.ConcurrencyKey), Sql.Text(run.Trigger), Sql.Text(run.State),
        run.Actor is null ? Sql.NullableJsonb(null) : Sql.Actor(run.Actor), Sql.Int(run.Attempts), Sql.Time(run.NotBefore), Sql.Time(run.CreatedAt),
        Sql.NullableJsonb(run.Input), Sql.Text(run.Key),
    ];

    private const string InsertRun = "INSERT INTO job_runs (id, job, concurrency_key, trigger, state, actor, attempts, not_before, created_at, input, key)";

    public async ValueTask InsertJobRunAsync(JobRunRow run, CancellationToken ct)
    {
        await ExecuteAsync($"{InsertRun} VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)", ct, RunParameters(run)).ConfigureAwait(false);
        Session.Signal(WakeChannels.Jobs);
    }

    public async ValueTask<(JobRunRow Run, bool Existing)> InsertKeyedJobRunAsync(JobRunRow run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run.Key);
        var inserted = await ExecuteAsync($"""
            {InsertRun} VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            ON CONFLICT (job, key) WHERE state = 'queued' AND attempts = 0 AND key IS NOT NULL DO NOTHING
            """, ct, RunParameters(run)).ConfigureAwait(false);
        // The session is the writer now, so the run it met still waits.
        return inserted == 1 ? (run, false)
            : ((await SingleAsync($"SELECT {RunColumns} FROM job_runs WHERE job = $1 AND key = $2 AND state = 'queued' AND attempts = 0",
                MapRun, ct, Sql.Text(run.Job), Sql.Text(run.Key)).ConfigureAwait(false))!, true);
    }

    // The + keeps the planner to the few queued runs, where the job's index has every run it ever had.
    public async ValueTask<bool> InsertJobRunUnlessQueuedAsync(JobRunRow run, CancellationToken ct) =>
        await ExecuteAsync($"""
            {InsertRun}
            SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11
            WHERE NOT EXISTS (SELECT 1 FROM job_runs WHERE +job = $2 AND state = 'queued')
            """, ct, RunParameters(run)).ConfigureAwait(false) == 1;

    // Two reads and not one OR, so that each has its own index: a worker asks this all the time.
    internal const string Claimable = """
        SELECT r.id FROM (
            SELECT id, job, concurrency_key, not_before FROM job_runs WHERE state = 'queued' AND not_before <= $1
            UNION ALL SELECT id, job, concurrency_key, not_before FROM job_runs WHERE state = 'running' AND lease_until < $1) r
        WHERE NOT EXISTS (SELECT 1 FROM job_runs o WHERE o.concurrency_key = r.concurrency_key AND o.id <> r.id AND o.state = 'running' AND o.lease_until >= $1)
        ORDER BY r.not_before, r.id LIMIT 1
        """;

    /// <summary><see cref="Claimable"/> narrowed to these job names when given.</summary>
    private static string ClaimableFor(IReadOnlyCollection<string>? jobs, string jobsParameter) => jobs is null ? Claimable
        : Claimable.Replace("ORDER BY r.not_before", $"AND r.job IN (SELECT value FROM json_each({jobsParameter})) ORDER BY r.not_before", StringComparison.Ordinal);

    private static SqliteParameter[] Parameters(IReadOnlyCollection<string>? jobs, params SqliteParameter[] basics) =>
        jobs is null ? basics : [.. basics, Sql.TextArray(jobs)];

    public async ValueTask<bool> HasRunnableJobRunAsync(TimeProvider clock, CancellationToken ct, IReadOnlyCollection<string>? jobs = null) =>
        (await ListAsync(ClaimableFor(jobs, "$2"), r => r.GetGuid(0), ct, Parameters(jobs, Sql.Time(clock.GetUtcNow()))).ConfigureAwait(false)).Count > 0;

    public async ValueTask<JobRunRow?> ClaimJobRunAsync(TimeProvider clock, TimeSpan lease, CancellationToken ct, IReadOnlyCollection<string>? jobs = null)
    {
        var asked = clock.GetUtcNow();
        if ((await ListAsync(ClaimableFor(jobs, "$2"), r => r.GetGuid(0), ct, Parameters(jobs, Sql.Time(asked))).ConfigureAwait(false)).Count == 0)
        {
            return null;
        }
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        return (await WriteListAsync($"""
            UPDATE job_runs SET state = 'running', attempts = attempts + 1, lease_until = $2, started_at = coalesce(started_at, $3), heartbeat_at = $3
            WHERE id = ({ClaimableFor(jobs, "$4")})
            RETURNING {RunColumns}
            """, MapRun, ct, Parameters(jobs, Sql.Time(asked), Sql.Time(now + lease), Sql.Time(now))).ConfigureAwait(false)).FirstOrDefault();
    }

    public async ValueTask<bool> HeartbeatJobRunAsync(Guid id, int attempts, TimeProvider clock, TimeSpan lease, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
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
        await ListAsync($"SELECT {RunColumns} FROM job_runs WHERE {(job is null ? "$1 IS NULL" : "job = $1")} ORDER BY created_at DESC, id DESC LIMIT $2",
            MapRun, ct, Sql.Text(job), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<string, JobRunRow>> GetLatestJobRunsAsync(CancellationToken ct) =>
        (await ListAsync($"""
            SELECT {RunColumns} FROM job_runs WHERE id IN (
                SELECT (SELECT r.id FROM job_runs r WHERE r.job = j.job ORDER BY r.created_at DESC, r.id DESC LIMIT 1) FROM (SELECT DISTINCT job FROM job_runs) j)
            """, MapRun, ct).ConfigureAwait(false)).ToDictionary(r => r.Job, StringComparer.Ordinal);

    // Webhooks

    private const string WebhookColumns =
        "id, name, kind, source, url, events, sites, types, locales, headers, secret, enabled, failures, disabled_reason, created_at, created_by, updated_at, " +
        "include, \"where\", \"select\", reader, document_warning, document_warning_at, failing_since, visibility";

    private static WebhookRow MapWebhook(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTexts(5), r.GetTexts(6),
        r.GetTexts(7), r.GetTexts(8), r.GetObject(9), r.GetString(10), r.GetBoolean(11), r.GetInt32(12), r.GetText(13),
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
        var current = (await ListAsync("SELECT id, document_warning FROM webhooks", r => (r.GetGuid(0), r.GetText(1)), ct).ConfigureAwait(false)).ToDictionary(r => r.Item1, r => r.Item2);
        foreach (var (id, warning) in warnings)
        {
            // Only a change is written: a webhook whose documents keep being read (or withheld) doesn't wait for the right to write.
            if (current.TryGetValue(id, out var was) && was != warning)
            {
                await ExecuteAsync("""
                    UPDATE webhooks SET document_warning = $2, document_warning_at = CASE WHEN $2 IS NULL THEN NULL ELSE $3 END
                    WHERE id = $1 AND document_warning IS NOT $2
                    """, ct, Sql.Uuid(id), Sql.Text(warning), Sql.Time(at)).ConfigureAwait(false);
            }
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
        "id, webhook_id, message_id, event_id, type, payload, state, attempts, next_attempt_at, lease_until, last_status, last_response, last_error, created_at, delivered_at, reader";

    private static DeliveryRow MapDelivery(SqliteDataReader r) => new(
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

    // A delivery being sent was due before its lease began, so one bound on next_attempt_at holds for both.
    internal const string Due = """
        SELECT d.id FROM webhook_deliveries d JOIN webhooks w ON w.id = d.webhook_id
        WHERE d.state IN ('pending', 'sending') AND d.next_attempt_at <= $1 AND (d.state = 'pending' OR d.lease_until < $1) AND w.enabled
        ORDER BY d.next_attempt_at, d.id
        """;

    public async ValueTask<IReadOnlyList<DeliveryRow>> ClaimDeliveriesAsync(DateTimeOffset now, DateTimeOffset leaseUntil, int limit, long size, CancellationToken ct)
    {
        if ((await ListAsync(Due + " LIMIT 1", r => r.GetGuid(0), ct, Sql.Time(now)).ConfigureAwait(false)).Count == 0)
        {
            return [];
        }
        return await WriteListAsync($"""
            WITH due AS ({Due} LIMIT $3),
            sized AS (
                SELECT id, octet_length(payload) AS size, sum(octet_length(payload)) OVER (ORDER BY next_attempt_at, id) AS total
                FROM webhook_deliveries WHERE id IN (SELECT id FROM due))
            UPDATE webhook_deliveries SET state = 'sending', attempts = attempts + 1, lease_until = $2
            WHERE id IN (SELECT id FROM sized WHERE total <= $4 OR total = size)
            RETURNING {DeliveryColumns}
            """, MapDelivery, ct, Sql.Time(now), Sql.Time(leaseUntil), Sql.Int(limit), Sql.Long(size)).ConfigureAwait(false);
    }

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

    public async ValueTask<int> WithholdDeliveryDocumentsAsync(Guid webhookId, Guid? delivery, string? reader, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        // The + keeps the planner from reading all the webhook has sent to find what it hasn't.
        var held = await ListAsync($"""
            SELECT id, payload FROM webhook_deliveries
            WHERE +webhook_id = $1 AND (reader IS NULL OR reader IS NOT $2) AND {(delivery is null ? "state IN ('pending', 'sending')" : "id = $3")}
              AND json_type(payload, '$.data.document') = 'object'
            """, r => (Id: r.GetGuid(0), Payload: r.GetObject(1)), ct,
            delivery is null ? [Sql.Uuid(webhookId), Sql.Text(reader)] : [Sql.Uuid(webhookId), Sql.Text(reader), Sql.Uuid(delivery)]).ConfigureAwait(false);
        foreach (var (id, payload) in held)
        {
            // Written whole: json_set would add the reason last, where jsonb has an order of its own.
            var data = payload["data"]!.AsObject();
            (data["document"], data["documentReason"]) = (null, "documentWithheld");
            await ExecuteAsync("UPDATE webhook_deliveries SET payload = $2, reader = NULL WHERE id = $1", ct, Sql.Uuid(id), Sql.Jsonb(payload)).ConfigureAwait(false);
        }
        return held.Count;
    }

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

    // Retention

    // The log is read before the session is the writer (no index knows a draft event's age, and the log is the longest table).
    public async ValueTask<long> PruneDraftEventsAsync(DateTimeOffset before, CancellationToken ct)
    {
        var old = await ListAsync("SELECT position FROM events WHERE retention = 'draft' AND at < $1", r => r.GetInt64(0), ct, Sql.Time(before)).ConfigureAwait(false);
        return old.Count == 0 ? 0
            : await ExecuteAsync("DELETE FROM events WHERE position IN (SELECT value FROM json_each($1))", ct, Sql.Jsonb(new JsonArray([.. old.Select(p => (JsonNode)p)]))).ConfigureAwait(false);
    }

    public async ValueTask<long> PruneDeliveriesAsync(DateTimeOffset before, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM webhook_deliveries WHERE created_at < $1 AND state IN ('succeeded', 'dead')", ct, Sql.Time(before)).ConfigureAwait(false);

    public async ValueTask<long> PruneJobRunsAsync(DateTimeOffset before, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM job_runs WHERE created_at < $1 AND state IN ('succeeded', 'failed')", ct, Sql.Time(before)).ConfigureAwait(false);

    // One statement for each kind: each has an index of its own.
    public async ValueTask<long> PruneExpiredRedirectsAsync(DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM routes WHERE kind = 'redirect' AND expires_at < $1", ct, Sql.Time(now)).ConfigureAwait(false)
        + await ExecuteAsync("DELETE FROM routes WHERE kind = 'prefixRedirect' AND expires_at < $1", ct, Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<string>> GetDataProtectionKeysAsync(CancellationToken ct) =>
        await ListAsync("SELECT xml FROM data_protection_keys ORDER BY created_at, name", r => r.GetString(0), ct).ConfigureAwait(false);

    public async ValueTask InsertDataProtectionKeyAsync(string name, string xml, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO data_protection_keys (name, xml, created_at) VALUES ($1, $2, $3) ON CONFLICT (name) DO NOTHING",
            ct, Sql.Text(name), Sql.Text(xml), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask AcquireDataProtectionLockAsync(CancellationToken ct) =>
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);

    private const string EnvironmentColumns = "environment_id, name, kind, created_at, adopted_at, adopted_by, adopted_from";

    private static EnvironmentRow MapEnvironment(SqliteDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetTime(3))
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

    public async ValueTask<EnvironmentRow?> LockEnvironmentAsync(CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await GetEnvironmentAsync(ct).ConfigureAwait(false);
    }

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
            SELECT c.value, coalesce((SELECT max(tx_id) FROM events), 0), coalesce((SELECT position FROM events ORDER BY tx_id DESC, position DESC LIMIT 1), 0), $1
            FROM json_each($2) c WHERE true
            ON CONFLICT (name) DO UPDATE SET tx_id = excluded.tx_id, position = excluded.position, updated_at = excluded.updated_at
            """, ct, Sql.Time(now), Sql.TextArray(outboundConsumers)).ConfigureAwait(false);
        // Outbound handlers' failures were the source environment's: their cursors moved to the end, and a parked event
        // replayed here would act on another environment's events.
        await ExecuteAsync("DELETE FROM handler_failures WHERE 'handler:' || handler IN (SELECT value FROM json_each($1))", ct, Sql.TextArray(outboundConsumers)).ConfigureAwait(false);
        var runs = await ExecuteAsync("UPDATE job_runs SET state = 'failed', error = $1, finished_at = $2, lease_until = NULL WHERE state IN ('queued', 'running')",
            ct, Sql.Text(reason), Sql.Time(now)).ConfigureAwait(false);
        // Runs' input came with the copy and may hold another environment's data: it goes with the runs it was for.
        await ExecuteAsync("UPDATE job_runs SET input = NULL WHERE input IS NOT NULL", ct).ConfigureAwait(false);
        await ExecuteAsync("UPDATE runs SET input = '{}', checkpoint = '{}' WHERE state IN ('succeeded', 'failed', 'cancelled')", ct).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM run_plans WHERE run_id IN (SELECT id FROM runs WHERE state IN ('succeeded', 'failed', 'cancelled'))", ct).ConfigureAwait(false);
        var recoveries = await ExecuteAsync("DELETE FROM recovery_requests", ct).ConfigureAwait(false);
        return (webhooks, deliveries, runs, recoveries);
    }

    public ValueTask NotifyAsync(string channel, CancellationToken ct)
    {
        Session.Signal(channel);
        return ValueTask.CompletedTask;
    }

    // One writer at a time: events commit in the order of their positions, so the newest one says what a read could see. A refusal changed nothing.
    public async ValueTask<StackEvents> GetStackEventsAsync(IReadOnlyCollection<Guid> changesets, string? since, CancellationToken ct)
    {
        long? seen = since is null ? null
            : long.TryParse(since, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var at) ? at
            : throw StackEvents.BadCursor();
        var position = (await ListAsync("SELECT position FROM events WHERE (changeset_id IS NULL OR changeset_id IN (SELECT value FROM json_each($1))) AND type <> 'operation.refused' AND type NOT LIKE 'comment.%' ORDER BY position DESC LIMIT 1",
            r => r.GetInt64(0), ct, Sql.UuidArray(changesets)).ConfigureAwait(false)).FirstOrDefault();
        var cursor = position.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new StackEvents(position, cursor, position > seen, cursor);
    }

    private const string SyncSourceColumns =
        "name, direction, source_id, source_name, source_kind, cursor, pending_changeset, caught_up, last_synced_at, last_published_at, updated_at";

    private static SyncSourceRow MapSyncSource(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetUuid(2), r.GetText(3), r.GetText(4), r.GetText(5), r.GetUuid(6),
        r.GetBoolean(7), r.GetTimeOrNull(8), r.GetTimeOrNull(9), r.GetTime(10));

    // A pull holds this while it reads its source over HTTP: a claim in the process, not the right to write.
    public ValueTask LockSyncSourceAsync(string name, CancellationToken ct) => Session.ClaimAsync("sync:" + name, ct);

    public ValueTask<SyncSourceRow?> GetSyncSourceAsync(string name, CancellationToken ct) =>
        SingleAsync($"SELECT {SyncSourceColumns} FROM sync_sources WHERE name = $1", MapSyncSource, ct, Sql.Text(name));

    public async ValueTask<IReadOnlyList<SyncSourceRow>> ListSyncSourcesAsync(CancellationToken ct) =>
        await ListAsync($"SELECT {SyncSourceColumns} FROM sync_sources ORDER BY name", MapSyncSource, ct).ConfigureAwait(false);

    // sync_entries and sync_pending_bases go with their source (ON DELETE CASCADE).
    public async ValueTask<int> ResetSyncStateAsync(CancellationToken ct) => await ExecuteAsync("DELETE FROM sync_sources", ct).ConfigureAwait(false);

    public async ValueTask UpsertSyncSourceAsync(SyncSourceRow s, CancellationToken ct) =>
        await WriteAsync($"""
            INSERT INTO sync_sources ({SyncSourceColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            ON CONFLICT (name) DO UPDATE SET direction = excluded.direction, source_id = excluded.source_id, source_name = excluded.source_name,
                source_kind = excluded.source_kind, cursor = excluded.cursor, pending_changeset = excluded.pending_changeset, caught_up = excluded.caught_up,
                last_synced_at = excluded.last_synced_at, last_published_at = excluded.last_published_at, updated_at = excluded.updated_at
            """, ct, Sql.Text(s.Name), Sql.Text(s.Direction), Sql.Uuid(s.SourceId), Sql.Text(s.SourceName), Sql.Text(s.SourceKind), Sql.Text(s.Cursor),
            Sql.Uuid(s.PendingChangeset), Sql.Bool(s.CaughtUp), Sql.Time(s.LastSyncedAt), Sql.Time(s.LastPublishedAt), Sql.Time(s.UpdatedAt)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncEntriesAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct) =>
        entries.Count == 0 ? new Dictionary<Guid, SyncBaseRow>()
            : (await ListAsync("SELECT entry_id, hash, state, synced_at FROM sync_entries WHERE source = $1 AND entry_id IN (SELECT value FROM json_each($2)) AND hash <> ''",
                r => (r.GetGuid(0), new SyncBaseRow(r.GetString(1), r.GetText(2)) { SyncedAt = r.GetTime(3) }), ct, Sql.Text(source), Sql.UuidArray(entries)).ConfigureAwait(false))
            .ToDictionary(r => r.Item1, r => r.Item2);

    public async ValueTask UpsertSyncEntriesAsync(string source, IReadOnlyCollection<(Guid Entry, SyncBaseRow Base)> entries, DateTimeOffset at, CancellationToken ct)
    {
        foreach (var (entry, entryBase) in entries)
        {
            await WriteAsync("""
                INSERT INTO sync_entries (source, entry_id, hash, state, synced_at) VALUES ($1, $2, $3, $4, $5)
                ON CONFLICT (source, entry_id) DO UPDATE SET hash = excluded.hash, state = excluded.state, conflict = false, synced_at = excluded.synced_at
                WHERE excluded.synced_at >= sync_entries.synced_at
                """, ct, Sql.Text(source), Sql.Uuid(entry), Sql.Text(entryBase.Hash), Sql.Text(entryBase.State), Sql.Time(at)).ConfigureAwait(false);
        }
    }

    public async ValueTask MarkSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, DateTimeOffset at, CancellationToken ct)
    {
        foreach (var entry in entries)
        {
            await WriteAsync("""
                INSERT INTO sync_entries (source, entry_id, hash, conflict, synced_at) VALUES ($1, $2, '', true, $3)
                ON CONFLICT (source, entry_id) DO UPDATE SET conflict = true
                """, ct, Sql.Text(source), Sql.Uuid(entry), Sql.Time(at)).ConfigureAwait(false);
        }
    }

    public async ValueTask ClearSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct)
    {
        if (entries.Count > 0)
        {
            await WriteAsync("UPDATE sync_entries SET conflict = false WHERE source = $1 AND entry_id IN (SELECT value FROM json_each($2)) AND conflict", ct,
                Sql.Text(source), Sql.UuidArray(entries)).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<Guid>> GetSyncConflictsAsync(string source, int limit, CancellationToken ct) =>
        await ListAsync("SELECT entry_id FROM sync_entries WHERE source = $1 AND conflict ORDER BY entry_id LIMIT $2", r => r.GetGuid(0), ct, Sql.Text(source), Sql.Int(limit))
            .ConfigureAwait(false);

    public async ValueTask UpsertSyncPendingBasesAsync(string source, Guid changeset, IReadOnlyCollection<(Guid Entry, SyncBaseRow Base)> entries, CancellationToken ct)
    {
        foreach (var (entry, entryBase) in entries)
        {
            await WriteAsync("""
                INSERT INTO sync_pending_bases (source, changeset_id, entry_id, hash, state, content) VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (source, changeset_id, entry_id) DO UPDATE SET hash = excluded.hash, state = excluded.state, content = excluded.content
                """, ct, Sql.Text(source), Sql.Uuid(changeset), Sql.Uuid(entry), Sql.Text(entryBase.Hash), Sql.Text(entryBase.State), Sql.Text(entryBase.Content)).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncPendingBasesAsync(string source, Guid changeset, CancellationToken ct) =>
        (await ListAsync("SELECT entry_id, hash, state, content FROM sync_pending_bases WHERE source = $1 AND changeset_id = $2",
            r => (r.GetGuid(0), new SyncBaseRow(r.GetString(1), r.GetText(2), r.GetText(3))), ct,
            Sql.Text(source), Sql.Uuid(changeset)).ConfigureAwait(false)).ToDictionary(r => r.Item1, r => r.Item2);

    public async ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncPendingBasesAsync(string source, Guid changeset, IReadOnlyCollection<Guid> entries, CancellationToken ct) =>
        entries.Count == 0 ? new Dictionary<Guid, SyncBaseRow>()
            : (await ListAsync("SELECT entry_id, hash, state, content FROM sync_pending_bases WHERE source = $1 AND changeset_id = $2 AND entry_id IN (SELECT value FROM json_each($3))",
                r => (r.GetGuid(0), new SyncBaseRow(r.GetString(1), r.GetText(2), r.GetText(3))), ct,
                Sql.Text(source), Sql.Uuid(changeset), Sql.UuidArray(entries)).ConfigureAwait(false)).ToDictionary(r => r.Item1, r => r.Item2);

    public async ValueTask DeleteSyncPendingBasesAsync(string source, CancellationToken ct) =>
        await WriteAsync("DELETE FROM sync_pending_bases WHERE source = $1", ct, Sql.Text(source)).ConfigureAwait(false);

    public async ValueTask DeleteSyncPendingBasesAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct)
    {
        foreach (var entry in entries)
        {
            await WriteAsync("DELETE FROM sync_pending_bases WHERE source = $1 AND entry_id = $2", ct, Sql.Text(source), Sql.Uuid(entry)).ConfigureAwait(false);
        }
    }

    public async ValueTask ReplaceSyncStateTextAsync(string from, string to, CancellationToken ct)
    {
        await WriteAsync("UPDATE sync_entries SET state = replace(state, $1, $2) WHERE instr(state, $1) > 0", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        await WriteAsync("UPDATE sync_pending_bases SET state = replace(state, $1, $2) WHERE instr(state, $1) > 0", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
    }

    public async ValueTask<(string Type, JsonObject? File, bool Restricted)?> GetPublishedFileAsync(Guid entryId, CancellationToken ct)
    {
        // The strictest document first: a file is never served plainly while any of its entry's documents says otherwise.
        var files = await ListAsync(
            "SELECT type, head -> 'fields' -> 'blob', visibility <> 'public' AS restricted FROM published_documents WHERE entry_id = $1 ORDER BY restricted DESC LIMIT 1",
            r => (r.GetString(0), r.IsDBNull(1) ? null : StoredJson.Parse(r.GetString(1)) as JsonObject, r.GetBoolean(2)), ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        return files.Count == 0 ? null : files[0];
    }

    public async ValueTask<int> DropUnsentDeliveriesAsync(string reason, CancellationToken ct) =>
        await ExecuteAsync("UPDATE webhook_deliveries SET state = 'dead', last_error = $1, lease_until = NULL WHERE state IN ('pending', 'sending')",
            ct, Sql.Text(reason)).ConfigureAwait(false);
}
