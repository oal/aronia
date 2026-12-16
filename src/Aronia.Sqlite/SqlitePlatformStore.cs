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

    public async ValueTask<IReadOnlyList<BlobRow>> GetBlobsAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct) =>
        sha256s.Count == 0 ? [] : await ListAsync($"SELECT {BlobColumns} FROM blobs WHERE sha256 IN (SELECT value FROM json_each($1))", MapBlob, ct, Sql.TextArray(sha256s)).ConfigureAwait(false);

    public async ValueTask<bool> InsertBlobAsync(BlobRow b, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO blobs (sha256, size, media_type, storage_key, width, height, duration, metadata, created_at, created_by) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) ON CONFLICT (sha256) DO NOTHING",
            ct, Sql.Text(b.Sha256), Sql.Long(b.Size), Sql.Text(b.MediaType), Sql.Text(b.StorageKey), Sql.Int(b.Width), Sql.Int(b.Height), Sql.Double(b.Duration),
            Sql.Jsonb(b.Metadata), Sql.Time(b.CreatedAt), b.CreatedBy is null ? Sql.NullableJsonb(null) : Sql.Actor(b.CreatedBy)).ConfigureAwait(false) == 1;

    public async ValueTask<IReadOnlyDictionary<string, DateTimeOffset?>> GetJobSchedulesAsync(CancellationToken ct) =>
        (await ListAsync("SELECT name, next_run_at FROM jobs", r => (r.GetString(0), r.GetTimeOrNull(1)), ct).ConfigureAwait(false))
            .ToDictionary(r => r.Item1, r => r.Item2, StringComparer.Ordinal);

    public async ValueTask EnsureJobAsync(string name, DateTimeOffset? firstRun, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO jobs (name, next_run_at, updated_at) VALUES ($1, $2, $3) ON CONFLICT (name) DO NOTHING",
            ct, Sql.Text(name), Sql.Time(firstRun), Sql.Time(now)).ConfigureAwait(false);

    private const string RunColumns =
        "id, job, concurrency_key, trigger, state, actor, attempts, not_before, lease_until, started_at, heartbeat_at, finished_at, result, error, created_at, input, key";

    private static JobRunRow MapRun(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetActor(5), r.GetInt32(6), r.GetTime(7),
        r.GetTimeOrNull(8), r.GetTimeOrNull(9), r.GetTimeOrNull(10), r.GetTimeOrNull(11), r.IsDBNull(12) ? null : JsonNode.Parse(r.GetString(12)), r.GetText(13), r.GetTime(14))
    {
        Input = r.IsDBNull(15) ? null : JsonNode.Parse(r.GetString(15)),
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

    private const string Claimable = "((r.state = 'queued' AND r.not_before <= $1) OR (r.state = 'running' AND r.lease_until < $1))";

    private const string KeyFree = "NOT EXISTS (SELECT 1 FROM job_runs o WHERE o.concurrency_key = r.concurrency_key AND o.id <> r.id AND o.state = 'running' AND o.lease_until >= $1)";

    public async ValueTask<JobRunRow?> ClaimJobRunAsync(DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        if ((await ListAsync($"SELECT 1 FROM job_runs r WHERE {Claimable} AND {KeyFree} LIMIT 1", r => r.GetInt32(0), ct, Sql.Time(now)).ConfigureAwait(false)).Count == 0)
        {
            return null;
        }
        return (await WriteListAsync($"""
            UPDATE job_runs SET state = 'running', attempts = attempts + 1, lease_until = $2, started_at = coalesce(started_at, $1), heartbeat_at = $1
            WHERE id = (SELECT r.id FROM job_runs r WHERE {Claimable} AND {KeyFree} ORDER BY r.not_before, r.id LIMIT 1)
            RETURNING {RunColumns}
            """, MapRun, ct, Sql.Time(now), Sql.Time(leaseUntil)).ConfigureAwait(false)).FirstOrDefault();
    }

    public async ValueTask<bool> HeartbeatJobRunAsync(Guid id, int attempts, DateTimeOffset at, DateTimeOffset leaseUntil, CancellationToken ct) =>
        await ExecuteAsync("UPDATE job_runs SET heartbeat_at = $3, lease_until = $4 WHERE id = $1 AND attempts = $2 AND state = 'running'",
            ct, Sql.Uuid(id), Sql.Int(attempts), Sql.Time(at), Sql.Time(leaseUntil)).ConfigureAwait(false) == 1;

    public async ValueTask<bool> FinishJobRunAsync(Guid id, int attempts, string state, JsonNode? result, string? error, DateTimeOffset at, DateTimeOffset? notBefore, CancellationToken ct) =>
        await ExecuteAsync(
            """
            UPDATE job_runs SET state = $3, result = $4, error = $5, lease_until = NULL,
                finished_at = CASE WHEN $3 = 'queued' THEN NULL ELSE $6 END, not_before = coalesce($7, not_before)
            WHERE id = $1 AND attempts = $2 AND state = 'running'
            """,
            ct, Sql.Uuid(id), Sql.Int(attempts), Sql.Text(state), Sql.NullableJsonb(result), Sql.Text(error), Sql.Time(at), Sql.Time(notBefore)).ConfigureAwait(false) == 1;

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

    public async ValueTask<IReadOnlyList<DeliveryRow>> ClaimDeliveriesAsync(DateTimeOffset now, DateTimeOffset leaseUntil, int limit, CancellationToken ct)
    {
        const string due = """
            SELECT d.id FROM webhook_deliveries d JOIN webhooks w ON w.id = d.webhook_id
            WHERE ((d.state = 'pending' AND d.next_attempt_at <= $1) OR (d.state = 'sending' AND d.lease_until < $1)) AND w.enabled
            ORDER BY d.next_attempt_at, d.id
            """;
        if ((await ListAsync(due + " LIMIT 1", r => r.GetGuid(0), ct, Sql.Time(now)).ConfigureAwait(false)).Count == 0)
        {
            return [];
        }
        return await WriteListAsync($"""
            UPDATE webhook_deliveries SET state = 'sending', attempts = attempts + 1, lease_until = $2
            WHERE id IN ({due} LIMIT $3)
            RETURNING {DeliveryColumns}
            """, MapDelivery, ct, Sql.Time(now), Sql.Time(leaseUntil), Sql.Int(limit)).ConfigureAwait(false);
    }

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

    public ValueTask NotifyAsync(string channel, CancellationToken ct)
    {
        Session.Signal(channel);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<long> LatestStackEventAsync(IReadOnlyCollection<Guid> changesets, CancellationToken ct) =>
        (await ListAsync("SELECT position FROM events WHERE changeset_id IS NULL OR changeset_id IN (SELECT value FROM json_each($1)) ORDER BY position DESC LIMIT 1",
            r => r.GetInt64(0), ct, Sql.UuidArray(changesets)).ConfigureAwait(false)).FirstOrDefault();

    private const string SyncSourceColumns =
        "name, direction, source_id, source_name, source_kind, cursor, pending_changeset, caught_up, last_synced_at, last_published_at, updated_at";

    private static SyncSourceRow MapSyncSource(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetUuid(2), r.GetText(3), r.GetText(4), r.GetText(5), r.GetUuid(6),
        r.GetBoolean(7), r.GetTimeOrNull(8), r.GetTimeOrNull(9), r.GetTime(10));

    public async ValueTask<IReadOnlyList<SyncSourceRow>> ListSyncSourcesAsync(CancellationToken ct) =>
        await ListAsync($"SELECT {SyncSourceColumns} FROM sync_sources ORDER BY name", MapSyncSource, ct).ConfigureAwait(false);

    // sync_entries and sync_pending_bases go with their source (ON DELETE CASCADE).
    public async ValueTask<int> ResetSyncStateAsync(CancellationToken ct) => await ExecuteAsync("DELETE FROM sync_sources", ct).ConfigureAwait(false);

    public async ValueTask<(string Type, JsonObject? File, bool Restricted)?> GetPublishedFileAsync(Guid entryId, CancellationToken ct)
    {
        // The strictest document first: a file is never served plainly while any of its entry's documents says otherwise.
        var files = await ListAsync(
            "SELECT type, doc -> 'fields' -> 'blob', visibility <> 'public' AS restricted FROM published_documents WHERE entry_id = $1 ORDER BY restricted DESC LIMIT 1",
            r => (r.GetString(0), r.IsDBNull(1) ? null : JsonNode.Parse(r.GetString(1)) as JsonObject, r.GetBoolean(2)), ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        return files.Count == 0 ? null : files[0];
    }

    public async ValueTask<int> DropUnsentDeliveriesAsync(string reason, CancellationToken ct) =>
        await ExecuteAsync("UPDATE webhook_deliveries SET state = 'dead', last_error = $1, lease_until = NULL WHERE state IN ('pending', 'sending')",
            ct, Sql.Text(reason)).ConfigureAwait(false);
}
