using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Media;

/// <summary>
/// An image transform as a URL asks for it (docs/spec/07-frontend.md#images): <c>w</c>, <c>h</c>, <c>fit</c> (<c>cover</c>,
/// <c>contain</c>, <c>fill</c>, <c>inside</c>), <c>fmt</c> (<c>avif</c>, <c>webp</c>, <c>jpeg</c>, <c>png</c>), <c>q</c>, <c>dpr</c> (1–3),
/// <c>fp</c> (a focal point <c>x,y</c> from 0 to 1), or a <c>preset</c> (with an optional <c>w</c> bucket, <c>fmt</c> and
/// <c>dpr</c>). <c>v</c> names the blob (the first 12 hex digits of its SHA-256) and <c>sig</c> signs what the policy
/// doesn't allow on its own.
/// </summary>
public sealed record ImageTransform(int? Width, int? Height, string? Fit, string? Format, int? Quality, int Dpr, FocalPoint? Focal, string? Preset)
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal) { "w", "h", "fit", "fmt", "q", "dpr", "fp", "preset", "v", "sig" };
    private static readonly HashSet<string> Fits = new(StringComparer.Ordinal) { "cover", "contain", "fill", "inside" };
    private static readonly HashSet<string> OutputFormats = new(StringComparer.Ordinal) { "avif", "webp", "jpeg", "png" };

    /// <summary>Whether the query asks for a transform at all (otherwise the original is served).</summary>
    public static bool Requested(IReadOnlyDictionary<string, string> query) => query.Keys.Any(k => k is not ("v" or "sig"));

    public static ImageTransform Parse(IReadOnlyDictionary<string, string> query)
    {
        foreach (var key in query.Keys.Where(k => !Known.Contains(k)))
        {
            throw Bad($"'{key}' isn't a transform parameter.");
        }
        int? Int(string key, int min, int max) => query.TryGetValue(key, out var text)
            ? int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max ? value : throw Bad($"'{key}' must be a whole number from {min} to {max}.")
            : null;
        var fit = query.GetValueOrDefault("fit");
        if (fit is not null && !Fits.Contains(fit))
        {
            throw Bad("'fit' is cover, contain, fill or inside.");
        }
        var format = query.GetValueOrDefault("fmt");
        if (format is not null && !OutputFormats.Contains(format))
        {
            throw Bad("'fmt' is avif, webp, jpeg or png.");
        }
        FocalPoint? focal = null;
        if (query.TryGetValue("fp", out var fp))
        {
            var parts = fp.Split(',');
            if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                || x is not (>= 0 and <= 1) || y is not (>= 0 and <= 1))
            {
                throw Bad("'fp' is a focal point x,y with both from 0 to 1 (0.5,0.3).");
            }
            focal = new FocalPoint(x, y);
        }
        var preset = query.GetValueOrDefault("preset");
        return new ImageTransform(Int("w", 1, 100_000), Int("h", 1, 100_000), fit, format, Int("q", 1, 100), Int("dpr", 1, 3) ?? 1, focal, preset);
    }

    /// <summary>The formats an unsigned transform without a preset may ask for (<c>png</c> is signed; AVIF within its budget, M10-A).</summary>
    public static readonly IReadOnlyList<string> UnsignedFormats = ["avif", "webp", "jpeg"];

    /// <summary>The largest <c>dpr</c> an unsigned transform may ask for.</summary>
    public const int UnsignedMaxDpr = 2;

    /// <summary>
    /// Whether the transform policy allows this transform without a signature: a preset (with an optional <c>w</c>
    /// bucket and <c>fmt</c> among its formats), or a <c>w</c> bucket (with an optional <c>fmt</c> among
    /// <see cref="UnsignedFormats"/>), either with <c>dpr</c> up to 2. <c>h</c>, <c>fit</c>, <c>q</c>, <c>fp</c>, <c>png</c>
    /// and <c>dpr=3</c> are signed, so the unsigned space is small enough for a cache to hold. An unsigned transform
    /// never enlarges past the source (<see cref="RenderRequest.Enlarge"/>).
    /// </summary>
    public bool WithinPolicy(MediaOptions options, ManifestPreset? preset)
    {
        if (Height is not null || Fit is not null || Quality is not null || Focal is not null || Dpr > UnsignedMaxDpr)
        {
            return false;
        }
        if (Preset is not null)
        {
            return preset is not null
                && (Width is null || options.Widths.Contains(Width.Value))
                && (Format is null || Formats(preset).Contains(Format));
        }
        return Width is { } width && options.Widths.Contains(width) && (Format is null || UnsignedFormats.Contains(Format));
    }

    /// <summary>The formats a preset renders in (the first is its default).</summary>
    public static IReadOnlyList<string> Formats(ManifestPreset preset) => preset.Formats is { Count: > 0 } formats ? formats : ["webp", "jpeg"];

    /// <summary>
    /// What to render: the preset (scaled to <c>w</c> when given) or the parameters, times <c>dpr</c>, with the asset's
    /// focal point unless <c>fp</c> overrides it; only a signed transform (<paramref name="signed"/>) may enlarge.
    /// </summary>
    public RenderRequest Resolve(MediaOptions options, ManifestPreset? preset, FocalPoint? stored, string sourceMediaType, bool signed = false)
    {
        int? width = Width, height = Height;
        var fit = Fit ?? "cover";
        var format = Format;
        if (Preset is not null)
        {
            if (preset is null)
            {
                throw Bad($"There is no preset '{Preset}'.");
            }
            width = preset.Width;
            height = preset.Height;
            fit = preset.Fit ?? "cover";
            format ??= Formats(preset)[0];
            if (Width is { } bucket)
            {
                (width, height) = ImagePlan.AtBucket(preset.Width, preset.Height, bucket);
            }
        }
        width = width is > 0 ? width * Dpr : null;
        height = height is > 0 ? height * Dpr : null;
        if (width > options.MaxDimension || height > options.MaxDimension)
        {
            throw Bad($"A transform renders at most {options.MaxDimension} pixels on a side.");
        }
        // WebP by default: every current browser shows it, and it keeps transparency.
        format ??= "webp";
        return new RenderRequest(width, height, fit, format, Quality ?? options.DefaultQuality, Focal ?? stored) { Enlarge = signed };
    }

    /// <summary>The media type a render's format is served as.</summary>
    public static string MediaTypeOf(string format) => format switch { "jpeg" => "image/jpeg", "png" => "image/png", "avif" => "image/avif", _ => "image/webp" };

    /// <summary>The render as a canonical string (what the cache is keyed by) and its hash.</summary>
    public static (string Params, string Hash) Canonical(RenderRequest r)
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"w={r.Width?.ToString(CultureInfo.InvariantCulture) ?? ""}&h={r.Height?.ToString(CultureInfo.InvariantCulture) ?? ""}&fit={r.Fit}&fmt={r.Format}&q={r.Quality}&fp={(r.Focal is { } f ? $"{Math.Round(f.X, 4)},{Math.Round(f.Y, 4)}" : "")}{(r.Enlarge ? "&up=1" : "")}");
        return (text, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32]);
    }

    /// <summary>The signature of a transform URL: base64url of the first 16 bytes of HMAC-SHA256 over <c>{assetId}?{the other parameters, sorted, as name=value joined by &amp;}</c>.</summary>
    public static string Sign(byte[] key, Guid assetId, IReadOnlyDictionary<string, string> query)
    {
        Span<byte> stack = stackalloc byte[256];
        var input = new MediaMac(key, stack);
        input.Append(assetId);
        input.AppendAscii('?');
        var first = true;
        foreach (var pair in query.Where(p => p.Key != "sig").OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!first)
            {
                input.AppendAscii('&');
            }
            first = false;
            input.Append(pair.Key);
            input.AppendAscii('=');
            input.Append(pair.Value);
        }
        return input.Finish();
    }

    public static bool Verify(byte[] key, Guid assetId, IReadOnlyDictionary<string, string> query) =>
        query.TryGetValue("sig", out var sig) && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(sig), Encoding.ASCII.GetBytes(Sign(key, assetId, query)));

    private static ProblemException Bad(string detail) => Fail.Usage(UsageReason.BadTransform, detail, "See GET /api/query/v1/media/policy for what transforms take.");
}
