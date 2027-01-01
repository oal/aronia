using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Aronia.Hosting;
using Aronia.Media;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Aronia.Postgres;
using Testcontainers.PostgreSql;

namespace Aronia.Testing;

/// <summary>
/// One PostgreSQL server per test run, and a database per test cloned from a migrated template
/// (<c>CREATE DATABASE … TEMPLATE</c>), so tests run in parallel with no shared state.
/// </summary>
/// <remarks>
/// The server is a Testcontainers <c>docker.io/library/postgres:18</c> container. With rootless Podman and no <c>DOCKER_HOST</c>,
/// the Podman socket under <c>$XDG_RUNTIME_DIR</c> is used, and the container runs on the host's network
/// (<see cref="ContainerRuntime.UseHostNetwork"/>): rootless Podman's published ports stall mid-sized results for a
/// delayed-ACK interval. Set <c>ARONIA_TEST_POSTGRES</c> to a connection string (a superuser on a server you run) to
/// skip the container.
/// </remarks>
public sealed class AroniaPostgres : IAsyncDisposable
{
    public const string ImageEnvironmentVariable = "ARONIA_TEST_POSTGRES_IMAGE";
    public const string ServerEnvironmentVariable = "ARONIA_TEST_POSTGRES";

    /// <summary>The image of the server with pgvector, for vector search tests (default <c>docker.io/pgvector/pgvector:pg18</c>).</summary>
    public const string VectorImageEnvironmentVariable = "ARONIA_TEST_PGVECTOR_IMAGE";

    /// <summary>A connection string to a server with pgvector you run, instead of the container.</summary>
    public const string VectorServerEnvironmentVariable = "ARONIA_TEST_PGVECTOR";

    private static readonly SharedServerStart<AroniaPostgres> Shared = new();
    private static readonly SharedServerStart<AroniaPostgres> Vector = new();

    private readonly IContainer? _container;
    private readonly ConcurrentDictionary<string, TestDatabase.TemplateEntry> _templates = new();
    private readonly SemaphoreSlim _cloneLock = new(1, 1);

    private AroniaPostgres(string adminConnectionString, IContainer? container)
    {
        AdminConnectionString = adminConnectionString;
        _container = container;
    }

    /// <summary>A connection string to the server's maintenance database, as a superuser.</summary>
    public string AdminConnectionString { get; }

    /// <summary>The container's id, or null for a server that was already there.</summary>
    internal string? ContainerId => _container?.Id;

    /// <summary>The server shared by every test in the process, started on first use.</summary>
    public static Task<AroniaPostgres> GetSharedAsync()
    {
        var image = Environment.GetEnvironmentVariable(ImageEnvironmentVariable) ?? "docker.io/library/postgres:18";
        return Shared.GetAsync(
            cancellationToken => StartRawAsync(ServerEnvironmentVariable, image, null, cancellationToken),
            $"the Postgres test server {image}");
    }

    /// <summary>
    /// A second shared server with the pgvector extension, started on first use, for the tests of vector search only (the
    /// shared server stays plain <c>docker.io/library/postgres:18</c>, as production databases without pgvector are).
    /// </summary>
    public static Task<AroniaPostgres> GetVectorAsync() => GetVectorAsync(Vector);

    internal static Task<AroniaPostgres> GetVectorAsync(
        SharedServerStart<AroniaPostgres> slot,
        Func<CancellationToken, Task<AroniaPostgres>>? start = null,
        TimeSpan? timeout = null,
        TimeProvider? clock = null,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default)
    {
        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var image = getEnv(VectorImageEnvironmentVariable) ?? "docker.io/pgvector/pgvector:pg18";
        return slot.GetAsync(
            start ?? (token => StartRawAsync(VectorServerEnvironmentVariable, image, null, token)),
            $"the pgvector Postgres test server {image}",
            timeout,
            clock,
            getEnv,
            cancellationToken);
    }

    /// <summary>Stops the shared servers, if they were started. Test frameworks call this when a run ends.</summary>
    public static async Task DisposeSharedAsync()
    {
        if (await Shared.DetachAsync().ConfigureAwait(false) is { } shared)
        {
            await shared.DisposeAsync().ConfigureAwait(false);
        }
        if (await Vector.DetachAsync().ConfigureAwait(false) is { } vector)
        {
            await vector.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static Task<AroniaPostgres> StartAsync()
    {
        var image = Environment.GetEnvironmentVariable(ImageEnvironmentVariable) ?? "docker.io/library/postgres:18";
        return StartWithTimeoutAsync(ServerEnvironmentVariable, image, null);
    }

    /// <summary>
    /// A server of its own with these Postgres settings (<c>max_locks_per_transaction</c>, say) over the shared server's, for
    /// the tests of what a setting decides. It is always a container, and whoever starts it disposes it.
    /// </summary>
    public static Task<AroniaPostgres> StartAsync(IReadOnlyDictionary<string, string> settings)
    {
        var image = Environment.GetEnvironmentVariable(ImageEnvironmentVariable) ?? "docker.io/library/postgres:18";
        return StartWithTimeoutAsync(null, image, settings);
    }

    private static Task<AroniaPostgres> StartWithTimeoutAsync(string? serverVariable, string image, IReadOnlyDictionary<string, string>? changed) =>
        TestServerStart.RunAsync(
            $"the Postgres test server {image}",
            TestServerStart.Timeout(),
            TimeProvider.System,
            cancellationToken => StartRawAsync(serverVariable, image, changed, cancellationToken));

    private static async Task<AroniaPostgres> StartRawAsync(string? serverVariable, string image, IReadOnlyDictionary<string, string>? changed, CancellationToken cancellationToken)
    {
        if (serverVariable is not null && Environment.GetEnvironmentVariable(serverVariable) is { Length: > 0 } server)
        {
            return new AroniaPostgres(server, null);
        }

        ContainerRuntime.Configure();
        string[] settings = ["-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off", "-c", "max_connections=300", .. (changed ?? new Dictionary<string, string>()).SelectMany(c => new[] { "-c", $"{c.Key}={c.Value}" })];
        if (ContainerRuntime.UseHostNetwork)
        {
            return await StartOnHostNetworkCoreAsync(image, settings, FreePort, cancellationToken).ConfigureAwait(false);
        }
        var container = new PostgreSqlBuilder(image)
            .WithCommand(settings)
            .WithCreateParameterModifier(ContainerRuntime.KeepLog)
            .Build();
        await ContainerRuntime.StartContainerAsync(container, cancellationToken).ConfigureAwait(false);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => container.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var builder = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = "postgres" };
        return new AroniaPostgres(builder.ConnectionString, container);
    }

    /// <summary>
    /// On the host's network Postgres listens on a free port of 127.0.0.1 itself. It binds the port only a second or more after
    /// <paramref name="freePort"/> found it, so another process can take it meanwhile: then it starts again on another one.
    /// Any other failure is thrown at once, with the server's log.
    /// </summary>
    internal static Task<AroniaPostgres> StartOnHostNetworkAsync(string image, IReadOnlyList<string> settings, Func<int> freePort) =>
        TestServerStart.RunAsync(
            $"the Postgres test server {image}",
            TestServerStart.Timeout(),
            TimeProvider.System,
            cancellationToken => StartOnHostNetworkCoreAsync(image, settings, freePort, cancellationToken));

    private static async Task<AroniaPostgres> StartOnHostNetworkCoreAsync(string image, IReadOnlyList<string> settings, Func<int> freePort, CancellationToken cancellationToken)
    {
        const int Attempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var port = freePort().ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Ready is pg_isready over TCP (the image's init phase listens on its Unix socket only), and the address in this
            // server's own postmaster.pid, written once it has the port: another server that took it answers pg_isready too. (The
            // images set PGDATA; one that doesn't is only asked pg_isready.)
            var container = new ContainerBuilder(image)
                .WithEnvironment("POSTGRES_PASSWORD", "postgres")
                .WithCommand([.. settings, "-c", "port=" + port, "-c", "listen_addresses=127.0.0.1"])
                .WithCreateParameterModifier(ContainerRuntime.KeepLog)
                .WithCreateParameterModifier(parameters => (parameters.HostConfig ??= new Docker.DotNet.Models.HostConfig()).NetworkMode = "host")
                .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("sh", "-c",
                    $"{{ [ -z \"$PGDATA\" ] || grep -qx 127.0.0.1 \"$PGDATA/postmaster.pid\"; }} && pg_isready -h 127.0.0.1 -p {port} -U postgres"))
                .Build();
            try
            {
                await ContainerRuntime.StartContainerAsync(container, cancellationToken).ConfigureAwait(false);
            }
            // "Address already in use", or "Address in use" on Alpine.
            catch (ContainerNotRunningException e) when (attempt < Attempts && e.Message.Contains("could not bind", StringComparison.Ordinal)
                && e.Message.Contains("in use", StringComparison.Ordinal))
            {
                await container.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => container.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return new AroniaPostgres($"Host=127.0.0.1;Port={port};Username=postgres;Password=postgres;Database=postgres", container);
        }
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// A fresh database for one test, cloned from a template that has the system schema migrated and the content
    /// model's schema plan applied. The template is built once per manifest hash.
    /// </summary>
    public async Task<TestDatabase> CreateDatabaseAsync(ContentModel model, Action<AroniaBuilder> configure, CancellationToken cancellationToken = default)
    {
        var template = await TestDatabase.GetOrCreateTemplateAsync(_templates, model.ManifestHash, () => CreateTemplateAsync(model, configure)).ConfigureAwait(false);
        var name = "aronia_test_" + Guid.NewGuid().ToString("N")[..16];
        await _cloneLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ExecuteAsync($"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\"", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _cloneLock.Release();
        }
        var connectionString = ConnectionStringFor(name);
        return new TestDatabase(name, connectionString, cms => cms.UsePostgres(connectionString), () => DropDatabaseAsync(name));
    }

    internal string ConnectionStringFor(string database) =>
        new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = database, Pooling = true }.ConnectionString;

    private async Task DropDatabaseAsync(string name)
    {
        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<string> CreateTemplateAsync(ContentModel model, Action<AroniaBuilder> configure)
    {
        var name = "aronia_template_" + model.ManifestHash.Replace("sha256:", "", StringComparison.Ordinal)[..16];
        await ExecuteAsync($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", CancellationToken.None).ConfigureAwait(false);
        await ExecuteAsync($"CREATE DATABASE \"{name}\"", CancellationToken.None).ConfigureAwait(false);

        // The template is prepared by the same startup code a host runs: migrations, then the schema plan.
        var connectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name, Pooling = false }.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddAroniaCore(cms =>
        {
            cms.UsePostgres(connectionString);
            configure(cms);
        });
        TestDatabase.PrepareTemplate(services);
        await using (var provider = services.BuildServiceProvider())
        {
            await provider.GetRequiredService<AroniaInitializer>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        // A template carries no event handler's cursor: each test host gives its own handlers theirs when it starts.
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = new NpgsqlCommand("DELETE FROM aronia.consumers WHERE name LIKE 'handler:%'", connection);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        return name;
    }

    // The port the server listens on inside its container: the fourth line of its postmaster.pid.
    private const string Client = "-h 127.0.0.1 -p \"$(sed -n 4p \"$PGDATA/postmaster.pid\")\" -U postgres";

    /// <summary>A database of this server as <c>pg_dump -Fc</c> writes it, made in its container.</summary>
    internal async Task<byte[]> DumpAsync(string database, CancellationToken cancellationToken = default)
    {
        await RunAsync($"pg_dump {Client} -Fc -f /tmp/aronia.dump {database}", cancellationToken).ConfigureAwait(false);
        return await _container!.ReadFileAsync("/tmp/aronia.dump", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores what <see cref="DumpAsync"/> made, on this server or another, into a database that has none of it.</summary>
    internal async Task RestoreAsync(string database, byte[] dump, CancellationToken cancellationToken = default)
    {
        await _container!.CopyAsync(dump, "/tmp/aronia.dump", ct: cancellationToken).ConfigureAwait(false);
        await RunAsync($"pg_restore {Client} --exit-on-error -d {database} /tmp/aronia.dump", cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(string command, CancellationToken cancellationToken)
    {
        if (_container is null)
        {
            throw new InvalidOperationException("Aronia: only a server in a container of its own can be dumped and restored.");
        }
        var result = await _container.ExecAsync(["sh", "-c", command], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"'{command}' failed ({result.ExitCode}): {result.Stderr}");
        }
    }

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>A database owned by one test. Disposing it drops it.</summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly Func<Task> _drop;

    internal TestDatabase(string name, string connectionString, Action<AroniaBuilder> use, Func<Task> drop) =>
        (Name, ConnectionString, Use, _drop) = (name, connectionString, use, drop);

    /// <summary>Makes and keeps a database template, keyed by model. A failed attempt is removed, and its caller gets the
    /// failure; whoever waited for another caller's attempt tries again with its own configuration.</summary>
    internal static async Task<string> GetOrCreateTemplateAsync(
        ConcurrentDictionary<string, TemplateEntry> templates, string key, Func<Task<string>> create)
    {
        while (true)
        {
            var mine = new TemplateEntry(create);
            var entry = templates.GetOrAdd(key, mine);
            try
            {
                return await entry.Template.Value.ConfigureAwait(false);
            }
            catch
            {
                templates.TryRemove(new KeyValuePair<string, TemplateEntry>(key, entry));
                if (ReferenceEquals(entry, mine))
                {
                    throw;
                }
            }
        }
    }

    internal sealed class TemplateEntry(Func<Task<string>> create)
    {
        public Lazy<Task<string>> Template { get; } = new(create);
    }

    /// <summary>Makes the databases of hosts that name no server, instead of the shared Postgres server (<see cref="AroniaSqlite"/>).</summary>
    internal static Func<ContentModel, Action<AroniaBuilder>, Task<TestDatabase>>? Replacement { get; set; }

    /// <summary>
    /// Gives a template's services what a host has and they lack: a configuration (empty), and in place of a blob store the host
    /// makes when it is first asked for (S3, Azure) one in a folder, since a template stores no files and the host's may be set up in its configuration only.
    /// It is development, as a test host is: elsewhere a module may ask for settings an empty configuration doesn't have.
    /// The test's logger providers are removed: the template runs the startup code once to migrate and apply the schema, and
    /// its logs belong to that preparation, not to the host the test starts and asserts on.
    /// </summary>
    internal static void PrepareTemplate(IServiceCollection services)
    {
        services.TryAddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<Aronia.AspNetCore.AroniaHostOptions>(o => o.EnvironmentKind = Aronia.AspNetCore.EnvironmentKind.Development);
        services.RemoveAll<ILoggerProvider>();
        // A store that was made already (a folder's) needs nothing.
        if (services.LastOrDefault(s => s.ServiceType == typeof(IBlobStore)) is { ImplementationInstance: null })
        {
            services.Replace(ServiceDescriptor.Singleton<IBlobStore>(new FileSystemBlobStore(Path.Combine(Path.GetTempPath(), "aronia-template-blobs"))));
        }
    }

    /// <summary>Makes a host use this database.</summary>
    internal Action<AroniaBuilder> Use { get; }

    public string Name { get; }

    public string ConnectionString { get; }

    public async ValueTask DisposeAsync() => await _drop().ConfigureAwait(false);
}

/// <summary>
/// Points Testcontainers at rootless Podman when no Docker host is configured (the Podman socket under
/// <c>$XDG_RUNTIME_DIR</c>). <see cref="AroniaPostgres"/> calls it; call it before starting other containers in tests.
/// </summary>
public static class ContainerRuntime
{
    /// <summary>
    /// Whether test servers run on the host's network: on Linux with rootless Podman's socket (what <see cref="Configure"/>
    /// picks), whose published ports stall results of about 8 to 32 KB for a delayed-ACK interval (40 ms).
    /// <c>ARONIA_TEST_HOST_NETWORK</c> set to 1 or 0 decides instead.
    /// </summary>
    public static bool UseHostNetwork
    {
        get
        {
            if (Environment.GetEnvironmentVariable("ARONIA_TEST_HOST_NETWORK") is { Length: > 0 } setting)
            {
                return setting is "1" or "true";
            }
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return OperatingSystem.IsLinux() && runtimeDir is not null
                && Environment.GetEnvironmentVariable("DOCKER_HOST") == "unix://" + Path.Combine(runtimeDir, "podman", "podman.sock");
        }
    }

    /// <summary>
    /// Keeps a container's log in a file of its own, for <c>WithCreateParameterModifier</c>. Podman's default is often journald, which
    /// drops lines when much is logged at once, and with them the reason a server didn't start or the line a wait strategy looks for.
    /// Docker always has <c>json-file</c>, whatever its default is, and Podman takes the name for its own <c>k8s-file</c>.
    /// </summary>
    internal static void KeepLog(Docker.DotNet.Models.CreateContainerParameters parameters) =>
        (parameters.HostConfig ??= new Docker.DotNet.Models.HostConfig()).LogConfig = new Docker.DotNet.Models.LogConfig { Type = "json-file" };

    /// <summary>
    /// Starts a container under the start time limit. A container that does not start within it fails with a message naming the
    /// container and the ways on (see <see cref="TestServerStart.TimeoutMessage"/>).
    /// </summary>
    public static Task StartAsync(IContainer container, CancellationToken cancellationToken = default) =>
        TestServerStart.RunAsync(
            $"the test container {container.Image.FullName}",
            TestServerStart.Timeout(),
            TimeProvider.System,
            token => StartContainerAsync(container, token),
            cancellationToken);

    /// <summary>
    /// Starts a container, starting again from the beginning if Testcontainers lost its reaper (Ryuk) as it started: the reaper
    /// is created and waited for by <c>Started</c> in its log before the first container is, and Podman's journald can drop that
    /// line, after which Ryuk exits by itself and the start fails as a missing container. The failed reaper wasn't kept, so
    /// a later attempt starts a new one. The caller's time limit covers every attempt.
    /// </summary>
    internal static Task StartContainerAsync(IContainer container, CancellationToken cancellationToken = default) =>
        StartContainerWithCleanupAsync(container.StartAsync, () => container.DisposeAsync().AsTask(), cancellationToken);

    internal static async Task StartContainerWithCleanupAsync(
        Func<CancellationToken, Task> start,
        Func<Task> dispose,
        CancellationToken cancellationToken = default)
    {
        using var canceled = cancellationToken.Register(static state => DisposeAbandoned((Func<Task>)state!), dispose);
        const int Attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await start(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Docker.DotNet.DockerContainerNotFoundException) when (attempt < Attempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Disposes a container whose start timed out or was cancelled, in the background so the timeout returns at once, ignoring
    /// cleanup failures.
    /// </summary>
    internal static void DisposeAbandoned(IContainer container) =>
        DisposeAbandoned(() => container.DisposeAsync().AsTask());

    internal static void DisposeAbandoned(Func<Task> dispose)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await dispose().ConfigureAwait(false);
            }
            catch
            {
                // Best effort: the start was abandoned, so a failed cleanup has nothing left to report to.
            }
        });
    }

    public static void Configure()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCKER_HOST")) || File.Exists("/var/run/docker.sock"))
        {
            return;
        }
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var socket = runtimeDir is null ? null : Path.Combine(runtimeDir, "podman", "podman.sock");
        if (socket is null || !File.Exists(socket))
        {
            return;
        }
        // Ryuk (the reaper) works with rootless Podman's socket, so containers are removed even if the test process dies.
        // If it misbehaves on a machine, set TESTCONTAINERS_RYUK_DISABLED=true; the shared server is still disposed
        // at process exit.
        Environment.SetEnvironmentVariable("DOCKER_HOST", "unix://" + socket);
    }
}
