using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// An entry's history in one language as the moments it was saved or published at (docs/spec/03-content-model.md#history): a
/// version holds one part, and one save or publish makes a version of each part it changed. Each moment has the versions that
/// together are the entry as it was then.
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
        var drafts = shown.Any(m => m.First.Kind == VersionRow.Checkpoint) ? await ctx.Content.GetDraftsAsync(entry, ct).ConfigureAwait(false) : [];

        var wholes = new List<(Moment Moment, List<(VersionRow Version, bool Made, VersionRow? Before)> Parts)>();
        foreach (var moment in shown)
        {
            var whole = new List<(VersionRow, bool, VersionRow?)>();
            foreach (var version in moment.Made)
            {
                whole.Add((version, true, await lines[version.Locale].AtAsync(moment.First, version, ct).ConfigureAwait(false)));
            }
            foreach (var part in parts.Where(p => moment.Made.All(v => v.Locale != p)))
            {
                var then = await lines[part].AtAsync(moment.First, null, ct).ConfigureAwait(false);
                // Written before this checkpoint and not since, and in no version yet: the draft still has it as it was.
                var stands = moment.First.Kind == VersionRow.Checkpoint && drafts.Any(d => d.ChangesetId == moment.First.ChangesetId && d.Locale == part &&
                    d.UpdatedAt <= moment.First.CreatedAt && (then is null || then.CreatedAt < d.UpdatedAt));
                if (then is not null && !stands)
                {
                    whole.Add((then, false, null));
                }
            }
            wholes.Add((moment, whole));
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
        })], moments.Count > limit ? shown[^1].Last : null);
    }

    /// <summary>The versions one save or publish made, together: the same time, kind, reason, layer, note and actor, at most one of each part.</summary>
    private static List<Moment> Moments(IEnumerable<VersionRow> rows)
    {
        var moments = new List<Moment>();
        foreach (var same in rows.GroupBy(v => (v.CreatedAt, v.Kind, v.Reason, v.ChangesetId, v.Note, v.Actor.Kind, v.Actor.Id, v.Actor.Client)))
        {
            var open = new List<Moment>();
            foreach (var version in same.OrderByDescending(Position))
            {
                if (open.FirstOrDefault(m => m.Made.All(v => v.Locale != version.Locale)) is { } moment)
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

        /// <summary>
        /// The version the part had when <paramref name="moment"/> was made, in its layer: for a publish what was published, for a
        /// checkpoint its draft's own newest or what was published. With <paramref name="before"/> (one the moment made), the one before it.
        /// </summary>
        public async ValueTask<VersionRow?> AtAsync(VersionRow moment, VersionRow? before, CancellationToken ct)
        {
            var draft = moment.Kind == VersionRow.Checkpoint;
            var own = draft ? await NewestAsync(v => InLine(v) && v.Kind == VersionRow.Checkpoint && v.ChangesetId == moment.ChangesetId, ct).ConfigureAwait(false) : null;
            // A discarded draft is gone: what it held isn't what the part had afterwards.
            own = own is { Reason: CheckpointReasons.Discard } && own.CreatedAt < moment.CreatedAt ? null : own;
            if (own is not null && moment.ChangesetId is not null)
            {
                return own;
            }
            var published = await NewestAsync(v => InLine(v) && v.Kind == VersionRow.Published, ct).ConfigureAwait(false);
            return own is null || (published is not null && published.Number > own.Number) ? published : own;

            bool InLine(VersionRow v) => before is null ? v.CreatedAt <= moment.CreatedAt : v.Number < before.Number;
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
