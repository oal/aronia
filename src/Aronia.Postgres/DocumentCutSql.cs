using Npgsql;
using Aronia.Query;

namespace Aronia.Postgres;

/// <summary>
/// The SQL expression that cuts a stored document's <c>fields</c> object to the keys a selection reads
/// (<see cref="DocumentFieldCut"/>): the document's other top-level keys stay whole, and only the kept keys' values
/// are built into the result, so a listing of titles does not send a rich-text body to the host. Storage still
/// detoasts and rewrites the stored JSON server-side. Type and key sets are bind parameters; no field key is spliced
/// into the statement. The expression returns jsonb.
/// </summary>
internal static class DocumentCutSql
{
    /// <summary>Cut <paramref name="doc"/> (jsonb) by <paramref name="type"/>'s keys in <paramref name="cut"/>; null returns <paramref name="doc"/> whole.</summary>
    public static string Expression(string doc, string type, DocumentFieldCut? cut, Func<NpgsqlParameter, string> param, bool nullForUnlisted = false) =>
        cut is null ? doc : Build(doc, type, cut, param, nullForUnlisted ? "NULL" : Empty(doc));

    /// <summary>The expression as text, for a document column returned to the caller.</summary>
    public static string Text(string doc, string type, DocumentFieldCut? cut, Func<NpgsqlParameter, string> param, bool nullForUnlisted = false) =>
        cut is null ? $"{doc}::text" : $"{Build(doc, type, cut, param, nullForUnlisted ? "NULL" : Empty(doc))}::text";

    private static string Build(string doc, string type, DocumentFieldCut cut, Func<NpgsqlParameter, string> param, string unlisted)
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
            branches.Add($"WHEN {type} = ANY({types}::text[]) THEN {value}");
        }
        return groups.Count == 0
            ? unlisted
            : $"CASE {string.Join(" ", branches)} ELSE {unlisted} END";
    }

    private static bool KeysEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b, StringComparer.Ordinal);

    private static string Cut(string doc, string keys) => $$"""
        CASE WHEN jsonb_typeof({{doc}} -> 'fields') = 'object' THEN
            ({{doc}} || jsonb_build_object('fields', (
                SELECT coalesce(jsonb_object_agg(f.key, f.value), '{}'::jsonb)
                FROM jsonb_each({{doc}} -> 'fields') f
                WHERE f.key = ANY({{keys}}::text[]))))
        ELSE {{doc}} END
        """;

    private static string Empty(string doc) => $$"""
        CASE WHEN jsonb_typeof({{doc}} -> 'fields') = 'object' THEN
            ({{doc}} || jsonb_build_object('fields', '{}'::jsonb))
        ELSE {{doc}} END
        """;
}
