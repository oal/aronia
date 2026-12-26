using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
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
    public async Task Reset_probe_reads_counts_and_tokens_bind_the_state_even_when_the_container_was_not_running()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, """
            CREATE SCHEMA aronia;
            CREATE TABLE aronia.entries (id uuid PRIMARY KEY);
            CREATE TABLE aronia.drafts (entry_id uuid);
            CREATE TABLE aronia.users (id text PRIMARY KEY);
            CREATE TABLE aronia.api_tokens (id uuid PRIMARY KEY);
            CREATE TABLE aronia.events (position bigint PRIMARY KEY);
            INSERT INTO aronia.entries (id) SELECT gen_random_uuid() FROM generate_series(1, 3);
            INSERT INTO aronia.drafts (entry_id) SELECT id FROM aronia.entries LIMIT 2;
            INSERT INTO aronia.users (id) VALUES ('a'), ('b');
            INSERT INTO aronia.api_tokens (id) SELECT gen_random_uuid() FROM generate_series(1, 4);
            INSERT INTO aronia.events (position) SELECT generate_series(1, 5);
            """);
        var absent = await DevReset.ProbeAsync(_runtime, _name + "-absent", null, TestContext.Current.CancellationToken);
        Assert.Null(absent.Counts);
        Assert.Contains($"there is no container {_name}-absent to count in", absent.Reason, StringComparison.Ordinal);
        Assert.Contains("volume", absent.Reason, StringComparison.Ordinal);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var facts = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
        Assert.Equal([3L, 2L, 2L, 4L], facts.Counts!);
        Assert.Null(facts.Reason);
        var token = DevReset.IssueToken(facts, now);
        DevReset.ValidateToken(token, facts, now);

        // A lock that keeps the counts query waiting ends at statement_timeout, so the probe says it couldn't read the counts.
        await using (var blocker = new NpgsqlConnection($"Host=127.0.0.1;Port={port};Username=postgres;Password=postgres;Database=aronia;Pooling=false"))
        {
            await blocker.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await using (var lockCommand = new NpgsqlCommand("LOCK TABLE aronia.entries IN ACCESS EXCLUSIVE MODE", blocker, transaction))
            {
                await lockCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var clock = Stopwatch.StartNew();
            var blocked = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
            Assert.Null(blocked.Counts);
            Assert.Contains("couldn't be read", blocked.Reason, StringComparison.Ordinal);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"The locked count query waited {clock.Elapsed}.");
        }

        // Content written after the dry run changes the state.
        await ExecuteAsync(port, "INSERT INTO aronia.entries (id) VALUES (gen_random_uuid())");
        var changed = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
        Assert.Equal("approvalStale", Assert.Throws<CliProblemException>(() => DevReset.ValidateToken(token, changed, now)).Problem.Reason);

        // A container that isn't running is not started just to count; its identity and start time bind the token, and starting it (as a reset does) changes that state.
        await RunAsync("stop", _name);
        var stopped = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
        Assert.Null(stopped.Counts);
        Assert.Contains("isn't running", stopped.Reason, StringComparison.Ordinal);
        Assert.Contains("all content, local users, passkeys and API tokens (no counts:", DevReset.Note(stopped), StringComparison.Ordinal);
        var stoppedToken = DevReset.IssueToken(stopped, now);
        DevReset.ValidateToken(stoppedToken, stopped, now);
        await EnsureAsync(port, "1");
        var restarted = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
        Assert.Equal("approvalStale", Assert.Throws<CliProblemException>(() => DevReset.ValidateToken(stoppedToken, restarted, now)).Problem.Reason);

        // After the reset the database identity and counts change, so the token cannot be used again.
        await DevCommand.ResetPostgresAsync(_context, _runtime, _name, port, TestContext.Current.CancellationToken);
        await ExecuteAsync(port, """
            CREATE SCHEMA aronia;
            CREATE TABLE aronia.entries (id uuid PRIMARY KEY);
            CREATE TABLE aronia.drafts (entry_id uuid);
            CREATE TABLE aronia.users (id text PRIMARY KEY);
            CREATE TABLE aronia.api_tokens (id uuid PRIMARY KEY);
            CREATE TABLE aronia.events (position bigint PRIMARY KEY);
            """);
        var reset = await DevReset.ProbeAsync(_runtime, _name, null, TestContext.Current.CancellationToken);
        Assert.Equal([0L, 0L, 0L, 0L], reset.Counts!);
        Assert.Equal("approvalStale", Assert.Throws<CliProblemException>(() => DevReset.ValidateToken(DevReset.IssueToken(facts, now), reset, now)).Problem.Reason);
    }

    [Fact]
    public async Task Reset_in_a_pipe_on_a_not_running_postgres_container_stops_without_starting_it()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await RunAsync("stop", _name);
        var parent = Directory.CreateTempSubdirectory("aronia-dev-project-").FullName;
        var project = Directory.CreateDirectory(Path.Combine(parent, _name["aronia-dev-".Length..])).FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(project, Aronia.Cli.Config.ProjectConfig.FileName), $$"""
                { "environments": { "local": { "url": "http://localhost:{{FreePort()}}" } }, "dev": { "host": "Site.Cms" } }
                """);
            Directory.CreateDirectory(Path.Combine(project, "Site.Cms"));
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var context = new CliContext
            {
                Out = stdout,
                Error = stderr,
                IsTerminal = false,
                WorkingDirectory = project,
                ProcessPath = "/usr/local/bin/aronia",
                GetEnvironmentVariable = name => name switch
                {
                    "ARONIA_CONTAINER_CLI" => _runtime,
                    "ARONIA_CONFIG_DIR" => configDir,
                    "ARONIA_DEV_LOCK_DIR" => Path.Combine(configDir, "dev-locks"),
                    "ARONIA_AGENT" => "0",
                    _ => null,
                },
            };
            var exit = await AroniaCli.RunAsync(["dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString()], context, TestContext.Current.CancellationToken);

            Assert.Equal(6, exit);
            var problem = JsonNode.Parse(stdout.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!.AsObject();
            Assert.Equal(("needs_confirmation", "confirmTokenRequired"), ((string?)problem["code"], (string?)problem["reason"]));
            Assert.False((bool?)problem["details"]!["dryRun"]!["counted"]);
            Assert.Contains("isn't running", (string?)problem["details"]!["dryRun"]!["countsUnavailable"], StringComparison.Ordinal);
            Assert.Contains("no counts:", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains("all content, local users, passkeys and API tokens", stderr.ToString(), StringComparison.Ordinal);
            Assert.Equal("false", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_second_dev_is_refused_while_the_project_lock_is_held_and_leaves_postgres_and_the_database_alone()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, "CREATE TABLE kept (id int); INSERT INTO kept VALUES (1)");
        var parent = Directory.CreateTempSubdirectory("aronia-dev-project-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var project = MakeProject(parent, FreePort());
            using (DevProjectLock.Acquire(project, Path.Combine(configDir, "dev-locks"), null))
            {
                foreach (var args in new[]
                {
                    new[] { "dev", "--no-web", "--no-seed", "--pg-port", port.ToString() },
                    ["dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString()],
                    ["dev", "--reset", "--dry-run", "--no-web", "--pg-port", port.ToString()],
                })
                {
                    using var runOut = new StringWriter();
                    using var runErr = new StringWriter();
                    var exit = await AroniaCli.RunAsync(args, DevContext(project, configDir, runOut, runErr), TestContext.Current.CancellationToken);
                    Assert.Equal(5, exit);
                    var problem = JsonNode.Parse(runOut.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!.AsObject();
                    Assert.Equal(("conflict", "devAlreadyRunning"), ((string?)problem["code"], (string?)problem["reason"]));
                    Assert.Contains("already running for this project", (string?)problem["message"], StringComparison.Ordinal);
                    Assert.Equal(1L, await KeptAsync(port));
                    Assert.Equal("true", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
                }
            }
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_host_port_in_use_with_or_without_reset_leaves_postgres_and_the_database_alone()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, "CREATE TABLE kept (id int); INSERT INTO kept VALUES (1)");
        var parent = Directory.CreateTempSubdirectory("aronia-dev-project-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var hostPort = FreePort();
            var project = MakeProject(parent, hostPort);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var first = await AroniaCli.RunAsync(["dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString()],
                DevContext(project, configDir, stdout, stderr), TestContext.Current.CancellationToken);
            Assert.Equal(6, first);
            var token = (string?)JsonNode.Parse(stdout.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!["details"]!["confirmToken"];
            Assert.NotNull(token);
            Assert.Equal(1L, await KeptAsync(port));
            Assert.Equal("true", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());

            await using var server = new FakeHttpServer(hostPort);
            foreach (var args in new[]
            {
                new[] { "dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString(), "--confirm", token! },
                ["dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString()],
                ["dev", "--no-web", "--no-seed", "--pg-port", port.ToString()],
            })
            {
                using var runOut = new StringWriter();
                using var runErr = new StringWriter();
                var exit = await AroniaCli.RunAsync(args, DevContext(project, configDir, runOut, runErr), TestContext.Current.CancellationToken);
                Assert.Equal(1, exit);
                var problem = JsonNode.Parse(runOut.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!.AsObject();
                Assert.Equal(("usage", "portInUse"), ((string?)problem["code"], (string?)problem["reason"]));
                Assert.Contains($"Port {hostPort} is already in use", (string?)problem["message"], StringComparison.Ordinal);
                Assert.DoesNotContain("Host: ready", runErr.ToString(), StringComparison.Ordinal);
                Assert.Equal(1L, await KeptAsync(port));
                Assert.Equal("true", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
            }
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_host_port_taken_after_postgres_starts_is_refused_before_the_reset_and_keeps_the_data()
    {
        var port = FreePort();
        var hostPort = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, "CREATE TABLE kept (id int); INSERT INTO kept VALUES (1)");
        var parent = Directory.CreateTempSubdirectory("aronia-dev-project-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        var runtimeDir = Directory.CreateTempSubdirectory("aronia-dev-runtime-").FullName;
        TcpListener? listener = null;
        Task? gate = null;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var project = MakeProject(parent, hostPort);
            using var firstOut = new StringWriter();
            using var firstErr = new StringWriter();
            var first = await AroniaCli.RunAsync(["dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString()],
                DevContext(project, configDir, firstOut, firstErr), ct);
            Assert.Equal(6, first);
            var token = (string?)JsonNode.Parse(firstOut.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!["details"]!["confirmToken"];
            Assert.NotNull(token);

            var started = Path.Combine(runtimeDir, "started");
            var confirmed = Path.Combine(runtimeDir, "confirmed");
            var wrapper = WriteWrapper(runtimeDir, _runtime,
                $"for arg in \"$@\"; do case \"$arg\" in *\"SELECT 'listening'\"*) if [ ! -f {Quote(started)} ]; then : > {Quote(started)}; while [ ! -f {Quote(confirmed)} ]; do sleep 0.01; done; fi;; esac; done");
            gate = Task.Run(async () =>
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (!File.Exists(started))
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        throw new TimeoutException("The container runtime never reached the readiness query.");
                    }
                    await Task.Delay(10, ct);
                }
                listener = new TcpListener(IPAddress.Loopback, hostPort);
                listener.Start();
                await File.WriteAllTextAsync(confirmed, "1", ct);
            }, ct);

            using var runOut = new StringWriter();
            using var runErr = new StringWriter();
            var exit = await AroniaCli.RunAsync(
                ["dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString(), "--confirm", token!],
                DevContext(project, configDir, runOut, runErr, wrapper), ct);
            await gate;
            Assert.Equal(1, exit);
            var problem = JsonNode.Parse(runOut.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!.AsObject();
            Assert.Equal(("usage", "portInUse"), ((string?)problem["code"], (string?)problem["reason"]));
            Assert.Contains($"Port {hostPort} is already in use", (string?)problem["message"], StringComparison.Ordinal);
            // The run took over the container, so it stopped it; the reset never happened and the data is still there.
            Assert.Equal("false", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
            await EnsureAsync(port, "1");
            Assert.Equal(1L, await KeptAsync(port));
        }
        finally
        {
            listener?.Stop();
            if (gate is not null)
            {
                try
                {
                    await gate;
                }
                catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
                {
                }
            }
            Directory.Delete(parent, recursive: true);
            Directory.Delete(configDir, recursive: true);
            Directory.Delete(runtimeDir, recursive: true);
        }
    }

    [Fact]
    public async Task Cancelling_while_postgres_starts_stops_the_container_it_started()
    {
        var port = FreePort();
        var hostPort = FreePort();
        var parent = Directory.CreateTempSubdirectory("aronia-dev-project-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        var runtimeDir = Directory.CreateTempSubdirectory("aronia-dev-runtime-").FullName;
        int? sleeperPid = null;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var project = MakeProject(parent, hostPort);
            var started = Path.Combine(runtimeDir, "started");
            var wrapper = WriteWrapper(runtimeDir, _runtime,
                $"if [ ! -f {Quote(started)} ]; then for arg in \"$@\"; do case \"$arg\" in *\"SELECT 'listening'\"*) echo $$ > {Quote(started)}; exec sleep 30;; esac; done; fi");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var dev = AroniaCli.RunAsync(["dev", "--no-web", "--no-seed", "--pg-port", port.ToString()],
                DevContext(project, configDir, stdout, stderr, wrapper), cts.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!File.Exists(started))
            {
                if (dev.IsCompleted)
                {
                    Assert.Fail($"aronia dev ended before Postgres was starting:\n{stderr}\n{stdout}");
                }
                if (DateTime.UtcNow > deadline)
                {
                    Assert.Fail($"aronia dev never reached the Postgres readiness wait:\n{stderr}\n{stdout}");
                }
                await Task.Delay(10, ct);
            }
            sleeperPid = int.Parse((await File.ReadAllTextAsync(started, ct)).Trim());
            await cts.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
            Assert.Equal("false", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
        }
        finally
        {
            if (sleeperPid is { } pid)
            {
                try
                {
                    using var sleeper = Process.GetProcessById(pid);
                    sleeper.Kill(entireProcessTree: true);
                    await sleeper.WaitForExitAsync(CancellationToken.None);
                }
                catch (ArgumentException)
                {
                }
            }
            Directory.Delete(parent, recursive: true);
            Directory.Delete(configDir, recursive: true);
            Directory.Delete(runtimeDir, recursive: true);
        }
    }

    [Fact]
    public async Task An_already_running_container_is_taken_over_and_stopped_at_the_end()
    {
        var port = FreePort();
        var hostPort = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, "CREATE TABLE kept (id int); INSERT INTO kept VALUES (1)");
        var parent = Directory.CreateTempSubdirectory("aronia-dev-project-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var project = MakeProject(parent, hostPort);
            WriteFakeHost(project);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var output = TextWriter.Synchronized(stdout);
            var error = TextWriter.Synchronized(stderr);
            string Log()
            {
                lock (error)
                {
                    return stdout + "\n" + stderr;
                }
            }
            var dev = AroniaCli.RunAsync(["dev", "--no-web", "--no-seed", "--pg-port", port.ToString()],
                DevContext(project, configDir, output, error), cts.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
            while (!dev.IsCompleted && !Log().Contains("Running. Press Ctrl+C", StringComparison.Ordinal))
            {
                if (DateTime.UtcNow > deadline)
                {
                    Assert.Fail($"Timed out waiting for aronia dev to be ready:\n{Log()}");
                }
                await Task.Delay(100, ct);
            }
            Assert.Contains("Running. Press Ctrl+C", Log(), StringComparison.Ordinal);
            Assert.Contains("Host: ready", Log(), StringComparison.Ordinal);
            await cts.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
            Assert.Equal("false", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
            await EnsureAsync(port, "1");
            Assert.Equal(1L, await KeptAsync(port));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Two_projects_with_the_same_folder_name_dont_share_a_container()
    {
        var port = FreePort();
        await EnsureAsync(port, "1");
        await ExecuteAsync(port, "CREATE TABLE kept (id int); INSERT INTO kept VALUES (1)");
        var parentA = Directory.CreateTempSubdirectory("aronia-dev-a-").FullName;
        var parentB = Directory.CreateTempSubdirectory("aronia-dev-b-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var first = MakeProject(parentA, FreePort());
            var second = MakeProject(parentB, FreePort());
            Assert.Equal(Path.GetFileName(first), Path.GetFileName(second));
            var lockDirectory = Path.Combine(configDir, "dev-locks");
            using (DevProjectLock.Acquire(first, lockDirectory, null))
            using (DevProjectLock.AcquireContainer(_name, lockDirectory, null))
            {
                foreach (var args in new[]
                {
                    new[] { "dev", "--reset", "--no-web", "--no-seed", "--pg-port", port.ToString() },
                    ["dev", "--no-web", "--no-seed", "--pg-port", port.ToString()],
                    ["dev", "--reset", "--dry-run", "--no-web", "--pg-port", port.ToString()],
                })
                {
                    using var runOut = new StringWriter();
                    using var runErr = new StringWriter();
                    var exit = await AroniaCli.RunAsync(args, DevContext(second, configDir, runOut, runErr), ct);
                    Assert.Equal(5, exit);
                    var problem = JsonNode.Parse(runOut.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!.AsObject();
                    Assert.Equal(("conflict", "devAlreadyRunning"), ((string?)problem["code"], (string?)problem["reason"]));
                    Assert.Contains(_name, (string?)problem["message"], StringComparison.Ordinal);
                    Assert.Contains("Stop it first", (string?)problem["message"], StringComparison.Ordinal);
                    Assert.Contains("no setting for the container's name", (string?)problem["hint"], StringComparison.Ordinal);
                    Assert.Contains("rename this project's folder", (string?)problem["hint"], StringComparison.Ordinal);
                    Assert.Equal(1L, await KeptAsync(port));
                    Assert.Equal("true", (await RunAsync("container", "inspect", "-f", "{{.State.Running}}", _name)).Out.Trim());
                }
            }
        }
        finally
        {
            Directory.Delete(parentA, recursive: true);
            Directory.Delete(parentB, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    private static string WriteWrapper(string folder, string runtime, string body)
    {
        var path = Path.Combine(folder, "runtime.sh");
        File.WriteAllText(path, $"#!/bin/sh\n{body}\nexec {Quote(runtime)} \"$@\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static void WriteFakeHost(string project)
    {
        File.WriteAllText(Path.Combine(project, "aronia.json"), $$"""
            { "environments": { "local": { "url": "http://127.0.0.1:{{FreePort()}}" } }, "model": "Model", "dev": { "host": "Site.Cms" } }
            """);
        var model = Directory.CreateDirectory(Path.Combine(project, "Model")).FullName;
        File.WriteAllText(Path.Combine(model, "aronia.schema.json"), """
            { "formatVersion": 1, "hash": "sha256:test", "sites": [{ "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }], "types": [] }
            """);
        File.Copy(Repo.PathOf("global.json"), Path.Combine(project, "global.json"));
        File.WriteAllText(Path.Combine(project, "Site.Cms", "Site.Cms.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(project, "Site.Cms", "Program.cs"), """
            using System.Net;
            using System.Text;
            var listener = new HttpListener();
            listener.Prefixes.Add(args[1] + "/");
            listener.Start();
            var devRun = Environment.GetEnvironmentVariable("ARONIA_DEV_RUN");
            while (true)
            {
                var context = await listener.GetContextAsync();
                if (context.Request.Url!.AbsolutePath == "/health/ready")
                {
                    context.Response.StatusCode = 200;
                    if (devRun is not null)
                    {
                        context.Response.Headers["Aronia-Dev-Run"] = devRun;
                    }
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("Healthy"));
                }
                else
                {
                    context.Response.StatusCode = 404;
                }
                context.Response.Close();
            }
            """);
    }

    private string MakeProject(string parent, int hostPort)
    {
        var project = Directory.CreateDirectory(Path.Combine(parent, _name["aronia-dev-".Length..])).FullName;
        File.WriteAllText(Path.Combine(project, Aronia.Cli.Config.ProjectConfig.FileName), $$"""
            { "environments": { "local": { "url": "http://127.0.0.1:{{hostPort}}" } }, "dev": { "host": "Site.Cms" } }
            """);
        Directory.CreateDirectory(Path.Combine(project, "Site.Cms"));
        return project;
    }

    private CliContext DevContext(string project, string configDir, TextWriter stdout, TextWriter stderr, string? runtime = null) => new()
    {
        Out = stdout,
        Error = stderr,
        IsTerminal = false,
        IsInteractive = false,
        In = new StringReader(""),
        WorkingDirectory = project,
        ProcessPath = "/usr/local/bin/aronia",
        GetEnvironmentVariable = name => name switch
        {
            "ARONIA_CONTAINER_CLI" => runtime ?? _runtime,
            "ARONIA_CONFIG_DIR" => configDir,
            "ARONIA_DEV_LOCK_DIR" => Path.Combine(configDir, "dev-locks"),
            "ARONIA_AGENT" => "0",
            "ARONIA_DEV_HOST_NETWORK" => "1",
            _ => null,
        },
    };

    private static async Task<long> KeptAsync(int port)
    {
        await using var connection = new NpgsqlConnection($"Host=127.0.0.1;Port={port};Username=postgres;Password=postgres;Database=aronia;Pooling=false");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM kept", connection);
        return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private sealed class FakeHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public FakeHttpServer(int port)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var buffer = new byte[4096];
                            _ = await stream.ReadAsync(buffer, _stop.Token);
                            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                            await stream.WriteAsync(response, _stop.Token);
                        }
                        catch (Exception exception) when (exception is IOException or OperationCanceledException or SocketException)
                        {
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }
            _stop.Dispose();
        }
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

    /// <summary>
    /// A port below the ephemeral range other tests' outgoing sockets and Testcontainers draw from, so another test doesn't take it
    /// between this check and Postgres binding it.
    /// </summary>
    private static int FreePort()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var port = Random.Shared.Next(20_000, 30_000);
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
            }
        }
        throw new InvalidOperationException("No free port between 20000 and 29999 for a dev Postgres.");
    }
}
