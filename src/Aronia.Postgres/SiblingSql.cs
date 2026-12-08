using Npgsql;
using Aronia.Content;

namespace Aronia.Postgres;

/// <summary>
/// Sibling probes (<see cref="SiblingProbe"/>): what placing tree pages reads about the siblings it doesn't place, in one
/// statement, each probe an index range of <c>placements_sibling_key</c> (site, parent, sort key) without the pages being
/// placed (a hashed anti-join).
/// </summary>
internal static class SiblingSql
{
    private static string Range(string parent, string order) =>
        $"ARRAY(SELECT p.sort_key FROM placements p WHERE p.site_id = k.site_id AND {parent} AND p.entry_id NOT IN (SELECT unnest($4::uuid[])) {order})";

    /// <summary>
    /// <c>$1</c> sites, <c>$2</c> parents, <c>$3</c> keys (null for the last key), <c>$4</c> the entries left out. Rows:
    /// the probe's number (from 1) and its keys: the last one, or the first two at or after the key.
    /// </summary>
    public static string Probes { get; } = $"""
        SELECT k.n, CASE
            WHEN k.key IS NULL AND k.parent_id IS NULL THEN {Range("p.parent_id IS NULL", "ORDER BY p.sort_key DESC LIMIT 1")}
            WHEN k.key IS NULL THEN {Range("p.parent_id = k.parent_id", "ORDER BY p.sort_key DESC LIMIT 1")}
            WHEN k.parent_id IS NULL THEN {Range("p.parent_id IS NULL AND p.sort_key >= k.key COLLATE \"C\"", "ORDER BY p.sort_key LIMIT 2")}
            ELSE {Range("p.parent_id = k.parent_id AND p.sort_key >= k.key COLLATE \"C\"", "ORDER BY p.sort_key LIMIT 2")}
        END
        FROM unnest($1::text[], $2::uuid[], $3::text[]) WITH ORDINALITY AS k(site_id, parent_id, key, n)
        """;

    public static NpgsqlParameter[] Parameters(IReadOnlyList<SiblingProbe> probes, IEnumerable<Guid> excluding) =>
    [
        Sql.TextArray(probes.Select(p => p.SiteId)), Sql.NullableUuidArray(probes.Select(p => p.ParentId)), Sql.NullableTextArray(probes.Select(p => p.Key)),
        Sql.UuidArray(excluding),
    ];

    /// <summary>Records a row of <see cref="Probes"/> (the probe's number and its keys).</summary>
    public static void Read(SiblingKeyProbes answers, IReadOnlyList<SiblingProbe> probes, long n, string[] keys)
    {
        var probe = probes[(int)n - 1];
        if (probe.Key is null)
        {
            answers.SetLast(probe.SiteId, probe.ParentId, keys.Length > 0 ? keys[0] : null);
        }
        else
        {
            answers.SetFrom(probe.SiteId, probe.ParentId, probe.Key, keys.Length > 0 ? keys[0] : null, keys.Length > 1 ? keys[1] : null);
        }
    }
}
