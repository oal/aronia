using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// An entry's history in one language as the moments it was saved or published at (docs/spec/03-content-model.md#history): a
/// version holds one part, and one save or publish makes a version of each part it changed. Each moment has the versions that
/// together are the entry as it was then, and where no version holds what another part was then, says so and leaves it out.
/// </summary>
internal static class WholeHistory
{
    /// <summary>How many more of a part's versions are read at a time when the one a moment had is further back than its page.</summary>
    private const int Further = 100;

    /// <summary>What one save or publish made: a version of a part or of both, the language's first.</summary>
    private sealed record Moment(List<VersionRow> Made)
    {
        public VersionRow First => Made[0];

        /// <summary>The older of its versions in the list's order: the page after this moment starts below it.</summary>
        public VersionRow Last => Made.MinBy(Position)!;
    }

    private static (DateTimeOffset, int, Guid) Position(VersionRow v) => (v.CreatedAt, v.Number, v.Id);

    /// <summary>
    /// A page of moments, newest first, and the version the next page starts below (null on the last page).
    /// <paramref name="locale"/> is null for a type whose parts are one.
    /// </summary>
    public static async ValueTask<(IReadOnlyList<VersionSummary> Items, VersionRow? More)> ListAsync(OperationContext ctx, LoadedEntry loaded, string? locale, string? kind,
        Guid? layer, (DateTimeOffset, int, Guid)? after, int limit, CancellationToken ct)
    {
        var entry = loaded.Entry.Id;
        var audience = Changesets.ChangesetAccess.AudienceOf(ctx.Actor);
        string[] parts = !loaded.Type.HasVariants || locale is null or PartRow.Invariant ? [PartRow.Invariant] : [locale, PartRow.Invariant];
        var lines = new Dictionary<string, Line>(StringComparer.Ordinal);
        var rows = new List<VersionRow>();
        foreach (var part in parts)
        {
            // Each moment on the page has at most one version of a part, so one more than the page also has every partner.
            var page = await ctx.Content.ListVersionsAsync(entry, part, kind, layer, after, limit + 1, ct, audience).ConfigureAwait(false);
            rows.AddRange(page);
            lines[part] = kind is null && layer is null ? new Line(ctx, entry, part, audience, [.. page], page.Count <= limit) : new Line(ctx, entry, part, audience, [], false);
        }
        var moments = Moments(rows);
        var shown = moments.Take(limit).ToList();
        // What a version stood beside was recorded with it. For a publish from before that, the times say it; for a draft nothing else does.
        var beside = shown.ToDictionary(m => m, m => m.Made.Select(v => v.Beside).FirstOrDefault(o => o is not null));
        var others = beside.Values.OfType<JsonObject>().SelectMany(o => o).Where(o => parts.Contains(o.Key)).Select(o => o.Value).OfType<JsonValue>().ToList();
        var published = (await ctx.Content.GetVersionsAsync([.. others.Where(IsVersion).Select(o => Guid.Parse((string)o!)).Distinct()], ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
        var checkpoints = await ctx.Content.GetCheckpointsOfDraftsAsync(entry, [.. others.Where(o => !IsVersion(o)).Select(o => (long)o).Distinct()], ct).ConfigureAwait(false);
        var drafts = others.Count > 0 ? await ctx.Content.GetDraftsAsync(entry, ct).ConfigureAwait(false) : [];

        var wholes = new List<(Moment Moment, List<(VersionRow Version, bool Made, VersionRow? Before)> Parts, bool Known)>();
        foreach (var moment in shown)
        {
            var whole = new List<(VersionRow, bool, VersionRow?)>();
            var known = true;
            foreach (var version in moment.Made)
            {
                whole.Add((version, true, await lines[version.Locale].BeforeAsync(moment.First, version, ct).ConfigureAwait(false)));
            }
            foreach (var part in parts.Where(p => moment.Made.All(v => v.Locale != p)))
            {
                VersionRow? then = null;
                if (beside[moment] is null && moment.First.Kind == VersionRow.Published)
                {
                    then = await lines[part].PublishedAtAsync(moment.First.CreatedAt, ct).ConfigureAwait(false);
                }
                else if (beside[moment] is not { } stood)
                {
                    known = false;
                }
                else if (stood[part] is JsonValue state)
                {
                    then = IsVersion(state) ? published.GetValueOrDefault(Guid.Parse((string)state!))
                        : checkpoints.FirstOrDefault(v => v.Locale == part && v.ChangesetId == moment.First.ChangesetId && v.DraftRevision == (long)state);
                    known &= then is not null || (!IsVersion(state) && drafts.Any(d => d.Locale == part && d.ChangesetId == moment.First.ChangesetId && d.Revision == (long)state && d.Beside is not null));
                }
                if (then is not null)
                {
                    whole.Add((then, false, null));
                }
            }
            wholes.Add((moment, whole, known));
        }

        // The rows come without their values: read together, those of what was made and what it replaced.
        var ids = wholes.SelectMany(w => w.Parts).Where(p => p.Made).SelectMany(p => new[] { p.Version.Id, p.Before?.Id }).OfType<Guid>().Distinct().ToList();
        var values = (await ctx.Content.GetVersionsAsync(ids, ct).ConfigureAwait(false)).ToDictionary(v => v.Id, v => Checkpoints.ReadFields(ctx, loaded.Type, v, defaults: true));
        var current = loaded.AllParts.Select(p => p.Part.PublishedVersionId).OfType<Guid>().ToHashSet();
        var names = await ActorNames.LoadAsync(ctx, shown.Select(m => m.First.Actor.Id), ct).ConfigureAwait(false);
        IReadOnlyList<string> Changed(VersionRow version, VersionRow? before)
        {
            var schema = loaded.Type.Part(version.Locale == PartRow.Invariant);
            return values.TryGetValue(version.Id, out var now)
                ? [.. schema.ChangedFields(now, before is not null && values.TryGetValue(before.Id, out var was) ? was : schema.CreateDefaults())]
                : [];
        }
        return ([.. wholes.Select(w => Checkpoints.Summary(w.Moment.First, current, names) with
        {
            Whole = [.. w.Parts.Select(p => new WholeVersion(p.Version.Id, p.Version.Number, p.Version.Locale == PartRow.Invariant ? null : p.Version.Locale,
                current.Contains(p.Version.Id), p.Made, p.Made && p.Before is null, p.Made ? Changed(p.Version, p.Before) : []))],
            WholeKnown = w.Known,
        })], moments.Count > limit ? shown[^1].Last : null);
    }

    private static bool IsVersion(JsonValue state) => state.GetValueKind() == JsonValueKind.String;

    /// <summary>Whether two versions of one moment were the entry's at one time, as far as was recorded.</summary>
    private static bool Stood(VersionRow a, VersionRow b) =>
        a.Beside is not { } beside || (b.Kind == VersionRow.Published
            ? beside[b.Locale] is JsonValue published && IsVersion(published) && Guid.Parse((string)published!) == b.Id
            : b.DraftRevision is not { } revision || (beside[b.Locale] is JsonValue draft && !IsVersion(draft) && (long)draft == revision));

    /// <summary>The versions one save or publish made, together: the same time, kind, reason, layer, note and actor, at most one of each part.</summary>
    private static List<Moment> Moments(IEnumerable<VersionRow> rows)
    {
        var moments = new List<Moment>();
        foreach (var same in rows.GroupBy(v => (v.CreatedAt, v.Kind, v.Reason, v.ChangesetId, v.Note, v.Actor.Kind, v.Actor.Id, v.Actor.Client)))
        {
            var open = new List<Moment>();
            foreach (var version in same.OrderByDescending(Position))
            {
                if (open.FirstOrDefault(m => m.Made.All(v => v.Locale != version.Locale && Stood(v, version) && Stood(version, v))) is { } moment)
                {
                    moment.Made.Add(version);
                    moment.Made.Sort((a, b) => (a.Locale == PartRow.Invariant).CompareTo(b.Locale == PartRow.Invariant));
                }
                else
                {
                    open.Add(new Moment([version]));
                }
            }
            moments.AddRange(open);
        }
        return [.. moments.OrderByDescending(m => Position(m.Last))];
    }

    /// <summary>One part's versions, newest first, read further back when asked.</summary>
    private sealed class Line(OperationContext ctx, Guid entry, string part, ChangesetAudience? audience, List<VersionRow> known, bool complete)
    {
        private bool _complete = complete;

        /// <summary>What was published of the part then.</summary>
        public ValueTask<VersionRow?> PublishedAtAsync(DateTimeOffset at, CancellationToken ct) => NewestAsync(v => v.Kind == VersionRow.Published && v.CreatedAt <= at, ct);

        /// <summary>
        /// The version <paramref name="made"/> is told apart from, in the layer of <paramref name="moment"/>: for a publish what was
        /// published before it, for a checkpoint its draft's own one before or what was published.
        /// </summary>
        public async ValueTask<VersionRow?> BeforeAsync(VersionRow moment, VersionRow made, CancellationToken ct)
        {
            var own = moment.Kind == VersionRow.Checkpoint
                ? await NewestAsync(v => v.Number < made.Number && v.Kind == VersionRow.Checkpoint && v.ChangesetId == moment.ChangesetId, ct).ConfigureAwait(false)
                : null;
            // A discarded draft is gone: what it held isn't what the part had afterwards.
            own = own is { Reason: CheckpointReasons.Discard } && own.CreatedAt < moment.CreatedAt ? null : own;
            if (own is not null && moment.ChangesetId is not null)
            {
                return own;
            }
            var published = await NewestAsync(v => v.Number < made.Number && v.Kind == VersionRow.Published, ct).ConfigureAwait(false);
            return own is null || (published is not null && published.Number > own.Number) ? published : own;
        }

        private async ValueTask<VersionRow?> NewestAsync(Func<VersionRow, bool> which, CancellationToken ct)
        {
            for (var at = 0; ;)
            {
                for (; at < known.Count; at++)
                {
                    if (which(known[at]))
                    {
                        return known[at];
                    }
                }
                if (_complete)
                {
                    return null;
                }
                var more = await ctx.Content.ListVersionsAsync(entry, part, null, null, known.Count == 0 ? null : Position(known[^1]), Further, ct, audience).ConfigureAwait(false);
                known.AddRange(more);
                _complete = more.Count < Further;
            }
        }
    }
}
