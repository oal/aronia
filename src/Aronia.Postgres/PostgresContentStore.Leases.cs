using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Problems;
using Aronia.Json;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>Edit leases (<c>draft_leases</c>). Row locks only: a lease is no content, so no entry lock is involved.</summary>
internal sealed partial class PostgresContentStore
{
    private const string LeaseColumns = "entry_id, locale, changeset_id, actor, agent, session, taken_over_from, acquired_at, renewed_at, expires_at";

    private static LeaseRow MapLease(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetActor(3), r.GetBoolean(4), r.GetUuid(5),
            r.IsDBNull(6) ? null : ReadHolder(r.GetString(6)), r.GetTime(7), r.GetTime(8), r.GetTime(9));

    /// <summary>
    /// <c>taken_over_from</c>: the actor reference with an <c>agent</c> member (whether it held the lease as an agent). A row
    /// written before M12-A has no <c>agent</c>: read as a person's.
    /// </summary>
    private static LeaseHolder ReadHolder(string json)
    {
        using var document = JsonDocument.Parse(json, StoredJson.Options);
        var root = document.RootElement;
        var actor = root.Deserialize(AroniaJson.Context.ActorRef)!;
        var agent = root.TryGetProperty("agent", out var value) && value.ValueKind == JsonValueKind.True;
        return new LeaseHolder(actor, agent);
    }

    private static NpgsqlParameter WriteHolder(LeaseHolder? holder)
    {
        if (holder is null)
        {
            return Sql.NullableJsonb(null);
        }
        var node = JsonSerializer.SerializeToNode(holder.Actor, AroniaJson.Context.ActorRef)!.AsObject();
        node["agent"] = holder.Agent;
        return Sql.NullableJsonb(node);
    }

    public async ValueTask<IReadOnlyList<LeaseRow>> GetLeasesAsync(IReadOnlyCollection<Guid> entryIds, DateTimeOffset now, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return [];
        }
        return await ListAsync(
            $"""
            SELECT {string.Join(", ", LeaseColumns.Split(", ").Select(c => "l." + c))} FROM draft_leases l
            LEFT JOIN changesets s ON s.id = l.changeset_id
            WHERE l.entry_id = ANY($1) AND l.expires_at > $2 AND (l.changeset_id IS NULL OR s.state IN ('open', 'in_review', 'approved'))
            ORDER BY l.entry_id, l.changeset_id NULLS FIRST, l.locale COLLATE "C"
            """, MapLease, ct, Sql.UuidArray(entryIds), Sql.Time(now)).ConfigureAwait(false);
    }

    public async ValueTask<bool> AnyLeaseAsync(DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM draft_leases WHERE expires_at > $1)", r => r.GetBoolean(0), ct, Sql.Time(now)).ConfigureAwait(false))[0];

    public async ValueTask<bool> AnyLeaseInChangesetAsync(Guid changesetId, DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM draft_leases WHERE changeset_id = $1 AND expires_at > $2)", r => r.GetBoolean(0), ct,
            Sql.Uuid(changesetId), Sql.Time(now)).ConfigureAwait(false))[0];

    public async ValueTask<bool> AnyVersionOfChangesetAsync(Guid changesetId, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM versions WHERE changeset_id = $1)", r => r.GetBoolean(0), ct, Sql.Uuid(changesetId)).ConfigureAwait(false))[0];

    public ValueTask<LeaseRow?> LockLeaseAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) =>
        SingleAsync($"SELECT {LeaseColumns} FROM draft_leases WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3 FOR UPDATE",
            MapLease, ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId));

    public async ValueTask<bool> InsertLeaseAsync(LeaseRow lease, CancellationToken ct)
    {
        try
        {
            return await ExecuteAsync(
                $"INSERT INTO draft_leases ({LeaseColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) ON CONFLICT ON CONSTRAINT draft_leases_part DO NOTHING",
                ct, LeaseParameters(lease)).ConfigureAwait(false) == 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The entry was purged (or the changeset removed) after the lease's read found it: the caller asked for something gone.
            throw ex.ConstraintName == "draft_leases_changeset_id_fkey"
                ? Fail.NotFound(NotFoundReason.Changeset, $"There is no changeset '{lease.ChangesetId}'.", "List changesets with changesets.list.")
                : Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{lease.EntryId}'.", "It was deleted for good meanwhile.");
        }
    }

    public async ValueTask UpdateLeaseAsync(LeaseRow lease, CancellationToken ct) =>
        await ExecuteAsync(
            """
            UPDATE draft_leases SET actor = $4, agent = $5, session = $6, taken_over_from = $7, acquired_at = $8, renewed_at = $9, expires_at = $10
            WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3
            """, ct, LeaseParameters(lease)).ConfigureAwait(false);

    public async ValueTask DeleteLeaseAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM draft_leases WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3",
            ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);

    private static NpgsqlParameter[] LeaseParameters(LeaseRow lease) =>
    [
        Sql.Uuid(lease.EntryId), Sql.Text(lease.Locale), Sql.Uuid(lease.ChangesetId), Sql.Actor(lease.Actor), Sql.Bool(lease.Agent), Sql.Uuid(lease.Session),
        WriteHolder(lease.TakenOverFrom), Sql.Time(lease.AcquiredAt), Sql.Time(lease.RenewedAt), Sql.Time(lease.ExpiresAt),
    ];
}
