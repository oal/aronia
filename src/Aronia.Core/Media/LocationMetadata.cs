using System.Buffers;
using System.Buffers.Binary;

namespace Aronia.Media;

/// <summary>
/// Finds the place an image says it was taken at (or shows) in its metadata, whichever form carries it: EXIF's GPS fields, XMP's
/// GPS and place properties, IPTC's place fields, and the position of a video some phones keep behind a photo. It looks at
/// bytes, so it also sees what an image library doesn't expose (a second image in a JPEG, XMP in a GIF), but not what is
/// compressed: an <see cref="IImageProcessor"/> reports that in <see cref="ImageInfo.HasLocation"/>.
/// </summary>
public static class LocationMetadata
{
    /// <summary>What a window of a file is scanned with again in the next one: more than the longest metadata segment of a JPEG.</summary>
    private const int Overlap = 128 * 1024;

    private const int Window = 1024 * 1024;

    /// <summary>XMP properties that name a place, after their namespace's prefix.</summary>
    private static readonly byte[][] Properties =
    [
        [.. ":GPSLatitude"u8], [.. ":GPSLongitude"u8], [.. ":GPSDestLatitude"u8], [.. ":GPSDestLongitude"u8], [.. ":GPSAreaInformation"u8],
        [.. ":LocationCreated"u8], [.. ":LocationShown"u8], [.. ":Location"u8], [.. ":CountryCode"u8], [.. ":City"u8], [.. ":State"u8], [.. ":Country"u8],
    ];

    /// <summary>What a namespace's prefix is written with.</summary>
    private static readonly SearchValues<byte> PrefixBytes = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-."u8);

    /// <summary>Whether the file has a location in metadata that isn't compressed.</summary>
    public static bool IsInFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);
        var buffer = new byte[(int)Math.Clamp(file.Length, 1, Window)];
        var kept = 0;
        while (true)
        {
            var read = file.ReadAtLeast(buffer.AsSpan(kept), buffer.Length - kept, throwOnEndOfStream: false);
            var filled = kept + read;
            if (IsIn(buffer.AsSpan(0, filled)))
            {
                return true;
            }
            if (filled < buffer.Length || file.Position >= file.Length)
            {
                return false;
            }
            kept = Overlap;
            buffer.AsSpan(filled - kept, kept).CopyTo(buffer);
        }
    }

    /// <summary>Whether bytes of a file, or of one metadata block, hold a location.</summary>
    public static bool IsIn(ReadOnlySpan<byte> data) => InXmp(data) || InExif(data) || InIptc(data) || InVideo(data);

    /// <summary>Whether an EXIF field by its name says where: not the GPS fields that only say when, how or which way.</summary>
    public static bool IsExifPlace(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.EndsWith("GPSLatitude", StringComparison.Ordinal) || name.EndsWith("GPSLongitude", StringComparison.Ordinal)
            || name.EndsWith("GPSDestLatitude", StringComparison.Ordinal) || name.EndsWith("GPSDestLongitude", StringComparison.Ordinal)
            || name.EndsWith("GPSAreaInformation", StringComparison.Ordinal);
    }

    private static bool InXmp(ReadOnlySpan<byte> data)
    {
        foreach (var property in Properties)
        {
            var rest = data;
            int at;
            while ((at = rest.IndexOf(property)) >= 0)
            {
                // An element's end tag has nothing of its own: what follows it is the next one's.
                var start = rest[..at].LastIndexOfAnyExcept(PrefixBytes);
                var ends = start > 0 && rest[start] == (byte)'/' && rest[start - 1] == (byte)'<';
                rest = rest[(at + property.Length)..];
                if (!ends && HasValue(rest))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Whether what follows a property's name is a value: <c>="…"</c>, or an element that isn't empty. Templates leave empty ones behind.</summary>
    private static bool HasValue(ReadOnlySpan<byte> after)
    {
        var text = Trim(after);
        if (text.IsEmpty)
        {
            return false;
        }
        switch (text[0])
        {
            case (byte)'=':
                text = Trim(text[1..]);
                return text.Length > 1 && text[0] is (byte)'"' or (byte)'\'' && text[1] != text[0];
            case (byte)'>':
                text = Trim(text[1..]);
                return !text.IsEmpty && !text.StartsWith("</"u8);
            default:
                // An element with attributes (rdf:parseType="Resource"), or a longer name.
                return text.Length < after.Length && text[0] != (byte)'/';
        }
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> text)
    {
        var start = text.IndexOfAnyExcept(" \t\r\n"u8);
        return start < 0 ? [] : text[start..];
    }

    private static bool InExif(ReadOnlySpan<byte> data)
    {
        var rest = data;
        int at;
        while ((at = rest.IndexOf("Exif\0\0"u8)) >= 0)
        {
            rest = rest[(at + 6)..];
            if (InTiff(rest))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether EXIF's fields (a TIFF header and its first folder) point to GPS fields that say where.</summary>
    private static bool InTiff(ReadOnlySpan<byte> tiff)
    {
        var little = tiff.StartsWith("II*\0"u8);
        if (!little && !tiff.StartsWith("MM\0*"u8))
        {
            return false;
        }
        return Folder(tiff, U32(tiff, 4, little), little, out var gps, first: true) && Folder(tiff, gps, little, out _, first: false);
    }

    /// <summary>In the first folder, whether it points to a GPS folder, and where; in that one, whether it has a field that says where.</summary>
    private static bool Folder(ReadOnlySpan<byte> tiff, long offset, bool little, out long gps, bool first)
    {
        gps = 0;
        if (offset < 8 || offset + 2 > tiff.Length)
        {
            return false;
        }
        var count = U16(tiff, (int)offset, little);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)offset + 2 + (12 * i);
            if (entry + 12 > tiff.Length)
            {
                return false;
            }
            var tag = U16(tiff, entry, little);
            if (first && tag == 0x8825)
            {
                gps = U32(tiff, entry + 8, little);
                return true;
            }
            // GPSLatitude, GPSLongitude, GPSDestLatitude, GPSDestLongitude, GPSAreaInformation.
            if (!first && tag is 2 or 4 or 20 or 22 or 28 && U32(tiff, entry + 4, little) > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static int U16(ReadOnlySpan<byte> data, int at, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt16BigEndian(data[at..]);

    private static long U32(ReadOnlySpan<byte> data, int at, bool little) =>
        data.Length < at + 4 ? 0 : little ? BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt32BigEndian(data[at..]);

    /// <summary>IPTC's records, which Photoshop's resources (<c>8BIM</c>, 0x0404) carry.</summary>
    private static bool InIptc(ReadOnlySpan<byte> data)
    {
        var rest = data;
        int at;
        while ((at = rest.IndexOf("8BIM\x04\x04"u8)) >= 0)
        {
            rest = rest[(at + 6)..];
            // The resource's name (its length, then padded to an even size), and its size.
            if (rest.IsEmpty)
            {
                return false;
            }
            var head = (rest[0] + 2) & ~1;
            if (rest.Length < head + 4)
            {
                return false;
            }
            var size = (int)Math.Min(U32(rest, head, little: false), rest.Length - head - 4);
            if (InRecords(rest.Slice(head + 4, size)))
            {
                return true;
            }
        }
        // The records alone, as some files keep them.
        return data.Length > 1 && data[0] == 0x1C && data[1] is 1 or 2 && InRecords(data);
    }

    private static bool InRecords(ReadOnlySpan<byte> records)
    {
        while (records.Length > 5 && records[0] == 0x1C)
        {
            var size = U16(records, 3, little: false);
            // City, sublocation, province or state, country code and name, and the content location's code and name.
            if (records[1] == 2 && records[2] is 90 or 92 or 95 or 100 or 101 or 26 or 27 && size > 0)
            {
                return true;
            }
            if (size + 5 > records.Length)
            {
                return false;
            }
            records = records[(5 + size)..];
        }
        return false;
    }

    /// <summary>A video's position (ISO 6709, <c>+59.91+010.75/</c>), as MP4 and QuickTime name it.</summary>
    private static bool InVideo(ReadOnlySpan<byte> data)
    {
        if (data.IndexOf("location.ISO6709"u8) >= 0)
        {
            return true;
        }
        var rest = data;
        int at;
        while ((at = rest.IndexOf((ReadOnlySpan<byte>)[0xA9, (byte)'x', (byte)'y', (byte)'z'])) >= 0)
        {
            rest = rest[(at + 4)..];
            if (rest.Length > 5 && rest[4] is (byte)'+' or (byte)'-' && char.IsAsciiDigit((char)rest[5]))
            {
                return true;
            }
        }
        return false;
    }
}
