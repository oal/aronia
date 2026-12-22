using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Files and the jobs that remove them (docs/spec/10-platform.md#media): whatever an upload or a render does while
/// <c>blobs.collect</c> or <c>transforms.cleanup</c> is at work, a row that is there has its file.
/// </summary>
public sealed class BlobCollectTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;
    private readonly HookedBlobStore _store;

    public BlobCollectTests() => _store = new HookedBlobStore(new FileSystemBlobStore(_folder));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<AroniaTestHost> StartAsync(byte[]? atSource = null) => AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
    {
        cms.AddSite<MainSite>().AddSite<DocsSite>().UseNetVips();
        cms.Services.AddSingleton<IBlobStore>(_store);
        if (atSource is not null)
        {
            cms.Services.AddSingleton<ISyncSourceClient>(new OneFileSource(atSource));
        }
    }, configuration: atSource is null ? null : new Dictionary<string, string?> { ["Aronia:Sync:Sources:prod:Url"] = "http://127.0.0.1:9/" });

    /// <summary>A sync source that has one file, whatever is asked for.</summary>
    private sealed class OneFileSource(byte[] file) : ISyncSourceClient
    {
        public ValueTask<SyncChanges> GetChangesAsync(string source, string? since, int limit, bool scrub, CancellationToken cancellationToken, IReadOnlyList<Guid>? entries = null) =>
            throw new NotSupportedException();

        public ValueTask<Stream?> OpenAssetAsync(string source, Guid asset, string name, CancellationToken cancellationToken) => new(new MemoryStream(file));
    }

    /// <summary>Runs work in a flow of its own, as another request or worker would: on SQLite a session begun inside another's joins it.</summary>
    private static Task<T> ApartAsync<T>(Func<Task<T>> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work, Ct);
        }
    }

    private static async Task<(string Sha, bool Created)> UploadAsync(AroniaTestHost host, byte[] file)
    {
        var answer = (await ApartAsync(() => MediaTests.UploadAsync(host, file, "lake.jpg"))).Expect(HttpStatusCode.Created).Json;
        return ((string)answer["blob"]!["sha256"]!, (bool)answer["created"]!);
    }

    private static async Task<string?> RunJobAsync(AroniaTestHost host, string job)
    {
        var run = (await ApartAsync(() => host.Authoring.PostJson($"jobs/{job}/run", new JsonObject { ["allowDestructive"] = true }))).Expect(HttpStatusCode.Accepted).Json;
        await ApartAsync(async () =>
        {
            await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
            return true;
        });
        return (string?)(await ApartAsync(() => host.Authoring.GetJson($"jobs/runs/{run["id"]}"))).Expect(HttpStatusCode.OK).Json["state"];
    }

    private static async Task CollectAsync(AroniaTestHost host) => Assert.Equal("succeeded", await RunJobAsync(host, "blobs.collect"));

    private static Task<string?> KeyAsync(AroniaTestHost host, string sha) => Database.ScalarTextAsync(host, "SELECT storage_key FROM aronia.blobs WHERE sha256 = $1", sha);

    /// <summary>The blob is recorded, its file is there with its bytes, and it is served.</summary>
    private async Task AssertWholeAsync(AroniaTestHost host, string sha)
    {
        var key = await KeyAsync(host, sha);
        Assert.NotNull(key);
        Assert.True(await _store.ExistsAsync(key, Ct), $"The blob's row is there and its file {key} is not.");
        using var served = await host.Authoring.GetAsync(new Uri($"uploads/{sha}/file", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(sha, Convert.ToHexStringLower(SHA256.HashData(await served.Content.ReadAsByteArrayAsync(Ct))));
    }

    private string[] Files(string folder) => Directory.Exists(Path.Combine(_folder, folder))
        ? Directory.GetFiles(Path.Combine(_folder, folder), "*", SearchOption.AllDirectories) : [];

    [Fact]
    public async Task An_upload_while_the_collector_deletes_the_same_file_keeps_its_own()
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        host.Clock.Advance(TimeSpan.FromDays(2));

        (string Sha, bool Created)? again = null;
        _store.BeforeDelete = async _ => again ??= await UploadAsync(host, jpeg);
        await CollectAsync(host);

        Assert.Equal((sha, true), again);
        await AssertWholeAsync(host, sha);
        Assert.Single(Files("blobs"));
    }

    [Fact]
    public async Task An_upload_through_another_host_while_the_collector_deletes_keeps_its_own()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "One process has the file on SQLite, so there is no second host.");
        await using var host = await StartAsync();
        await using var other = await host.StartReplicaAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        host.Clock.Advance(TimeSpan.FromDays(2));

        _store.BeforeDelete = async _ => Assert.True((await UploadAsync(other, jpeg)).Created);
        await CollectAsync(host);
        await AssertWholeAsync(other, sha);
    }

    [Fact]
    public async Task An_upload_of_a_file_that_is_there_keeps_it_for_another_grace_period()
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        host.Clock.Advance(TimeSpan.FromDays(2));

        // The collector has listed it and has not come to it yet.
        var storage = host.Services.GetRequiredService<IStorage>();
        var before = host.Clock.GetUtcNow().AddDays(-1);
        await using (var listing = await storage.BeginReadAsync(Ct))
        {
            Assert.Equal(sha, Assert.Single(await listing.Platform.ListUnreferencedBlobsAsync(before, 10, Ct)).Sha256);
        }
        Assert.Equal((sha, false), await UploadAsync(host, jpeg));
        await using (var collector = await storage.BeginAsync(Ct))
        {
            Assert.False(await collector.Platform.DeleteUnreferencedBlobAsync(sha, before, host.Clock.GetUtcNow(), Ct));
            await collector.CommitAsync(Ct);
        }
        await CollectAsync(host);
        await AssertWholeAsync(host, sha);

        host.Clock.Advance(TimeSpan.FromDays(2));
        await CollectAsync(host);
        Assert.Null(await KeyAsync(host, sha));
        Assert.Empty(Files("blobs"));
    }

    [Fact]
    public async Task An_upload_whose_file_the_collector_takes_while_it_looks_stores_it_anew()
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        host.Clock.Advance(TimeSpan.FromDays(2));

        // The upload has read the row and asked the store, and has written nothing yet.
        _store.AfterExists = async _ =>
        {
            _store.AfterExists = null;
            await CollectAsync(host);
        };
        Assert.Equal((sha, true), await UploadAsync(host, jpeg));
        await AssertWholeAsync(host, sha);
        Assert.Single(Files("blobs"));
    }

    [Fact]
    public async Task An_upload_putting_a_missing_file_while_the_collector_removes_the_blob_starts_again_under_its_own_key()
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        host.Clock.Advance(TimeSpan.FromDays(2));
        File.Delete(Assert.Single(Files("blobs")));

        // The collector takes the row and its file while the upload is putting the missing file: the upload has its own
        // key already, and inserts a new row for it once the collector committed.
        _store.BeforePut = async _ =>
        {
            _store.BeforePut = null;
            await CollectAsync(host);
            Assert.Null(await KeyAsync(host, sha));
        };
        Assert.Equal((sha, true), await UploadAsync(host, jpeg));
        await AssertWholeAsync(host, sha);
        Assert.Single(Files("blobs"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
    }

    [Fact]
    public async Task Two_uploads_of_the_same_new_file_store_it_once_also_when_the_first_fails()
    {
        await using var host = await StartAsync();
        foreach (var fails in new[] { false, true })
        {
            var jpeg = MediaTests.Jpeg(300, fails ? 210 : 200);
            Task<(string Sha, bool Created)>? second = null;
            _store.BeforePut = async _ =>
            {
                _store.BeforePut = null;
                second = UploadAsync(host, jpeg);
                await Task.Delay(300, Ct);
                if (fails)
                {
                    throw new IOException("No room.");
                }
            };
            var first = await MediaTests.UploadAsync(host, jpeg, "lake.jpg");
            Assert.Equal(fails ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created, first.Status);
            var (sha, created) = await second!.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            if (fails)
            {
                Assert.True(created);
            }
            else
            {
                Assert.NotEqual((bool)first.Json["created"]!, created);
            }
            await AssertWholeAsync(host, sha);
            Assert.Single(Files("blobs"), f => f.Contains(sha, StringComparison.Ordinal));
            // A put that failed may still have taken the file, so its pending key stays for the collector's grace.
            Assert.Equal(fails ? 1 : 0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
        }
    }

    [Fact]
    public async Task A_put_that_fails_or_reports_failure_after_the_store_took_the_file_is_collected_after_the_pending_grace()
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        // The store takes the file, then reports an error: no row names the file, and its pending marker keeps the
        // collector from taking it while an upload could still be about to commit its row.
        _store.BeforePut = _ => Task.CompletedTask;
        _store.AfterPut = _ => throw new IOException("The connection dropped after the file went up.");
        (await MediaTests.UploadAsync(host, jpeg, "lake.jpg")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "blobStoreUnavailable");
        _store.AfterPut = null;
        _store.BeforePut = null;
        Assert.Single(Files("blobs"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files WHERE pending"));
        await CollectAsync(host);
        Assert.Single(Files("blobs"));

        host.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        await CollectAsync(host);
        Assert.Empty(Files("blobs"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
    }

    [Fact]
    public async Task A_run_that_stops_before_it_deleted_the_files_is_finished_by_the_next()
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        var (other, _) = await UploadAsync(host, MediaTests.Jpeg(300, 210));
        host.Clock.Advance(TimeSpan.FromDays(2));
        var old = (await KeyAsync(host, sha))!;

        // One file that can't be deleted doesn't keep the other, and the run says so.
        _store.BeforeDelete = key => key == old ? throw new IOException("The store is out of reach.") : Task.CompletedTask;
        Assert.NotEqual("succeeded", await RunJobAsync(host, "blobs.collect"));
        Assert.Null(await KeyAsync(host, sha));
        Assert.Null(await KeyAsync(host, other));
        Assert.Equal(old, Path.GetRelativePath(_folder, Assert.Single(Files("blobs"))));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));

        // Uploaded again before that, the file is another one.
        _store.BeforeDelete = null;
        Assert.Equal((sha, true), await UploadAsync(host, jpeg));
        await CollectAsync(host);
        Assert.False(await _store.ExistsAsync(old, Ct));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
        await AssertWholeAsync(host, sha);
    }

    [Fact]
    public async Task A_removed_file_that_a_row_names_again_is_kept()
    {
        await using var host = await StartAsync();
        var (sha, _) = await UploadAsync(host, MediaTests.Jpeg(300, 200));
        // As an earlier version leaves it, which stores the same bytes under the same key every time.
        await Database.ExecuteAsync(host, $"INSERT INTO aronia.removed_files (storage_key, blob_sha256, removed_at) SELECT storage_key, sha256, created_at FROM aronia.blobs WHERE sha256 = '{sha}'");
        await CollectAsync(host);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
        await AssertWholeAsync(host, sha);
    }

    [Fact]
    public async Task Uploading_a_file_again_puts_one_that_went_missing_back_or_says_it_cant()
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        var puts = 0;
        _store.BeforePut = _ => Task.FromResult(puts++);
        Assert.Equal((sha, false), await UploadAsync(host, jpeg));
        Assert.Equal(0, puts);

        (await host.Authoring.GetJson($"uploads/{sha}")).Expect(HttpStatusCode.OK);
        File.Delete(Assert.Single(Files("blobs")));
        // What asks first whether the file is there (the CLI, a plan) is told to upload it; a store that doesn't say changes nothing.
        (await host.Authoring.GetJson($"uploads/{sha}")).Problem(HttpStatusCode.NotFound, "not_found", "blob");
        _store.AfterExists = _ => throw new TaskCanceledException("The store took too long.");
        (await host.Authoring.GetJson($"uploads/{sha}")).Expect(HttpStatusCode.OK);
        (await MediaTests.UploadAsync(host, jpeg, "lake.jpg")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "blobStoreUnavailable");
        _store.AfterExists = null;
        _store.BeforePut = _ => throw new IOException("No room.");
        (await MediaTests.UploadAsync(host, jpeg, "lake.jpg")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "blobStoreUnavailable");
        _store.BeforePut = null;
        Assert.Equal((sha, false), await UploadAsync(host, jpeg));
        await AssertWholeAsync(host, sha);
    }

    [Theory]
    [InlineData("on first use")]
    [InlineData("sync.fetchFiles")]
    [InlineData("sync.fetchFiles, which stops before its write")]
    [InlineData("on first use, replaced by an upload")]
    public async Task A_fetch_from_a_sync_source_that_ends_after_its_blob_was_collected_leaves_no_file(string fetch)
    {
        var jpeg = MediaTests.Jpeg(300, 200);
        await using var host = await StartAsync(atSource: jpeg);
        var (sha, _) = await UploadAsync(host, jpeg);
        host.Clock.Advance(TimeSpan.FromDays(2));
        // As a pull leaves it: a draft names the blob, and the file isn't here.
        var asset = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        await Database.ExecuteAsync(host, "UPDATE aronia.blobs SET metadata = jsonb_set(metadata, '{fallthrough}', $1::jsonb) WHERE sha256 = $2",
            new JsonObject { ["source"] = "prod", ["asset"] = asset, ["name"] = "lake.jpg" }.ToJsonString(), sha);
        var old = (await KeyAsync(host, sha))!;
        File.Delete(Assert.Single(Files("blobs")));

        // The bytes have arrived and are about to be put: nothing uses the blob any more, and the collector takes it, or an
        // upload gives it another file. Then the removed files go, before the put.
        var replaced = fetch.EndsWith("upload", StringComparison.Ordinal);
        _store.BeforePut = async key =>
        {
            _store.BeforePut = null;
            Assert.Equal(old, key);
            if (replaced)
            {
                Assert.Equal((sha, false), await UploadAsync(host, jpeg));
            }
            else
            {
                (await ApartAsync(() => host.Authoring.PatchJson($"entries/{asset}", new JsonObject { ["set"] = new JsonObject { ["blob"] = null } }))).Expect(HttpStatusCode.OK);
            }
            await CollectAsync(host);
            Assert.NotEqual(old, await KeyAsync(host, sha));
        };
        if (fetch.StartsWith("sync.fetchFiles", StringComparison.Ordinal))
        {
            // Stopped once the store has the file, it never comes to the write that would find the blob gone.
            var stops = fetch != "sync.fetchFiles";
            _store.AfterPut = stops ? _ => throw new IOException("The connection dropped after the file went up.") : null;
            var page = (await host.Authoring.PostJson("sync/files", new JsonObject())).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(stops ? "failed" : "removed", (string?)Assert.Single(page["files"]!.AsArray())!["outcome"]);
        }
        else
        {
            using var served = await host.Authoring.GetAsync(new Uri($"uploads/{sha}/file", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        }
        Assert.Null(_store.BeforePut);
        _store.AfterPut = null;
        Assert.True(await _store.ExistsAsync(old, Ct));

        host.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        await CollectAsync(host);
        Assert.False(await _store.ExistsAsync(old, Ct), "The file was put after its blob was removed, and nothing deletes it.");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
        if (replaced)
        {
            await AssertWholeAsync(host, sha);
        }
    }

    [Fact]
    public async Task A_blob_whose_file_sync_fetchFiles_finds_outlives_another_hosts_fetch_of_it()
    {
        var jpeg = MediaTests.Jpeg(300, 200);
        await using var host = await StartAsync(atSource: jpeg);
        var (sha, _) = await UploadAsync(host, jpeg);
        host.Clock.Advance(TimeSpan.FromDays(2));
        var asset = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        await Database.ExecuteAsync(host, "UPDATE aronia.blobs SET metadata = jsonb_set(metadata, '{fallthrough}', $1::jsonb) WHERE sha256 = $2",
            new JsonObject { ["source"] = "prod", ["asset"] = asset, ["name"] = "lake.jpg" }.ToJsonString(), sha);
        var key = (await KeyAsync(host, sha))!;
        File.Delete(Assert.Single(Files("blobs")));

        // While one host is about to put the file, another has put it, and sync.fetchFiles finds it: the blob no longer falls through.
        _store.BeforePut = async _ =>
        {
            _store.BeforePut = null;
            await _store.PutAsync(key, new MemoryStream(jpeg), Ct);
            var page = (await ApartAsync(() => host.Authoring.PostJson("sync/files", new JsonObject()))).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("present", (string?)Assert.Single(page["files"]!.AsArray())!["outcome"]);
            (await ApartAsync(() => host.Authoring.PatchJson($"entries/{asset}", new JsonObject { ["set"] = new JsonObject { ["blob"] = null } }))).Expect(HttpStatusCode.OK);
            await CollectAsync(host);
        };
        using (var served = await host.Authoring.GetAsync(new Uri($"uploads/{sha}/file", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        }
        Assert.Null(_store.BeforePut);
        Assert.Equal(key, await KeyAsync(host, sha));

        host.Clock.Advance(TimeSpan.FromDays(2));
        await CollectAsync(host);
        Assert.Null(await KeyAsync(host, sha));
        Assert.False(await _store.ExistsAsync(key, Ct));
    }

    private const string Render = "?w=64&fmt=webp";

    private static async Task<byte[]> RenderAsync(AroniaTestHost host, string sha)
    {
        using var answer = await ApartAsync(() => host.Authoring.GetAsync(new Uri($"uploads/{sha}/file{Render}", UriKind.Relative), Ct));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return await answer.Content.ReadAsByteArrayAsync(Ct);
    }

    /// <summary>The cached render is the only one, and its file is there, and no other.</summary>
    private async Task AssertOneRenderAsync(AroniaTestHost host)
    {
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache"));
        var key = (await Database.ScalarTextAsync(host, "SELECT storage_key FROM aronia.transform_cache"))!;
        Assert.Equal(key, Path.GetRelativePath(_folder, Assert.Single(Files("transforms"))));
    }

    [Theory]
    [InlineData("blobs.collect", 2)]
    [InlineData("transforms.cleanup", 40)]
    public async Task A_render_while_a_job_deletes_the_same_render_keeps_its_own(string job, int days)
    {
        await using var host = await StartAsync();
        var jpeg = MediaTests.Jpeg(300, 200);
        var (sha, _) = await UploadAsync(host, jpeg);
        var first = await RenderAsync(host, sha);
        host.Clock.Advance(TimeSpan.FromDays(days));

        var again = false;
        _store.BeforeDelete = async key =>
        {
            if (!again && key.StartsWith("transforms/", StringComparison.Ordinal))
            {
                again = true;
                await UploadAsync(host, jpeg);
                Assert.Equal(first, await RenderAsync(host, sha));
            }
        };
        Assert.Equal("succeeded", await RunJobAsync(host, job));
        Assert.True(again);
        await AssertWholeAsync(host, sha);
        await AssertOneRenderAsync(host);
    }

    [Fact]
    public async Task A_render_whose_blob_is_collected_before_it_is_recorded_is_served_and_its_file_removed()
    {
        await using var host = await StartAsync();
        var (sha, _) = await UploadAsync(host, MediaTests.Jpeg(300, 200));
        host.Clock.Advance(TimeSpan.FromDays(2));
        _store.AfterPut = async _ => await CollectAsync(host);
        Assert.NotEmpty(await RenderAsync(host, sha));
        _store.AfterPut = null;

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache"));
        Assert.Single(Files("transforms"));
        await CollectAsync(host);
        Assert.Empty(Files("transforms"));
    }

    [Fact]
    public async Task Two_renders_at_once_keep_one_file_and_a_render_whose_file_is_missing_gets_another()
    {
        await using var host = await StartAsync();
        var (sha, _) = await UploadAsync(host, MediaTests.Jpeg(300, 200));
        _store.AfterPut = async _ =>
        {
            _store.AfterPut = null;
            await RenderAsync(host, sha);
        };
        await RenderAsync(host, sha);
        Assert.Equal(2, Files("transforms").Length);
        Assert.Equal("succeeded", await RunJobAsync(host, "transforms.cleanup"));
        await AssertOneRenderAsync(host);

        File.Delete(Assert.Single(Files("transforms")));
        await RenderAsync(host, sha);
        await AssertOneRenderAsync(host);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.removed_files"));
    }

    [Fact]
    public async Task An_upload_puts_its_file_before_its_transaction_so_other_writes_continue_while_the_store_takes_it()
    {
        await using var host = await StartAsync();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.BeforePut = async _ =>
        {
            arrived.TrySetResult();
            await release.Task;
        };
        var upload = MediaTests.UploadAsync(host, MediaTests.Jpeg(300, 200), "slow.jpg");
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            // While the store still has the file, another write commits: the upload holds no transaction or lock.
            Assert.False(upload.IsCompleted);
            await Entries.CreateAndPublishAsync(host, Entries.Author("Concurrent")).WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.False(upload.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        var answer = await upload.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(HttpStatusCode.Created, answer.Status);
        var sha = (string)answer.Json["blob"]!["sha256"]!;
        await AssertWholeAsync(host, sha);
    }
}

/// <summary>A blob store that lets a test do something else at the start of a call, or fail it.</summary>
internal sealed class HookedBlobStore(IBlobStore inner) : IBlobStore
{
    public Func<string, Task>? BeforeDelete { get; set; }

    public Func<string, Task>? BeforePut { get; set; }

    public Func<string, Task>? AfterPut { get; set; }

    public Func<string, Task>? AfterExists { get; set; }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        await (BeforePut?.Invoke(key) ?? Task.CompletedTask);
        await inner.PutAsync(key, content, cancellationToken);
        await (AfterPut?.Invoke(key) ?? Task.CompletedTask);
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        var exists = await inner.ExistsAsync(key, cancellationToken);
        await (AfterExists?.Invoke(key) ?? Task.CompletedTask);
        return exists;
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await (BeforeDelete?.Invoke(key) ?? Task.CompletedTask);
        await inner.DeleteAsync(key, cancellationToken);
    }
}
