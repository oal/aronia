using Npgsql;
using Aronia.Query;

namespace Aronia.Postgres;

/// <summary>
/// The SQL expression that cuts a stored document's <c>fields</c> object to the keys a selection reads
/// (<see cref="DocumentFieldCut"/>): the document's other top-level keys stay whole, and only the kept keys' values
/// are built into the result, so a listing of titles does not send a rich-text body to the host. Everything but the kept
/// fields comes from <c>head</c> (<see cref="DocumentSql"/>), so a cut without fields never unpacks the document, and one
/// with fields unpacks it once. Type and key sets are bind parameters; no field key is spliced into the statement.
/// </summary>
internal static class DocumentCutSql
{
    /// <summary>The document of <paramref name="row"/> (an alias with <c>doc</c> and <c>head</c>) cut by <paramref name="type"/>'s keys in <paramref name="cut"/>, as text; null returns it whole.</summary>
    public static string Text(string row, string type, DocumentFieldCut? cut, Func<NpgsqlParameter, string> param, bool nullForUnlisted = false) =>
        cut is null ? $"{row}.doc::text" : $"{Build(row, type, cut, param, nullForUnlisted ? "NULL" : Empty(row))}::text";

    private static string Build(string row, string type, DocumentFieldCut cut, Func<NpgsqlParameter, string> param, string unlisted)
    {
        var groups = new List<(IReadOnlyList<string>? Keys, List<string> Types)>();
        var indexes = new Dictionary<KeysKey, int>();
        foreach (var (key, keys) in cut.Types.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var lookup = new KeysKey(keys);
            if (!indexes.TryGetValue(lookup, out var index))
            {
                indexes.Add(lookup, index = groups.Count);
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
                null => $"{row}.doc",
                { Count: 0 } => Empty(row),
                var keys => Cut(row, param(Sql.TextArray(keys))),
            };
            branches.Add($"WHEN {type} = ANY({types}::text[]) THEN {value}");
        }
        return groups.Count == 0
            ? unlisted
            : $"CASE {string.Join(" ", branches)} ELSE {unlisted} END";
    }

    private static bool KeysEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b, StringComparer.Ordinal);

    private readonly struct KeysKey(IReadOnlyList<string>? keys) : IEquatable<KeysKey>
    {
        public IReadOnlyList<string>? Keys { get; } = keys;

        public bool Equals(KeysKey other) => KeysEqual(Keys, other.Keys);

        public override bool Equals(object? obj) => obj is KeysKey other && Equals(other);

        public override int GetHashCode()
        {
            if (Keys is null)
            {
                return -1;
            }
            var hash = new HashCode();
            hash.Add(Keys.Count);
            foreach (var key in Keys)
            {
                hash.Add(key, StringComparer.Ordinal);
            }
            return hash.ToHashCode();
        }
    }

    private static string Cut(string row, string keys) => $$"""
        CASE WHEN jsonb_typeof({{row}}.head -> 'fields') = 'object' THEN
            ({{row}}.head || jsonb_build_object('fields', (
                SELECT coalesce(jsonb_object_agg(f.key, f.value), '{}'::jsonb)
                FROM jsonb_each({{row}}.doc -> 'fields') f
                WHERE f.key = ANY({{keys}}::text[]))))
        ELSE {{row}}.doc END
        """;

    private static string Empty(string row) => $$"""
        CASE WHEN jsonb_typeof({{row}}.head -> 'fields') = 'object' THEN
            ({{row}}.head || jsonb_build_object('fields', '{}'::jsonb))
        ELSE {{row}}.doc END
        """;
}
