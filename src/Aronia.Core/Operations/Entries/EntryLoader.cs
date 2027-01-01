using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// One part (the invariant part or a variant) with its published version and its draft in one layer:
/// <see cref="Draft"/> is the shared draft when <see cref="Layer"/> is null, otherwise that changeset's draft.
/// </summary>
internal sealed record PartState(PartSchema Schema, PartRow Part, DraftRow? Draft, VersionRow? Published)
{
    /// <summary>The changeset whose draft <see cref="Draft"/> is; null for the shared drafts.</summary>
    public Guid? Layer { get; init; }

    /// <summary>In a changeset layer, the part's shared draft (what forking "from shared" copies).</summary>
    public DraftRow? SharedInChangeset { get; init; }

    /// <summary>The part's shared draft, whichever layer this state reads.</summary>
    public DraftRow? SharedDraft => Layer is null ? Draft : SharedInChangeset;

    /// <summary>Whether the part exists in this layer's view: it is published, or the layer has a draft of it.</summary>
    public bool Exists => Published is not null || Draft is not null;

    /// <summary>
    /// The revision of this part's view in its layer: the shared view's lives on the part; a changeset's on its draft,
    /// or, for a part it hasn't forked, the published view's.
    /// </summary>
    public long ViewRevision => Layer is null ? Part.Revision : Draft?.Revision ?? Part.PublishedRevision;

    /// <summary>The revision at which a field of this part's view last changed.</summary>
    public long FieldRevision(string field)
    {
        var revisions = Layer is null ? Part.FieldRevisions : Draft?.FieldRevisions ?? Part.PublishedFieldRevisions;
        return revisions[field] is JsonValue value ? (long)FieldValues.AsDouble(value) : 0;
    }

    public string Locale => Part.Locale;

    public bool IsInvariant => Schema.IsInvariant;

    /// <summary>
    /// For a part that was published and then unpublished, the version it was last published as. Its drafts stay based
    /// on it, so unpublishing changes no draft's view or changed fields.
    /// </summary>
    public VersionRow? LastPublished { get; init; }

    /// <summary>What the part's drafts are based on: the published version, or the last one for an unpublished part.</summary>
    public VersionRow? Base => Published ?? LastPublished;

    /// <summary>
    /// A variant's values for fields localized since its base was written: the invariant part's value from before the
    /// field was localized, read until the variant sets (and publishes) its own.
    /// </summary>
    public JsonObject? Fallback { get; init; }

    /// <summary>
    /// A variant's draft values for fields localized since: the invariant draft's (in this layer) change to the field,
    /// made before the field was localized and not yet published. The variant shows it until it sets its own.
    /// </summary>
    public JsonObject? DraftFallback { get; init; }

    /// <summary>The stored values the part's drafts are based on (the defaults when never published), with <see cref="Fallback"/> filled in.</summary>
    private JsonObject BaseData(Func<string, bool>? only = null)
    {
        var data = only is null ? (JsonObject?)Base?.Data.DeepClone() ?? Schema.CreateDefaults() : [];
        if (only is not null)
        {
            foreach (var (key, value) in Base?.Data ?? Schema.CreateDefaults())
            {
                if (only(key))
                {
                    data[key] = value?.DeepClone();
                }
            }
        }
        foreach (var (key, value) in Fallback ?? [])
        {
            if ((Base is null || !Base.Data.ContainsKey(key)) && only?.Invoke(key) != false)
            {
                data[key] = value?.DeepClone();
            }
        }
        return data;
    }

    /// <summary>The stored values the part's drafts are based on (read-only: the published version's data, or fresh fallback values).</summary>
    public JsonObject? BaseStored => Fallback is null ? Base?.Data : BaseData();

    /// <summary>The values the part's drafts are based on, in this part's shape; the defaults when never published.</summary>
    public JsonObject BaseFields => Schema.Upgrade(BaseStored);

    /// <summary><see cref="BaseFields"/> with only <paramref name="fields"/>' values.</summary>
    public JsonObject BaseOf(IReadOnlyCollection<string> fields) => Schema.UpgradeOnly(BaseStored, fields);

    /// <summary>
    /// The stored values the authoring view is made of: the shared draft's changed fields over what is published now,
    /// including keys the running schema doesn't know. Writes start from this, so they keep those keys.
    /// </summary>
    public JsonObject RawCurrent => Raw(null);

    /// <summary>What of <see cref="RawCurrent"/> a write carries beside the part's fields (<see cref="PartSchema.Carries"/>): nearly always nothing.</summary>
    public JsonObject RawCarried => Raw(Schema.Carries);

    /// <summary><see cref="RawCurrent"/>, or what of it is stored under the keys <paramref name="only"/> takes.</summary>
    internal JsonObject Raw(Func<string, bool>? only)
    {
        var published = BaseData(only);
        if (Draft is not null)
        {
            Drafts.OverlayInPlace(published, Draft.Data, only is null ? Draft.ChangedFields : Draft.ChangedFields.Where(only));
        }
        foreach (var (key, value) in DraftFallback ?? [])
        {
            if ((Draft is null || !Draft.ChangedFields.Contains(key)) && (Base is null || !Base.Data.ContainsKey(key)) && only?.Invoke(key) != false)
            {
                published[key] = value?.DeepClone();
            }
        }
        return published;
    }

    /// <summary>
    /// The fields a draft of this part changes when it has the values in <paramref name="fields"/>, in schema order: those that differ from
    /// the base. A matched list emptied in a never-published variant equals the default but is an edit, so it counts when the draft
    /// changed the list before, the values change it now, or <paramref name="viewChanged"/> names it: a write on a language that
    /// starts again is compared with the live list it started from, which the draft doesn't store.
    /// </summary>
    public List<string> ChangedAt(JsonObject fields, IEnumerable<string>? viewChanged = null)
    {
        var changed = Schema.ChangedFrom(fields, BaseStored);
        if (Base is not null || !Schema.Type.HasMatchedList)
        {
            return changed;
        }
        var current = CurrentFields;
        return [.. Schema.Fields.Select(f => f.Key).Where(key => changed.Contains(key) ||
            (IsMatchedList(key) && (Draft?.ChangedFields.Contains(key) == true || !Drafts.SameValue(fields[key], current[key]) ||
                viewChanged?.Contains(key) == true)))];
    }

    /// <summary>
    /// The fields whose value in the authoring view differs from what the drafts are based on, in schema order, with both values of each. The
    /// view is the base with some fields laid over it, so only those are read and copied.
    /// </summary>
    public (List<string> Fields, JsonObject Before, JsonObject After) DraftedChanges()
    {
        var laid = (Draft?.ChangedFields ?? []).Concat((DraftFallback ?? []).Select(p => p.Key)).ToHashSet(StringComparer.Ordinal);
        var fields = Schema.Fields.Where(f => f.ReadKeys.Any(laid.Contains)).ToList();
        var keys = fields.Select(f => f.Key).ToList();
        var before = Schema.UpgradeOnly(BaseStored, keys);
        var after = Schema.UpgradeOnly(Raw(fields.SelectMany(f => f.ReadKeys).ToHashSet(StringComparer.Ordinal).Contains), keys);
        return ([.. keys.Where(k => !Drafts.SameValue(after[k], before[k]))], before, after);
    }

    /// <summary>The part with a copy of its published values (<see cref="LoadedEntry.ToLookThrough"/>).</summary>
    public PartState ToLookThrough() => Published is null ? this : this with { Published = Published with { Data = (JsonObject)Published.Data.DeepClone() } };

    /// <summary>The authoring view of this part: <see cref="RawCurrent"/> in its shape.</summary>
    public JsonObject CurrentFields => Schema.UpgradeTaking(RawCurrent);

    /// <summary>The authoring view of a shared draft this layer can fork from: the draft's changed fields over the
    /// part's base or defaults.</summary>
    public JsonObject SharedFields(DraftRow shared) => Schema.Upgrade(Drafts.Overlay(BaseFields, shared.Data, shared.ChangedFields));

    /// <summary>The draft's changed fields that the running schema doesn't know; they are carried, never dropped.</summary>
    public IEnumerable<string> UnknownChangedFields => Draft?.ChangedFields.Where(f => Schema.Type.FindField(f) is null) ?? [];

    /// <summary>Whether publishing this layer's draft of the part would write a version: it changes fields, or the part was never published.</summary>
    public bool HasPending => Draft is not null && (Draft.ChangedFields.Count > 0 || Published is null);

    /// <summary>The fields of the draft with an unresolved conflict marker.</summary>
    public IReadOnlyList<string> ConflictedFields => Draft is null ? [] : Conflicts.Fields(Draft.Conflicts);

    /// <summary>Whether the changeset layer records an end-time change for this part (<c>publishUntil</c>).</summary>
    public bool PublishUntilChanged { get; init; }

    /// <summary>The end time that change sets (null clears it), when <see cref="PublishUntilChanged"/>.</summary>
    public DateTimeOffset? PublishUntilChange { get; init; }

    /// <summary>The part's end time in this layer: the recorded change when it has one, else the stored time.</summary>
    public DateTimeOffset? PublishUntil => PublishUntilChanged ? PublishUntilChange : Part.PublishUntil;

    /// <summary>For a never-published variant, the entry's first live language as this layer has it; null when none is live.</summary>
    public PartState? LiveLanguage { get; init; }

    /// <summary>
    /// The version a field is edited from when this draft first changes it: the part's own base, or for a never-published
    /// variant's matched list the live language's. In a changeset that is the one the live language's list is edited from
    /// there. Other fields of a never-published variant have none: another language's text is not their original value.
    /// </summary>
    public JsonNode? BaseOf(string field) =>
        Base is { } own ? own.Id.ToString()
        : !IsMatchedList(field) ? null
        : Layer is not null && LiveLanguage is { Draft: { } draft } && draft.ChangedFields.Contains(field) ? draft.Bases[field]?.DeepClone()
        : LiveLanguage?.Published?.Id.ToString();

    /// <summary>
    /// The version a field of the shared draft is edited from. Every publish is carried into a never-published variant's
    /// shared draft, so its matched list is a change of what is live now.
    /// </summary>
    public JsonNode? SharedBaseOf(string field) =>
        Base is null && IsMatchedList(field) ? LiveLanguage?.Published?.Id.ToString() : SharedDraft?.Bases[field]?.DeepClone();

    private bool IsMatchedList(string field) => Schema.FindField(field)?.IsMatchedList(MatchedContext.Entry) == true;
}

/// <summary>
/// An entry with its type, every part, and its published placement, loaded for one operation in one layer (the shared
/// drafts, or a changeset's drafts).
/// </summary>
/// <summary>
/// Where a changeset's create put a tree page under <paramref name="Parent"/>: at <paramref name="SortKey"/> (when the
/// create named <c>after</c> or <c>before</c>), or after its siblings when the changeset publishes, ordered among the
/// pages the changeset created there by <paramref name="Order"/> (a fractional key, so they keep the order they were
/// created in).
/// </summary>
internal sealed record CreatedPlace(Guid? Parent, string? SortKey, string? Order);

internal sealed record LoadedEntry(EntryRow Entry, ContentTypeSchema Type, PartState Invariant, IReadOnlyDictionary<string, PartState> Variants, PlacementRow? Placement)
{
    /// <summary>The changeset whose drafts the parts carry; null for the shared drafts.</summary>
    public Guid? Layer => Invariant.Layer;

    /// <summary>
    /// The values a variant reads for fields localized since the invariant part was written (published, then this
    /// layer's draft over it): what a variant added now starts from, as the existing ones read it.
    /// </summary>
    public JsonObject? Fallback { get; init; }

    public PartState? Variant(string? locale) => locale is not null && Variants.TryGetValue(locale, out var part) ? part : null;

    /// <summary>A variant that exists in this layer's view (published, or drafted in the layer).</summary>
    public PartState? VisibleVariant(string? locale) => Variant(locale) is { Exists: true } part ? part : null;

    /// <summary>Every part: the invariant part, then the variants.</summary>
    public IEnumerable<PartState> AllParts => new[] { Invariant }.Concat(Variants.Values);

    /// <summary>
    /// The page's tree parent in this view: its placement's (published, or moved to in this layer's changeset), or, for a
    /// page that isn't placed, its drafted place's (<see cref="SharedPlace"/>), else the parent its drafts record (a page a
    /// changeset created). Null for a root page.
    /// </summary>
    public Guid? CurrentParent => Placement is { } placement ? placement.ParentId
        : SharedPlace is { } place ? place.ParentId
        : Invariant.Draft?.ParentId ?? Invariant.SharedDraft?.ParentId ?? Invariant.Base?.ParentId;

    /// <summary>
    /// The parent the shared draft's tree shows the page under: its placement's, else its drafted place's, else what its
    /// shared draft or published version records. Null for a root page (and for entries outside the tree).
    /// </summary>
    public Guid? SharedParent => Placement is { } placement ? placement.ParentId
        : SharedPlace is { } place ? place.ParentId
        : Invariant.SharedDraft?.ParentId ?? Invariant.Base?.ParentId;

    /// <summary>
    /// A tree page's drafted place in the shared draft while it has no placement (draft_places): the parent and sort key
    /// the shared draft's tree shows it at, in every layer that doesn't move it.
    /// </summary>
    public DraftPlaceRow? SharedPlace { get; init; }

    /// <summary>Whether this layer (a changeset) moves the page: <see cref="Placement"/> is then where it moves to.</summary>
    public bool Moved { get; init; }

    /// <summary>
    /// The entry's own visibility in this layer (<see cref="Content.VisibilityRule.Encoded"/>): a changeset's recorded
    /// <c>visibility</c> change, else the entry's (<see cref="EntryRow.Visibility"/>).
    /// </summary>
    public string Visibility => VisibilityChange ?? Entry.Visibility;

    /// <summary>The own visibility this layer (a changeset) records for the entry, applied when it publishes; null when it records none.</summary>
    public string? VisibilityChange { get; init; }

    /// <summary>
    /// For a page this layer (a changeset) created and doesn't move: where its create put it; for another page without a
    /// placement, the parent and sort key its drafts record (its draft key). Publishing takes it while the page is still
    /// under that parent.
    /// </summary>
    public CreatedPlace? Created { get; init; }

    /// <summary>The parts a read in a locale combines: the invariant part, and the locale's variant when the type has variants.</summary>
    public IEnumerable<PartState> PartsFor(string? locale)
    {
        yield return Invariant;
        if (Type.HasVariants && Variant(locale) is { } variant)
        {
            yield return variant;
        }
    }

    /// <summary>
    /// The entry with copies of its published values, for a caller that looks inside them and lets go of the copy. Looking inside a value read
    /// from storage makes a node of everything in it, many times its size, and they last as long as the value: a publish holds its entries'
    /// values until the last is written. The copy of a value nobody has looked inside shares its bytes.
    /// </summary>
    public LoadedEntry ToLookThrough() => this with
    {
        Invariant = Invariant.ToLookThrough(),
        Variants = Variants.ToDictionary(v => v.Key, v => v.Value.ToLookThrough(), StringComparer.Ordinal),
    };

    /// <summary>The authoring view of the entry in a locale, from stored values (unknown keys included).</summary>
    public JsonObject RawCurrent(string? locale) => Raw(locale, null);

    private JsonObject Raw(string? locale, Func<string, bool>? only)
    {
        var combined = Invariant.Raw(only);
        if (Type.HasVariants)
        {
            // The variant's values are freshly built by RawCurrent (or CreateDefaults): removing each from it detaches
            // the node, so the values move over without being copied.
            var variant = Variant(locale)?.Raw(only) ?? Type.Variant.CreateDefaults();
            if (variant.Count > 0)
            {
                var keys = new string[variant.Count];
                var index = 0;
                foreach (var (key, _) in variant)
                {
                    keys[index++] = key;
                }
                foreach (var key in keys)
                {
                    var value = variant[key];
                    variant.Remove(key);
                    combined[key] = value;
                }
            }
        }
        return combined;
    }

    /// <summary>The entry's title in the authoring view of a locale (<see cref="EntryLoader.Title"/>), of which only the fields it is read from are copied.</summary>
    public string? TitleIn(string? locale)
    {
        var fields = Type.Fields.Where(f => f.Kind == FieldKind.Blob || f.Key == Type.TitleField || Type.TitleFields.Contains(f.Key)).ToList();
        var stored = Raw(locale, fields.SelectMany(f => f.ReadKeys).ToHashSet(StringComparer.Ordinal).Contains);
        return EntryLoader.Title(Type, Type.UpgradeOnly(stored, [.. fields.Select(f => f.Key)]));
    }

    /// <summary>The authoring view in a locale, in the type's shape.</summary>
    public JsonObject CurrentFields(string? locale) => Type.UpgradeTaking(RawCurrent(locale));

    /// <summary>
    /// One top-level field's value as a published document has it in a locale, upgraded for this type's field without
    /// building the whole upgraded document: for reads of a field or two (a route's slug or anchor). Read-only.
    /// </summary>
    public JsonNode? PublishedFieldValue(string? locale, string key)
    {
        if (Type.FindField(key) is not { } field)
        {
            return null;
        }
        var variant = Type.HasVariants ? Variant(locale)?.Published?.Data : null;
        var invariant = Invariant.Published?.Data;
        foreach (var name in field.ReadKeys)
        {
            if (variant is not null && variant.TryGetPropertyValue(name, out var variantValue))
            {
                return field.UpgradeValue(variantValue);
            }
            if (invariant is not null && invariant.TryGetPropertyValue(name, out var invariantValue))
            {
                return field.UpgradeValue(invariantValue);
            }
        }
        return field.CreateDefault();
    }

    /// <summary>
    /// The fields a write to <paramref name="locale"/> starts from in this layer: a changeset variant that exists only
    /// in the shared drafts starts from its shared draft, which its fork copies, as if it had already been forked.
    /// </summary>
    public JsonObject WriterFields(string? locale) =>
        Variant(locale) is { Draft: null, Published: null, SharedDraft: { } shared } part
            ? part.SharedFields(shared)
            : CurrentFields(locale);

    /// <summary>The revision of a read in a locale: the newest of the parts it combines.</summary>
    public long Revision(string? locale) => PartsFor(locale).Max(p => p.ViewRevision);

    /// <summary>The revision at which a field's view last changed, from the part that holds it.</summary>
    public long FieldRevision(string field, string? locale)
    {
        var part = Type.FindField(field) is { Localized: true } ? Variant(locale) : Invariant;
        return part?.FieldRevision(field) ?? 0;
    }

    /// <summary>Whether the entry is live in a locale: its invariant part is published and, with variants, the locale's variant too.</summary>
    public bool IsLive(string locale) =>
        Invariant.Published is not null && (!Type.HasVariants || Variant(locale)?.Published is not null);

    /// <summary>
    /// Whether the entry may have been live somewhere, now or earlier: the parts a document needs were published. Its stored effective
    /// visibility is then the one its readers last had (<see cref="EntryRow.EffectiveVisibility"/>).
    /// </summary>
    public bool WasEverLive =>
        Invariant.Part?.FirstPublishedAt is not null && (!Type.HasVariants || Variants.Values.Any(v => v.Part?.FirstPublishedAt is not null));

    public LoadedEntry WithPart(PartState part) => part.IsInvariant
        ? this with { Invariant = part }
        : this with { Variants = new Dictionary<string, PartState>(Variants) { [part.Locale] = part } };
}

/// <summary>Per-field revisions of a part's authoring view.</summary>
internal static class ViewRevisions
{
    /// <summary>The part after the authoring view of <paramref name="fields"/> changed at <paramref name="revision"/>.</summary>
    public static PartRow Bump(PartRow part, IEnumerable<string> fields, long revision, DateTimeOffset now)
    {
        var revisions = (JsonObject)part.FieldRevisions.DeepClone();
        foreach (var field in fields)
        {
            revisions[field] = revision;
        }
        return part with { Revision = revision, FieldRevisions = revisions, UpdatedAt = now };
    }
}

/// <summary>Shared loading and view-building for the entry operations.</summary>
internal static partial class EntryLoader
{
    /// <summary>
    /// Loads an entry with all of its parts. With <paramref name="lockEntry"/>, the entry row is locked first, which
    /// serialises every writer of the entry. Deleted entries are not found unless <paramref name="includeDeleted"/>.
    /// </summary>
    public static async ValueTask<LoadedEntry> LoadAsync(OperationContext ctx, EntryRef reference, bool lockEntry, CancellationToken ct, bool includeDeleted = false, Guid? layer = null)
    {
        RefuseVersion(reference);
        var entry = lockEntry
            ? await ctx.Content.LockEntryAsync(reference.Id, ct).ConfigureAwait(false)
            : await ctx.Content.GetEntryAsync(reference.Id, ct).ConfigureAwait(false);
        // An entry created in a changeset exists only there until the changeset publishes.
        if (entry is null || (entry.CreatedIn is { } createdIn && createdIn != layer)
            || (entry.Lifecycle != "active" && !includeDeleted && !(layer is { } restoring && await RestoredInAsync(ctx, entry.Id, restoring, ct).ConfigureAwait(false)))
            // A site limit narrows reading (docs/spec/09-security.md#grant-limits-m21): content of a site the actor can't read isn't there.
            || !(ctx.ReadsEverySite || ctx.Actor.ReadsSite(entry.SiteId)))
        {
            throw NoEntry(reference.Id);
        }
        var type = TypeOf(ctx, entry);
        var parts = await ctx.Content.GetPartsAsync(entry.Id, ct).ConfigureAwait(false);
        var allDrafts = layer is null
            ? await ctx.Content.GetSharedDraftsAsync(entry.Id, ct).ConfigureAwait(false)
            : await ctx.Content.GetDraftsAsync(entry.Id, ct).ConfigureAwait(false);
        var versions = await ctx.Content.GetVersionsAsync([.. parts.Where(p => p.PublishedVersionId is not null).Select(p => p.PublishedVersionId!.Value)], ct).ConfigureAwait(false);
        var unpublished = parts.Where(p => p.PublishedVersionId is null && p.FirstPublishedAt is not null).Select(p => p.Locale).ToList();
        var lastVersions = await ctx.Content.GetLastVersionsAsync(entry.Id, unpublished, ct).ConfigureAwait(false);
        var placement = type.IsTreePage ? await ctx.Content.GetPlacementAsync(entry.Id, ct).ConfigureAwait(false) : null;
        var place = type.IsTreePage && placement is null && entry.CreatedIn is null ? await ctx.Content.GetDraftPlaceAsync(entry.Id, ct).ConfigureAwait(false) : null;
        var changes = layer is not null ? await ctx.Content.GetEntryChangesAsync(entry.Id, ct).ConfigureAwait(false) : [];
        return Build(ctx, new EntryInputs(entry, parts, allDrafts, versions, lastVersions, placement, changes) { Place = place }, layer);
    }

    internal static void RefuseVersion(EntryRef reference)
    {
        if (reference.Version is not null)
        {
            throw Fail.Usage(UsageReason.BadRef, "A specific version (id@version) can only be read with entries.get.", "Use the entry's plain id.");
        }
    }

    internal static ProblemException NoEntry(Guid id) => Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{id}'.");

    /// <summary>
    /// The entries as the shared draft has them, as <see cref="LoadAsync"/> loads each, locked together and read in bulk. One that
    /// isn't there for the actor (as there) is left out. A read leaves them unlocked.
    /// </summary>
    public static async ValueTask<IReadOnlyDictionary<Guid, LoadedEntry>> LoadSharedAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct, bool lockEntries = true)
    {
        if (lockEntries)
        {
            await ctx.Content.LockEntriesAsync([.. ids.Order()], ct).ConfigureAwait(false);
        }
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct, only: new DraftsOf(null)).ConfigureAwait(false);
        return inputs.Values
            .Where(i => i.Entry.CreatedIn is null && i.Entry.Lifecycle == "active" && (ctx.ReadsEverySite || ctx.Actor.ReadsSite(i.Entry.SiteId)))
            .ToDictionary(i => i.Entry.Id, i => Load(ctx, i, null));
    }

    /// <summary>
    /// Whether the changeset records the deleted entry's restore: it can draft the entry then, as publishing it restores
    /// the entry and publishes those drafts in one step (environment sync brings back an entry the source restored).
    /// </summary>
    private static async ValueTask<bool> RestoredInAsync(OperationContext ctx, Guid entry, Guid layer, CancellationToken ct) =>
        (await ctx.Content.GetEntryChangesAsync(entry, ct).ConfigureAwait(false)).Any(c => c.ChangesetId == layer && c.Kind == Changesets.ChangeKinds.Restore);

    private static ContentTypeSchema TypeOf(OperationContext ctx, EntryRow entry) =>
        ctx.Schema.FindType(entry.Type)
            ?? throw Fail.Unavailable(UnavailableReason.SchemaPending, $"The entry's type '{entry.Type}' isn't in the content model.", "Check the model and the applied schema plan.");

    /// <summary>
    /// An entry as a layer has it, from inputs read beforehand in bulk (<see cref="IContentStore.GetEntryInputsAsync"/>,
    /// the preview overlay): the same view <see cref="LoadAsync"/> builds, without reading anything. Deleted entries are
    /// included; an entry created in another changeset is not found.
    /// </summary>
    public static LoadedEntry Load(OperationContext ctx, EntryInputs inputs, Guid? layer)
    {
        if (inputs.Entry.CreatedIn is { } createdIn && createdIn != layer)
        {
            throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{inputs.Entry.Id}'.");
        }
        var type = TypeOf(ctx, inputs.Entry);
        return Build(ctx, inputs with
        {
            Drafts = layer is null ? [.. inputs.Drafts.Where(d => d.ChangesetId is null)] : inputs.Drafts,
            Placement = type.IsTreePage ? inputs.Placement : null,
            Place = type.IsTreePage && inputs.Placement is null ? inputs.Place : null,
            Changes = layer is not null ? inputs.Changes : [],
        }, layer);
    }

    /// <summary>
    /// A stored draft with each renamed field under this model's key: its value, and what the draft says of the field (that it
    /// changed, its base, revision and conflict marker). A draft may be from before the rename, or written by a replica on
    /// the other model, while the published version it is laid over isn't.
    /// </summary>
    internal static DraftRow WithCurrentKeys(ContentTypeSchema type, DraftRow draft)
    {
        var part = type.Part(draft.Locale == PartRow.Invariant);
        string Key(string key)
        {
            if (part.FindField(key) is not null)
            {
                return key;
            }
            return type.FindByAlias(key) is { } field && part.FindField(field.Key) == field ? field.Key : key;
        }
        if (draft.Data.Select(p => p.Key).Concat(draft.ChangedFields).All(k => Key(k) == k))
        {
            return draft;
        }
        JsonObject Renamed(JsonObject values)
        {
            var entries = values.Select(p => (p.Key, Mapped: Key(p.Key), p.Value)).ToList();
            var result = new JsonObject();
            // Under its own key first: where both are there, that one counts, as it does when a field is read.
            foreach (var (key, mapped, value) in entries)
            {
                if (mapped == key)
                {
                    result.TryAdd(mapped, value?.DeepClone());
                }
            }
            foreach (var (key, mapped, value) in entries)
            {
                if (mapped != key)
                {
                    result.TryAdd(mapped, value?.DeepClone());
                }
            }
            return result;
        }
        var conflicts = (JsonArray)draft.Conflicts.DeepClone();
        foreach (var marker in conflicts.OfType<JsonObject>())
        {
            if ((string?)marker["field"] is { } field)
            {
                marker["field"] = Key(field);
            }
        }
        return draft with
        {
            Data = Renamed(draft.Data),
            ChangedFields = [.. draft.ChangedFields.Select(Key).Distinct(StringComparer.Ordinal)],
            Bases = Renamed(draft.Bases),
            Conflicts = conflicts,
            FieldRevisions = draft.FieldRevisions is { } revisions ? Renamed(revisions) : null,
        };
    }

    private static LoadedEntry Build(OperationContext ctx, EntryInputs inputs, Guid? layer)
    {
        var (entry, parts, allDrafts, versionRows, lastVersionRows, placement, changes) = inputs;
        var type = TypeOf(ctx, entry);
        var drafts = allDrafts.Where(d => d.ChangesetId == layer).ToDictionary(d => d.Locale, d => WithCurrentKeys(type, d), StringComparer.Ordinal);
        var shared = allDrafts.Where(d => d.ChangesetId is null).ToDictionary(d => d.Locale, d => WithCurrentKeys(type, d), StringComparer.Ordinal);
        // Versions are read through the key history: values under a key that has gone to another field since aren't that one's.
        var history = ctx.Schema.History;
        var versions = versionRows.ToDictionary(v => v.Id, v => v with { Data = history.Rekey(type, v.Data, v.SchemaHash) });
        var lastVersions = lastVersionRows.ToDictionary(v => v.Locale, v => v with { Data = history.Rekey(type, v.Data, v.SchemaHash) }, StringComparer.Ordinal);
        var moved = false;
        CreatedPlace? created = null;
        if (layer is { } changeset && type.IsTreePage && changes.FirstOrDefault(c => c.ChangesetId == changeset && c.Kind == Changesets.ChangeKinds.Move) is { } move)
        {
            // The changeset moves the page: its view has the new parent (and sort key, when one was chosen).
            var parent = Guid.TryParse((string?)move.Payload["parent"], out var p) ? p : (Guid?)null;
            placement = new PlacementRow(entry.Id, parent, (string?)move.Payload["sortKey"] ?? "", entry.SiteId ?? "") { TreePath = placement?.TreePath ?? entry.Id.ToString() };
            moved = true;
        }
        // The create change keeps the parent the page was created under even after a move in the changeset took it
        // elsewhere, and after that parent was removed from the changeset (changesets.removeEntry clears only the drafts' and
        // checkpoints' parent_id, which a foreign key holds). It is read only when the changeset records no move.
        else if (layer is { } creating && type.IsTreePage && changes.FirstOrDefault(c => c.ChangesetId == creating && c.Kind == Changesets.ChangeKinds.Create) is { } create &&
                 ((string?)create.Payload["sortKey"] ?? (string?)create.Payload["order"]) is not null)
        {
            created = new CreatedPlace(Guid.TryParse((string?)create.Payload["parent"], out var cp) ? cp : null, (string?)create.Payload["sortKey"], (string?)create.Payload["order"]);
        }

        PartState State(PartRow part)
        {
            var state = new PartState(
                type.Part(part.Locale == PartRow.Invariant),
                part,
                drafts.GetValueOrDefault(part.Locale),
                part.PublishedVersionId is { } id ? versions.GetValueOrDefault(id) : null)
            {
                Layer = layer,
                SharedInChangeset = layer is null ? null : shared.GetValueOrDefault(part.Locale),
                LastPublished = part.PublishedVersionId is null ? lastVersions.GetValueOrDefault(part.Locale) : null,
            };
            if (layer is { } recording && changes.FirstOrDefault(c => c.ChangesetId == recording && c.Kind == Changesets.ChangeKinds.PublishUntil
                    && (c.Locale ?? PartRow.Invariant) == part.Locale) is { } change)
            {
                state = state with { PublishUntilChanged = true, PublishUntilChange = ParsePublishUntil(change.Payload) };
            }
            return state;
        }

        var invariant = parts.FirstOrDefault(p => p.Locale == PartRow.Invariant)
            ?? throw new InvalidOperationException($"Entry {entry.Id} has no invariant part.");
        var invariantState = State(invariant);
        // Fields localized after the invariant part was written keep their value there; variants read it until they set their own.
        var legacy = invariantState.Base?.Data ?? invariantState.Draft?.Data;
        JsonObject? fallback = null;
        JsonObject? draftFallback = null;
        foreach (var field in type.Variant.Fields)
        {
            if (legacy is not null && field.TryRead(legacy, out var value))
            {
                (fallback ??= [])[field.Key] = value?.DeepClone();
            }
            // An unpublished change to the field in the invariant draft, made before it was localized, shows in the drafts.
            if (invariantState.Draft is { } invariantDraft && invariantState.Base is not null && invariantDraft.ChangedFields.Contains(field.Key) &&
                field.TryRead(invariantDraft.Data, out var drafted))
            {
                (draftFallback ??= [])[field.Key] = drafted?.DeepClone();
            }
        }
        var variants = parts.Where(p => p.Locale != PartRow.Invariant)
            .ToDictionary(p => p.Locale, p => State(p) with { Fallback = fallback, DraftFallback = draftFallback }, StringComparer.Ordinal);
        if (LiveLanguage(ctx.Schema, entry, variants) is { } live)
        {
            foreach (var part in variants.Values.Where(p => p.Base is null).ToList())
            {
                variants[part.Locale] = part with { LiveLanguage = live };
            }
        }
        JsonObject? entryFallback = null;
        foreach (var (key, value) in (fallback ?? []).Concat(draftFallback ?? []))
        {
            (entryFallback ??= [])[key] = value?.DeepClone();
        }
        // What a confirm token binds to: the entry's lifecycle, parts and drafts as this operation read them.
        ctx.Observe($"entry:{entry.Id}:{layer}", string.Join(";",
            parts.Select(p => $"{p.Locale}:{p.Revision}:{p.PublishedVersionId}" + (p.PublishUntil is { } until ? $":{until.UtcDateTime:O}" : ""))
                .Concat(allDrafts.Select(d => $"d{d.Locale}:{d.ChangesetId}:{d.Revision}"))
                .Prepend($"{entry.Lifecycle}:{entry.Visibility}:{entry.EffectiveVisibility}")));
        var sharedPlace = placement is null && type.IsTreePage ? inputs.Place : null;
        var visibility = layer is { } recording && changes.FirstOrDefault(c => c.ChangesetId == recording && c.Kind == Changesets.ChangeKinds.Visibility) is { } change
            ? (string?)change.Payload["visibility"] ?? Content.VisibilityRule.PublicName
            : null;
        var loaded = new LoadedEntry(entry, type, invariantState, variants, placement)
        {
            Moved = moved, Created = created, Fallback = entryFallback, SharedPlace = sharedPlace, VisibilityChange = visibility,
        };
        if (created is null && !moved && sharedPlace is { SortKey: { Length: > 0 } draftKey })
        {
            // A page without a placement has its drafted place: publishing takes its key as a recorded one.
            loaded = loaded with { Created = new CreatedPlace(sharedPlace.ParentId, draftKey, null) };
        }
        return loaded;
    }

    /// <summary>The first live language of an entry, in its site's order; null when none is live.</summary>
    internal static PartState? LiveLanguage(ContentSchema schema, EntryRow entry, IReadOnlyDictionary<string, PartState> variants) =>
        EntryLocales(schema, entry).Select(l => variants.GetValueOrDefault(l)).FirstOrDefault(p => p?.Published is not null);

    /// <summary>The locales an entry can have documents and variants in: its site's, or every site's for a shared entry.</summary>
    internal static DateTimeOffset? ParsePublishUntil(JsonObject payload) =>
        payload["publishUntil"] is JsonValue value && value.TryGetValue<string>(out var text)
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? at.ToUniversalTime()
            : null;

    public static IReadOnlyList<string> EntryLocales(ContentSchema schema, EntryRow entry) => EntryLocales(schema, entry.SiteId);

    public static IReadOnlyList<string> EntryLocales(ContentSchema schema, string? siteId) =>
        siteId is not null ? schema.FindSite(siteId)?.Locales ?? [] : schema.AllLocales;

    /// <summary>The locale a read or write uses when none is named: the site's default (the first site's for a shared entry).</summary>
    public static string DefaultLocale(ContentSchema schema, string? siteId) =>
        (siteId is not null ? schema.FindSite(siteId) : null)?.DefaultLocale ?? schema.Sites[0].DefaultLocale;

    /// <summary>
    /// The locale an operation works in. Types with variants always work in one (the default locale when none is
    /// named); types without stay invariant-only unless a locale is named. A named locale must be one of the entry's.
    /// </summary>
    public static string? ResolveLocale(OperationContext ctx, EntryRow entry, ContentTypeSchema type, string? requested)
    {
        if (requested is not null)
        {
            return CheckLocale(ctx.Schema, entry.SiteId, requested);
        }
        return type.HasVariants ? DefaultLocale(ctx.Schema, entry.SiteId) : null;
    }

    /// <summary>A requested locale must be one of the site's (or of the sites', for a shared entry).</summary>
    internal static string CheckLocale(ContentSchema schema, string? siteId, string requested)
    {
        var locales = EntryLocales(schema, siteId);
        if (!locales.Contains(requested))
        {
            throw Fail.Usage(UsageReason.BadInput, $"The locale '{requested}' isn't one of the entry's site locales.",
                $"Use one of: {string.Join(", ", locales)}.");
        }
        return requested;
    }

    /// <summary>
    /// The locales to look for an entry in, in order: the locale and its fallback chain in the site (for a shared
    /// entry, in the first site that has the locale).
    /// </summary>
    public static IReadOnlyList<string> FallbackChain(ContentSchema schema, string? siteId, string locale)
    {
        var site = (siteId is not null ? schema.FindSite(siteId) : null) ?? schema.Sites.FirstOrDefault(s => s.Locales.Contains(locale));
        return site?.FallbackChain(locale) ?? [locale];
    }

    /// <summary>Loads what reference stubs show, for a read in a site and locale.</summary>
    public static ReferenceExpander.Loader StubLoader(OperationContext ctx, string? siteId, string locale) =>
        async (ids, whole, ct) =>
        {
            var rows = await ctx.Content.GetReferencedAsync(siteId, ctx.Schema.ReadingChain(siteId, locale), ids, whole, ct).ConfigureAwait(false);
            return ReferencedForReader(ctx, rows);
        };

    /// <summary>
    /// What reference stubs show an operation's reader: entries of sites it doesn't read stay unresolved, and a title
    /// that is personal data is left out for an actor that withholds such values or reads no content.
    /// </summary>
    public static IReadOnlyDictionary<Guid, ReferencedEntry> ReferencedForReader(OperationContext ctx, IReadOnlyList<ReferencedRow> rows)
    {
        var referenced = new Dictionary<Guid, ReferencedEntry>();
        foreach (var row in rows)
        {
            // An entry of a site the actor doesn't read isn't its to see: it stays an unresolved reference.
            if (!(ctx.ReadsEverySite || ctx.Actor.ReadsSite(row.EntrySiteId)))
            {
                referenced[row.Id] = new ReferencedEntry(row.Id, row.Type, null, null, false, null);
                continue;
            }
            var entry = ToReferenced([row])[row.Id];
            if ((ctx.Actor.WithholdsPersonalData || !ctx.Actor.ReadsContent)
                && ctx.Schema.FindTypeOrAlias(row.Type) is { } type && type.TitleFields.Any(type.IsPersonal))
            {
                entry = entry with { Title = null };
            }
            referenced[row.Id] = entry;
        }
        return referenced;
    }

    public static IReadOnlyDictionary<Guid, ReferencedEntry> ToReferenced(IReadOnlyList<ReferencedRow> rows)
    {
        var result = new Dictionary<Guid, ReferencedEntry>();
        foreach (var row in rows)
        {
            if (row.DocumentJson is { } json && StoredJson.Parse(json) is JsonObject doc)
            {
                result[row.Id] = new ReferencedEntry(row.Id, row.Type, (string?)doc["sys"]?["title"], row.Url ?? (string?)doc["sys"]?["url"], true, doc["fields"] as JsonObject,
                    row.UrlLocale ?? row.Locale) { Visibility = row.Visibility, Locale = row.Locale, Whole = row.Whole, Size = json.Length };
            }
            else
            {
                result[row.Id] = new ReferencedEntry(row.Id, row.Type, null, null, false, null);
            }
        }
        return result;
    }

    /// <summary>
    /// An entry as a layer has it, for a read or a write's result: its values with their references expanded, its URLs and
    /// its state. In a step of another operation (<see cref="OperationContext.InStep"/>) nobody reads the view, and a plan
    /// has a thousand of them: it only names the entry, and reads nothing.
    /// </summary>
    /// <param name="references">Reads what the references point at, instead of a query for this view (a read of many entries shares one).</param>
    /// <param name="addresses">The entry's page addresses in the layer, read beforehand; null reads them.</param>
    public static async ValueTask<EntryView> BuildViewAsync(OperationContext ctx, LoadedEntry loaded, string? locale, CancellationToken ct, JsonArray? conflicts = null,
        ReferenceExpander.Loader? references = null, IEnumerable<PageAddressRow>? addresses = null, JsonObject? fields = null)
    {
        var type = loaded.Type;
        var entry = loaded.Entry;
        if (ctx.InStep)
        {
            return StepView(entry, locale);
        }
        fields ??= loaded.CurrentFields(locale);
        var title = Title(type, fields);
        var site = entry.SiteId is { } siteId ? ctx.Schema.FindSite(siteId) : null;
        var readLocale = locale ?? DefaultLocale(ctx.Schema, entry.SiteId);

        string? url = null, address = null;
        var alternates = new Dictionary<string, string>(StringComparer.Ordinal);
        if (type.IsPage && site is not null)
        {
            foreach (var page in addresses ?? await ctx.Content.GetPageAddressesAsync(loaded.Layer ?? ChangesetRules.SharedLayer, [entry.Id], ct).ConfigureAwait(false))
            {
                if (page.SiteId != site.Id)
                {
                    continue;
                }
                if (page.Locale == readLocale)
                {
                    (url, address) = (page.Published, page.InLayer);
                }
                else if (page.Published is { } path)
                {
                    alternates[page.Locale] = path;
                }
            }
        }

        // Read before the references are expanded and personal values withheld.
        var addressNeeds = type.IsPage && site is not null && address is null && (locale is not null || !type.HasVariants) ? Routing.MissingFields(type, loaded.CurrentParent, fields) : [];

        var (built, withheld) = await CompleteFieldsAsync(ctx, loaded, locale, fields, conflicts, references, ct).ConfigureAwait(false);

        // The part a locale read reports timestamps and the version of: the variant for a type with variants.
        var main = type.HasVariants ? loaded.Variant(readLocale) : loaded.Invariant;
        var live = type.HasVariants ? loaded.IsLive(readLocale) : loaded.Invariant.Published is not null;
        var changed = loaded.PartsFor(readLocale).Any(p => p.Draft is { ChangedFields.Count: > 0 });
        var status = !live ? EntryStatus.Unpublished : changed ? EntryStatus.Changed : EntryStatus.Published;
        var (untilEntry, untilLocale) = PublishUntilRules.OwnTimes(loaded, type.HasVariants ? readLocale : null);

        return new EntryView
        {
            Id = entry.Id,
            Type = entry.Type,
            Locale = locale,
            Sys = new EntrySys
            {
                Site = entry.SiteId,
                Version = main?.Published?.Id,
                Revision = loaded.Revision(readLocale),
                Status = status,
                Title = title,
                Url = url,
                Address = AddressFor(ctx.Actor, type, url, address),
                AddressNeeds = addressNeeds.Count > 0 ? addressNeeds : null,
                Alternates = alternates,
                Locales = [.. loaded.Variants.Values.Where(v => v.Exists).Select(v => v.Locale).Order(StringComparer.Ordinal)],
                CreatedAt = entry.CreatedAt,
                UpdatedAt = loaded.PartsFor(readLocale).Max(p => p.Part.UpdatedAt),
                PublishedAt = main?.Part.PublishedAt,
                FirstPublishedAt = main?.Part.FirstPublishedAt,
                Parent = type.IsPage ? loaded.CurrentParent : null,
                Visibility = VisibilityRule.Parse(loaded.Visibility).ToNames(),
                EffectiveVisibility = VisibilityRule.Parse(entry.EffectiveVisibility).Requirements,
                VisibilityChanged = loaded.VisibilityChange is { } change && change != entry.Visibility,
                PublishUntil = PublishUntilRules.Effective(loaded, type.HasVariants ? readLocale : null),
                PublishUntilEntry = untilEntry,
                PublishUntilLocale = untilLocale,
                PublishUntilFailed = TreeCycles.Shown(ctx.Actor, loaded.PartsFor(readLocale).Select(p => p.Part.PublishUntilFailure).FirstOrDefault(f => f is not null)),
                PublishUntilChanged = loaded.PartsFor(readLocale).Any(p => p.PublishUntilChanged) ? true : null,
            },
            Fields = built,
            Withheld = withheld,
        };
    }

    /// <summary>
    /// An address in a layer as an actor may read it: none for one that withholds personal data where a personal-data field's value is part of it
    /// and it isn't the published one (docs/spec/08-agents.md#personal-data).
    /// </summary>
    internal static string? AddressFor(Actor actor, ContentTypeSchema type, string? published, string? address) =>
        address != published && actor.WithholdsPersonalData && (type.IsPersonal("slug") || type.Route?.Tokens.Any(t => t.Field is { } field && type.IsPersonal(field)) == true)
            ? null
            : address;

    /// <summary>
    /// Completes an entry's field values the way <c>entries.get</c> returns them: computed values, references expanded to
    /// stubs (and the conflict markers, when given), and the fields the actor may not read withheld. Mutates
    /// <paramref name="fields"/> and returns it; <paramref name="references"/> replaces the default loader (a page of
    /// entries shares one that reads its references in bulk).
    /// </summary>
    internal static async ValueTask<(JsonObject Fields, IReadOnlyList<string>? Withheld)> CompleteFieldsAsync(
        OperationContext ctx, LoadedEntry loaded, string? locale, JsonObject fields, JsonArray? conflicts, ReferenceExpander.Loader? references, CancellationToken ct)
    {
        var type = loaded.Type;
        var entry = loaded.Entry;
        var readLocale = locale ?? DefaultLocale(ctx.Schema, entry.SiteId);
        var computed = new JsonObject();
        if (type.Computed.Count > 0)
        {
            var source = (JsonObject)fields.DeepClone();
            ComputedValues.AddDraft(ctx.Registry, type, source);
            foreach (var c in type.Computed)
            {
                computed[c.Key] = source[c.Key]?.DeepClone();
            }
        }
        // An authoring reader sees every asset, so a restricted one's stub carries a signed URL (M20-C).
        var restricted = ctx.AssetUrls is not null && ctx.AssetServer is { } server ? await server.RestrictedSignerAsync(ct).ConfigureAwait(false) : null;
        // The entry's own references and those in its conflict markers are expanded together: one lookup per level of
        // shared components, however many markers there are. Markers are copies (a view of what is stored), expanded for
        // the reader only.
        var targets = new List<(IFieldSet Set, JsonObject Values)> { (type, fields) };
        // All the entry's markers together get one allowance of shared components and size (the fields get their own).
        var groups = new List<int> { 0 };
        var expandedMarkers = new List<(JsonObject Marker, string Key, string Field, JsonObject Holder)>();
        foreach (var marker in conflicts?.OfType<JsonObject>() ?? [])
        {
            if ((string?)marker["field"] is not { } fieldKey || type.FindField(fieldKey) is null)
            {
                continue;
            }
            foreach (var key in new[] { "base", "published", "theirs", "mine" })
            {
                if (marker[key] is not (JsonObject or JsonArray))
                {
                    continue;
                }
                var holder = new JsonObject { [fieldKey] = marker[key]!.DeepClone() };
                targets.Add((type, holder));
                groups.Add(1);
                expandedMarkers.Add((marker, key, fieldKey, holder));
            }
        }
        await ReferenceExpander.ExpandAllAsync(ctx.Schema, targets, references ?? StubLoader(ctx, entry.SiteId, readLocale),
            new ExpandOptions(DropNotLive: false, ctx.AssetUrls) { RestrictedAssets = restricted }, ct, groups).ConfigureAwait(false);
        foreach (var (marker, key, fieldKey, holder) in expandedMarkers)
        {
            marker[key] = holder[fieldKey]?.DeepClone();
        }
        foreach (var (key, value) in computed)
        {
            fields[key] = value?.DeepClone();
        }
        var withheld = Withhold(ctx.Actor, type, fields);
        return (fields, withheld);
    }

    private static EntryView StepView(EntryRow entry, string? locale) => new()
    {
        Id = entry.Id,
        Type = entry.Type,
        Locale = locale,
        Sys = new EntrySys
        {
            Site = entry.SiteId,
            Version = null,
            Revision = 0,
            Status = EntryStatus.Unpublished,
            Title = null,
            Url = null,
            CreatedAt = entry.CreatedAt,
            UpdatedAt = entry.CreatedAt,
            PublishedAt = null,
            FirstPublishedAt = null,
            Parent = null,
        },
        Fields = [],
    };

    /// <summary>
    /// What a summary of entries is loaded from: <see cref="IContentStore.GetEntryInputsAsync"/> with only the values under
    /// <see cref="SummaryKeys"/>, so a list doesn't read its entries' texts. Any other field reads as its default in what is loaded from it:
    /// for titles, addresses, states and content hashes, never to show, check or write an entry's fields.
    /// </summary>
    public static ValueTask<IReadOnlyDictionary<Guid, EntryInputs>> SummaryInputsAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ctx.Content.GetEntryInputsAsync(ids, ct, SummaryKeys(ctx.Schema));

    /// <summary>
    /// The fields <see cref="SummaryInputsAsync"/> reads, by every key a draft or version may have them under. A field that a summary
    /// (<see cref="FindEntriesHandler.Summarize"/>) or a content hash comes to read joins them here.
    /// </summary>
    internal static HashSet<string> SummaryKeys(ContentSchema schema) =>
        [.. from type in schema.Types
            from field in type.Fields
            let mounts = schema.Types.Any(t => t.Route?.Mount is { } mount && mount.SettingsType == type.Key && mount.Field == field.Key)
            where type.TitleFields.Contains(field.Key) // Title
                || field.Kind == FieldKind.Blob // an asset's file, whose name its title may be
                || field.Key == type.Route?.Reference?.Field // the anchor a content hash and grant limits go by
                || mounts // the page a mount hangs under, which grant limits go by too
            from key in field.VersionKeys
            select key];

    /// <summary>
    /// An entry's title as a layer has it, in the locale it is summarised in, or null when it isn't the actor's to read there: it was
    /// created in another changeset, a grant's site limit leaves its site out (docs/spec/09-security.md#grant-limits-m21), or the actor reads no content.
    /// </summary>
    public static string? TitleIn(OperationContext ctx, EntryInputs input, Guid? layer)
    {
        var entry = input.Entry;
        if (ctx.Schema.FindType(entry.Type) is not { } type || (entry.CreatedIn is { } createdIn && createdIn != layer) || !ctx.Actor.ReadsSite(entry.SiteId) || !ctx.Actor.ReadsContent)
        {
            return null;
        }
        var loaded = Load(ctx, input, layer);
        return Title(type, loaded.CurrentFields(FindEntriesHandler.SummaryLocale(ctx, loaded)));
    }

    /// <summary>
    /// An entry's title (<c>sys.title</c>, and every summary's): its <c>[Title]</c> field's text when it isn't blank,
    /// else for a type without one its first text field that isn't blank and that every reader gets. An asset whose
    /// title field is empty or blank (an upload nobody has described yet) goes by its file's name, so every surface names
    /// it alike; the name is never written into a field (an image's alt text stays empty).
    /// </summary>
    public static string? Title(ContentTypeSchema type, JsonObject fields)
    {
        var title = TextTitle(type, fields);
        if (type.Manifest.AssetKind is null || !IsBlank(title))
        {
            return title;
        }
        return type.Fields.FirstOrDefault(f => f.Kind == FieldKind.Blob) is { } blob && fields[blob.Key] is JsonObject file
            && file["name"] is JsonValue name && name.GetValueKind() == JsonValueKind.String && name.GetValue<string>() is { Length: > 0 } text
            ? text
            : title;
    }

    /// <summary>
    /// The title the type's text fields give (<see cref="ContentTypeSchema.TitleFields"/>): the <c>[Title]</c> field's text
    /// as it is when it isn't blank, else null; without one, the first of the type's other text fields that isn't blank,
    /// else null.
    /// </summary>
    private static string? TextTitle(ContentTypeSchema type, JsonObject fields)
    {
        if (type.TitleField is { } key)
        {
            return Text(fields[key]) is { } text && !IsBlank(text) ? text : null;
        }
        foreach (var candidate in type.TitleFields)
        {
            if (Text(fields[candidate]) is { } text && !IsBlank(text))
            {
                return text;
            }
        }
        return null;

        static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
    }

    /// <summary>
    /// Whether a title is blank: null, or nothing but spaces, tabs and line breaks (what `refresh_entry_find_keys` trims
    /// with <c>btrim(…, E' \t\n\r')</c>, so stored documents and the core agree on which assets go by their file).
    /// </summary>
    internal static bool IsBlank(string? title) => title is null || title.AsSpan().Trim(" \t\n\r").IsEmpty;

    /// <summary>
    /// What publishing a write's values would refuse. In a step of another operation nobody reads them (a plan says it once, of
    /// its entries' final states), so they aren't looked for.
    /// </summary>
    public static async ValueTask<IReadOnlyList<WriteWarning>> WarningsAsync(OperationContext ctx, ContentTypeSchema type, JsonObject fields, CancellationToken ct) =>
        ctx.InStep ? [] : Warnings(ctx, type, fields, await TargetTypesAsync(ctx, FieldValues.DoubtfulTargets(ctx.Schema, type, fields), ct).ConfigureAwait(false));

    /// <param name="targetTypes">The types of the values' doubtful targets (<see cref="TargetTypesAsync"/>).</param>
    public static IReadOnlyList<WriteWarning> Warnings(OperationContext ctx, ContentTypeSchema type, JsonObject fields, IReadOnlyDictionary<Guid, string> targetTypes)
    {
        var warnings = FieldValues.Check(type, fields, ctx.Schema, ctx.Patterns, targetType: targetTypes.GetValueOrDefault)
            .Select(i => new WriteWarning(i.Code, i.Path, i.Message + (i.Code == "requiredMissing" ? "" : " (enforced when publishing)")))
            .ToList();
        if (type.IsRedirect)
        {
            if (fields["from"] is JsonValue value && value.GetValueKind() == JsonValueKind.String &&
                Routing.RedirectFromQueryOrFragment(value.GetValue<string>().Trim()) is { } fromProblem)
            {
                warnings.Add(new WriteWarning("fieldInvalid", "/fields/from", fromProblem + " (enforced when publishing)"));
            }
            if (RedirectRules.Problem(fields) is { } problem)
            {
                warnings.Add(new WriteWarning(problem.Code, problem.Pointer, problem.Message + (problem.Code == "requiredMissing" ? "" : " (enforced when publishing)")));
            }
        }
        return warnings;
    }

    /// <summary>
    /// The types entries have now, under their current keys, for the references whose stored type doesn't settle it
    /// (<see cref="FieldValues.DoubtfulTargets(ContentSchema, IFieldSet, JsonObject)"/>): one read for all of them, and none when there are none.
    /// </summary>
    public static async ValueTask<Dictionary<Guid, string>> TargetTypesAsync(OperationContext ctx, IEnumerable<Guid> targets, CancellationToken ct)
    {
        var ids = targets.Distinct().ToList();
        return ids.Count == 0 ? [] : (await ctx.Content.GetEntryHeadsAsync(ids, ct).ConfigureAwait(false)).ToDictionary(h => h.Key, h => CurrentType(ctx.Schema, h.Value.Type));
    }

    /// <summary>An entry's stored type under the model's key.</summary>
    public static string CurrentType(ContentSchema schema, string type) => schema.FindTypeOrAlias(type)?.Key ?? type;
}
