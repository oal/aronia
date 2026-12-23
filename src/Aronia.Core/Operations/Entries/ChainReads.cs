using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// The entries above others, as grant limits read them (<see cref="EntryLimits.ChainAsync"/>): each read once, whatever
/// layers it is asked for in, and with <see cref="PrefetchAsync"/> everything one step up at once, so that placing many
/// entries takes as many round trips as their addresses are deep, not as they are many. For one decision: what the
/// operation writes afterwards isn't seen. Only the values chains go by are read (<see cref="EntryLoader.SummaryKeys"/>).
/// </summary>
internal sealed class ChainReads(OperationContext ctx)
{
    private readonly Dictionary<Guid, EntryInputs?> _inputs = [];
    private readonly Dictionary<(Guid Entry, Guid? Layer), LoadedEntry?> _loaded = [];
    private readonly Dictionary<(string Type, string Site), Guid?> _settings = [];

    /// <summary>Takes entries that were read already.</summary>
    public void Add(IReadOnlyDictionary<Guid, EntryInputs> inputs)
    {
        foreach (var (id, input) in inputs)
        {
            _inputs[id] = input;
        }
    }

    /// <summary>
    /// An entry as a layer has it, deleted or not, or null where <see cref="EntryLoader.LoadAsync"/> wouldn't find it: it doesn't exist, was created in
    /// another changeset, or is of a site the actor doesn't read or a type that isn't in the model.
    /// </summary>
    public async ValueTask<LoadedEntry?> FindAsync(Guid id, Guid? layer, CancellationToken ct)
    {
        if (_loaded.TryGetValue((id, layer), out var known))
        {
            return known;
        }
        await ReadAsync([id], ct).ConfigureAwait(false);
        return Load(id, layer);
    }

    /// <summary>The site settings a mount goes by, as a layer has them; null when there are none, or they are deleted there.</summary>
    public async ValueTask<LoadedEntry?> FindSettingsAsync(string type, string site, Guid? layer, CancellationToken ct)
    {
        if (!_settings.TryGetValue((type, site), out var id))
        {
            _settings[(type, site)] = id = await ctx.Content.FindSingletonAsync(type, site, "", ct).ConfigureAwait(false);
        }
        if (id is not { } settings || await FindAsync(settings, layer, ct).ConfigureAwait(false) is not { } loaded)
        {
            return null;
        }
        var restored = layer is not null && _inputs[settings]!.Changes.Any(c => c.ChangesetId == layer && c.Kind == ChangeKinds.Restore);
        return loaded.Entry.Lifecycle == "active" || restored ? loaded : null;
    }

    /// <summary>Reads everything the chains from <paramref name="starts"/> go through, a step at a time for all of them (a placed page's ancestors at once).</summary>
    public async ValueTask PrefetchAsync(IEnumerable<(Guid Entry, Guid? Layer)> starts, CancellationToken ct)
    {
        var next = starts.ToHashSet();
        var seen = new HashSet<(Guid, Guid?)>(next);
        for (var depth = 0; next.Count > 0 && depth < EntryLimits.MaxDepth; depth++)
        {
            await ReadAsync(next.Select(n => n.Entry), ct).ConfigureAwait(false);
            var above = new HashSet<(Guid, Guid?)>();
            foreach (var (id, layer) in next)
            {
                if (Load(id, layer) is not { } loaded)
                {
                    continue;
                }
                foreach (var ancestor in loaded.Type.Route?.IsTree == true ? loaded.Placement?.Ancestors ?? [] : [])
                {
                    if (seen.Add((ancestor, layer)))
                    {
                        above.Add((ancestor, layer));
                    }
                }
                if (await EntryLimits.UpAsync(ctx, loaded, this, ct).ConfigureAwait(false) is { } up && seen.Add((up, layer)))
                {
                    above.Add((up, layer));
                }
            }
            next = above;
        }
    }

    private async ValueTask ReadAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var missing = ids.Where(id => !_inputs.ContainsKey(id)).Distinct().ToList();
        if (missing.Count == 0)
        {
            return;
        }
        var read = await EntryLoader.SummaryInputsAsync(ctx, missing, ct).ConfigureAwait(false);
        foreach (var id in missing)
        {
            _inputs[id] = read.GetValueOrDefault(id);
        }
    }

    private LoadedEntry? Load(Guid id, Guid? layer)
    {
        if (_loaded.TryGetValue((id, layer), out var known))
        {
            return known;
        }
        LoadedEntry? loaded = null;
        if (_inputs[id] is { } input && (ctx.ReadsEverySite || ctx.Actor.ReadsSite(input.Entry.SiteId)))
        {
            try
            {
                loaded = EntryLoader.Load(ctx, input, layer);
            }
            catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.NotFound or ProblemCode.Unavailable)
            {
            }
        }
        return _loaded[(id, layer)] = loaded;
    }
}
