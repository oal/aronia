namespace Aronia.Cli.Host;

/// <summary>
/// Streams a file response: to a stream the caller gives, or to a file written beside its path and renamed over it
/// only when it is whole, so a failure leaves what was there as it was.
/// </summary>
internal static class FileTransfer
{
    /// <summary>
    /// Copies the response's body to <paramref name="destination"/>, returning the bytes copied. A body that stops
    /// coming (nothing for <see cref="CliContext.DownloadIdleTimeout"/>, or a connection that ends) is an
    /// <c>unavailable</c>/<c>unreachable</c> problem that names <paramref name="what"/>. <paramref name="onFirstWrite"/>
    /// runs once, after the first bytes reach the destination.
    /// </summary>
    public static async Task<long> CopyAsync(CliContext context, Uri baseUrl, HttpResponseMessage response, Stream destination, string what, CancellationToken cancellationToken,
        Action? onFirstWrite = null)
    {
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var buffer = new byte[81920];
        long total = 0;
        var wrote = false;
        while (true)
        {
            idle.CancelAfter(context.DownloadIdleTimeout);
            int read;
            try
            {
                read = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw HostClient.Unreachable(baseUrl, $"{what} stopped coming before its end");
            }
            if (read == 0)
            {
                return total;
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total += read;
            if (!wrote)
            {
                wrote = true;
                onFirstWrite?.Invoke();
            }
        }
    }

    /// <summary>
    /// Saves a file response to <paramref name="path"/>: makes its folder, streams into a <c>.part</c> file beside it
    /// and renames that over the path once whole. Returns the bytes saved.
    /// </summary>
    public static async Task<long> SaveAsync(CliContext context, Uri baseUrl, HttpResponseMessage response, string path, string what, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            long size;
            await using (var file = File.Create(partial))
            {
                size = await CopyAsync(context, baseUrl, response, file, what, cancellationToken).ConfigureAwait(false);
            }
            File.Move(partial, path, overwrite: true);
            return size;
        }
        finally
        {
            File.Delete(partial);
        }
    }
}
