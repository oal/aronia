using System.Buffers.Binary;

namespace Aronia.Media;

/// <summary>
/// The parts an image file is made of (a JPEG's segments, a PNG's and a WebP's chunks, an AVIF's boxes), and how many it may
/// have: what an image library does for each part is work before any pixel is looked at, and for some kinds it grows with the
/// parts before it. The parts are counted before the library opens the file. A GIF isn't counted: its blocks cost next to nothing.
/// </summary>
internal static class ImageParts
{
    /// <summary>
    /// A JPEG's segments. One holds up to 64 KB, so the longest color profile takes 255 of them, and depth maps, extended XMP and content
    /// credentials of 30 MB 480; its tables and scans are a few dozen.
    /// </summary>
    public const int MaxJpegSegments = 4_096;

    /// <summary>A PNG's chunks. Encoders write the picture in chunks of 8 KB or more, a few in 1 or 2 KB.</summary>
    public const int MaxPngChunks = 100_000;

    /// <summary>A WebP's chunks: two or three for each frame of an animation.</summary>
    public const int MaxWebpChunks = 16_384;

    /// <summary>An AVIF's or HEIC's outermost boxes: a handful. The image library limits the ones inside them.</summary>
    public const int MaxBoxes = 4_096;

    /// <summary>Refuses a file with more parts than any real image has.</summary>
    /// <exception cref="InvalidImageException">It has more.</exception>
    public static void Check(string path, string mediaType, CancellationToken cancellationToken = default)
    {
        using var file = new PartReader(path, cancellationToken);
        var (name, most, many) = mediaType switch
        {
            "image/jpeg" => ("segments", MaxJpegSegments, ManySegments(file)),
            "image/png" => ("chunks", MaxPngChunks, ManyChunks(file)),
            "image/webp" => ("chunks", MaxWebpChunks, ManyRiffChunks(file)),
            "image/avif" or "image/heic" => ("boxes", MaxBoxes, ManyBoxes(file)),
            _ => ("", 0, false),
        };
        if (many)
        {
            throw new InvalidImageException($"it is made of more than {most} {name}, which no camera or program writes");
        }
    }

    private static bool ManySegments(PartReader file)
    {
        var count = 0;
        // What follows the end of the image (a second one, a video) isn't opened with it.
        while (NextSegment(file, out var marker, out var length) && marker != EndOfImage)
        {
            if (++count > MaxJpegSegments)
            {
                return true;
            }
            file.Skip(length);
        }
        return false;
    }

    private static bool ManyChunks(PartReader file)
    {
        Span<byte> type = stackalloc byte[4];
        file.Skip(8);
        var count = 0;
        while (NextChunk(file, type, out var length) && !type.SequenceEqual("IEND"u8))
        {
            if (++count > MaxPngChunks)
            {
                return true;
            }
            file.Skip(length + 4L);
        }
        return false;
    }

    private static bool ManyRiffChunks(PartReader file)
    {
        Span<byte> head = stackalloc byte[12];
        if (!file.Read(head))
        {
            return false;
        }
        // The file's own length ends it (WEBP counted in), whatever is behind.
        var left = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) - 4L;
        var count = 0;
        while (left >= 8 && file.Read(head[..8]))
        {
            if (++count > MaxWebpChunks)
            {
                return true;
            }
            var length = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
            // A frame's own chunks follow 16 bytes about the frame.
            var step = head.StartsWith("ANMF"u8) ? Math.Min(16L, length) : length + (long)(length & 1);
            left -= 8 + step;
            file.Skip(step);
        }
        return false;
    }

    private static bool ManyBoxes(PartReader file)
    {
        Span<byte> head = stackalloc byte[8];
        Span<byte> longer = stackalloc byte[8];
        var count = 0;
        while (file.Read(head))
        {
            if (++count > MaxBoxes)
            {
                return true;
            }
            long rest = BinaryPrimitives.ReadUInt32BigEndian(head) - 8L;
            if (rest == 1 - 8)
            {
                if (!file.Read(longer))
                {
                    return false;
                }
                rest = (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(longer), long.MaxValue) - 16;
            }
            // A length of 0 says the box goes on to the end; other short ones say nothing.
            if (rest < 0 || !file.Skip(rest))
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>A JPEG's marker for its end.</summary>
    public const byte EndOfImage = 0xD9;

    /// <summary>
    /// A JPEG's next segment, found as decoders find it: the next 0xFF that isn't in the picture's data. Its content, of
    /// <paramref name="length"/> bytes, is read next.
    /// </summary>
    public static bool NextSegment(PartReader file, out byte marker, out int length)
    {
        Span<byte> two = stackalloc byte[2];
        marker = 0;
        length = 0;
        while (file.SkipTo(0xFF))
        {
            do
            {
                if (!file.Read(two[..1]))
                {
                    return false;
                }
            }
            while (two[0] == 0xFF);
            // An 0xFF of the picture's data, a restart, a filler, the start.
            if (two[0] is 0 or 1 or (>= 0xD0 and <= 0xD8))
            {
                continue;
            }
            marker = two[0];
            if (marker == EndOfImage)
            {
                return true;
            }
            if (!file.Read(two))
            {
                return false;
            }
            length = Math.Max(0, BinaryPrimitives.ReadUInt16BigEndian(two) - 2);
            return true;
        }
        return false;
    }

    /// <summary>A PNG's next chunk that the file holds whole: its four letters in <paramref name="type"/>; its content and 4 bytes of checksum are read next.</summary>
    public static bool NextChunk(PartReader file, Span<byte> type, out int length)
    {
        Span<byte> four = stackalloc byte[4];
        length = 0;
        if (!file.Read(four) || !file.Read(type[..4]))
        {
            return false;
        }
        var claimed = BinaryPrimitives.ReadUInt32BigEndian(four);
        if (claimed > int.MaxValue || claimed > file.Left)
        {
            return false;
        }
        length = (int)claimed;
        return true;
    }
}
