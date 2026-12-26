namespace Aronia.Media;

/// <summary>
/// Where blobs and derived images are kept (docs/spec/10-platform.md#media): the file system (built in), S3-compatible
/// stores and Azure Blob (packages). Keys are paths with forward slashes; content is immutable under a key, so a put of
/// a key that exists may be skipped.
/// </summary>
public interface IBlobStore
{
    /// <summary>Stores <paramref name="content"/> under <paramref name="key"/> (atomically: a reader never sees a partial file).</summary>
    Task PutAsync(string key, Stream content, CancellationToken cancellationToken);

    /// <summary>Opens a stored file for reading (seekable, for range requests), or null when it isn't there.</summary>
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken);

    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken);

    /// <summary>Removes a stored file; nothing happens when it isn't there.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>
/// Fetches a blob's bytes from where a sync recorded it came from (blob fall-through, docs/spec/11-dx-testing.md#environment-sync):
/// <see cref="BlobFetch.Fetched"/> when they are in the blob store afterwards.
/// </summary>
public interface IBlobFallthrough
{
    Task<BlobFetch> FetchAsync(Storage.BlobRow blob, CancellationToken cancellationToken);
}

/// <summary>How a fall-through fetch ended.</summary>
public enum BlobFetch
{
    /// <summary>The bytes are in the blob store now.</summary>
    Fetched,

    /// <summary>The blob names no source to fetch from (or this host has no blob store).</summary>
    NotRecorded,

    /// <summary>The database is restored from another environment: nothing is fetched until it is adopted.</summary>
    Restored,

    /// <summary>The source has no file for it (its asset gone or unpublished there).</summary>
    Missing,

    /// <summary>The source answered other bytes (another SHA-256, or more than the blob's size): not kept.</summary>
    Mismatch,

    /// <summary>The source couldn't be reached, cut the answer off or took longer than <c>Aronia:Sync:Timeout</c>.</summary>
    Unreachable,

    /// <summary>
    /// The file is restricted at the source (members-only, M20) and the source refused this host's token the signed URL for
    /// it: the source's <c>Token</c> can't read its change feed (<c>sync.changes</c>).
    /// </summary>
    Refused,
}

/// <summary>
/// Storage keys: blobs by their SHA-256 (<c>blobs/ab/cd/abcd….&lt;id&gt;</c>), transforms beside them by blob and parameters.
/// Each call makes a key nothing had before, and only the row that names a file says where it is: the jobs delete a file after
/// the transaction that removed its row, so a key used again could be deleted under the row that has it now. (Files stored
/// by earlier versions have keys without the id.)
/// </summary>
public static class BlobKeys
{
    public static string NewBlob(string sha256) => $"blobs/{sha256[..2]}/{sha256[2..4]}/{sha256}.{Guid.NewGuid():N}";

    public static string NewTransform(string sha256, string paramsHash, string extension) =>
        $"transforms/{sha256[..2]}/{sha256}/{paramsHash}.{Guid.NewGuid():N}.{extension}";
}

/// <summary>
/// The built-in blob store: files under a root folder (<c>UseFileSystemBlobs("./data/blobs")</c>). A missing root is made so
/// that only the user the host runs as may enter it, which keeps everything below it private; one that is there keeps its access.
/// <c>schema check</c> makes none and warns when the folder is missing and couldn't be made.
/// </summary>
public sealed class FileSystemBlobStore : IBlobStore, ILocalBlobStore
{
    private readonly string _root;
    private readonly bool _createdFolder;

    public FileSystemBlobStore(string root) : this(root, createFolder: true)
    {
    }

    /// <summary><paramref name="createFolder"/> false: <c>schema check</c>, which writes nothing and warns if the folder couldn't be made.</summary>
    internal FileSystemBlobStore(string root, bool createFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        _createdFolder = createFolder;
        if (createFolder)
        {
            PrivateFiles.CreateFolder(_root);
        }
    }

    public string Root => _root;

    /// <summary>What a check warns when the folder isn't there and this user couldn't make it; null when it is there or could be made.</summary>
    internal string? MissingFolderProblem => !_createdFolder && !Directory.Exists(_root) && !PrivateFiles.CouldCreateFolder(_root)
        ? $"The blob folder '{_root}' doesn't exist and can't be made here, so a host run by this user wouldn't start: create it and make it writable for this user, or configure another blob store."
        : null;

    public string LocalPath(string key) => PathOf(key);

    private string PathOf(string key)
    {
        if (key.Contains("..", StringComparison.Ordinal) || key.Contains('\\', StringComparison.Ordinal) || key.StartsWith('/'))
        {
            throw new ArgumentException($"'{key}' isn't a blob key.", nameof(key));
        }
        var path = Path.GetFullPath(Path.Combine(_root, key));
        return path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : throw new ArgumentException($"'{key}' leaves the blob store.", nameof(key));
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        if (File.Exists(path))
        {
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        // Unbuffered: what copies it reads into a large buffer of its own.
        return Task.FromResult<Stream?>(File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, useAsync: true) : null);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => Task.FromResult(File.Exists(PathOf(key)));

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        return Task.CompletedTask;
    }
}
