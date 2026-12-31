namespace Aronia.Postgres;

/// <summary>
/// The read model's field expressions: how a content field of a projected document (<c>published_documents.doc</c>,
/// <c>draft_documents.doc</c>) is read in SQL. Schema plans build the per-field indexes on exactly these expressions
/// (btree for scalars, GIN for references and lists, partial on the type), and every query that wants those indexes
/// must use them verbatim: the Query API's listings do, and so does <c>Aronia.EntityFrameworkCore</c>. What isn't a content
/// field (titles, URLs, dates, a parent: <c>sys</c>) and an asset's <c>blob</c>, <c>alt</c> and <c>decorative</c> are read from <c>head</c>, the
/// document without its other fields, which the database derives from <c>doc</c> (<c>document_head</c>):
/// reading them from <c>doc</c> unpacks the whole document each time.
/// </summary>
public static class DocumentSql
{
    /// <summary>A manifest identifier as a SQL literal (identifiers never contain quotes; doubled anyway).</summary>
    public static string Literal(string identifier) => "'" + identifier.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>A name as a quoted SQL identifier.</summary>
    internal static string Identifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>A content field's value as stored (references, assets and lists: what their GIN indexes cover).</summary>
    public static string Field(string key, string document = "d.doc") => $"({document} -> 'fields' -> {Literal(key)})";

    /// <summary>
    /// A scalar content field's value with JSON null as SQL NULL, the expression schema plans index (btree): a field
    /// that is null and one that is missing are the same, and both sort last ascending and first descending. The EF Core
    /// bridge builds the same expression as an EF Core SQL tree (<c>FieldTranslatorPlugin</c>): change both together.
    /// </summary>
    public static string Scalar(string key, string document = "d.doc") => $"NULLIF({document} -> 'fields' -> {Literal(key)}, 'null'::jsonb)";

    /// <summary>
    /// A stored sort key of a text field, compared as bytes (<c>COLLATE "C"</c>): the title's (<c>sys.title</c>) or a
    /// <c>[Sortable]</c> text field's. A missing or empty key is SQL NULL, so it sorts last ascending and first
    /// descending. The schema's key indexes and the Query API use this expression verbatim.
    /// </summary>
    public static string SortKey(string key, string? document = "d") =>
        $"(nullif({(document is null ? "" : document + ".")}sort_keys ->> {Literal(key)}, '!!') COLLATE \"C\")";
}
