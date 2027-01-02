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
/// entries) and the pages that moved with one and lost their snippet text, rebuilds everything after a schema change (a field's weight or key may have changed), and acknowledges.
/// Indexing is idempotent, so a batch processed twice after a crash does no harm. Search therefore trails publishing
/// by the indexer's interval. It keeps the draft documents' search documents too (every layer's, for entries.search), from
/// the same events (a draft write names its entry), so authoring search trails draft writes the same way.
/// </summary>
public sealed class SearchIndexer
{
    private readonly IStorage _storage;
    private readonly SchemaRegistry _registry;
    private readonly TimeProvider _clock;
    private readonly EventConsumerLoop _loop;

    public SearchIndexer(IStorage storage, SchemaRegistry registry, TimeProvider clock, Hosting.SchemaFollower? follower = null)
    {
        _storage = storage;
        _registry = registry;
        _clock = clock;
        _loop = new EventConsumerLoop(
            storage,
            Consumer,
            BatchSize,
            registry,
            follow: follower is null ? null : follower.FollowAsync,
            requireAppliedModel: true,
            // A locale's text-search configuration changed (locales.fts_config): every vector in that locale is stale.
            beforeLoop: async cancellationToken =>
                await storage.Query.RebuildSearchIfConfigurationChangedAsync(QueryEngine.SearchFields(registry.View.StoredSchema), clock.GetUtcNow(), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The consumer's name in <c>consumers</c>.</summary>
    public const string Consumer = "search";

    /// <summary>Events per batch.</summary>
    public const int BatchSize = 500;

    /// <summary>Indexes everything the log has after the consumer's cursor. Returns how many events it processed.</summary>
    public Task<int> RunAsync(CancellationToken cancellationToken = default) => _loop.RunAsync(ProcessBatchAsync, cancellationToken);

    private async ValueTask<EventBatchResult> ProcessBatchAsync(IEventBatch batch, CancellationToken cancellationToken)
    {
        var fields = QueryEngine.SearchFields(_registry.View.StoredSchema);
        if (batch.Events.Any(e => e.Event.Type == EventTypes.SchemaApplied.Name))
        {
            await _storage.Query.IndexSearchDocumentsAsync(null, fields, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var ids = new HashSet<Guid>();
            var moved = new HashSet<Guid>();
            var layers = new HashSet<Guid>();
            var referrers = new HashSet<Guid>();
            var targets = new HashSet<Guid>();
            var visibilityTargets = new HashSet<Guid>();
            var withReferences = fields.HasAnyReferences;
            foreach (var logged in batch.Events)
            {
                var type = logged.Event.Type;
                if (logged.Event.EntryId is { } id && !EventTypes.IsComment(logged.Event.Type))
                {
                    ids.Add(id);
                }
                // A changeset that published or was abandoned takes its draft documents with it.
                if (logged.Event.ChangesetId is { } layer && type is "changeset.published" or "changeset.abandoned")
                {
                    layers.Add(layer);
                }
                foreach (var entry in EventPayloads.Items(logged.Event.Payload["entries"]).OfType<JsonObject>())
                {
                    if (EventPayloads.Id(entry["entry"]) is { } named)
                    {
                        ids.Add(named);
                    }
                }
                foreach (var below in EventPayloads.Items(logged.Event.Payload["moved"]))
                {
                    if (EventPayloads.Id(below) is { } descendant)
                    {
                        moved.Add(descendant);
                    }
                }
                // A title, URL or visibility change carries the tags of the entries that show or refer to this one.
                // Their drafts aren't in the tags (published references only), so those are looked up by target below.
                if (withReferences && type is "entry.published" or "entry.unpublished" or "entry.deleted" or "entry.visibilityChanged")
                {
                    if (logged.Event.EntryId is { } target)
                    {
                        targets.Add(target);
                        if (type == "entry.visibilityChanged")
                        {
                            visibilityTargets.Add(target);
                        }
                    }
                    foreach (var tag in logged.Event.CacheTags)
                    {
                        if (tag.StartsWith("e:", StringComparison.Ordinal) && Guid.TryParse(tag.AsSpan(2), out var referrer))
                        {
                            referrers.Add(referrer);
                        }
                    }
                }
            }
            // Only the URLs of the pages below a moved one changed, and the move carried their texts along: there can be
            // thousands, so only those it had to leave (this indexer was writing them) are indexed again.
            moved.ExceptWith(ids);
            if (moved.Count > 0)
            {
                ids.UnionWith(await _storage.Query.FindOutdatedSnippetTextsAsync(moved, cancellationToken).ConfigureAwait(false));
            }
            if (ids.Count > 0)
            {
                await _storage.Query.IndexSearchDocumentsAsync(ids, fields, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
            if (withReferences && (referrers.Count > 0 || targets.Count > 0))
            {
                if (targets.Count > 0)
                {
                    referrers.UnionWith(await _storage.Query.FindDraftReferrersAsync(targets, cancellationToken).ConfigureAwait(false));
                }
                if (visibilityTargets.Count > 0)
                {
                    referrers.UnionWith(await _storage.Query.FindDraftChildrenAsync(visibilityTargets, cancellationToken).ConfigureAwait(false));
                }
                referrers.ExceptWith(ids);
                if (referrers.Count > 0)
                {
                    var outdated = await _storage.Query.FindOutdatedReferencedTitlesAsync(referrers, fields, cancellationToken).ConfigureAwait(false);
                    if (outdated.Count > 0)
                    {
                        await _storage.Query.IndexSearchDocumentsAsync(outdated, fields, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            await _storage.Query.PruneDraftSearchDocumentsAsync(layers, cancellationToken).ConfigureAwait(false);
        }
        return EventBatchResult.Acknowledge();
    }

    /// <summary>Rebuilds every search document from the published documents (after restoring a database, or by hand).</summary>
    public async Task RebuildAsync(CancellationToken cancellationToken = default) =>
        await _storage.Query.IndexSearchDocumentsAsync(null, QueryEngine.SearchFields(_registry.View.StoredSchema), _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
}
