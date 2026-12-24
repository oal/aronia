using System.Security.Cryptography;
using System.Text;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Builds and stores a version overlay (M24-B, ADR 0037): for a published changeset, a side and a site, the documents, routes and
/// tree places of the changeset's entries at the versions of that side, over what is published now. After: the versions it
/// published. Before: the versions those replaced (each published version's parent of kind <c>published</c>, else the part's
/// version as of just before the publish), none for a part it created. Parts it didn't publish read as they were at its publish on
/// both sides; an entry it deleted or took down has no document after it.
/// <para>
/// It overlays content, not addresses: every overlaid page keeps today's path on both sides (a page with none today, one the
/// changeset took down, the newest path of its route history), and tree pages keep their published places (a page with no
/// placement its drafted place). Documents are projected as publishing projects them (<see cref="Publishing.BuildDocuments"/>),
/// with <c>sys.updatedAt</c> the version's publish time. Only <c>preview.createToken</c> builds one; reads never do.
/// </para>
/// </summary>
internal static class VersionOverlayBuilder
{
    /// <summary>
    /// The layer id of the overlay of a changeset's side in a site, built for a schema hash: a name-based UUID (version 8) of the
    /// four, so every host derives the same one and a token names what it reads.
    /// </summary>
    public static Guid LayerId(Guid changeset, string side, string siteId, string schemaHash)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"aronia:version-overlay\n{changeset:D}\n{side}\n{siteId}\n{schemaHash}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// Builds the overlay of <paramref name="changeset"/> (published) on <paramref name="side"/> for <paramref name="site"/> and stores it in
    /// place of any stored for the same key, in the operation's transaction. Returns its row.
    /// </summary>
    public static async ValueTask<VersionOverlayRow> BuildAsync(OperationContext ctx, ChangesetRow changeset, string side, SiteDefinition site, CancellationToken ct)
    {
        var publishedAt = changeset.PublishedAt ?? throw new InvalidOperationException("A version overlay is built for a published changeset.");
        var after = side == VersionPin.After;
        var row = new VersionOverlayRow(LayerId(changeset.Id, side, site.Id, ctx.Schema.Hash), changeset.Id, side, site.Id, ctx.Schema.Hash, ctx.Now, ctx.Now);
        var (documents, routes) = await ProjectAsync(ctx, changeset.Id, publishedAt, after, site, ct).ConfigureAwait(false);
        await ctx.Content.SaveVersionOverlayAsync(row, documents, routes, ct).ConfigureAwait(false);
        return row;
    }

    private static async ValueTask<(List<StoredOverlayDocument>, List<OverlayRoute>)> ProjectAsync(OperationContext ctx, Guid changesetId, DateTimeOffset publishedAt,
        bool after, SiteDefinition site, CancellationToken ct)
    {
        var published = await ctx.Content.GetChangesetPublishedVersionsAsync(changesetId, ct).ConfigureAwait(false);
        var changes = await ctx.Content.GetChangesAsync(changesetId, ct).ConfigureAwait(false);
        var ids = published.Select(v => v.EntryId).Concat(changes.Select(c => c.EntryId)).Distinct().ToList();
        var parentIds = published.SelectMany(v => v.ParentVersionIds).Distinct().ToList();
        var parents = after || parentIds.Count == 0 ? new Dictionary<Guid, VersionRow>()
            : (await ctx.Content.GetVersionsAsync(parentIds, ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
        var today = (await ctx.Content.GetCanonicalRoutesAsync(ids, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var visibilities = await ctx.Content.GetEffectiveVisibilitiesAsync(ids, ct).ConfigureAwait(false);
        var placements = (await ctx.Content.GetPlacementsAsync(ids, ct).ConfigureAwait(false)).Where(p => p.SiteId == site.Id).ToDictionary(p => p.EntryId);
        // Each part's live version on this side, from the publication events in log order; the versions by time only for an entry the log
        // has no events of this changeset for.
        var sides = await PublicationHistory.SidesAsync(ctx, changesetId, ids, ct).ConfigureAwait(false);
        var sideIds = sides.Values.SelectMany(s => (after ? s.After : s.Before).Values).Distinct().ToList();
        var sideVersions = sideIds.Count == 0 ? new Dictionary<Guid, VersionRow>()
            : (await ctx.Content.GetVersionsAsync(sideIds, ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
        // Parts it didn't publish read as they were when it published, on both sides (it didn't change them; a version published at
        // the same instant before it counts). A version it replaced is found by its parents, else as of just before.
        var before = publishedAt.AddTicks(-1);
        var documents = new List<StoredOverlayDocument>();
        var routes = new List<OverlayRoute>();
        foreach (var id in ids)
        {
            if (!inputs.TryGetValue(id, out var input) || ctx.Schema.FindType(input.Entry.Type) is null)
            {
                // Gone from this database since (purged), or of a type this model no longer has: it reads as published now.
                continue;
            }
            var own = changes.Where(c => c.EntryId == id).ToList();
            var keys = Publishing.DocumentKeys(ctx.Schema, input.Entry).Where(k => k.SiteId is null || k.SiteId == site.Id).ToList();
            var takenDown = own.Any(c => c.Kind is ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && c.Locale is null));
            var visibility = visibilities.GetValueOrDefault(id) ?? Reader.PublicVisibility;
            if (after && takenDown)
            {
                Tombstones(documents, routes, site, input.Entry, keys);
                continue;
            }
            LoadedEntry loaded;
            try
            {
                loaded = EntryLoader.Load(ctx, input with { Entry = input.Entry with { CreatedIn = null, Lifecycle = "active" }, Drafts = [] }, null);
            }
            catch (ProblemException)
            {
                continue;
            }
            // An entry it restored was deleted before it: nothing of it was live then.
            var restored = own.Any(c => c.Kind == ChangeKinds.Restore);
            var logged = sides.TryGetValue(id, out var side);
            foreach (var part in loaded.AllParts.ToList())
            {
                var mine = published.FirstOrDefault(v => v.EntryId == id && v.Locale == part.Locale);
                if (logged)
                {
                    VersionRow? then = null;
                    if ((after ? side.After : side.Before).TryGetValue(PublicationHistory.Key(part), out var thenId) && !sideVersions.TryGetValue(thenId, out then))
                    {
                        // The version isn't in this database (a sync, a restore): the part reads as published now.
                        continue;
                    }
                    loaded = WithVersion(ctx, loaded, part, then);
                    continue;
                }
                var downHere = own.Any(c => c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && (c.Locale is null || c.Locale == part.Locale)));
                VersionRow? version;
                if (mine is not null && after)
                {
                    version = mine;
                }
                else if (mine is not null)
                {
                    version = restored ? null
                        : mine.ParentVersionIds.Select(p => parents.GetValueOrDefault(p)).FirstOrDefault(p => p is { Kind: VersionRow.Published })
                        ?? await ctx.Content.GetVersionAsOfAsync(id, part.Locale, before, ct).ConfigureAwait(false);
                    if (version is null && !restored && mine.ParentVersionIds.Any(p => !parents.ContainsKey(p)))
                    {
                        // The version it replaced isn't in this database (a sync, a restore): the part reads as published now.
                        continue;
                    }
                }
                else if (downHere)
                {
                    // It took the part down: live until then (the version live when it published), gone after.
                    version = after ? null : await ctx.Content.GetVersionAsOfAsync(id, part.Locale, publishedAt, ct).ConfigureAwait(false);
                }
                else if (restored || part.Published is null)
                {
                    // Not live now and not taken down by it: not live then either (as far as this database tells; a part taken down
                    // since reads as down on both sides).
                    version = null;
                }
                else if (part.Published.CreatedAt <= publishedAt)
                {
                    version = part.Published;
                }
                else
                {
                    // Published again since: the version live when it published.
                    version = await ctx.Content.GetVersionAsOfAsync(id, part.Locale, publishedAt, ct).ConfigureAwait(false);
                }
                loaded = WithVersion(ctx, loaded, part, version);
            }
            var live = Publishing.LiveKeys(ctx.Schema, loaded).Where(k => k.SiteId is null || k.SiteId == site.Id).ToList();
            var paths = today[id].Where(r => r.SiteId == site.Id).ToList();
            if (loaded.Type.IsPage)
            {
                if (live.Any(k => paths.All(r => r.Locale != k.Locale)))
                {
                    // A page with no path today (one the changeset took down, or taken down since) answers at the newest path of
                    // its route history in each locale that has none.
                    var history = await ctx.Content.GetRouteHistoryAsync(id, ct).ConfigureAwait(false);
                    paths.AddRange(history.Where(r => r.SiteId == site.Id && paths.All(p => p.Locale != r.Locale)).GroupBy(r => r.Locale)
                        .Select(g => g.First() with { Kind = RouteRow.Canonical }));
                }
                foreach (var key in live.Where(k => k.SiteId == site.Id))
                {
                    var route = paths.FirstOrDefault(r => r.Locale == key.Locale);
                    routes.Add(new OverlayRoute(site.Id, key.Locale, id, route?.Path, route?.AnchorKey, route?.AnchorEntryId, route?.AnchorPath));
                }
            }
            string? sortKey = null;
            if (loaded.Type.IsTreePage)
            {
                sortKey = placements.TryGetValue(id, out var placement) ? placement.SortKey
                    : (await ctx.Content.GetDraftPlaceAsync(id, ct).ConfigureAwait(false))?.SortKey;
            }
            foreach (var (document, _) in Publishing.BuildDocuments(ctx, loaded, live, paths, updatedAtPublish: true))
            {
                documents.Add(new StoredOverlayDocument(new OverlayDocument(document.SiteId, id, document.Locale, document.Type, visibility, false,
                    document.DocumentJson, document.PublishedAt, 1) { SortKeysJson = document.SortKeysJson }, sortKey));
            }
            Tombstones(documents, routes, site, input.Entry, keys.Where(k => !live.Contains(k)));
        }
        return (documents, routes);
    }

    /// <summary>The entry with the part at <paramref name="version"/> (null: not live), its values read through the model's key history.</summary>
    private static LoadedEntry WithVersion(OperationContext ctx, LoadedEntry loaded, PartState part, VersionRow? version)
    {
        version = version is null ? null : version with { Data = ctx.Schema.History.Rekey(loaded.Type, version.Data, version.SchemaHash) };
        return loaded.WithPart(part with
        {
            Draft = null,
            Published = version,
            Part = part.Part with { PublishedAt = version?.CreatedAt, PublishedVersionId = version?.Id },
        });
    }

    /// <summary>Hides the published documents (and a page's routes) of an entry's keys on this side.</summary>
    private static void Tombstones(List<StoredOverlayDocument> documents, List<OverlayRoute> routes, SiteDefinition site, EntryRow entry, IEnumerable<DocumentKey> keys)
    {
        foreach (var key in keys)
        {
            documents.Add(new StoredOverlayDocument(new OverlayDocument(key.SiteId, entry.Id, key.Locale, entry.Type, Reader.PublicVisibility, true,
                $$"""{"id":"{{entry.Id}}","type":"{{entry.Type}}","locale":"{{key.Locale}}","tombstone":true}""", null, 1), null));
            if (key.SiteId == site.Id)
            {
                routes.Add(new OverlayRoute(site.Id, key.Locale, entry.Id, null, null, null, null));
            }
        }
    }
}
