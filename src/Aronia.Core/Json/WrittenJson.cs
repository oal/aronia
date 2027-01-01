using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Json;

/// <summary>
/// A value as it is written, in a rented buffer. Writing one that was parsed and not yet read copies its text, without the
/// dictionaries and strings that looking inside it makes.
/// </summary>
internal sealed class WrittenJson : IBufferWriter<byte>, IDisposable
{
    private static readonly JsonWriterOptions Options = new() { SkipValidation = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Utf8JsonWriter _writer;
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);
    private int _length;

    public WrittenJson() => _writer = new Utf8JsonWriter(this, Options);

    public WrittenJson(JsonNode value)
        : this() => Write(value);

    public ReadOnlySpan<byte> Bytes => _buffer.AsSpan(0, _length);

    /// <summary>Writes another value in place of the last one.</summary>
    public void Write(JsonNode value)
    {
        _length = 0;
        _writer.Reset();
        value.WriteTo(_writer);
        _writer.Flush();
    }

    public void Advance(int count) => _length += count;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        var needed = _length + Math.Max(sizeHint, 1);
        if (needed > _buffer.Length)
        {
            var larger = ArrayPool<byte>.Shared.Rent(Math.Max(needed, _buffer.Length * 2));
            Bytes.CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
        return _buffer.AsMemory(_length);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public void Dispose()
    {
        _writer.Dispose();
        ArrayPool<byte>.Shared.Return(_buffer);
    }
}
