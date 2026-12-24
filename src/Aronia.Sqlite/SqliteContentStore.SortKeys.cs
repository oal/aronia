using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Storage;

namespace Aronia.Sqlite;

// Sort keys of documents (docs/plans/sorting.md, ADR 0040): the marker and the startup rebuild both storages run.
internal sealed partial class SqliteContentStore
{
    private const int SortKeyBatch = 1000;

    public async ValueTask<string?> GetSortKeysMarkerAsync(CancellationToken ct)
    {
        var value = (await ListAsync("SELECT value FROM system_keys WHERE name = $1", r => r.GetBytes(0), ct, Sql.Text(DocumentSortKeys.MarkerKey)).ConfigureAwait(false)).FirstOrDefault();
        return value is null ? null : Encoding.UTF8.GetString(value);
    }

    public async ValueTask RebuildSortKeysAsync(string marker, CancellationToken ct)
    {
        // The one writer holds the file while it rebuilds: another host waits and then finds the marker.
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        if (await GetSortKeysMarkerAsync(ct).ConfigureAwait(false) == marker)
        {
            return;
        }
        await RebuildTableAsync("published_documents", tombstone: false, ct).ConfigureAwait(false);
        await RebuildTableAsync("draft_documents", tombstone: true, ct).ConfigureAwait(false);
        await RebuildTableAsync("overlay_documents", tombstone: true, ct).ConfigureAwait(false);
        var ids = await ListAsync("SELECT id FROM entries", r => r.GetGuid(0), ct).ConfigureAwait(false);
        _findKeysTouched.UnionWith(ids);
        RefreshFindKeys();
        var bytes = Encoding.UTF8.GetBytes(marker);
        Session.Write(db => db.Execute("INSERT INTO system_keys (name, value) VALUES ($1, $2) ON CONFLICT (name) DO UPDATE SET value = excluded.value",
            Sql.Text(DocumentSortKeys.MarkerKey), Sql.Bytes(bytes)));
    }

    private async ValueTask RebuildTableAsync(string table, bool tombstone, CancellationToken ct)
    {
        var columns = tombstone ? "rowid, locale, tombstone, doc ->> '$.sys.title'" : "rowid, locale, 0, doc ->> '$.sys.title'";
        var select = $"SELECT {columns} FROM {table} WHERE rowid > $1 ORDER BY rowid LIMIT $2";
        var update = $"UPDATE {table} SET sort_keys = $1 WHERE rowid = $2";
        for (long after = 0; ;)
        {
            var rows = await ListAsync(select,
                r => (RowId: r.GetInt64(0), Locale: r.GetString(1), Tombstone: r.GetInt64(2) != 0, Title: r.GetText(3)), ct,
                Sql.Long(after), Sql.Int(SortKeyBatch)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            Session.Write(db =>
            {
                foreach (var row in rows)
                {
                    db.Execute(update, Sql.Text(row.Tombstone ? null : DocumentSortKeys.ToJson(row.Title, row.Locale)), Sql.Long(row.RowId));
                }
                return rows.Count;
            });
            after = rows[^1].RowId;
        }
    }
}
