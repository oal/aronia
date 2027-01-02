using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Operations.Comments;

/// <summary>Comments as an actor gets them: a page of them in a fixed number of reads, however many entries they are on.</summary>
internal static class CommentViews
{
    /// <summary>
    /// The most characters a page of comments reads of its entries, and the most its comments and their replies may hold: as much as a page of
    /// <c>entries.find</c> with <c>select</c>. A field of an entry that has more isn't compared.
    /// </summary>
    internal const int MaxCharacters = 4_000_000;

    /// <summary>How many entries' sizes are read at once: a page of large ones looks at few more than it has room for.</summary>
    private const int SizedAtOnce = 10;

    /// <summary>The comment as it is now, for a call that is repeated: compared with the drafts of <paramref name="layer"/> while the actor sees it.</summary>
    public static async ValueTask<CommentView> ReadAgainAsync(OperationContext ctx, Guid id, Guid? layer, CancellationToken ct)
    {
        var (row, entry) = await CommentRules.GetAsync(ctx, id, lockRow: false, ct).ConfigureAwait(false);
        var seen = entry.CreatedIn is null && layer is { } named && await ChangesetAccess.SeesAsync(ctx, named, ct).ConfigureAwait(false) ? layer : null;
        return await BuildOneAsync(ctx, row, entry.CreatedIn ?? seen, ct).ConfigureAwait(false);
    }

    /// <summary>The leading comments there is room for (<see cref="MaxCharacters"/>), at least one, by sizes read before anything else of them.</summary>
    public static async ValueTask<IReadOnlyList<CommentView>> BuildLeadingAsync(OperationContext ctx, IReadOnlyList<CommentRow> rows, Guid? layer, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }
        var replies = await ctx.Content.GetCommentReplySizesAsync([.. rows.Select(r => r.Id)], ct).ConfigureAwait(false);
        var fitting = 0;
        for (long words = 0; fitting < rows.Count; fitting++)
        {
            var row = rows[fitting];
            words += row.Body.Length + (row.Quote?.Length ?? 0) + (row.Before?.Length ?? 0) + (row.After?.Length ?? 0) + replies.GetValueOrDefault(row.Id);
            if (fitting > 0 && words > MaxCharacters)
            {
                break;
            }
        }
        var page = rows.Take(fitting).ToList();
        var keys = KeysOf(ctx, page);
        long reading = 0;
        foreach (var some in page.Select(r => r.EntryId).Distinct().Chunk(SizedAtOnce))
        {
            var sizes = await ctx.Content.GetEntrySizesAsync(some, layer, ct, keys).ConfigureAwait(false);
            foreach (var id in some)
            {
                var size = sizes.GetValueOrDefault(id);
                if (page[0].EntryId != id && reading + size > MaxCharacters)
                {
                    return await BuildAsync(ctx, [.. page.TakeWhile(r => r.EntryId != id)], layer, keys, reading <= MaxCharacters, ct).ConfigureAwait(false);
                }
                reading += size;
            }
        }
        return await BuildAsync(ctx, page, layer, keys, reading <= MaxCharacters, ct).ConfigureAwait(false);
    }

    public static async ValueTask<CommentView> BuildOneAsync(OperationContext ctx, CommentRow row, Guid? layer, CancellationToken ct) =>
        (await BuildLeadingAsync(ctx, [row], layer, ct).ConfigureAwait(false))[0];

    /// <summary>
    /// The comments with their text compared with the drafts of <paramref name="layer"/> (null: the shared ones), when <paramref name="compared"/>.
    /// The caller found each for the actor.
    /// </summary>
    private static async ValueTask<IReadOnlyList<CommentView>> BuildAsync(OperationContext ctx, IReadOnlyList<CommentRow> rows, Guid? layer, HashSet<string> keys, bool compared, CancellationToken ct)
    {
        var ids = rows.Select(r => r.EntryId).Distinct().ToList();
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct, compared ? keys : EntryLoader.SummaryKeys(ctx.Schema), new DraftsOf(layer)).ConfigureAwait(false);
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
        var texts = new Dictionary<(Guid, string, string), (bool There, string? Words)>();

        JsonObject FieldsOf(LoadedEntry entry, string? locale) =>
            fields.TryGetValue((entry.Entry.Id, locale ?? ""), out var known) ? known : fields[(entry.Entry.Id, locale ?? "")] = entry.CurrentFields(locale);

        // Whether a path leads to something in an entry, and the words of it, once for all of its comments.
        (bool There, string? Words) TextOf(LoadedEntry entry, string? locale, string path)
        {
            var key = (entry.Entry.Id, locale ?? "", path);
            return texts.TryGetValue(key, out var known) ? known : texts[key] =
                !CommentText.Missing(entry, locale, path) && CommentText.Find(entry.Type, FieldsOf(entry, locale), path) is var (_, words) ? (true, words) : default;
        }

        bool? ChangedOf(CommentRow row)
        {
            if (row.Path is not { } path)
            {
                return false;
            }
            if (loaded.GetValueOrDefault(row.EntryId) is not { } entry)
            {
                return true;
            }
            if (!compared)
            {
                return null;
            }
            var locale = row.Locale ?? (entry.Type.HasVariants ? EntryLoader.DefaultLocale(ctx.Schema, entry.Entry.SiteId) : null);
            var (there, words) = TextOf(entry, locale, path);
            if (!there || row.Quote is not { } quote)
            {
                return !there;
            }
            // Words the field's own text never had came from the page's template: nothing here tells whether it still shows them.
            return words is null ? null
                : CommentText.Holds(words, quote, row.Before, row.After, row.Quoted == 1) ? false
                : row.Quoted > 0 ? true : null;
        }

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
            TextChanged = ChangedOf(row),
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
