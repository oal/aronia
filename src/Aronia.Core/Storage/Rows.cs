using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Operations;

namespace Aronia.Storage;

// Storage rows: the domain core's view of the tables in docs/spec/05-storage.md. The storage provider maps them
// to SQL; the core never sees SQL.

/// <summary>An entry's identity, and the last revision issued for any of its parts. The invariant part's locale is the empty string.</summary>
public sealed record EntryRow(Guid Id, string Type, string? SiteId, string Lifecycle, DateTimeOffset CreatedAt, ActorRef CreatedBy, long Revision = 0)
{
    /// <summary>The changeset the entry was created in, while it exists only there (until that changeset publishes).</summary>
    public Guid? CreatedIn { get; init; }

    /// <summary>A singleton's key within its site: empty for a plain singleton, the key field's value for a keyed one; null otherwise.</summary>
    public string? SingletonKey { get; init; }

    /// <summary>
    /// The entry's own visibility as the shared draft has it (the published one while it is live), in
    /// <see cref="Content.VisibilityRule.Encoded"/> form: a changeset's <c>visibility</c> change overrides it there.
    /// </summary>
    public string Visibility { get; init; } = Content.VisibilityRule.PublicName;

    /// <summary>
    /// The visibility its published documents carry: its own, its type's minimum and, for a placed tree page, its parent's
    /// effective visibility (docs/spec/09-security.md#visibility-m20). Written by publishing. An entry that was taken down keeps the one it
    /// was last live with, so who could read it is known after it went.
    /// </summary>
    public string EffectiveVisibility { get; init; } = Content.VisibilityRule.PublicName;

    /// <summary>
    /// The time the entry's first publish records as its parts' <c>firstPublishedAt</c> and <c>publishedAt</c>, when it was
    /// created with one (content brought in from elsewhere keeps its original date): null for the moment of that publish.
    /// Read only while no part of the entry was ever published (docs/spec/03-content-model.md#original-publish-time).
    /// </summary>
    public DateTimeOffset? OriginalPublishedAt { get; init; }
}

/// <summary>A placed tree page as its effective visibility is computed: its parent, type, own and stored effective visibility, whether it was ever published, and whether it is live (a placed page is both).</summary>
public sealed record VisibilityTreeRow(Guid EntryId, Guid? ParentId, string Type, string Visibility, string EffectiveVisibility, bool EverPublished = true, bool Live = true);

/// <summary>
/// An invariant part or a variant. <see cref="Revision"/> is the revision of the part's authoring view (published
/// values with the shared draft over them), and <see cref="FieldRevisions"/> the revision at which each field's
/// authoring view last changed. They live on the part, not the draft, so they survive publishes and discarded drafts:
/// a stale patch is checked against every change since the caller's revision.
/// </summary>
public sealed record PartRow(
    Guid EntryId,
    string Locale,
    Guid? PublishedVersionId,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? FirstPublishedAt,
    long Revision,
    JsonObject FieldRevisions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public const string Invariant = "";

    /// <summary>
    /// The revision at which the part's published view last changed, and each field's: what a changeset reads for a
    /// part it hasn't forked, so a stale patch into a changeset is checked against publishes too.
    /// </summary>
    public long PublishedRevision { get; init; }

    public JsonObject PublishedFieldRevisions { get; init; } = [];

    /// <summary>
    /// When the part stops being published, or null. The invariant part's time is the whole entry's; a variant's is its
    /// language's, and a language ends at the earlier of the two. Written only with published state: later publishes keep it,
    /// taking the part down clears it, and versions don't hold it.
    /// </summary>
    public DateTimeOffset? PublishUntil { get; init; }

    /// <summary>The problem that stopped the worker taking the part down at its time, kept while the time stands; null when none.</summary>
    public JsonObject? PublishUntilFailure { get; init; }

    /// <summary>When the worker may try again after a failure to take the part down at its time.</summary>
    public DateTimeOffset? PublishUntilRetryAt { get; init; }

    /// <summary>How many times the worker failed to take the part down at its time.</summary>
    public int PublishUntilAttempts { get; init; }

    /// <summary>
    /// The entry revision of the write that created the part: a language added after a write has a larger one. Existing
    /// parts from before the column keep 0, since their true creation revision isn't stored.
    /// </summary>
    public long CreatedRevision { get; init; }
}

/// <summary>A part's end time as a lookup for validation, indexing and the worker.</summary>
public sealed record PartUntilRow(Guid EntryId, string Locale, bool Published, DateTimeOffset? PublishUntil, DateTimeOffset? RetryAt, int Attempts, JsonObject? Failure);

/// <summary>A published document read by its entry, with its end times from the same statement.</summary>
public sealed record LiveDocumentRow(Guid EntryId, string? SiteId, string Locale, DateTimeOffset? InvariantUntil, DateTimeOffset? LocaleUntil);

/// <summary>End times read alongside another row (JSON <c>[[locale, time]]</c>), so a query made anyway carries them.</summary>
public static class StoredPublishUntil
{
    public static IReadOnlyList<(string Locale, DateTimeOffset Until)> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }
        var trimmed = json.AsSpan().Trim(" \t\r\n");
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']' && trimmed[1..^1].Trim(" \t\r\n").IsEmpty)
        {
            return [];
        }
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var result = new List<(string, DateTimeOffset)>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2)
            {
                continue;
            }
            var pair = row.EnumerateArray();
            pair.MoveNext();
            var locale = pair.Current;
            pair.MoveNext();
            var until = pair.Current;
            if (locale.ValueKind == JsonValueKind.String && until.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(until.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
            {
                result.Add((locale.GetString()!, at.ToUniversalTime()));
            }
        }
        return result.Count == 0 ? Array.Empty<(string, DateTimeOffset)>() : result;
    }
}

/// <summary>
/// A draft: a full snapshot of field values, the top-level fields that differ from its base, and the published
/// version each changed field was based on. <see cref="ChangesetId"/> is null for the shared draft. The snapshot keeps
/// values of fields the running schema doesn't know (written by a newer replica), so they survive the write.
/// </summary>
public sealed record DraftRow(
    Guid EntryId,
    string Locale,
    Guid? ChangesetId,
    long Revision,
    JsonObject Data,
    Guid? ParentId,
    IReadOnlyList<string> ChangedFields,
    JsonObject Bases,
    JsonArray Conflicts,
    ActorRef UpdatedBy,
    DateTimeOffset UpdatedAt)
{
    /// <summary>
    /// A changeset draft's view revisions (the revision at which each field of its view last changed); null for the
    /// shared draft, whose view revisions live on the part.
    /// </summary>
    public JsonObject? FieldRevisions { get; init; }

    /// <summary>
    /// True while the draft exists only because a matched-list write carried changes into it. Publishing its language
    /// then needs that language to be live; a write of its own clears it.
    /// </summary>
    public bool CarriedOnly { get; init; }

    /// <summary>
    /// The state of the entry's other parts this draft stood beside, by locale: the revision of a part's draft in this layer, or the
    /// id of the version last published of it; null for a part with neither. A variant names the invariant part, which names every variant.
    /// Null when it isn't known. Read only: <see cref="IContentStore.RecordBesideAsync"/> writes it.
    /// </summary>
    public JsonObject? Beside { get; init; }
}

/// <summary>
/// A tree page's drafted place (draft_places): where the shared draft's tree shows a page without a
/// placement (never published, unpublished in every locale, or deleted), under <paramref name="ParentId"/> (null at the
/// top of the site) at <paramref name="SortKey"/> among its siblings, placed and unplaced alike (null: after its keyed
/// siblings). It lives apart from the drafts, so throwing a draft away never loses it; publishing the page takes the key
/// as a recorded one and removes the row. A changeset's places are its create and move changes.
/// </summary>
public sealed record DraftPlaceRow(Guid EntryId, Guid? ParentId, string? SortKey);

/// <summary>
/// An immutable snapshot of a part, made at publish (<c>published</c>) and at draft checkpoints (<c>checkpoint</c>: an
/// explicit save, the autosave history, a review request; <see cref="Reason"/> says which). A checkpoint's
/// <see cref="ChangesetId"/> is the layer of the draft it copies (null for the shared draft); a published version's is
/// the changeset that published it. Numbers are one sequence per part across both kinds.
/// </summary>
public sealed record VersionRow(
    Guid Id,
    Guid EntryId,
    string Locale,
    int Number,
    string Kind,
    JsonObject Data,
    Guid? ParentId,
    string SchemaHash,
    IReadOnlyList<Guid> ParentVersionIds,
    Guid? ChangesetId,
    ActorRef Actor,
    DateTimeOffset CreatedAt)
{
    public const string Published = "published";
    public const string Checkpoint = "checkpoint";

    /// <summary>Why a checkpoint was made: <c>save</c>, <c>autosave</c> or <c>review</c>; null for a published version.</summary>
    public string? Reason { get; init; }

    /// <summary>An explicit save's note.</summary>
    public string? Note { get; init; }

    /// <summary>The entry's own visibility an invariant part's published version went live with (M20); null for variants and checkpoints.</summary>
    public string? Visibility { get; init; }

    /// <summary>The revision of the draft a checkpoint holds; null for a published version, and where it isn't known.</summary>
    public long? DraftRevision { get; init; }

    /// <summary>What it stood beside: a checkpoint what its draft did (<see cref="DraftRow.Beside"/>), a published version the others' published ones. Null where it isn't known.</summary>
    public JsonObject? Beside { get; init; }
}

/// <summary>An entry in a preview stack's tree: its parent there (null at the top, and for one that isn't in the tree), and whether a layer has a document of it.</summary>
public sealed record StackPageRow(Guid EntryId, Guid? ParentId, bool Drafted);

/// <summary>
/// The published placement of a tree page: its parent, its sort key among its siblings, and its materialised path (the
/// ids from the site's root page down to it, separated by '/').
/// </summary>
public sealed record PlacementRow(Guid EntryId, Guid? ParentId, string SortKey, string SiteId)
{
    public string TreePath { get; init; } = EntryId.ToString();

    /// <summary>The entry's end times read with its placement (see <see cref="StoredPublishUntil.Parse"/>).</summary>
    public IReadOnlyList<(string Locale, DateTimeOffset Until)> PublishUntilTimes { get; init; } = [];

    /// <summary>The ids of the page's ancestors, root first.</summary>
    public IReadOnlyList<Guid> Ancestors => [.. TreePath.Split('/').SkipLast(1).Select(Guid.Parse)];
}

/// <summary>A position in a site's redirects from route history (<see cref="IContentStore.GetHistoryRedirectsAsync"/>).</summary>
public sealed record HistoryRedirectPosition(string Locale, string Path, Guid Id);

/// <summary>
/// A route: a path in a site and locale. <see cref="Path"/> is always the full path; a route stored relative to an
/// anchor (<see cref="AnchorKey"/>, and <see cref="AnchorEntryId"/> for a reference prefix) also carries the anchor's
/// path, so storage keeps only the rest.
/// </summary>
public sealed record RouteRow(string SiteId, string Locale, string Path, Guid EntryId, string Kind, DateTimeOffset CreatedAt)
{
    /// <summary>The entry's end times read with its route when the route query carried them.</summary>
    public IReadOnlyList<(string Locale, DateTimeOffset Until)> PublishUntilTimes { get; init; } = [];

    public const string Canonical = "canonical";
    public const string Fallback = "fallback";
    public const string Mount = "mount";
    public const string Anchor = "anchor";
    public const string Redirect = "redirect";
    public const string PrefixRedirect = "prefixRedirect";

    /// <summary>The anchor's key: <c>mount:{settings}.{field}</c> or <c>ref:{type}.{field}</c>; null for a full path.</summary>
    public string? AnchorKey { get; init; }

    /// <summary>A reference prefix's referenced entry.</summary>
    public Guid? AnchorEntryId { get; init; }

    /// <summary>The anchor's full path, for an anchored route.</summary>
    public string? AnchorPath { get; init; }

    /// <summary>The status of a 410 Gone route (a manual redirect with <see cref="RouteRow.GoneStatus"/>).</summary>
    public const int GoneStatus = 410;

    /// <summary>A redirect's or fallback route's status (301, 302, … or 410 for a manual redirect that is gone).</summary>
    public int? Status { get; init; }

    /// <summary>Whether this is a manual redirect that answers 410 Gone instead of sending visitors elsewhere.</summary>
    public bool IsGone => SourceEntryId is not null && Status == GoneStatus;

    /// <summary>A redirect's target URL when it isn't an entry's current URL.</summary>
    public string? Location { get; init; }

    /// <summary>The manual redirect entry a redirect row comes from.</summary>
    public Guid? SourceEntryId { get; init; }

    /// <summary>When a redirect from route history stops resolving.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// The kind of route that left this path (<c>canonical</c> or <c>fallback</c>), for a redirect from route history
    /// below an anchor's earlier prefix; null otherwise.
    /// </summary>
    public string? LeftKind { get; init; }

    /// <summary>The stored row's id, when read from storage.</summary>
    public Guid? Id { get; init; }

    /// <summary>The anchor row an anchored route (or a prefix redirect) hangs off, when read from storage.</summary>
    public Guid? AnchorRouteId { get; init; }

    /// <summary>The visibility of the route's document, when the Query API reads canonical routes (alternates follow it).</summary>
    public string? Visibility { get; init; }

    /// <summary>Whether route history left it: a page moved (or was taken down) and this answers at its old path.</summary>
    public bool FromHistory => Kind is Redirect or PrefixRedirect && SourceEntryId is null;

    /// <summary>
    /// A redirect's address as a browser reads a URL: without the line breaks, tabs and other control characters in it and the spaces
    /// around it. One stored before it was written this way is read through this too.
    /// </summary>
    public static string? CleanLocation(string? location) =>
        location is null ? null : string.Concat(location.Where(c => !char.IsControl(c))).Trim(' ');

    /// <summary>The path below the anchor (<c>2027/hello</c>), or the full path without one.</summary>
    public string StoredPath => AnchorPath is { } anchor ? RelativeTo(anchor, Path) : Path;

    /// <summary>A full path's rest below an anchor's path.</summary>
    public static string RelativeTo(string anchor, string path) => anchor == "/" ? path[1..] : path[(anchor.Length + 1)..];

    /// <summary>An anchor's path joined with the rest below it.</summary>
    public static string Join(string anchor, string rest) => anchor == "/" ? "/" + rest : anchor + "/" + rest;
}

/// <summary>
/// A full-path canonical or fallback route that moved when a tree page's subtree moved: where it was, whose it was and
/// which route kind left there.
/// </summary>
public sealed record MovedRoute(Guid EntryId, string OldPath, string Kind)
{
    public bool Canonical => Kind == RouteRow.Canonical;
}

/// <summary>
/// A path a route left, for the publish's one route-history write: the page that was there, the kind of route that
/// left, when it left and whether this publish left it now (<see cref="Replaces"/>) or it was found behind an earlier
/// prefix redirect.
/// </summary>
public sealed record RouteHistoryRow(string SiteId, string Locale, string Path, Guid EntryId, string LeftKind,
    DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, bool Replaces)
{
    /// <summary>The earlier path of the anchor, for a candidate from behind a prefix redirect; null for a route that left now.</summary>
    public string? AnchorPath { get; init; }
}

/// <summary>
/// Two anchors of a site's locale, by id, one at the other's path or below it. <paramref name="Below"/> is the way from the upper to the
/// lower, empty at one path and else ending with a slash (<c>2027/</c>): a page at <c>x</c> below the lower one has the URL
/// of a page at <c>{Below}x</c> below the upper.
/// </summary>
public sealed record AnchorPair(string SiteId, string Locale, Guid Upper, Guid Lower, string Below);

/// <summary>The query-ready form of one entry in one locale. Storage derives the ETag from the document's content.</summary>
public sealed record PublishedDocumentRow(
    string? SiteId,
    Guid EntryId,
    string Locale,
    string Type,
    string DocumentJson,
    IReadOnlyList<string> CacheTags,
    string SchemaHash,
    DateTimeOffset PublishedAt)
{
    /// <summary>The entries the document references (kept as ids, expanded when read).</summary>
    public IReadOnlyList<Guid> RefIds { get; init; } = [];

    /// <summary>The document's <c>sort_keys</c> JSON (docs/spec/05-storage.md#document-heads): its title key and one key per sortable text field, or null for a tombstone.</summary>
    public string? SortKeysJson { get; init; }
}

/// <summary>An applied manifest.</summary>
public sealed record SchemaRevisionRow(Guid Id, int Number, string Hash, string ManifestJson, string PlanJson, DateTimeOffset AppliedAt, ActorRef AppliedBy)
{
    /// <summary>The key history as of this revision (<see cref="Schema.SchemaHistoryData"/>); null for revisions applied before it was recorded.</summary>
    public string? HistoryJson { get; init; }
}

/// <summary>A site mirrored from code, for foreign keys.</summary>
public sealed record SiteRow(string Id, string ConfigHash, DateTimeOffset UpdatedAt)
{
    /// <summary>The site's default locale (the first site's is a shared entry's, for entries.find's title order).</summary>
    public string? DefaultLocale { get; init; }

    /// <summary>The site's place in the code's list of sites.</summary>
    public int? Ordinal { get; init; }
}

/// <summary>
/// What a path in a site matches, as resolve finds it: a canonical or fallback route, a redirect, or a prefix redirect
/// (with the rest of the path below its prefix, and the current path of the anchor it follows).
/// </summary>
public sealed record RouteMatch(RouteRow Route, string? Rest, string? TargetPrefix);

/// <summary>A published document as resolve returns it.</summary>
public sealed record PublishedDocumentRead(string DocumentJson, string SchemaHash, string Etag, IReadOnlyList<string> CacheTags);

/// <summary>An ancestor in the tree, root first: enough for a reference stub.</summary>
public sealed record BreadcrumbRow(Guid EntryId, string Type, string? Title, string? Url)
{
    /// <summary>The ancestor's document visibility: a reader that can't see it doesn't get the crumb.</summary>
    public string Visibility { get; init; } = "public";

    /// <summary>The locale <see cref="Url"/> is in, or null without a URL.</summary>
    public string? UrlLocale { get; init; }
}

/// <summary>An entry's identity, as reference checks need it. <see cref="CreatedIn"/> is set while it exists only in a changeset.</summary>
public sealed record EntryHead(Guid Id, string Type, string? SiteId, string Lifecycle, Guid? CreatedIn = null);

/// <summary>
/// An active entry's type and the locale variants it has in a layer (<see cref="IContentStore.GetEntryVariantsAsync"/>):
/// a published variant, a shared draft, or a draft in that changeset (none for the shared layer).
/// </summary>
public sealed record EntryVariantsRow(Guid EntryId, string Type, string? SiteId, Guid? CreatedIn, IReadOnlyList<string> Locales);

/// <summary>
/// A row of the reference index: one reference from a version (<see cref="FromVersionId"/>) or from a draft (the
/// draft's entry, locale and changeset) to an entry, with its field path. <see cref="Required"/> is as the model had it when the row
/// was written: a rule goes by <see cref="Aronia.Operations.Entries.RequiredReferences"/>.
/// </summary>
public sealed record ReferenceRow(
    Guid FromEntryId,
    string FromLocale,
    Guid? FromVersionId,
    Guid? FromChangesetId,
    bool Draft,
    bool Published,
    string FieldPath,
    Guid ToEntryId,
    string Kind,
    bool Required)
{
    /// <summary>The stored type of the referring entry, where a read of the references to an entry, or of a where-used page, says it.</summary>
    public string? FromType { get; init; }

    /// <summary>
    /// Whether the row belongs to the part's last published version: its current published version, or for an unpublished
    /// part the one it was last published as. Older versions keep their rows as history, unmarked.
    /// </summary>
    public bool Latest { get; init; }
}

/// <summary>
/// What entries.whereUsed reads: the references to <see cref="EntryId"/> (incoming) or from it, published only or with the
/// shared drafts' and <see cref="Changeset"/>'s, at most <see cref="Limit"/> rows after <see cref="After"/>.
/// </summary>
public sealed record ReferencePageQuery(Guid EntryId, bool Incoming, bool PublishedOnly, Guid? Changeset, int Limit)
{
    public ReferenceKey? After { get; init; }

    /// <summary>
    /// The stored field keys that mean one field, by content type: a draft that changes one key overrides a version row
    /// under any of its keys (versions keep the key they were written with after a rename).
    /// </summary>
    public IReadOnlyList<ReferenceFieldKey>? FieldKeys { get; init; }
}

/// <summary>One key of a field and another key the same field's versions may hold its value under.</summary>
public sealed record ReferenceFieldKey(string Type, string Key, string VersionKey);

/// <summary>
/// A reference row's place in a where-used page: the other entry (the referring one for incoming rows, the referenced
/// one for outgoing), the referring part's locale, draft or not, the draft's changeset (<see cref="Guid.Empty"/> for
/// none), the field path, and the row's identity, which breaks ties between rows that agree on the
/// rest (a rich-text field linking the same entry twice).
/// </summary>
public sealed record ReferenceKey(Guid Other, string Locale, bool Draft, Guid Changeset, string Path, long Id);

/// <summary>A row of a where-used page and its identity in the reference index (the last part of its <see cref="ReferenceKey"/>).</summary>
public sealed record ReferencePageRow(ReferenceRow Reference, long Id);

/// <summary>A published document's place: a site (null for a shared entry) and a locale.</summary>
public sealed record DocumentKey(string? SiteId, string Locale);

/// <summary>A page's full path in a site and locale: published, and in the layer asked about (null where it has none).</summary>
public sealed record PageAddressRow(Guid EntryId, string SiteId, string Locale, string? Published, string? InLayer);

/// <summary>The title and URL a published document carries, to tell when a publish changes what reference stubs show.</summary>
public sealed record DocumentStub(string? SiteId, string Locale, string? Title, string? Url);

/// <summary>A referenced entry as a read finds it: its type, and its published document in the first live locale of a reading chain.</summary>
public sealed record ReferencedRow(Guid Id, string Type, string? Locale, string? DocumentJson)
{
    /// <summary>
    /// Whether the document was read as the entry's document rather than as a stub: with no selection cut,
    /// <see cref="DocumentJson"/> is the whole document; when the read passed a <see cref="Query.DocumentFieldCut"/> for
    /// it, it is that cut document (still the entry's fields, not a stub). A stub has <c>Whole = false</c> and carries
    /// only the fields a stub shows: <c>sys.title</c>, <c>sys.url</c>, and the fields <c>blob</c>, <c>alt</c> and
    /// <c>decorative</c> (an asset's), each null where the document has none.
    /// </summary>
    public bool Whole { get; init; } = true;

    /// <summary>The entry's current canonical URL in the document's site and locale (anchored routes included), when it has one.</summary>
    public string? Url { get; init; }

    /// <summary>The anchor row the URL hangs off, when it is anchored: responses showing the URL carry its <c>a:{id}</c> tag.</summary>
    public Guid? AnchorRouteId { get; init; }

    /// <summary>The document's visibility (<c>public</c>, <c>signedIn</c> or a group); readers that can't see it get the entry as not live.</summary>
    public string Visibility { get; init; } = "public";

    /// <summary>The document's site (null for a shared entry).</summary>
    public string? SiteId { get; init; }

    /// <summary>The entry's site (null for a shared entry), whether or not it has a document.</summary>
    public string? EntrySiteId { get; init; }

    /// <summary>
    /// The locale <see cref="Url"/> is a URL of: the document's, or with a host per locale the locale read in when the URL
    /// is one of that locale's routes, the document being another locale's (<see cref="UrlInReadLocale"/>).
    /// </summary>
    public string? UrlLocale { get; init; }

    /// <summary>
    /// Whether <see cref="Url"/> is a route of the locale read in (its canonical or its fallback route) rather than the
    /// document's: it can move without a publish of that document.
    /// </summary>
    public bool UrlInReadLocale { get; init; }

    /// <summary>
    /// With <see cref="UrlInReadLocale"/>, the visibility of the document that URL serves (the reading locale's own, or
    /// the fallback's its fallback route serves), which the reader sees: the URL is only used then.
    /// </summary>
    public string? UrlVisibility { get; init; }

    /// <summary>The entry's end times read with its document (see <see cref="StoredPublishUntil.Parse"/>).</summary>
    public IReadOnlyList<(string Locale, DateTimeOffset Until)> PublishUntilTimes { get; init; } = [];
}

/// <summary>
/// The locale a read is in on a site with a host per locale, for the URLs of entries served from another locale's
/// document: its reading chain (the locale first), and the visibilities the reader sees (null for every one), so a URL
/// that serves a document the reader can't see is never shown.
/// </summary>
public sealed record ReadLocaleUrls(string Locale, IReadOnlyList<string> Chain, IReadOnlyCollection<string>? Visibilities);

/// <summary>An entry's URL on a locale's host (<see cref="ReadLocaleUrls"/>): its path, the anchor row it hangs off, and the visibility of what it serves.</summary>
public sealed record LocaleUrlRow(Guid EntryId, string Path, Guid? AnchorRouteId, string Visibility);

/// <summary>
/// A changeset: a named set of forked drafts and structural changes, published atomically now or at
/// <see cref="PublishAt"/>. <see cref="Version"/> is its row version; <see cref="ContentHash"/> the hash of what would
/// publish, as last computed. <see cref="OwnerKey"/> identifies an agent's per-client changeset.
/// </summary>
public sealed record ChangesetRow(
    Guid Id,
    string Title,
    string? Description,
    string Kind,
    ActorRef Owner,
    string? OwnerKey,
    string State,
    DateTimeOffset? PublishAt,
    Actor? ScheduledBy,
    string? ContentHash,
    JsonObject? Failure,
    long Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PublishedAt)
{
    /// <summary>How many times the scheduled-publishing worker tried and failed for a reason that wasn't the changeset's (a bug).</summary>
    public int Attempts { get; init; }

    /// <summary>When the worker may try a scheduled changeset again after such a failure (backoff); null when due as scheduled.</summary>
    public DateTimeOffset? RetryAt { get; init; }
}

/// <summary>
/// What <c>entries.find</c> asks storage for: the layer it reads (<see cref="Changeset"/> null for the shared drafts),
/// its filters, its sort and the page after a position. The schema facts the SQL needs come with it: which types have
/// variants, the sites that have the filtered locale, the blob fields' keys, and each site's default locale.
/// </summary>
public sealed record EntryFindQuery(Guid? Changeset, int Limit)
{
    public IReadOnlyCollection<string>? Types { get; init; }

    public string? SiteId { get; init; }

    /// <summary>The sites the reader may read (a grant's site limit); entries of no site are read too. Null for every site.</summary>
    public IReadOnlyCollection<string>? ReadableSites { get; init; }

    public bool Deleted { get; init; }

    /// <summary><c>ILIKE</c> patterns, one of which the title of a published document, or a draft document of the shared or the changeset's layer, must match. Null for any title.</summary>
    public IReadOnlyCollection<string>? TitlePatterns { get; init; }

    /// <summary>One title must match every one of <see cref="TitlePatterns"/>, not only one of them.</summary>
    public bool EveryPattern { get; init; }

    /// <summary>
    /// With <see cref="TitlePatterns"/>: also the entries whose documents in the layer match this text as <c>entries.search</c> matches it,
    /// in one of these locales. Null for titles only.
    /// </summary>
    public (string Text, IReadOnlyList<string> Locales)? Words { get; init; }

    /// <summary><c>draft</c>, <c>published</c>, <c>changed</c> or <c>scheduled</c> (in <see cref="Locale"/> when given, else in any locale).</summary>
    public string? Status { get; init; }

    /// <summary>Only entries with a variant in this locale (an entry without variants: when its site has the locale).</summary>
    public string? Locale { get; init; }

    public IReadOnlyCollection<string> VariantTypes { get; init; } = [];

    /// <summary>With <see cref="Locale"/>: the sites that have it.</summary>
    public IReadOnlyCollection<string> SitesWithLocale { get; init; } = [];

    /// <summary>Only entries a part of which this actor (by id) last wrote: its draft in the layer, else its published version.</summary>
    public string? EditedBy { get; init; }

    /// <summary>With <see cref="MediaTypePattern"/>: the keys of the blob fields to look in.</summary>
    public IReadOnlyCollection<string> BlobFields { get; init; } = [];

    /// <summary>A <c>LIKE</c> pattern (lower case) over a blob field's media type, as the layer has it.</summary>
    public string? MediaTypePattern { get; init; }

    /// <summary>Only entries whose end-time takedown failed (true), or only those whose takedown hasn't failed (false).</summary>
    public bool? PublishUntilFailed { get; init; }

    /// <summary>
    /// Only the pages right under these pages of this site, where the layer has them, as <c>sites.tree</c> does: placed or drafted there,
    /// and with <see cref="Changeset"/> where its creates and moves put them. With <c>Deep</c>, those pages themselves and every page under them.
    /// </summary>
    public (string Site, IReadOnlyList<Guid> Pages, bool Deep)? Under { get; init; }

    /// <summary><c>createdAt</c>, <c>updatedAt</c> (the last edit) or <c>title</c>.</summary>
    public string Sort { get; init; } = EntrySorts.CreatedAt;

    public bool Descending { get; init; } = true;

    /// <summary>For the title sort: the locale whose title counts (null: each entry's default locale).</summary>
    public string? TitleLocale { get; init; }

    /// <summary>The fields each type takes its title from, in order, for a changeset's drafts that have no draft document.</summary>
    public IReadOnlyCollection<(string Type, string Field)> TitleFields { get; init; } = [];

    /// <summary>For the title sort: each site's default locale, and the one of entries without a site.</summary>
    public IReadOnlyDictionary<string, string> DefaultLocales { get; init; } = new Dictionary<string, string>();

    public string SharedDefaultLocale { get; init; } = "";

    public EntryFindPosition? After { get; init; }
}

/// <summary>The sort keys of <c>entries.find</c>.</summary>
public static class EntrySorts
{
    public const string CreatedAt = "createdAt";
    public const string UpdatedAt = "updatedAt";
    public const string Title = "title";

    public static readonly IReadOnlyList<string> All = [CreatedAt, UpdatedAt, Title];
}

/// <summary>A position in <c>entries.find</c>: the last row's sort key (a time, or the title as sorted) and id.</summary>
public sealed record EntryFindPosition(DateTimeOffset? At, string? Title, Guid Id);

/// <summary>
/// A row of <c>entries.find</c>: the entry, its sort keys, its last edit (the newest of its drafts in the layer and its
/// parts' published versions; its creation when it has neither), and the earliest time a scheduled changeset that
/// changes it publishes.
/// </summary>
public sealed record EntryFindRow(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastEditAt, ActorRef LastEditBy, string? TitleKey, DateTimeOffset? ScheduledAt);

/// <summary>
/// What else <c>changesets.list</c> narrows by: the owner's id, an author's id (anyone who wrote to it), and an actor
/// who must not be among its authors.
/// </summary>
public sealed record ChangesetListFilter(string? OwnerId = null, string? AuthorId = null, ActorRef? NotAuthor = null)
{
    /// <summary>Only changesets that touch an entry of this site (a draft, a recorded change or a version of one).</summary>
    public string? Site { get; init; }

    /// <summary>Only changesets an author wrote to through this client (with <see cref="AuthorId"/>, the same author).</summary>
    public string? AuthorClient { get; init; }

    /// <summary>Soonest publish time first (only changesets that have one), instead of most recently updated first; the position is then the publish time's.</summary>
    public bool ByPublishAt { get; init; }

    /// <summary>Only changesets this actor sees; null for every one.</summary>
    public ChangesetAudience? Audience { get; init; }
}

/// <summary>
/// Who asks for changesets, when they don't see every one (docs/spec/09-security.md#changesets-and-sites): the sites they
/// read, with <see cref="Shared"/> for entries of no site, and their identity (an owner or author sees theirs). A store
/// answers with the changesets that have no entries, an entry in one of the sites, or that this actor owns or wrote to.
/// </summary>
public sealed record ChangesetAudience(IReadOnlyList<string> Sites, ActorKind Kind, string Id)
{
    /// <summary>How <see cref="Sites"/> and a changeset's recorded sites name the entries of no site.</summary>
    public const string Shared = "";
}

/// <summary>
/// One step of a changeset's review: <c>requested</c>, <c>approved</c> (a person's, bound to <see cref="ContentHash"/>,
/// with how they stepped up in <see cref="Method"/>), <c>rejected</c> (with a comment) or <c>dropped</c> (an edit changed
/// the content an approval was bound to). <see cref="Actor"/> is the whole actor: an approval's approver is checked again
/// when a publish counts it.
/// </summary>
public sealed record ChangesetReviewRow(Guid Id, Guid ChangesetId, string Kind, string ContentHash, Actor Actor, string? Method, string? Comment, DateTimeOffset At)
{
    /// <summary>When an approval was voided (the token it was given with was revoked): it never counts again.</summary>
    public DateTimeOffset? VoidedAt { get; init; }

    /// <summary>
    /// What an approval or a rejection was made of (<see cref="Operations.Changesets.ReviewSeen"/>), null when what the reviewer saw isn't
    /// known. Only <see cref="IContentStore.GetLastSeenReviewAsync"/> reads it.
    /// </summary>
    public System.Text.Json.Nodes.JsonArray? Seen { get; init; }
}

/// <summary>Someone who wrote to a changeset (an agent's writes count for its user, whose id it acts with).</summary>
public sealed record ChangesetAuthorRow(Guid ChangesetId, ActorKind Kind, string Id, bool Agent, DateTimeOffset FirstAt)
{
    /// <summary>The client the write came through (recorded among the author's clients); null for none.</summary>
    public string? Client { get; init; }
}

/// <summary>A person's approval of a schema plan, by the plan's hash (from the applied manifest to the code's).</summary>
/// <summary>
/// A trusted GraphQL document (docs/spec/06-api.md#graphql): its text, content-addressed by <see cref="Id"/> (the lowercase hex
/// SHA-256 of its UTF-8 text), the operations it defines, who registered it, and the read schema it was registered against.
/// Whether it is valid against the schema served now is checked when it runs or is listed, not stored.
/// </summary>
public sealed record GraphQLDocumentRow(string Id, string Document, IReadOnlyList<string> Operations, DateTimeOffset RegisteredAt, ActorRef RegisteredBy,
    string SchemaHash);

public sealed record SchemaApprovalRow(string PlanHash, string? FromHash, string ToHash, Actor Approver, string Method, DateTimeOffset ApprovedAt);

/// <summary>A batch of sites.tree's sibling ranges, and whether none of them was cut at the limit.</summary>
public sealed record TreeChildPage(IReadOnlyList<TreeChildRow> Rows, bool Complete);

/// <summary>
/// A page in sites.tree's sibling order: <see cref="Group"/> 0 a placed page (or one a changeset places) at its sort key,
/// 3 a page without a placement at its draft key (ordered with group 0 by key, after a placed page with the same key, as
/// publishing would move it on), 1 a page a changeset created without a key (by its order key), 2 a page without a
/// placement or a draft key (by id).
/// </summary>
public sealed record TreeChildRow(int Group, string Key, Guid EntryId) : IComparable<TreeChildRow>
{
    private static int Rank(int group) => group == 3 ? 0 : group;

    public int CompareTo(TreeChildRow? other) => other is null ? 1
        : Rank(Group) != Rank(other.Group) ? Rank(Group).CompareTo(Rank(other.Group))
        : string.CompareOrdinal(Key, other.Key) is var byKey and not 0 ? byKey
        : Group != other.Group ? Group.CompareTo(other.Group)
        // Postgres orders uuids by their bytes (RFC order), which Guid.CompareTo doesn't: compare the hex.
        : string.CompareOrdinal(EntryId.ToString("N"), other.EntryId.ToString("N"));
}

/// <summary>entries.search as storage runs it: the text in the layer (the nil UUID: the shared drafts), in these locales, sites and types.</summary>
public sealed record EntrySearchQuery(string Text, Guid Layer, IReadOnlyList<string> Locales, int Limit)
{
    public IReadOnlyList<string>? Types { get; init; }

    public string? SiteId { get; init; }

    /// <summary>The sites the reader may read (a grant's site limit); entries of no site are read too. Null for every site.</summary>
    public IReadOnlyList<string>? ReadableSites { get; init; }

    /// <summary>The last row of the previous page: whether its title matched, its rank (as text, exactly) and entry id.</summary>
    public (bool InTitle, string Rank, Guid Id)? After { get; init; }

    public required Query.SearchRules Fields { get; init; }
}

/// <summary>A match: the entry, the document it matched best (site, locale, drafted in the layer or published), whether that document's title alone matches the search (those come first), its rank as text, and a marked snippet.</summary>
public sealed record EntrySearchRow(Guid EntryId, string? SiteId, string Locale, bool Drafted, bool InTitle, string Rank, string Snippet);

/// <summary>An event in the log, with its position.</summary>
public sealed record EntryEventRow(long Position, Guid Id, string Type, Guid? ChangesetId, ActorRef Actor, System.Text.Json.Nodes.JsonObject Payload, DateTimeOffset At);

/// <summary>What <c>events.list</c> asks the event log for: each filter is left out when null.</summary>
public sealed record EventListFilter
{
    /// <summary>One exact event type.</summary>
    public string? Type { get; init; }

    /// <summary>The prefix of a <c>prefix.*</c> type filter, up to and including its dot (<c>entry.</c>).</summary>
    public string? TypePrefix { get; init; }

    /// <summary>One actor's id, already resolved from <c>me</c>.</summary>
    public string? ActorId { get; init; }

    public string? Client { get; init; }

    public Guid? Entry { get; init; }

    public Guid? Changeset { get; init; }

    /// <summary>Only events at this time or later.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>
    /// What a reader limited to some sites may see (docs/spec/09-security.md#audit): events of changesets they see and of
    /// entries of sites they read (or of no site). Null for a reader who sees every site.
    /// </summary>
    public ChangesetAudience? Audience { get; init; }
}

/// <summary>An event in the log for <c>events.list</c>, with its position, retention and the entry it names.</summary>
public sealed record EventListRow(long Position, Guid Id, string Type, Aronia.Events.EventRetention Retention, Guid? EntryId, Guid? ChangesetId, ActorRef Actor,
    System.Text.Json.Nodes.JsonObject Payload, DateTimeOffset At);

/// <summary>A structural change in a changeset: create, move, unpublish, delete or restore. <see cref="Locale"/> is null for the whole entry.</summary>
public sealed record ChangeRow(Guid ChangesetId, Guid EntryId, string? Locale, string Kind, JsonObject Payload, DateTimeOffset CreatedAt, ActorRef CreatedBy);

/// <summary>A draft document: the published document's shape for one layer, or a tombstone.</summary>
public sealed record DraftDocumentRow(
    Guid LayerId,
    string? SiteId,
    Guid EntryId,
    string Locale,
    bool Tombstone,
    string Type,
    string DocumentJson,
    IReadOnlyList<Guid> RefIds,
    IReadOnlyList<string> CacheTags,
    string SchemaHash,
    DateTimeOffset? PublishedAt)
{
    /// <summary>The visibility the layer gives the document: its own as the layer has it, with its type's minimum and its parent's effective visibility.</summary>
    public string Visibility { get; init; } = Content.VisibilityRule.PublicName;

    /// <summary>The document's <c>sort_keys</c> JSON: its title key and one key per sortable text field, or null for a tombstone.</summary>
    public string? SortKeysJson { get; init; }
}

/// <summary>
/// A route in one layer: an entry's draft route (a full path), a route a drafted tree page derives for a descendant it
/// moves (<see cref="DerivedFrom"/>), or the layer's own mount path (kind <c>mount</c>, keyed by <see cref="AnchorKey"/>).
/// </summary>
public sealed record DraftRouteRow(Guid LayerId, string SiteId, string Locale, string Path, Guid EntryId, string Kind, DateTimeOffset CreatedAt)
{
    public string? AnchorKey { get; init; }

    public Guid? AnchorEntryId { get; init; }

    public Guid? DerivedFrom { get; init; }
}

/// <summary>The drafts one layer's view of an entry reads: the shared ones, and those of <paramref name="Changeset"/> when it is a changeset's.</summary>
public readonly record struct DraftsOf(Guid? Changeset);

/// <summary>
/// Everything an entry's view is built from (<see cref="IContentStore.GetEntryInputsAsync"/>): the entry, its parts, its
/// drafts, the versions its parts publish, the last published version of each unpublished part, its placement, and the
/// open changesets' changes of it.
/// </summary>
public sealed record EntryInputs(EntryRow Entry, IReadOnlyList<PartRow> Parts, IReadOnlyList<DraftRow> Drafts, IReadOnlyList<VersionRow> Versions,
    IReadOnlyList<VersionRow> LastVersions, PlacementRow? Placement, IReadOnlyList<ChangeRow> Changes)
{
    /// <summary>The page's drafted place in the shared draft, while it has no placement.</summary>
    public DraftPlaceRow? Place { get; init; }
}

/// <summary>
/// What the publishing pipeline reads about the entries it writes, for all of them at once before its first write
/// (<see cref="IContentStore.GetPublishInputsAsync"/>): each entry's revision, drafts in every layer, document stubs,
/// routes (canonical and fallback), and the published references to it with each referrer's site; per part, the last
/// version number, the publishing layer's latest checkpoint and the number of the layer's last publish; the placements
/// of the entries, of their parents and of every page above those; and the sort keys of the siblings outside the publish that placing its tree pages
/// asks about (<see cref="Aronia.Content.SiblingProbe"/>). Parts are keyed <c>(entry, locale)</c> with <c>""</c> for the invariant part.
/// </summary>
public sealed record PublishInputs(
    IReadOnlyDictionary<Guid, long> Revisions,
    ILookup<Guid, DraftRow> Drafts,
    ILookup<Guid, DocumentStub> Stubs,
    ILookup<Guid, RouteRow> Routes,
    ILookup<Guid, ReferenceRow> Referrers,
    IReadOnlyDictionary<(Guid Entry, string Locale), int> LastNumbers,
    IReadOnlyDictionary<(Guid Entry, string Locale), VersionRow> Checkpoints,
    IReadOnlyDictionary<(Guid Entry, string Locale), int> LayerPublishNumbers,
    IReadOnlyDictionary<Guid, PlacementRow> Placements,
    Aronia.Content.ISiblingKeys Siblings,
    IReadOnlyDictionary<Guid, string?> ReferrerSites);

/// <summary>
/// An edit lease (<c>draft_leases</c>, docs/spec/13-admin.md#field-claims): who holds a part, or one of its fields, in a
/// layer and until when. <see cref="Locale"/> is the variant's (<c>""</c> for a type without variants, whose only part is
/// the invariant one); a whole-part lease covers the entry's invariant part in its layer too. <see cref="ChangesetId"/> is
/// null for the shared draft. <see cref="Field"/> is a top-level field key, or <c>""</c> for the whole part.
/// The holder is <see cref="Actor"/> and, for an agent (<see cref="Agent"/>), its client.
/// </summary>
public sealed record LeaseRow(
    Guid EntryId,
    string Locale,
    Guid? ChangesetId,
    string Field,
    Operations.ActorRef Actor,
    bool Agent,
    Guid? Session,
    IReadOnlyList<LeaseHolder>? TakenOverFrom,
    DateTimeOffset AcquiredAt,
    DateTimeOffset RenewedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// A lease's holder as a takeover keeps it (<see cref="LeaseRow.TakenOverFrom"/>): the actor, whether it held the lease
/// as an agent, and the locale and field of the lease it held (<c>""</c> for the invariant part and the whole part).
/// </summary>
public sealed record LeaseHolder(Operations.ActorRef Actor, bool Agent, string Locale = "", string Field = "");

/// <summary>
/// Someone at an entry: a person with it open in an editing form (<c>holder</c> names one tab or one session of theirs),
/// or an agent that wrote to it recently. Expires; not an event. <see cref="Locale"/> is the variant's, <c>""</c> for the
/// invariant part; <see cref="ChangesetId"/> is null for the shared draft.
/// </summary>
public sealed record PresenceRow(
    Guid EntryId,
    string Locale,
    Guid? ChangesetId,
    string Holder,
    Operations.ActorRef Actor,
    bool Agent,
    DateTimeOffset Since,
    DateTimeOffset ExpiresAt);

/// <summary>
/// What the live follower compares between passes to notice a claim or a presence that came or went without an event:
/// a live lease (with its field, or null for a whole-part lease) or a live presence.
/// </summary>
public sealed record LiveHold(Guid EntryId, string Locale, Guid? ChangesetId, string? Field, bool Presence, string Holder);

/// <summary>
/// What a site holds, read before it is removed (<see cref="IContentStore.GetSiteFootprintAsync"/>): what would go, and
/// what stops it. Lists hold the first few ids; the counts are whole.
/// </summary>
public sealed record SiteFootprint
{
    /// <summary>Its entries, of any lifecycle (the first few), and how many.</summary>
    public IReadOnlyList<Guid> Entries { get; init; } = [];

    public int EntryCount { get; init; }

    /// <summary>Its entries live in some locale: the removal waits until they are unpublished.</summary>
    public IReadOnlyList<Guid> Live { get; init; } = [];

    public int LiveCount { get; init; }

    /// <summary>Active entries outside the site whose drafts or published versions refer to its entries.</summary>
    public IReadOnlyList<Guid> ReferencedFrom { get; init; } = [];

    public int ReferencedFromCount { get; init; }

    /// <summary>Shared entries with a variant in a locale only this site has (removing a locale isn't supported yet).</summary>
    public IReadOnlyList<Guid> SharedVariants { get; init; } = [];

    public int SharedVariantCount { get; init; }

    /// <summary>Changesets scheduled (or publishing) that hold its entries: the removal waits until they are unscheduled.</summary>
    public IReadOnlyList<Guid> ScheduledChangesets { get; init; } = [];

    /// <summary>Changesets still under way (open, in review, approved, failed) that hold drafts or changes of its entries: they lose them.</summary>
    public IReadOnlyList<Guid> Changesets { get; init; } = [];

    public int Drafts { get; init; }

    public int Versions { get; init; }

    /// <summary>Its routes other than redirects (canonical, fallback, mounts and anchors).</summary>
    public int Routes { get; init; }

    /// <summary>Its redirects, by hand and from history.</summary>
    public int Redirects { get; init; }

    /// <summary>Tokens bound to it that aren't revoked (read and preview tokens).</summary>
    public int Tokens { get; init; }

    /// <summary>Stored grants limited to it (or to a subtree of one of its pages).</summary>
    public int Grants { get; init; }
}

/// <summary>An entry's publication event (M24-B): its position in the log, type, changeset, payload and time.</summary>
public sealed record PublicationEventRow(Guid EntryId, long Position, string Type, Guid? ChangesetId, JsonObject Payload, DateTimeOffset At);

/// <summary>
/// A stored version overlay (M24-B, ADR 0037): a published changeset's entries at the versions of one side, for one site and the
/// schema hash its documents were projected with, under the layer id derived from those four; when it was built and when a
/// preview token was last made for it.
/// </summary>
public sealed record VersionOverlayRow(Guid LayerId, Guid ChangesetId, string Side, string SiteId, string SchemaHash, DateTimeOffset BuiltAt, DateTimeOffset LastUsedAt);

/// <summary>A version overlay's document, and for a tree page the sort key of its place.</summary>
public sealed record StoredOverlayDocument(Query.OverlayDocument Document, string? SortKey);

/// <summary>
/// A comment on an entry (docs/spec/15-comments.md), without its replies. Open until <see cref="ResolvedAt"/> is set.
/// <see cref="FixedIn"/> is the changeset it is fixed in, and the three after it who said so and when.
/// </summary>
public sealed record CommentRow(
    Guid Id,
    Guid EntryId,
    string? SiteId,
    string? Locale,
    string? Path,
    string? Quote,
    string? Before,
    string? After,
    string Body,
    Operations.ActorRef Author,
    bool Agent,
    DateTimeOffset CreatedAt,
    Guid? FixedIn = null,
    Operations.ActorRef? FixedBy = null,
    bool FixedAgent = false,
    DateTimeOffset? FixedAt = null,
    Operations.ActorRef? ResolvedBy = null,
    DateTimeOffset? ResolvedAt = null)
{
    /// <summary>In how many places the field's text had the quote when the comment was written: 0, 1, or 2 for more. Null without a quote or a text.</summary>
    public int? Quoted { get; init; }
}

public sealed record CommentReplyRow(Guid Id, Guid CommentId, string Body, Operations.ActorRef Author, bool Agent, DateTimeOffset CreatedAt);

/// <summary>A comment that a changeset's publish or abandoning changed, with its entry's type and the changeset the entry exists only in.</summary>
public sealed record CommentChange(Guid Id, Guid EntryId, string Type, string? SiteId, string? Locale, string? Path, Guid? CreatedIn);

/// <summary>
/// Which comments: of entries that aren't deleted and exist in <see cref="Layer"/> (null: outside every changeset), and in <see cref="Sites"/>
/// or no site (null: every site). Each other member narrows it when it isn't null.
/// </summary>
public sealed record CommentFilter(Guid? Layer, IReadOnlyCollection<string>? Sites)
{
    /// <summary>Of this site's entries and shared ones.</summary>
    public string? Site { get; init; }

    public IReadOnlyCollection<Guid>? Entries { get; init; }

    public IReadOnlyCollection<Guid>? Ids { get; init; }

    public bool? Resolved { get; init; }

    public Guid? FixedIn { get; init; }
}

/// <summary>A comment's place in a list: by entry, then oldest first.</summary>
public sealed record CommentPosition(Guid EntryId, DateTimeOffset CreatedAt, Guid Id);
