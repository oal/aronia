using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Aronia.Media;

/// <summary>
/// Metadata that a scan of a file's bytes doesn't see whole: what a JPEG has in several segments, and a PNG's chunks, before its picture or
/// behind it, compressed or written as hexadecimal. What is read and unpacked for one file is bounded; one that has more counts as one with a location.
/// </summary>
public static class PartedMetadata
{
    /// <summary>What is read and unpacked for one file, all its parts together. XMP with a depth map in it takes a few megabytes.</summary>
    private const int MaxBytes = 64 * 1024 * 1024;

    /// <summary>The start of an extended XMP segment; its id (32 characters), full length and offset follow.</summary>
    private static ReadOnlySpan<byte> ExtendedXmp => "http://ns.adobe.com/xmp/extension/\0"u8;

    internal static bool HasLocation(string path, LocationMetadata.Budget budget, CancellationToken cancellationToken)
    {
        Span<byte> head = stackalloc byte[8];
        using var file = new PartReader(path, cancellationToken);
        return file.Read(head)
            && (head.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]) ? InPng(file, budget)
                : head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) && InJpeg(path, budget, cancellationToken));
    }

    /// <summary>The EXIF block a PNG has, wherever it is; null without one, or with one no credit needs (over 4 MB).</summary>
    public static byte[]? PngExif(string path)
    {
        Span<byte> type = stackalloc byte[4];
        using var file = new PartReader(path, CancellationToken.None);
        file.Skip(8);
        while (ImageParts.NextChunk(file, type, out var length) && !type.SequenceEqual("IEND"u8))
        {
            if (type.SequenceEqual("eXIf"u8) && length <= 4 * 1024 * 1024)
            {
                var block = new byte[length];
                return file.Read(block) ? block : null;
            }
            file.Skip(length + 4L);
        }
        return null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // JPEG: extended XMP (APP1) and content credentials (APP11), cut anywhere to fit their segments
    // -----------------------------------------------------------------------------------------------------------------

    private static bool InJpeg(string path, LocationMetadata.Budget budget, CancellationToken cancellationToken)
    {
        using var file = new PartReader(path, cancellationToken);
        var parts = new List<(string Of, uint At, byte[] Data)>();
        var left = MaxBytes;
        // To the end of the file: a second picture behind the first has segments of its own.
        while (ImageParts.NextSegment(file, out var marker, out var length))
        {
            if (marker is not (0xE1 or 0xEB))
            {
                file.Skip(length);
                continue;
            }
            if ((left -= length) < 0)
            {
                return true;
            }
            var segment = new byte[length];
            if (!file.Read(segment))
            {
                break;
            }
            if (marker == 0xE1 && segment.Length > 75 && segment.AsSpan().StartsWith(ExtendedXmp))
            {
                parts.Add((Encoding.Latin1.GetString(segment, 35, 32), BinaryPrimitives.ReadUInt32BigEndian(segment.AsSpan(71)), segment[75..]));
            }
            else if (marker == 0xEB && segment.Length > 16 && segment.AsSpan().StartsWith("JP"u8))
            {
                // Which box (2 bytes), which part of it (4), then the box's own length and type, again in every part.
                var skip = BinaryPrimitives.ReadUInt32BigEndian(segment.AsSpan(8)) == 1 ? 24 : 16;
                parts.Add(($"JP{BinaryPrimitives.ReadUInt16BigEndian(segment.AsSpan(2))}", BinaryPrimitives.ReadUInt32BigEndian(segment.AsSpan(4)),
                    segment[Math.Min(skip, segment.Length)..]));
            }
        }
        foreach (var whole in parts.GroupBy(p => p.Of, StringComparer.Ordinal).Where(g => g.Skip(1).Any()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var joined = new MemoryStream();
            foreach (var (_, _, data) in whole.OrderBy(p => p.At))
            {
                joined.Write(data);
            }
            if (LocationMetadata.IsIn(joined.GetBuffer().AsSpan(0, (int)joined.Length), budget))
            {
                return true;
            }
        }
        return false;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // PNG: EXIF and texts
    // -----------------------------------------------------------------------------------------------------------------

    private static bool InPng(PartReader file, LocationMetadata.Budget budget)
    {
        Span<byte> type = stackalloc byte[4];
        var left = MaxBytes;
        // Past the picture's end too, where some readers go on.
        for (var count = 0; ImageParts.NextChunk(file, type, out var length); count++)
        {
            if (count > ImageParts.MaxPngChunks)
            {
                return true;
            }
            var exif = type.SequenceEqual("eXIf"u8);
            if (!exif && !type.SequenceEqual("tEXt"u8) && !type.SequenceEqual("zTXt"u8) && !type.SequenceEqual("iTXt"u8))
            {
                file.Skip(length + 4L);
                continue;
            }
            if ((left -= length) < 0)
            {
                return true;
            }
            var data = new byte[length];
            if (!file.Read(data))
            {
                return false;
            }
            file.Skip(4);
            if (exif ? LocationMetadata.IsInExif(data, budget) : InText(type[0], data, ref left, budget))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A text chunk, by its first letter (<c>t</c>, <c>z</c>, <c>i</c>): a name and a text, which may be compressed.</summary>
    private static bool InText(byte kind, ReadOnlySpan<byte> data, ref int left, LocationMetadata.Budget budget)
    {
        var end = data.IndexOf((byte)0);
        if (end < 0)
        {
            return false;
        }
        var name = Encoding.Latin1.GetString(data[..end]);
        var text = data[(end + 1)..];
        var compressed = kind == (byte)'z';
        if (kind == (byte)'i')
        {
            // Whether it is compressed, how, then its language and its name in that language.
            compressed = !text.IsEmpty && text[0] != 0;
            text = text.Length < 2 ? [] : text[2..];
            for (var i = 0; i < 2; i++)
            {
                text = text[(text.IndexOf((byte)0) + 1)..];
            }
        }
        else if (compressed)
        {
            text = text.IsEmpty ? [] : text[1..];
        }
        if (compressed)
        {
            if (!TryUnpack(text, ref left, out var unpacked))
            {
                return true;
            }
            text = unpacked;
        }
        // ImageMagick writes each EXIF field as a text too (exif:GPSLatitude, 59/1,54/1,0/1). A coordinate is a few dozen characters.
        return LocationMetadata.IsCoordinate(name, Encoding.Latin1.GetString(text[..Math.Min(text.Length, 256)]))
            || LocationMetadata.IsIn(text, budget)
            || InProfile(text, budget);
    }

    /// <summary>What a text unpacks to, as far as it can be read; false when it is more than the file has left.</summary>
    private static bool TryUnpack(ReadOnlySpan<byte> packed, ref int left, out byte[] unpacked)
    {
        using var output = new MemoryStream();
        using var zlib = new ZLibStream(new MemoryStream(packed.ToArray()), CompressionMode.Decompress);
        var buffer = new byte[16 * 1024];
        unpacked = [];
        try
        {
            int n;
            while ((n = zlib.Read(buffer)) > 0)
            {
                if ((left -= n) < 0)
                {
                    return false;
                }
                output.Write(buffer, 0, n);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            // Damaged from here on, or packed with a dictionary nobody has (an IOException): what came before is what a reader sees.
        }
        unpacked = output.ToArray();
        return true;
    }

    /// <summary>
    /// A block as ImageMagick writes it, <c>\nexif\n    1234\n4578…</c>: its kind, its length, and its bytes as hexadecimal in lines. The text is named
    /// <c>Raw profile type exif</c>, but other programs shorten the name when they write the file again.
    /// </summary>
    private static bool InProfile(ReadOnlySpan<byte> text, LocationMetadata.Budget budget)
    {
        for (var i = 0; i < 2; i++)
        {
            var word = text.IndexOfAnyExcept(" \t\r\n"u8);
            text = word < 0 ? [] : text[word..];
            var after = text.IndexOfAny(" \t\r\n"u8);
            text = after < 0 ? [] : text[after..];
        }
        var block = new byte[text.Length / 2];
        var digits = 0;
        foreach (var c in text)
        {
            if (char.IsAsciiHexDigit((char)c))
            {
                var value = (byte)(c <= (byte)'9' ? c - '0' : (c | 0x20) - 'a' + 10);
                if (digits / 2 < block.Length)
                {
                    block[digits / 2] |= (byte)(digits % 2 == 0 ? value << 4 : value);
                }
                digits++;
            }
            else if (!char.IsWhiteSpace((char)c))
            {
                break;
            }
        }
        var bytes = block.AsSpan(0, Math.Min(block.Length, digits / 2));
        return LocationMetadata.IsIn(bytes, budget) || LocationMetadata.IsInExif(bytes, budget);
    }
}
