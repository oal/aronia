using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Json;

namespace Aronia.Content;

[JsonConverter(typeof(CamelCaseEnumConverter<EntryStatus>))]
public enum EntryStatus
{
    /// <summary>Never published (or unpublished).</summary>
    Unpublished,

    /// <summary>Published, with no draft changes.</summary>
    Published,

    /// <summary>Published, with a shared draft that changes it (in the invariant part or the variant read).</summary>
    Changed,
}

/// <summary>
/// An entry as the Authoring API returns it: content in <c>fields</c>, system data in <c>sys</c>, so the two never
/// collide. Reads overlay the shared draft's changed fields on the published version.
/// </summary>
public sealed record EntryView : Operations.IVersionedResult
{
    string Operations.IVersionedResult.ETag => $"\"{Sys.Revision}\"";

    public required Guid Id { get; init; }

    public required string Type { get; init; }

    /// <summary>The locale of this read; null for an invariant-only read.</summary>
    public required string? Locale { get; init; }

    public required EntrySys Sys { get; init; }

    public required JsonObject Fields { get; init; }

    /// <summary>
    /// The <c>[PersonalData]</c> fields with a value that this read left out of <see cref="Fields"/> for its reader (the
    /// admin assistant, docs/spec/08-agents.md#personal-data); left out when none was.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Withheld { get; init; }
}

/// <summary>System fields of an authoring read.</summary>
public sealed record EntrySys
{
    public required string? Site { get; init; }

    /// <summary>
    /// Who may read the entry once published, as this read's layer has it (M20): <c>["public"]</c>, <c>["signedIn"]</c> or
    /// visibility groups. Its effective visibility adds its type's minimum and, for a tree page, its ancestors'.
    /// </summary>
    public IReadOnlyList<string> Visibility { get; init; } = [VisibilityRule.PublicName];

    /// <summary>
    /// The effective visibility its published documents carry (M20): requirements that must all hold, each a list of
    /// names, a reader holding one of which meets it; empty for public.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> EffectiveVisibility { get; init; } = [];

    /// <summary>
    /// When the entry, as read in <see cref="EntryView.Locale"/>, stops being published: the earlier of its own time and
    /// the locale's, or null when it has none. A changeset's recorded change shows as it is there.
    /// </summary>
    public DateTimeOffset? PublishUntil { get; init; }

    /// <summary>The entry's own end time (its invariant part's), as the layer has it; beside <see cref="PublishUntil"/> so the editor can change the right one.</summary>
    public DateTimeOffset? PublishUntilEntry { get; init; }

    /// <summary>The locale's own end time (its variant part's), as the layer has it; null for a type without variants or a locale without one.</summary>
    public DateTimeOffset? PublishUntilLocale { get; init; }

    /// <summary>The problem that stopped the worker taking it down at its time, while the time stands; null when none.</summary>
    public JsonObject? PublishUntilFailed { get; init; }

    /// <summary>True when the layer (a changeset) records an end-time change for the part read; null otherwise.</summary>
    public bool? PublishUntilChanged { get; init; }

    /// <summary>
    /// True when this read's changeset records a change of the entry's own visibility (M20-D), as it records a move;
    /// otherwise false. The admin marks the change with it.
    /// </summary>
    public bool VisibilityChanged { get; init; }

    /// <summary>The published version this read is based on, or null when never published.</summary>
    public required Guid? Version { get; init; }

    /// <summary>The draft revision: send it back as <c>baseRevision</c>. Zero when nothing was ever drafted.</summary>
    public required long Revision { get; init; }

    public required EntryStatus Status { get; init; }

    public required string? Title { get; init; }

    /// <summary>The published URL path in the site's default locale (pages only).</summary>
    public required string? Url { get; init; }

    /// <summary>
    /// The path a preview of this read's layer has the page at (the shared draft's, or the changeset's), in the same locale as
    /// <see cref="Url"/>: from its drafts there, else the published one. Null while it has none: no slug, no place, a mount
    /// without an address, or taken down in the layer. A version's (<c>id@version</c>) is its <see cref="Url"/>.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>
    /// The entry's own fields its address is built from and that have no value yet, in the address's order, while
    /// <see cref="Address"/> is null. Left out when it has an address, or when it lacks one for another reason (its parent or its mount has none).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AddressNeeds { get; init; }

    public Dictionary<string, string> Alternates { get; init; } = [];

    /// <summary>The locales the entry has variants in (empty for a type without localized fields).</summary>
    public IReadOnlyList<string> Locales { get; init; } = [];

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public required DateTimeOffset? PublishedAt { get; init; }

    public required DateTimeOffset? FirstPublishedAt { get; init; }

    /// <summary>The tree parent (pages only).</summary>
    public required Guid? Parent { get; init; }

    /// <summary>
    /// The entry's live edit leases in every layer (docs/spec/13-admin.md#edit-leases): who has a form open on which
    /// variant. Read by <c>entries.get</c>; left out of write results.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Operations.Entries.EntryLease>? Leases { get; init; }

    /// <summary>
    /// The conflict markers on the drafts this read shows (docs/spec/03-content-model.md#three-kinds-of-state-per-part), the variant's and the
    /// invariant part's in the layer read: <c>{ field, base, published, theirs, mine, at, locale }</c>, as write results'
    /// <c>draft.conflicts</c> carry them. Read by <c>entries.get</c> (empty when there are none); left out of write results.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonArray? Conflicts { get; init; }

    /// <summary>
    /// What the reader's grants let it do with the entry where the layer read has it (M21-B, docs/spec/09-security.md#grant-limits-m21):
    /// the content permissions for the variant read and for the invariant part. Read by <c>entries.get</c>, only for an
    /// actor with a limited grant (left out otherwise: <c>access.mine</c>'s per-type permissions hold everywhere). Every
    /// write is still checked.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Operations.Entries.EntryRights? Rights { get; init; }
}

/// <summary>A published document: the shape the Query API serves, projected at publish time.</summary>
public sealed record PublishedEntry
{
    public required Guid Id { get; init; }

    public required string Type { get; init; }

    public required string Locale { get; init; }

    public required PublishedSys Sys { get; init; }

    public required JsonObject Fields { get; init; }
}

/// <summary>System fields of a published document.</summary>
public sealed record PublishedSys
{
    public required string? Site { get; init; }

    public required Guid Version { get; init; }

    public EntryStatus Status { get; init; } = EntryStatus.Published;

    public required string? Title { get; init; }

    public required string? Url { get; init; }

    public Dictionary<string, string> Alternates { get; init; } = [];

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public required DateTimeOffset PublishedAt { get; init; }

    public required DateTimeOffset FirstPublishedAt { get; init; }

    public required Guid? Parent { get; init; }

    public required string RequestedLocale { get; init; }
}

/// <summary>A reference returned without selection: enough to render a link.</summary>
public sealed record EntryStub(Guid Id, string Type, StubSys Sys);

public sealed record StubSys(string? Title, string? Url);

/// <summary>The uniform result of every entry write.</summary>
public sealed record EntryWriteResult : Operations.IVersionedResult, Operations.ICreatedResult, Operations.Entries.IWarningResult
{
    object Operations.Entries.IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };

    string Operations.IVersionedResult.ETag => $"\"{Entry.Sys.Revision}\"";

    string Operations.ICreatedResult.ResourcePath => $"entries/{Entry.Id}";

    public required EntryView Entry { get; init; }

    /// <summary>Where the write went.</summary>
    public WriteTarget Target { get; init; } = WriteTarget.Shared;

    /// <summary>The draft after the write; null when no draft remains (after a publish, or when the draft equals published).</summary>
    public required DraftInfo? Draft { get; init; }

    /// <summary>
    /// The entry's other languages whose drafts this write changed, because a matched list carried the change to them
    /// (docs/spec/03-content-model.md#components): each part's locale, its new revision and the fields its draft changes.
    /// Empty when the write touched no other language (every entry type without a matched list, and a write whose only
    /// changes are texts in one language).
    /// </summary>
    public IReadOnlyList<OtherLocale> OtherLocales { get; init; } = [];

    /// <summary>
    /// The checkpoints this write kept before changing each language, by locale: entries.restoreVersion with one
    /// brings back what was there in that language. Null when the write kept none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, Guid>? Checkpoints { get; init; }

    /// <summary>Exactly what this write changed.</summary>
    public required IReadOnlyList<FieldChange> Changes { get; init; }

    /// <summary>What hooks changed. Hooks arrive later; always empty for now.</summary>
    public IReadOnlyList<FieldChange> SideEffects { get; init; } = [];

    /// <summary>What to look at: values publishing would refuse, and <c>leasedBy</c> when someone else holds an edit lease on a part the write changed.</summary>
    public required IReadOnlyList<WriteWarning> Warnings { get; init; }

    public required WriteLinks Links { get; init; }

    /// <summary>An operation call that reverses this one, when there is one.</summary>
    public required UndoCall? Undo { get; init; }

    /// <summary>For publishes: the new version and its routes.</summary>
    public PublishInfo? Published { get; init; }

    /// <summary>For <c>entries.publish</c> with <c>with</c>: what it published of each of those entries, in the order given.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PublishedWith>? With { get; init; }

    /// <summary>
    /// For a move published now (entries.move in the shared draft of a published page): the canonical routes it changes,
    /// the page's and its subtree's; each old path redirects to the new one.
    /// </summary>
    public MoveInfo? Moved { get; init; }

    /// <summary>For <c>entries.setVisibility</c>: the entry's own visibility before and after, and the pages whose effective visibility changes.</summary>
    public VisibilityInfo? Visibility { get; init; }

    /// <summary>True when the write changed nothing (no revision, no version, no event).</summary>
    public required bool Unchanged { get; init; }

    public required bool DryRun { get; init; }
}

/// <summary>
/// What a visibility change does (M20): the entry's own visibility before and after (<c>["public"]</c>, <c>["signedIn"]</c>
/// or groups), whether it lets anyone read something they couldn't (<see cref="Widens"/>: that needs the dry run's
/// confirm token), and the pages whose effective visibility changes (the entry and its placed subtree), the first
/// <see cref="Operations.Entries.Visibilities.MaxListedPages"/> of <see cref="Count"/>.
/// </summary>
public sealed record VisibilityInfo(IReadOnlyList<string> Before, IReadOnlyList<string> After, bool Widens, IReadOnlyList<VisibilityPage> Pages, int Count);

/// <summary>
/// A page whose effective visibility a change changes: before and after, as requirements that must all hold (each a list
/// of names, a reader holding one of which meets it; empty for public).
/// </summary>
public sealed record VisibilityPage(Guid Entry, IReadOnlyList<IReadOnlyList<string>> Before, IReadOnlyList<IReadOnlyList<string>> After, bool Widens);

/// <summary>Where a write went: <c>shared</c> (the shared draft) or <c>changeset</c>, with the changeset's id and title.</summary>
public sealed record WriteTarget(string Kind)
{
    public static WriteTarget Shared { get; } = new("shared");

    public ChangesetStub? Changeset { get; init; }

    public static WriteTarget For(Storage.ChangesetRow changeset)
    {
        ArgumentNullException.ThrowIfNull(changeset);
        return new("changeset") { Changeset = new ChangesetStub(changeset.Id, changeset.Title) { Kind = changeset.Kind, Owner = changeset.Owner } };
    }
}

/// <summary>
/// A changeset as other results mention it. An agent's changeset has no title (<see cref="Title"/> empty): surfaces name it
/// from its <see cref="Kind"/> and <see cref="Owner"/> (its client, and the person it works for) in their own language.
/// </summary>
public sealed record ChangesetStub(Guid Id, string Title)
{
    /// <summary><c>named</c>, <c>agent</c>, <c>migration</c> or <c>sync</c>.</summary>
    public string? Kind { get; init; }

    /// <summary>Who owns it (for an agent's changeset, the person or service it works for, and its client).</summary>
    public Operations.ActorRef? Owner { get; init; }
}

public sealed record DraftInfo(long Revision, IReadOnlyList<string> ChangedFields, JsonArray Conflicts);

/// <summary>Another language whose draft a write changed by carrying a matched list's change to it: its locale, the part's new revision and the fields its draft changes.</summary>
public sealed record OtherLocale(string Locale, long Revision, IReadOnlyList<string> ChangedFields);

/// <summary>
/// One change, by path (<see cref="FieldChanges"/>): a field (<c>heading</c>), a field inside a plain object or a
/// component by key (<c>seo.title</c>, <c>sections[k:7Hq2].headline</c>), a whole component of a list (<c>sections[k:7Hq2]</c>:
/// inserted when <c>before</c> is null, removed when <c>after</c> is), or a list's order (<c>sections#order</c>: its items'
/// keys and types before and after). <see cref="Component"/> is the type of the component the change is of or inside
/// (the innermost keyed item or component its path names; null for a plain object, or none).
/// </summary>
public sealed record FieldChange(string Path, JsonNode? Before, JsonNode? After)
{
    public string? Component { get; init; }

    /// <summary>
    /// True when the change is of a <c>[PersonalData]</c> field and the actor doesn't get such values (the admin assistant,
    /// docs/spec/08-agents.md#personal-data): <see cref="Before"/> and <see cref="After"/> are then null, whatever they were.
    /// Left out otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Withheld { get; init; }
}

public sealed record WriteWarning(string Code, string? Path, string Message)
{
    /// <summary>How many things the warning is about, when it counts them (<c>unplacedChildren</c>: the pages; <c>notDryRun</c>: the plan's steps).</summary>
    public int? Count { get; init; }

    /// <summary>The first entries it is about, when it names them (<c>unplacedChildren</c>: up to 20 of the pages, in tree order).</summary>
    public IReadOnlyList<Guid>? Entries { get; init; }

    /// <summary>The entry the warning is about, when the result is about more than one (<c>refNotLive</c>: the entry that refers).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Entry { get; init; }

    /// <summary>The other entry it is about (<c>refNotLive</c>: the referenced entry that won't be live).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Target { get; init; }

    /// <summary>The locales it is about (<c>refNotLive</c>: where the referring entry will be live and the referenced one won't).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Who may read the entry now and afterwards (<c>widerReaders</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReadersChange? Readers { get; init; }
}

/// <summary>
/// Who may read an entry once it is published, before and after a change: requirements that must all hold, each a list of names one of which
/// admits a reader; empty for everyone.
/// </summary>
/// <param name="In">Where <paramref name="Before"/> holds: <c>changeset</c>, or <c>shared</c>, the shared draft until now.</param>
/// <param name="Before">Who may read it there.</param>
/// <param name="After">Who may read it in the shared draft afterwards.</param>
/// <param name="RestrictedBy">The pages above it that restrict it before and not after, of those the caller may read.</param>
public sealed record ReadersChange(string In, IReadOnlyList<IReadOnlyList<string>> Before, IReadOnlyList<IReadOnlyList<string>> After, IReadOnlyList<ReadersRestriction> RestrictedBy);

/// <summary>A page that restricts who may read the pages under it.</summary>
public sealed record ReadersRestriction(Guid Entry, string? Title);

public sealed record WriteLinks(string? Preview, string? Admin, string? Live);

public sealed record UndoCall(string Operation, JsonObject Input)
{
    /// <summary>
    /// The <c>[PersonalData]</c> fields the write changed that this undo leaves out, for an actor that doesn't get their
    /// values (docs/spec/08-agents.md#personal-data): running it doesn't put them back. Left out when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Withheld { get; init; }
}

/// <summary>
/// What a publish wrote: the new version of each part it published (<see cref="Version"/> and <see cref="Number"/> are
/// the first one's, for single-part entries), the locales the entry is live in now, and its routes.
/// </summary>
public sealed record PublishInfo(Guid Version, int Number, IReadOnlyList<RouteInfo> Routes)
{
    public IReadOnlyList<PublishedPartInfo> Parts { get; init; } = [];

    public IReadOnlyList<string> Locales { get; init; } = [];
}

/// <summary>
/// What <c>entries.publish</c> did to one of the entries published <c>with</c> another: its new version and routes and what
/// they changed; <see cref="Published"/> null and <see cref="Unchanged"/> true when it had nothing to publish.
/// </summary>
public sealed record PublishedWith(Guid Entry, string Type, PublishInfo? Published, IReadOnlyList<FieldChange> Changes, bool Unchanged);

/// <summary>A part a publish wrote a version of; <c>Locale</c> is null for the invariant part.</summary>
public sealed record PublishedPartInfo(string? Locale, Guid Version, int Number);

/// <summary>References to or from an entry, from the reference index.</summary>
public sealed record ReferenceList(IReadOnlyList<ReferenceItem> Items, string? Next);

/// <summary>
/// One reference: the referring entry, the referenced one (as stubs), the part it is in (<c>locale</c>, null for the
/// invariant part), its field path, its kind, whether it is required, and whether it comes from the published version
/// or a draft (<see cref="Changeset"/> names the changeset of a changeset draft; null for the shared draft).
/// </summary>
public sealed record ReferenceItem(EntryStub From, EntryStub To, string? Locale, string Path, string Kind, bool Required, bool Published, bool Draft)
{
    public Guid? Changeset { get; init; }

    /// <summary>
    /// The entry at the other end (the referring one for direction <c>in</c>, the referenced one for <c>out</c>) as the
    /// layer has it: its draft title, status and address, in the reference's locale when it has it.
    /// </summary>
    public Operations.Entries.EntrySummary? Summary { get; init; }
}

public sealed record RouteInfo(string Site, string Locale, string Path);

/// <summary>
/// What a move published now does to routes: the first <c>MaxListedRoutes</c> changes (by entry, site and locale) and how
/// many there are. None for a reorder among siblings, which changes no path.
/// </summary>
public sealed record MoveInfo(IReadOnlyList<RouteMove> Routes, int Total);

/// <summary>A canonical route a move changes: <see cref="From"/> becomes a redirect to <see cref="To"/>.</summary>
public sealed record RouteMove(Guid Entry, string Site, string Locale, string From, string To);
