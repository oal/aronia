using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Aronia.Problems;

namespace Aronia.Query;

/// <summary>
/// The tree's cursors (docs/spec/06-api.md#trees): opaque and signed like <see cref="QueryCursor"/>, but binary, since
/// a position holds a path from the walk's root (a sort key and an id per level, up to
/// <see cref="QueryEngine.MaxTreeDepth"/> levels deep). Layout: a format byte, the query's fingerprint (12 bytes: site,
/// locale, root and depth), a flags byte (inclusive, scan), the path's length, each level's id (16 bytes) and key
/// (length-prefixed UTF-8), and the scan position. Bodies over <see cref="CompressAbove"/> bytes are deflated when that
/// makes them shorter (ids made close together share their leading bytes, keys their prefixes). An HMAC-SHA256 tag (16
/// bytes) over the stored body follows; the whole is base64url. A cursor that doesn't verify, parse, or belong to the
/// query is <c>usage</c>/<c>badCursor</c>.
/// </summary>
public static class TreeCursor
{
    private const byte Plain = 1;
    private const byte Deflated = 2;
    private const int TagLength = 16;
    private const int FingerprintLength = 12;

    /// <summary>Bodies longer than this are deflated when it helps.</summary>
    internal const int CompressAbove = 160;

    /// <summary>The longest sort key a cursor carries (keys made outside Aronia, or by the halving appends of old, can be long).</summary>
    private const int MaxKey = 8192;

    /// <summary>The largest body a cursor inflates to: a path of the deepest tree with long keys, and no more.</summary>
    private const int MaxBody = 64 * 1024;

    /// <summary>What a tree cursor is bound to.</summary>
    public static byte[] Fingerprint(string siteId, string locale, Guid? root, int depth) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", "tree", siteId, locale, root?.ToString() ?? "", depth.ToString(System.Globalization.CultureInfo.InvariantCulture))))[..FingerprintLength];

    public static string Encode(TreePosition position, byte[] fingerprint, byte[] key)
    {
        var body = new MemoryStream();
        body.Write(fingerprint);
        body.WriteByte((byte)((position.Inclusive ? 1 : 0) | (position.ScanId is null ? 0 : 2)));
        WriteLength(body, position.Ids.Count);
        for (var i = 0; i < position.Ids.Count; i++)
        {
            WriteLevel(body, position.Keys[i], position.Ids[i]);
        }
        if (position.ScanId is { } scan)
        {
            WriteLevel(body, position.ScanKey ?? "", scan);
        }
        var raw = body.ToArray();
        var stored = raw;
        var format = Plain;
        if (raw.Length > CompressAbove)
        {
            var packed = new MemoryStream();
            using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                deflate.Write(raw);
            }
            if (packed.Length < raw.Length)
            {
                stored = packed.ToArray();
                format = Deflated;
            }
        }
        var signed = new byte[1 + stored.Length];
        signed[0] = format;
        stored.CopyTo(signed, 1);
        var tag = HMACSHA256.HashData(key, signed).AsSpan(0, TagLength);
        return Base64Url([.. signed, .. tag]);
    }

    /// <summary>The position a cursor holds, checked against the query (<paramref name="depth"/>: the deepest level a path can reach).</summary>
    public static TreePosition Decode(string cursor, byte[] fingerprint, byte[] key, int depth)
    {
        byte[] bytes;
        try
        {
            bytes = FromBase64Url(cursor);
        }
        catch (FormatException)
        {
            throw Bad("it doesn't parse");
        }
        if (bytes.Length < 1 + TagLength)
        {
            throw Bad("it doesn't parse");
        }
        var signed = bytes.AsSpan(0, bytes.Length - TagLength);
        if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(bytes.Length - TagLength), HMACSHA256.HashData(key, signed).AsSpan(0, TagLength)))
        {
            throw Bad("it isn't one this server issued");
        }
        try
        {
            var body = signed[0] switch
            {
                Plain => signed[1..].ToArray(),
                Deflated => Inflate(signed[1..].ToArray()),
                _ => throw Bad("it doesn't parse"),
            };
            var reader = new SpanReader(body);
            if (!reader.Bytes(FingerprintLength).SequenceEqual(fingerprint))
            {
                throw Bad("it belongs to another query");
            }
            var flags = reader.Byte();
            var count = reader.Length();
            // A path reaches at most the depth limit (its root at level 0); an empty one isn't a position.
            if (count < 1 || count > depth + 1 || flags > 3)
            {
                throw Bad("its values don't fit the query");
            }
            var keys = new string[count];
            var ids = new Guid[count];
            for (var i = 0; i < count; i++)
            {
                (keys[i], ids[i]) = reader.Level();
            }
            string? scanKey = null;
            Guid? scanId = null;
            if ((flags & 2) != 0)
            {
                (scanKey, var scan) = reader.Level();
                scanId = scan;
                if ((flags & 1) == 0)
                {
                    throw Bad("its values don't fit the query");
                }
            }
            if (!reader.AtEnd)
            {
                throw Bad("it doesn't parse");
            }
            return new TreePosition(keys, ids, (flags & 1) != 0, scanKey, scanId);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or InvalidDataException or DecoderFallbackException)
        {
            throw Bad("it doesn't parse");
        }
    }

    private static void WriteLevel(MemoryStream body, string key, Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        body.Write(bytes);
        var text = Encoding.UTF8.GetBytes(key);
        WriteLength(body, text.Length);
        body.Write(text);
    }

    private static void WriteLength(MemoryStream body, int value)
    {
        // LEB128: 7 bits a byte, low first.
        var v = (uint)value;
        do
        {
            var b = (byte)(v & 0x7F);
            v >>= 7;
            body.WriteByte(v == 0 ? b : (byte)(b | 0x80));
        }
        while (v != 0);
    }

    private static byte[] Inflate(byte[] stored)
    {
        using var inflate = new DeflateStream(new MemoryStream(stored), CompressionMode.Decompress);
        var output = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = inflate.Read(buffer)) > 0)
        {
            output.Write(buffer, 0, read);
            if (output.Length > MaxBody)
            {
                throw new InvalidDataException("too large");
            }
        }
        return output.ToArray();
    }

    private ref struct SpanReader(ReadOnlySpan<byte> span)
    {
        private readonly ReadOnlySpan<byte> _span = span;
        private int _at;

        public readonly bool AtEnd => _at == _span.Length;

        public byte Byte() => _span[_at++];

        public ReadOnlySpan<byte> Bytes(int count)
        {
            var slice = _span.Slice(_at, count);
            _at += count;
            return slice;
        }

        public int Length()
        {
            var value = 0;
            for (var shift = 0; ; shift += 7)
            {
                if (shift > 21)
                {
                    throw new InvalidDataException("length");
                }
                var b = Byte();
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return value;
                }
            }
        }

        public (string Key, Guid Id) Level()
        {
            var id = new Guid(Bytes(16), bigEndian: true);
            var length = Length();
            if (length > MaxKey)
            {
                throw new InvalidDataException("key");
            }
            return (Strict.GetString(Bytes(length)), id);
        }
    }

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static ProblemException Bad(string why) =>
        Fail.Usage(UsageReason.BadCursor, $"The cursor can't be used: {why}.", "Send back the next value of the previous page unchanged, with the same query.",
            [new ProblemError("/cursor", "badCursor", why)]);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        if (padded.Length % 4 == 1)
        {
            throw new FormatException();
        }
        return Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
    }
}
