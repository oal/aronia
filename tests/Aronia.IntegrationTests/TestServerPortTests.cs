using System.Net;
using System.Net.Sockets;
using DotNet.Testcontainers.Containers;
using Npgsql;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The test server on the host's network, whose port another process may take before Postgres binds it
/// (<see cref="AroniaPostgres.StartOnHostNetworkAsync"/>).
/// </summary>
public sealed class TestServerPortTests
{
    private const string Image = "docker.io/library/postgres:18";

    private static void SkipElsewhere()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "About the Postgres container; SQLite has no server.");
        ContainerRuntime.Configure();
        Assert.SkipUnless(ContainerRuntime.UseHostNetwork, "The containers aren't on the host's network here.");
    }

    [Fact]
    public async Task A_server_whose_port_was_taken_starts_on_another_one()
    {
        SkipElsewhere();
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var ports = new Queue<int>([PortOf(taken), FreePort()]);
        var expected = ports.Last();
        await using var server = await AroniaPostgres.StartOnHostNetworkAsync(Image, [], ports.Dequeue);
        Assert.Equal(expected, new NpgsqlConnectionStringBuilder(server.AdminConnectionString).Port);
        await CheckAsync(server, expected);
    }

    [Fact]
    public async Task Another_test_run_s_server_on_the_port_isn_t_taken_for_this_one()
    {
        SkipElsewhere();
        // Both runs found the same port free, and the other one's server has it.
        await using var other = await AroniaPostgres.StartOnHostNetworkAsync(Image, [], FreePort);
        var ports = new Queue<int>([new NpgsqlConnectionStringBuilder(other.AdminConnectionString).Port, FreePort()]);
        var expected = ports.Last();
        await using var server = await AroniaPostgres.StartOnHostNetworkAsync(Image, [], ports.Dequeue);
        Assert.Equal(expected, new NpgsqlConnectionStringBuilder(server.AdminConnectionString).Port);
        await CheckAsync(server, expected);
    }

    [Fact]
    public async Task Any_other_failure_to_start_is_thrown_at_once_with_the_server_s_log()
    {
        SkipElsewhere();
        var starts = 0;
        var failure = await Assert.ThrowsAsync<ContainerNotRunningException>(() => AroniaPostgres.StartOnHostNetworkAsync(Image, ["-c", "no_such_setting=1"], () =>
        {
            starts++;
            return FreePort();
        }));
        Assert.Contains("no_such_setting", failure.Message);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task A_port_that_is_taken_every_time_ends_with_the_server_s_log()
    {
        SkipElsewhere();
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var starts = 0;
        var failure = await Assert.ThrowsAsync<ContainerNotRunningException>(() => AroniaPostgres.StartOnHostNetworkAsync(Image, [], () =>
        {
            starts++;
            return PortOf(taken);
        }));
        Assert.Contains("Address already in use", failure.Message);
        Assert.Equal(5, starts);
    }

    private static async Task CheckAsync(AroniaPostgres server, int port)
    {
        await using var connection = new NpgsqlConnection(server.AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT current_setting('port')::int", connection);
        Assert.Equal(port, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return PortOf(listener);
    }

    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
}
