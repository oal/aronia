using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>
/// The shapes a reference takes in a value or a plan: an id, <c>{ id, type? }</c>, or <c>{ $key }</c>. A plan's
/// key reference has no other known reference property or directive; a type, when written, names the target's type.
/// </summary>
internal static class ReferenceRules
{
    public const string KeyName = "$key";
    public const string IdName = "id";
    public const string TypeName = "type";

    /// <summary>The names a known reference may hold; export carries other names beside a key.</summary>
    public static readonly string[] Names = [KeyName, IdName, TypeName, "sys"];

    public static bool ContainsKey(JsonObject reference) => reference.ContainsKey(KeyName);

    /// <summary>
    /// The key of a key reference, which must be a string; names the core doesn't know may sit beside it for a newer
    /// host, but known reference names and other <c>$</c> directives may not. Null otherwise.
    /// </summary>
    public static string? Key(JsonObject reference) =>
        reference[KeyName] is JsonValue key && key.GetValueKind() == JsonValueKind.String
        && !reference.Any(p => p.Key != KeyName && RefusesName(p.Key))
            ? key.GetValue<string>()
            : null;

    /// <summary>Whether a property name beside <c>$key</c> is one the core knows or refuses: a known reference name or a directive.</summary>
    private static bool RefusesName(string name) => !KeptBesideKey(name);

    /// <summary>Whether a name beside a reference's <c>$key</c> is an unknown name from a newer host, which export keeps.</summary>
    public static bool KeptBesideKey(string name) =>
        !name.StartsWith('$') && !Names.Contains(name, StringComparer.Ordinal);

    public static string? Id(JsonObject reference) =>
        reference[IdName] is JsonValue id && id.GetValueKind() == JsonValueKind.String ? id.GetValue<string>() : null;

    public static string? Type(JsonObject reference) =>
        reference[TypeName] is JsonValue type && type.GetValueKind() == JsonValueKind.String ? type.GetValue<string>() : null;

    /// <summary>An id as the canonical hyphenated GUID when it parses, else as written.</summary>
    public static string NormalizeId(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString() : id;

    /// <summary>Whether a written type is not the target's type.</summary>
    public static bool TypeRefused(JsonObject reference, string? targetType) =>
        Type(reference) is { } type && targetType is not null && !string.Equals(type, targetType, StringComparison.Ordinal);

    /// <summary>
    /// Whether applying a plan refuses the reference: a <c>$key</c> beside a known reference name or another directive,
    /// a directive name beside an id, an id that is missing or not a string, or a type that is not the target's.
    /// Without the target's type, a written type the field does not allow is refused.
    /// </summary>
    public static bool Refuses(JsonObject reference, string? targetType = null, IReadOnlyList<string>? allowedTypes = null)
    {
        if (ContainsKey(reference))
        {
            return Key(reference) is null;
        }
        if (reference.Any(p => p.Key.StartsWith('$')))
        {
            return true;
        }
        if (Id(reference) is null)
        {
            return true;
        }
        if (Type(reference) is not { } type)
        {
            return false;
        }
        if (targetType is not null)
        {
            return TypeRefused(reference, targetType);
        }
        return allowedTypes is not null && !allowedTypes.Contains(type, StringComparer.Ordinal);
    }
}
