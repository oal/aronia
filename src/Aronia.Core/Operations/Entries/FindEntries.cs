using System.Text.Json.Nodes;
using System.Text;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[McpTool("find_entries", Assistant = true, Title = "Find entries", Description = "Find entries by type, site, the page they are right under (parent) or anywhere under (within), words (q: all of them in the title, in any order and as parts of words, or in the searchable text as the search tool finds them; drafts included), status (draft, published, changed, scheduled, deleted), locale, who last edited them (editedBy: me) or an asset's media type; newest first, or sorted by title or last edit. Returns summaries (id, title, status per locale, URL, last edit); with select, each summary also carries its fields as get_entry returns them. Page with cursor = next.")]
[Operation("entries.find", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Find entries as the Authoring API sees them (drafts included): by type and site, the page they are right under, the pages they are anywhere under, words in their title or searchable text, status, locale, who last edited them and an asset's media type; newest first, or by title or last edit; a page at a time. Each item is a summary (title, status and status per locale, URL, locales, last edit, scheduled publish); with select (top-level field keys or *), also its fields as entries.get returns them. Read one with entries.get.")]
[HttpEndpoint("GET", "entries")]
[OperationExample("Articles with spring in their title or searchable text", """{ "type": ["article"], "q": "spring" }""")]
[OperationExample("Everything in a site, 50 at a time", """{ "site": "main", "limit": 50 }""")]
[OperationExample("Articles as a changeset has them", """{ "type": ["article"], "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("What I edited, most recent first", """{ "editedBy": "me", "sort": "-updatedAt" }""")]
[OperationExample("Published pages with unpublished changes in Norwegian, by title", """{ "status": "changed", "locale": "nb", "sort": "title" }""")]
[OperationExample("Pages under a page, by title", """{ "parent": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "sort": "title" }""")]
[OperationExample("A page and everything under it", """{ "within": ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"] }""")]
[OperationExample("Images", """{ "mediaType": "image/*" }""")]
[OperationExample("Articles with their heading and summary", """{ "type": ["article"], "select": "heading,summary" }""")]
[OperationReasons(UsageReason.UnknownType, NotFoundReason.Site, NotFoundReason.Entry, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.BadSelect)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FindEntries : IOperation<EntryList>, IValidatableOperation
{
    /// <summary>The most characters of <see cref="Q"/>: room for a long title pasted whole, and a bound on the words each title is searched for.</summary>
    internal const int MaxQuery = 500;

    /// <summary>Content type keys to include (all when empty).</summary>
    public IReadOnlyList<string>? Type { get; init; }

    /// <summary>Only entries of this site (shared entries have none).</summary>
    public string? Site { get; init; }

    /// <summary>
    /// Only the pages right under this page of a site's tree (its id), where the layer has them, as <c>sites.tree</c> lists
    /// them: published or not. Deleted pages have no place, so it can't be asked for with them.
    /// </summary>
    public Guid? Parent { get; init; }

    /// <summary>
    /// Only these pages of one site's tree (their ids) and every page under them, however deep, where the layer has them. Not with
    /// <see cref="Parent"/> or deleted entries. <c>access.mine</c> names the pages an actor may make new ones under.
    /// </summary>
    [MaxItems(MaxWithin)]
    public IReadOnlyList<Guid>? Within { get; init; }

    /// <summary>The most pages <see cref="Within"/> takes.</summary>
    internal const int MaxWithin = 50;

    /// <summary>
    /// Words to find: an entry matches when one of its titles (in any locale, published or drafted) has them all, in any order, in any
    /// case and as parts of words, or when <c>entries.search</c> finds it by them in its <c>[Searchable]</c> fields (up to 200 characters;
    /// quoted phrases, <c>or</c> and <c>-word</c> as there; a new draft after the search indexer's interval). Deleted entries match by title alone.
    /// At most 500 characters.
    /// </summary>
    [MaxLength(MaxQuery)]
    public string? Q { get; init; }

    /// <summary>
    /// Only entries in this locale (with a variant in it; an entry without variants, when its site has it), and the
    /// locale of each summary's title and URL. Without it, every entry, each summarised in its default locale, or the
    /// first locale it has when it isn't written in that one.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>See entries as this changeset has them (its drafts and the entries created in it).</summary>
    public Guid? Changeset { get; init; }

    /// <summary>Find deleted entries instead (to restore one); the same as <c>status: deleted</c>.</summary>
    public bool Deleted { get; init; }

    /// <summary>
    /// Only entries with this status, in <c>locale</c> when given, else in any of their locales: <c>draft</c> (not live:
    /// never published, or unpublished), <c>published</c> (live, no draft changes), <c>changed</c> (live, with draft
    /// changes), <c>scheduled</c> (a scheduled changeset changes it), <c>deleted</c>.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>Only entries a part of which this actor last wrote (its draft, else its published version): <c>me</c>, or an actor's id.</summary>
    public string? EditedBy { get; init; }

    /// <summary>Only assets whose file has this media type: <c>image/png</c>, or <c>image/*</c> for any image.</summary>
    public string? MediaType { get; init; }

    /// <summary>Only entries whose end-time takedown failed (<c>true</c>), or only those whose takedown hasn't failed (<c>false</c>).</summary>
    public bool? PublishUntilFailed { get; init; }

    /// <summary>
    /// The order: <c>createdAt</c>, <c>updatedAt</c> (the last edit) or <c>title</c> (in the summary's locale, in the
    /// language's alphabet), ascending, or descending with a leading <c>-</c>. Default <c>-createdAt</c>, newest first.
    /// </summary>
    public string? Sort { get; init; }

    /// <summary>How many per page: 1 to 100, default 20.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page (with the same sort).</summary>
    public string? Cursor { get; init; }

    /// <summary>
    /// Top-level fields to return in each summary's <c>fields</c>, comma-separated, or <c>*</c> for all of them. The values
    /// are what <c>entries.get</c> returns for the entry in the summary's locale and changeset. Nested selections,
    /// type selections and reference expansion aren't supported here.
    /// </summary>
    [MaxLength(MaxSelectLength)]
    public string? Select { get; init; }

    /// <summary>The longest <see cref="Select"/> accepted.</summary>
    public const int MaxSelectLength = 2000;

    public IEnumerable<ProblemError> Validate()
    {
        if (Select is not null && (Deleted || Status == EntryFindStatuses.Deleted))
        {
            yield return new ProblemError("/select", "badInput", "select can't be used with deleted entries; entries.get doesn't read them either");
        }
        if (Limit is < 1 or > 100)
        {
            yield return new ProblemError("/limit", "badInput", "'limit' must be between 1 and 100");
        }
        if (Status is not null && !EntryFindStatuses.All.Contains(Status))
        {
            yield return new ProblemError("/status", "badInput", $"'status' must be one of {string.Join(", ", EntryFindStatuses.All)}");
        }
        if (Deleted && Status is not (null or EntryFindStatuses.Deleted))
        {
            yield return new ProblemError("/status", "badInput", "deleted entries have no other status; leave out 'status' or 'deleted'");
        }
        if (Parent is not null && (Deleted || Status == EntryFindStatuses.Deleted))
        {
            yield return new ProblemError("/parent", "badInput", "deleted pages have no place in the tree; leave out 'parent' or 'deleted'");
        }
        if (Within is not null && (Parent is not null || Deleted || Status == EntryFindStatuses.Deleted))
        {
            yield return new ProblemError("/within", "badInput", "pass 'within' without 'parent', and not for deleted entries, which have no place in the tree");
        }
        if (Within is { Count: 0 })
        {
            yield return new ProblemError("/within", "badInput", "name at least one page, or leave out 'within'");
        }
        if (Sort is not null && !EntrySorts.All.Contains(Sort.TrimStart('-')))
        {
            yield return new ProblemError("/sort", "badInput", $"'sort' must be one of {string.Join(", ", EntrySorts.All)}, with a leading - for descending");
        }
        if (MediaType is not null && FindEntriesHandler.MediaTypePattern(MediaType) is null)
        {
            yield return new ProblemError("/mediaType", "badInput", "'mediaType' must be a media type (image/png) or a type with * (image/*)");
        }
        if (EditedBy is not null && string.IsNullOrWhiteSpace(EditedBy))
        {
            yield return new ProblemError("/editedBy", "badInput", "'editedBy' must be \"me\" or an actor's id");
        }
    }
}

/// <summary>The statuses <c>entries.find</c> filters by.</summary>
public static class EntryFindStatuses
{
    public const string Draft = "draft";
    public const string Published = "published";
    public const string Changed = "changed";
    public const string Scheduled = "scheduled";
    public const string Deleted = "deleted";

    public static readonly IReadOnlyList<string> All = [Draft, Published, Changed, Scheduled, Deleted];
}

/// <summary>A page of entry summaries; <see cref="Next"/> is the cursor of the next page, null on the last.</summary>
public sealed record EntryList(IReadOnlyList<EntrySummary> Items, string? Next);

/// <summary>
/// What <c>entries.find</c> says about an entry: enough to pick one and read it with <c>entries.get</c>.
/// <see cref="Status"/> is the summary's locale's; <see cref="Statuses"/> each locale's (one with a null locale for a
/// type without variants).
/// </summary>
public sealed record EntrySummary(
    Guid Id,
    string Type,
    string? Locale,
    string? Title,
    EntryStatus Status,
    string? Site,
    string? Url,
    IReadOnlyList<string> Locales,
    Guid? Parent,
    DateTimeOffset UpdatedAt)
{
    public IReadOnlyList<EntryLocaleStatus> Statuses { get; init; } = [];

    /// <summary>
    /// Whether the layer holds unpublished edits of the entry: a draft of one of its parts there changes a field. False for one
    /// that isn't live and has nothing drafted: its shared draft moved into a changeset, was discarded, or it was unpublished as it was.
    /// </summary>
    public bool HasDraftChanges { get; init; }

    /// <summary>The newest write of the entry as the layer has it: its drafts there and its parts' published versions (its creation when it has neither).</summary>
    public EntryEdit? LastEdit { get; init; }

    /// <summary>
    /// The path a preview of the layer has the page at, published or not, as <c>entries.get</c>'s <c>sys.address</c>; null while it has
    /// none there, as one read from its shared draft in a changeset's view (<see cref="Layer"/>) hasn't.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>When the earliest scheduled changeset that changes it publishes.</summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    public bool? Deleted { get; init; }

    /// <summary>Its live edit leases in every layer (who has a form open on it).</summary>
    public IReadOnlyList<EntryLease> Leases { get; init; } = [];

    /// <summary>An asset's file as the layer has it (null for other types, and for an asset without a file yet).</summary>
    public AssetFileSummary? Asset { get; init; }

    /// <summary>
    /// A deleted tree page's children that aren't placed (never published, or taken down): they stay under it, out of the
    /// tree, until it is restored or they are moved. Only on deleted pages that have some (in the shared draft).
    /// </summary>
    public int? UnplacedChildren { get; init; }

    /// <summary>
    /// <c>shared</c> when a changeset's view reads the entry from its shared draft: the changeset holds no draft of it and
    /// it was never published, so the changeset's view has nothing of it but its shared draft (its title, file and
    /// locales come from there). Adding it to the changeset (<c>changesets.addEntry</c>) brings that draft in. Null
    /// otherwise (the summary is the layer's own).
    /// </summary>
    [System.ComponentModel.DataAnnotations.AllowedValues("shared", null)]
    public string? Layer { get; init; }

    /// <summary>
    /// The entry's own visibility as the layer has it (docs/spec/09-security.md#visibility-m20: <c>["signedIn"]</c> or group
    /// names); null when it is public. What it inherits isn't here: the tree's nodes carry their effective visibility.
    /// </summary>
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>True when the layer's changeset records a change of the entry's visibility (null otherwise).</summary>
    public bool? VisibilityChanged { get; init; }

    /// <summary>When the entry, as summarised in its locale, stops being published: the earlier of the entry's and the locale's time; null when none.</summary>
    public DateTimeOffset? PublishUntil { get; init; }

    /// <summary>The entry's own end time (its invariant part's), as the layer has it.</summary>
    public DateTimeOffset? PublishUntilEntry { get; init; }

    /// <summary>The summary locale's own end time (its variant part's), as the layer has it.</summary>
    public DateTimeOffset? PublishUntilLocale { get; init; }

    /// <summary>The problem that stopped the worker taking it down at its time, while the time stands; null when none.</summary>
    public JsonObject? PublishUntilFailed { get; init; }

    /// <summary>
    /// The entry's fields as <c>entries.get</c> returns them in the summary's locale and changeset, kept to what the
    /// operation's <c>select</c> asks for. Only present when the operation asked for a selection.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Fields { get; init; }

    /// <summary>
    /// The selected <c>[PersonalData]</c> fields with a value that were left out of <see cref="Fields"/> for this
    /// actor, as <c>entries.get</c> names them in its <c>withheld</c>; left out when none was.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Withheld { get; init; }
}

/// <summary>An asset's file: the blob's hash and name, and what the host read from it (media type, size, dimensions), and its focal point.</summary>
public sealed record AssetFileSummary(string Sha256, string? Name, string? MediaType, long? Size, int? Width, int? Height)
{
    public FocalPoint? FocalPoint { get; init; }

    /// <summary>Whether the asset has anything beside its file, in any language: false for a file that was only uploaded.</summary>
    public bool Described { get; init; }
}

/// <summary>An entry's status in one locale (null: a type without variants).</summary>
public sealed record EntryLocaleStatus(string? Locale, EntryStatus Status);

/// <summary>A write: when, and by whom.</summary>
public sealed record EntryEdit(DateTimeOffset At, ActorView By);

internal sealed class FindEntriesHandler : IOperationHandler<FindEntries, EntryList>
{
    public async ValueTask<EntryList> Handle(FindEntries op, OperationContext ctx, CancellationToken ct)
    {
        var limit = op.Limit ?? 20;
        var types = op.Type is { Count: > 0 } keys ? keys.Select(key => (ctx.Schema.FindTypeOrAlias(key)
            ?? throw Fail.Usage(UsageReason.UnknownType, $"There is no content type '{key}'.",
                $"The content types are: {string.Join(", ", ctx.Schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key))}.")).Key).ToList() : null;
        if (op.Site is { } site && (ctx.Schema.FindSite(site) is null || !ctx.Actor.ReadsSite(site)))
        {
            throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{site}'.", $"The sites are: {ctx.SiteIds}.");
        }
        if (op.Locale is { } wanted && !ctx.Schema.AllLocales.Contains(wanted))
        {
            throw Fail.Usage(UsageReason.BadInput, $"No site has the locale '{wanted}'.", $"The locales are: {string.Join(", ", ctx.Schema.AllLocales)}.",
                [new ProblemError("/locale", "badInput", "not a locale of any site")]);
        }
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        (string Site, IReadOnlyList<Guid> Pages, bool Deep)? under = null;
        if ((op.Parent is { } parentId ? [parentId] : op.Within) is { } pages)
        {
            var sites = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in pages.Distinct())
            {
                var above = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, layer: op.Changeset).ConfigureAwait(false);
                sites.Add(above.Type.IsTreePage && above.Entry.SiteId is { } of ? of
                    : throw Fail.NotFound(NotFoundReason.Entry, $"The entry '{id}' isn't a page in a site's tree."));
            }
            if (sites.Count > 1)
            {
                throw Fail.Usage(UsageReason.BadInput, "The pages in 'within' are in more than one site.", "Find under the pages of one site at a time.",
                    [new ProblemError("/within", "badInput", "pages of more than one site")]);
            }
            under = (sites.First(), pages, op.Parent is null);
        }
        var sort = op.Sort?.TrimStart('-') ?? EntrySorts.CreatedAt;
        var descending = op.Sort is null || op.Sort.StartsWith('-');
        var deleted = op.Deleted || op.Status == EntryFindStatuses.Deleted;
        if (op.Select is not null && deleted)
        {
            throw Fail.Usage(UsageReason.BadInput, "select can't be used with deleted entries; entries.get doesn't read them either.",
                "Leave out 'select', or find entries that aren't deleted.", [new ProblemError("/select", "badInput", "select can't be used with deleted entries")]);
        }
        var selection = op.Select is null ? null : ParseSelect(ctx, op.Select, types);
        var patterns = op.Q is { } q ? TitlePatterns(q) : [];
        var query = new EntryFindQuery(op.Changeset, limit + 1)
        {
            Types = types,
            SiteId = op.Site,
            ReadableSites = ctx.Actor.ReadableSites,
            Deleted = deleted,
            TitlePatterns = patterns.Count == 0 ? null : patterns,
            EveryPattern = true,
            // The search index has no deleted entries, and entries.search takes no longer text.
            Words = patterns.Count > 0 && !deleted && op.Q!.Trim() is { Length: <= SearchEntries.MaxQuery } text ? (text, ctx.Schema.AllLocales) : null,
            Status = op.Status is EntryFindStatuses.Deleted ? null : op.Status,
            Locale = op.Locale,
            VariantTypes = [.. ctx.Schema.Types.Where(t => t.HasVariants).Select(t => t.Key)],
            SitesWithLocale = op.Locale is { } l ? [.. ctx.Schema.Sites.Where(s => s.Locales.Contains(l)).Select(s => s.Id)] : [],
            EditedBy = op.EditedBy?.Trim() is { } by ? by == "me" ? ctx.Actor.Id : by : null,
            BlobFields = op.MediaType is null ? [] : [.. ctx.Schema.Types.SelectMany(t => t.Fields).Where(f => f.Kind == Aronia.Schema.FieldKind.Blob).Select(f => f.Key).Distinct()],
            MediaTypePattern = op.MediaType is { } media ? MediaTypePattern(media) : null,
            PublishUntilFailed = op.PublishUntilFailed,
            Under = under,
            Sort = sort,
            Descending = descending,
            TitleLocale = op.Locale,
            TitleFields = op.Changeset is null ? [] : [.. ctx.Schema.Types.Where(t => types is null || types.Contains(t.Key)).SelectMany(t => t.TitleFields.Select(f => (t.Key, f)))],
            DefaultLocales = ctx.Schema.Sites.ToDictionary(s => s.Id, s => s.DefaultLocale, StringComparer.Ordinal),
            SharedDefaultLocale = EntryLoader.DefaultLocale(ctx.Schema, null),
            After = DecodeCursor(op.Cursor, sort, descending),
        };
        var rows = await ctx.Content.FindEntriesAsync(query, ct).ConfigureAwait(false);
        if (selection is not null)
        {
            return await FindWithSelectAsync(ctx, rows, limit, sort, descending, op.Changeset, op.Locale, selection, ct).ConfigureAwait(false);
        }
        var page = rows.Take(limit).ToList();

        // The page's entries and canonical routes in bulk (a few reads for the page, none per row).
        var ids = page.Select(r => r.Id).ToList();
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, ids, ct).ConfigureAwait(false);
        var addresses = (await ctx.Content.GetPageAddressesAsync(op.Changeset ?? ChangesetRules.SharedLayer, ids, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var names = await ActorNames.LoadAsync(ctx, page.Select(r => r.LastEditBy.Id), ct).ConfigureAwait(false);
        var leases = await EditLeases.LoadAsync(ctx, ids, ct).ConfigureAwait(false);
        // Deleted tree pages say how many unplaced pages they hide (their children wait under them, out of the tree).
        var hidden = deleted
            ? await ctx.Content.CountDraftChildrenAsync([.. page.Where(r => inputs.TryGetValue(r.Id, out var input) && ctx.Schema.FindType(input.Entry.Type)?.IsTreePage == true).Select(r => r.Id)], ct).ConfigureAwait(false)
            : new Dictionary<Guid, int>();
        var items = new List<EntrySummary>();
        foreach (var row in page)
        {
            if (!inputs.TryGetValue(row.Id, out var input))
            {
                continue;
            }
            var (loaded, shared) = LoadForSummary(ctx, input, op.Changeset);
            var locale = LocaleFor(ctx, loaded, op.Locale);
            items.Add(Summarize(ctx, loaded, locale, addresses[row.Id]) with
            {
                Layer = shared ? SharedLayerName : null,
                LastEdit = new EntryEdit(row.LastEditAt, names.View(row.LastEditBy)),
                ScheduledAt = row.ScheduledAt,
                Deleted = loaded.Entry.Lifecycle == "active" ? null : true,
                Leases = [.. leases[row.Id]],
                UnplacedChildren = hidden.TryGetValue(row.Id, out var children) ? children : null,
            });
        }
        var next = rows.Count > limit ? EncodeCursor(sort, descending, page[^1]) : null;
        return new EntryList(items, next);
    }

    /// <summary>
    /// What a title must have to be found by <paramref name="q"/>: each of its words somewhere, and a quoted phrase in one piece, as
    /// LIKE patterns. Among other words, one with a hyphen before it, which the search index reads as one to leave out, must begin where the title has a space. Nothing without words.
    /// </summary>
    private static List<string> TitlePatterns(string q)
    {
        var pieces = new List<(string Text, bool Quoted)>();
        var quoted = false;
        foreach (var part in q.Split('"'))
        {
            foreach (var word in quoted ? [part.Trim()] : part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.Length > 0)
                {
                    pieces.Add((word, quoted));
                }
            }
            quoted = !quoted;
        }
        // The longest first: the fewest titles have it, and the others are only looked for in those.
        return [.. pieces.Select(p => (!p.Quoted && pieces.Count > 1 && p.Text.Length > 1 && p.Text[0] == '-' ? "% " : "%") + Escape(p.Text) + "%")
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(p => p.Length)];
    }

    /// <summary>
    /// The most JSON characters one page's selected fields may hold: 4 000 000, the room shared components have in one
    /// value and a quarter of the Query API's 16 000 000-character answer limit, enough for a hundred ordinary entries and
    /// small enough to keep a page's answer a few MB. The entry that passes it is the page's last.
    /// </summary>
    internal const int MaxFieldsJson = 4_000_000;

    /// <summary>A row the selection reads, with its layer view (entries.get's) and the raw fields of its summary locale.</summary>
    private sealed record SelectCandidate(EntryFindRow Row, LoadedEntry Shown, bool Shared, LoadedEntry Layer, string? Locale, JsonObject RawFields)
    {
        public ReferenceGroup Group(OperationContext ctx)
        {
            var readLocale = Locale ?? EntryLoader.DefaultLocale(ctx.Schema, Layer.Entry.SiteId);
            return new ReferenceGroup(Layer.Entry.SiteId, readLocale);
        }
    }

    /// <summary>The entries reference stubs resolve against: a site and the locale whose reading chain is read.</summary>
    private readonly record struct ReferenceGroup(string? SiteId, string Locale);

    /// <summary>
    /// Parses <c>select</c> as the Query API's projection syntax, kept to a list of top-level field keys or <c>*</c>.
    /// Nested selections, type selections, presets and reference expansion are refused; a key no asked type has is
    /// <c>badSelect</c>, and a key only some have is absent from the others' <c>fields</c>.
    /// </summary>
    private static Selection ParseSelect(OperationContext ctx, string text, IReadOnlyList<string>? types)
    {
        var selection = SelectParser.Parse(text);
        if (selection.Fragments.Count > 0)
        {
            throw BadSelect($"per-type selections like '...{selection.Fragments.Keys.First()}{{…}}' aren't supported here");
        }
        if (selection.Sys)
        {
            throw BadSelect("'sys' isn't supported here; a summary has its own system fields");
        }
        foreach (var (name, field) in selection.Fields)
        {
            if (field.Presets.Count > 0)
            {
                throw BadSelect($"image presets on '{name}' aren't supported here");
            }
            if (field.Expand is not null || field.Nested is not null)
            {
                throw BadSelect($"nested selections on '{name}', and expanding references, aren't supported here");
            }
        }
        IReadOnlyList<ContentTypeSchema> asked = types is { Count: > 0 } keys
            ? [.. keys.Select(key => ctx.Schema.FindTypeOrAlias(key)!)]
            : [.. ctx.Schema.Types.Where(t => t.CanBeEntry)];
        foreach (var name in selection.Fields.Keys)
        {
            if (!asked.Any(t => Selectable(t, name) is not null))
            {
                throw BadSelect($"none of the asked types has a field '{name}'");
            }
        }
        return selection;
    }

    private static FieldSchema? Selectable(ContentTypeSchema type, string name) =>
        type.FindByAlias(name) ?? type.Computed.FirstOrDefault(c => c.Key == name);

    private static ProblemException BadSelect(string message) =>
        Fail.Usage(UsageReason.BadSelect, $"The select can't be applied: {message}.",
            "Select top-level field keys, comma-separated, or * for all fields.",
            [new ProblemError("/select", "badSelect", message)]);

    /// <summary>
    /// The most stored JSON of entries one page with <c>select</c> loads: 4 000 000 characters, the answer's own
    /// limit. A page loads the leading entries that fit it, always at least one, and ends there with its cursor.
    /// </summary>
    internal const int MaxLoadedJson = 4_000_000;

    /// <summary>
    /// Reads a page with <c>fields</c> in each summary, building the same view <c>entries.get</c> builds for each entry
    /// (in its summary locale and the same changeset), all inputs and reference stubs read in bulk. The page loads only
    /// the leading entries whose stored drafts and versions fit <see cref="MaxLoadedJson"/>; it ends early when its
    /// selected fields pass <see cref="MaxFieldsJson"/> too, and its <c>next</c> continues after the last entry given;
    /// at least one entry is always returned.
    /// </summary>
    private static async ValueTask<EntryList> FindWithSelectAsync(
        OperationContext ctx, IReadOnlyList<EntryFindRow> rows, int limit, string sort, bool descending,
        Guid? changeset, string? requestedLocale, Selection selection, CancellationToken ct)
    {
        var page = rows.Take(limit).ToList();
        var sizes = await ctx.Content.GetEntrySizesAsync([.. page.Select(r => r.Id)], changeset, ct).ConfigureAwait(false);
        var loadedRows = new List<EntryFindRow>();
        long loading = 0;
        foreach (var row in page)
        {
            var size = sizes.GetValueOrDefault(row.Id);
            if (loadedRows.Count > 0 && loading + size > MaxLoadedJson)
            {
                break;
            }
            loadedRows.Add(row);
            loading += size;
        }
        var ids = loadedRows.Select(r => r.Id).ToList();
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct, only: new DraftsOf(changeset)).ConfigureAwait(false);
        var candidates = new List<SelectCandidate>();
        foreach (var row in loadedRows)
        {
            if (!inputs.TryGetValue(row.Id, out var input))
            {
                continue;
            }
            var (shown, shared, layer) = LoadForSummaryWithLayer(ctx, input, changeset);
            var locale = LocaleFor(ctx, shown, requestedLocale);
            candidates.Add(new SelectCandidate(row, shown, shared, layer, locale, layer.CurrentFields(locale)));
        }
        if (candidates.Count == 0)
        {
            // Every loaded entry went away since the page was found; those the page had no room for come next.
            return new EntryList([], loadedRows.Count < page.Count || rows.Count > limit ? EncodeCursor(sort, descending, loadedRows[^1]) : null);
        }
        var (references, fitting) = await PrefetchReferencesAsync(ctx, candidates, ct).ConfigureAwait(false);
        var included = new List<(SelectCandidate Candidate, JsonObject Fields, IReadOnlyList<string>? Withheld)>();
        long total = 0;
        foreach (var candidate in candidates.Take(fitting))
        {
            var (built, withheld) = await EntryLoader.CompleteFieldsAsync(ctx, candidate.Layer, candidate.Locale, candidate.RawFields, null, references.LoaderFor(ctx, candidate.Group(ctx)), ct).ConfigureAwait(false);
            var selectedKeys = SelectedKeys(candidate.Layer.Type, selection);
            var fields = ProjectFields(built, selectedKeys);
            var named = FilterWithheld(withheld, selectedKeys);
            total += fields.ToJsonString().Length;
            included.Add((candidate, fields, named));
            if (total > MaxFieldsJson)
            {
                break;
            }
        }
        var includedIds = included.Select(i => i.Candidate.Row.Id).ToList();
        var routes = (await ctx.Content.GetCanonicalRoutesAsync(includedIds, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var names = await ActorNames.LoadAsync(ctx, included.Select(i => i.Candidate.Row.LastEditBy.Id), ct).ConfigureAwait(false);
        var leases = await EditLeases.LoadAsync(ctx, includedIds, ct).ConfigureAwait(false);
        var items = new List<EntrySummary>();
        foreach (var (candidate, fields, withheld) in included)
        {
            var row = candidate.Row;
            items.Add(Summarize(ctx, candidate.Shown, candidate.Locale, routes[row.Id]) with
            {
                Layer = candidate.Shared ? SharedLayerName : null,
                LastEdit = new EntryEdit(row.LastEditAt, names.View(row.LastEditBy)),
                ScheduledAt = row.ScheduledAt,
                Deleted = candidate.Layer.Entry.Lifecycle == "active" ? null : true,
                Leases = [.. leases[row.Id]],
                Fields = fields,
                Withheld = withheld,
            });
        }
        var endedEarly = included.Count < candidates.Count || loadedRows.Count < page.Count;
        var lastRow = included.Count > 0 ? included[^1].Candidate.Row : loadedRows.Count > 0 ? loadedRows[^1] : null;
        var next = endedEarly && lastRow is not null
            ? EncodeCursor(sort, descending, lastRow)
            : rows.Count > limit && page.Count > 0 ? EncodeCursor(sort, descending, page[^1]) : null;
        return new EntryList(items, next);
    }

    /// <summary>What one entry may still prefetch: as many shared components (1 000) and as much JSON (4 000 000 characters) as ReferenceExpander allows.</summary>
    private sealed class PrefetchRoom
    {
        public int Components { get; private set; } = ReferenceExpander.MaxShared;

        public long Size { get; private set; } = ReferenceExpander.MaxSharedSize;

        public bool Take() => Components-- > 0;

        public void Brought(int size)
        {
            Size -= size;
            if (Size <= 0)
            {
                Components = 0;
            }
        }
    }

    /// <summary>A value scanned for references to prefetch, with the room of the entry it belongs to.</summary>
    private sealed record PrefetchTarget(int Entry, PrefetchRoom Room, ReferenceGroup Group, IFieldSet Set, JsonObject Values);

    /// <summary>
    /// Loads every reference stub a page of entries with selected fields needs, one storage read per reference group
    /// and shared-component level, never one per entry. Each entry's shared components are prefetched within the
    /// expander's own limits (<see cref="ReferenceExpander.MaxShared"/>, <see cref="ReferenceExpander.MaxSharedSize"/>);
    /// anything past them is left to the fallback loader, which reads it as entries.get reads it. The page's shared
    /// components together stay within <see cref="MaxLoadedJson"/>, by sizes read before them: <c>Fitting</c> is how many
    /// leading entries there was room for, at least one.
    /// </summary>
    private static async ValueTask<(FindReferenceCache Cache, int Fitting)> PrefetchReferencesAsync(OperationContext ctx, IReadOnlyList<SelectCandidate> candidates, CancellationToken ct)
    {
        var cache = new FindReferenceCache();
        var pending = new List<PrefetchTarget>();
        var fitting = candidates.Count;
        long loading = 0;
        foreach (var (i, candidate) in candidates.Index())
        {
            pending.Add(new PrefetchTarget(i, new PrefetchRoom(), candidate.Group(ctx), candidate.Layer.Type, candidate.RawFields));
        }
        for (var round = 0; round <= ReferenceExpander.MaxDepth && pending.Count > 0; round++)
        {
            var scans = new List<(PrefetchTarget Target, List<(Guid Id, bool Whole)> Occurrences)>();
            var leftForRound = new Dictionary<PrefetchRoom, int>();
            foreach (var target in pending)
            {
                leftForRound.TryAdd(target.Room, round >= ReferenceExpander.MaxDepth ? 0 : target.Room.Components);
            }
            foreach (var target in pending)
            {
                var left = leftForRound[target.Room];
                var occurrences = new List<(Guid Id, bool Whole)>();
                foreach (var occurrence in ReferenceExpander.Unexpanded(ctx.Schema, target.Set, target.Values, null, null, left))
                {
                    occurrences.Add(occurrence);
                    if (occurrence.Whole)
                    {
                        left--;
                    }
                }
                leftForRound[target.Room] = Math.Max(0, left);
                scans.Add((target, occurrences));
            }
            // The round's shared components in the entries' order, until one doesn't fit: the page ends before its entry.
            var sizes = new Dictionary<ReferenceGroup, IReadOnlyDictionary<Guid, long>>();
            foreach (var shared in scans.GroupBy(s => s.Target.Group))
            {
                var missing = shared.SelectMany(s => s.Occurrences).Where(o => o.Whole && cache.Needs(shared.Key, o.Id, whole: true)).Select(o => o.Id).Distinct().ToList();
                if (missing.Count > 0)
                {
                    sizes[shared.Key] = await ctx.Content.GetReferencedSizesAsync(shared.Key.SiteId, ctx.Schema.ReadingChain(shared.Key.SiteId, shared.Key.Locale), missing, ct).ConfigureAwait(false);
                }
            }
            var counted = new HashSet<(ReferenceGroup, Guid)>();
            foreach (var (target, occurrences) in scans)
            {
                long added = 0;
                foreach (var (id, whole) in occurrences)
                {
                    if (whole && sizes.TryGetValue(target.Group, out var known) && known.TryGetValue(id, out var size) && counted.Add((target.Group, id)))
                    {
                        added += size;
                    }
                }
                if (added > 0 && loading + added > MaxLoadedJson && target.Entry > 0)
                {
                    fitting = target.Entry;
                    break;
                }
                loading += added;
            }
            scans.RemoveAll(s => s.Target.Entry >= fitting);
            foreach (var wanted in scans.GroupBy(s => s.Target.Group))
            {
                var group = wanted.Key;
                var missing = wanted.SelectMany(s => s.Occurrences).Where(o => cache.Needs(group, o.Id, o.Whole)).ToList();
                var asked = missing.Select(o => o.Id).Distinct().ToList();
                var missingWhole = missing.Where(o => o.Whole).Select(o => o.Id).Distinct().ToList();
                if (asked.Count == 0)
                {
                    continue;
                }
                var rows = await ctx.Content.GetReferencedAsync(group.SiteId, ctx.Schema.ReadingChain(group.SiteId, group.Locale), asked, missingWhole, ct).ConfigureAwait(false);
                cache.Merge(group, EntryLoader.ReferencedForReader(ctx, rows), asked, missingWhole);
            }
            var next = new List<PrefetchTarget>();
            foreach (var (target, occurrences) in scans)
            {
                foreach (var (id, whole) in occurrences)
                {
                    if (!whole || !target.Room.Take())
                    {
                        continue;
                    }
                    if (cache.TryGet(target.Group, id, out var entry))
                    {
                        target.Room.Brought(entry.Size);
                        if (entry.Fields is not null && ctx.Schema.FindTypeOrAlias(entry.Type) is { } type)
                        {
                            next.Add(new PrefetchTarget(target.Entry, target.Room, target.Group, type, type.Upgrade(entry.Fields)));
                        }
                    }
                }
            }
            pending = next;
        }
        return (cache, fitting);
    }

    /// <summary>What reference stubs were read for a page, by reference group and id; a fallback read fills a gap the prefetch left.</summary>
    private sealed class FindReferenceCache
    {
        private readonly Dictionary<ReferenceGroup, Dictionary<Guid, ReferencedEntry>> _known = [];
        private readonly Dictionary<ReferenceGroup, HashSet<Guid>> _asked = [];
        private readonly Dictionary<ReferenceGroup, HashSet<Guid>> _whole = [];

        public bool Needs(ReferenceGroup group, Guid id, bool whole) =>
            !_asked.TryGetValue(group, out var asked) || !asked.Contains(id)
            || (whole && !(_whole.TryGetValue(group, out var wholeIds) && wholeIds.Contains(id)));

        public void Merge(ReferenceGroup group, IReadOnlyDictionary<Guid, ReferencedEntry> entries, IEnumerable<Guid> asked, IEnumerable<Guid> whole)
        {
            if (!_known.TryGetValue(group, out var known))
            {
                _known[group] = known = [];
            }
            foreach (var (id, entry) in entries)
            {
                known[id] = entry;
            }
            if (!_asked.TryGetValue(group, out var askedIds))
            {
                _asked[group] = askedIds = [];
            }
            askedIds.UnionWith(asked);
            if (!_whole.TryGetValue(group, out var wholeIds))
            {
                _whole[group] = wholeIds = [];
            }
            wholeIds.UnionWith(whole);
        }

        public bool TryGet(ReferenceGroup group, Guid id, out ReferencedEntry entry)
        {
            if (_known.TryGetValue(group, out var known) && known.TryGetValue(id, out var found))
            {
                entry = found;
                return true;
            }
            entry = null!;
            return false;
        }

        public ReferenceExpander.Loader LoaderFor(OperationContext ctx, ReferenceGroup group) =>
            async (ids, whole, ct) =>
            {
                var missing = ids.Where(id => Needs(group, id, whole.Contains(id))).ToList();
                if (missing.Count > 0)
                {
                    var wholeMissing = missing.Where(whole.Contains).ToList();
                    var rows = await ctx.Content.GetReferencedAsync(group.SiteId, ctx.Schema.ReadingChain(group.SiteId, group.Locale), missing, wholeMissing, ct).ConfigureAwait(false);
                    Merge(group, EntryLoader.ReferencedForReader(ctx, rows), missing, wholeMissing);
                }
                var result = new Dictionary<Guid, ReferencedEntry>();
                foreach (var id in ids)
                {
                    if (TryGet(group, id, out var entry))
                    {
                        result[id] = entry;
                    }
                }
                return result;
            };
    }

    /// <summary>The canonical keys a selection asks for of <paramref name="type"/>; null for every field (<c>*</c>).</summary>
    private static HashSet<string>? SelectedKeys(ContentTypeSchema type, Selection selection)
    {
        if (selection.IncludesAll)
        {
            return null;
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in selection.Fields.Keys)
        {
            if (type.FindByAlias(name) is { } field)
            {
                keys.Add(field.Key);
            }
            else if (type.Computed.FirstOrDefault(c => c.Key == name) is { } computed)
            {
                keys.Add(computed.Key);
            }
        }
        return keys;
    }

    /// <summary>Keeps the selected top-level fields of a type's view, in the order entries.get gives them.</summary>
    private static JsonObject ProjectFields(JsonObject fields, HashSet<string>? keys)
    {
        if (keys is null)
        {
            return fields;
        }
        var result = new JsonObject();
        foreach (var (key, value) in fields)
        {
            if (keys.Contains(key))
            {
                result[key] = value?.DeepClone();
            }
        }
        return result;
    }

    /// <summary>The withheld field names that the selection asked for; null when none was.</summary>
    private static IReadOnlyList<string>? FilterWithheld(IReadOnlyList<string>? withheld, HashSet<string>? selectedKeys)
    {
        if (withheld is null)
        {
            return null;
        }
        if (selectedKeys is null)
        {
            return withheld.Count == 0 ? null : withheld;
        }
        var kept = withheld.Where(selectedKeys.Contains).ToList();
        return kept.Count == 0 ? null : kept;
    }

    /// <summary>The <see cref="EntrySummary.Layer"/> of a summary read from the shared draft in a changeset's view.</summary>
    internal const string SharedLayerName = "shared";

    /// <summary>
    /// The entry as a summary reads it in a layer: as the layer has it, except in a changeset's view of an entry the
    /// changeset holds no draft of and that was never published (its invariant part has no published version, now or
    /// before), which reads as its shared draft has it (<c>shared</c> true): the changeset's view would have nothing of it
    /// but defaults. The find keys' published view, which a changeset's listing reads for the entries it doesn't touch,
    /// takes such an entry's title from its shared draft in the same way. A changeset that records the
    /// entry's deletion (or unpublishing) doesn't fall back: its view takes the entry away, and the shared draft must not
    /// show it as live there.
    /// </summary>
    internal static (LoadedEntry Loaded, bool Shared) LoadForSummary(OperationContext ctx, EntryInputs input, Guid? layer)
    {
        var (shown, shared, _) = LoadForSummaryWithLayer(ctx, input, layer);
        return (shown, shared);
    }

    /// <summary><see cref="LoadForSummary"/>, with the layer's own view too (the same object when it isn't the shared draft's).</summary>
    internal static (LoadedEntry Shown, bool Shared, LoadedEntry Layer) LoadForSummaryWithLayer(OperationContext ctx, EntryInputs input, Guid? layer)
    {
        var loaded = EntryLoader.Load(ctx, input, layer);
        return layer is { } changeset && ReadsShared(loaded) && input.Drafts.Any(d => d.ChangesetId is null) && !TakenDownIn(input, changeset)
            ? (EntryLoader.Load(ctx, input, null), true, loaded)
            : (loaded, false, loaded);
    }

    /// <summary>Whether a changeset's view of an entry falls back to its shared draft (see <see cref="LoadForSummary"/>), before the changeset's recorded changes are asked.</summary>
    internal static bool ReadsShared(LoadedEntry loaded) =>
        loaded.Layer is not null && loaded.Invariant.Part.FirstPublishedAt is null && loaded.AllParts.All(p => p.Draft is null);

    /// <summary>Whether the changeset records the entry's deletion or unpublishing.</summary>
    internal static bool TakenDownIn(EntryInputs input, Guid changeset) =>
        input.Changes.Any(c => c.ChangesetId == changeset && c.Kind is Changesets.ChangeKinds.Delete or Changesets.ChangeKinds.Unpublish);

    /// <summary>
    /// The locale a summary is read in: the one asked for when the entry has it, else the entry's default
    /// (<see cref="SummaryLocale"/>).
    /// </summary>
    internal static string? LocaleFor(OperationContext ctx, LoadedEntry loaded, string? requested) =>
        requested is not null && (loaded.Type.HasVariants ? loaded.VisibleVariant(requested) is not null : EntryLoader.EntryLocales(ctx.Schema, loaded.Entry).Contains(requested))
            ? requested
            : SummaryLocale(ctx, loaded);

    /// <summary>
    /// The locale an entry is summarised in when none is asked for: its default locale when it has a variant there in the
    /// layer's view, else the first locale it has, by code (as <see cref="EntrySummary.Locales"/> lists them), so an entry
    /// written in another language only still has its title, status and URL. Null for a type without variants. The title sort's
    /// keys follow the same rule (<c>refresh_entry_find_keys</c>, and the content store's walk over a changeset's entries),
    /// except that an entry with nothing in the view has no title to sort by there and comes last.
    /// </summary>
    internal static string? SummaryLocale(OperationContext ctx, LoadedEntry loaded)
    {
        var standard = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, null);
        if (standard is null || loaded.VisibleVariant(standard) is not null)
        {
            return standard;
        }
        if (loaded.Variants.Values.Where(v => v.Exists).Select(v => v.Locale).Min(StringComparer.Ordinal) is { } first)
        {
            return first;
        }
        // Nothing of it in this view (unpublished, in a changeset that doesn't draft it): where it was last published.
        return loaded.Variant(standard)?.LastPublished is not null ? standard
            : loaded.Variants.Values.Where(v => v.LastPublished is not null).Select(v => v.Locale).Min(StringComparer.Ordinal) ?? standard;
    }

    /// <summary>An entry's summary with its address in the layer, from <see cref="IContentStore.GetPageAddressesAsync"/>.</summary>
    internal static EntrySummary Summarize(OperationContext ctx, LoadedEntry loaded, string? locale, IEnumerable<PageAddressRow> pages)
    {
        var readLocale = locale ?? EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId);
        var page = loaded.Type.IsPage ? pages.FirstOrDefault(p => p.SiteId == loaded.Entry.SiteId && p.Locale == readLocale) : null;
        return Summarize(ctx, loaded, locale, Enumerable.Empty<RouteRow>()) with
        {
            Url = page?.Published,
            Address = EntryLoader.AddressFor(ctx.Actor, loaded.Type, page?.Published, page?.InLayer),
        };
    }

    /// <summary>An entry's summary in a locale, from what was loaded: no reads (the title is a plain field, no references are expanded).</summary>
    internal static EntrySummary Summarize(OperationContext ctx, LoadedEntry loaded, string? locale, IEnumerable<RouteRow> routes)
    {
        var type = loaded.Type;
        var entry = loaded.Entry;
        var readLocale = locale ?? EntryLoader.DefaultLocale(ctx.Schema, entry.SiteId);
        var path = type.IsPage && entry.SiteId is { } siteId ? routes.FirstOrDefault(r => r.SiteId == siteId && r.Locale == readLocale)?.Path : null;
        var url = path == DraftProjection.NoPath ? null : path;
        var locales = loaded.Variants.Values.Where(v => v.Exists).Select(v => v.Locale).Order(StringComparer.Ordinal).ToList();
        IReadOnlyList<EntryLocaleStatus> statuses = type.HasVariants
            ? [.. locales.Select(l => new EntryLocaleStatus(l, StatusIn(loaded, l)))]
            : [new EntryLocaleStatus(null, StatusIn(loaded, readLocale))];
        var (untilEntry, untilLocale) = PublishUntilRules.OwnTimes(loaded, type.HasVariants ? readLocale : null);
        return new EntrySummary(entry.Id, entry.Type, locale, EntryLoader.Title(type, loaded.CurrentFields(locale)), StatusIn(loaded, readLocale), entry.SiteId, url,
            locales, type.IsPage ? loaded.CurrentParent : null, loaded.PartsFor(readLocale).Max(p => p.Part.UpdatedAt))
        {
            Statuses = statuses,
            HasDraftChanges = loaded.AllParts.Any(p => p.Draft is { ChangedFields.Count: > 0 }),
            Asset = type.Manifest.AssetKind is null ? null : AssetFile(type, loaded.CurrentFields(locale)) is { } file ? file with { Described = Described(loaded) } : null,
            Visibility = VisibilityRule.Parse(loaded.Visibility) is { IsPublic: false } own ? own.ToNames() : null,
            VisibilityChanged = loaded.VisibilityChange is { } change && change != entry.Visibility ? true : null,
            PublishUntil = PublishUntilRules.Effective(loaded, type.HasVariants ? readLocale : null),
            PublishUntilEntry = untilEntry,
            PublishUntilLocale = untilLocale,
            PublishUntilFailed = TreeCycles.Shown(ctx.Actor, loaded.PartsFor(readLocale).Select(p => p.Part.PublishUntilFailure).FirstOrDefault(f => f is not null)),
        };
    }

    /// <summary>Whether a field that isn't the file holds something its type didn't give it, in any of the entry's languages.</summary>
    private static bool Described(LoadedEntry loaded)
    {
        IEnumerable<string?> locales = loaded.Type.HasVariants ? loaded.Variants.Values.Where(v => v.Exists).Select(v => (string?)v.Locale).DefaultIfEmpty(null) : [null];
        return locales.Select(loaded.CurrentFields).Any(values => loaded.Type.Fields.Any(f => f.Kind != Aronia.Schema.FieldKind.Blob
            && values[f.Key] is { } value && !Content.FieldValues.IsEmpty(f, value) && !System.Text.Json.Nodes.JsonNode.DeepEquals(value, f.CreateDefault())));
    }

    /// <summary>An asset type's file from its <c>blob</c> field as written (the host fills in what it read from the blob when it is saved).</summary>
    internal static AssetFileSummary? AssetFile(Aronia.Schema.ContentTypeSchema type, System.Text.Json.Nodes.JsonObject fields)
    {
        var field = type.Fields.FirstOrDefault(f => f.Kind == Aronia.Schema.FieldKind.Blob);
        if (field is null || fields[field.Key] is not System.Text.Json.Nodes.JsonObject blob || blob["sha256"]?.GetValue<string>() is not { } sha256)
        {
            return null;
        }
        static T? Get<T>(System.Text.Json.Nodes.JsonNode? node) where T : struct =>
            node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<T>(out var result) ? result : null;
        static string? Text(System.Text.Json.Nodes.JsonNode? node) =>
            node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var result) ? result : null;
        var focal = blob["focalPoint"] is System.Text.Json.Nodes.JsonObject point && Get<double>(point["x"]) is { } x && Get<double>(point["y"]) is { } y
            ? new FocalPoint(x, y)
            : (FocalPoint?)null;
        return new AssetFileSummary(sha256, Text(blob["name"]), Text(blob["mediaType"]), Get<long>(blob["size"]), Get<int>(blob["width"]), Get<int>(blob["height"]))
        {
            FocalPoint = focal,
        };
    }

    /// <summary>The status a read in a locale reports (as entries.get does): live or not, and with draft changes or not.</summary>
    internal static EntryStatus StatusIn(LoadedEntry loaded, string locale)
    {
        var live = loaded.Type.HasVariants ? loaded.IsLive(locale) : loaded.Invariant.Published is not null;
        var changed = loaded.PartsFor(locale).Any(p => p.Draft is { ChangedFields.Count: > 0 });
        return !live ? EntryStatus.Unpublished : changed ? EntryStatus.Changed : EntryStatus.Published;
    }

    internal static string Escape(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>A media type (<c>image/png</c>) or a type with <c>*</c> (<c>image/*</c>) as a lower-case <c>LIKE</c> pattern; null when it is neither.</summary>
    internal static string? MediaTypePattern(string mediaType)
    {
        var text = mediaType.Trim().ToLowerInvariant();
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        static bool Token(string part) => part.Length is > 0 and <= 127 && part.All(c => char.IsAsciiLetterOrDigit(c) || "!#$&^_.+-".Contains(c, StringComparison.Ordinal));
        if (slash <= 0 || !Token(text[..slash]))
        {
            return null;
        }
        var subtype = text[(slash + 1)..];
        return subtype == "*" ? Escape(text[..slash]) + "/%" : Token(subtype) ? Escape(text) : null;
    }

    // Cursors: base64url of "{sort}|{key}|{id}", the key the last row's sort key (ticks, or the title as sorted). A cursor
    // from before sorting ("{ticks}:{id}") is the default order's.

    /// <summary>The sort tag of a title cursor: its key version is part of it, so an older cursor is refused.</summary>
    private static string TitleSortTag => EntrySorts.Title + Aronia.Content.SortKeys.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string EncodeCursor(string sort, bool descending, EntryFindRow row)
    {
        var key = sort switch
        {
            EntrySorts.Title => row.TitleKey ?? "",
            EntrySorts.UpdatedAt => row.LastEditAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => row.CreatedAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var tag = sort == EntrySorts.Title ? TitleSortTag : sort;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{(descending ? "-" : "")}{tag}|{key}|{row.Id}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static EntryFindPosition? DecodeCursor(string? cursor, string sort, bool descending)
    {
        if (cursor is null)
        {
            return null;
        }
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=')));
            string order, key;
            Guid id;
            if (!text.Contains('|', StringComparison.Ordinal))
            {
                var parts = text.Split(':');
                (order, key, id) = ("-" + EntrySorts.CreatedAt, parts[0], Guid.Parse(parts[1]));
            }
            else
            {
                var first = text.IndexOf('|', StringComparison.Ordinal);
                var last = text.LastIndexOf('|');
                (order, key, id) = (text[..first], text[(first + 1)..last], Guid.Parse(text[(last + 1)..]));
            }
            var tag = sort == EntrySorts.Title ? TitleSortTag : sort;
            if (order != (descending ? "-" : "") + tag || (sort == EntrySorts.Title && key.Length > 0 && !Aronia.Content.SortKeys.IsKey(key)))
            {
                throw new FormatException("The cursor is another sort's, or its key isn't one.");
            }
            return sort == EntrySorts.Title
                ? new EntryFindPosition(null, key, id)
                : new EntryFindPosition(new DateTimeOffset(long.Parse(key, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.Zero), null, id);
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException or ArgumentException)
        {
            throw Fail.Usage(UsageReason.BadInput, "'cursor' isn't a cursor this operation gave out for this sort.", "Pass the 'next' of the previous page, unchanged, with the same sort.",
                [new ProblemError("/cursor", "badInput", "not a cursor from entries.find with this sort")]);
        }
    }
}
