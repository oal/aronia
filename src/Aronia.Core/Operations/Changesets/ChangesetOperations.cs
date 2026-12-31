using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Problems;

namespace Aronia.Operations.Changesets;

[McpTool("create_changeset", Title = "Create a changeset", Description = "Create a named changeset for related work; then pass its id as changeset to the write tools.")]
[Operation("changesets.create", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Create a named changeset: forked drafts and structural changes that are validated as a whole and published atomically, now or at a scheduled time.")]
[HttpEndpoint("POST", "changesets", SuccessStatus = 201)]
[OperationExample("A changeset for related work", """{ "title": "Spring campaign", "description": "Landing page and articles" }""")]
[OperationReasons(UsageReason.BadInput, ConflictReason.EntryExists)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateChangeset : IOperation<ChangesetView>, IValidatableOperation
{
    public const int MaxTitle = 500;

    public const int MaxDescription = 10_000;

    [MaxLength(MaxTitle)]
    public required string Title { get; init; }

    [MaxLength(MaxDescription)]
    public string? Description { get; init; }

    /// <summary><c>named</c> (the default) or <c>migration</c>. Agents' per-client changesets are created on their first write.</summary>
    public string? Kind { get; init; }

    /// <summary>An id to create the changeset with (UUIDv7 recommended); generated when absent.</summary>
    public Guid? Id { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (string.IsNullOrWhiteSpace(Title))
        {
            yield return new ProblemError("/title", "badInput", "'title' can't be empty");
        }
        if (Kind is not (null or ChangesetKinds.Named or ChangesetKinds.Migration))
        {
            yield return new ProblemError("/kind", "badInput", "'kind' must be \"named\" or \"migration\"");
        }
    }
}

[McpTool("get_changeset", Assistant = true, Title = "Get a changeset", Description = "Read a changeset: its state, entries and structural changes. With diff true, also what publishing it would change, per field and component, a page of entries at a time (pass the diff's next as diffCursor for the next page).")]
[Operation("changesets.get", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read a changeset: its state, row version, content hash, and every entry it changes (drafted parts with their changed fields and conflicts, and structural changes).")]
[HttpEndpoint("GET", "changesets/{changeset}")]
[OperationExample("A changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Changeset)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetChangeset : IOperation<ChangesetView>
{
    public required Guid Changeset { get; init; }
}

[McpTool("list_changesets", Title = "List changesets", Description = "List changesets: yours and your colleagues', most recently updated first. finished false lists only those still under way (open, in review, scheduled, …), true only published and abandoned ones; state picks one state.")]
[Operation("changesets.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List changesets, most recently updated first (or, with sort=publishAt, those with a publish time, soonest first), optionally by state (open, in_review, approved, scheduled, published, failed, abandoned, …), finished or not (finished=false: those still under way, not published or abandoned), kind, owner or author (and the client an author wrote through), the site whose entries they touch, or those awaiting your review. Each item names the sites its entries belong to.")]
[HttpEndpoint("GET", "changesets")]
[OperationExample("Open changesets", """{ "state": "open", "limit": 20 }""")]
[OperationExample("Still under way (not published or abandoned)", """{ "finished": false }""")]
[OperationExample("Mine, open", """{ "state": "open", "owner": "me" }""")]
[OperationExample("Waiting for my review", """{ "awaitingMyReview": true }""")]
[OperationExample("Mine, written by the admin assistant", """{ "author": "me", "authorClient": "aronia-assistant", "finished": false }""")]
[OperationExample("Under way in one site", """{ "site": "main", "finished": false }""")]
[OperationExample("Scheduled, soonest first", """{ "state": "scheduled", "sort": "publishAt", "limit": 5 }""")]
[OperationExample("The next page", """{ "state": "open", "limit": 20, "after": "639012345678901234_0195f3b01a2b7c3d8e4f5a6b7c8d9e01" }""")]
[OperationReasons(UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListChangesets : IOperation<ChangesetList>, IValidatableOperation
{
    public string? State { get; init; }

    /// <summary>
    /// <c>false</c>: only changesets still under way (open, in review, approved, scheduled, publishing or failed);
    /// <c>true</c>: only finished ones (published or abandoned). Not with <c>state</c>.
    /// </summary>
    public bool? Finished { get; init; }

    public string? Kind { get; init; }

    /// <summary>Only changesets this actor owns: <c>me</c>, or an actor's id (a user's id, a service client's).</summary>
    public string? Owner { get; init; }

    /// <summary>Only changesets this actor wrote to (directly or through an agent): <c>me</c>, or an actor's id.</summary>
    public string? Author { get; init; }

    /// <summary>
    /// Only changesets written to through this client (<c>aronia-assistant</c>: the admin assistant's), by the
    /// <c>author</c> when one is named, else by anyone. Writes recorded before M22-B have no client.
    /// </summary>
    public string? AuthorClient { get; init; }

    /// <summary>
    /// Only changesets waiting for you to review them: in review, not written to by you, and you may approve (a person
    /// holding <c>changesets.approve</c>, by the same rules the approve gate uses). Empty for anyone who can't approve.
    /// One call looks at no more than 200 changesets, so a page may hold fewer than <c>limit</c>, or none, and still have a <c>next</c>.
    /// </summary>
    public bool? AwaitingMyReview { get; init; }

    /// <summary>
    /// <c>-updatedAt</c> (the default: most recently updated first) or <c>publishAt</c>: only changesets with a publish
    /// time (scheduled, or failed when it came), soonest first.
    /// </summary>
    public string? Sort { get; init; }

    /// <summary>At most this many (default 50, at most 200).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    /// <summary>The next page: the <c>next</c> of the page before (changesets updated since may move ahead of it).</summary>
    public string? After { get; init; }

    /// <summary>
    /// Only changesets that touch an entry of this site: a draft, a recorded change or (once published) a version of one.
    /// Shared entries belong to no site, so a changeset of shared entries alone matches none.
    /// </summary>
    public string? Site { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Site is not null && string.IsNullOrWhiteSpace(Site))
        {
            yield return new ProblemError("/site", "badInput", "'site' must be a site's id");
        }
        if (State is not null && !ChangesetStates.All.Contains(State))
        {
            yield return new ProblemError("/state", "badInput", $"'state' must be one of {string.Join(", ", ChangesetStates.All)}");
        }
        if (AwaitingMyReview == true && State is not (null or ChangesetStates.InReview))
        {
            yield return new ProblemError("/state", "badInput", "'awaitingMyReview' lists changesets in review; leave out 'state' (or pass in_review)");
        }
        if (Finished is not null && State is not null)
        {
            yield return new ProblemError("/finished", "badInput", "pass 'state' or 'finished', not both");
        }
        if (Finished == true && AwaitingMyReview == true)
        {
            yield return new ProblemError("/finished", "badInput", "'awaitingMyReview' lists changesets in review, which aren't finished; leave out 'finished' (or pass false)");
        }
        if (Kind is not null && !ChangesetKinds.All.Contains(Kind))
        {
            yield return new ProblemError("/kind", "badInput", $"'kind' must be one of {string.Join(", ", ChangesetKinds.All)}");
        }
        foreach (var (name, value) in new[] { ("owner", Owner), ("author", Author) })
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                yield return new ProblemError("/" + name, "badInput", $"'{name}' must be \"me\" or an actor's id");
            }
        }
        if (AuthorClient is not null && string.IsNullOrWhiteSpace(AuthorClient))
        {
            yield return new ProblemError("/authorClient", "badInput", "'authorClient' must be a client's name");
        }
        if (Limit is < 1 or > 200)
        {
            yield return new ProblemError("/limit", "badInput", "'limit' must be between 1 and 200");
        }
        if (Sort is not (null or "-updatedAt" or "publishAt"))
        {
            yield return new ProblemError("/sort", "badInput", "'sort' must be -updatedAt or publishAt");
        }
        if (After is not null && ListPosition.Parse(After) is null)
        {
            yield return new ProblemError("/after", "badInput", "'after' must be the 'next' of a page before");
        }
    }
}

/// <summary>A position in changesets.list (most recently updated first): the last row's update time and id.</summary>
internal static class ListPosition
{
    public static string Format(DateTimeOffset updatedAt, Guid id) =>
        updatedAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "_" + id.ToString("N");

    public static (DateTimeOffset UpdatedAt, Guid Id)? Parse(string value)
    {
        var parts = value.Split('_');
        return parts.Length == 2 && long.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ticks) &&
            ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks && Guid.TryParseExact(parts[1], "N", out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : null;
    }
}

[Operation("changesets.update", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Change a changeset's title or description. With version, refused when the changeset changed since.")]
[HttpEndpoint("PATCH", "changesets/{changeset}")]
[OperationExample("Rename a changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "title": "Spring campaign (final)", "version": 3 }""")]
[OperationReasons(NotFoundReason.Changeset, ConflictReason.RevisionMismatch, ConflictReason.ChangesetNotOpen, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateChangeset : IOperation<ChangesetView>, IValidatableOperation
{
    public required Guid Changeset { get; init; }

    [MaxLength(CreateChangeset.MaxTitle)]
    public string? Title { get; init; }

    [MaxLength(CreateChangeset.MaxDescription)]
    public string? Description { get; init; }

    /// <summary>The row version the caller last saw.</summary>
    public long? Version { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Title is not null && string.IsNullOrWhiteSpace(Title))
        {
            yield return new ProblemError("/title", "badInput", "'title' can't be empty");
        }
    }
}

[Operation("changesets.addEntry", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Fork an entry's parts into a changeset, from the published version (the default) or from the shared draft. With discardShared, the shared draft is moved into the changeset; move does that and keeps a checkpoint of the shared draft first, in one transaction. For an entry with a matched list and languages, a language entering a changeset is reconciled with the languages already there: from the shared draft it brings every language with a shared draft, whatever parts named, and from the published version it brings nobody but receives their matched-list changes; the result's warnings name the languages that came along.")]
[HttpEndpoint("POST", "changesets/{changeset}/entries")]
[OperationExample("Fork an entry from published into a changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "from": "published" }""")]
[OperationExample("Move the shared draft into a changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "move": true }""")]
[OperationReasons(NotFoundReason.Changeset, NotFoundReason.Entry, ConflictReason.ChangesetNotOpen, ConflictReason.RevisionMismatch, UsageReason.BadInput, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AddChangesetEntry : IOperation<ChangesetView>, IValidatableOperation
{
    public required Guid Changeset { get; init; }

    public required EntryRef Entry { get; init; }

    /// <summary>
    /// The parts to fork: <c>invariant</c> and locale codes. Null forks the invariant part and every variant the entry
    /// has. For an entry with a matched list and languages, every language with a shared draft comes along when one
    /// language's shared draft enters, whatever this names; a language entering from the published version is
    /// reconciled with the languages already there without bringing any.
    /// </summary>
    public IReadOnlyList<string>? Parts { get; init; }

    /// <summary><c>published</c> or <c>shared</c>. Defaults to the published version, or the shared draft for a part never published.</summary>
    public string? From { get; init; }

    /// <summary>Discard the shared draft after forking from it, so the work moves into the changeset.</summary>
    public bool? DiscardShared { get; init; }

    /// <summary>
    /// Move the shared draft into the changeset: fork from it, keep a checkpoint of it (reason <c>discard</c>), and discard
    /// it, in one transaction. Implies <c>from: "shared"</c> and <c>discardShared</c>.
    /// </summary>
    public bool? Move { get; init; }

    /// <summary>
    /// With <c>from: "shared"</c> or <c>move</c>: the newest <c>revision</c> of the shared draft's parts as the caller last read them
    /// (<c>drafts.list</c>, those without a changeset). When the shared draft was written or taken away since, nothing is forked and
    /// the call is refused (<c>revisionMismatch</c>).
    /// </summary>
    public long? BaseRevision { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (BaseRevision is not null && Move != true && From != Forking.FromShared)
        {
            yield return new ProblemError("/baseRevision", "badInput", "'baseRevision' is the shared draft's, so it needs move, or from: \"shared\"");
        }
        if (Move == true && (From is Forking.FromPublished || DiscardShared == false))
        {
            yield return new ProblemError("/move", "badInput", "'move' forks from the shared draft and discards it: leave out 'from' and 'discardShared'");
        }
        if (From is not (null or Forking.FromPublished or Forking.FromShared))
        {
            yield return new ProblemError("/from", "badInput", "'from' must be \"published\" or \"shared\"");
        }
        if (DiscardShared == true && From != Forking.FromShared)
        {
            yield return new ProblemError("/discardShared", "badInput", "'discardShared' needs from: \"shared\"");
        }
    }
}

[Operation("changesets.removeEntry", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Remove an entry's drafts (some parts, or all with its structural changes) from a changeset. With move, they are moved into the shared draft and nothing is lost; without it they are thrown away, and an entry created in the changeset is removed entirely, which is refused while other drafts in it refer to the entry (referenced) or pages created in the changeset or moved there by environment sync are drafted under it (draftedChildren).")]
[HttpEndpoint("POST", "changesets/{changeset}/entries/{entry}/remove")]
[OperationExample("Move an entry's work back into the shared draft", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "move": true }""")]
[OperationExample("Throw away what a changeset has of an entry", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Changeset, NotFoundReason.Entry, ConflictReason.ChangesetNotOpen, ConflictReason.RevisionMismatch, ConflictReason.FieldConflict, UsageReason.BadInput, RefusedReason.DraftLeased, RefusedReason.MissingPermission,
    NeedsConfirmationReason.ConfirmTokenRequired, ValidationReason.Referenced, ValidationReason.DraftedChildren, ValidationReason.CreatedInChangeset, ValidationReason.VisibilityLeftOut, ValidationReason.EntryDeleted)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RemoveChangesetEntry : IOperation<ChangesetView>, IValidatableOperation
{
    public required Guid Changeset { get; init; }

    public required EntryRef Entry { get; init; }

    /// <summary>The parts whose drafts to remove (<c>invariant</c>, locale codes). Null removes everything the changeset has for the entry.</summary>
    public IReadOnlyList<string>? Parts { get; init; }

    /// <summary>
    /// Move the drafts into the shared draft, as <c>changesets.addEntry</c>'s <c>move</c> moves a shared draft in, with a checkpoint of each
    /// (reason <c>discard</c>). A field only one of them changed is merged. One that both changed keeps the shared draft's value, with a
    /// conflict marker that holds the changeset's (a <c>fieldConflict</c> warning). An entry created in the changeset is then one in the shared
    /// draft, and an unpublished page's move and visibility go with it. When more people may read it in the
    /// shared draft than in the changeset (<c>widerReaders</c>), it needs <c>content.visibility</c> and the dry run's confirm token. A published entry's move, wider visibility, unpublish or delete would be on the site at once, and only a published entry has an end time, so those are dropped with a
    /// <c>changeLeftOut</c> warning; a narrower visibility is never dropped, and refuses the move (<c>visibilityLeftOut</c>). With <c>parts</c>,
    /// structural changes stay in the changeset.
    /// </summary>
    public bool? Move { get; init; }

    /// <summary>
    /// With <c>move</c>: the newest <c>revision</c> of the changeset's drafts of the entry as the caller last read them (<c>drafts.list</c>).
    /// When they were written since, nothing is moved and the call is refused (<c>revisionMismatch</c>).
    /// </summary>
    public long? BaseRevision { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (BaseRevision is not null && Move != true)
        {
            yield return new ProblemError("/baseRevision", "badInput", "'baseRevision' needs move");
        }
    }
}

[Operation("changesets.diff", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "What publishing the changeset would change, compared with what is published now, a page of entries at a time in entry id order: each part's changes (before and after; a component list per component by key, and its order), conflicts, and structural changes. contentHash is the whole changeset's on every page. After a review, since says which one, and each entry's since what changed in it since the reviewer read it.")]
[HttpEndpoint("GET", "changesets/{changeset}/diff")]
[OperationExample("What publishing would change", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("The next page", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "limit": 200, "cursor": "AQGV87AaK3w9jk9aa3yNngEBlfOiWxx9Lo86S1xtfo-QXCF5DA" }""")]
[OperationReasons(NotFoundReason.Changeset, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DiffChangeset : IOperation<ChangesetDiff>
{
    public required Guid Changeset { get; init; }

    /// <summary>How many entries per page: 1 to 500, default 50.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 500)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? Cursor { get; init; }
}

[McpTool("validate_changeset", Assistant = true, Title = "Validate a changeset", Description = "Validate a changeset as publishing it would, without publishing: the problems that would block it.")]
[Operation("changesets.validate", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Validate the changeset's whole future published state now, as publishing would: field rules, conflicts, publishing order, required references, uniqueness, routes and scheduled changesets.")]
[HttpEndpoint("POST", "changesets/{changeset}/validate")]
[OperationExample("Would it publish?", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Changeset)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ValidateChangeset : IOperation<ChangesetValidation>
{
    public required Guid Changeset { get; init; }
}

[McpTool("publish_changeset", Title = "Publish a changeset", Description = "Publish a changeset: all its changes go live in one transaction. Only when the user asked. It needs the confirmToken from its dry run: the first call returns the dry run and the token (or asks the user directly); call again with confirmToken only after they agree.")]
[Operation("changesets.publish", Effect = Effect.Publish, Scope = Scopes.ContentPublish,
    Summary = "Publish a changeset atomically: validate its whole future published state, then publish every draft and structural change, or nothing. With contentHash, refused when the content changed since.")]
[HttpEndpoint("POST", "changesets/{changeset}/publish")]
[OperationExample("Publish what was reviewed", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "contentHash": "sha256:0f1e2d", "version": 4 }""")]
[OperationReasons(NotFoundReason.Changeset, NotFoundReason.Entry, ConflictReason.RevisionMismatch, ConflictReason.ContentChanged, ConflictReason.ChangesetNotOpen, ConflictReason.FieldConflict, ConflictReason.RouteTaken, ConflictReason.ApprovalStale, ConflictReason.SingletonExists, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.TreeTooDeep, ValidationReason.RequiredMissing, ValidationReason.FieldInvalid, ValidationReason.InvariantNotPublished, ValidationReason.RequiredRefNotLive, ValidationReason.TargetLanguageMissing, ValidationReason.ParentNotLive, ValidationReason.NotUnique, ValidationReason.BreaksScheduled, ValidationReason.NotAllowedChild, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.EntryDeleted, ValidationReason.TreeCycle, ValidationReason.Singleton, ValidationReason.MountNotLive, ValidationReason.MountInUse, ValidationReason.ReferenceRestricted, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, ValidationReason.CheckFailed,
    RefusedReason.MissingPermission, RefusedReason.ApprovalRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PublishChangeset : IOperation<ChangesetPublishResult>
{
    public required Guid Changeset { get; init; }

    public long? Version { get; init; }

    /// <summary>The content hash the caller reviewed (from changesets.get or changesets.diff).</summary>
    public string? ContentHash { get; init; }
}

[Operation("changesets.schedule", Effect = Effect.Publish, Scope = Scopes.ContentPublish,
    Summary = "Schedule a changeset to publish at publishAt. It is validated against the future published state at that time (including earlier scheduled changesets), and refused if it would break a later one.")]
[HttpEndpoint("POST", "changesets/{changeset}/schedule")]
[OperationExample("Publish on Monday morning", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "publishAt": "2027-03-08T07:00:00Z" }""")]
[OperationReasons(NotFoundReason.Changeset, NotFoundReason.Entry, ConflictReason.RevisionMismatch, ConflictReason.ContentChanged, ConflictReason.ChangesetNotOpen, ConflictReason.FieldConflict, ConflictReason.RouteTaken, ConflictReason.ApprovalStale, ConflictReason.SingletonExists, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.TreeTooDeep, ValidationReason.RequiredMissing, ValidationReason.FieldInvalid, ValidationReason.InvariantNotPublished, ValidationReason.RequiredRefNotLive, ValidationReason.TargetLanguageMissing, ValidationReason.ParentNotLive, ValidationReason.NotUnique, ValidationReason.BreaksScheduled, ValidationReason.NotAllowedChild, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.EntryDeleted, ValidationReason.TreeCycle, ValidationReason.Singleton, ValidationReason.MountNotLive, ValidationReason.MountInUse, ValidationReason.ReferenceRestricted, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, ValidationReason.CheckFailed, UsageReason.BadInput,
    RefusedReason.MissingPermission, RefusedReason.ApprovalRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScheduleChangeset : IOperation<ChangesetScheduleResult>
{
    public required Guid Changeset { get; init; }

    public required DateTimeOffset PublishAt { get; init; }

    public long? Version { get; init; }

    public string? ContentHash { get; init; }
}

[McpTool("update_scheduled_changeset", Title = "Update what is scheduled",
    Description = "Take the shared drafts of a scheduled changeset's entries in again (all entries, or the named ones) where they differ from the changeset's, and schedule it for the same time in one transaction, validated as scheduling would. By default only the parts the changeset already has are taken in; locales names the parts to take, including new ones. Shared changed fields win. Where approval is required, the changeset goes to in_review with the same time as its wish instead of being scheduled. Confirmed first when scheduling is.")]
[Operation("changesets.updateScheduled", Effect = Effect.Publish, Scope = Scopes.ContentPublish, Permissions = [Access.Permissions.ContentWrite],
    Summary = "Take the shared drafts of a scheduled changeset's entries in again where they differ (no write time is compared) and schedule it for the same time, in one transaction. Shared changed fields win over the changeset's, also fields the running model doesn't have; other fields of the changeset stay. By default only the parts the changeset already has are taken in; locales names the parts to take, including new ones and invariant. For an entry with a matched list and languages, taking in one language's shared draft takes in every language's shared draft together, whatever locales named; the result's warnings name the languages that came along. Existing conflict markers still refuse. Validated as scheduling would be, with the new content in the timeline for later scheduled changesets. The result names, per entry and part, the fields taken in and those that replaced a changed value of the changeset's. Where approval is required, the content is taken in, a review is requested and the changeset moves to in_review with its time kept as wantedPublishAt.")]
[HttpEndpoint("POST", "changesets/{changeset}/update-scheduled")]
[OperationExample("Update what is scheduled from the shared drafts", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("Update one entry of the changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "entries": ["0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"] }""")]
[OperationExample("Update the nb language of one entry too", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "entries": ["0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"], "locales": ["en", "nb"] }""")]
[OperationReasons(NotFoundReason.Changeset, NotFoundReason.Entry, ConflictReason.ChangesetNotOpen, ConflictReason.FieldConflict, ConflictReason.RouteTaken, ConflictReason.ApprovalStale,
    ConflictReason.SingletonExists, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.TreeTooDeep, ValidationReason.RequiredMissing, ValidationReason.FieldInvalid,
    ValidationReason.InvariantNotPublished, ValidationReason.RequiredRefNotLive, ValidationReason.ParentNotLive, ValidationReason.NotUnique, ValidationReason.BreaksScheduled,
    ValidationReason.NotAllowedChild, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.EntryDeleted, ValidationReason.TreeCycle, ValidationReason.Singleton,
    ValidationReason.MountNotLive, ValidationReason.MountInUse, ValidationReason.ReferenceRestricted, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, UsageReason.BadInput,
    RefusedReason.MissingPermission, RefusedReason.ApprovalRequired, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateScheduledChangeset : IOperation<ChangesetUpdateScheduledResult>
{
    public required Guid Changeset { get; init; }

    /// <summary>The entries whose shared drafts to take in. Null takes in the shared drafts of every entry the changeset has.</summary>
    public IReadOnlyList<Guid>? Entries { get; init; }

    /// <summary>The parts to take in: a locale, or <c>invariant</c> for the language-independent part. Null takes in only the parts the changeset already has a draft for. For an entry with a matched list and languages, taking in one language's shared draft takes in every language with a shared draft, whatever this names.</summary>
    public IReadOnlyList<string>? Locales { get; init; }
}

/// <summary>What <c>changesets.updateScheduled</c> did: the changeset, the time it is (or asks to be) scheduled for, and whether it was updated or waits for approval.</summary>
public sealed record ChangesetUpdateScheduledResult : Entries.IWarningResult
{
    object Entries.IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };

    public required ChangesetView Changeset { get; init; }

    /// <summary>The time it is scheduled for, or the time it asks to be scheduled for when approval is required first.</summary>
    public required DateTimeOffset PublishAt { get; init; }

    /// <summary>False when no selected shared draft differs from what is scheduled: nothing changed.</summary>
    public required bool Updated { get; init; }

    /// <summary>True when the new content needs a person's approval: the changeset is in review, not scheduled, and asks for <see cref="PublishAt"/>.</summary>
    public bool ApprovalRequired { get; init; }

    /// <summary>For each entry and part taken in: the fields taken in and which of them replaced a changed value of the changeset's.</summary>
    public IReadOnlyList<ChangesetUpdateScheduledTaken> Taken { get; init; } = [];

    /// <summary><c>nothingToTake</c> when no shared draft differs, <c>localeLeftOut</c> or <c>takenDownLeftOut</c> for parts left out, <c>approvalRequired</c> when a review was requested; the schedule result's warnings otherwise.</summary>
    public IReadOnlyList<WriteWarning> Warnings { get; init; } = [];
}

/// <summary>One entry part taken in by <c>changesets.updateScheduled</c>: its taken fields and which replaced a changed value of the changeset's.</summary>
public sealed record ChangesetUpdateScheduledTaken(Guid Entry, string? Locale, IReadOnlyList<string> Fields, IReadOnlyList<string> Replaced);

[Operation("changesets.unschedule", Effect = Effect.Publish, Scope = Scopes.ContentPublish,
    Summary = "Take a scheduled (or failed) changeset back to open, so it can be edited. Refused if a later scheduled changeset relies on it.")]
[HttpEndpoint("POST", "changesets/{changeset}/unschedule")]
[OperationExample("Reopen a scheduled changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Changeset, ConflictReason.RevisionMismatch, ConflictReason.ChangesetNotOpen)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UnscheduleChangeset : IOperation<ChangesetView>
{
    public required Guid Changeset { get; init; }

    public long? Version { get; init; }
}

[Operation("changesets.abandon", Effect = Effect.Write, Scope = Scopes.ContentWrite, Destructive = true,
    Summary = "Abandon a changeset: its drafts are discarded and entries created in it removed, which can't be undone. Nothing published changes. A scheduled changeset must be unscheduled first. Confirmed with the token from a dry run.")]
[HttpEndpoint("POST", "changesets/{changeset}/abandon")]
[OperationExample("Abandon a changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Changeset, ConflictReason.RevisionMismatch, ConflictReason.ChangesetNotOpen, NeedsConfirmationReason.ConfirmTokenRequired, ConflictReason.ApprovalStale)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AbandonChangeset : IOperation<ChangesetView>
{
    public required Guid Changeset { get; init; }

    public long? Version { get; init; }
}

/// <summary>A changeset as the Authoring API returns it.</summary>
public sealed record ChangesetView : IVersionedResult, ICreatedResult, Entries.IWarningResult
{
    object Entries.IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };

    string IVersionedResult.ETag => $"\"{Version}\"";

    string ICreatedResult.ResourcePath => $"changesets/{Id}";

    public required Guid Id { get; init; }

    public required string Title { get; init; }

    public required string? Description { get; init; }

    /// <summary>
    /// Whether the actor may change the title and description (<c>changesets.update</c>): set for an actor with any
    /// limited grant, not only a site limit, while the changeset can still be changed, null otherwise.
    /// </summary>
    public bool? MayRename { get; init; }

    /// <summary><c>named</c>, <c>agent</c> or <c>migration</c>.</summary>
    public required string Kind { get; init; }

    /// <summary><c>open</c>, <c>in_review</c>, <c>approved</c>, <c>scheduled</c>, <c>publishing</c>, <c>published</c>, <c>failed</c> or <c>abandoned</c>.</summary>
    public required string State { get; init; }

    public required Operations.ActorView Owner { get; init; }

    /// <summary>When the changeset is scheduled to publish; null while it isn't scheduled (a wish is in <see cref="WantedPublishAt"/>).</summary>
    public required DateTimeOffset? PublishAt { get; init; }

    /// <summary>The publish time a changeset that isn't scheduled wishes for, set when an update needs approval first; null otherwise.</summary>
    public required DateTimeOffset? WantedPublishAt { get; init; }

    /// <summary>The row version: send it back as <c>version</c> for optimistic concurrency.</summary>
    public required long Version { get; init; }

    /// <summary>The hash of exactly what publishing would apply: send it back as <c>contentHash</c> to publish what you reviewed.</summary>
    public required string ContentHash { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public required DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Why a scheduled publish failed (a problem), for a <c>failed</c> changeset.</summary>
    public required JsonObject? Failure { get; init; }

    public required IReadOnlyList<ChangesetEntry> Entries { get; init; }

    /// <summary>The number of unresolved conflict markers on the changeset's drafts; publishing needs zero.</summary>
    public required int Conflicts { get; init; }

    /// <summary>Its review: the last request, approvals (and whether they are of the current content), the last rejection, the approval page.</summary>
    public required ChangesetReview Review { get; init; }

    /// <summary>The sites its entries belong to (of its drafts, recorded changes and versions; shared entries belong to none), in site id order.</summary>
    public IReadOnlyList<string> Sites { get; init; } = [];

    /// <summary>A write's notes: <c>leasedBy</c> when changesets.addEntry or removeEntry wrote to a part someone else holds an edit lease on. Empty on reads.</summary>
    public IReadOnlyList<WriteWarning> Warnings { get; init; } = [];
}

/// <summary>An entry in a changeset: the parts it drafts and its structural changes.</summary>
public sealed record ChangesetEntry(Guid Id, string Type, string? Title, bool Created, IReadOnlyList<ChangesetPart> Parts, IReadOnlyList<ChangesetChange> Changes)
{
    /// <summary>
    /// True for an entry of a site you don't read: its title, parts and changes are left out, which isn't the same as having none. Left out otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unreadable { get; init; }
}

/// <summary>A drafted part (<c>locale</c> null for the invariant part): the fields it changes and its conflict markers.</summary>
public sealed record ChangesetPart(string? Locale, long Revision, IReadOnlyList<string> ChangedFields, JsonArray Conflicts);

/// <summary>A structural change: <c>create</c>, <c>move</c>, <c>unpublish</c>, <c>delete</c> or <c>restore</c>.</summary>
public sealed record ChangesetChange(string Kind, string? Locale);

/// <summary>A page of changesets; <c>next</c> (sent as <c>after</c>) reads the one after it, null when there are no more.</summary>
public sealed record ChangesetList(IReadOnlyList<ChangesetSummary> Items, string? Next);

/// <summary>A changeset in a list.</summary>
public sealed record ChangesetSummary(Guid Id, string Title, string Kind, string State, Operations.ActorView Owner, DateTimeOffset? PublishAt, DateTimeOffset? WantedPublishAt, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? PublishedAt)
{
    /// <summary>When a review was last asked for (null: never).</summary>
    public DateTimeOffset? ReviewRequestedAt { get; init; }

    /// <summary>Everyone who wrote to it, first writer first.</summary>
    public IReadOnlyList<ChangesetAuthorView> Authors { get; init; } = [];

    /// <summary>The sites its entries belong to (shared entries belong to none), in site id order.</summary>
    public IReadOnlyList<string> Sites { get; init; } = [];
}

/// <summary>
/// A page of what publishing a changeset would change: <see cref="Entries"/> in entry id order, <see cref="Next"/> the
/// cursor of the next page (null on the last), <see cref="Total"/> how many entries the diff covers in all: the
/// changeset's entries, none once it is published or abandoned (what it drafted is gone, and the diff is empty).
/// <see cref="ContentHash"/> is the whole changeset's on every page (what an approval binds to); computing it reads every
/// draft in the changeset, while a page loads only its own entries' plans.
/// </summary>
public sealed record ChangesetDiff(Guid Changeset, string ContentHash, IReadOnlyList<ChangesetEntryDiff> Entries)
{
    public required int Total { get; init; }

    public string? Next { get; init; }

    /// <summary>The changeset's state and review, beside what publishing it would change (what a reviewer approves).</summary>
    public string? State { get; init; }

    public ChangesetReview? Review { get; init; }

    /// <summary>
    /// The last approval or rejection whose reviewer is known to have read the changeset as it was, which each entry's
    /// <see cref="ChangesetEntryDiff.Since"/> is compared with. Null when there is none: nothing in it is known to have been read.
    /// </summary>
    public ReviewedBefore? Since { get; init; }
}

/// <summary>
/// The review a changeset is compared with: <c>approved</c> or <c>rejected</c>, by whom and when, and the content hash they read.
/// <see cref="Removed"/> are the entries it had then and hasn't now, on the diff's first page.
/// </summary>
public sealed record ReviewedBefore(string Kind, ActorView By, DateTimeOffset At, string ContentHash, IReadOnlyList<RemovedEntry> Removed);

/// <summary>An entry taken out of a changeset since a review; no title when it is gone, or not the reader's to see.</summary>
public sealed record RemovedEntry(Guid Entry, string? Title);

/// <summary>
/// What changed in an entry since the last review (<see cref="ChangesetDiff.Since"/>). <see cref="Read"/>: the reviewer read it; an entry
/// they didn't, or whose record is no longer kept, is new to them whole, and has no parts here. <see cref="Around"/>: what
/// publishing it goes by apart from its fields changed (what is published of it, its address, its place, who can read it, or its
/// structural changes). <see cref="Parts"/>: each part's field changes, from what the reviewer read to its draft now.
/// </summary>
public sealed record EntrySince(bool Read, bool Around, IReadOnlyList<EntryPartSince> Parts);

/// <summary>A part's changes since the last review: <see cref="Read"/> is false for a part the reviewer didn't read, whose every change is new.</summary>
public sealed record EntryPartSince(string? Locale, bool Read, IReadOnlyList<FieldChange> Changes);

public sealed record ChangesetEntryDiff(Guid Entry, string Type, string? Title, bool Created, IReadOnlyList<ChangesetPartDiff> Parts, IReadOnlyList<ChangesetChange> Changes)
{
    /// <summary>
    /// True for an entry of a site you don't read: its title, parts and changes are left out, which isn't the same as having none. Left out otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unreadable { get; init; }

    /// <summary>
    /// A visibility change the changeset records (docs/spec/09-security.md#visibility-m20): the entry's own before and
    /// after, whether anyone gains access, and the pages whose effective visibility it changes (as
    /// <c>entries.setVisibility</c>'s dry run reports them, against what is published now). Null without one.
    /// </summary>
    public VisibilityInfo? Visibility { get; init; }

    /// <summary>What changed in it since the last review; null when there is no such review, and for an entry whose changes aren't shown.</summary>
    public EntrySince? Since { get; init; }

    /// <summary>The end-time changes the changeset records (<c>publishUntil</c>), by part, before and after. Null when it records none.</summary>
    public PublishUntilDiff? PublishUntil { get; init; }
}

/// <summary>The end-time changes a changeset records for an entry: one row per part (the invariant part's locale is null).</summary>
public sealed record PublishUntilDiff(IReadOnlyList<PublishUntilPartChange> Parts);

public sealed record PublishUntilPartChange(string? Locale, DateTimeOffset? Before, DateTimeOffset? After);

/// <summary>
/// One drafted part's changes: <c>before</c> is what is published now, <c>after</c> what publishing would publish, per
/// component by key (<see cref="Content.FieldChanges"/>).
/// </summary>
public sealed record ChangesetPartDiff(string? Locale, IReadOnlyList<FieldChange> Changes, JsonArray Conflicts);

/// <summary>
/// The result of validating a changeset: valid, or every problem publishing would raise. <see cref="Problem"/> is the
/// first of <see cref="Problems"/>; <see cref="Problems"/> stops at 100 while <see cref="ProblemCount"/> is the full count.
/// Validation runs in phases (entries, routes, scheduled changesets) and stops after a phase that found problems.
/// Entries and routes collect all their problems, except that a route that can't be planned at all and the move
/// checks stop at the first; scheduled changesets report the first scheduled changeset the change breaks, as publishing
/// does.
/// </summary>
public sealed record ChangesetValidation(bool Valid, Problem? Problem, string ContentHash) : Entries.IWarningResult
{
    object Entries.IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };

    /// <summary>Every problem found, in the order the validation found them (at most 100; empty when valid).</summary>
    public IReadOnlyList<ChangesetProblem> Problems { get; init; } = [];

    /// <summary>How many problems there are in all, even when <see cref="Problems"/> stops at 100.</summary>
    public int ProblemCount { get; init; }

    /// <summary>Warnings the operation noted while validating this changeset only: what publishing wouldn't refuse and is worth a look, such as <c>refNotLive</c>, a reference that would lead nowhere.</summary>
    public IReadOnlyList<WriteWarning> Warnings { get; init; } = [];
}

/// <summary>One problem a changeset's validation found, and the entry it belongs to when it names one.</summary>
public sealed record ChangesetProblem(Guid? Entry, Problem Problem);

/// <summary>What a changeset publish wrote.</summary>
public sealed record ChangesetPublishResult : Entries.IWarningResult
{
    object Entries.IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };

    public required ChangesetView Changeset { get; init; }

    public required IReadOnlyList<ChangesetPublishedEntryInfo> Entries { get; init; }

    public required bool DryRun { get; init; }

    /// <summary><c>nothingToPublish</c> when the changeset had no changes, so publishing it changed nothing.</summary>
    public required IReadOnlyList<WriteWarning> Warnings { get; init; }
}

public sealed record ChangesetScheduleResult : Entries.IWarningResult
{
    object Entries.IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };

    public required ChangesetView Changeset { get; init; }

    /// <summary><c>nothingToPublish</c> when the changeset has no changes, so publishing it when due will change nothing; <c>providerRolesLapse</c> when the
    /// scheduler's right to publish comes from an identity provider and won't count by then unless they sign in there again (docs/spec/09-security.md#mapped-roles-and-connections).</summary>
    public required IReadOnlyList<WriteWarning> Warnings { get; init; }
}

/// <summary>One entry a changeset publish changed: the versions written, the parts unpublished (null is the invariant part), its lifecycle and routes.</summary>
public sealed record ChangesetPublishedEntryInfo(Guid Entry, string Type, IReadOnlyList<PublishedPartInfo> Published, IReadOnlyList<string?> Unpublished,
    string Lifecycle, IReadOnlyList<RouteInfo> Routes);
