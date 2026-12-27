using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// What of an entry was live just before a changeset published and once it had (M24-B, ADR 0037): each part's live version on both
/// sides, replayed from the entry's publication events in log order (published, unpublished, deleted, restored). The log orders two
/// publishes at the same instant, and records what a version's parents don't: a part taken down before the changeset published it
/// again, or an entry deleted before it restored it.
/// </summary>
internal static class PublicationHistory
{
    /// <summary>A part's key on both sides: its locale, or the empty string for the invariant part.</summary>
    public static string Key(PartState part) => part.IsInvariant ? "" : part.Locale;

    /// <summary>
    /// The live version of each part (by <see cref="Key"/>) just before <paramref name="changeset"/>'s publish (<c>Before</c>) and right
    /// after it (<c>After</c>), for each of <paramref name="entries"/> the log has the changeset's publication events for. One without
    /// them (the log pruned, or a database the changeset came to without them) isn't in the answer.
    /// </summary>
    public static async ValueTask<Dictionary<Guid, (Dictionary<string, Guid> Before, Dictionary<string, Guid> After)>> SidesAsync(OperationContext ctx, Guid changeset,
        IReadOnlyCollection<Guid> entries, CancellationToken ct)
    {
        var events = await ctx.Content.GetPublicationEventsAsync(entries, ct).ConfigureAwait(false);
        var sides = new Dictionary<Guid, (Dictionary<string, Guid>, Dictionary<string, Guid>)>();
        foreach (var group in events.GroupBy(e => e.EntryId))
        {
            var list = group.OrderBy(e => e.Position).ToList();
            var first = list.FindIndex(e => e.ChangesetId == changeset);
            if (first < 0)
            {
                continue;
            }
            var last = list.FindLastIndex(e => e.ChangesetId == changeset);
            var live = new Dictionary<string, Guid>(StringComparer.Ordinal);
            for (var i = 0; i < first; i++)
            {
                Apply(live, list[i]);
            }
            var before = new Dictionary<string, Guid>(live, StringComparer.Ordinal);
            for (var i = first; i <= last; i++)
            {
                Apply(live, list[i]);
            }
            sides[group.Key] = (before, live);
        }
        return sides;
    }

    private static void Apply(Dictionary<string, Guid> live, PublicationEventRow e)
    {
        switch (e.Type)
        {
            case "entry.published":
                foreach (var part in EventPayloads.Items(e.Payload["parts"]).OfType<JsonObject>())
                {
                    if (EventPayloads.Id(part["version"]) is { } id)
                    {
                        live[EventPayloads.Text(part["locale"]) ?? ""] = id;
                    }
                }
                break;
            case "entry.unpublished":
                foreach (var part in EventPayloads.Items(e.Payload["parts"]))
                {
                    live.Remove(EventPayloads.Text(part) ?? "");
                }
                break;
            case "entry.deleted":
            case "entry.restored":
                // Deleting takes every part down; restoring brings the entry back without publishing it.
                live.Clear();
                break;
        }
    }
}
