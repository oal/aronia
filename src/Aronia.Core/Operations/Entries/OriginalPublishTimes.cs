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
        return at.ToUniversalTime();
    }

    /// <summary>The time a publish records for the entry's parts: its original publish time while it was never published, else now.</summary>
    public static DateTimeOffset For(OperationContext ctx, LoadedEntry before) =>
        before.Entry.OriginalPublishedAt is { } at && NeverPublished(before) ? at : ctx.Now;

    private static bool NeverPublished(LoadedEntry loaded) => loaded.AllParts.All(p => p.Part.FirstPublishedAt is null);

    /// <summary>
    /// A plan's create step giving an entry that exists a publish time: recorded while the entry was never published; the
    /// same time it published with changes nothing; any other is refused, since only an entry's first publish takes one.
    /// Returns whether it changed the entry.
    /// </summary>
    public static async ValueTask<bool> SetAsync(OperationContext ctx, Guid id, DateTimeOffset at, string path, CancellationToken ct)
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
        await ctx.Content.SetOriginalPublishedAtAsync(id, at, ct).ConfigureAwait(false);
        return true;
    }
}
