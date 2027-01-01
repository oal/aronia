using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Storage;
using Aronia.Sync;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aronia.IntegrationTests;

/// <summary>A sync source says how wide and high an image is, and pages are laid out by that: a file of another size isn't kept.</summary>
public sealed class SyncImageSizeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aronia-sync-size-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Source(byte[] file) : ISyncSourceClient
    {
        public ValueTask<SyncChanges> GetChangesAsync(string source, string? since, int limit, bool scrub, CancellationToken cancellationToken, IReadOnlyList<Guid>? entries = null) =>
            throw new NotSupportedException();

        public ValueTask<Stream?> OpenAssetAsync(string source, Guid asset, string name, CancellationToken cancellationToken) => new(new MemoryStream(file));
    }

    [Theory]
    [InlineData(320, 200, BlobFetch.Fetched)]
    [InlineData(null, null, BlobFetch.Fetched)]
    [InlineData(3200, 200, BlobFetch.Mismatch)]
    [InlineData(320, 20, BlobFetch.Mismatch)]
    [InlineData(200, 320, BlobFetch.Mismatch)]
    [InlineData(320, null, BlobFetch.Mismatch)]
    public async Task An_image_of_another_size_than_its_source_says_is_not_kept(int? width, int? height, BlobFetch expected)
    {
        var bytes = MediaTests.Jpeg(320, 200);
        var media = new MediaOptions { StagingDirectory = Path.Combine(_root, "staging") };
        var store = new FileSystemBlobStore(Path.Combine(_root, "blobs"));
        var fallthrough = new SyncBlobFallthrough(new Source(bytes), store, media, NullLogger<SyncBlobFallthrough>.Instance, images: new NetVipsImageProcessor(media));
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var blob = new BlobRow(sha, bytes.Length, "image/jpeg", BlobKeys.NewBlob(sha), width, height, null,
            new JsonObject { ["fallthrough"] = new JsonObject { ["source"] = "prod", ["asset"] = Guid.NewGuid().ToString(), ["name"] = "lake.jpg" } }, DateTimeOffset.UnixEpoch, null);

        Assert.Equal(expected, await fallthrough.FetchAsync(blob, TestContext.Current.CancellationToken));
        Assert.Equal(expected == BlobFetch.Fetched, await store.ExistsAsync(blob.StorageKey, TestContext.Current.CancellationToken));
    }
}
