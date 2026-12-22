namespace Aronia.Media;

/// <summary>
/// How large a render is: the size the image is resized to and the box it is cropped or padded into, which is the
/// file's size (docs/spec/10-platform.md#media). The image processor renders by it, and the tags and the
/// <c>transforms.avif</c> job go by it. Written twice, on purpose: here and in <c>@aronia-cms/client</c>'s <c>media.ts</c>,
/// which <c>tests/fixtures/images/cases.json</c> holds to the same sizes.
/// </summary>
public readonly record struct ImagePlan(int ResizeWidth, int ResizeHeight, int BoxWidth, int BoxHeight)
{
    /// <summary>A width bucket and the width its render has: narrower for an <c>inside</c> preset whose height decides, and for a bucket wider than the image.</summary>
    public readonly record struct Candidate(int Bucket, int Width);

    /// <summary>The plan for an image of this size; <paramref name="enlarge"/> lets it be larger than the image (<see cref="RenderRequest.Enlarge"/>).</summary>
    public static ImagePlan Of(int width, int height, int? boxWidth, int? boxHeight, string? fit, bool enlarge = false)
    {
        var plan = AtSize(width, height, boxWidth, boxHeight, fit);
        if (enlarge || plan.Shrink(width, height) is not (< 1 and var factor))
        {
            return plan;
        }
        // Unsigned: never larger than the source. The whole plan shrinks by one factor, so a crop keeps its aspect.
        var (rw, rh) = (Math.Min(width, Px(plan.ResizeWidth * factor)), Math.Min(height, Px(plan.ResizeHeight * factor)));
        var (bw, bh) = (Px(plan.BoxWidth * factor), Px(plan.BoxHeight * factor));
        // A crop's box stays inside the resized image (rounding could push it a pixel over).
        return plan.BoxWidth <= plan.ResizeWidth && plan.BoxHeight <= plan.ResizeHeight ? new(rw, rh, Math.Min(bw, rw), Math.Min(bh, rh)) : new(rw, rh, bw, bh);
    }

    /// <summary>A preset's box at a width bucket: scaled, never cropped anew, so a preset with one side keeps the image's shape at every width.</summary>
    public static (int Width, int? Height) AtBucket(int? presetWidth, int? presetHeight, int bucket) =>
        (bucket, presetWidth is > 0 and { } width && presetHeight is > 0 and { } height ? Px(height * (double)bucket / width) : null);

    /// <summary>
    /// The width buckets a <c>srcset</c> offers for an image, in a preset or without one: up to the widest that renders a
    /// larger file than the ones before it, or the smallest bucket when all are wider. An image of unknown size gives the
    /// buckets up to the preset's width.
    /// </summary>
    public static IReadOnlyList<Candidate> Candidates(int? width, int? height, int? presetWidth, int? presetHeight, string? fit, IEnumerable<int> buckets)
    {
        var sorted = buckets.Order().ToList();
        var known = width is > 0 && height is > 0;
        var limit = known ? Widest(width!.Value, height!.Value, presetWidth, presetHeight, fit) : Math.Min(width ?? int.MaxValue, presetWidth ?? int.MaxValue);
        var within = sorted.Where(b => b <= limit).ToList();
        var candidates = new List<Candidate>();
        foreach (var bucket in within.Count > 0 ? within : sorted.Take(1))
        {
            var (w, h) = AtBucket(presetWidth, presetHeight, bucket);
            var rendered = known ? Of(width!.Value, height!.Value, w, h, fit).BoxWidth : bucket;
            if (candidates.Count == 0 || rendered > candidates[^1].Width)
            {
                candidates.Add(new(bucket, rendered));
            }
        }
        return candidates;
    }

    /// <summary>The bucket that would render the preset's whole size: its box's width, shrunk as the render is. Wider than the render only for an <c>inside</c> preset whose height decides.</summary>
    private static int Widest(int width, int height, int? presetWidth, int? presetHeight, string? fit) =>
        fit == "inside" && presetWidth is > 0 and { } box && presetHeight is > 0
            ? Px(box * Math.Min(1, AtSize(width, height, presetWidth, presetHeight, fit).Shrink(width, height)))
            : Of(width, height, presetWidth, presetHeight, fit).BoxWidth;

    /// <summary>What the plan is scaled by to be no larger than the image; 1 or more when it already isn't.</summary>
    private double Shrink(int width, int height) => Math.Min(width / (double)ResizeWidth, height / (double)ResizeHeight);

    private static ImagePlan AtSize(int width, int height, int? boxWidth, int? boxHeight, string? fit)
    {
        var (w, h) = (boxWidth is > 0 ? boxWidth : null, boxHeight is > 0 ? boxHeight : null);
        if (w is null && h is null)
        {
            return new(width, height, width, height);
        }
        if (w is null || h is null)
        {
            // One side given: scale to it, keeping the aspect (every fit agrees).
            return Scaled(w is { } ww ? ww / (double)width : h!.Value / (double)height);
        }
        var (byWidth, byHeight) = (w.Value / (double)width, h.Value / (double)height);
        switch (fit)
        {
            case "fill":
                return new(w.Value, h.Value, w.Value, h.Value);
            case "inside":
                return Scaled(Math.Min(byWidth, byHeight));
            case "contain":
                return Scaled(Math.Min(byWidth, byHeight)) with { BoxWidth = w.Value, BoxHeight = h.Value };
            default:
            {
                var scale = Math.Max(byWidth, byHeight);
                return new(Math.Max(w.Value, Px(width * scale)), Math.Max(h.Value, Px(height * scale)), w.Value, h.Value);
            }
        }

        ImagePlan Scaled(double scale)
        {
            var (rw, rh) = (Px(width * scale), Px(height * scale));
            return new(rw, rh, rw, rh);
        }
    }

    /// <summary>Whole pixels, at least one, a half to the even one.</summary>
    private static int Px(double value) => Math.Max(1, (int)Math.Round(value));
}
