using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Json;

/// <summary>
/// Parses JSON someone sent. <see cref="JsonNode"/> takes half a surrogate pair (<c>"\ud800"</c>) and a property given
/// twice, and throws only when they are first read: here both are a <see cref="JsonException"/>, as other malformed JSON is.
/// </summary>
public static class RequestJson
{
    /// <summary>The JSON value (null for a JSON null), or a <see cref="JsonException"/>.</summary>
    public static JsonNode? Parse(ReadOnlySpan<byte> utf8Json)
    {
        // First: looking for duplicates reads the names, and throws something else for half a pair in one.
        CheckSurrogates(utf8Json);
        return JsonNode.Parse(utf8Json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    /// <inheritdoc cref="Parse(ReadOnlySpan{byte})"/>
    public static JsonNode? Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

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
