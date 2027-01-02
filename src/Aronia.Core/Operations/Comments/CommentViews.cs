using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Operations.Comments;

/// <summary>Comments as an actor gets them: a page of them in a fixed number of reads, however many entries they are on.</summary>
internal static class CommentViews
{
    public static async ValueTask<CommentView> BuildOneAsync(OperationContext ctx, CommentRow row, Guid? layer, CancellationToken ct) =>
        (await BuildAsync(ctx, [row], layer, ct).ConfigureAwait(false))[0];

    /// <summary>The comments with their text compared with the drafts of <paramref name="layer"/> (null: the shared ones). The caller found each for the actor.</summary>
    public static async ValueTask<IReadOnlyList<CommentView>> BuildAsync(OperationContext ctx, IReadOnlyList<CommentRow> rows, Guid? layer, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }
        var ids = rows.Select(r => r.EntryId).Distinct().ToList();
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct, KeysOf(ctx, rows), new DraftsOf(layer)).ConfigureAwait(false);
        var pages = (await ctx.Content.GetPageAddressesAsync(layer ?? ChangesetRules.SharedLayer, ids, ct).ConfigureAwait(false)).ToLookup(p => p.EntryId);
        var replies = (await ctx.Content.GetCommentRepliesAsync([.. rows.Select(r => r.Id)], ct).ConfigureAwait(false)).ToLookup(r => r.CommentId);
        var fixes = rows.Select(r => r.FixedIn).OfType<Guid>().Distinct().ToList();
        var unseen = await ChangesetAccess.UnseenAsync(ctx, fixes, ct).ConfigureAwait(false);
        var changesets = fixes.Count == 0 ? new Dictionary<Guid, ChangesetRow>() : await ctx.Content.GetChangesetsAsync(fixes, ct).ConfigureAwait(false);
        var names = await ActorNames.LoadAsync(ctx,
            [.. rows.SelectMany(r => new[] { r.Author, r.FixedBy, r.ResolvedBy }).OfType<ActorRef>().Select(a => a.Id), .. replies.SelectMany(r => r).Select(r => r.Author.Id),
                .. changesets.Values.Select(c => c.Owner.Id)], ct).ConfigureAwait(false);
        // The type can be gone from the model before the schema plan that removes it is applied: nothing of the entry is read then.
        var loaded = inputs.Values.Where(i => ctx.Schema.FindType(i.Entry.Type) is not null).ToDictionary(i => i.Entry.Id, i => EntryLoader.Load(ctx, i, layer));
        var fields = new Dictionary<(Guid, string), JsonObject>();

        JsonObject FieldsOf(LoadedEntry entry, string? locale) =>
            fields.TryGetValue((entry.Entry.Id, locale ?? ""), out var known) ? known : fields[(entry.Entry.Id, locale ?? "")] = entry.CurrentFields(locale);

        CommentEntry EntryOf(CommentRow row)
        {
            var entry = inputs[row.EntryId].Entry;
            if (loaded.GetValueOrDefault(row.EntryId) is not { } at)
            {
                return new CommentEntry(entry.Id, entry.Type, entry.SiteId, null, null, entry.CreatedIn);
            }
            var locale = FindEntriesHandler.LocaleFor(ctx, at, row.Locale);
            var readLocale = locale ?? EntryLoader.DefaultLocale(ctx.Schema, entry.SiteId);
            var page = at.Type.IsPage ? pages[entry.Id].FirstOrDefault(p => p.SiteId == entry.SiteId && p.Locale == readLocale) : null;
            return new CommentEntry(entry.Id, at.Type.Key, entry.SiteId, EntryLoader.Title(at.Type, FieldsOf(at, locale)),
                EntryLoader.AddressFor(ctx.Actor, at.Type, page?.Published, page?.InLayer), entry.CreatedIn);
        }

        CommentFix? FixOf(CommentRow row)
        {
            if (row.FixedIn is not { } id || row.FixedBy is not { } by)
            {
                return null;
            }
            var changeset = unseen.Contains(id) ? null : changesets.GetValueOrDefault(id);
            return new CommentFix(changeset?.Id, changeset?.Title, changeset?.State, changeset is null ? null : names.View(changeset.Owner), names.View(by), row.FixedAgent, row.FixedAt ?? row.CreatedAt);
        }

        return [.. rows.Select(row => new CommentView(row.Id, EntryOf(row), new CommentAnchor(row.Locale, row.Path, row.Quote, row.Before, row.After), row.Body, names.View(row.Author), row.Agent,
            row.CreatedAt, row.ResolvedAt is null ? CommentState.Open : CommentState.Resolved, CommentRules.MayDelete(ctx.Actor, row.Author, row.Agent))
        {
            TextChanged = loaded.GetValueOrDefault(row.EntryId) is { } entry
                ? CommentText.Changed(entry, row.Locale ?? (entry.Type.HasVariants ? EntryLoader.DefaultLocale(ctx.Schema, entry.Entry.SiteId) : null), row.Path, row.Quote, row.Before, row.After,
                    locale => FieldsOf(entry, locale))
                : row.Path is not null,
            FixedIn = FixOf(row),
            ResolvedBy = row.ResolvedBy is { } by ? names.View(by) : null,
            ResolvedAt = row.ResolvedAt,
            Replies = [.. replies[row.Id].Select(r => new CommentReply(r.Id, r.Body, names.View(r.Author), r.Agent, r.CreatedAt, CommentRules.MayDelete(ctx.Actor, r.Author, r.Agent)))],
        })];
    }

    /// <summary>The stored keys the page needs: what titles and addresses are made of, and the fields the comments are about.</summary>
    private static HashSet<string> KeysOf(OperationContext ctx, IReadOnlyList<CommentRow> rows)
    {
        var keys = EntryLoader.SummaryKeys(ctx.Schema);
        foreach (var path in rows.Select(r => r.Path).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            foreach (var type in ctx.Schema.Types)
            {
                if (CommentText.TopField(type, path) is { } field)
                {
                    keys.UnionWith(field.VersionKeys);
                }
            }
        }
        return keys;
    }
}
