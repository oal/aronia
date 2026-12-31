using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Live;

/// <summary>
/// Records an agent's presence from its successful writes (docs/spec/13-admin.md#presence): one row per entry, locale
/// and changeset of the entry events an operation emitted, for at most <see cref="MaxEntries"/> entries per
/// transaction, and notifies the presence channel when a row is new or had lapsed. Dry runs, reads, refused calls and
/// replays never reach this (see <see cref="OperationExecutor"/>).
/// </summary>
public static class AgentPresence
{
    /// <summary>How many entries one transaction's agent presence can cover (a plan over many entries shows the first).</summary>
    public const int MaxEntries = 50;

    public static async ValueTask RecordAsync(OperationContext ctx, CancellationToken ct)
    {
        if (!ctx.Live.Enabled || !ctx.Actor.Agent)
        {
            return;
        }
        var targets = ctx.Events
            .Where(e => e.EntryId is not null && e.Type.StartsWith("entry.", StringComparison.Ordinal))
            .Select(e => (Entry: e.EntryId!.Value, Changeset: e.ChangesetId, Locale: LocaleOf(e)))
            .Distinct()
            .OrderBy(t => t.Entry).ThenBy(t => t.Changeset).ThenBy(t => t.Locale, StringComparer.Ordinal)
            .Where((_, index) => index < MaxEntries)
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }
        var holder = Presence.HolderOf(ctx.Actor);
        var actor = ctx.Actor.ToRef();
        var fresh = false;
        foreach (var (entry, changeset, locale) in targets)
        {
            var row = new PresenceRow(entry, locale, changeset, holder, actor, true, ctx.Now, ctx.Now + ctx.Live.AgentPresence);
            if (await ctx.Content.ReportPresenceAsync(row, ctx.Now, ct).ConfigureAwait(false))
            {
                fresh = true;
            }
        }
        if (fresh)
        {
            await ctx.Session.Platform.NotifyAsync(WakeChannels.Presence, ct).ConfigureAwait(false);
        }
    }

    private static string LocaleOf(EventRecord e) =>
        e.Payload["locale"] is JsonValue value && value.TryGetValue<string>(out var locale) ? locale : "";
}
