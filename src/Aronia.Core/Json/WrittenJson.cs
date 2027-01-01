using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Json;

/// <summary>
/// A value as it is written, in a rented buffer. Writing one that was parsed and not yet read copies its text, without the
/// dictionaries and strings that looking inside it makes.
/// </summary>
internal sealed class WrittenJson : IDisposable
{
    private static readonly JsonWriterOptions Options = new() { SkipValidation = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly RentedBuffer _buffer = new();
    private readonly Utf8JsonWriter _writer;

    public WrittenJson() => _writer = new Utf8JsonWriter(_buffer, Options);

    public WrittenJson(JsonNode value)
        : this() => Write(value);

    public ReadOnlySpan<byte> Bytes => _buffer.Written;

    /// <summary>Writes another value in place of the last one.</summary>
    public void Write(JsonNode value)
    {
        _buffer.Clear();
        _writer.Reset();
        value.WriteTo(_writer);
        _writer.Flush();
    }

    public void Dispose()
    {
        _writer.Dispose();
        _buffer.Dispose();
    }
}
