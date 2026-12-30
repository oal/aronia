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

    /// <summary>The keys a link of this kind may hold, the host's computed ones included.</summary>
    public static IReadOnlyList<string> Keys(bool richText, string? kind) => (richText, kind) switch
    {
        (true, "external") => RichTextExternalKeys,
        (true, "internal") => RichTextInternalKeys,
        (false, "external") => FieldExternalKeys,
        (false, "internal") => FieldInternalKeys,
        _ => [],
    };

    /// <summary>Whether a link of this kind may hold <paramref name="name"/> when it is written or read.</summary>
    public static bool Allows(bool richText, string? kind, string name) => Keys(richText, kind).Contains(name, StringComparer.Ordinal);

    /// <summary>Keys the host computes when it reads a link and drops when it writes one.</summary>
    public static bool Computed(bool richText, string? kind, string name) => (richText, kind, name) switch
    {
        (false, "external", "url") => true,
        (false, "internal", "url" or "locale") => true,
        (true, "internal", "url") => true,
        _ => false,
    };

    /// <summary>Whether a link property is left out by a write: a computed key, or a rich-text link's false <c>newTab</c>.</summary>
    public static bool DroppedOnWrite(bool richText, string? kind, string name, JsonNode? value) =>
        Computed(richText, kind, name)
        || (richText && name == "newTab" && value is JsonValue flag && flag.GetValueKind() == JsonValueKind.False);
}
