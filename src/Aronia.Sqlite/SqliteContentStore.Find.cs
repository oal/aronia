using Aronia.Content;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Json;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteContentStore
{
    /// <summary>The title of an entry the changeset drafts but has no draft document of in <paramref name="at"/>, read by SQLite.</summary>
    private static string UnprojectedTitle(string at, string changeset, string titleFields) => $"""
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

    /// <summary>The keys of the unprojected titles a changeset's title sort reads, in one statement and made in C#.</summary>
    private async ValueTask<string> ReadTitleKeysAsync(EntryFindQuery query, CancellationToken ct)
    {
        var rows = await ListAsync(
            $"""
            WITH members AS MATERIALIZED (
                SELECT d.entry_id FROM drafts d WHERE d.changeset_id = $1
                UNION SELECT ch.entry_id FROM changes ch WHERE ch.changeset_id = $1
                UNION SELECT dd.entry_id FROM draft_documents dd WHERE dd.layer_id = $1
                UNION SELECT e.id FROM entries e WHERE e.created_in = $1
            ),
            targets AS MATERIALIZED (
                SELECT e.id, e.type,
                       coalesce((SELECT s.default_locale FROM sites s WHERE s.id = e.site_id),
                                (SELECT s.default_locale FROM sites s WHERE s.ordinal IS NOT NULL ORDER BY s.ordinal LIMIT 1)) AS site_locale
                FROM members m JOIN entries e ON e.id = m.entry_id
            ),
            locales AS MATERIALIZED (
                SELECT DISTINCT locale FROM (
                    SELECT p.locale AS locale FROM parts p WHERE p.entry_id IN (SELECT id FROM targets) AND p.locale <> ''
                    UNION SELECT site_locale FROM targets WHERE site_locale IS NOT NULL
                    UNION SELECT $2 WHERE $2 IS NOT NULL
                    UNION SELECT dd.locale FROM draft_documents dd WHERE dd.layer_id = $1 AND dd.entry_id IN (SELECT id FROM targets) AND dd.locale <> ''
                    UNION SELECT pd.locale FROM published_documents pd WHERE pd.entry_id IN (SELECT id FROM targets) AND pd.locale <> ''
                )
            )
            SELECT x.entry_id, x.locale, x.title FROM (
                SELECT e.id AS entry_id, l.locale, {UnprojectedTitle("l.locale", "$1", "$3")} AS title
                FROM targets e CROSS JOIN locales l
                WHERE EXISTS (SELECT 1 FROM drafts td WHERE td.entry_id = e.id AND td.changeset_id = $1)
                  AND NOT EXISTS (SELECT 1 FROM draft_documents dd WHERE dd.layer_id = $1 AND dd.entry_id = e.id AND (l.locale = '' OR dd.locale = l.locale))
            ) x WHERE x.title IS NOT NULL
            """,
            r => (Id: r.GetGuid(0), Locale: r.GetString(1), Title: r.GetText(2)), ct,
            Sql.Uuid(query.Changeset), Sql.Text(query.TitleLocale), Sql.Text(new JsonArray([.. query.TitleFields.Select(f => (JsonNode)new JsonArray(JsonValue.Create(f.Type), JsonValue.Create(f.Field)))]).ToJsonString())).ConfigureAwait(false);
        var keys = new JsonArray();
        foreach (var (id, locale, title) in rows)
        {
            if (title is not null && DocumentSortKeys.TitleKey(title, locale) is { } key)
            {
                keys.Add((JsonNode)new JsonArray(JsonValue.Create(id.ToString()), JsonValue.Create(locale), JsonValue.Create(key)));
            }
        }
        return keys.ToJsonString();
    }

    /// <summary>
    /// <c>entries.find</c> over <c>entry_find_keys</c>: the shared rows, or in a changeset's view the published rows of the
    /// entries it doesn't touch and the changeset's own entries, whose keys are computed here.
    /// </summary>
    public async ValueTask<IReadOnlyList<EntryFindRow>> FindEntriesAsync(EntryFindQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await RefreshFindKeysAsync(ct).ConfigureAwait(false);
        var titleKeysJson = query.Sort == EntrySorts.Title && query.Changeset is not null
            ? await ReadTitleKeysAsync(query, ct).ConfigureAwait(false)
            : "[]";
        var parameters = new List<SqliteParameter>();
        string Param(SqliteParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var changeset = query.Changeset is null ? null : Param(Sql.Uuid(query.Changeset));
        var variantTypes = Param(Sql.TextArray(query.VariantTypes));
        var keyed = query.Status is "draft" or "published" or "changed";
        var title = query.Sort == EntrySorts.Title;
        var titleKeysParam = title && changeset is not null ? Param(Sql.Text(titleKeysJson)) : null;
        var direction = query.Descending ? "DESC" : "ASC";
        var limit = Param(Sql.Int(query.Limit));
        // The entries the search index finds, read once: the walk asks this list, not the index for each row.
        var worded = Session.Read(db => SearchSql.Worded(db, query, Param), ct);

        // The filters both kinds of rows share, on the entry's columns under an alias.
        string Entry(string row)
        {
            var id = row == "e" ? "e.id" : $"{row}.entry_id";
            var conditions = new List<string> { $"{row}.lifecycle = {Param(Sql.Text(query.Deleted ? "deleted" : "active"))}" };
            if (query.Types is { } types)
            {
                // One type as a value: SQLite reads an index's range in its order only where the columns before it have one value each.
                conditions.Add(types is { Count: 1 }
                    ? $"{row}.type = {Param(Sql.Text(types.First()))}"
                    : $"{row}.type IN (SELECT value FROM json_each({Param(Sql.TextArray(types))}))");
            }
            if (query.SiteId is { } site)
            {
                conditions.Add($"{row}.site_id = {Param(Sql.Text(site))}");
            }
            if (query.ReadableSites is { } readable)
            {
                conditions.Add($"({row}.site_id IS NULL OR {row}.site_id IN (SELECT value FROM json_each({Param(Sql.TextArray(readable))})))");
            }
            if (query.Under is not null)
            {
                conditions.Add($"{id} IN (SELECT u.entry_id FROM under u)");
            }
            if (query.PublishUntilFailed is { } failed)
            {
                conditions.Add($"{(failed ? "" : "NOT ")}EXISTS (SELECT 1 FROM parts fp WHERE fp.entry_id = {id} AND fp.publish_until IS NOT NULL AND fp.publish_until_failure IS NOT NULL)");
            }
            return string.Join(" AND ", conditions);
        }
        string Titled(string id, string? unprojected)
        {
            if (query.TitlePatterns is not { } patterns)
            {
                return "true";
            }
            // One parameter for all of them: a condition for each would make an expression deeper than SQLite takes.
            var list = Param(Sql.TextArray(patterns));
            string Like(string text) => query.EveryPattern
                ? $"NOT EXISTS (SELECT 1 FROM json_each({list}) tp WHERE coalesce(fold({text}) NOT LIKE fold(tp.value) ESCAPE '\\', true))"
                : $"EXISTS (SELECT 1 FROM json_each({list}) tp WHERE fold({text}) LIKE fold(tp.value) ESCAPE '\\')";
            var sharedLayer = Param(Sql.Uuid(SharedLayer));
            var directLayer = changeset ?? sharedLayer;
            const string title = "coalesce(d.head -> 'sys' ->> 'title', '')";
            return $"""
                ({(worded is null ? "" : $"{id} IN (SELECT w.entry_id FROM worded w) OR ")}EXISTS (SELECT 1 FROM draft_documents d
                         WHERE d.entry_id = {id} AND d.layer_id = {directLayer} AND NOT d.tombstone AND {Like(title)})
                 OR EXISTS (SELECT 1 FROM published_documents d
                            WHERE d.entry_id = {id} AND {Like(title)}
                              AND NOT EXISTS (SELECT 1 FROM draft_documents x
                                              WHERE x.entry_id = {id} AND x.layer_id = {directLayer} AND x.locale = d.locale AND NOT x.tombstone))
                 {(changeset is null ? "" : $"""
                 OR EXISTS (SELECT 1 FROM draft_documents d
                            WHERE d.entry_id = {id} AND d.layer_id = {sharedLayer} AND NOT d.tombstone AND {Like(title)} AND {ReadsShared(id)}
                              AND NOT EXISTS (SELECT 1 FROM draft_documents x
                                              WHERE x.entry_id = {id} AND x.layer_id = {changeset} AND x.locale = d.locale AND NOT x.tombstone)
                              AND NOT EXISTS (SELECT 1 FROM published_documents x WHERE x.entry_id = {id} AND x.locale = d.locale))
                 """)}
                 {(unprojected is null ? "" : $"OR EXISTS (SELECT 1 FROM drafts ud WHERE ud.entry_id = {id} AND ud.changeset_id = {changeset} AND {Like(unprojected)})")})
                """;
        }
        // In a changeset's view, whether an entry reads from its shared draft: the changeset holds no draft of it, records neither
        // its deletion nor its unpublishing, and it was never published.
        string ReadsShared(string id) => $"""
            NOT EXISTS (SELECT 1 FROM drafts x WHERE x.entry_id = {id} AND x.changeset_id = {changeset})
            AND NOT EXISTS (SELECT 1 FROM changes xc WHERE xc.entry_id = {id} AND xc.changeset_id = {changeset} AND xc.kind IN ('delete', 'unpublish'))
            AND EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = {id} AND pi.locale = '' AND pi.first_published_at IS NULL)
            """;
        // A blob field's media type, as the layer has it.
        string HasMediaType(string id)
        {
            if (query.MediaTypePattern is not { } pattern)
            {
                return "true";
            }
            var shared = changeset is null ? "" : $"LEFT JOIN drafts sd ON sd.entry_id = p.entry_id AND sd.locale = p.locale AND sd.changeset_id IS NULL AND {ReadsShared("p.entry_id")}";
            return $"""
                EXISTS (SELECT 1 FROM parts p
                        LEFT JOIN versions v ON v.id = p.published_version_id
                        LEFT JOIN drafts d ON d.entry_id = p.entry_id AND d.locale = p.locale AND d.changeset_id IS {changeset ?? "NULL"}
                        {shared}
                        CROSS JOIN json_each({Param(Sql.TextArray(query.BlobFields))}) AS bf
                        WHERE p.entry_id = {id}
                          AND fold(CASE {(changeset is null ? "" : "WHEN sd.entry_id IS NOT NULL THEN sd.data")}
                                        WHEN d.entry_id IS NOT NULL AND (v.id IS NULL OR bf.value IN (SELECT value FROM json_each(d.changed_fields))) THEN d.data
                                        ELSE v.data END -> bf.value ->> 'mediaType') LIKE {Param(Sql.Text(pattern))} ESCAPE '\')
                """;
        }
        // Scheduled: the entries scheduled changesets change, in the locale asked for or in all of them.
        var ofScheduled = "";
        if (query.Status == "scheduled")
        {
            var (inDraft, inChange) = query.Locale is null ? ("", "") : ($" AND d.locale IN ({Param(Sql.Text(query.Locale))}, '')", $" AND (ch.locale IS NULL OR ch.locale = {Sql.ParameterName(parameters.Count)})");
            ofScheduled = $"""
                scheduled AS MATERIALIZED (
                    SELECT d.entry_id FROM changesets c JOIN drafts d ON d.changeset_id = c.id WHERE c.state = 'scheduled'{inDraft}
                    UNION SELECT ch.entry_id FROM changesets c JOIN changes ch ON ch.changeset_id = c.id WHERE c.state = 'scheduled'{inChange}
                ),
                """;
        }
        string Scheduled(string id) => ofScheduled == "" ? "true" : $"{id} IN (SELECT s.entry_id FROM scheduled s)";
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
            : keyed ? $"(k.locale <> '') = ({variants})"
            // The entries' own rows. Written out, entry_find_keys_view_edited has them of every type in the order of their last edit.
            // With types asked for, a range of each type's own index has no other type's rows to pass over: SQLite doesn't see that the
            // concatenation is what the other index is of (it would see it of a parameter, whose value it looks at).
            : query.Types is null ? "k.locale = ''" : "k.locale = '' || ''";
        if (keyed)
        {
            rows += $" AND k.status = {Param(Sql.Text(query.Status))}";
        }
        // Who last wrote each part in the view is in the keys (the rows' editor): a row of the entry has it, not the row listed here.
        // Compared with a value where an index begins with what is asked for: SQLite looks up none by a bare "k.shared". A status or a
        // locale of every type has no such index, and is read from the table: a comparison there has SQLite go through a whole index
        // and look up each row.
        var indexed = query.Types is not null || (query.Locale is null && !keyed);
        var view = (changeset is null, indexed) switch { (true, true) => "k.shared = 1", (false, true) => "k.shared = 0", (true, false) => "k.shared", _ => "NOT k.shared" };
        var edited = query.EditedBy is not { } editor ? "true"
            : $"k.entry_id IN (SELECT k.entry_id FROM entry_find_keys k WHERE k.editor = {Param(Sql.Text(editor))} AND {view})";
        var column = query.Sort == EntrySorts.CreatedAt ? "ke.created_at" : !title ? "k.edited_at" : keyed && query.Locale is null ? "k.default_title_key" : "k.title_key";
        // Each of some types' newest, from the index that has them in that order. The planner takes the indexes by title and by last edit
        // for the same (they differ after the locale), and by title every row of the types is read.
        var ranges = query is { Sort: EntrySorts.UpdatedAt, Types.Count: > 1, Status: null, Locale: null, EditedBy: null, Under: null } ? " INDEXED BY entry_find_keys_edited" : "";
        var page = $"""
            SELECT * FROM (
                SELECT DISTINCT k.entry_id AS id, {column} AS sort_key FROM entry_find_keys k{ranges}{(query.Sort == EntrySorts.CreatedAt ? " JOIN entries ke ON ke.id = k.entry_id" : "")}
                WHERE {view}{(changeset is null ? "" : " AND k.entry_id NOT IN (SELECT m.entry_id FROM members m)")}
                  AND {Entry("k")} AND {rows} AND {Scheduled("k.entry_id")} AND {edited} AND {Titled("k.entry_id", null)} AND {HasMediaType("k.entry_id")} AND {Position(column, "k.entry_id")}
                ORDER BY {column} {direction} NULLS LAST, k.entry_id {direction} LIMIT {limit})
            """;
        // The pages under others in the layer: GetTreeChildrenAsync's ranges, with a changeset's creates and moves where they
        // put them (a move over a create), as sites.tree reads both.
        var ofParent = "";
        if (query.Under is { } under)
        {
            var (pages, inSite) = (Param(Sql.UuidArray(under.Pages)), Param(Sql.Text(under.Site)));
            // The same three places a page can be under another in, from the table or list of the pages above.
            string Children(string above) => $"""
                SELECT p.entry_id FROM {above} JOIN placements p ON p.parent_id = up.entry_id WHERE p.site_id = {inSite}{Elsewhere("p.entry_id")}
                UNION
                SELECT k.entry_id FROM {above} JOIN entry_find_keys k ON k.tree_parent = up.entry_id
                WHERE k.site_id = {inSite} AND k.lifecycle = 'active'{Elsewhere("k.entry_id")}
                {(changeset is null ? "" : $"UNION SELECT m.entry_id FROM {above} JOIN placed m ON m.parent = up.entry_id")}
                """;
            string Elsewhere(string id) => changeset is null ? "" : $" AND {id} NOT IN (SELECT m.entry_id FROM placed m)";
            ofParent = $"""
                {(changeset is null ? "" : $"""
                placed AS MATERIALIZED (
                    SELECT ch.entry_id, ch.payload ->> 'parent' AS parent FROM changes ch
                    WHERE ch.changeset_id = {changeset} AND (ch.kind = 'move' OR (ch.kind = 'create'
                      AND NOT EXISTS (SELECT 1 FROM changes mv WHERE mv.changeset_id = ch.changeset_id AND mv.entry_id = ch.entry_id AND mv.kind = 'move')))
                ),
                """)}
                under AS MATERIALIZED (
                    {(under.Deep ? $"""
                    WITH RECURSIVE down(entry_id) AS (
                        SELECT value FROM json_each({pages})
                        UNION {Children("down up")}
                    )
                    SELECT d.entry_id FROM down d
                    """ : Children($"(SELECT value AS entry_id FROM json_each({pages})) up"))}
                ),
                """;
        }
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
                {(title ? $"title_keys AS MATERIALIZED (SELECT value ->> 0 AS entry_id, value ->> 1 AS locale, value ->> 2 AS key FROM json_each({titleKeysParam}))," : "")}
                """;
            page += "\nUNION ALL\n" + OwnEntries();
        }
        return await ListAsync(
            $"""
            WITH {(worded is null ? "" : $"worded AS MATERIALIZED ({worded}),")}
            {ofScheduled}
            {ofParent}
            {with}
            page AS ({page})
            SELECT e.id, e.created_at, coalesce(({LastEdit("at || w.by")}), e.created_at || e.created_by),
                   {(title ? "page.sort_key" : "NULL")},
                   (SELECT min(c.publish_at) FROM changesets c WHERE c.state = 'scheduled'
                      AND (c.id IN (SELECT d.changeset_id FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NOT NULL)
                           OR c.id IN (SELECT ch.changeset_id FROM changes ch WHERE ch.entry_id = e.id)))
            FROM page JOIN entries e ON e.id = page.id
            ORDER BY page.sort_key {direction} NULLS LAST, page.id {direction} LIMIT {limit}
            """,
            r =>
            {
                var edit = r.GetString(2);
                var by = edit.IndexOf('{', StringComparison.Ordinal);
                return new EntryFindRow(r.GetGuid(0), r.GetTime(1), Sql.ReadTime(edit[..by]), JsonSerializer.Deserialize(edit.AsSpan(by), AroniaJson.Context.ActorRef)!, r.GetText(3), r.GetTimeOrNull(4));
            }, ct, [.. parameters]).ConfigureAwait(false);

        // The entry's (e) newest draft in the layer or published version: when, by whom, or both in one text (a time, then an object),
        // so that a row asks once.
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
            var sites = new JsonObject(query.DefaultLocales.Select(s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value)));
            var standard = $"coalesce({Param(Sql.Jsonb(sites))} ->> e.site_id, {Param(Sql.Text(query.SharedDefaultLocale))})";
            var titleFields = Param(Sql.Jsonb(new JsonArray([.. query.TitleFields.Select(f => new JsonArray(f.Type, f.Field))])));
            // The locale the entry is summarised in: the one asked for when the type has variants, its default when it has
            // a variant there in the view, else the first it has. A type without variants uses its default locale.
            var requested = query.TitleLocale is null ? "NULL"
                : $"(CASE WHEN e.type IN (SELECT value FROM json_each({variantTypes})) THEN {Param(Sql.Text(query.TitleLocale))} END)";
            var locale = $"""
                coalesce({requested},
                    (SELECT p.locale FROM parts p
                     WHERE p.entry_id = e.id AND p.locale <> '' AND e.type IN (SELECT value FROM json_each({variantTypes}))
                       AND (p.published_version_id IS NOT NULL
                            OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = p.locale AND (d.changeset_id = {changeset} OR (d.changeset_id IS NULL AND {ReadsShared("e.id")}))))
                     ORDER BY p.locale = {standard} DESC, p.locale LIMIT 1),
                    {standard})
                """;
            // The title of an entry the changeset drafts but has no draft document of in the locale: the first title field with text,
            // each from the variant, else the invariant part, as the changeset has it.
            string Unprojected(string at) => UnprojectedTitle(at, changeset!, titleFields);
            var key = query.Sort switch
            {
                EntrySorts.CreatedAt => "e.created_at",
                EntrySorts.Title => $"""
                    CASE
                        WHEN EXISTS (SELECT 1 FROM draft_documents dd
                              WHERE dd.layer_id = {changeset} AND dd.entry_id = e.id AND dd.locale = e.title_locale AND NOT dd.tombstone)
                        THEN (SELECT nullif(dd.sort_keys ->> '$."sys.title"', '!!') FROM draft_documents dd
                              WHERE dd.layer_id = {changeset} AND dd.entry_id = e.id AND dd.locale = e.title_locale AND NOT dd.tombstone
                              ORDER BY dd.site_id NULLS LAST LIMIT 1)
                        WHEN EXISTS (SELECT 1 FROM published_documents pd
                              WHERE pd.entry_id = e.id AND pd.locale = e.title_locale)
                        THEN (SELECT nullif(pd.sort_keys ->> '$."sys.title"', '!!') FROM published_documents pd
                              WHERE pd.entry_id = e.id AND pd.locale = e.title_locale ORDER BY pd.site_id NULLS LAST LIMIT 1)
                        WHEN EXISTS (SELECT 1 FROM draft_documents dd
                              WHERE {ReadsShared("e.id")} AND dd.layer_id = {shared} AND dd.entry_id = e.id AND dd.locale = e.title_locale AND NOT dd.tombstone)
                        THEN (SELECT nullif(dd.sort_keys ->> '$."sys.title"', '!!') FROM draft_documents dd
                              WHERE {ReadsShared("e.id")} AND dd.layer_id = {shared} AND dd.entry_id = e.id AND dd.locale = e.title_locale AND NOT dd.tombstone
                              ORDER BY dd.site_id NULLS LAST LIMIT 1)
                        ELSE (SELECT tk.key FROM title_keys tk WHERE tk.entry_id = e.id AND tk.locale = e.title_locale)
                    END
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
            var editedHere = query.EditedBy is not { } who ? "true" : $"""
                (EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id = {changeset} AND d.updated_by ->> 'id' = {Param(Sql.Text(who))})
                 OR EXISTS (SELECT 1 FROM parts p JOIN versions v ON v.id = p.published_version_id
                            WHERE p.entry_id = e.id AND v.actor ->> 'id' = {Sql.ParameterName(parameters.Count)}
                              AND NOT EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = p.entry_id AND d.locale = p.locale AND d.changeset_id = {changeset})))
                """;
            return $"""
                SELECT * FROM (SELECT * FROM (
                    SELECT e.id, {key} AS sort_key FROM (
                        SELECT e.*, {(title ? locale : "NULL")} AS title_locale FROM members m JOIN entries e ON e.id = m.entry_id WHERE e.created_in IS NULL OR e.created_in = {changeset}) e
                    WHERE {Entry("e")} AND {present} AND {Scheduled("e.id")} AND {editedHere}
                      AND {Titled("e.id", Unprojected("ud.locale"))} AND {HasMediaType("e.id")}
                ) own WHERE {Position("own.sort_key", "own.id")}
                ORDER BY own.sort_key {direction} NULLS LAST, own.id {direction} LIMIT {limit})
                """;
        }
    }

    public ValueTask<IReadOnlyList<EntrySearchRow>> SearchEntriesAsync(EntrySearchQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Session.Read(db => SearchSql.Entries(db, query), ct));
    }
}
