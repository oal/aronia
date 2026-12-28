using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// What a reviewer read when they approved a changeset or sent it back, and what changed since (docs/spec/03-content-model.md#changeset-lifecycle).
/// Stored with the decision (<see cref="ChangesetReviewRow.Seen"/>): each entry with a hash of what publishing it goes by apart from its drafts, and the
/// checkpoint that holds each drafted part. What isn't recorded, or whose checkpoint the retention removed, was not read.
/// </summary>
internal sealed class ReviewSeen
{
    private sealed record Entry(string Around, IReadOnlyDictionary<string, Guid> Parts);

    private readonly ChangesetReviewRow _review;
    private readonly IReadOnlyDictionary<Guid, Entry> _entries;
    private readonly IReadOnlyDictionary<Guid, VersionRow> _versions;

    private ReviewSeen(ChangesetReviewRow review, IReadOnlyDictionary<Guid, Entry> entries, IReadOnlyDictionary<Guid, VersionRow> versions) =>
        (_review, _entries, _versions) = (review, entries, versions);

    /// <summary>
    /// Locks every entry of the changeset, in one call and in id order, after the changeset's lock and before the decision writes anything
    /// (ADR 0022): a publish of one of them holds its lock and waits for the changeset's row, so a decision never waits for an entry with
    /// the row written. A publish rebases the changeset's drafts under the entries' locks alone, so what is decided about holds still too.
    /// </summary>
    public static async ValueTask LockEntriesAsync(OperationContext ctx, Guid changesetId, CancellationToken ct) =>
        await ctx.Content.LockEntriesAsync((await ctx.Content.ListChangesetEntriesAsync(changesetId, null, int.MaxValue, ct).ConfigureAwait(false)).Ids, ct).ConfigureAwait(false);

    /// <summary>
    /// Records the changeset as it is, for a decision about the content <paramref name="hash"/>: keeps a checkpoint of each draft
    /// whose newest one doesn't hold it. Null when it changed since <paramref name="hash"/> was read. The caller holds the
    /// changeset's lock exclusively and its entries' (<see cref="LockEntriesAsync"/>).
    /// </summary>
    public static async ValueTask<JsonArray?> KeepAsync(OperationContext ctx, ChangesetRow changeset, string hash, CancellationToken ct)
    {
        var plans = await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct).ConfigureAwait(false);
        var content = await ChangesetRules.ContentAsync(ctx, changeset.Id, null, null, null, ct).ConfigureAwait(false);
        if (content.Hash != hash)
        {
            return null;
        }
        var seen = new JsonArray();
        foreach (var loaded in plans.Select(p => p.Before))
        {
            var parts = new JsonObject();
            foreach (var part in loaded.AllParts.Where(p => p.Draft is not null && p.Layer == changeset.Id))
            {
                var (version, made) = await Checkpoints.KeepAsync(ctx, part, loaded, CheckpointReasons.Review, ct).ConfigureAwait(false);
                if (made)
                {
                    ctx.Emit(EventTypes.EntryCheckpointSaved, loaded.Entry.Id, changeset.Id,
                        new CheckpointSavedPayload(part.IsInvariant ? null : part.Locale, version.Id, version.Number, version.Reason!, version.Note), AroniaJson.Context.CheckpointSavedPayload);
                }
                parts[part.Locale] = version.Id;
            }
            seen.Add((JsonNode)new JsonObject { ["entry"] = loaded.Entry.Id, ["around"] = content.Around.GetValueOrDefault(loaded.Entry.Id), ["parts"] = parts });
        }
        return seen;
    }

    /// <summary>The changeset's last decision with a record of what was read, with the versions of the entries <paramref name="page"/> asks about.</summary>
    public static async ValueTask<ReviewSeen?> LastAsync(OperationContext ctx, Guid changesetId, IReadOnlyCollection<Guid> page, CancellationToken ct)
    {
        if (await ctx.Content.GetLastSeenReviewAsync(changesetId, ct).ConfigureAwait(false) is not { Seen: { } seen } review)
        {
            return null;
        }
        var entries = seen.OfType<JsonObject>().ToDictionary(e => Guid.Parse((string)e["entry"]!), e => new Entry((string?)e["around"] ?? "",
            e["parts"]!.AsObject().ToDictionary(p => p.Key, p => Guid.Parse((string)p.Value!), StringComparer.Ordinal)));
        var ids = page.Select(entries.GetValueOrDefault).OfType<Entry>().SelectMany(e => e.Parts.Values).ToList();
        return new ReviewSeen(review, entries, (await ctx.Content.GetVersionsAsync(ids, ct).ConfigureAwait(false)).ToDictionary(v => v.Id));
    }

    /// <summary>An entry's field changes since; <see cref="EntrySince.Around"/> is filled in by <see cref="Around"/>.</summary>
    public EntrySince Since(OperationContext ctx, LoadedEntry loaded)
    {
        // An entry whose record isn't whole any more is new to the reviewer whole.
        if (!_entries.TryGetValue(loaded.Entry.Id, out var entry) || entry.Parts.Values.Any(v => !_versions.ContainsKey(v)))
        {
            return new EntrySince(false, false, []);
        }
        var parts = new List<EntryPartSince>();
        foreach (var part in loaded.AllParts)
        {
            var read = entry.Parts.TryGetValue(part.Locale, out var id);
            if (!read && part.Draft is null)
            {
                continue;
            }
            // A part drafted then and not now is as it is published: what was taken back is a change too.
            var before = read ? Checkpoints.ReadFields(ctx, loaded.Type, _versions[id], defaults: true) : part.Published is null ? null : part.BaseFields;
            var changes = FieldChanges.Between(part.Schema, before, part.CurrentFields, part.Schema.ChangedFields(part.CurrentFields, before ?? part.Schema.CreateDefaults()));
            if (changes.Count > 0 || !read)
            {
                parts.Add(new EntryPartSince(part.IsInvariant ? null : part.Locale, read, changes));
            }
        }
        // A language they read that the entry no longer has shows in no part.
        return new EntrySince(true, entry.Parts.Keys.Any(locale => loaded.AllParts.All(p => p.Locale != locale)), parts);
    }

    public EntrySince? Around(Guid entry, EntrySince? since, ChangesetRules.ChangesetContent now) =>
        since is { Read: true } ? since with { Around = since.Around || _entries[entry].Around != now.Around.GetValueOrDefault(entry) } : since;

    public async ValueTask<ReviewedBefore> ViewAsync(OperationContext ctx, ChangesetRules.ChangesetContent now, bool first, CancellationToken ct)
    {
        var names = await ActorNames.LoadAsync(ctx, [_review.Actor.Id], ct).ConfigureAwait(false);
        var gone = first ? _entries.Keys.Where(id => !now.Around.ContainsKey(id)).Order().ToList() : [];
        var inputs = gone.Count == 0 ? new Dictionary<Guid, EntryInputs>() : await ctx.Content.GetEntryInputsAsync(gone, ct).ConfigureAwait(false);
        string? TitleOf(Guid id) => inputs.TryGetValue(id, out var input) && input.Entry.CreatedIn is null && ctx.Actor.ReadsSite(input.Entry.SiteId) ? EntryLoader.TitleIn(ctx, input, null) : null;
        return new ReviewedBefore(_review.Kind, names.View(_review.Actor.ToRef()), _review.At, _review.ContentHash, [.. gone.Select(id => new RemovedEntry(id, TitleOf(id)))]);
    }
}
