using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using Aronia.Query;
using Aronia.Schema;
using SortKey = Aronia.Query.SortKey;

namespace Aronia.Postgres;

/// <summary>
/// Compiles a <see cref="DocumentQuery"/> to explicit SQL over the documents of its source. Content fields are read
/// with the same expressions the schema plans index (<c>doc -> 'fields' -> 'key'</c>, partial on the type), and type
/// and field keys are inlined (they are manifest identifiers, ARN0008), so the planner matches the partial expression
/// indexes. Values are always parameters.
/// </summary>
internal sealed class QuerySql
{
    private List<NpgsqlParameter> _parameters = [];

    private DocumentQuery? _query;

    public IReadOnlyList<NpgsqlParameter> Parameters => _parameters;

    private string Param(NpgsqlParameter parameter)
    {
        _parameters.Add(parameter);
        return Sql.ParameterName(_parameters.Count);
    }

    /// <summary>
    /// A filter as storage's other statements compile it (<see cref="Compile"/>, the same field expressions and the
    /// stack's ancestor walk), with its parameters added to <paramref name="parameters"/> after theirs: search applies a
    /// listing's <c>where</c> to its documents with it.
    /// </summary>
    public static string CompileWhere(Predicate where, ReadSource source, string siteId, List<NpgsqlParameter> parameters)
    {
        ArgumentNullException.ThrowIfNull(where);
        ArgumentNullException.ThrowIfNull(parameters);
        var sql = new QuerySql
        {
            _query = new DocumentQuery(source, siteId, [], null, where, [], null, 1),
            _parameters = parameters,
        };
        return $"({sql.Predicate(where)})";
    }

    /// <summary>
    /// The relation documents are read from: the published documents, or for a preview stack the published documents and
    /// the stack's layers, the highest layer's row per (site, entry, locale) (docs/spec/05-storage.md#read-model-query-api).
    /// A stack reads as the published documents no layer has a row for (an anti-join, so the published branch keeps its
    /// indexes and sort order), plus the layers' rows, the highest per key with tombstones winning and then dropped.
    /// Conditions on the site, the locale and the type reach both branches. Layer ids are UUIDs, inlined as an array
    /// literal so the relation can sit in any statement. <c>priority</c> is 0 for a published row.
    /// </summary>
    public static string Relation(ReadSource source) => source switch
    {
        PublishedSource => "(SELECT pd.*, 0::bigint AS priority FROM published_documents pd)",
        StackSource stack => $"""
            (SELECT pd.site_id, pd.entry_id, pd.locale, pd.type, pd.visibility, pd.doc, pd.head, pd.published_at, pd.sort_keys, 0::bigint AS priority
             FROM published_documents pd
             WHERE NOT EXISTS (SELECT 1 FROM draft_documents x WHERE x.layer_id = ANY({Layers(stack)}) AND x.entry_id = pd.entry_id AND x.locale = pd.locale
                               AND x.site_id IS NOT DISTINCT FROM pd.site_id){StoredAnti(stack)}
             UNION ALL
             SELECT top.site_id, top.entry_id, top.locale, top.type, top.visibility, top.doc, top.head, top.published_at, top.sort_keys, top.priority FROM (
                 SELECT DISTINCT ON (dd.site_id, dd.entry_id, dd.locale, dd.type) dd.site_id, dd.entry_id, dd.locale, dd.type, dd.visibility, dd.doc, dd.head, dd.published_at,
                        dd.sort_keys, dd.tombstone, layer.n AS priority
                 FROM draft_documents dd JOIN unnest({Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON dd.layer_id = layer.id
                 ORDER BY dd.site_id, dd.entry_id, dd.locale, dd.type, layer.n DESC
             ) top WHERE NOT top.tombstone{OverlaidDocuments(stack)})
            """,
        _ => throw new NotSupportedException($"The read source {source.GetType().Name} isn't supported."),
    };

    /// <summary>
    /// A stored version overlay (ADR 0037) replaces published rows, not drafted ones: the published branch leaves its keys out too
    /// (through <c>overlay_documents_key</c>, as a layer's are left out through <c>draft_documents_key</c>).
    /// </summary>
    private static string StoredAnti(StackSource stack) => stack.Overlay?.Stored is { } layer
        ? $"""

                   AND NOT EXISTS (SELECT 1 FROM overlay_documents v WHERE v.layer_id = {Layer(layer)} AND v.entry_id = pd.entry_id AND v.locale = pd.locale
                                   AND v.site_id IS NOT DISTINCT FROM pd.site_id)
            """
        : "";

    /// <summary>A layer id as a literal.</summary>
    public static string Layer(Guid layer) => "'" + layer.ToString("D", CultureInfo.InvariantCulture) + "'::uuid";

    /// <summary>
    /// A stack's overlay documents (ADR 0013): they replace the layers' rows of their keys (keys every layer branch
    /// already excludes from the published branch, since the overlay only merges drafted keys).
    /// </summary>
    private static string OverlaidDocuments(StackSource stack)
    {
        if (stack.Overlay is not { HasDocuments: true } overlay)
        {
            return "";
        }
        var relation = OverlayDocuments(overlay);
        return $"""

                 AND NOT EXISTS (SELECT 1 FROM {relation} WHERE o.entry_id = top.entry_id AND o.locale = top.locale AND o.site_id IS NOT DISTINCT FROM top.site_id)
             UNION ALL
             SELECT o.site_id, o.entry_id, o.locale, o.type, o.visibility, o.doc, o.head, o.published_at, o.sort_keys, o.priority FROM {relation} WHERE NOT o.tombstone
            """;
    }

    /// <summary>
    /// The overlay's documents as a relation <c>o</c>. They travel inside the statement as base64 JSON (no quotes, no
    /// <c>$n</c>), so the relation can sit in any statement whatever its parameters, and content can't break out of it.
    /// </summary>
    public static string OverlayDocuments(StackOverlay overlay) => overlay.Stored is { } stored
        ? $"(SELECT s.site_id, s.entry_id, s.locale, s.type, s.visibility, s.tombstone, s.doc, s.head, s.published_at, s.sort_keys, 1::bigint AS priority FROM overlay_documents s WHERE s.layer_id = {Layer(stored)}) AS o"
        : $"(SELECT r.*, document_head(r.doc) AS head FROM jsonb_to_recordset({Json(overlay.Documents, (w, d) =>
        {
            w.WriteString("site_id", d.SiteId);
            w.WriteString("entry_id", d.EntryId);
            w.WriteString("locale", d.Locale);
            w.WriteString("type", d.Type);
            w.WriteString("visibility", d.Visibility);
            w.WriteBoolean("tombstone", d.Tombstone);
            w.WritePropertyName("doc");
            w.WriteRawValue(d.DocumentJson);
            if (d.PublishedAt is { } at)
            {
                w.WriteString("published_at", at);
            }
            w.WritePropertyName("sort_keys");
            if (d.SortKeysJson is { } keys)
            {
                w.WriteRawValue(keys);
            }
            else
            {
                w.WriteNullValue();
            }
            w.WriteNumber("priority", d.Priority);
        })}) AS r(site_id text, entry_id uuid, locale text, type text, visibility text, tombstone boolean, doc jsonb, published_at timestamptz, sort_keys jsonb, priority bigint)) AS o";

    /// <summary>The overlay's routes as a relation <c>o</c> (see <see cref="OverlayDocuments"/>).</summary>
    public static string OverlayRoutes(StackOverlay overlay) => overlay.Stored is { } stored
        ? $"(SELECT s.site_id, s.locale, s.entry_id, s.path, s.anchor_key, s.anchor_entry_id, s.anchor_path FROM overlay_routes s WHERE s.layer_id = {Layer(stored)}) AS o"
        : $"jsonb_to_recordset({Json(overlay.Routes, (w, r) =>
        {
            w.WriteString("site_id", r.SiteId);
            w.WriteString("locale", r.Locale);
            w.WriteString("entry_id", r.EntryId);
            w.WriteString("path", r.Path);
            w.WriteString("anchor_key", r.AnchorKey);
            if (r.AnchorEntryId is { } anchor)
            {
                w.WriteString("anchor_entry_id", anchor);
            }
            w.WriteString("anchor_path", r.AnchorPath);
        })}) AS o(site_id text, locale text, entry_id uuid, path text, anchor_key text, anchor_entry_id uuid, anchor_path text)";

    private static string Json<T>(IEnumerable<T> rows, Action<System.Text.Json.Utf8JsonWriter, T> write)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var row in rows)
            {
                writer.WriteStartObject();
                write(writer, row);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return $"convert_from(decode('{Convert.ToBase64String(buffer.WrittenSpan)}', 'base64'), 'UTF8')::jsonb";
    }

    /// <summary>A stack's layers as an array literal (bottom first).</summary>
    public static string Layers(StackSource stack) =>
        "'{" + string.Join(",", stack.Layers.Select(l => l.ToString("D", CultureInfo.InvariantCulture))) + "}'::uuid[]";

    /// <summary>The page query (one more row than the limit, to know whether there is a next page) and, with count, the count query.</summary>
    public static (string Page, string? Count, IReadOnlyList<NpgsqlParameter> Parameters) Compile(DocumentQuery query)
    {
        var sql = new QuerySql { _query = query };
        var from = sql.From(query);
        var where = query.Where is null ? "true" : sql.Predicate(query.Where);
        var filter = query.Visibility is { } seen ? where + SearchSql.VisibilityFilter("d.visibility", sql.Param(Sql.TextArray(seen))) : where;
        string? count = query.Count ? $"SELECT count(*) FROM {from} WHERE {filter}" : null;

        var keys = query.Sort.Select(Sort).ToList();
        var limit = sql.Param(Sql.Int(query.Limit + 1));
        var offset = query.Offset > 0 ? sql.Param(Sql.Int(query.Offset)) : null;
        var document = DocumentCutSql.Text("d", "d.type", query.Fields, sql.Param);
        var select = new StringBuilder("SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, " + document);
        foreach (var key in keys)
        {
            select.Append(", ").Append(key.Expression).Append("::text");
        }
        var order = string.Join(", ", keys.Select(k => k.Expression + (k.Descending ? " DESC" : " ASC")).Append("d.entry_id ASC"));
        // Sorted and cut first, then written out: Postgres makes a statement's select list before it sorts, so a sort no index
        // gives would otherwise write out, and detoast, every matching document to return a page.
        // The two shapes of a page (DocumentQuery.RangeTypes): merged from index ranges, or read as one statement over all of them.
        var page = query.RangeTypes is { } types
            ? sql.Merged(query, types, keys, filter, order, limit, offset, select.ToString())
            : $"{select} FROM (SELECT d.* FROM {from} WHERE {filter} AND {(query.After is { } at ? sql.Keyset(keys, at.Values, at.EntryId) : "true")} "
                + $"ORDER BY {order} LIMIT {limit}{(offset is null ? "" : " OFFSET " + offset)}) d ORDER BY {order}";
        return (page, count, sql.Parameters);
    }

    /// <summary>
    /// A page merged from the index ranges it is in (<see cref="DocumentQuery.RangeTypes"/>). A later locale of the chain gives the entries with no
    /// document in an earlier one, whatever the filter or the reader makes of that one: the variant is chosen first. The filter then applies to the
    /// chosen variants, so the top of the union is the top of each locale's own. A later locale is read only up to the key of the row that filled the
    /// page from the earlier ones, so a site translated whole doesn't read the other locales through. A range that is mostly shadowed, hidden or
    /// filtered away is read until it has given its page or ends: at most once, with one key probe for each row the filter and the reader keep.
    /// </summary>
    private string Merged(DocumentQuery query, IReadOnlyList<string> types, IReadOnlyList<SortExpression> keys, string filter, string order, string limit,
        string? offset, string select)
    {
        var site = Param(Sql.Text(query.SiteId));
        string[] scopes = query.SiteScopedOnly ? [$"= {site}"] : [$"= {site}", "IS NULL"];
        var locales = query.Chain.Select(l => Param(Sql.Text(l))).ToList();
        var after = query.After is { } position ? After(keys, position) : [new Part("true", Holds.Any)];
        // The shared documents' range names its site_id in its order, though it is null in all of them: Postgres takes a column out of an index's
        // order for "= value" but not for IS NULL, and would read the range whole and sort it. The direction is the one the index is read in.
        var shared = $"d.site_id {(keys[0].Descending == keys[0].DescendingIndex ? "ASC" : "DESC")}, ";
        var reach = Param(Sql.Long(query.Reach));
        var skip = offset is null ? "" : " OFFSET " + offset;
        var full = locales.Count > 1 ? Param(Sql.Long((long)query.Offset + query.Limit)) : "";
        List<string> Ranges(int i, string? filled, bool page = false) =>
        [
            .. from type in types
            from scope in scopes
            from part in after
            from bound in filled is null ? ["true"] : Until(keys[0], filled, part.Holds)
            // OFFSET 0 keeps the probe a probe: as a join, the planner may read every document of the earlier locales first.
            let shadowed = i == 0 ? "" : $" AND NOT EXISTS (SELECT 1 FROM published_documents x WHERE x.site_id {scope} AND x.entry_id = d.entry_id "
                + $"AND x.locale IN ({string.Join(", ", locales.Take(i))}) OFFSET 0)"
            select $"(SELECT d.* FROM published_documents d WHERE d.site_id {scope} AND d.locale = {locales[i]} AND d.type = {Literal(type)} "
                + $"AND {filter} AND {part.Sql} AND {bound}{shadowed} ORDER BY {(scope == "IS NULL" ? shared : "")}{order} LIMIT {(page ? limit : reach)}{(page ? skip : "")})",
        ];
        string Union(IReadOnlyList<string> ranges, string cut, string? pageOffset) => ranges.Count == 1 ? $"SELECT * FROM {ranges[0]} d"
            : $"SELECT * FROM ({string.Join(" UNION ALL ", ranges.Select(r => r[0] == '(' ? r : $"SELECT * FROM {r}"))}) d ORDER BY {order} LIMIT {cut}"
                + (pageOffset is null ? "" : " OFFSET " + pageOffset);
        string rows;
        var ctes = new List<string>();
        if (locales.Count == 1)
        {
            // One range needs no union to skip rows: its own select gives the page.
            var single = types.Count == 1 && scopes.Length == 1 && after.Count == 1;
            var ranges = Ranges(0, null, single);
            rows = ranges.Count == 1 ? ranges[0] : $"({Union(ranges, limit, offset)})";
        }
        else
        {
            for (var i = 0; i < locales.Count; i++)
            {
                if (i > 0)
                {
                    var earlier = string.Join(" UNION ALL ", Enumerable.Range(0, i).Select(n => $"SELECT * FROM c{n}"));
                    ctes.Add($"f{i} AS MATERIALIZED (SELECT {keys[0].Expression} AS k FROM ({earlier}) d ORDER BY {order} OFFSET {full} LIMIT 1)");
                }
                ctes.Add($"c{i} AS MATERIALIZED ({Union(Ranges(i, i > 0 ? $"f{i}" : null), reach, null)})");
            }
            rows = $"({Union([.. locales.Select((_, n) => $"c{n}")], limit, offset)})";
        }
        var with = ctes.Count == 0 ? "" : $"WITH {string.Join(",\n", ctes)}\n";
        return $"{with}{select} FROM {rows} d ORDER BY {order}";
    }

    /// <summary>
    /// The rows after the previous page's last one as parts that are each one index range: those tied with it on the first sort key (and after it on
    /// the others), those after that key's value, and those without a value where they come after.
    /// </summary>
    private List<Part> After(IReadOnlyList<SortExpression> keys, KeysetPosition after)
    {
        var key = keys[0];
        var rest = Keyset([.. keys.Skip(1)], [.. after.Values.Skip(1)], after.EntryId);
        if (after.Values[0] is not { } value)
        {
            var tied = $"{key.Expression} IS NULL AND {rest}";
            return key.Descending ? [new(tied, Holds.Tied), new($"{key.Expression} IS NOT NULL", Holds.Values)] : [new(tied, Holds.Tied)];
        }
        var p = Value(value, key);
        List<Part> parts = [new($"{key.Expression} = {p} AND {rest}", Holds.Tied), new($"{key.Expression} {(key.Descending ? "<" : ">")} {p}", Holds.Values)];
        if (!key.Descending && !key.NeverNull)
        {
            parts.Add(new($"{key.Expression} IS NULL", Holds.NoValues));
        }
        return parts;
    }

    /// <summary>One index range of a page's rows, and what they hold of the first sort key, which says what bounds them (<see cref="Until"/>).</summary>
    private sealed record Part(string Sql, Holds Holds);

    private enum Holds
    {
        Any,

        /// <summary>The value the cursor has (or none, as it): never after the row that fills the page.</summary>
        Tied,
        Values,
        NoValues,
    }

    /// <summary>
    /// What of a later locale can still be on the page, given <paramref name="filled"/>, which has the first key of the row that filled it from the
    /// earlier ones (or no row, when they didn't). Ranges of their own, since an index range can't end at "or",
    /// but only those that can hold a row of the part: each is a scan to plan.
    /// </summary>
    private static List<string> Until(SortExpression key, string filled, Holds part)
    {
        if (part == Holds.Tied)
        {
            return ["true"];
        }
        var (e, end) = (key.Expression, $"(SELECT k FROM {filled})");
        if (key.NeverNull)
        {
            return [key.Descending ? $"{e} >= coalesce({end}, '-infinity')" : $"{e} <= coalesce({end}, 'infinity')"];
        }
        return (key.Descending, part) switch
        {
            (true, Holds.Values) => [$"{e} >= {end}", $"NOT EXISTS (SELECT 1 FROM {filled})"],
            (true, _) => [$"{e} >= {end}", $"{e} IS NULL AND EXISTS (SELECT 1 FROM {filled})", $"NOT EXISTS (SELECT 1 FROM {filled})"],
            (false, Holds.NoValues) => [$"{end} IS NULL"],
            (false, _) => [$"{e} <= {end}", $"{end} IS NULL"],
        };
    }

    /// <summary>
    /// The counts of a field's values: every match grouped, so it costs what reading the matches costs (no index holds the
    /// groups). A reference's target is looked up once per target, as a stub's is (<see cref="Referenced"/>): the first
    /// document of the chain, and whether the reader sees that one.
    /// </summary>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) CompileCounts(ValueCountQuery counts)
    {
        var query = counts.Documents;
        var chain = counts.ReferenceChain ?? query.Chain;
        var sql = new QuerySql { _query = query };
        var from = sql.From(query);
        var where = query.Where is null ? "true" : sql.Predicate(query.Where);
        var seen = query.Visibility is { } visibility ? sql.Param(Sql.TextArray(visibility)) : null;
        string Seen(string column) => seen is null ? "" : SearchSql.VisibilityFilter(column, seen);
        var field = counts.IsList || counts.IsReference
            ? ByType(counts.AppliedKeysByType, counts.Field.AppliedKey, k => DocumentSql.Field(k))
            : ByType(counts.AppliedKeysByType, counts.Field.AppliedKey, k => DocumentSql.Scalar(k));
        var value = counts.IsList ? "i.value" : field;
        var items = counts.IsList ? $" CROSS JOIN LATERAL jsonb_array_elements(CASE jsonb_typeof({field}) WHEN 'array' THEN {field} END) AS i(value)" : "";
        if (counts.IsReference)
        {
            value = $"({value} ->> 'id')::uuid";
        }
        var groups = $"""
            SELECT {value} AS value, count({(counts.IsList ? "DISTINCT d.entry_id" : "*")}) AS n
            FROM {from}{items} WHERE {where}{Seen("d.visibility")} AND {value} IS NOT NULL GROUP BY 1
            """;
        var limit = sql.Param(Sql.Int(query.Limit + 1));
        if (!counts.IsReference)
        {
            return ($"SELECT g.value::text, g.n FROM ({groups}) g WHERE g.value <> 'null'::jsonb ORDER BY g.n DESC, g.value::text COLLATE \"C\" LIMIT {limit}", sql.Parameters);
        }
        return ($"""
            SELECT to_jsonb(g.value)::text, g.n FROM ({groups}) g
            JOIN LATERAL (
                SELECT pd.visibility FROM {Relation(query.Source)} pd
                JOIN unnest({sql.Param(Sql.TextArray(chain))}::text[]) WITH ORDINALITY AS chain(locale, n) ON chain.locale = pd.locale
                WHERE pd.entry_id = g.value AND (pd.site_id = {sql.Param(Sql.Text(query.SiteId))} OR pd.site_id IS NULL)
                ORDER BY chain.n, pd.site_id NULLS LAST LIMIT 1
            ) t ON true{Seen("t.visibility")}
            ORDER BY g.n DESC, g.value LIMIT {limit}
            """, sql.Parameters);
    }

    /// <summary>
    /// The documents of the site (site-scoped and shared) of the queried types. With one locale, a plain scan (so the
    /// listing and expression indexes apply); with a fallback chain, the first locale of the chain that has a document,
    /// per entry (entry fallback: a listing in nb shows an entry live only in en, in en).
    /// </summary>
    private string From(DocumentQuery query)
    {
        var relation = Relation(query.Source);
        var site = Param(Sql.Text(query.SiteId));
        // Built with the column's qualifier directly: type keys are inlined literals, so rewriting the clause afterwards
        // would rewrite them too (a type named 'prototype').
        string SiteCondition(string q) => query.SiteScopedOnly ? $"{q}site_id = {site}" : $"({q}site_id = {site} OR {q}site_id IS NULL)";
        var ids = query.EntryIds is { } entryIds ? Param(Sql.UuidArray(entryIds)) : null;
        string Types(string q) => (query.Types is { Count: > 0 } list ? $" AND {q}type IN (" + string.Join(", ", list.Select(Literal)) + ")" : "")
            + (ids is null ? "" : $" AND {q}entry_id = ANY({ids})");
        if (query.Chain.Count == 1)
        {
            var locale = Param(Sql.Text(query.Chain[0]));
            return $"(SELECT * FROM {relation} r WHERE {SiteCondition("r.")} AND r.locale = {locale}{Types("r.")}) d";
        }
        var chain = Param(Sql.TextArray(query.Chain));
        return $"""
            (SELECT DISTINCT ON (pd.entry_id) pd.*
             FROM {relation} pd JOIN unnest({chain}::text[]) WITH ORDINALITY AS chain(locale, n) ON chain.locale = pd.locale
             WHERE {SiteCondition("pd.")}{Types("pd.")}
             ORDER BY pd.entry_id, chain.n) d
            """;
    }

    private static string Literal(string identifier) => DocumentSql.Literal(identifier);

    /// <summary>
    /// A content field's stored expression, by the document's type when the queried types hold the field under different
    /// applied keys (an older host's renamed field on one type); otherwise exactly the expression of its applied key.
    /// </summary>
    private static string ByType(IReadOnlyDictionary<string, string>? keys, string key, Func<string, string> shape) =>
        keys is null ? shape(key) : "(CASE d.type " + string.Join(" ", keys.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"WHEN {DocumentSql.Literal(p.Key)} THEN {shape(p.Value)}")) + " ELSE NULL END)";

    private static string FieldExpression(QueryField field) => ByType(field.AppliedKeysByType, field.Content!.AppliedKey, k => DocumentSql.Field(k));

    private static string ScalarExpression(QueryField field) => ByType(field.AppliedKeysByType, field.Content!.AppliedKey, k => DocumentSql.Scalar(k));

    private sealed record SortExpression(string Expression, string Cast, bool Descending, bool NeverNull = false, bool DescendingIndex = false);

    private static SortExpression Sort(SortKey key) => key.Field.System switch
    {
        SystemField.PublishedAt => new("d.published_at", "timestamptz", key.Descending, NeverNull: true, DescendingIndex: true),
        SystemField.UpdatedAt => new("((d.head -> 'sys' ->> 'updatedAt')::timestamptz)", "timestamptz", key.Descending),
        SystemField.CreatedAt => new("((d.head -> 'sys' ->> 'createdAt')::timestamptz)", "timestamptz", key.Descending),
        SystemField.FirstPublishedAt => new("((d.head -> 'sys' ->> 'firstPublishedAt')::timestamptz)", "timestamptz", key.Descending),
        SystemField.Title => new(DocumentSql.SortKey("sys.title", "d"), "text", key.Descending),
        null => key.Field.Content is { SortsByKey: true } field
            ? new(ByType(key.Field.AppliedKeysByType, field.AppliedKey, k => DocumentSql.SortKey(k, "d")), "text", key.Descending)
            : new(ScalarExpression(key.Field), "jsonb", key.Descending),
        _ => throw new InvalidOperationException($"'{key.Field.Name}' isn't sortable."),
    };

    /// <summary>
    /// Rows after the previous page's last row, in the sort order: <c>(k1 after v1) OR (k1 = v1 AND k2 after v2) … OR
    /// (all equal AND id &gt; last id)</c>. NULLs sort last ascending and first descending (Postgres's defaults, which
    /// btree scans give in both directions).
    /// </summary>
    private string Keyset(IReadOnlyList<SortExpression> keys, IReadOnlyList<string?> values, Guid entryId)
    {
        if (values.Count != keys.Count)
        {
            throw new InvalidOperationException("The keyset position doesn't match the sort.");
        }
        var alternatives = new List<string>();
        var equal = new List<string>();
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            string greater;
            string same;
            if (values[i] is not { } value)
            {
                greater = key.Descending ? $"{key.Expression} IS NOT NULL" : "false";
                same = $"{key.Expression} IS NULL";
            }
            else
            {
                var p = Value(value, key);
                greater = key.Descending ? $"{key.Expression} < {p}" : $"({key.Expression} > {p} OR {key.Expression} IS NULL)";
                same = $"{key.Expression} = {p}";
            }
            alternatives.Add(equal.Count == 0 ? greater : "(" + string.Join(" AND ", equal) + " AND " + greater + ")");
            equal.Add(same);
        }
        var id = Param(Sql.Uuid(entryId));
        alternatives.Add("(" + string.Join(" AND ", equal.Append($"d.entry_id > {id}")) + ")");
        return "(" + string.Join(" OR ", alternatives) + ")";
    }

    private string Value(string value, SortExpression key) => Param(new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlDbType.Text }) + "::" + key.Cast;

    /// <summary>
    /// Whether a query filters by <c>ancestor</c>. Its estimate can jump above what it reads from two ancestor terms on
    /// (1 190 to 678 224 at 20 000 pages), so Postgres would compile the statement for seconds, and with enough terms the
    /// read ended in <c>queryTimeout</c>. A preview stack's ancestor walk is estimated high too. Ancestor filters
    /// therefore run without JIT.
    /// </summary>
    public static bool FiltersByAncestor(DocumentQuery query)
    {
        static bool Walks(Predicate? predicate) => predicate switch
        {
            AllOf all => all.Items.Any(Walks),
            AnyOf any => any.Items.Any(Walks),
            NotPredicate not => Walks(not.Item),
            Comparison comparison => comparison.Field.System == SystemField.Ancestor,
            _ => false,
        };
        return Walks(query.Where);
    }

    /// <summary>
    /// Whether a query filters by <c>startsWith</c> or <c>containsText</c>. Their case folding and normalization
    /// reads every entry of the type, and its estimate can reach Postgres' JIT threshold at size, so it runs without JIT
    /// as ancestor filters do.
    /// </summary>
    public static bool FiltersByText(DocumentQuery query)
    {
        static bool Walks(Predicate? predicate) => predicate switch
        {
            AllOf all => all.Items.Any(Walks),
            AnyOf any => any.Items.Any(Walks),
            NotPredicate not => Walks(not.Item),
            Comparison comparison => comparison.Operator is "startsWith" or "containsText",
            _ => false,
        };
        return Walks(query.Where);
    }

    private string Predicate(Predicate predicate) => predicate switch
    {
        AllOf all => all.Items.Count == 0 ? "true" : "(" + string.Join(" AND ", all.Items.Select(Predicate)) + ")",
        AnyOf any => any.Items.Count == 0 ? "false" : "(" + string.Join(" OR ", any.Items.Select(Predicate)) + ")",
        NotPredicate not => "NOT coalesce(" + Predicate(not.Item) + ", false)",
        Comparison comparison => comparison.Field.System is { } system ? SystemComparison(system, comparison) : ContentComparison(comparison),
        _ => throw new InvalidOperationException("Unknown predicate."),
    };

    private string ContentComparison(Comparison c)
    {
        var field = c.Field.Content!;
        var values = c.Values;
        switch (field.Kind)
        {
            case FieldKind.Ref or FieldKind.Asset:
            {
                var e = FieldExpression(c.Field);
                // Containment on {"id": …} uses the field's GIN index.
                string Has(JsonNode? v) => $"{e} @> {Param(Sql.Jsonb(new JsonObject { ["id"] = v?.DeepClone() }))}";
                return c.Operator switch
                {
                    "eq" => Has(values[0]),
                    "ne" => $"NOT coalesce({Has(values[0])}, false)",
                    "in" => "(" + string.Join(" OR ", values.Select(Has)) + ")",
                    "nin" => "NOT coalesce(" + string.Join(" OR ", values.Select(Has)) + ", false)",
                    "exists" => Exists(e, (bool)values[0]!, list: false),
                    _ => throw new InvalidOperationException(c.Operator),
                };
            }
            case FieldKind.Refs or FieldKind.List:
            {
                var e = FieldExpression(c.Field);
                if (c.Operator == "exists")
                {
                    return Exists(e, (bool)values[0]!, list: true);
                }
                var items = new JsonArray([.. values.Select(v => field.Kind == FieldKind.Refs ? new JsonObject { ["id"] = v?.DeepClone() } : v?.DeepClone())]);
                return $"{e} @> {Param(Sql.Jsonb(items))}";
            }
            default:
            {
                var e = ScalarExpression(c.Field);
                string Value(JsonNode? v) => Param(Sql.Jsonb(v?.ToJsonString() ?? "null"));
                return c.Operator switch
                {
                    "eq" => $"{e} = {Value(values[0])}",
                    "ne" => $"{e} IS DISTINCT FROM {Value(values[0])}",
                    "in" => $"{e} = ANY({Param(JsonbArray(values))})",
                    "nin" => $"({e} IS NULL OR NOT ({e} = ANY({Param(JsonbArray(values))})))",
                    "gt" => $"{e} > {Value(values[0])}",
                    "gte" => $"{e} >= {Value(values[0])}",
                    "lt" => $"{e} < {Value(values[0])}",
                    "lte" => $"{e} <= {Value(values[0])}",
                    "startsWith" => $"starts_with({Folded($"{e} #>> '{{}}'")}, {Folded(Param(Sql.Text((string?)values[0])))})",
                    "containsText" => $"strpos({Folded($"{e} #>> '{{}}'")}, {Folded(Param(Sql.Text((string?)values[0])))}) > 0",
                    "match" => Match($"coalesce({e} #>> '{{}}', '')", (string?)values[0] ?? ""),
                    "exists" => (bool)values[0]! ? $"{e} IS NOT NULL" : $"{e} IS NULL",
                    _ => throw new InvalidOperationException(c.Operator),
                };
            }
        }
    }

    /// <summary>
    /// The text-fold rule of <c>startsWith</c> and <c>containsText</c>: <c>NFC(simple case fold(NFC(x)))</c>,
    /// in Postgres 18's own Unicode data. <c>pg_c_utf8</c> keeps the folding independent of the database's locale.
    /// </summary>
    private static string Folded(string expression) =>
        $"normalize(casefold(normalize({expression}, NFC) COLLATE \"pg_c_utf8\"), NFC)";

    /// <summary>The text-search configuration of a document's locale (<c>locales.fts_config</c>; <c>simple</c> for a locale without one).</summary>
    public const string LocaleConfig = "coalesce((SELECT l.fts_config FROM locales l WHERE l.code = d.locale), 'simple'::regconfig)";

    /// <summary>Full-text <c>match</c>: the text against a web-search query (quoted phrases, or, -word) in the document locale's configuration.</summary>
    private string Match(string text, string query) =>
        $"to_tsvector({LocaleConfig}, {text}) @@ websearch_to_tsquery({LocaleConfig}, {Param(Sql.Text(query))})";

    private static NpgsqlParameter JsonbArray(IReadOnlyList<JsonNode?> values) =>
        new() { Value = values.Select(v => v?.ToJsonString() ?? "null").ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb };

    private static string Exists(string e, bool exists, bool list)
    {
        var present = list ? $"({e} IS NOT NULL AND {e} NOT IN ('null'::jsonb, '[]'::jsonb))" : $"({e} IS NOT NULL AND {e} <> 'null'::jsonb)";
        return exists ? present : $"NOT {present}";
    }

    /// <summary>
    /// The pages below <paramref name="ancestor"/> in the tree publishing a stack would leave (06, stack semantics), as
    /// parent, trees and breadcrumbs read it, computed once, top down, level by level. A page's children are the published
    /// placements below it that no layer drafts (a range of the sibling index, by site and parent) and the stack's drafted
    /// tree pages whose parent it is. Those are read once (each entry's highest row, or the overlay's) into one JSON
    /// object from parent to children, so each page of the walk finds its drafted children with a key look-up, not a
    /// scan of every drafted row. The ancestor counts only when its own parents, walked up through the same documents,
    /// reach a root: a page in a cycle the layers' moves make together (each move accepted on its own, the stack
    /// unpublishable) is in no tree, so it is no page's ancestor and nothing is below it. Every entry has one parent
    /// here, so both walks end without a depth limit (the pages seen guard them).
    /// </summary>
    private static string StackDescendants(StackSource stack, string ancestor, string site)
    {
        var relation = Relation(stack);
        return $"""
            WITH RECURSIVE up(id, seen) AS (
                SELECT {ancestor}::uuid, ARRAY[]::uuid[]
                UNION ALL
                SELECT parent.id, up.seen || up.id
                FROM up JOIN LATERAL (SELECT (sd.head -> 'sys' ->> 'parent')::uuid AS id FROM {relation} sd
                                      WHERE sd.entry_id = up.id AND sd.site_id = {site} ORDER BY sd.priority DESC LIMIT 1) parent ON true
                WHERE up.id IS NOT NULL AND NOT up.id = ANY(up.seen)
            ),
            drafted(children) AS MATERIALIZED (
                SELECT coalesce(jsonb_object_agg(e.parent, e.ids), jsonb_build_object()) FROM (
                    SELECT t.parent, jsonb_agg(t.entry_id) AS ids FROM (
                        SELECT DISTINCT ON (sd.entry_id) sd.entry_id, sd.head -> 'sys' ->> 'parent' AS parent FROM {relation} sd
                        WHERE sd.priority > 0 AND sd.site_id = {site} ORDER BY sd.entry_id, sd.priority DESC
                    ) t WHERE t.parent IS NOT NULL GROUP BY t.parent
                ) e
            ),
            down(id, seen) AS (
                SELECT {ancestor}::uuid, ARRAY[{ancestor}::uuid] WHERE EXISTS (SELECT 1 FROM up WHERE up.id IS NULL)
                UNION ALL
                SELECT c.id, down.seen || c.id
                FROM down CROSS JOIN LATERAL (
                    SELECT p.entry_id AS id FROM placements p
                    WHERE p.site_id = {site} AND p.parent_id = down.id
                      AND NOT EXISTS (SELECT 1 FROM draft_documents x WHERE x.layer_id = ANY({Layers(stack)}) AND x.entry_id = p.entry_id)
                    UNION ALL
                    SELECT k.id::uuid FROM drafted dr, jsonb_array_elements_text(dr.children -> down.id::text) AS k(id)
                ) c
                WHERE NOT c.id = ANY(down.seen)
            )
            SELECT id FROM down WHERE id <> {ancestor}::uuid
            """;
    }

    private string SystemComparison(SystemField system, Comparison c)
    {
        if (c.Operator == "exists")
        {
            var flag = (bool)c.Values[0]!;
            var present = system switch
            {
                SystemField.Parent => "(d.head -> 'sys' ->> 'parent') IS NOT NULL",
                _ => throw new InvalidOperationException($"'{c.Field.Name}' doesn't take exists."),
            };
            return flag ? present : $"NOT ({present})";
        }
        var texts = c.Values.Select(v => (string?)v).ToList();
        switch (system)
        {
            case SystemField.Type or SystemField.Locale or SystemField.Parent:
            {
                var e = system switch { SystemField.Type => "d.type", SystemField.Locale => "d.locale", _ => "(d.head -> 'sys' ->> 'parent')" };
                return c.Operator switch
                {
                    "eq" => $"{e} = {Param(Sql.Text(texts[0]))}",
                    "ne" => $"{e} IS DISTINCT FROM {Param(Sql.Text(texts[0]))}",
                    "in" => $"{e} = ANY({Param(Sql.TextArray(texts!))})",
                    "nin" => $"({e} IS NULL OR NOT ({e} = ANY({Param(Sql.TextArray(texts!))})))",
                    _ => throw new InvalidOperationException(c.Operator),
                };
            }
            case SystemField.Id:
            {
                // The entry's own id: compared as a uuid, so the id set reaches the relation's entry_id indexes.
                var ids = texts.Select(t => Guid.Parse(t!)).ToList();
                return c.Operator switch
                {
                    "eq" => $"d.entry_id = {Param(Sql.Uuid(ids[0]))}",
                    "ne" => $"d.entry_id <> {Param(Sql.Uuid(ids[0]))}",
                    "in" => $"d.entry_id = ANY({Param(Sql.UuidArray(ids))})",
                    "nin" => $"NOT (d.entry_id = ANY({Param(Sql.UuidArray(ids))}))",
                    _ => throw new InvalidOperationException(c.Operator),
                };
            }
            case SystemField.Ancestor:
            {
                var ancestor = Param(Sql.Uuid(Guid.Parse(texts[0]!)));
                if (_query?.Source is not StackSource stack)
                {
                    // Published: the placements' materialised tree paths.
                    return $"""
                        EXISTS (SELECT 1 FROM placements p JOIN placements a ON a.entry_id = {ancestor}
                                WHERE p.entry_id = d.entry_id AND p.tree_path LIKE a.tree_path || '/%')
                        """;
                }
                return $"d.entry_id IN ({StackDescendants(stack, ancestor, Param(Sql.Text(_query.SiteId)))})";
            }
            default:
            {
                var e = Sort(new SortKey(c.Field, false)).Expression;
                var p = Param(Sql.Time(DateTimeOffset.Parse(texts[0]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)));
                return c.Operator switch
                {
                    "eq" => $"{e} = {p}",
                    "ne" => $"{e} IS DISTINCT FROM {p}",
                    "gt" => $"{e} > {p}",
                    "gte" => $"{e} >= {p}",
                    "lt" => $"{e} < {p}",
                    "lte" => $"{e} <= {p}",
                    _ => throw new InvalidOperationException(c.Operator),
                };
            }
        }
    }
}
