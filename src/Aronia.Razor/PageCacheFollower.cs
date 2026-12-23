using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Razor;

/// <summary>
/// Drops kept pages as their content is published, on whichever host (docs/plans/razor-page-cache.md): follows the event log from where it
/// was when this host started, woken as events commit. It only reads, so it runs on a site-only host too.
/// </summary>
internal sealed class PageCacheFollower(PageCache cache, SchemaRegistry registry, IStorage storage, IWakeSignals signals, TimeProvider clock, ILogger<PageCacheFollower> logger) : BackgroundService
{
    /// <summary>How long a publish may go unseen where no signal comes.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private const int Batch = 1000;

    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>After the last settled event read; null until the log's end is known, and again after a failure.</summary>
    private EventCursor? _cursor;

    /// <summary>The events purged already that the cursor can't pass yet, by position.</summary>
    private readonly HashSet<long> _ahead = [];

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The loop goes on; the cache stops answering while it fails.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!cache.Enabled)
        {
            return;
        }
        var log = new LoopLog("The page cache's look for published content", logger, storage, clock);
        while (!stoppingToken.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            // Asked for before reading, so an event that commits meanwhile isn't missed until the next look.
            var signal = signals.WaitAsync(WakeChannels.Events, wait.Token);
            try
            {
                if (!registry.View.IsWaiting)
                {
                    // A site-only host may start before its database has any tables.
                    await FollowAsync(stoppingToken).ConfigureAwait(false);
                }
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                log.Failed(exception);
                // Not on the signal: a database that answers with errors and keeps signalling would be asked in a tight loop.
                signal = Task.Delay(Timeout.Infinite, wait.Token);
            }
            await Task.WhenAny(signal, Task.Delay(Interval, clock, wait.Token)).ConfigureAwait(false);
            await wait.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Drops the pages that everything committed until now changed.</summary>
    public async Task FollowAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var started = clock.GetUtcNow();
            if (_cursor is null)
            {
                var end = await storage.EventLog.GetEndAsync(cancellationToken).ConfigureAwait(false);
                _ahead.Clear();
                cache.Clear();
                _cursor = end;
            }
            var after = _cursor.Value;
            while (true)
            {
                var events = await storage.EventLog.ReadTagsAsync(after, Batch, cancellationToken).ConfigureAwait(false);
                Purge(events);
                if (events.Count < Batch)
                {
                    break;
                }
                after = events[^1].Cursor;
            }
            cache.Followed(started);
        }
        catch
        {
            // The database may be another one when it is back (a restored one): the log is taken up at its end then, with an empty cache.
            _cursor = null;
            throw;
        }
        finally
        {
            _one.Release();
        }
    }

    private void Purge(IReadOnlyList<EventTags> events)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var read in events)
        {
            var known = read.Settled ? _ahead.Remove(read.Cursor.Position) : !_ahead.Add(read.Cursor.Position);
            if (!known)
            {
                tags.UnionWith(read.Tags);
            }
            if (read.Settled)
            {
                _cursor = read.Cursor;
            }
        }
        if (tags.Count > 0)
        {
            cache.Purge(tags);
        }
    }

    public override void Dispose()
    {
        _one.Dispose();
        base.Dispose();
    }
}
