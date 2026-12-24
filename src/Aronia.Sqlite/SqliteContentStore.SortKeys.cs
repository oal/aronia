using System.Text;
using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

// Sort keys of documents (docs/plans/sorting.md, ADR 0040): the marker, the startup rebuild and schema plan refreshes,
// both storages run alike.
internal sealed partial class SqliteContentStore
{
    private const int SortKeyBatch = 1000;

    /// <summary>The number of batches the last document sort-key refresh made (read by tests to hold the work to batches).</summary>
    internal int SortKeyBatches { get; private set; }

    public async ValueTask<string?> GetSortKeysMarkerAsync(CancellationToken ct)
    {
        var value = (await ListAsync("SELECT value FROM system_keys WHERE name = $1", r => r.GetBytes(0), ct, Sql.Text(DocumentSortKeys.MarkerKey)).ConfigureAwait(false)).FirstOrDefault();
        return value is null ? null : Encoding.UTF8.GetString(value);
    }

    public async ValueTask SetSortKeysMarkerAsync(string marker, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        WriteMarker(marker);
    }

    private void WriteMarker(string marker)
    {
        var bytes = Encoding.UTF8.GetBytes(marker);
        Session.Write(db => db.Execute("INSERT INTO system_keys (name, value) VALUES ($1, $2) ON CONFLICT (name) DO UPDATE SET value = excluded.value",
            Sql.Text(DocumentSortKeys.MarkerKey), Sql.Bytes(bytes)));
        Session.Wrote = true;
    }

    public async ValueTask RebuildSortKeysAsync(string marker, ContentSchema schema, CancellationToken ct)
    {
        if (await GetSortKeysMarkerAsync(ct).ConfigureAwait(false) == marker)
        {
            return;
        }
        // The one writer holds the file while it rebuilds: another host waits and then finds the marker.
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        if (await GetSortKeysMarkerAsync(ct).ConfigureAwait(false) == marker)
        {
            return;
        }
        SortKeyBatches = 0;
        await RefreshTablesAsync(schema, type: null, ct).ConfigureAwait(false);
        RefreshAllFindKeys();
        WriteMarker(marker);
    }

    public async ValueTask RefreshSortKeysAsync(ContentSchema schema, string? type, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        SortKeyBatches = 0;
        await RefreshTablesAsync(schema, type, ct).ConfigureAwait(false);
    }

    private async ValueTask RefreshTablesAsync(ContentSchema schema, string? type, CancellationToken ct)
    {
        var fields = FieldsSql(schema);
        await RefreshTableAsync("published_documents", tombstone: false, schema, type, fields, ct).ConfigureAwait(false);
        await RefreshTableAsync("draft_documents", tombstone: true, schema, type, fields, ct).ConfigureAwait(false);
        await RefreshTableAsync("overlay_documents", tombstone: true, schema, type, fields, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The sortable text fields' values of a document row, as an object: a key the document has holds a one-element
    /// array of its value (so a present JSON null is told from a missing key), and a missing key is JSON null.
    /// </summary>
    private static string FieldsSql(ContentSchema schema)
    {
        var keys = DocumentSortKeys.ExtractionKeys(schema);
        if (keys.Count == 0)
        {
            return "'{}'";
        }
        return "json_object(" + string.Join(", ", keys.Select(key =>
        {
            var path = DocumentSql.Literal($"$.fields.\"{key}\"");
            return $"{DocumentSql.Literal(key)}, CASE WHEN json_type(doc, {path}) IS NOT NULL THEN json_array(json_extract(doc, {path})) END";
        })) + ")";
    }

    private async ValueTask RefreshTableAsync(string table, bool tombstone, ContentSchema schema, string? type, string fields, CancellationToken ct)
    {
        var columns = tombstone
            ? $"rowid, type, locale, tombstone, doc ->> '$.sys.title', {fields}"
            : $"rowid, type, locale, 0, doc ->> '$.sys.title', {fields}";
        var select = $"SELECT {columns} FROM {table} WHERE ($1 IS NULL OR type = $1) AND rowid > $2 ORDER BY rowid LIMIT $3";
        var update = $"UPDATE {table} SET sort_keys = $1 WHERE rowid = $2";
        for (long after = 0; ;)
        {
            var rows = await ListAsync(select,
                r => (RowId: r.GetInt64(0), Type: r.GetString(1), Locale: r.GetString(2), Tombstone: r.GetInt64(3) != 0, Title: r.GetText(4), Fields: r.GetText(5)), ct,
                Sql.Text(type), Sql.Long(after), Sql.Int(SortKeyBatch)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            SortKeyBatches++;
            Session.Write(db =>
            {
                foreach (var row in rows)
                {
                    var keys = row.Tombstone ? null : DocumentSortKeys.ToJson(schema, row.Type, row.Locale, row.Title, row.Fields);
                    db.Execute(update, Sql.Text(keys), Sql.Long(row.RowId));
                }
                return rows.Count;
            });
            Session.Wrote = true;
            after = rows[^1].RowId;
        }
    }
}
