using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Postgres;
using Aronia.Statistics;
using Aronia.Storage;
using Aronia.Testing;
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
    [InlineData(1, 10)]
    [InlineData(2, 12)]
    [InlineData(4, 24)]
    [InlineData(8, 48)]
    [InlineData(32, 65)]
    public void The_default_budget_follows_the_processors(int processors, int budget) =>
        Assert.Equal(budget, PostgresStorageOptions.DefaultBudget(processors));

    [Fact]
    public void Without_a_pool_size_the_budget_is_the_default_for_this_machine() =>
        Assert.Equal(PostgresStorageOptions.DefaultBudget(Environment.ProcessorCount), new PostgresStorageOptions { ConnectionString = "Host=db;Database=x" }.Budget());

    [Theory]
    [InlineData("Host=db;Database=x", false)]
    [InlineData("Host=db;Database=x;Connection Idle Lifetime=600", true)]
    public void Idle_connections_close_after_a_minute_unless_the_connection_string_says(string connectionString, bool sets) =>
        Assert.Equal(sets, new PostgresStorageOptions { ConnectionString = connectionString }.SetsIdleLifetime());

    [Theory]
    [InlineData("Host=db;Database=x", 60)]
    [InlineData("Host=db;Database=x;Connection Idle Lifetime=600", 600)]
    [InlineData("Host=db;Database=x;connectionidlelifetime=30", 30)]
    [InlineData("Host=db;Database=x;Connection Pruning Interval=120", 120)]
    public void A_pools_idle_lifetime_is_a_minute_or_what_the_connection_string_needs(string connectionString, int seconds)
    {
        var options = new PostgresStorageOptions { ConnectionString = connectionString };
        var pool = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        options.CloseIdleConnections(pool);
        Assert.Equal(seconds, pool.ConnectionIdleLifetime);
        // Npgsql refuses a lifetime under the pruning interval when it builds a pool.
        new Npgsql.NpgsqlDataSourceBuilder(pool.ConnectionString).Build().Dispose();
    }

    [Theory]
    [InlineData("Host=db;Database=x;Maximum Pool Size=40", null, 40)]
    [InlineData("Host=db;Database=x;Max Pool Size=30", null, 30)]
    [InlineData("Host=db;Database=x;MaxPoolSize=200", null, 200)]
    [InlineData("Host=db;Database=x;Maximum Pool Size=40", 12, 12)]
    public void The_budget_is_the_option_then_the_connection_strings_pool_size(string connectionString, int? option, int budget) =>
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
        var expected = PostgresStorageOptions.DefaultBudget(Environment.ProcessorCount);
        var (operations, reads) = PostgresStorageOptions.ConnectionSplit(expected);
        Assert.Equal(operations, (int)connections["operations"]!);
        Assert.Equal(reads, (int)connections["reads"]!);
        Assert.Equal(1 + PostgresStorageOptions.ClaimConnections, (int)connections["other"]!);
        var max = (int)connections["serverMax"]!;
        var reserved = (int)connections["reserved"]!;
        Assert.True(max > 0 && reserved >= 0);
        Assert.Equal(expected + 1 + PostgresStorageOptions.ClaimConnections > max - reserved, (bool)connections["exceeds"]!);

        // A budget the server can't take is reported, and startup logs a warning.
        await using var storage = new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString, MaxConnections = max * 2 });
        await using var read = await storage.BeginReadAsync(TestContext.Current.CancellationToken);
        var budget = await storage.GetConnectionBudgetAsync(read, TestContext.Current.CancellationToken);
        Assert.True(budget is { Exceeds: true });
        var logs = new ListLogger();
        var initializer = new AroniaInitializer(storage, host.Services.GetRequiredService<Aronia.Operations.OperationExecutor>(), logs);
        await initializer.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Contains(logs.Warnings, w => w.Contains($"more than the database's max_connections ({max})", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Consumers_holding_their_claims_leave_the_operations_pool_to_their_writes_and_to_editors()
    {
        // #182: with a budget of 10, operations get 2 connections. Two consumers working through a batch each held one of
        // them for their claim, and their writes (and an editor's save) waited for a third until the pool timed out.
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' connection pools; SQLite has one connection and one writer.");
        await using var host = await Hosts.StartAsync();
        await using var storage = new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString, MaxConnections = 10 });
        Assert.Equal((2, 8), PostgresStorageOptions.ConnectionSplit(10));
        var ct = TestContext.Current.CancellationToken;

        var claims = new List<Aronia.Events.IEventBatch>();
        try
        {
            foreach (var consumer in new[] { "test:a", "test:b", "test:c" })
            {
                claims.Add((await storage.EventLog.ClaimAsync(consumer, 10, ct))!);
            }
            using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
            soon.CancelAfter(TimeSpan.FromSeconds(5));
            // Two operations at once, as a consumer's write beside an editor's save: both get a connection while the claims are held.
            var first = storage.EventLog.GetCursorAsync("test:a", soon.Token).AsTask();
            var second = storage.EventLog.GetCursorAsync("test:b", soon.Token).AsTask();
            await Task.WhenAll(first, second);
            Assert.NotNull(await first);
        }
        finally
        {
            foreach (var claim in claims)
            {
                await claim.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_rolled_back_session_gives_its_connection_back_before_it_is_disposed()
    {
        // A dry run rolls back and then issues its confirm token on a connection of its own, while its session is still in
        // scope: two dry runs at once on an operations pool of 2 waited on each other until the pool timed out (#182).
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' connection pools; SQLite has one connection and one writer.");
        await using var host = await Hosts.StartAsync();
        await using var storage = new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString, MaxConnections = 10 });
        var ct = TestContext.Current.CancellationToken;
        await using var first = await storage.BeginAsync(null, ct);
        await using var second = await storage.BeginAsync(null, ct);
        await first.RollbackAsync(ct);
        await second.RollbackAsync(ct);

        using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        soon.CancelAfter(TimeSpan.FromSeconds(5));
        await Task.WhenAll(storage.EventLog.GetCursorAsync("test:a", soon.Token).AsTask(), storage.EventLog.GetCursorAsync("test:b", soon.Token).AsTask());
    }

    [Theory]
    [InlineData("media.signing")]
    [InlineData("query.cursor")]
    [InlineData("authoring.cursor")]
    [InlineData("statistics.cursor")]
    public async Task Operations_that_have_every_connection_of_theirs_can_still_read_a_key(string key)
    {
        // #426: entries.get reads the media signing key, the first time in a process, while it holds its own connection. As many
        // first reads at once as the operations pool has connections waited on each other until the pool timed out.
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' connection pools; SQLite has one connection and one writer.");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddStatistics());
        await using var storage = new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString, MaxConnections = 10 });
        Assert.Equal((2, 8), PostgresStorageOptions.ConnectionSplit(10));
        var ct = TestContext.Current.CancellationToken;
        await using var first = await storage.BeginAsync(null, ct);
        await using var second = await storage.BeginAsync(null, ct);

        using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        soon.CancelAfter(TimeSpan.FromSeconds(5));
        // Made at startup: only making one takes an operations connection.
        Assert.Equal(32, (await storage.Query.GetSystemKeyAsync(key, soon.Token)).Length);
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

/// <summary>
/// A host whose operations have one connection each to work with, on Postgres: an operation that waits for a second one while it
/// holds its own gets "The connection pool has been exhausted" (#427). For the tests that run every operation, so a new one is held to it.
/// </summary>
internal static class OneOperationsConnection
{
    /// <summary>The smallest budget there is: two connections for operations, of which <see cref="HoldAsync"/> takes one.</summary>
    public static AroniaBuilder WithSmallestBudget(this AroniaBuilder cms)
    {
        if (cms.Services.LastOrDefault(d => d.ServiceType == typeof(PostgresStorageOptions))?.ImplementationInstance is PostgresStorageOptions options)
        {
            options.MaxConnections = 3;
        }
        return cms;
    }

    public static async Task<IAsyncDisposable?> HoldAsync(AroniaTestHost host) =>
        SqliteTestStorage.Selected ? null : await host.Services.GetRequiredService<IStorage>().BeginAsync(TestContext.Current.CancellationToken);
}
