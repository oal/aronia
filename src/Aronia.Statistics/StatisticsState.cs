using System.Data.Common;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Storage;

namespace Aronia.Statistics;

/// <summary>Whether this host counts now, and what.</summary>
internal sealed class StatisticsState(StatisticsOptions options, IOptions<AroniaHostOptions> host, EnvironmentState environment)
{
    public StatisticsOptions Options { get; } = options;

    public bool SiteOnly => host.Value.SiteOnly;

    /// <summary>Whether counting is switched on here (unset: not in development).</summary>
    public bool Enabled => Options.Enabled ?? host.Value.EnvironmentKind != EnvironmentKind.Development;

    public bool Counts(StatisticsEventType type) => Enabled && type switch
    {
        StatisticsEventType.View or StatisticsEventType.Missing => Options.People,
        StatisticsEventType.Search or StatisticsEventType.SearchClick => Options.Search,
        _ => Options.Bots,
    };

    /// <summary>
    /// Whether it counts now: switched on, and not over a database restored from another environment, whose numbers these
    /// readers aren't part of.
    /// </summary>
    public async ValueTask<bool> IsOnAsync(CancellationToken ct) => Enabled && await environment.AllowsOutboundAsync(ct).ConfigureAwait(false);

    /// <summary>The same inside an operation, read with its session.</summary>
    public async ValueTask<bool> IsOnAsync(IStorageSession session, CancellationToken ct) => Enabled && await environment.AllowsOutboundAsync(session, ct).ConfigureAwait(false);

    /// <summary>What a failure is called in a log: its type and the database's code, since its message can have a value in it.</summary>
    internal static string Name(Exception ex) => ex is DbException { SqlState: { Length: > 0 } state } ? $"{ex.GetType().Name} {state}" : ex.GetType().Name;
}
