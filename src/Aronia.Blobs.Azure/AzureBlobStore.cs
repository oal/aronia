using Azure;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.Hosting;
using Aronia.Media;

namespace Aronia.Blobs.Azure;

/// <summary>
/// Where an Azure Blob Storage blob store keeps its files (<c>Aronia:Blobs:Azure</c>; docs/spec/10-platform.md#blob-stores):
/// a container in a storage account named by a connection string (Azurite, or an account key), or by its service URI
/// with the default Azure credential chain (managed identity, workload identity, environment variables, the Azure
/// CLI's sign-in). Nothing here is ever logged.
/// </summary>
public sealed class AzureBlobStoreOptions
{
    public const string Section = "Aronia:Blobs:Azure";

    /// <summary>The container (required): 3–63 lower-case letters, digits and hyphens.</summary>
    public string? Container { get; set; }

    /// <summary>A storage connection string (Azurite's development one, or an account key). Leave it out to use <see cref="ServiceUri"/>.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>The account's blob endpoint (<c>https://account.blob.core.windows.net</c>), signed in with <c>DefaultAzureCredential</c>.</summary>
    public Uri? ServiceUri { get; set; }

    /// <summary>A name prefix inside the container (<c>aronia/</c>). Default: none.</summary>
    public string? Prefix { get; set; }

    /// <summary>Creates the container on first use when it doesn't exist (local stores and tests). Default: false.</summary>
    public bool CreateContainer { get; set; }

    /// <summary>The block size of uploads in blocks (default 8 MiB); smaller files go up in one request.</summary>
    public long BlockSize { get; set; } = 8L * 1024 * 1024;
}

/// <summary>
/// The Azure Blob Storage blob store (docs/spec/10-platform.md#blob-stores). A put streams the file as a block blob (staged
/// blocks committed at the end, so a reader never sees a partial blob) under an if-none-match condition, so a key that
/// exists keeps its content. Reads are the SDK's seekable streams, which fetch blocks as they are read.
/// </summary>
public sealed class AzureBlobStore : IBlobStore, IDisposable
{
    private readonly BlobContainerClient _container;
    private readonly string _prefix;
    private readonly long _blockSize;
    private readonly SemaphoreSlim _containerGate = new(1, 1);
    private bool _containerReady;

    public AzureBlobStore(AzureBlobStoreOptions options) : this(CreateClient(options), options)
    {
    }

    /// <summary>A store over a container client the host made itself.</summary>
    public AzureBlobStore(BlobContainerClient container, AzureBlobStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(options);
        _container = container;
        _prefix = options.Prefix is { Length: > 0 } prefix ? prefix.Trim('/') + "/" : "";
        _blockSize = Math.Max(1024 * 1024, options.BlockSize);
        _containerReady = !options.CreateContainer;
    }

    private static BlobContainerClient CreateClient(AzureBlobStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var container = options.Container is { Length: > 0 } name ? name : throw new InvalidOperationException($"Aronia: the Azure blob store needs a container ({AzureBlobStoreOptions.Section}:Container).");
        if (options.ConnectionString is { Length: > 0 } connectionString)
        {
            return new BlobContainerClient(connectionString, container);
        }
        if (options.ServiceUri is { } serviceUri)
        {
            return new BlobServiceClient(serviceUri, new DefaultAzureCredential()).GetBlobContainerClient(container);
        }
        throw new InvalidOperationException($"Aronia: the Azure blob store needs a ConnectionString or a ServiceUri ({AzureBlobStoreOptions.Section}).");
    }

    private BlobClient BlobOf(string key)
    {
        if (string.IsNullOrEmpty(key) || key.StartsWith('/') || key.Contains("..", StringComparison.Ordinal) || key.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{key}' isn't a blob key.", nameof(key));
        }
        return _container.GetBlobClient(_prefix + key);
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var blob = BlobOf(key);
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);
        if ((await blob.ExistsAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            return;
        }
        try
        {
            await blob.UploadAsync(content, new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/octet-stream" },
                TransferOptions = new StorageTransferOptions { InitialTransferSize = _blockSize, MaximumTransferSize = _blockSize, MaximumConcurrency = 1 },
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            // The key exists (content is immutable under a key), or another writer committed it first.
        }
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return await BlobOf(key).OpenReadAsync(new BlobOpenReadOptions(allowModifications: false) { BufferSize = (int)Math.Min(_blockSize, 4 * 1024 * 1024) }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return (await BlobOf(key).ExistsAsync(cancellationToken).ConfigureAwait(false)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // The container doesn't exist yet.
            return false;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await BlobOf(key).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // No container, so nothing to delete.
        }
    }

    private async Task EnsureContainerAsync(CancellationToken cancellationToken)
    {
        if (_containerReady)
        {
            return;
        }
        await _containerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_containerReady)
            {
                await _container.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                _containerReady = true;
            }
        }
        finally
        {
            _containerGate.Release();
        }
    }

    public void Dispose() => _containerGate.Dispose();
}

public static class AzureBlobsBuilderExtensions
{
    /// <summary>
    /// Keeps blobs in Azure Blob Storage (docs/spec/10-platform.md#blob-stores): <c>Aronia:Blobs:Azure</c> from
    /// configuration, then <paramref name="configure"/>.
    /// </summary>
    public static AroniaBuilder UseAzureBlobs(this AroniaBuilder builder, Action<AzureBlobStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.AddOptions<AzureBlobStoreOptions>().BindConfiguration(AzureBlobStoreOptions.Section);
        if (configure is not null)
        {
            options.Configure(configure);
        }
        builder.Services.AddSingleton<IBlobStore>(sp => new AzureBlobStore(sp.GetRequiredService<IOptions<AzureBlobStoreOptions>>().Value));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, AzureConnections>());
        return builder;
    }
}

/// <summary>A storage account whose connection string gives an http endpoint (the SDK refuses a <c>ServiceUri</c> that is one).</summary>
internal sealed class AzureConnections(IOptions<AzureBlobStoreOptions> options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find()
    {
        if (options.Value.ConnectionString is not { Length: > 0 } connectionString)
        {
            return [];
        }
        try
        {
            return UnencryptedConnection.OfUrl($"{AzureBlobStoreOptions.Section}:ConnectionString", new BlobServiceClient(connectionString).Uri.AbsoluteUri, siteOnly: true);
        }
        catch (FormatException)
        {
            // The store says what is wrong with it.
            return [];
        }
    }
}
