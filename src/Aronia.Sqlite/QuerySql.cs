using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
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
    private readonly List<SqliteParameter> _parameters = [];

    private string Param(SqliteParameter parameter)
    {
        _parameters.Add(parameter);
        return "$" + _parameters.Count.ToString(CultureInfo.InvariantCulture);
    }

    private string Json(JsonNode? value) => $"({Param(Sql.Text(value?.ToJsonString() ?? "null"))} ->> '$')";

    private string In(string expression, SqliteParameter array) => $"{expression} IN (SELECT value FROM json_each({Param(array)}))";

    public static (string Page, string? Count, SqliteParameter[] Parameters) Compile(SqliteDb db, DocumentQuery query) => new QuerySql(db, query).Compile();

    private (string Page, string? Count, SqliteParameter[] Parameters) Compile()
    {
        var documents = PreviewStack.Documents(query.Source);
        var conditions = Conditions();
        var filter = query.Where is null ? "true" : Compile(query.Where);
        if (query.Visibility is { } seen)
        {
            filter += $" AND visibility_admits(d.visibility, {Param(Sql.TextArray(seen))})";
        }
        var count = query.Count ? $"SELECT count(*) FROM {From(documents, conditions)} WHERE {filter}" : null;
        var keys = query.Sort.Select(Sort).ToList();
        var keyset = query.After is { } after ? Keyset(keys, after) : "true";
        // Postgres's order of NULLs: last ascending, first descending (SQLite's own is the other way round).
        var order = string.Join(", ", keys.Select(k => k.Expression + (k.Descending ? " DESC NULLS FIRST" : " ASC NULLS LAST")).Append("d.entry_id ASC"));
        var limit = Param(Sql.Int(query.Limit + 1));
        string Select(string columns, string from) => $"SELECT {columns} FROM {from} WHERE {filter} AND {keyset} ORDER BY {order} LIMIT {limit}";
        var page = "d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc" + string.Concat(keys.Select(k => ", " + k.Text));
        if (query.Source is not StackSource || query.Chain.Count > 1)
        {
            return (Select(page, From(documents, conditions)), count, [.. _parameters]);
        }
        // Each side of a stack in order and limited on its own, so the published side keeps its indexes.
        const string row = "d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, d.published_at";
        var both = $"""
            (SELECT * FROM ({Select(row, From("published_documents", conditions + " AND " + PreviewStack.Untouched))})
             UNION ALL SELECT * FROM ({Select(row, From("stack_own_documents", conditions))})) d
            """;
        return ($"SELECT {page} FROM {both} ORDER BY {order} LIMIT {limit}", count, [.. _parameters]);
    }

    private string Conditions()
    {
        var site = Param(Sql.Text(query.SiteId));
        return (query.SiteScopedOnly ? $"d.site_id = {site}" : $"(d.site_id = {site} OR d.site_id IS NULL)")
            + (query.Types is { Count: > 0 } types ? $" AND d.type IN ({string.Join(", ", types.Select(DocumentSql.Literal))})" : "")
            + (query.EntryIds is { } ids ? " AND " + In("d.entry_id", Sql.UuidArray(ids)) : "")
            + (query.Chain.Count == 1 ? $" AND d.locale = {Param(Sql.Text(query.Chain[0]))}" : "");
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
        SystemField.UpdatedAt => "time_text(d.doc -> 'sys' ->> 'updatedAt')",
        SystemField.CreatedAt => "time_text(d.doc -> 'sys' ->> 'createdAt')",
        SystemField.FirstPublishedAt => "time_text(d.doc -> 'sys' ->> 'firstPublishedAt')",
        SystemField.Title => "(d.doc -> 'sys' ->> 'title')",
        _ => throw new InvalidOperationException($"'{field}' isn't sortable."),
    };

    private static SortExpression Sort(SortKey key)
    {
        if (key.Field.System is { } system)
        {
            var expression = System(system);
            return new(expression, expression, false, key.Descending);
        }
        var scalar = DocumentSql.Scalar(key.Field.Content!.Key);
        return new(scalar, $"CASE WHEN {scalar} IS NOT NULL THEN {DocumentSql.Field(key.Field.Content.Key)} END", true, key.Descending);
    }

    private string Keyset(List<SortExpression> keys, KeysetPosition after)
    {
        if (after.Values.Count != keys.Count)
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
            if (after.Values[i] is not { } value)
            {
                (greater, same) = (key.Descending ? $"{key.Expression} IS NOT NULL" : "false", $"{key.Expression} IS NULL");
            }
            else
            {
                var p = Param(Sql.Text(value));
                p = key.IsJson ? $"({p} ->> '$')" : p;
                (greater, same) = (key.Descending ? $"{key.Expression} < {p}" : $"({key.Expression} > {p} OR {key.Expression} IS NULL)", $"{key.Expression} = {p}");
            }
            alternatives.Add("(" + string.Join(" AND ", equal.Append(greater)) + ")");
            equal.Add(same);
        }
        alternatives.Add("(" + string.Join(" AND ", equal.Append($"d.entry_id > {Param(Sql.Uuid(after.EntryId))}")) + ")");
        return "(" + string.Join(" OR ", alternatives) + ")";
    }

    private string Compile(Predicate predicate) => predicate switch
    {
        AllOf all => all.Items.Count == 0 ? "true" : "(" + string.Join(" AND ", all.Items.Select(Compile)) + ")",
        AnyOf any => any.Items.Count == 0 ? "false" : "(" + string.Join(" OR ", any.Items.Select(Compile)) + ")",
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
        var json = DocumentSql.Field(field.Key);
        if (field.Kind is FieldKind.Refs or FieldKind.List)
        {
            if (c.Operator == "exists")
            {
                var present = $"coalesce({json} NOT IN ('null', '[]'), false)";
                return (bool)c.Values[0]! ? present : $"NOT {present}";
            }
            // Contains every value. Nothing indexes the items of a JSON array in SQLite: this reads the type's documents.
            var item = field.Kind == FieldKind.Refs ? "i.value ->> 'id'" : "i.value";
            return "(" + string.Join(" AND ", c.Values.Select(v => $"EXISTS (SELECT 1 FROM json_each(d.doc, '$.fields.' || {Param(Sql.Text(Quote(field.Key)))}) i WHERE {item} = {Json(v)})")) + ")";
        }
        var e = field.Kind is FieldKind.Ref or FieldKind.Asset ? $"({json} ->> 'id')" : DocumentSql.Scalar(field.Key);
        return c.Operator switch
        {
            "in" => In(e, Sql.Jsonb(Array(c.Values))),
            "nin" => $"NOT coalesce({In(e, Sql.Jsonb(Array(c.Values)))}, false)",
            "exists" => (bool)c.Values[0]! ? $"{e} IS NOT NULL" : $"{e} IS NULL",
            "startsWith" => StartsWith(e, (string?)c.Values[0] ?? ""),
            "match" => throw new NotSupportedException("The match operator isn't written for SQLite yet (docs/plans/sqlite.md)."),
            _ => $"{e} {Operator(c.Operator)} {Json(c.Values[0])}",
        };
    }

    private static string Quote(string key) => "\"" + key + "\"";

    private static JsonArray Array(IReadOnlyList<JsonNode?> values) => new([.. values.Select(v => v?.DeepClone())]);

    private string StartsWith(string expression, string prefix)
    {
        var p = Param(Sql.Text(prefix));
        return $"substr({expression}, 1, length({p})) = {p}";
    }

    private string SystemComparison(SystemField system, Comparison c)
    {
        const string parent = "(d.doc -> 'sys' ->> 'parent')";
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
            case SystemField.Ancestor when query.Source is StackSource:
            {
                var ancestor = Guid.Parse(texts[0]!);
                return PreviewStack.InTree(db, query.SiteId, ancestor)
                    ? $"d.entry_id IN ({PreviewStack.Descendants(Param(Sql.Uuid(ancestor)), Param(Sql.Text(query.SiteId)))})" : "false";
            }
            case SystemField.Ancestor:
                // Tree paths end their levels with '/', and '0' is the character after it: the pages below are one range.
                return $"""
                    d.entry_id IN (SELECT p.entry_id FROM placements a JOIN placements p ON p.tree_path > a.tree_path || '/' AND p.tree_path < a.tree_path || '0'
                                   WHERE a.entry_id = {Param(Sql.Uuid(Guid.Parse(texts[0]!)))})
                    """;
            default:
                return $"{System(system)} {Operator(c.Operator)} {Param(Sql.Time(Sql.ReadTime(texts[0]!)))}";
        }
    }
}
