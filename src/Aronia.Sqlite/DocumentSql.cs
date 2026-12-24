namespace Aronia.Sqlite;

/// <summary>How a content field of a projected document is read in SQL; the schema's indexes are built on the same expressions.</summary>
internal static class DocumentSql
{
    public static string Literal(string identifier) => "'" + identifier.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>A name as a quoted SQL identifier.</summary>
    public static string Identifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>A field's value as JSON text (<c>null</c> when it is JSON null, NULL when it is missing).</summary>
    public static string Field(string key, string document = "d.doc") => $"({document} -> 'fields' -> {Literal(key)})";

    /// <summary>A scalar field's value as SQLite's own (text, number, 0 or 1), NULL when it is null or missing.</summary>
    public static string Scalar(string key, string document = "d.doc") => $"({document} -> 'fields' ->> {Literal(key)})";

    /// <summary>
    /// A stored sort key of a text field, compared as bytes (<c>COLLATE BINARY</c>): the title's (<c>sys.title</c>) or a
    /// <c>[Sortable]</c> text field's. A missing or empty key is SQL NULL, so it sorts last ascending and first
    /// descending. The schema's key indexes and the Query API use this expression verbatim.
    /// </summary>
    public static string SortKey(string key, string? document = "d") =>
        $"(nullif({(document is null ? "" : document + ".")}sort_keys ->> '$.\"{key}\"', '!!') COLLATE BINARY)";
}
