using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Aronia.Hosting;

namespace Aronia.Media.NetVips;

/// <summary>
/// Image probing and transforms with NetVips over libvips (docs/spec/10-platform.md#media; ADR on images in 02):
/// headers are read without decoding (so the pixel limit holds before anything is decoded), images are turned upright
/// by their EXIF orientation, converted to sRGB, rendered with shrink-on-load, and saved without metadata.
/// </summary>
public sealed class NetVipsImageProcessor : IImageProcessor
{
    private readonly int _avifEffort;

    static NetVipsImageProcessor()
    {
        // Transforms are cached as files; libvips' operation cache would only hold memory.
        Cache.Max = 0;
        Cache.MaxFiles = 0;
        Cache.MaxMem = 0;
        // Loaders libvips marks untrusted (ImageMagick, MATLAB, FITS and the like) never see an upload; the sniffed
        // types (JPEG, PNG, WebP, GIF, AVIF, HEIC, TIFF) have trusted loaders.
        global::NetVips.NetVips.BlockUntrusted = true;
    }

    public NetVipsImageProcessor(MediaOptions? options = null)
    {
        options ??= new MediaOptions();
        _avifEffort = Math.Clamp(options.AvifEffort, 0, 9);
        // One render per transform slot: libvips' threads per operation split the processors between the slots, so
        // concurrent renders (and AVIF encodes) don't each spread over every core.
        global::NetVips.NetVips.Concurrency = Math.Max(1, options.LibvipsThreads ?? Environment.ProcessorCount / Math.Max(1, options.MaxConcurrentTransforms));
    }

    public ImageInfo Probe(string path)
    {
        try
        {
            // The header only (sequential access decodes nothing until pixels are asked for): size, frames, bands and
            // sample format, so the decompression-bomb checks run before any decoding.
            using var image = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
            var (width, height) = Oriented(image);
            var hasLocation = image.GetFields().Any(f => f.StartsWith("exif-ifd3-GPS", StringComparison.Ordinal));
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
        try
        {
            // Sequential access decodes rows top to bottom once, so rotating or flipping needs random access instead.
            using var header = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
            using Image? reopened = Orientation(header) is >= 3 and <= 8
                ? Image.NewFromFile(path, access: Enums.Access.Random, failOn: Enums.FailOn.Error)
                : null;
            using var upright = (reopened ?? header).Autorot();
            switch (mediaType)
            {
                case "image/jpeg":
                    upright.Jpegsave(outputPath, q: 92, keep: Enums.ForeignKeep.None);
                    break;
                case "image/png":
                    upright.Pngsave(outputPath, keep: Enums.ForeignKeep.None);
                    break;
                case "image/webp":
                    upright.Webpsave(outputPath, q: 92, keep: Enums.ForeignKeep.None);
                    break;
                default:
                    // libvips picks the saver by extension.
                    var temp = outputPath + Extension(mediaType);
                    upright.WriteToFile(temp, new VOption { { "keep", Enums.ForeignKeep.None } });
                    File.Move(temp, outputPath, overwrite: true);
                    break;
            }
        }
        catch (VipsException ex)
        {
            throw Invalid(ex, path, outputPath);
        }
    }

    private static string Extension(string mediaType) => mediaType switch
    {
        "image/gif" => ".gif",
        "image/avif" => ".avif",
        "image/heic" => ".heic",
        _ => ".png",
    };

    public byte[] Render(string path, RenderRequest request)
    {
        try
        {
            using var header = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
            var (sourceWidth, sourceHeight) = Oriented(header);
            var (resizeWidth, resizeHeight, boxWidth, boxHeight) = Plan(sourceWidth, sourceHeight, request);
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

    /// <summary>The size to resize to and the box to crop or pad it into, by fit.</summary>
    internal static (int ResizeWidth, int ResizeHeight, int BoxWidth, int BoxHeight) Plan(int width, int height, RenderRequest request)
    {
        var plan = PlanAtSize(width, height, request);
        if (request.Enlarge || (plan.ResizeWidth <= width && plan.ResizeHeight <= height))
        {
            return plan;
        }
        // Unsigned: never larger than the source. The whole plan shrinks by one factor, so a crop keeps its aspect.
        var factor = Math.Min(width / (double)plan.ResizeWidth, height / (double)plan.ResizeHeight);
        static int Scale(int value, double factor) => Math.Max(1, (int)Math.Round(value * factor));
        var (rw, rh) = (Math.Min(width, Scale(plan.ResizeWidth, factor)), Math.Min(height, Scale(plan.ResizeHeight, factor)));
        var (bw, bh) = (Scale(plan.BoxWidth, factor), Scale(plan.BoxHeight, factor));
        // A crop's box stays inside the resized image (rounding could push it a pixel over).
        return plan.BoxWidth <= plan.ResizeWidth && plan.BoxHeight <= plan.ResizeHeight ? (rw, rh, Math.Min(bw, rw), Math.Min(bh, rh)) : (rw, rh, bw, bh);
    }

    private static (int ResizeWidth, int ResizeHeight, int BoxWidth, int BoxHeight) PlanAtSize(int width, int height, RenderRequest request)
    {
        static int Px(double value) => Math.Max(1, (int)Math.Round(value));
        var (w, h) = (request.Width, request.Height);
        if (w is null && h is null)
        {
            return (width, height, width, height);
        }
        if (w is null || h is null)
        {
            // One side given: scale to it, keeping the aspect (every fit agrees).
            var scale = w is { } ww ? ww / (double)width : h!.Value / (double)height;
            var (rw, rh) = (Px(width * scale), Px(height * scale));
            return (rw, rh, rw, rh);
        }
        switch (request.Fit)
        {
            case "fill":
                return (w.Value, h.Value, w.Value, h.Value);
            case "inside":
            {
                var scale = Math.Min(w.Value / (double)width, h.Value / (double)height);
                var (rw, rh) = (Px(width * scale), Px(height * scale));
                return (rw, rh, rw, rh);
            }
            case "contain":
            {
                var scale = Math.Min(w.Value / (double)width, h.Value / (double)height);
                return (Px(width * scale), Px(height * scale), w.Value, h.Value);
            }
            default:
            {
                var scale = Math.Max(w.Value / (double)width, h.Value / (double)height);
                return (Math.Max(w.Value, Px(width * scale)), Math.Max(h.Value, Px(height * scale)), w.Value, h.Value);
            }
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

    /// <summary>libvips' message with every non-empty line kept, and a staged file's path left out.</summary>
    private static InvalidImageException Invalid(VipsException ex, params string[] paths)
    {
        var message = string.Join(": ", ex.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var path in paths.Where(p => p.Length > 0).OrderByDescending(p => p.Length))
        {
            message = message.Replace(path, "the file", StringComparison.Ordinal);
        }
        return new InvalidImageException(message, ex);
    }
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
