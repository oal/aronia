using Aronia.Content;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// Brings the stored document sort keys up to this build's rules before the host serves (docs/plans/sorting.md,
/// ADR 0040): one transaction, a no-op when the database already has the marker. A site-only host only waits for it
/// (<see cref="SchemaFollower"/>), as it never writes.
/// </summary>
internal sealed class SortKeysStartup(IStorage storage) : Webhooks.IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Content.RebuildSortKeysAsync(DocumentSortKeys.CurrentMarker, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
