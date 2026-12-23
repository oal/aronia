using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Hosting;
using Aronia.Media;
using Aronia.Json;
using Aronia.Media.NetVips;
using Aronia.Operations;
using Aronia.Plans;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the crash and failure injection run (scripts/stress/crash.sh): what the host answers while Postgres is out
/// of reach, and how it recovers; a blob store that takes no files; a run whose worker died; uploads staged by a host that died.
/// </summary>
public sealed class CrashFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task While_the_database_is_out_of_reach_both_APIs_answer_typed_503s_and_recover_without_a_restart()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Cuts the connection to a server (SQLite's twin: FileTests.A_full_disk_is_a_typed_problem_and_the_site_goes_on_when_there_is_room).");
        await using var proxy = new TcpProxy();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => proxy.Route(cms.AddSite<MainSite>().AddSite<DocsSite>()));
        var entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        (await host.Query.GetJson($"entries/{entry}?site=main")).Expect(HttpStatusCode.OK);

        // Postgres goes away: open connections break, new ones are refused.
        proxy.Cut();
        foreach (var reply in new[]
                 {
                     await host.Query.GetJson($"entries/{entry}?site=main"),
                     await host.Query.GetJson($"entries/{entry}?site=main"),
                     await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "While down" } }),
                     await host.Authoring.GetJson($"entries/{entry}"),
                 })
        {
            var problem = reply.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "databaseUnavailable");
            Assert.NotNull((string?)problem["hint"]);
            Assert.Equal("1", reply.Header("Retry-After"));
        }
        using (var ready = await host.Query.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        }

        // It comes back: the same requests work again, with no restart.
        proxy.Resume();
        Reply? back = null;
        for (var i = 0; i < 50 && back?.Status != HttpStatusCode.OK; i++)
        {
            back = await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Back" } });
            if (back.Status != HttpStatusCode.OK)
            {
                // A connection that broke while it sat in the pool fails once more, as the same typed problem.
                back.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "databaseUnavailable");
                await Task.Delay(100, Ct);
            }
        }
        back!.Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"entries/{entry}?site=main")).Expect(HttpStatusCode.OK);
        using (var ready = await host.Query.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }
    }

    [Fact]
    public async Task Only_the_database_being_out_of_reach_counts_as_unavailable()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Npgsql's errors (SQLite's: FileTests.Only_a_file_that_cant_be_used_counts_as_unavailable).");
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        Assert.True(storage.IsUnavailable(new NpgsqlException("Failed to connect to 127.0.0.1:5432", new SocketException((int)SocketError.ConnectionRefused))));
        Assert.True(storage.IsUnavailable(new NpgsqlException("Exception while reading from stream", new IOException("Connection reset"))));
        Assert.True(storage.IsUnavailable(new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown)));
        Assert.True(storage.IsUnavailable(new ObjectDisposedException("NpgsqlTransaction",
            new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown))));
        Assert.True(storage.IsUnavailable(new PostgresException("the database system is starting up", "FATAL", "FATAL", PostgresErrorCodes.CannotConnectNow)));
        Assert.False(storage.IsUnavailable(new PostgresException("duplicate key value", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)));
        Assert.False(storage.IsUnavailable(new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected)));
        Assert.False(storage.IsUnavailable(new InvalidOperationException("A bug")));
    }

    [Fact]
    public async Task A_blob_store_that_takes_no_files_refuses_uploads_as_unavailable_and_still_serves_what_it_has()
    {
        var store = new ReadOnlyBlobStore(new FileSystemBlobStore(Directory.CreateTempSubdirectory("aronia-blobs-").FullName));
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().UseNetVips();
            cms.Services.AddSingleton<IBlobStore>(store);
        });
        var jpeg = MediaTests.Jpeg(320, 200);
        var sha = (string)(await MediaTests.UploadAsync(host, jpeg, "lake.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        });
        var url = (string)(await host.Query.GetJson($"entries/{asset}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!["url"]!;

        // The store stops taking files (a folder made read-only, a bucket out of reach).
        store.ReadOnly = true;
        var other = MediaTests.Jpeg(160, 100);
        var refused = await MediaTests.UploadAsync(host, other, "other.jpg");
        refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "blobStoreUnavailable");
        Assert.DoesNotContain("/", (string?)refused.Json["detail"]);
        var otherSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(other));
        (await host.Authoring.GetJson($"uploads/{otherSha}")).Problem(HttpStatusCode.NotFound, "not_found", "blob");

        // What it has is still served, and a new render is served without being kept.
        using (var original = await host.Query.GetAsync(new Uri(url, UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.Equal(jpeg, await original.Content.ReadAsByteArrayAsync(Ct));
        }
        using (var render = await host.Query.GetAsync(new Uri(url + "&w=64&fmt=webp", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, render.StatusCode);
            Assert.Equal("image/webp", render.Content.Headers.ContentType?.MediaType);
        }
        Assert.Equal(0L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache"));

        // It takes files again: the same upload works.
        store.ReadOnly = false;
        Assert.True((bool)(await MediaTests.UploadAsync(host, other, "other.jpg")).Expect(HttpStatusCode.Created).Json["created"]!);
    }

    /// <summary>
    /// A client tells an upload the host refused from one it couldn't take (<c>aronia apply --skip-refused-files</c> leaves
    /// the first out of the plan): a staging folder that can't be written, or a body that stops on the way, is never <c>badUpload</c>.
    /// </summary>
    [Fact]
    public async Task An_upload_the_host_cant_stage_or_read_to_its_end_is_not_a_refusal_of_the_file()
    {
        var file = Path.GetTempFileName();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
            cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(Directory.CreateTempSubdirectory("aronia-blobs-").FullName),
            configuration: new Dictionary<string, string?> { ["Aronia:Media:StagingDirectory"] = Path.Combine(file, "staging") }, listen: true);
        var unstaged = await MediaTests.UploadAsync(host, MediaTests.Jpeg(320, 200), "lake.jpg");
        unstaged.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "blobStoreUnavailable");
        Assert.DoesNotContain(file, (string?)unstaged.Json["detail"]);
        File.Delete(file);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host.Address!.Host, host.Address.Port, Ct);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"POST /api/authoring/v1/uploads HTTP/1.1\r\nHost: {host.Address.Authority}\r\nAuthorization: Bearer {AroniaTestHost.DevelopmentToken}\r\n" +
            "Content-Type: multipart/form-data; boundary=b\r\nContent-Length: 100000\r\nConnection: close\r\n\r\n" +
            "--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n\r\nThe start of a file"), Ct);
        // The rest never comes: Kestrel gives up on the body after its grace period (five seconds).
        using var reader = new StreamReader(stream);
        var response = await reader.ReadToEndAsync(Ct);
        var body = JsonNode.Parse(response[response.IndexOf('{', StringComparison.Ordinal)..(response.LastIndexOf('}') + 1)])!;
        Assert.Equal("usage", (string?)body["code"]);
        Assert.Equal("badInput", (string?)body["reason"]);
    }

    private static readonly Dictionary<string, string?> SmallRuns = new() { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" };

    private static JsonObject AuthorsPlan(int count) => new()
    {
        ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(new PlanDocument
        {
            Namespace = Guid.Parse("3f0b5c8e-6a2d-4c1e-9b7a-1d2e3f4a5b6c"),
            Changeset = new PlanChangeset { Title = "Authors" },
            Steps = [.. Enumerable.Range(0, count).Select(i => new PlanStep { Create = "author", Key = $"a{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
            Publish = true,
        }, AroniaJson.Context.PlanDocument),
    };

    private static async Task<RunRow> RunAsync(AroniaTestHost host, Guid id)
    {
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        return (await session.Operations.GetRunAsync(id, Ct))!;
    }

    private static async Task<RunRow?> ClaimAsync(AroniaTestHost host)
    {
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        var claimed = await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, Ct);
        await session.CommitAsync(Ct);
        return claimed;
    }

    [Fact]
    public async Task A_run_whose_worker_died_is_taken_over_within_half_a_minute_and_finishes_once()
    {
        await using var host = await Hosts.StartAsync(SmallRuns);
        var accepted = (await host.Authoring.PostJson("plans/apply", AuthorsPlan(5))).Expect(HttpStatusCode.Accepted);
        var runId = Guid.Parse((string)accepted.Json["run"]!["id"]!);

        // A worker claims the run and dies (kill -9) before its first checkpoint.
        var dead = (await ClaimAsync(host))!;
        Assert.Equal(runId, dead.Id);
        var processor = host.Services.GetRequiredService<RunProcessor>();
        Assert.Equal(0, await processor.RunPendingAsync(Ct));

        // Half a minute later the next worker takes it over and finishes it.
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await processor.RunPendingAsync(Ct));
        var run = await RunAsync(host, runId);
        Assert.Equal(RunStates.Succeeded, run.State);
        Assert.Equal(dead.Attempts + 1, run.Attempts);
        Assert.Equal(5, (int)run.Progress["done"]!);
        Assert.Equal(5, (int?)run.Progress["created"]);
        Assert.True((bool)run.Result!["published"]!);
    }

    [Fact]
    public async Task A_worker_keeps_its_run_with_a_heartbeat_while_a_step_outlasts_the_lease()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A step that waits for another writer holds no run here: the heartbeat and the one who would take the run are writers too, and wait as well.");
        await using var host = await Hosts.StartAsync(SmallRuns);
        var accepted = (await host.Authoring.PostJson("plans/apply", AuthorsPlan(5))).Expect(HttpStatusCode.Accepted);
        var runId = Guid.Parse((string)accepted.Json["run"]!["id"]!);
        var processor = host.Services.GetRequiredService<RunProcessor>();

        // The publish lock is held elsewhere, so the run's final publish waits well past one lease.
        var storage = host.Services.GetRequiredService<IStorage>();
        var blocker = await storage.BeginAsync(Ct);
        await blocker.Content.AcquirePublishLockAsync(Ct);
        var working = processor.RunPendingAsync(Ct);
        for (var i = 0; i < 200 && (int)(await RunAsync(host, runId)).Checkpoint["next"]! < 5; i++)
        {
            await Task.Delay(50, Ct);
        }
        Assert.Equal(5, (int)(await RunAsync(host, runId)).Checkpoint["next"]!);

        for (var beat = 0; beat < 6; beat++)
        {
            host.Clock.Advance(RunProcessor.Lease / 3);
            var expected = host.Clock.GetUtcNow() + RunProcessor.Lease;
            for (var i = 0; i < 200 && (await RunAsync(host, runId)).LeaseUntil != expected; i++)
            {
                await Task.Delay(25, Ct);
            }
            Assert.Equal(expected, (await RunAsync(host, runId)).LeaseUntil);
        }
        // Two leases have gone by since the last checkpoint; no other worker may take the run.
        Assert.Null(await ClaimAsync(host));
        Assert.False(working.IsCompleted);

        await blocker.DisposeAsync();
        Assert.Equal(1, await working);
        var run = await RunAsync(host, runId);
        Assert.Equal(RunStates.Succeeded, run.State);
        Assert.Equal(1, run.Attempts);
        Assert.Null(run.LeaseUntil);
    }

    [Fact]
    public async Task A_run_the_database_broke_off_stays_running_and_the_next_worker_finishes_it()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A server that ends one connection (SQLite's twin: PlatformTests.What_a_killed_process_had_claimed_comes_back_when_its_lease_runs_out).");
        await using var host = await Hosts.StartAsync(SmallRuns);
        var accepted = (await host.Authoring.PostJson("plans/apply", AuthorsPlan(5))).Expect(HttpStatusCode.Accepted);
        var runId = Guid.Parse((string)accepted.Json["run"]!["id"]!);
        var processor = host.Services.GetRequiredService<RunProcessor>();

        // The run's final publish waits on the publish lock, held elsewhere.
        var storage = host.Services.GetRequiredService<IStorage>();
        var blocker = await storage.BeginAsync(Ct);
        await blocker.Content.AcquirePublishLockAsync(Ct);
        var working = processor.RunPendingAsync(Ct);
        for (var i = 0; i < 200 && (int)(await RunAsync(host, runId)).Checkpoint["next"]! < 5; i++)
        {
            await Task.Delay(50, Ct);
        }

        // The server ends the worker's connection (as a restart does) while the database itself stays up.
        await using (var admin = new NpgsqlConnection(host.ConnectionString))
        {
            await admin.OpenAsync(Ct);
            await using var kill = new NpgsqlCommand(
                "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND pid <> pg_backend_pid()",
                admin);
            for (var i = 0; i < 200 && (long)(await kill.ExecuteScalarAsync(Ct))! == 0; i++)
            {
                await Task.Delay(25, Ct);
            }
        }
        Assert.Equal(1, await working);
        var interrupted = await RunAsync(host, runId);
        Assert.Equal(RunStates.Running, interrupted.State);
        Assert.Null(interrupted.Problem);

        // Once its lease runs out, the next worker takes it over from its checkpoint and finishes it.
        await blocker.DisposeAsync();
        host.Clock.Advance(RunProcessor.Lease + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await processor.RunPendingAsync(Ct));
        var run = await RunAsync(host, runId);
        Assert.Equal(RunStates.Succeeded, run.State);
        Assert.Equal(5, (int?)run.Progress["created"]);
        Assert.True((bool)run.Result!["published"]!);
    }

    [Fact]
    public async Task Uploads_a_crashed_host_left_staged_are_swept_at_the_next_start()
    {
        var staging = Directory.CreateTempSubdirectory("aronia-staging-").FullName;
        try
        {
            var now = DateTime.UtcNow;
            string Staged(string name, TimeSpan age)
            {
                var path = Path.Combine(staging, name);
                File.WriteAllBytes(path, new byte[1024]);
                File.SetLastWriteTimeUtc(path, now - age);
                return path;
            }
            // Left behind by a host killed mid-upload (kill -9 skips the cleanup), one being written right now by another
            // host sharing the folder, and a file that isn't a staged upload.
            var orphan = Staged("0f1e2d3c4b5a69788796a5b4c3d2e1f0.upload", TimeSpan.FromHours(3));
            var orphanClean = Staged("1f1e2d3c4b5a69788796a5b4c3d2e1f0.upload.clean", TimeSpan.FromHours(2));
            var orphanSource = Staged("3f1e2d3c4b5a69788796a5b4c3d2e1f0.source", TimeSpan.FromHours(2));
            var orphanFetch = Staged("4f1e2d3c4b5a69788796a5b4c3d2e1f0.fallthrough", TimeSpan.FromHours(2));
            var current = Staged("2f1e2d3c4b5a69788796a5b4c3d2e1f0.upload", TimeSpan.FromMinutes(5));
            var other = Staged("notes.txt", TimeSpan.FromDays(3));

            await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
                cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(Directory.CreateTempSubdirectory("aronia-blobs-").FullName).UseNetVips(),
                configuration: new Dictionary<string, string?> { ["Aronia:Media:StagingDirectory"] = staging });
            Assert.False(File.Exists(orphan));
            Assert.False(File.Exists(orphanClean));
            Assert.False(File.Exists(orphanSource));
            Assert.False(File.Exists(orphanFetch));
            Assert.True(File.Exists(current));
            Assert.True(File.Exists(other));

            // The host stages into the same folder as before.
            (await MediaTests.UploadAsync(host, MediaTests.Jpeg(64, 64), "small.jpg")).Expect(HttpStatusCode.Created);
            Assert.Equal([Path.GetFileName(current), "notes.txt"], Directory.GetFiles(staging).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }
}

/// <summary>A blob store that can stop taking files, as a read-only folder does.</summary>
internal sealed class ReadOnlyBlobStore(IBlobStore inner) : IBlobStore
{
    public bool ReadOnly { get; set; }

    public Task PutAsync(string key, Stream content, CancellationToken cancellationToken) =>
        ReadOnly ? throw new UnauthorizedAccessException($"Access to the path '/var/lib/aronia/blobs/{key}' is denied.") : inner.PutAsync(key, content, cancellationToken);

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => inner.ExistsAsync(key, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
}

/// <summary>
/// A TCP forwarder between a test host and Postgres that can be cut (open connections closed, new ones refused, as when
/// the server is down) and resumed on the same port.
/// </summary>
internal sealed class TcpProxy : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly List<TcpClient> _open = [];
    private TcpListener? _listener;
    private string _targetHost = "";
    private int _targetPort;

    public int Port { get; } = FreePort();

    /// <summary>Points the host's Postgres connections at this proxy (and the proxy at the server they named).</summary>
    public AroniaBuilder Route(AroniaBuilder cms)
    {
        var descriptor = cms.Services.Last(d => d.ServiceType == typeof(PostgresStorageOptions));
        var options = (PostgresStorageOptions)descriptor.ImplementationInstance!;
        var connection = new NpgsqlConnectionStringBuilder(options.ConnectionString);
        (_targetHost, _targetPort) = (connection.Host!, connection.Port);
        connection.Host = "127.0.0.1";
        connection.Port = Port;
        cms.Services.Remove(descriptor);
        cms.Services.AddSingleton(new PostgresStorageOptions { ConnectionString = connection.ConnectionString, Schema = options.Schema });
        Resume();
        return cms;
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_listener is not null)
            {
                return;
            }
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            _ = AcceptAsync(_listener);
        }
    }

    public void Cut()
    {
        lock (_gate)
        {
            _listener?.Stop();
            _listener = null;
            foreach (var client in _open)
            {
                client.Dispose();
            }
            _open.Clear();
        }
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = PipeAsync(client);
        }
    }

    private async Task PipeAsync(TcpClient client)
    {
        var server = new TcpClient();
        try
        {
            await server.ConnectAsync(_targetHost, _targetPort).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            client.Dispose();
            server.Dispose();
            return;
        }
        lock (_gate)
        {
            _open.Add(client);
            _open.Add(server);
        }
        try
        {
            var a = client.GetStream();
            var b = server.GetStream();
            await Task.WhenAny(a.CopyToAsync(b), b.CopyToAsync(a)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Cut.
        }
        finally
        {
            client.Dispose();
            server.Dispose();
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public ValueTask DisposeAsync()
    {
        Cut();
        return ValueTask.CompletedTask;
    }
}
