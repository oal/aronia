using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteContentStore
{
    /// <summary>
    /// <c>entries.find</c> over <c>entry_find_keys</c> in the shared view. A changeset's view, scheduled
    /// entries, the editor and the media type aren't written yet.
    /// </summary>
    public async ValueTask<IReadOnlyList<EntryFindRow>> FindEntriesAsync(EntryFindQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Changeset is not null || query.Status == "scheduled" || query.EditedBy is not null || query.MediaTypePattern is not null)
        {
            throw new NotSupportedException("FindEntriesAsync with a changeset, status=scheduled, editedBy or a media type isn't written for SQLite yet (docs/plans/sqlite.md).");
        }
        await RefreshFindKeysAsync(ct).ConfigureAwait(false);
        var parameters = new List<SqliteParameter>();
        string Param(SqliteParameter p)
        {
            parameters.Add(p);
            return "$" + parameters.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var variants = $"k.type IN (SELECT value FROM json_each({Param(Sql.TextArray(query.VariantTypes))}))";
        var conditions = new List<string> { "k.shared = 1", $"k.lifecycle = {Param(Sql.Text(query.Deleted ? "deleted" : "active"))}" };
        if (query.Types is { } types)
        {
            conditions.Add($"k.type IN (SELECT value FROM json_each({Param(Sql.TextArray(types))}))");
        }
        if (query.SiteId is { } site)
        {
            conditions.Add($"k.site_id = {Param(Sql.Text(site))}");
        }
        if (query.ReadableSites is { } readable)
        {
            conditions.Add($"(k.site_id IS NULL OR k.site_id IN (SELECT value FROM json_each({Param(Sql.TextArray(readable))})))");
        }
        var keyed = query.Status is "draft" or "published" or "changed";
        conditions.Add(query.Locale is { } locale
            ? $"((k.locale = {Param(Sql.Text(locale))} AND {variants}) OR (k.locale = '' AND NOT {variants} AND (k.site_id IS NULL OR k.site_id IN (SELECT value FROM json_each({Param(Sql.TextArray(query.SitesWithLocale))})))))"
            : keyed ? $"(k.locale <> '') = ({variants})" : "k.locale = ''");
        if (keyed)
        {
            conditions.Add($"k.status = {Param(Sql.Text(query.Status))}");
        }
        if (query.TitlePattern is { } pattern)
        {
            var like = $"fold(d.doc -> 'sys' ->> 'title') LIKE fold({Param(Sql.Text(pattern))}) ESCAPE '\\'";
            conditions.Add($"(EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = k.entry_id AND {like}) OR EXISTS (SELECT 1 FROM draft_documents d WHERE d.entry_id = k.entry_id AND d.layer_id = {Param(Sql.Uuid(Guid.Empty))} AND {like}))");
        }
        var title = query.Sort == EntrySorts.Title;
        var column = query.Sort == EntrySorts.CreatedAt ? "ke.created_at" : !title ? "k.edited_at" : keyed && query.Locale is null ? "k.default_title_key" : "k.title_key";
        var compare = query.Descending ? "<" : ">";
        if (query.After is { } after)
        {
            var id = Param(Sql.Uuid(after.Id));
            conditions.Add(!title ? $"({column}, k.entry_id) {compare} ({Param(Sql.Time(after.At))}, {id})"
                : after.Title is { Length: > 0 } last ? $"({column} IS NULL OR ({column}, k.entry_id) {compare} ({Param(Sql.Text(last))}, {id}))"
                : $"({column} IS NULL AND k.entry_id {compare} {id})");
        }
        var direction = query.Descending ? "DESC" : "ASC";
        const string edits = """
            SELECT w.{0} FROM (
                SELECT d.updated_at AS at, d.updated_by AS by FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NULL
                UNION ALL
                SELECT v.created_at, v.actor FROM parts p JOIN versions v ON v.id = p.published_version_id WHERE p.entry_id = e.id
            ) w ORDER BY w.at DESC LIMIT 1
            """;
        return await ListAsync(
            $"""
            WITH page AS (
                SELECT DISTINCT k.entry_id AS id, {column} AS sort_key FROM entry_find_keys k JOIN entries ke ON ke.id = k.entry_id
                WHERE {string.Join(" AND ", conditions)}
                ORDER BY {column} {direction} NULLS LAST, k.entry_id {direction} LIMIT {Param(Sql.Int(query.Limit))}
            )
            SELECT e.id, e.created_at, coalesce(({edits.Replace("{0}", "at", StringComparison.Ordinal)}), e.created_at), coalesce(({edits.Replace("{0}", "by", StringComparison.Ordinal)}), e.created_by),
                   {(title ? "page.sort_key" : "NULL")},
                   (SELECT min(c.publish_at) FROM changesets c WHERE c.state = 'scheduled'
                      AND (c.id IN (SELECT d.changeset_id FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NOT NULL)
                           OR c.id IN (SELECT ch.changeset_id FROM changes ch WHERE ch.entry_id = e.id)))
            FROM page JOIN entries e ON e.id = page.id
            ORDER BY page.sort_key {direction} NULLS LAST, page.id {direction}
            """,
            r => new EntryFindRow(r.GetGuid(0), r.GetTime(1), r.GetTime(2), r.GetActor(3), r.GetText(4), r.GetTimeOrNull(5)), ct, [.. parameters]).ConfigureAwait(false);
    }
}
