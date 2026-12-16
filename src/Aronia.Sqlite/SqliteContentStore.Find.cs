using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteContentStore
{
    /// <summary>
    /// <c>entries.find</c> over <c>entry_find_keys</c>: the shared rows, or in a changeset's view the published rows of the
    /// entries it doesn't touch and the changeset's own entries, whose keys are computed here. Scheduled entries, the
    /// editor and the media type aren't written yet.
    /// </summary>
    public async ValueTask<IReadOnlyList<EntryFindRow>> FindEntriesAsync(EntryFindQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Status == "scheduled" || query.EditedBy is not null || query.MediaTypePattern is not null)
        {
            throw new NotSupportedException("FindEntriesAsync with status=scheduled, editedBy or a media type isn't written for SQLite yet (docs/plans/sqlite.md).");
        }
        await RefreshFindKeysAsync(ct).ConfigureAwait(false);
        var parameters = new List<SqliteParameter>();
        string Param(SqliteParameter p)
        {
            parameters.Add(p);
            return "$" + parameters.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var changeset = query.Changeset is null ? null : Param(Sql.Uuid(query.Changeset));
        var variantTypes = Param(Sql.TextArray(query.VariantTypes));
        var keyed = query.Status is "draft" or "published" or "changed";
        var title = query.Sort == EntrySorts.Title;
        var direction = query.Descending ? "DESC" : "ASC";
        var limit = Param(Sql.Int(query.Limit));

        // The filters both kinds of rows share, on the entry's columns under an alias.
        string Entry(string row)
        {
            var conditions = new List<string> { $"{row}.lifecycle = {Param(Sql.Text(query.Deleted ? "deleted" : "active"))}" };
            if (query.Types is { } types)
            {
                conditions.Add($"{row}.type IN (SELECT value FROM json_each({Param(Sql.TextArray(types))}))");
            }
            if (query.SiteId is { } site)
            {
                conditions.Add($"{row}.site_id = {Param(Sql.Text(site))}");
            }
            if (query.ReadableSites is { } readable)
            {
                conditions.Add($"({row}.site_id IS NULL OR {row}.site_id IN (SELECT value FROM json_each({Param(Sql.TextArray(readable))})))");
            }
            return string.Join(" AND ", conditions);
        }
        string Titled(string id, string? unprojected)
        {
            if (query.TitlePattern is not { } pattern)
            {
                return "true";
            }
            var like = $"LIKE fold({Param(Sql.Text(pattern))}) ESCAPE '\\'";
            var layers = $"d.layer_id IN ({Param(Sql.Uuid(SharedLayer))}, {changeset ?? "''"})";
            return $"""
                (EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = {id} AND fold(d.doc -> 'sys' ->> 'title') {like})
                 OR EXISTS (SELECT 1 FROM draft_documents d WHERE d.entry_id = {id} AND {layers} AND fold(d.doc -> 'sys' ->> 'title') {like})
                 {(unprojected is null ? "" : $"OR EXISTS (SELECT 1 FROM drafts ud WHERE ud.entry_id = {id} AND ud.changeset_id = {changeset} AND fold({unprojected}) {like})")})
                """;
        }
        string Position(string key, string id)
        {
            var compare = query.Descending ? "<" : ">";
            return query.After is not { } after ? "true"
                : !title ? $"({key}, {id}) {compare} ({Param(Sql.Time(after.At))}, {Param(Sql.Uuid(after.Id))})"
                : after.Title is { Length: > 0 } last ? $"({key} IS NULL OR ({key}, {id}) {compare} ({Param(Sql.Text(last))}, {Param(Sql.Uuid(after.Id))}))"
                : $"({key} IS NULL AND {id} {compare} {Param(Sql.Uuid(after.Id))})";
        }
        // A type without variants is in a locale when its site has it.
        string InLocale(string row, string locale) =>
            $"({row}.site_id IS NULL OR {row}.site_id IN (SELECT value FROM json_each({Param(Sql.TextArray(query.SitesWithLocale))}))) AND {locale} = ''";

        var variants = $"k.type IN (SELECT value FROM json_each({variantTypes}))";
        var rows = query.Locale is { } wanted
            ? $"((k.locale = {Param(Sql.Text(wanted))} AND {variants}) OR (NOT {variants} AND {InLocale("k", "k.locale")}))"
            : keyed ? $"(k.locale <> '') = ({variants})" : "k.locale = ''";
        if (keyed)
        {
            rows += $" AND k.status = {Param(Sql.Text(query.Status))}";
        }
        var column = query.Sort == EntrySorts.CreatedAt ? "ke.created_at" : !title ? "k.edited_at" : keyed && query.Locale is null ? "k.default_title_key" : "k.title_key";
        var page = $"""
            SELECT * FROM (
                SELECT DISTINCT k.entry_id AS id, {column} AS sort_key FROM entry_find_keys k JOIN entries ke ON ke.id = k.entry_id
                WHERE {(changeset is null ? "k.shared" : "NOT k.shared AND k.entry_id NOT IN (SELECT m.entry_id FROM members m)")}
                  AND {Entry("k")} AND {rows} AND {Titled("k.entry_id", null)} AND {Position(column, "k.entry_id")}
                ORDER BY {column} {direction} NULLS LAST, k.entry_id {direction} LIMIT {limit})
            """;
        var with = "";
        if (changeset is not null)
        {
            with = $"""
                members AS MATERIALIZED (
                    SELECT d.entry_id FROM drafts d WHERE d.changeset_id = {changeset}
                    UNION SELECT ch.entry_id FROM changes ch WHERE ch.changeset_id = {changeset}
                    UNION SELECT dd.entry_id FROM draft_documents dd WHERE dd.layer_id = {changeset}
                    UNION SELECT e.id FROM entries e WHERE e.created_in = {changeset}
                ),
                """;
            page += "\nUNION ALL\n" + OwnEntries();
        }
        return await ListAsync(
            $"""
            WITH {with}
            page AS ({page})
            SELECT e.id, e.created_at, coalesce(({LastEdit("at")}), e.created_at), coalesce(({LastEdit("by")}), e.created_by),
                   {(title ? "page.sort_key" : "NULL")},
                   (SELECT min(c.publish_at) FROM changesets c WHERE c.state = 'scheduled'
                      AND (c.id IN (SELECT d.changeset_id FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NOT NULL)
                           OR c.id IN (SELECT ch.changeset_id FROM changes ch WHERE ch.entry_id = e.id)))
            FROM page JOIN entries e ON e.id = page.id
            ORDER BY page.sort_key {direction} NULLS LAST, page.id {direction} LIMIT {limit}
            """,
            r => new EntryFindRow(r.GetGuid(0), r.GetTime(1), r.GetTime(2), r.GetActor(3), r.GetText(4), r.GetTimeOrNull(5)), ct, [.. parameters]).ConfigureAwait(false);

        // The entry's (e) newest draft in the layer or published version.
        string LastEdit(string what) => $"""
            SELECT w.{what} FROM (
                SELECT d.updated_at AS at, d.updated_by AS by FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id IS {changeset ?? "NULL"}
                UNION ALL
                SELECT v.created_at, v.actor FROM parts p JOIN versions v ON v.id = p.published_version_id WHERE p.entry_id = e.id
            ) w ORDER BY w.at DESC LIMIT 1
            """;

        // The changeset's own entries, in its view (the Postgres provider's FindWalk).
        string OwnEntries()
        {
            var shared = Param(Sql.Uuid(SharedLayer));
            var readsShared = $"""
                NOT EXISTS (SELECT 1 FROM drafts x WHERE x.entry_id = e.id AND x.changeset_id = {changeset})
                AND NOT EXISTS (SELECT 1 FROM changes xc WHERE xc.entry_id = e.id AND xc.changeset_id = {changeset} AND xc.kind IN ('delete', 'unpublish'))
                AND EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = e.id AND pi.locale = '' AND pi.first_published_at IS NULL)
                """;
            var sites = new JsonObject(query.DefaultLocales.Select(s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value)));
            var standard = $"coalesce({Param(Sql.Jsonb(sites))} ->> e.site_id, {Param(Sql.Text(query.SharedDefaultLocale))})";
            var titleFields = Param(Sql.Jsonb(new JsonArray([.. query.TitleFields.Select(f => new JsonArray(f.Type, f.Field))])));
            // The locale the entry is summarised in: the one asked for, its default when it has a variant there in the view, else the first it has.
            var locale = $"""
                coalesce({Param(Sql.Text(query.TitleLocale))},
                    (SELECT p.locale FROM parts p
                     WHERE p.entry_id = e.id AND p.locale <> '' AND e.type IN (SELECT value FROM json_each({variantTypes}))
                       AND (p.published_version_id IS NOT NULL
                            OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = p.locale AND (d.changeset_id = {changeset} OR (d.changeset_id IS NULL AND {readsShared}))))
                     ORDER BY p.locale = {standard} DESC, p.locale LIMIT 1),
                    {standard})
                """;
            // The title of an entry the changeset drafts but has no draft document of in the locale: the first title field with text,
            // each from the variant, else the invariant part, as the changeset has it.
            string Unprojected(string at) => $"""
                (SELECT tv.value FROM (
                    SELECT tf.key AS n, (
                        SELECT CASE WHEN json_type(held.data -> (tf.value ->> 1)) = 'text' THEN held.data ->> (tf.value ->> 1) END FROM (
                            SELECT tp.locale, CASE WHEN tf.value ->> 1 IN (SELECT value FROM json_each(td.changed_fields)) THEN td.data
                                                   WHEN tp.published_version_id IS NOT NULL THEN (SELECT v.data FROM versions v WHERE v.id = tp.published_version_id)
                                                   ELSE (SELECT v.data FROM versions v WHERE v.entry_id = tp.entry_id AND v.locale = tp.locale AND v.kind = 'published'
                                                         ORDER BY v.number DESC LIMIT 1) END AS data
                            FROM parts tp LEFT JOIN drafts td ON td.entry_id = tp.entry_id AND td.locale = tp.locale AND td.changeset_id = {changeset}
                            WHERE tp.entry_id = e.id AND tp.locale IN ({at}, '')
                        ) held WHERE held.data -> (tf.value ->> 1) IS NOT NULL ORDER BY held.locale DESC LIMIT 1) AS value
                    FROM json_each({titleFields}) tf WHERE tf.value ->> 0 = e.type) tv
                 WHERE trim(tv.value, ' ' || char(9, 10, 13)) <> ''
                   AND EXISTS (SELECT 1 FROM drafts td WHERE td.entry_id = e.id AND td.changeset_id = {changeset})
                   AND NOT EXISTS (SELECT 1 FROM draft_documents dd WHERE dd.layer_id = {changeset} AND dd.entry_id = e.id AND ({at} = '' OR dd.locale = {at}))
                 ORDER BY tv.n LIMIT 1)
                """;
            var key = query.Sort switch
            {
                EntrySorts.CreatedAt => "e.created_at",
                EntrySorts.Title => $"""
                    substr(nullif(fold(coalesce(
                        (SELECT dd.doc -> 'sys' ->> 'title' FROM draft_documents dd
                         WHERE dd.layer_id = {changeset} AND dd.entry_id = e.id AND dd.locale = e.title_locale AND NOT dd.tombstone ORDER BY dd.site_id NULLS LAST LIMIT 1),
                        (SELECT pd.doc -> 'sys' ->> 'title' FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = e.title_locale ORDER BY pd.site_id NULLS LAST LIMIT 1),
                        (SELECT dd.doc -> 'sys' ->> 'title' FROM draft_documents dd
                         WHERE {readsShared} AND dd.layer_id = {shared} AND dd.entry_id = e.id AND dd.locale = e.title_locale AND NOT dd.tombstone
                         ORDER BY dd.site_id NULLS LAST LIMIT 1),
                        {Unprojected("e.title_locale")})), ''), 1, 200)
                    """,
                _ => $"coalesce(({LastEdit("at")}), e.created_at)",
            };
            var present = "true";
            if (query.Locale is not null || keyed)
            {
                var inLocale = query.Locale is { } only ? $"(p.locale = {Param(Sql.Text(only))} OR ({InLocale("e", "p.locale")}))" : "true";
                const string live = "(inv.published_version_id IS NOT NULL AND (p.locale = '' OR p.published_version_id IS NOT NULL))";
                var changed = $"EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = p.entry_id AND d.locale IN (p.locale, '') AND d.changeset_id = {changeset} AND json_array_length(d.changed_fields) > 0)";
                present = $"""
                    EXISTS (SELECT 1 FROM parts p JOIN parts inv ON inv.entry_id = p.entry_id AND inv.locale = ''
                            WHERE p.entry_id = e.id AND (p.locale <> '') = (e.type IN (SELECT value FROM json_each({variantTypes}))) AND {inLocale}
                              AND (p.locale = '' OR p.published_version_id IS NOT NULL
                                   OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = p.entry_id AND d.locale = p.locale AND d.changeset_id = {changeset}))
                              AND {query.Status switch { "draft" => "NOT " + live, "published" => $"{live} AND NOT {changed}", "changed" => $"{live} AND {changed}", _ => "true" }})
                    """;
            }
            return $"""
                SELECT * FROM (SELECT * FROM (
                    SELECT e.id, {key} AS sort_key FROM (
                        SELECT e.*, {(title ? locale : "NULL")} AS title_locale FROM members m JOIN entries e ON e.id = m.entry_id WHERE e.created_in IS NULL OR e.created_in = {changeset}) e
                    WHERE {Entry("e")} AND {present} AND {Titled("e.id", Unprojected("ud.locale"))}
                ) own WHERE {Position("own.sort_key", "own.id")}
                ORDER BY own.sort_key {direction} NULLS LAST, own.id {direction} LIMIT {limit})
                """;
        }
    }
}
