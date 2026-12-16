using Aronia.Query;

namespace Aronia.Sqlite;

/// <summary>How a content field of a projected document is read in SQL; the schema's indexes are built on the same expressions.</summary>
internal static class DocumentSql
{
    public static string Literal(string identifier) => "'" + identifier.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>A field's value as JSON text (<c>null</c> when it is JSON null, NULL when it is missing).</summary>
    public static string Field(string key, string document = "d.doc") => $"({document} -> 'fields' -> {Literal(key)})";

    /// <summary>A scalar field's value as SQLite's own (text, number, 0 or 1), NULL when it is null or missing.</summary>
    public static string Scalar(string key, string document = "d.doc") => $"({document} -> 'fields' ->> {Literal(key)})";

    /// <summary>Preview stacks aren't written: a read through one says so instead of answering with published content.</summary>
    public static void EnsurePublished(ReadSource source)
    {
        if (source is not PublishedSource)
        {
            throw new NotSupportedException("Preview stacks aren't written for SQLite yet (docs/plans/sqlite.md).");
        }
    }
}
