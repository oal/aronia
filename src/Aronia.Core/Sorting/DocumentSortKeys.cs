using System.Text.Json.Nodes;

namespace Aronia.Content;

/// <summary>
/// What a document's <c>sort_keys</c> row holds: one key per text field that is sorted by
/// (<see cref="SortKeys.Of"/>). Titles only for now (<c>sys.title</c>), so the shape adds a field's key
/// beside them without changing the column.
/// </summary>
public static class DocumentSortKeys
{
    /// <summary>The name of the <c>system_keys</c> row saying which rules the stored keys were made with.</summary>
    public const string MarkerKey = "sort.keys";

    /// <summary>The title's key in the document's shape.</summary>
    public const string TitleField = "sys.title";

    /// <summary>
    /// What the stored keys must have been made with: the key version and what keys are stored for. A database
    /// with another marker has its keys recomputed at startup.
    /// </summary>
    public static string CurrentMarker => $"v{SortKeys.Version}:{TitleField}";

    /// <summary>The key set of a document's title in its own locale, including the empty key for a missing or empty title.</summary>
    public static JsonObject Of(string? title, string locale) => new() { [TitleField] = SortKeys.Of(title, locale) };

    /// <summary>The stored JSON of <see cref="Of"/>.</summary>
    public static string ToJson(string? title, string locale) => new JsonObject { [TitleField] = SortKeys.Of(title, locale) }.ToJsonString();

    /// <summary>
    /// A title key as entries.find keeps it: null for an empty title (the empty key), else the key. Untitled
    /// entries stay null so they sort last in either direction.
    /// </summary>
    public static string? TitleKey(string? title, string? locale)
    {
        var key = SortKeys.Of(title, locale);
        return key == "!!" ? null : key;
    }
}
