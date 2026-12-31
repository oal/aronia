using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[Operation("entries.getMany", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read many entries whole, each in every locale it has, as the shared draft has them: what an export reads. Each read is what entries.get returns, except that a reference names only its target's id and type (no title or URL), and leases, conflicts and rights are left out. An entry that isn't there is left out; those the answer had no room for come back in rest.")]
[HttpEndpoint("POST", "entries/get-many")]
[OperationExample("Two entries in all their locales", """{ "entries": ["0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91"] }""")]
[OperationReasons(UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetEntries : IOperation<EntryReads>
{
    /// <summary>The most entries one call takes.</summary>
    internal const int MaxEntries = 100;

    /// <summary>The entries to read, by id.</summary>
    [MaxItems(MaxEntries)]
    public required IReadOnlyList<Guid> Entries { get; init; }
}

/// <summary>
/// The entries read, in the order asked. An id that is in neither <see cref="Items"/> nor <see cref="Rest"/> is no entry the caller can read.
/// </summary>
public sealed record EntryReads(IReadOnlyList<EntryRead> Items)
{
    /// <summary>The last of the ids asked for, which this answer had no room for: ask for them again. Never all of them.</summary>
    public IReadOnlyList<Guid> Rest { get; init; } = [];
}

/// <summary>
/// An entry in each locale it has, its default locale first and the others as <c>sys.locales</c> lists them. One without variants is read
/// once: with a null locale when its type has no localized fields, else in its default locale.
/// </summary>
public sealed record EntryRead(Guid Id, IReadOnlyList<EntryView> Locales);

internal sealed class GetEntriesHandler : IOperationHandler<GetEntries, EntryReads>
{
    /// <summary>
    /// The most stored JSON one answer reads, in characters, an entry counted once per locale it is read in: as much as a page of
    /// <c>entries.find</c> with <c>select</c>. The entry that passes it is the last.
    /// </summary>
    internal const long MaxJson = FindEntriesHandler.MaxLoadedJson;

    public async ValueTask<EntryReads> Handle(GetEntries op, OperationContext ctx, CancellationToken ct)
    {
        var asked = op.Entries.Distinct().ToList();
        var sizes = await ctx.Content.GetEntrySizesAsync(asked, null, ct).ConfigureAwait(false);
        var room = MaxJson;
        var taken = asked.TakeWhile((id, i) => (room -= sizes.GetValueOrDefault(id)) >= 0 || i == 0).ToList();
        var entries = await EntryLoader.LoadSharedAsync(ctx, taken, ct, lockEntries: false).ConfigureAwait(false);
        var addresses = (await ctx.Content.GetPageAddressesAsync(ChangesetRules.SharedLayer, [.. entries.Values.Where(e => e.Type.IsPage).Select(e => e.Entry.Id)], ct).ConfigureAwait(false))
            .ToLookup(a => a.EntryId);

        // Every read's values first: what they name is then looked up once for the whole answer.
        var reads = new List<(LoadedEntry Entry, string? Locale, JsonObject Fields)>();
        var named = new HashSet<Guid>();
        var read = 0;
        room = MaxJson;
        foreach (var id in taken.TakeWhile(_ => room >= 0))
        {
            read++;
            foreach (var locale in entries.TryGetValue(id, out var entry) ? LocalesOf(ctx, entry) : [])
            {
                var fields = entry!.CurrentFields(locale);
                named.UnionWith(ReferenceExpander.Unexpanded(ctx.Schema, entry.Type, fields, null, null, ReferenceExpander.MaxShared).Select(r => r.Id));
                reads.Add((entry, locale, fields));
                room -= sizes.GetValueOrDefault(id);
            }
        }
        var targets = new Targets(ctx);
        await targets.LoadAsync(named, [], ct).ConfigureAwait(false);

        var items = new List<EntryRead>();
        foreach (var group in reads.GroupBy(r => r.Entry.Entry.Id))
        {
            var views = new List<EntryView>();
            foreach (var (entry, locale, fields) in group)
            {
                views.Add(await EntryLoader.BuildViewAsync(ctx, entry, locale, ct, references: targets.LoadAsync, addresses: addresses[group.Key], fields: fields).ConfigureAwait(false));
            }
            items.Add(new EntryRead(group.Key, views));
        }
        return new EntryReads(items) { Rest = [.. asked.Skip(read)] };
    }

    /// <summary>The locales to read an entry in: those of its site it has a variant in, else the one <c>entries.get</c> reads without being told.</summary>
    private static IReadOnlyList<string?> LocalesOf(OperationContext ctx, LoadedEntry entry)
    {
        var first = EntryLoader.ResolveLocale(ctx, entry.Entry, entry.Type, null);
        var own = entry.Type.HasVariants ? EntryLoader.EntryLocales(ctx.Schema, entry.Entry) : [];
        var locales = entry.Variants.Values.Where(v => v.Exists && own.Contains(v.Locale)).Select(v => (string?)v.Locale)
            .OrderBy(l => l != first).ThenBy(l => l, StringComparer.Ordinal).ToList();
        return locales.Count == 0 ? [first] : locales;
    }

    /// <summary>What the entries' references name: each target's id and type, read once for the whole answer, and none of its content.</summary>
    private sealed class Targets(OperationContext ctx)
    {
        private readonly Dictionary<Guid, ReferencedEntry?> _known = [];

        public async ValueTask<IReadOnlyDictionary<Guid, ReferencedEntry>> LoadAsync(IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> whole, CancellationToken ct)
        {
            var missing = ids.Where(id => !_known.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                var heads = await ctx.Content.GetEntryHeadsAsync(missing, ct).ConfigureAwait(false);
                foreach (var id in missing)
                {
                    _known[id] = heads.TryGetValue(id, out var head) ? new ReferencedEntry(id, head.Type, null, null, false, null) : null;
                }
            }
            return ids.Where(id => _known[id] is not null).ToDictionary(id => id, id => _known[id]!);
        }
    }
}
