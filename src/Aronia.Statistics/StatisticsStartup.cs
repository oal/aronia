using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Jobs;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Statistics;

/// <summary>Makes the module's tables, and says at startup whether it counts here. A host that serves the site alone makes nothing.</summary>
internal sealed partial class StatisticsStartup(StatisticsState state, StatisticsBots bots, IStorage storage, ILogger<StatisticsStartup> logger) : IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        foreach (var bot in bots.Configured.Where(b => !KnownBots.LooksAutomated(b.Token)))
        {
            LogNotSent(logger, bot.Name);
        }
        await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            await session.Statistics.EnsureAsync(cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        // So that no operation has to make it, on a second connection.
        await storage.Query.GetSystemKeyAsync(StatisticsCursors.KeyName, cancellationToken).ConfigureAwait(false);
        if (!state.Enabled)
        {
            LogOff(logger, state.Options.Enabled is null ? "it is a development environment (Aronia:Statistics:Enabled turns it on)" : "Aronia:Statistics:Enabled is false");
        }
        else if (!await state.IsOnAsync(cancellationToken).ConfigureAwait(false))
        {
            LogOff(logger, "its database was restored from another environment");
        }
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        if (state.Options.Forward is not { Url: not null, Token: not null })
        {
            LogOff(logger, "it serves the site alone and has no Aronia:Statistics:Forward:Url and :Token to send counts to the CMS with");
        }
        else if (!state.Enabled)
        {
            LogOff(logger, "Aronia:Statistics:Enabled isn't on here");
        }
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "This host counts no statistics: {Why}")]
    private static partial void LogOff(ILogger logger, string why);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Aronia:Statistics:KnownBots:{Bot} has a token the front ends don't take for a bot's, so they never send it: use one with 'bot', 'crawl', 'spider' or such in it")]
    private static partial void LogNotSent(ILogger logger, string bot);
}

/// <summary><c>statistics.prune</c> (destructive, daily): removes what is past its time, and what no longer has an entry or a site.</summary>
internal sealed class StatisticsPruneJob(StatisticsOptions options, SchemaRegistry registry) : IJob
{
    private const int Batch = 5_000;

    /// <summary>How long a finding stays put away.</summary>
    public const int DismissalDays = 90;

    public static JobDefinition Definition => new("statistics.prune", "15 4 * * *")
    {
        Destructive = true,
        Description = "Remove statistics past their time, and those of entries and sites that are gone.",
        Timeout = TimeSpan.FromMinutes(10),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = context.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var retention = new StatisticsRetention(today.AddMonths(-options.MonthsKept), today.AddDays(-options.SearchDays), today.AddDays(-options.MissingDays),
            today.AddDays(-options.BotPageDays), now.AddDays(-DismissalDays), [.. registry.ServedSites.Select(s => s.Id)]);
        var rows = 0L;
        foreach (var table in Enum.GetValues<StatisticsTable>())
        {
            int removed;
            do
            {
                await using (var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
                {
                    removed = await session.Statistics.PruneAsync(table, retention, Batch, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                rows += removed;
                await context.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
            }
            while (removed > 0);
        }
        return new JsonObject { ["rows"] = rows };
    }
}
