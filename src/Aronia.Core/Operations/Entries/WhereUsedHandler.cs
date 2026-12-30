using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Where-used from the reference index: the references to an entry, or from it, a page at a time
/// (docs/spec/06-api.md#the-operation-catalog). Published references, and unless <c>published</c> the layer's drafts'
/// (the shared drafts' and the named changeset's; other changesets' drafts are their own work), and an unpublished
/// part's last published version for the fields its draft doesn't change (an item from it has <c>published</c> and
/// <c>draft</c> false); references whose other entry is deleted are left out, and so are those whose other entry is in a
/// site a site limit leaves out (a page can then hold fewer items than the limit; the cursor still follows). Each item
/// carries the other entry's summary as the layer has it, read in bulk for the page.
/// </summary>
internal sealed class WhereUsedHandler(IStorage storage) : IOperationHandler<WhereUsed, ReferenceList>
{
    public async ValueTask<ReferenceList> Handle(WhereUsed op, OperationContext ctx, CancellationToken ct)
    {
        // The layer first: an entry created in a changeset exists only there.
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: op.Changeset).ConfigureAwait(false);
        var entryId = loaded.Entry.Id;
        var incoming = op.Direction != "out";
        var limit = op.Limit ?? 50;
        var fingerprint = WhereUsedCursor.Fingerprint(entryId, incoming, op.Published == true, op.Changeset);
        var after = op.Cursor is { Length: > 0 } cursor
            ? WhereUsedCursor.Decode(cursor, fingerprint, await WhereUsedCursor.KeyAsync(storage, ct).ConfigureAwait(false))
            : null;
        // A draft that changes a field overrides its last version's rows under every key that field goes by: versions keep
        // the key they were written with after a rename. Not under a key another field has taken: those rows are the other field's.
        var fieldKeys = ctx.Schema.Types.Where(t => t.CanBeEntry)
            .SelectMany(type => type.Fields.SelectMany(field =>
            {
                var keys = field.ReadKeys.Distinct(StringComparer.Ordinal).ToList();
                return keys.Count < 2
                    ? []
                    : keys.SelectMany(key => keys.Select(versionKey => new ReferenceFieldKey(type.Key, key, versionKey)));
            })).ToList();
        var found = await ctx.Content.GetReferencePageAsync(new ReferencePageQuery(entryId, incoming, op.Published == true, op.Changeset, limit + 1)
        {
            After = after,
            FieldKeys = fieldKeys,
        }, ct).ConfigureAwait(false);
        var rows = found.Select(r => r.Reference).ToList();
        var page = await RequiredReferences.AsNowAsync(ctx, [.. rows.Take(limit)], ct).ConfigureAwait(false);

        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale) ?? EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId);
        var ids = page.SelectMany(r => new[] { r.FromEntryId, r.ToEntryId }).Append(entryId).Distinct().ToList();
        var known = EntryLoader.ToReferenced(await ctx.Content.GetReferencedAsync(null, ctx.Schema.ReadingChain(loaded.Entry.SiteId, locale), ids, [], ct).ConfigureAwait(false));

        // The other ends as the layer has them (draft titles, statuses, addresses), in bulk: a few reads for the page.
        var others = page.Select(r => incoming ? r.FromEntryId : r.ToEntryId).Distinct().ToList();
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, others, ct).ConfigureAwait(false);
        var addresses = (await ctx.Content.GetPageAddressesAsync(op.Changeset ?? ChangesetRules.SharedLayer, others, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var views = new Dictionary<Guid, (LoadedEntry Loaded, bool Shared)>();
        foreach (var id in others)
        {
            if (inputs.TryGetValue(id, out var input))
            {
                views[id] = FindEntriesHandler.LoadForSummary(ctx, input, op.Changeset);
            }
        }
        // A site limit narrows reading (docs/spec/09-security.md#grant-limits-m21): references whose other end is an entry
        // of a site the actor doesn't read are left out, as entries.find leaves the entry out (M21-B's review).
        bool Readable(ReferenceRow row)
        {
            var id = incoming ? row.FromEntryId : row.ToEntryId;
            return ctx.Actor.ReadableSites is null || (inputs.TryGetValue(id, out var input) && ctx.Actor.ReadsSite(input.Entry.SiteId));
        }

        EntrySummary? Summary(ReferenceRow row)
        {
            var id = incoming ? row.FromEntryId : row.ToEntryId;
            if (!views.TryGetValue(id, out var view))
            {
                return null;
            }
            var (other, shared) = view;
            var wanted = row.FromLocale.Length > 0 && incoming ? row.FromLocale : locale;
            return FindEntriesHandler.Summarize(ctx, other, FindEntriesHandler.LocaleFor(ctx, other, wanted), addresses[id]) with
            {
                Layer = shared ? FindEntriesHandler.SharedLayerName : null,
            };
        }

        EntryStub Stub(Guid id) => known.TryGetValue(id, out var entry)
            ? new EntryStub(id, entry.Type, new StubSys(entry.Title, entry.Live ? entry.Url : null))
            : new EntryStub(id, "", new StubSys(null, null));

        return new ReferenceList(
            [.. page.Where(Readable).Select(r => new ReferenceItem(
                Stub(r.FromEntryId), Stub(r.ToEntryId), r.FromLocale.Length == 0 ? null : r.FromLocale,
                r.FieldPath, r.Kind, r.Required, r.Published, r.Draft) { Changeset = r.FromChangesetId, Summary = Summary(r) })],
            rows.Count > limit ? WhereUsedCursor.Encode(Key(found[limit - 1], incoming), fingerprint, await WhereUsedCursor.KeyAsync(storage, ct).ConfigureAwait(false)) : null);
    }

    private static ReferenceKey Key(ReferencePageRow row, bool incoming)
    {
        var r = row.Reference;
        return new ReferenceKey(incoming ? r.FromEntryId : r.ToEntryId, r.FromLocale, r.Draft, r.FromChangesetId ?? Guid.Empty, r.FieldPath, row.Id);
    }
}
