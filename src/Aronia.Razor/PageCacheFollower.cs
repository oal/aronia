using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Razor;

/// <summary>
/// Drops kept pages as their content is published, on whichever host (docs/spec/07-frontend.md#the-page-cache): follows the event log from where it
/// was when this host started, woken as events commit. It only reads, so it runs on a site-only host too.
/// </summary>
internal sealed class PageCacheFollower(PageCache cache, SchemaRegistry registry, IEventLog log, IStorage storage, IWakeSignals signals, TimeProvider clock, ILogger<PageCacheFollower> logger) : BackgroundService
{
    /// <summary>How long a publish may go unseen where no signal comes.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private const int Batch = 1000;

    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>After the last settled event read; null until the log's end is known, and again after a failure.</summary>
    private EventCursor? _cursor;

    /// <summary>The events purged already that the cursor can't pass yet, by position.</summary>
    private readonly HashSet<long> _ahead = [];

    /// <summary>Follows the log on each pass, but not while <see cref="SchemaView.IsWaiting"/>: a site-only host may start before its database has any tables.</summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        new WorkerLoop("The page cache's look for published content", storage, clock, logger)
        {
            Enabled = cache.Enabled,
            Interval = () => Interval,
            Wakes = [(signals, WakeChannels.Events)],
        }.RunAsync(ct => registry.View.IsWaiting ? Task.CompletedTask : FollowAsync(ct), stoppingToken);

    /// <summary>Drops the pages that everything committed until now changed.</summary>
    public async Task FollowAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var started = clock.GetUtcNow();
            if (_cursor is null)
            {
                var end = await log.GetEndAsync(cancellationToken).ConfigureAwait(false);
                _ahead.Clear();
                cache.Clear();
                _cursor = end;
            }
            var after = _cursor.Value;
            var unsettled = false;
            while (true)
            {
                var events = await log.ReadTagsAsync(after, Batch, cancellationToken).ConfigureAwait(false);
                Purge(events, ref unsettled);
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

    /// <summary>
    /// Purges what the events name, and moves the cursor to the last settled one before any that isn't. Each batch is a read of its own, so one
    /// may find settled what sorts after an event the batch before it couldn't see yet: past an unsettled event, a pass never moves the cursor.
    /// </summary>
    private void Purge(IReadOnlyList<EventTags> events, ref bool unsettled)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var read in events)
        {
            unsettled |= !read.Settled;
            var known = !unsettled ? _ahead.Remove(read.Cursor.Position) : !_ahead.Add(read.Cursor.Position);
            if (!known)
            {
                tags.UnionWith(read.Tags);
            }
            if (!unsettled)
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
