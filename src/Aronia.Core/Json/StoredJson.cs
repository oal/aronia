using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Json;

/// <summary>
/// How Aronia reads JSON it stored (docs/spec/05-storage.md): as deep as <see cref="Utf8JsonWriter"/> writes one, so
/// every row Aronia wrote is read. The reader's own default is 64, which nested components, raw JSON fields and older
/// event payloads with their delivery wrappers can pass.
/// </summary>
public static class StoredJson
{
    /// <summary>The reader's depth limit: <see cref="Utf8JsonWriter"/>'s own maximum.</summary>
    public const int MaxDepth = 1000;

    /// <summary>The options for reading stored JSON.</summary>
    public static readonly JsonDocumentOptions Options = new() { MaxDepth = MaxDepth };

    /// <summary>Parses stored JSON, at <see cref="MaxDepth"/>.</summary>
    public static JsonNode? Parse(string json) => JsonNode.Parse(json, documentOptions: Options);

    /// <summary>Parses stored JSON, at <see cref="MaxDepth"/>.</summary>
    public static JsonNode? Parse(ReadOnlySpan<byte> utf8Json) => JsonNode.Parse(utf8Json, documentOptions: Options);

    /// <summary>
    /// Reads stored JSON without making nodes of it, at <see cref="MaxDepth"/>. The element keeps a copy of the bytes, so they can be
    /// a buffer that is used again.
    /// </summary>
    public static JsonElement ParseElement(ReadOnlySpan<byte> utf8Json) => JsonElement.Parse(utf8Json, Options);

    /// <summary>Reads stored JSON without making nodes of it, at <see cref="MaxDepth"/>.</summary>
    public static JsonElement ParseElement(string json) => JsonElement.Parse(json, Options);

    /// <summary>A node of a parsed value, which makes those below it when they are asked for; null for JSON's null.</summary>
    internal static JsonNode? NodeOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => JsonObject.Create(value),
        JsonValueKind.Array => JsonArray.Create(value),
        _ => JsonValue.Create(value),
    };

    /// <summary>Deep equality of JSON where an object's properties compare by name whatever their order.</summary>
    public static bool Same(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (JsonObject x, JsonObject y):
                if (x.Count != y.Count)
                {
                    return false;
                }
                foreach (var (key, value) in x)
                {
                    if (!y.TryGetPropertyValue(key, out var other) || !Same(value, other))
                    {
                        return false;
                    }
                }
                return true;
            case (JsonArray x, JsonArray y):
                if (x.Count != y.Count)
                {
                    return false;
                }
                for (var i = 0; i < x.Count; i++)
                {
                    if (!Same(x[i], y[i]))
                    {
                        return false;
                    }
                }
                return true;
            case (JsonObject, _) or (_, JsonObject):
                return false;
            case (JsonArray, _) or (_, JsonArray):
                return false;
            default:
                return JsonNode.DeepEquals(a, b);
        }
    }
}
