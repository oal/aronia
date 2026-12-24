using System.Text.Json;
using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Operations.Schema;
using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// Keeps a running host in step with the content model the database has applied, which another host may change
/// (docs/spec/04-schema.md#applying-plans). <see cref="FollowAsync"/> reads the newest revision and, when it is another than
/// the host goes by, puts a new <see cref="SchemaView"/> in the registry. It only reads the database. When the applied model is:
/// <list type="bullet">
/// <item>the host's own: it goes by that alone;</item>
/// <item>newer: the host goes on, reading renamed fields under their new keys and giving each field to the readers
/// both models admit (<see cref="ContentSchema.Follow"/>); after a change it isn't safe to run beside it writes nothing, does no
/// background work and isn't ready (<see cref="SchemaView.IsOutdated"/>);</item>
/// <item>older (the host's plan waits, or is another host's to apply): content is read in the shape it was stored in;</item>
/// <item>one this version of Aronia can't read: the host answers 503 for content until it can (<see cref="SchemaView.CanRead"/>).</item>
/// </list>
/// A site-only host (docs/spec/02-architecture.md#site-only-hosts-m19) also starts with it: another host manages the
/// database, so this one migrates nothing and applies no schema plan, but waits until the database is ready for its build.
/// </summary>
public sealed partial class SchemaFollower(IStorage storage, SchemaRegistry registry, ILogger<SchemaFollower> logger, IEnumerable<Webhooks.IAroniaStartupTask>? tasks = null,
    HostInfo? host = null) : IDisposable
{
    private readonly SemaphoreSlim _one = new(1);
    private bool _waiting;

    private bool SiteOnly => host?.SiteOnly == true;

    /// <summary>Whether the database is ready for this host: a site-only one may still wait for it.</summary>
    public bool Ready => !registry.View.IsWaiting;

    /// <summary>Refuses a site-only host's reads until <see cref="FollowAsync"/> has found the database ready.</summary>
    internal void Begin() => registry.Set(registry.View with { IsWaiting = true });

    /// <summary>Reads which model is applied and takes it in; false while the database isn't ready for a site-only host's build.</summary>
    public async Task<bool> FollowAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CheckAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _one.Dispose();

    private async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        var view = registry.View;
        if (view.IsWaiting && !await storage.IsMigratedAsync(cancellationToken).ConfigureAwait(false))
        {
            return Wait();
        }
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        if (await session.Schema.GetLatestRevisionAsync(cancellationToken).ConfigureAwait(false) is not { } latest)
        {
            return !SiteOnly || Wait();
        }
        if (view.IsWaiting)
        {
            foreach (var key in SystemKeys.Shared)
            {
                if (await storage.Query.FindSystemKeyAsync(key, cancellationToken).ConfigureAwait(false) is null)
                {
                    return Wait();
                }
            }
            // The keys are rebuilt for the model the database has applied, which is the one this site serves.
            ContentSchema? applied = null;
            try
            {
                applied = ContentSchema.Parse(latest.ManifestJson);
            }
            catch (Exception ex) when (ex is JsonException or InvalidManifestException)
            {
            }
            if (applied is not null && await session.Content.GetSortKeysMarkerAsync(cancellationToken).ConfigureAwait(false) != DocumentSortKeys.MarkerFor(applied))
            {
                return Wait();
            }
        }
        if (latest.Hash != view.Latest || view.Unreadable is not null)
        {
            var (next, changes) = await ViewOfAsync(session.Schema, view, latest, cancellationToken).ConfigureAwait(false);
            if (!registry.TrySet(view, next))
            {
                // A schema apply on this host committed meanwhile; what was read here may be from before it.
                return true;
            }
            Log(view, next, changes);
            view = next;
        }
        if (view.IsWaiting)
        {
            if (view.Unreadable is not null)
            {
                return false;
            }
            // Before anything is served, and again at the next look if one of them fails.
            foreach (var task in tasks?.Where(t => t is not Webhooks.IStartupAfterSchema) ?? [])
            {
                await task.RunSiteOnlyAsync(cancellationToken).ConfigureAwait(false);
            }
            registry.Set(view with { IsWaiting = false });
            // These read as a visitor does, which is refused until now.
            foreach (var task in tasks?.OfType<Webhooks.IStartupAfterSchema>() ?? [])
            {
                await task.RunSiteOnlyAsync(cancellationToken).ConfigureAwait(false);
            }
            LogReady(logger, latest.Hash);
        }
        return true;
    }

    /// <summary>The view with the newest revision, and what that changed that this host can't safely run beside.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A manifest from another version can fail to be read in any way; nothing here touches the database, and the reason is logged and answered.")]
    private async ValueTask<(SchemaView View, IReadOnlyList<string> Changes)> ViewOfAsync(ISchemaStore store, SchemaView view, SchemaRevisionRow latest, CancellationToken ct)
    {
        SchemaHistory history;
        try
        {
            var (data, revisions) = await SchemaHistories.LoadAsync(store, latest, ct).ConfigureAwait(false);
            history = new SchemaHistory(data, revisions);
        }
        catch (Exception ex) when (ex is JsonException or InvalidManifestException)
        {
            return (Unreadable(ex), []);
        }
        var hash = view.Schema.Hash;
        var older = latest.Hash != hash && await store.HasRevisionAsync(hash, ct).ConfigureAwait(false);
        try
        {
            var code = view.Schema.With(history);
            var own = new SchemaView(code) { Latest = latest.Hash, IsWaiting = view.IsWaiting };
            if (latest.Hash == hash)
            {
                return (own with { IsApplied = true }, []);
            }
            var applied = ContentSchema.Parse(latest.ManifestJson);
            applied.AttachHistory(history);
            if (older)
            {
                var since = SchemaPlanner.Plan(code, applied);
                code.Follow(applied, since);
                var changes = SchemaPlanner.Incompatible(since, applied, code);
                return (own with { Stored = applied, IsApplied = true, AppliedHash = latest.Hash, IsOutdated = changes.Count > 0 }, changes);
            }
            // Never applied here, so newer than what is. A host that applied its model and no longer finds it recorded keeps what it has.
            return (view.IsApplied ? view with { Latest = latest.Hash, Unreadable = null } : own with { Stored = applied }, []);
        }
        catch (Exception ex)
        {
            return (Unreadable(ex), []);
        }

        SchemaView Unreadable(Exception ex) => view with { Latest = latest.Hash, Unreadable = ex.Message };
    }

    private void Log(SchemaView before, SchemaView now, IReadOnlyList<string> changes)
    {
        if (now.Unreadable is { } reason)
        {
            if (before.Unreadable != reason || before.Latest != now.Latest)
            {
                LogUnreadable(logger, now.Latest!, reason);
            }
        }
        else if (now.IsOutdated && SiteOnly)
        {
            LogOutdatedSite(logger, now.Schema.Hash, now.AppliedHash, string.Join("; ", changes));
        }
        else if (now.IsOutdated)
        {
            LogOutdated(logger, now.Schema.Hash, now.AppliedHash, string.Join("; ", changes));
        }
        else if (now.IsOlder)
        {
            LogOlder(logger, now.Schema.Hash, now.AppliedHash);
        }
        else if (now.IsPending)
        {
            LogNewer(logger, now.Schema.Hash, now.Latest!);
        }
        else if (!before.IsWaiting && (before.Unreadable is not null || before.IsPending || before.IsOlder))
        {
            LogApplied(logger, now.AppliedHash);
        }
    }

    private bool Wait()
    {
        if (!_waiting)
        {
            _waiting = true;
            LogWaiting(logger);
        }
        return false;
    }

    [LoggerMessage(LogLevel.Information, "This host serves the site alone, with the schema {Hash}")]
    private static partial void LogReady(ILogger logger, string hash);

    [LoggerMessage(LogLevel.Information, "The database has applied this host's content model ({Hash})")]
    private static partial void LogApplied(ILogger logger, string hash);

    [LoggerMessage(LogLevel.Warning, "The database isn't ready for this version: start the host with the CMS (Aronia:Roles web,worker) on it, which migrates it. Pages answer 503 until then.")]
    private static partial void LogWaiting(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "This host's content model ({Code}) is newer than the one the database has applied ({Applied}): content is read as it is stored until this host's is applied.")]
    private static partial void LogNewer(ILogger logger, string code, string applied);

    [LoggerMessage(LogLevel.Warning, "The database has applied a newer content model ({Applied}) than this host's ({Code}): pages of types it added answer 503 here. Deploy this host too.")]
    private static partial void LogOlder(ILogger logger, string code, string applied);

    [LoggerMessage(LogLevel.Error, "The database has applied a newer content model ({Applied}) that changed what this host's ({Code}) reads: {Changes}. Pages may lack content and aren't cached until this host is deployed too.")]
    private static partial void LogOutdatedSite(ILogger logger, string code, string applied, string changes);

    [LoggerMessage(LogLevel.Error, "The database has applied a newer content model ({Applied}) that this host's ({Code}) can't safely run beside: {Changes}. It isn't ready, refuses writes and leaves background work to the hosts on the newer model. Deploy this host too.")]
    private static partial void LogOutdated(ILogger logger, string code, string applied, string changes);

    [LoggerMessage(LogLevel.Error, "The database has applied a content model ({Applied}) this version of Aronia can't read: {Reason} Content answers 503 here until it can. Deploy the version that applied it to this host too.")]
    private static partial void LogUnreadable(ILogger logger, string applied, string reason);
}
