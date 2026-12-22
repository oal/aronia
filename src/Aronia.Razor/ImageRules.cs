using System.Globalization;
using Aronia.Media;
using Aronia.Schema;

namespace Aronia.Razor;

/// <summary>
/// Image URLs within the transform policy (docs/spec/07-frontend.md#images): a preset or a width bucket, in the formats
/// the policy renders without a signature, never larger than the file. Written twice, on purpose: here and in
/// <c>@aronia-cms/client</c>'s <c>media.ts</c>, which both run <c>tests/fixtures/images/cases.json</c>.
/// </summary>
internal static class ImageRules
{
    /// <summary>A preset of the model.</summary>
    public sealed record Preset(string Name, int? Width, int? Height, IReadOnlyList<string> Formats);

    public sealed record Options
    {
        public string Sizes { get; init; } = "100vw";
        public Preset? Preset { get; init; }
        public required IReadOnlyList<int> Widths { get; init; }

        /// <summary>The formats to offer, best first; the last is the <c>&lt;img&gt;</c> fallback.</summary>
        public IReadOnlyList<string> Formats { get; init; } = Unsigned;
        public string? Alt { get; init; }
        public bool Priority { get; init; }
    }

    public sealed record Source(string Type, string SrcSet);

    /// <summary>What a <c>&lt;picture&gt;</c> is built from; no sources and no <see cref="SrcSet"/> for a file the host doesn't transform.</summary>
    public sealed record Picture
    {
        public IReadOnlyList<Source> Sources { get; init; } = [];
        public required string Src { get; init; }
        public string? SrcSet { get; init; }
        public string? Sizes { get; init; }
        public required string Alt { get; init; }
        public int? Width { get; init; }
        public int? Height { get; init; }
        public string Loading { get; init; } = "lazy";
        public string? FetchPriority { get; init; }
        public string? ObjectPosition { get; init; }
    }

    /// <summary>The formats a URL may ask for without a signature, best first.</summary>
    public static readonly IReadOnlyList<string> Unsigned = ["avif", "webp", "jpeg"];

    /// <summary>The widest image a browser without <c>srcset</c> gets.</summary>
    private const int FallbackWidth = 1080;

    /// <summary>The widest share image without a preset: what a link's card shows.</summary>
    private const int ShareWidth = 1200;

    public static bool Transformable(string? mediaType) => mediaType is "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/avif";

    /// <summary>The model's preset of that name, null for no name; a name the model doesn't have throws and lists those it has.</summary>
    public static Preset? Named(ContentSchema schema, string? name)
    {
        if (name is null)
        {
            return null;
        }
        var presets = schema.Manifest.Presets ?? [];
        return presets.FirstOrDefault(p => p.Name == name) is { } preset ? new Preset(preset.Name, preset.Width, preset.Height, ImageTransform.Formats(preset))
            : throw new InvalidOperationException($"The model has no image preset '{name}'{(presets.Count == 0 ? "" : $" (it has {string.Join(", ", presets.Select(p => p.Name))})")}. Add it to the model's presets, or name none.");
    }

    /// <summary>
    /// A page's share image: a JPEG (a PNG when the preset has no JPEG), since not every reader of Open Graph tags takes AVIF or
    /// WebP, in the preset or else the widest bucket up to <see cref="ShareWidth"/> that the file fills. Null for a file the host
    /// doesn't transform and for a preset with neither format. <c>shareImageOf</c> in <c>media.ts</c>.
    /// </summary>
    public static ShareImage? Share(AssetFile? file, Preset? preset, IReadOnlyList<int> widths)
    {
        if (file?.Url is not { Length: > 0 } url || !Transformable(file.MediaType))
        {
            return null;
        }
        var format = preset is null || preset.Formats.Contains("jpeg") ? "jpeg" : preset.Formats.Contains("png") ? "png" : null;
        if (format is null)
        {
            return null;
        }
        var bucket = preset is null ? Widths(file is { Width: > 0 } ? file : file with { Width = null }, widths, ShareWidth)[^1] : 0;
        var (width, height) = Size(file, preset ?? new Preset("", bucket, null, []));
        var transform = preset is null ? string.Create(CultureInfo.InvariantCulture, $"w={bucket}") : $"preset={Uri.EscapeDataString(preset.Name)}";
        return new ShareImage($"{url}{Separator(url)}{transform}&fmt={format}", string.IsNullOrEmpty(file.Alt) ? null : file.Alt, width, height);
    }

    public static Picture? Of(AssetFile? file, Options options)
    {
        if (file?.Url is not { Length: > 0 } url)
        {
            return null;
        }
        var preset = options.Preset;
        var (width, height) = Size(file, preset);
        var picture = new Picture
        {
            Src = url, Alt = options.Alt ?? file.Alt ?? "", Width = width, Height = height, Loading = options.Priority ? "eager" : "lazy",
            FetchPriority = options.Priority ? "high" : null, ObjectPosition = Position(file.FocalPoint),
        };
        if (!Transformable(file.MediaType))
        {
            return picture;
        }
        var allowed = preset?.Formats.Where(Unsigned.Contains).ToList();
        var formats = options.Formats.Where(f => allowed is null || allowed.Contains(f)).ToList();
        if (formats.Count == 0)
        {
            formats = allowed is { Count: > 0 } ? allowed : ["webp"];
        }
        var widths = Widths(file, options.Widths, preset?.Width ?? width);
        string Url(string format, int w) => url + Separator(url) + (preset is null ? "" : $"preset={Uri.EscapeDataString(preset.Name)}&") +
            string.Create(CultureInfo.InvariantCulture, $"w={w}&fmt={format}");
        string Set(string format) => string.Join(", ", widths.Select(w => string.Create(CultureInfo.InvariantCulture, $"{Url(format, w)} {w}w")));
        var fallback = formats[^1];
        return picture with
        {
            Sources = [.. formats.SkipLast(1).Select(f => new Source("image/" + f, Set(f)))],
            Src = Url(fallback, widths.LastOrDefault(w => w <= FallbackWidth, widths[0])),
            SrcSet = Set(fallback),
            Sizes = options.Sizes,
        };
    }

    private static char Separator(string url) => url.Contains('?', StringComparison.Ordinal) ? '&' : '?';

    /// <summary>The buckets up to the image's own width and the widest it is shown (a preset's): a wider one would only repeat the largest file.</summary>
    private static List<int> Widths(AssetFile file, IReadOnlyList<int> buckets, int? widest)
    {
        var limit = Math.Min(file.Width ?? int.MaxValue, widest ?? int.MaxValue);
        var sorted = buckets.Order().ToList();
        var widths = sorted.Where(w => w <= limit).ToList();
        return widths.Count > 0 ? widths : [.. sorted.Take(1)];
    }

    /// <summary>
    /// The size shown: the preset's box (a side it doesn't set follows from the image's shape) shrunk until it fits inside the
    /// image, or the image's own. The arithmetic and rounding are the host's (<c>NetVipsImageProcessor.Plan</c>), so it is the file's size
    /// (within a pixel or so when a preset with both sides is larger than the image).
    /// </summary>
    private static (int? Width, int? Height) Size(AssetFile file, Preset? preset)
    {
        if (preset is null or { Width: null, Height: null })
        {
            return (file.Width, file.Height);
        }
        if (file is not { Width: > 0 and { } width, Height: > 0 and { } height })
        {
            return (preset.Width, preset.Height);
        }
        var boxWidth = preset.Width ?? Pixels(width * (preset.Height!.Value / (double)height));
        var boxHeight = preset.Height ?? Pixels(height * (boxWidth / (double)width));
        var factor = Math.Min(1, Math.Min(width / (double)boxWidth, height / (double)boxHeight));
        return (Pixels(boxWidth * factor), Pixels(boxHeight * factor));
    }

    /// <summary><c>object-position</c> for a focal point, so a crop in CSS keeps the subject in view.</summary>
    private static string? Position(FocalPoint? point)
    {
        if (point is null)
        {
            return null;
        }
        static string Percent(double value) => (Math.Floor(Math.Clamp(value, 0, 1) * 10000 + 0.5) / 100).ToString(CultureInfo.InvariantCulture) + "%";
        return $"{Percent((double)point.Value.X)} {Percent((double)point.Value.Y)}";
    }

    /// <summary>Whole pixels, at least one, a half to the even one.</summary>
    private static int Pixels(double value) => Math.Max(1, (int)Math.Round(value));
}
