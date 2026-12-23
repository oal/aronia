using System.Text;

namespace Aronia.Media;

/// <summary>
/// Media types from the bytes, never from the name or the client's header (docs/spec/09-security.md#content-and-upload-safety),
/// and what each may be: an image asset holds an image, a video asset a video, an audio asset audio, a file asset anything.
/// </summary>
public static class MediaTypes
{
    /// <summary>How many leading bytes <see cref="Sniff"/> looks at.</summary>
    public const int SniffLength = 1024;

    /// <summary>The media type of content starting with <paramref name="head"/>.</summary>
    public static string Sniff(ReadOnlySpan<byte> head)
    {
        static bool At(ReadOnlySpan<byte> data, int offset, ReadOnlySpan<byte> magic) => data.Length >= offset + magic.Length && data.Slice(offset, magic.Length).SequenceEqual(magic);

        if (At(head, 0, [0xFF, 0xD8, 0xFF]))
        {
            return "image/jpeg";
        }
        if (At(head, 0, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return "image/png";
        }
        if (At(head, 0, "GIF87a"u8) || At(head, 0, "GIF89a"u8))
        {
            return "image/gif";
        }
        if (At(head, 0, "RIFF"u8))
        {
            if (At(head, 8, "WEBP"u8))
            {
                return "image/webp";
            }
            if (At(head, 8, "WAVE"u8))
            {
                return "audio/wav";
            }
            if (At(head, 8, "AVI "u8))
            {
                return "video/x-msvideo";
            }
        }
        if (At(head, 4, "ftyp"u8) && head.Length >= 12)
        {
            var brand = Encoding.ASCII.GetString(head.Slice(8, 4));
            return brand switch
            {
                "avif" or "avis" => "image/avif",
                "heic" or "heix" or "heim" or "heis" or "hevc" or "hevx" or "hevm" or "hevs" or "mif1" or "msf1" => "image/heic",
                "qt  " => "video/quicktime",
                "M4A " or "M4B " => "audio/mp4",
                _ => "video/mp4",
            };
        }
        if (At(head, 0, [0x1A, 0x45, 0xDF, 0xA3]))
        {
            return "video/webm";
        }
        if (At(head, 0, "OggS"u8))
        {
            return "audio/ogg";
        }
        if (At(head, 0, "fLaC"u8))
        {
            return "audio/flac";
        }
        if (At(head, 0, "ID3"u8) || (head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0))
        {
            return "audio/mpeg";
        }
        if (At(head, 0, "%PDF-"u8))
        {
            return "application/pdf";
        }
        if (At(head, 0, [0x50, 0x4B, 0x03, 0x04]))
        {
            return "application/zip";
        }
        if (head.IndexOf((byte)0) < 0 && IsUtf8(head))
        {
            var text = Encoding.UTF8.GetString(head).TrimStart('﻿', ' ', '\t', '\r', '\n');
            if (text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
                || (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && text.Contains("<svg", StringComparison.OrdinalIgnoreCase)))
            {
                return "image/svg+xml";
            }
            if (text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            {
                return "text/html";
            }
            if (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
            {
                return "application/xml";
            }
            return "text/plain";
        }
        return "application/octet-stream";
    }

    private static bool IsUtf8(ReadOnlySpan<byte> head)
    {
        // A sequence cut off at the end of the sniffed bytes still counts as text.
        for (var trim = 0; trim < 4 && trim <= head.Length; trim++)
        {
            if (Utf8IsValid(head[..^trim]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Utf8IsValid(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether content starting with <paramref name="head"/> is what a blob's row says it is: what <see cref="Sniff"/> says now, or
    /// said when the row was made (some HEIF brands were <c>video/mp4</c>).
    /// </summary>
    internal static bool Agrees(string mediaType, ReadOnlySpan<byte> head) =>
        Sniff(head) is var sniffed && (sniffed == mediaType || (sniffed == "image/heic" && mediaType == "video/mp4"));

    /// <summary><c>image</c>, <c>video</c>, <c>audio</c> or <c>file</c>.</summary>
    public static string Category(string mediaType) => mediaType switch
    {
        _ when mediaType.StartsWith("image/", StringComparison.Ordinal) => "image",
        _ when mediaType.StartsWith("video/", StringComparison.Ordinal) => "video",
        _ when mediaType.StartsWith("audio/", StringComparison.Ordinal) => "audio",
        _ => "file",
    };

    /// <summary>Whether a blob of <paramref name="mediaType"/> may be the file of an asset of <paramref name="assetKind"/> (<c>image</c>, <c>video</c>, <c>audio</c>, <c>file</c>).</summary>
    public static bool Fits(string? assetKind, string mediaType) => assetKind is null or "file" || Category(mediaType) == assetKind;

    /// <summary>Raster images: probed for their size and location when they are uploaded.</summary>
    public static bool IsRaster(string mediaType) => IsTransformable(mediaType) || mediaType == "image/heic";

    /// <summary>Raster images the transforms can render.</summary>
    public static bool IsTransformable(string mediaType) => mediaType is "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/avif";

    /// <summary>
    /// Types a browser runs or renders as a document (HTML, SVG, XML, PDF, scripts): served as an attachment, always with
    /// <c>Content-Security-Policy: sandbox</c> and <c>nosniff</c>.
    /// </summary>
    public static bool IsActive(string mediaType) => mediaType is "text/html" or "image/svg+xml" or "application/xml" or "text/xml" or "application/pdf"
        || mediaType.Contains("javascript", StringComparison.Ordinal);

    /// <summary>A file extension for a media type (for names the upload didn't give).</summary>
    public static string Extension(string mediaType) => mediaType switch
    {
        "image/jpeg" => "jpg",
        "image/png" => "png",
        "image/gif" => "gif",
        "image/webp" => "webp",
        "image/avif" => "avif",
        "image/heic" => "heic",
        "image/svg+xml" => "svg",
        "video/mp4" => "mp4",
        "video/webm" => "webm",
        "video/quicktime" => "mov",
        "audio/mpeg" => "mp3",
        "audio/ogg" => "ogg",
        "audio/wav" => "wav",
        "audio/flac" => "flac",
        "audio/mp4" => "m4a",
        "application/pdf" => "pdf",
        "application/zip" => "zip",
        "text/plain" => "txt",
        _ => "bin",
    };

    private static bool ExtensionMatches(string extension, string mediaType) =>
        extension.ToLowerInvariant() is var e && (e == Extension(mediaType) || (mediaType, e) is ("image/jpeg", "jpeg" or "jpe") or ("image/heic", "heif") or ("video/mp4", "m4v"));

    /// <summary>
    /// A <c>Content-Disposition</c> value for <paramref name="name"/> that every server accepts: header values are ASCII,
    /// so <c>filename</c> is an ASCII fallback (other characters become <c>_</c>) and <c>filename*</c> carries the real
    /// name in UTF-8 (RFC 6266, RFC 8187).
    /// </summary>
    public static string ContentDisposition(string type, string name)
    {
        var fallback = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            fallback.Append(c is >= ' ' and <= '~' and not '"' and not '\\' ? c : '_');
        }
        var ascii = fallback.ToString();
        if (ascii == name)
        {
            return $"{type}; filename=\"{name}\"";
        }
        var encoded = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            var c = (char)b;
            encoded.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~' ? c.ToString() : $"%{b:X2}");
        }
        return $"{type}; filename=\"{ascii}\"; filename*=UTF-8''{encoded}";
    }

    /// <summary>
    /// A safe file name for URLs and downloads: the upload's name without folders, control characters or characters
    /// URLs and headers trip over, at most 120 characters; <c>file.{ext}</c> when nothing is left.
    /// </summary>
    public static string SafeName(string? name, string mediaType)
    {
        var baseName = Path.GetFileName((name ?? "").Replace('\\', '/'));
        var sb = new StringBuilder();
        foreach (var c in baseName)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : char.IsWhiteSpace(c) ? '-' : char.IsLetterOrDigit(c) ? c : '-');
        }
        var safe = sb.ToString().Trim('.', '-');
        // The extension follows the sniffed type, never the uploader's claim: a JPEG named photo.html downloads as
        // photo.jpg.
        var current = Path.GetExtension(safe).TrimStart('.');
        if (safe.Length > 0 && !ExtensionMatches(current, mediaType))
        {
            var stem = current.Length > 0 ? safe[..^(current.Length + 1)].TrimEnd('.', '-') : safe;
            safe = (stem.Length == 0 ? "file" : stem) + "." + Extension(mediaType);
        }
        if (safe.Length > 120)
        {
            var extension = Path.GetExtension(safe);
            safe = safe[..(120 - extension.Length)] + extension;
        }
        return safe.Length == 0 ? $"file.{Extension(mediaType)}" : safe;
    }
}
