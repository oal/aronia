using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

internal sealed class GetEntryHandler : IOperationHandler<GetEntry, EntryView>
{
    public async ValueTask<EntryView> Handle(GetEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Entry.Version is { } version)
        {
            return await ReadVersionAsync(ctx, op, version, ct).ConfigureAwait(false);
        }
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: op.Changeset).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale ?? op.Entry.Locale);
        var drafts = loaded.PartsFor(locale).Where(p => p.Draft is not null).ToList();
        var conflicts = drafts.Count == 0 ? new System.Text.Json.Nodes.JsonArray() : UpdateEntryHandler.DraftInfo(drafts, loaded.Revision(locale)).Conflicts;
        var view = await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct, conflicts).ConfigureAwait(false);
        var leases = await EditLeases.LoadAsync(ctx, [loaded.Entry.Id], ct).ConfigureAwait(false);
        var rights = await EntryLimits.RightsAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        return view with { Sys = view.Sys with { Leases = [.. leases[loaded.Entry.Id]], Conflicts = conflicts, Rights = rights } };
    }

    /// <summary>
    /// Reads the entry as it was published in a version (<c>id@version</c>): that part's version, with the other part
    /// as it was published at the time (the newest version created no later). <c>sys.version</c> is the version read,
    /// and <c>sys.status</c> says whether it is what is published now.
    /// </summary>
    private static async ValueTask<EntryView> ReadVersionAsync(OperationContext ctx, GetEntry op, Guid versionId, CancellationToken ct)
    {
        if (op.Changeset is not null)
        {
            throw Fail.Usage(UsageReason.BadInput, "A version is read as published; leave out 'changeset'.");
        }
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry with { Version = null }, lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
        var version = (await ctx.Content.GetVersionsAsync([versionId], ct).ConfigureAwait(false)).FirstOrDefault();
        if (version is null || version.EntryId != loaded.Entry.Id || version.Kind != "published")
        {
            throw Fail.NotFound(NotFoundReason.Version, $"The entry '{loaded.Entry.Id}' has no published version '{versionId}'.");
        }
        var type = loaded.Type;
        string? locale;
        if (version.Locale == PartRow.Invariant)
        {
            locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, type, op.Locale ?? op.Entry.Locale);
        }
        else
        {
            locale = version.Locale;
            if ((op.Locale ?? op.Entry.Locale) is { } requested && requested != locale)
            {
                throw Fail.Usage(UsageReason.BadInput, $"The version is of the '{locale}' variant, not '{requested}'.", "Leave out 'locale'.");
            }
        }

        async ValueTask<PartState?> AsOf(PartState? part, string partLocale)
        {
            var at = partLocale == version.Locale ? version : await ctx.Content.GetVersionAsOfAsync(loaded.Entry.Id, partLocale, version.CreatedAt, ct).ConfigureAwait(false);
            // Old versions are read through the key history (renames by Upgrade, keys added again here).
            at = at is null ? null : at with { Data = ctx.Schema.History.Rekey(type, at.Data, at.SchemaHash) };
            return part is null ? null : part with { Draft = null, Published = at, LastPublished = null, DraftFallback = null };
        }

        var asOf = loaded with { Invariant = (await AsOf(loaded.Invariant, PartRow.Invariant).ConfigureAwait(false))! };
        if (type.HasVariants && locale is not null && loaded.Variant(locale) is { } variant)
        {
            asOf = asOf.WithPart((await AsOf(variant, locale).ConfigureAwait(false))!);
        }
        var current = asOf.PartsFor(locale).All(p => p.Published is { } read &&
            loaded.AllParts.First(l => l.Locale == p.Locale).Published?.Id == read.Id);
        var view = await EntryLoader.BuildViewAsync(ctx, asOf, locale, ct).ConfigureAwait(false);
        return view with
        {
            Sys = view.Sys with
            {
                Version = version.Id,
                Address = view.Sys.Url,
                Status = current && loaded.Entry.Lifecycle == "active" ? EntryStatus.Published : EntryStatus.Unpublished,
            },
        };
    }
}
