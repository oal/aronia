using Aronia.Content;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// The seam draft projection reads and writes content through: a batch of projections shares one cache, while a
/// single projection reads storage directly without allocating one. Writes and newly taken draft-routes locks go
/// through the same seam, which updates or drops what a cache holds, so projection never asks whether a cache is
/// active.
/// </summary>
internal interface IDraftProjectionAccess
{
    ValueTask<EntryRow?> GetEntryAsync(OperationContext ctx, Guid id, CancellationToken ct);

    ValueTask<IReadOnlyList<RouteRow>> GetPublishedRoutesAsync(OperationContext ctx, Guid id, CancellationToken ct);

    ValueTask<ILookup<Guid, RouteRow>> GetPublishedRoutesAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct);

    ValueTask<RouteRow?> GetCanonicalRouteAsync(OperationContext ctx, string siteId, string locale, Guid id, CancellationToken ct);

    ValueTask<string?> GetDraftRouteAsync(OperationContext ctx, Guid layerId, string siteId, string locale, Guid entryId, CancellationToken ct);

    ValueTask<IReadOnlyList<DraftRouteRow>> GetEntryDraftRoutesAsync(OperationContext ctx, Guid? layerId, IReadOnlyCollection<Guid> entryIds,
        CancellationToken ct);

    ValueTask<IReadOnlyList<DraftRouteRow>> GetDerivedDraftRoutesAsync(OperationContext ctx, IReadOnlyCollection<Guid> layerIds,
        IReadOnlyCollection<Guid> derivedFrom, CancellationToken ct);

    ValueTask<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>> GetDraftedChildrenAsync(OperationContext ctx, IReadOnlyCollection<Guid> layerIds,
        IReadOnlyCollection<Guid> parentIds, CancellationToken ct);

    ValueTask<IReadOnlyList<RouteRow>> GetAnchorsAsync(OperationContext ctx, string siteId, CancellationToken ct);

    ValueTask<Guid?> FindSingletonAsync(OperationContext ctx, string type, string? siteId, string key, CancellationToken ct);

    ValueTask<DraftRouteRow?> GetLayerMountAsync(OperationContext ctx, Guid layerId, string siteId, string locale, string key, CancellationToken ct);

    ValueTask<IReadOnlyList<DraftRouteRow>> GetLayerMountsAsync(OperationContext ctx, IReadOnlyCollection<string> keys, CancellationToken ct);

    ValueTask<LoadedEntry> LoadEntryAsync(OperationContext ctx, Guid id, Guid? layer, CancellationToken ct);

    ValueTask ReplaceDraftDocumentsAsync(OperationContext ctx, Guid layerId, LoadedEntry loaded, IReadOnlyList<DraftDocumentRow> documents,
        IReadOnlyList<DraftRouteRow> routes, long sourceRevision, CancellationToken ct);

    ValueTask DeleteDraftDocumentsAsync(OperationContext ctx, Guid entryId, IReadOnlyCollection<Guid> keep, CancellationToken ct);

    ValueTask SaveDerivedDraftRoutesAsync(OperationContext ctx, IReadOnlyList<DraftRouteRow> removed, IReadOnlyList<DraftRouteRow> written,
        CancellationToken ct);

    ValueTask SetLayerMountAsync(OperationContext ctx, Guid layerId, string siteId, string locale, string key, Guid? pageId, string? path,
        DateTimeOffset now, CancellationToken ct);

    /// <summary>Whether projecting into the layer still has to take its draft-routes lock (a batch may hold it already).</summary>
    bool NeedsDraftRoutesLock(OperationContext ctx, Guid layerId);

    /// <summary>
    /// Takes the layer's draft-routes lock, discarding cached reads when it was newly taken: another transaction may have
    /// committed while this waited, so what a batch cached before it may be stale.
    /// </summary>
    ValueTask TakeDraftRoutesLockAsync(OperationContext ctx, Guid layerId, bool exclusive, CancellationToken ct);

    /// <summary>
    /// Opens the shared reads of a batch and holds its writes back to send together; returns whether this batch defers
    /// writes (only one of more than one entry does). A batch of one keeps the direct reads.
    /// </summary>
    ValueTask<bool> OpenBatchAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, IReadOnlyDictionary<Guid, EntryInputs> inputs,
        IReadOnlyCollection<Guid> parentIds, IReadOnlyCollection<Guid> layers, HashSet<Guid> decided, CancellationToken ct);
}

/// <summary>The direct reads and writes: storage itself, without a cache or an allocation for one.</summary>
internal sealed class DirectDraftProjectionAccess : IDraftProjectionAccess
{
    public static DirectDraftProjectionAccess Instance { get; } = new();

    private DirectDraftProjectionAccess()
    {
    }

    public ValueTask<EntryRow?> GetEntryAsync(OperationContext ctx, Guid id, CancellationToken ct) =>
        ctx.Content.GetEntryAsync(id, ct);

    public ValueTask<IReadOnlyList<RouteRow>> GetPublishedRoutesAsync(OperationContext ctx, Guid id, CancellationToken ct) =>
        ctx.Content.GetEntryRoutesAsync(id, ct);

    public ValueTask<ILookup<Guid, RouteRow>> GetPublishedRoutesAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ctx.Content.GetEntryRoutesAsync(ids, ct);

    public ValueTask<RouteRow?> GetCanonicalRouteAsync(OperationContext ctx, string siteId, string locale, Guid id, CancellationToken ct) =>
        ctx.Content.GetCanonicalRouteAsync(siteId, locale, id, ct);

    public ValueTask<string?> GetDraftRouteAsync(OperationContext ctx, Guid layerId, string siteId, string locale, Guid entryId, CancellationToken ct) =>
        ctx.Content.GetDraftRouteAsync(layerId, siteId, locale, entryId, ct);

    public ValueTask<IReadOnlyList<DraftRouteRow>> GetEntryDraftRoutesAsync(OperationContext ctx, Guid? layerId, IReadOnlyCollection<Guid> entryIds,
        CancellationToken ct) =>
        ctx.Content.GetEntryDraftRoutesAsync(layerId, entryIds, ct);

    public ValueTask<IReadOnlyList<DraftRouteRow>> GetDerivedDraftRoutesAsync(OperationContext ctx, IReadOnlyCollection<Guid> layerIds,
        IReadOnlyCollection<Guid> derivedFrom, CancellationToken ct) =>
        ctx.Content.GetDerivedDraftRoutesAsync(layerIds, derivedFrom, ct);

    public ValueTask<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>> GetDraftedChildrenAsync(OperationContext ctx, IReadOnlyCollection<Guid> layerIds,
        IReadOnlyCollection<Guid> parentIds, CancellationToken ct) =>
        ctx.Content.GetDraftedChildrenAsync(layerIds, parentIds, ct);

    public ValueTask<IReadOnlyList<RouteRow>> GetAnchorsAsync(OperationContext ctx, string siteId, CancellationToken ct) =>
        ctx.Content.GetAnchorsAsync(siteId, ct);

    public ValueTask<Guid?> FindSingletonAsync(OperationContext ctx, string type, string? siteId, string key, CancellationToken ct) =>
        ctx.Content.FindSingletonAsync(type, siteId, key, ct);

    public ValueTask<DraftRouteRow?> GetLayerMountAsync(OperationContext ctx, Guid layerId, string siteId, string locale, string key, CancellationToken ct) =>
        ctx.Content.GetLayerMountAsync(layerId, siteId, locale, key, ct);

    public ValueTask<IReadOnlyList<DraftRouteRow>> GetLayerMountsAsync(OperationContext ctx, IReadOnlyCollection<string> keys, CancellationToken ct) =>
        ctx.Content.GetLayerMountsAsync(keys, ct);

    public ValueTask<LoadedEntry> LoadEntryAsync(OperationContext ctx, Guid id, Guid? layer, CancellationToken ct) =>
        EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, layer: layer);

    public ValueTask ReplaceDraftDocumentsAsync(OperationContext ctx, Guid layerId, LoadedEntry loaded, IReadOnlyList<DraftDocumentRow> documents,
        IReadOnlyList<DraftRouteRow> routes, long sourceRevision, CancellationToken ct) =>
        ctx.Content.ReplaceDraftDocumentsAsync(layerId, loaded.Entry.Id, documents, routes, loaded.Layer, sourceRevision, ct);

    public ValueTask DeleteDraftDocumentsAsync(OperationContext ctx, Guid entryId, IReadOnlyCollection<Guid> keep, CancellationToken ct) =>
        ctx.Content.DeleteDraftDocumentsAsync(entryId, keep, ct);

    public ValueTask SaveDerivedDraftRoutesAsync(OperationContext ctx, IReadOnlyList<DraftRouteRow> removed, IReadOnlyList<DraftRouteRow> written,
        CancellationToken ct) =>
        ctx.Content.SaveDerivedDraftRoutesAsync(removed, written, ct);

    public ValueTask SetLayerMountAsync(OperationContext ctx, Guid layerId, string siteId, string locale, string key, Guid? pageId, string? path,
        DateTimeOffset now, CancellationToken ct) =>
        ctx.Content.SetLayerMountAsync(layerId, siteId, locale, key, pageId, path, now, ct);

    public bool NeedsDraftRoutesLock(OperationContext ctx, Guid layerId) =>
        ctx.DraftRouteLocksDecided?.Contains(layerId) != true;

    public async ValueTask TakeDraftRoutesLockAsync(OperationContext ctx, Guid layerId, bool exclusive, CancellationToken ct)
    {
        await ctx.Content.LockDraftRoutesLayersAsync(exclusive ? [layerId] : [], exclusive ? [] : [layerId], ct).ConfigureAwait(false);
        ctx.DraftRouteLocksDecided?.Add(layerId);
    }

    public ValueTask<bool> OpenBatchAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, IReadOnlyDictionary<Guid, EntryInputs> inputs,
        IReadOnlyCollection<Guid> parentIds, IReadOnlyCollection<Guid> layers, HashSet<Guid> decided, CancellationToken ct)
    {
        if (ids.Count <= 1)
        {
            ctx.DraftRouteLocksDecided = decided;
            return ValueTask.FromResult(false);
        }
        return DraftProjectionCache.BeginBatchAsync(ctx, ids, inputs, parentIds, layers, decided, ct);
    }
}
