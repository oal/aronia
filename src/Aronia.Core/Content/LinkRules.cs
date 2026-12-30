using System.Text.Json;
using System.Text.Json.Nodes;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>
/// The keys a link may hold, in a link field and in a rich-text link mark. A link read from the host carries the
/// <c>url</c> it computes, and an internal link field its <c>locale</c>; a write drops those. The rest is stored.
/// </summary>
internal static class LinkRules
{
    public static readonly string[] FieldExternalKeys = ["kind", "href", "url"];
    public static readonly string[] FieldInternalKeys = ["kind", "ref", "anchor", "query", "url", "locale"];
    public static readonly string[] RichTextInternalWriteKeys = ["kind", "ref", "title", "anchor", "query", "newTab"];
    public static readonly string[] RichTextInternalKeys = [.. RichTextInternalWriteKeys, "url"];
    public static readonly string[] RichTextExternalKeys = ["kind", "href", "title", "newTab"];

    /// <summary>
    /// Whether a write leaves <paramref name="name"/> out of the link: what the host computes when it reads one, or a
    /// rich-text link's false <c>newTab</c>.
    /// </summary>
    public static bool DroppedOnWrite(bool richText, string? kind, string name, JsonNode? value) => (richText, kind, name) switch
    {
        (false, "external", "url") or (false, "internal", "url" or "locale") or (true, "internal", "url") => true,
        (true, _, "newTab") => value is JsonValue flag && flag.GetValueKind() == JsonValueKind.False,
        _ => false,
    };

    /// <summary>
    /// Whether a write refuses the link for having <paramref name="name"/> at all, or for its null: only a link field's
    /// anchor and query may be null.
    /// </summary>
    public static bool Refuses(bool richText, string? kind, string name, JsonNode? value)
    {
        var keys = (richText, kind) switch
        {
            (true, "external") => RichTextExternalKeys,
            (true, _) => RichTextInternalKeys,
            (false, "external") => FieldExternalKeys,
            (false, _) => FieldInternalKeys,
        };
        return !keys.Contains(name, StringComparer.Ordinal) || (value is null && (richText || name is not ("anchor" or "query")));
    }
}
