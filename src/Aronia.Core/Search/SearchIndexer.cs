using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Search;

/// <summary>
/// Keeps <c>search_documents</c> in line with the published documents (docs/spec/10-platform.md#search): an event
/// consumer (<see cref="Consumer"/>) in the worker role. It claims the events after its cursor (in transaction order, so
/// a transaction that commits late is still indexed), reindexes every entry they name (a changeset's publish names its
/// entries), rebuilds everything after a schema change (a field's weight or key may have changed), and acknowledges.
/// Indexing is idempotent, so a batch processed twice after a crash does no harm. Search therefore trails publishing
/// by the indexer's interval. It keeps the draft documents' search documents too (every layer's, for entries.search), from
/// the same events (a draft write names its entry), so authoring search trails draft writes the same way.
/// </summary>
public sealed class SearchIndexer(IStorage storage, SchemaRegistry registry, TimeProvider clock, Hosting.SchemaFollower? follower = null)
{
    /// <summary>The consumer's name in <c>consumers</c>.</summary>
    public const string Consumer = "search";

    /// <summary>Events per batch.</summary>
    public const int BatchSize = 500;

    /// <summary>Indexes everything the log has after the consumer's cursor. Returns how many events it processed.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        if (registry.View is not { IsApplied: true, AcceptsWork: true })
        {
            return 0;
        }
        // A locale's text-search configuration changed (locales.fts_config): every vector in that locale is stale.
        await storage.Query.RebuildSearchIfConfigurationChangedAsync(QueryEngine.SearchFields(registry.View.StoredSchema), clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        var processed = 0;
        while (!cancellationToken.IsCancellationRequested && registry.AcceptsWork)
        {
            await using var batch = await storage.EventLog.ClaimAsync(Consumer, BatchSize, cancellationToken).ConfigureAwait(false);
            if (batch is null || batch.Events.Count == 0)
            {
                return processed;
            }
            if (batch.Events.Any(e => e.Event.Type == EventTypes.SchemaApplied.Name) && storage.IsShared && follower is not null)
            {
                // Another host's plan, which this one may not have seen yet: what is indexed from here on goes by its model.
                await follower.FollowAsync(cancellationToken).ConfigureAwait(false);
                if (!registry.AcceptsWork)
                {
                    return processed;
                }
            }
            var fields = QueryEngine.SearchFields(registry.View.StoredSchema);
            if (batch.Events.Any(e => e.Event.Type == EventTypes.SchemaApplied.Name))
            {
                await storage.Query.IndexSearchDocumentsAsync(null, fields, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var ids = new HashSet<Guid>();
                var layers = new HashSet<Guid>();
                foreach (var logged in batch.Events)
                {
                    if (logged.Event.EntryId is { } id)
                    {
                        ids.Add(id);
                    }
                    // A changeset that published or was abandoned takes its draft documents with it.
                    if (logged.Event.ChangesetId is { } layer && logged.Event.Type is "changeset.published" or "changeset.abandoned")
                    {
                        layers.Add(layer);
                    }
                    foreach (var entry in logged.Event.Payload["entries"] is JsonArray entries ? entries.OfType<JsonObject>() : [])
                    {
                        if (Guid.TryParse((string?)entry["entry"], out var named))
                        {
                            ids.Add(named);
                        }
                    }
                }
                if (ids.Count > 0)
                {
                    await storage.Query.IndexSearchDocumentsAsync(ids, fields, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                }
                await storage.Query.PruneDraftSearchDocumentsAsync(layers, cancellationToken).ConfigureAwait(false);
            }
            await batch.AcknowledgeAsync(batch.Events[^1].Cursor, cancellationToken).ConfigureAwait(false);
            processed += batch.Events.Count;
        }
        return processed;
    }

    /// <summary>Rebuilds every search document from the published documents (after restoring a database, or by hand).</summary>
    public async Task RebuildAsync(CancellationToken cancellationToken = default) =>
        await storage.Query.IndexSearchDocumentsAsync(null, QueryEngine.SearchFields(registry.View.StoredSchema), clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
}
