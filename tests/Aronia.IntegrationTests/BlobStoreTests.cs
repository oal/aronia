using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Aronia.Blobs.Azure;
using Aronia.Blobs.S3;
using Aronia.Hosting;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

[assembly: AssemblyFixture(typeof(Aronia.IntegrationTests.BlobEmulators))]

namespace Aronia.IntegrationTests;

/// <summary>
/// MinIO (S3) and Azurite (Azure Blob) in containers, started once on first use and removed when the run ends. The
/// images can be overridden (<c>ARONIA_TEST_MINIO_IMAGE</c>, <c>ARONIA_TEST_AZURITE_IMAGE</c>): MinIO no longer
/// publishes images itself, so the default is a build of its last community release.
/// </summary>
public sealed class BlobEmulators : IAsyncDisposable
{
    public const string MinioUser = "aronia";
    public const string MinioPassword = "aronia-secret-key";
    private const string AzuriteKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static IContainer? _minio;
    private static IContainer? _azurite;

    public static async Task<string> MinioUrlAsync()
    {
        var container = await StartAsync(() => _minio, c => _minio = c, () => new ContainerBuilder(
                Environment.GetEnvironmentVariable("ARONIA_TEST_MINIO_IMAGE") ?? "docker.io/coollabsio/minio:RELEASE.2025-10-15T17-29-55Z")
            .WithEnvironment("MINIO_ROOT_USER", MinioUser)
            .WithEnvironment("MINIO_ROOT_PASSWORD", MinioPassword)
            .WithCommand("server", "/data")
            .WithPortBinding(9000, true)
            .WithCreateParameterModifier(ContainerRuntime.KeepLog)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9000).ForPath("/minio/health/ready")))
            .Build()).ConfigureAwait(false);
        return $"http://{container.Hostname}:{container.GetMappedPublicPort(9000)}";
    }

    public static async Task<string> AzuriteConnectionStringAsync()
    {
        var container = await StartAsync(() => _azurite, c => _azurite = c, () => new ContainerBuilder(
                Environment.GetEnvironmentVariable("ARONIA_TEST_AZURITE_IMAGE") ?? "mcr.microsoft.com/azure-storage/azurite:3.38.0")
            .WithCommand("azurite-blob", "--blobHost", "0.0.0.0", "--skipApiVersionCheck", "--loose")
            .WithPortBinding(10000, true)
            .WithCreateParameterModifier(ContainerRuntime.KeepLog)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Blob service (is )?successfully listen"))
            .Build()).ConfigureAwait(false);
        return $"DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey={AzuriteKey};" +
               $"BlobEndpoint=http://{container.Hostname}:{container.GetMappedPublicPort(10000)}/devstoreaccount1;";
    }

    private static async Task<IContainer> StartAsync(Func<IContainer?> get, Action<IContainer> set, Func<IContainer> create)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (get() is { } running)
            {
                return running;
            }
            ContainerRuntime.Configure();
            var container = create();
            await ContainerRuntime.StartAsync(container).ConfigureAwait(false);
            set(container);
            return container;
        }
        finally
        {
            Gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in new[] { _minio, _azurite })
        {
            if (container is not null)
            {
                await container.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>A bucket or container name of its own for each test (3–63 lower-case letters, digits and hyphens).</summary>
    public static string NewName() => "aronia-" + Guid.NewGuid().ToString("N")[..20];

    public static S3BlobStoreOptions S3Options(string url) => new()
    {
        Bucket = NewName(), ServiceUrl = url, AccessKey = MinioUser, SecretKey = MinioPassword, CreateBucket = true, PartSize = 5L * 1024 * 1024,
    };

    public static AzureBlobStoreOptions AzureOptions(string connectionString) => new()
    {
        Container = NewName(), ConnectionString = connectionString, CreateContainer = true, BlockSize = 1024 * 1024,
    };
}

/// <summary>
/// What every blob store does (docs/spec/10-platform.md#media), run against each of them: whole files put and read
/// back, puts of an existing key skipped, seekable reads for range requests, streamed large files, missing keys, deletes.
/// </summary>
public abstract class BlobStoreContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<IBlobStore> CreateAsync();

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    private static string Key(byte[] content) => BlobKeys.NewBlob(Convert.ToHexStringLower(SHA256.HashData(content)));

    [Fact]
    public async Task A_put_file_reads_back_whole_and_seekable()
    {
        var store = await CreateAsync();
        var content = Bytes(300_000, 1);
        var key = Key(content);
        Assert.False(await store.ExistsAsync(key, Ct));
        await store.PutAsync(key, new MemoryStream(content), Ct);
        Assert.True(await store.ExistsAsync(key, Ct));

        await using var read = await store.OpenReadAsync(key, Ct);
        Assert.NotNull(read);
        Assert.True(read.CanSeek);
        Assert.Equal(content.Length, read.Length);
        Assert.Equal(content, await ReadAllAsync(read));

        // A range, as a range request reads it: seek, then read a slice.
        read.Seek(123_456, SeekOrigin.Begin);
        var slice = new byte[1000];
        var filled = 0;
        while (filled < slice.Length && await read.ReadAsync(slice.AsMemory(filled), Ct) is var n and > 0)
        {
            filled += n;
        }
        Assert.Equal(content.AsSpan(123_456, 1000).ToArray(), slice);
        read.Seek(-10, SeekOrigin.End);
        Assert.Equal(content[^10..], await ReadAllAsync(read));
    }

    [Fact]
    public async Task A_put_of_an_existing_key_keeps_the_first_content()
    {
        var store = await CreateAsync();
        var content = Bytes(1000, 2);
        var key = Key(content);
        await store.PutAsync(key, new MemoryStream(content), Ct);
        await store.PutAsync(key, new MemoryStream(Bytes(500, 3)), Ct);
        await using var read = await store.OpenReadAsync(key, Ct);
        Assert.Equal(content, await ReadAllAsync(read!));

        // Concurrent puts of one key (two uploads of the same bytes) both succeed and leave it whole.
        var other = Bytes(200_000, 4);
        var otherKey = Key(other);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.PutAsync(otherKey, new MemoryStream(other), Ct)));
        await using var whole = await store.OpenReadAsync(otherKey, Ct);
        Assert.Equal(other, await ReadAllAsync(whole!));
    }

    [Fact]
    public async Task A_missing_key_reads_as_null_and_deletes_are_idempotent()
    {
        var store = await CreateAsync();
        var key = BlobKeys.NewBlob(new string('a', 64));
        Assert.Null(await store.OpenReadAsync(key, Ct));
        Assert.False(await store.ExistsAsync(key, Ct));
        await store.DeleteAsync(key, Ct);

        var content = Bytes(10, 5);
        var stored = BlobKeys.NewTransform(Convert.ToHexStringLower(SHA256.HashData(content)), new string('b', 64), "webp");
        await store.PutAsync(stored, new MemoryStream(content), Ct);
        await store.DeleteAsync(stored, Ct);
        Assert.False(await store.ExistsAsync(stored, Ct));
        Assert.Null(await store.OpenReadAsync(stored, Ct));
        await store.DeleteAsync(stored, Ct);

        // An empty file is a file.
        var empty = BlobKeys.NewBlob(Convert.ToHexStringLower(SHA256.HashData([])));
        await store.PutAsync(empty, new MemoryStream(), Ct);
        await using var read = await store.OpenReadAsync(empty, Ct);
        Assert.Equal(0, read!.Length);
        Assert.Empty(await ReadAllAsync(read));
    }

    [Fact]
    public async Task A_large_file_streams_in_from_disk_and_out_in_ranges()
    {
        var store = await CreateAsync();
        var path = Path.Combine(Path.GetTempPath(), "aronia-blob-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 12 MiB: several parts or blocks in the stores that split uploads.
            var content = Bytes(12 * 1024 * 1024 + 17, 6);
            await File.WriteAllBytesAsync(path, content, Ct);
            var key = Key(content);
            await using (var file = File.OpenRead(path))
            {
                await store.PutAsync(key, file, Ct);
            }
            await using var read = await store.OpenReadAsync(key, Ct);
            Assert.Equal(content.Length, read!.Length);
            Assert.Equal(SHA256.HashData(content), await SHA256.HashDataAsync(read, Ct));
            read.Position = 9 * 1024 * 1024 - 3;
            var slice = new byte[64];
            var filled = 0;
            while (filled < slice.Length && await read.ReadAsync(slice.AsMemory(filled), Ct) is var n and > 0)
            {
                filled += n;
            }
            Assert.Equal(content.AsSpan(9 * 1024 * 1024 - 3, 64).ToArray(), slice);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public sealed class FileSystemBlobStoreTests : BlobStoreContract, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aronia-fs-store-" + Guid.NewGuid().ToString("N"));

    protected override Task<IBlobStore> CreateAsync() => Task.FromResult<IBlobStore>(new FileSystemBlobStore(_root));

    /// <summary>What copies a file brings a buffer, so the store's stream keeps none (80 KB for each image served, it was).</summary>
    [Fact]
    public async Task A_stored_file_is_read_without_a_buffer_of_the_streams_own()
    {
        var store = await CreateAsync();
        await store.PutAsync("blobs/file", new MemoryStream(new byte[100_000]), Ct);
        var buffer = new byte[1000];
        var before = GC.GetAllocatedBytesForCurrentThread();
        await using var read = await store.OpenReadAsync("blobs/file", Ct);
#pragma warning disable CA1849 // On this thread, whose allocations are counted.
        read!.ReadExactly(buffer);
#pragma warning restore CA1849
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 40_000);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

public sealed class S3BlobStoreTests : BlobStoreContract
{
    protected override async Task<IBlobStore> CreateAsync() => new S3BlobStore(BlobEmulators.S3Options(await BlobEmulators.MinioUrlAsync()));

    [Fact]
    public async Task A_bucket_that_does_not_exist_is_an_error_unless_the_store_creates_it()
    {
        var options = BlobEmulators.S3Options(await BlobEmulators.MinioUrlAsync());
        options.CreateBucket = false;
        using var store = new S3BlobStore(options);
        await Assert.ThrowsAnyAsync<Amazon.S3.AmazonS3Exception>(() => store.PutAsync(BlobKeys.NewBlob(new string('c', 64)), new MemoryStream([1, 2, 3]), Ct));
        Assert.Throws<InvalidOperationException>(() => new S3BlobStore(new S3BlobStoreOptions { ServiceUrl = "http://localhost:1" }));
    }

    [Fact]
    public async Task A_put_is_conditional_so_it_never_replaces_another_writers_object()
    {
        var url = await BlobEmulators.MinioUrlAsync();
        var options = BlobEmulators.S3Options(url);
        var key = BlobKeys.NewBlob(new string('e', 64));
        var original = new byte[] { 1, 2, 3 };
        using var setup = new S3BlobStore(options);
        await setup.PutAsync(key, new MemoryStream(original), Ct);

        // The check before the upload misses the object (another writer committed it meanwhile), so the upload's own
        // condition has to keep the first content.
        var handler = new ConditionalPutHandler { InnerHandler = new SocketsHttpHandler() };
        var config = new Amazon.S3.AmazonS3Config
        {
            ServiceURL = url,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            HttpClientFactory = new RecordingHttpClientFactory(handler),
        };
        using var client = new Amazon.S3.AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials(BlobEmulators.MinioUser, BlobEmulators.MinioPassword), config);
        using var store = new S3BlobStore(client, new S3BlobStoreOptions
        {
            Bucket = options.Bucket, ServiceUrl = url, AccessKey = BlobEmulators.MinioUser, SecretKey = BlobEmulators.MinioPassword, PartSize = options.PartSize,
        });
        await store.PutAsync(key, new MemoryStream([4, 5, 6]), Ct);

        Assert.Equal(["*"], handler.PutIfNoneMatch);
        await using var read = await setup.OpenReadAsync(key, Ct);
        using var copy = new MemoryStream();
        await read!.CopyToAsync(copy, Ct);
        Assert.Equal(original, copy.ToArray());
    }

    [Fact]
    public async Task A_conflict_that_did_not_store_the_object_is_an_error()
    {
        var handler = new ConflictWithoutObjectHandler();
        var config = new Amazon.S3.AmazonS3Config
        {
            ServiceURL = "http://s3.example.com",
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            HttpClientFactory = new RecordingHttpClientFactory(handler),
        };
        using var client = new Amazon.S3.AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials("key", "secret"), config);
        using var store = new S3BlobStore(client, new S3BlobStoreOptions
        {
            Bucket = "bucket", ServiceUrl = "http://s3.example.com", AccessKey = "key", SecretKey = "secret",
        });
        var refused = await Assert.ThrowsAsync<Amazon.S3.AmazonS3Exception>(() => store.PutAsync(BlobKeys.NewBlob(new string('f', 64)), new MemoryStream([1, 2, 3]), Ct));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(2, handler.Heads);
        Assert.Equal(1, handler.Puts);
    }

    private sealed class ConflictWithoutObjectHandler : HttpMessageHandler
    {
        public int Heads { get; private set; }
        public int Puts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
            {
                Heads++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            }
            if (request.Method == HttpMethod.Put)
            {
                Puts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict) { RequestMessage = request, Content = new StringContent("") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }

    private sealed class RecordingHttpClientFactory(HttpMessageHandler handler) : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(Amazon.Runtime.IClientConfig clientConfig) => new(handler, disposeHandler: false);
    }

    private sealed class ConditionalPutHandler : DelegatingHandler
    {
        public List<string?> PutIfNoneMatch { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            }
            if (request.Method == HttpMethod.Put)
            {
                PutIfNoneMatch.Add(request.Headers.TryGetValues("If-None-Match", out var values) ? string.Join(",", values) : null);
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task A_prefix_keeps_the_stores_files_under_it()
    {
        var url = await BlobEmulators.MinioUrlAsync();
        var options = BlobEmulators.S3Options(url);
        options.Prefix = "/site-a/";
        using var store = new S3BlobStore(options);
        var key = BlobKeys.NewBlob(new string('d', 64));
        await store.PutAsync(key, new MemoryStream([1, 2, 3]), Ct);
        using var client = new Amazon.S3.AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials(BlobEmulators.MinioUser, BlobEmulators.MinioPassword),
            new Amazon.S3.AmazonS3Config { ServiceURL = url, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        var listed = await client.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request { BucketName = options.Bucket }, Ct);
        Assert.Equal(["site-a/" + key], listed.S3Objects.Select(o => o.Key));
    }
}

public sealed class AzureBlobStoreTests : BlobStoreContract
{
    protected override async Task<IBlobStore> CreateAsync() => new AzureBlobStore(BlobEmulators.AzureOptions(await BlobEmulators.AzuriteConnectionStringAsync()));

    [Fact]
    public async Task A_store_needs_a_container_and_a_way_to_sign_in()
    {
        var connectionString = await BlobEmulators.AzuriteConnectionStringAsync();
        Assert.Throws<InvalidOperationException>(() => new AzureBlobStore(new AzureBlobStoreOptions { ConnectionString = connectionString }));
        Assert.Throws<InvalidOperationException>(() => new AzureBlobStore(new AzureBlobStoreOptions { Container = "aronia" }));
    }
}

/// <summary>A host on each cloud store: an upload goes in, a transform renders from it and is cached there, and both are served.</summary>
public sealed class CloudBlobStoreHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Stores => ["s3", "azure"];

    private static async Task<Action<AroniaBuilder>> StoreAsync(string kind)
    {
        if (kind == "s3")
        {
            var options = BlobEmulators.S3Options(await BlobEmulators.MinioUrlAsync());
            // As a host configures it: Aronia:Blobs:S3 in appsettings, or the callback.
            return cms => cms.UseS3Blobs(o =>
            {
                o.Bucket = options.Bucket;
                o.ServiceUrl = options.ServiceUrl;
                o.AccessKey = options.AccessKey;
                o.SecretKey = options.SecretKey;
                o.CreateBucket = true;
            });
        }
        var azure = BlobEmulators.AzureOptions(await BlobEmulators.AzuriteConnectionStringAsync());
        return cms => cms.UseAzureBlobs(o =>
        {
            o.Container = azure.Container;
            o.ConnectionString = azure.ConnectionString;
            o.CreateContainer = true;
        });
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task An_upload_is_transformed_and_served_from_the_store(string kind)
    {
        var store = await StoreAsync(kind);
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().UseNetVips();
            store(cms);
        });
        var jpeg = MediaTests.Jpeg(1200, 800);
        var upload = (await MediaTests.UploadAsync(host, jpeg, "Lake view.jpg")).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        Assert.Equal(1200, (int)upload["blob"]!["width"]!);
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake at dawn" },
        });
        var blobs = host.Services.GetRequiredService<IBlobStore>();
        Assert.True(await blobs.ExistsAsync((await Database.ScalarTextAsync(host, "SELECT storage_key FROM aronia.blobs WHERE sha256 = $1", sha))!, Ct));

        // The original, whole and as a range.
        using (var original = await host.Query.GetAsync($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.Equal(jpeg, await original.Content.ReadAsByteArrayAsync(Ct));
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}"))
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 199);
            using var range = await host.Query.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
            Assert.Equal(jpeg.AsSpan(100, 100).ToArray(), await range.Content.ReadAsByteArrayAsync(Ct));
        }

        // The signed upload link serves the ranged read from the same store, with no bearer token.
        var link = (await host.Authoring.GetJson($"uploads/{sha}/link")).Expect(HttpStatusCode.OK).Json;
        using (var request = new HttpRequestMessage(HttpMethod.Get, (string)link["url"]!))
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 199);
            using var range = await host.Query.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
            Assert.Equal(jpeg.AsSpan(100, 100).ToArray(), await range.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal($"bytes 100-199/{jpeg.Length}", range.Content.Headers.ContentRange!.ToString());
        }

        // A transform renders from the store (copied out to a staging file), is cached in it, and the second request hits the cache.
        var url = $"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}&w=640&fmt=webp";
        using (var rendered = await host.Query.GetAsync(url, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, rendered.StatusCode);
            using var image = Image.NewFromBuffer(await rendered.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal(640, image.Width);
            Assert.Equal("webpload_buffer", (string)image.Get("vips-loader"));
        }
        var cached = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE blob_sha256 = $1", sha);
        Assert.Equal(1, cached);
        using (var again = await host.Query.GetAsync(url, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            Assert.True((await again.Content.ReadAsByteArrayAsync(Ct)).Length > 0);
        }
    }
}
