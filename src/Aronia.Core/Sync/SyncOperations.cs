using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sync;

// ---------------------------------------------------------------------------------------------------------------------
// The wire shape of the change feed sync reads (sync.changes) and push sends (sync.push)
// ---------------------------------------------------------------------------------------------------------------------

/// <summary>
/// A page of an environment's change feed in sync's form (<c>sync.changes</c>): the environment it comes from, the schema
/// it runs, every entry whose published state changed after <see cref="Since"/> with that state now, the cursor to read on
/// from (<see cref="Next"/>), and whether more follows.
/// </summary>
public sealed record SyncChanges(SyncEnvironment Environment, string Schema, string? Since, IReadOnlyList<SyncItem> Items, string Next, bool More)
{
    /// <summary>
    /// Whether [PersonalData] values were scrubbed: asked for, or the source's policy (<c>Aronia:Sync:RequireScrub</c>, or a
    /// reader without <c>sync.readPersonalData</c>).
    /// </summary>
    public bool Scrubbed { get; init; }
}

/// <summary>An environment's identity as sync sees it (its database's, M10-B).</summary>
public sealed record SyncEnvironment(Guid? Id, string Name, string Kind);

/// <summary>
/// An entry's published state as the source has it now: <see cref="Live"/> (some part published), <see cref="Deleted"/>,
/// its published parent (tree pages), the invariant part's and each published variant's stored values, and the blobs its
/// file names (so the target can record them for fall-through). The values are stored parts with references as ids, not
/// shaped documents: they have no reading locale, and references resolve when the published content is read.
/// </summary>
public sealed record SyncItem(Guid Entry, string Type, string? Site, bool Live, bool Deleted)
{
    public Guid? Parent { get; init; }

    public JsonObject? Invariant { get; init; }

    public IReadOnlyDictionary<string, JsonObject>? Variants { get; init; }

    public IReadOnlyList<SyncBlob>? Blobs { get; init; }

    /// <summary>
    /// The entry's own visibility (M20, <c>["members"]</c>, <c>["signedIn"]</c>, …; not what it inherits), or null for
    /// public: a target sets it as <c>entries.setVisibility</c> does, in the sync changeset.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>>? Visibility { get; init; }

    /// <summary>
    /// When the entry was first published at the source (its invariant part's <c>firstPublishedAt</c>). An entry new to
    /// the target keeps it as its original publish time (docs/spec/03-content-model.md#original-publish-time) when the
    /// actor syncing has <c>content.backdate</c>; otherwise it records the moment it publishes there. Not part of the
    /// three-way check's hash: it isn't content, and nothing changes it after the first publish.
    /// </summary>
    public DateTimeOffset? FirstPublishedAt { get; init; }

    /// <summary>When the published entry stops being published (its invariant part's end time); null when it doesn't.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PublishUntil { get; init; }

    /// <summary>End times of published variants, by locale; omitted when none has one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, DateTimeOffset>? VariantPublishUntil { get; init; }
}

/// <summary>
/// What a pending base stores of the item sync wrote: only the state the three-way hash compares, never blob
/// metadata or a signed access.
/// </summary>
public sealed record SyncWrittenItem
{
    public required string Type { get; init; }

    public bool Live { get; init; }

    public bool Deleted { get; init; }

    public Guid? Parent { get; init; }

    public JsonObject? Invariant { get; init; }

    public IReadOnlyDictionary<string, JsonObject>? Variants { get; init; }

    public IReadOnlyList<IReadOnlyList<string>>? Visibility { get; init; }

    public DateTimeOffset? PublishUntil { get; init; }

    public IReadOnlyDictionary<string, DateTimeOffset>? VariantPublishUntil { get; init; }
}

/// <summary>A blob an item's file names: what the target records to fetch it on first use.</summary>
public sealed record SyncBlob(string Sha256, long Size, string MediaType, int? Width, int? Height, double? Duration, string? Name)
{
    /// <summary>
    /// For a restricted asset (M20-C): the signed <c>access</c> its file is served with at the source, until the end of the
    /// next hour. A reader of the feed sees every asset, as an authoring reader does; what a target fetches a restricted file
    /// with. Not part of the three-way check's hash.
    /// </summary>
    public string? Access { get; init; }
}

// ---------------------------------------------------------------------------------------------------------------------
// Operations
// ---------------------------------------------------------------------------------------------------------------------

[Operation("sync.changes", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "This environment's change feed in sync's form: every entry whose published state changed after the cursor, with that state (its invariant part's and published variants' values, parent, blobs), and the environment and schema it comes from. What sync pull reads from a source and sync push sends to a target; scrub replaces [PersonalData] values.")]
[HttpEndpoint("GET", "sync/changes")]
[OperationExample("The change feed from the start", "{}")]
[OperationExample("The next page, scrubbed", """{ "since": "812.4410", "limit": 100, "scrub": true }""")]
[OperationReasons(UsageReason.BadInput, UsageReason.BadCursor, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetSyncChanges : IOperation<SyncChanges>
{
    /// <summary>The cursor from the previous page's <c>next</c>; the start of the log when left out.</summary>
    public string? Since { get; init; }

    /// <summary>Entries per page (default 100, at most 500).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 500)]
    public int? Limit { get; init; }

    /// <summary>
    /// Replace the values of fields marked [PersonalData] before they leave. They are replaced anyway where this environment
    /// requires it (<c>Aronia:Sync:RequireScrub</c>, on outside development) or the reader lacks <c>sync.readPersonalData</c>.
    /// </summary>
    public bool? Scrub { get; init; }

    /// <summary>
    /// Instead of the feed after <c>since</c>, these entries' state now (ids, comma-separated, at most 500): what a pull that
    /// takes the source's side reads again for the conflicts an earlier pull left.
    /// </summary>
    public string? Entries { get; init; }
}

[Operation("sync.pull", Effect = Effect.Write, Scope = Scopes.ContentPublish, Permissions = [Operations.Access.Permissions.ContentWrite, Operations.Access.Permissions.ContentPublish],
    Summary = "Pull content from a configured source environment (Aronia:Sync:Sources): one step a call. It reads the source's change feed from the cursor this environment keeps and writes the next page into a sync changeset (upserting by id; entries changed here since the last sync are conflicts left alone unless theirs), and once the feed is read to its end publishes the changeset (or asks for a review where publishing needs an approval). Call it until more is false; aronia sync pull does.")]
[HttpEndpoint("POST", "sync/pull")]
[OperationExample("Pull from production", """{ "source": "prod" }""")]
[OperationExample("Pull, scrubbing personal data and taking the source's side of conflicts", """{ "source": "prod", "scrub": true, "theirs": true }""")]
[OperationReasons(NotFoundReason.SyncSource, ConflictReason.SchemaMismatch, ConflictReason.SyncSourceChanged, ConflictReason.ConcurrentChange, ConflictReason.SyncChangesetWaiting,
    UnavailableReason.SyncSourceUnavailable, UnavailableReason.RestoredDatabase, ValidationReason.FieldInvalid, ValidationReason.PublishUntilConflict, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.MountInUse, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SyncPull : IOperation<SyncResult>
{
    /// <summary>The source's name in <c>Aronia:Sync:Sources</c>.</summary>
    public required string Source { get; init; }

    /// <summary>Take the source's state for entries this environment changed since the last sync (instead of leaving them as conflicts).</summary>
    public bool? Theirs { get; init; }

    /// <summary>Replace the values of fields marked [PersonalData] (the source scrubs them before they leave, and this environment again).</summary>
    public bool? Scrub { get; init; }

    /// <summary>Read the source's change feed from the start (after the source was replaced or restored).</summary>
    public bool? Reset { get; init; }
}

[Operation("sync.push", Effect = Effect.Write, Scope = Scopes.ContentWrite, Permissions = [Operations.Access.Permissions.ContentWrite], MaxInputBytes = InputSizes.Bulk, MaxInputBytesSetting = "Aronia:Sync:MaxRequestBytes",
    Summary = "Receive a page of another environment's change feed (sync.changes) into a sync changeset here, upserting by id (entries changed here since its last push are conflicts unless theirs); with finish, publish the changeset in a development environment, or ask for a review everywhere else (it waits for approval). The environment pushing must be listed in Aronia:Sync:PushFrom here, by name; with none listed only a development environment takes pushes. aronia sync push sends the pages.")]
[HttpEndpoint("POST", "sync/push")]
[OperationExample("Finish a push", """{ "changes": { "environment": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "name": "development", "kind": "development" }, "schema": "sha256:…", "since": "812.4410", "items": [], "next": "812.4410", "more": false }, "finish": true }""")]
[OperationReasons(UsageReason.BadInput, ConflictReason.SchemaMismatch, ConflictReason.SyncSourceChanged, ConflictReason.RevisionMismatch, ConflictReason.SyncChangesetWaiting,
    ValidationReason.FieldInvalid, ValidationReason.PublishUntilConflict, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.MountInUse, RefusedReason.MissingPermission, RefusedReason.EnvironmentPolicy, RefusedReason.SyncPushNotAccepted)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SyncPush : IOperation<SyncResult>, IRequiresPermissions
{
    public required SyncChanges Changes { get; init; }

    /// <summary>
    /// A page that carries an entry's visibility needs <c>content.visibility</c>, as <c>entries.setVisibility</c> does (a
    /// page that makes an entry public again is held for review outside development, as every push is).
    /// </summary>
    IEnumerable<string> IRequiresPermissions.RequiredPermissions =>
    [
        .. Changes.Items.Any(i => i.Visibility is not null) ? [Operations.Access.Permissions.ContentVisibility] : Array.Empty<string>(),
        .. Changes.Items.Any(i => i.PublishUntil is not null || i.VariantPublishUntil is { Count: > 0 }) ? [Operations.Access.Permissions.ContentPublish] : Array.Empty<string>(),
    ];

    /// <summary>Take the incoming state for entries this environment changed since the last push.</summary>
    public bool? Theirs { get; init; }

    /// <summary>The pages are all sent: publish the changeset (development) or ask for its review (elsewhere).</summary>
    public bool? Finish { get; init; }

    /// <summary>Accept a page that doesn't continue from the cursor kept for this source (a push from the start).</summary>
    public bool? Reset { get; init; }
}

[Operation("sync.sources", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "The environments this one has synced from: each source's environment, the cursor in its change feed applied so far, and the sync changeset being written or waiting for approval; and the sources configured for sync pull.")]
[HttpEndpoint("GET", "sync/sources")]
[OperationExample("Every sync source", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListSyncSources : IOperation<SyncSourceList>;

/// <summary>What one sync step did.</summary>
/// <param name="Step">
/// <c>pulled</c> or <c>pushed</c> (a page written), <c>published</c>, <c>awaitingApproval</c> (the changeset waits for a
/// person's approval), <c>upToDate</c>, <c>abandoned</c> (the sync changeset was abandoned: its changes come again only when
/// they change again or with reset), or <c>missingBlobs</c> (a push names files this environment lacks: upload them first).
/// </param>
public sealed record SyncResult(string Source, string Step, Guid? Changeset, IReadOnlyList<PlanStepResult> Applied, IReadOnlyList<SyncConflict> Conflicts, bool More)
{
    /// <summary>The cursor in the source's change feed applied so far.</summary>
    public string? Cursor { get; init; }

    /// <summary>Where a person approves the changeset (awaitingApproval).</summary>
    public string? ApprovalPath { get; init; }

    /// <summary>The files a push names that this environment doesn't have (missingBlobs).</summary>
    public IReadOnlyList<SyncBlobRef>? MissingBlobs { get; init; }

    public bool DryRun { get; init; }
}

/// <summary>An entry a sync left alone, and why: <c>changedHere</c> (changed since the last sync), <c>missingReference</c>, <c>unknownType</c>.</summary>
public sealed record SyncConflict(Guid Entry, string? Type, string Reason, string Detail);

/// <summary>A file a push names: the blob and the asset (in the sending environment) that holds it.</summary>
public sealed record SyncBlobRef(string Sha256, Guid Asset, string? Name);

public sealed record SyncSourceList(IReadOnlyList<SyncSourceView> Items, IReadOnlyList<string> Configured);

/// <summary>
/// A sync source as <c>sync.sources</c> reports it: its environment, the cursor in its change feed applied so far, the
/// sync changeset being written or waiting and whether the feed was read to its end.
/// </summary>
/// <param name="CaughtUp">
/// True when the last sync read this source's change feed to its end, whether its sync changeset is still waiting or has
/// already been published. False while more pages remain, after an abandoned or failed sync changeset, after an empty
/// changeset is removed (everything in it was set aside), or after sync state is reset.
/// </param>
public sealed record SyncSourceView(string Name, string Direction, SyncEnvironment? Environment, string? Cursor, Guid? PendingChangeset,
    [property: System.ComponentModel.Description("True when the last sync read this source's change feed to its end, whether its sync changeset is still waiting or has already been published; false otherwise.")] bool CaughtUp,
    DateTimeOffset? LastSyncedAt, DateTimeOffset? LastPublishedAt);

/// <summary>The <c>sync.applied</c> event: a page of another environment's changes written here, or a sync changeset finished.</summary>
public sealed record SyncAppliedPayload(string Source, string Direction, string Step, Guid? SourceId, Guid? Changeset, int Written, int Conflicts, string? Cursor);

// ---------------------------------------------------------------------------------------------------------------------
// Handlers
// ---------------------------------------------------------------------------------------------------------------------

internal sealed class GetSyncChangesHandler(SyncOptions options, Hosting.EnvironmentState? environment = null, Operations.HostInfo? host = null)
    : IOperationHandler<GetSyncChanges, SyncChanges>
{
    // The most event pages one call reads: a fixed bound on the work one request does. More events follow in the next call from Next.
    internal const int EventPage = 1000;
    internal const int MaxEventPages = 10;

    public async ValueTask<SyncChanges> Handle(GetSyncChanges op, OperationContext ctx, CancellationToken ct)
    {
        if (ctx.Actor.ReadableSites is { } sites)
        {
            // The feed is every site's: a target that got some of it would take the rest for gone.
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"The change feed holds the content of every site, and '{Operations.Access.Permissions.ContentRead}' is granted here only for {string.Join(", ", sites)}.",
                "Read it with a token whose actor has content.read without a site limit.");
        }
        // Personal data leaves unscrubbed only where this environment allows it and the reader may read it (09).
        var scrub = op.Scrub == true || (options.RequireScrub ?? (host?.Environment ?? "production") != "development")
            || !ctx.Actor.HasPermission(Operations.Access.Permissions.SyncReadPersonalData) || ctx.Actor.WithholdsPersonalData;
        var limit = Math.Clamp(op.Limit ?? 100, 1, 500);
        var since = SyncCursor.Parse(op.Since);
        var stored = environment?.Stored;
        var self = new SyncEnvironment(stored?.EnvironmentId, stored?.Name ?? environment?.ConfiguredName ?? "unknown", stored?.Kind ?? environment?.ConfiguredKind ?? "unknown");
        if (op.Entries is { Length: > 0 } list)
        {
            var named = new List<Guid>();
            foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                named.Add(Guid.TryParse(part, out var id) ? id
                    : throw Fail.Usage(UsageReason.BadInput, $"'{part}' isn't an entry id.", "Send entry ids, comma-separated.", [new ProblemError("/entries", "badInput", part)]));
            }
            if (named.Count > 500)
            {
                throw Fail.Usage(UsageReason.BadInput, "At most 500 entries at a time.", null, [new ProblemError("/entries", "badInput", "too many")]);
            }
            var listed = new List<SyncItem>(named.Count);
            foreach (var id in named.Distinct())
            {
                listed.Add(await SyncItems.ReadAsync(ctx, id, scrub, ct).ConfigureAwait(false));
            }
            return new SyncChanges(self, ctx.Schema.Hash, op.Since, listed, SyncCursor.Format(since), false) { Scrubbed = scrub };
        }
        if (!await ctx.Session.Events.KnowsAsync(since, ct).ConfigureAwait(false))
        {
            throw SyncCursor.MovedSince(op.Since!);
        }
        var next = since;
        var order = new List<Guid>();
        var seen = new HashSet<Guid>();
        var more = false;
        for (var page = 0; page < MaxEventPages && !more; page++)
        {
            var events = await ctx.Session.Events.ReadEventsAsync(next, EventPage, ct).ConfigureAwait(false);
            foreach (var logged in events)
            {
                if (logged.Event.Type == EventTypes.ContentReset.Name && since != EventCursor.Start)
                {
                    // The content this cursor was read over is gone (system.reset): the feed names no entries for what was
                    // deleted, so a reader going on from here would keep it. It starts over instead.
                    throw SyncCursor.ResetSince(op.Since!);
                }
                var ids = SyncCursor.EntriesOf(logged).Where(id => !seen.Contains(id)).Distinct().ToList();
                if (order.Count + ids.Count > limit && order.Count > 0)
                {
                    more = true;
                    break;
                }
                foreach (var id in ids)
                {
                    seen.Add(id);
                    order.Add(id);
                }
                next = logged.Cursor;
            }
            if (events.Count < EventPage)
            {
                break;
            }
            if (page == MaxEventPages - 1)
            {
                // The page cap is reached with events still following: the caller continues from Next.
                more = true;
            }
        }
        var items = new List<SyncItem>(order.Count);
        foreach (var id in order)
        {
            items.Add(await SyncItems.ReadAsync(ctx, id, scrub, ct).ConfigureAwait(false));
        }
        return new SyncChanges(self, ctx.Schema.Hash, op.Since, items, SyncCursor.Format(next), more) { Scrubbed = scrub };
    }
}

internal static class SyncPending
{
    /// <summary>A source's pending sync changeset that is waiting and in sites the actor doesn't read.</summary>
    public static ProblemException Unseen() =>
        Fail.Conflict(ConflictReason.SyncChangesetWaiting,
            "Another sync changeset is waiting here, with entries in sites you don't read.",
            "Someone who reads those sites must publish or abandon it, or sync; then sync again.");

    /// <summary>Whether a pending changeset has ended outside sync (published, abandoned or failed), so syncing settles it as bookkeeping.</summary>
    public static bool Ended(ChangesetRow? changeset) =>
        changeset is null || changeset.State is ChangesetStates.Published or ChangesetStates.Abandoned or ChangesetStates.Failed;
}

/// <summary>
/// What a <c>sync.pull</c> step asks the source for: a page of its change feed after a cursor, or (<see cref="Conflicts"/>)
/// the entries earlier pulls left as conflicts. Decided from the state kept for the source, by the preparation that asks and
/// again by the handler under the source's lock.
/// </summary>
internal sealed record SyncPullRequest(string? Since, int Limit, bool Scrub, IReadOnlyList<Guid>? Conflicts)
{
    /// <summary>The request the state here calls for, or null when the step publishes or waits instead of reading the feed.</summary>
    public static async ValueTask<SyncPullRequest?> ForAsync(SyncPull op, SyncOptions options, Actor actor, SyncSourceRow? row, IStorageSession session, CancellationToken ct)
    {
        var size = Math.Clamp(options.PageSize, 1, 500);
        if (row?.PendingChangeset is { } pending)
        {
            var changeset = await session.Content.GetChangesetAsync(pending, ct).ConfigureAwait(false);
            if (!await ChangesetAccess.SeesAsync(session.Content, actor, pending, ct).ConfigureAwait(false))
            {
                if (!SyncPending.Ended(changeset))
                {
                    throw SyncPending.Unseen();
                }
                // An ended changeset is settled as bookkeeping by the handler; this step goes on from the cursor.
                row = row with { PendingChangeset = null, CaughtUp = false };
            }
            else if (op.Reset != true && (row.CaughtUp || changeset is not { State: ChangesetStates.Open }))
            {
                return null;
            }
        }
        if (op.Reset == true)
        {
            return new SyncPullRequest(null, size, op.Scrub == true, null);
        }
        var conflicts = op.Theirs == true && row is not null ? await session.Platform.GetSyncConflictsAsync(op.Source, size, ct).ConfigureAwait(false) : [];
        return new SyncPullRequest(row?.Cursor, size, op.Scrub == true, conflicts.Count > 0 ? conflicts : null);
    }

    public bool Equals(SyncPullRequest? other) =>
        other is not null && Since == other.Since && Limit == other.Limit && Scrub == other.Scrub && (Conflicts ?? []).SequenceEqual(other.Conflicts ?? []);

    public override int GetHashCode() => HashCode.Combine(Since, Limit, Scrub, Conflicts?.Count);
}

/// <summary>What <see cref="SyncPullPreparer"/> read from the source, and what it asked for.</summary>
internal sealed record PulledPage(SyncPullRequest Request, SyncChanges Changes);

/// <summary>
/// Reads a pull's page from the source before the transaction opens (<see cref="IOperationPreparer"/>): the source may take
/// <c>Aronia:Sync:Timeout</c> to answer, and no connection, lock or SQLite writer is held meanwhile.
/// </summary>
internal sealed class SyncPullPreparer(ISyncSourceClient client, SyncOptions options, Hosting.EnvironmentState? environment = null) : IOperationPreparer
{
    public string Operation => "sync.pull";

    public async ValueTask<object?> PrepareAsync(object input, PreparationContext context, CancellationToken cancellationToken)
    {
        var op = (SyncPull)input;
        if (!options.Sources.TryGetValue(op.Source, out var source) || source.Url is not { Length: > 0 })
        {
            throw Fail.NotFound(NotFoundReason.SyncSource, $"There is no sync source '{op.Source}' on this host.",
                $"Configure Aronia:Sync:Sources:{op.Source}:Url and Token. Sources here: {string.Join(", ", options.Sources.Keys.DefaultIfEmpty("(none)"))}.");
        }
        if (environment is not null)
        {
            // A restored copy signs in to no source with what its configuration or the copy names, as it fetches no files (sync.fetchFiles).
            await environment.EnsureOutboundAsync("pulling from a sync source", cancellationToken).ConfigureAwait(false);
        }
        SyncPullRequest? request;
        await using (var read = await context.Storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = await read.Platform.GetSyncSourceAsync(op.Source, cancellationToken).ConfigureAwait(false);
            request = await SyncPullRequest.ForAsync(op, options, context.Actor, row, read, cancellationToken).ConfigureAwait(false);
        }
        return request is null ? null
            : new PulledPage(request, await client.GetChangesAsync(op.Source, request.Since, request.Limit, request.Scrub, cancellationToken, request.Conflicts).ConfigureAwait(false));
    }
}

internal sealed class SyncPullHandler(SyncOptions options) : IOperationHandler<SyncPull, SyncResult>
{
    public async ValueTask<SyncResult> Handle(SyncPull op, OperationContext ctx, CancellationToken ct)
    {
        // Another environment's published content, into the sync changeset: a person's open form doesn't stop it.
        ctx.LeasesExempt = true;
        await ctx.Platform.LockSyncSourceAsync(op.Source, ct).ConfigureAwait(false);
        var row = await ctx.Platform.GetSyncSourceAsync(op.Source, ct).ConfigureAwait(false);
        // A pending changeset the actor doesn't see must be settled here as bookkeeping (or refused) before this step goes on.
        var unseenPending = await SyncApplier.SettleUnseenAsync(ctx, row, ct).ConfigureAwait(false);
        row = unseenPending.Row;
        var settled = unseenPending.Bases;
        if (await SyncPullRequest.ForAsync(op, options, ctx.Actor, row, ctx.Session, ct).ConfigureAwait(false) is not { } request)
        {
            // The feed was read to its end into the changeset (or it left the open state): this step publishes or waits.
            return await SyncApplier.FinishAsync(ctx, row!, publish: true, ct).ConfigureAwait(false);
        }
        // Read by the preparation, never here: no source is asked while this transaction is open.
        if (ctx.Prepared is not PulledPage pulled || pulled.Request != request)
        {
            // Another pull (or a reset) went on meanwhile: this one reads again from where things are now.
            throw new StalePreparationException(Fail.Conflict(ConflictReason.ConcurrentChange, $"Other pulls from '{op.Source}' (or resets) kept going on while this one read the source.",
                "Pull again: it goes on from the cursor kept now."));
        }
        if (op.Reset == true)
        {
            // Reading from the start: a changeset a person published or abandoned since is settled first.
            var resetSettled = await SyncApplier.SettleAsync(ctx, row, ct).ConfigureAwait(false);
            row = resetSettled.Row;
            settled = [.. settled, .. resetSettled.Bases];
        }
        var page = SyncItems.CurrentKeys(ctx.Schema, pulled.Changes);
        if (request.Conflicts is not null)
        {
            // Taking the source's side: the conflicts earlier pulls left are read again first (the cursor stays), then the feed goes on.
            page = page with { Next = row!.Cursor ?? SyncCursor.Format(EventCursor.Start), More = true };
        }
        return await SyncApplier.ApplyPageAsync(ctx, op.Source, SyncDirections.Pull, op.Source, row, page,
            new SyncApplyOptions(op.Theirs == true, op.Scrub == true, op.Reset == true), ct, settled).ConfigureAwait(false);
    }
}

internal sealed class SyncPushHandler(SyncOptions options, Operations.HostInfo? host = null) : IOperationHandler<SyncPush, SyncResult>
{
    public async ValueTask<SyncResult> Handle(SyncPush op, OperationContext ctx, CancellationToken ct)
    {
        var kind = host?.Environment ?? "production";
        if (!options.AcceptsPush(op.Changes.Environment, kind))
        {
            throw Fail.Refused(RefusedReason.SyncPushNotAccepted,
                options.PushFrom.Count == 0
                    ? "This environment takes no pushes: Aronia:Sync:PushFrom lists no environment."
                    : $"This environment takes no pushes from '{op.Changes.Environment.Name}': Aronia:Sync:PushFrom doesn't list it.",
                $"To take them, add the sender's name to the list Aronia:Sync:PushFrom in this environment's configuration, beside what is there, under a number that list doesn't use yet " +
                $"(Aronia:Sync:PushFrom:<number>={op.Changes.Environment.Name}), and restart it.");
        }
        // Another environment's published content, into the sync changeset: a person's open form doesn't stop it.
        ctx.LeasesExempt = true;
        op = op with { Changes = SyncItems.CurrentKeys(ctx.Schema, op.Changes) };
        if (op.Changes.Scrubbed && await SyncItems.ReplacesPersonalDataAsync(ctx, op.Changes.Items, ct).ConfigureAwait(false) is { } personal)
        {
            // A push writes what it carries over this environment's values: placeholders would replace real personal data.
            throw Fail.Refused(RefusedReason.EnvironmentPolicy,
                $"The page is scrubbed, and it would replace the [PersonalData] values of the {personal.Type} {personal.Entry} here with placeholders.",
                "Push from an environment whose change feed isn't scrubbed: Aronia:Sync:RequireScrub off there, and a token whose actor has sync.readPersonalData.");
        }
        var key = SyncDirections.PushKey(op.Changes.Environment);
        await ctx.Platform.LockSyncSourceAsync(key, ct).ConfigureAwait(false);
        var row = await ctx.Platform.GetSyncSourceAsync(key, ct).ConfigureAwait(false);
        IReadOnlyList<(Guid Entry, SyncBaseRow Base)> unseenBases = [];
        if (row?.PendingChangeset is { } unseenPending && !await ChangesetAccess.SeesAsync(ctx, unseenPending, ct).ConfigureAwait(false))
        {
            var changeset = await ctx.Content.GetChangesetAsync(unseenPending, ct).ConfigureAwait(false);
            if (!SyncPending.Ended(changeset))
            {
                throw SyncPending.Unseen();
            }
            if (op.Finish == true)
            {
                // A completed step settles an ended changeset as bookkeeping without naming it.
                return await SyncApplier.FinishAsync(ctx, row, publish: false, ct).ConfigureAwait(false);
            }
            var unseen = await SyncApplier.SettleUnseenAsync(ctx, row, ct).ConfigureAwait(false);
            row = unseen.Row;
            unseenBases = unseen.Bases;
        }
        if (op.Finish == true)
        {
            // 09's policy table: a push applies directly in development, and waits for a person's approval everywhere else.
            return row is null
                ? new SyncResult(key, "upToDate", null, [], [], false) { DryRun = ctx.DryRun }
                : await SyncApplier.FinishAsync(ctx, row, publish: kind == "development", ct).ConfigureAwait(false);
        }
        // An earlier push's changeset a person published (or abandoned) since: its entries' state becomes the base, so the
        // page compares with what that push left.
        var settled = await SyncApplier.SettleAsync(ctx, row, ct).ConfigureAwait(false);
        row = settled.Row;
        if (row?.PendingChangeset is { } pending && await ChangesetAccess.SeesAsync(ctx, pending, ct).ConfigureAwait(false)
            && await ctx.Content.GetChangesetAsync(pending, ct).ConfigureAwait(false) is { State: not ChangesetStates.Open })
        {
            // It still waits for a person.
            return await SyncApplier.FinishAsync(ctx, row, publish: false, ct).ConfigureAwait(false);
        }
        return await SyncApplier.ApplyPageAsync(ctx, key, SyncDirections.Push, null, row, op.Changes, new SyncApplyOptions(op.Theirs == true, false, op.Reset == true), ct,
            [.. settled.Bases, .. unseenBases]).ConfigureAwait(false);
    }
}

internal sealed class ListSyncSourcesHandler(SyncOptions options) : IOperationHandler<ListSyncSources, SyncSourceList>
{
    public async ValueTask<SyncSourceList> Handle(ListSyncSources op, OperationContext ctx, CancellationToken ct)
    {
        var rows = await ctx.Platform.ListSyncSourcesAsync(ct).ConfigureAwait(false);
        var unseen = await ChangesetAccess.UnseenAsync(ctx, [.. rows.Select(r => r.PendingChangeset).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
        return new SyncSourceList([.. rows.Select(r => new SyncSourceView(r.Name, r.Direction,
            r.SourceName is null ? null : new SyncEnvironment(r.SourceId, r.SourceName, r.SourceKind ?? ""), r.Cursor,
            r.PendingChangeset is { } pending && !unseen.Contains(pending) ? pending : null, r.CaughtUp, r.LastSyncedAt, r.LastPublishedAt))],
            [.. options.Sources.Keys.Order(StringComparer.Ordinal)]);
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// The rules
// ---------------------------------------------------------------------------------------------------------------------

internal static class SyncDirections
{
    public const string Pull = "pull";
    public const string Push = "push";

    /// <summary>The key a target keeps a pushing environment's cursor under: <c>push:{its id}</c> (its name when it has none).</summary>
    public static string PushKey(SyncEnvironment environment) => "push:" + (environment.Id?.ToString() ?? environment.Name);
}

/// <summary>The event log position sync's cursor names (<c>{transaction}.{position}</c>), and the entries an event changed the published state of.</summary>
internal static class SyncCursor
{
    private static readonly HashSet<string> Published = new(StringComparer.Ordinal)
    {
        EventTypes.EntryPublished.Name, EventTypes.EntryUnpublished.Name, EventTypes.EntryDeleted.Name, EventTypes.EntryRestored.Name, EventTypes.EntryMoved.Name,
        EventTypes.EntryVisibilityChanged.Name, EventTypes.EntryPublishUntilChanged.Name, EventTypes.ChangesetPublished.Name,
    };

    public static EventCursor Parse(string? cursor)
    {
        if (cursor is not { Length: > 0 })
        {
            return EventCursor.Start;
        }
        var dot = cursor.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0 && ulong.TryParse(cursor[..dot], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var tx)
            && long.TryParse(cursor[(dot + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var position))
        {
            return new EventCursor(tx, position);
        }
        throw Fail.Usage(UsageReason.BadInput, $"'{cursor}' isn't a sync cursor.", "Send the next value of the previous page, or leave since out to start over.",
            [new ProblemError("/since", "badInput", cursor)]);
    }

    /// <summary>
    /// A cursor read before <c>system.reset</c> deleted this environment's content: it can't go on (the feed doesn't name
    /// what was deleted), so the reader starts over.
    /// </summary>
    public static ProblemException ResetSince(string cursor) =>
        Fail.Usage(UsageReason.BadCursor, $"This environment's content was reset (system.reset) after '{cursor}', so the change feed can't go on from it: it doesn't name what the reset deleted.",
            "Read the feed from the start (leave since out). A target that synced from here: reset it too (aronia reset) and pull again, or pull with reset (aronia sync pull --reset), which keeps there what was deleted here; push with --reset from here.",
            [new ProblemError("/since", "badCursor", cursor)]);

    /// <summary>A cursor read before this environment's database moved to another server (<see cref="IEventLog.KnowsAsync"/>): the reader starts over.</summary>
    public static ProblemException MovedSince(string cursor) =>
        Fail.Usage(UsageReason.BadCursor, $"'{cursor}' is from before this environment's database moved to another server, so the change feed can't go on from it.",
            "Read the feed from the start (leave since out). A target that synced from here: pull with reset (aronia sync pull --reset); push with --reset from here.",
            [new ProblemError("/since", "badCursor", cursor)]);

    public static string Format(EventCursor cursor) =>
        cursor.TxId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + cursor.Position.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static IEnumerable<Guid> EntriesOf(LoggedEvent logged)
    {
        if (!Published.Contains(logged.Event.Type))
        {
            yield break;
        }
        if (logged.Event.Type == EventTypes.ChangesetPublished.Name)
        {
            foreach (var entry in EventPayloads.Items(logged.Event.Payload["entries"]).OfType<JsonObject>())
            {
                if (EventPayloads.Id(entry["entry"]) is { } id)
                {
                    yield return id;
                }
            }
        }
        else if (logged.Event.EntryId is { } entryId)
        {
            yield return entryId;
        }
    }
}

/// <summary>An entry's published state in sync's form, read on either side, and how it is compared and scrubbed.</summary>
internal static class SyncItems
{
    /// <summary>
    /// An entry's published state now. What the actor doesn't find is said to be gone, which another site's entry isn't: the change
    /// feed is refused for a reader with a site limit before it comes here, and what a sync settled is read whichever sites its actor reads.
    /// </summary>
    public static async ValueTask<SyncItem> ReadAsync(OperationContext ctx, Guid id, bool scrub, CancellationToken ct)
    {
        LoadedEntry loaded;
        try
        {
            loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NotFound)
        {
            // Gone (or created in a changeset that hasn't published): nothing of it is published.
            return new SyncItem(id, "", null, Live: false, Deleted: true);
        }
        var item = From(loaded);
        if (scrub)
        {
            item = Scrub(loaded.Type, item);
        }
        if (item.Live && loaded.Type.Manifest.AssetKind is not null && item.Invariant?["blob"] is JsonObject file && (string?)file["sha256"] is { Length: 64 } sha
            && await ctx.Platform.GetBlobAsync(sha, ct).ConfigureAwait(false) is { } blob)
        {
            var access = VisibilityRule.Parse(loaded.Entry.EffectiveVisibility) is { IsPublic: false } && ctx.AssetServer is { } server
                ? Media.RestrictedAssets.Sign(await server.RestrictedKeyAsync(ct).ConfigureAwait(false), id, blob.Sha256, Media.RestrictedAssets.ExpiryFor(ctx.Now))
                : null;
            item = item with { Blobs = [new SyncBlob(blob.Sha256, blob.Size, blob.MediaType, blob.Width, blob.Height, blob.Duration, (string?)file["name"]) { Access = access }] };
        }
        return item;
    }

    /// <summary>
    /// The first item of a scrubbed page that would replace a real [PersonalData] value here: the entry is live here with
    /// a value in such a field (not empty) that differs from the incoming one. New entries, and entries whose personal
    /// data here is already empty or equal, are fine.
    /// </summary>
    public static async ValueTask<SyncItem?> ReplacesPersonalDataAsync(OperationContext ctx, IReadOnlyList<SyncItem> items, CancellationToken ct)
    {
        foreach (var item in items.Where(i => i.Live))
        {
            if (ctx.Schema.FindType(item.Type) is not { } type || type.Fields.Where(f => f.PersonalData).Select(f => f.Key).ToList() is not { Count: > 0 } keys)
            {
                continue;
            }
            var here = await ReadAsync(ctx, item.Entry, scrub: false, ct).ConfigureAwait(false);
            if (!here.Live)
            {
                continue;
            }
            static bool Real(JsonNode? value) => value switch
            {
                null => false,
                JsonValue v when v.TryGetValue<string>(out var text) => text.Length > 0,
                JsonArray list => list.Count > 0,
                _ => true,
            };
            IEnumerable<(JsonObject? Here, JsonObject? There)> Parts() =>
                [(here.Invariant, item.Invariant), .. (here.Variants ?? new Dictionary<string, JsonObject>()).Select(v => ((JsonObject?)v.Value, item.Variants?.GetValueOrDefault(v.Key)))];
            if (Parts().Any(p => keys.Any(k => Real(p.Here?[k]) && !JsonNode.DeepEquals(p.Here?[k], p.There?[k]))))
            {
                return item;
            }
        }
        return null;
    }

    /// <summary>What is published of a loaded entry, as stored (in the running schema's shape).</summary>
    public static SyncItem From(LoadedEntry loaded)
    {
        var live = loaded.Entry.Lifecycle == "active" && loaded.AllParts.Any(p => p.Published is not null);
        if (!live)
        {
            return new SyncItem(loaded.Entry.Id, loaded.Entry.Type, loaded.Entry.SiteId, Live: false, Deleted: loaded.Entry.Lifecycle != "active");
        }
        return new SyncItem(loaded.Entry.Id, loaded.Type.Key, loaded.Entry.SiteId, Live: true, Deleted: false)
        {
            Parent = loaded.Placement?.ParentId,
            Visibility = VisibilityRule.Parse(loaded.Visibility) is { IsPublic: false } own ? own.Requirements : null,
            FirstPublishedAt = loaded.Invariant.Part.FirstPublishedAt,
            PublishUntil = loaded.Invariant.Part.PublishUntil,
            VariantPublishUntil = loaded.Variants.Select(v => (v.Key, Time: v.Value.Part.PublishUntil)).Where(v => v.Time is not null)
                .ToDictionary(v => v.Key, v => v.Time!.Value, StringComparer.Ordinal) is { Count: > 0 } times ? times : null,
            Invariant = loaded.Invariant.Published is { } invariant ? loaded.Invariant.Schema.Upgrade(invariant.Data) : null,
            Variants = loaded.Variants.Where(v => v.Value.Published is not null)
                .ToDictionary(v => v.Key, v => v.Value.Schema.Upgrade(v.Value.Published!.Data), StringComparer.Ordinal),
        };
    }

    /// <summary>A pending base's stored copy of what sync wrote, read again under the current model.</summary>
    public static string Content(SyncItem item) =>
        JsonSerializer.Serialize(new SyncWrittenItem
        {
            Type = item.Type,
            Live = item.Live,
            Deleted = item.Deleted,
            Parent = item.Parent,
            Invariant = item.Invariant,
            Variants = item.Variants,
            Visibility = item.Visibility,
            PublishUntil = item.PublishUntil,
            VariantPublishUntil = item.VariantPublishUntil,
        }, AroniaJson.Context.SyncWrittenItem);

    /// <summary>
    /// The hash a sync-written item has under <paramref name="schema"/> now: values are upgraded through renames and
    /// added fields, and visibility group renames are applied, so a model change alone doesn't look like an edit.
    /// </summary>
    public static string? ContentHash(ContentSchema schema, string content)
    {
        if (JsonSerializer.Deserialize(content, AroniaJson.Context.SyncWrittenItem) is not { } written)
        {
            return null;
        }
        var item = new SyncItem(Guid.Empty, written.Type, null, written.Live, written.Deleted)
        {
            Parent = written.Parent,
            Invariant = written.Invariant,
            Variants = written.Variants,
            Visibility = written.Visibility,
            PublishUntil = written.PublishUntil,
            VariantPublishUntil = written.VariantPublishUntil,
        };
        if (schema.FindType(item.Type) is { } type)
        {
            var renames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in schema.Manifest.VisibilityGroups ?? [])
            {
                foreach (var earlier in group.RenamedFrom ?? [])
                {
                    renames[earlier] = group.Key;
                }
            }
            var visibility = item.Visibility is { Count: > 0 } requirements
                ? VisibilityRule.Parse(string.Join('&', requirements.Select(r => string.Join('|', r)))).Rename(renames)
                : VisibilityRule.Public;
            item = item with
            {
                Visibility = visibility.IsPublic ? null : visibility.Requirements,
                Invariant = item.Invariant is { } invariant ? type.Invariant.Upgrade(invariant) : null,
                Variants = item.Variants?.ToDictionary(v => v.Key, v => type.Variant.Upgrade(v.Value), StringComparer.Ordinal),
            };
        }
        return Hash(item);
    }

    /// <summary>The hash a three-way check compares: liveness, parent and the parts' values, canonical (keys sorted).</summary>
    public static string Hash(SyncItem item)
    {
        var shape = new JsonObject
        {
            ["live"] = item.Live,
            ["deleted"] = item.Deleted,
            ["parent"] = item.Parent?.ToString(),
            ["invariant"] = item.Invariant?.DeepClone(),
            ["variants"] = item.Variants is null ? null : new JsonObject(item.Variants.Select(v => KeyValuePair.Create(v.Key, (JsonNode?)v.Value.DeepClone()))),
        };
        AddState(item, shape);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Query.QueryCursor.CanonicalWhere(shape)!)));
    }

    /// <summary>
    /// The base of an entry as loaded: the hash, and the published versions and non-value state the hash's model-independent
    /// parts record. With <paramref name="withoutHashPlacement"/>, the hash reads the page as unplaced while its state keeps
    /// the place: for a prepared after-state of a page publishing no longer has live in any language, which publishing leaves
    /// without a placement but with its drafted place.
    /// </summary>
    public static SyncBaseRow Base(LoadedEntry loaded, bool withoutHashPlacement = false)
    {
        var item = From(loaded);
        if (withoutHashPlacement && item.Live)
        {
            item = item with { Parent = null };
        }
        var stateItem = item with
        {
            Parent = loaded.Placement?.ParentId ?? loaded.CurrentParent,
            Visibility = VisibilityRule.Parse(loaded.Visibility) is { IsPublic: false } own ? own.Requirements : null,
            PublishUntil = loaded.Invariant.Part.PublishUntil,
            VariantPublishUntil = loaded.Variants.Select(v => (v.Key, Time: v.Value.Part.PublishUntil)).Where(v => v.Time is not null)
                .ToDictionary(v => v.Key, v => v.Time!.Value, StringComparer.Ordinal) is { Count: > 0 } times ? times : null,
        };
        var state = State(stateItem, loaded.AllParts.Select(p => (p.Locale, p.Published?.Id)));
        return new SyncBaseRow(Hash(item), state);
    }

    /// <summary>The base of an entry that is gone.</summary>
    public static SyncBaseRow Gone(Guid id)
    {
        var item = new SyncItem(id, "", null, Live: false, Deleted: true);
        return new SyncBaseRow(Hash(item), State(item, []));
    }

    private static string State(SyncItem item, IEnumerable<(string Locale, Guid? Id)> versions)
    {
        var shape = new JsonObject
        {
            ["live"] = item.Live,
            ["deleted"] = item.Deleted,
            ["parent"] = item.Parent?.ToString(),
        };
        if (item.Live)
        {
            shape["versions"] = new JsonObject(versions.Select(v => KeyValuePair.Create(v.Locale, (JsonNode?)v.Id?.ToString())));
        }
        AddState(item, shape);
        return Query.QueryCursor.CanonicalWhere(shape)!;
    }

    /// <summary>A visibility value's text inside a state, as <see cref="State"/> writes it.</summary>
    public static string StateVisibilityText(string value) =>
        Query.QueryCursor.CanonicalWhere(new JsonObject { ["visibility"] = value })![1..^1];

    private static void AddState(SyncItem item, JsonObject shape)
    {
        // Only when not public, so the hashes of entries recorded before visibility existed stay the same.
        if (Rule(item) is { IsPublic: false } rule)
        {
            shape["visibility"] = rule.Encoded;
        }
        // Only when set, so entries without an end time keep the hash they had before end times existed.
        if (item.PublishUntil is { } until)
        {
            shape["publishUntil"] = until.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }
        if (item.VariantPublishUntil is { Count: > 0 } variants)
        {
            shape["variantPublishUntil"] = new JsonObject(variants.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v =>
                KeyValuePair.Create(v.Key, (JsonNode?)v.Value.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture))));
        }
    }

    /// <summary>An item's own visibility as a rule (public when it has none).</summary>
    public static VisibilityRule Rule(SyncItem item) =>
        item.Visibility is { Count: > 0 } requirements ? VisibilityRule.Parse(string.Join('&', requirements.Select(r => string.Join('|', r)))) : VisibilityRule.Public;

    /// <summary>
    /// Replaces the values of the type's [PersonalData] fields (docs/spec/04-schema.md): the declared placeholder, with
    /// <c>{hash}</c> as 8 hex characters stable per entry and field; else, for a required text field, <c>scrubbed-{8 hex}</c>
    /// (the same for the same entry and field, so a unique field stays unique); else an empty list, the field's default
    /// when it can't be null, or null. The build (ARN0029) refuses fields where that wouldn't publish.
    /// </summary>
    public static SyncItem Scrub(ContentTypeSchema type, SyncItem item)
    {
        var personal = type.Fields.Where(f => f.PersonalData).ToList();
        if (personal.Count == 0 || !item.Live)
        {
            return item;
        }
        JsonObject? Clean(JsonObject? values)
        {
            if (values is null)
            {
                return null;
            }
            var copy = (JsonObject)values.DeepClone();
            foreach (var field in personal.Where(f => copy[f.Key] is not null))
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.Entry + "\n" + field.Key)))[..8];
                if (field.PersonalDataPlaceholder is { } placeholder)
                {
                    copy[field.Key] = placeholder.Replace("{hash}", hash, StringComparison.Ordinal);
                }
                else if (field.Required && field.Kind is FieldKind.Text or FieldKind.Slug)
                {
                    var generated = "scrubbed-" + hash;
                    copy[field.Key] = field.Manifest.Constraints?.MaxLength is { } max && max < generated.Length ? generated[..max] : generated;
                }
                else if (field.IsList)
                {
                    copy[field.Key] = new JsonArray();
                }
                else
                {
                    copy[field.Key] = field.Nullable ? null : field.Manifest.Default?.DeepClone();
                }
            }
            return copy;
        }
        return item with
        {
            Invariant = Clean(item.Invariant),
            Variants = item.Variants?.ToDictionary(v => v.Key, v => Clean(v.Value)!, StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// A page whose items' top-level fields all have their current keys: an earlier key of a renamed field
    /// (<c>RenamedFrom</c>) becomes the field's current key, and when both names are present the last in JSON order wins,
    /// as <c>entries.update</c> does. Keys the type doesn't know stay as they are.
    /// </summary>
    public static SyncChanges CurrentKeys(ContentSchema schema, SyncChanges page) =>
        page with { Items = [.. page.Items.Select(i => CurrentKeys(schema.FindType(i.Type), i))] };

    private static SyncItem CurrentKeys(ContentTypeSchema? type, SyncItem item) =>
        type is null ? item : item with
        {
            Invariant = CurrentKeys(type, item.Invariant),
            Variants = item.Variants?.ToDictionary(v => v.Key, v => CurrentKeys(type, v.Value)!, StringComparer.Ordinal),
        };

    private static JsonObject? CurrentKeys(ContentTypeSchema type, JsonObject? values)
    {
        if (values is null)
        {
            return null;
        }
        var result = new JsonObject();
        foreach (var (key, value) in values)
        {
            result[UpdateEntryHandler.FindField(type, key)?.Key ?? key] = value?.DeepClone();
        }
        return result;
    }

    /// <summary>
    /// The values a write may set: computed and retired fields are left out (they are read-only), retired ones at every
    /// depth (a whole object written without one keeps the value it has here).
    /// </summary>
    public static JsonObject Writable(ContentSchema schema, ContentTypeSchema type, JsonObject? values)
    {
        var result = new JsonObject();
        foreach (var (key, value) in values ?? [])
        {
            if (type.FindField(key) is { Retired: false } field && !type.Computed.Contains(field))
            {
                result[key] = value?.DeepClone();
            }
        }
        RetiredFields.Strip(schema, type, result);
        return result;
    }

    /// <summary>
    /// The ids an item points to: its parent, and the targets of its declared reference fields (references, assets, links,
    /// links in rich text, shared components), read through the model, not any <c>{ "id": … }</c> in the values.
    /// </summary>
    public static IEnumerable<Guid> References(ContentSchema schema, SyncItem item)
    {
        if (item.Parent is { } parent)
        {
            yield return parent;
        }
        if (schema.FindType(item.Type) is not { } type)
        {
            yield break;
        }
        var parts = new List<(PartSchema Schema, JsonObject Values)>();
        if (item.Invariant is { } invariant)
        {
            parts.Add((type.Invariant, invariant));
        }
        foreach (var values in item.Variants?.Values ?? [])
        {
            parts.Add((type.Variant, values));
        }
        foreach (var (part, values) in parts)
        {
            foreach (var occurrence in ValueWalker.References(schema, part, part.Upgrade(values)))
            {
                yield return occurrence.Target;
            }
        }
    }
}

internal sealed record SyncApplyOptions(bool Theirs, bool Scrub, bool Reset);

/// <summary>A source's row once a changeset that left the open state outside sync is settled, and the bases that recorded.</summary>
internal sealed record SyncSettlement(SyncSourceRow? Row, IReadOnlyList<(Guid Entry, SyncBaseRow Base)> Bases, ChangesetRow? Ended = null, int? Written = null);

/// <summary>
/// Applies another environment's changes here (docs/spec/11-dx-testing.md#environment-sync), the same way for a pull and a
/// push: a page goes into the source's sync changeset as a plan (upserts by id through the operations' handlers, so every
/// rule holds), with the cursor advanced in the same transaction, so a page is written once or not at all; the three-way
/// check leaves entries this environment changed since the last sync alone (conflicts) unless the incoming side is
/// taken; an entry that wouldn't write or publish here is set aside and reported, and the rest goes on; finishing
/// publishes the changeset through the publishing pipeline (or asks for a review where it needs an approval) and records
/// each entry's published state as the next sync's base.
/// </summary>
internal static class SyncApplier
{
    /// <summary>The files a page names are recorded as it says, before anything asks for one: what can't be a file's is refused whole.</summary>
    private static void CheckBlobs(SyncChanges page, string source, string direction)
    {
        for (var i = 0; i < page.Items.Count; i++)
        {
            var blobs = page.Items[i].Blobs ?? [];
            for (var j = 0; j < blobs.Count; j++)
            {
                if (blobs[j] is { Sha256: { Length: 64 } sha, Size: >= 0, MediaType.Length: > 0 } && !sha.AsSpan().ContainsAnyExcept("0123456789abcdef"))
                {
                    continue;
                }
                var detail = $"The page names a file of the entry {page.Items[i].Entry} without a SHA-256 (64 lower-case hex digits), a size and a media type.";
                throw direction == SyncDirections.Push
                    ? Fail.Usage(UsageReason.BadInput, detail, "Send the page as the other environment's sync.changes answered it.",
                        [new ProblemError($"/changes/items/{i}/blobs/{j}", "badInput", "not a file")])
                    : Fail.Unavailable(UnavailableReason.SyncSourceUnavailable, $"The sync source '{source}' answered something else than a change feed: {detail}",
                        "Check that its URL is an Aronia host's and that it runs the same version.");
            }
        }
    }

    /// <summary>
    /// The source row keys whose bases a sync shares: every row for the same source environment (a pull's configured
    /// source name and a push's <c>push:{id}</c>), sorted so writers take them in one order.
    /// </summary>
    private static async ValueTask<IReadOnlyList<string>> BaseKeysAsync(OperationContext ctx, string key, Guid? sourceId, CancellationToken ct)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal) { key };
        if (sourceId is { } id)
        {
            foreach (var source in await ctx.Platform.ListSyncSourcesAsync(ct).ConfigureAwait(false))
            {
                if (source.SourceId == id)
                {
                    keys.Add(source.Name);
                }
            }
        }
        return [.. keys];
    }

    /// <summary>
    /// The bases the last sync from any row of the source environment left: the newest stored base per entry (a row from
    /// before the bases were shared may hold an older one), the current row's on a tie.
    /// </summary>
    private static async ValueTask<Dictionary<Guid, SyncBaseRow>> BasesAsync(OperationContext ctx, IReadOnlyList<string> keys, string key,
        IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var bases = new Dictionary<Guid, SyncBaseRow>();
        foreach (var source in keys)
        {
            foreach (var (entry, baseRow) in await ctx.Platform.GetSyncEntriesAsync(source, ids, ct).ConfigureAwait(false))
            {
                if (!bases.TryGetValue(entry, out var known)
                    || (baseRow.SyncedAt ?? DateTimeOffset.MinValue) > (known.SyncedAt ?? DateTimeOffset.MinValue)
                    || (baseRow.SyncedAt == known.SyncedAt && source == key))
                {
                    bases[entry] = baseRow;
                }
            }
        }
        return bases;
    }

    /// <summary>
    /// Records these bases on every row of the source environment, so a pull and a push from it agree on what the last
    /// sync left. Each base keeps its own time: an immediate write is now, a settled changeset's is when it published,
    /// and storage refuses to replace a newer base with an older one. Cursors, pending changesets and pending bases stay
    /// with their own row.
    /// </summary>
    private static async ValueTask UpsertBasesAsync(OperationContext ctx, IReadOnlyList<string> keys,
        IReadOnlyCollection<(Guid Entry, SyncBaseRow Base)> bases, CancellationToken ct)
    {
        if (bases.Count == 0)
        {
            return;
        }
        foreach (var group in bases.GroupBy(b => b.Base.SyncedAt ?? ctx.Now))
        {
            var entries = group.ToList();
            foreach (var source in keys)
            {
                await ctx.Platform.UpsertSyncEntriesAsync(source, entries, group.Key, ct).ConfigureAwait(false);
            }
        }
    }

    public static async ValueTask<SyncResult> ApplyPageAsync(OperationContext ctx, string key, string direction, string? pullSource, SyncSourceRow? row, SyncChanges page,
        SyncApplyOptions options, CancellationToken ct, IReadOnlyList<(Guid Entry, SyncBaseRow Base)>? settled = null)
    {
        // Rule 16: sync writes every language as the source has it, and doesn't carry.
        ctx.MatchedCarryDisabled = true;
        var sourceLabel = pullSource ?? page.Environment.Name;
        if (row?.SourceId is { } known && page.Environment.Id is { } now && known != now && !options.Reset)
        {
            throw Fail.Conflict(ConflictReason.SyncSourceChanged,
                $"The source '{sourceLabel}' is now the environment {now} ({page.Environment.Name}), not {known} ({row.SourceName}) that the stored cursor was read from.",
                direction == SyncDirections.Pull ? "Pull again with reset (aronia sync pull --reset)." : "Push again with reset (aronia sync push --reset).");
        }
        if (page.Schema != ctx.Schema.Hash)
        {
            throw Fail.Conflict(ConflictReason.SchemaMismatch,
                $"The source '{sourceLabel}' runs the schema {page.Schema}, and this environment {ctx.Schema.Hash}: sync moves content, not schema.",
                "Deploy the same content model to both environments (and apply its schema plan), then sync again.");
        }
        if (direction == SyncDirections.Push && !options.Reset && (page.Since ?? "") != (row?.Cursor ?? ""))
        {
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"The page continues from '{page.Since}', and this environment has applied the source's changes up to '{row?.Cursor}'.",
                "Read sync.sources for the cursor and send the page from there (aronia sync push does).");
        }
        CheckBlobs(page, sourceLabel, direction);
        // Read the open changeset under its exclusive lock: a reviewer's write committed while sync waited for the
        // lock must be seen by the checks below (ADR 0022: changeset lock before entry locks).
        Guid? pending = null;
        if (row?.PendingChangeset is { } pendingCandidate && options.Reset is false
            && await ChangesetAccess.SeesAsync(ctx, pendingCandidate, ct).ConfigureAwait(false))
        {
            var lockedChangeset = await ChangesetRules.LockAsync(ctx, pendingCandidate, exclusive: true, ct).ConfigureAwait(false);
            if (lockedChangeset.State != ChangesetStates.Open)
            {
                // Published, sent to review or scheduled while this call waited for the lock: run again from the start,
                // which settles it or waits for it. Going on would lose the bases it leaves, or start a second changeset.
                throw new ProblemException(ChangesetRules.NotOpen(lockedChangeset, "It changed while this sync waited for it: sync again.").Problem) { RunAgain = true };
            }
            pending = pendingCandidate;
        }
        var items = options.Scrub
            ? [.. page.Items.Select(i => ctx.Schema.FindType(i.Type) is { } t ? SyncItems.Scrub(t, i) : i)]
            : page.Items;

        // What this environment has: each entry's published state, local drafts, and the base the last sync left.
        var ids = items.Select(i => i.Entry).Distinct().ToList();
        var referenced = items.Where(i => i.Live).SelectMany(i => SyncItems.References(ctx.Schema, i)).Distinct().ToList();
        var heads = await ctx.Content.GetEntryHeadsAsync([.. ids.Concat(referenced).Distinct()], ct).ConfigureAwait(false);
        var baseKeys = await BaseKeysAsync(ctx, key, page.Environment.Id ?? row?.SourceId, ct).ConfigureAwait(false);
        var bases = await BasesAsync(ctx, baseKeys, key, ids, ct).ConfigureAwait(false);
        foreach (var (entry, settledBase) in settled ?? [])
        {
            // A settled changeset's base is dated when it published: an older settlement must not shadow a newer
            // shared base read above (storage keeps the newer row too). On a tie the settled base is taken.
            if (!bases.TryGetValue(entry, out var existing)
                || (settledBase.SyncedAt ?? DateTimeOffset.MinValue) >= (existing.SyncedAt ?? DateTimeOffset.MinValue))
            {
                bases[entry] = settledBase;
            }
        }
        var localSince = await ctx.Platform.GetEnvironmentAsync(ct).ConfigureAwait(false) is { } stamped ? stamped.AdoptedAt ?? stamped.CreatedAt : DateTimeOffset.MinValue;
        var conflicts = new List<SyncConflict>();
        var unchanged = new List<(Guid Entry, SyncBaseRow Base)>();
        var accepted = new List<Accepted>();
        var pendingLeaves = new HashSet<Guid>();
        var createdRemovals = new HashSet<Guid>();
        var pendingBases = pending is { } pendingId
            ? (await ctx.Platform.GetSyncPendingBasesAsync(key, pendingId, ids, ct).ConfigureAwait(false)).ToDictionary()
            : new Dictionary<Guid, SyncBaseRow>();
        var pendingStates = new Dictionary<Guid, PendingState>();
        ChangesetRow? pendingRow = null;
        if (pending is { } pendingChangesetId)
        {
            using var everySite = ctx.ReadEverySite();
            pendingRow = await ctx.Content.GetChangesetAsync(pendingChangesetId, ct).ConfigureAwait(false);
            var draftEntries = (await ctx.Content.GetChangesetDraftPartsAsync(pendingChangesetId, ids, ct).ConfigureAwait(false)).Select(d => d.EntryId);
            var pendingChanges = await ctx.Content.GetChangesAsync(pendingChangesetId, ids, ct).ConfigureAwait(false);
            var inChangeset = draftEntries.Concat(pendingChanges.Select(c => c.EntryId)).ToHashSet();
            var candidates = ids.Where(inChangeset.Contains).ToList();
            if (candidates.Count > 0 && pendingRow is not null)
            {
                var plans = await ChangesetPublishing.LoadPlansAsync(ctx, pendingRow, null, lockEntries: false, ct, entries: candidates).ConfigureAwait(false);
                foreach (var outcome in Publisher.Prepare(ctx, plans, pendingChangesetId))
                {
                    var (pendingBase, pendingItem) = await PendingStateAsync(ctx, outcome, ct).ConfigureAwait(false);
                    pendingStates[outcome.After.Entry.Id] = new PendingState(pendingBase, pendingItem,
                        outcome.Before.CurrentParent, outcome.Before.Variants.Keys.ToHashSet(StringComparer.Ordinal));
                }
            }
        }
        // The page's entries have the types it says, and the others it refers to those they have here.
        var incomingTypes = items.GroupBy(i => i.Entry).ToDictionary(g => g.Key, g => g.Last().Type);
        string? TargetType(Guid id) => incomingTypes.GetValueOrDefault(id) ?? (heads.TryGetValue(id, out var target) ? EntryLoader.CurrentType(ctx.Schema, target.Type) : null);

        // a. Decide every item first, without writing or marking anything. A reviewer's work is checked before any
        // exit that would take the entry out of the changeset, and a conflict leaves the changeset as it was.
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var type = ctx.Schema.FindType(item.Type);
            if (item.Live && type is null)
            {
                conflicts.Add(new SyncConflict(item.Entry, item.Type, "unknownType", $"'{item.Type}' isn't a type of this model."));
                continue;
            }
            SyncItem? here = null;
            SyncBaseRow? hereBase = null;
            SyncBaseRow? existingBase = null;
            var hasBase = false;
            IReadOnlyList<string> unpublishedHere = [];
            IReadOnlySet<string> targetVariants = new HashSet<string>(StringComparer.Ordinal);
            Guid? hereParent = null;
            var draftedHere = false;
            var publishedHere = false;
            var createdInPending = false;
            if (heads.TryGetValue(item.Entry, out var head) && (head.CreatedIn is null || head.CreatedIn == pending))
            {
                if (head.CreatedIn is null)
                {
                    var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(item.Entry), lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
                    here = SyncItems.From(loaded);
                    hereBase = SyncItems.Base(loaded);
                    hereParent = loaded.CurrentParent;
                    targetVariants = loaded.Variants.Keys.ToHashSet(StringComparer.Ordinal);
                    // Written in this environment: since its identity was stamped or adopted (what a restored copy brought isn't).
                    var drafts = await ctx.Content.GetDraftsAsync(item.Entry, ct).ConfigureAwait(false);
                    hasBase = bases.TryGetValue(item.Entry, out existingBase);
                    draftedHere = drafts.Any(d => d.UpdatedAt >= localSince
                        && (d.ChangesetId is { } draftChangeset
                            ? draftChangeset != pending
                            : d.ChangedFields.Count > 0 || !hasBase || (existingBase!.State is null && pending is not null)));
                    unpublishedHere = [.. loaded.AllParts.Where(part => part.Published is null).Select(part => part.Locale)];
                    publishedHere = loaded.AllParts.Any(part => part.Published is { } version && version.CreatedAt >= localSince);
                }
                else
                {
                    createdInPending = true;
                }
            }
            else if (head is not null)
            {
                // Created in another changeset here, not published: this environment's own work under the same id.
                conflicts.Add(new SyncConflict(item.Entry, item.Type, "changedHere", "The entry is drafted here in another changeset and isn't published."));
                continue;
            }
            var incoming = SyncItems.Hash(item);
            var hasPendingState = pendingStates.TryGetValue(item.Entry, out var pendingState);
            var pendingMatches = hasPendingState && SyncItems.Hash(pendingState!.Item) == incoming;
            // The reviewer check comes first: a conflict keeps exactly what the changeset had.
            if (hasPendingState && !pendingMatches && ChangedInReview(ctx, pendingState!, pendingBases) && !options.Theirs)
            {
                conflicts.Add(new SyncConflict(item.Entry, item.Type, "changedHere",
                    "Changed here in the sync changeset since sync wrote it: left as it is (sync with theirs to take the incoming state)."));
                continue;
            }
            var sameAsHere = false;
            if (here is not null)
            {
                var hereHash = SyncItems.Hash(here);
                if (hereHash == incoming)
                {
                    if (!hasPendingState || pendingMatches)
                    {
                        unchanged.Add((item.Entry, UnchangedBase(here, hereHash, hereBase!, bases)));
                        continue;
                    }
                    sameAsHere = true;
                }
                // The source still has it live, with an end time that has passed here, and it is already down here: the
                // source's worker will take it down next too. Leaving it as it is (and recording where it is here as the
                // base) settles repeated syncs instead of bringing it up only to take it down again.
                if (!pendingMatches && !sameAsHere && !here.Live && !here.Deleted && item.Live && item.PublishUntil is { } ended && ended <= ctx.Now)
                {
                    if (hasPendingState)
                    {
                        pendingLeaves.Add(item.Entry);
                    }
                    unchanged.Add((item.Entry, UnchangedBase(here, hereHash, hereBase!, bases)));
                    continue;
                }
                // The three-way check: against the base the last sync left, else (never synced) whether this environment wrote it.
                // An entry deleted here since the last sync is changed here too: it comes back only with theirs.
                var changedHere = draftedHere || (!hasBase
                    ? publishedHere
                    : existingBase!.State is null
                        ? existingBase.Hash != hereHash
                        : !here.Live ? existingBase.State != hereBase!.State : existingBase.Hash != hereHash && existingBase.State != hereBase!.State);
                if (changedHere && !options.Theirs)
                {
                    conflicts.Add(new SyncConflict(item.Entry, item.Type, "changedHere",
                        "Changed here since the last sync: left as it is (sync with theirs to take the incoming state)."));
                    continue;
                }
                if (pendingMatches)
                {
                    // The changeset already has what the source sends: leave it alone.
                    continue;
                }
                if (sameAsHere)
                {
                    // The open changeset held something else: it leaves, and the item equals what is published here.
                    pendingLeaves.Add(item.Entry);
                    unchanged.Add((item.Entry, UnchangedBase(here, hereHash, hereBase!, bases)));
                    continue;
                }
            }
            else
            {
                if (pendingMatches)
                {
                    continue;
                }
                if (!hasPendingState && !item.Live)
                {
                    // Nothing here to take down.
                    continue;
                }
            }
            if (item.Live && Invalid(ctx, type!, item, TargetType) is { } why)
            {
                // It wouldn't write or publish here (its values break a rule of the model): set aside, the rest goes on.
                conflicts.Add(new SyncConflict(item.Entry, item.Type, "invalid", why));
                continue;
            }
            if (hasPendingState && createdInPending && !item.Live)
            {
                // Created in the open changeset and the source no longer has it live: a root of the closed set that leaves.
                createdRemovals.Add(item.Entry);
                continue;
            }
            accepted.Add(new Accepted(item,
                hasPendingState && createdInPending ? pendingState!.Item : here,
                unpublishedHere,
                hasPendingState && createdInPending ? pendingState!.Variants : targetVariants,
                hasPendingState && createdInPending ? pendingState!.HereParent : hereParent,
                CreatedInPending: hasPendingState && createdInPending,
                WasInChangeset: hasPendingState));
        }

        // References: each to an entry this environment has, or one this page writes. Then b: from what is left
        // accepted, work out the closed set that leaves the changeset. A created root stays and becomes a conflict
        // when a member of its own set that isn't accepted here holds a reviewer's work. An item left out keeps what the
        // changeset has for it, which may depend on what leaves: so the set is worked out again until nothing changes.
        bool Here(Guid id) => heads.TryGetValue(id, out var h) && (h.CreatedIn is null || h.CreatedIn == pending);
        var closedRemovals = new HashSet<Guid>();
        while (true)
        {
            var live = accepted.Where(a => a.Item.Live).ToList();
            var missing = SyncReferences.Missing([.. live.Select(a => (a.Item.Entry, (IReadOnlyCollection<Guid>)[.. SyncItems.References(ctx.Schema, a.Item)]))], Here, ct);
            foreach (var (index, reference) in missing)
            {
                conflicts.Add(new SyncConflict(live[index].Item.Entry, live[index].Item.Type, "missingReference",
                    $"It refers to the entry {reference}, which this environment doesn't have and the page doesn't bring."));
            }
            if (missing.Count > 0)
            {
                var left = missing.Select(m => live[m.Index].Item.Entry).ToHashSet();
                accepted.RemoveAll(a => a.Item.Live && left.Contains(a.Item.Entry));
                continue;
            }
            closedRemovals.Clear();
            var setAside = false;
            if (createdRemovals.Count > 0 && pending is { } createdPendingId && pendingRow is not null)
            {
                var closure = await CreatedRemovalClosureAsync(ctx, createdPendingId, createdRemovals, accepted, ct).ConfigureAwait(false);
                // Pending bases of what the closure brought in that the page itself didn't name.
                var extraBaseIds = closure.All.Where(id => !pendingBases.ContainsKey(id)).ToList();
                if (extraBaseIds.Count > 0)
                {
                    foreach (var (entry, baseRow) in await ctx.Platform.GetSyncPendingBasesAsync(key, createdPendingId, extraBaseIds, ct).ConfigureAwait(false))
                    {
                        pendingBases[entry] = baseRow;
                    }
                }
                var acceptedIds = accepted.Select(a => a.Item.Entry).ToHashSet();
                var blockers = new List<Guid>();
                if (!options.Theirs)
                {
                    foreach (var member in closure.All.Order())
                    {
                        if (acceptedIds.Contains(member))
                        {
                            continue;
                        }
                        var state = await PendingStateOfAsync(ctx, pendingRow, createdPendingId, member, pendingStates, ct).ConfigureAwait(false);
                        if (ChangedInReview(ctx, state, pendingBases) || conflicts.Any(c => c.Entry == member && c.Reason == "changedHere"))
                        {
                            blockers.Add(member);
                        }
                    }
                }
                if (blockers.Count > 0)
                {
                    // Only the roots that a reviewer's work depends on stay. The others leave with their own sets.
                    foreach (var root in createdRemovals.Order().ToList())
                    {
                        var own = await CreatedRemovalClosureAsync(ctx, createdPendingId, [root], accepted, ct).ConfigureAwait(false);
                        var blocking = blockers.Where(own.All.Contains).ToList();
                        if (blocking.Count == 0)
                        {
                            continue;
                        }
                        createdRemovals.Remove(root);
                        var rootType = incomingTypes.GetValueOrDefault(root)
                            ?? (heads.TryGetValue(root, out var rootHead) ? EntryLoader.CurrentType(ctx.Schema, rootHead.Type) : null);
                        conflicts.Add(new SyncConflict(root, rootType, "changedHere",
                            $"The sync changeset holds a reviewer's work on the entry {blocking[0]}{(blocking.Count == 1 ? "" : " and others")}, which depends on this entry, which the source no longer has live: left as it is (sync with theirs to take the source's state)."));
                    }
                    closure = await CreatedRemovalClosureAsync(ctx, createdPendingId, createdRemovals, accepted, ct).ConfigureAwait(false);
                }
                foreach (var member in closure.All.Order())
                {
                    var a = accepted.FirstOrDefault(x => x.Item.Entry == member);
                    if (a is not null)
                    {
                        accepted.Remove(a);
                        setAside = true;
                        conflicts.Add(new SyncConflict(member, a.Item.Type, "invalid",
                            SetAsideReason(closure.Reasons.GetValueOrDefault(member, $"It depends on the entry {createdRemovals.First()}, which the source no longer has live."))));
                        continue;
                    }
                    if (createdRemovals.Contains(member) || pendingLeaves.Contains(member) || conflicts.Any(c => c.Entry == member))
                    {
                        // A pending leave is already settled as unchanged here: it leaves without being reported (#1054).
                        continue;
                    }
                    var memberState = await PendingStateOfAsync(ctx, pendingRow!, createdPendingId, member, pendingStates, ct).ConfigureAwait(false);
                    if (ChangedInReview(ctx, memberState, pendingBases))
                    {
                        // A reviewer's work leaves only with --theirs, and is not reported as set aside.
                        continue;
                    }
                    var type = EntryLoader.CurrentType(ctx.Schema, memberState.Item.Type);
                    conflicts.Add(new SyncConflict(member, type, "invalid",
                        SetAsideReason(closure.Reasons.GetValueOrDefault(member, $"It depends on the entry {createdRemovals.First()}, which the source no longer has live."))));
                }
                closedRemovals.UnionWith(closure.InChangeset);
            }
            if (!setAside)
            {
                break;
            }
        }

        // Files: a push needs this environment to have them; a pull records them to fetch from the source on first use.
        var blobs = accepted.SelectMany(a => (a.Item.Blobs ?? []).Select(b => (Blob: b, a.Item.Entry))).DistinctBy(b => b.Blob.Sha256).ToList();
        // Read without the collector's key-share lock (a row lock would take a transaction id before the entry locks below).
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (blob, _) in blobs)
        {
            if (await ctx.Platform.GetBlobAsync(blob.Sha256, ct).ConfigureAwait(false) is not null)
            {
                present.Add(blob.Sha256);
            }
        }
        var absent = blobs.Where(b => !present.Contains(b.Blob.Sha256)).ToList();
        if (direction == SyncDirections.Push && absent.Count > 0)
        {
            return new SyncResult(key, "missingBlobs", pending, [], conflicts, true)
            {
                Cursor = row?.Cursor, MissingBlobs = [.. absent.Select(b => new SyncBlobRef(b.Blob.Sha256, b.Entry, b.Blob.Name))], DryRun = ctx.DryRun,
            };
        }

        // Before the steps: an entry deleted here that is live there is restored in the changeset (publishing it restores
        // it with its values); parts published there and unpublished here are forked into it (so they publish).
        var restores = accepted.Where(a => a.Item.Live && a.Here is { Deleted: true }).Select(a => a.Item.Entry).ToList();
        var forks = accepted.Where(a => a.ToPublish.Count > 0).Select(a => (a.Item.Entry, a.ToPublish)).ToList();
        var timeChanges = TimeChanges(accepted);
        var steps = Steps(ctx, Order(ctx.Schema, [.. accepted.Select(a => a.Item)], ct), accepted.ToDictionary(a => a.Item.Entry));
        if (steps.Any(s => s.Visibility is not null) && !ctx.Actor.HasPermission(Operations.Access.Permissions.ContentVisibility))
        {
            // Changing an entry's visibility needs content.visibility, as entries.setVisibility does, whichever way it goes:
            // a page item that is public carries no visibility, but it makes a members-only entry here public.
            var changed = steps.Count(s => s.Visibility is not null);
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"The page changes the visibility of {(changed == 1 ? "1 entry" : $"{changed} entries")} here, which needs the permission '{Operations.Access.Permissions.ContentVisibility}'.",
                "Sync with a token whose actor has content.visibility (an editor's), or don't sync those entries.");
        }
        // What each accepted pending entry needs: a published entry is taken out and written again; a created live
        // entry stays and only loses the languages the source no longer has.
        var rewriteRemovals = accepted.Where(a => a.WasInChangeset && !a.CreatedInPending).Select(a => a.Item.Entry).ToHashSet();
        var drops = new Dictionary<Guid, List<string>>();
        foreach (var a in accepted.Where(a => a.CreatedInPending && a.Item.Live))
        {
            var state = pendingStates[a.Item.Entry];
            var gone = state.Variants.Concat(state.Item.Variants?.Keys ?? [])
                .Where(locale => a.Item.Variants?.ContainsKey(locale) != true)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (gone.Count > 0)
            {
                drops[a.Item.Entry] = gone;
            }
        }
        var plan = new PlanDocument
        {
            Changeset = new PlanChangeset { Title = $"Sync from {sourceLabel}", Description = $"Content {(direction == SyncDirections.Pull ? "pulled" : "pushed")} from {page.Environment.Name} ({page.Environment.Kind}).", Id = pending },
            Steps = steps,
            Publish = false,
        };
        IReadOnlyList<PlanStepResult> written = [];
        Guid? changeset = pending;
        if (steps.Count > 0 || rewriteRemovals.Count > 0 || pendingLeaves.Count > 0 || closedRemovals.Count > 0 || drops.Count > 0)
        {
            // c. Lock every entry this call writes or takes out in one call, before the first write (ADR 0022), the
            // blob rows included.
            await PlanExecutor.LockAsync(ctx, plan, key => throw Fail.Usage(UsageReason.BadInput, $"A sync plan has no keys ('{key}')."), ct,
                also: rewriteRemovals.Concat(pendingLeaves).Concat(closedRemovals).Concat(drops.Keys)).ConfigureAwait(false);
            if (closedRemovals.Count > 0 && pending is { } placementPending)
            {
                // Placement under each created page of a closed set is taken before the first write too (ADR 0022).
                var closedHeads = await ctx.Content.GetEntryHeadsAsync([.. closedRemovals.Order()], ct).ConfigureAwait(false);
                foreach (var entry in closedRemovals.Order())
                {
                    if (closedHeads.TryGetValue(entry, out var closedHead) && closedHead.CreatedIn == placementPending && closedHead.SiteId is { } siteId)
                    {
                        await ctx.Content.LockPlacementAsync(siteId, placementPending, entry, beforeWrites: true, ct).ConfigureAwait(false);
                    }
                }
            }
            if (pending is { } openPendingId)
            {
                // Published entries the changeset held are taken out whole before they are written from the published
                // state; languages a created entry no longer has are taken out of its drafts; pending leaves go too.
                foreach (var entry in rewriteRemovals.Order())
                {
                    var suppressed = ctx.SuppressChangesetEntryRemoved;
                    ctx.SuppressChangesetEntryRemoved = true;
                    try
                    {
                        await ctx.StepAsync(new RemoveChangesetEntryHandler(), new RemoveChangesetEntry { Changeset = openPendingId, Entry = new EntryRef(entry) }, ct)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        ctx.SuppressChangesetEntryRemoved = suppressed;
                    }
                }
                foreach (var entry in pendingLeaves.Where(entry => !closedRemovals.Contains(entry)).Order())
                {
                    await ctx.StepAsync(new RemoveChangesetEntryHandler(), new RemoveChangesetEntry { Changeset = openPendingId, Entry = new EntryRef(entry) }, ct)
                        .ConfigureAwait(false);
                }
                foreach (var (entry, parts) in drops.OrderBy(d => d.Key))
                {
                    await ctx.StepAsync(new RemoveChangesetEntryHandler(), new RemoveChangesetEntry { Changeset = openPendingId, Entry = new EntryRef(entry), Parts = parts }, ct)
                        .ConfigureAwait(false);
                }
            }
            foreach (var (blob, asset) in absent)
            {
                await ctx.Platform.InsertBlobAsync(new BlobRow(blob.Sha256, blob.Size, blob.MediaType, Media.BlobKeys.NewBlob(blob.Sha256), blob.Width, blob.Height, blob.Duration,
                    new JsonObject
                    {
                        ["name"] = blob.Name,
                        ["fallthrough"] = new JsonObject { ["source"] = pullSource, ["asset"] = asset.ToString(), ["name"] = blob.Name ?? "file" },
                    }, ctx.Now, ctx.Actor.ToRef()), ct).ConfigureAwait(false);
            }
            if ((restores.Count > 0 || forks.Count > 0 || timeChanges.Count > 0) && changeset is null)
            {
                var created = await ctx.StepAsync(new CreateChangesetHandler(), new CreateChangeset
                {
                    Title = plan.Changeset.Title,
                    Description = plan.Changeset.Description,
                    Kind = ChangesetKinds.Sync,
                }, ct).ConfigureAwait(false);
                changeset = created.Id;
                // Nobody else sees the changeset before this transaction commits, so it needs no changeset or placement locks.
                ctx.CreatedChangesets.Add(created.Id);
                // A confirm token binds to what the sync changes, not to the new changeset's id (as a plan's does).
                ctx.ObserveAs(created.Id, "plan-changeset");
                plan = plan with { Changeset = plan.Changeset with { Id = created.Id } };
            }
            if (restores.Count > 0)
            {
                var recorded = (await ctx.Content.GetChangesAsync(changeset!.Value, restores, ct).ConfigureAwait(false))
                    .Where(c => c.Kind == ChangeKinds.Restore).Select(c => c.EntryId).ToHashSet();
                foreach (var entry in restores.Where(e => !recorded.Contains(e)))
                {
                    await ctx.StepAsync(new RestoreEntryHandler(), new RestoreEntry { Entry = new EntryRef(entry), Changeset = changeset }, ct).ConfigureAwait(false);
                }
            }
            foreach (var (entry, parts) in forks)
            {
                await ctx.StepAsync(new AddChangesetEntryHandler(), new AddChangesetEntry { Changeset = changeset!.Value, Entry = new EntryRef(entry), Parts = parts, From = Forking.FromShared }, ct)
                    .ConfigureAwait(false);
            }
            IReadOnlyList<PlanStepResult> appliedSteps = [];
            if (steps.Count > 0)
            {
                PlanApplyResult applied;
                ctx.DepthCheckedByPublish = true;
                ctx.MovesUnderCreatedParents = true;
                ctx.KeepsDeletedReferences = true;
                // An entry live at the source with no published language is created without a language: its invariant part
                // alone, with no variant drafted (its create handler skips the default language's empty draft).
                ctx.CreatedWithoutLanguage = accepted
                    .Where(a => a.Item.Live && a.Item.Variants is not { Count: > 0 })
                    .Select(a => a.Item.Entry)
                    .ToHashSet();
                try
                {
                    applied = await PlanExecutor.ApplyAsync(ctx, plan, ChangesetKinds.Sync, ct).ConfigureAwait(false);
                }
                finally
                {
                    ctx.DepthCheckedByPublish = false;
                    ctx.MovesUnderCreatedParents = false;
                    ctx.KeepsDeletedReferences = false;
                    ctx.CreatedWithoutLanguage = null;
                }
                appliedSteps = applied.Steps;
                changeset = applied.Changeset ?? changeset;
            }
            if (changeset is { } syncChangeset)
            {
                foreach (var change in timeChanges)
                {
                    await ctx.StepAsync(new CarriedPublishUntilHandler(), OperationContext.DescriptorOf(typeof(SetPublishUntil)), new CarriedPublishUntil
                    {
                        Entry = new EntryRef(change.Entry),
                        PublishUntil = change.Time,
                        Locales = change.Locale is null ? null : [change.Locale],
                        Changeset = syncChangeset,
                    }, ct).ConfigureAwait(false);
                }
            }
            if (pending is { } closedPendingId && closedRemovals.Count > 0)
            {
                // The closed set leaves as one, after the page's own steps were written out of its way.
                await ctx.StepAsync(new RemoveChangesetEntriesHandler(), OperationContext.DescriptorOf(typeof(RemoveChangesetEntry)),
                    new RemoveChangesetEntries { Changeset = closedPendingId, Entries = [.. closedRemovals.Order()] }, ct).ConfigureAwait(false);
            }
            IReadOnlyList<PlanStepResult> restored = [];
            if (restores.Count > 0)
            {
                var restoredSteps = restores.Select(e => new PlanStepResult(-1, "restore", e, "restored")).ToList();
                restored = changeset is { } restoring ? await PlanExecutor.NameAsync(ctx, restoredSteps, restoring, ct).ConfigureAwait(false) : restoredSteps;
            }
            written = [.. restored, .. appliedSteps];
        }
        await ctx.Platform.UpsertSyncSourceAsync(new SyncSourceRow(key, direction, page.Environment.Id, page.Environment.Name, page.Environment.Kind, page.Next, changeset,
            CaughtUp: !page.More, ctx.Now, row?.LastPublishedAt, ctx.Now), ct).ConfigureAwait(false);
        await UpsertBasesAsync(ctx, baseKeys, [.. settled ?? [], .. unchanged], ct).ConfigureAwait(false);
        // Pending bases record what sync itself writes (never a reviewer's entries or further edits). A page that
        // writes into the same open changeset updates the rows of the entries it writes and keeps the rest.
        if (changeset is { } writtenChangeset && accepted.Count > 0)
        {
            var candidates = accepted.Select(a => a.Item.Entry).Distinct().ToList();
            var held = (await ctx.Content.GetChangesetDraftPartsAsync(writtenChangeset, candidates, ct).ConfigureAwait(false)).Select(d => d.EntryId)
                .Concat((await ctx.Content.GetChangesAsync(writtenChangeset, candidates, ct).ConfigureAwait(false)).Select(c => c.EntryId))
                .ToHashSet();
            var stillWritten = candidates.Where(held.Contains).ToHashSet();
            if (stillWritten.Count > 0)
            {
                await RecordWrittenPendingBasesAsync(ctx, key, writtenChangeset, stillWritten,
                    replace: pending != writtenChangeset, ct).ConfigureAwait(false);
            }
        }
        else if (changeset is null)
        {
            await ctx.Platform.DeleteSyncPendingBasesAsync(key, ct).ConfigureAwait(false);
        }
        await ctx.Platform.MarkSyncConflictsAsync(key, [.. conflicts.Where(c => c.Reason == "changedHere").Select(c => c.Entry)], ctx.Now, ct).ConfigureAwait(false);
        // Whatever the page settled (written, unchanged, gone, reported for another reason) no longer waits as a conflict.
        var stillConflicted = conflicts.Where(c => c.Reason == "changedHere").Select(c => c.Entry).ToHashSet();
        await ctx.Platform.ClearSyncConflictsAsync(key, [.. ids.Where(id => !stillConflicted.Contains(id))], ct).ConfigureAwait(false);
        var step = written.Count == 0 && conflicts.Count == 0 && changeset is null && !page.More ? "upToDate" : direction == SyncDirections.Pull ? "pulled" : "pushed";
        if (written.Count > 0 || conflicts.Count > 0)
        {
            ctx.Emit(EventTypes.SyncApplied, null, changeset, new SyncAppliedPayload(key, direction, step, page.Environment.Id, changeset, written.Count(w => w.Outcome != "unchanged"),
                conflicts.Count, page.Next), AroniaJson.Context.SyncAppliedPayload);
        }
        return new SyncResult(key, step, changeset, written, conflicts, page.More || changeset is not null) { Cursor = page.Next, DryRun = ctx.DryRun };
    }

    private static SyncBaseRow UnchangedBase(SyncItem here, string hash, SyncBaseRow hereBase, IReadOnlyDictionary<Guid, SyncBaseRow> bases) =>
        here.Live
            ? hereBase
            : bases.TryGetValue(here.Entry, out var last) && last.Hash == hash
                ? last
                : new SyncBaseRow(hash);

    private sealed record SyncTimeChange(Guid Entry, string? Locale, DateTimeOffset? Time);

    /// <summary>The end times that differ between the page and what this environment has: the invariant part's (Locale null) and each published variant's.</summary>
    private static List<SyncTimeChange> TimeChanges(IReadOnlyList<Accepted> accepted)
    {
        var result = new List<SyncTimeChange>();
        foreach (var a in accepted.Where(x => x.Item.Live))
        {
            var existing = a.Here;
            if (existing?.PublishUntil != a.Item.PublishUntil)
            {
                result.Add(new SyncTimeChange(a.Item.Entry, null, a.Item.PublishUntil));
            }
            // End times belong to any variant, published or not: changed and cleared ones too.
            var locales = (a.Item.Variants?.Keys ?? [])
                .Concat(a.Item.VariantPublishUntil?.Keys ?? [])
                .Concat(existing?.VariantPublishUntil?.Keys ?? [])
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);
            foreach (var locale in locales)
            {
                // A target without this variant has no part to hold its time: leave it out until the source publishes
                // the language and writes the variant here.
                if (a.Item.Variants?.ContainsKey(locale) != true && !a.TargetVariants.Contains(locale))
                {
                    continue;
                }
                var had = existing?.VariantPublishUntil?.TryGetValue(locale, out var previous) == true ? previous : (DateTimeOffset?)null;
                var has = a.Item.VariantPublishUntil?.TryGetValue(locale, out var next) == true ? next : (DateTimeOffset?)null;
                if (had != has)
                {
                    result.Add(new SyncTimeChange(a.Item.Entry, locale, has));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// An item the page writes: the incoming state, the state it is compared with and written from (the published one,
    /// or for an entry created in the changeset its pending one), the parts published here but unpublished there, the
    /// variants the target has and its current parent.
    /// </summary>
    private sealed record Accepted(SyncItem Item, SyncItem? Here, IReadOnlyList<string> UnpublishedHere,
        IReadOnlySet<string> TargetVariants, Guid? HereParent, bool CreatedInPending, bool WasInChangeset)
    {
        /// <summary>
        /// The parts published there that exist here unpublished (taken down, or deleted with the entry): forked into the
        /// changeset so publishing it publishes them, even where their values here are already the same.
        /// </summary>
        public IReadOnlyList<string> ToPublish => !Item.Live ? [] :
            [.. UnpublishedHere.Where(locale => locale == PartRow.Invariant ? Item.Invariant is not null : Item.Variants?.ContainsKey(locale) == true)
                .Select(locale => locale == PartRow.Invariant ? "invariant" : locale)];
    }

    /// <summary>
    /// Why an incoming live entry wouldn't write or publish here, or null: its values don't normalise for the model (a
    /// write would refuse them), or break a field rule publishing checks (a required value missing, a pattern, a length).
    /// </summary>
    private static string? Invalid(OperationContext ctx, ContentTypeSchema type, SyncItem item, Func<Guid, string?> targetType)
    {
        var parts = new List<(PartSchema Schema, JsonObject Values, string? Locale)>();
        if (item.Invariant is { } invariant)
        {
            parts.Add((type.Invariant, invariant, null));
        }
        foreach (var (locale, values) in item.Variants ?? new Dictionary<string, JsonObject>())
        {
            parts.Add((type.Variant, values, locale));
        }
        foreach (var (schema, values, locale) in parts)
        {
            try
            {
                Drafts.Prepare(type, new JsonObject(), SyncItems.Writable(ctx.Schema, type, values), null, new ValueNormalizer(ctx.Schema) { MaxRichTextNodes = ctx.RichText.MaxNodes });
            }
            catch (ProblemException ex)
            {
                return (ex.Problem.Detail ?? ex.Problem.Title) + (locale is null ? "" : $" (in '{locale}')");
            }
            if (FieldValues.Check(schema, schema.Upgrade(values), ctx.Schema, ctx.Patterns, targetType: targetType) is { Count: > 0 } issues)
            {
                return string.Join(" ", issues.Select(i => i.Message + (locale is null ? "" : $" in '{locale}'") + "."));
            }
        }
        return null;
    }

    private sealed record PendingState(SyncBaseRow Base, SyncItem Item, Guid? HereParent, IReadOnlySet<string> Variants);

    private sealed record CreatedClosure(HashSet<Guid> All, HashSet<Guid> InChangeset, Dictionary<Guid, string> Reasons);

    /// <summary>Whether what the open changeset holds of an entry differs from what sync last wrote there: a reviewer's work.</summary>
    private static bool ChangedInReview(OperationContext ctx, PendingState pending, IReadOnlyDictionary<Guid, SyncBaseRow> pendingBases)
    {
        if (!pendingBases.TryGetValue(pending.Item.Entry, out var writtenBase))
        {
            // Sync wrote nothing for this entry in the changeset: what is there is a reviewer's.
            return true;
        }
        var writtenHash = writtenBase.Content is { } content ? SyncItems.ContentHash(ctx.Schema, content) ?? writtenBase.Hash : writtenBase.Hash;
        return pending.Item.Live
            ? writtenHash != pending.Base.Hash
            : writtenHash != pending.Base.Hash || writtenBase.State != pending.Base.State;
    }

    /// <summary>The pending state of one entry in the open changeset, from its published state and the changeset's drafts and changes.</summary>
    private static async ValueTask<PendingState> PendingStateOfAsync(OperationContext ctx, ChangesetRow pendingRow, Guid pendingId, Guid entry,
        Dictionary<Guid, PendingState> cache, CancellationToken ct)
    {
        if (cache.TryGetValue(entry, out var known))
        {
            return known;
        }
        using var everySite = ctx.ReadEverySite();
        var plans = await ChangesetPublishing.LoadPlansAsync(ctx, pendingRow, null, lockEntries: false, ct, entries: [entry]).ConfigureAwait(false);
        var outcome = Publisher.Prepare(ctx, plans, pendingId).Single();
        var (baseRow, item) = await PendingStateAsync(ctx, outcome, ct).ConfigureAwait(false);
        var state = new PendingState(baseRow, item, outcome.Before.CurrentParent, outcome.Before.Variants.Keys.ToHashSet(StringComparer.Ordinal));
        cache[entry] = state;
        return state;
    }

    /// <summary>
    /// The closed set that has to leave the changeset with the created entries the source no longer has live: the
    /// roots themselves, accepted items whose incoming state still refers to or sits under a member, and current
    /// changeset referrers or children of a created member (cycles included).
    /// </summary>
    private static async ValueTask<CreatedClosure> CreatedRemovalClosureAsync(OperationContext ctx, Guid pendingId,
        IReadOnlyCollection<Guid> roots, IReadOnlyList<Accepted> accepted, CancellationToken ct)
    {
        var acceptedById = accepted.ToDictionary(a => a.Item.Entry);
        var all = new HashSet<Guid>();
        var inChangeset = new HashSet<Guid>();
        var reasons = new Dictionary<Guid, string>();
        var queue = new Queue<Guid>();
        void Add(Guid entry, bool inCs, string? reason)
        {
            if (!all.Add(entry))
            {
                return;
            }
            if (inCs)
            {
                inChangeset.Add(entry);
            }
            if (reason is not null)
            {
                reasons[entry] = reason;
            }
            queue.Enqueue(entry);
        }
        foreach (var root in roots.Order())
        {
            Add(root, inCs: true, null);
        }
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            EntryHead? head = (await ctx.Content.GetEntryHeadsAsync([id], ct).ConfigureAwait(false)).GetValueOrDefault(id);
            if (head?.CreatedIn != pendingId)
            {
                // Removing an existing published entry from the changeset doesn't remove the entry itself, so its
                // referrers and children don't have to leave.
                continue;
            }
            foreach (var a in accepted)
            {
                if (!all.Contains(a.Item.Entry) && SyncItems.References(ctx.Schema, a.Item).Contains(id))
                {
                    Add(a.Item.Entry, inCs: a.WasInChangeset,
                        a.Item.Parent == id ? $"It is under the page {id}." : $"It refers to the entry {id}.");
                }
            }
            foreach (var referrer in await ctx.Content.GetChangesetReferencesToAsync(pendingId, id, ct).ConfigureAwait(false))
            {
                if (referrer.FromEntryId == id || acceptedById.ContainsKey(referrer.FromEntryId))
                {
                    continue;
                }
                Add(referrer.FromEntryId, inCs: true, $"It refers to the entry {id}.");
            }
            var moves = await RemoveChangesetEntryHandler.MovesAsync(ctx, pendingId, ct).ConfigureAwait(false);
            foreach (var child in await RemoveChangesetEntryHandler.DraftedChildrenAsync(ctx, moves, pendingId, id, ct).ConfigureAwait(false))
            {
                if (child == id)
                {
                    continue;
                }
                if (acceptedById.TryGetValue(child, out var a))
                {
                    if (a.Item.Parent == id)
                    {
                        Add(child, inCs: a.WasInChangeset, $"It is under the page {id}.");
                    }
                }
                else
                {
                    Add(child, inCs: true, $"It is under the page {id}.");
                }
            }
        }
        return new CreatedClosure(all, inChangeset, reasons);
    }

    /// <summary>The set-aside sentence, for conflicts on entries taken out with what depends on a removed created entry.</summary>
    private static string SetAsideReason(string why)
    {
        var trimmed = why.TrimEnd('.');
        return $"{trimmed}. It was set aside and comes again when it changes at the source or with --reset.";
    }

    /// <summary>
    /// Forgets the pending bases of a sync changeset that was abandoned, or of <paramref name="entry"/> taken out of it,
    /// since nothing of it will publish and its stored written items may hold personal data.
    /// </summary>
    public static async ValueTask DiscardPendingAsync(OperationContext ctx, Guid changesetId, CancellationToken ct, Guid? entry = null)
    {
        foreach (var source in await ctx.Platform.ListSyncSourcesAsync(ct).ConfigureAwait(false))
        {
            if (source.PendingChangeset != changesetId)
            {
                continue;
            }
            if (entry is { } id)
            {
                await ctx.Platform.DeleteSyncPendingBasesAsync(source.Name, [id], ct).ConfigureAwait(false);
            }
            else
            {
                await ctx.Platform.DeleteSyncPendingBasesAsync(source.Name, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Settles a pending sync changeset that has ended (published, abandoned or failed) but is one the actor doesn't see, as
    /// the system's own bookkeeping: clears the source's pending changeset, and for a published one records the bases it left
    /// by reading every site's content, without naming it in any answer. A waiting changeset in sites the actor doesn't read
    /// is refused (<see cref="SyncPending.Unseen"/>).
    /// </summary>
    public static async ValueTask<SyncSettlement> SettleUnseenAsync(OperationContext ctx, SyncSourceRow? row, CancellationToken ct)
    {
        if (row?.PendingChangeset is not { } id || await ChangesetAccess.SeesAsync(ctx, id, ct).ConfigureAwait(false))
        {
            return new SyncSettlement(row, []);
        }
        var changeset = await ctx.Content.GetChangesetAsync(id, ct).ConfigureAwait(false);
        if (!SyncPending.Ended(changeset))
        {
            throw SyncPending.Unseen();
        }
        if (changeset is not { State: ChangesetStates.Published } published)
        {
            return new SyncSettlement(row with { PendingChangeset = null, CaughtUp = false }, [], changeset);
        }
        using var everySite = ctx.ReadEverySite();
        var (bases, entries) = await PublishedBasesAsync(ctx, row.Name, published, ct).ConfigureAwait(false);
        return new SyncSettlement(row with { PendingChangeset = null, LastPublishedAt = published.PublishedAt ?? ctx.Now }, bases, published, entries);
    }

    /// <summary>
    /// Settles a sync changeset that left the open state outside sync (a person published or abandoned it) before a page is
    /// applied: the source has no pending changeset any more, and a published one's bases are the pending bases recorded
    /// for what sync wrote (<see cref="PublishedBasesAsync"/>), not their state now, which may hold an edit made here
    /// since. Nothing is written here (the page writes it after its entry locks, ADR 0022).
    /// </summary>
    public static async ValueTask<SyncSettlement> SettleAsync(OperationContext ctx, SyncSourceRow? row, CancellationToken ct)
    {
        if (row?.PendingChangeset is not { } id
            || !await ChangesetAccess.SeesAsync(ctx, id, ct).ConfigureAwait(false)
            || await ctx.Content.GetChangesetAsync(id, ct).ConfigureAwait(false) is not { State: ChangesetStates.Published or ChangesetStates.Abandoned or ChangesetStates.Failed } changeset)
        {
            return new SyncSettlement(row, []);
        }
        if (changeset.State != ChangesetStates.Published)
        {
            return new SyncSettlement(row with { PendingChangeset = null, CaughtUp = false }, []);
        }
        var (bases, _) = await PublishedBasesAsync(ctx, row.Name, changeset, ct).ConfigureAwait(false);
        return new SyncSettlement(row with { PendingChangeset = null, LastPublishedAt = changeset.PublishedAt ?? ctx.Now }, bases, changeset);
    }

    /// <summary>
    /// The bases a sync changeset leaves: for each entry sync wrote (its pending base, recorded as the page was written),
    /// the base it gets after publishing. A pending base that isn't live is that recorded base. A live pending entry
    /// keeps its current base when what published is still what sync wrote, else only the hash sync wrote is recorded, so
    /// the next sync reports a reviewer's further edit as a conflict. Entries sync didn't write get no base and keep
    /// their earlier one, so an edit there is a conflict too; an empty set means sync wrote nothing.
    /// </summary>
    private static async ValueTask<(IReadOnlyList<(Guid Entry, SyncBaseRow Base)> Bases, int Entries)> PublishedBasesAsync(OperationContext ctx, string source, ChangesetRow changeset,
        CancellationToken ct)
    {
        // Bookkeeping reads every site's content, whichever site limit the syncing actor has (09).
        using var everySite = ctx.ReadEverySite();
        var pending = await ctx.Platform.GetSyncPendingBasesAsync(source, changeset.Id, ct).ConfigureAwait(false);
        var versions = (await ctx.Content.GetChangesetPublishedVersionsAsync(changeset.Id, ct).ConfigureAwait(false)).ToLookup(v => v.EntryId);
        var entries = (await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false)).Select(c => c.EntryId)
            .Concat(versions.Select(g => g.Key))
            .Distinct()
            .Order();
        var bases = new List<(Guid Entry, SyncBaseRow Base)>();
        var syncedAt = changeset.PublishedAt ?? ctx.Now;
        foreach (var entry in entries)
        {
            if (pending.TryGetValue(entry, out var pendingBase))
            {
                var settled = await SettledPendingBaseAsync(ctx, entry, pendingBase, ct).ConfigureAwait(false);
                bases.Add((entry, settled with { SyncedAt = syncedAt }));
            }
        }
        return (bases, entries.Count());
    }

    /// <summary>
    /// The base an entry sync wrote gets after the changeset publishes. If what published is still what sync wrote
    /// (the same hash, or the same item under a changed model), the current base is kept. Otherwise a person edited it
    /// further in the changeset: only the hash sync wrote is recorded, so the next sync reports the edit as a conflict.
    /// </summary>
    private static async ValueTask<SyncBaseRow> SettledPendingBaseAsync(OperationContext ctx, Guid entry, SyncBaseRow pendingBase, CancellationToken ct)
    {
        if (PendingNotLive(pendingBase))
        {
            return pendingBase;
        }
        var current = await CurrentBaseAsync(ctx, entry, ct).ConfigureAwait(false);
        if (current.Live && current.Base.Hash == pendingBase.Hash)
        {
            return current.Base;
        }
        if (current.Live && pendingBase.Content is { } content && SyncItems.ContentHash(ctx.Schema, content) == current.Base.Hash)
        {
            return current.Base;
        }
        return new SyncBaseRow(pendingBase.Hash);
    }

    /// <summary>Whether a pending base records an entry that isn't live (its state says so; bases from before states have none).</summary>
    private static bool PendingNotLive(SyncBaseRow pending) =>
        pending.State is { } state && StoredJson.Parse(state) is JsonObject shape && (bool?)shape["live"] == false;

    /// <summary>The base of an entry as it is here now, with the state and whether it is live; a gone entry's base.</summary>
    private static async ValueTask<(SyncBaseRow Base, bool Live)> CurrentBaseAsync(OperationContext ctx, Guid entry, CancellationToken ct)
    {
        try
        {
            var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(entry), lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
            return (SyncItems.Base(loaded), SyncItems.From(loaded).Live);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NotFound)
        {
            return (SyncItems.Gone(entry), false);
        }
    }

    /// <summary>
    /// Records, for the entries a sync page wrote, the base each will have once their changeset publishes, with a copy
    /// of the item sync wrote. Reviewer edits in the changeset aren't recorded: only what sync wrote may become a base.
    /// Only the written entries' rows are written.
    /// </summary>
    private static async ValueTask RecordWrittenPendingBasesAsync(OperationContext ctx, string source, Guid changesetId, IReadOnlySet<Guid> written, bool replace,
        CancellationToken ct)
    {
        if (written.Count == 0 || await ctx.Content.GetChangesetAsync(changesetId, ct).ConfigureAwait(false) is not { } changeset)
        {
            return;
        }
        var plans = await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct, entries: [.. written]).ConfigureAwait(false);
        var bases = new List<(Guid Entry, SyncBaseRow Base)>();
        foreach (var outcome in Publisher.Prepare(ctx, plans, changesetId))
        {
            var entry = outcome.After.Entry.Id;
            if (!written.Contains(entry))
            {
                continue;
            }
            var (entryBase, item) = await PendingStateAsync(ctx, outcome, ct).ConfigureAwait(false);
            bases.Add((entry, new SyncBaseRow(entryBase.Hash, entryBase.State, SyncItems.Content(item))));
        }
        if (replace)
        {
            await ctx.Platform.DeleteSyncPendingBasesAsync(source, ct).ConfigureAwait(false);
        }
        await ctx.Platform.UpsertSyncPendingBasesAsync(source, changesetId, bases, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The base an entry will have once the changeset publishes, from its prepared after-state. A delete of a page with
    /// no stored placement drops a move recorded with it and keeps the page's stored drafted place, so the after-state's
    /// parent is corrected to what publishing leaves. A page the changeset creates has no placement yet: publishing
    /// places it under its current parent, so its after-state gets that place.
    /// </summary>
    internal static async ValueTask<SyncBaseRow> PendingBaseAsync(OperationContext ctx, EntryOutcome outcome, CancellationToken ct) =>
        (await PendingStateAsync(ctx, outcome, ct).ConfigureAwait(false)).Base;

    private static async ValueTask<(SyncBaseRow Base, SyncItem Item)> PendingStateAsync(OperationContext ctx, EntryOutcome outcome, CancellationToken ct)
    {
        var after = outcome.After;
        if (outcome.Plan.Lifecycle == "deleted" && outcome.Before.Moved && outcome.Before.Entry.CreatedIn is null)
        {
            using var everySite = ctx.ReadEverySite();
            var stored = await EntryLoader.LoadAsync(ctx, new EntryRef(after.Entry.Id), lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
            if (stored.Placement is null)
            {
                after = after with { Placement = new PlacementRow(after.Entry.Id, stored.CurrentParent, "", after.Entry.SiteId ?? "") };
            }
        }
        var live = after.Type.IsTreePage && after.Entry.Lifecycle == "active" && after.Entry.CreatedIn is null
            ? Publishing.LiveKeys(ctx.Schema, after).Count
            : 0;
        if (after.Placement is null && live > 0)
        {
            after = after with { Placement = new PlacementRow(after.Entry.Id, after.CurrentParent, "", after.Entry.SiteId ?? "") };
        }
        var item = SyncItems.From(after);
        // Publishing leaves a page with no live language without a placement (it keeps its drafted place), so the hash
        // of the after-state has no parent either; the state still records the place it was drafted under.
        var withoutPlacement = live == 0 && after.Type.IsTreePage && item.Live && after.Placement is not null;
        if (withoutPlacement)
        {
            item = item with { Parent = null };
        }
        return (SyncItems.Base(after, withoutPlacement), item);
    }

    /// <summary>
    /// Publishes the source's sync changeset (when <paramref name="publish"/> and no approval is missing), or asks for its
    /// review and reports it waiting; a changeset published (or abandoned) meanwhile is settled. The pending bases of
    /// what sync wrote become the next sync's bases. Before an open changeset publishes or goes to review, entries that wouldn't
    /// publish are set aside (removed from it and reported), and the step after that goes on with the rest.
    /// </summary>
    public static async ValueTask<SyncResult> FinishAsync(OperationContext ctx, SyncSourceRow row, bool publish, CancellationToken ct)
    {
        // Sync carries the source's end times even after they have passed here, so its own validation and publish allow them.
        // It writes every language as the source has it, and matched-list carry stays off when it publishes too.
        var allowedPast = ctx.AllowsPastPublishUntil;
        ctx.AllowsPastPublishUntil = true;
        ctx.MatchedCarryDisabled = true;
        try
        {
            return await FinishCoreAsync(ctx, row, publish, ct).ConfigureAwait(false);
        }
        finally
        {
            ctx.AllowsPastPublishUntil = allowedPast;
        }
    }

    private static async ValueTask<SyncResult> FinishCoreAsync(OperationContext ctx, SyncSourceRow row, bool publish, CancellationToken ct)
    {
        if (row.PendingChangeset is not { } id)
        {
            return new SyncResult(row.Name, "upToDate", null, [], [], false) { Cursor = row.Cursor, DryRun = ctx.DryRun };
        }
        if (!await ChangesetAccess.SeesAsync(ctx, id, ct).ConfigureAwait(false))
        {
            // An ended changeset is settled as bookkeeping with no changeset in the answer; a waiting one is refused.
            var unseen = await SettleUnseenAsync(ctx, row, ct).ConfigureAwait(false);
            var settledRow = unseen.Row! with { UpdatedAt = ctx.Now };
            await UpsertBasesAsync(ctx, await BaseKeysAsync(ctx, row.Name, row.SourceId, ct).ConfigureAwait(false), unseen.Bases, ct).ConfigureAwait(false);
            await ctx.Platform.UpsertSyncSourceAsync(settledRow, ct).ConfigureAwait(false);
            await ctx.Platform.DeleteSyncPendingBasesAsync(row.Name, ct).ConfigureAwait(false);
            if (unseen.Ended is { State: ChangesetStates.Published })
            {
                // The settled changeset stays out of the event: a reader who doesn't see it gets no id, only that the sync published.
                ctx.Emit(EventTypes.SyncApplied, null, null,
                    new SyncAppliedPayload(settledRow.Name, settledRow.Direction, "published", settledRow.SourceId, null, unseen.Written ?? 0, 0, settledRow.Cursor),
                    AroniaJson.Context.SyncAppliedPayload);
            }
            return new SyncResult(row.Name, "upToDate", null, [], [], false) { Cursor = settledRow.Cursor, DryRun = ctx.DryRun };
        }
        if (await ctx.Content.GetChangesetAsync(id, ct).ConfigureAwait(false) is not { } changeset)
        {
            return new SyncResult(row.Name, "upToDate", null, [], [], false) { Cursor = row.Cursor, DryRun = ctx.DryRun };
        }
        var drafts = await ctx.Content.GetChangesetDraftsAsync(id, ct).ConfigureAwait(false);
        var changes = await ctx.Content.GetChangesAsync(id, ct).ConfigureAwait(false);
        if (changeset.State == ChangesetStates.Open)
        {
            if (drafts.Count == 0 && changes.Count == 0)
            {
                // Everything in it was set aside: nothing to publish, and no empty changeset left behind.
                await ctx.Content.DeleteChangesetAsync(id, ct).ConfigureAwait(false);
                await ctx.Platform.UpsertSyncSourceAsync(row with { PendingChangeset = null, CaughtUp = false, UpdatedAt = ctx.Now }, ct).ConfigureAwait(false);
                await ctx.Platform.DeleteSyncPendingBasesAsync(row.Name, ct).ConfigureAwait(false);
                return new SyncResult(row.Name, "upToDate", null, [], [], false) { Cursor = row.Cursor, DryRun = ctx.DryRun };
            }
            if (await SetAsideAsync(ctx, row, changeset, ct).ConfigureAwait(false) is { } setAside)
            {
                return setAside;
            }
        }
        // A published changeset's drafts are gone: its versions name the entries it published.
        var entries = drafts.Select(d => d.EntryId).Concat(changes.Select(c => c.EntryId))
            .Concat(changeset.State == ChangesetStates.Published ? await ctx.Content.GetChangesetPublishedEntriesAsync(id, ct).ConfigureAwait(false) : [])
            .Distinct().ToList();
        var hash = await ChangesetRules.ContentHashAsync(ctx, id, drafts, changes, null, ct).ConfigureAwait(false);
        string step;
        switch (changeset.State)
        {
            case ChangesetStates.Open or ChangesetStates.Approved when publish && ctx.Actor.HasPermission(Operations.Access.Permissions.ContentPublish)
                && await ChangesetReviews.MayPublishAsync(ctx, changeset, hash, ct).ConfigureAwait(false):
                if (ctx.ConfirmsPublishedChanges)
                {
                    // An agent confirms changes to published content with its dry run's token (the default confirmation policy).
                    ctx.Observe("sync-publish:" + id, hash);
                    ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "The sync's publish needs confirming",
                        $"This step publishes the sync changeset {id}, and this client confirms changes to published content with the token from a dry run.",
                        $"Run '{ctx.Operation.Name}' with dryRun=true, then repeat the call with Aronia-Confirm-Token.");
                }
                await ctx.StepAsync(new PublishChangesetHandler(), new PublishChangeset { Changeset = id }, ct).ConfigureAwait(false);
                step = "published";
                break;
            case ChangesetStates.Open:
                await ctx.StepAsync(new RequestChangesetReviewHandler(), new RequestChangesetReview { Changeset = id, Comment = $"Content synced from {row.SourceName} ({row.SourceKind})." }, ct)
                    .ConfigureAwait(false);
                return await WaitingAsync(ctx, row, id, ct).ConfigureAwait(false);
            case ChangesetStates.Published:
                // A person published it: the bases are the states it published, not the entries' state now.
                var (bases, _) = await PublishedBasesAsync(ctx, row.Name, changeset, ct).ConfigureAwait(false);
                await UpsertBasesAsync(ctx, await BaseKeysAsync(ctx, row.Name, row.SourceId, ct).ConfigureAwait(false), bases, ct).ConfigureAwait(false);
                await ctx.Platform.UpsertSyncSourceAsync(row with { PendingChangeset = null, LastPublishedAt = changeset.PublishedAt ?? ctx.Now, UpdatedAt = ctx.Now }, ct)
                    .ConfigureAwait(false);
                await ctx.Platform.DeleteSyncPendingBasesAsync(row.Name, ct).ConfigureAwait(false);
                ctx.Emit(EventTypes.SyncApplied, null, id, new SyncAppliedPayload(row.Name, row.Direction, "published", row.SourceId, id, entries.Count, 0, row.Cursor),
                    AroniaJson.Context.SyncAppliedPayload);
                return new SyncResult(row.Name, "published", id, [], [], false) { Cursor = row.Cursor, DryRun = ctx.DryRun };
            case ChangesetStates.Abandoned or ChangesetStates.Failed:
                await ctx.Platform.UpsertSyncSourceAsync(row with { PendingChangeset = null, CaughtUp = false, UpdatedAt = ctx.Now }, ct).ConfigureAwait(false);
                await ctx.Platform.DeleteSyncPendingBasesAsync(row.Name, ct).ConfigureAwait(false);
                return new SyncResult(row.Name, "abandoned", id, [], [], false) { Cursor = row.Cursor, DryRun = ctx.DryRun };
            default:
                return await WaitingAsync(ctx, row, id, ct).ConfigureAwait(false);
        }
        // The bases are what sync wrote, not a reviewer's further edit in the changeset, and entries sync didn't
        // write keep their earlier base (or none).
        var (recorded, _) = await PublishedBasesAsync(ctx, row.Name, changeset, ct).ConfigureAwait(false);
        await UpsertBasesAsync(ctx, await BaseKeysAsync(ctx, row.Name, row.SourceId, ct).ConfigureAwait(false), recorded, ct).ConfigureAwait(false);
        await ctx.Platform.UpsertSyncSourceAsync(row with { PendingChangeset = null, LastPublishedAt = ctx.Now, UpdatedAt = ctx.Now }, ct).ConfigureAwait(false);
        await ctx.Platform.DeleteSyncPendingBasesAsync(row.Name, ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.SyncApplied, null, id, new SyncAppliedPayload(row.Name, row.Direction, step, row.SourceId, id, entries.Count, 0, row.Cursor),
            AroniaJson.Context.SyncAppliedPayload);
        return new SyncResult(row.Name, step, id, [], [], false) { Cursor = row.Cursor, DryRun = ctx.DryRun };
    }

    /// <summary>
    /// Validates the open sync changeset as publishing would, setting aside each entry the validation names (and, for an
    /// entry created in the changeset, the drafts in it that refer to it) until the rest validates; then removes those
    /// entries from the changeset and reports them (<c>invalid</c>). Null when nothing needs setting aside. Problems that
    /// name no entry are left to the publish.
    /// </summary>
    private static async ValueTask<SyncResult?> SetAsideAsync(OperationContext ctx, SyncSourceRow row, ChangesetRow changeset, CancellationToken ct)
    {
        var plans = await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct).ConfigureAwait(false);
        var byId = plans.ToDictionary(p => p.Before.Entry.Id);
        var aside = new List<SyncConflict>();
        // Each validation round's entries, in the order they were set aside: a page before the pages under it and the
        // drafts referring to it.
        var rounds = new List<List<SyncConflict>>();
        var setAside = new HashSet<Guid>();
        IReadOnlyDictionary<Guid, Guid?>? moves = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var subset = plans.Where(p => !setAside.Contains(p.Before.Entry.Id)).ToList();
            if (subset.Count == 0)
            {
                break;
            }
            try
            {
                await Publisher.ValidateAsync(ctx, new FutureState(ctx), Publisher.Prepare(ctx, subset, changeset.Id), changeset.Id, ct).ConfigureAwait(false);
                break;
            }
            catch (ProblemException ex) when (ex.Entry is { } bad && byId.ContainsKey(bad) && !setAside.Contains(bad))
            {
                var round = new List<SyncConflict>();
                rounds.Add(round);
                var queue = new Queue<(Guid Entry, string Detail)>([(bad, SetAsideDetail(ex.Problem))]);
                while (queue.TryDequeue(out var next))
                {
                    if (!setAside.Add(next.Entry))
                    {
                        continue;
                    }
                    var plan = byId[next.Entry];
                    var conflict = new SyncConflict(next.Entry, plan.Before.Type.Key, "invalid", next.Detail);
                    aside.Add(conflict);
                    round.Add(conflict);
                    if (plan.Before.Entry.CreatedIn == changeset.Id)
                    {
                        // Created in the changeset: drafts there that refer to it go with it.
                        foreach (var referrer in (await ctx.Content.GetChangesetReferencesToAsync(changeset.Id, next.Entry, ct).ConfigureAwait(false)).Select(r => r.FromEntryId).Distinct())
                        {
                            if (byId.ContainsKey(referrer))
                            {
                                queue.Enqueue((referrer, $"It refers to the entry {next.Entry}, which was set aside."));
                            }
                        }
                        // So do pages created in it under it (changesets.removeEntry refuses while any are there: draftedChildren).
                        moves ??= await RemoveChangesetEntryHandler.MovesAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
                        foreach (var child in await RemoveChangesetEntryHandler.DraftedChildrenAsync(ctx, moves, changeset.Id, next.Entry, ct).ConfigureAwait(false))
                        {
                            if (byId.ContainsKey(child))
                            {
                                queue.Enqueue((child, $"It is under the page {next.Entry}, which was set aside."));
                            }
                        }
                    }
                }
            }
        }
        if (aside.Count == 0)
        {
            return null;
        }
        // The changeset's lock, then the entries' (in id order), then the placement locks under the pages created in it that
        // go (each removal takes its own, but only the first may come before a write), all before the first write (ADR 0022).
        await ChangesetRules.LockAsync(ctx, changeset.Id, exclusive: false, ct).ConfigureAwait(false);
        await ctx.Content.LockEntriesAsync([.. setAside.Order()], ct).ConfigureAwait(false);
        foreach (var id in setAside.Order())
        {
            if (byId[id].Before is { Type.IsTreePage: true, Entry: { CreatedIn: { } createdIn, SiteId: { } siteId } } && createdIn == changeset.Id)
            {
                await MoveEntryHandler.LockPlacementAsync(ctx, siteId, changeset.Id, id, ct).ConfigureAwait(false);
            }
        }
        // Referrers and children go first: an entry created in the changeset is removed only once nothing in it refers to it
        // or sits under it. Within a round they were set aside after it; a later round's entries were never under or
        // referring to an earlier round's (those went with it), so the rounds go in order.
        foreach (var conflict in rounds.SelectMany(r => Enumerable.Reverse(r)))
        {
            await ctx.StepAsync(new RemoveChangesetEntryHandler(), new RemoveChangesetEntry { Changeset = changeset.Id, Entry = new EntryRef(conflict.Entry) }, ct).ConfigureAwait(false);
        }
        await ctx.Platform.DeleteSyncPendingBasesAsync(row.Name, [.. setAside], ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.SyncApplied, null, changeset.Id, new SyncAppliedPayload(row.Name, row.Direction, "setAside", row.SourceId, changeset.Id, 0, aside.Count, row.Cursor),
            AroniaJson.Context.SyncAppliedPayload);
        // The next step publishes the rest (or asks for its review).
        return new SyncResult(row.Name, row.Direction == SyncDirections.Pull ? "pulled" : "pushed", changeset.Id, [], aside, true) { Cursor = row.Cursor, DryRun = ctx.DryRun };
    }

    /// <summary>
    /// Why a sync sets an entry aside, and that this entry alone is left out: it comes again when it changes at the source,
    /// or with <c>--reset</c>.
    /// </summary>
    private static string SetAsideDetail(Problem problem)
    {
        var why = problem.Code == ProblemCode.Internal ? problem.Title : ProblemText.Detail(problem);
        return $"{why.TrimEnd('.')}. It was set aside and comes again when it changes at the source or with --reset.";
    }

    private static async ValueTask<SyncResult> WaitingAsync(OperationContext ctx, SyncSourceRow row, Guid id, CancellationToken ct)
    {
        return new SyncResult(row.Name, "awaitingApproval", id, [], [], false)
        {
            Cursor = row.Cursor, ApprovalPath = ChangesetReviews.ApprovalPath(id), DryRun = ctx.DryRun,
        };
    }

    /// <summary>Items in an order their writes can go in: an entry after its parent and the entries it refers to that the page brings (cycles as they come).</summary>
    private static List<SyncItem> Order(ContentSchema schema, List<SyncItem> items, CancellationToken ct) =>
        [.. SyncReferences.Order([.. items.Select(i => (i.Entry, (IReadOnlyCollection<Guid>)(i.Live ? [.. SyncItems.References(schema, i)] : [])))], ct).Select(index => items[index])];

    /// <summary>
    /// The plan steps of the items: upsert the default locale's values with the invariant part's, set each other published
    /// variant, unpublish the variants published here that aren't there, move a page whose parent changed, take down what
    /// isn't live.
    /// </summary>
    private static List<PlanStep> Steps(OperationContext ctx, List<SyncItem> items, IReadOnlyDictionary<Guid, Accepted> accepted)
    {
        var steps = new List<PlanStep>();
        var moves = new List<PlanStep>();
        foreach (var item in items)
        {
            var existing = accepted.GetValueOrDefault(item.Entry)?.Here;
            var hereParent = accepted.GetValueOrDefault(item.Entry)?.HereParent;
            if (!item.Live)
            {
                if (item.Deleted && existing is not { Deleted: true })
                {
                    steps.Add(new PlanStep { Delete = JsonValue.Create(item.Entry.ToString()) });
                }
                else if (!item.Deleted && existing is { Live: true })
                {
                    steps.Add(new PlanStep { Unpublish = JsonValue.Create(item.Entry.ToString()) });
                }
                continue;
            }
            var type = ctx.Schema.FindType(item.Type)!;
            var variants = item.Variants ?? new Dictionary<string, JsonObject>();
            var defaultLocale = item.Site is { } site && ctx.Schema.FindSite(site) is { } definition ? definition.DefaultLocale : ctx.Schema.Sites.FirstOrDefault()?.DefaultLocale;
            var locale = variants.Count == 0 ? null : defaultLocale is not null && variants.ContainsKey(defaultLocale) ? defaultLocale : variants.Keys.Order(StringComparer.Ordinal).First();
            var fields = SyncItems.Writable(ctx.Schema, type, item.Invariant);
            if (locale is not null)
            {
                foreach (var (key, value) in SyncItems.Writable(ctx.Schema, type, variants[locale]))
                {
                    fields[key] = value?.DeepClone();
                }
            }
            steps.Add(new PlanStep
            {
                Create = type.Key,
                Id = item.Entry,
                Site = item.Site,
                Locale = locale,
                Parent = type.IsTreePage && item.Parent is { } parent ? JsonValue.Create(parent.ToString()) : null,
                Fields = fields,
                // Its own visibility, when it differs from what it has here (a new entry here is public).
                Visibility = SyncItems.Rule(item) is var rule && rule != (existing is null ? VisibilityRule.Public : SyncItems.Rule(existing)) ? rule.ToNames() : null,
                // An entry new here keeps the time it was first published at the source, for an actor who may give one
                // wherever the entry lands (content.backdate without grant limits: a pushed page is the caller's to write, and
                // a limit would refuse the page); an entry this environment has keeps its own. Not
                // later than now here: the environments' clocks may disagree.
                PublishedAt = existing is null && ctx.Actor.HasPermissionEverywhere(Operations.Access.Permissions.ContentBackdate) && item.FirstPublishedAt is { } first
                    ? (first > ctx.Now ? ctx.Now : first) : null,
            });
            foreach (var other in variants.Keys.Where(k => k != locale).Order(StringComparer.Ordinal))
            {
                steps.Add(new PlanStep { Set = JsonValue.Create(item.Entry.ToString()), Locale = other, Fields = SyncItems.Writable(ctx.Schema, type, variants[other]) });
            }
            // A locale the source no longer publishes comes down here too (its values stay as a draft; variants aren't
            // deleted). An entry created in the changeset has its dropped languages taken out of its drafts instead.
            if (accepted.GetValueOrDefault(item.Entry) is not { CreatedInPending: true })
            {
                foreach (var gone in (existing?.Variants?.Keys ?? []).Where(k => !variants.ContainsKey(k)).Order(StringComparer.Ordinal))
                {
                    steps.Add(new PlanStep { Unpublish = JsonValue.Create(item.Entry.ToString()), Locale = gone });
                }
            }
            // A page that isn't live in any language has no published place in the feed (its parent reads as null),
            // which isn't a move to the root: it keeps the place it has here. An existing page that is live again
            // gets the source's place, also when it wasn't live before (its drafted place is where it is here).
            if (existing is not null && type.IsTreePage && hereParent != item.Parent && (!type.HasVariants || variants.Count > 0))
            {
                moves.Add(new PlanStep { Move = JsonValue.Create(item.Entry.ToString()), Parent = item.Parent is { } to ? JsonValue.Create(to.ToString()) : null });
            }
        }
        // Moves go last in the page: a parent and a page moved under it are created or changed before any move runs.
        return [.. steps, .. moves];
    }
}
