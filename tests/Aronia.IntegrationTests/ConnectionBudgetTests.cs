using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// One connection budget for both pools, most of it for the Query API's reads (02): a burst of reads waits for a pooled
/// connection instead of making Postgres refuse connections to operations and the worker.
/// </summary>
public sealed class ConnectionBudgetTests
{
    [Theory]
    [InlineData(65, 15, 50)]
    [InlineData(100, 23, 77)]
    [InlineData(20, 5, 15)]
    [InlineData(3, 2, 1)]
    public void A_budget_goes_mostly_to_reads(int total, int operations, int reads) =>
        Assert.Equal((operations, reads), PostgresStorageOptions.ConnectionSplit(total));

    [Theory]
    [InlineData("Host=db;Database=x", null, 65)]
    [InlineData("Host=db;Database=x;Maximum Pool Size=40", null, 40)]
    [InlineData("Host=db;Database=x;Max Pool Size=30", null, 30)]
    [InlineData("Host=db;Database=x;MaxPoolSize=200", null, 200)]
    [InlineData("Host=db;Database=x;Maximum Pool Size=40", 12, 12)]
    public void The_budget_is_the_option_then_the_connection_strings_pool_size_then_65(string connectionString, int? option, int budget) =>
        Assert.Equal(budget, new PostgresStorageOptions { ConnectionString = connectionString, MaxConnections = option }.Budget());

    [Theory]
    [InlineData("Host=db;Database=x;Maximum Pool Size=2", null, "the connection string's Maximum Pool Size is 2")]
    [InlineData("Host=db;Database=x", 1, "MaxConnections is 1")]
    public void A_budget_under_three_stops_the_host(string connectionString, int? option, string message)
    {
        var refused = Assert.Throws<InvalidOperationException>(() => new PostgresStorageOptions { ConnectionString = connectionString, MaxConnections = option }.Validate());
        Assert.Contains(message, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_reports_the_pools_beside_the_servers_limit_and_a_budget_over_it_is_warned_about()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A server's connection limit, which SQLite has none of.");
        await using var host = await Hosts.StartAsync();
        var status = (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json;
        var connections = status["connections"]!;
        Assert.Equal(15, (int)connections["operations"]!);
        Assert.Equal(50, (int)connections["reads"]!);
        Assert.Equal(1, (int)connections["other"]!);
        var max = (int)connections["serverMax"]!;
        var reserved = (int)connections["reserved"]!;
        Assert.True(max > 0 && reserved >= 0);
        Assert.Equal(66 > max - reserved, (bool)connections["exceeds"]!);

        // A budget the server can't take is reported, and startup logs a warning.
        await using var storage = new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString, MaxConnections = max * 2 });
        var budget = await storage.GetConnectionBudgetAsync(TestContext.Current.CancellationToken);
        Assert.True(budget is { Exceeds: true });
        var logs = new ListLogger();
        var initializer = new AroniaInitializer(storage, host.Services.GetRequiredService<Aronia.Operations.OperationExecutor>(), logs);
        await initializer.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Contains(logs.Warnings, w => w.Contains($"more than the database's max_connections ({max})", StringComparison.Ordinal));
    }

    private sealed class ListLogger : ILogger<AroniaInitializer>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
