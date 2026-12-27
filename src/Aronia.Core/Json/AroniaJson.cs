using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Serialization;

namespace Aronia.Json;

/// <summary>
/// The JSON settings for the wire and for storage: the source-generated contract, plus an encoder that doesn't
/// escape ordinary characters (apostrophes, non-ASCII letters) needlessly.
/// </summary>
public static class AroniaJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>The context every surface serializes with.</summary>
    public static AroniaJsonContext Context { get; } = new(Options);

    /// <summary>Writer options matching <see cref="Options"/>, for hand-written JSON responses.</summary>
    public static JsonWriterOptions WriterOptions { get; } = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = StoredJson.MaxDepth };

    private static JsonSerializerOptions CreateOptions() => new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.Strict,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = StoredJson.MaxDepth,
        Converters = { new UtcInstantConverter() },
    };
}

/// <summary>Instants on the wire are RFC 3339 in UTC with a <c>Z</c>: <c>2027-03-01T09:30:00Z</c>.</summary>
public sealed class UtcInstantConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(FieldJson.FormatInstant(value));
}
