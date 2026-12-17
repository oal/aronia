using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

#if ARONIA_CLI
namespace Aronia.Cli.Json;
#else
namespace Aronia.Json;
#endif

/// <summary>
/// Parses JSON someone sent. <see cref="JsonNode"/> takes bytes that aren't UTF-8, half a surrogate pair (<c>"\ud800"</c>)
/// and a property given twice, and throws only when they are first read: here each is a <see cref="JsonException"/>, as
/// other malformed JSON is.
/// </summary>
public static class RequestJson
{
    /// <summary>The JSON value (null for a JSON null), or a <see cref="JsonException"/>.</summary>
    public static JsonNode? Parse(ReadOnlySpan<byte> utf8Json)
    {
        if (!Utf8.IsValid(utf8Json))
        {
            throw new JsonException("The text isn't valid UTF-8.");
        }
        // Before the parse: looking for duplicates reads the names, and throws something else for half a pair in one.
        CheckSurrogates(utf8Json);
        return JsonNode.Parse(utf8Json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    /// <inheritdoc cref="Parse(ReadOnlySpan{byte})"/>
    public static JsonNode? Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    /// <summary>
    /// The same rules for JSON something else parsed (an MCP message) and nobody has read yet: what <see cref="JsonNode"/>
    /// would throw when read is a <see cref="JsonException"/> that names the place as a JSON Pointer.
    /// </summary>
    public static void Check(JsonNode? parsed) => Check(parsed, "");

    private static void Check(JsonNode? node, string pointer)
    {
        try
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (name, value) in obj)
                    {
                        Check(value, $"{pointer}/{name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)}");
                    }
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        Check(array[i], $"{pointer}/{i}");
                    }
                    break;
                case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                    value.GetValue<string>();
                    break;
            }
        }
        catch (ArgumentException ex)
        {
            throw new JsonException($"The object {At(pointer)} has a property given twice.", ex);
        }
        catch (InvalidOperationException ex)
        {
            // A string is decoded from UTF-8 (the inner exception says so when it isn't), then its escapes are.
            var problem = ex.InnerException is DecoderFallbackException ? "isn't valid UTF-8" : "holds half of a surrogate pair";
            throw new JsonException(node is JsonObject ? $"A property name in the object {At(pointer)} {problem}." : $"The text {At(pointer)} {problem}.", ex);
        }
    }

    private static string At(string pointer) => pointer.Length == 0 ? "at the top level" : $"at '{pointer}'";

    private static void CheckSurrogates(ReadOnlySpan<byte> utf8Json)
    {
        // Only a \u escape can write half a pair: most requests have none, and stop here.
        if (utf8Json.IndexOf("\\u"u8) < 0)
        {
            return;
        }
        var reader = new Utf8JsonReader(utf8Json);
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && reader.ValueIsEscaped && reader.ValueSpan.IndexOf("\\u"u8) >= 0)
            {
                try
                {
                    reader.GetString();
                }
                catch (InvalidOperationException ex)
                {
                    throw new JsonException($"The text at byte {reader.TokenStartIndex} holds half of a surrogate pair.", ex);
                }
            }
        }
    }
}
