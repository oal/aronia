using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia;

/// <summary>
/// A rich-text value: ProseMirror-shaped JSON (<c>type</c>, <c>content</c>, <c>text</c>, <c>marks</c>,
/// <c>attrs</c>) under a schema Aronia owns. The domain core validates every save against that schema.
/// </summary>
public class RichText : IEquatable<RichText>
{
    /// <summary>The current version of the allowed node, mark and attribute list.</summary>
    public const int SchemaVersion = 1;

    private readonly JsonObject _document;

    private protected RichText(JsonObject document) => _document = document;

    /// <summary>An empty document.</summary>
    public static RichText Empty => new(CreateEmptyDocument());

    /// <summary>A copy of the document's JSON.</summary>
    public JsonObject ToJson() => (JsonObject)_document.DeepClone();

    /// <summary>Wraps a document. The value is validated by the domain core when it is saved, not here.</summary>
    public static RichText FromJson(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new RichText((JsonObject)document.DeepClone());
    }

    /// <summary>Parses a document from JSON text.</summary>
    public static RichText Parse(string json) =>
        FromJson(JsonNode.Parse(json) as JsonObject ?? throw new JsonException("A rich-text document must be a JSON object."));

    /// <summary>The empty document's JSON, also used as the default value of rich-text fields in the manifest.</summary>
    public static JsonObject CreateEmptyDocument() => new()
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = SchemaVersion },
        ["content"] = new JsonArray(),
    };

    public bool IsEmpty => _document["content"] is not JsonArray { Count: > 0 };

    /// <summary>The number of words in the document's text (embedded components don't count), for computed fields.</summary>
    public int WordCount()
    {
        var count = 0;
        Count(_document);
        return count;

        void Count(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj when (string?)obj["type"] == "component":
                    return;
                case JsonObject obj:
                    if (obj["text"] is JsonValue text && text.GetValueKind() == JsonValueKind.String)
                    {
                        count += text.GetValue<string>().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                    }
                    Count(obj["content"]);
                    break;
                case JsonArray list:
                    foreach (var item in list)
                    {
                        Count(item);
                    }
                    break;
            }
        }
    }

    public bool Equals(RichText? other) => other is not null && JsonNode.DeepEquals(_document, other._document);

    public override bool Equals(object? obj) => obj is RichText other && Equals(other);

    public override int GetHashCode() => _document.ToJsonString().GetHashCode(StringComparison.Ordinal);

    public override string ToString() => _document.ToJsonString();
}

/// <summary>
/// A rich-text value that may embed components (<c>component</c> nodes) of the types <typeparamref name="T"/> allows:
/// a component type, or an interface several implement. <c>[AllowComponents&lt;…&gt;]</c> on the field names an
/// explicit set instead.
/// </summary>
public sealed class RichText<T> : RichText where T : IComponent
{
    private RichText(JsonObject document)
        : base(document)
    {
    }

    /// <summary>An empty document.</summary>
    public static new RichText<T> Empty => new(CreateEmptyDocument());

    /// <summary>Wraps a document. The value is validated by the domain core when it is saved, not here.</summary>
    public static new RichText<T> FromJson(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new RichText<T>((JsonObject)document.DeepClone());
    }
}
