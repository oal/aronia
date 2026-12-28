using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;
using Microsoft.Extensions.Logging;

namespace Aronia.Operations;

/// <summary>
/// What the host tells the domain core about the process it runs in, for <c>system.status</c>: the environment kind and
/// the roles (<c>web</c>, <c>worker</c>). The ASP.NET Core host registers it from <c>Aronia:Environment</c> and
/// <c>Aronia:Roles</c>.
/// </summary>
public sealed record HostInfo(string Environment, IReadOnlyList<string> Roles)
{
    /// <summary>
    /// The environment's name (<c>Aronia:EnvironmentName</c>; the kind when unset): with the kind, the identity a database
    /// is stamped with, so a database stamped by another environment is recognised as restored.
    /// </summary>
    public string Name { get; init; } = Environment;

    /// <summary>The role of a host that serves a site alone, over a database another host manages.</summary>
    public const string SiteRole = "site";

    /// <summary>Whether this host serves a site alone: it applies and writes nothing at startup, and runs no loops.</summary>
    public bool SiteOnly => Roles is [SiteRole];
}

[Operation("system.status", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "The host's health as aronia doctor reads it: the environment, the roles this process runs, whether the worker loops and the jobs scheduler are on, the schema state, each event consumer's lag, whether the database was restored from another environment (restored: outbound work off until environment.adopt), the connections this process may open beside the database's max_connections, the storage provider's own findings (SQLite: backups, the file's size and where it is), and published redirects of the sites the actor may read whose from has a query or fragment (with redirectsTruncated when there are more than 50).")]
[HttpEndpoint("GET", "status")]
[OperationExample("The host's status", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetSystemStatus : IOperation<SystemStatus>;

[Operation("system.entryCount", Effect = Effect.Read, Scope = Scopes.ContentWrite,
    Summary = "Whether the database is empty: how many entries it holds, whatever the caller's rights (deleted entries, drafts, entries only in a changeset and entries of other sites included), and empty when there are none. aronia dev and aronia seed --if-empty read it to seed only an empty database.")]
[HttpEndpoint("GET", "system/entry-count")]
[OperationExample("Count the database's entries", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CountEntries : IOperation<EntryCountResult>;

/// <summary>How many entries the database holds, and whether it is empty (<c>system.entryCount</c>).</summary>
public sealed record EntryCountResult(long Entries, bool Empty);

internal sealed class CountEntriesHandler : IOperationHandler<CountEntries, EntryCountResult>
{
    public async ValueTask<EntryCountResult> Handle(CountEntries op, OperationContext ctx, CancellationToken ct)
    {
        var (entries, _, _) = await ctx.Content.GetResetStateAsync(lockForReset: false, ct).ConfigureAwait(false);
        return new EntryCountResult(entries, entries == 0);
    }
}

/// <summary>The host's status (<c>system.status</c>).</summary>
/// <param name="Scheduler">Whether this process runs the worker loops (scheduled publishing, runs, the search indexer).</param>
/// <param name="Restored">
/// Whether the database belongs to another environment: <c>no</c>, <c>restored</c> (outbound work is off until
/// <c>environment.adopt</c>), <c>restoredOutboundOn</c> (a production environment, whose policy keeps it on), or
/// <c>notChecked</c> (no configured environment).
/// </param>
public sealed record SystemStatus(
    string Environment,
    IReadOnlyList<string> Roles,
    SchedulerStatus Scheduler,
    SchemaStatus Schema,
    IReadOnlyList<ConsumerStatus> Consumers,
    string Restored)
{
    /// <summary>The database's environment identity and this host's configured one (M10-B).</summary>
    public EnvironmentView? Identity { get; init; }

    /// <summary>The site addresses this host's CMS has too, and what is published at one of them, only for sites the actor may read.</summary>
    public AddressStatus? Addresses { get; init; }

    /// <summary>The connections this process may open beside the database's limit (null where storage keeps no pools).</summary>
    public Storage.ConnectionBudget? Connections { get; init; }

    /// <summary>The storage provider's findings on its own database (null where it has none to give).</summary>
    public Storage.StorageStatus? Storage { get; init; }

    /// <summary>
    /// Published manual redirects of the sites the actor may read whose <c>from</c> holds a query or a fragment, stored before
    /// publishing refused them: the first <see cref="StoredRedirectLimit"/> by site and entry id. Publishing one again is refused
    /// until those characters are left out.
    /// </summary>
    public IReadOnlyList<StoredRedirect>? Redirects { get; init; }

    /// <summary>Whether there are more matching published redirects than <see cref="StoredRedirectLimit"/> shown in <see cref="Redirects"/>.</summary>
    public bool? RedirectsTruncated { get; init; }

    public const int StoredRedirectLimit = 50;
}

/// <summary>A published manual redirect whose <c>from</c> holds a query or a fragment (docs/spec/03-content-model.md#routes).</summary>
public sealed record StoredRedirect(Guid Entry, string Site, string From);

/// <summary>
/// Where sites and the CMS share an address here (docs/spec/03-content-model.md#reserved-addresses-m19), and the published
/// pages at an address that is reserved: they were there first, visitors get the CMS, and publishing them again is refused.
/// </summary>
/// <param name="Reserved">The first ones, <see cref="AddressStatus.Limit"/> at most.</param>
public sealed record AddressStatus(IReadOnlyList<SharedSite> Shared, IReadOnlyList<ReservedPage> Reserved)
{
    public const int Limit = 50;
}

/// <summary>A site that shares its address with the CMS, in these locales. <c>HostName</c> is null where the host serves both and no host names are configured.</summary>
public sealed record SharedSite(string Site, string? HostName, IReadOnlyList<string> Locales);

/// <summary>A published page at a reserved address (<c>address</c>, such as <c>/admin</c>).</summary>
public sealed record ReservedPage(Guid Entry, string Site, string Locale, string Path, string Address);

/// <summary>
/// A database's environment identity (<see cref="Id"/>, <see cref="Name"/>, <see cref="Kind"/>, when it was stamped and
/// adopted) beside this host's configured name and kind, and whether they differ (<see cref="Restored"/>).
/// </summary>
public sealed record EnvironmentView(Guid Id, string Name, string Kind, DateTimeOffset CreatedAt, DateTimeOffset? AdoptedAt, string ConfiguredName, string ConfiguredKind,
    bool Restored, bool OutboundOn)
{
    /// <summary>The identity the database had before this adoption (environment.adopt's result).</summary>
    public System.Text.Json.Nodes.JsonObject? AdoptedFrom { get; init; }

    /// <summary>
    /// What adopting quieted (environment.adopt's result): webhooks disabled, deliveries dropped, job runs failed, recovery
    /// requests cleared, credentials revoked. Null when nothing was adopted; zeros on a production host, which turns
    /// nothing off.
    /// </summary>
    public AdoptionEffects? Quieted { get; init; }
}

/// <summary>
/// What adopting a restored database turned off: API webhooks (their URLs were the other environment's), deliveries not
/// sent, queued and running job runs, pending recovery requests, and the credentials that came with the copy (tokens,
/// connections, sessions, service client secrets, and invitation and recovery links not yet used, which expire; none
/// with <c>keepCredentials</c>).
/// </summary>
public sealed record AdoptionEffects(int Webhooks, int Deliveries, int JobRuns, int RecoveryRequests, int Tokens, int Connections, int Sessions, int ClientSecrets, int Links)
{
    /// <summary>
    /// The token that made the call, kept with its connection and session so the caller can go on (null when there was
    /// none, or credentials were kept): if it came with the copy, revoke it once signed in another way.
    /// </summary>
    public Guid? KeptToken { get; init; }
}

[Operation("environment.adopt", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.SettingsManage], Idempotent = true,
    Summary = "Make a database restored from another environment this environment's: stamp it with this host's name and kind and a new id, and turn outbound work on (jobs, webhooks, email, embeddings). Outside production, webhooks made through the API are disabled (they pointed at the other environment), deliveries not sent are dropped, queued job runs fail, recovery requests are cleared, and the credentials that came with the copy are revoked (every token, connection and session but the caller's own, and service client secrets; keepCredentials keeps them), which needs the confirm token from a dry run that shows the counts; a production host only re-stamps the database (its webhooks, jobs and credentials are its own). A database that is this environment's already is left as it is.")]
[HttpEndpoint("POST", "environment/adopt")]
[OperationExample("Adopt a restored copy of production", "{}")]
[OperationExample("Adopt it and keep the credentials that came with it", """{ "keepCredentials": true }""")]
[OperationReasons(RefusedReason.MissingPermission, UsageReason.NotSupported, NeedsConfirmationReason.ConfirmTokenRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AdoptEnvironment : IOperation<EnvironmentView>
{
    /// <summary>Keep the tokens, connections, sessions, service client secrets and unused invitation and recovery links that came with the copy (outside production they are revoked by default, the links expired).</summary>
    public bool? KeepCredentials { get; init; }
}

internal sealed class AdoptEnvironmentHandler(Hosting.EnvironmentState? environment = null, Tokens.TokenAuthenticator? authenticator = null,
    Events.EventHandlers? handlers = null)
    : IOperationHandler<AdoptEnvironment, EnvironmentView>
{
    public async ValueTask<EnvironmentView> Handle(AdoptEnvironment op, OperationContext ctx, CancellationToken ct)
    {
        if (environment is not { ConfiguredName: { } name, ConfiguredKind: { } kind })
        {
            throw Fail.Usage(UsageReason.NotSupported, "This host has no configured environment, so there is nothing to adopt the database as.", "Run environment.adopt on an Aronia host.");
        }
        var stored = await ctx.Platform.LockEnvironmentAsync(ct).ConfigureAwait(false)
            ?? await ctx.Platform.StampEnvironmentAsync(new EnvironmentRow(ctx.NewId(), name, kind, ctx.Now), ct).ConfigureAwait(false);
        if (stored.Name == name && stored.Kind == kind)
        {
            ctx.OnCommitted(() => environment.Set(stored));
            return EnvironmentViews.Of(stored, name, kind, restored: false, outbound: true);
        }
        var previous = new System.Text.Json.Nodes.JsonObject { ["id"] = stored.EnvironmentId.ToString(), ["name"] = stored.Name, ["kind"] = stored.Kind };
        var adopted = new EnvironmentRow(ctx.NewId(), name, kind, stored.CreatedAt) { AdoptedAt = ctx.Now, AdoptedBy = ctx.Actor.ToRef(), AdoptedFrom = previous };
        ctx.Observe("environment", stored.EnvironmentId.ToString());
        await ctx.Platform.UpdateEnvironmentAsync(adopted, ct).ConfigureAwait(false);
        var quieted = new AdoptionEffects(0, 0, 0, 0, 0, 0, 0, 0, 0);
        if (kind != "production")
        {
            // A copy elsewhere: what came with it pointed at the other environment, so it is turned off, once a dry run has
            // shown what that is (09's policy).
            var (webhooks, deliveries, runs, recoveries) = await ctx.Platform.QuietRestoredOutboundAsync($"restored from {stored.Name} ({stored.Kind}); adopted by {ctx.Actor.Id}",
                [Webhooks.WebhookDispatcher.Consumer, .. handlers?.OutboundConsumers ?? []], ctx.Now, ct)
                .ConfigureAwait(false);
            // The source's credentials (its people's tokens, sessions and unused links, its services' secrets) shouldn't open the copy.
            // The caller's own token stays, with its connection and session: revoking it would leave a copy whose every
            // other credential is gone with nobody signed in to it.
            var credentials = op.KeepCredentials == true ? new RevokedCredentials([], 0, 0, 0, 0)
                : await ctx.Session.Identity.RevokeAllCredentialsAsync(ctx.Now, ctx.Actor.TokenId, ctx.Actor.SessionId, ct).ConfigureAwait(false);
            if (op.KeepCredentials != true)
            {
                // Approvals given with a revoked token are voided for good (Users/AGENTS.md: every revoking path).
                await Changesets.ChangesetReviews.VoidRevokedAsync(ctx, ct).ConfigureAwait(false);
                ctx.OnCommitted(() =>
                {
                    foreach (var hash in credentials.TokenHashes)
                    {
                        authenticator?.Forget(hash);
                    }
                });
            }
            quieted = new AdoptionEffects(webhooks, deliveries, runs, recoveries, credentials.TokenHashes.Count, credentials.Connections, credentials.Sessions, credentials.ClientSecrets, credentials.Links)
            {
                KeptToken = op.KeepCredentials == true ? null : ctx.Actor.TokenId,
            };
            ctx.Observe("quieted", $"{webhooks},{deliveries},{runs},{recoveries},{quieted.Tokens},{quieted.Connections},{quieted.Sessions},{quieted.ClientSecrets},{quieted.Links}");
            var revoking = op.KeepCredentials == true
                ? " Its credentials are kept (keepCredentials)."
                : $" It revokes {quieted.Tokens} token(s), {quieted.Connections} connection(s) and {quieted.Sessions} session(s), clears {quieted.ClientSecrets} service client secret(s) and expires {quieted.Links} unused invitation or recovery link(s)" +
                  (ctx.Actor.TokenId is null ? "." : "; the token making this call stays, with its connection and session (revoke it once signed in another way if it came with the copy).");
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Adopting the database needs confirming",
                $"Adopting the database restored from {stored.Name} ({stored.Kind}) disables {webhooks} webhook(s), drops {deliveries} delivery(ies) not sent, fails {runs} job run(s) and clears {recoveries} recovery request(s).{revoking}");
        }
        // On a production host the database is only stamped again: its webhooks, deliveries and jobs are production's own
        // (a restore there is a recovery).
        ctx.Emit(EventTypes.EnvironmentAdopted, null, new EnvironmentAdoptedPayload(adopted.EnvironmentId, name, kind, stored.EnvironmentId, stored.Name, stored.Kind,
                quieted.Webhooks, quieted.Deliveries, quieted.JobRuns)
            {
                RecoveryRequestsCleared = quieted.RecoveryRequests,
                TokensRevoked = quieted.Tokens,
                ConnectionsRevoked = quieted.Connections,
                SessionsEnded = quieted.Sessions,
                ClientSecretsCleared = quieted.ClientSecrets,
                LinksExpired = quieted.Links,
            },
            Json.AroniaJson.Context.EnvironmentAdoptedPayload);
        ctx.OnCommitted(() => environment.Set(adopted));
        return EnvironmentViews.Of(adopted, name, kind, restored: false, outbound: true) with { AdoptedFrom = previous, Quieted = quieted };
    }
}

/// <summary>The <c>environment.adopted</c> event: the new identity, the one it replaced, and what was quieted (nothing on a production host).</summary>
public sealed record EnvironmentAdoptedPayload(Guid Id, string Name, string Kind, Guid PreviousId, string PreviousName, string PreviousKind, int WebhooksDisabled,
    int DeliveriesDropped, int JobRunsFailed)
{
    public int RecoveryRequestsCleared { get; init; }

    public int TokensRevoked { get; init; }

    public int ConnectionsRevoked { get; init; }

    public int SessionsEnded { get; init; }

    public int ClientSecretsCleared { get; init; }

    public int LinksExpired { get; init; }
}

internal static class EnvironmentViews
{
    public static EnvironmentView Of(EnvironmentRow row, string configuredName, string configuredKind, bool restored, bool outbound) =>
        new(row.EnvironmentId, row.Name, row.Kind, row.CreatedAt, row.AdoptedAt, configuredName, configuredKind, restored, outbound) { AdoptedFrom = row.AdoptedFrom };
}

/// <summary>Whether this process runs the worker loops (<see cref="On"/>), and declared jobs (<see cref="Jobs"/>: also <c>Aronia:Jobs:Enabled</c>).</summary>
public sealed record SchedulerStatus(bool On, bool Jobs);

/// <summary>The schema as applied: the running model's hash, whether it is applied, and whether steps are pending.</summary>
public sealed record SchemaStatus(string Hash, bool Applied, bool Pending);

/// <summary>An event consumer's lag: <see cref="Pending"/> events not read yet (at most 10 000 counted), the oldest at <see cref="OldestPendingAt"/>.</summary>
public sealed record ConsumerStatus(string Name, long Pending, DateTimeOffset? OldestPendingAt, DateTimeOffset UpdatedAt);

internal sealed class GetSystemStatusHandler(IStorage storage, Jobs.JobOptions jobs, HostInfo? host = null, Hosting.EnvironmentState? environment = null)
    : IOperationHandler<GetSystemStatus, SystemStatus>
{
    internal const int CountLimit = 10_000;

    public async ValueTask<SystemStatus> Handle(GetSystemStatus op, OperationContext ctx, CancellationToken ct)
    {
        var roles = host?.Roles ?? ["web", "worker"];
        if (environment is not null)
        {
            // Read the identity again: another replica may have adopted it. First, since the session keeps showing what was there at its first read.
            await environment.RefreshAsync(ctx.Session, ct).ConfigureAwait(false);
        }
        var consumers = await ctx.Session.Events.GetConsumersAsync(CountLimit, ct).ConfigureAwait(false);
        var (redirects, redirectsTruncated) = await StoredRedirectsAsync(ctx, ct).ConfigureAwait(false);
        return new SystemStatus(
            host?.Environment ?? "production",
            roles,
            new SchedulerStatus(roles.Contains("worker", StringComparer.Ordinal), roles.Contains("worker", StringComparer.Ordinal) && jobs.Enabled),
            new SchemaStatus(ctx.Schema.Hash, ctx.View.IsApplied, ctx.View.IsPending),
            [.. consumers.Select(c => new ConsumerStatus(c.Name, c.Pending, c.OldestPendingAt, c.UpdatedAt))],
            environment is not { Checked: true } ? "notChecked" : !environment.Restored ? "no" : environment.OutboundAllowed ? "restoredOutboundOn" : "restored")
        {
            Identity = environment is { Checked: true, Stored: { } stored }
                ? EnvironmentViews.Of(stored, environment.ConfiguredName!, environment.ConfiguredKind!, environment.Restored, environment.OutboundAllowed)
                : null,
            Addresses = await Entries.ReservedAddresses.StatusAsync(ctx, ct).ConfigureAwait(false),
            Connections = await storage.GetConnectionBudgetAsync(ctx.Session, ct).ConfigureAwait(false),
            Storage = await storage.GetStatusAsync(ctx.Session, ct).ConfigureAwait(false),
            Redirects = redirects,
            RedirectsTruncated = redirectsTruncated,
        };
    }

    private static async ValueTask<(IReadOnlyList<StoredRedirect> Items, bool Truncated)> StoredRedirectsAsync(OperationContext ctx, CancellationToken ct)
    {
        if (ctx.Schema.Types.FirstOrDefault(t => t.IsRedirect) is not { } redirect)
        {
            return ([], false);
        }
        var sites = ctx.Schema.Sites.Where(s => ctx.Actor.ReadsSite(s.Id)).Select(s => s.Id).ToList();
        if (sites.Count == 0)
        {
            return ([], false);
        }
        var found = await ctx.Content.FindRedirectsWithQueryOrFragmentAsync(redirect.Key, sites, SystemStatus.StoredRedirectLimit + 1, ct).ConfigureAwait(false);
        return ([.. found.Take(SystemStatus.StoredRedirectLimit).Select(r => new StoredRedirect(r.Entry, r.Site, r.From))], found.Count > SystemStatus.StoredRedirectLimit);
    }
}

[Operation("system.reset", Effect = Effect.Destructive, Scope = Scopes.Admin, Destructive = true,
    Permissions = [Access.Permissions.SettingsManage, Access.Permissions.ContentDelete],
    Summary = "Delete all content and everything derived from it (entries, versions, drafts, changesets, routes, documents, search documents, the event log and consumers' cursors, runs, idempotency keys, content migrations' records, the sync state, so the next sync pull reads its source from the start, and webhook deliveries not yet sent) and keep the schema, sites, users, tokens, webhooks, sync sources and files: aronia reset, before the seed is applied again. The new event log starts with content.reset, which purges every site's cache. Allowed in development and test environments, refused in staging and production; in a test environment the call needs the confirm token from its dry run.")]
[HttpEndpoint("POST", "system/reset")]
[OperationExample("Start the local database over", "{}")]
[OperationReasons(RefusedReason.EnvironmentPolicy, NeedsConfirmationReason.ConfirmTokenRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResetContent : IOperation<ResetResult>;

/// <summary>What <c>system.reset</c> removed: how many entries there were.</summary>
public sealed record ResetResult(long Entries, bool DryRun);

/// <summary>
/// The <c>content.reset</c> event, the first of the event log a reset leaves: how many entries went, and what else it
/// cleared (the sync state of how many sources, how many webhook deliveries not yet sent).
/// </summary>
public sealed record ContentResetPayload(long Entries, int SyncSources, int DeliveriesDropped);

internal sealed class ResetContentHandler(HostInfo? host = null, Hosting.EnvironmentState? environment = null, Sync.SyncOptions? syncOptions = null,
    ILogger<ResetContentHandler>? logger = null)
    : IOperationHandler<ResetContent, ResetResult>
{
    public async ValueTask<ResetResult> Handle(ResetContent op, OperationContext ctx, CancellationToken ct)
    {
        // Development and test environments start over; staging often holds a copy of production's content, and
        // production is never reset (docs/spec/11-dx-testing.md#the-local-dev-loop).
        if (host?.Environment is not ("development" or "test"))
        {
            throw Fail.Refused(RefusedReason.EnvironmentPolicy, $"A reset deletes all content, so only a development or test environment allows it (this one is {host?.Environment ?? "production"}).",
                "Reset a development or test database instead; elsewhere, change content through changesets.");
        }
        var test = host.Environment != "development";
        if (test && environment is { Restored: true, Stored: { } stored })
        {
            // A deployed test host trusts its configuration only for a database it stamped itself: one stamped by another
            // environment (a connection string pointing elsewhere, a restore not yet adopted) isn't its to delete.
            throw Fail.Refused(RefusedReason.EnvironmentPolicy, $"This database belongs to the {stored.Name} environment ({stored.Kind}), not to {host.Name}, so it isn't reset from here.",
                "Check the connection string; for a restored copy meant for this environment, adopt it first (aronia env adopt).");
        }
        // A deployed test environment is shared, so every client confirms what the dry run counted, people included. In
        // development only the clients that confirm destructive operations do (agents, 08); the executor would ask them
        // after the handler, so they are asked here, before anything is deleted.
        var confirms = test || ctx.ConfirmsPublishedChanges;
        // The dry run counts with a plain read and locks nothing, and so does a real call that will stop for its confirm
        // token. A call that goes on locks before it reads the state a confirm token binds to, so no write lands between
        // the check and the reset: first every sync source's lock, in name order (a pull holds its source's while it
        // reads the source over HTTP, and would otherwise write a cursor past the reset when it commits; ADR 0022), then
        // the content and the event log.
        var proceeds = !ctx.DryRun && (!confirms || ctx.Confirmed);
        if (proceeds)
        {
            var sources = new SortedSet<string>(StringComparer.Ordinal);
            if (syncOptions is not null)
            {
                sources.UnionWith(syncOptions.Sources.Keys);
            }
            foreach (var row in await ctx.Platform.ListSyncSourcesAsync(ct).ConfigureAwait(false))
            {
                sources.Add(row.Name);
            }
            foreach (var source in sources)
            {
                await ctx.Platform.LockSyncSourceAsync(source, ct).ConfigureAwait(false);
            }
        }
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var (count, lastEvent, events) = await ctx.Content.GetResetStateAsync(lockForReset: proceeds, ct).ConfigureAwait(false);
        ctx.Observe("entries", count.ToString(invariant));
        ctx.Observe("events", $"{lastEvent.ToString(invariant)}:{events.ToString(invariant)}");
        if (confirms)
        {
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "A reset needs confirming",
                $"Resetting the {host.Name} environment deletes all {count} entries and everything derived from them; users, tokens, sites and the schema stay.");
        }
        if (ctx.DryRun)
        {
            return new ResetResult(count, DryRun: true);
        }
        var entries = await ctx.Content.ResetContentAsync(ct).ConfigureAwait(false);
        var actor = ctx.Actor.Name ?? ctx.Actor.Id;
        // What names the deleted content outside it: the sync state goes, so the next pull reads its source from the start
        // (the sources' configuration stays); deliveries not yet sent describe content that no longer exists.
        var syncSources = await ctx.Platform.ResetSyncStateAsync(ct).ConfigureAwait(false);
        var deliveries = await ctx.Platform.DropUnsentDeliveriesAsync($"content reset by {actor}", ct).ConfigureAwait(false);
        // The new event log starts with the reset: it purges every site's cached pages and trees (revalidate webhooks,
        // meta.treeVersion), and tells the event consumers (the vector index drops what it held) that everything went.
        IReadOnlyList<string> tags = Publishing.WithBudgetTag(ctx.Schema,
            ctx.Schema.Sites.SelectMany(s => s.Locales.Select(l => $"r:{s.Id}:{l}").Prepend($"s:{s.Id}")), allSites: true);
        ctx.Emit(EventTypes.ContentReset, null, new ContentResetPayload(entries, syncSources, deliveries), Json.AroniaJson.Context.ContentResetPayload, tags);
        ctx.OnCommitted(() => logger?.LogWarning("Content reset in the {Environment} environment by {Actor}: {Entries} entries deleted.", host.Name, actor, entries));
        return new ResetResult(entries, DryRun: false);
    }
}
