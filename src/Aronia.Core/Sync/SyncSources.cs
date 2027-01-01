using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Aronia.Json;
using Aronia.Media;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Sync;

/// <summary>
/// Environment sync's settings (<c>Aronia:Sync</c>, docs/spec/11-dx-testing.md#environment-sync): the environments this
/// one may pull content from, by name, each with its URL and a read-only token of the source.
/// </summary>
public sealed class SyncOptions
{
    /// <summary>The sources by name (<c>prod</c>, <c>staging</c>): what <c>aronia sync pull --from &lt;name&gt;</c> reads.</summary>
    public Dictionary<string, SyncSourceOptions> Sources { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The environments that may push content to this one (<c>sync.push</c>), each by its name (<c>Aronia:EnvironmentName</c>
    /// there) or its database's id (<c>aronia env status</c> there). With none listed, no push is taken, except by a development
    /// environment, which then takes any. The sender states both itself: what lets it in is still its token here.
    /// </summary>
    public IList<string> PushFrom { get; } = [];

    /// <summary>Whether an environment that says it is <paramref name="environment"/> may push to this one, of the kind <paramref name="kind"/>.</summary>
    internal bool AcceptsPush(SyncEnvironment environment, string kind) =>
        PushFrom.Count == 0
            ? kind == "development"
            : PushFrom.Any(listed => string.Equals(listed.Trim(), environment.Name, StringComparison.OrdinalIgnoreCase) || (Guid.TryParse(listed, out var id) && id == environment.Id));

    /// <summary>The entries one <c>sync.pull</c> call reads from the source's change feed (default 100, at most 500).</summary>
    public int PageSize { get; set; } = 100;

    /// <summary>How long a request to a source may take, reading its answer included (default 30 seconds). Keep it well under an hour: a file
    /// that arrives later than that, after its blob was removed, is never deleted.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// As a source: always scrub [PersonalData] values from this environment's change feed (<c>sync.changes</c>), whatever
    /// the reader asks. Unset, it is on everywhere but development. Off, a reader still gets them unscrubbed only with the
    /// permission <c>sync.readPersonalData</c> (which no built-in role has).
    /// </summary>
    public bool? RequireScrub { get; set; }

    /// <summary>The largest change feed page a target reads from a source (default 64 MiB); a larger answer fails the step.</summary>
    public long MaxResponseBytes { get; set; } = 64L * 1024 * 1024;
}

/// <summary>One sync source: where it is and how this environment signs in to it (read only).</summary>
public sealed class SyncSourceOptions
{
    /// <summary>The source host's base URL (<c>https://cms.example.com</c>).</summary>
    public string? Url { get; set; }

    /// <summary>
    /// A token of the source for its Authoring API with <c>content:read</c> only (a service token, say): <c>sync.changes</c>
    /// is all it is used for. Keep it in user secrets or the environment.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>A Query API read token of the source, for blob fall-through from a private site (public sites need none).</summary>
    public string? ReadToken { get; set; }

    /// <summary>Let the source be on a private network or loopback outside development (it always may in development).</summary>
    public bool AllowPrivateNetworks { get; set; }
}

/// <summary>Reads a sync source over HTTP: its change feed (<c>sync.changes</c>) and, for blob fall-through, a published asset's file.</summary>
public interface ISyncSourceClient
{
    /// <summary>A page of the source's change feed after <paramref name="since"/>, or (with <paramref name="entries"/>) those entries' state now.</summary>
    ValueTask<SyncChanges> GetChangesAsync(string source, string? since, int limit, bool scrub, CancellationToken cancellationToken, IReadOnlyList<Guid>? entries = null);

    /// <summary>
    /// A published asset's file from the source (its Query API), or null when the source has none. A restricted asset's file
    /// (M20-C) is asked for with the signed <c>access</c> the source's change feed gives this host's <c>Token</c>; throws
    /// <see cref="SyncSourceRefusedException"/> when the source refuses that token.
    /// </summary>
    ValueTask<Stream?> OpenAssetAsync(string source, Guid asset, string name, CancellationToken cancellationToken);
}

/// <summary>A sync source refused this host's token what a fetch needs (a restricted asset's signed URL).</summary>
public sealed class SyncSourceRefusedException(string message) : Exception(message);

/// <summary>
/// <see cref="ISyncSourceClient"/> over the source's HTTP APIs, through <see cref="Webhooks.SafeHttp"/> (no private targets
/// outside development unless the source allows them, no redirects, a timeout).
/// </summary>
public sealed class HttpSyncSourceClient : ISyncSourceClient, IDisposable
{
    private readonly SyncOptions _options;
    // Built on first use: the host registers this client as a singleton, and most installs never pull.
    private readonly Lazy<HttpClient> _public;
    private readonly Lazy<HttpClient> _private;

    public HttpSyncSourceClient(SyncOptions options, Operations.HostInfo? host = null)
    {
        _options = options;
        var development = (host?.Environment ?? "production") == "development";
        _public = new(() => Create(development, options.Timeout), LazyThreadSafetyMode.ExecutionAndPublication);
        _private = new(() => Create(true, options.Timeout), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private static HttpClient Create(bool allowPrivate, TimeSpan timeout)
    {
        var client = new HttpClient(Webhooks.SafeHttp.CreateHandler(allowPrivate, timeout), disposeHandler: true) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Aronia-Sync", "1.0"));
        return client;
    }

    private (SyncSourceOptions Source, Uri Base, HttpClient Http) Source(string name)
    {
        if (!_options.Sources.TryGetValue(name, out var source) || source.Url is not { Length: > 0 } url || !Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            throw Fail.NotFound(NotFoundReason.SyncSource, $"There is no sync source '{name}' (with a URL) on this host.",
                $"Configure Aronia:Sync:Sources:{name}:Url and Token. Sources here: {string.Join(", ", _options.Sources.Keys.DefaultIfEmpty("(none)"))}.");
        }
        return (source, baseUri, source.AllowPrivateNetworks ? _private.Value : _public.Value);
    }

    public ValueTask<SyncChanges> GetChangesAsync(string source, string? since, int limit, bool scrub, CancellationToken cancellationToken, IReadOnlyList<Guid>? entries = null) =>
        ReadChangesAsync(source, since, limit, scrub, cancellationToken, entries, refusal: false);

    /// <param name="refusal">Whether the source refusing the token (401, 403) throws <see cref="SyncSourceRefusedException"/>.</param>
    private async ValueTask<SyncChanges> ReadChangesAsync(string source, string? since, int limit, bool scrub, CancellationToken cancellationToken, IReadOnlyList<Guid>? entries,
        bool refusal)
    {
        var (options, baseUri, http) = Source(source);
        var query = $"api/authoring/v1/sync/changes?limit={limit}{(scrub ? "&scrub=true" : "")}{(since is { Length: > 0 } ? "&since=" + Uri.EscapeDataString(since) : "")}"
            + (entries is { Count: > 0 } ? "&entries=" + string.Join(",", entries) : "");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, query));
        if (options.Token is { Length: > 0 } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        request.Headers.Accept.ParseAdd("application/json");
        // The timeout covers reading the answer too, not only its headers.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (refusal && response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                throw new SyncSourceRefusedException($"The sync source '{source}' answered {(int)response.StatusCode} to sync.changes: its token can't read the change feed, which signs restricted files.");
            }
            if (!response.IsSuccessStatusCode)
            {
                // Only the start of a refusal is reported: read at most a few KiB of it (and never past MaxResponseBytes).
                var body = await ReadStartAsync(response, (int)Math.Min(4096, _options.MaxResponseBytes), timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && since is { Length: > 0 } && ReasonOf(body) == "badCursor")
                {
                    // The source refuses the cursor this environment keeps: its content was reset (or its database replaced)
                    // since, and its feed doesn't name what went. Which way to go on is a person's choice, so nothing starts over by itself.
                    throw Fail.Conflict(ConflictReason.SyncSourceChanged,
                        $"The sync source '{source}' can't go on from the cursor kept here ('{since}'): its content was reset or its database replaced since.",
                        "Reset this environment too and pull again (aronia reset, then aronia sync pull), or pull with reset (aronia sync pull --reset), which keeps here what the source deleted.");
                }
                throw Fail.Unavailable(UnavailableReason.SyncSourceUnavailable,
                    $"The sync source '{source}' answered {(int)response.StatusCode} to sync.changes: {(body.Length > 300 ? body[..300] : body)}",
                    "Check its URL and token (a token of the source with content:read).");
            }
            if (response.Content.Headers.ContentLength > _options.MaxResponseBytes)
            {
                throw new InvalidDataException($"the page is {response.Content.Headers.ContentLength} bytes, more than {_options.MaxResponseBytes} (Aronia:Sync:MaxResponseBytes)");
            }
            await using var stream = new CappedStream(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false), _options.MaxResponseBytes);
            return await JsonSerializer.DeserializeAsync(stream, AroniaJson.Context.SyncChanges, timeout.Token).ConfigureAwait(false)
                ?? throw new JsonException("empty");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw Fail.Unavailable(UnavailableReason.SyncSourceUnavailable,
                $"The sync source '{source}' couldn't be read: {(ex is OperationCanceledException ? $"no answer within {_options.Timeout}" : ex.Message)}",
                "Check that it is reachable from this host and runs the same Aronia version (a smaller Aronia:Sync:PageSize helps a slow or large source).");
        }
    }

    /// <summary>A problem's typed reason (RFC 9457 with Aronia's <c>reason</c>), or null when the text isn't one.</summary>
    private static string? ReasonOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The first <paramref name="limit"/> bytes of an answer as text (what an error message quotes).</summary>
    private static async Task<string> ReadStartAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[limit];
        var total = 0;
        int read;
        while (total < limit && (read = await stream.ReadAsync(buffer.AsMemory(total, limit - total), ct).ConfigureAwait(false)) > 0)
        {
            total += read;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    public async ValueTask<Stream?> OpenAssetAsync(string source, Guid asset, string name, CancellationToken cancellationToken)
    {
        var (options, baseUri, http) = Source(source);
        var path = $"api/query/v1/assets/{asset}/{Uri.EscapeDataString(name)}";
        var response = await GetFileAsync(http, new Uri(baseUri, path), options.ReadToken, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            // Restricted there (members-only): its file is served only on a signed URL, which the source's change feed gives
            // a token that may read it (sync.changes signs the files of the entries it names).
            response.Dispose();
            var access = await AccessAsync(source, asset, cancellationToken).ConfigureAwait(false);
            if (access is null)
            {
                return null;
            }
            response = await GetFileAsync(http, new Uri(baseUri, path + "?access=" + Uri.EscapeDataString(access)), options.ReadToken, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                response.Dispose();
                throw new SyncSourceRefusedException($"The sync source '{source}' refused the signed URL it gave for the asset {asset}'s file.");
            }
        }
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            return null;
        }
        return await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> GetFileAsync(HttpClient http, Uri uri, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (token is { Length: > 0 })
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The signed <c>access</c> for a restricted asset's file, from the source's change feed as this host's <c>Token</c> reads
    /// it; null when the feed has no live asset with that file. Throws <see cref="SyncSourceRefusedException"/> when the source
    /// refuses the token (or gives no signature: a token that can't read the file).
    /// </summary>
    private async ValueTask<string?> AccessAsync(string source, Guid asset, CancellationToken cancellationToken)
    {
        SyncChanges changes;
        try
        {
            changes = await ReadChangesAsync(source, null, 1, scrub: true, cancellationToken, [asset], refusal: true).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            throw new HttpRequestException(ex.Problem.Detail, ex);
        }
        if (changes.Items.FirstOrDefault(i => i.Entry == asset) is not { Live: true, Blobs: [var blob, ..] })
        {
            return null;
        }
        return blob.Access ?? throw new SyncSourceRefusedException($"The sync source '{source}' gave no signed URL for the asset {asset}'s restricted file.");
    }

    public void Dispose()
    {
        if (_public.IsValueCreated)
        {
            _public.Value.Dispose();
        }
        if (_private.IsValueCreated)
        {
            _private.Value.Dispose();
        }
    }
}

/// <summary>A read-only stream that fails (<see cref="InvalidDataException"/>) once more than its cap has been read.</summary>
internal sealed class CappedStream(Stream inner, long cap) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Count(int read)
    {
        _read += read;
        return _read > cap ? throw new InvalidDataException($"the answer is larger than {cap} bytes (Aronia:Sync:MaxResponseBytes)") : read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Blob fall-through (docs/spec/11-dx-testing.md#environment-sync): a blob a sync recorded without its bytes
/// (<c>metadata.fallthrough</c>: the source, the asset, the file name) is fetched from that source the first time it is
/// needed, checked against its SHA-256 and, for an image, the width and height the source gave, and kept in the blob store. Only the configured source is asked, and nothing is
/// fetched on a restored database until it is adopted. Requests for the same missing blob share one fetch, which has a
/// total timeout (<c>Aronia:Sync:Timeout</c>, reading the bytes included); a fetch that fails or times out keeps nothing
/// and is logged, and the asset isn't served (404).
/// </summary>
public sealed partial class SyncBlobFallthrough(ISyncSourceClient client, IBlobStore store, MediaOptions media, ILogger<SyncBlobFallthrough> logger,
    Hosting.EnvironmentState? environment = null, SyncOptions? options = null, IImageProcessor? images = null, ImageGate? gate = null) : IBlobFallthrough
{
    private readonly ImageGate _gate = gate ?? new ImageGate(media);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<BlobFetch>>> _fetching = new(StringComparer.Ordinal);

    public async Task<BlobFetch> FetchAsync(BlobRow blob, CancellationToken cancellationToken)
    {
        if (blob.Metadata["fallthrough"] is not System.Text.Json.Nodes.JsonObject from || (string?)from["source"] is not { } source
            || !Guid.TryParse((string?)from["asset"], out var asset))
        {
            return BlobFetch.NotRecorded;
        }
        if (environment is not null && !await environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false))
        {
            return BlobFetch.Restored;
        }
        // One fetch per file at a time (by its key: a blob collected and pulled again meanwhile has another): whoever asks while it runs waits for it (and may stop waiting; the fetch goes on).
        Lazy<Task<BlobFetch>> shared;
        while (true)
        {
            shared = _fetching.GetOrAdd(blob.StorageKey, _ => new Lazy<Task<BlobFetch>>(() => RunAsync(blob, source, asset, (string?)from["name"] ?? "file")));
            if (!shared.IsValueCreated || !shared.Value.IsCompleted)
            {
                break;
            }
            // A finished fetch nobody removed yet: start another.
            _fetching.TryRemove(KeyValuePair.Create(blob.StorageKey, shared));
        }
        try
        {
            return await shared.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (shared.Value.IsCompleted)
            {
                _fetching.TryRemove(KeyValuePair.Create(blob.StorageKey, shared));
            }
        }
    }

    private async Task<BlobFetch> RunAsync(BlobRow blob, string source, Guid asset, string name)
    {
        await Task.Yield();
        using var timeout = new CancellationTokenSource(options?.Timeout ?? TimeSpan.FromSeconds(30));
        var temp = Path.Combine(media.ReadyStaging(), Guid.NewGuid().ToString("N") + ".fallthrough");
        try
        {
            string sha;
            await using (var remote = await client.OpenAssetAsync(source, asset, name, timeout.Token).ConfigureAwait(false))
            {
                if (remote is null)
                {
                    LogMissing(logger, blob.Sha256, source);
                    return BlobFetch.Missing;
                }
                await using var file = PrivateFiles.Create(temp);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                var head = new MemoryStream(MediaTypes.SniffLength);
                long size = 0;
                int read;
                while ((read = await remote.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > blob.Size)
                    {
                        LogMismatch(logger, blob.Sha256, source);
                        return BlobFetch.Mismatch;
                    }
                    hash.AppendData(buffer, 0, read);
                    head.Write(buffer, 0, (int)Math.Min(read, MediaTypes.SniffLength - head.Length));
                    await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                }
                sha = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (size != blob.Size || !MediaTypes.Agrees(blob.MediaType, head.ToArray()))
                {
                    // The feed says what the file is; the file is served by that, so its bytes must agree, as an upload's do.
                    LogMismatch(logger, blob.Sha256, source);
                    return BlobFetch.Mismatch;
                }
            }
            if (sha != blob.Sha256)
            {
                LogMismatch(logger, blob.Sha256, source);
                return BlobFetch.Mismatch;
            }
            if (images is not null && MediaTypes.IsRaster(blob.MediaType) && !await _gate.RunAsync(() => HasItsSize(images, blob, temp, timeout.Token), timeout.Token).ConfigureAwait(false))
            {
                LogMismatch(logger, blob.Sha256, source);
                return BlobFetch.Mismatch;
            }
            await using (var stream = File.OpenRead(temp))
            {
                await store.PutAsync(blob.StorageKey, stream, timeout.Token).ConfigureAwait(false);
            }
            LogFetched(logger, blob.Sha256, source);
            return BlobFetch.Fetched;
        }
        catch (SyncSourceRefusedException ex)
        {
            LogFailed(logger, blob.Sha256, source, ex);
            return BlobFetch.Refused;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // Unreachable, cut off or too slow: nothing is kept, and the asset isn't served this time.
            LogFailed(logger, blob.Sha256, source, ex);
            return BlobFetch.Unreachable;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Whether the image has the width and height the source gave for it, if it gave any: pages are laid out by them.</summary>
    private static bool HasItsSize(IImageProcessor images, BlobRow blob, string path, CancellationToken cancellationToken)
    {
        if (blob.Width is null && blob.Height is null)
        {
            return true;
        }
        try
        {
            ImageParts.Check(path, blob.MediaType, cancellationToken);
            var info = images.Probe(path);
            return info.Width == blob.Width && info.Height == blob.Height;
        }
        catch (InvalidImageException)
        {
            // A format this host may have no decoder for (HEIC) can't be checked, and is served as it is, never resized.
            return !MediaTypes.IsTransformable(blob.MediaType);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Fetched the blob {Sha256} from the sync source {Source}")]
    private static partial void LogFetched(ILogger logger, string sha256, string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sync source {Source} has no file for the blob {Sha256}")]
    private static partial void LogMissing(ILogger logger, string sha256, string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sync source {Source} answered other bytes than the blob {Sha256}: not kept")]
    private static partial void LogMismatch(ILogger logger, string sha256, string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fetching the blob {Sha256} from the sync source {Source} failed")]
    private static partial void LogFailed(ILogger logger, string sha256, string source, Exception exception);
}
