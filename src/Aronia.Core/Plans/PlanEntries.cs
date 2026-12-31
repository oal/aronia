using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Plans;

/// <summary>
/// What a plan's steps read about the entries it locked up front (<see cref="PlanExecutor.LockAsync"/>), read for all of
/// them at once (<see cref="IContentStore.GetEntryInputsAsync"/>) instead of once per step: their rows, the inputs of the
/// view <see cref="EntryLoader.LoadAsync"/> builds, and their heads for references.
/// Nobody else writes those entries while the plan holds their locks, and a hit is exactly what a fresh read would return:
/// a step that writes an entry drops what is kept of it, and anything else that changes something drops everything
/// (<see cref="OperationContext.StepAsync"/>, <see cref="Forget"/>, <see cref="Clear"/>). The operation's rules don't
/// change: a step still runs its handler, which authorizes, checks leases and grant limits, and observes what it loads.
/// </summary>
internal sealed class PlanEntries
{
    private readonly Dictionary<Guid, EntryRow?> _rows = [];
    private readonly Dictionary<Guid, EntryInputs> _inputs = [];
    private readonly Dictionary<Guid, EntryHead> _heads = [];

    /// <summary>Reads the entries with these ids (locked by the caller) in a fixed number of statements.</summary>
    public static async ValueTask<PlanEntries> ReadAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var entries = ctx.PlanEntries is { } before ? new PlanEntries { LastKeys = before.LastKeys, Sites = before.Sites } : new PlanEntries();
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
        foreach (var id in ids)
        {
            if (inputs.TryGetValue(id, out var found))
            {
                entries._rows[id] = found.Entry;
                entries.Sites[id] = found.Entry.SiteId;
                entries._inputs[id] = found;
                entries._heads[id] = new EntryHead(id, found.Entry.Type, found.Entry.SiteId, found.Entry.Lifecycle, found.Entry.CreatedIn);
            }
            else
            {
                // Locked, so nobody else creates it meanwhile: there is none until a step creates it (which forgets this).
                entries._rows[id] = null;
                entries.Sites.Remove(id);
            }
        }
        return entries;
    }

    /// <summary>
    /// The heads of the entries read that exist, for checking references (<see cref="Content.ReferenceResolver"/>). An
    /// entry that doesn't exist isn't among them, so a reference to it is read from storage.
    /// </summary>
    public IReadOnlyDictionary<Guid, EntryHead> Heads => _heads;

    /// <summary>The entry's row as <see cref="IContentStore.GetEntryAsync"/> reads it, when it is known (null: there is none).</summary>
    public bool TryGetRow(Guid id, out EntryRow? row) => _rows.TryGetValue(id, out row);

    /// <summary>The inputs read for the entry in bulk, when they are still held (the entry wasn't written since).</summary>
    public bool TryGetInputs(Guid id, [NotNullWhen(true)] out EntryInputs? inputs) => _inputs.TryGetValue(id, out inputs);

    /// <summary>
    /// Inputs that were read whole with only the values under some keys, as <see cref="IContentStore.GetEntryInputsAsync"/> cuts them in
    /// storage for <see cref="EntryLoader.SummaryInputsAsync"/>: what is loaded from them copies those values, not whole documents.
    /// </summary>
    internal static EntryInputs Cut(EntryInputs inputs, IReadOnlySet<string> keys)
    {
        return inputs with
        {
            Drafts = [.. inputs.Drafts.Select(d => d with { Data = Only(d.Data) })],
            Versions = [.. inputs.Versions.Select(v => v with { Data = Only(v.Data) })],
            LastVersions = [.. inputs.LastVersions.Select(v => v with { Data = Only(v.Data) })],
        };

        JsonObject Only(JsonObject data)
        {
            var cut = new JsonObject();
            foreach (var (key, value) in data)
            {
                if (keys.Contains(key))
                {
                    cut[key] = value?.DeepClone();
                }
            }
            return cut;
        }
    }

    /// <summary>The site of an entry that was read (null: it has none). An entry never changes site, so writes keep this.</summary>
    public bool TryGetSite(Guid id, out string? site) => Sites.TryGetValue(id, out site);

    private Dictionary<Guid, string?> Sites { get; init; } = [];

    /// <summary>
    /// The entry's changes in open changesets, as <see cref="IContentStore.GetEntryChangesAsync"/> reads them: from the
    /// inputs read for all the plan's entries in bulk, or read once for an entry not among them.
    /// </summary>
    public async ValueTask<IReadOnlyList<ChangeRow>> ChangesAsync(OperationContext ctx, Guid entryId, CancellationToken ct)
    {
        if (_inputs.TryGetValue(entryId, out var input))
        {
            return input.Changes;
        }
        return await ctx.Content.GetEntryChangesAsync(entryId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The entry as <see cref="EntryLoader.LoadAsync"/> loads it in <paramref name="layer"/> (without locking, deleted entries
    /// not found), when it was read and nothing wrote it since; null otherwise, and for anything that load refuses or reads
    /// more for (a deleted entry, one created in another changeset, a site the actor doesn't read), which the caller loads
    /// as usual. The stored values are shared with the plan's other steps and are treated as read-only: the loader's views
    /// copy a value before they change it.
    /// </summary>
    public LoadedEntry? Take(OperationContext ctx, EntryRef reference, Guid? layer)
    {
        if (reference.Version is not null || !_inputs.TryGetValue(reference.Id, out var inputs))
        {
            return null;
        }
        var entry = inputs.Entry;
        if ((entry.CreatedIn is { } createdIn && createdIn != layer) || entry.Lifecycle != "active" || !ctx.Actor.ReadsSite(entry.SiteId))
        {
            return null;
        }
        // The loader reads a drafted place only for an entry outside changesets.
        return EntryLoader.Load(ctx, entry.CreatedIn is null ? inputs : inputs with { Place = null }, layer);
    }

    /// <summary>
    /// The greatest key under each parent as the plan's changeset leaves its pages (<see cref="MoveEntryHandler.LastKeyAsync"/>),
    /// read once per parent: whoever adds a page there holds the parent's placement lock to the end of its transaction, so only
    /// the plan's own creates raise it. Kept through creates and updates, unlike the rest.
    /// </summary>
    public Dictionary<(Guid Changeset, string Site, Guid? Parent), string?> LastKeys { get; private init; } = [];

    /// <summary>A step wrote the entry (its drafts, parts or revision): what is kept of it is read again.</summary>
    public void Forget(Guid id)
    {
        _rows.Remove(id);
        _inputs.Remove(id);
        _heads.Remove(id);
    }

    /// <summary>
    /// A step changed something else (created, moved, placed, deleted or unpublished an entry, recorded a change): it may
    /// have written other entries too (siblings re-keyed, a subtree), so everything is read again. A
    /// <paramref name="created"/> page leaves the last keys, which its create brought up to date.
    /// </summary>
    public void Clear(bool created = false)
    {
        _rows.Clear();
        _inputs.Clear();
        _heads.Clear();
        if (!created)
        {
            LastKeys.Clear();
        }
    }
}
