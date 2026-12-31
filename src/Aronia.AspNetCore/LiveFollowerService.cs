using Aronia.Live;
using Aronia.Storage;

namespace Aronia.AspNetCore;

/// <summary>
/// Runs the process's one live follower: it wakes as events commit or presence and leases change, and on a short
/// interval, so open live streams get hints. A site-only host maps no Authoring API and runs no follower.
/// </summary>
internal sealed partial class LiveFollowerService(
    LiveFeedFollower follower,
    LiveOptions options,
    IWakeSignals signals,
    Microsoft.Extensions.Options.IOptions<AroniaHostOptions> hostOptions,
    TimeProvider clock,
    IStorage storage,
    Microsoft.Extensions.Logging.ILogger<LiveFollowerService> logger) : Microsoft.Extensions.Hosting.BackgroundService
{
    /// <summary>How often the follower looks at the log and the live holds, with or without a wake-up.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        new Aronia.Hosting.WorkerLoop("The live stream's follower", storage, clock, logger)
        {
            Enabled = options.Enabled && !hostOptions.Value.SiteOnly,
            Interval = () => Interval,
            Wakes = [(signals, WakeChannels.Events), (signals, WakeChannels.Presence)],
        }.RunAsync(follower.FollowAsync, stoppingToken);
}
