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
    /// <param name="parsed">What was parsed.</param>
    /// <param name="above">The names above it, where it is part of something larger.</param>
    public static void Check(JsonNode? parsed, params ReadOnlySpan<string> above)
    {
        // The place is put together on the way out, from the inside: spelling it for every value on the way in would cost the
        // length of the names above it each time.
        List<string> place = [];
        if (Find(parsed, place) is { } problem)
        {
            place.Reverse();
            place.InsertRange(0, above);
            throw new JsonException(string.Format(System.Globalization.CultureInfo.InvariantCulture, problem, At(place)));
        }
    }

    /// <summary>What is wrong in a node, with {0} for where; null when nothing is. The names and indexes above it are added to <paramref name="place"/>, innermost first.</summary>
    private static string? Find(JsonNode? node, List<string> place)
    {
        try
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (name, value) in obj)
                    {
                        if (Find(value, place) is { } problem)
                        {
                            place.Add(name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
                            return problem;
                        }
                    }
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (Find(array[i], place) is { } problem)
                        {
                            place.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            return problem;
                        }
                    }
                    break;
                case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                    value.GetValue<string>();
                    break;
            }
            return null;
        }
        catch (ArgumentException)
        {
            return "The object {0} has a property given twice.";
        }
        catch (InvalidOperationException ex)
        {
            // A string is decoded from UTF-8 (the inner exception says so when it isn't), then its escapes are.
            var problem = ex.InnerException is DecoderFallbackException ? "isn't valid UTF-8" : "holds half of a surrogate pair";
            return (node is JsonObject ? "A property name in the object {0} " : "The text {0} ") + problem + ".";
        }
    }

    private const int LongestPlace = 200;

    private static string At(List<string> place)
    {
        if (place.Count == 0)
        {
            return "at the top level";
        }
        var pointer = "/" + string.Join('/', place);
        if (pointer.Length > LongestPlace)
        {
            // Names are the sender's, and can be as long as the request.
            pointer = pointer[..(char.IsHighSurrogate(pointer[LongestPlace - 1]) ? LongestPlace - 1 : LongestPlace)] + "…";
        }
        return $"at '{pointer}'";
    }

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
            // The escapes of halves are \ud800 to \udfff: a text without any isn't read, which would copy it.
            if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && reader.ValueIsEscaped &&
                (reader.ValueSpan.IndexOf("\\ud"u8) >= 0 || reader.ValueSpan.IndexOf("\\uD"u8) >= 0))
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
