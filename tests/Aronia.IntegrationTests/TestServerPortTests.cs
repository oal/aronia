using System.Net;
using System.Net.Sockets;
using DotNet.Testcontainers.Configurations;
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
        await StartsElsewhereAsync(PortOf(taken));
    }

    [Fact]
    public async Task Another_test_run_s_server_on_the_port_isn_t_taken_for_this_one()
    {
        SkipElsewhere();
        // Both runs found the same port free, and the other one's server has it.
        await using var other = await AroniaPostgres.StartOnHostNetworkAsync(Image, [], FreePort);
        await StartsElsewhereAsync(new NpgsqlConnectionStringBuilder(other.AdminConnectionString).Port);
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

    [Fact]
    public async Task The_server_s_log_is_kept_in_a_file()
    {
        SkipElsewhere();
        await using var server = await AroniaPostgres.StartOnHostNetworkAsync(Image, [], FreePort);
        using var client = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder().Build();
        var container = await client.Containers.InspectContainerAsync(server.ContainerId!, TestContext.Current.CancellationToken);
        Assert.Equal("json-file", container.HostConfig?.LogConfig?.Type);
    }

    /// <summary>Starts a server that finds this port first and a free one each time after, as many as it takes: those can be taken meanwhile too.</summary>
    private static async Task StartsElsewhereAsync(int taken)
    {
        var found = new List<int>();
        await using var server = await AroniaPostgres.StartOnHostNetworkAsync(Image, [], () =>
        {
            found.Add(found.Count == 0 ? taken : FreePort());
            return found[^1];
        });
        Assert.True(found.Count > 1);
        Assert.NotEqual(taken, found[^1]);
        Assert.Equal(found[^1], new NpgsqlConnectionStringBuilder(server.AdminConnectionString).Port);
        await CheckAsync(server, found[^1]);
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
