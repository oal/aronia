using Aronia.Content;
using Aronia.Storage;
using Npgsql;

namespace Aronia.Postgres;

// Sort keys of documents (docs/plans/sorting.md, ADR 0040): the marker and the startup rebuild both storages run.
internal sealed partial class PostgresContentStore
{
    private const int SortKeyBatch = 1000;

    /// <summary>The number of batches the last find-keys refresh made (read by tests to hold the work to batches).</summary>
    internal int RefreshBatches { get; private set; }

    private async ValueTask<int> SortKeysExecuteAsync(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var command = await CommandAsync(ct, sql, parameters).ConfigureAwait(false);
        command.CommandTimeout = 0;
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask<List<T>> SortKeysListAsync<T>(string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var command = await CommandAsync(ct, sql, parameters).ConfigureAwait(false);
        command.CommandTimeout = 0;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(map(reader));
        }
        return rows;
    }

    public async ValueTask<string?> GetSortKeysMarkerAsync(CancellationToken ct) =>
        (await SortKeysListAsync("SELECT convert_from(value, 'UTF8') FROM system_keys WHERE name = $1", r => r.GetString(0), ct,
            Sql.Text(DocumentSortKeys.MarkerKey)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask RebuildSortKeysAsync(string marker, CancellationToken ct)
    {
        RefreshBatches = 0;
        // One host rebuilds: the next waits for this transaction and then finds the marker.
        await SortKeysExecuteAsync($"SELECT pg_advisory_xact_lock({Migrator.LockKey(_lockPrefix + "sort-keys")})", ct).ConfigureAwait(false);
        if (await GetSortKeysMarkerAsync(ct).ConfigureAwait(false) == marker)
        {
            return;
        }
        await RebuildPublishedAsync(ct).ConfigureAwait(false);
        await RebuildDraftAsync(ct).ConfigureAwait(false);
        await RebuildOverlayAsync(ct).ConfigureAwait(false);
        await RefreshFindKeysInBatchesAsync(ct).ConfigureAwait(false);
        await SortKeysExecuteAsync(
            "INSERT INTO system_keys (name, value) VALUES ($1, convert_to($2, 'UTF8')) ON CONFLICT (name) DO UPDATE SET value = EXCLUDED.value",
            ct, Sql.Text(DocumentSortKeys.MarkerKey), Sql.Text(marker)).ConfigureAwait(false);
    }

    private async ValueTask RefreshFindKeysInBatchesAsync(CancellationToken ct)
    {
        Guid? after = null;
        while (true)
        {
            var ids = await SortKeysListAsync(
                "SELECT id FROM entries WHERE $1::uuid IS NULL OR id > $1 ORDER BY id LIMIT $2", r => r.GetGuid(0), ct,
                Sql.Uuid(after), Sql.Int(SortKeyBatch)).ConfigureAwait(false);
            if (ids.Count == 0)
            {
                return;
            }
            await SortKeysExecuteAsync("SELECT refresh_entry_find_keys($1, $2)", ct, Sql.UuidArray(ids), Sql.TextArray(Array.Empty<string>())).ConfigureAwait(false);
            RefreshBatches++;
            after = ids[^1];
        }
    }

    private async ValueTask RebuildPublishedAsync(CancellationToken ct)
    {
        Guid? afterEntry = null;
        string? afterLocale = null, afterSite = null;
        while (true)
        {
            var rows = await SortKeysListAsync(
                """
                SELECT entry_id, locale, site_id, doc -> 'sys' ->> 'title' FROM published_documents
                WHERE $1::uuid IS NULL OR (entry_id, locale, coalesce(site_id, '')) > ($1, $2, $3)
                ORDER BY entry_id, locale, coalesce(site_id, '')
                LIMIT $4
                """,
                r => (Entry: r.GetGuid(0), Locale: r.GetString(1), Site: r.GetText(2), Title: r.GetText(3)), ct,
                Sql.Uuid(afterEntry), Sql.Text(afterLocale), Sql.Text(afterSite), Sql.Int(SortKeyBatch)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            await SortKeysExecuteAsync(
                """
                UPDATE published_documents pd SET sort_keys = k.sort_keys::jsonb
                FROM unnest($1::uuid[], $2::text[], $3::text[], $4::text[]) AS k(entry_id, locale, site_key, sort_keys)
                WHERE pd.entry_id = k.entry_id AND pd.locale = k.locale AND coalesce(pd.site_id, '') = k.site_key
                """, ct,
                Sql.UuidArray(rows.Select(r => r.Entry)), Sql.TextArray(rows.Select(r => r.Locale)), Sql.TextArray(rows.Select(r => r.Site ?? "")),
                Sql.TextArray(rows.Select(r => DocumentSortKeys.ToJson(r.Title, r.Locale)))).ConfigureAwait(false);
            (afterEntry, afterLocale, afterSite) = (rows[^1].Entry, rows[^1].Locale, rows[^1].Site ?? "");
        }
    }

    private async ValueTask RebuildDraftAsync(CancellationToken ct)
    {
        Guid? afterLayer = null, afterEntry = null;
        string? afterLocale = null, afterSite = null;
        while (true)
        {
            var rows = await SortKeysListAsync(
                """
                SELECT layer_id, entry_id, locale, site_id, tombstone, doc -> 'sys' ->> 'title' FROM draft_documents
                WHERE $1::uuid IS NULL OR (layer_id, entry_id, locale, coalesce(site_id, '')) > ($1, $2, $3, $4)
                ORDER BY layer_id, entry_id, locale, coalesce(site_id, '')
                LIMIT $5
                """,
                r => (Layer: r.GetGuid(0), Entry: r.GetGuid(1), Locale: r.GetString(2), Site: r.GetText(3), Tombstone: r.GetBoolean(4), Title: r.GetText(5)), ct,
                Sql.Uuid(afterLayer), Sql.Uuid(afterEntry), Sql.Text(afterLocale), Sql.Text(afterSite), Sql.Int(SortKeyBatch)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            await SortKeysExecuteAsync(
                """
                UPDATE draft_documents d SET sort_keys = k.sort_keys::jsonb
                FROM unnest($1::uuid[], $2::uuid[], $3::text[], $4::text[], $5::text[]) AS k(layer_id, entry_id, locale, site_key, sort_keys)
                WHERE d.layer_id = k.layer_id AND d.entry_id = k.entry_id AND d.locale = k.locale AND coalesce(d.site_id, '') = k.site_key
                """, ct,
                Sql.UuidArray(rows.Select(r => r.Layer)), Sql.UuidArray(rows.Select(r => r.Entry)), Sql.TextArray(rows.Select(r => r.Locale)),
                Sql.TextArray(rows.Select(r => r.Site ?? "")),
                Sql.NullableTextArray(rows.Select(r => r.Tombstone ? null : DocumentSortKeys.ToJson(r.Title, r.Locale)))).ConfigureAwait(false);
            (afterLayer, afterEntry, afterLocale, afterSite) = (rows[^1].Layer, rows[^1].Entry, rows[^1].Locale, rows[^1].Site ?? "");
        }
    }

    private async ValueTask RebuildOverlayAsync(CancellationToken ct)
    {
        Guid? afterLayer = null, afterEntry = null;
        string? afterLocale = null, afterSite = null;
        while (true)
        {
            var rows = await SortKeysListAsync(
                """
                SELECT layer_id, entry_id, locale, site_id, tombstone, doc -> 'sys' ->> 'title' FROM overlay_documents
                WHERE $1::uuid IS NULL OR (layer_id, entry_id, locale, coalesce(site_id, '')) > ($1, $2, $3, $4)
                ORDER BY layer_id, entry_id, locale, coalesce(site_id, '')
                LIMIT $5
                """,
                r => (Layer: r.GetGuid(0), Entry: r.GetGuid(1), Locale: r.GetString(2), Site: r.GetText(3), Tombstone: r.GetBoolean(4), Title: r.GetText(5)), ct,
                Sql.Uuid(afterLayer), Sql.Uuid(afterEntry), Sql.Text(afterLocale), Sql.Text(afterSite), Sql.Int(SortKeyBatch)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            await SortKeysExecuteAsync(
                """
                UPDATE overlay_documents o SET sort_keys = k.sort_keys::jsonb
                FROM unnest($1::uuid[], $2::uuid[], $3::text[], $4::text[], $5::text[]) AS k(layer_id, entry_id, locale, site_key, sort_keys)
                WHERE o.layer_id = k.layer_id AND o.entry_id = k.entry_id AND o.locale = k.locale AND coalesce(o.site_id, '') = k.site_key
                """, ct,
                Sql.UuidArray(rows.Select(r => r.Layer)), Sql.UuidArray(rows.Select(r => r.Entry)), Sql.TextArray(rows.Select(r => r.Locale)),
                Sql.TextArray(rows.Select(r => r.Site ?? "")),
                Sql.NullableTextArray(rows.Select(r => r.Tombstone ? null : DocumentSortKeys.ToJson(r.Title, r.Locale)))).ConfigureAwait(false);
            (afterLayer, afterEntry, afterLocale, afterSite) = (rows[^1].Layer, rows[^1].Entry, rows[^1].Locale, rows[^1].Site ?? "");
        }
    }
}
