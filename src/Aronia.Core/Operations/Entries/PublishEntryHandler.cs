using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Publishes an entry's shared drafts (the invariant part and the chosen variants) in one transaction through the
/// publishing pipeline (<see cref="Publisher"/>): validates the resulting published state, then writes the new versions,
/// the reference index, the placement, the routes, the published documents, rebased drafts and the event.
/// </summary>
internal sealed class PublishEntryHandler : IOperationHandler<PublishEntry, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(PublishEntry op, OperationContext ctx, CancellationToken ct)
    {
        // ADR 0019: changes to published state are serialised, and the lock is taken before validating.
        var until = op.PublishUntil?.ToUniversalTime();
        if (until is { } time)
        {
            time = time.AddTicks(-(time.Ticks % 10));
            if (time <= ctx.Now)
            {
                throw Fail.Usage(UsageReason.BadInput, "'publishUntil' must be in the future.", "Give a later time, or set it with entries.setPublishUntil.",
                    [new ProblemError("/publishUntil", "badInput", "Not in the future")]);
            }
            until = time;
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct).ConfigureAwait(false);

        var parts = ChooseParts(op, ctx, loaded, out var skipped);
        var untilChanges = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        if (until is { } at)
        {
            IReadOnlyList<string> targets = op.Locales is { Count: > 0 } locales
                ? [.. locales.Distinct(StringComparer.Ordinal)]
                : [PartRow.Invariant];
            foreach (var locale in targets)
            {
                var part = locale == PartRow.Invariant ? loaded.Invariant : loaded.Variant(locale)
                    ?? throw Fail.Usage(UsageReason.BadInput, $"The entry has no variant in '{locale}' to set an end time on.",
                        "Add it first with entries.addLocale.");
                if (part.PublishUntil != at)
                {
                    untilChanges[locale] = at;
                }
            }
        }
        if (parts.Count == 0 && untilChanges.Count == 0)
        {
            // Nothing to publish still answers only within the actor's grant limits (the pipeline checks the rest).
            await EntryLimits.RequireAsync(ctx, loaded, op.Locales is { Count: > 0 } asked
                ? [.. asked.Select(EntryLimits.LocaleOf), .. op.Invariant == true ? [(string?)null] : Array.Empty<string?>()]
                : EntryLimits.All(loaded), ct).ConfigureAwait(false);
            return new EntryWriteResult
            {
                Entry = await EntryLoader.BuildViewAsync(ctx, loaded, ViewLocale(ctx, loaded, op), ct).ConfigureAwait(false),
                Draft = null,
                Changes = [],
                Warnings = [new WriteWarning("nothingToPublish", null, "The chosen parts have no draft changes; they are already published."),
                    .. skipped.Select(MatchedWrites.SkippedLanguageWarning)],
                Links = new WriteLinks(null, null, await LiveUrlAsync(ctx, loaded, ct).ConfigureAwait(false)),
                Undo = null,
                Unchanged = true,
                DryRun = ctx.DryRun,
            };
        }

        // One pipeline for every change to published state: the after-state is computed first and validated as a whole
        // (with every scheduled changeset it could break), then written.
        var publication = (await Publisher.RunAsync(ctx, [new EntryPlan(loaded)
        {
            Publish = parts,
            PublishUntilChanges = untilChanges,
            SkippedCarried = skipped,
        }], ct).ConfigureAwait(false))[0];

        var after = publication.After;
        var routes = publication.Routes;
        var viewLocale = ViewLocale(ctx, after, op);
        var first = publication.Published.FirstOrDefault();
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, after, viewLocale, ct).ConfigureAwait(false),
            Draft = null,
            Changes = publication.Changes,
            Warnings = [],
            Links = new WriteLinks(null, null, routes.FirstOrDefault(r => r.Locale == (viewLocale ?? r.Locale))?.Path),
            Undo = null,
            Published = first is null ? null : new PublishInfo(first.Version, first.Number, [.. routes.Select(r => new RouteInfo(r.SiteId, r.Locale, r.Path))])
            {
                Parts = [.. publication.Published.Select(p => new PublishedPartInfo(p.Locale, p.Version, p.Number))],
                Locales = [.. Publishing.LiveKeys(ctx.Schema, after).Select(k => k.Locale)],
            },
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    /// <summary>
    /// The parts to publish: the invariant part (unless excluded) and the chosen variants (by default every variant with
    /// unpublished changes), each only when it has something to publish.
    /// </summary>
    private static List<PartState> ChooseParts(PublishEntry op, OperationContext ctx, LoadedEntry loaded, out List<PartState> skipped)
    {
        var parts = new List<PartState>();
        skipped = [];
        if (op.Invariant != false && loaded.Invariant.HasPending)
        {
            parts.Add(loaded.Invariant);
        }
        if (!loaded.Type.HasVariants)
        {
            foreach (var locale in op.Locales ?? [])
            {
                EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale);
            }
            return parts;
        }

        var locales = op.Locales ?? [.. loaded.Variants.Values.Where(v => v.HasPending).Select(v => v.Locale)];
        foreach (var locale in locales.Distinct(StringComparer.Ordinal))
        {
            EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale);
            var variant = loaded.Variant(locale)
                ?? throw Fail.Usage(UsageReason.BadInput, $"The entry has no variant in '{locale}' to publish.",
                    "Add it with entries.addLocale (or write to it with entries.update), then publish.");
            if (variant.HasPending)
            {
                if (variant.Draft is { CarriedOnly: true } && !MatchedWrites.LiveForPublish(loaded, variant, ctx.Now))
                {
                    skipped.Add(variant);
                    continue;
                }
                parts.Add(variant);
            }
        }
        return parts;
    }

    private static string? ViewLocale(OperationContext ctx, LoadedEntry loaded, PublishEntry op) =>
        loaded.Type.HasVariants
            ? op.Locales is { Count: > 0 } locales ? locales[0] : EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId)
            : null;

    private static async ValueTask<string?> LiveUrlAsync(OperationContext ctx, LoadedEntry loaded, CancellationToken ct)
    {
        if (loaded.Entry.SiteId is not { } siteId || ctx.Schema.FindSite(siteId) is not { } site)
        {
            return null;
        }
        return (await ctx.Content.GetCanonicalRouteAsync(siteId, site.DefaultLocale, loaded.Entry.Id, ct).ConfigureAwait(false))?.Path;
    }
}
