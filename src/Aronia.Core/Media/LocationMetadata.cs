using System.Buffers.Binary;

namespace Aronia.Media;

/// <summary>
/// Finds the coordinates an image's metadata holds, whichever form carries them: EXIF's GPS fields, XMP's GPS properties (in
/// UTF-8 or UTF-16, and as JSON or CBOR in a content credential), and the position of a video some phones keep behind a photo. A place's name
/// (a city, a country) is text someone wrote for the photo and isn't one. It looks at bytes, so it also sees what an image library
/// doesn't expose (a second image in a JPEG, XMP in a GIF, what a PNG has behind its picture), and what a file has in parts or compressed:
/// a JPEG's metadata over several segments, a PNG's texts. Its work is linear in the file's size: a file whose metadata would take more is
/// one with a location.
/// </summary>
public static class LocationMetadata
{
    private const int Window = 1024 * 1024;

    /// <summary>What a window of a file is scanned with again in the next one: more than the longest metadata segment of a JPEG.</summary>
    private const int Overlap = 128 * 1024;

    /// <summary>The EXIF fields read for one file, every EXIF block in it together. A photo has a few hundred.</summary>
    private const int MaxFields = 100_000;

    /// <summary>EXIF's names for them.</summary>
    private static readonly string[] Coordinates = ["GPSLatitude", "GPSLongitude", "GPSDestLatitude", "GPSDestLongitude"];

    /// <summary>What is read after a property's name to see whether it has a value.</summary>
    private const int ValueLength = 256;

    internal sealed class Budget
    {
        private int _fields = MaxFields;

        public bool Spent => _fields < 0;

        public bool Take() => --_fields >= 0;
    }

    /// <summary>Whether the file has coordinates in metadata that isn't compressed.</summary>
    public static bool IsInFile(string path, CancellationToken cancellationToken = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);
        var size = (int)Math.Clamp(file.Length, 1, Window);
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var buffer = rented.AsSpan(0, size);
            var budget = new Budget();
            var kept = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var filled = kept + file.ReadAtLeast(buffer[kept..], buffer.Length - kept, throwOnEndOfStream: false);
                if (IsIn(buffer[..filled], budget))
                {
                    return true;
                }
                if (filled < buffer.Length || file.Position >= file.Length)
                {
                    return PartedMetadata.HasLocation(path, budget, cancellationToken);
                }
                kept = Overlap;
                buffer.Slice(filled - kept, kept).CopyTo(buffer);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Whether bytes of a file, or of one metadata block, hold coordinates.</summary>
    public static bool IsIn(ReadOnlySpan<byte> data) => IsIn(data, new Budget());

    /// <summary>Whether a block of EXIF, with its header (<c>Exif</c>) or without, holds coordinates.</summary>
    public static bool IsInExif(ReadOnlySpan<byte> block) => IsInExif(block, new Budget());

    internal static bool IsInExif(ReadOnlySpan<byte> block, Budget budget) => InTiff(block, budget) || InExif(block, budget) || budget.Spent;

    internal static bool IsIn(ReadOnlySpan<byte> data, Budget budget) => InProperties(data) || InExif(data, budget) || InVideo(data);

    /// <summary>
    /// Whether an EXIF field, by its name and its value as text (<c>59/1 54/1 0/1</c>, or with commas), is a coordinate: not one of the GPS fields
    /// that say when, how or which way, and not one left empty (<c>0/0 0/0 0/0</c>).
    /// </summary>
    public static bool IsCoordinate(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (!Coordinates.Any(c => name.EndsWith(c, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        var end = value.IndexOf('(', StringComparison.Ordinal);
        var parts = (end < 0 ? value : value[..end]).Split([' ', ',', '\0', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => !p.EndsWith("/0", StringComparison.Ordinal));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Properties by name: XMP, JSON, CBOR
    // -----------------------------------------------------------------------------------------------------------------

    private static bool InProperties(ReadOnlySpan<byte> data) =>
        Named(data, "Latitude"u8, 1, 0) || Named(data, "Longitude"u8, 1, 0)
        || Named(data, "L\0a\0t\0i\0t\0u\0d\0e\0"u8, 2, 0) || Named(data, "L\0o\0n\0g\0i\0t\0u\0d\0e\0"u8, 2, 0)
        || Named(data, "\0L\0a\0t\0i\0t\0u\0d\0e"u8, 2, 1) || Named(data, "\0L\0o\0n\0g\0i\0t\0u\0d\0e"u8, 2, 1);

    /// <summary>A GPS property whose name ends so and that has a value; each character takes <paramref name="width"/> bytes, the last of them at <paramref name="low"/>.</summary>
    private static bool Named(ReadOnlySpan<byte> data, ReadOnlySpan<byte> name, int width, int low)
    {
        Span<byte> before = stackalloc byte[48];
        Span<byte> after = stackalloc byte[ValueLength];
        var from = 0;
        int at;
        while ((at = data[from..].IndexOf(name)) >= 0)
        {
            var start = from + at;
            from = start + name.Length;
            // The characters before the name, the nearest last; and those after it. A fixed number of both, so each name costs the same.
            var led = Math.Min(before.Length, start / width);
            for (var i = 0; i < led; i++)
            {
                before[i] = data[start - ((led - i) * width) + low];
            }
            var prefix = before[..led];
            if (EndsWith(prefix, "gpsdest"u8))
            {
                prefix = prefix[..^7];
            }
            else if (EndsWith(prefix, "gps"u8))
            {
                prefix = prefix[..^3];
            }
            else
            {
                continue;
            }
            var follow = Math.Min(after.Length, (data.Length - from) / width);
            for (var i = 0; i < follow; i++)
            {
                after[i] = data[from + (i * width) + low];
            }
            // An element's end tag has nothing of its own: what follows it is the next one's.
            if (!IsEndTag(prefix) && HasValue(after[..follow], cut: follow == after.Length))
            {
                return true;
            }
        }
        return false;
    }

    private static bool EndsWith(ReadOnlySpan<byte> text, ReadOnlySpan<byte> lower)
    {
        if (text.Length < lower.Length)
        {
            return false;
        }
        var end = text[^lower.Length..];
        for (var i = 0; i < lower.Length; i++)
        {
            if ((end[i] | 0x20) != lower[i])
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsEndTag(ReadOnlySpan<byte> prefix)
    {
        for (var i = prefix.Length - 1; i >= 0; i--)
        {
            if (!char.IsAsciiLetterOrDigit((char)prefix[i]) && prefix[i] is not ((byte)':' or (byte)'-' or (byte)'_' or (byte)'.'))
            {
                return prefix[i] == (byte)'/' && i > 0 && prefix[i - 1] == (byte)'<';
            }
        }
        return false;
    }

    /// <summary>Whether what follows a property's name is a value: an attribute's, an element's, or a JSON or CBOR member's. Templates leave empty ones behind.</summary>
    private static bool HasValue(ReadOnlySpan<byte> after, bool cut)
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
                return text.Length > 1 && text[0] is (byte)'"' or (byte)'\'' && Trim(text[1..]) is { IsEmpty: false } value && value[0] != text[0];
            case (byte)'"':
                text = Trim(text[1..]);
                return !text.IsEmpty && text[0] == (byte)':' && InJson(Trim(text[1..]));
            case (byte)'>':
                return InElement(text[1..], cut);
            case (byte)'/':
                return false;
            default:
                // An element with attributes (rdf:parseType="Resource"), CBOR's short text (its length, then "59,54.0N"), or a longer name.
                return text.Length < after.Length ? InTag(text, cut) : text.Length > 1 && text[0] is >= 0x61 and <= 0x78 && IsNumber(text[0] == 0x78 && text.Length > 2 ? text[2] : text[1]);
        }
    }

    private static bool IsNumber(byte c) => c is >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'+';

    /// <summary>The rest of a start tag, then its content. Its own attributes (xml:lang, rdf:parseType) aren't values.</summary>
    private static bool InTag(ReadOnlySpan<byte> text, bool cut)
    {
        var end = text.IndexOf((byte)'>');
        return end < 0 ? cut : text[..end].IndexOf("value"u8) >= 0 || (!text[..end].EndsWith("/"u8) && InElement(text[(end + 1)..], cut));
    }

    /// <summary>Whether text comes before the element ends: an empty bag has only tags. Where more follows than was read (<paramref name="cut"/>), it counts as text; where the data ends, the next window has the rest.</summary>
    private static bool InElement(ReadOnlySpan<byte> text, bool cut)
    {
        while (true)
        {
            text = Trim(text);
            if (!text.IsEmpty && text[0] != (byte)'<')
            {
                return true;
            }
            var end = text.IndexOf((byte)'>');
            if (end < 0)
            {
                return cut;
            }
            var tag = text[..end];
            if (EndsProperty(tag))
            {
                return false;
            }
            text = text[(end + 1)..];
        }
    }

    /// <summary>Whether a tag closes the property itself, rather than an array or an item in it.</summary>
    private static bool EndsProperty(ReadOnlySpan<byte> tag) => tag.StartsWith("</"u8) && (tag.EndsWith("itude"u8) || Trim(tag[2..]).IsEmpty);

    private static bool InJson(ReadOnlySpan<byte> value) =>
        !value.IsEmpty && value[0] switch
        {
            (byte)'"' => Trim(value[1..]) is { IsEmpty: false } text && text[0] != (byte)'"',
            (byte)'[' or (byte)'{' => Trim(value[1..]) is { IsEmpty: false } text && text[0] is not ((byte)']' or (byte)'}'),
            (byte)'n' => false,
            _ => true,
        };

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> text)
    {
        var start = text.IndexOfAnyExcept(" \t\r\n"u8);
        return start < 0 ? [] : text[start..];
    }

    // -----------------------------------------------------------------------------------------------------------------
    // EXIF
    // -----------------------------------------------------------------------------------------------------------------

    private static bool InExif(ReadOnlySpan<byte> data, Budget budget)
    {
        var rest = data;
        int at;
        // The header ends with two zeros, but readers take any byte for the second.
        while ((at = rest.IndexOf("Exif\0"u8)) >= 0)
        {
            rest = rest[(at + 5)..];
            // Many blocks can point into one long folder: past the budget, the file counts as one with a location.
            if ((!rest.IsEmpty && InTiff(rest[1..], budget)) || budget.Spent)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether EXIF's fields (a TIFF header and its first folder) point to GPS fields that hold coordinates.</summary>
    private static bool InTiff(ReadOnlySpan<byte> tiff, Budget budget)
    {
        var little = tiff.StartsWith("II*\0"u8);
        if (!little && !tiff.StartsWith("MM\0*"u8))
        {
            return false;
        }
        var fields = Folder(tiff, U32(tiff, 4, little), little);
        for (var i = 0; i < fields.Length && budget.Take(); i += 12)
        {
            // A pointer to an empty folder doesn't end it: another may follow.
            if (U16(fields, i, little) == 0x8825 && InGps(tiff, Folder(tiff, U32(fields, i + 8, little), little), little, budget))
            {
                return true;
            }
        }
        return false;
    }

    private static bool InGps(ReadOnlySpan<byte> tiff, ReadOnlySpan<byte> fields, bool little, Budget budget)
    {
        for (var i = 0; i < fields.Length && budget.Take(); i += 12)
        {
            // GPSLatitude, GPSLongitude, GPSDestLatitude, GPSDestLongitude: up to three fractions, kept elsewhere in the block.
            if (U16(fields, i, little) is not (2 or 4 or 20 or 22))
            {
                continue;
            }
            var at = U32(fields, i + 8, little);
            for (var n = 0; n < Math.Min(3, U32(fields, i + 4, little)); n++)
            {
                var fraction = at + (8 * n);
                // A fraction over zero is one nobody filled in; one that can't be read may be a coordinate.
                if (fraction + 8 > tiff.Length || U32(tiff, (int)fraction + 4, little) != 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>A folder's fields, 12 bytes each, as many as the data has.</summary>
    private static ReadOnlySpan<byte> Folder(ReadOnlySpan<byte> tiff, long offset, bool little)
    {
        if (offset < 8 || offset + 2 > tiff.Length)
        {
            return [];
        }
        var fields = tiff[((int)offset + 2)..];
        return fields[..(Math.Min(U16(tiff, (int)offset, little), fields.Length / 12) * 12)];
    }

    private static int U16(ReadOnlySpan<byte> data, int at, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt16BigEndian(data[at..]);

    private static long U32(ReadOnlySpan<byte> data, int at, bool little) =>
        data.Length < at + 4 ? 0 : little ? BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt32BigEndian(data[at..]);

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
