using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Aronia.Media;

/// <summary>Builds the HMAC-SHA256 input of a signed media URL and writes its first 16 bytes as base64url.</summary>
internal ref struct MediaMac
{
    private const int StackBytes = 256;
    private const int MacBytes = 16;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private readonly byte[] _key;
    private readonly Span<byte> _stack;
    private ArrayBufferWriter<byte>? _heap;
    private int _length;

    public MediaMac(byte[] key, Span<byte> stack)
    {
        _key = key;
        _stack = stack;
        _length = 0;
        _heap = null;
    }

    public void Append(Guid value)
    {
        Span<char> chars = stackalloc char[36];
        _ = value.TryFormat(chars, out var written, "D");
        Append(chars[..written]);
    }

    // ASCII only.
    public void AppendAscii(char value)
    {
        Reserve(1)[0] = (byte)value;
        Advance(1);
    }

    public void Append(scoped ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return;
        }
        var count = Encoding.UTF8.GetByteCount(value);
        var span = Reserve(count);
        Encoding.UTF8.GetBytes(value, span);
        Advance(count);
    }

    public string Finish()
    {
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_key, WrittenSpan, hash);
        var mac = hash[..MacBytes];
        Span<char> chars = stackalloc char[22];
        var o = 0;
        for (var i = 0; i < MacBytes; i += 3)
        {
            var remaining = MacBytes - i;
            var group = (mac[i] << 16) | ((remaining > 1 ? mac[i + 1] : (byte)0) << 8) | (remaining > 2 ? mac[i + 2] : (byte)0);
            chars[o++] = Alphabet[(group >> 18) & 63];
            chars[o++] = Alphabet[(group >> 12) & 63];
            if (remaining > 1)
            {
                chars[o++] = Alphabet[(group >> 6) & 63];
            }
            if (remaining > 2)
            {
                chars[o++] = Alphabet[group & 63];
            }
        }
        return new string(chars[..o]);
    }

    private ReadOnlySpan<byte> WrittenSpan => _heap is null ? _stack[.._length] : _heap.WrittenSpan;

    private Span<byte> Reserve(int count)
    {
        if (_heap is null)
        {
            if (_length + count <= _stack.Length)
            {
                return _stack.Slice(_length, count);
            }
            _heap = new ArrayBufferWriter<byte>(Math.Max(StackBytes * 2, _length + count));
            _heap.Write(_stack[.._length]);
        }
        return _heap.GetSpan(count);
    }

    private void Advance(int count)
    {
        if (_heap is null)
        {
            _length += count;
        }
        else
        {
            _heap.Advance(count);
        }
    }
}
