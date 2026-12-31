using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// Brings the stored document sort keys up to this build's rules before the host serves
/// (docs/spec/05-storage.md#sort-keys-497, ADR 0040): one transaction, a no-op when the database already has the marker. It runs after the schema plan, so the
/// marker and the keys are for the model the database has applied. A site-only host only waits for it
/// (<see cref="SchemaFollower"/>), as it never writes.
/// </summary>
internal sealed class SortKeysStartup(IStorage storage, SchemaRegistry registry) : Webhooks.IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var schema = registry.View.StoredSchema;
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Content.RebuildSortKeysAsync(DocumentSortKeys.MarkerFor(schema), schema, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
