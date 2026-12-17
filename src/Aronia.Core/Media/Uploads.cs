using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Media;

/// <summary>
/// An upload staged on the local disk while it streamed in: its SHA-256, size, the media type its bytes say, the
/// name it came with, and what probing found. Disposing removes the staged file.
/// </summary>
public sealed class StagedUpload(string path, string sha256, long size, string mediaType, string fileName, int? width, int? height) : IDisposable
{
    public string Path { get; } = path;

    public string Sha256 { get; } = sha256;

    /// <summary>Where the blob store will keep it, when its bytes are new. The same when the operation is tried again, so a file put before is found.</summary>
    public string StorageKey { get; } = BlobKeys.NewBlob(sha256);

    public long Size { get; } = size;

    public string MediaType { get; } = mediaType;

    public string FileName { get; } = fileName;

    public int? Width { get; } = width;

    public int? Height { get; } = height;

    /// <summary>Whether a location was stripped from the image's metadata.</summary>
    public bool LocationStripped { get; init; }

    /// <summary>The SHA-256 of the bytes as uploaded, when they were changed before they were stored (a location stripped).</summary>
    public string? SourceSha256 { get; init; }

    public void Dispose()
    {
        try
        {
            File.Delete(Path);
        }
        catch (IOException)
        {
            // A staged file left behind is swept at the next start (StagedUploadSweep).
        }
    }
}

/// <summary>
/// Startup: removes staged uploads a process left behind when it stopped mid-upload (a crash or kill -9 skips the cleanup
/// that a failed or finished upload does), from the staging folder (<c>Aronia:Media:StagingDirectory</c>). Only files
/// older than <see cref="MaxAge"/> go, since another host may share the folder (the default is the system's temp
/// folder) and stage into it right now; file times are the file system's clock, so this compares with the system clock.
/// </summary>
public sealed partial class StagedUploadSweep(MediaOptions options, ILogger<StagedUploadSweep> logger) : Webhooks.IAroniaStartupTask
{
    /// <summary>How long a staged file must have gone unwritten before the sweep takes it for an orphan.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

    public Task RunAsync(CancellationToken cancellationToken)
    {
        var cutoff = TimeProvider.System.GetUtcNow().UtcDateTime - MaxAge;
        var (count, bytes) = (0, 0L);
        try
        {
            if (!Directory.Exists(options.Staging))
            {
                return Task.CompletedTask;
            }
            foreach (var file in new DirectoryInfo(options.Staging).EnumerateFiles("*.upload*"))
            {
                if (!(file.Name.EndsWith(".upload", StringComparison.Ordinal) || file.Name.EndsWith(".upload.clean", StringComparison.Ordinal)) || file.LastWriteTimeUtc > cutoff)
                {
                    continue;
                }
                try
                {
                    var length = file.Length;
                    file.Delete();
                    (count, bytes) = (count + 1, bytes + length);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or not ours to delete: left alone.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSweepFailed(logger, ex, options.Staging);
        }
        if (count > 0)
        {
            LogSwept(logger, count, bytes / (1024 * 1024), options.Staging);
        }
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} staged uploads ({Megabytes} MB) left behind in {Folder}")]
    private static partial void LogSwept(ILogger logger, int count, long megabytes, string folder);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't sweep the upload staging folder {Folder}")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception, string folder);
}

/// <summary>An operation input that carries a streamed upload: the streaming endpoint stages the file and hands it over.</summary>
public interface IUploadInput
{
    /// <summary>The input with the staged upload attached.</summary>
    IUploadInput WithUpload(StagedUpload upload);
}

/// <summary>
/// The upload pipeline (docs/spec/10-platform.md#media, 09 content and upload safety): the body streams to a staging
/// file (never buffered whole) while it is hashed; the media type comes from the first bytes, and the size limit of
/// that type cuts the stream off; an image's header is checked against the pixel limit before anything decodes it, and
/// a location in its metadata is stripped (the stripped file is the blob). Committing records the blob and puts it in
/// the blob store, once per SHA-256.
/// </summary>
public sealed partial class BlobUploads(MediaOptions options, IBlobStore? store = null, IImageProcessor? images = null, ImageGate? gate = null,
    ILogger<BlobUploads>? logger = null)
{
    private readonly ImageGate _gate = gate ?? new ImageGate(options);

    public bool Enabled => store is not null;

    public async Task<StagedUpload> StageAsync(Stream content, string? fileName, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            throw NoStore();
        }
        Directory.CreateDirectory(options.Staging);
        var path = System.IO.Path.Combine(options.Staging, Guid.NewGuid().ToString("N") + ".upload");
        var completed = false;
        try
        {
            string mediaType;
            long size = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var head = 0;
                while (head < MediaTypes.SniffLength)
                {
                    var n = await content.ReadAsync(buffer.AsMemory(head, MediaTypes.SniffLength - head), cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }
                    head += n;
                }
                if (head == 0)
                {
                    throw Fail.Usage(UsageReason.BadUpload, "The upload is empty.", "Send the file's bytes as the 'file' part.");
                }
                mediaType = MediaTypes.Sniff(buffer.AsSpan(0, head));
                var limit = options.LimitFor(mediaType);
                size = head;
                hash.AppendData(buffer, 0, head);
                await file.WriteAsync(buffer.AsMemory(0, head), cancellationToken).ConfigureAwait(false);
                while (true)
                {
                    var n = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }
                    size += n;
                    if (size > limit)
                    {
                        throw Fail.Usage(UsageReason.UploadTooLarge, $"The upload ({MediaTypes.Category(mediaType)}, {mediaType}) is larger than {limit / (1024 * 1024)} MB.",
                            "Upload a smaller file, or raise the limit for its kind (Aronia:Media).");
                    }
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                }
            }
            var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            var name = MediaTypes.SafeName(fileName, mediaType);
            int? width = null, height = null;
            var stripped = false;
            string? source = null;
            if (images is not null && (MediaTypes.IsTransformable(mediaType) || mediaType == "image/heic"))
            {
                var info = await _gate.RunAsync(() => Probe(path, mediaType), cancellationToken).ConfigureAwait(false);
                if (info.HasLocation)
                {
                    // The location goes before the bytes are stored anywhere: the stripped file is the blob.
                    var clean = path + ".clean";
                    try
                    {
                        await _gate.RunAsync(() => { images.StripMetadata(path, mediaType, clean); return true; }, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not ProblemException and not OperationCanceledException)
                    {
                        throw Fail.Usage(UsageReason.BadUpload, $"The image's metadata couldn't be removed: {ex.Message}", "Upload the image without its location data.");
                    }
                    File.Move(clean, path, overwrite: true);
                    source = sha;
                    (sha, size) = await HashFileAsync(path, cancellationToken).ConfigureAwait(false);
                    info = await _gate.RunAsync(() => Probe(path, mediaType), cancellationToken).ConfigureAwait(false);
                    stripped = true;
                }
                (width, height) = (info.Width, info.Height);
            }
            completed = true;
            return new StagedUpload(path, sha, size, mediaType, name, width, height) { LocationStripped = stripped, SourceSha256 = source };
        }
        finally
        {
            if (!completed)
            {
                File.Delete(path);
            }
        }
    }

    private ImageInfo Probe(string path, string mediaType)
    {
        ImageInfo info;
        try
        {
            info = images!.Probe(path);
        }
        catch (InvalidImageException ex) when (!MediaTypes.IsTransformable(mediaType))
        {
            // Location data is stripped from every image (docs/spec/09-security.md): an image this host's processor can't
            // read (HEIC without an HEVC decoder) can't be checked, so it is refused rather than stored with its location.
            throw Fail.Usage(UsageReason.BadUpload, $"This host can't read {mediaType} images, so it can't remove their location data: {ex.Message}",
                "Convert the image to JPEG, WebP or AVIF and upload that.");
        }
        catch (InvalidImageException ex)
        {
            throw Fail.Usage(UsageReason.BadUpload, $"The upload looks like an image but can't be read as one: {ex.Message}", "Upload a valid image file.");
        }
        // The decompression-bomb checks, on what the header declares, before anything is decoded (stripping a location decodes).
        ImageLimits.Check(info, options);
        return info;
    }

    private static async Task<(string Sha256, long Size)> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return (Convert.ToHexStringLower(hash), file.Length);
    }

    /// <summary>
    /// Records the staged blob (when new) and puts its bytes in the blob store (not on a dry run). Returns the blob and whether
    /// it was new. A blob that is there already counts as uploaded now, so the collector leaves it alone for the grace period,
    /// and a file that has gone missing is put again.
    /// </summary>
    public async Task<(BlobRow Blob, bool Created)> CommitAsync(OperationContext ctx, StagedUpload staged, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            throw NoStore();
        }
        while (true)
        {
            if (await ctx.Platform.GetBlobAsync(staged.Sha256, cancellationToken).ConfigureAwait(false) is { } existing)
            {
                if (ctx.DryRun)
                {
                    return (existing, false);
                }
                // Asked before the row is written, so nothing waits for the store's answer. It still holds afterwards: a file
                // is only deleted once no row names it, and this row does until the commit.
                var stored = await InStoreAsync(existing.StorageKey, () => store.ExistsAsync(existing.StorageKey, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (!await ctx.Platform.TouchBlobAsync(existing.Sha256, existing.StorageKey, ctx.Now, cancellationToken).ConfigureAwait(false))
                {
                    // The collector removed it meanwhile: it is new again.
                    continue;
                }
                if (!stored)
                {
                    await PutAsync(existing.StorageKey, staged, cancellationToken).ConfigureAwait(false);
                }
                return (existing, false);
            }
            var metadata = new JsonObject { ["name"] = staged.FileName };
            if (staged.LocationStripped)
            {
                metadata["locationStripped"] = true;
            }
            if (staged.SourceSha256 is { } source)
            {
                metadata["sourceSha256"] = source;
            }
            var row = new BlobRow(staged.Sha256, staged.Size, staged.MediaType, staged.StorageKey, staged.Width, staged.Height, null, metadata, ctx.Now, ctx.Actor.ToRef());
            if (!await ctx.Platform.InsertBlobAsync(row, cancellationToken).ConfigureAwait(false))
            {
                // Another upload of the same bytes committed first: its file is the blob's.
                continue;
            }
            if (!ctx.DryRun)
            {
                await PutAsync(row.StorageKey, staged, cancellationToken).ConfigureAwait(false);
            }
            return (row, true);
        }
    }

    private Task<bool> PutAsync(string key, StagedUpload staged, CancellationToken cancellationToken) => InStoreAsync(key, async () =>
    {
        await using var file = File.OpenRead(staged.Path);
        await store!.PutAsync(key, file, cancellationToken).ConfigureAwait(false);
        return true;
    }, cancellationToken);

    /// <summary>
    /// Whether a recorded blob's file has gone missing, so that uploading it again puts it back. Not one a sync will fetch, and
    /// not when the store doesn't say.
    /// </summary>
    public async Task<bool> IsLostAsync(BlobRow blob, CancellationToken cancellationToken)
    {
        if (store is null || blob.Metadata["fallthrough"] is not null)
        {
            return false;
        }
        try
        {
            return !await store.ExistsAsync(blob.StorageKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger is not null)
            {
                LogStoreFailed(logger, ex, blob.StorageKey);
            }
            return false;
        }
    }

    private async Task<bool> InStoreAsync(string key, Func<Task<bool>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ProblemException && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            // The store's failure (a folder that isn't writable, a bucket out of reach), not the upload's: the blob row
            // rolls back with the transaction, and the same upload works once the store takes files again.
            if (logger is not null)
            {
                LogStoreFailed(logger, ex, key);
            }
            throw StoreUnavailable();
        }
    }

    internal static ProblemException StoreUnavailable() => Fail.Unavailable(UnavailableReason.BlobStoreUnavailable,
        "The blob store didn't take the file, so nothing was uploaded.",
        "Upload it again later; the host's log says why (a folder that isn't writable, a bucket or container out of reach).");

    [LoggerMessage(Level = LogLevel.Error, Message = "The blob store didn't take {Key}")]
    private static partial void LogStoreFailed(ILogger logger, Exception exception, string key);

    internal static ProblemException NoStore() => Fail.Usage(UsageReason.NotSupported, "This host has no blob store, so it takes no uploads.",
        "Configure one in the host: cms.UseFileSystemBlobs(\"./data/blobs\").");
}

[Operation("uploads.create", Effect = Effect.Write, Scope = Scopes.ContentWrite, Permissions = [Permissions.AssetsUpload],
    Summary = "Upload a file as multipart/form-data (one part named 'file'), streamed, never buffered whole: returns its blob (SHA-256, size, the media type its bytes say, dimensions). The same bytes are stored once. An asset entry references the blob: { \"blob\": { \"sha256\": … } }.")]
[HttpEndpoint("POST", "uploads", SuccessStatus = 201)]
[OperationExample("Upload an image (multipart/form-data; curl -F file=@hero.jpg)", "{}")]
[OperationReasons(UsageReason.BadUpload, UsageReason.UploadTooLarge, UsageReason.ImageTooLarge, UsageReason.NotSupported, UnavailableReason.BlobStoreUnavailable)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateUpload : IOperation<UploadResult>, IUploadInput
{
    /// <summary>Set by the streaming endpoint from the multipart body; never part of the JSON input.</summary>
    [JsonIgnore]
    public StagedUpload? Upload { get; init; }

    IUploadInput IUploadInput.WithUpload(StagedUpload upload) => this with { Upload = upload };
}

[Operation("uploads.get", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read an uploaded blob by its SHA-256 (lowercase hex), or by the SHA-256 of the file as it was uploaded when the stored bytes differ (an image's location stripped): whether the file is here already, so a client uploads only what is missing. The result names the stored blob's sha256.")]
[HttpEndpoint("GET", "uploads/{sha256}")]
[OperationExample("Is this file uploaded?", """{ "sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" }""")]
[OperationReasons(NotFoundReason.Blob)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetUpload : IOperation<BlobView>
{
    public required string Sha256 { get; init; }
}

[Operation("uploads.file", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "An uploaded blob's file, or a transform of an image within the unsigned policy (a preset, or a width bucket with avif, webp or jpeg; GET /media/policy), by its SHA-256: what the admin shows for an asset that isn't published. The response is the file itself (nosniff, sandboxed, an attachment for active types), never JSON.")]
[HttpEndpoint("GET", "uploads/{sha256}/file")]
[OperationExample("The file", """{ "sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" }""")]
[OperationExample("A thumbnail", """{ "sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08", "w": 320, "fmt": "webp" }""")]
[OperationReasons(NotFoundReason.Blob, UsageReason.BadTransform, UsageReason.NotSupported, RefusedReason.SignatureRequired, UsageReason.ImageTooLarge)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetUploadFile : IOperation<UploadFile>
{
    public required string Sha256 { get; init; }

    /// <summary>A width bucket (GET /media/policy).</summary>
    public int? W { get; init; }

    /// <summary><c>avif</c>, <c>webp</c> or <c>jpeg</c> (or a preset's formats).</summary>
    public string? Fmt { get; init; }

    /// <summary>A preset from the schema manifest.</summary>
    public string? Preset { get; init; }

    /// <summary>1 or 2.</summary>
    public int? Dpr { get; init; }
}

/// <summary>
/// uploads.file's result: the blob, and the file to send, which the Authoring API's endpoint opens and streams after the
/// operation (<see cref="IFileResult"/>); serialized (by a surface that doesn't stream), it is the blob's view alone.
/// </summary>
public sealed record UploadFile(BlobView Blob) : IFileResult
{
    [JsonIgnore]
    public Func<CancellationToken, Task<AssetResponse>> Open { get; init; } = _ => throw new InvalidOperationException("No file to open.");
}

/// <summary>A result whose answer over HTTP is a file, not JSON: the endpoint opens it after the operation ran.</summary>
public interface IFileResult
{
    Func<CancellationToken, Task<AssetResponse>> Open { get; }
}

/// <summary>An uploaded blob: what an asset's <c>blob</c> field takes (<c>sha256</c>, and <c>name</c> for its URL) and what probing found.</summary>
public sealed record BlobView(string Sha256, long Size, string MediaType, int? Width, int? Height, double? Duration, string Name, DateTimeOffset CreatedAt)
{
    public static BlobView From(BlobRow b) => new(b.Sha256, b.Size, b.MediaType, b.Width, b.Height, b.Duration,
        (string?)b.Metadata["name"] ?? MediaTypes.SafeName(null, b.MediaType), b.CreatedAt);
}

/// <summary>An upload's result: the blob, and whether these bytes were new here.</summary>
public sealed record UploadResult(BlobView Blob, bool Created) : ICreatedResult
{
    string ICreatedResult.ResourcePath => $"uploads/{Blob.Sha256}";
}

internal sealed class CreateUploadHandler(BlobUploads uploads) : IOperationHandler<CreateUpload, UploadResult>
{
    public async ValueTask<UploadResult> Handle(CreateUpload op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Upload is not { } staged)
        {
            throw uploads.Enabled
                ? Fail.Usage(UsageReason.BadUpload, "An upload is multipart/form-data with the file in a part named 'file'.", "curl -F file=@hero.jpg …/uploads, or aronia upload hero.jpg.")
                : BlobUploads.NoStore();
        }
        var (blob, created) = await uploads.CommitAsync(ctx, staged, ct).ConfigureAwait(false);
        return new UploadResult(BlobView.From(blob) with { Name = staged.FileName }, created);
    }
}

internal sealed class GetUploadHandler(BlobUploads uploads) : IOperationHandler<GetUpload, BlobView>
{
    public async ValueTask<BlobView> Handle(GetUpload op, OperationContext ctx, CancellationToken ct)
    {
        var sha = op.Sha256.ToLowerInvariant();
        return sha.Length == 64 && sha.All(char.IsAsciiHexDigit)
               && (await ctx.Platform.GetBlobAsync(sha, ct).ConfigureAwait(false) ?? await ctx.Platform.GetBlobBySourceAsync(sha, ct).ConfigureAwait(false)) is { } blob
               && !await uploads.IsLostAsync(blob, ct).ConfigureAwait(false)
            ? BlobView.From(blob)
            : throw Fail.NotFound(NotFoundReason.Blob, $"No uploaded file has the SHA-256 {op.Sha256}.", "Upload it (POST /uploads, aronia upload).");
    }
}

internal sealed class GetUploadFileHandler(AssetServer server) : IOperationHandler<GetUploadFile, UploadFile>
{
    public async ValueTask<UploadFile> Handle(GetUploadFile op, OperationContext ctx, CancellationToken ct)
    {
        var sha = op.Sha256.ToLowerInvariant();
        var blob = sha.Length == 64 && sha.All(char.IsAsciiHexDigit) && await ctx.Platform.GetBlobAsync(sha, ct).ConfigureAwait(false) is { } row ? row
            : throw Fail.NotFound(NotFoundReason.Blob, $"No uploaded file has the SHA-256 {op.Sha256}.", "Upload it (POST /uploads, aronia upload).");
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (op.W is { } w)
        {
            query["w"] = w.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (op.Fmt is { } fmt)
        {
            query["fmt"] = fmt;
        }
        if (op.Preset is { } preset)
        {
            query["preset"] = preset;
        }
        if (op.Dpr is { } dpr)
        {
            query["dpr"] = dpr.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (ImageTransform.Requested(query))
        {
            // Checked now, so a bad transform is a problem from the operation rather than from the stream.
            _ = ImageTransform.Parse(query);
        }
        return new UploadFile(BlobView.From(blob)) { Open = cancel => server.ServeUploadAsync(blob, query, cancel) };
    }
}
