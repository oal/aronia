namespace Aronia.Sqlite;

/// <summary>
/// A stored document's <c>head</c>: the document with its fields cut to an asset's <c>blob</c>, <c>alt</c> and <c>decorative</c> (null
/// where it has none), which is what a reference's stub shows. The stored tables generate it; titles, URLs, dates and parents
/// are read from it, as reading them from <c>doc</c> parses the whole document each time.
/// </summary>
internal static class DocumentHead
{
    /// <summary>The expression over <c>doc</c>, for a preview stack's temporary table. A change is a migration of the stored tables too.</summary>
    public const string Sql = """
        CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'decorative', doc -> '$.fields.decorative', 'blob', doc -> '$.fields.blob')) ELSE doc END
        """;
}
