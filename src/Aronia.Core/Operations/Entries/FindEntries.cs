using System.Text.Json.Nodes;
using System.Text;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[McpTool("find_entries", Assistant = true, Title = "Find entries", Description = "Find entries by type, site, a text in their title (drafts included), status (draft, published, changed, scheduled, deleted), locale, who last edited them (editedBy: me) or an asset's media type; newest first, or sorted by title or last edit. Returns summaries (id, title, status per locale, URL, last edit); read one with get_entry. Page with cursor = next.")]
[Operation("entries.find", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Find entries as the Authoring API sees them (drafts included): by type and site, a text in their title, status, locale, who last edited them and an asset's media type; newest first, or by title or last edit; a page at a time. Each item is a summary (title, status and status per locale, URL, locales, last edit, scheduled publish); read one with entries.get.")]
[HttpEndpoint("GET", "entries")]
[OperationExample("Articles whose title mentions spring", """{ "type": ["article"], "q": "spring" }""")]
[OperationExample("Everything in a site, 50 at a time", """{ "site": "main", "limit": 50 }""")]
[OperationExample("As a changeset has them", """{ "type": ["article"], "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("What I edited, most recent first", """{ "editedBy": "me", "sort": "-updatedAt" }""")]
[OperationExample("Published pages with unpublished changes in Norwegian, by title", """{ "status": "changed", "locale": "nb", "sort": "title" }""")]
[OperationExample("Images", """{ "mediaType": "image/*" }""")]
[OperationReasons(UsageReason.UnknownType, NotFoundReason.Site, NotFoundReason.Changeset, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FindEntries : IOperation<EntryList>, IValidatableOperation
{
    /// <summary>Content type keys to include (all when empty).</summary>
    public IReadOnlyList<string>? Type { get; init; }

    /// <summary>Only entries of this site (shared entries have none).</summary>
    public string? Site { get; init; }

    /// <summary>Text to look for in the entry's title (in any locale, published or drafted), case-insensitively.</summary>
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

    public IEnumerable<ProblemError> Validate()
    {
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
        var sort = op.Sort?.TrimStart('-') ?? EntrySorts.CreatedAt;
        var descending = op.Sort is null || op.Sort.StartsWith('-');
        var deleted = op.Deleted || op.Status == EntryFindStatuses.Deleted;
        var pattern = op.Q is { Length: > 0 } q ? "%" + Escape(q) + "%" : null;
        var query = new EntryFindQuery(op.Changeset, limit + 1)
        {
            Types = types,
            SiteId = op.Site,
            ReadableSites = ctx.Actor.ReadableSites,
            Deleted = deleted,
            TitlePatterns = pattern is null ? null : [pattern],
            Status = op.Status is EntryFindStatuses.Deleted ? null : op.Status,
            Locale = op.Locale,
            VariantTypes = [.. ctx.Schema.Types.Where(t => t.HasVariants).Select(t => t.Key)],
            SitesWithLocale = op.Locale is { } l ? [.. ctx.Schema.Sites.Where(s => s.Locales.Contains(l)).Select(s => s.Id)] : [],
            EditedBy = op.EditedBy?.Trim() is { } by ? by == "me" ? ctx.Actor.Id : by : null,
            BlobFields = op.MediaType is null ? [] : [.. ctx.Schema.Types.SelectMany(t => t.Fields).Where(f => f.Kind == Aronia.Schema.FieldKind.Blob).Select(f => f.Key).Distinct()],
            MediaTypePattern = op.MediaType is { } media ? MediaTypePattern(media) : null,
            PublishUntilFailed = op.PublishUntilFailed,
            Sort = sort,
            Descending = descending,
            TitleLocale = op.Locale,
            TitleFields = op.Changeset is null ? [] : [.. ctx.Schema.Types.Where(t => types is null || types.Contains(t.Key)).SelectMany(t => t.TitleFields.Select(f => (t.Key, f)))],
            DefaultLocales = ctx.Schema.Sites.ToDictionary(s => s.Id, s => s.DefaultLocale, StringComparer.Ordinal),
            SharedDefaultLocale = EntryLoader.DefaultLocale(ctx.Schema, null),
            After = DecodeCursor(op.Cursor, sort, descending),
        };
        var rows = await ctx.Content.FindEntriesAsync(query, ct).ConfigureAwait(false);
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
