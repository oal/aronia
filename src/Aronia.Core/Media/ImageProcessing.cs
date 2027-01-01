namespace Aronia.Media;

/// <summary>What an image's header says: its size (as displayed, after EXIF orientation) and whether its metadata carries a location (<see cref="LocationMetadata"/>).</summary>
public sealed record ImageInfo(int Width, int Height, bool HasLocation)
{
    /// <summary>The frames (pages) it declares: more than one for an animated or multi-page image.</summary>
    public int Frames { get; init; } = 1;

    /// <summary>What one frame takes decoded: width × height × bands × bytes per sample (0 when unknown).</summary>
    public long DecodedBytes { get; init; }
}

/// <summary>A render: the box (either side may be absent), how the image fills it, the output format and quality, and the focal point cover crops keep in view.</summary>
public sealed record RenderRequest(int? Width, int? Height, string Fit, string Format, int Quality, FocalPoint? Focal)
{
    /// <summary>
    /// Whether the render may be larger than the source. Off for unsigned transforms: the box shrinks (keeping its
    /// aspect) until it fits inside the source, so a small upload can't be blown up into a large file.
    /// </summary>
    public bool Enlarge { get; init; }
}

/// <summary>The image file couldn't be read as an image.</summary>
public sealed class InvalidImageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Image probing and transforms (docs/spec/10-platform.md#media), implemented by <c>Aronia.Media.NetVips</c>
/// (<c>UseNetVips()</c>). Without one, raster images can't be checked for a location, so uploading one is refused, and so are
/// transforms; documents, video, audio and SVG are stored as they are with one.
/// </summary>
public interface IImageProcessor
{
    /// <summary>Reads the header only (no decoding), so the pixel limit is checked before anything is decoded.</summary>
    ImageInfo Probe(string path);

    /// <summary>
    /// Writes the image to <paramref name="outputPath"/> upright, in its own format and with every frame, without its metadata (a
    /// location in any form included) but its color profile and, where the format carries them, its credit, copyright, creator and description.
    /// </summary>
    void StripMetadata(string path, string mediaType, string outputPath);

    /// <summary>Renders a transform and returns the encoded bytes (no metadata).</summary>
    byte[] Render(string path, RenderRequest request);
}

/// <summary>
/// Makes a picture of a file that isn't an image (a PDF's first page, a frame of a video), which the admin shows as its
/// thumbnail (docs/spec/10-platform.md#media): implemented by <c>Aronia.Media.Thumbnails</c> (<c>UseThumbnails()</c>), or by a
/// site's own code. Without one the admin shows an icon.
/// </summary>
public interface IThumbnailer
{
    /// <summary>The media types it can make a picture of here. The admin asks for no others.</summary>
    IReadOnlyCollection<string> MediaTypes { get; }

    /// <summary>
    /// Writes a picture of the file at <paramref name="path"/> to <paramref name="outputPath"/>, as PNG, JPEG or WebP. The core
    /// checks it as it does an upload, resizes it and keeps the result. The file comes from whoever may upload: bound the time it takes.
    /// </summary>
    /// <exception cref="InvalidImageException">The file has no picture to give (it is damaged or encrypted, or has no video).</exception>
    Task MakeAsync(string path, string mediaType, string outputPath, CancellationToken cancellationToken);
}

/// <summary>A blob store whose files are on the local disk: transforms read them in place instead of copying them out first.</summary>
public interface ILocalBlobStore
{
    string LocalPath(string key);
}

/// <summary>
/// The cap on concurrent image work in a process (<see cref="MediaOptions.MaxConcurrentTransforms"/>): transforms, and
/// the probing and metadata stripping of uploads, share it, so uploads can't starve the CPU any more than renders can.
/// </summary>
public sealed class ImageGate(MediaOptions options)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.MaxConcurrentTransforms));

    /// <summary>Runs <paramref name="work"/> in one of the slots, waiting for one to free up.</summary>
    public async Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>Runs asynchronous <paramref name="work"/> in one of the slots.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }
}

/// <summary>
/// The decompression-bomb checks (docs/spec/10-platform.md#media), made on what an image's header declares before
/// anything is decoded: the pixel limit, the longest side, the frames (animated and multi-page images) and their pixels
/// together, and the memory one frame takes decoded. Uploads and every render check them.
/// </summary>
public static class ImageLimits
{
    public static void Check(ImageInfo info, MediaOptions options)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(options);
        var pixels = (long)info.Width * info.Height;
        if (pixels > options.MaxPixels)
        {
            throw Refuse($"The image is {info.Width}×{info.Height}, more than {options.MaxPixels / 1_000_000} megapixels.");
        }
        if (Math.Max(info.Width, info.Height) > options.MaxInputSide)
        {
            throw Refuse($"The image is {info.Width}×{info.Height}: a side is longer than {options.MaxInputSide} pixels.");
        }
        if (info.Frames > options.MaxFrames)
        {
            throw Refuse($"The image has {info.Frames} frames, more than {options.MaxFrames}.");
        }
        if (pixels * Math.Max(1, info.Frames) > options.MaxTotalPixels)
        {
            throw Refuse($"The image's {info.Frames} frames of {info.Width}×{info.Height} hold more than {options.MaxTotalPixels / 1_000_000} megapixels together.");
        }
        if (info.DecodedBytes > options.MaxDecodedBytes)
        {
            throw Refuse($"The image would take {info.DecodedBytes / (1024 * 1024)} MB decoded, more than {options.MaxDecodedBytes / (1024 * 1024)} MB.");
        }
    }

    private static Problems.ProblemException Refuse(string detail) =>
        Problems.Fail.Usage(Problems.UsageReason.ImageTooLarge, detail, "Upload a smaller image (fewer pixels, frames or bits per sample).");
}

/// <summary>
/// The AVIF budget (docs/spec/10-platform.md#media): AVIF encodes are far slower than WebP, so at most
/// <see cref="MediaOptions.MaxConcurrentAvifEncodes"/> run at once in a process. A request takes a slot only if one is free
/// (otherwise it gets WebP); the background job waits for one.
/// </summary>
public sealed class AvifBudget(MediaOptions options)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.MaxConcurrentAvifEncodes));

    /// <summary>Takes a slot if one is free now.</summary>
    public bool TryEnter() => _slots.Wait(0);

    /// <summary>Waits for a slot.</summary>
    public Task EnterAsync(CancellationToken cancellationToken) => _slots.WaitAsync(cancellationToken);

    public void Exit() => _slots.Release();

    /// <summary>The slots free now.</summary>
    public int Available => _slots.CurrentCount;
}
