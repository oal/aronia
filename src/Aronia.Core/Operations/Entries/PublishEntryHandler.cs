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
        if (op.With is { } others)
        {
            return await TogetherAsync(op, until, [.. others.Select(e => e.Id).Where(id => id != op.Entry.Id).Distinct()], ctx, ct).ConfigureAwait(false);
        }
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct).ConfigureAwait(false);

        var parts = ChooseParts(op, ctx, loaded, out var skipped);
        var untilChanges = UntilChanges(ctx, until, op, loaded);
        if (parts.Count == 0 && untilChanges.Count == 0)
        {
            // Nothing to publish still answers only within the actor's grant limits (the pipeline checks the rest).
            await EntryLimits.RequireAsync(ctx, loaded, Asked(op, loaded), ct).ConfigureAwait(false);
            var nothing = await NothingAsync(op, ctx, loaded, ct).ConfigureAwait(false);
            return skipped.Count == 0 ? nothing : nothing with
            {
                Warnings = [.. nothing.Warnings, .. skipped.Select(MatchedWrites.SkippedLanguageWarning)],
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
        return await PublishedAsync(op, ctx, publication, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes the entry and those <c>with</c> it, judged against one future state as a changeset's entries are: the pipeline writes
    /// them all or none. The problems of every entry are collected, and each error names its entry (<see cref="PublishRefusal"/>).
    /// </summary>
    private static async ValueTask<EntryWriteResult> TogetherAsync(PublishEntry op, DateTimeOffset? until, IReadOnlyList<Guid> with, OperationContext ctx, CancellationToken ct)
    {
        EntryLoader.RefuseVersion(op.Entry);
        List<Guid> ids = [op.Entry.Id, .. with];
        var loaded = await EntryLoader.LoadSharedAsync(ctx, ids, ct).ConfigureAwait(false);
        var problems = new List<ChangesetProblem>();
        var plans = new List<EntryPlan>();
        var nothing = new List<(LoadedEntry, IReadOnlyList<string?>)>();
        var skippedWarnings = new List<WriteWarning>();
        foreach (var id in ids)
        {
            if (!loaded.TryGetValue(id, out var entry))
            {
                problems.Add(new ChangesetProblem(id, EntryLoader.NoEntry(id).Problem));
                continue;
            }
            var own = id == op.Entry.Id;
            List<PartState> parts;
            List<PartState> skippedParts;
            if (own)
            {
                parts = ChooseParts(op, ctx, entry, out skippedParts);
            }
            else
            {
                (parts, skippedParts) = MatchedWrites.SplitForPublish(entry, entry.AllParts.Where(p => p.HasPending), ctx.Now);
            }
            skippedWarnings.AddRange(skippedParts.Select(MatchedWrites.SkippedLanguageWarning));
            // The end time is the entry's alone, as its languages are.
            var untilChanges = own ? UntilChanges(ctx, until, op, entry) : [];
            if (parts.Count > 0 || untilChanges.Count > 0)
            {
                plans.Add(new EntryPlan(entry) { Publish = parts, PublishUntilChanges = untilChanges, SkippedCarried = skippedParts });
            }
            else
            {
                nothing.Add((entry, own ? Asked(op, entry) : EntryLimits.All(entry)));
            }
        }
        problems.AddRange((await EntryLimits.RefusedAsync(ctx, nothing, ct).ConfigureAwait(false)).Select(r => new ChangesetProblem(r.Entry, r.Refusal)));
        var publications = plans.Count == 0 ? [] : await Publisher.RunAsync(ctx, plans, ct, problems: problems).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            throw PublishRefusal.Of(ctx, problems, ids);
        }

        var published = publications.ToDictionary(p => p.EntryId);
        var result = published.TryGetValue(op.Entry.Id, out var first)
            ? await PublishedAsync(op, ctx, first, ct).ConfigureAwait(false)
            : await NothingAsync(op, ctx, loaded[op.Entry.Id], ct).ConfigureAwait(false);
        return result with
        {
            With = [.. with.Select(id => published.TryGetValue(id, out var p)
                ? new PublishedWith(id, p.After.Entry.Type, InfoOf(ctx, p), p.Changes, false)
                : new PublishedWith(id, loaded[id].Entry.Type, null, [], true))],
            Unchanged = published.Count == 0,
            Warnings = [.. result.Warnings, .. skippedWarnings],
        };
    }

    /// <summary>
    /// The parts whose end time the publish changes. <c>publishUntilLocales</c> chooses them when given (an empty list is
    /// the whole entry, its invariant part); otherwise the publish's chosen languages, or the whole entry when none are chosen.
    /// </summary>
    private static Dictionary<string, DateTimeOffset?> UntilChanges(OperationContext ctx, DateTimeOffset? until, PublishEntry op, LoadedEntry loaded) =>
        UntilChanges(ctx, until, op.Locales, op.PublishUntilLocales, loaded);

    private static Dictionary<string, DateTimeOffset?> UntilChanges(OperationContext ctx, DateTimeOffset? until, IReadOnlyList<string>? locales,
        IReadOnlyList<string>? untilLocales, LoadedEntry loaded)
    {
        var changes = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        if (until is not { } at)
        {
            return changes;
        }
        IReadOnlyList<string> targets = untilLocales is { Count: > 0 }
            ? SetPublishUntilHandler.TargetLocales(ctx, loaded, untilLocales)
            : UntilTargets(locales, untilLocales);
        foreach (var locale in targets)
        {
            var part = locale == PartRow.Invariant ? loaded.Invariant : loaded.Variant(locale)
                ?? throw Fail.Usage(UsageReason.BadInput, $"The entry has no variant in '{locale}' to set an end time on.",
                    "Add it first with entries.addLocale.");
            if (part.PublishUntil != at)
            {
                changes[locale] = at;
            }
        }
        return changes;
    }

    /// <summary>The parts an end time goes on: <c>publishUntilLocales</c> when given (an empty list is the whole entry), else the chosen languages, else the whole entry.</summary>
    private static IReadOnlyList<string> UntilTargets(IReadOnlyList<string>? locales, IReadOnlyList<string>? untilLocales) => untilLocales switch
    {
        { Count: > 0 } named => [.. named.Distinct(StringComparer.Ordinal)],
        not null => [PartRow.Invariant],
        null when locales is { Count: > 0 } chosen => [.. chosen.Distinct(StringComparer.Ordinal)],
        _ => [PartRow.Invariant],
    };

    /// <summary>The locales the entry's own publish asks about, for grant limits.</summary>
    private static IReadOnlyList<string?> Asked(PublishEntry op, LoadedEntry loaded)
    {
        if (op.Locales is not { Count: > 0 } asked)
        {
            return EntryLimits.All(loaded);
        }
        List<string?> locales = [.. asked.Select(EntryLimits.LocaleOf)];
        if (op.Invariant == true)
        {
            locales.Add(null);
        }
        if (op.PublishUntil is not null)
        {
            locales.AddRange(UntilTargets(op.Locales, op.PublishUntilLocales).Select(EntryLimits.LocaleOf));
        }
        return [.. locales.Distinct()];
    }

    private static async ValueTask<EntryWriteResult> NothingAsync(PublishEntry op, OperationContext ctx, LoadedEntry loaded, CancellationToken ct) => new()
    {
        Entry = await EntryLoader.BuildViewAsync(ctx, loaded, ViewLocale(ctx, loaded, op), ct).ConfigureAwait(false),
        Draft = null,
        Changes = [],
        Warnings = [new WriteWarning("nothingToPublish", null, "The chosen parts have no draft changes; they are already published.")],
        Links = new WriteLinks(null, null, await LiveUrlAsync(ctx, loaded, ct).ConfigureAwait(false)),
        Undo = null,
        Unchanged = true,
        DryRun = ctx.DryRun,
    };

    private static async ValueTask<EntryWriteResult> PublishedAsync(PublishEntry op, OperationContext ctx, EntryPublication publication, CancellationToken ct)
    {
        var after = publication.After;
        var routes = publication.Routes;
        var viewLocale = ViewLocale(ctx, after, op);
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, after, viewLocale, ct).ConfigureAwait(false),
            Draft = null,
            Changes = publication.Changes,
            Warnings = [],
            Links = new WriteLinks(null, null, routes.FirstOrDefault(r => r.Locale == (viewLocale ?? r.Locale))?.Path),
            Undo = null,
            Published = InfoOf(ctx, publication),
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    /// <summary>The versions the publish made; null when it only changed the end time, which makes none.</summary>
    private static PublishInfo? InfoOf(OperationContext ctx, EntryPublication publication)
    {
        if (publication.Published.Count == 0)
        {
            return null;
        }
        var first = publication.Published[0];
        return new PublishInfo(first.Version, first.Number, [.. publication.Routes.Select(r => new RouteInfo(r.SiteId, r.Locale, r.Path))])
        {
            Parts = [.. publication.Published.Select(p => new PublishedPartInfo(p.Locale, p.Version, p.Number))],
            Locales = [.. Publishing.LiveKeys(ctx.Schema, publication.After).Select(k => k.Locale)],
        };
    }

    /// <summary>
    /// The parts to publish: the invariant part (unless excluded) and the chosen variants (by default every variant with
    /// unpublished changes), each only when it has something to publish.
    /// </summary>
    private static List<PartState> ChooseParts(PublishEntry op, OperationContext ctx, LoadedEntry loaded, out List<PartState> skipped) =>
        ChooseParts(op.Locales, op.Invariant, ctx, loaded, out skipped);

    /// <summary>
    /// The parts to publish (or validate): the invariant part (unless excluded) and the chosen variants (by default every
    /// variant with unpublished changes), each only when it has something to publish.
    /// </summary>
    internal static List<PartState> ChooseParts(IReadOnlyList<string>? locales, bool? invariant, OperationContext ctx, LoadedEntry loaded, out List<PartState> skipped)
    {
        var pending = new List<PartState>();
        if (invariant != false && loaded.Invariant.HasPending)
        {
            pending.Add(loaded.Invariant);
        }
        if (!loaded.Type.HasVariants)
        {
            foreach (var locale in locales ?? [])
            {
                EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale);
            }
            skipped = [];
            return pending;
        }

        var chosen = locales ?? [.. loaded.Variants.Values.Where(v => v.HasPending).Select(v => v.Locale)];
        foreach (var locale in chosen.Distinct(StringComparer.Ordinal))
        {
            EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale);
            var variant = loaded.Variant(locale)
                ?? throw Fail.Usage(UsageReason.BadInput, $"The entry has no variant in '{locale}' to publish.",
                    "Add it with entries.addLocale (or write to it with entries.update), then publish.");
            if (variant.HasPending)
            {
                pending.Add(variant);
            }
        }
        var (parts, skippedParts) = MatchedWrites.SplitForPublish(loaded, pending, ctx.Now);
        skipped = skippedParts;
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
