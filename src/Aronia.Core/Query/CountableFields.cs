namespace Aronia.Query;

/// <summary>
/// The fields a count goes by (docs/spec/06-api.md#counts): <c>[Filterable]</c>, and of a kind whose values make groups.
/// One rule, on the manifest's own names, because it is compiled into every place that needs it: the query engine, the
/// GraphQL schema writer (in the host, the model's source generator and the CLI) and the analyzer of typed reads. It
/// builds for netstandard2.0 and uses nothing else of the core.
/// </summary>
internal static class CountableFields
{
    /// <summary>The kinds whose values make groups, a list by its items.</summary>
    public static readonly string[] Kinds = ["ref", "refs", "list", "enum", "boolean"];

    public static bool Contains(bool filterable, string? kind, string? itemKind) =>
        filterable && System.Array.IndexOf(Kinds, kind) >= 0 && !IsListOfPoints(kind, itemKind);

    /// <summary>The one list a count can't go by: no two points are the same value in a useful way.</summary>
    public static bool IsListOfPoints(string? kind, string? itemKind) => kind == "list" && itemKind == "geo";
}
