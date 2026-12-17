using Microsoft.Extensions.Logging;
using Aronia.Operations.Schema;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// Startup of a site-only host (docs/spec/02-architecture.md#site-only-hosts-m19). Another host manages the database: this one
/// migrates nothing, applies no schema plan and writes nothing. It waits until the database is ready for its build, and then
/// follows the applied schema with <see cref="FollowAsync"/>, as either host may be deployed first:
/// <list type="bullet">
/// <item>the same model: pages are read with it;</item>
/// <item>this host's is newer: pages are read in the shape they were stored in until the other host has applied the plan;</item>
/// <item>this host's is older: it goes on, reading renamed fields under their new keys and giving each field to the readers
/// both models admit (<see cref="ContentSchema.Follow"/>); what it can't know is <c>unavailable</c> and not "not found", and nothing it shows is kept by caches once a field it reads was removed.</item>
/// </list>
/// </summary>
public sealed partial class SiteOnlyStartup(IStorage storage, SchemaRegistry registry, ILogger<SiteOnlyStartup> logger, IEnumerable<Webhooks.IAroniaStartupTask>? tasks = null)
{
    private string? _followed;
    private bool _waiting;

    /// <summary>Whether the database is ready and pages are read from it.</summary>
    public bool Ready => registry.CanRead;

    /// <summary>Refuses reads until <see cref="FollowAsync"/> has found the database ready.</summary>
    internal void Begin() => registry.CanRead = false;

    /// <summary>Reads the applied schema and takes it in; false while the database isn't ready for this build.</summary>
    public async Task<bool> FollowAsync(CancellationToken cancellationToken)
    {
        if (!registry.CanRead && !await storage.IsMigratedAsync(cancellationToken).ConfigureAwait(false))
        {
            return Wait();
        }
        var code = registry.Schema;
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        if (await session.Schema.GetLatestRevisionAsync(cancellationToken).ConfigureAwait(false) is not { } latest)
        {
            return Wait();
        }
        if (!registry.CanRead)
        {
            foreach (var key in SystemKeys.Shared)
            {
                if (await storage.Query.FindSystemKeyAsync(key, cancellationToken).ConfigureAwait(false) is null)
                {
                    return Wait();
                }
            }
        }
        if (latest.Hash != _followed)
        {
            var (history, revisions) = await SchemaHistories.LoadAsync(session.Schema, latest, cancellationToken).ConfigureAwait(false);
            var read = new SchemaHistory(history, revisions);
            code.AttachHistory(read);
            if (latest.Hash == code.Hash)
            {
                code.Unfollow();
                registry.MarkApplied(latest.Hash);
                registry.IsOutdated = false;
            }
            else
            {
                var applied = ContentSchema.Parse(latest.ManifestJson);
                applied.AttachHistory(read);
                if (await session.Schema.HasRevisionAsync(code.Hash, cancellationToken).ConfigureAwait(false))
                {
                    var since = SchemaPlanner.Plan(code, applied);
                    code.Follow(applied, since);
                    var changed = since.Steps.Where(s => !SchemaPlanner.IsExpandCompatible(s)).Select(s => s.Description).ToList();
                    registry.IsOutdated = changed.Count > 0;
                    registry.MarkApplied(latest.Hash);
                    if (changed.Count > 0)
                    {
                        LogOutdated(logger, code.Hash, latest.Hash, string.Join("; ", changed));
                    }
                    else
                    {
                        LogOlder(logger, code.Hash, latest.Hash);
                    }
                }
                else
                {
                    registry.SetPendingView(applied);
                    LogNewer(logger, code.Hash, latest.Hash);
                }
            }
            _followed = latest.Hash;
        }
        if (!registry.CanRead)
        {
            foreach (var task in tasks ?? [])
            {
                await task.RunSiteOnlyAsync(cancellationToken).ConfigureAwait(false);
            }
            registry.CanRead = true;
            LogReady(logger, latest.Hash);
        }
        return true;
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

    [LoggerMessage(LogLevel.Warning, "The database isn't ready for this version: start the host with the CMS (Aronia:Roles web,worker) on it, which migrates it. Pages answer 503 until then.")]
    private static partial void LogWaiting(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "This host's content model ({Code}) is newer than the one the database has applied ({Applied}): pages are read as they are stored until the host with the CMS has applied it.")]
    private static partial void LogNewer(ILogger logger, string code, string applied);

    [LoggerMessage(LogLevel.Warning, "The database has applied a newer content model ({Applied}) than this host's ({Code}): pages of types it added answer 503 here. Deploy this host too.")]
    private static partial void LogOlder(ILogger logger, string code, string applied);

    [LoggerMessage(LogLevel.Error, "The database has applied a newer content model ({Applied}) that changed what this host's ({Code}) reads: {Changes}. Pages may lack content and aren't cached until this host is deployed too.")]
    private static partial void LogOutdated(ILogger logger, string code, string applied, string changes);
}
