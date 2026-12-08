using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Problems;

namespace Aronia.Content;

/// <summary>
/// A reference to an entry in operation input: an id, an id with a version (<c>id@version</c>) or an id with a
/// locale (<c>id:nb</c>). Responses always use plain ids. A path or URL is replaced by the page's id before the input
/// is bound (<see cref="EntryAliases"/>).
/// </summary>
[JsonConverter(typeof(EntryRefJsonConverter))]
public readonly record struct EntryRef(Guid Id, Guid? Version = null, string? Locale = null)
{
    public static EntryRef Parse(string value)
    {
        if (TryParse(value, out var result))
        {
            return result;
        }
        if (value.StartsWith('/') || value.Contains("://", StringComparison.Ordinal) || value.Contains(":/", StringComparison.Ordinal))
        {
            throw Fail.Usage(UsageReason.BadRef, $"'{value}' is a path or URL, which only operation input (HTTP, MCP, the CLI) resolves.", "Use the entry's id, as returned by the API.");
        }
        throw Fail.Usage(UsageReason.BadRef, $"'{value}' isn't an entry reference.", "Use an entry id (a UUID), optionally followed by @version or :locale.");
    }

    public static bool TryParse(string? value, out EntryRef result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        var at = value.IndexOf('@');
        if (at > 0)
        {
            if (Guid.TryParse(value[..at], out var id) && Guid.TryParse(value[(at + 1)..], out var version))
            {
                result = new EntryRef(id, version);
                return true;
            }
            return false;
        }
        var colon = value.IndexOf(':');
        if (colon > 0)
        {
            if (Guid.TryParse(value[..colon], out var id) && value.Length > colon + 1)
            {
                result = new EntryRef(id, Locale: value[(colon + 1)..]);
                return true;
            }
            return false;
        }
        if (Guid.TryParse(value, out var plain))
        {
            result = new EntryRef(plain);
            return true;
        }
        return false;
    }

    public override string ToString() =>
        Version is { } v ? $"{Id}@{v}" : Locale is { } l ? $"{Id}:{l}" : Id.ToString();

    public static implicit operator EntryRef(Guid id) => new(id);
}

internal sealed class EntryRefJsonConverter : JsonConverter<EntryRef>
{
    public override EntryRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("An entry reference must be a string.");
        }
        // Parse throws the typed usage/badRef problem, which surfaces unchanged through deserialization.
        return EntryRef.Parse(reader.GetString()!);
    }

    public override void Write(Utf8JsonWriter writer, EntryRef value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
