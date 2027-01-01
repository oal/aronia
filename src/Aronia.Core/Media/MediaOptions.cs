namespace Aronia.Media;

/// <summary>Media settings (<c>Aronia:Media</c>): upload limits, the transform policy, the signing key and the media host.</summary>
public sealed class MediaOptions
{
    /// <summary>
    /// The origin asset URLs use (<c>https://media.example.com</c>): the <c>media</c> host kind, so uploads are never
    /// served from the site's origin (docs/spec/09-security.md#content-and-upload-safety). Empty: URLs are relative
    /// (<c>/api/query/v1/assets/…</c>), served by the host itself.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>The largest image upload in bytes (default 30 MB).</summary>
    public long MaxImageBytes { get; set; } = 30L * 1024 * 1024;

    /// <summary>The largest video upload in bytes (default 1 GB).</summary>
    public long MaxVideoBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>The largest audio upload in bytes (default 200 MB).</summary>
    public long MaxAudioBytes { get; set; } = 200L * 1024 * 1024;

    /// <summary>The largest upload of any other type in bytes (default 100 MB).</summary>
    public long MaxFileBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>The pixel limit, checked from an image's header before it is decoded (default 64 megapixels).</summary>
    public long MaxPixels { get; set; } = 64_000_000;

    /// <summary>The widths URLs may ask for without a signature: the width buckets of <c>srcset</c>.</summary>
    public List<int> Widths { get; set; } = [64, 128, 256, 384, 640, 750, 828, 1080, 1200, 1600, 1920, 2048, 2560, 3840];

    /// <summary>The quality of a transform that doesn't ask for one (<c>q</c> is signed).</summary>
    public int DefaultQuality { get; set; } = 80;

    /// <summary>The largest width or height any transform renders, signed or not (default 8192).</summary>
    public int MaxDimension { get; set; } = 8192;

    /// <summary>
    /// The key transform signatures use (base64, at least 32 bytes), the same on every replica. Empty: a key the system
    /// makes once and keeps in <c>system_keys</c> (<c>media.signing</c>).
    /// </summary>
    public string? SigningKey { get; set; }

    /// <summary>How long an uploaded blob nothing references is kept before blobs.collect removes it (default 1 day).</summary>
    public TimeSpan BlobGracePeriod { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long a cached transform nobody asked for is kept (default 30 days).</summary>
    public TimeSpan TransformCacheRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Concurrent transforms per process (default: the processor count).</summary>
    public int MaxConcurrentTransforms { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// The AVIF budget: concurrent AVIF encodes per process (default a quarter of the processors, at least one). A request
    /// for AVIF when it is full gets WebP (not cached by shared caches) and the AVIF is generated in the background.
    /// </summary>
    public int MaxConcurrentAvifEncodes { get; set; } = Math.Max(1, Environment.ProcessorCount / 4);

    /// <summary>
    /// Thumbnails of files that aren't images made at once per process (default a quarter of the processors, at least one): each
    /// runs a renderer over a file that may be large, outside the slots that images use.
    /// </summary>
    public int MaxConcurrentThumbnails { get; set; } = Math.Max(1, Environment.ProcessorCount / 4);

    /// <summary>How hard the AVIF encoder works, 0 (fastest) to 9 (smallest files); default 4.</summary>
    public int AvifEffort { get; set; } = 4;

    /// <summary>The most AVIF renders waiting to be generated in the background (default 10 000); past it, fallbacks queue nothing (the preset sweep fills at most half).</summary>
    public int MaxQueuedTransforms { get; set; } = 10_000;

    /// <summary>The published images one run of <c>transforms.avif</c> looks at for missing AVIF preset renders (default 2 000), from where the last run stopped.</summary>
    public int PresetSweepImages { get; set; } = 2_000;

    /// <summary>The most frames (pages) an image may declare, animated or multi-page (default 256): checked from its header.</summary>
    public int MaxFrames { get; set; } = 256;

    /// <summary>The most pixels an image's frames may hold together (default 1 gigapixel): checked from its header.</summary>
    public long MaxTotalPixels { get; set; } = 1_000_000_000;

    /// <summary>The longest side an image may declare (default 32 768 pixels), whatever its pixel count.</summary>
    public int MaxInputSide { get; set; } = 32_768;

    /// <summary>
    /// The most memory one frame may take decoded (width × height × bands × bytes per sample; default 512 MB): a 16-bit or
    /// floating-point image of many bands is refused even under the pixel limit.
    /// </summary>
    public long MaxDecodedBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// libvips' worker threads per operation (default: the processors divided by <see cref="MaxConcurrentTransforms"/>, at
    /// least one), so concurrent renders don't each spread over every core.
    /// </summary>
    public int? LibvipsThreads { get; set; }

    /// <summary>
    /// What is wrong with <see cref="SigningKey"/>, or null when nothing is. A short key would weaken every signature made with
    /// it (transforms, restricted files, previews), so the host doesn't start with one.
    /// </summary>
    public string? SigningKeyProblem
    {
        get
        {
            if (SigningKey is not { Length: > 0 } configured)
            {
                return null;
            }
            var bytes = new byte[configured.Length];
            return !Convert.TryFromBase64String(configured, bytes, out var length)
                ? "Aronia:Media:SigningKey isn't base64. Make one with 'openssl rand -base64 32', or leave it out: Aronia then keeps one in the database."
                : length < 32
                    ? $"Aronia:Media:SigningKey is {length} bytes; it must be at least 32. Make one with 'openssl rand -base64 32', or leave it out: Aronia then keeps one in the database."
                    : null;
        }
    }

    /// <summary>
    /// Where uploads are staged while they stream in (default: an aronia-uploads folder in the system's temp folder, which only
    /// the user the host runs as may enter). A folder that is there keeps its access; a missing one is made private.
    /// </summary>
    public string? StagingDirectory { get; set; }

    /// <summary>The staging folder by its full path, by which an image error's lines about files in it are known.</summary>
    internal string Staging => Path.GetFullPath(string.IsNullOrWhiteSpace(StagingDirectory) ? Path.Combine(TempDirectory, "aronia-uploads") : StagingDirectory);

    /// <summary>The system's temp folder (tests have one of their own).</summary>
    internal string TempDirectory { get; init; } = Path.GetTempPath();

    private readonly Lock _staging = new();
    private string? _ownStaging;

    /// <summary>
    /// The staging folder, there and ready to write to. When someone else has the default one (another user's host on the same
    /// machine), or something that isn't a folder has its name, this process gets a folder of its own with a name nobody can know beforehand.
    /// </summary>
    internal string ReadyStaging()
    {
        var staging = Staging;
        if (!string.IsNullOrWhiteSpace(StagingDirectory))
        {
            PrivateFiles.CreateFolder(staging);
            return staging;
        }
        try
        {
            PrivateFiles.CreateFolder(staging);
            if (PrivateFiles.Claim(staging))
            {
                return staging;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file, or a link that leads nowhere, has its name.
        }
        lock (_staging)
        {
            return _ownStaging is not null && Directory.Exists(_ownStaging) ? _ownStaging : _ownStaging = PrivateFiles.CreateRandomFolder(TempDirectory, "aronia-uploads-");
        }
    }

    public long LimitFor(string mediaType) => MediaTypes.Category(mediaType) switch
    {
        "image" => MaxImageBytes,
        "video" => MaxVideoBytes,
        "audio" => MaxAudioBytes,
        _ => MaxFileBytes,
    };

    /// <summary>The largest upload of any kind: the stream is cut off there before its type is known.</summary>
    public long MaxAnyBytes => Math.Max(Math.Max(MaxImageBytes, MaxVideoBytes), Math.Max(MaxAudioBytes, MaxFileBytes));
}
