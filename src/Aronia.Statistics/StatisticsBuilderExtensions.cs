using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Statistics;

public static class StatisticsBuilderExtensions
{
    /// <summary>
    /// Adds statistics (docs/spec/10-platform.md#statistics): how people and AI find and read the site, by entry, as totals per
    /// day, and the operations that read them. Configured by <c>Aronia:Statistics</c> (and <paramref name="configure"/>); off in
    /// development unless <c>Enabled</c> says otherwise. A front end of its own sends its counts with a service token whose
    /// scope is <c>statistics:collect</c>; so does a host that serves the site alone, through <c>Forward</c>.
    /// </summary>
    public static AroniaBuilder AddStatistics(this AroniaBuilder builder, Action<StatisticsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddOptions<StatisticsOptions>()
            .BindResumable(StatisticsOptions.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        if (configure is not null)
        {
            services.Configure(configure);
        }
        services.TryAddSingleton<AroniaHostSettings>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<StatisticsOptions>, StatisticsOptionsValidator>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<StatisticsOptions>>().Value);
        services.TryAddSingleton<StatisticsBots>();
        services.TryAddSingleton<StatisticsState>();
        services.TryAddSingleton(sp => new StatisticsBuffer(sp.GetRequiredService<StatisticsState>(), sp.GetRequiredService<StatisticsBots>(), sp.GetRequiredService<SiteOrigins>(),
            sp.GetRequiredService<SchemaRegistry>(), sp.GetRequiredService<IStorage>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<StatisticsCursors>();
        services.TryAddSingleton<StatisticsReads>();
        services.TryAddSingleton<StatisticsFindings>();
        services.TryAddSingleton<StatisticsForwarder>();
        // Null where a host that serves the site alone isn't told where to send: it counts nothing.
        services.TryAddSingleton<IStatisticsCollector>(sp => Counting(sp) switch
        {
            true => sp.GetRequiredService<StatisticsBuffer>(),
            false => sp.GetRequiredService<StatisticsForwarder>(),
            null => null!,
        });
        services.AddHostedService<StatisticsService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, ForwardConnections>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, StatisticsStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, StatisticsEndpoints>());
        builder.AddJob<StatisticsPruneJob>();
        return builder.AddOperations(StatisticsOperations.Descriptors, StatisticsOperations.AddHandlers, StatisticsJsonContext.Default);
    }

    /// <summary>Whether this host counts by itself (true), sends its counts on (false) or neither (null).</summary>
    internal static bool? Counting(IServiceProvider services) =>
        !services.GetRequiredService<StatisticsState>().SiteOnly ? true
        : services.GetRequiredService<StatisticsOptions>().Forward is { Url: not null, Token: not null } ? false
        : null;

    /// <summary>The loop this host needs: which one is known when the options are, not when services are added.</summary>
    private sealed class StatisticsService(IServiceProvider services) : IHostedService, IDisposable
    {
        private BackgroundService? _loop;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _loop = Counting(services) switch
            {
                true => ActivatorUtilities.CreateInstance<StatisticsFlushService>(services),
                false => services.GetRequiredService<StatisticsForwarder>(),
                null => null,
            };
            return _loop?.StartAsync(cancellationToken) ?? Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => _loop?.StopAsync(cancellationToken) ?? Task.CompletedTask;

        public void Dispose() => _loop?.Dispose();
    }
}

/// <summary>Where a host that serves the site alone sends its counts, with a service token.</summary>
internal sealed class ForwardConnections(StatisticsOptions options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() => UnencryptedConnection.OfUrl($"{StatisticsOptions.Section}:Forward:Url", options.Forward.Url, siteOnly: true);
}
