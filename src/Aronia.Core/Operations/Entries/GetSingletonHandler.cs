using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;

namespace Aronia.Operations.Entries;

/// <summary>Finds a site's singleton of a type (and key) and reads it like <c>entries.get</c>.</summary>
internal sealed class GetSingletonHandler : IOperationHandler<GetSingleton, EntryView>
{
    public async ValueTask<EntryView> Handle(GetSingleton op, OperationContext ctx, CancellationToken ct)
    {
        var type = ctx.Schema.FindType(op.Type);
        if (type is not { IsSingleton: true })
        {
            throw Fail.Usage(UsageReason.UnknownType, $"'{op.Type}' isn't a singleton type.",
                $"The singleton types are: {string.Join(", ", ctx.Schema.Types.Where(t => t.IsSingleton).Select(t => t.Key))}.");
        }
        var site = op.Site ?? (ctx.Registry.ServedSites.Count == 1 ? ctx.Registry.ServedSites[0].Id
            : throw Fail.Usage(UsageReason.BadInput, "This host serves more than one site.", $"Name the site: {ctx.ServedSiteIds}."));
        if (type.SingletonKey is not null && string.IsNullOrWhiteSpace(op.Key))
        {
            throw Fail.Usage(UsageReason.BadInput, $"A {type.Key} is named by its '{type.SingletonKey}'; send it as 'key'.");
        }
        // A site the actor doesn't read is answered as one without the singleton.
        var found = ctx.ReadsEverySite || ctx.Actor.ReadsSite(site)
            ? await ctx.Content.FindSingletonAsync(type.Key, site, type.SingletonKey is null ? "" : op.Key!.Trim(), ct).ConfigureAwait(false)
            : null;
        var id = found
            ?? throw Fail.NotFound(NotFoundReason.Singleton, $"The site '{site}' has no {type.Key}{(op.Key is null ? "" : $" '{op.Key}'")} yet.",
                "Create it with entries.create (it can't be deleted afterwards).");
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, layer: op.Changeset).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale);
        return await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
    }
}
