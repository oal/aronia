using Microsoft.Data.Sqlite;
using Aronia.Query;

namespace Aronia.Sqlite;

/// <summary>
/// The SQL expression that cuts a stored document's <c>fields</c> object to the keys a selection reads
/// (<see cref="DocumentFieldCut"/>): the document's other top-level keys stay whole, and only the kept keys' values
/// are built into the result, so a listing of titles does not send a rich-text body to the host. SQLite still parses
/// and rewrites the stored JSON in the process. Type and key sets are JSON array bind parameters; no field key is
/// spliced into the statement.
/// </summary>
internal static class DocumentCutSql
{
    /// <summary>Cut <paramref name="doc"/> (JSON text) by <paramref name="type"/>'s keys in <paramref name="cut"/>; null returns <paramref name="doc"/> whole.</summary>
    public static string Expression(string doc, string type, DocumentFieldCut? cut, Func<SqliteParameter, string> param, bool nullForUnlisted = false) =>
        cut is null ? doc : Build(doc, type, cut, param, nullForUnlisted ? "NULL" : Empty(doc));

    private static string Build(string doc, string type, DocumentFieldCut cut, Func<SqliteParameter, string> param, string unlisted)
    {
        var groups = new List<(IReadOnlyList<string>? Keys, List<string> Types)>();
        foreach (var (key, keys) in cut.Types.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var index = groups.FindIndex(g => KeysEqual(g.Keys, keys));
            if (index < 0)
            {
                groups.Add((keys, [key]));
            }
            else
            {
                groups[index].Types.Add(key);
            }
        }
        var branches = new List<string>();
        foreach (var group in groups)
        {
            var types = param(Sql.TextArray(group.Types));
            var value = group.Keys switch
            {
                null => doc,
                { Count: 0 } => Empty(doc),
                var keys => Cut(doc, param(Sql.TextArray(keys))),
            };
            branches.Add($"WHEN {type} IN (SELECT value FROM json_each({types})) THEN {value}");
        }
        return groups.Count == 0
            ? unlisted
            : $"CASE {string.Join(" ", branches)} ELSE {unlisted} END";
    }

    private static bool KeysEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b, StringComparer.Ordinal);

    private static string Cut(string doc, string keys) => $$"""
        CASE WHEN json_type({{doc}}, '$.fields') = 'object' THEN
            json_set({{doc}}, '$.fields', json(coalesce((
                SELECT json_group_object(f.key, CASE f.type
                    WHEN 'true' THEN json('true')
                    WHEN 'false' THEN json('false')
                    WHEN 'array' THEN json(f.value)
                    WHEN 'object' THEN json(f.value)
                    ELSE f.value END)
                FROM json_each({{doc}}, '$.fields') f
                WHERE f.key IN (SELECT value FROM json_each({{keys}}))), '{}')))
        ELSE {{doc}} END
        """;

    private static string Empty(string doc) => $$"""
        CASE WHEN json_type({{doc}}, '$.fields') = 'object' THEN
            json_set({{doc}}, '$.fields', json('{}'))
        ELSE {{doc}} END
        """;
}
