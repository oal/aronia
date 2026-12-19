using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// An entry's original publish time (docs/spec/03-content-model.md#original-publish-time): content brought in from
/// elsewhere (an import, a seed) may keep the time it was first published there. The entry is created with it
/// (<see cref="EntryRow.OriginalPublishedAt"/>), and its first publish records it as its parts' <c>firstPublishedAt</c>
/// and <c>publishedAt</c>; later publishes record their own moment. Nothing that orders or delivers changes reads it:
/// the event log, the change feed, webhooks and cache tags keep the moment the entry really published.
/// </summary>
internal static class OriginalPublishTimes
{
    /// <summary>Refuses a time after now: a time to come would be a schedule that listings hide, not a publish time.</summary>
    public static DateTimeOffset Check(OperationContext ctx, DateTimeOffset at, string path)
    {
        if (at > ctx.Now)
        {
            throw Fail.Usage(UsageReason.BadInput,
                $"publishedAt is {at:O}, which is later than now: an original publish time is when the content was first published elsewhere.",
                "Give a time in the past, or schedule a changeset to publish it later (changesets.schedule).",
                [new ProblemError(path, "badInput", "Must not be later than now")]);
        }
        // As the database keeps it (microseconds), so the time a plan gives compares equal once stored.
        var utc = at.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % (TimeSpan.TicksPerMillisecond / 1000)));
    }

    /// <summary>The time a publish records for the entry's parts: its original publish time while it was never published, else now.</summary>
    public static DateTimeOffset For(OperationContext ctx, LoadedEntry before) =>
        before.Entry.OriginalPublishedAt is { } at && NeverPublished(before) ? at : ctx.Now;

    private static bool NeverPublished(LoadedEntry loaded) => loaded.AllParts.All(p => p.Part.FirstPublishedAt is null);

    /// <summary>
    /// A plan's create step giving an entry that exists a publish time. For one published already it must be the time it
    /// first published (applying the plan again changes nothing), else the step is refused, since only an entry's first
    /// publish takes one. For one never published it is recorded only when the plan's changeset created the entry (the
    /// time goes with it, and abandoning the changeset removes both); an entry outside the changeset (a shared draft)
    /// takes one only when it is created, so nothing outside the changeset's review changes. Returns whether it changed
    /// the entry.
    /// </summary>
    public static async ValueTask<bool> SetAsync(OperationContext ctx, Guid id, Guid changeset, DateTimeOffset at, string path, CancellationToken ct)
    {
        at = Check(ctx, at, path);
        var entry = await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false)
            ?? throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{id}'.");
        var parts = await ctx.Content.GetPartsAsync(id, ct).ConfigureAwait(false);
        var published = parts.Where(p => p.FirstPublishedAt is not null).Select(p => p.FirstPublishedAt!.Value).ToList();
        if (published.Count > 0)
        {
            var first = published.Min();
            if (first == at)
            {
                return false;
            }
            throw Fail.Usage(UsageReason.BadInput,
                $"The entry '{id}' was first published at {first:O}, so it can't take {at:O}: only an entry's first publish takes an original publish time.",
                $"Leave out publishedAt, or set it to {first:O}.",
                [new ProblemError(path, "badInput", "The entry was published already")]);
        }
        if (entry.OriginalPublishedAt == at)
        {
            return false;
        }
        if (entry.CreatedIn != changeset)
        {
            throw Fail.Usage(UsageReason.BadInput,
                $"The entry '{id}' exists outside the plan's changeset and was never published: an original publish time is given when an entry is created.",
                "Leave out publishedAt, or create the entry with it (a new key or id).",
                [new ProblemError(path, "badInput", "Only when the entry is created")]);
        }
        // Grant limits: content.backdate where the entry is, as its create asked.
        await EntryLimits.RequireAsync(ctx, id, changeset, [null], ct, [Access.Permissions.ContentBackdate]).ConfigureAwait(false);
        await ctx.Content.SetOriginalPublishedAtAsync(id, at, ct).ConfigureAwait(false);
        ctx.RecordSharedStateChange(id);
        return true;
    }
}
