namespace Aronia.EntityFrameworkCore;

/// <summary>
/// What <see cref="PublishedDocument{T}.Field{TValue}"/> becomes before EF Core translates the query (the field's key
/// resolved against the schema): never called in memory.
/// </summary>
internal static class AroniaFunctions
{
    /// <summary>A scalar field: <c>NULLIF(doc -&gt; 'fields' -&gt; 'key', 'null'::jsonb)</c>.</summary>
    public static TValue Scalar<TValue>(string document, string key) => throw new InvalidOperationException("Only inside an EF Core query.");

    /// <summary>A reference field's target id: <c>(doc -&gt; 'fields' -&gt; 'key' -&gt;&gt; 'id')::uuid</c>.</summary>
    public static TValue Reference<TValue>(string document, string key) => throw new InvalidOperationException("Only inside an EF Core query.");

    /// <summary>
    /// A <c>[Sortable]</c> text field's stored language key: <c>nullif(sort_keys -&gt;&gt; 'key', '!!') COLLATE "C"</c>,
    /// the expression its key index uses, so a direct <c>OrderBy</c> on it sorts by the language's alphabet.
    /// </summary>
    public static TValue SortKey<TValue>(string sortKeys, string key) => throw new InvalidOperationException("Only inside an EF Core query.");
}
