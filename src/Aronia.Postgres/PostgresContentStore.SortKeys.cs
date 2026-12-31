using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;
using Npgsql;

namespace Aronia.Postgres;

// Sort keys of documents (docs/spec/05-storage.md#sort-keys-497, ADR 0040): the marker, the startup rebuild and schema plan refreshes,
// both storages run alike.
internal sealed partial class PostgresContentStore
{
    private const int SortKeyBatch = 1000;

    /// <summary>How many keys each JSON extraction call builds: Postgres caps a function's arguments at 100 (two per key).</summary>
    private const int KeysPerCall = 25;

    /// <summary>The number of batches the last find-keys refresh made (read by tests to hold the work to batches).</summary>
    internal int RefreshBatches { get; private set; }

    /// <summary>The number of batches the last document sort-key refresh made (read by tests to hold the work to batches).</summary>
    internal int SortKeyBatches { get; private set; }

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

    public async ValueTask SetSortKeysMarkerAsync(string marker, CancellationToken ct) =>
        await SortKeysExecuteAsync(
            "INSERT INTO system_keys (name, value) VALUES ($1, convert_to($2, 'UTF8')) ON CONFLICT (name) DO UPDATE SET value = EXCLUDED.value",
            ct, Sql.Text(DocumentSortKeys.MarkerKey), Sql.Text(marker)).ConfigureAwait(false);

    public async ValueTask RebuildSortKeysAsync(string marker, ContentSchema schema, CancellationToken ct)
    {
        RefreshBatches = 0;
        if (await GetSortKeysMarkerAsync(ct).ConfigureAwait(false) == marker)
        {
            return;
        }
        // One host rebuilds: the next waits for this transaction and then finds the marker.
        await SortKeysExecuteAsync($"SELECT pg_advisory_xact_lock({Migrator.LockKey(_lockPrefix + "sort-keys")})", ct).ConfigureAwait(false);
        if (await GetSortKeysMarkerAsync(ct).ConfigureAwait(false) == marker)
        {
            return;
        }
        await RefreshSortKeysAsync(schema, null, ct).ConfigureAwait(false);
        await RefreshFindKeysInBatchesAsync(ct).ConfigureAwait(false);
        await SetSortKeysMarkerAsync(marker, ct).ConfigureAwait(false);
    }

    public async ValueTask RefreshSortKeysAsync(ContentSchema schema, string? type, CancellationToken ct)
    {
        SortKeyBatches = 0;
        if (type is null)
        {
            await RefreshEveryTypeAsync(schema, ct).ConfigureAwait(false);
            return;
        }
        await RefreshTypeAsync(schema, type, ct).ConfigureAwait(false);
    }

    /// <summary>Refreshes each stored type with only its own sortable fields' keys (and the title).</summary>
    private async ValueTask RefreshEveryTypeAsync(ContentSchema schema, CancellationToken ct)
    {
        var types = await SortKeysListAsync(
            "SELECT DISTINCT type FROM published_documents UNION SELECT DISTINCT type FROM draft_documents UNION SELECT DISTINCT type FROM overlay_documents ORDER BY 1",
            r => r.GetString(0), ct).ConfigureAwait(false);
        foreach (var type in types)
        {
            await RefreshTypeAsync(schema, type, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask RefreshTypeAsync(ContentSchema schema, string type, CancellationToken ct)
    {
        var fields = FieldsSql(schema, type);
        await RefreshPublishedAsync(schema, type, fields, ct).ConfigureAwait(false);
        await RefreshDraftOrOverlayAsync("draft_documents", schema, type, fields, ct).ConfigureAwait(false);
        await RefreshDraftOrOverlayAsync("overlay_documents", schema, type, fields, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The sortable text fields' values of a document row, as an object: a key the document has holds a one-element
    /// array of its value (so a present JSON null is told from a missing key), and a missing key is SQL null. Only
    /// <paramref name="type"/>'s keys are read, in calls small enough for <c>jsonb_build_object</c>'s argument limit.
    /// </summary>
    private static string FieldsSql(ContentSchema schema, string type)
    {
        var keys = DocumentSortKeys.ExtractionKeys(schema, type);
        if (keys.Count == 0)
        {
            return "'{}'::jsonb";
        }
        return string.Join(" || ", keys.Chunk(KeysPerCall).Select(chunk =>
            "jsonb_build_object(" + string.Join(", ", chunk.Select(key =>
                $"{DocumentSql.Literal(key)}, CASE WHEN (d.doc -> 'fields') ? {DocumentSql.Literal(key)} THEN jsonb_build_array(d.doc -> 'fields' -> {DocumentSql.Literal(key)}) END")) + ")"));
    }

    private async ValueTask RefreshPublishedAsync(ContentSchema schema, string? type, string fields, CancellationToken ct)
    {
        Guid? afterEntry = null;
        string? afterLocale = null, afterSite = null;
        while (true)
        {
            var rows = await SortKeysListAsync(
                $"""
                SELECT d.entry_id, d.locale, d.site_id, d.type, d.doc -> 'sys' ->> 'title', {fields}
                FROM published_documents d
                WHERE ($5::text IS NULL OR d.type = $5) AND ($1::uuid IS NULL OR (d.entry_id, d.locale, coalesce(d.site_id, '')) > ($1, $2, $3))
                ORDER BY d.entry_id, d.locale, coalesce(d.site_id, '')
                LIMIT $4
                """,
                r => (Entry: r.GetGuid(0), Locale: r.GetString(1), Site: r.GetText(2), Type: r.GetString(3), Title: r.GetText(4), Fields: r.GetText(5)), ct,
                Sql.Uuid(afterEntry), Sql.Text(afterLocale), Sql.Text(afterSite), Sql.Int(SortKeyBatch), Sql.Text(type)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            SortKeyBatches++;
            await SortKeysExecuteAsync(
                """
                UPDATE published_documents pd SET sort_keys = k.sort_keys::jsonb
                FROM unnest($1::uuid[], $2::text[], $3::text[], $4::text[]) AS k(entry_id, locale, site_key, sort_keys)
                WHERE pd.entry_id = k.entry_id AND pd.locale = k.locale AND coalesce(pd.site_id, '') = k.site_key
                """, ct,
                Sql.UuidArray(rows.Select(r => r.Entry)), Sql.TextArray(rows.Select(r => r.Locale)), Sql.TextArray(rows.Select(r => r.Site ?? "")),
                Sql.TextArray(rows.Select(r => DocumentSortKeys.ToJson(schema, r.Type, r.Locale, r.Title, r.Fields)))).ConfigureAwait(false);
            (afterEntry, afterLocale, afterSite) = (rows[^1].Entry, rows[^1].Locale, rows[^1].Site ?? "");
        }
    }

    private async ValueTask RefreshDraftOrOverlayAsync(string table, ContentSchema schema, string? type, string fields, CancellationToken ct)
    {
        Guid? afterLayer = null, afterEntry = null;
        string? afterLocale = null, afterSite = null;
        while (true)
        {
            var rows = await SortKeysListAsync(
                $"""
                SELECT d.layer_id, d.entry_id, d.locale, d.site_id, d.type, d.tombstone, d.doc -> 'sys' ->> 'title', {fields}
                FROM {table} d
                WHERE ($6::text IS NULL OR d.type = $6) AND ($1::uuid IS NULL OR (d.layer_id, d.entry_id, d.locale, coalesce(d.site_id, '')) > ($1, $2, $3, $4))
                ORDER BY d.layer_id, d.entry_id, d.locale, coalesce(d.site_id, '')
                LIMIT $5
                """,
                r => (Layer: r.GetGuid(0), Entry: r.GetGuid(1), Locale: r.GetString(2), Site: r.GetText(3), Type: r.GetString(4), Tombstone: r.GetBoolean(5), Title: r.GetText(6), Fields: r.GetText(7)), ct,
                Sql.Uuid(afterLayer), Sql.Uuid(afterEntry), Sql.Text(afterLocale), Sql.Text(afterSite), Sql.Int(SortKeyBatch), Sql.Text(type)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            SortKeyBatches++;
            await SortKeysExecuteAsync(
                $"""
                UPDATE {table} d SET sort_keys = k.sort_keys::jsonb
                FROM unnest($1::uuid[], $2::uuid[], $3::text[], $4::text[], $5::text[]) AS k(layer_id, entry_id, locale, site_key, sort_keys)
                WHERE d.layer_id = k.layer_id AND d.entry_id = k.entry_id AND d.locale = k.locale AND coalesce(d.site_id, '') = k.site_key
                """, ct,
                Sql.UuidArray(rows.Select(r => r.Layer)), Sql.UuidArray(rows.Select(r => r.Entry)), Sql.TextArray(rows.Select(r => r.Locale)),
                Sql.TextArray(rows.Select(r => r.Site ?? "")),
                Sql.NullableTextArray(rows.Select(r => r.Tombstone ? null : DocumentSortKeys.ToJson(schema, r.Type, r.Locale, r.Title, r.Fields)))).ConfigureAwait(false);
            (afterLayer, afterEntry, afterLocale, afterSite) = (rows[^1].Layer, rows[^1].Entry, rows[^1].Locale, rows[^1].Site ?? "");
        }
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
}
