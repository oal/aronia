using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.Hosting;
using Aronia.Media;

namespace Aronia.Blobs.S3;

/// <summary>
/// Where an S3-compatible blob store keeps its files (<c>Aronia:Blobs:S3</c>; docs/spec/10-platform.md#media).
/// Credentials come from the AWS SDK's default chain (environment variables, the shared profile, the container's or
/// instance's role) unless <see cref="AccessKey"/> and <see cref="SecretKey"/> are given, which is meant for local
/// S3-compatible stores such as MinIO. Nothing here is ever logged.
/// </summary>
public sealed class S3BlobStoreOptions
{
    public const string Section = "Aronia:Blobs:S3";

    /// <summary>The bucket (required).</summary>
    public string? Bucket { get; set; }

    /// <summary>A key prefix inside the bucket (<c>aronia/</c>), so one bucket can hold several things. Default: none.</summary>
    public string? Prefix { get; set; }

    /// <summary>The AWS region (<c>eu-north-1</c>); with <see cref="ServiceUrl"/>, the region requests are signed for (default <c>us-east-1</c>).</summary>
    public string? Region { get; set; }

    /// <summary>An S3-compatible store's endpoint (<c>http://localhost:9000</c> for MinIO). Default: AWS's own endpoint for the region.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>Path-style URLs (<c>{endpoint}/{bucket}/{key}</c>), which MinIO and most S3-compatible stores need. Default: true with a <see cref="ServiceUrl"/>.</summary>
    public bool? ForcePathStyle { get; set; }

    /// <summary>An access key, for stores outside the SDK's default chain (local MinIO). Leave it out on AWS.</summary>
    public string? AccessKey { get; set; }

    public string? SecretKey { get; set; }

    /// <summary>Creates the bucket on first use when it doesn't exist (local stores and tests). Default: false.</summary>
    public bool CreateBucket { get; set; }

    /// <summary>The part size of multipart uploads (default 16 MiB); smaller files go up in one request.</summary>
    public long PartSize { get; set; } = 16L * 1024 * 1024;
}

/// <summary>
/// The S3-compatible blob store (docs/spec/10-platform.md#media). Keys are the blob store's keys under
/// <see cref="S3BlobStoreOptions.Prefix"/>. A put streams the file (a multipart upload above the part size; an object
/// becomes visible only once complete, so a reader never sees a partial file) and is skipped when the key exists
/// (content is immutable under a key); the upload itself is conditional, so another writer's object is never replaced.
/// Reads are seekable streams that fetch byte ranges as they are read, so a range request reads only its range and
/// nothing is buffered whole.
/// </summary>
public sealed class S3BlobStore : IBlobStore, IDisposable
{
    private readonly IAmazonS3 _s3;
    private readonly bool _ownsClient;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly long _partSize;
    private readonly bool _createBucket;
    private readonly SemaphoreSlim _bucketGate = new(1, 1);
    private bool _bucketReady;

    public S3BlobStore(S3BlobStoreOptions options) : this(CreateClient(options), options, ownsClient: true)
    {
    }

    /// <summary>A store over a client the host made itself (its own credentials or configuration).</summary>
    public S3BlobStore(IAmazonS3 client, S3BlobStoreOptions options) : this(client, options, ownsClient: false)
    {
    }

    private S3BlobStore(IAmazonS3 client, S3BlobStoreOptions options, bool ownsClient)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        _s3 = client;
        _ownsClient = ownsClient;
        _bucket = options.Bucket is { Length: > 0 } bucket ? bucket : throw new InvalidOperationException($"Aronia: the S3 blob store needs a bucket ({S3BlobStoreOptions.Section}:Bucket).");
        _prefix = options.Prefix is { Length: > 0 } prefix ? prefix.Trim('/') + "/" : "";
        _partSize = Math.Max(5L * 1024 * 1024, options.PartSize);
        _createBucket = options.CreateBucket;
        _bucketReady = !options.CreateBucket;
    }

    private static AmazonS3Client CreateClient(S3BlobStoreOptions options)
    {
        var config = new AmazonS3Config();
        if (options.ServiceUrl is { Length: > 0 } serviceUrl)
        {
            config.ServiceURL = serviceUrl;
            config.ForcePathStyle = options.ForcePathStyle ?? true;
            config.AuthenticationRegion = options.Region ?? "us-east-1";
            // S3-compatible stores don't all take the SDK's default trailing checksums; send them only where S3 requires one.
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        else
        {
            if (options.Region is { Length: > 0 } region)
            {
                config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
            }
            config.ForcePathStyle = options.ForcePathStyle ?? false;
        }
        return options.AccessKey is { Length: > 0 } accessKey && options.SecretKey is { Length: > 0 } secretKey
            ? new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), config)
            : new AmazonS3Client(config);
    }

    private string KeyOf(string key)
    {
        if (string.IsNullOrEmpty(key) || key.StartsWith('/') || key.Contains("..", StringComparison.Ordinal) || key.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{key}' isn't a blob key.", nameof(key));
        }
        return _prefix + key;
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var objectKey = KeyOf(key);
        await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);
        if (await ExistsAsync(key, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        using var transfer = new TransferUtility(_s3, new TransferUtilityConfig { MinSizeBeforePartUpload = _partSize });
        try
        {
            await transfer.UploadAsync(new TransferUtilityUploadRequest
            {
                BucketName = _bucket,
                Key = objectKey,
                InputStream = content,
                AutoCloseStream = false,
                AutoResetStreamPosition = false,
                PartSize = _partSize,
                ContentType = "application/octet-stream",
                IfNoneMatch = "*",
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            // The key exists (content is immutable under a key), or another writer committed it first.
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // A store that answers 409 for something else must not look like a stored blob: only an object that is
            // there counts.
            if (await HeadAsync(objectKey, cancellationToken).ConfigureAwait(false) is null)
            {
                throw;
            }
        }
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var objectKey = KeyOf(key);
        var metadata = await HeadAsync(objectKey, cancellationToken).ConfigureAwait(false);
        return metadata is null ? null : new S3RangeStream(_s3, _bucket, objectKey, metadata.ContentLength, metadata.ETag);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) =>
        await HeadAsync(KeyOf(key), cancellationToken).ConfigureAwait(false) is not null;

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = KeyOf(key) }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Nothing to delete (S3 answers 204 for a missing key; some compatible stores 404).
        }
    }

    private async Task<GetObjectMetadataResponse?> HeadAsync(string objectKey, CancellationToken cancellationToken)
    {
        try
        {
            return await _s3.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = objectKey }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task EnsureBucketAsync(CancellationToken cancellationToken)
    {
        if (_bucketReady)
        {
            return;
        }
        await _bucketGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_bucketReady || !_createBucket)
            {
                return;
            }
            try
            {
                await _s3.PutBucketAsync(new PutBucketRequest { BucketName = _bucket }, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
            {
                // Made already (by another replica, or before).
            }
            _bucketReady = true;
        }
        finally
        {
            _bucketGate.Release();
        }
    }

    public void Dispose()
    {
        _bucketGate.Dispose();
        if (_ownsClient)
        {
            _s3.Dispose();
        }
    }
}

/// <summary>
/// A seekable, read-only stream over an object: it reads a window of bytes at a time with ranged GETs (pinned to the
/// object's ETag), starting wherever the stream was positioned, so a range request fetches only what it serves.
/// </summary>
internal sealed class S3RangeStream(IAmazonS3 s3, string bucket, string key, long length, string? etag) : Stream
{
    private const long Window = 8L * 1024 * 1024;

    private GetObjectResponse? _response;
    private Stream? _body;
    private long _bodyEnd;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        ArgumentOutOfRangeException.ThrowIfNegative(target, nameof(offset));
        if (target != _position)
        {
            CloseBody();
            _position = target;
        }
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (buffer.Length == 0 || _position >= length)
            {
                return 0;
            }
            if (_body is null)
            {
                var end = Math.Min(length, _position + Window) - 1;
                _response = await s3.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = bucket,
                    Key = key,
                    ByteRange = new ByteRange(_position, end),
                    EtagToMatch = etag,
                }, cancellationToken).ConfigureAwait(false);
                _body = _response.ResponseStream;
                _bodyEnd = end + 1;
            }
            var wanted = (int)Math.Min(buffer.Length, _bodyEnd - _position);
            var read = await _body.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                // The window is done (or the response ended early): the next read opens the next window.
                if (_position < _bodyEnd)
                {
                    throw new IOException($"The blob store's response for {key} ended at byte {_position} of {length}.");
                }
                CloseBody();
                continue;
            }
            _position += read;
            if (_position >= _bodyEnd)
            {
                CloseBody();
            }
            return read;
        }
    }

    private void CloseBody()
    {
        _body?.Dispose();
        _response?.Dispose();
        _body = null;
        _response = null;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CloseBody();
        }
        base.Dispose(disposing);
    }
}

public static class S3BlobsBuilderExtensions
{
    /// <summary>
    /// Keeps blobs in an S3-compatible store (docs/spec/10-platform.md#media): <c>Aronia:Blobs:S3</c> from
    /// configuration, then <paramref name="configure"/>.
    /// </summary>
    public static AroniaBuilder UseS3Blobs(this AroniaBuilder builder, Action<S3BlobStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.AddOptions<S3BlobStoreOptions>().BindConfiguration(S3BlobStoreOptions.Section);
        if (configure is not null)
        {
            options.Configure(configure);
        }
        builder.Services.AddSingleton<IBlobStore>(sp => new S3BlobStore(sp.GetRequiredService<IOptions<S3BlobStoreOptions>>().Value));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, S3Connections>());
        return builder;
    }
}

/// <summary>An S3-compatible store reached over http.</summary>
internal sealed class S3Connections(IOptions<S3BlobStoreOptions> options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() => UnencryptedConnection.OfUrl($"{S3BlobStoreOptions.Section}:ServiceUrl", options.Value.ServiceUrl, siteOnly: true);
}
