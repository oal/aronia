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
            foreach (var file in new DirectoryInfo(options.ReadyStaging()).EnumerateFiles())
            {
                if (!IsStaged(file.Name) || file.LastWriteTimeUtc > cutoff)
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

    /// <summary>What the host stages: uploads (and one being written without its metadata), a stored image it renders from, a file fetched from a sync source.</summary>
    private static bool IsStaged(string name) => name.EndsWith(".upload", StringComparison.Ordinal) || name.Contains(".upload.clean", StringComparison.Ordinal)
        || name.EndsWith(".source", StringComparison.Ordinal) || name.EndsWith(".fallthrough", StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} staged files ({Megabytes} MB) left behind in {Folder}")]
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
/// a location in its metadata is stripped (the stripped file is the blob); without an image processor no raster image is taken. Committing records the blob and puts it in
/// the blob store, once per SHA-256.
/// </summary>
public sealed partial class BlobUploads(MediaOptions options, IBlobStore? store = null, IImageProcessor? images = null, ImageGate? gate = null,
    ILogger<BlobUploads>? logger = null, IStorage? storage = null)
{
    private readonly ImageGate _gate = gate ?? new ImageGate(options);

    public bool Enabled => store is not null;

    public async Task<StagedUpload> StageAsync(Stream content, string? fileName, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            throw NoStore();
        }
        var path = options.Staging;
        try
        {
            path = System.IO.Path.Combine(options.ReadyStaging(), Guid.NewGuid().ToString("N") + ".upload");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw StagingFailed(ex, path);
        }
        var completed = false;
        var reading = false;
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            string mediaType;
            long size = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = PrivateFiles.Create(path))
            {
                var buffer = rented;
                var head = 0;
                while (head < MediaTypes.SniffLength)
                {
                    var n = await ReadAsync(buffer.AsMemory(head, MediaTypes.SniffLength - head)).ConfigureAwait(false);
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
                if (images is null && MediaTypes.IsRaster(mediaType))
                {
                    throw Fail.Usage(UsageReason.NotSupported, $"This host has no image processor, so it can't check a {mediaType} image for location data or its size, and takes none.",
                        "Add one to the host: cms.UseNetVips() (Aronia.Media.NetVips). Files that aren't images need none.");
                }
                var limit = options.LimitFor(mediaType);
                size = head;
                CheckSize();
                hash.AppendData(buffer, 0, head);
                await file.WriteAsync(buffer.AsMemory(0, head), cancellationToken).ConfigureAwait(false);
                while (true)
                {
                    var n = await ReadAsync(buffer).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }
                    size += n;
                    CheckSize();
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                }

                void CheckSize()
                {
                    if (size > limit)
                    {
                        throw Fail.Usage(UsageReason.UploadTooLarge, $"The upload ({MediaTypes.Category(mediaType)}, {mediaType}) is larger than {limit / (1024 * 1024)} MB.",
                            "Upload a smaller file, or raise the limit for its kind (Aronia:Media).");
                    }
                }
            }
            var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            var name = MediaTypes.SafeName(fileName, mediaType);
            int? width = null, height = null;
            var stripped = false;
            string? source = null;
            if (images is not null && MediaTypes.IsRaster(mediaType))
            {
                try
                {
                    // Before the image library opens it, and before it takes a slot.
                    ImageParts.Check(path, mediaType, cancellationToken);
                }
                catch (InvalidImageException ex)
                {
                    throw Unreadable(ex);
                }
                var info = await _gate.RunAsync(() => ProbeWhole(path, mediaType, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (info.HasLocation)
                {
                    // The location goes before the bytes are stored anywhere: the stripped file is the blob.
                    var clean = Clean(path);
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
                    info = await _gate.RunAsync(() => ProbeWhole(path, mediaType, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (info.HasLocation)
                    {
                        throw Fail.Usage(UsageReason.BadUpload, "The image's location data couldn't be removed.", "Upload the image without its location data.");
                    }
                    stripped = true;
                }
                (width, height) = (info.Width, info.Height);
            }
            completed = true;
            return new StagedUpload(path, sha, size, mediaType, name, width, height) { LocationStripped = stripped, SourceSha256 = source };
        }
        catch (Exception ex) when (!reading && ex is (IOException or UnauthorizedAccessException))
        {
            // The host's disk (full, or a folder that isn't writable), not the upload.
            throw StagingFailed(ex, path);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            if (!completed)
            {
                File.Delete(path);
                File.Delete(Clean(path));
            }
        }

        async ValueTask<int> ReadAsync(Memory<byte> into)
        {
            reading = true;
            var n = await content.ReadAsync(into, cancellationToken).ConfigureAwait(false);
            reading = false;
            return n;
        }
    }

    /// <summary>Where a staged image is written without its metadata, before it replaces it.</summary>
    private static string Clean(string path) => path + ".clean";

    private ProblemException StagingFailed(Exception exception, string path)
    {
        if (logger is not null)
        {
            LogStagingFailed(logger, exception, path);
        }
        return StoreUnavailable();
    }

    /// <summary>The header's answer, and a location anywhere in the file: an image library doesn't show every place one can be.</summary>
    private ImageInfo ProbeWhole(string path, string mediaType, CancellationToken cancellationToken)
    {
        var info = Probe(path, mediaType);
        return info.HasLocation || !LocationMetadata.IsInFile(path, cancellationToken) ? info : info with { HasLocation = true };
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
            throw Unreadable(ex);
        }
        // The decompression-bomb checks, on what the header declares, before anything is decoded (stripping a location decodes).
        ImageLimits.Check(info, options);
        return info;
    }

    private static ProblemException Unreadable(InvalidImageException ex) =>
        Fail.Usage(UsageReason.BadUpload, $"The upload looks like an image but can't be read as one: {ex.Message}", "Upload a valid image file.");

    private static async Task<(string Sha256, long Size)> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return (Convert.ToHexStringLower(hash), file.Length);
    }

    /// <summary>
    /// Prepares an upload before the operation's transaction opens: when its bytes are new (or its row's file is missing),
    /// records a pending key in <c>removed_files</c> and puts the file under it outside any transaction; when its row's file
    /// is there already, touches the row in a short transaction so the collector leaves it until this call commits. Returns
    /// null on a dry run (which puts nothing) or without a staged upload or store.
    /// </summary>
    internal async Task<PreparedUpload?> PrepareAsync(CreateUpload operation, IStorage storage, TimeProvider clock, bool dryRun, CancellationToken cancellationToken)
    {
        if (dryRun || store is null || operation.Upload is not { } staged)
        {
            return null;
        }
        var now = clock.GetUtcNow();
        while (true)
        {
            BlobRow? existing;
            await using (var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existing = await read.Platform.GetBlobAsync(staged.Sha256, cancellationToken).ConfigureAwait(false);
            }
            if (existing is not null)
            {
                var exists = await InStoreAsync(existing.StorageKey, () => store.ExistsAsync(existing.StorageKey, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (exists)
                {
                    // A file is there already: keep the row from the collector while this operation runs, then touch it again
                    // in the operation's transaction. No blob store call is made while that transaction is open.
                    var touched = false;
                    await using (var touch = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
                    {
                        touched = await touch.Platform.TouchBlobAsync(staged.Sha256, existing.StorageKey, now, cancellationToken).ConfigureAwait(false);
                        if (touched)
                        {
                            await touch.CommitAsync(cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await touch.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    if (touched)
                    {
                        return new PreparedUpload(null, null);
                    }
                    continue;
                }
                return await PutPreparedAsync(staged, storage, now, existing.StorageKey, cancellationToken).ConfigureAwait(false);
            }
            return await PutPreparedAsync(staged, storage, now, null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<PreparedUpload> PutPreparedAsync(StagedUpload staged, IStorage storage, DateTimeOffset now, string? expectedExistingKey, CancellationToken cancellationToken)
    {
        var key = staged.StorageKey;
        // Recorded and committed first: a put that fails (even after the store took the file) or a host that stops leaves
        // this pending key for the collector, which takes it once its grace passes.
        await using (var reserve = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            await reserve.Platform.AddPendingRemovedFileAsync(staged.Sha256, key, now, cancellationToken).ConfigureAwait(false);
            await reserve.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        await InStoreAsync(key, async () =>
        {
            await using var file = File.OpenRead(staged.Path);
            await store!.PutAsync(key, file, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return new PreparedUpload(key, expectedExistingKey);
    }

    /// <summary>
    /// Records the staged blob (when new) and puts its bytes in the blob store (not on a dry run). Returns the blob and whether
    /// it was new. On a real call the file was put before the transaction opened (<see cref="PrepareAsync"/>): this writes
    /// the row that names it, or uses the row already there, with no blob store call while the transaction is open.
    /// </summary>
    public async Task<(BlobRow Blob, bool Created)> CommitAsync(OperationContext ctx, StagedUpload staged, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            throw NoStore();
        }
        if (ctx.DryRun)
        {
            while (true)
            {
                if (await ctx.Platform.GetBlobAsync(staged.Sha256, cancellationToken).ConfigureAwait(false) is { } existing)
                {
                    return (existing, false);
                }
                var row = NewRow(ctx, staged, staged.StorageKey);
                if (!await ctx.Platform.InsertBlobAsync(row, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return (row, true);
            }
        }
        if (ctx.Prepared is not PreparedUpload prepared)
        {
            throw new InvalidOperationException("uploads.create ran without its upload preparation step (BlobUploads.PrepareAsync), which puts the file before the transaction opens.");
        }
        while (true)
        {
            var existing = await ctx.Platform.GetBlobAsync(staged.Sha256, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                if (prepared.PutKey is not { } put)
                {
                    // The row whose file was there when the preparation touched it is gone: the collector took it despite the
                    // touch (a key another writer changed). Nothing was put for it, so ask for the upload again.
                    throw StoreUnavailable();
                }
                var row = NewRow(ctx, staged, put);
                if (!await ctx.Platform.InsertBlobAsync(row, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                await ctx.Platform.ForgetRemovedFilesAsync([put], cancellationToken).ConfigureAwait(false);
                return (row, true);
            }
            if (prepared.PutKey is { } key && prepared.ExpectedExistingKey == existing.StorageKey)
            {
                // The row whose file was missing (or absent when prepared): name the file put for it, and record the old key
                // for removal when it is another one.
                if (!await ctx.Platform.ReplaceBlobFileAsync(staged.Sha256, existing.StorageKey, key, ctx.Now, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                await ctx.Platform.ForgetRemovedFilesAsync([key], cancellationToken).ConfigureAwait(false);
                if (existing.StorageKey != key)
                {
                    // A fetch from a sync source may still be putting its file under the old key: that one waits out the grace.
                    await (existing.Metadata.ContainsKey("fallthrough")
                        ? ctx.Platform.AddPendingRemovedFileAsync(staged.Sha256, existing.StorageKey, ctx.Now, cancellationToken)
                        : ctx.Platform.AddRemovedFileAsync(staged.Sha256, existing.StorageKey, ctx.Now, cancellationToken)).ConfigureAwait(false);
                }
                return (existing with { StorageKey = key }, false);
            }
            if (await ctx.Platform.TouchBlobAsync(staged.Sha256, existing.StorageKey, ctx.Now, cancellationToken).ConfigureAwait(false))
            {
                if (prepared.PutKey is { } unused)
                {
                    // Another upload stored the same new bytes while this one was preparing its own file: keep the row that
                    // won, and remove this one's unused file after commit (the pending marker covers a failed removal).
                    ctx.OnCommitted(ct => CleanUpAsync(unused, ct));
                }
                return (existing, false);
            }
        }
    }

    private static BlobRow NewRow(OperationContext ctx, StagedUpload staged, string key)
    {
        var metadata = new JsonObject { ["name"] = staged.FileName };
        if (staged.LocationStripped)
        {
            metadata["locationStripped"] = true;
        }
        if (staged.SourceSha256 is { } source)
        {
            metadata["sourceSha256"] = source;
        }
        return new BlobRow(staged.Sha256, staged.Size, staged.MediaType, key, staged.Width, staged.Height, null, metadata, ctx.Now, ctx.Actor.ToRef());
    }

    private async Task CleanUpAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await store!.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            if (storage is null)
            {
                return;
            }
            await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            await session.Platform.ForgetRemovedFilesAsync([key], cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The pending marker stays: the collector deletes it once its grace passes.
            if (logger is not null)
            {
                LogCleanupFailed(logger, ex, key);
            }
        }
    }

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

    [LoggerMessage(Level = LogLevel.Error, Message = "Couldn't stage an upload in {Path} (Aronia:Media:StagingDirectory)")]
    private static partial void LogStagingFailed(ILogger logger, Exception exception, string path);

    internal static ProblemException NoStore() => Fail.Usage(UsageReason.NotSupported, "This host has no blob store, so it takes no uploads.",
        "Configure one in the host: cms.UseFileSystemBlobs(\"./data/blobs\").");

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't remove the unused upload file {Key} after commit; the collector will")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, string key);
}

/// <summary>
/// What an upload's preparation put or found: the key its file was put under (null when the row's file was there already),
/// and the row key it was preparing to repair (null when no row was there).
/// </summary>
internal sealed record PreparedUpload(string? PutKey, string? ExpectedExistingKey);

/// <summary>
/// Prepares <c>uploads.create</c> before its transaction opens (<see cref="IOperationPreparer"/>): the file put, and its
/// pending key recorded, with no connection or lock held while the blob store takes the bytes.
/// </summary>
internal sealed class UploadPreparer(BlobUploads uploads) : IOperationPreparer
{
    public string Operation => "uploads.create";

    public async ValueTask<object?> PrepareAsync(object input, PreparationContext context, CancellationToken cancellationToken) =>
        await uploads.PrepareAsync((CreateUpload)input, context.Storage, context.Clock, context.DryRun, cancellationToken).ConfigureAwait(false);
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

[Operation("uploads.link", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "A signed, short-lived URL for an uploaded blob's file, by its SHA-256 (lowercase hex): works without a bearer token until the end of the hour after the one it was made in, for that blob only, and the content endpoint takes range requests, so a media element can play and seek it. Use it instead of uploads.file wherever a video or audio element loads the file.")]
[HttpEndpoint("GET", "uploads/{sha256}/link")]
[OperationExample("A signed link to play a file", """{ "sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" }""")]
[OperationReasons(NotFoundReason.Blob, UsageReason.NotSupported)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetUploadLink : IOperation<UploadLink>
{
    public required string Sha256 { get; init; }
}

/// <summary>uploads.link's result: the signed address (relative to the host) and when it stops working.</summary>
public sealed record UploadLink(string Url, DateTimeOffset ExpiresAt);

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

/// <summary>
/// uploads.link: a signed URL for a blob's content, made by AssetServer's key, for the end of the next hour. It never
/// checks the caller's access to an entry: the blob is all it names, as uploads.file does.
/// </summary>
internal sealed class GetUploadLinkHandler(AssetServer server, BlobUploads uploads) : IOperationHandler<GetUploadLink, UploadLink>
{
    /// <summary>The Authoring API's base path, where the host maps the signed content endpoint.</summary>
    private const string AuthoringPath = "/api/authoring/v1";

    public async ValueTask<UploadLink> Handle(GetUploadLink op, OperationContext ctx, CancellationToken ct)
    {
        if (!uploads.Enabled)
        {
            throw BlobUploads.NoStore();
        }
        var sha = op.Sha256.ToLowerInvariant();
        if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit) || await ctx.Platform.GetBlobAsync(sha, ct).ConfigureAwait(false) is null)
        {
            throw Fail.NotFound(NotFoundReason.Blob, $"No uploaded file has the SHA-256 {op.Sha256}.", "Upload it (POST /uploads, aronia upload).");
        }
        var expires = RestrictedAssets.ExpiryFor(ctx.Now);
        var access = UploadLinks.Sign(await server.UploadLinkKeyAsync(ct).ConfigureAwait(false), sha, expires);
        return new UploadLink($"{AuthoringPath}/uploads/{sha}/content?{UploadLinks.Parameter}={access}", expires);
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
