using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;

namespace Aronia.Operations.Entries;

[McpTool("create_entry", Assistant = true, Title = "Create an entry", Description = "Create an entry of a content type with its fields. Fields you leave out take the type's starting content. It lands in your per-client changeset unless you name a changeset or target shared. Rich-text fields take { \"$markdown\": \"…\" } or { \"$html\": \"…\" }.")]
[Operation("entries.create", Effect = Effect.Write, Scope = Scopes.ContentWrite, MaxInputBytes = InputSizes.Content,
    Summary = "Create an entry, with an optional first set of field values in its shared draft. Fields left out take the type's starting content, when it has one. Pages take a parent (none for the site's root), and a tree page a place among its siblings (after or before one; last when left out).")]
[HttpEndpoint("POST", "entries", SuccessStatus = 201)]
[OperationExample("An article in the main site", """{ "type": "article", "site": "main", "locale": "en", "fields": { "slug": "hello", "heading": "Hello", "publishedOn": "2027-03-01", "author": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } }""")]
[OperationExample("An author, into a changeset", """{ "type": "author", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "fields": { "name": "Kari Nordmann" } }""")]
[OperationExample("An imported article that keeps its original publish time", """{ "type": "article", "site": "main", "locale": "en", "publishedAt": "2019-05-14T08:00:00Z", "fields": { "slug": "an-old-post", "heading": "An old post", "publishedOn": "2019-05-14", "author": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } }""")]
[OperationExample("A page right after a sibling", """{ "type": "landingPage", "site": "main", "parent": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "after": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "fields": { "slug": "pricing", "heading": "Pricing" } }""")]
[OperationReasons(UsageReason.UnknownType, UsageReason.UnknownField, UsageReason.ReadOnlyField, ValidationReason.FieldInvalid, ValidationReason.NotAllowedChild, ValidationReason.TreeTooDeep, ValidationReason.CrossSite, ConflictReason.EntryExists, ConflictReason.SingletonExists, ConflictReason.ChangesetNotOpen, ConflictReason.NoRoomBetween, NotFoundReason.Entry, NotFoundReason.Site, NotFoundReason.Changeset, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateEntry : IOperation<EntryWriteResult>, IValidatableOperation, IRequiresPermissions
{
    /// <summary>The content type's key.</summary>
    public required string Type { get; init; }

    /// <summary>An id to create the entry with (UUIDv7 recommended); generated when absent.</summary>
    public Guid? Id { get; init; }

    /// <summary>The owning site. Pages default to the host's only site; other entries default to shared (null).</summary>
    public string? Site { get; init; }

    /// <summary>The tree parent, for pages. A page with no parent is the site's root.</summary>
    public EntryRef? Parent { get; init; }

    /// <summary>
    /// Place the page right after this sibling (published or not, in the shared draft or as the changeset leaves its
    /// pages). Without after or before, the page goes after its siblings there, so pages created one after another keep
    /// the order they were created in. It takes this place when it publishes.
    /// </summary>
    public EntryRef? After { get; init; }

    /// <summary>Place the page right before this sibling (see <see cref="After"/>).</summary>
    public EntryRef? Before { get; init; }

    /// <summary>First field values, keyed by field key. Drafts may be incomplete. Fields left out take the type's starting content, when it has one.</summary>
    [Description("First field values, keyed by field key (a draft may be incomplete; fields left out take the type's starting content, when it has one). A rich-text field takes a document, { \"$markdown\": \"…\" } (a directive writes a component: :::callout{tone=tip} … :::) or { \"$html\": \"…\" }; a reference takes an entry id; a component list takes [{ \"type\": \"hero\", \"fields\": { … } }].")]
    public JsonObject? Fields { get; init; }

    /// <summary>
    /// The locale of the first variant, for types with localized fields: its values come from <c>fields</c>. Defaults
    /// to the site's default locale.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>A changeset to create the entry in: it exists only there until the changeset publishes.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>shared</c> for the shared draft. With neither this nor <c>changeset</c>, the policy chooses (agents write to their per-client changeset).</summary>
    public string? Target { get; init; }

    /// <summary>
    /// Who may read it once published: <c>["public"]</c> (the default), <c>["signedIn"]</c> or visibility groups. Anything
    /// but public needs the <c>content.visibility</c> permission (M20).
    /// </summary>
    [Description("Who may read it once published: [\"public\"] (the default), [\"signedIn\"] or visibility groups the model declares. Anything but public needs content.visibility.")]
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>
    /// The time the content was first published elsewhere, for content brought in from another system: the entry's first
    /// publish records it as <c>firstPublishedAt</c> and <c>publishedAt</c> instead of the moment it publishes. Not later
    /// than now. Needs the <c>content.backdate</c> permission, which <c>*</c> doesn't give.
    /// </summary>
    [Description("For content brought in from elsewhere: when it was first published there. The entry's first publish records it as firstPublishedAt and publishedAt instead of the moment it publishes. Not later than now; needs content.backdate.")]
    public DateTimeOffset? PublishedAt { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);

    IEnumerable<string> IRequiresPermissions.RequiredPermissions =>
        [.. Visibility is { Count: > 0 } names && !(names.Count == 1 && names[0] == Content.VisibilityRule.PublicName) ? [Access.Permissions.ContentVisibility] : Array.Empty<string>(),
            .. PublishedAt is null ? Array.Empty<string>() : [Access.Permissions.ContentBackdate]];
}

[McpTool("update_entry", Assistant = true, Title = "Update an entry", Description = "Change an entry's fields: set (by path), unset, and list ops on components by key. Rich-text fields take { \"$markdown\": \"…\" } or { \"$html\": \"…\" }. The change goes to your per-client changeset unless you name a changeset or target shared; the result's target says which. A baseRevision is the sys.revision of a get_entry where the change goes: with that changeset, or without one for shared.")]
[Operation("entries.update", Effect = Effect.Write, Scope = Scopes.ContentWrite, MaxInputBytes = InputSizes.Content,
    Summary = "Change fields of an entry's draft (the shared draft, or a changeset's, forked on first write) with a field patch. With baseRevision, the patch still applies when the draft moved on, unless a field it touches changed since. For an entry with a matched list and languages, a changeset write enters and reconciles the written language, and every language with a shared draft when it starts from one, before the write; the result's warnings name the languages that came along.")]
[HttpEndpoint("PATCH", "entries/{entry}")]
[OperationExample("Set a field and a component's field by key", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "set": { "heading": "Hello, world", "sections[k:7Hq2].headline": "Welcome!" }, "baseRevision": 7 }""")]
[OperationExample("Insert and remove components", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "ops": [ { "op": "insert", "path": "sections", "value": { "type": "hero", "fields": { "headline": "New" } } }, { "op": "remove", "path": "sections", "key": "Zr4k" } ] }""")]
[OperationReasons(UsageReason.UnknownField, UsageReason.BadPath, UsageReason.ReadOnlyField, UsageReason.BadRef, ValidationReason.FieldInvalid, ConflictReason.RevisionMismatch, ConflictReason.FieldConflict, ConflictReason.ChangesetNotOpen, NotFoundReason.Entry, NotFoundReason.Component, NotFoundReason.Changeset, RefusedReason.MissingPermission, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateEntry : IOperation<EntryWriteResult>, IValidatableOperation
{
    /// <summary>The most paths one patch sets and unsets, together.</summary>
    public const int MaxPaths = 2000;

    /// <summary>The most list operations one patch has.</summary>
    public const int MaxOps = 1000;

    public required EntryRef Entry { get; init; }

    /// <summary>
    /// The locale whose variant localized fields go to (invariant fields go to the invariant part). Defaults to the
    /// site's default locale. Writing to a locale the entry has no variant in yet creates the variant.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>Values to set, keyed by path: a field (<c>heading</c>), an object field (<c>seo.title</c>) or a component's field by key (<c>sections[k:7Hq2].headline</c>).</summary>
    [Description(UpdateEntryDocs.Set)]
    [MaxItems(MaxPaths)]
    public JsonObject? Set { get; init; }

    /// <summary>Paths to restore to their default.</summary>
    [Description("Paths to restore to their default, written as in set.")]
    [MaxItems(MaxPaths)]
    public IReadOnlyList<string>? Unset { get; init; }

    /// <summary>
    /// List operations, applied in order after <see cref="Set"/>: insert a component (or a plain object) into a list,
    /// move one by key, remove one by key. A list counts as one field for merging and conflicts.
    /// </summary>
    [Description(UpdateEntryDocs.Ops)]
    [MaxItems(MaxOps)]
    public IReadOnlyList<FieldOp>? Ops { get; init; }

    /// <summary>
    /// For an undo of a matched list: the entry's other languages the write changed, by locale, each mapped to the id
    /// of the version its texts come from, or null for a language the write changed without losing a text. The core
    /// reads the version and puts back only the items or objects the write brings back, paired by key and type. A dry
    /// run's ids are placeholders, since it writes no versions.
    /// </summary>
    [Description("For an undo of a matched list: each other language the write changed, mapped to the id of the version its texts come from, or null for a language changed without losing a text. Only items or objects the write brings back take values from the version. A dry run's ids are placeholders.")]
    public IReadOnlyDictionary<string, Guid?>? RestoreTexts { get; init; }

    /// <summary>
    /// For an undo of a matched list: the entry revision of the write being undone. Lets the undo tell a language added
    /// since from one that was there even when <see cref="BaseRevision"/> is newer. Only used with <see cref="RestoreTexts"/>.
    /// </summary>
    [Description("For an undo of a matched list: the entry revision of the write being undone. Lets the undo tell a language added since from one that was there even when baseRevision is newer. Only used with restoreTexts.")]
    public long? UndoneRevision { get; init; }

    /// <summary>The draft revision the caller last saw.</summary>
    [Description(BaseRevisions.Description)]
    public long? BaseRevision { get; init; }

    /// <summary>The changeset to write to; the entry's parts are forked into it on first write.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>shared</c> for the shared draft. With neither this nor <c>changeset</c>, the policy chooses (agents write to their per-client changeset).</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if ((Set?.Count ?? 0) + (Unset?.Count ?? 0) is > MaxPaths and var paths)
        {
            yield return new ProblemError("/set", "badInput", $"set and unset name {paths} paths, and at most {MaxPaths} are allowed");
        }
        foreach (var (fieldOp, index) in (Ops ?? []).Select((o, i) => (o, i)))
        {
            foreach (var error in fieldOp.Validate($"/ops/{index}"))
            {
                yield return error;
            }
        }
        if (BaseRevision is < 0)
        {
            yield return new ProblemError("/baseRevision", "badInput", "'baseRevision' can't be negative");
        }
        if (UndoneRevision is < 0)
        {
            yield return new ProblemError("/undoneRevision", "badInput", "'undoneRevision' can't be negative");
        }
        if (UndoneRevision is not null && RestoreTexts is null)
        {
            yield return new ProblemError("/undoneRevision", "badInput", "'undoneRevision' is only used with 'restoreTexts'");
        }
    }
}

[Operation("entries.replacePart", Effect = Effect.Write, Scope = Scopes.ContentWrite, MaxInputBytes = InputSizes.Content,
    Summary = "Replace one part of an entry's draft whole: the invariant part ('invariant') or a locale's variant. Fields left out go back to their defaults. Needs the exact current revision; sending back what entries.get returned changes nothing. For an entry with a matched list and languages, a changeset replace enters and reconciles the written language, and every language with a shared draft when it starts from one, before the write; the result's warnings name the languages that came along.")]
[HttpEndpoint("PUT", "entries/{entry}/parts/{locale}")]
[OperationExample("Replace the en variant's fields", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "baseRevision": 7, "fields": { "heading": "Hello", "summary": null } }""")]
[OperationReasons(UsageReason.UnknownField, ValidationReason.FieldInvalid, ConflictReason.RevisionMismatch, ConflictReason.ChangesetNotOpen, NotFoundReason.Entry, RefusedReason.MissingPermission, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplacePart : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary><c>invariant</c> for the invariant part, or a locale code for that locale's variant.</summary>
    public required string Locale { get; init; }

    /// <summary>Every field of the part, as <c>entries.get</c> returns them. Missing fields go back to their defaults.</summary>
    public required JsonObject Fields { get; init; }

    /// <summary>The current revision of the entry as read in the locale (<c>sys.revision</c>, or <c>If-Match</c>).</summary>
    [Description(BaseRevisions.Description)]
    public required long BaseRevision { get; init; }

    /// <summary>The changeset to write to; the part is forked into it on first write.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>shared</c> for the shared draft. With neither this nor <c>changeset</c>, the policy chooses.</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[McpTool("get_entry", Assistant = true, Title = "Get an entry", Description = "Read an entry by id in a locale: its fields and system data, as the shared draft has it, or as a changeset has it when you name one: read there before writing there with a baseRevision. Long rich text comes back shortened unless full is true.")]
[Operation("entries.get", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read an entry as the Authoring API sees it in a locale: the invariant part and the locale's variant, each a shared draft's changed fields over the published version. References come back as stubs.")]
[HttpEndpoint("GET", "entries/{entry}")]
[OperationExample("An entry in a locale", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }""")]
[OperationExample("Through a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Version, NotFoundReason.Changeset, UsageReason.BadRef)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetEntry : IOperation<EntryView>
{
    public required EntryRef Entry { get; init; }

    /// <summary>The locale to read. Defaults to the site's default locale for types with localized fields.</summary>
    public string? Locale { get; init; }

    /// <summary>Read the entry as a changeset has it (its drafts over what is published now) instead of with the shared drafts.</summary>
    public Guid? Changeset { get; init; }
}

[Operation("entries.validate", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Validate what publishing an entry's shared drafts now would put on the site, as entries.publish would, for anyone who may read the entry: field rules, conflicts, publishing order, required references, uniqueness, routes and scheduled changesets. It says nothing of who may publish it.")]
[HttpEndpoint("POST", "entries/{entry}/validate")]
[OperationExample("Would it publish?", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("Together with a new picture", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "with": ["0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91"] }""")]
[OperationReasons(NotFoundReason.Entry)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ValidateEntry : IOperation<EntryValidation>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>
    /// The variants to validate with the invariant part, as <c>entries.publish</c>'s <c>locales</c>: null validates
    /// every variant with unpublished changes, an empty list the invariant part alone, and named locales only those
    /// variants. About <c>entry</c> alone; <c>with</c> entries keep all their pending parts.
    /// </summary>
    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Whether to validate the invariant part's draft too (default true), as <c>entries.publish</c>'s <c>invariant</c>. About <c>entry</c> alone.</summary>
    public bool? Invariant { get; init; }

    /// <summary>More entries to judge together with it, as <c>entries.publish</c> would publish them: each problem and warning names its entry.</summary>
    [MaxItems(PublishEntry.MaxWith)]
    public IReadOnlyList<EntryRef>? With { get; init; }

    public IEnumerable<ProblemError> Validate() => PublishEntry.PlainEntries(With);
}

/// <summary>
/// What validating an entry's shared drafts found: valid (also with nothing to publish), or every problem publishing them would
/// raise, collected as <see cref="Changesets.ChangesetValidation"/> is: <see cref="Problem"/> is the first of
/// <see cref="Problems"/>, which stops at 100 while <see cref="ProblemCount"/> counts them all.
/// </summary>
public sealed record EntryValidation(bool Valid, Problem? Problem) : IWarningResult
{
    object IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };

    /// <summary>Every problem found, in the order the validation found them (at most 100; empty when valid).</summary>
    public IReadOnlyList<Changesets.ChangesetProblem> Problems { get; init; } = [];

    /// <summary>How many problems there are in all, even when <see cref="Problems"/> stops at 100.</summary>
    public int ProblemCount { get; init; }

    /// <summary>What publishing wouldn't refuse and is worth a look: <c>refNotLive</c>, a reference that would lead nowhere.</summary>
    public IReadOnlyList<WriteWarning> Warnings { get; init; } = [];
}

[Operation("entries.publish", Effect = Effect.Publish, Scope = Scopes.ContentPublish,
    Summary = "Publish an entry's shared drafts (the invariant part and the chosen variants) atomically, after validating the result: required fields, constraints, required references, publishing order and routes. Publishing applies exactly the fields the drafts changed. 'with' publishes more entries in the same transaction, judged together.")]
[HttpEndpoint("POST", "entries/{entry}/publish")]
[OperationExample("Publish the shared drafts", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("Publish one locale", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locales": ["nb"] }""")]
[OperationExample("Publish a new page together with its new parent", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "with": ["0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91"] }""")]
[OperationReasons(ValidationReason.RequiredMissing, ValidationReason.InvariantNotPublished, ValidationReason.RequiredRefNotLive, ValidationReason.TargetLanguageMissing, ValidationReason.ParentNotLive, ValidationReason.NotUnique, ValidationReason.BreaksScheduled, ValidationReason.EntryDeleted, ValidationReason.MountNotLive, ValidationReason.FieldInvalid, ValidationReason.CheckFailed, ConflictReason.FieldConflict, ConflictReason.RouteTaken, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.TreeTooDeep, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.MountInUse, UsageReason.BadInput, NotFoundReason.Entry)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PublishEntry : IOperation<EntryWriteResult>, IValidatableOperation
{
    internal const int MaxWith = 100;

    public required EntryRef Entry { get; init; }

    /// <summary>
    /// The variants to publish with the invariant part. Null publishes every variant with unpublished changes; an empty
    /// list publishes the invariant part alone. Types without localized fields have no variants.
    /// </summary>
    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Whether to publish the invariant part's draft too (default true). Without it, a variant can go live only when the invariant part already is.</summary>
    public bool? Invariant { get; init; }

    /// <summary>
    /// When the published entry stops being published, in UTC. On the whole entry (the invariant part) unless locales are chosen,
    /// then on those languages; <c>publishUntilLocales</c> chooses its parts explicitly. Later publishes keep it; taking the entry
    /// down clears it.
    /// </summary>
    public DateTimeOffset? PublishUntil { get; init; }

    /// <summary>
    /// Which parts <c>publishUntil</c> applies to: null uses the publish's chosen <c>locales</c> (those languages), or the whole
    /// entry (its invariant part) when none are chosen; an empty list sets the whole entry's (its invariant part's) time even
    /// when <c>locales</c> are named; a non-empty list sets those variants' times. It applies only to <c>entry</c>, not to
    /// <c>with</c>, and has no effect when <c>publishUntil</c> is null. Every named locale must exist on the entry.
    /// </summary>
    public IReadOnlyList<string>? PublishUntilLocales { get; init; }

    /// <summary>
    /// More entries to publish from the shared draft in the same transaction: all of them go live, or none does. They are judged
    /// together, so a page can go live with its new parent, or an entry with one it requires. Each publishes everything its shared
    /// draft changes (<c>locales</c>, <c>invariant</c> and <c>publishUntil</c> are about <c>entry</c> alone). One with nothing to publish doesn't stop the
    /// others, and a refusal lists every entry's problems, each error naming its <c>entry</c>. An empty
    /// list publishes the entry alone and answers in the same way.
    /// </summary>
    [MaxItems(MaxWith)]
    public IReadOnlyList<EntryRef>? With { get; init; }

    public IEnumerable<ProblemError> Validate() => PlainEntries(With);

    internal static IEnumerable<ProblemError> PlainEntries(IReadOnlyList<EntryRef>? with)
    {
        for (var i = 0; i < (with?.Count ?? 0); i++)
        {
            if (with![i] is { Version: not null } or { Locale: not null })
            {
                yield return new ProblemError($"/with/{i}", "badRef", "'with' takes plain entries: each publishes everything its shared draft changes, not a version or one locale of it");
            }
        }
    }
}

[McpTool("add_locale", Assistant = true, Title = "Add a locale", Description = "Add a variant of an entry in another locale, optionally starting from an existing locale's values.")]
[Operation("entries.addLocale", Effect = Effect.Write, Scope = Scopes.ContentWrite, MaxInputBytes = InputSizes.Content,
    Summary = "Add a variant to an entry with localized fields: a shared draft for a new locale, empty or copied from another locale's current values, with optional first values.")]
[HttpEndpoint("POST", "entries/{entry}/locales", SuccessStatus = 201)]
[OperationExample("Add an nb variant copied from en", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "nb", "from": "en", "fields": { "heading": "Hei" } }""")]
[OperationReasons(ConflictReason.VariantExists, ValidationReason.FieldInvalid, UsageReason.BadInput, NotFoundReason.Entry, ConflictReason.ChangesetNotOpen, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AddLocale : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The new variant's locale: one of the entry's site locales.</summary>
    public required string Locale { get; init; }

    /// <summary>A locale whose current localized values the new variant starts from.</summary>
    public string? From { get; init; }

    /// <summary>Localized field values for the new variant, applied after copying.</summary>
    public JsonObject? Fields { get; init; }

    /// <summary>The changeset to add the variant in.</summary>
    public Guid? Changeset { get; init; }

    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if (From == Locale)
        {
            yield return new ProblemError("/from", "badInput", "'from' must be another locale");
        }
    }
}

[Operation("entries.alignList", Effect = Effect.Write, Scope = Scopes.ContentWrite, MaxInputBytes = InputSizes.Content,
    Summary = "Align the languages of one localized component list of an entry, with or without [Matched]: keep the items and order of the language named in 'from' first, then put items only other languages have after them, keeping each language's own texts. Invariant values follow 'from'. Without [Matched] it aligns as if the attribute were on; to turn [Matched] on, ask the plan with the new model first (dotnet Site.dll schema check, or schema.plan on a host running it) to name the entries, run entries.alignList for each, publish them, then deploy the model with [Matched]. Every changed language is checkpointed first, and the result names each version (checkpoints) for entries.restoreVersion. Writes drafts only (the shared draft or a changeset's); publish them to make them live.")]
[HttpEndpoint("POST", "entries/{entry}/align-list")]
[OperationExample("Align a form's inputs from Norwegian", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "field": "inputs", "from": "nb" }""")]
[OperationExample("Align in a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "field": "inputs", "from": "en", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(UsageReason.UnknownField, UsageReason.BadInput, UsageReason.NotSupported, UsageReason.BadRef, UsageReason.ReadOnlyField, ValidationReason.FieldInvalid,
    ConflictReason.RevisionMismatch, ConflictReason.FieldConflict, ConflictReason.ChangesetNotOpen, NotFoundReason.Entry, NotFoundReason.Changeset,
    RefusedReason.MissingPermission, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AlignList : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The field's key: a localized Components field, with or without [Matched].</summary>
    public required string Field { get; init; }

    /// <summary>The language whose items, order and invariant values come first; items only other languages have are put after them.</summary>
    public required string From { get; init; }

    [Description(BaseRevisions.Description)]
    public long? BaseRevision { get; init; }

    /// <summary>The changeset to write to; its languages are aligned in its drafts. Without one the shared drafts are aligned.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>shared</c> for the shared draft. With neither this nor <c>changeset</c>, the policy chooses (agents write to their per-client changeset).</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if (BaseRevision is < 0)
        {
            yield return new ProblemError("/baseRevision", "badInput", "'baseRevision' can't be negative");
        }
    }
}

[McpTool("set_publish_until", Title = "Set when an entry stops being published",
    Description = "Set when an entry, or chosen languages, stops being published, or cancel it with null. It is kept with the published entry: later publishes keep it, and taking it down clears it. With a changeset (or for an agent) it is recorded there as a change of its own and applies when the changeset publishes; in the shared draft it applies now, through publishing, and needs the approval a publish does. A time is refused where the unpublish would be refused then.")]
[Operation("entries.setPublishUntil", Effect = Effect.Publish, Scope = Scopes.ContentPublish,
    Summary = "Set when an entry stops being published, or cancel it (publishUntil: null), for the whole entry or the chosen locales. Changes published state through the publishing pipeline, makes no version, needs content.publish and the approval a publish needs; in a changeset it is recorded as a publishUntil change applied when the changeset publishes. A time is refused when the unpublish would be refused then (a required reference, live pages below, or a mount), and a later publish may not make an end time impossible.")]
[HttpEndpoint("POST", "entries/{entry}/publish-until")]
[OperationExample("Publish until the end of the year", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "publishUntil": "2030-12-31T23:00:00Z" }""")]
[OperationExample("End one language sooner, in a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "publishUntil": "2030-10-01T08:00:00Z", "locales": ["nb"], "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("Cancel the end time", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "publishUntil": null }""")]
[OperationReasons(UsageReason.BadInput, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.MountInUse, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, ValidationReason.BreaksScheduled, NotFoundReason.Entry, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, RefusedReason.MissingPermission, RefusedReason.ApprovalRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetPublishUntil : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>When the entry (or the chosen locales) stops being published, in UTC; null cancels the time.</summary>
    public DateTimeOffset? PublishUntil { get; init; }

    /// <summary>The variants whose time to set. Null sets the whole entry's (its invariant part's).</summary>
    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Record the change in this changeset, to apply when it publishes.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> sets it in the shared draft even for an agent client, whose changes otherwise go to its per-client changeset.</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[Operation("entries.unpublish", Effect = Effect.Publish, Scope = Scopes.ContentPublish,
    Summary = "Unpublish an entry, or some of its variants. Refused while published content requires it (a required reference), or while a tree page has live children. The content stays as a shared draft.")]
[HttpEndpoint("POST", "entries/{entry}/unpublish")]
[OperationExample("Unpublish everywhere", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("Unpublish nb, in a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locales": ["nb"], "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.MountInUse, ValidationReason.BreaksScheduled, NotFoundReason.Entry, ConflictReason.ChangesetNotOpen)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UnpublishEntry : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The variants to unpublish. Null unpublishes the whole entry (every part).</summary>
    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Record the unpublish in this changeset instead of applying it now (scheduled with it).</summary>
    public Guid? Changeset { get; init; }

    /// <summary>
    /// <c>"shared"</c> applies the change now even for an agent client, whose changes otherwise go to its per-client
    /// changeset (docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes).
    /// </summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[McpTool("delete_entry", Assistant = true, Title = "Delete an entry", Description = "Delete an entry (restorable). Needs the confirmToken from a dry run: call it, show the user the dry run it returns, and call it again with confirmToken only if they agree.")]
[Operation("entries.delete", Effect = Effect.Publish, Scope = Scopes.ContentDelete, Destructive = true,
    Summary = "Delete an entry: unpublish every part and mark it deleted. Refused while published content requires it. Deleting moves nothing, so entries.restore reverses it.")]
[HttpEndpoint("POST", "entries/{entry}/delete")]
[OperationExample("Delete an entry", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.Singleton, ValidationReason.MountInUse, ValidationReason.BreaksScheduled, NotFoundReason.Entry, ConflictReason.ChangesetNotOpen)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteEntry : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>Record the delete in this changeset instead of applying it now.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>
    /// <c>"shared"</c> applies the change now even for an agent client, whose changes otherwise go to its per-client
    /// changeset (docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes).
    /// </summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[Operation("entries.restore", Effect = Effect.Write, Scope = Scopes.ContentDelete,
    Summary = "Restore a deleted entry, with its drafts. It stays unpublished until it is published again.")]
[HttpEndpoint("POST", "entries/{entry}/restore")]
[OperationExample("Restore a deleted entry", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(UsageReason.BadInput, NotFoundReason.Entry, ConflictReason.RouteTaken, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.TreeTooDeep, ConflictReason.SingletonExists, ConflictReason.ChangesetNotOpen, RefusedReason.MissingPermission, RefusedReason.ApprovalRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RestoreEntry : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>Record the restore in this changeset instead of applying it now.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>
    /// <c>"shared"</c> applies the change now even for an agent client, whose changes otherwise go to its per-client
    /// changeset (docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes).
    /// </summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[McpTool("where_used", Assistant = true, Title = "Where an entry is used", Description = "The entries that reference an entry (or, with direction out, the ones it references), each with its summary, a page at a time (pass next as cursor). Published references and the shared drafts'; name a changeset (yours included) to see its drafts' references too, and to look up an entry created in it. An unpublished part's references come from its last published version for the fields its draft doesn't change, with published and draft false.")]
[Operation("entries.whereUsed", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List references to an entry (direction 'in', the default: where it is used) or from it ('out'), from the reference index, a page at a time. Published references only with published=true; otherwise the layer's drafts' too (the shared drafts', and a changeset's when one is named), and an unpublished part's last published version for the fields its draft doesn't change (published and draft are false on those items). Each item carries the other entry's summary as the layer has it; deleted entries are left out.")]
[HttpEndpoint("GET", "entries/{entry}/references")]
[OperationExample("Who references an entry", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "direction": "in", "published": true }""")]
[OperationExample("Where an image is used, as a changeset has it", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "limit": 20 }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WhereUsed : IOperation<ReferenceList>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary><c>in</c> (entries that reference this one) or <c>out</c> (entries this one references).</summary>
    public string? Direction { get; init; }

    /// <summary>Only references from published versions.</summary>
    public bool? Published { get; init; }

    /// <summary>The locale reference stubs are shown in.</summary>
    public string? Locale { get; init; }

    /// <summary>The changeset whose drafts' references count too (beside the shared drafts' and published ones); other changesets' drafts are left out.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>References per page: 1 to 200, default 50.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page (with the same input).</summary>
    public string? Cursor { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Direction is not (null or "in" or "out"))
        {
            yield return new ProblemError("/direction", "badInput", "'direction' must be \"in\" or \"out\"");
        }
        if (Limit is < 1 or > 200)
        {
            yield return new ProblemError("/limit", "badInput", "between 1 and 200");
        }
    }
}

[Operation("drafts.resolveConflicts", Effect = Effect.Write, Scope = Scopes.ContentWrite, MaxInputBytes = InputSizes.Content,
    Summary = "Resolve conflict markers on a draft (the shared draft, or a changeset's): keep yours (mine), take the other value (theirs: the published one, or a changeset's kept by a move out), or set a new value. A field with both kinds is decided in turn, the changeset's first. A matched list's items follow the decision in every language.")]
[HttpEndpoint("POST", "entries/{entry}/conflicts")]
[OperationExample("Keep mine for one field, theirs for another", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "resolutions": [ { "field": "heading", "take": "mine" }, { "field": "summary", "take": "theirs" } ] }""")]
[OperationReasons(NotFoundReason.Entry, ConflictReason.RevisionMismatch, UsageReason.BadInput, ValidationReason.FieldInvalid, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResolveConflicts : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The locale whose variant holds localized fields (invariant fields are in the invariant part).</summary>
    public string? Locale { get; init; }

    /// <summary>The changeset whose draft to resolve; null for the shared draft.</summary>
    public Guid? Changeset { get; init; }

    public required IReadOnlyList<ConflictResolution> Resolutions { get; init; }

    [Description(BaseRevisions.Description)]
    public long? BaseRevision { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Resolutions.Count == 0)
        {
            yield return new ProblemError("/resolutions", "badInput", "'resolutions' can't be empty");
        }
        for (var i = 0; i < Resolutions.Count; i++)
        {
            var r = Resolutions[i];
            if (r.Take is not ("mine" or "theirs" or "value"))
            {
                yield return new ProblemError($"/resolutions/{i}/take", "badInput", "'take' must be \"mine\", \"theirs\" or \"value\"");
            }
            if (r.Take != "value" && r.Value is not null)
            {
                yield return new ProblemError($"/resolutions/{i}/value", "badInput", "'value' goes with take: \"value\"");
            }
        }
    }
}

/// <summary>How to resolve one field's conflict: <c>mine</c>, <c>theirs</c>, or <c>value</c> with a new value.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConflictResolution(string Field, string Take, JsonNode? Value = null);

/// <summary>
/// A list operation of a field patch (docs/spec/06-api.md#field-patches): <c>insert</c> a value (after or before a key,
/// or at the end), <c>move</c> the item with a key (after or before another, or to the end), <c>remove</c> the item
/// with a key. The path names a component list or a list of plain objects, nested by key like a set path.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldOp(
    [property: Description("insert, move or remove."), AllowedValues("insert", "move", "remove")] string Op,
    [property: Description("The list, written as in set: a field (sections) or a list in a component by its key (sections[k:faq].items).")] string Path,
    [property: Description("move and remove: the item's key (a component's key, as get_entry returns it).")] string? Key = null,
    [property: Description("insert and move: put it after the item with this key (neither after nor before: at the end).")] string? After = null,
    [property: Description("insert and move: put it before the item with this key.")] string? Before = null,
    [property: Description("insert: the item, a component { \"type\": \"hero\", \"fields\": { … } } (a key of its own is optional) or a plain object.")] JsonNode? Value = null)
{
    internal IEnumerable<ProblemError> Validate(string pointer)
    {
        if (Op is not ("insert" or "move" or "remove"))
        {
            yield return new ProblemError($"{pointer}/op", "badInput", "op must be insert, move or remove");
        }
        if (Op is "move" or "remove" && string.IsNullOrEmpty(Key))
        {
            yield return new ProblemError($"{pointer}/key", "badInput", $"{Op} names the item by its key");
        }
        if (Op == "insert" && Value is not JsonObject)
        {
            yield return new ProblemError($"{pointer}/value", "badInput", "insert needs a value: the component or object to insert");
        }
        if (After is not null && Before is not null)
        {
            yield return new ProblemError(pointer, "badInput", "give after or before, not both");
        }
    }
}

[Operation("components.extract", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Turn an embedded component into a shared component (an entry of its type, which must be standalone) and put a reference to it in its place, keeping its key. Written like an update: to the shared draft, a changeset, or an agent's changeset.")]
[HttpEndpoint("POST", "entries/{entry}/components/{key}/extract")]
[OperationExample("Share a hero section", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "key": "7Hq2", "locale": "en" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Component, UsageReason.NotSupported, ValidationReason.FieldInvalid, ConflictReason.ChangesetNotOpen, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExtractComponent : IOperation<ComponentResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The component's key.</summary>
    public required string Key { get; init; }

    public string? Locale { get; init; }

    public Guid? Changeset { get; init; }

    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[Operation("components.inline", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Replace a shared component reference with an embedded copy of the shared component's fields, keeping the key. The shared entry stays as it is.")]
[HttpEndpoint("POST", "entries/{entry}/components/{key}/inline")]
[OperationExample("Embed a shared hero", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "key": "Mx91", "locale": "en" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Component, UsageReason.NotSupported, ConflictReason.ChangesetNotOpen, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InlineComponent : IOperation<ComponentResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    public required string Key { get; init; }

    public string? Locale { get; init; }

    public Guid? Changeset { get; init; }

    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

/// <summary>A component extracted or inlined: the entry that holds it (as written) and the shared component entry.</summary>
public sealed record ComponentResult(EntryWriteResult Entry, Guid Component, string Path) : IVersionedResult, IWarningResult
{
    string IVersionedResult.ETag => ((IVersionedResult)Entry).ETag;

    IReadOnlyList<WriteWarning> IWarningResult.Warnings => Entry.Warnings;

    object IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Entry = Entry with { Warnings = warnings } };
}

[McpTool("set_entry_visibility", Title = "Set who may read an entry",
    Description = "Set an entry's visibility on the published site: [\"public\"], [\"signedIn\"] or visibility groups the model declares (a reader in one of them may read it). A tree page's subtree is never more public than it. It goes to your per-client changeset unless you name a changeset or target shared; making something more public needs the confirm token from a dry run.")]
[Operation("entries.setVisibility", Effect = Effect.Write, Scope = Scopes.ContentWrite, Permissions = [Access.Permissions.ContentVisibility],
    Summary = "Set who may read an entry on the Query API: public, signedIn or visibility groups the model declares (a reader in one of them may read it). A tree page's effective visibility also takes its type's minimum and every ancestor's, so the pages under it are never more public than it. Drafted like a move: with a changeset (or for an agent) it is recorded there and applies when the changeset publishes; in the shared draft it applies now for a live entry (through publishing), and when it first publishes for one that isn't. The dry run lists the pages whose effective visibility changes; making anything more public (widening) needs the dry run's confirm token, narrowing doesn't.")]
[HttpEndpoint("POST", "entries/{entry}/visibility")]
[OperationExample("Make a section members-only in a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "visibility": ["members"], "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("Make a page public again", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "visibility": ["public"] }""")]
[OperationReasons(UsageReason.BadInput, ValidationReason.ReferenceRestricted, NotFoundReason.Entry, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, NeedsConfirmationReason.ConfirmTokenRequired,
    RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetEntryVisibility : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary><c>["public"]</c>, <c>["signedIn"]</c>, or the visibility groups (a reader in one of them may read it).</summary>
    [Description("[\"public\"], [\"signedIn\"], or visibility groups the model declares; a reader in one of them may read it.")]
    public required IReadOnlyList<string> Visibility { get; init; }

    /// <summary>Record the change in this changeset, to apply when it publishes.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> sets it in the shared draft even for an agent client, whose changes otherwise go to its per-client changeset.</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[McpTool("move_entry", Assistant = true, Title = "Move a tree page", Description = "Move a tree page to another parent and/or among its siblings. Its URLs follow and the old ones redirect.")]
[Operation("entries.move", Effect = Effect.Publish, Scope = Scopes.ContentPublish,
    Summary = "Move a tree page: to another parent (or to be a root with root: true), and/or among its siblings (after/before a sibling, published or not). Its subtree's URLs follow it, and the old ones redirect. Refused when the parent doesn't take the page type, is the page or one of its descendants, or was created in the same changeset (only pages created there can be under it: publish the parent first, or create the page under it in this changeset). A published page moved in the shared draft moves on the live site now, so the call needs the confirm token from its dry run, whose 'moved' lists the URLs it changes. A page that isn't published gets a new place in the shared draft (it takes it when it publishes). With a changeset (or for an agent), the move is recorded there and happens when it publishes. A move under a more public parent makes its pages more public: that needs content.visibility and the dry run's confirm token, in a changeset too ('visibility' lists the pages).")]
[HttpEndpoint("POST", "entries/{entry}/move")]
[OperationExample("Move a page under another", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "parent": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("Move it to the top of its siblings", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "before": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(ValidationReason.NotAllowedChild, ValidationReason.TreeCycle, ValidationReason.ParentNotLive, ConflictReason.RouteTaken, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.TreeTooDeep, ConflictReason.NoRoomBetween, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, NotFoundReason.Entry, ConflictReason.ChangesetNotOpen, NeedsConfirmationReason.ConfirmTokenRequired,
    RefusedReason.MissingPermission, ValidationReason.ReferenceRestricted)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MoveEntry : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The new parent. Leave it out to keep the current parent (a reorder), or send root: true for no parent.</summary>
    public EntryRef? Parent { get; init; }

    /// <summary>Make the page a root page of its site (no parent).</summary>
    public bool? Root { get; init; }

    /// <summary>Place it right after this sibling (under the new parent; published or not).</summary>
    public EntryRef? After { get; init; }

    /// <summary>Place it right before this sibling (under the new parent; published or not).</summary>
    public EntryRef? Before { get; init; }

    /// <summary>Record the move in this changeset instead of making it now.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> makes the move now even for an agent client, whose changes otherwise go to its per-client changeset.</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if (Root == true && Parent is not null)
        {
            yield return new ProblemError("/root", "badInput", "Send either 'parent' or root: true");
        }
        if (Parent is null && Root != true && After is null && Before is null)
        {
            yield return new ProblemError("/parent", "badInput", "Name a new 'parent', root: true, or a sibling to place it 'after' or 'before'");
        }
    }
}

[Operation("entries.singleton", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read a site's singleton of a type (site settings, a footer), or of a type and key (a menu), as entries.get does. Singletons are created with entries.create and can't be deleted.")]
[HttpEndpoint("GET", "singletons/{type}")]
[OperationExample("The site settings", """{ "type": "siteSettings", "site": "main", "locale": "en" }""")]
[OperationReasons(NotFoundReason.Singleton, NotFoundReason.Site, UsageReason.UnknownType)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetSingleton : IOperation<EntryView>
{
    /// <summary>The singleton type's key.</summary>
    public required string Type { get; init; }

    /// <summary>The site; defaults to the host's only site.</summary>
    public string? Site { get; init; }

    /// <summary>A keyed singleton's key (a menu's <c>main</c>).</summary>
    public string? Key { get; init; }

    public string? Locale { get; init; }

    /// <summary>Read it as a changeset has it.</summary>
    public Guid? Changeset { get; init; }
}

/// <summary>What the input schema of <see cref="UpdateEntry"/> says about its paths and list operations (the MCP tool reads it).</summary>
internal static class UpdateEntryDocs
{
    public const string Set =
        "Values to set, keyed by path: a field (heading), an object field's field (seo.title), an item of a list of components or " +
        "plain objects by its key (sections[k:7Hq2], links[k:l1]) and its fields (sections[k:7Hq2].headline, links[k:l1].url), as deep " +
        "as it goes (sections[k:faq].items[k:q1].answer): the paths write results and diffs report can be set back (a list's #order changes with ops). A rich-text field takes a document or " +
        "{ \"$markdown\": \"…\" } (a directive writes a component: :::callout{tone=tip} … :::) or { \"$html\": \"…\" }; a reference takes an entry id; a list is " +
        "replaced whole (use ops to change one item).";

    public const string Ops =
        "List operations, in order after set (a set inside an item moves with it; one inside an item an op removes is refused); a list counts as one field. " +
        "{ \"op\": \"insert\", \"path\": \"sections\", \"value\": { \"type\": \"hero\", \"fields\": { … } }, \"after\": \"k1\" } inserts an item " +
        "(at the end without after or before); { \"op\": \"move\", \"path\": \"sections\", \"key\": \"k2\", \"before\": \"k1\" } moves one; " +
        "{ \"op\": \"remove\", \"path\": \"sections\", \"key\": \"k2\" } removes one.";
}
