using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Sets or cancels when an entry (or chosen languages) stops being published. It belongs to the published entry
/// (docs/spec/03-content-model.md#publish-until): in a changeset it is recorded as a <c>publishUntil</c> change and applied
/// when the changeset publishes; in the shared draft it changes published state through <see cref="Publisher"/>, needs
/// <c>content.publish</c> and the approval a publish does, and makes no version.
/// </summary>
internal sealed class SetPublishUntilHandler : IOperationHandler<SetPublishUntil, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(SetPublishUntil op, OperationContext ctx, CancellationToken ct)
    {
        var until = op.PublishUntil?.ToUniversalTime();
        if (until is { } time)
        {
            time = time.AddTicks(-(time.Ticks % 10));
            if (time <= ctx.Now)
            {
                throw Fail.Usage(UsageReason.BadInput, "'publishUntil' must be in the future.", "Give a later time, or null to cancel the time.",
                    [new ProblemError("/publishUntil", "badInput", "Not in the future")]);
            }
            until = time;
        }
        if (ChangeRecording.Recorded(ctx, op.Changeset, op.Target))
        {
            return await RecordAsync(ctx, op, until, ct).ConfigureAwait(false);
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct).ConfigureAwait(false);
        var locales = TargetLocales(ctx, loaded, op.Locales);
        var changes = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            var part = PartOf(loaded, locale);
            if (part.PublishUntil != until)
            {
                changes[locale] = until;
            }
        }
        var viewLocale = loaded.Type.HasVariants ? (op.Locales is { Count: > 0 } asked ? asked[0] : EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId)) : null;
        if (changes.Count == 0)
        {
            return Unchanged(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, viewLocale, ct).ConfigureAwait(false), WriteTarget.Shared);
        }
        // Grant limits: content.publish where the entry is, in the parts changed (ADR 0033).
        await EntryLimits.RequireAsync(ctx, loaded, [.. locales.Select(l => l == PartRow.Invariant ? (string?)null : l)], ct).ConfigureAwait(false);
        var publication = (await Publisher.RunAsync(ctx, [new EntryPlan(loaded) { PublishUntilChanges = changes }], ct).ConfigureAwait(false))[0];
        var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, viewLocale, ct).ConfigureAwait(false), unchanged: false);
    }

    private static async ValueTask<EntryWriteResult> RecordAsync(OperationContext ctx, SetPublishUntil op, DateTimeOffset? until, CancellationToken ct)
    {
        var resolved = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var changeset = resolved.Changeset ?? throw new InvalidOperationException("A recorded end-time change needs a changeset.");
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: changeset.Id).ConfigureAwait(false);
        var locales = TargetLocales(ctx, loaded, op.Locales);
        var existing = (await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false))
            .Where(c => c.ChangesetId == changeset.Id && c.Kind == ChangeKinds.PublishUntil)
            .ToDictionary(c => c.Locale ?? PartRow.Invariant, c => EntryLoader.ParsePublishUntil(c.Payload), StringComparer.Ordinal);
        var next = new Dictionary<string, DateTimeOffset?>(existing, StringComparer.Ordinal);
        var changed = new List<string>();
        foreach (var locale in locales)
        {
            var stored = PartOf(loaded, locale).Part.PublishUntil;
            var nextHas = stored != until;
            var hadHas = existing.TryGetValue(locale, out var had);
            if (hadHas != nextHas || (nextHas && had != until))
            {
                changed.Add(locale);
            }
            if (nextHas)
            {
                next[locale] = until;
            }
            else
            {
                next.Remove(locale);
            }
        }
        var viewLocale = loaded.Type.HasVariants ? (op.Locales is { Count: > 0 } asked ? asked[0] : EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId)) : null;
        if (changed.Count == 0)
        {
            return Unchanged(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, viewLocale, ct).ConfigureAwait(false), WriteTarget.For(changeset));
        }
        await EntryLimits.RequireAsync(ctx, loaded, [.. locales.Select(l => l == PartRow.Invariant ? (string?)null : l)], ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesAsync(changeset.Id, loaded.Entry.Id, ChangeKinds.PublishUntil, ct).ConfigureAwait(false);
        foreach (var (locale, time) in next.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var payload = new JsonObject
            {
                ["publishUntil"] = time is { } at ? at.ToString("O", CultureInfo.InvariantCulture) : null,
            };
            await ctx.Content.InsertChangeAsync(new ChangeRow(changeset.Id, loaded.Entry.Id, locale == PartRow.Invariant ? null : locale, ChangeKinds.PublishUntil,
                payload, ctx.Now, ctx.Actor.ToRef()), ct).ConfigureAwait(false);
        }
        foreach (var locale in changed)
        {
            ctx.Emit(EventTypes.ChangesetChangeAdded, loaded.Entry.Id, changeset.Id,
                new ChangesetChangePayload(loaded.Entry.Id, ChangeKinds.PublishUntil, locale == PartRow.Invariant ? null : locale),
                AroniaJson.Context.ChangesetChangePayload);
        }
        var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: changeset.Id).ConfigureAwait(false);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, viewLocale, ct).ConfigureAwait(false), unchanged: false, target: WriteTarget.For(changeset));
    }

    internal static List<string> TargetLocales(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string>? locales)
    {
        if (locales is null)
        {
            return [PartRow.Invariant];
        }
        if (!loaded.Type.HasVariants)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{loaded.Type.Key}' has no localized fields, so it has no variants whose time to set.", "Leave out 'locales' to set the whole entry's time.");
        }
        if (locales.Count == 0)
        {
            throw Fail.Usage(UsageReason.BadInput, "'locales' can't be empty.", "Leave out 'locales' to set the whole entry's time.");
        }
        var result = new List<string>();
        foreach (var locale in locales.Distinct(StringComparer.Ordinal))
        {
            EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale);
            if (loaded.Variant(locale) is null)
            {
                throw Fail.Usage(UsageReason.BadInput, $"The entry has no variant in '{locale}'.", "Add it first with entries.addLocale, or set another language's time.");
            }
            result.Add(locale);
        }
        return result;
    }

    private static PartState PartOf(LoadedEntry loaded, string locale) =>
        locale == PartRow.Invariant ? loaded.Invariant : loaded.Variant(locale)
            ?? throw Fail.Usage(UsageReason.BadInput, $"The entry has no variant in '{locale}'.", "Add it first with entries.addLocale.");

    private static EntryWriteResult Unchanged(OperationContext ctx, EntryView view, WriteTarget target) =>
        Unpublishing.Result(ctx, view, unchanged: true, [new WriteWarning("nothingToChange", null, "The entry already has that end time.")], target);
}
