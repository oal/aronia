using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Problems;
using Aronia.Json;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>Edit leases (<c>draft_leases</c>) and presence (<c>presence</c>). Row locks only: a lease or a presence is no content, so no entry lock is involved.</summary>
internal sealed partial class PostgresContentStore
{
    private const string LeaseColumns = "entry_id, locale, changeset_id, field, actor, agent, session, taken_over_from, acquired_at, renewed_at, expires_at";

    private static LeaseRow MapLease(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetString(3), r.GetActor(4), r.GetBoolean(5), r.GetUuid(6),
            r.IsDBNull(7) ? null : ReadHolders(r.GetString(7)), r.GetTime(8), r.GetTime(9), r.GetTime(10));

    /// <summary>
    /// <c>taken_over_from</c>: the actor references with an <c>agent</c> member (whether each held the lease as an agent),
    /// as an array.
    /// </summary>
    private static IReadOnlyList<LeaseHolder> ReadHolders(string json)
    {
        using var document = JsonDocument.Parse(json, StoredJson.Options);
        var holders = new List<LeaseHolder>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var actor = element.Deserialize(AroniaJson.Context.ActorRef)!;
            var agent = element.TryGetProperty("agent", out var value) && value.ValueKind == JsonValueKind.True;
            var locale = element.TryGetProperty("locale", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
            var field = element.TryGetProperty("field", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "";
            holders.Add(new LeaseHolder(actor, agent, locale, field));
        }
        return holders;
    }

    private static NpgsqlParameter WriteHolders(IReadOnlyList<LeaseHolder>? holders)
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
            ORDER BY l.entry_id, l.changeset_id NULLS FIRST, l.locale COLLATE "C", l.field COLLATE "C"
            """, MapLease, ct, Sql.UuidArray(entryIds), Sql.Time(now)).ConfigureAwait(false);
    }

    public async ValueTask<bool> AnyLeaseAsync(DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM draft_leases WHERE expires_at > $1)", r => r.GetBoolean(0), ct, Sql.Time(now)).ConfigureAwait(false))[0];

    public async ValueTask<bool> AnyLeaseInChangesetAsync(Guid changesetId, DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM draft_leases WHERE changeset_id = $1 AND expires_at > $2)", r => r.GetBoolean(0), ct,
            Sql.Uuid(changesetId), Sql.Time(now)).ConfigureAwait(false))[0];

    public async ValueTask<bool> AnyVersionOfChangesetAsync(Guid changesetId, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM versions WHERE changeset_id = $1)", r => r.GetBoolean(0), ct, Sql.Uuid(changesetId)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<LeaseRow>> LockLeasesAsync(Guid entryId, Guid? changesetId, CancellationToken ct)
    {
        // Leases with different keys can exclude each other (a whole part against a field), so takes on one entry and
        // layer are serialized by an advisory lock before any row is read.
        await ExecuteAsync("SELECT pg_advisory_xact_lock(hashtext($1))", ct, Sql.Text($"aronia.draft_leases:{entryId:D}:{changesetId?.ToString("D") ?? ""}")).ConfigureAwait(false);
        return await ListAsync(
            $"SELECT {LeaseColumns} FROM draft_leases WHERE entry_id = $1 AND changeset_id IS NOT DISTINCT FROM $2 ORDER BY field COLLATE \"C\" FOR UPDATE",
            MapLease, ct, Sql.Uuid(entryId), Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    public async ValueTask<bool> InsertLeaseAsync(LeaseRow lease, CancellationToken ct)
    {
        try
        {
            return await ExecuteAsync(
                $"INSERT INTO draft_leases ({LeaseColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11) ON CONFLICT ON CONSTRAINT draft_leases_part DO NOTHING",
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
            UPDATE draft_leases SET actor = $5, agent = $6, session = $7, taken_over_from = $8, acquired_at = $9, renewed_at = $10, expires_at = $11
            WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3 AND field = $4
            """, ct, LeaseParameters(lease)).ConfigureAwait(false);

    public async ValueTask DeleteLeaseAsync(Guid entryId, string locale, Guid? changesetId, string field, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM draft_leases WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3 AND field = $4",
            ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId), Sql.Text(field)).ConfigureAwait(false);

    private static NpgsqlParameter[] LeaseParameters(LeaseRow lease) =>
    [
        Sql.Uuid(lease.EntryId), Sql.Text(lease.Locale), Sql.Uuid(lease.ChangesetId), Sql.Text(lease.Field), Sql.Actor(lease.Actor), Sql.Bool(lease.Agent),
        Sql.Uuid(lease.Session), WriteHolders(lease.TakenOverFrom), Sql.Time(lease.AcquiredAt), Sql.Time(lease.RenewedAt), Sql.Time(lease.ExpiresAt),
    ];

    // Presence (presence) ---------------------------------------------------------------

    public async ValueTask<bool> ReportPresenceAsync(PresenceRow presence, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await ListAsync(
            """
            INSERT INTO presence (entry_id, locale, changeset_id, holder, actor, agent, since, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT ON CONSTRAINT presence_part DO UPDATE SET
                actor = EXCLUDED.actor, agent = EXCLUDED.agent,
                since = CASE WHEN presence.expires_at <= $9 THEN EXCLUDED.since ELSE presence.since END,
                expires_at = EXCLUDED.expires_at
            RETURNING since
            """,
            r => r.GetTime(0), ct,
            Sql.Uuid(presence.EntryId), Sql.Text(presence.Locale), Sql.Uuid(presence.ChangesetId), Sql.Text(presence.Holder), Sql.Actor(presence.Actor),
            Sql.Bool(presence.Agent), Sql.Time(presence.Since), Sql.Time(presence.ExpiresAt), Sql.Time(now)).ConfigureAwait(false);
        return rows.Count > 0 && rows[0] == presence.Since;
    }

    public async ValueTask<bool> LeavePresenceAsync(Guid entryId, string locale, Guid? changesetId, string holder, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await ListAsync(
            "DELETE FROM presence WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3 AND holder = $4 RETURNING expires_at > $5",
            r => r.GetBoolean(0), ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId), Sql.Text(holder), Sql.Time(now)).ConfigureAwait(false);
        return rows.Count > 0 && rows[0];
    }

    public async ValueTask<IReadOnlyList<PresenceRow>> GetPresenceAsync(DateTimeOffset now, Guid? entryId, Guid? changesetId, int offset, int limit, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT p.entry_id, p.locale, p.changeset_id, p.holder, p.actor, p.agent, p.since, p.expires_at
            FROM presence p
            JOIN entries e ON e.id = p.entry_id
            LEFT JOIN changesets s ON s.id = p.changeset_id
            WHERE p.expires_at > $1
              AND ($2::uuid IS NULL OR p.entry_id = $2)
              AND ($3::uuid IS NULL OR p.changeset_id = $3)
              AND (p.changeset_id IS NULL OR s.state IN ('open', 'in_review', 'approved'))
            ORDER BY p.entry_id, p.changeset_id NULLS FIRST, p.locale COLLATE "C", p.holder COLLATE "C"
            LIMIT $4 OFFSET $5
            """, MapPresence, ct, Sql.Time(now), Sql.Uuid(entryId), Sql.Uuid(changesetId), Sql.Int(Math.Clamp(limit, 1, 10_000)), Sql.Int(Math.Max(0, offset))).ConfigureAwait(false);

    private static PresenceRow MapPresence(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetString(3), r.GetActor(4), r.GetBoolean(5), r.GetTime(6), r.GetTime(7));

    public async ValueTask<IReadOnlyList<LiveHold>> GetLiveHoldsAsync(DateTimeOffset now, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT entry_id, locale, changeset_id, field, false AS presence, actor::text AS holder FROM draft_leases WHERE expires_at > $1
            UNION ALL
            SELECT entry_id, locale, changeset_id, NULL::text AS field, true AS presence, holder FROM presence WHERE expires_at > $1
            ORDER BY 1, 3 NULLS FIRST, 2, 4 NULLS FIRST, 5, 6
            """, r => new LiveHold(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetBoolean(4), r.GetString(5)), ct, Sql.Time(now)).ConfigureAwait(false);
}
