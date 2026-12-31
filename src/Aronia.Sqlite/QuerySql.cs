using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;
using SortKey = Aronia.Query.SortKey;

namespace Aronia.Sqlite;

/// <summary>
/// Compiles a <see cref="DocumentQuery"/>. Fields are read with the expressions the schema's indexes have
/// (<see cref="DocumentSql.Scalar"/>), type and field keys are literals so partial indexes match, and values are
/// parameters: JSON text, turned into SQLite's own value by <c>-&gt;&gt; '$'</c>.
/// </summary>
internal sealed class QuerySql(SqliteDb db, DocumentQuery query)
{
    /// <summary>
    /// How many pages below an ancestor are read by listing them. Below more, the listing is read in its own order and each
    /// page asked whether it is one of them: a page of it is full after few.
    /// </summary>
    private const int SmallSubtree = 1000;

    private List<SqliteParameter> _parameters = [];

    /// <summary>Whether what is compiled reads every match (a count), not the first few in order.</summary>
    private bool _whole;

    private string Param(SqliteParameter parameter)
    {
        _parameters.Add(parameter);
        return Sql.ParameterName(_parameters.Count);
    }

    /// <summary>
    /// A filter as storage's other statements compile it (<see cref="Compile"/>, the same field expressions and the
    /// stack's ancestor walk), with its parameters added to <paramref name="parameters"/> after theirs: search applies a
    /// listing's <c>where</c> to its documents with it.
    /// </summary>
    internal static string CompileWhere(SqliteDb db, Predicate where, ReadSource source, string siteId, List<SqliteParameter> parameters)
    {
        ArgumentNullException.ThrowIfNull(where);
        ArgumentNullException.ThrowIfNull(parameters);
        var sql = new QuerySql(db, new DocumentQuery(source, siteId, [], null, where, [], null, 1))
        {
            _parameters = parameters,
        };
        return $"({sql.Compile(where)})";
    }

    private string Json(JsonNode? value) => $"({Param(Sql.Text(value?.ToJsonString() ?? "null"))} ->> '$')";

    private string In(string expression, SqliteParameter array) => $"{expression} IN (SELECT value FROM json_each({Param(array)}))";

    public static (string Page, string? Count, SqliteParameter[] Parameters) Compile(SqliteDb db, DocumentQuery query) => new QuerySql(db, query).Compile();

    /// <summary>The count of a listing's matches by itself, for a page that is merged from ranges.</summary>
    public static (string Sql, SqliteParameter[] Parameters) CompileCount(SqliteDb db, DocumentQuery query)
    {
        var sql = new QuerySql(db, query);
        var (sites, rest) = sql.Conditions();
        var count = sql.Count(PreviewStack.Documents(query.Source), $"({string.Join(" OR ", sites)}){rest}");
        return (count, [.. sql._parameters]);
    }

    private string Count(string documents, string conditions)
    {
        _whole = true;
        var count = $"SELECT count(*) FROM {From(documents, conditions)} WHERE {Filter()}";
        _whole = false;
        return count;
    }

    private (string Page, string? Count, SqliteParameter[] Parameters) Compile()
    {
        var documents = PreviewStack.Documents(query.Source);
        var (sites, rest) = Conditions();
        var conditions = $"({string.Join(" OR ", sites)}){rest}";
        var count = query.Count ? Count(documents, conditions) : null;
        var filter = Filter();
        var keys = query.Sort.Select(Sort).ToList();
        var order = Order(keys);
        var limit = Param(Sql.Int(query.Limit + 1));
        var reach = Param(Sql.Long(query.Reach));
        var offset = query.Offset > 0 ? " OFFSET " + Param(Sql.Int(query.Offset)) : "";
        var document = query.Fields is null ? "d.doc" : DocumentCutSql.Expression("d", "d.type", query.Fields, Param);
        var page = $"d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document}" + string.Concat(keys.Select(k => ", " + k.Text));
        // The rows are sorted and cut first, and the page's documents written out after: SQLite makes a row's result columns
        // before it knows the row stays among the first ones, so a sort no index gives would cut every document it goes through.
        const string row = "d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.sort_keys, d.doc, d.head, d.published_at";
        var keyset = query.After is { } after ? Keyset(keys, after.Values, after.EntryId) : "true";
        string Select(string columns, string from, Part part) =>
            $"SELECT {columns} FROM {from} WHERE {filter} AND {keyset} AND {part.Condition} ORDER BY {(part.Level ? Order(keys.Skip(1)) : order)} LIMIT {reach}";
        var parts = query.Chain.Count == 1 ? Parts(keys) : [new("true")];
        var stack = query.Source is StackSource && query.Chain.Count == 1;
        string all;
        if (query.Chain.Count > 1 || (!stack && sites.Count == 1 && parts.Count == 1))
        {
            all = Select(row, From(documents, conditions), parts[0]);
        }
        else
        {
            // Each side of a stack, the site's documents and the shared ones, and each part of the order are in order and limited on
            // their own, so each reads its index from where the page starts.
            var sides = sites.Select(site => From(stack ? "published_documents" : documents, site + rest + (stack ? " AND " + PreviewStack.Untouched : ""))).ToList();
            if (stack)
            {
                sides.Add(From("stack_own_documents", conditions));
            }
            all = string.Join(" UNION ALL ", sides.SelectMany(side => parts.Select(part => $"SELECT * FROM ({Select(row, side, part)})")));
        }
        return ($"SELECT {page} FROM ({all}) d ORDER BY {order} LIMIT {limit}{offset}", count, [.. _parameters]);
    }

    /// <summary>Postgres's order of NULLs: last ascending, first descending (SQLite's own is the other way round).</summary>
    private static string Order(IEnumerable<SortExpression> by) =>
        string.Join(", ", by.Select(k => k.Expression + (k.Descending ? " DESC NULLS FIRST" : " ASC NULLS LAST")).Append("d.entry_id ASC"));

    /// <summary>
    /// A page merged from the index ranges it is in (<see cref="DocumentQuery.RangeTypes"/>): one statement per type, locale of the chain,
    /// scope and part, each in the page's order and cut at its length, and the page made of the rows they give. SQLite runs in this process,
    /// so a statement costs no round trip, and one statement over every range would be too long to keep prepared. The caller's transaction
    /// gives them one view.
    ///
    /// A later locale of the chain gives the entries with no document in an earlier one, whatever the filter or the reader makes of that one:
    /// the variant is chosen first. The filter then applies to the chosen variants, so the top of the union is the top of each locale's own.
    /// A later locale is read only up to the key of the row that filled the page from the earlier ones, so a site translated whole doesn't read
    /// the other locales through. A range that is mostly shadowed, hidden or filtered away is read until it has given its page or ends: at
    /// most once, with one key probe for each row the filter and the reader keep.
    /// </summary>
    public static List<T> ReadRanges<T>(SqliteDb db, DocumentQuery query, IReadOnlyList<string> types, Func<SqliteDataReader, T> map) =>
        new QuerySql(db, query).Ranges(types, map);

    /// <summary>
    /// Whether SQLite runs a listing as one statement instead of merged ranges. With an offset, a listing of one type, one locale and
    /// the site's own documents reads one statement: the ranges would each read up to the offset, while one statement skips the rows once.
    /// </summary>
    public static bool Merges(DocumentQuery query) =>
        query.RangeTypes is { } types && !(query.Offset > 0 && query.SiteScopedOnly && query.Chain.Count == 1 && types.Count == 1);

    private List<T> Ranges<T>(IReadOnlyList<string> types, Func<SqliteDataReader, T> map)
    {
        var filter = Filter();
        var keys = query.Sort.Select(Sort).ToList();
        var order = Order(keys);
        var limit = Param(Sql.Int(query.Limit + 1));
        var reach = Param(Sql.Long(query.Reach));
        var offset = query.Offset > 0 ? " OFFSET " + Param(Sql.Int(query.Offset)) : "";
        var site = Param(Sql.Text(query.SiteId));
        (string Where, string Key)[] scopes = query.SiteScopedOnly ? [($"d.site_id = {site}", site)] : [($"d.site_id = {site}", site), ("d.site_id IS NULL", "''")];
        var locales = query.Chain.Select(l => Param(Sql.Text(l))).ToList();
        var parts = After(keys);
        var full = Param(Sql.Long((long)query.Offset + query.Limit));
        var candidates = new SqliteParameter { Value = "[]" };
        var chosen = Param(candidates);
        // The rows of the candidates, in the page's order.
        var among = $"FROM published_documents d WHERE d.rowid IN (SELECT value FROM json_each({chosen})) ORDER BY {order}";
        var found = new List<long>();
        void Choose() => candidates.Value = "[" + string.Join(",", found) + "]";
        for (var i = 0; i < locales.Count; i++)
        {
            // The key of the row that filled the page from the earlier locales, when they did.
            var filled = false;
            string? end = null;
            if (i > 0)
            {
                Choose();
                var last = db.List($"SELECT {keys[0].Expression} {among} LIMIT 1 OFFSET {full}", r => r.IsDBNull(0) ? null : r.GetValue(0), [.. _parameters]);
                filled = last.Count > 0;
                if (filled && last[0] is { } value)
                {
                    end = Param(new SqliteParameter { Value = value });
                }
            }
            var shadowed = i == 0 ? "" : " AND NOT EXISTS (SELECT 1 FROM published_documents x WHERE coalesce(x.site_id, '') = {0} AND x.entry_id = d.entry_id "
                + $"AND x.locale IN ({string.Join(", ", locales.Take(i))}))";
            foreach (var part in parts)
            {
                if (Until(keys[0], part, filled, end) is not { } until)
                {
                    continue;
                }
                foreach (var type in types)
                {
                    foreach (var scope in scopes)
                    {
                        found.AddRange(db.List(
                            $"SELECT d.rowid FROM published_documents d WHERE {scope.Where} AND d.locale = {locales[i]} AND d.type = {DocumentSql.Literal(type)} "
                            + $"AND {filter} AND {part.Condition}{until}{string.Format(CultureInfo.InvariantCulture, shadowed, scope.Key)} "
                            + $"ORDER BY {(part.Level ? Order(keys.Skip(1)) : order)} LIMIT {reach}", r => r.GetInt64(0), [.. _parameters]));
                    }
                }
            }
            if (found.Count > query.Reach)
            {
                Choose();
                found = db.List($"SELECT d.rowid {among} LIMIT {reach}", r => r.GetInt64(0), [.. _parameters]);
            }
        }
        Choose();
        var document = query.Fields is null ? "d.doc" : DocumentCutSql.Expression("d", "d.type", query.Fields, Param);
        var page = $"d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document}" + string.Concat(keys.Select(k => ", " + k.Text));
        return db.List($"SELECT {page} {among} LIMIT {limit}{offset}", map, [.. _parameters]);
    }

    /// <summary>
    /// The rows after the previous page's last one, or all of them, as parts that are each one index range: those with a value for the first
    /// key and those without one, and after a row, those tied with it on that key (and after it on the others) before those after its value.
    /// </summary>
    private List<Part> After(List<SortExpression> keys)
    {
        var key = keys[0];
        var present = new Part(Present(key));
        var missing = new Part($"{key.Expression} IS NULL", Level: true, Missing: true);
        var nullable = key.Expression != System(SystemField.PublishedAt);
        if (query.After is not { } after)
        {
            return nullable ? [present, missing] : [new("true")];
        }
        if (after.Values.Count != keys.Count)
        {
            throw new InvalidOperationException("The keyset position doesn't match the sort.");
        }
        var rest = Keyset([.. keys.Skip(1)], [.. after.Values.Skip(1)], after.EntryId);
        if (after.Values[0] is not { } value)
        {
            var tied = new Part($"{missing.Condition} AND {rest}", Level: true, Missing: true);
            return key.Descending ? [tied, present] : [tied];
        }
        var p = Value(value, key);
        List<Part> parts = [new($"{key.Expression} = {p} AND {rest}", Level: true), new($"{key.Expression} {(key.Descending ? "<" : ">")} {p}")];
        if (!key.Descending && nullable)
        {
            parts.Add(missing);
        }
        return parts;
    }

    /// <summary>Not null, said as a range of the index: numbers and text all come after minus infinity, and text after the empty one.</summary>
    private static string Present(SortExpression key) => key.IsJson ? $"{key.Expression} >= -9e999" : $"{key.Expression} >= ''";

    /// <summary>
    /// The condition that holds what of a later locale's part can still be on the page, or null when none of it can, given whether the earlier
    /// locales filled the page and the first key of the row that did (null: it has none). Those without a value come last ascending and first
    /// descending.
    /// </summary>
    private static string? Until(SortExpression key, Part part, bool filled, string? end)
    {
        if (!filled)
        {
            return "";
        }
        if (part.Missing)
        {
            return key.Descending || end is null ? "" : null;
        }
        if (end is null)
        {
            return key.Descending ? null : "";
        }
        return $" AND {key.Expression} {(key.Descending ? ">=" : "<=")} {end}";
    }

    /// <summary>The counts of a field's values, as Postgres's statement has them: every match grouped, and each reference's target looked up once.</summary>
    public static (string Sql, SqliteParameter[] Parameters) CompileCounts(SqliteDb db, ValueCountQuery counts)
    {
        var sql = new QuerySql(db, counts.Documents) { _whole = true };
        return (sql.Counts(counts), [.. sql._parameters]);
    }

    private string Counts(ValueCountQuery counts)
    {
        var documents = PreviewStack.Documents(query.Source);
        var (sites, rest) = Conditions();
        var field = counts.Field;
        var json = ByType(counts.AppliedKeysByType, field.AppliedKey, k => DocumentSql.Field(k));
        var items = counts.IsList
            ? counts.AppliedKeysByType is null
                ? $" JOIN json_each(d.doc, '$.fields.' || {Param(Sql.Text(Quote(field.AppliedKey)))}) i ON json_type({json}) = 'array'"
                : $" JOIN json_each({json}) i ON json_type({json}) = 'array'"
            : "";
        var value = counts.IsReference ? counts.IsList ? "(i.value ->> 'id')" : $"({json} ->> 'id')"
            : counts.IsList ? "i.value" : ByType(counts.AppliedKeysByType, field.AppliedKey, k => DocumentSql.Scalar(k));
        // The value as JSON: grouped ones are equal, so any of them says it. An item is an SQL value, where a boolean is a number.
        var text = counts.IsReference ? $"json_quote({value})"
            : counts.IsList ? "CASE i.type WHEN 'true' THEN 'true' WHEN 'false' THEN 'false' ELSE json_quote(i.value) END" : json;
        var groups = $"SELECT {value} AS value, min({text}) AS text, count({(counts.IsList ? "DISTINCT d.entry_id" : "*")}) AS n"
            + $" FROM {From(documents, $"({string.Join(" OR ", sites)}){rest}")}{items} WHERE {Filter()} AND {value} IS NOT NULL GROUP BY 1";
        var target = "";
        if (counts.IsReference)
        {
            var chain = counts.ReferenceChain ?? query.Chain;
            target = $"""
                 WHERE (SELECT {(query.Visibility is { } seen ? $"visibility_admits(t.visibility, {Param(Sql.TextArray(seen))})" : "1")}
                        FROM {documents} t JOIN json_each({Param(Sql.TextArray(chain))}) chain ON chain.value = t.locale
                        WHERE t.entry_id = g.value AND (t.site_id = {Param(Sql.Text(query.SiteId))} OR t.site_id IS NULL)
                        ORDER BY chain.key, t.site_id NULLS LAST LIMIT 1)
                """;
        }
        return $"SELECT g.text, g.n FROM ({groups}) g{target} ORDER BY g.n DESC, g.text LIMIT {Param(Sql.Int(query.Limit + 1))}";
    }

    private string Filter()
    {
        var filter = query.Where is null ? "true" : Compile(query.Where);
        return query.Visibility is { } seen ? filter + $" AND visibility_admits(d.visibility, {Param(Sql.TextArray(seen))})" : filter;
    }

    /// <summary>
    /// A part of a listing, in order by itself. Where all of it has one value of the first key (<c>Level</c>) it is ordered by the others;
    /// <c>Missing</c> where that value is none.
    /// </summary>
    private sealed record Part(string Condition, bool Level = false, bool Missing = false);

    /// <summary>
    /// The parts of a listing sorted by a content field, each one range of the field's index: the documents with a value, from
    /// the cursor's on, and those without one. Read together, the documents without a value would all be sorted by id first.
    /// </summary>
    private IReadOnlyList<Part> Parts(List<SortExpression> keys)
    {
        if (keys.Count == 0 || !keys[0].IsJson)
        {
            return [new("true")];
        }
        var key = keys[0];
        // Not null, said as a range of the index: numbers and text all come after minus infinity.
        var present = new Part($"{key.Expression} >= -9e999");
        var missing = new Part($"{key.Expression} IS NULL", Level: true, Missing: true);
        if (query.After is not { } after)
        {
            return [present, missing];
        }
        if (after.Values[0] is not { } value)
        {
            return key.Descending ? [present, missing] : [missing];
        }
        var rest = $"{key.Expression} {(key.Descending ? "<=" : ">=")} ({Param(Sql.Text(value))} ->> '$')";
        return key.Descending ? [new(rest)] : [new(rest), missing];
    }

    /// <summary>Whose documents are listed (the site's, and the shared ones), and the rest of what holds for them all.</summary>
    private (IReadOnlyList<string> Sites, string Others) Conditions()
    {
        var site = $"d.site_id = {Param(Sql.Text(query.SiteId))}";
        return (query.SiteScopedOnly ? [site] : [site, "d.site_id IS NULL"],
            (query.Types is { Count: > 0 } types ? types.Count == 1 ? $" AND d.type = {DocumentSql.Literal(types[0])}"
                : $" AND d.type IN ({string.Join(", ", types.Select(DocumentSql.Literal))})" : "")
            + (query.EntryIds is { } ids ? " AND " + In("d.entry_id", Sql.UuidArray(ids)) : "")
            + (query.Chain.Count == 1 ? $" AND d.locale = {Param(Sql.Text(query.Chain[0]))}" : ""));
    }

    private string From(string documents, string conditions)
    {
        if (query.Chain.Count == 1)
        {
            return $"(SELECT * FROM {documents} d WHERE {conditions}) d";
        }
        // The first locale of the chain that has a document, per entry.
        return $"""
            (SELECT * FROM (
                SELECT d.*, row_number() OVER (PARTITION BY d.entry_id ORDER BY chain.key) AS chain_rank
                FROM {documents} d JOIN json_each({Param(Sql.TextArray(query.Chain))}) chain ON chain.value = d.locale WHERE {conditions}
            ) WHERE chain_rank = 1) d
            """;
    }

    /// <summary>A sort key: what is compared, and its value as the cursor keeps it (text, or JSON for a content field).</summary>
    private sealed record SortExpression(string Expression, string Text, bool IsJson, bool Descending);

    private static string System(SystemField field) => field switch
    {
        SystemField.PublishedAt => "d.published_at",
        SystemField.UpdatedAt => "time_text(d.head -> 'sys' ->> 'updatedAt')",
        SystemField.CreatedAt => "time_text(d.head -> 'sys' ->> 'createdAt')",
        SystemField.FirstPublishedAt => "time_text(d.head -> 'sys' ->> 'firstPublishedAt')",
        SystemField.Title => DocumentSql.SortKey("sys.title", "d"),
        _ => throw new InvalidOperationException($"'{field}' isn't sortable."),
    };

    /// <summary>
    /// A content field's stored expression, by the document's type when the queried types hold the field under different
    /// applied keys (an older host's renamed field on one type); otherwise exactly the expression of its applied key.
    /// </summary>
    private static string ByType(IReadOnlyDictionary<string, string>? keys, string key, Func<string, string> shape) =>
        keys is null ? shape(key) : "(CASE d.type " + string.Join(" ", keys.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"WHEN {DocumentSql.Literal(p.Key)} THEN {shape(p.Value)}")) + " ELSE NULL END)";

    private static SortExpression Sort(SortKey key)
    {
        if (key.Field.System is { } system)
        {
            var expression = System(system);
            return new(expression, expression, false, key.Descending);
        }
        var keys = key.Field.AppliedKeysByType;
        if (key.Field.Content is { SortsByKey: true } field)
        {
            var keyExpression = ByType(keys, field.AppliedKey, k => DocumentSql.SortKey(k, "d"));
            return new(keyExpression, keyExpression, false, key.Descending);
        }
        var content = key.Field.Content!;
        var scalar = ByType(keys, content.AppliedKey, k => DocumentSql.Scalar(k));
        var fieldExpression = ByType(keys, content.AppliedKey, k => DocumentSql.Field(k));
        return new(scalar, $"CASE WHEN {scalar} IS NOT NULL THEN {fieldExpression} END", true, key.Descending);
    }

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
                (greater, same) = (key.Descending ? $"{key.Expression} IS NOT NULL" : "false", $"{key.Expression} IS NULL");
            }
            else
            {
                var p = Value(value, key);
                (greater, same) = (key.Descending ? $"{key.Expression} < {p}" : $"({key.Expression} > {p} OR {key.Expression} IS NULL)", $"{key.Expression} = {p}");
            }
            alternatives.Add("(" + string.Join(" AND ", equal.Append(greater)) + ")");
            equal.Add(same);
        }
        alternatives.Add("(" + string.Join(" AND ", equal.Append($"d.entry_id > {Param(Sql.Uuid(entryId))}")) + ")");
        return "(" + string.Join(" OR ", alternatives) + ")";
    }

    private string Value(string value, SortExpression key) => key.IsJson ? $"({Param(Sql.Text(value))} ->> '$')" : Param(Sql.Text(value));

    /// <summary>Conditions joined by halves: SQLite takes a chain of them as one level each, and refuses more than 1 000 levels.</summary>
    private static string Joined(string by, ReadOnlySpan<string> conditions) => conditions.Length <= 8 ? "(" + string.Join(by, conditions) + ")"
        : "(" + Joined(by, conditions[..(conditions.Length / 2)]) + by + Joined(by, conditions[(conditions.Length / 2)..]) + ")";

    private string Compile(Predicate predicate) => predicate switch
    {
        AllOf all => all.Items.Count == 0 ? "true" : Joined(" AND ", [.. all.Items.Select(Compile)]),
        AnyOf any => any.Items.Count == 0 ? "false" : Joined(" OR ", [.. any.Items.Select(Compile)]),
        NotPredicate not => "NOT coalesce(" + Compile(not.Item) + ", false)",
        Comparison comparison => comparison.Field.System is { } system ? SystemComparison(system, comparison) : ContentComparison(comparison),
        _ => throw new InvalidOperationException("Unknown predicate."),
    };

    private static string Operator(string op) => op switch
    {
        "eq" => "=", "ne" => "IS NOT", "gt" => ">", "gte" => ">=", "lt" => "<", "lte" => "<=",
        _ => throw new InvalidOperationException(op),
    };

    private string ContentComparison(Comparison c)
    {
        var field = c.Field.Content!;
        var keys = c.Field.AppliedKeysByType;
        var json = ByType(keys, field.AppliedKey, k => DocumentSql.Field(k));
        if (field.Kind is FieldKind.Refs or FieldKind.List)
        {
            if (c.Operator == "exists")
            {
                var present = $"coalesce({json} NOT IN ('null', '[]'), false)";
                return (bool)c.Values[0]! ? present : $"NOT {present}";
            }
            // Contains every value. Nothing indexes the items of a JSON array in SQLite: this reads the type's documents.
            var item = field.Kind == FieldKind.Refs ? "i.value ->> 'id'" : "i.value";
            var each = keys is null
                ? $"json_each(d.doc, '$.fields.' || {Param(Sql.Text(Quote(field.AppliedKey)))})"
                : $"json_each({json})";
            return Joined(" AND ", [.. c.Values.Select(v => $"EXISTS (SELECT 1 FROM {each} i WHERE {item} = {Json(v)})")]);
        }
        var e = field.Kind is FieldKind.Ref or FieldKind.Asset ? $"({json} ->> 'id')" : ByType(keys, field.AppliedKey, k => DocumentSql.Scalar(k));
        return c.Operator switch
        {
            "in" => In(e, Sql.Jsonb(Array(c.Values))),
            "nin" => $"NOT coalesce({In(e, Sql.Jsonb(Array(c.Values)))}, false)",
            "exists" => (bool)c.Values[0]! ? $"{e} IS NOT NULL" : $"{e} IS NULL",
            "match" => $"text_matches({e}, (SELECT l.fts_config FROM locales l WHERE l.code = d.locale), {Param(Sql.Text((string?)c.Values[0] ?? ""))})",
            // JSON's null comes before every other value on Postgres. A field without a value is none.
            "ne" when c.Values[0] is null => "true",
            "gt" or "gte" when c.Values[0] is null => $"{e} IS NOT NULL",
            "eq" or "lt" or "lte" or "startsWith" or "containsText" when c.Values[0] is null => "false",
            "startsWith" => StartsWith(e, (string)c.Values[0]!),
            "containsText" => ContainsText(e, (string)c.Values[0]!),
            _ => $"{e} {Operator(c.Operator)} {Json(c.Values[0])}",
        };
    }

    private static string Quote(string key) => "\"" + key + "\"";

    private static JsonArray Array(IReadOnlyList<JsonNode?> values) => new([.. values.Select(v => v?.DeepClone())]);

    private string StartsWith(string expression, string prefix)
    {
        var p = Param(Sql.Text(TextFold.Of(prefix)));
        return $"text_starts({expression}, {p})";
    }

    private string ContainsText(string expression, string text)
    {
        var p = Param(Sql.Text(TextFold.Of(text)));
        return $"text_contains({expression}, {p})";
    }

    private string SystemComparison(SystemField system, Comparison c)
    {
        const string parent = "(d.head -> 'sys' ->> 'parent')";
        if (c.Operator == "exists")
        {
            return system == SystemField.Parent ? (bool)c.Values[0]! ? $"{parent} IS NOT NULL" : $"{parent} IS NULL"
                : throw new InvalidOperationException($"'{c.Field.Name}' doesn't take exists.");
        }
        var texts = c.Values.Select(v => (string?)v).ToList();
        switch (system)
        {
            case SystemField.Type or SystemField.Locale or SystemField.Parent or SystemField.Id:
            {
                var e = system switch { SystemField.Type => "d.type", SystemField.Locale => "d.locale", SystemField.Id => "d.entry_id", _ => parent };
                var values = system is SystemField.Id or SystemField.Parent ? texts.ConvertAll(t => t is null ? null : Sql.Id(Guid.Parse(t))) : texts;
                return c.Operator switch
                {
                    "in" => In(e, Sql.TextArray(values)),
                    "nin" => $"NOT coalesce({In(e, Sql.TextArray(values))}, false)",
                    _ => $"{e} {Operator(c.Operator)} {Param(Sql.Text(values[0]))}",
                };
            }
            case SystemField.Ancestor:
                return Below(Guid.Parse(texts[0]!));
            default:
                return $"{System(system)} {Operator(c.Operator)} {Param(Sql.Time(Sql.ReadTime(texts[0]!)))}";
        }
    }

    /// <summary>That a page is below another: one of the pages listed, or, below a page with many, one whose own parents reach it.</summary>
    private string Below(Guid page)
    {
        var path = db.List("SELECT tree_path FROM placements WHERE entry_id = $1", r => r.GetString(0), Sql.Uuid(page)).FirstOrDefault();
        // Tree paths end their levels with '/', and '0' is the character after it: the pages below are one range.
        var range = (From: path + "/", To: path + "0");
        var many = !_whole && path is not null && db.List("SELECT count(*) FROM (SELECT 1 FROM placements WHERE tree_path > $1 AND tree_path < $2 LIMIT $3)", r => r.GetInt32(0),
            Sql.Text(range.From), Sql.Text(range.To), Sql.Int(SmallSubtree + 1))[0] > SmallSubtree;
        if (query.Source is StackSource)
        {
            if (!PreviewStack.InTree(db, query.SiteId, page))
            {
                return "false";
            }
            var (ancestor, site) = (Param(Sql.Uuid(page)), Param(Sql.Text(query.SiteId)));
            return many ? PreviewStack.IsBelow("d.entry_id", ancestor, site) : $"d.entry_id IN ({PreviewStack.Descendants(ancestor, site)})";
        }
        if (path is null)
        {
            return "false";
        }
        var (from, to) = (Param(Sql.Text(range.From)), Param(Sql.Text(range.To)));
        // The '+' keeps the range from being read: the entry's own placement is.
        return many ? $"EXISTS (SELECT 1 FROM placements p WHERE p.entry_id = d.entry_id AND +p.tree_path > {from} AND +p.tree_path < {to})"
            : $"d.entry_id IN (SELECT p.entry_id FROM placements p WHERE p.tree_path > {from} AND p.tree_path < {to})";
    }
}
