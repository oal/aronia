using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Aronia.Cli.Commands;
using Aronia.Cli.Output;
using Aronia.Testing;
using Aronia.TestStorage;
using Npgsql;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The Postgres container of <c>aronia dev</c>, with the machine's own Podman or Docker.</summary>
public sealed class DevPostgresTests : IAsyncLifetime
{
    private readonly string _name = "aronia-dev-test-" + Guid.NewGuid().ToString("N")[..12];
    private readonly StringWriter _error = new();
    private readonly Dictionary<string, string> _variables = [];
    private CliContext _context = null!;
    private string _runtime = null!;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite storage has no container.");
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The host's network is the machine's own on Linux only.");
        _context = new CliContext
        {
            Out = TextWriter.Null,
            Error = _error,
            IsTerminal = false,
            WorkingDirectory = AppContext.BaseDirectory,
            GetEnvironmentVariable = name => _variables.GetValueOrDefault(name),
            ProcessPath = "/usr/local/bin/aronia",
        };
        _runtime = DevCommand.ContainerRuntime(_context);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_runtime is not null)
        {
            await RunAsync("rm", "-f", _name);
            await RunAsync("volume", "rm", "-f", $"{_name}-pgdata");
        }
        await _error.DisposeAsync();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public async Task A_port_in_use_is_refused_before_a_container_starts(string hostNetwork)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var problem = (await Assert.ThrowsAsync<CliProblemException>(() => EnsureAsync(port, hostNetwork))).Problem;

        Assert.Equal(("usage", "portInUse"), (problem.Code, problem.Reason));
        Assert.Contains("aronia dev --pg-port", problem.Hint, StringComparison.Ordinal);
        Assert.Contains("dev.pgPort", problem.Hint, StringComparison.Ordinal);
        Assert.NotEqual(0, (await RunAsync("container", "inspect", _name)).Exit);
    }

    [Fact]
    public async Task Another_server_that_took_the_port_after_the_check_isnt_taken_for_the_containers()
    {
        // A Postgres that answers on the port, with the same user and password: what the host must not be given.
        var taken = new NpgsqlConnectionStringBuilder((await AroniaPostgres.GetSharedAsync()).AdminConnectionString).Port;
        // The image first (the shared server may run in another runtime), so the clock measures no download.
        await RunAsync("pull", "docker.io/library/postgres:18");
        var clock = Stopwatch.StartNew();

        var problem = (await Assert.ThrowsAsync<CliProblemException>(() => DevCommand.StartPostgresAsync(_runtime, _name, taken, hostNetwork: true, create: true,
            TestContext.Current.CancellationToken))).Problem;

        Assert.Equal("processFailed", problem.Reason);
        Assert.Contains("Address already in use", problem.Message, StringComparison.Ordinal);
        Assert.Contains("aronia dev --pg-port", problem.Hint, StringComparison.Ordinal);
        Assert.Contains("dev.pgPort", problem.Hint, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(45), $"It took {clock.Elapsed} to notice that the container had exited.");
    }

    [Fact]
    public async Task A_running_container_is_reused_and_another_port_or_network_recreates_it_over_its_data()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, "CREATE TABLE kept (id int)");
        var first = await IdAsync();

        // It holds its port itself, which is no reason to refuse it; nor is a stopped one refused.
        await EnsureAsync(port, "1");
        Assert.Equal(first, await IdAsync());
        await RunAsync("stop", _name);
        await EnsureAsync(port, "1");
        Assert.Equal(first, await IdAsync());

        // The port the old container held is free again once it is removed.
        await EnsureAsync(port, "0");
        Assert.NotEqual(first, await IdAsync());
        await ExecuteAsync(port, "INSERT INTO kept VALUES (1)");

        var other = FreePort();
        await EnsureAsync(other, "1");
        Assert.Contains($"recreating it on 127.0.0.1:{other}", _error.ToString(), StringComparison.Ordinal);
        await ExecuteAsync(other, "INSERT INTO kept VALUES (2)");
    }

    [Fact]
    public async Task Reset_empties_the_projects_database_and_leaves_the_container_and_volume()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, "CREATE TABLE kept (id int); INSERT INTO kept VALUES (1)");
        var id = await IdAsync();

        await DevCommand.ResetPostgresAsync(_context, _runtime, _name, port, TestContext.Current.CancellationToken);

        Assert.Equal(id, await IdAsync());
        Assert.StartsWith("true", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync("volume", "inspect", $"{_name}-pgdata")).Exit);
        await using var connection = new NpgsqlConnection($"Host=127.0.0.1;Port={port};Username=postgres;Password=postgres;Database=aronia;Pooling=false");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'", connection);
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
    }

    [Fact]
    public async Task Reset_probe_reads_the_system_tables_and_reports_a_stopped_container_without_starting_it()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, """
            CREATE SCHEMA aronia;
            CREATE TABLE aronia.entries (id uuid PRIMARY KEY, revision bigint NOT NULL DEFAULT 0);
            CREATE TABLE aronia.drafts (entry_id uuid, locale text, changeset_id uuid, revision bigint NOT NULL DEFAULT 0);
            CREATE TABLE aronia.users (id text PRIMARY KEY);
            CREATE TABLE aronia.passkeys (credential_id bytea PRIMARY KEY);
            CREATE TABLE aronia.api_tokens (id uuid PRIMARY KEY);
            CREATE TABLE aronia.events (position bigint PRIMARY KEY);
            INSERT INTO aronia.entries (id) SELECT gen_random_uuid() FROM generate_series(1, 3);
            INSERT INTO aronia.drafts (entry_id, locale) SELECT id, '' FROM aronia.entries LIMIT 2;
            INSERT INTO aronia.users (id) VALUES ('a'), ('b');
            INSERT INTO aronia.api_tokens (id) SELECT gen_random_uuid() FROM generate_series(1, 4);
            INSERT INTO aronia.events (position) SELECT generate_series(1, 5);
            """);

        var facts = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);

        Assert.Equal((3L, 2L, 2L, 4L), (facts.Counts!.Entries, facts.Counts.Drafts, facts.Counts.Users, facts.Counts.ApiTokens));
        Assert.Null(facts.Unreadable);
        Assert.Contains("entries=3", facts.State, StringComparison.Ordinal);
        Assert.Equal(facts.StateHash, (await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken)).StateHash);

        // Content written after the first probe changes the state a confirm token binds to.
        await ExecuteAsync(port, "INSERT INTO aronia.entries (id) VALUES (gen_random_uuid())");
        var changed = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
        Assert.NotEqual(facts.StateHash, changed.StateHash);

        // A stopped container is not started just to count: kinds are still reported, counts are not.
        await RunAsync("stop", _name);
        var stopped = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
        Assert.Null(stopped.Counts);
        Assert.Contains("stopped", stopped.Unreadable, StringComparison.Ordinal);
        Assert.Equal("false", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
    }

    private Task EnsureAsync(int port, string hostNetwork)
    {
        _variables["ARONIA_DEV_HOST_NETWORK"] = hostNetwork;
        return DevCommand.EnsurePostgresAsync(_context, _runtime, _name, port, TestContext.Current.CancellationToken);
    }

    private static async Task ExecuteAsync(int port, string sql)
    {
        await using var connection = new NpgsqlConnection($"Host=127.0.0.1;Port={port};Username=postgres;Password=postgres;Database=aronia;Pooling=false");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private async Task<string> IdAsync() => (await RunAsync("container", "inspect", "-f", "{{.Id}}", _name)).Out;

    private async Task<(int Exit, string Out)> RunAsync(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(_runtime, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await error;
        await process.WaitForExitAsync();
        return (process.ExitCode, output);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
