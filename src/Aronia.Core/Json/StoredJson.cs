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
}
