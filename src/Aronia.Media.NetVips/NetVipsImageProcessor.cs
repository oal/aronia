using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Aronia.Hosting;

namespace Aronia.Media.NetVips;

/// <summary>
/// Image probing and transforms with NetVips over libvips (docs/spec/10-platform.md#media; ADR on images in 02):
/// headers are read without decoding (so the pixel limit holds before anything is decoded), images are turned upright
/// by their EXIF orientation, converted to sRGB, rendered with shrink-on-load, and saved without metadata.
/// </summary>
public sealed partial class NetVipsImageProcessor : IImageProcessor
{
    private readonly int _avifEffort;
    private readonly int _concurrency;
    private readonly object _readyGate = new();
    private volatile bool _ready;

    // libvips is loaded on the first image, not when the host starts: a host that never handles an image pays nothing.
    private static readonly Lazy<bool> VipsConfigured = new(() =>
    {
        // Transforms are cached as files; libvips' operation cache would only hold memory.
        Cache.Max = 0;
        Cache.MaxFiles = 0;
        Cache.MaxMem = 0;
        // Loaders libvips marks untrusted (ImageMagick, MATLAB, FITS and the like) never see an upload; the sniffed
        // types (JPEG, PNG, WebP, GIF, AVIF, HEIC, TIFF) have trusted loaders.
        global::NetVips.NetVips.BlockUntrusted = true;
        return true;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    public NetVipsImageProcessor(MediaOptions? options = null)
    {
        options ??= new MediaOptions();
        _avifEffort = Math.Clamp(options.AvifEffort, 0, 9);
        _concurrency = Math.Max(1, options.LibvipsThreads ?? Environment.ProcessorCount / Math.Max(1, options.MaxConcurrentTransforms));
    }

    /// <summary>Sets libvips up on the first image this processor handles: its process-wide limits, and its threads per operation.</summary>
    private void EnsureReady()
    {
        if (_ready)
        {
            return;
        }
        lock (_readyGate)
        {
            if (_ready)
            {
                return;
            }
            _ = VipsConfigured.Value;
            // One render per transform slot: libvips' threads per operation split the processors between the slots, so
            // concurrent renders (and AVIF encodes) don't each spread over every core.
            global::NetVips.NetVips.Concurrency = _concurrency;
            _ready = true;
        }
    }

    public ImageInfo Probe(string path)
    {
        EnsureReady();
        try
        {
            // The header only (sequential access decodes nothing until pixels are asked for): size, frames, bands and
            // sample format, so the decompression-bomb checks run before any decoding.
            using var image = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
            var (width, height) = Oriented(image);
            var hasLocation = HasLocation(image);
            var frames = image.Contains("n-pages") ? Math.Max(1, (int)image.Get("n-pages")) : 1;
            var bytesPerSample = image.Format switch
            {
                Enums.BandFormat.Uchar or Enums.BandFormat.Char => 1,
                Enums.BandFormat.Ushort or Enums.BandFormat.Short => 2,
                Enums.BandFormat.Uint or Enums.BandFormat.Int or Enums.BandFormat.Float => 4,
                Enums.BandFormat.Double or Enums.BandFormat.Complex => 8,
                _ => 16,
            };
            return new ImageInfo(width, height, hasLocation) { Frames = frames, DecodedBytes = (long)image.Width * image.Height * image.Bands * bytesPerSample };
        }
        catch (VipsException ex)
        {
            throw Invalid(ex, path);
        }
    }

    public void StripMetadata(string path, string mediaType, string outputPath)
    {
        EnsureReady();
        try
        {
            // Sequential access decodes rows top to bottom once, so rotating or flipping needs random access instead.
            using var header = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
            var animated = mediaType is "image/gif" or "image/webp" && header.Contains("n-pages") && (int)header.Get("n-pages") > 1;
            if (animated && Orientation(header) > 1)
            {
                // The frames lie below each other in one tall image, which can't be turned as a whole.
                throw new InvalidImageException("an animated image with an orientation can't be turned upright");
            }
            using Image? reopened = animated ? Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error, kwargs: new VOption { { "n", -1 } })
                : Orientation(header) is >= 3 and <= 8 ? Image.NewFromFile(path, access: Enums.Access.Random, failOn: Enums.FailOn.Error)
                : null;
            using var turned = animated ? reopened!.Copy() : (reopened ?? header).Autorot();
            using var upright = turned.Mutate(image => KeepCredits(image, mediaType == "image/png" ? PartedMetadata.PngExif(path) : null));
            // Without its color profile an image that isn't sRGB would show other colors.
            const Enums.ForeignKeep Keep = Enums.ForeignKeep.Icc | Enums.ForeignKeep.Exif | Enums.ForeignKeep.Xmp | Enums.ForeignKeep.Iptc;
            switch (mediaType)
            {
                case "image/jpeg":
                    upright.Jpegsave(outputPath, q: 92, keep: Keep);
                    break;
                case "image/png":
                    upright.Pngsave(outputPath, keep: Keep);
                    break;
                case "image/webp":
                    upright.Webpsave(outputPath, q: 92, keep: Keep);
                    break;
                case "image/avif":
                    upright.Heifsave(outputPath, q: 80, compression: Enums.ForeignHeifCompression.Av1, effort: _avifEffort, keep: Keep);
                    break;
                default:
                    // libvips picks the saver by extension.
                    var temp = outputPath + Extension(mediaType);
                    try
                    {
                        upright.WriteToFile(temp, new VOption { { "keep", Keep } });
                        File.Move(temp, outputPath, overwrite: true);
                    }
                    finally
                    {
                        File.Delete(temp);
                    }
                    break;
            }
        }
        catch (VipsException ex)
        {
            throw Invalid(ex, path, outputPath);
        }
    }

    /// <summary>What isn't metadata about the picture but how it is shown: its colors, and an animation's frames.</summary>
    private static readonly string[] Shown = ["icc-profile-data", "page-height", "n-pages", "delay", "gif-delay", "loop", "background"];

    /// <summary>Leaves an image how it is shown and its credits (<see cref="CreditMetadata"/>), written anew. libvips doesn't read the EXIF a PNG has behind its picture (<paramref name="later"/>).</summary>
    private static void KeepCredits(MutableImage image, byte[]? later)
    {
        var exif = CreditMetadata.Exif(Block("exif-data") ?? later);
        var xmp = CreditMetadata.Xmp(Block("xmp-data"));
        var iptc = CreditMetadata.Iptc(Block("iptc-data"));
        foreach (var field in image.GetFields().Except(Shown))
        {
            image.Remove(field);
        }
        if (exif is not null)
        {
            // The block only, not its fields: libvips would write those in ASCII.
            image.Set(GValue.BlobType, "exif-data", exif);
        }
        if (xmp is not null)
        {
            image.Set(GValue.BlobType, "xmp-data", xmp);
        }
        if (iptc is not null)
        {
            image.Set(GValue.BlobType, "iptc-data", iptc);
        }

        byte[]? Block(string name) => image.Contains(name) ? image.Get(name) as byte[] : null;
    }

    /// <summary>A location in the metadata libvips reads from the header: EXIF's fields and block, and the XMP block.</summary>
    private static bool HasLocation(Image image)
    {
        foreach (var field in image.GetFields())
        {
            if (field.StartsWith("exif-ifd", StringComparison.Ordinal) ? image.Get(field) is string value && LocationMetadata.IsCoordinate(field, value)
                : field is "exif-data" ? LocationMetadata.IsInExif((byte[])image.Get(field))
                : field is "xmp-data" && LocationMetadata.IsIn((byte[])image.Get(field)))
            {
                return true;
            }
        }
        return false;
    }

    private static string Extension(string mediaType) => mediaType switch
    {
        "image/gif" => ".gif",
        "image/heic" => ".heic",
        _ => ".png",
    };

    public byte[] Render(string path, RenderRequest request)
    {
        EnsureReady();
        try
        {
            using var header = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
            var (sourceWidth, sourceHeight) = Oriented(header);
            var (resizeWidth, resizeHeight, boxWidth, boxHeight) =
                ImagePlan.Of(sourceWidth, sourceHeight, request.Width, request.Height, request.Fit, request.Enlarge);
            // Shrink-on-load and upright by EXIF orientation, to exactly the resized size.
            using var resized = Image.Thumbnail(path, resizeWidth, height: resizeHeight, size: Enums.Size.Force, failOn: Enums.FailOn.Error);
            using var srgb = resized.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Bw ? resized.Copy() : resized.Colourspace(Enums.Interpretation.Srgb);
            using var framed = Frame(srgb, request, boxWidth, boxHeight);
            return Save(framed, request);
        }
        catch (VipsException ex)
        {
            throw Invalid(ex, path);
        }
    }

    private static Image Frame(Image image, RenderRequest request, int boxWidth, int boxHeight)
    {
        if (image.Width == boxWidth && image.Height == boxHeight)
        {
            return image.Copy();
        }
        if (request.Fit == "contain")
        {
            var background = request.Format == "jpeg" ? new double[] { 255, 255, 255 } : new double[] { 255, 255, 255, 0 };
            using var withAlpha = request.Format != "jpeg" && !image.HasAlpha() ? image.Bandjoin(255) : image.Copy();
            return withAlpha.Gravity(Enums.CompassDirection.Centre, boxWidth, boxHeight, extend: Enums.Extend.Background, background: background);
        }
        // Cover: crop the box around the focal point (the centre without one), kept inside the image.
        var focal = request.Focal ?? new FocalPoint(0.5, 0.5);
        var left = Math.Clamp((int)Math.Round((focal.X * image.Width) - (boxWidth / 2.0)), 0, Math.Max(0, image.Width - boxWidth));
        var top = Math.Clamp((int)Math.Round((focal.Y * image.Height) - (boxHeight / 2.0)), 0, Math.Max(0, image.Height - boxHeight));
        return image.Crop(left, top, Math.Min(boxWidth, image.Width), Math.Min(boxHeight, image.Height));
    }

    private byte[] Save(Image image, RenderRequest request)
    {
        switch (request.Format)
        {
            case "jpeg":
                using (var flat = image.HasAlpha() ? image.Flatten(background: [255, 255, 255]) : image.Copy())
                {
                    return flat.JpegsaveBuffer(q: request.Quality, optimizeCoding: true, interlace: true, keep: Enums.ForeignKeep.None);
                }
            case "png":
                return image.PngsaveBuffer(compression: 9, keep: Enums.ForeignKeep.None);
            case "avif":
                // AV1 in HEIF (libheif with aom in NetVips.Native). AVIF's quality scale runs lower than WebP's for the
                // same look, so the transform's quality is mapped down (80 → 58); 8 bits, 4:2:0 except at high quality.
                return image.HeifsaveBuffer(q: Math.Clamp((int)Math.Round(request.Quality * 0.72), 1, 100), bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
                    effort: _avifEffort, keep: Enums.ForeignKeep.None);
            default:
                return image.WebpsaveBuffer(q: request.Quality, keep: Enums.ForeignKeep.None);
        }
    }

    /// <summary>The displayed size: EXIF orientations 5–8 turn the image a quarter.</summary>
    private static (int Width, int Height) Oriented(Image image)
    {
        var orientation = Orientation(image);
        return orientation is >= 5 and <= 8 ? (image.Height, image.Width) : (image.Width, image.Height);
    }

    private static int Orientation(Image image) => image.Contains("orientation") ? (int)image.Get("orientation") : 1;

    private static InvalidImageException Invalid(VipsException ex, params string[] paths) => new(Message(ex.Message, paths), ex);

    /// <summary>
    /// libvips' message with every non-empty line kept, and the file's own path left out. libvips has one error buffer for the
    /// process, so an error can carry lines of another image handled at the same moment: a line that names another file is dropped.
    /// </summary>
    internal static string Message(string error, params string[] paths)
    {
        foreach (var path in paths.Where(p => p.Length > 0).OrderByDescending(p => p.Length))
        {
            error = error.Replace(path, "the file", StringComparison.Ordinal);
        }
        var lines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !RootedPath().IsMatch(line) && !line.Contains(".upload", StringComparison.Ordinal));
        return string.Join(": ", lines) is { Length: > 0 } message ? message : "the file can't be read as an image";
    }

    /// <summary>A path from a root (<c>/…</c>, <c>C:\…</c>, <c>\\…</c>) at the start of a word; <c>image/jpeg</c> isn't one.</summary>
    [GeneratedRegex(@"(?<![\w.:/\\])(?:/|[A-Za-z]:[\\/]|\\\\)[\w.~-]", RegexOptions.CultureInvariant)]
    private static partial Regex RootedPath();
}

public static class NetVipsBuilderExtensions
{
    /// <summary>Probes uploaded images and renders transforms with NetVips (docs/spec/10-platform.md#media).</summary>
    public static AroniaBuilder UseNetVips(this AroniaBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IImageProcessor>(sp => new NetVipsImageProcessor(sp.GetService<MediaOptions>()));
        return builder;
    }
}
