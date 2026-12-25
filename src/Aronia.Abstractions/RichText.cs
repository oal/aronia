using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Serialization;

namespace Aronia;

/// <summary>
/// A rich-text value: ProseMirror-shaped JSON (<c>type</c>, <c>content</c>, <c>text</c>, <c>marks</c>,
/// <c>attrs</c>) under a schema Aronia owns. The domain core validates every save against that schema.
/// <para>
/// One the query engine read into the model's types also knows what the read resolved in it (where its internal links go,
/// its shared components' fields), for rendering. That never takes part in equality, <see cref="ToJson"/> or what is
/// written back, which are the document as it was written.
/// </para>
/// </summary>
[JsonConverter(typeof(RichTextJsonConverter))]
public class RichText : IEquatable<RichText>
{
    /// <summary>The current version of the allowed node, mark and attribute list.</summary>
    public const int SchemaVersion = 1;

    private readonly JsonObject? _read;
    private readonly ReadLevel? _level;
    private readonly string _field = "";
    private JsonObject? _authored;

    private protected RichText(JsonObject document) => _authored = document;

    private protected RichText(JsonObject read, ReadLevel level, string field)
    {
        _read = read;
        _level = level;
        _field = field;
    }

    /// <summary>The document as it was written; worked out when something asks, as rendering never does.</summary>
    private JsonObject Document => _authored ??= _level!.Authored(_field, _read!);

    /// <summary>The document with what the read resolved, for rendering; the authored one on a value being authored. Not a copy.</summary>
    internal JsonObject Rendered => _read ?? Document;

    /// <summary>An embedded component's instance, made with what the read included of it; null for a type the model doesn't allow here, and on a value being authored.</summary>
    internal object? ReadComponent(string type, JsonObject fields) => _level?.ReadComponent(_field, type, fields);

    /// <summary>
    /// A value read into the model: it keeps the read's document as it is, without a copy (a page's text can be thousands of
    /// nodes, read on every request). Nothing changes <see cref="Rendered"/>, and what is authored is worked out on a copy.
    /// </summary>
    internal static RichText AsRead(JsonObject document, ReadLevel level, string field) => new(document, level, field);

    /// <summary>An empty document.</summary>
    public static RichText Empty => new(CreateEmptyDocument());

    /// <summary>A copy of the document's JSON.</summary>
    public JsonObject ToJson() => (JsonObject)Document.DeepClone();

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

    /// <summary>The words in a text: runs of what isn't white space, as <c>Split</c> with no separators counts them, without the strings.</summary>
    private static int Words(string text)
    {
        var words = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                words++;
            }
        }
        return words;
    }

    public bool IsEmpty => Rendered["content"] is not JsonArray { Count: > 0 };

    /// <summary>The number of words in the document's text (embedded components don't count), for computed fields.</summary>
    public int WordCount()
    {
        var count = 0;
        Count(Rendered);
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
                        count += Words(text.GetValue<string>());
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

    public bool Equals(RichText? other) => other is not null && JsonNode.DeepEquals(Document, other.Document);

    public override bool Equals(object? obj) => obj is RichText other && Equals(other);

    public override int GetHashCode() => Hash(Document);

    /// <summary>A hash that agrees with equality, which doesn't care for the order of properties (storage keeps its own) or how a number is written.</summary>
    private static int Hash(JsonNode? node) => node switch
    {
        null => 0,
        JsonObject obj => obj.Aggregate(1, (sum, p) => unchecked(sum + HashCode.Combine(p.Key, Hash(p.Value)))),
        JsonArray list => list.Aggregate(2, (hash, item) => HashCode.Combine(hash, Hash(item))),
        _ when node.GetValueKind() == JsonValueKind.String => node.GetValue<string>().GetHashCode(StringComparison.Ordinal),
        _ => (int)node.GetValueKind() + 3,
    };

    public override string ToString() => Document.ToJsonString();
}

/// <summary>
/// A rich-text value that may embed components (<c>component</c> nodes) of the types <typeparamref name="T"/> allows:
/// a component type, or an interface several implement. <c>[AllowComponents&lt;…&gt;]</c> on the field names an
/// explicit set instead.
/// </summary>
[JsonConverter(typeof(RichTextJsonConverter))]
public sealed class RichText<T> : RichText where T : IComponent
{
    private RichText(JsonObject read, ReadLevel level, string field)
        : base(read, level, field)
    {
    }

    internal static new RichText<T> AsRead(JsonObject document, ReadLevel level, string field) => new(document, level, field);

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

    /// <summary>A rich-text input value holding Markdown, for starting content inside components of type <c>T</c>.</summary>
    public static implicit operator RichText<T>(StartingMarkdown value) =>
        FromJson(new JsonObject { ["$markdown"] = value.Markdown });
}

/// <summary>Writes rich text as its document, so a serialized entry holds the text and not the wrapper.</summary>
internal sealed class RichTextJsonConverter : JsonConverter<RichText>
{
    public override bool CanConvert(Type typeToConvert) => typeof(RichText).IsAssignableFrom(typeToConvert);

    public override RichText? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        typeToConvert != typeof(RichText)
            ? throw new NotSupportedException("Rich text that embeds components is read through the content model, not from JSON.")
            : JsonNode.Parse(ref reader) is JsonObject document ? RichText.FromJson(document) : null;

    public override void Write(Utf8JsonWriter writer, RichText value, JsonSerializerOptions options) => value.ToJson().WriteTo(writer);
}
