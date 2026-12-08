using System.Text.Json;
using Npgsql;
using Aronia.Events;
using Aronia.Json;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed class PostgresEventStore(NpgsqlConnection connection, NpgsqlTransaction transaction, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IEventStore
{
    public async ValueTask AppendAsync(IReadOnlyList<EventRecord> events, CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }
        // One statement for all of them, inserted in the order given (their positions follow it).
        static NpgsqlParameter Array<T>(IEnumerable<T> values, NpgsqlTypes.NpgsqlDbType type) =>
            new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | type };
        await ExecuteAsync(
            """
            INSERT INTO events (id, type, retention, entry_id, changeset_id, actor, payload, cache_tags, at)
            SELECT e.id, e.type, e.retention, e.entry_id, e.changeset_id, e.actor, e.payload, ARRAY(SELECT jsonb_array_elements_text(e.tags)), e.at
            FROM unnest($1::uuid[], $2::text[], $3::text[], $4::uuid[], $5::uuid[], $6::jsonb[], $7::jsonb[], $8::jsonb[], $9::timestamptz[])
                 WITH ORDINALITY AS e(id, type, retention, entry_id, changeset_id, actor, payload, tags, at, n)
            ORDER BY e.n
            """,
            ct,
            Sql.UuidArray(events.Select(e => e.Id)),
            Sql.TextArray(events.Select(e => e.Type)),
            Sql.TextArray(events.Select(e => e.Retention == EventRetention.Audit ? "audit" : "draft")),
            Sql.NullableUuidArray(events.Select(e => e.EntryId)),
            Sql.NullableUuidArray(events.Select(e => e.ChangesetId)),
            Array(events.Select(e => JsonSerializer.Serialize(e.Actor, AroniaJson.Context.ActorRef)), NpgsqlTypes.NpgsqlDbType.Jsonb),
            Array(events.Select(e => JsonSerializer.Serialize(e.Payload, AroniaJson.Context.JsonObject)), NpgsqlTypes.NpgsqlDbType.Jsonb),
            Array(events.Select(e => new System.Text.Json.Nodes.JsonArray([.. e.CacheTags.Select(t => (System.Text.Json.Nodes.JsonNode?)t)]).ToJsonString()), NpgsqlTypes.NpgsqlDbType.Jsonb),
            Array(events.Select(e => e.At.ToUniversalTime()), NpgsqlTypes.NpgsqlDbType.TimestampTz)).ConfigureAwait(false);
        // Every r:{site}:{locale} purges that locale's trees and route sets: count it, so a client paging a tree sees the
        // change between pages (meta.treeVersion). In key order, so concurrent writers lock the rows alike.
        var trees = events.SelectMany(e => e.CacheTags).Where(t => t.StartsWith("r:", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)
            .Select(t => t.Split(':', 3)).Where(p => p.Length == 3).Select(p => (Site: p[1], Locale: p[2]))
            .OrderBy(k => k.Site, StringComparer.Ordinal).ThenBy(k => k.Locale, StringComparer.Ordinal).ToList();
        if (trees.Count > 0)
        {
            await WriteAsync(
                """
                INSERT INTO tree_versions (site_id, locale, version)
                SELECT k.site_id, k.locale, 1 FROM unnest($1::text[], $2::text[]) WITH ORDINALITY AS k(site_id, locale, n) ORDER BY k.n
                ON CONFLICT (site_id, locale) DO UPDATE SET version = tree_versions.version + 1
                """,
                ct, Sql.TextArray(trees.Select(k => k.Site)), Sql.TextArray(trees.Select(k => k.Locale))).ConfigureAwait(false);
        }
        // Delivered when the transaction commits: wakes the event consumers (webhooks, the search indexer).
        await ExecuteAsync("SELECT pg_notify('aronia_events', '')", ct).ConfigureAwait(false);
    }
}
