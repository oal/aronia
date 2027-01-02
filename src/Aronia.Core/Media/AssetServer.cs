using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Jobs;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Media;

/// <summary>What an asset request gets: the bytes, their type and length, and the response headers that matter.</summary>
public sealed record AssetResponse(Stream Content, string MediaType, long? Length, string ETag, string CacheControl, string Disposition, IReadOnlyList<string> CacheTags,
    bool Transformed)
{
    /// <summary>The format served instead of the one asked for (WebP for an AVIF the budget had no room for), else null.</summary>
    public string? FormatFallback { get; init; }
}

/// <summary>
/// Serves published assets and their transforms (docs/spec/10-platform.md#media): the published <c>blob</c> of the
/// asset (an unpublished asset isn't served), the original bytes, or a transform the policy allows (presets always,
/// the configured widths, formats and qualities) or a signature covers. Transforms are rendered once and kept in the
/// transform cache; concurrent renders are capped. A site-only host reads that cache and writes nothing: what it renders
/// itself it keeps in memory, and it queues no AVIF. With <c>v</c> matching the blob, responses are immutable for a year.
/// </summary>
public sealed partial class AssetServer(IStorage storage, SchemaRegistry registry, MediaOptions options, TimeProvider clock, IBlobStore? store = null, IImageProcessor? images = null,
    ImageGate? gate = null, AvifBudget? avif = null, JobScheduler? jobs = null, IBlobFallthrough? fallthrough = null, ILogger<AssetServer>? logger = null,
    Operations.HostInfo? host = null, IThumbnailer? thumbnailer = null)
{
    /// <summary>A site-only host's renders; null in a host that writes the transform cache.</summary>
    private readonly RenderMemory? _memory = host?.SiteOnly == true ? new RenderMemory(64 * 1024 * 1024) : null;

    /// <summary>
    /// A blob a sync recorded without its bytes is fetched from its source the first time it is needed (blob fall-through,
    /// docs/spec/11-dx-testing.md#environment-sync); a blob whose bytes are here is left alone.
    /// </summary>
    private async Task EnsureBytesAsync(BlobRow row, CancellationToken cancellationToken)
    {
        if (fallthrough is not null && row.Metadata.ContainsKey("fallthrough") && !await store!.ExistsAsync(row.StorageKey, cancellationToken).ConfigureAwait(false))
        {
            await fallthrough.FetchAsync(row, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly ImageGate _gate = gate ?? new ImageGate(options);
    private readonly AvifBudget _avif = avif ?? new AvifBudget(options);
    private readonly SemaphoreSlim _thumbnailSlots = new(Math.Max(1, options.MaxConcurrentThumbnails));
    private readonly FailedThumbnails _failedThumbnails = new();

    /// <summary>How often a queued background render is tried before it is dropped.</summary>
    public const int MaxRenderAttempts = 3;
    private byte[]? _key;

    public const string Immutable = "public, max-age=31536000, immutable";

    /// <summary>The key transform signatures use: configured, or made once and shared by every replica.</summary>
    public async ValueTask<byte[]> SigningKeyAsync(CancellationToken cancellationToken)
    {
        if (_key is not null)
        {
            return _key;
        }
        return _key = options.SigningKey is { Length: > 0 } configured
            ? options.SigningKeyProblem is { } problem ? throw new InvalidOperationException(problem) : Convert.FromBase64String(configured)
            : await storage.Query.GetSystemKeyAsync(SystemKeys.MediaSigning, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A published asset's file, or a transform of it. A restricted asset's (M20-C) needs <paramref name="access"/>, the
    /// <see cref="RestrictedAssets.Parameter"/> of a URL the engine signed for a reader who sees it: without one, or with one
    /// that doesn't verify for the current blob or has expired, it is refused, and with one it is served <c>private</c> until
    /// the URL expires. A public asset's file is served as always (the parameter changes nothing but the caching).
    /// </summary>
    public async Task<AssetResponse> ServeAsync(Guid assetId, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken, string? access = null)
    {
        if (store is null)
        {
            throw BlobUploads.NoStore();
        }
        registry.View.EnsureReadable();
        JsonObject blob;
        BlobRow row;
        bool restricted;
        await using (var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var published = await session.Platform.GetPublishedFileAsync(assetId, cancellationToken).ConfigureAwait(false);
            blob = published?.File is { } value && (string?)value["sha256"] is { Length: 64 } ? value
                : throw Fail.NotFound(NotFoundReason.Asset, $"The asset {assetId} isn't published or has no file.", "Publish the asset (with its blob) to serve it.");
            restricted = published.Value.Restricted;
            if (restricted)
            {
                // Checked before anything else is read, so a plain URL learns no more than that the file needs a signature.
                await CheckAccessAsync(assetId, (string)blob["sha256"]!, access, cancellationToken).ConfigureAwait(false);
            }
            row = await session.Platform.GetBlobAsync((string)blob["sha256"]!, cancellationToken).ConfigureAwait(false)
                ?? throw Fail.NotFound(NotFoundReason.Asset, $"The asset {assetId}'s blob is gone.", "Upload the file again and publish the asset.");
        }
        var versioned = query.TryGetValue("v", out var v);
        if (versioned && !row.Sha256.StartsWith(v!, StringComparison.Ordinal) || v is { Length: < 8 })
        {
            throw Fail.NotFound(NotFoundReason.Asset, $"The asset {assetId}'s file changed since this URL was made.", "Read the asset again for its current URL.");
        }
        var name = MediaTypes.SafeName((string?)blob["name"], row.MediaType);
        var cache = restricted ? RestrictedCache(clock.GetUtcNow(), access!)
            : access is not null ? "private, max-age=3600"
            : versioned ? Immutable : "public, max-age=60, s-maxage=300";
        var signed = query.ContainsKey("sig") && ImageTransform.Verify(await SigningKeyAsync(cancellationToken).ConfigureAwait(false), assetId, query);
        return await ServeBlobAsync(row, FocalOf(blob), name, cache, [$"e:{assetId}"], query, signed, $"The asset {assetId}'s", cancellationToken).ConfigureAwait(false);
    }

    private byte[]? _restrictedKey;

    /// <summary>The key restricted asset URLs are signed with (<see cref="RestrictedAssets.DeriveKey"/>).</summary>
    public async ValueTask<byte[]> RestrictedKeyAsync(CancellationToken cancellationToken) =>
        _restrictedKey ??= RestrictedAssets.DeriveKey(await SigningKeyAsync(cancellationToken).ConfigureAwait(false), host?.Name);

    /// <summary>A signer for one read's answer: every restricted asset URL in it expires at the end of the next hour.</summary>
    public async ValueTask<RestrictedAssetSigner> RestrictedSignerAsync(CancellationToken cancellationToken) =>
        new(await RestrictedKeyAsync(cancellationToken).ConfigureAwait(false), RestrictedAssets.ExpiryFor(clock.GetUtcNow()));

    private async ValueTask CheckAccessAsync(Guid assetId, string sha256, string? access, CancellationToken cancellationToken)
    {
        if (access is null)
        {
            throw Fail.Refused(RefusedReason.SignatureRequired, $"The asset {assetId}'s file is only served on a signed URL.",
                "Read the asset (or the entry that shows it) as a reader who may see it: its URL is signed for two hours at most.");
        }
        if (!RestrictedAssets.Verify(await RestrictedKeyAsync(cancellationToken).ConfigureAwait(false), assetId, sha256, access, clock.GetUtcNow()))
        {
            throw Fail.Refused(RefusedReason.SignatureRequired, $"This signed URL of the asset {assetId} isn't valid (anymore).",
                "Signed asset URLs work until the end of the hour after they were given, for the file they were given for; read the asset again.");
        }
    }

    /// <summary><c>private</c>, kept by the browser no longer than the URL works.</summary>
    private static string RestrictedCache(DateTimeOffset now, string access)
    {
        var seconds = long.Parse(access.AsSpan(0, access.IndexOf('~', StringComparison.Ordinal)), System.Globalization.CultureInfo.InvariantCulture);
        var left = Math.Max(0, seconds - now.ToUnixTimeSeconds());
        return $"private, max-age={left.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private byte[]? _uploadLinkKey;

    /// <summary>The key upload links are signed with (<see cref="UploadLinks.DeriveKey"/>).</summary>
    public async ValueTask<byte[]> UploadLinkKeyAsync(CancellationToken cancellationToken) =>
        _uploadLinkKey ??= UploadLinks.DeriveKey(await SigningKeyAsync(cancellationToken).ConfigureAwait(false), host?.Name);

    /// <summary>
    /// An uploaded blob's file for a media element, on the signed URL <c>uploads.link</c> made: no bearer token is sent,
    /// so the signature is checked before the blob's row is read. A missing, altered or expired signature is refused with
    /// <c>signatureRequired</c>; with a valid one the file is served privately, cached no longer than the URL works, and
    /// takes range requests (the store's stream seeks). Transform parameters are not read: the link is for the file
    /// itself.
    /// </summary>
    public async Task<AssetResponse> ServeLinkedUploadAsync(string sha256, string? access, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            throw BlobUploads.NoStore();
        }
        var now = clock.GetUtcNow();
        var sha = sha256.ToLowerInvariant();
        if (string.IsNullOrEmpty(access))
        {
            throw Fail.Refused(RefusedReason.SignatureRequired, "An uploaded file is only served on a signed URL.",
                "Ask for a signed link (uploads.link) and use it within two hours at most.");
        }
        if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit)
            || !UploadLinks.Verify(await UploadLinkKeyAsync(cancellationToken).ConfigureAwait(false), sha, access, now))
        {
            throw Fail.Refused(RefusedReason.SignatureRequired, "This signed URL isn't valid (anymore).",
                "Signed file URLs work until the end of the hour after they were given, for the file they were given for; ask for a new link.");
        }
        BlobRow row;
        await using (var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            row = await session.Platform.GetBlobAsync(sha, cancellationToken).ConfigureAwait(false)
                ?? throw Fail.NotFound(NotFoundReason.Blob, $"No uploaded file has the SHA-256 {sha256}.", "Upload it (POST /uploads, aronia upload).");
        }
        var name = MediaTypes.SafeName((string?)row.Metadata["name"], row.MediaType);
        return await ServeBlobAsync(row, null, name, RestrictedCache(now, access), [], new Dictionary<string, string>(), signed: false,
            $"The blob {row.Sha256}'s", cancellationToken).ConfigureAwait(false);
    }

    private byte[]? _previewKey;

    /// <summary>The key preview asset URLs are signed with (<see cref="PreviewAssets.DeriveKey"/>).</summary>
    public async ValueTask<byte[]> PreviewKeyAsync(CancellationToken cancellationToken) =>
        _previewKey ??= PreviewAssets.DeriveKey(await SigningKeyAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// The blob a preview asset URL names (docs/spec/07-frontend.md#images-in-a-preview), the file or a transform within
    /// the same policy as a published URL, <c>private, no-store</c>: the caller has checked the URL's grant, that its
    /// preview token is live and that the preview shows the blob. <c>v</c>, when given, must name the same blob.
    /// </summary>
    public async Task<AssetResponse> ServePreviewAsync(Guid assetId, PreviewAssetGrant grant, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (store is null)
        {
            throw BlobUploads.NoStore();
        }
        if (query.TryGetValue("v", out var v) && (v.Length < 8 || !grant.Sha256.StartsWith(v, StringComparison.Ordinal)))
        {
            throw Fail.NotFound(NotFoundReason.Asset, $"The preview URL of the asset {assetId} names another file.", "Read the page again for its current URLs.");
        }
        BlobRow row;
        await using (var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            row = await session.Platform.GetBlobAsync(grant.Sha256, cancellationToken).ConfigureAwait(false)
                ?? throw Fail.NotFound(NotFoundReason.Asset, $"The asset {assetId}'s blob is gone.", "Upload the file again.");
        }
        var name = MediaTypes.SafeName((string?)row.Metadata["name"], row.MediaType);
        var signed = query.ContainsKey("sig") && ImageTransform.Verify(await SigningKeyAsync(cancellationToken).ConfigureAwait(false), assetId, query);
        var response = await ServeBlobAsync(row, grant.Focal, name, "private, no-store", [], query, signed, $"The asset {assetId}'s", cancellationToken).ConfigureAwait(false);
        return response with { CacheControl = "private, no-store" };
    }

    /// <summary>
    /// An uploaded blob's file, or a transform within the unsigned policy (a preset or a width bucket), for the Authoring
    /// API's <c>uploads.file</c>: what the admin shows for an asset that isn't published. Private to the caller, and
    /// immutable (the bytes are content-addressed); never signed, so nothing outside the policy renders through it. A file the
    /// host's <see cref="IThumbnailer"/> makes a picture of has transforms here, and only here: no public request starts one.
    /// </summary>
    public async Task<AssetResponse> ServeUploadAsync(BlobRow row, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (store is null)
        {
            throw BlobUploads.NoStore();
        }
        var name = MediaTypes.SafeName((string?)row.Metadata["name"], row.MediaType);
        return await ServeBlobAsync(row, null, name, "private, max-age=31536000, immutable", [], query, signed: false, $"The blob {row.Sha256}'s", cancellationToken, thumbnails: true)
            .ConfigureAwait(false);
    }

    private async Task<AssetResponse> ServeBlobAsync(BlobRow row, FocalPoint? focal, string name, string cache, string[] tags, IReadOnlyDictionary<string, string> query, bool signed,
        string what, CancellationToken cancellationToken, bool thumbnails = false)
    {
        if (!ImageTransform.Requested(query) || MediaTypes.IsTransformable(row.MediaType))
        {
            await EnsureBytesAsync(row, cancellationToken).ConfigureAwait(false);
        }

        if (!ImageTransform.Requested(query))
        {
            var content = await store!.OpenReadAsync(row.StorageKey, cancellationToken).ConfigureAwait(false)
                ?? throw Fail.NotFound(NotFoundReason.Asset, $"{what} file is missing from the blob store.", "Upload the file again.");
            var disposition = MediaTypes.ContentDisposition(MediaTypes.IsActive(row.MediaType) ? "attachment" : "inline", name);
            return new AssetResponse(content, row.MediaType, row.Size, $"\"{row.Sha256}\"", cache, disposition, tags, false);
        }

        var transform = ImageTransform.Parse(query);
        var preset = transform.Preset is { } presetName ? registry.Schema.Manifest.Presets?.FirstOrDefault(p => p.Name == presetName) : null;
        if (transform.Preset is not null && preset is null)
        {
            throw Fail.Usage(UsageReason.BadTransform, $"There is no preset '{transform.Preset}'.", "The presets are in the schema manifest (GET /schema).");
        }
        if (!signed && !transform.WithinPolicy(options, preset))
        {
            throw Fail.Refused(RefusedReason.SignatureRequired, "This transform is outside the transform policy and has no valid signature.",
                "Use a preset or a width bucket (GET /media/policy); other transforms (h, fit, q, fp, png, dpr 3, enlarging) are signed on the server.");
        }
        if (images is null || (!MediaTypes.IsTransformable(row.MediaType) && !(thumbnails && HasThumbnail(row))))
        {
            throw Fail.Usage(UsageReason.BadTransform, images is null ? "This host renders no transforms (no image processor; UseNetVips())." : $"A {row.MediaType} file has no transforms.",
                "Serve the file itself (without transform parameters).");
        }
        var render = transform.Resolve(options, preset, focal, row.MediaType, signed);
        if (render.Format != "avif")
        {
            return await ServeRenderAsync(row, render, name, cache, tags, cancellationToken).ConfigureAwait(false);
        }
        // AVIF within its budget: a cached one is served; otherwise it is rendered if a slot is free now, and if not the
        // request gets WebP (no-store, so no cache keeps it for this URL) while the AVIF is queued for the background.
        var (avifParams, avifHash) = ImageTransform.Canonical(render);
        if (await CachedAsync(row, render, avifHash, name, cache, tags, cancellationToken).ConfigureAwait(false) is { } avifHit)
        {
            return avifHit;
        }
        if (_avif.TryEnter())
        {
            try
            {
                return await ServeRenderAsync(row, render, name, cache, tags, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _avif.Exit();
            }
        }
        if (_memory is null)
        {
            await QueueAsync(row.Sha256, render, avifParams, avifHash, cancellationToken).ConfigureAwait(false);
        }
        WorkerTelemetry.Transforms.Add(1, new KeyValuePair<string, object?>("outcome", "avifFallback"));
        var webp = await ServeRenderAsync(row, render with { Format = "webp" }, name, cache, tags, cancellationToken).ConfigureAwait(false);
        return webp with { CacheControl = "no-store", FormatFallback = "webp" };
    }

    private bool HasThumbnail(BlobRow row) => thumbnailer?.MediaTypes.Contains(row.MediaType) == true;

    private static FocalPoint? FocalOf(JsonObject blob) =>
        blob["focalPoint"] is JsonObject fp ? new FocalPoint((double?)fp["x"] ?? 0.5, (double?)fp["y"] ?? 0.5) : null;

    private static string ETagOf(string sha256, string hash) => $"\"{sha256[..16]}-{hash[..16]}\"";

    private static string DispositionOf(string name, RenderRequest render) =>
        MediaTypes.ContentDisposition("inline", Path.ChangeExtension(name, render.Format == "jpeg" ? "jpg" : render.Format));

    /// <summary>A render from the transform cache (marked used, at most once an hour), or null when it isn't there.</summary>
    private async Task<AssetResponse?> CachedAsync(BlobRow row, RenderRequest render, string hash, string name, string cache, string[] tags, CancellationToken cancellationToken)
    {
        if (_memory?.Find(row.Sha256, hash) is { } bytes)
        {
            WorkerTelemetry.Transforms.Add(1, new KeyValuePair<string, object?>("outcome", "hit"));
            return Rendered(row, render, hash, bytes, name, cache, tags);
        }
        var now = clock.GetUtcNow();
        var hourAgo = now - TimeSpan.FromHours(1);
        TransformRow? cached;
        await using (var session = await (_memory is null ? storage.BeginAsync(cancellationToken) : storage.BeginReadAsync(cancellationToken)).ConfigureAwait(false))
        {
            cached = await session.Platform.GetTransformAsync(row.Sha256, hash, cancellationToken).ConfigureAwait(false);
            if (cached is not null && cached.LastUsedAt < hourAgo && _memory is null)
            {
                await session.Platform.TouchTransformAsync(row.Sha256, hash, now, hourAgo, cancellationToken).ConfigureAwait(false);
            }
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (cached is not null && await store!.OpenReadAsync(cached.StorageKey, cancellationToken).ConfigureAwait(false) is { } hit)
        {
            WorkerTelemetry.Transforms.Add(1, new KeyValuePair<string, object?>("outcome", "hit"));
            var format = cached.MediaType switch { "image/jpeg" => "jpeg", "image/png" => "png", "image/avif" => "avif", _ => "webp" };
            return new AssetResponse(hit, cached.MediaType, cached.Size, ETagOf(row.Sha256, hash), cache,
                MediaTypes.ContentDisposition("inline", Path.ChangeExtension(name, format == "jpeg" ? "jpg" : format)), tags, true);
        }
        return null;
    }

    /// <summary>A render from the cache, or rendered now (within the transform cap) and kept.</summary>
    private async Task<AssetResponse> ServeRenderAsync(BlobRow row, RenderRequest render, string name, string cache, string[] tags, CancellationToken cancellationToken)
    {
        var (canonical, hash) = ImageTransform.Canonical(render);
        if (await CachedAsync(row, render, hash, name, cache, tags, cancellationToken).ConfigureAwait(false) is { } hit)
        {
            return hit;
        }
        var bytes = await RenderAndKeepAsync(row, render, canonical, hash, cancellationToken).ConfigureAwait(false);
        return Rendered(row, render, hash, bytes, name, cache, tags);
    }

    private static AssetResponse Rendered(BlobRow row, RenderRequest render, string hash, byte[] bytes, string name, string cache, string[] tags) =>
        new(new MemoryStream(bytes, writable: false), ImageTransform.MediaTypeOf(render.Format), bytes.Length, ETagOf(row.Sha256, hash), cache, DispositionOf(name, render), tags, true);

    private async Task<byte[]> RenderAndKeepAsync(BlobRow row, RenderRequest render, string canonical, string hash, CancellationToken cancellationToken, bool pregenerated = false)
    {
        var started = Stopwatch.GetTimestamp();
        var bytes = MediaTypes.IsTransformable(row.MediaType)
            ? await _gate.RunAsync(() => RenderAsync(row, render, cancellationToken), cancellationToken).ConfigureAwait(false)
            : await RenderThumbnailAsync(row, render, cancellationToken).ConfigureAwait(false);
        WorkerTelemetry.TransformDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        WorkerTelemetry.Transforms.Add(1, new KeyValuePair<string, object?>("outcome", "rendered"));
        if (_memory is not null)
        {
            _memory.Keep(row.Sha256, hash, bytes);
            return bytes;
        }
        var key = BlobKeys.NewTransform(row.Sha256, hash, render.Format);
        try
        {
            await using var stream = new MemoryStream(bytes, writable: false);
            await store!.PutAsync(key, stream, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!pregenerated && ex is not OperationCanceledException)
        {
            // The render is good; only keeping it failed (the store isn't writable or is out of reach). The request gets
            // it anyway, and the next one renders it again. (The background job lets the failure stand, so it retries.)
            if (logger is not null)
            {
                LogKeepFailed(logger, ex, key);
            }
            return bytes;
        }
        await KeepAsync(new TransformRow(row.Sha256, hash, canonical, key, ImageTransform.MediaTypeOf(render.Format), bytes.Length, clock.GetUtcNow(), clock.GetUtcNow())
        {
            Pregenerated = pregenerated,
        }).ConfigureAwait(false);
        return bytes;
    }

    /// <summary>
    /// Records a render whose file is stored. When its blob was collected meanwhile, or another request kept the same render
    /// first, the file is one too many and goes with the removed files. A request that ends now doesn't stop this: the
    /// file's key is written nowhere else.
    /// </summary>
    private async Task KeepAsync(TransformRow render)
    {
        string? kept = null;
        await InTransactionAsync(async platform => kept = await platform.InsertTransformAsync(render, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        if (kept == render.StorageKey)
        {
            return;
        }
        var replaced = false;
        if (kept is not null && await IsMissingAsync(kept).ConfigureAwait(false))
        {
            await InTransactionAsync(async platform =>
                replaced = await platform.ReplaceTransformFileAsync(render.BlobSha256, render.ParamsHash, kept, render.StorageKey, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        if (!replaced)
        {
            await InTransactionAsync(platform => platform.AddRemovedFileAsync(render.BlobSha256, render.StorageKey, clock.GetUtcNow(), CancellationToken.None)).ConfigureAwait(false);
        }
    }

    private async Task<bool> IsMissingAsync(string key)
    {
        try
        {
            return !await store!.ExistsAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The store doesn't say; the render there is stays, and this one was served.
            if (logger is not null)
            {
                LogKeepFailed(logger, ex, key);
            }
            return false;
        }
    }

    private async Task InTransactionAsync(Func<IPlatformStore, ValueTask> work)
    {
        await using var session = await storage.BeginAsync(CancellationToken.None).ConfigureAwait(false);
        await work(session.Platform).ConfigureAwait(false);
        await session.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Queues a render for the background job (<c>transforms.avif</c>), and wakes it.</summary>
    private async Task QueueAsync(string sha256, RenderRequest render, string canonical, string hash, CancellationToken cancellationToken)
    {
        bool queued;
        await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            queued = await session.Platform.EnqueueTransformAsync(new QueuedTransformRow(sha256, hash, canonical, ToJson(render), clock.GetUtcNow(), 0),
                options.MaxQueuedTransforms, cancellationToken).ConfigureAwait(false);
            if (queued && jobs is not null)
            {
                await jobs.QueueForRequestAsync(session, AvifPregenerateJob.Name, cancellationToken).ConfigureAwait(false);
            }
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (queued)
        {
            jobs?.Wake();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A rendered transform couldn't be kept in the blob store ({Key}); it was served without caching")]
    private static partial void LogKeepFailed(ILogger logger, Exception exception, string key);

    internal static JsonObject ToJson(RenderRequest r) => new()
    {
        ["w"] = r.Width, ["h"] = r.Height, ["fit"] = r.Fit, ["fmt"] = r.Format, ["q"] = r.Quality,
        ["fp"] = r.Focal is { } f ? new JsonArray(f.X, f.Y) : null, ["up"] = r.Enlarge,
    };

    internal static RenderRequest FromJson(JsonObject j) =>
        new((int?)j["w"], (int?)j["h"], (string)j["fit"]!, (string)j["fmt"]!, (int)j["q"]!, j["fp"] is JsonArray fp ? new FocalPoint((double)fp[0]!, (double)fp[1]!) : null)
        {
            Enlarge = (bool?)j["up"] ?? false,
        };

    /// <summary>
    /// Renders queued background work (AVIF the budget had no room for), waiting for AVIF slots, at most
    /// <paramref name="limit"/>; returns how many it rendered and how many failed.
    /// </summary>
    public async Task<(int Rendered, int Failed)> RenderQueuedAsync(int limit, Func<CancellationToken, Task>? heartbeat, CancellationToken cancellationToken)
    {
        var (rendered, failed) = (0, 0);
        if (store is null || images is null)
        {
            return (0, 0);
        }
        while (rendered + failed < limit && !cancellationToken.IsCancellationRequested)
        {
            IReadOnlyList<QueuedTransformRow> batch;
            await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                batch = await session.Platform.ClaimQueuedTransformsAsync(Math.Min(10, limit - rendered - failed), cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (batch.Count == 0)
            {
                break;
            }
            foreach (var queued in batch)
            {
                var done = false;
                try
                {
                    BlobRow? row;
                    TransformRow? cached;
                    await using (var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        row = await read.Platform.GetBlobAsync(queued.BlobSha256, cancellationToken).ConfigureAwait(false);
                        cached = await read.Platform.GetTransformAsync(queued.BlobSha256, queued.ParamsHash, cancellationToken).ConfigureAwait(false);
                    }
                    if (row is not null && cached is null)
                    {
                        var render = FromJson(queued.Request);
                        var slot = render.Format == "avif";
                        if (slot)
                        {
                            await _avif.EnterAsync(cancellationToken).ConfigureAwait(false);
                        }
                        try
                        {
                            await RenderAndKeepAsync(row, render, queued.Params, queued.ParamsHash, cancellationToken, pregenerated: queued.Preset).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (slot)
                            {
                                _avif.Exit();
                            }
                        }
                    }
                    done = true;
                    rendered++;
                }
                catch (Exception ex) when (ex is ProblemException or InvalidImageException or IOException)
                {
                    failed++;
                }
                await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
                {
                    await session.Platform.FinishQueuedTransformAsync(queued.BlobSha256, queued.ParamsHash, done, MaxRenderAttempts, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                if (heartbeat is not null)
                {
                    await heartbeat(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        return (rendered, failed);
    }

    private const int PresetSweepPage = 500;

    /// <summary>
    /// Queues the AVIF renders of every preset that lists <c>avif</c> for published images that lack them: the preset itself
    /// and each width bucket <c>&lt;Image&gt;</c> asks for (<see cref="ImagePlan.Candidates"/>). One call looks
    /// at <see cref="MediaOptions.PresetSweepImages"/> images from a cursor the job keeps (<c>jobs.state</c>), starting over after the
    /// last, so a run's cost doesn't grow with the library; renders already cached are marked pregenerated (kept by the
    /// cleanup); the sweep fills at most half the queue, the rest stays for renders requests queue. Returns how many it queued.
    /// </summary>
    public async Task<int> QueuePresetsAsync(CancellationToken cancellationToken)
    {
        var presets = (registry.Schema.Manifest.Presets ?? []).Where(p => ImageTransform.Formats(p).Contains("avif")).ToList();
        if (presets.Count == 0 || store is null || images is null)
        {
            return 0;
        }
        var queued = 0;
        Guid? after;
        await using (var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            after = Guid.TryParse((string?)(await read.Platform.GetJobStateAsync(AvifPregenerateJob.Name, cancellationToken).ConfigureAwait(false))?["after"], out var cursor)
                ? cursor : null;
        }
        var looked = 0;
        var wrapped = false;
        while (looked < Math.Max(1, options.PresetSweepImages) && !cancellationToken.IsCancellationRequested)
        {
            IReadOnlyList<PublishedImageRow> page;
            await using (var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
            {
                page = await read.Platform.ListPublishedImagesAsync(after, Math.Min(PresetSweepPage, Math.Max(1, options.PresetSweepImages) - looked), cancellationToken).ConfigureAwait(false);
            }
            if (page.Count == 0)
            {
                // The end of the library: the next run starts over (this one too, once, when it began part way through).
                if (after is null || wrapped)
                {
                    after = null;
                    break;
                }
                after = null;
                wrapped = true;
                continue;
            }
            looked += page.Count;
            after = page[^1].EntryId;
            var renders = new Dictionary<(string Sha256, string ParamsHash), (string Params, RenderRequest Render)>();
            foreach (var image in page)
            {
                if ((string?)image.File["sha256"] is not { Length: 64 } sha || (string?)image.File["mediaType"] is not { } mediaType || !MediaTypes.IsTransformable(mediaType))
                {
                    continue;
                }
                var width = (int?)image.File["width"];
                var height = (int?)image.File["height"];
                foreach (var preset in presets)
                {
                    // The preset itself and the buckets <Image> asks for.
                    List<int?> buckets = [null, .. ImagePlan.Candidates(width, height, preset.Width, preset.Height, preset.Fit, options.Widths).Select(c => (int?)c.Bucket)];
                    foreach (var bucket in buckets)
                    {
                        try
                        {
                            var render = new ImageTransform(bucket, null, null, "avif", null, 1, null, preset.Name).Resolve(options, preset, FocalOf(image.File), mediaType);
                            var (canonical, hash) = ImageTransform.Canonical(render);
                            renders[(sha, hash)] = (canonical, render);
                        }
                        catch (ProblemException)
                        {
                            // Outside what a transform may render (MaxDimension): nothing to generate.
                        }
                    }
                }
            }
            if (renders.Count == 0)
            {
                continue;
            }
            // One look-up for the page's renders; the cached ones are marked pregenerated, only the missing ones are queued.
            await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            var cached = await session.Platform.GetCachedTransformsAsync(renders.Keys, cancellationToken).ConfigureAwait(false);
            var present = renders.Keys.Where(r => cached.Contains($"{r.Sha256}/{r.ParamsHash}")).ToList();
            if (present.Count > 0)
            {
                await session.Platform.MarkTransformsPregeneratedAsync(present, cancellationToken).ConfigureAwait(false);
            }
            foreach (var ((sha, hash), (canonical, render)) in renders.Where(r => !cached.Contains($"{r.Key.Sha256}/{r.Key.ParamsHash}")))
            {
                if (await session.Platform.EnqueueTransformAsync(new QueuedTransformRow(sha, hash, canonical, ToJson(render), clock.GetUtcNow(), 0) { Preset = true },
                    Math.Max(1, options.MaxQueuedTransforms / 2), cancellationToken).ConfigureAwait(false))
                {
                    queued++;
                }
            }
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            await session.Platform.SetJobStateAsync(AvifPregenerateJob.Name, after is { } next ? new JsonObject { ["after"] = next.ToString() } : null, clock.GetUtcNow(),
                cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        return queued;
    }

    private async Task<byte[]> RenderAsync(BlobRow row, RenderRequest render, CancellationToken cancellationToken)
    {
        await EnsureBytesAsync(row, cancellationToken).ConfigureAwait(false);
        try
        {
            return await WithLocalFileAsync(row, path => RenderFileAsync(path, row.MediaType, render, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidImageException ex)
        {
            throw Fail.Usage(UsageReason.BadTransform, $"The image can't be rendered: {ex.Message}", "Upload the image again.");
        }
    }

    /// <summary>
    /// A render of the picture the host's thumbnailer makes of a file that isn't an image. The thumbnailer runs in slots of its
    /// own, so a library of videos doesn't hold up the site's images, and a file it can't read isn't tried again for a while.
    /// </summary>
    private async Task<byte[]> RenderThumbnailAsync(BlobRow row, RenderRequest render, CancellationToken cancellationToken)
    {
        if (!HasThumbnail(row))
        {
            throw NoThumbnail(row, "this host makes none");
        }
        if (_failedThumbnails.Find(row.Sha256, clock.GetUtcNow()) is { } before)
        {
            throw NoThumbnail(row, before);
        }
        if (row.Metadata.ContainsKey("fallthrough") && !await store!.ExistsAsync(row.StorageKey, cancellationToken).ConfigureAwait(false))
        {
            // Opening the library would otherwise fetch every video from the sync source.
            throw NoThumbnail(row, "its file hasn't been fetched from its sync source yet");
        }
        // Before the slot is taken: a staging folder that isn't there must not keep one.
        var picture = Path.Combine(options.ReadyStaging(), Guid.NewGuid().ToString("N") + ".source");
        await _thumbnailSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WithLocalFileAsync(row, async path =>
            {
                await thumbnailer!.MakeAsync(path, row.MediaType, picture, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            var mediaType = await SniffAsync(picture, cancellationToken).ConfigureAwait(false);
            return await _gate.RunAsync(() => RenderFileAsync(picture, mediaType, render, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidImageException ex)
        {
            _failedThumbnails.Add(row.Sha256, ex.Message, clock.GetUtcNow());
            if (logger is not null)
            {
                LogNoThumbnail(logger, row.Sha256, row.MediaType, ex.Message);
            }
            throw NoThumbnail(row, ex.Message);
        }
        finally
        {
            _thumbnailSlots.Release();
            File.Delete(picture);
        }
    }

    private static ProblemException NoThumbnail(BlobRow row, string why) =>
        Fail.Usage(UsageReason.BadTransform, $"There is no thumbnail of this {row.MediaType} file: {why}.", "Serve the file itself (without transform parameters).");

    /// <summary>What a thumbnailer wrote, by its first bytes: an image the renders take, or nothing usable.</summary>
    private static async Task<string> SniffAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new InvalidImageException("the thumbnailer wrote no picture");
        }
        var head = new byte[MediaTypes.SniffLength];
        await using var file = File.OpenRead(path);
        var mediaType = MediaTypes.Sniff(head.AsSpan(0, await file.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false)));
        return MediaTypes.IsTransformable(mediaType) ? mediaType : throw new InvalidImageException("the thumbnailer wrote something that isn't a picture");
    }

    /// <summary>
    /// Renders an image file. The decompression-bomb checks hold for every decode, not only at upload (a blob may predate a
    /// lower limit): its parts are counted before anything opens it, and its header is read again and checked before anything is decoded.
    /// </summary>
    private Task<byte[]> RenderFileAsync(string path, string mediaType, RenderRequest render, CancellationToken cancellationToken) => Task.Run(() =>
    {
        ImageParts.Check(path, mediaType, cancellationToken);
        ImageLimits.Check(images!.Probe(path), options);
        return images.Render(path, render);
    }, cancellationToken);

    /// <summary>Runs <paramref name="work"/> on a blob's file on the local disk: in place, or a copy that goes afterwards.</summary>
    private async Task<T> WithLocalFileAsync<T>(BlobRow row, Func<string, Task<T>> work, CancellationToken cancellationToken)
    {
        string? temp = null;
        try
        {
            string path;
            if (store is ILocalBlobStore local)
            {
                path = local.LocalPath(row.StorageKey);
                if (!File.Exists(path))
                {
                    throw Missing();
                }
            }
            else
            {
                await using var source = await store!.OpenReadAsync(row.StorageKey, cancellationToken).ConfigureAwait(false)
                    ?? throw Missing();
                temp = path = Path.Combine(options.ReadyStaging(), Guid.NewGuid().ToString("N") + ".source");
                await using var file = PrivateFiles.Create(temp);
                await source.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            }
            return await work(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Missing();
        }
        finally
        {
            if (temp is not null)
            {
                File.Delete(temp);
            }
        }

        static ProblemException Missing() => Fail.NotFound(NotFoundReason.Asset, "The asset's file is missing from the blob store.", "Upload the file again.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "No thumbnail of the blob {Sha256} ({MediaType}): {Why}")]
    private static partial void LogNoThumbnail(ILogger logger, string sha256, string mediaType, string why);
}

/// <summary>The files a thumbnail couldn't be made of, for an hour, so a page that shows one doesn't run the thumbnailer every time.</summary>
internal sealed class FailedThumbnails
{
    private static readonly TimeSpan Kept = TimeSpan.FromHours(1);
    private const int Most = 1000;
    private readonly Dictionary<string, (string Why, DateTimeOffset Until)> _failed = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public string? Find(string sha256, DateTimeOffset now)
    {
        lock (_lock)
        {
            return _failed.TryGetValue(sha256, out var found) && found.Until > now ? found.Why : null;
        }
    }

    public void Add(string sha256, string why, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_failed.Count >= Most)
            {
                _failed.Clear();
            }
            _failed[sha256] = (why, now + Kept);
        }
    }
}

/// <summary>
/// Deletes the files whose rows the jobs below removed (<c>removed_files</c>), after the transaction that removed them and
/// outside any other. Nothing written since can name one (<see cref="BlobKeys"/>), so it doesn't matter how late a delete
/// comes or how often; whatever a run leaves, the next one finishes. An upload's key is recorded here <see cref="Pending"/>
/// before its file is put and taken out when its row commits; one left by a failed write or a stopped host goes once it is
/// older than <see cref="PendingGrace"/>, so a file an upload is still finishing is never taken. The key of a removed blob
/// that fell through to a sync source waits as long: a fetch that began before the row went puts its file by then, and a
/// delete before the put would leave a file nothing lists.
/// </summary>
internal static class RemovedFiles
{
    private const int Page = 100;

    /// <summary>How long a pending key waits (for an upload's row to commit, or a fetch to end) before the collector removes its file.</summary>
    public static readonly TimeSpan PendingGrace = TimeSpan.FromHours(1);

    public static async Task DeleteAsync(JobContext context, IBlobStore? store, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return;
        }
        ExceptionDispatchInfo? failure = null;
        var after = "";
        while (true)
        {
            IReadOnlyList<string> files;
            await using (var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                files = await session.Platform.ListRemovedFilesAsync(after, Page, context.Clock.GetUtcNow() - PendingGrace, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (files.Count == 0)
            {
                break;
            }
            after = files[^1];
            var deleted = new List<string>();
            foreach (var key in files)
            {
                try
                {
                    await store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                    deleted.Add(key);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // One file that can't go (the store's own timeout included) doesn't keep the others; the run fails with its reason afterwards.
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                }
            }
            if (deleted.Count == 0)
            {
                // The store is out of reach: no use asking it about the rest.
                break;
            }
            await using (var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                await session.Platform.ForgetRemovedFilesAsync(deleted, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            await context.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
        }
        failure?.Throw();
    }
}

/// <summary>
/// <c>blobs.collect</c> (destructive): removes blobs that no version, draft or conflict marker references, once they are
/// older than the grace period (an upload waits for the entry that will reference it), with their cached transforms.
/// </summary>
public sealed class BlobCollectJob(MediaOptions options, IBlobStore? store = null) : IJob
{
    public static JobDefinition Definition => new("blobs.collect", "0 4 * * *")
    {
        Destructive = true,
        Description = "Remove uploaded blobs nothing references any more (after a day's grace), with their cached transforms.",
        Timeout = TimeSpan.FromMinutes(30),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var removed = 0;
        var before = context.Clock.GetUtcNow() - options.BlobGracePeriod;
        while (!cancellationToken.IsCancellationRequested)
        {
            IReadOnlyList<BlobRow> candidates;
            await using (var read = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                candidates = await read.Platform.ListUnreferencedBlobsAsync(before, 100, cancellationToken).ConfigureAwait(false);
                await read.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (candidates.Count == 0)
            {
                break;
            }
            var progress = 0;
            foreach (var blob in candidates)
            {
                await using var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
                if (await session.Platform.DeleteUnreferencedBlobAsync(blob.Sha256, before, context.Clock.GetUtcNow(), cancellationToken).ConfigureAwait(false))
                {
                    progress++;
                }
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            removed += progress;
            await context.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
            if (progress == 0)
            {
                break;
            }
        }
        await RemovedFiles.DeleteAsync(context, store, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["blobs"] = removed };
    }
}

/// <summary><c>transforms.cleanup</c>: removes cached transforms nobody asked for in the retention period (they are rendered again on request).</summary>
public sealed class TransformCleanupJob(MediaOptions options, IBlobStore? store = null) : IJob
{
    public static JobDefinition Definition => new("transforms.cleanup", "15 4 * * *")
    {
        Description = "Remove cached image transforms unused for 30 days; they render again when asked for.",
        Timeout = TimeSpan.FromMinutes(30),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var removed = 0;
        var before = context.Clock.GetUtcNow() - options.TransformCacheRetention;
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            var stale = await session.Platform.DeleteTransformsUnusedSinceAsync(before, 500, context.Clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            removed += stale;
            if (stale < 500)
            {
                break;
            }
        }
        await RemovedFiles.DeleteAsync(context, store, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["transforms"] = removed };
    }
}

/// <summary>
/// <c>transforms.avif</c>: generates AVIF in the background (docs/spec/10-platform.md#media): the renders a request queued
/// when the AVIF budget had no room (it got WebP), and each AVIF preset of every published image that lacks it. It waits
/// for AVIF slots, so it never runs more encodes than the budget allows, and renders at most 200 a run.
/// </summary>
public sealed class AvifPregenerateJob(AssetServer server) : IJob
{
    public const string Name = "transforms.avif";

    public static JobDefinition Definition => new(Name, "*/15 * * * *")
    {
        Description = "Generate AVIF renders in the background: those a request got WebP for while the AVIF budget was full, and the AVIF presets of published images.",
        Timeout = TimeSpan.FromMinutes(30),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var queued = await server.QueuePresetsAsync(cancellationToken).ConfigureAwait(false);
        var (rendered, failed) = await server.RenderQueuedAsync(200, context.HeartbeatAsync, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["queued"] = queued, ["rendered"] = rendered, ["failed"] = failed };
    }
}
